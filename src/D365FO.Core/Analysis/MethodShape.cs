using System.Text;
using System.Text.RegularExpressions;
using D365FO.Core.Validation;

namespace D365FO.Core.Analysis;

/// <summary>One parameter of a method: its type, name and default value (null when it has none).</summary>
public sealed record MethodParameter(
    [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type,
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("default")] string? Default);

/// <summary>
/// A method's declaration read from its source: the whole signature on one line, its access,
/// <c>static</c>, return type and parameters, and the flights and features its body checks.
/// </summary>
/// <remarks>
/// The index keeps a signature line, and framework methods put one parameter on each line, so
/// <c>get class --brief</c> gave <c>TaxAmountCur taxCalcWithoutSource(TaxGroup _taxGroup,</c> for a
/// method with twelve parameters. Reading the declaration up to its closing parenthesis gives
/// all of them. A method that declares no access modifier is public, as X++ treats it.
/// </remarks>
public sealed record MethodShape(
    string Name,
    string Signature,
    string Access,
    bool Static,
    string ReturnType,
    IReadOnlyList<MethodParameter> Parameters,
    IReadOnlyList<string> Flights,
    IReadOnlyList<string> Features)
{
    private static readonly string[] AccessModifiers = ["public", "protected", "private", "internal"];

    private static readonly Regex FlightCheck = new(
        @"\b(\w+)\s*::\s*instance\s*\(\s*\)\s*\.\s*isEnabled\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FeatureCheck = new(
        @"\bisFeatureEnabled\s*\(\s*(?:classNum\s*\(\s*)?(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The access modifier a declaration's modifiers give, <c>public</c> when it has none.</summary>
    public static string AccessOf(IEnumerable<string> modifiers)
        => modifiers.Select(m => m.ToLowerInvariant()).FirstOrDefault(AccessModifiers.Contains) ?? "public";

    /// <summary>
    /// The access modifier of a one-line signature such as the index keeps
    /// (<c>internal static void run()</c>), <c>public</c> when it has none.
    /// </summary>
    public static string AccessOf(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return "public";
        var paren = signature.IndexOf('(');
        var head = paren < 0 ? signature : signature[..paren];
        return AccessOf(head.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The shape of <paramref name="name"/> declared in <paramref name="source"/>, or null when no declaration can be read.</summary>
    public static MethodShape? FromSource(string name, string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(name)) return null;
        var masked = XppLexer.Mask(source);
        var pattern = new Regex(
            $@"(?<![\w.:])(?:(?<mod>(?:{XppDeclaration.ModifierPattern}))\s+)*(?<ret>[A-Za-z_]\w*(?:\s*\[\s*\])?)\s+(?<name>{Regex.Escape(name)})\s*\(",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (Match m in pattern.Matches(masked))
        {
            var ret = m.Groups["ret"].Value;
            // `next name(`, `return name(` and `new name(` are calls, not declarations.
            if (ret.Equals("next", StringComparison.OrdinalIgnoreCase) || ret.Equals("new", StringComparison.OrdinalIgnoreCase)
                || ret.Equals("return", StringComparison.OrdinalIgnoreCase)) continue;

            var open = m.Index + m.Length - 1;
            var close = ClosingParen(masked, open);
            if (close < 0) return null;

            var modifiers = m.Groups["mod"].Captures.Select(c => c.Value.ToLowerInvariant()).ToList();
            var parameters = ReadParameters(source, masked, open, close);
            if (parameters is null) return null;
            var bodyStart = masked.IndexOf('{', close);
            var body = bodyStart < 0 ? "" : masked[bodyStart..];
            return new MethodShape(
                m.Groups["name"].Value,
                Text(source, masked, m.Index, close + 1),
                AccessOf(modifiers),
                modifiers.Contains("static"),
                Regex.Replace(ret, @"\s+", ""),
                parameters,
                Distinct(FlightCheck.Matches(body)),
                Distinct(FeatureCheck.Matches(body)));
        }
        return null;
    }

    private static IReadOnlyList<string> Distinct(MatchCollection matches)
        => matches.Select(x => x.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static int ClosingParen(string masked, int open)
    {
        var depth = 0;
        for (var i = open; i < masked.Length; i++)
        {
            if (masked[i] is '(' or '[') depth++;
            else if (masked[i] is ')' or ']' && --depth == 0) return i;
        }
        return -1;
    }

    private static List<MethodParameter>? ReadParameters(string source, string masked, int open, int close)
    {
        var result = new List<MethodParameter>();
        var depth = 0;
        var start = open + 1;
        for (var i = open + 1; i <= close; i++)
        {
            var ch = masked[i];
            if (i < close && ch is '(' or '[') { depth++; continue; }
            if (i < close && ch is ')' or ']') { depth--; continue; }
            if (i < close && !(ch == ',' && depth == 0)) continue;

            var equals = -1;
            for (var j = start; j < i; j++)
                if (masked[j] == '=') { equals = j; break; }
            var declared = Text(source, masked, start, equals < 0 ? i : equals);
            if (declared.Length > 0)
            {
                var p = Regex.Match(declared, @"^(?<type>[A-Za-z_][\w.]*(?:\s+\d+)?)\s+(?<name>[A-Za-z_]\w*)(?:\s*\[[^\]]*\])?$");
                if (!p.Success) return null;
                result.Add(new MethodParameter(p.Groups["type"].Value, p.Groups["name"].Value,
                    equals < 0 ? null : Text(source, masked, equals + 1, i)));
            }
            start = i + 1;
        }
        return result;
    }

    /// <summary>
    /// <paramref name="source"/> from <paramref name="from"/> to <paramref name="to"/> on one line:
    /// comments dropped (the masked copy keeps their delimiters and blanks a string's content, so a
    /// <c>//</c> in it is always a comment) and every run of whitespace made one space.
    /// </summary>
    private static string Text(string source, string masked, int from, int to)
    {
        var sb = new StringBuilder();
        for (var i = from; i < to; i++)
        {
            if (masked[i] == '/' && i + 1 < to && masked[i + 1] == '/')
            {
                while (i < to && masked[i] != '\n') i++;
                sb.Append(' ');
                continue;
            }
            if (masked[i] == '/' && i + 1 < to && masked[i + 1] == '*')
            {
                var end = masked.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 || end + 1 >= to ? to : end + 1;
                sb.Append(' ');
                continue;
            }
            sb.Append(char.IsWhiteSpace(source[i]) ? ' ' : source[i]);
        }
        var text = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return Regex.Replace(text, @"\s*([(),\[\]])\s*", m => m.Groups[1].Value switch { "," => ", ", var c => c })
            .Replace("( ", "(").Trim();
    }
}
