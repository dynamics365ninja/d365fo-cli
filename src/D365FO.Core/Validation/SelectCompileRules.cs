using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// SEL013, SEL014, SEL015 — select shapes that read naturally and that xppc rejects.
/// </summary>
/// <remarks>
/// <para>
/// Each sub-check fires only on a shape a compile probe rejected (xppc 7.0.8358.21, platform
/// 10.0.2919.42, December 2026) and stays quiet when the text leaves any doubt, because shipped
/// Microsoft code compiles and a finding on it would be a false one:
/// </para>
/// <list type="bullet">
///   <item>SEL013 — <c>delete_from</c> whose join onto the deleted table is not <c>exists</c> /
///   <c>notexists</c>. xppc: "Only exists or notexists joins are allowed". A plain join after an
///   exists join is part of that subquery and compiles.</item>
///   <item>SEL014 — a literal in the field list of the select that feeds <c>insert_recordset</c>.
///   Only a string or a number standing alone between commas is reported.</item>
///   <item>SEL015 — a select expression, <c>(select … T).Field</c>, with a join.</item>
/// </list>
/// <para>
/// The probes also rejected a select expression on a buffer variable and one whose where
/// names a field without its table. SEL010 already reports the first. The second is not
/// checked: a bare name in the where can as well be a member inherited from a base class, and
/// the sweep of the shipped code found only such names.
/// </para>
/// </remarks>
public static class SelectCompileRules
{
    private static readonly Regex Word = new(@"[A-Za-z_]\w*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Appends SEL013–SEL015 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        CheckDeleteFromJoin(masked, lines, violations);
        CheckInsertRecordsetLiteral(masked, lines, violations);
        CheckSelectExpression(masked, lines, violations);
    }

    private static string Excerpt(string[] lines, int line)
    {
        var text = line - 1 < lines.Length ? lines[line - 1].Trim() : "";
        return text.Length > 120 ? text[..120] : text;
    }

    /// <summary>The statement that starts at <paramref name="start"/>, up to its <c>;</c>.</summary>
    private static string StatementFrom(string masked, int start)
    {
        var end = masked.IndexOf(';', start);
        var text = masked[start..(end < 0 ? masked.Length : end)];
        // A statement inside a #localmacro body has no terminator of its own: a directive at the
        // start of a line ends it.
        var directive = Regex.Match(text, @"\n[ \t]*#");
        return directive.Success ? text[..directive.Index] : text;
    }

    /// <summary>SEL013 — delete_from joined with anything but exists / notexists.</summary>
    private static void CheckDeleteFromJoin(string masked, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(masked, @"\bdelete_from\b", RegexOptions.IgnoreCase))
        {
            var statement = StatementFrom(masked, m.Index);
            // Only the join onto the deleted table decides: a plain join further down belongs to
            // the exists subquery (`delete_from t exists join a … join b …` ships and compiles).
            var join = Regex.Match(statement, @"\bjoin\b", RegexOptions.IgnoreCase);
            if (join.Success)
            {
                var before = Word.Matches(statement[..join.Index]);
                var kind = before.Count > 0 ? before[^1].Value.ToLowerInvariant() : "";
                if (kind is "exists" or "notexists") continue;
                var line = LineNumber(masked, m.Index + join.Index);
                v.Add(new XppViolation("SEL013", "error", line, Excerpt(lines, line),
                    "delete_from takes only exists join or notexists join (xppc: \"Only exists or notexists " +
                    "joins are allowed\"). Write \"delete_from t exists join o where o.Ref == t.RecId\", or select " +
                    "the rows in a while select forupdate loop and delete them one by one when the join must " +
                    "return data."));
            }
        }
    }

    /// <summary>SEL014 — a literal standing alone in the field list of insert_recordset's source select.</summary>
    private static void CheckInsertRecordsetLiteral(string masked, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(masked, @"\binsert_recordset\b", RegexOptions.IgnoreCase))
        {
            var statement = StatementFrom(masked, m.Index);
            // Field lists sit between select (or join) and from: `select F1, F2 from t`,
            // `join F3 from o`. A select or join with no from binds a whole buffer and has none.
            foreach (Match list in Regex.Matches(statement,
                         @"\b(?:select|join)\b(?<list>(?:(?!\b(?:select|join|where|from)\b)[\s\S])*?)\bfrom\b",
                         RegexOptions.IgnoreCase))
            {
                var fields = list.Groups["list"];
                foreach (var (item, offset) in SplitTopLevel(fields.Value))
                {
                    var trimmed = item.Trim();
                    var isString = Regex.IsMatch(trimmed, @"^(?:""[^""]*""|'[^']*')$");
                    var isNumber = Regex.IsMatch(trimmed, @"^-?\d+(?:\.\d+)?$");
                    if (!isString && !isNumber) continue;
                    var at = m.Index + fields.Index + offset + (item.Length - item.TrimStart().Length);
                    var line = LineNumber(masked, at);
                    v.Add(new XppViolation("SEL014", "error", line, Excerpt(lines, line),
                        "The select that feeds insert_recordset takes fields and variables, not literals: xppc " +
                        "rejects a string or number in its field list. Assign the value to a local first " +
                        "(\"NoYes flag = NoYes::Yes;\" then \"select flag, F2 from t\"), or set it afterwards with " +
                        "update_recordset."));
                }
            }
        }
    }

    /// <summary>SEL015 — a select expression with a join.</summary>
    private static void CheckSelectExpression(string masked, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(masked, @"\(\s*select\b", RegexOptions.IgnoreCase))
        {
            var close = MatchingParen(masked, m.Index);
            if (close < 0) continue;
            var inner = masked[(m.Index + 1)..close];
            // A select expression is a value: what follows its parenthesis is a field access.
            // `while (select …)` and `if (select …)` hold an ordinary statement-style select.
            if (!Regex.IsMatch(masked[(close + 1)..Math.Min(masked.Length, close + 40)], @"^\s*\.\s*[A-Za-z_]")) continue;
            if (inner.Contains(';') || inner.Contains('{')) continue;

            var join = Regex.Match(inner, @"\bjoin\b", RegexOptions.IgnoreCase);
            if (join.Success)
            {
                var line = LineNumber(masked, m.Index + 1 + join.Index);
                v.Add(new XppViolation("SEL015", "error", line, Excerpt(lines, line),
                    "A select expression, (select … T).Field, reads one table: xppc rejects a join inside it. " +
                    "Write an ordinary select statement into declared buffers, or an exists/notexists join in a " +
                    "statement, and read the field from the buffer."));
            }
        }
    }

    private static int MatchingParen(string masked, int open)
    {
        var depth = 0;
        for (var i = open; i < masked.Length; i++)
        {
            if (masked[i] == '(') depth++;
            else if (masked[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static IEnumerable<(string Item, int Offset)> SplitTopLevel(string text)
    {
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' or '[') depth++;
            else if (text[i] is ')' or ']') depth--;
            else if (text[i] == ',' && depth == 0)
            {
                yield return (text[from..i], from);
                from = i + 1;
            }
        }
        yield return (text[from..], from);
    }

    private static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
