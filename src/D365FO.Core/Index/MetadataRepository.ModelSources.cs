using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>One indexed object whose XML carries X++ methods.</summary>
    /// <param name="Kind">class | table | form | data-entity | view | map | query.</param>
    /// <param name="Name">Object name.</param>
    /// <param name="Model">Owning model.</param>
    /// <param name="SourcePath">Its XML file, as stored; null when the index recorded none.</param>
    public sealed record ModelSourceFile(string Kind, string Name, string Model, string? SourcePath);

    private static readonly (string Kind, string Table)[] SourceTables =
    [
        ("class", "Classes"), ("table", "Tables"), ("form", "Forms"), ("data-entity", "DataEntities"),
        ("view", "Views"), ("map", "Maps"), ("query", "Queries"),
    ];

    /// <summary>
    /// The objects of <paramref name="models"/> whose files carry X++, with the file each was read
    /// from: the corpus the code analyses read method bodies from, model by model.
    /// </summary>
    /// <param name="models">Model names, case ignored.</param>
    /// <param name="kinds">Kinds of <see cref="ModelSourceFile"/> to list; null for all of them.</param>
    public IReadOnlyList<ModelSourceFile> ListModelSourceFiles(IEnumerable<string> models, IEnumerable<string>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(models);
        var names = models.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return [];
        var wanted = kinds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = SourceTables
            .Where(t => wanted is null || wanted.Contains(t.Kind))
            .Select(t => $"SELECT '{t.Kind}' AS Kind, o.Name AS Name, m.Name AS Model, o.SourcePath FROM {t.Table} o "
                         + "JOIN Models m ON m.ModelId = o.ModelId WHERE m.Name COLLATE NOCASE IN @names")
            .ToList();
        if (parts.Count == 0) return [];

        using var conn = OpenReadOnly();
        return conn.Query<ModelSourceFile>(string.Join(" UNION ALL ", parts) + " ORDER BY Model, Kind, Name", new { names }).ToList();
    }
}
