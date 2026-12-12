using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The choices <c>generate entity</c> makes when the caller does not: the staging table's name,
/// and what an <c>--overwrite</c> is about to drop.
/// </summary>
public static class EntityDefaults
{
    /// <summary>
    /// The staging table name for <paramref name="entityName"/>: <c>&lt;Entity&gt;Staging</c>, unless the
    /// model's existing entities clearly name theirs without the <c>Entity</c> suffix
    /// (<c>ConJournalTableEntity</c> → <c>ConJournalTableStaging</c>).
    /// </summary>
    /// <param name="entityName">The new entity.</param>
    /// <param name="existing">The model's entities and their staging tables.</param>
    /// <returns>The name, and where it came from: <c>default</c> or <c>model-pattern</c>.</returns>
    public static (string Name, string Source) StagingTableName(string entityName, IEnumerable<(string Entity, string? Staging)> existing)
    {
        var withSuffix = entityName + "Staging";
        if (!entityName.EndsWith("Entity", StringComparison.OrdinalIgnoreCase) || entityName.Length == "Entity".Length)
            return (withSuffix, "default");

        int kept = 0, dropped = 0;
        foreach (var (entity, staging) in existing)
        {
            if (string.IsNullOrWhiteSpace(staging) || !entity.EndsWith("Entity", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(staging, entity + "Staging", StringComparison.OrdinalIgnoreCase)) kept++;
            else if (string.Equals(staging, entity[..^"Entity".Length] + "Staging", StringComparison.OrdinalIgnoreCase)) dropped++;
        }
        // "Clearly": at least two entities, and more of them than the other way.
        return dropped >= 2 && dropped > kept
            ? (entityName[..^"Entity".Length] + "Staging", "model-pattern")
            : (withSuffix, "default");
    }

    /// <summary>
    /// The fields of the table in <paramref name="tableFile"/> that have <c>AllowEditOnCreate=No</c>.
    /// Empty when the file is missing or cannot be read.
    /// </summary>
    public static IReadOnlyList<string> FieldsNotEditableOnCreate(string? tableFile)
    {
        if (string.IsNullOrWhiteSpace(tableFile) || !File.Exists(tableFile)) return [];
        try
        {
            var fields = XDocument.Load(tableFile).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
            return (fields?.Elements() ?? [])
                .Where(f => string.Equals(f.Elements().FirstOrDefault(e => e.Name.LocalName == "AllowEditOnCreate")?.Value, "No", StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value)
                .OfType<string>()
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// What replacing <paramref name="oldXml"/> with <paramref name="newDoc"/> loses: top-level
    /// properties set before and missing or different now, and methods that are not in the new
    /// document. Empty when nothing is lost or the old file cannot be read.
    /// </summary>
    /// <remarks>
    /// <c>generate entity --overwrite</c>, run to fix one relation, silently dropped a <c>Label</c>
    /// set earlier with <c>modify property</c>. The scaffolder does not know what was added after
    /// it ran, so the caller is told what goes, and can set it again or pass the option.
    /// </remarks>
    public static IReadOnlyList<string> DroppedOnOverwrite(string? oldXml, XDocument newDoc)
    {
        var lost = new List<string>();
        if (string.IsNullOrWhiteSpace(oldXml)) return lost;
        XElement? old;
        try { old = XDocument.Parse(oldXml).Root; }
        catch (System.Xml.XmlException) { return lost; }
        var fresh = newDoc.Root;
        if (old is null || fresh is null) return lost;

        static string? Simple(XElement parent, string name)
        {
            var e = parent.Elements().FirstOrDefault(x => x.Name.LocalName == name);
            return e is null || e.HasElements ? null : e.Value;
        }
        foreach (var e in old.Elements().Where(e => !e.HasElements && !string.IsNullOrWhiteSpace(e.Value)))
        {
            var name = e.Name.LocalName;
            var now = Simple(fresh, name);
            if (now is null) lost.Add($"{name} ({e.Value})");
            else if (!string.Equals(now, e.Value, StringComparison.Ordinal)) lost.Add($"{name} ({e.Value} → {now})");
        }

        static IEnumerable<string> Methods(XElement root) => root.Elements().Where(e => e.Name.LocalName == "SourceCode")
            .Elements().Where(e => e.Name.LocalName == "Methods").Elements()
            .Select(m => m.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value).OfType<string>();
        var kept = Methods(fresh).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lost.AddRange(Methods(old).Where(m => !kept.Contains(m)).Select(m => $"method {m}"));
        return lost;
    }
}
