using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: a metadata property that must name a label and holds plain text.</summary>
    public const string LabelIsText = "label-is-text";

    // The properties xppbp wants a label id in. Text is a form control's caption; elsewhere (an
    // AxReport design's Text) it is not a label property.
    private static readonly HashSet<string> LabelProperties = new(StringComparer.Ordinal) { "Label", "HelpText", "Caption" };

    // AxReport values are RDL expressions (=Labels!@SYS123, =Fields!X.Value), not label ids.
    // Label files and resources hold text by design.
    private static readonly HashSet<string> LabelTextSkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "AxReport", "AxLabelFile", "AxResource",
    };

    /// <summary>
    /// <c>label-is-text</c>: a <c>Label</c>, <c>HelpText</c> or <c>Caption</c> property (and a
    /// form control's <c>Text</c>) whose value is not a label id. xppbp reports it as
    /// <c>BPErrorLabelIsText</c> or <c>BPErrorHelpIsText</c>, and users of another language see
    /// the text untranslated. A value that starts with <c>@</c> (<c>@SYS123</c>,
    /// <c>@Fleet:VehicleId</c>) is a label id, and a label without a letter (<c>-</c>, <c>20</c>)
    /// has nothing to translate: xppbp passes it too, though not in a HelpText. Extension property
    /// modifications are not read.
    /// </summary>
    public static IReadOnlyList<LintHit> LabelPropertiesWithText(IEnumerable<(string Model, string ModelDir)> models)
    {
        var hits = new List<LintHit>();
        foreach (var (model, dir) in models)
        {
            IEnumerable<string> folders;
            try { folders = Directory.EnumerateDirectories(dir, "Ax*").ToList(); }
            catch { continue; }
            foreach (var folder in folders)
            {
                if (LabelTextSkippedFolders.Contains(Path.GetFileName(folder))) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
                {
                    XElement root;
                    try { root = XElement.Load(file); }
                    catch { continue; }
                    var objectName = ElementName(root) ?? Path.GetFileNameWithoutExtension(file);
                    foreach (var property in root.Descendants())
                    {
                        if (property.HasElements || !IsLabelProperty(property)) continue;
                        var value = property.Value.Trim();
                        if (value.Length == 0 || value.StartsWith('@')) continue;
                        var name = property.Name.LocalName;
                        if (name != "HelpText" && !value.Any(char.IsLetter)) continue;
                        var owner = property.Parent is { } parent && parent != root ? ElementName(parent) : null;
                        // xppbp checks the label of an enum, not of its values, the label of a menu, not of its
                        // submenus, and only the help text of a menu item.
                        var checkedByXppbp = name == "HelpText"
                            || !(property.Parent!.Name.LocalName is "AxEnumValue" or "AxMenuElement" || root.Name.LocalName.StartsWith("AxMenuItem", StringComparison.Ordinal));
                        var moniker = !checkedByXppbp ? "" : name == "HelpText" ? " (BPErrorHelpIsText)" : " (BPErrorLabelIsText)";
                        hits.Add(new LintHit(owner is null ? objectName : $"{objectName}.{owner}", model,
                            $"{name} is the text '{ShortValue(value)}', not a label id{moniker}. Create a label "
                            + $"(`d365fo label create`) and set {name} to @<LabelFile>:<Key>, so the text is translated."));
                    }
                }
            }
        }
        return hits;
    }

    private static bool IsLabelProperty(XElement e)
    {
        var name = e.Name.LocalName;
        if (LabelProperties.Contains(name)) return true;
        // A form extension holds the control it adds in FormControl.
        return name == "Text" && e.Parent?.Name.LocalName is "AxFormControl" or "FormControl";
    }

    private static string? ElementName(XElement e)
        => e.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value.Trim() is { Length: > 0 } n ? n : null;

    private static string ShortValue(string value)
    {
        var line = value.ReplaceLineEndings(" ");
        return line.Length > 60 ? line[..60] + "…" : line;
    }
}
