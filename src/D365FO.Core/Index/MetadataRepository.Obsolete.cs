using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>A class, or a method of one, that carries <c>[SysObsolete]</c>.</summary>
    /// <param name="ClassName">The declaring class.</param>
    /// <param name="MethodName">The method; null when the whole class is obsolete.</param>
    /// <param name="RawArgs">The attribute's arguments as written: message, error flag, date.</param>
    /// <param name="Model">The declaring class's model.</param>
    /// <param name="SourcePath">The declaring class's file.</param>
    public sealed record ObsoleteMember(string ClassName, string? MethodName, string? RawArgs, string Model, string? SourcePath);

    /// <summary>Every class and class method in the index marked <c>[SysObsolete]</c>.</summary>
    public IReadOnlyList<ObsoleteMember> ListObsoleteMembers()
    {
        using var conn = OpenReadOnly();
        return conn.Query<ObsoleteMember>(@"
            SELECT c.Name AS ClassName, a.MethodName, a.RawArgs, m.Name AS Model, c.SourcePath
              FROM ClassAttributes a
              JOIN Classes c ON c.ClassId = a.ClassId
              JOIN Models m  ON m.ModelId = c.ModelId
             WHERE a.AttributeName COLLATE NOCASE IN ('SysObsolete', 'SysObsoleteAttribute')
             ORDER BY c.Name, a.MethodName").ToList();
    }

    /// <summary>The class each indexed class extends; classes that extend nothing are left out.</summary>
    public IReadOnlyDictionary<string, string> ListClassParents()
    {
        using var conn = OpenReadOnly();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, parent) in conn.Query<(string, string)>(
                     "SELECT Name, ExtendsName FROM Classes WHERE COALESCE(ExtendsName, '') <> ''"))
            map.TryAdd(name, parent);
        return map;
    }

    /// <summary>Every class that declares a method of one of <paramref name="names"/> (case ignored), with that name.</summary>
    public IReadOnlyList<(string Class, string Method)> ListClassesDeclaring(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        using var conn = OpenReadOnly();
        var rows = new List<(string, string)>();
        foreach (var chunk in names.Select(n => n.ToLowerInvariant()).Distinct().Chunk(500))
            rows.AddRange(conn.Query<(string, string)>(
                "SELECT c.Name, mt.Name FROM Methods mt JOIN Classes c ON c.ClassId = mt.ClassId WHERE lower(mt.Name) IN @chunk", new { chunk }));
        return rows;
    }

    /// <summary>
    /// How many classes and tables declare a method of each name in <paramref name="names"/>
    /// (case ignored), so a call <c>x.name()</c> whose receiver type is unknown can be pinned on
    /// an obsolete method only when no other declaration could answer it.
    /// </summary>
    public IReadOnlyDictionary<string, int> CountMethodDeclarations(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var wanted = names.Select(n => n.ToLowerInvariant()).Distinct().ToArray();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Length == 0) return counts;
        using var conn = OpenReadOnly();
        // Chunked: SQLite caps the number of bound parameters.
        foreach (var chunk in wanted.Chunk(500))
        {
            foreach (var (name, count) in conn.Query<(string, int)>(@"
                SELECT lower(Name), COUNT(*) FROM (
                    SELECT Name FROM Methods      WHERE lower(Name) IN @chunk
                    UNION ALL
                    SELECT Name FROM TableMethods WHERE lower(Name) IN @chunk)
                 GROUP BY lower(Name)", new { chunk }))
                counts[name] = count;
        }
        return counts;
    }
}
