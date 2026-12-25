using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The structural where-used missed three kinds of metadata reference because extraction never
/// stored them: a relation declared in a table extension, an entity's own data sources, and a
/// field typed on an enum. Each fixture is AOT XML read by the real extractor, so the test covers
/// the extraction and the query together.
/// </summary>
public sealed class StructuralWhereUsedExtractTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"whereused-x-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_root, "index.sqlite");

    private const string Ns = "xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"";

    public StructuralWhereUsedExtractTests()
    {
        Write("AxTable", "ContosoVehicle",
            $"<AxTable {Ns}><Name>ContosoVehicle</Name><Fields>"
            + "<AxTableField xmlns=\"\" i:type=\"AxTableFieldEnum\"><Name>Status</Name><EnumType>ContosoVehicleStatus</EnumType></AxTableField>"
            + "<AxTableField xmlns=\"\" i:type=\"AxTableFieldString\"><Name>VehicleId</Name><ExtendedDataType>ContosoVehicleId</ExtendedDataType></AxTableField>"
            + "</Fields></AxTable>");
        Write("AxTableExtension", "CustTable.ContosoExt",
            $"<AxTableExtension {Ns}><Name>CustTable.ContosoExt</Name><Fields>"
            + "<AxTableField xmlns=\"\" i:type=\"AxTableFieldEnum\"><Name>ContosoFleetStatus</Name><EnumType>ContosoVehicleStatus</EnumType></AxTableField>"
            + "</Fields><Relations>"
            + "<AxTableRelation><Name>ContosoVehicle</Name><Cardinality>ZeroMore</Cardinality><RelatedTable>ContosoVehicle</RelatedTable>"
            + "<RelatedTableCardinality>ZeroOne</RelatedTableCardinality><Constraints /></AxTableRelation>"
            + "</Relations></AxTableExtension>");
        Write("AxDataEntityView", "ContosoVehicleEntity",
            $"<AxDataEntityView {Ns}><Name>ContosoVehicleEntity</Name><ViewMetadata><Name>Metadata</Name><DataSources>"
            + "<AxQuerySimpleRootDataSource><Name>ContosoVehicle</Name><Table>ContosoVehicle</Table><DataSources>"
            + "<AxQuerySimpleEmbeddedDataSource><Name>Customer</Name><Table>CustTable</Table></AxQuerySimpleEmbeddedDataSource>"
            + "</DataSources></AxQuerySimpleRootDataSource></DataSources></ViewMetadata></AxDataEntityView>");

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(new MetadataExtractor().ExtractModel(
            Path.Combine(_root, "ContosoExt", "ContosoExt"), "ContosoExt", [], isCustom: true), sourceFingerprint: "fp-ContosoExt");
        repo.ApplyExtract(ExtractBatch.Empty("ContosoCore"), sourceFingerprint: "fp-ContosoCore");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, "ContosoExt", "ContosoExt", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    private List<string> Rows(string name)
    {
        var result = StructuralWhereUsed.Run(new MetadataRepository(DbPath), name, null, null, 200);
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data).GetProperty("items").EnumerateArray()
            .Select(i => $"{i.GetProperty("kind").GetString()} {i.GetProperty("name").GetString()} "
                         + $"{(i.TryGetProperty("element", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : "-")} "
                         + i.GetProperty("via").GetString())
            .ToList();
    }

    [Fact]
    public void A_relation_declared_in_a_table_extension_is_a_reference_to_the_related_table()
    {
        Assert.Contains("TableExtension CustTable.ContosoExt Relations/ContosoVehicle RelatedTable", Rows("ContosoVehicle"));
    }

    [Fact]
    public void A_data_entity_is_found_through_its_root_and_nested_data_sources()
    {
        Assert.Contains("DataEntityView ContosoVehicleEntity DataSources/ContosoVehicle Table", Rows("ContosoVehicle"));
        Assert.Contains("DataEntityView ContosoVehicleEntity DataSources/Customer Table", Rows("custtable"));
    }

    [Fact]
    public void A_field_typed_on_an_enum_is_found_in_tables_and_table_extensions()
    {
        Assert.Equal(
            new[]
            {
                "Table ContosoVehicle Fields/Status EnumType",
                "TableExtension CustTable.ContosoExt Fields/ContosoFleetStatus EnumType",
            },
            Rows("ContosoVehicleStatus"));
    }

    [Fact]
    public void The_extension_rows_go_when_the_model_is_re_extracted_without_them()
    {
        var repo = new MetadataRepository(DbPath);
        repo.ApplyExtract(ExtractBatch.Empty("ContosoExt") with { IsCustom = true });

        Assert.Empty(Rows("ContosoVehicle"));
        Assert.Empty(Rows("ContosoVehicleStatus"));
        Assert.Empty(Rows("CustTable"));
    }

    [Fact]
    public void Upgrading_a_v24_index_adds_the_enum_columns_and_re_extracts_every_model()
    {
        using (var conn = new SqliteConnection(new MetadataRepository(DbPath).ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE ExtensionRelations; DROP TABLE DataEntityDataSources; "
                              + "ALTER TABLE TableFields DROP COLUMN EnumType; ALTER TABLE ExtensionFields DROP COLUMN EnumType; "
                              + "PRAGMA user_version = 24;";
            cmd.ExecuteNonQuery();
        }

        var upgraded = new MetadataRepository(DbPath);
        Assert.True(upgraded.EnsureSchema());

        var fingerprints = upgraded.GetModelFingerprints();
        Assert.Null(fingerprints["ContosoExt"]);
        Assert.Null(fingerprints["ContosoCore"]); // no tables: v32 reads every model again
        Assert.Empty(Rows("ContosoVehicleStatus"));
    }
}
