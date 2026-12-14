using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// VAR001 — local declarations xppc rejects: <c>var</c> without a value, a <c>const</c>
/// computed by a call, and a name declared again in a nested block.
/// </summary>
/// <remarks>
/// <para>
/// Compile probes (xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
/// </para>
/// <list type="bullet">
///   <item><c>var x;</c> fails: <c>var</c> takes its type from the value, so it needs one.</item>
///   <item><c>const int c = this.f();</c> fails: a constant needs a compile-time value, and a
///   method call (<c>x.f()</c>, <c>X::f()</c>) has none. Predefined functions are not reported:
///   shipped code initialises a const with <c>conNull()</c>, and the intrinsics
///   (<c>tableNum</c>, <c>classStr</c>, …) are constants. A call inside a container literal
///   (<c>const container c = [a, x.f()];</c>) compiles in shipped code and is not reported.</item>
///   <item>Declaring a name that an enclosing block of the same method already declared fails
///   ("would give a different meaning to 'i'"). Sibling blocks may reuse a name, a <c>for</c>
///   loop's own <c>int k</c> belongs to the loop, and a local may shadow a class member, so none
///   of those is reported. Only an outer declaration that comes before the nested block counts.</item>
/// </list>
/// <para>
/// BP007 (<see cref="LocalScopeRules"/>) answers where a local should be declared; this rule
/// answers whether the declaration compiles.
/// </para>
/// </remarks>
public static class LocalDeclarationRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "VAR001";

    private static readonly HashSet<string> ControlWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "while", "for", "switch", "catch", "using", "changecompany", "do", "else", "try", "finally",
        "select", "return", "new", "case",
    };

    private static readonly Regex Declaration = new(
        @"\G\s*(?:(?:const|readonly)\s+)?(?<type>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\s+\d+)?\s+(?<rest>[A-Za-z_]\w*\s*(?:\[[^\]]*\]\s*)?(?:[=,][^;]*)?);",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class Block
    {
        public int Open;
        public int Close;
        public bool IsFunction;
        public bool IsType;
        public Block? Parent;
        public readonly List<Block> Children = new();
    }

    /// <summary>Appends VAR001 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        CheckVarWithoutValue(masked, lines, violations);
        CheckConstFromCall(masked, lines, violations);
        CheckNestedRedeclaration(masked, lines, violations);
    }

    private static string Excerpt(string[] lines, int line)
    {
        var text = line - 1 < lines.Length ? lines[line - 1].Trim() : "";
        return text.Length > 120 ? text[..120] : text;
    }

    private static void CheckVarWithoutValue(string masked, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(masked, @"(?<![\w.])var\s+([A-Za-z_]\w*)\s*[;,]", RegexOptions.IgnoreCase))
        {
            var line = LineNumber(masked, m.Index);
            v.Add(new XppViolation(Rule, "error", line, Excerpt(lines, line),
                $"var takes its type from the value it is given, so \"var {m.Groups[1].Value};\" does not compile. " +
                $"Give it the value where it is declared (\"var {m.Groups[1].Value} = …;\"), or declare the type."));
        }
    }

    private static void CheckConstFromCall(string masked, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(masked, @"(?<![\w.])const\s+[A-Za-z_][\w.]*\s+[A-Za-z_]\w*\s*=([^;]*);", RegexOptions.IgnoreCase))
        {
            var init = m.Groups[1].Value;
            Match call;
            // A method call: `x.f(`, `this.f(` or `X::f(`. A predefined function is not judged —
            // shipped code initialises a const with conNull() — nor is a compile-time intrinsic.
            call = Regex.Match(init, @"(?:\.|::)\s*([A-Za-z_]\w*)\s*\(");
            if (!call.Success) continue;
            // Only a call that is the value itself: shipped code puts method calls inside the
            // container literal of a `const container` and compiles.
            if (init[..call.Index].Contains('[')) continue;
            var line = LineNumber(masked, m.Index);
            v.Add(new XppViolation(Rule, "error", line, Excerpt(lines, line),
                $"A const needs a value the compiler can work out, and {call.Groups[1].Value}(…) is computed at run " +
                "time, so the declaration does not compile. Use a readonly member set in new(), or an ordinary local."));
        }
    }

    private static void CheckNestedRedeclaration(string masked, string[] lines, List<XppViolation> v)
    {
        var root = BuildBlocks(masked);
        if (root is null) return;
        var declared = new Dictionary<Block, List<(string Name, int At)>>();
        foreach (var block in All(root)) declared[block] = DeclarationsIn(block, masked).ToList();

        foreach (var block in All(root))
        {
            if (block.IsFunction || block.IsType || block.Parent is null) continue;
            foreach (var (name, at) in declared[block])
            {
                // Walk out to the method body: a name declared before this block in any enclosing
                // block of the same method is taken.
                for (var outer = block.Parent; outer is not null && !outer.IsType; outer = outer.Parent)
                {
                    if (!declared.TryGetValue(outer, out var outerNames)) break;
                    var hit = outerNames.FirstOrDefault(d => d.At < block.Open
                        && d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (hit.Name is not null)
                    {
                        var line = LineNumber(masked, at);
                        v.Add(new XppViolation(Rule, "error", line, Excerpt(lines, line),
                            $"'{name}' is already declared at line {LineNumber(masked, hit.At)} in an enclosing block of this " +
                            $"method, and X++ does not let a nested block declare it again (xppc: \"would give a different " +
                            $"meaning to '{name}'\"). Reuse the outer variable, or give this one another name."));
                        break;
                    }
                    if (outer.IsFunction) break;
                }
            }
        }
    }

    private static IEnumerable<Block> All(Block block)
    {
        yield return block;
        foreach (var child in block.Children)
            foreach (var b in All(child)) yield return b;
    }

    /// <summary>The names declared by statements directly in <paramref name="block"/>, with where each declaration starts.</summary>
    private static IEnumerable<(string Name, int At)> DeclarationsIn(Block block, string masked)
    {
        var childAt = block.Children.ToDictionary(c => c.Open);
        var start = block.Open + 1;
        var parens = 0;
        for (var i = block.Open + 1; i < block.Close; i++)
        {
            if (childAt.TryGetValue(i, out var child))
            {
                i = child.Close;
                start = i + 1;
                parens = 0;
                continue;
            }
            var ch = masked[i];
            if (ch == '(') parens++;
            else if (ch == ')') parens = Math.Max(0, parens - 1);
            else if (ch == ';' && parens == 0)
            {
                foreach (var d in Declared(masked, start, i)) yield return d;
                start = i + 1;
            }
        }
    }

    private static IEnumerable<(string Name, int At)> Declared(string masked, int start, int end)
    {
        // A case label in front of the statement (`case 1: int x = 1;`) does not change it.
        var label = Regex.Match(masked[start..end], @"^\s*(?:case\b[^:]*|default\s*):(?!:)", RegexOptions.IgnoreCase);
        if (label.Success) start += label.Length;
        var m = Declaration.Match(masked, start);
        if (!m.Success || m.Index != start || m.Index + m.Length - 1 != end) yield break;
        var type = m.Groups["type"].Value;
        if (CompilerFacts.IsReservedKeyword(type) && !IsPrimitive(type)) yield break;
        if (ControlWords.Contains(type)) yield break;
        var at = m.Groups["type"].Index;
        foreach (var part in SplitTopLevel(m.Groups["rest"].Value.TrimEnd(';')))
        {
            var eq = part.IndexOf('=');
            var name = Regex.Match(eq < 0 ? part : part[..eq], @"^\s*([A-Za-z_]\w*)\s*(?:\[[^\]]*\])?\s*$");
            if (!name.Success || CompilerFacts.IsReservedKeyword(name.Groups[1].Value)) continue;
            yield return (name.Groups[1].Value, at);
        }
    }

    private static bool IsPrimitive(string type) => type.ToLowerInvariant() is
        "str" or "int" or "int64" or "real" or "boolean" or "date" or "utcdatetime" or "timeofday" or "guid"
        or "container" or "anytype" or "var";

    private static Block? BuildBlocks(string masked)
    {
        var root = new Block { Open = -1, Close = masked.Length, IsType = true };
        var stack = new Stack<Block>();
        stack.Push(root);
        for (var i = 0; i < masked.Length; i++)
        {
            if (masked[i] == '{')
            {
                var headerStart = masked.LastIndexOfAny([';', '{', '}'], Math.Max(0, i - 1)) + 1;
                var header = i > 0 ? masked[headerStart..i] : "";
                var block = new Block
                {
                    Open = i,
                    Parent = stack.Peek(),
                    IsType = Regex.IsMatch(header, @"\b(?:class|interface)\b", RegexOptions.IgnoreCase),
                    IsFunction = IsFunctionHeader(header),
                };
                stack.Peek().Children.Add(block);
                stack.Push(block);
            }
            else if (masked[i] == '}')
            {
                if (stack.Count == 1) return null;
                stack.Pop().Close = i;
            }
        }
        return stack.Count == 1 ? root : null;
    }

    /// <summary>A method or local function header: <c>… Type name(…)</c>, not a control statement.</summary>
    private static bool IsFunctionHeader(string header)
    {
        var h = header.TrimEnd();
        if (!h.EndsWith(')')) return false;
        var depth = 0;
        var paren = -1;
        for (var i = h.Length - 1; i >= 0; i--)
        {
            if (h[i] == ')') depth++;
            else if (h[i] == '(' && --depth == 0) { paren = i; break; }
        }
        if (paren <= 0) return false;
        var words = Regex.Matches(h[..paren], @"[A-Za-z_]\w*");
        if (words.Count < 2) return false;
        return !ControlWords.Contains(words[^1].Value) && !ControlWords.Contains(words[0].Value);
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
