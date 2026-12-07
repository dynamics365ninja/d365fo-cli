using System.Text.RegularExpressions;
using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>A SysTest class in the index: a class that extends <c>SysTestCase</c>, directly or not.</summary>
    /// <param name="Name">The class.</param>
    /// <param name="Model">The model that declares it.</param>
    /// <param name="SourcePath">Its AOT XML on disk, when the index recorded one.</param>
    public sealed record TestClassRow(string Name, string Model, string? SourcePath);

    /// <summary>
    /// Every class that descends from <c>SysTestCase</c>, read from <c>Classes.ExtendsName</c>.
    /// A test class that extends a base outside the index is not found.
    /// </summary>
    public IReadOnlyList<TestClassRow> FindTestClasses()
    {
        using var conn = OpenReadOnly();
        return conn.Query<TestClassRow>(@"
            WITH RECURSIVE t(Name) AS (
                SELECT 'SysTestCase'
                UNION
                SELECT c.Name FROM Classes c JOIN t ON c.ExtendsName = t.Name COLLATE NOCASE
            )
            SELECT c.Name AS Name, m.Name AS Model, c.SourcePath AS SourcePath
              FROM t JOIN Classes c ON c.Name = t.Name COLLATE NOCASE
              JOIN Models m ON m.ModelId = c.ModelId
             WHERE c.Name <> 'SysTestCase' COLLATE NOCASE
             ORDER BY c.Name")
            .ToList();
    }

    /// <summary>
    /// The classes of <paramref name="models"/> whose method bodies in <c>MethodSourceFts</c> contain
    /// <paramref name="token"/> as a word. Empty when the source index is empty or lacks FTS5.
    /// </summary>
    public IReadOnlyList<(string ObjectName, string Model)> FindClassesMentioning(
        string token, IReadOnlyCollection<string> models)
    {
        if (string.IsNullOrWhiteSpace(token) || models.Count == 0) return Array.Empty<(string, string)>();
        using var conn = OpenReadOnly();
        try
        {
            using var cmd = conn.CreateCommand();
            var names = models.ToList();
            cmd.CommandText = "SELECT DISTINCT ObjectName, Model FROM MethodSourceFts WHERE MethodSourceFts MATCH $q "
                + "AND Kind = 'Class' AND Model IN (" + string.Join(", ", names.Select((_, i) => "$m" + i)) + ")";
            for (var i = 0; i < names.Count; i++) cmd.Parameters.AddWithValue("$m" + i, names[i]);
            cmd.Parameters.AddWithValue("$q", "\"" + token.Replace("\"", "\"\"") + "\"");
            using var reader = cmd.ExecuteReader();
            var rows = new List<(string, string)>();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
            return rows;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return Array.Empty<(string, string)>();
        }
    }

    /// <summary>The privileges in the index that name <paramref name="objectName"/> as an entry point.</summary>
    public IReadOnlyList<string> FindPrivilegesGranting(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName)) return Array.Empty<string>();
        using var conn = OpenReadOnly();
        return conn.Query<string>(
                "SELECT DISTINCT Privilege FROM SecurityPrivilegeEntryPoints WHERE ObjectName = @n COLLATE NOCASE ORDER BY Privilege",
                new { n = objectName.Trim() })
            .ToList();
    }

    /// <summary>
    /// <see cref="StructuralReferenceSql"/> for many names in one pass: every branch's
    /// <c>col = @n</c> becomes <c>col IN (json_each(@names))</c>, and the matched value leads the
    /// row as <c>Of</c>. One scan per branch instead of one per name: a change set of 80 objects
    /// took 14 s name by name.
    /// </summary>
    private static readonly Lazy<string> BatchStructuralReferenceSql = new(() =>
    {
        var branches = StructuralReferenceSql.Split("UNION ALL");
        var rx = new Regex(@"(?<col>[A-Za-z_]+\.[A-Za-z_]+) = @n COLLATE NOCASE");
        var rewritten = branches.Select(b =>
        {
            var m = rx.Match(b);
            if (!m.Success || rx.Matches(b).Count != 1)
                throw new InvalidOperationException("A structural where-used branch has no single '= @n' filter: " + b.Trim());
            var col = m.Groups["col"].Value;
            var body = rx.Replace(b, col + " COLLATE NOCASE IN (SELECT value FROM json_each(@names))");
            var select = body.IndexOf("SELECT", StringComparison.Ordinal);
            return body[..select] + "SELECT " + col + " AS Of, " + body[(select + "SELECT".Length)..].TrimStart();
        });
        return string.Join("UNION ALL", rewritten);
    });

    /// <summary>
    /// <see cref="FindStructuralReferences(string)"/> for a set of names in one query. Each reference comes
    /// with the name it references, spelled as the caller passed it.
    /// </summary>
    public IReadOnlyList<(string Of, StructuralReference Ref)> FindStructuralReferences(IReadOnlyCollection<string> names)
    {
        var wanted = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0) return Array.Empty<(string, StructuralReference)>();
        var spelled = wanted.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
        using var conn = OpenReadOnly();
        return conn.Query<(string Of, string Kind, string Name, string? Model, string? Element, string Via)>(
                BatchStructuralReferenceSql.Value, new { names = System.Text.Json.JsonSerializer.Serialize(wanted) })
            .Select(r => (spelled.TryGetValue(r.Of, out var of) ? of : r.Of,
                          new StructuralReference(r.Kind, r.Name, r.Model, r.Element, r.Via)))
            .Distinct()
            .ToList();
    }
}
