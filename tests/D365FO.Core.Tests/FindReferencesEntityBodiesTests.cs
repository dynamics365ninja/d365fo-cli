using D365FO.Core.Index;
using D365FO.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Methods on data entities, views and maps are X++ like any other, and a where-used search has to
/// read them. One model, <c>ContosoExt</c>, with a data entity, a view and a map whose methods name
/// <c>ContosoVehicleService</c>.
/// </summary>
/// <remarks>
/// Only class, table and form bodies went into <c>MethodSourceFts</c>, and the disk scan read only
/// those three kinds too. An entity that wrote or sent the searched field was not in the answer, and
/// <c>--kind dataentity</c> was refused.
/// </remarks>
public sealed class FindReferencesEntityBodiesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-refentity-{Guid.NewGuid():N}");
    private readonly string _packages;
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public FindReferencesEntityBodiesTests()
    {
        _db = Path.Combine(_root, "index.sqlite");
        _packages = Path.Combine(_root, "packages");
        var model = Path.Combine(_packages, "ContosoExt", "ContosoExt");
        Write(model, "AxDataEntityView", "ContosoVehicleEntity", "postLoad");
        Write(model, "AxView", "ContosoVehicleView", "vehicleCount");
        Write(model, "AxMap", "ContosoVehicleMap", "initFromVehicle");

        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_db);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void Sync(bool indexSource) =>
        Assert.True(IndexSync.Sync("ContosoExt", null, _packages, _db, indexSource: indexSource).Ok);

    private SourceRefResult Find(string? kind = null) =>
        MethodSourceSearch.Find(_repo, "ContosoVehicleService", kind, model: "ContosoExt", limit: 50,
            customModelPatterns: ["Contoso*"]);

    private static (string Kind, string Name, string Method)[] Expected =>
    [
        ("DataEntity", "ContosoVehicleEntity", "postLoad"),
        ("Map", "ContosoVehicleMap", "initFromVehicle"),
        ("View", "ContosoVehicleView", "vehicleCount"),
    ];

    private static (string Kind, string Name, string Method)[] Hits(SourceRefResult r) =>
        r.Hits.Select(h => (h.Kind, h.Name, h.Method)).OrderBy(h => h.Kind, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Entity_view_and_map_methods_are_answered_from_the_source_index()
    {
        Sync(indexSource: true);

        var result = Find();

        Assert.Equal("fts", result.Via);
        Assert.Equal(0, result.FilesScanned);
        Assert.Equal(Expected, Hits(result));
        Assert.Equal(SourceIndexLevel.WithEntitiesAndViews, _repo.GetSourceIndexLevels()["ContosoExt"]);
    }

    [Fact]
    public void Entity_view_and_map_methods_are_read_from_disk_without_a_source_index()
    {
        Sync(indexSource: false);

        var result = Find();

        Assert.Equal("scan", result.Via);
        Assert.Equal(Expected, Hits(result));
    }

    [Fact]
    public void A_model_indexed_before_entity_bodies_joined_the_index_reads_them_from_disk()
    {
        Sync(indexSource: true);
        using (var conn = new SqliteConnection(_repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                DELETE FROM MethodSourceFts WHERE Kind IN ('DataEntity', 'View', 'Map');
                UPDATE Models SET SourceIndexed = {SourceIndexLevel.WithForms};
                """;
            cmd.ExecuteNonQuery();
        }

        var result = Find();

        Assert.Equal(Expected, Hits(result));
        Assert.Equal(3, result.FilesScanned);
    }

    [Theory]
    [InlineData("dataentity", "DataEntity")]
    [InlineData("view", "View")]
    [InlineData("map", "Map")]
    public void Kind_narrows_the_search_to_one_of_the_new_kinds(string kind, string expected)
    {
        Sync(indexSource: true);

        Assert.All(Find(kind).Hits, h => Assert.Equal(expected, h.Kind));
        Assert.Single(Find(kind).Hits);
    }

    [Fact]
    public void Find_references_accepts_the_dataentity_kind()
    {
        Sync(indexSource: true);

        var result = new ToolHandlers(_repo).FindReferences("ContosoVehicleService", "dataentity", "ContosoExt");

        Assert.True(result.Ok);
        Assert.Contains("\"name\":\"ContosoVehicleEntity\"", D365Json.Serialize(result), StringComparison.Ordinal);
    }

    private static void Write(string modelDir, string folder, string name, string method)
    {
        var dir = Path.Combine(modelDir, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <{{folder}} xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>{{name}}</Name>
              <SourceCode>
                <Declaration><![CDATA[
            public class {{name}} extends common
            {
            }
            ]]></Declaration>
                <Methods>
                  <Method>
                    <Name>{{method}}</Name>
                    <Source><![CDATA[
            public void {{method}}()
            {
                ContosoVehicleService::construct().run();
            }
            ]]></Source>
                  </Method>
                </Methods>
              </SourceCode>
              <Fields />
            </{{folder}}>
            """);
    }
}
