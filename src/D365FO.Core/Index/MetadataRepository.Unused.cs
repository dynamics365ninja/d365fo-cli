using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>One method of a class in a model, as indexed.</summary>
    public sealed record ClassMethodRow(string ClassName, string MethodName, string? Signature, bool IsStatic);

    /// <summary>One attribute on a class (MethodName null) or on one of its methods.</summary>
    public sealed record ClassAttributeRow(string ClassName, string? MethodName, string AttributeName);

    /// <summary>Every indexed class with the class it extends (null when none), across all models.</summary>
    public IReadOnlyDictionary<string, string?> ListClassBases()
    {
        using var conn = OpenReadOnly();
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, extends) in conn.Query<(string, string?)>("SELECT Name, ExtendsName FROM Classes"))
            map.TryAdd(name, string.IsNullOrWhiteSpace(extends) ? null : extends);
        return map;
    }

    /// <summary>The file <paramref name="className"/> was read from (case ignored); null when it is not indexed.</summary>
    public string? GetClassSourcePath(string className)
    {
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string?>(
            "SELECT SourcePath FROM Classes WHERE Name = @className COLLATE NOCASE LIMIT 1", new { className });
    }

    /// <summary>The methods of every class in <paramref name="model"/>.</summary>
    public IReadOnlyList<ClassMethodRow> ListClassMethods(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<ClassMethodRow>(@"
            SELECT c.Name AS ClassName, mt.Name AS MethodName, mt.Signature, mt.IsStatic
              FROM Methods mt
              JOIN Classes c ON c.ClassId = mt.ClassId
              JOIN Models m  ON m.ModelId = c.ModelId
             WHERE m.Name = @model COLLATE NOCASE
             ORDER BY c.Name, mt.Name", new { model }).ToList();
    }

    /// <summary>The attributes on the classes of <paramref name="model"/> and on their methods.</summary>
    public IReadOnlyList<ClassAttributeRow> ListClassAttributes(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<ClassAttributeRow>(@"
            SELECT c.Name AS ClassName, a.MethodName, a.AttributeName
              FROM ClassAttributes a
              JOIN Classes c ON c.ClassId = a.ClassId
              JOIN Models m  ON m.ModelId = c.ModelId
             WHERE m.Name = @model COLLATE NOCASE", new { model }).ToList();
    }

    /// <summary>
    /// The method names each of <paramref name="classes"/> declares, across all models — the
    /// names an override or an interface implementation answers to.
    /// </summary>
    public ILookup<string, string> ListMethodNamesOf(IEnumerable<string> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        var names = classes.Select(c => c.ToLowerInvariant()).Distinct().ToArray();
        var rows = new List<(string, string)>();
        if (names.Length > 0)
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in names.Chunk(500))
                rows.AddRange(conn.Query<(string, string)>(@"
                    SELECT c.Name, mt.Name FROM Methods mt JOIN Classes c ON c.ClassId = mt.ClassId
                     WHERE lower(c.Name) IN @chunk", new { chunk }));
        }
        return rows.ToLookup(r => r.Item1, r => r.Item2, StringComparer.OrdinalIgnoreCase);
    }
}
