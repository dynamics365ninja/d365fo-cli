using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// Lint rules that read the AOT files of a model rather than the index, for facts the index does
/// not keep: a mistake a hand edit, a merge or another tool makes and the generators never write.
/// </summary>
public static partial class AotFileLint
{
    /// <summary>
    /// <c>interface-method-no-body</c>: an interface method declared C#-style,
    /// <c>void m(str _a);</c>, with no braces. xppc stops with "'{' expected" and the errors that
    /// follow on implementors and callers point away from the cause.
    /// </summary>
    public static IReadOnlyList<LintHit> InterfaceMethodsWithoutBody(IEnumerable<(string Model, string ModelDir)> models)
    {
        var hits = new List<LintHit>();
        foreach (var (model, dir) in models)
        {
            var folder = Path.Combine(dir, "AxClass");
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
            {
                string text;
                try { text = File.ReadAllText(file); }
                catch { continue; }
                // Cheap pre-filter: only a file that mentions the keyword can declare an interface.
                if (text.IndexOf("interface", StringComparison.OrdinalIgnoreCase) < 0) continue;
                XElement root;
                try { root = XElement.Parse(text); }
                catch { continue; }
                var source = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode");
                var declaration = source?.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration")?.Value;
                if (declaration is null || !IsInterfaceDeclaration(declaration)) continue;
                var className = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value
                                ?? Path.GetFileNameWithoutExtension(file);
                var methods = source!.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods")?.Elements() ?? [];
                foreach (var method in methods)
                {
                    var body = method.Elements().FirstOrDefault(e => e.Name.LocalName == "Source")?.Value;
                    if (body is null || HasBody(body)) continue;
                    var methodName = method.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value ?? "?";
                    hits.Add(new LintHit(className, model,
                        $"{methodName}: an interface method needs an empty body, `public void {methodName}(…) {{ }}`, "
                        + "not a semicolon. xppc stops with \"'{' expected\" and reports misleading errors on implementors and callers."));
                }
            }
        }
        return hits;
    }

    /// <summary>True when the declaration (comments and string literals aside) declares an interface.</summary>
    public static bool IsInterfaceDeclaration(string declaration)
        => InterfaceKeyword().IsMatch(StripCommentsAndStrings(declaration));

    /// <summary>True when the method source, comments and string literals aside, has a brace-delimited body.</summary>
    public static bool HasBody(string methodSource) => StripCommentsAndStrings(methodSource).Contains('{');

    private static string StripCommentsAndStrings(string source) => CommentsAndStrings().Replace(source, " ");

    // One pass, left to right, so that "//" inside a string is not a comment and a quote inside a
    // comment does not open a string.
    [GeneratedRegex(@"//[^\n]*|/\*.*?\*/|""(?:[^""\\\r\n]|\\.)*""|'(?:[^'\\\r\n]|\\.)*'", RegexOptions.Singleline)]
    private static partial Regex CommentsAndStrings();

    [GeneratedRegex(@"\binterface\s+\w+", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceKeyword();
}
