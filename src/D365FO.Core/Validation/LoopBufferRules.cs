using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// SEL019 — inside a <c>while select</c> loop, the loop's buffer assigned to another buffer of
/// the same table: <c>best = custTable;</c>. A table buffer is a reference, so both names now
/// point at the one buffer the loop fetches into. The next fetch overwrites what <c>best</c>
/// seems to hold, and after the loop it holds the last row (or an empty buffer), not the row
/// that was kept.
/// </summary>
/// <remarks>
/// <para>
/// Copy the record instead: <c>best.data(custTable);</c> or <c>buf2Buf(custTable, best);</c>.
/// Shipped code copies a record with <c>x.data(y)</c> about 1,600 times and with
/// <c>buf2Buf</c> about 375 times in ApplicationSuite Foundation; Learn recommends
/// <c>buf2Buf</c> where table inheritance is involved (xRecord.data).
/// </para>
/// <para>
/// A warning: it compiles, and code that reads the alias before the next fetch is correct. Only
/// a plain assignment of the loop buffer to another local declared with the same type counts;
/// <c>x = y.data();</c>, a field assignment and a call are not this pattern.
/// </para>
/// </remarks>
public static class LoopBufferRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "SEL019";

    private static readonly Regex WhileSelect = new(@"\bwhile\s+select\b[^;{]*", RegexOptions.IgnoreCase);

    private static readonly HashSet<string> NotAType = new(StringComparer.OrdinalIgnoreCase)
    {
        "return", "select", "while", "if", "else", "case", "new", "next", "join", "from", "where",
        "in", "like", "exists", "notexists", "outer", "firstonly", "forupdate", "throw", "print",
    };

    /// <summary>Appends SEL019 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        if (!Regex.IsMatch(masked, @"\bwhile\s+select\b", RegexOptions.IgnoreCase)) return;
        var lines = code.Split('\n');
        foreach (var (open, close) in SqlStatementRules.Bodies(masked))
        {
            var method = masked[open..close];
            foreach (Match header in WhileSelect.Matches(method))
            {
                var buffers = XppValidator.SelectBoundBuffers(header.Value);
                if (buffers.Count == 0) continue;
                // Without braces the one statement of the loop is still in the header text
                // (the header runs to the first ';'), so look there.
                var (bodyStart, bodyEnd) = LoopBody(method, header.Index + header.Length);
                if (bodyStart < 0) (bodyStart, bodyEnd) = (header.Index, Math.Min(method.Length, header.Index + header.Length + 1));
                var body = method[bodyStart..bodyEnd];

                foreach (var buffer in buffers)
                {
                    var type = DeclaredType(method, buffer);
                    if (type is null) continue;
                    var assign = new Regex($@"(?<![\w.])([A-Za-z_]\w*)\s*(?<![=!<>])=\s*{Regex.Escape(buffer)}\s*;", RegexOptions.IgnoreCase);
                    foreach (Match a in assign.Matches(body))
                    {
                        var target = a.Groups[1].Value;
                        if (target.Equals(buffer, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.Equals(DeclaredType(method, target), type, StringComparison.OrdinalIgnoreCase)) continue;

                        var line = SqlStatementRules.LineNumber(masked, open + bodyStart + a.Index);
                        var excerpt = line - 1 < lines.Length ? lines[line - 1].Trim() : a.Value;
                        violations.Add(new XppViolation(Rule, "warning", line,
                            excerpt.Length > 120 ? excerpt[..120] : excerpt,
                            $"\"{target} = {buffer};\" keeps a reference to the buffer the while select fetches into, " +
                            $"not a copy of the row: the next fetch overwrites it, and after the loop {target} holds " +
                            $"the last row. To keep the row, copy it: {target}.data({buffer}); or buf2Buf({buffer}, {target}); " +
                            $"If {target} is only read before the next fetch, the alias is safe."));
                    }
                }
            }
        }
    }

    /// <summary>The braced loop body after a header, or (-1, -1) when the loop has no braces.</summary>
    private static (int Start, int End) LoopBody(string text, int afterHeader)
    {
        if (afterHeader >= text.Length || text[afterHeader] != '{') return (-1, -1);
        var depth = 0;
        for (var i = afterHeader; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return (afterHeader + 1, i);
        }
        return (-1, -1);
    }

    /// <summary>The type <paramref name="name"/> is declared with in <paramref name="method"/> (a local or a parameter), or null.</summary>
    private static string? DeclaredType(string method, string name)
    {
        foreach (Match d in Regex.Matches(method,
                     $@"\b([A-Za-z_]\w*)\s+(?:[A-Za-z_]\w*\s*,\s*)*{Regex.Escape(name)}\s*[;,=)]", RegexOptions.IgnoreCase))
        {
            var type = d.Groups[1].Value;
            if (!NotAType.Contains(type)) return type;
        }
        return null;
    }
}
