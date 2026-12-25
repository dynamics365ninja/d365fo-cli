using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>
    /// A class or table name as the index spells it. X++ ignores case, <see cref="GetClassDetails"/> and
    /// <see cref="GetTableDetails"/> do not. An exact match wins; null when no class or table has the name.
    /// </summary>
    public string? SpellingOf(string classOrTable)
    {
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string?>(@"
            SELECT Name FROM (
                SELECT Name FROM Classes WHERE Name = @n COLLATE NOCASE
                UNION ALL
                SELECT Name FROM Tables  WHERE Name = @n COLLATE NOCASE)
            ORDER BY Name = @n DESC LIMIT 1", new { n = classOrTable });
    }
}
