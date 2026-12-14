using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// TYP001, TYP003 — type mistakes xppc rejects that read naturally to a C# developer.
/// </summary>
/// <remarks>
/// <para>
/// Both rules judge only locals and parameters whose type the method itself declares, because
/// that is the only type a text scan can be sure of. A name declared twice in one method with
/// different types, a member, an EDT and anything inherited are left alone. Compile probes
/// (xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
/// </para>
/// <list type="bullet">
///   <item>TYP001 — <c>utcdatetime + int</c> (or <c>- int</c>) fails: X++ does no arithmetic on a
///   utcdatetime, <c>DateTimeUtil::addDays</c> and its siblings do. <c>date + date</c> fails too
///   (<c>date + int</c> and <c>date - date</c> compile).</item>
///   <item>TYP003 — an object in a container literal or in <c>conIns</c> fails: a container holds
///   values and table buffers, not objects. Reported only for a local declared as one of the
///   kernel collection, query, reflection or I/O classes: shipped code puts an instance of an
///   application class into a container literal and compiles, so that case is left alone.</item>
/// </list>
/// </remarks>
public static class TypeCompileRules
{
    private static readonly HashSet<string> ControlWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "while", "for", "switch", "catch", "using", "changecompany", "do", "else", "try", "finally",
        "select", "return", "new", "case",
    };

    /// <summary>Kernel classes a container can never hold.</summary>
    private static readonly HashSet<string> KernelClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "List", "Map", "Set", "Array", "Struct", "ListEnumerator", "MapEnumerator", "SetEnumerator",
        "ListIterator", "MapIterator", "SetIterator", "Query", "QueryRun", "QueryBuildDataSource",
        "QueryBuildRange", "QueryBuildLink", "QueryBuildFieldList", "QueryFilter", "QueryHavingFilter",
        "Args", "FormRun", "Object", "Dialog", "DialogField", "TextBuffer", "StringBuilder",
        "RecordInsertList", "RecordSortedList", "DictTable", "DictField", "DictClass", "DictEnum",
        "SysDictTable", "SysDictField", "SysDictClass", "SysDictEnum", "Connection", "Statement",
        "ResultSet", "XmlDocument", "XmlNode", "XmlElement", "CommaStreamIo", "TextStreamIo", "AsciiStreamIo",
        "CommaTextStreamIo", "BinData", "FileIOPermission", "InteropPermission", "SqlStatementExecutePermission",
    };

    /// <summary>Appends TYP001 and TYP003 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        foreach (var (headerStart, open, close) in MethodBodies(masked))
        {
            var types = LocalTypes(masked, headerStart, open, close);
            if (types.Count == 0) continue;
            CheckArithmetic(masked, open, close, types, lines, violations);
            CheckObjectInContainer(masked, open, close, types, lines, violations);
        }
    }

    private static string Excerpt(string[] lines, int line)
    {
        var text = line - 1 < lines.Length ? lines[line - 1].Trim() : "";
        return text.Length > 120 ? text[..120] : text;
    }

    // ── TYP001 ──────────────────────────────────────────────────────────────

    private static readonly Regex BinaryPlusMinus = new(
        @"(?<![\w.:)\]])(?<l>[A-Za-z_]\w*|\d+)\s*(?<op>[+-])(?![-+=])\s*(?<r>[A-Za-z_]\w*|\d+)\b(?!\s*[.(\[:]|\.\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static void CheckArithmetic(string masked, int open, int close, Dictionary<string, string> types,
        string[] lines, List<XppViolation> v)
    {
        var body = masked[open..close];
        // Overlapping operands (a + b + c) need every pair: step one operand at a time.
        for (var at = 0; at < body.Length;)
        {
            var m = BinaryPlusMinus.Match(body, at);
            if (!m.Success) break;
            at = m.Groups["r"].Index;
            // `-x` after an operator or a bracket is a sign, not a subtraction.
            var left = m.Groups["l"].Value;
            var right = m.Groups["r"].Value;
            var op = m.Groups["op"].Value;
            var lt = TypeOf(left, types);
            var rt = TypeOf(right, types);
            string? message = null;
            if ((lt == "utcdatetime" && rt is "int" or "int64") || (op == "+" && rt == "utcdatetime" && lt is "int" or "int64"))
            {
                message = $"X++ does no arithmetic on a utcdatetime: \"{left} {op} {right}\" does not compile. Use " +
                          "DateTimeUtil::addDays / addHours / addMinutes / addSeconds (a negative amount subtracts), " +
                          "and DateTimeUtil::getDifference for the seconds between two values.";
            }
            else if (op == "+" && lt == "date" && rt == "date" && !ContinuesAdditiveChain(body, m.Index))
            {
                message = $"Two dates cannot be added: \"{left} + {right}\" does not compile. date + int moves a " +
                          "date by days, and date - date gives the days between them.";
            }
            if (message is null) continue;
            var line = LineNumber(masked, open + m.Index);
            v.Add(new XppViolation("TYP001", "error", line, Excerpt(lines, line), message));
        }
    }

    /// <summary>
    /// Whether the operand at <paramref name="at"/> follows a <c>+</c> or <c>-</c>: then the left
    /// side is the whole chain before it, not this operand. <c>d2 - d1 + d3</c> is int + date,
    /// which xppc accepts.
    /// </summary>
    private static bool ContinuesAdditiveChain(string body, int at)
    {
        var i = at - 1;
        while (i >= 0 && char.IsWhiteSpace(body[i])) i--;
        return i >= 0 && body[i] is '+' or '-';
    }

    private static string? TypeOf(string operand, Dictionary<string, string> types)
    {
        if (Regex.IsMatch(operand, @"^\d+$")) return "int";
        return types.TryGetValue(operand, out var t) ? t : null;
    }

    // ── TYP003 ──────────────────────────────────────────────────────────────

    private static void CheckObjectInContainer(string masked, int open, int close, Dictionary<string, string> types,
        string[] lines, List<XppViolation> v)
    {
        var objects = new HashSet<string>(
            types.Where(t => t.Value == "object").Select(t => t.Key), StringComparer.OrdinalIgnoreCase);
        if (objects.Count == 0) return;

        for (var i = open; i < close; i++)
        {
            if (masked[i] != '[') continue;
            // A literal, not an index: nothing that can be indexed stands in front of it.
            var j = i - 1;
            while (j > open && char.IsWhiteSpace(masked[j])) j--;
            var prev = masked[j];
            if (prev is ')' or ']') continue;
            if (char.IsLetterOrDigit(prev) || prev == '_')
            {
                var w = j;
                while (w > open && (char.IsLetterOrDigit(masked[w - 1]) || masked[w - 1] == '_')) w--;
                if (!masked[w..(j + 1)].Equals("return", StringComparison.OrdinalIgnoreCase)) continue;
            }
            var end = Matching(masked, i, '[', ']');
            if (end < 0 || end > close) continue;
            // `[a, b] = con;` unpacks into the names, it does not build a container.
            if (Regex.IsMatch(masked[(end + 1)..Math.Min(close, end + 4)], @"^\s*=(?!=)")) continue;
            foreach (var item in SplitTopLevel(masked[(i + 1)..end]))
                Report(item.Trim(), i);
        }

        foreach (Match m in Regex.Matches(masked[open..close], @"(?<![\w.:])conIns\s*\(", RegexOptions.IgnoreCase))
        {
            var paren = open + m.Index + m.Length - 1;
            var end = Matching(masked, paren, '(', ')');
            if (end < 0) continue;
            foreach (var item in SplitTopLevel(masked[(paren + 1)..end]).Skip(2))
                Report(item.Trim(), open + m.Index);
        }

        void Report(string item, int at)
        {
            if (!objects.Contains(item)) return;
            var line = LineNumber(masked, at);
            v.Add(new XppViolation("TYP003", "error", line, Excerpt(lines, line),
                $"'{item}' is an object, and a container holds values and table buffers only: xppc rejects it in a " +
                "container literal or conIns. Pack the object first (a List, Set, Map or Struct has pack(); " +
                "a class implementing SysPackable has pack()) and store that container, or keep the object in a List."));
        }
    }

    // ── Method bodies and their locals ──────────────────────────────────────

    private static readonly Regex Declaration = new(
        @"\G\s*(?:(?:const|readonly)\s+)?(?<type>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\s+\d+)?\s+(?<rest>[A-Za-z_]\w*\s*(?:\[[^\]]*\]\s*)?(?:[=,][^;]*)?);",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// What each local or parameter of the method is, as far as TYP001/TYP003 care: the primitive
    /// name (utcdatetime, date, int, int64), "object" for a kernel class,
    /// "other" otherwise. A name declared twice with different answers is left out.
    /// </summary>
    private static Dictionary<string, string> LocalTypes(string masked, int headerStart, int open, int close)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string kind)
        {
            if (found.TryGetValue(name, out var existing) && existing != kind) conflicted.Add(name);
            else found[name] = kind;
        }

        // Parameters: `(Type _a, Type _b = x)` in the header.
        var header = masked[headerStart..open];
        var paren = header.IndexOf('(');
        if (paren >= 0)
        {
            var end = Matching(header, paren, '(', ')');
            if (end > paren)
            {
                foreach (var part in SplitTopLevel(header[(paren + 1)..end]))
                {
                    var p = Regex.Match(part.Split('=')[0].Trim(), @"^([A-Za-z_][\w.]*)\s+([A-Za-z_]\w*)$");
                    if (p.Success) Add(p.Groups[2].Value, Classify(p.Groups[1].Value));
                }
            }
        }

        // Declarations: every statement start in the body, at any depth.
        var starts = new List<int> { open + 1 };
        for (var i = open + 1; i < close; i++)
            if (masked[i] is ';' or '{' or '}') starts.Add(i + 1);
        foreach (var s in starts)
        {
            var m = Declaration.Match(masked, s);
            if (!m.Success || m.Index + m.Length > close) continue;
            var type = m.Groups["type"].Value;
            if (CompilerFacts.IsReservedKeyword(type) && !IsPrimitive(type)) continue;
            if (ControlWords.Contains(type)) continue;
            foreach (var part in SplitTopLevel(m.Groups["rest"].Value.TrimEnd(';')))
            {
                var eq = part.IndexOf('=');
                var name = Regex.Match(eq < 0 ? part : part[..eq], @"^\s*([A-Za-z_]\w*)\s*(?:\[[^\]]*\])?\s*$");
                if (!name.Success) continue;
                Add(name.Groups[1].Value, Classify(type));
            }
        }

        foreach (var c in conflicted) found.Remove(c);
        return found;
    }

    private static string Classify(string type)
    {
        var t = type.ToLowerInvariant();
        if (t is "utcdatetime" or "date" or "int" or "int64") return t;
        // Only the kernel classes: shipped code puts an instance of an application class into
        // a container literal and compiles (EInvoice_IT.getERFormatMappingAndFillParameters),
        // so "initialised with new" is not proof enough.
        return KernelClasses.Contains(type) ? "object" : "other";
    }

    private static bool IsPrimitive(string type) => type.ToLowerInvariant() is
        "str" or "int" or "int64" or "real" or "boolean" or "date" or "utcdatetime" or "timeofday" or "guid"
        or "container" or "anytype" or "var";

    /// <summary>
    /// Method bodies: brace blocks whose header is a declaration, <c>… name(…)</c>, and that sit
    /// in no other method. Works for one method, a class with its methods inside its braces, and
    /// the AxClass layout where the methods follow the class block.
    /// </summary>
    internal static IEnumerable<(int HeaderStart, int Open, int Close)> MethodBodies(string masked)
    {
        var depth = 0;
        var inMethodAt = -1;
        int headerStart = 0, open = 0;
        for (var i = 0; i < masked.Length; i++)
        {
            var ch = masked[i];
            if (ch == '{')
            {
                if (inMethodAt < 0)
                {
                    var hs = masked.LastIndexOfAny([';', '{', '}'], Math.Max(0, i - 1)) + 1;
                    if (i > 0 && IsMethodHeader(masked[hs..i]))
                    {
                        inMethodAt = depth;
                        headerStart = hs;
                        open = i;
                    }
                }
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth < 0) yield break;
                if (inMethodAt >= 0 && depth == inMethodAt)
                {
                    yield return (headerStart, open, i);
                    inMethodAt = -1;
                }
            }
        }
    }

    private static bool IsMethodHeader(string header)
    {
        var h = header.TrimEnd();
        if (!h.EndsWith(')')) return false;
        var paren = OpeningParen(h, h.Length - 1);
        if (paren <= 0) return false;
        var words = Regex.Matches(h[..paren], @"[A-Za-z_]\w*");
        if (words.Count < 2) return false; // a call or a control statement, not `Type name(`
        var name = words[^1].Value;
        return !ControlWords.Contains(name) && !ControlWords.Contains(words[0].Value);
    }

    private static int OpeningParen(string text, int close)
    {
        var depth = 0;
        for (var i = close; i >= 0; i--)
        {
            if (text[i] == ')') depth++;
            else if (text[i] == '(' && --depth == 0) return i;
        }
        return -1;
    }

    private static int Matching(string text, int open, char o, char c)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == o) depth++;
            else if (text[i] == c && --depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' or '[') depth++;
            else if (text[i] is ')' or ']') depth--;
            else if (text[i] == ',' && depth == 0)
            {
                parts.Add(text[from..i]);
                from = i + 1;
            }
        }
        parts.Add(text[from..]);
        return parts;
    }

    private static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
