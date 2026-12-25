using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// What a CoC row says about its method: a wrapper (the method calls <c>next</c>) or a method the
/// extension adds. And an <c>[ExtensionOf]</c> class with no method at all still has a row.
/// </summary>
/// <remarks>
/// Every method of an extension class was written as a CoC row, so an added method read as a
/// wrapper. A class with no methods (it adds fields to its target's declaration, or nothing yet)
/// had no row and was missing from <c>find coc</c>, while <c>find extensions</c> listed it.
/// </remarks>
public sealed class CocWrapsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-cocwraps-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public CocWrapsTests()
    {
        _dbPath = Path.Combine(_root, "index.sqlite");
        var model = Path.Combine(_root, "Packages", "ContosoFleet", "ContosoFleet");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        Class(model, "SalesFormLetter_ContosoFleet_Extension", "classStr(SalesFormLetter)",
            Method("run", "public void run()\n{\n    next run();\n}"),
            Method("contosoParm", "public NoYes contosoParm()\n{\n    // next contosoParm() is not called here\n    return NoYes::Yes;\n}"),
            Method("validate", "public boolean validate(Object _caller)\n{\n    boolean ok = next   validate (_caller);\n    return ok;\n}"));
        Class(model, "SalesTable_ContosoFleet_Extension", "tableStr(SalesTable)");

        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")))
            _repo.ApplyExtract(batch, sourceFingerprint: "fp-" + batch.Model);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string Method(string name, string source) =>
        $"<Method><Name>{name}</Name><Source><![CDATA[{source}]]></Source></Method>";

    private static void Class(string model, string name, string target, params string[] methods)
        => File.WriteAllText(Path.Combine(model, "AxClass", name + ".xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>{{name}}</Name>
              <SourceCode>
                <Declaration><![CDATA[[ExtensionOf({{target}})]
            final class {{name}}
            {
            }]]></Declaration>
                <Methods>{{string.Concat(methods)}}</Methods>
              </SourceCode>
            </AxClass>
            """);

    [Fact]
    public void A_method_that_calls_next_is_a_wrapper_and_one_that_does_not_is_added()
    {
        var rows = _repo.FindCocExtensions("SalesFormLetter").ToDictionary(r => r.TargetMethod!);

        Assert.True(rows["run"].Wraps);
        Assert.True(rows["validate"].Wraps);
        Assert.False(rows["contosoParm"].Wraps);
    }

    [Fact]
    public void An_extension_class_with_no_methods_has_one_row_with_no_method()
    {
        var row = Assert.Single(_repo.FindCocExtensions("SalesTable"));

        Assert.Equal("SalesTable_ContosoFleet_Extension", row.ExtensionClass);
        Assert.Null(row.TargetMethod);
        Assert.False(row.Wraps);
    }

    [Fact]
    public void A_method_filter_does_not_return_the_class_row()
    {
        Assert.Empty(_repo.FindCocExtensions("SalesTable", "insert"));
    }

    [Fact]
    public void Find_coc_shows_wraps_and_the_class_with_no_methods()
    {
        var json = D365Json.Serialize(new ToolHandlers(_repo).FindCoc("SalesTable"));

        Assert.Contains("SalesTable_ContosoFleet_Extension", json, StringComparison.Ordinal);
        Assert.Contains("\"wraps\":false", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Upgrading_a_v29_index_keeps_the_rows_and_re_extracts_models_with_coc_rows()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoNoCoc"), sourceFingerprint: "fp-ContosoNoCoc");
        using (var conn = new SqliteConnection(_repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // The v29 shape: TargetMethod NOT NULL, no Wraps column.
            cmd.CommandText = """
                DELETE FROM CocExtensions WHERE TargetMethod IS NULL;
                CREATE TABLE CocOld AS SELECT CocId, TargetClass, TargetMethod, ExtensionClass, ModelId, TargetKind, TargetElement FROM CocExtensions;
                DROP TABLE CocExtensions;
                CREATE TABLE CocExtensions (
                    CocId INTEGER PRIMARY KEY AUTOINCREMENT, TargetClass TEXT NOT NULL, TargetMethod TEXT NOT NULL,
                    ExtensionClass TEXT NOT NULL, ModelId INTEGER NOT NULL, TargetKind TEXT, TargetElement TEXT);
                INSERT INTO CocExtensions SELECT * FROM CocOld;
                DROP TABLE CocOld;
                CREATE INDEX IX_Coc_Target ON CocExtensions(TargetClass, TargetMethod);
                PRAGMA user_version = 29;
                """;
            cmd.ExecuteNonQuery();
        }

        var upgraded = new MetadataRepository(_dbPath);
        Assert.True(upgraded.EnsureSchema());

        var fingerprints = upgraded.GetModelFingerprints();
        Assert.Null(fingerprints["ContosoFleet"]);
        Assert.Null(fingerprints["ContosoNoCoc"]); // v32 reads every model again
        // Kept, with wraps unknown until the re-extract.
        var rows = upgraded.FindCocExtensions("SalesFormLetter");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Null(r.Wraps));

        // And the new shape takes a class row.
        upgraded.ApplyExtract(new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")).Single(), sourceFingerprint: "fp2");
        Assert.Null(Assert.Single(upgraded.FindCocExtensions("SalesTable")).TargetMethod);
    }

    [Fact]
    public void Upgrading_a_v29_index_keeps_every_index_of_the_rebuilt_table()
    {
        // Renaming the table takes its indexes along under their names, so CREATE INDEX IF NOT
        // EXISTS skips them on the new table, and dropping the old table drops them for good.
        string[] Indexes()
        {
            using var conn = new SqliteConnection(_repo.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='CocExtensions' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            return names.ToArray();
        }

        var fresh = Indexes();
        Assert.Contains("IX_Coc_Target_NoCase", fresh);
        Assert.Contains("IX_CocExtensions_ModelId", fresh);
        using (var conn = new SqliteConnection(_repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 29;";
            cmd.ExecuteNonQuery();
        }

        Assert.True(new MetadataRepository(_dbPath).EnsureSchema());

        Assert.Equal(fresh, Indexes());
    }
}
