using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>One indexed object whose XML carries X++ methods.</summary>
    /// <param name="Kind">class | table | form.</param>
    /// <param name="Name">Object name.</param>
    /// <param name="Model">Owning model.</param>
    /// <param name="SourcePath">Its XML file, as stored; null when the index recorded none.</param>
    public sealed record ModelSourceFile(string Kind, string Name, string Model, string? SourcePath);

    /// <summary>
    /// The classes, tables and forms of <paramref name="models"/> with the file each was read
    /// from: the corpus the code analyses read method bodies from, model by model.
    /// </summary>
    /// <param name="models">Model names, case ignored.</param>
    /// <param name="kinds">class, table and/or form; null for all three.</param>
    public IReadOnlyList<ModelSourceFile> ListModelSourceFiles(IEnumerable<string> models, IEnumerable<string>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(models);
        var names = models.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return [];
        var wanted = kinds?.Select(k => k.ToLowerInvariant()).ToHashSet() ?? ["class", "table", "form"];

        var parts = new List<string>();
        if (wanted.Contains("class"))
            parts.Add("SELECT 'class' AS Kind, o.Name AS Name, m.Name AS Model, o.SourcePath FROM Classes o JOIN Models m ON m.ModelId = o.ModelId WHERE m.Name COLLATE NOCASE IN @names");
        if (wanted.Contains("table"))
            parts.Add("SELECT 'table' AS Kind, o.Name AS Name, m.Name AS Model, o.SourcePath FROM Tables o JOIN Models m ON m.ModelId = o.ModelId WHERE m.Name COLLATE NOCASE IN @names");
        if (wanted.Contains("form"))
            parts.Add("SELECT 'form' AS Kind, o.Name AS Name, m.Name AS Model, o.SourcePath FROM Forms o JOIN Models m ON m.ModelId = o.ModelId WHERE m.Name COLLATE NOCASE IN @names");
        if (parts.Count == 0) return [];

        using var conn = OpenReadOnly();
        return conn.Query<ModelSourceFile>(string.Join(" UNION ALL ", parts) + " ORDER BY Model, Kind, Name", new { names }).ToList();
    }
}
