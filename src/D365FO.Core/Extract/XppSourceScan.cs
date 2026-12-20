namespace D365FO.Core.Extract;

/// <summary>
/// Small structural helpers for the extract-time lint heuristics: a mask that blanks comments
/// and string literals without moving any offset, and brace matching on the masked text.
/// </summary>
/// <remarks>
/// The heuristics used to search the raw text for substrings, so <c>try</c> matched
/// <c>Country</c> and <c>retry</c>, and a call in a <c>/* … */</c> block or a single-quoted
/// string counted as code. Reading keywords and blocks from a masked copy fixes that without a
/// full X++ parser.
/// </remarks>
internal static class XppSourceScan
{
    /// <summary>
    /// <paramref name="source"/> with every comment (<c>//</c>, <c>/* */</c>) and every string
    /// literal (<c>"…"</c>, <c>'…'</c>, <c>@"…"</c>) replaced by spaces. Line breaks are kept and
    /// the length is unchanged, so an offset in the mask is the same offset in the source.
    /// </summary>
    public static string Mask(string source)
    {
        var chars = source.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var c = chars[i];
            var next = i + 1 < chars.Length ? chars[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < chars.Length && chars[i] != '\n') Blank(chars, i++);
            }
            else if (c == '/' && next == '*')
            {
                Blank(chars, i++);
                Blank(chars, i++);
                while (i < chars.Length && !(chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')) Blank(chars, i++);
                if (i < chars.Length) { Blank(chars, i++); Blank(chars, i++); }
            }
            else if (c == '@' && next == '"')
            {
                // Verbatim string: no escapes, "" is a quote.
                Blank(chars, i++);
                Blank(chars, i++);
                while (i < chars.Length)
                {
                    if (chars[i] == '"')
                    {
                        if (i + 1 < chars.Length && chars[i + 1] == '"') { Blank(chars, i++); Blank(chars, i++); continue; }
                        Blank(chars, i++);
                        break;
                    }
                    Blank(chars, i++);
                }
            }
            else if (c is '"' or '\'')
            {
                var quote = c;
                Blank(chars, i++);
                while (i < chars.Length && chars[i] != quote && chars[i] != '\n')
                {
                    if (chars[i] == '\\' && i + 1 < chars.Length && chars[i + 1] != '\n') Blank(chars, i++);
                    Blank(chars, i++);
                }
                if (i < chars.Length && chars[i] == quote) Blank(chars, i++);
            }
            else
            {
                i++;
            }
        }
        return new string(chars);
    }

    private static void Blank(char[] chars, int i)
    {
        if (chars[i] is not '\n' and not '\r') chars[i] = ' ';
    }

    /// <summary>
    /// The index of the bracket that closes the one at <paramref name="open"/> (<c>{</c> or
    /// <c>(</c>) in masked text, or -1 when it is not closed.
    /// </summary>
    public static int MatchClose(string masked, int open)
    {
        var o = masked[open];
        var c = o == '{' ? '}' : o == '(' ? ')' : o == '[' ? ']' : '\0';
        if (c == '\0') return -1;
        var depth = 0;
        for (var i = open; i < masked.Length; i++)
        {
            if (masked[i] == o) depth++;
            else if (masked[i] == c && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// The span of the statement or block that starts at the first character at or after
    /// <paramref name="from"/> outside parentheses: a <c>{ … }</c> block up to its brace, or a
    /// single statement up to its <c>;</c>. A loop header is passed whole, so the parenthesised
    /// condition of <c>while (…)</c> or <c>for (…)</c> is stepped over.
    /// </summary>
    public static (int Start, int End) BodyAfter(string masked, int from)
    {
        var depth = 0;
        for (var i = from; i < masked.Length; i++)
        {
            var ch = masked[i];
            if (ch == '(') depth++;
            else if (ch == ')') depth--;
            else if (depth == 0 && ch == '{')
            {
                var end = MatchClose(masked, i);
                return (i, end < 0 ? masked.Length - 1 : end);
            }
            else if (depth == 0 && ch == ';') return (from, i);
        }
        return (from, masked.Length - 1);
    }

    private static readonly System.Text.RegularExpressions.Regex LoopRx = new(
        @"\b(?:while|for|do)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The body span of every <c>while</c>, <c>while select</c>, <c>for</c> and <c>do</c> loop in
    /// <paramref name="masked"/>. The <c>while (…);</c> that closes a <c>do</c> loop yields an
    /// empty statement span, which contains no code.
    /// </summary>
    public static IReadOnlyList<(int Keyword, int Start, int End)> LoopBodies(string masked)
    {
        var loops = new List<(int, int, int)>();
        foreach (System.Text.RegularExpressions.Match m in LoopRx.Matches(masked))
        {
            var (start, end) = BodyAfter(masked, m.Index + m.Length);
            loops.Add((m.Index, start, end));
        }
        return loops;
    }

    /// <summary>
    /// Whether <paramref name="index"/> lies after the keyword of a loop in
    /// <paramref name="loops"/> and up to the end of its body. Measuring from the keyword keeps
    /// a body that is itself a loop (<c>while (…) while select t { … }</c>) inside the outer one.
    /// </summary>
    public static bool InsideLoop(IReadOnlyList<(int Keyword, int Start, int End)> loops, int index)
    {
        foreach (var (keyword, _, end) in loops)
        {
            if (index > keyword && index <= end) return true;
        }
        return false;
    }
}
