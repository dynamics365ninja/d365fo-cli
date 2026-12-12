using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>The data entities of <paramref name="model"/> and their staging tables, for <see cref="Scaffolding.EntityDefaults.StagingTableName"/>.</summary>
    public IReadOnlyList<(string Entity, string? Staging)> EntityStagingTables(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string, string?)>(@"
            SELECT e.Name, e.StagingTable
            FROM DataEntities e JOIN Models m ON m.ModelId = e.ModelId
            WHERE m.Name = @model COLLATE NOCASE", new { model }).ToList();
    }
}
