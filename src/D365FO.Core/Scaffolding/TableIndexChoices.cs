using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// What an <c>AxTable</c> document is keyed and clustered on: its indexes, the alternate key and
/// its fields, and the <c>ClusteredIndex</c>, <c>PrimaryIndex</c> and <c>ReplacementKey</c> it sets
/// (null when unset, which means RecId, SurrogateKey and none).
/// </summary>
public sealed record TableIndexChoices(
    IReadOnlyList<string> Indexes,
    string? AlternateKey,
    IReadOnlyList<string> AlternateKeyFields,
    string? Clustered,
    string? PrimaryIndex,
    string? ReplacementKey)
{
    /// <summary>Read the choices from <paramref name="tableDoc"/>.</summary>
    public static TableIndexChoices Of(XDocument tableDoc)
    {
        var root = tableDoc.Root;
        static string? Child(XElement? e, string name)
        {
            var v = e?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        var indexes = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Indexes")?.Elements().ToList() ?? [];
        var alternate = indexes.FirstOrDefault(i => Child(i, "AlternateKey") == "Yes");
        return new TableIndexChoices(
            indexes.Select(i => Child(i, "Name")).OfType<string>().ToList(),
            Child(alternate, "Name"),
            (alternate?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields")?.Elements() ?? [])
                .Select(f => Child(f, "DataField")).OfType<string>().ToList(),
            Child(root, "ClusteredIndex"),
            Child(root, "PrimaryIndex"),
            Child(root, "ReplacementKey"));
    }
}
