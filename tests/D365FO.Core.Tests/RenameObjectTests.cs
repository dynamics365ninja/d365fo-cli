using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Journal;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>modify rename</c> for tables, EDTs and base enums, against the MiniAot fixture model: the
/// index is built from it (so where-used answers from real relations, data sources and code), and
/// a fake bridge serves the fixture's XML as the live objects.
/// </summary>
public sealed class RenameObjectTests : IDisposable
{
    private static readonly string ModelDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "Samples", "MiniAot", "TestModel", "TestModel"));

    private const string Model = "TestModel";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"rename-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    /// <summary>The objects the fake provider holds, by kind and name.</summary>
    private readonly Dictionary<(string Kind, string Name), string> _store = new();

    private readonly List<(string Verb, JsonObject Params)> _calls = new();

    public RenameObjectTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(AppContext.BaseDirectory, "Samples", "MiniAot")))
            _repo.ApplyExtract(batch with { IsCustom = true });
        // A model the developer does not own.
        _repo.ApplyExtract(ExtractBatch.Empty("FleetStandard") with
        {
            IsCustom = false,
            Tables = new[] { new ExtractedTable("FmFleetBase", null, "x", Array.Empty<ExtractedTableField>()) },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Fixture(string folder, string name) => File.ReadAllText(Path.Combine(ModelDir, folder, name + ".xml"));

    /// <summary>FmVehicle as in the fixture, plus find()/exist(), a relation to itself and a cascading delete action.</summary>
    private static string VehicleWithSelfReferences()
    {
        var doc = XDocument.Parse(Fixture("AxTable", "FmVehicle"));
        var root = doc.Root!;
        root.Add(new XElement("SourceCode",
            new XElement("Declaration", new XCData("\npublic class FmVehicle extends common\n{\n}\n")),
            new XElement("Methods",
                new XElement("Method", new XElement("Name", "find"), new XElement("Source", new XCData(
                    "\n    public static FmVehicle find(VinEdt _vin, boolean _forUpdate = false)\n    {\n" +
                    "        FmVehicle fmVehicle;\n        fmVehicle.selectForUpdate(_forUpdate);\n" +
                    "        select firstonly fmVehicle where fmVehicle.VIN == _vin;\n        return fmVehicle;\n    }\n"))),
                new XElement("Method", new XElement("Name", "exist"), new XElement("Source", new XCData(
                    "\n    public static boolean exist(VinEdt _vin)\n    {\n" +
                    "        // FmVehicle is checked by VIN\n        info(\"FmVehicle\");\n" +
                    "        return _vin && (select firstonly RecId from FmVehicle where FmVehicle.VIN == _vin).RecId != 0;\n    }\n"))))));
        root.Element("Relations")!.Add(new XElement("AxTableRelation",
            new XElement("Name", "ParentVehicle"),
            new XElement("RelatedTable", "FmVehicle")));
        root.Add(new XElement("DeleteActions", new XElement("AxTableDeleteAction",
            new XElement("Name", "ChildVehicles"), new XElement("DeleteAction", "Cascade"),
            new XElement("Relation", "ParentVehicle"), new XElement("Table", "FmVehicle"))));
        return doc.ToString();
    }

    private ObjectModifyEngineTests.FakeBridge Bridge() => ObjectModifyEngineTests.FakeBridge.Create(request =>
    {
        var verb = (string?)request["method"] ?? "";
        var args = (JsonObject?)request["params"]?.DeepClone() ?? new JsonObject();
        _calls.Add((verb, args));
        var key = ((string)args["kind"]!, ((string)args["name"]!).ToLowerInvariant());
        JsonObject result;
        switch (verb)
        {
            case "readObjectXml":
                result = _store.TryGetValue(key, out var xml)
                    ? new JsonObject { ["ok"] = true, ["xml"] = xml }
                    : new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND" };
                break;
            case "createObject":
                _store[key] = (string)args["xml"]!;
                result = new JsonObject { ["ok"] = true };
                break;
            case "deleteObject":
                result = new JsonObject { ["ok"] = _store.Remove(key) };
                break;
            default:
                throw new InvalidOperationException("unexpected verb " + verb);
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone(), ["result"] = result };
    });

    private void Hold(string kind, string name, string xml) => _store[(kind, name.ToLowerInvariant())] = xml;

    private ToolResult<object> Rename(string kind, string oldName, string newName, string? model = null, string? project = null)
    {
        using var bridge = Bridge();
        return MethodModifyEngine.RenameObjectCore(kind, oldName, newName, model, _repo, bridge.Client, _dbPath, project);
    }

    private static JsonElement Data(ToolResult<object> result) => JsonSerializer.SerializeToElement(result.Data);

    private static List<string> Names(JsonElement data, string list)
        => data.GetProperty(list).EnumerateArray().Select(r => r.GetProperty("Name").GetString()!).ToList();

    [Fact]
    public void Table_rename_rewrites_its_own_methods_relations_and_delete_actions()
    {
        Hold("table", "FmVehicle", VehicleWithSelfReferences());

        var result = Rename("table", "FmVehicle", "FmVehicleAsset");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "readObjectXml", "readObjectXml", "createObject", "deleteObject" }, _calls.Select(c => c.Verb));
        var written = XDocument.Parse(_store[("table", "fmvehicleasset")]);
        Assert.Equal("FmVehicleAsset", written.Root!.Element("Name")!.Value);
        var code = string.Concat(written.Descendants().Where(e => e.Name.LocalName is "Declaration" or "Source").Select(e => e.Value));
        Assert.Contains("public class FmVehicleAsset extends common", code);
        Assert.Contains("public static FmVehicleAsset find(", code);
        Assert.Contains("FmVehicleAsset fmVehicle;", code);            // a variable keeps its name
        Assert.Contains("from FmVehicleAsset where FmVehicleAsset.VIN", code);
        Assert.Contains("info(\"FmVehicle\")", code);                  // a string is not a reference
        Assert.Contains("// FmVehicle is checked by VIN", code);       // nor is a comment
        Assert.Equal("FmVehicleAsset", written.Descendants("RelatedTable").Single().Value);
        Assert.Equal("FmVehicleAsset", written.Descendants("DeleteActions").Descendants("Table").Single().Value);
        // Field groups and indexes name fields, not the table: untouched.
        Assert.Equal("VINIdx", written.Descendants("AxTableIndex").Single().Element("Name")!.Value);
        Assert.False(_store.ContainsKey(("table", "fmvehicle")));

        var data = Data(result);
        Assert.Equal(2, data.GetProperty("selfRelationsRewritten").GetInt32());
        Assert.Equal(5, data.GetProperty("selfReferencesRewritten").GetInt32());
        Assert.Contains(result.Warnings!, w => w.Contains("database synchronization"));
    }

    [Fact]
    public void Table_rename_lists_the_objects_that_still_use_the_old_name()
    {
        Hold("table", "FmVehicle", VehicleWithSelfReferences());

        var data = Data(Rename("table", "FmVehicle", "FmVehicleAsset"));

        var references = Names(data, "references");
        Assert.Contains("FmVehicleLine", references);   // its relation
        Assert.Contains("FmVehicleQuery", references);  // a data source
        Assert.Contains("VIN", references);             // an EDT's reference table
        Assert.DoesNotContain("FmVehicle", references); // its own rows were rewritten
        Assert.Contains("FmVehicleService", Names(data, "codeReferences"));
    }

    [Fact]
    public void Edt_rename_changes_its_name_and_lists_the_fields_typed_by_it()
    {
        Hold("edt", "VinEdt", Fixture("AxEdt", "VinEdt"));

        var result = Rename("edt", "VinEdt", "FmVin");

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse(_store[("edt", "fmvin")]);
        Assert.Equal("FmVin", written.Root!.Element("Name")!.Value);
        Assert.Equal("AxEdtString", (string?)written.Root.Attribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance")));
        Assert.Equal("17", written.Root.Element("StringSize")!.Value);
        Assert.False(_store.ContainsKey(("edt", "vinedt")));
        var references = Data(result).GetProperty("references").EnumerateArray().ToList();
        Assert.Contains(references, r => r.GetProperty("Name").GetString() == "FmVehicle" && r.GetProperty("Via").GetString() == "ExtendedDataType");
        Assert.Contains(references, r => r.GetProperty("Name").GetString() == "FmVehicleLine");
        Assert.DoesNotContain(result.Warnings!, w => w.Contains("database synchronization"));
    }

    [Fact]
    public void Enum_rename_keeps_its_values_and_lists_the_edt_that_uses_it()
    {
        Hold("enum", "FmVehicleStatus", Fixture("AxEnum", "FmVehicleStatus"));

        var result = Rename("enum", "FmVehicleStatus", "FmVehicleState");

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse(_store[("enum", "fmvehiclestate")]);
        Assert.Equal("FmVehicleState", written.Root!.Element("Name")!.Value);
        Assert.Equal(new[] { "Available", "Rented", "Service" },
            written.Descendants("AxEnumValue").Select(v => v.Element("Name")!.Value));
        Assert.Equal("TestModel", Data(result).GetProperty("model").GetString()); // resolved from the index
        Assert.Contains("FmVehicleStatusId", Names(Data(result), "references"));
    }

    [Fact]
    public void Undo_of_a_table_rename_brings_back_the_old_table_and_its_project_entry()
    {
        var original = VehicleWithSelfReferences();
        Hold("table", "FmVehicle", original);
        var project = Path.Combine(_dir, "Fleet.rnrproj");
        File.WriteAllText(project,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n" +
            "  <PropertyGroup>\r\n    <Model>TestModel</Model>\r\n  </PropertyGroup>\r\n" +
            "  <ItemGroup>\r\n    <Folder Include=\"Tables\\\"/>\r\n  </ItemGroup>\r\n" +
            "  <ItemGroup>\r\n    <Content Include=\"AxTable\\FmVehicle\">\r\n      <SubType>Content</SubType>\r\n" +
            "      <Name>FmVehicle</Name>\r\n      <Link>Tables\\FmVehicle</Link>\r\n    </Content>\r\n  </ItemGroup>\r\n" +
            "</Project>\r\n");

        var result = Rename("table", "FmVehicle", "FmVehicleAsset", project: project);

        Assert.True(result.Ok, result.Error?.Message);
        var renamed = File.ReadAllText(project);
        Assert.Contains("AxTable\\FmVehicleAsset", renamed);
        Assert.DoesNotContain("\"AxTable\\FmVehicle\"", renamed);

        var journal = ModificationJournal.ForIndex(_dbPath);
        using var bridge = Bridge();
        var undo = UndoEngine.Undo(journal, 2, dryRun: false, () => bridge.Client);

        Assert.True(undo.AllOk, string.Join("; ", undo.Steps.Select(s => s.Error)));
        Assert.Equal(original, _store[("table", "fmvehicle")]);
        Assert.False(_store.ContainsKey(("table", "fmvehicleasset")));
        var restored = File.ReadAllText(project);
        Assert.Contains("\"AxTable\\FmVehicle\"", restored);
        Assert.DoesNotContain("FmVehicleAsset", restored);
        Assert.Empty(journal.List());
    }

    [Fact]
    public void Rename_of_an_object_in_a_model_that_is_not_custom_writes_nothing()
    {
        Hold("table", "FmFleetBase", "<AxTable><Name>FmFleetBase</Name></AxTable>");

        var result = Rename("table", "FmFleetBase", "FmFleetBase2");

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("FleetStandard", result.Error.Message);
        Assert.Contains("D365FO_CUSTOM_MODELS", result.Error.Hint);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("table", "FmVehicle", "FmServiceOrder")]   // another table
    [InlineData("edt", "VinEdt", "FmVehicleStatus")]       // an enum: one type namespace
    [InlineData("enum", "FmVehicleStatus", "FmVehicle")]
    public void Rename_to_a_name_the_index_already_has_writes_nothing(string kind, string oldName, string newName)
    {
        var result = Rename(kind, oldName, newName);

        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Empty(_calls);
    }

    [Fact]
    public void Rename_over_an_object_the_index_has_not_seen_writes_and_journals_nothing()
    {
        Hold("edt", "VinEdt", Fixture("AxEdt", "VinEdt"));
        Hold("edt", "FmFreshEdt", "<AxEdt><Name>FmFreshEdt</Name></AxEdt>");

        var result = Rename("edt", "VinEdt", "FmFreshEdt");

        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.DoesNotContain(_calls, c => c.Verb is "createObject" or "deleteObject");
        Assert.Empty(ModificationJournal.ForIndex(_dbPath).List());
    }

    [Theory]
    [InlineData("table", "FmVehicle.Extension")]
    [InlineData("table-extension", "FmVehicle.Extension")]
    [InlineData("enum", "FmVehicleStatus.Fleet")]
    public void Rename_of_an_extension_is_refused_with_a_way_forward(string kind, string name)
    {
        var failure = MethodModifyEngine.CheckRenameInput(kind, name, "Anything");

        Assert.Equal(D365FoErrorCodes.BadInput, failure!.Error!.Code);
        Assert.Contains("extension", failure.Error.Message);
        Assert.Contains("generate extension", failure.Error.Hint);
    }

    [Theory]
    [InlineData("form")]
    [InlineData("entity")]
    [InlineData("menuitemdisplay")]
    [InlineData("nonsense")]
    public void Rename_of_a_kind_outside_class_table_edt_enum_is_refused(string kind)
    {
        var failure = MethodModifyEngine.CheckRenameInput(kind, "FmVehicleList", "FmVehicleList2");

        Assert.Equal(D365FoErrorCodes.BadInput, failure!.Error!.Code);
        Assert.Contains("class, table, edt, enum", failure.Error.Message);
        Assert.Contains("find refs", failure.Error.Hint);
    }

    [Fact]
    public void Rename_with_a_project_that_does_not_exist_writes_nothing()
    {
        Hold("enum", "FmVehicleStatus", Fixture("AxEnum", "FmVehicleStatus"));

        var result = Rename("enum", "FmVehicleStatus", "FmVehicleState", project: Path.Combine(_dir, "Missing.rnrproj"));

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Empty(_calls);
    }
}
