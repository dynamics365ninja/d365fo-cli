using System.Xml.Linq;
using D365FO.Core.Metadata;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Holds <see cref="FormControlModifications"/> to the control modifications in the form extensions
/// Microsoft ships. Inert unless <c>D365FO_PACKAGES_PATH</c> points at an installation.
/// </summary>
public class FormControlModificationsAotTests
{
    [Fact]
    public void Every_shipped_control_modification_is_one_the_rule_allows()
    {
        var root = Environment.GetEnvironmentVariable("D365FO_PACKAGES_PATH");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;

        var folders = Directory.EnumerateDirectories(root)
            .Where(ShippedAot.IsMicrosoftPackage)
            .SelectMany(Directory.EnumerateDirectories)
            .ToList();
        var forms = folders.Select(f => Path.Combine(f, "AxForm")).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.xml"))
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var checkedCount = 0;
        var refused = new List<string>();
        foreach (var file in folders.Select(f => Path.Combine(f, "AxFormExtension")).Where(Directory.Exists)
                     .SelectMany(d => Directory.EnumerateFiles(d, "*.xml")))
        {
            var modifications = XDocument.Load(file).Root!.Elements()
                .Where(e => e.Name.LocalName == "ControlModifications").Elements().ToList();
            if (modifications.Count == 0
                || !forms.TryGetValue(Path.GetFileName(file).Split('.')[0], out var form)) continue;

            var types = XDocument.Load(form).Descendants("AxFormControl")
                .GroupBy(c => (string?)c.Element("Name") ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key,
                    g => g.First().Attribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance"))?.Value ?? "AxFormControl",
                    StringComparer.OrdinalIgnoreCase);
            foreach (var modification in modifications)
            {
                // A control of another extension, or one a field group brings in, is not on the form.
                if (!types.TryGetValue((string?)modification.Element("Name") ?? "", out var type)) continue;
                foreach (var property in modification.Descendants("AxPropertyModification").Select(p => (string)p.Element("Name")!))
                {
                    checkedCount++;
                    if (!FormControlModifications.Merges(type, property))
                        refused.Add($"{Path.GetFileName(file)}: {type}.{property}");
                }
            }
        }

        Assert.True(refused.Count == 0, string.Join("\n", refused));
        Assert.True(checkedCount > 100, $"only {checkedCount} modifications were checked");
    }
}
