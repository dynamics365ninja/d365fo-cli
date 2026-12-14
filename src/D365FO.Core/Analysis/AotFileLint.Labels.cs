using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: a method-level suppression that hides every unknown label of the method.</summary>
    public const string SuppressUnknownLabel = "suppress-unknown-label";

    // The AOT folders whose files carry X++ methods.
    private static readonly string[] LabelMethodFolders = ["AxClass", "AxTable", "AxForm", "AxMap", "AxView", "AxDataEntityView"];

    /// <summary>
    /// <c>suppress-unknown-label</c>: a method carrying <c>[SuppressBPWarning('BPErrorUnknownLabel', …)]</c>
    /// or <c>[SuppressBPWarning('BPUnusedStrFmtArgument', …)]</c> that also uses a label that does not
    /// resolve, or a label of its own model's label file. The attribute is right for a label of
    /// another package, which xppbp cannot read, and such a method is not reported. But it hides
    /// every unknown label of the method, so a label of the model's own that was never created
    /// builds clean and users see the raw label id. A missing label passed to <c>strFmt</c> shows up
    /// as <c>BPUnusedStrFmtArgument</c>, which is why that moniker is counted too.
    /// </summary>
    /// <param name="models">The model folders to read.</param>
    /// <param name="labelExists">
    /// Whether a label resolves in the index: the label file id (null for a legacy <c>@SYS123</c>
    /// token) and the key or token.
    /// </param>
    public static IReadOnlyList<LintHit> SuppressedUnknownLabels(
        IEnumerable<(string Model, string ModelDir)> models, Func<string?, string, bool> labelExists)
    {
        var hits = new List<LintHit>();
        var known = new Dictionary<(string?, string), bool>();
        bool Exists(string? file, string key)
        {
            var k = (file?.ToLowerInvariant(), key.ToLowerInvariant());
            if (!known.TryGetValue(k, out var found)) known[k] = found = labelExists(file, key);
            return found;
        }

        foreach (var (model, dir) in models)
        {
            var ownFiles = ModelLabelFiles(dir);
            foreach (var folderName in LabelMethodFolders)
            {
                var folder = Path.Combine(dir, folderName);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
                {
                    string text;
                    try { text = File.ReadAllText(file); }
                    catch { continue; }
                    // Cheap pre-filter: only a file that names the attribute can carry it.
                    if (text.IndexOf("SuppressBPWarning", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    XElement root;
                    try { root = XElement.Parse(text); }
                    catch { continue; }
                    var objectName = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim()
                                     ?? Path.GetFileNameWithoutExtension(file);
                    foreach (var method in root.Descendants().Where(e => e.Name.LocalName == "Method"))
                    {
                        var source = method.Elements().FirstOrDefault(e => e.Name.LocalName == "Source")?.Value;
                        if (source is null || LabelSuppression(source) is not { } moniker) continue;
                        if (SuppressionDetail(moniker, LabelsIn(source), ownFiles, Exists) is not { } detail) continue;
                        hits.Add(new LintHit($"{objectName}::{LabelOwnerPath(method)}", model, detail));
                    }
                }
            }
        }
        return hits;
    }

    /// <summary>
    /// The moniker of a method-level <c>SuppressBPWarning</c> attribute that hides unknown labels
    /// (<c>BPErrorUnknownLabel</c> or <c>BPUnusedStrFmtArgument</c>), or null when the method has none.
    /// Only the attributes before the method's signature count: one in a comment or a string does not.
    /// </summary>
    public static string? LabelSuppression(string methodSource)
    {
        var code = StripLabelComments(methodSource);
        var brace = code.IndexOf('{');
        var head = brace < 0 ? code : code[..brace];
        var m = LabelSuppressionAttribute().Match(head);
        return m.Success ? m.Groups["moniker"].Value : null;
    }

    /// <summary>The label tokens in the string literals of <paramref name="methodSource"/>, each once, in order.</summary>
    public static IReadOnlyList<string> LabelsIn(string methodSource)
    {
        var code = StripLabelComments(methodSource);
        // The attribute's own arguments are not labels the method shows.
        code = LabelSuppressionAttribute().Replace(code, " ");
        return LabelToken().Matches(code).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// What to say about one suppressing method, or null when every label it uses comes from
    /// another label file and resolves: that is the use the attribute is meant for.
    /// </summary>
    private static string? SuppressionDetail(
        string moniker, IReadOnlyList<string> labels, IReadOnlySet<string> ownFiles, Func<string?, string, bool> exists)
    {
        var missing = new List<string>();
        var own = new List<string>();
        var other = new List<string>();
        foreach (var label in labels)
        {
            var colon = label.IndexOf(':');
            string? file = colon > 0 ? label[1..colon] : null;
            var key = colon > 0 ? label[(colon + 1)..] : label;
            if (!exists(file, key)) missing.Add(label);
            else if (file is not null && ownFiles.Contains(file)) own.Add(label);
            else other.Add(label);
        }
        if (missing.Count == 0 && own.Count == 0) return null;

        var parts = new List<string>
        {
            $"[SuppressBPWarning('{moniker}', …)] hides every unknown label of the method, including one of its own model "
            + "that does not exist, and users then see the raw label id.",
        };
        if (missing.Count > 0) parts.Add($"Do not resolve in the index: {string.Join(", ", missing)}.");
        if (own.Count > 0) parts.Add($"Of the model's own label file, which the build can check: {string.Join(", ", own)}.");
        if (other.Count > 0) parts.Add($"Of another label file, which the suppression is meant for: {string.Join(", ", other)}.");
        parts.Add(missing.Count > 0
            ? "Create the missing label, or remove the attribute and suppress only the other package's label in the model's "
              + "best practice suppressions (Edit Best Practice Suppressions in Visual Studio), naming the label."
            : "Remove the attribute, or suppress only the other package's label in the model's best practice suppressions "
              + "(Edit Best Practice Suppressions in Visual Studio), naming the label.");
        return string.Join(" ", parts);
    }

    /// <summary>The label file ids of a model, read from its <c>AxLabelFile</c> folder (<c>Fleet_en-US.xml</c> → Fleet).</summary>
    private static IReadOnlySet<string> ModelLabelFiles(string modelDir)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folder = Path.Combine(modelDir, "AxLabelFile");
        if (!Directory.Exists(folder)) return ids;
        foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith("AxLabelFile_", StringComparison.OrdinalIgnoreCase)) name = name["AxLabelFile_".Length..];
            var underscore = name.LastIndexOf('_');
            ids.Add(underscore > 0 ? name[..underscore] : name);
        }
        return ids;
    }

    /// <summary>A method's name with the controls or data sources that hold it on a form, or just its name.</summary>
    private static string LabelOwnerPath(XElement method)
    {
        string NameOf(XElement e) => e.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value.Trim() ?? "";
        var parts = new List<string> { NameOf(method) };
        for (var e = method.Parent; e?.Parent?.Parent is not null; e = e.Parent)
        {
            if (e.Name.LocalName is "Methods" or "Controls" or "DataSources" or "Fields" or "SourceCode") continue;
            if (NameOf(e) is { Length: > 0 } name) parts.Insert(0, name);
        }
        return string.Join('.', parts);
    }

    private static string StripLabelComments(string source)
        => LabelComments().Replace(source, m => m.Groups[1].Success ? m.Value : " ");

    // Comments only: the labels live in the strings. A string is matched first so that "//" in one
    // does not start a comment.
    [GeneratedRegex(@"(""(?:[^""\\\r\n]|\\.)*""|'(?:[^'\\\r\n]|\\.)*')|//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex LabelComments();

    [GeneratedRegex(@"SuppressBPWarning\s*\(\s*[""'](?<moniker>BPErrorUnknownLabel|BPUnusedStrFmtArgument)[""'][^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex LabelSuppressionAttribute();

    // @File:Key (a label file id and a key) or a legacy @SYS12345 token.
    [GeneratedRegex(@"@(?:[A-Za-z_]\w*:[A-Za-z_][\w.]*|[A-Z]{2,4}\d+)\b")]
    private static partial Regex LabelToken();
}
