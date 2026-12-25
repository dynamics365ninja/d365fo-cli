using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// SEL018 — direct SQL whose text is built by concatenation or <c>strFmt</c> from values that
/// are not literals: <c>Statement.executeQuery</c> / <c>executeUpdate</c> run it as written, so
/// any value that can come from a user is a SQL injection.
/// </summary>
/// <remarks>
/// <para>
/// A warning, not an error: it compiles, and shipped code builds statements from table and
/// field names the AOT gives it (<c>tableId2Name</c>, <c>SqlDictionary</c>), which are not user
/// input. The rule cannot tell those apart, so it names the statement and leaves the judgement.
/// Microsoft's guidance is to pass values as parameters with
/// <c>Statement.executeQueryWithParameters</c> / <c>executeUpdateWithParameters</c>
/// (Learn, "Mitigate a SQL injection attack",
/// https://learn.microsoft.com/dynamics365/fin-ops-core/dev-itpro/dev-ref/query-with-parameters,
/// available from platform 10.0.17).
/// </para>
/// <para>
/// The argument is judged when it is the concatenation or <c>strFmt</c> itself, or a local
/// that the same method assigns from one. Calls with no argument (a form data source's
/// <c>executeQuery()</c>), <c>…WithParameters</c> and a call that passes its parameters as a
/// second argument (<c>SysRunSQLManager.executeUpdate(sql, params)</c>) are not this pattern. SEL002 covers
/// <c>forceLiterals</c> in a select statement, which is the other way values reach SQL text.
/// </para>
/// </remarks>
public static class SqlStatementRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "SEL018";

    /// <summary>Appends SEL018 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        if (!Regex.IsMatch(masked, @"\bexecute(?:Query|Update)\s*\(", RegexOptions.IgnoreCase)) return;
        var lines = code.Split('\n');
        foreach (var (open, close) in Bodies(masked))
        {
            var body = masked[open..close];
            foreach (Match call in Regex.Matches(body, @"\.\s*(execute(?:Query|Update))\s*\(", RegexOptions.IgnoreCase))
            {
                var paren = open + call.Index + call.Length - 1;
                var end = Matching(masked, paren);
                if (end < 0) continue;
                var args = SplitTopLevel(masked[(paren + 1)..end]);
                var sql = args[0].Trim();
                if (sql.Length == 0) continue;
                // A second argument carries the parameters (SysRunSQLManager.executeUpdate(sql,
                // params)): the values are bound, and the text built here holds only AOT names.
                if (args.Count > 1) continue;

                string? how = Built(sql);
                if (how is null && Regex.IsMatch(sql, @"^[A-Za-z_]\w*$"))
                {
                    // A local: judge what this method assigns to it before the call.
                    var name = Regex.Escape(sql);
                    var before = masked[open..paren];
                    foreach (Match a in Regex.Matches(before, $@"(?<![\w.]){name}\s*(\+?=)(?!=)([^;]*);", RegexOptions.IgnoreCase))
                    {
                        var value = a.Groups[2].Value.Trim();
                        how = a.Groups[1].Value == "+=" && !IsLiteral(value) ? "+=" : Built(value);
                        if (how is not null) break;
                    }
                }
                if (how is null) continue;

                var line = LineNumber(masked, open + call.Index);
                var excerpt = line - 1 < lines.Length ? lines[line - 1].Trim() : call.Value;
                Report(violations, line, excerpt.Length > 120 ? excerpt[..120] : excerpt, call.Groups[1].Value, how);
            }
        }
    }

    private static void Report(List<XppViolation> violations, int line, string excerpt, string method, string how)
        => violations.Add(new XppViolation(Rule, "warning", line, excerpt,
            $"The SQL text passed to {method} is built with {how} from values that are not literals, and the " +
            "statement runs exactly as written: a value that can come from a user is a SQL injection. Pass the " +
            $"values as parameters ({method}WithParameters with a Map of name to value), or prove the parts are " +
            "names from the AOT (tableId2Name, SqlDictionary) and say so in a comment."));

    /// <summary>How <paramref name="expr"/> is built from a non-literal, or null when it is not.</summary>
    private static string? Built(string expr)
    {
        var e = expr.Trim();
        var fmt = Regex.Match(e, @"^strFmt\s*\(", RegexOptions.IgnoreCase);
        if (fmt.Success)
        {
            var end = Matching(e, fmt.Length - 1);
            if (end < 0) return null;
            var args = SplitTopLevel(e[fmt.Length..end]);
            return args.Skip(1).Any(a => !IsLiteral(a)) ? "strFmt" : null;
        }
        var parts = SplitTopLevel(e, '+');
        return parts.Count > 1 && parts.Any(p => !IsLiteral(p)) ? "+" : null;
    }

    /// <summary>A string or number literal, or a macro (a compile-time value).</summary>
    private static bool IsLiteral(string part)
    {
        var p = part.Trim();
        return Regex.IsMatch(p, @"^(?:@?""[^""]*""|@?'[^']*'|-?\d+(?:\.\d+)?|#\w+)$");
    }

    /// <summary>Method bodies (or the whole text when there are none), as (open, close) offsets.</summary>
    internal static List<(int Open, int Close)> Bodies(string masked)
    {
        var bodies = new List<(int, int)>();
        var depth = 0;
        var inAt = -1;
        var open = 0;
        for (var i = 0; i < masked.Length; i++)
        {
            if (masked[i] == '{')
            {
                if (inAt < 0)
                {
                    var hs = masked.LastIndexOfAny([';', '{', '}'], Math.Max(0, i - 1)) + 1;
                    var header = i > 0 ? masked[hs..i].TrimEnd() : "";
                    if (header.EndsWith(')') && !Regex.IsMatch(header,
                            @"^\s*(?:if|while|for|switch|catch|using|changecompany|else)\b", RegexOptions.IgnoreCase))
                    {
                        inAt = depth;
                        open = i;
                    }
                }
                depth++;
            }
            else if (masked[i] == '}')
            {
                depth--;
                if (depth < 0) break;
                if (inAt >= 0 && depth == inAt)
                {
                    bodies.Add((open, i));
                    inAt = -1;
                }
            }
        }
        if (bodies.Count == 0) bodies.Add((0, masked.Length));
        return bodies;
    }

    internal static int Matching(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string text, char separator = ',')
    {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' or '[') depth++;
            else if (text[i] is ')' or ']') depth--;
            else if (text[i] == separator && depth == 0)
            {
                parts.Add(text[from..i]);
                from = i + 1;
            }
        }
        parts.Add(text[from..]);
        return parts;
    }

    internal static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
