using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>missing-delete-action</c> reads the delete action where it lives, on the parent table (or a
/// table extension of it), and the relation's own <c>OnDelete</c>. A relation to something that
/// is not a table is not reported.
/// </summary>
public class MissingDeleteActionTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-mda-{Guid.NewGuid():N}.sqlite");
    private readonly string _workRoot = Path.Combine(Path.GetTempPath(), $"d365fo-mda-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(_dbPath + ext)) File.Delete(_dbPath + ext); } catch (IOException) { }
        }
        try { Directory.Delete(_workRoot, true); } catch { }
    }

    private static ExtractedTable Table(string name, IReadOnlyList<ExtractedTableRelation>? relations = null,
        IReadOnlyList<ExtractedTableDeleteAction>? deleteActions = null) =>
        new(name, null, null, Array.Empty<ExtractedTableField>())
        {
            Relations = relations ?? Array.Empty<ExtractedTableRelation>(),
            DeleteActions = deleteActions ?? Array.Empty<ExtractedTableDeleteAction>(),
        };

    private static ExtractedTableRelation Rel(string to, string? onDelete = null) =>
        new(to, to, "ZeroMore", "Association") { OnDelete = onDelete };

    private static ExtractBatch Batch(string model, bool custom, IReadOnlyList<ExtractedTable> tables,
        IReadOnlyList<ExtractedObjectExtension>? extensions = null) =>
        new(model, "Contoso", "usr", IsCustom: custom,
            Tables: tables,
            Classes: Array.Empty<ExtractedClass>(),
            Edts: Array.Empty<ExtractedEdt>(),
            Enums: Array.Empty<ExtractedEnum>(),
            MenuItems: Array.Empty<ExtractedMenuItem>(),
            CocExtensions: Array.Empty<ExtractedCoc>(),
            Labels: Array.Empty<ExtractedLabel>())
        {
            Extensions = extensions ?? Array.Empty<ExtractedObjectExtension>(),
        };

    [Fact]
    public void The_parents_delete_action_and_the_relations_OnDelete_count()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(Batch("ContosoBase", custom: false, new[]
        {
            Table("ContosoCustomer"),
        }));
        repo.ApplyExtract(Batch("Contoso", custom: true, new[]
        {
            // Parent of ContosoOrder: it declares the delete action, the child does not.
            Table("ContosoRegion", deleteActions: new[] { new ExtractedTableDeleteAction("ContosoOrder", "ContosoOrder", "Restricted") }),
            Table("ContosoOrder", relations: new[]
            {
                Rel("ContosoRegion"),                         // guarded by the parent's delete action
                Rel("ContosoCustomer"),                       // guarded by a table extension of the parent
                Rel("ContosoWarehouse", onDelete: "Cascade"), // guarded by the relation itself
                Rel("ContosoCurrency", onDelete: "None"),     // not guarded
                Rel("ContosoOrderEntity"),                    // not a table: a data entity
            }),
            Table("ContosoWarehouse"),
            Table("ContosoCurrency"),
            Table("ContosoOrderLine", relations: new[] { Rel("ContosoOrder") }),
        }, new[]
        {
            new ExtractedObjectExtension("Table", "ContosoCustomer", "ContosoCustomer.ContosoExtension", null)
            {
                AddedDeleteActions = new[] { new ExtractedTableDeleteAction("ContosoOrder", "ContosoOrder", "Cascade") },
            },
        }));

        var hits = repo.FindMissingDeleteActions().Select(h => $"{h.TargetName} -> {h.Detail}").ToList();

        Assert.Equal(new[]
        {
            "ContosoOrder -> Relation to ContosoCurrency",
            "ContosoOrderLine -> Relation to ContosoOrder",
        }, hits);
    }

    [Fact]
    public void OnDelete_and_the_delete_actions_of_a_table_extension_are_extracted()
    {
        var model = Path.Combine(_workRoot, "Contoso", "Contoso");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        Directory.CreateDirectory(Path.Combine(model, "AxTableExtension"));
        File.WriteAllText(Path.Combine(model, "AxTable", "ContosoOrder.xml"), """
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoOrder</Name>
              <DeleteActions />
              <Fields />
              <Relations>
                <AxTableRelation xmlns="" i:type="AxTableRelationForeignKey">
                  <Name>CustTable</Name>
                  <Cardinality>ZeroMore</Cardinality>
                  <OnDelete>Restricted</OnDelete>
                  <RelatedTable>CustTable</RelatedTable>
                  <RelationshipType>Association</RelationshipType>
                </AxTableRelation>
              </Relations>
            </AxTable>
            """);
        File.WriteAllText(Path.Combine(model, "AxTableExtension", "CustTable.ContosoExtension.xml"), """
            <AxTableExtension xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>CustTable.ContosoExtension</Name>
              <DeleteActions>
                <AxTableDeleteAction>
                  <Name>ContosoOrder</Name>
                  <DeleteAction>Cascade</DeleteAction>
                  <Relation>CustTable</Relation>
                  <Table>ContosoOrder</Table>
                </AxTableDeleteAction>
              </DeleteActions>
            </AxTableExtension>
            """);

        var batch = Assert.Single(new MetadataExtractor().ExtractAll(_workRoot).ToList());

        var relation = Assert.Single(Assert.Single(batch.Tables).Relations);
        Assert.Equal("Restricted", relation.OnDelete);
        var ext = Assert.Single(batch.Extensions, e => e.Kind == "Table");
        var da = Assert.Single(ext.AddedDeleteActions);
        Assert.Equal("ContosoOrder", da.RelatedTable);
        Assert.Equal("Cascade", da.DeleteAction);
    }

    [Fact]
    public void A_v28_index_gets_the_column_and_its_table_models_are_re_extracted()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(Batch("Contoso", custom: true, new[] { Table("ContosoOrder", relations: new[] { Rel("CustTable") }) }));

        using (var conn = new SqliteConnection(repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Models SET SourceFingerprint = 'x'; ALTER TABLE Relations DROP COLUMN OnDelete; " +
                              "DROP TABLE ExtensionDeleteActions; PRAGMA user_version = 28;";
            cmd.ExecuteNonQuery();
        }

        var upgraded = new MetadataRepository(_dbPath);
        Assert.True(upgraded.EnsureSchema());

        using var check = new SqliteConnection(upgraded.ConnectionString);
        check.Open();
        using var q = check.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Relations') WHERE name = 'OnDelete'";
        Assert.Equal(1L, (long)q.ExecuteScalar()!);
        q.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ExtensionDeleteActions'";
        Assert.Equal(1L, (long)q.ExecuteScalar()!);
        q.CommandText = "SELECT COUNT(*) FROM Models WHERE Name = 'Contoso' AND SourceFingerprint IS NULL";
        Assert.Equal(1L, (long)q.ExecuteScalar()!);
    }
}
