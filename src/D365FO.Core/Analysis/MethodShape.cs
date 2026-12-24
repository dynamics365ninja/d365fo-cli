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

    /// <summary>A type as X++ writes it: a name, or a .NET type with its namespace, generic arguments and <c>[]</c>.</summary>
    private const string TypePattern =
        @"[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^<>(){};]*(?:<[^<>(){};]*>[^<>(){};]*)*>)?(?:\s*\[\s*\])?";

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
            $@"(?<![\w.:])(?:(?<mod>(?:{XppDeclaration.ModifierPattern}))\s+)*(?<ret>{TypePattern})\s+(?<name>{Regex.Escape(name)})\s*\(",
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
                Text(ret, ret, 0, ret.Length),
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
        var inDefault = false;
        for (var i = open + 1; i <= close; i++)
        {
            var ch = masked[i];
            if (i < close && ch is '(' or '[') { depth++; continue; }
            if (i < close && ch is ')' or ']') { depth--; continue; }
            // `<` opens a generic argument list in the type, and is a comparison in a default value.
            if (i < close && !inDefault && ch is '<') { depth++; continue; }
            if (i < close && !inDefault && ch is '>') { depth--; continue; }
            if (ch == '=') inDefault = true;
            if (i < close && !(ch == ',' && depth == 0)) continue;
            inDefault = false;

            var equals = -1;
            for (var j = start; j < i; j++)
                if (masked[j] == '=') { equals = j; break; }
            var declared = Text(source, masked, start, equals < 0 ? i : equals);
            if (declared.Length > 0)
            {
                var p = Regex.Match(declared, $@"^(?<type>{TypePattern}(?:\s+\d+)?)\s*(?<=[\s\]>])(?<name>[A-Za-z_]\w*)(?:\s*\[[^\]]*\])?$");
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
    /// <c>//</c> in it is always a comment), every run of whitespace made one space, and string
    /// literals as written.
    /// </summary>
    private static string Text(string source, string masked, int from, int to)
    {
        var sb = new StringBuilder();
        var literals = new List<string>();
        for (var i = from; i < to; i++)
        {
            if (masked[i] is '\'' or '"' && masked.IndexOf(masked[i], i + 1) is var quote && quote > i && quote < to)
            {
                // A literal is copied as written: the spacing rules below are for the code around it.
                literals.Add(source[i..(quote + 1)]);
                sb.Append('\0');
                i = quote;
                continue;
            }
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
        text = Regex.Replace(text, @"\s*([(),\[\]])\s*", m => m.Groups[1].Value switch { "," => ", ", var c => c })
            .Replace("( ", "(").Trim();
        var next = 0;
        return Regex.Replace(text, "\0", _ => literals[next++]);
    }
}
