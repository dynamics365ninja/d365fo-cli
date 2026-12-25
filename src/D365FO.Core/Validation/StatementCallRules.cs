using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// STM001 — a statement that calls a method on a field or property: <c>order.Items.Add(item);</c>.
/// </summary>
/// <remarks>
/// <para>
/// Compile probes (xppc 7.0.8199.32, December 2026). As a statement, <c>a.b.c(…);</c> fails with
/// "Invalid token '('", whatever the types are: a .NET property, a member variable of the class
/// (<c>this.list.addEnd(1);</c>), and after a call (<c>this.me().list.addEnd(1);</c>). The parser
/// reads the dotted name as a type there. The same call inside an expression compiles:
/// <c>x = a.b.c();</c>, <c>if (a.b.c())</c>, <c>f(a.b.c())</c>. So do <c>a.b().c();</c> and
/// <c>System.IO.File::Delete(…);</c>, which have no field in front of the call.
/// </para>
/// </remarks>
public static class StatementCallRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "STM001";

    /// <summary>Appends STM001 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        var text = OperatorCompileRules.BlankMacros(masked);
        foreach (Match m in Regex.Matches(text, @"(?<![\w.:#])[A-Za-z_]\w*(?=\s*(?:\.|::|\())"))
        {
            if (FieldBeforeCall(text, m.Index + m.Length) is not { } call || !StartsStatement(text, m.Index)) continue;
            var line = OperatorCompileRules.LineNumber(text, m.Index);
            var target = Regex.Replace(text[m.Index..call.FieldEnd], @"\s+", "");
            violations.Add(new XppViolation(Rule, "error", line, OperatorCompileRules.Excerpt(lines, line),
                $"X++ does not allow this call as a statement (xppc: \"Invalid token '('\"): \"{target}\" ends in a field or " +
                $"property. Put it in a local variable first: \"var target = {target};\", then \"target.{call.Method}(…);\"."));
        }
    }

    /// <summary>The first call in the dotted chain that has a field in front of it, or null.</summary>
    private static (int FieldEnd, string Method)? FieldBeforeCall(string text, int at)
    {
        var afterField = false;
        while (true)
        {
            var next = OperatorCompileRules.NextNonWs(text, at);
            if (next < 0) return null;
            if (text[next] == '(')
            {
                // Of the name the walk starts at, or of the method that ends the last link.
                if ((at = CloseParen(text, next) + 1) == 0) return null;
                afterField = false;
                continue;
            }
            var isStatic = text[next] == ':' && next + 1 < text.Length && text[next + 1] == ':';
            if (text[next] != '.' && !isStatic) return null;
            var name = Regex.Match(text[(next + (isStatic ? 2 : 1))..Math.Min(text.Length, next + 300)], @"^\s*([A-Za-z_]\w*)");
            if (!name.Success) return null;
            var end = next + (isStatic ? 2 : 1) + name.Length;
            var open = OperatorCompileRules.NextNonWs(text, end);
            if (open >= 0 && text[open] == '(')
            {
                if (afterField && !isStatic) return (next, name.Groups[1].Value);
                at = end;
                continue;
            }
            // `System.IO.File::Delete()`: what stands in front of `::` is a type, not a field.
            afterField = !isStatic;
            at = end;
        }
    }

    private static int CloseParen(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static bool StartsStatement(string text, int at)
    {
        var before = OperatorCompileRules.PrevNonWs(text, at - 1);
        if (before < 0) return true;
        switch (text[before])
        {
            case '{' or '}':
                return true;
            case ';':
                return OperatorCompileRules.EnclosingParen(text, at) < 0;   // not a clause of a for header
            case ':':
                var from = text.LastIndexOfAny([';', '{', '}'], before) + 1;
                return Regex.IsMatch(text[from..before], @"^\s*(?:case\b|default\s*$)", RegexOptions.IgnoreCase);
            case ')':
                var open = OperatorCompileRules.EnclosingParen(text, before);
                return open >= 0 && OperatorCompileRules.PrecedingWordIs(text, OperatorCompileRules.PrevNonWs(text, open - 1),
                    "if", "while", "for", "catch", "using", "changecompany");
            default:
                return OperatorCompileRules.PrecedingWordIs(text, before, "else", "do", "try", "finally");
        }
    }
}
