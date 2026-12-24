using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>modify</c> into an extension that already exists. The index decided whether it did, and the
/// index holds nothing written since its last refresh and held no data entity extension at all, so
/// the extension was written as a new one: everything in it was replaced by the member being added,
/// and the answer was still <c>ok: true</c>.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ExistingExtensionModifyTests : IDisposable
{
    private const string EntityExtension =
        "<AxDataEntityViewExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoItemEntity.Fleet</Name>" +
        "<DataSources><AxQueryExtensionEmbeddedDataSource><Name>Details</Name><Parent>Item</Parent></AxQueryExtensionEmbeddedDataSource></DataSources>" +
        "<FieldModifications><AxExtensionModification><Name>ItemId</Name></AxExtensionModification></FieldModifications>" +
        "<Fields><AxDataEntityViewField i:type=\"AxDataEntityViewMappedField\"><Name>Existing</Name><DataField>Existing</DataField>" +
        "<DataSource>Item</DataSource></AxDataEntityViewField></Fields></AxDataEntityViewExtension>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"existing-ext-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;
    private readonly Dictionary<string, string?> _previous = new();

    /// <summary>What the metadata provider holds, by name; a write lands here as it would on disk.</summary>
    private readonly Dictionary<string, string> _live = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Verb, string Name, string Model)> _writes = new();

    public ExistingExtensionModifyTests()
    {
        SetEnv("D365FO_CUSTOM_MODELS", "FleetCustom,OtherCustom");
        SetEnv("D365FO_PACKAGES_PATH", Path.Combine(_root, "packages"));
        SetEnv("D365FO_CUSTOM_PACKAGES_PATH", null);
        SetEnv("D365FO_WORKSPACE_PATH", null);
        Directory.CreateDirectory(Path.Combine(_root, "packages"));

        _dbPath = Path.Combine(_root, "index.sqlite");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
        {
            IsCustom = false,
            Tables = new[] { new ExtractedTable("ContosoTable", null, "x", Array.Empty<ExtractedTableField>()) },
            DataEntities = new[]
            {
                new ExtractedDataEntity("ContosoItemEntity", null, null, null, null, null, "x",
                    Array.Empty<ExtractedDataEntityField>()),
            },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with { IsCustom = true });
        _repo.ApplyExtract(ExtractBatch.Empty("OtherCustom") with { IsCustom = true });
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, true); } catch { }
    }

    private void SetEnv(string name, string? value)
    {
        _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private string OnDisk(string model, string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, "packages", model, model, folder);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name + ".xml");
        File.WriteAllText(file, xml);
        return file;
    }

    private static ObjectModifyEngine.ModifyRequest EntityField(string field) => new()
    {
        Operation = ObjectModifyEngine.Operation.AddField,
        Kind = "entity",
        ObjectName = "ContosoItemEntity",
        Member = field,
        DataSource = "Item",
        DataField = field,
        ExtensionSuffix = "Fleet",
        ExtensionModel = "FleetCustom",
        RequireExtension = true,
    };

    private static ObjectModifyEngine.ModifyRequest TableField(string field) => new()
    {
        Operation = ObjectModifyEngine.Operation.AddField,
        Kind = "table",
        ObjectName = "ContosoTable",
        Member = field,
        Type = "Name",
    };

    private ToolResult<object> Run(ObjectModifyEngine.ModifyRequest request)
    {
        using var bridge = ObjectModifyEngineTests.FakeBridge.Create(message =>
        {
            var method = (string?)message["method"];
            var name = (string?)message["params"]?["name"] ?? "";
            JsonObject result;
            if (method == "readObjectXml")
            {
                result = _live.TryGetValue(name, out var xml)
                    ? new JsonObject { ["ok"] = true, ["xml"] = xml }
                    : new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND", ["message"] = "not found" };
            }
            else
            {
                if (method is "createObject" or "updateObject")
                {
                    _live[name] = (string)message["params"]!["xml"]!;
                    _writes.Add((method, name, (string)message["params"]!["model"]!));
                }
                result = new JsonObject { ["ok"] = true };
            }
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]?.DeepClone(), ["result"] = result };
        });
        return ObjectModifyEngine.ModifyCore(request, _repo, bridge.Client, Path.Combine(_root, "journal.sqlite"));
    }

    private static bool Created(ToolResult<object> result)
        => JsonSerializer.SerializeToElement(result.Data).GetProperty("created").GetBoolean();

    private string[] Items(string name, string collection)
        => XDocument.Parse(_live[name]).Root!.Elements(collection).Elements().Select(e => e.Element("Name")!.Value).ToArray();

    [Fact]
    public void A_field_added_to_an_entity_extension_the_index_does_not_know_keeps_what_it_holds()
    {
        _live["ContosoItemEntity.Fleet"] = EntityExtension;
        OnDisk("FleetCustom", "AxDataEntityViewExtension", "ContosoItemEntity.Fleet", EntityExtension);

        var dryRun = Run(EntityField("ValidFrom") with { DryRun = true });
        Assert.True(dryRun.Ok, dryRun.Error?.Message);
        Assert.False(Created(dryRun));

        var result = Run(EntityField("ValidFrom"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(Created(result));
        Assert.Equal("updateObject", Assert.Single(_writes).Verb);
        Assert.Equal(new[] { "Existing", "ValidFrom" }, Items("ContosoItemEntity.Fleet", "Fields"));
        Assert.Equal(new[] { "Details" }, Items("ContosoItemEntity.Fleet", "DataSources"));
        Assert.Equal(new[] { "ItemId" }, Items("ContosoItemEntity.Fleet", "FieldModifications"));
    }

    [Fact]
    public void A_second_call_without_an_index_refresh_keeps_the_field_the_first_one_added()
    {
        foreach (var request in new[] { EntityField("ValidFrom"), EntityField("ValidTo"), TableField("ValidFrom"), TableField("ValidTo") })
        {
            var result = Run(request);
            Assert.True(result.Ok, result.Error?.Message);
        }

        Assert.Equal(new[] { "createObject", "updateObject", "createObject", "updateObject" }, _writes.Select(w => w.Verb));
        Assert.Equal(new[] { "ValidFrom", "ValidTo" }, Items("ContosoItemEntity.Fleet", "Fields"));
        Assert.Equal(new[] { "ValidFrom", "ValidTo" }, Items("ContosoTable.Extension", "Fields"));
    }

    [Fact]
    public void An_extension_that_does_not_exist_is_still_created()
    {
        var result = Run(EntityField("ValidFrom"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(Created(result));
        Assert.Equal(("createObject", "ContosoItemEntity.Fleet", "FleetCustom"), Assert.Single(_writes));
    }

    [Fact]
    public void An_extension_file_the_provider_cannot_read_is_never_replaced()
    {
        // The bridge answers NOT_FOUND for a file it fails to load, the same as for no file.
        var file = OnDisk("FleetCustom", "AxDataEntityViewExtension", "ContosoItemEntity.Fleet", "<broken");

        var result = Run(EntityField("ValidFrom"));

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Contains(file, result.Error.Message);
        Assert.Empty(_writes);
    }

    [Fact]
    public void An_extension_another_model_holds_is_not_copied_into_the_requested_one()
    {
        _live["ContosoItemEntity.Fleet"] = EntityExtension;
        OnDisk("OtherCustom", "AxDataEntityViewExtension", "ContosoItemEntity.Fleet", EntityExtension);

        var refused = Run(EntityField("ValidFrom"));
        Assert.False(refused.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, refused.Error!.Code);
        Assert.Contains("--extension-model OtherCustom", refused.Error.Hint);
        Assert.Empty(_writes);

        // No model named: the extension is changed where it is.
        var result = Run(EntityField("ValidFrom") with { ExtensionModel = null });
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(("updateObject", "ContosoItemEntity.Fleet", "OtherCustom"), Assert.Single(_writes));
    }

    [Fact]
    public void The_default_suffix_is_not_borrowed_from_an_extension_microsoft_ships()
    {
        const string shipped = "<AxTableExtension><Name>ContosoTable.ApplicationSuite_Extension</Name></AxTableExtension>";
        _live["ContosoTable.ApplicationSuite_Extension"] = shipped;
        _repo.ApplyExtract(ExtractBatch.Empty("Foundation") with
        {
            Extensions = new[] { new ExtractedObjectExtension("Table", "ContosoTable", "ContosoTable.ApplicationSuite_Extension", null) },
        });

        var result = Run(TableField("ValidFrom"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("ContosoTable.Extension", Assert.Single(_writes).Name);
        Assert.Equal(shipped, _live["ContosoTable.ApplicationSuite_Extension"]);
    }

    [Fact]
    public void Entity_and_query_extensions_are_extracted_into_the_index()
    {
        OnDisk("FleetCustom", "AxDataEntityViewExtension", "ContosoItemEntity.Fleet", EntityExtension);
        OnDisk("FleetCustom", "AxQuerySimpleExtension", "ContosoQuery.Fleet",
            "<AxQuerySimpleExtension><Name>ContosoQuery.Fleet</Name></AxQuerySimpleExtension>");
        _repo.ApplyExtract(new MetadataExtractor().ExtractModel(
            Path.Combine(_root, "packages", "FleetCustom", "FleetCustom"), "FleetCustom") with { IsCustom = true });

        Assert.Equal("DataEntityView", Assert.Single(_repo.FindExtensions("ContosoItemEntity")).Kind);
        Assert.Single(_repo.FindExtensions("ContosoItemEntity", "entity"));
        Assert.Empty(_repo.FindExtensions("ContosoItemEntity", "table"));
        Assert.Equal("Query", Assert.Single(_repo.FindExtensions("ContosoQuery", "query")).Kind);
    }

    [Fact]
    public void Only_a_model_with_an_entity_or_query_extension_is_read_again_by_a_refresh()
    {
        // The fingerprint an older build stored for the same files: count, time, languages, names.
        static string Older(string dir)
        {
            var names = Directory.EnumerateFiles(dir, "*.xml", SearchOption.AllDirectories)
                .Select(f => f[dir.Length..].Replace('\\', '/').ToUpperInvariant());
            ulong sum = 0;
            foreach (var name in names)
            {
                var h = 14695981039346656037UL;
                foreach (var c in name) h = ((h ^ (byte)c) * 1099511628211UL ^ (byte)(c >> 8)) * 1099511628211UL;
                sum += h;
            }
            return sum.ToString("x16");
        }

        OnDisk("OtherCustom", "AxTableExtension", "ContosoTable.Other", "<AxTableExtension />");
        OnDisk("FleetCustom", "AxDataEntityViewExtension", "ContosoItemEntity.Fleet", EntityExtension);
        var other = Path.Combine(_root, "packages", "OtherCustom", "OtherCustom");
        var fleet = Path.Combine(_root, "packages", "FleetCustom", "FleetCustom");

        Assert.EndsWith(":" + Older(other), IndexSync.ComputeFingerprint(other));
        Assert.DoesNotContain(Older(fleet), IndexSync.ComputeFingerprint(fleet));
    }
}
