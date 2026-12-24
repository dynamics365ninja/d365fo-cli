using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// OP002 — C operators X++ does not have: <c>%</c> / <c>%=</c>, and <c>++</c> / <c>--</c> used
/// as a value inside an expression.
/// </summary>
/// <remarks>
/// <para>
/// Compile probes (xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
/// </para>
/// <list type="bullet">
///   <item><c>a % b</c> and <c>a %= b</c> fail with "Invalid token '%'". The remainder operator
///   is <c>mod</c> (and integer division <c>div</c>); both compile.</item>
///   <item><c>x = y++</c>, <c>f(y++)</c> and <c>a[i++]</c> fail: in X++ <c>++</c> and
///   <c>--</c> are statements, <c>i++;</c>, and a clause of a <c>for</c> header on its own, not
///   expressions with a value.</item>
/// </list>
/// <para>
/// Macro bodies and comments are skipped: <c>%1</c> is a macro parameter there, and a macro's text is only
/// X++ once it is expanded.
/// </para>
/// </remarks>
public static class OperatorCompileRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "OP002";

    /// <summary>Appends OP002 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        var text = BlankMacros(masked);
        CheckPercent(text, lines, violations);
        CheckIncrementInExpression(text, lines, violations);
    }

    internal static string Excerpt(string[] lines, int line)
    {
        var text = line - 1 < lines.Length ? lines[line - 1].Trim() : "";
        return text.Length > 120 ? text[..120] : text;
    }

    /// <summary>
    /// The masked source with precompiler lines and <c>#localmacro</c> / <c>#macro</c> bodies
    /// blanked, keeping offsets and newlines.
    /// </summary>
    internal static string BlankMacros(string masked)
    {
        var chars = masked.ToCharArray();
        var lines = masked.Split('\n');
        var offset = 0;
        var inMacro = false;
        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            var opens = Regex.IsMatch(trimmed, @"^#(?:localmacro|macro|globalmacro)\b", RegexOptions.IgnoreCase);
            var closes = Regex.IsMatch(trimmed, @"^#endmacro\b", RegexOptions.IgnoreCase);
            if (inMacro || opens || trimmed.StartsWith('#'))
            {
                for (var i = 0; i < line.Length; i++)
                    if (chars[offset + i] != '\r') chars[offset + i] = ' ';
            }
            if (opens) inMacro = true;
            if (closes) inMacro = false;
            offset += line.Length + 1;
        }
        // The masker keeps a comment's delimiters; blank them too, so `// …` on the line before
        // `i++;` does not read as an operand in front of it.
        var text = new string(chars);
        foreach (Match c in Regex.Matches(text, @"//|/\*|\*/"))
        {
            chars[c.Index] = ' ';
            chars[c.Index + 1] = ' ';
        }
        return new string(chars);
    }

    private static void CheckPercent(string text, string[] lines, List<XppViolation> v)
    {
        // `%1` outside a macro is still a macro argument in a #define value; only a % that cannot
        // start one is reported.
        foreach (Match m in Regex.Matches(text, @"%(?!\d)(=?)"))
        {
            var line = LineNumber(text, m.Index);
            var assign = m.Groups[1].Value == "=";
            v.Add(new XppViolation(Rule, "error", line, Excerpt(lines, line),
                assign
                    ? "X++ has no %= operator (xppc: \"Invalid token '%'\"). Write \"x = x mod y;\"."
                    : "X++ has no % operator (xppc: \"Invalid token '%'\"). The remainder is \"a mod b\", and " +
                      "integer division is \"a div b\"."));
        }
    }

    private static void CheckIncrementInExpression(string text, string[] lines, List<XppViolation> v)
    {
        foreach (Match m in Regex.Matches(text, @"\+\+|--"))
        {
            var at = m.Index;
            var after = at + 2;
            // `---` or `+++` is not something this rule can read.
            if ((at > 0 && text[at - 1] is '+' or '-') || (after < text.Length && text[after] is '+' or '-')) continue;

            int operandStart, operandEnd;
            var prevNonWs = PrevNonWs(text, at - 1);
            var nextNonWs = NextNonWs(text, after);
            var identAfter = nextNonWs >= 0 && (char.IsLetter(text[nextNonWs]) || text[nextNonWs] == '_');
            // `if (x) ++i;` — a ')' in front with a name after is a prefix on the name.
            var postfix = prevNonWs >= 0 && IsOperandEnd(text[prevNonWs]) && !(identAfter && text[prevNonWs] == ')');
            if (postfix)
            {
                // postfix: walk back over the operand
                operandEnd = after;
                operandStart = OperandStartBefore(text, prevNonWs);
            }
            else
            {
                // prefix: walk forward over the operand
                var next = NextNonWs(text, after);
                if (next < 0 || !(char.IsLetter(text[next]) || text[next] == '_')) continue;
                operandStart = at;
                operandEnd = OperandEndAfter(text, next);
            }
            if (operandStart < 0 || operandEnd < 0) continue;

            var before = PrevNonWs(text, operandStart - 1);
            var afterAt = NextNonWs(text, operandEnd);
            var prevChar = before < 0 ? ';' : text[before];
            var nextChar = afterAt < 0 ? ';' : text[afterAt];

            if (IsStatement(text, before, prevChar, nextChar, operandStart)) continue;

            var line = LineNumber(text, at);
            v.Add(new XppViolation(Rule, "error", line, Excerpt(lines, line),
                $"In X++ {m.Value} is a statement (\"i{m.Value};\"), not a value: xppc rejects it inside an expression " +
                $"such as \"x = i{m.Value}\" or \"f(i{m.Value})\". Do the {(m.Value == "++" ? "increment" : "decrement")} on " +
                "its own line, before or after the statement that uses the value."));
        }
    }

    private static bool IsStatement(string text, int before, char prevChar, char nextChar, int operandStart)
    {
        var startsStatement = prevChar is ';' or '{' or '}' or ')' || before < 0
            || (prevChar == ':' && (before == 0 || text[before - 1] != ':'))
            || PrecedingWordIs(text, before, "else", "do");
        if (startsStatement && nextChar == ';') return true;

        // A clause of a for header on its own: the iterator `for (…; …; i++)` and the initialiser
        // `for (++i; …)`. No comma: xppc rejects `i++, j++` with "')' expected".
        var paren = EnclosingParen(text, operandStart);
        if (paren < 0 || !PrecedingWordIs(text, PrevNonWs(text, paren - 1), "for")) return false;
        return prevChar is ';' or '(' && nextChar is ')' or ';';
    }

    private static bool IsOperandEnd(char c) => char.IsLetterOrDigit(c) || c is '_' or ']' or ')';

    private static int OperandStartBefore(string text, int end)
    {
        var i = end;
        while (i >= 0)
        {
            var c = text[i];
            if (c is ']' or ')')
            {
                var open = c == ']' ? '[' : '(';
                var depth = 0;
                for (; i >= 0; i--)
                {
                    if (text[i] == c) depth++;
                    else if (text[i] == open && --depth == 0) break;
                }
                if (i < 0) return -1;
                i--;
                continue;
            }
            if (char.IsLetterOrDigit(c) || c is '_' or '.') { i--; continue; }
            break;
        }
        return i + 1;
    }

    private static int OperandEndAfter(string text, int start)
    {
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '[' or '(')
            {
                var close = c == '[' ? ']' : ')';
                var depth = 0;
                for (; i < text.Length; i++)
                {
                    if (text[i] == c) depth++;
                    else if (text[i] == close && --depth == 0) break;
                }
                if (i >= text.Length) return -1;
                i++;
                continue;
            }
            if (char.IsLetterOrDigit(c) || c is '_' or '.') { i++; continue; }
            break;
        }
        return i;
    }

    internal static bool PrecedingWordIs(string text, int end, params string[] words)
    {
        if (end < 0 || !(char.IsLetterOrDigit(text[end]) || text[end] == '_')) return false;
        var s = end;
        while (s > 0 && (char.IsLetterOrDigit(text[s - 1]) || text[s - 1] == '_')) s--;
        var word = text[s..(end + 1)];
        return words.Any(w => w.Equals(word, StringComparison.OrdinalIgnoreCase));
    }

    internal static int EnclosingParen(string text, int at)
    {
        var depth = 0;
        for (var i = at - 1; i >= 0; i--)
        {
            var c = text[i];
            if (c is ';' && depth == 0) continue;
            if (c is '{' or '}') return -1;
            if (c == ')') depth++;
            else if (c == '(')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }

    internal static int PrevNonWs(string text, int i)
    {
        while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
        return i;
    }

    internal static int NextNonWs(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i < text.Length ? i : -1;
    }

    internal static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
