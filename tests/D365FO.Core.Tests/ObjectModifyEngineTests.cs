using System.Text.Json;
﻿using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
/// The structured-modify surface beyond method bodies — <c>modify property</c>,
/// <c>add-field</c>, <c>add-enum-value</c>, <c>add-control</c> — plus the two
/// behaviours that make it safe to point at a real installation: writes to a
/// non-custom model are redirected to an extension, and every write is journaled
/// so <c>d365fo undo</c> can revert it.
///
/// Exercised against a fake in-process bridge, so no D365FO VM is involved.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ObjectModifyEngineTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"objmodify-{Guid.NewGuid():N}.sqlite");
    private readonly string _journalRoot = Path.Combine(Path.GetTempPath(), $"objmodify-j-{Guid.NewGuid():N}");
    private readonly string _journalDb;
    private readonly MetadataRepository _repo;
    private readonly string? _prevCustomModels;
    private readonly string? _prevPackagesPath;

    public ObjectModifyEngineTests()
    {
        _journalDb = Path.Combine(_journalRoot, "index.sqlite");
        _prevCustomModels = Environment.GetEnvironmentVariable("D365FO_CUSTOM_MODELS");
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "FleetCustom");
        Directory.CreateDirectory(_journalRoot);
        // An extension is also looked for on disk: keep a real installation on this machine out of it.
        _prevPackagesPath = Environment.GetEnvironmentVariable("D365FO_PACKAGES_PATH");
        Environment.SetEnvironmentVariable("D365FO_PACKAGES_PATH", _journalRoot);

        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();

        // A Microsoft-owned model (not writable) …
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
        {
            Publisher = "Microsoft",
            Layer = "app",
            IsCustom = false,
            Tables = new[]
            {
                new ExtractedTable("CustTable", null, "x", Array.Empty<ExtractedTableField>()),
                new ExtractedTable("VendInvoiceInfoTable", null, "x", new[]
                {
                    new ExtractedTableField("Num", "String", "VendInvoiceId", null, false),
                    new ExtractedTableField("InvoiceAccount", "String", "VendInvoiceAccount", null, true),
                }),
            },
            Enums = new[] { new ExtractedEnum("CustAccountStatus", null, Array.Empty<ExtractedEnumValue>()) },
            Edts = new[] { new ExtractedEdt("CustAccount", null, "String", null, 20) },
            Forms = new[] { new ExtractedForm("FmVehicleList", "x", Array.Empty<ExtractedFormDataSource>()) },
        });

        // … and a custom model this installation owns.
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            Publisher = "Contoso",
            Layer = "usr",
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmVehicle", null, "x", Array.Empty<ExtractedTableField>()) },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", _prevCustomModels);
        Environment.SetEnvironmentVariable("D365FO_PACKAGES_PATH", _prevPackagesPath);
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) { try { File.Delete(p); } catch { } }
        }
        if (Directory.Exists(_journalRoot)) { try { Directory.Delete(_journalRoot, true); } catch { } }
    }

    private const string CustomTableXml =
        "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
        "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name></AxTableField></Fields></AxTable>";

    private const string FormXml =
        "<AxForm><Name>FmVehicleList</Name><DataSources>" +
        "<AxFormDataSource><Name>FmVehicle</Name><Table>FmVehicle</Table></AxFormDataSource>" +
        "</DataSources><Design><Controls>" +
        "<AxFormControl i:type=\"AxFormGridControl\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        "<Name>Grid</Name><Type>Grid</Type><Controls /></AxFormControl>" +
        "</Controls></Design></AxForm>";

    // ---- kind coverage, batching, query and security --------------------------

    [Fact]
    public void A_kind_the_bridge_can_write_is_no_longer_refused_by_a_hand_written_list()
    {
        // SupportedKinds was five entries while the bridge resolves 41 from the registry, so a
        // query - which it can write perfectly well - came back "unsupported kind".
        var capture = new BridgeCapture("<AxQuery><Name>FmVehicleQuery</Name></AxQuery>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "query",
            ObjectName = "FmVehicleQuery",
            Member = "Title",
            Value = "@SYS1",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("updateObject", capture.WriteVerb);
    }

    [Fact]
    public void An_unknown_kind_names_the_near_misses_instead_of_all_41()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "securityprivilage",
            ObjectName = "X",
            Member = "Label",
            Value = "@SYS1",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_batch_applies_every_step_in_one_write()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "batch",
            Model = "FleetCustom",
            Batch = new[]
            {
                new ObjectModifyEngine.ModifyRequest
                {
                    Operation = ObjectModifyEngine.Operation.AddField,
                    Kind = "table", ObjectName = "FmVehicle", Member = "Note", Type = "Notes",
                },
                new ObjectModifyEngine.ModifyRequest
                {
                    Operation = ObjectModifyEngine.Operation.AddIndex,
                    Kind = "table", ObjectName = "FmVehicle", Member = "NoteIdx",
                    Fields = new[] { "Note" },
                },
            },
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        // One write, not two: that is the whole point of batching.
        Assert.Equal(1, capture.WriteCount);

        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Contains(written.Descendants("AxTableField"), e => e.Element("Name")?.Value == "Note");
        Assert.Contains(written.Descendants("AxTableIndex"), e => e.Element("Name")?.Value == "NoteIdx");
    }

    [Fact]
    public void A_refused_step_discards_the_whole_batch_and_writes_nothing()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "batch",
            Model = "FleetCustom",
            Batch = new[]
            {
                new ObjectModifyEngine.ModifyRequest
                {
                    Operation = ObjectModifyEngine.Operation.AddField,
                    Kind = "table", ObjectName = "FmVehicle", Member = "Note", Type = "Notes",
                },
                // Second step refuses: the field does not exist on the table.
                new ObjectModifyEngine.ModifyRequest
                {
                    Operation = ObjectModifyEngine.Operation.AddIndex,
                    Kind = "table", ObjectName = "FmVehicle", Member = "BadIdx",
                    Fields = new[] { "NoSuchField" },
                },
            },
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        // Nothing written at all - the first step's field must not reach the AOT on its own.
        Assert.Null(capture.WriteVerb);
        Assert.Contains("NOTHING was written", result.Error!.Hint);
    }

    [Fact]
    public void Add_query_range_refuses_to_guess_between_two_datasources()
    {
        var capture = new BridgeCapture(
            "<AxQuery><Name>FmVehicleQuery</Name><DataSources>" +
            "<AxQuerySimpleDataSource><Name>FmVehicle</Name></AxQuerySimpleDataSource>" +
            "<AxQuerySimpleDataSource><Name>FmRental</Name></AxQuerySimpleDataSource>" +
            "</DataSources></AxQuery>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddQueryRange,
            Kind = "query",
            ObjectName = "FmVehicleQuery",
            Member = "VehicleId",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        // A range on the wrong datasource returns the wrong rows silently, so guessing is worse
        // than refusing.
        Assert.False(result.Ok);
        Assert.Contains("--data-source", result.Error!.Message);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_query_range_uses_the_only_datasource_without_being_told()
    {
        var capture = new BridgeCapture(
            "<AxQuery><Name>FmVehicleQuery</Name><DataSources>" +
            "<AxQuerySimpleDataSource><Name>FmVehicle</Name></AxQuerySimpleDataSource>" +
            "</DataSources></AxQuery>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddQueryRange,
            Kind = "query",
            ObjectName = "FmVehicleQuery",
            Member = "VehicleId",
            RangeValue = "!Closed",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var range = written.Descendants("AxQuerySimpleDataSourceRange").Single();
        Assert.Equal("VehicleId", range.Element("Field")!.Value);
        Assert.Equal("!Closed", range.Element("Value")!.Value);
    }

    [Fact]
    public void Add_entry_point_writes_a_grant_not_an_access_level()
    {
        var capture = new BridgeCapture(
            "<AxSecurityPrivilege><Name>FmVehicleMaintain</Name></AxSecurityPrivilege>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntryPoint,
            Kind = "securityprivilege",
            ObjectName = "FmVehicleMaintain",
            Member = "FmVehicleListPage",
            EntryPointType = "MenuItemDisplay",
            Access = "Update",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var reference = written.Descendants("AxSecurityEntryPointReference").Single();

        // There is no AccessLevel member in the security model - writing one grants nothing and
        // reads as a deliberate no-access privilege.
        Assert.Null(reference.Element("AccessLevel"));
        var grant = reference.Element("Grant")!;
        Assert.Equal(new[] { "Read", "Update" }, grant.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("MenuItemDisplay", reference.Element("ObjectType")!.Value);
    }

    // ---- index and enum value properties ----------------------------------------------

    private ToolResult<object> ModifyMemberProperty(BridgeCapture capture, ObjectModifyEngine.Operation operation,
        string kind, string name, string member, string property, string? value = null, bool clear = false,
        string model = "FleetCustom", string? extensionModel = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = kind, ObjectName = name, Member = member, Property = property,
            Value = value, Clear = clear, Model = model, ExtensionModel = extensionModel,
        }, _repo, harness.Client, _journalDb);
    }

    private const string IndexedTableXml =
        "<AxTable><Name>FmVehicle</Name><Indexes><AxTableIndex><Name>VehicleIdx</Name><AllowDuplicates>No</AllowDuplicates>"
        + "<Fields><AxTableIndexField><DataField>VehicleId</DataField></AxTableIndexField></Fields></AxTableIndex></Indexes></AxTable>";

    private const string StatusEnumXml =
        "<AxEnum><Name>FmVehicleStatus</Name><EnumValues>"
        + "<AxEnumValue><Name>Available</Name><Label>@Fleet:Available</Label><Value>0</Value></AxEnumValue>"
        + "<AxEnumValue><Name>Rented</Name><Value>1</Value></AxEnumValue></EnumValues></AxEnum>";

    [Fact]
    public void Index_property_sets_a_contract_property_in_its_canonical_spelling()
    {
        var capture = new BridgeCapture(IndexedTableXml);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetIndexProperty,
            "table", "FmVehicle", "vehicleidx", "alternatekey", "true");

        Assert.True(result.Ok, result.Error?.Message);
        var index = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Indexes")!.Element("AxTableIndex")!;
        Assert.Equal("Yes", index.Element("AlternateKey")!.Value);
    }

    [Fact]
    public void Index_property_clear_removes_the_property()
    {
        var capture = new BridgeCapture(IndexedTableXml);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetIndexProperty,
            "table", "FmVehicle", "VehicleIdx", "AllowDuplicates", clear: true);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AllowDuplicates").SingleOrDefault());
    }

    [Theory]
    [InlineData("Fields", "x")]          // not a property to overwrite
    [InlineData("Uniqueness", "Yes")]    // not in the contract
    [InlineData("IndexType", "Sideways")] // not a value of the enum
    public void Index_property_refuses_what_the_contract_does_not_allow(string property, string value)
    {
        var capture = new BridgeCapture(IndexedTableXml);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetIndexProperty,
            "table", "FmVehicle", "VehicleIdx", property, value);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void An_index_of_the_base_table_is_not_changed_through_the_extension()
    {
        var capture = new BridgeCapture(readXml: null);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetIndexProperty,
            "table", "VendInvoiceInfoTable", "NumIdx", "Enabled", "No", model: "ApplicationSuite", extensionModel: "FleetCustom");

        Assert.False(result.Ok);
        Assert.Contains("extension", result.Error!.Hint, StringComparison.Ordinal);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Enum_value_property_sets_the_label_of_one_value()
    {
        var capture = new BridgeCapture(StatusEnumXml);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetEnumValueProperty,
            "enum", "FmVehicleStatus", "Rented", "Label", "@Fleet:Rented");

        Assert.True(result.Ok, result.Error?.Message);
        var value = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("EnumValues")!.Elements()
            .Single(e => e.Element("Name")!.Value == "Rented");
        Assert.Equal("@Fleet:Rented", value.Element("Label")!.Value);
    }

    [Theory]
    [InlineData("Value")]
    [InlineData("Name")]
    public void Enum_value_property_does_not_renumber_or_rename_a_value(string property)
    {
        var capture = new BridgeCapture(StatusEnumXml);

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetEnumValueProperty,
            "enum", "FmVehicleStatus", "Rented", property, "5");

        Assert.False(result.Ok);
        Assert.Contains("add-enum-value", result.Error!.Hint, StringComparison.Ordinal);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Enum_value_property_needs_a_value_or_clear_but_not_both()
    {
        var neither = ModifyMemberProperty(new BridgeCapture(StatusEnumXml), ObjectModifyEngine.Operation.SetEnumValueProperty,
            "enum", "FmVehicleStatus", "Rented", "Label");
        var both = ModifyMemberProperty(new BridgeCapture(StatusEnumXml), ObjectModifyEngine.Operation.SetEnumValueProperty,
            "enum", "FmVehicleStatus", "Rented", "Label", "@Fleet:Rented", clear: true);

        Assert.Equal(D365FoErrorCodes.BadInput, neither.Error!.Code);
        Assert.Equal(D365FoErrorCodes.BadInput, both.Error!.Code);
    }

    [Fact]
    public void Enum_value_property_on_a_missing_value_is_member_not_found()
    {
        var result = ModifyMemberProperty(new BridgeCapture(StatusEnumXml), ObjectModifyEngine.Operation.SetEnumValueProperty,
            "enum", "FmVehicleStatus", "Scrapped", "Label", "@Fleet:Scrapped");

        Assert.Equal(D365FoErrorCodes.MemberNotFound, result.Error!.Code);
    }

    // ---- full-text indexes and table-to-map mappings ---------------------------------

    private const string RentalTableXml =
        "<AxTable><Name>FmRental</Name><Fields>"
        + "<AxTableField i:type=\"AxTableFieldString\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>RentalId</Name></AxTableField>"
        + "<AxTableField i:type=\"AxTableFieldString\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>Description</Name></AxTableField>"
        + "<AxTableField i:type=\"AxTableFieldString\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>CustAccount</Name></AxTableField>"
        + "</Fields></AxTable>";

    private ToolResult<object> ModifyTableMapping(BridgeCapture capture, ObjectModifyEngine.Operation operation,
        string member, string[]? fields = null, string table = "FmRental", string model = "FleetCustom", string? extensionModel = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = "table", ObjectName = table, Member = member, Fields = fields,
            Model = model, ExtensionModel = extensionModel,
        }, _repo, harness.Client, _journalDb);
    }

    private void SeedRentalMap() =>
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            Publisher = "Contoso",
            Layer = "usr",
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmVehicle", null, "x", Array.Empty<ExtractedTableField>()) },
            Maps = new[]
            {
                new ExtractedMap("FmRentalMap", null, null, new[]
                {
                    new ExtractedMapField("Id", "String", null, null),
                    new ExtractedMapField("AccountNum", "String", null, null),
                }),
            },
        });

    [Fact]
    public void Add_full_text_index_writes_the_shipped_shape()
    {
        var capture = new BridgeCapture(RentalTableXml);

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddFullTextIndex, "FullTextIdx", ["Description"]);

        Assert.True(result.Ok, result.Error?.Message);
        var index = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("FullTextIndexes")!.Element("AxTableFullTextIndex")!;
        Assert.Equal("FullTextIdx", index.Element("Name")!.Value);
        Assert.Equal("Description", index.Element("Fields")!.Element("AxTableIndexField")!.Element("DataField")!.Value);
    }

    [Fact]
    public void A_table_takes_one_full_text_index_only()
    {
        var capture = new BridgeCapture(RentalTableXml.Replace("</AxTable>",
            "<FullTextIndexes><AxTableFullTextIndex><Name>FullTextIdx</Name></AxTableFullTextIndex></FullTextIndexes></AxTable>"));

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddFullTextIndex, "SecondIdx", ["Description"]);

        Assert.False(result.Ok);
        Assert.Contains("only one", result.Error!.Message, StringComparison.Ordinal);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void A_full_text_index_on_a_field_the_table_lacks_is_refused()
    {
        var capture = new BridgeCapture(RentalTableXml);

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddFullTextIndex, "FullTextIdx", ["Notes"]);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
    }

    [Fact]
    public void A_table_of_another_model_gets_the_full_text_index_in_its_extension()
    {
        var capture = new BridgeCapture(readXml: null);

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddFullTextIndex, "FullTextIdx", ["Num"],
            table: "VendInvoiceInfoTable", model: "ApplicationSuite", extensionModel: "FleetCustom");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("tableextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Contains(XDocument.Parse((string)capture.WriteArgs["xml"]!).Descendants(), e => e.Name.LocalName == "AxTableFullTextIndex");
    }

    [Fact]
    public void An_extension_does_not_add_a_second_full_text_index_to_the_table()
    {
        var capture = new BridgeCapture("<AxTable><Name>VendInvoiceInfoTable</Name><FullTextIndexes><AxTableFullTextIndex>"
            + "<Name>FullTextIdx</Name></AxTableFullTextIndex></FullTextIndexes></AxTable>");

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddFullTextIndex, "ExtIdx", ["Num"],
            table: "VendInvoiceInfoTable", model: "ApplicationSuite", extensionModel: "FleetCustom");

        Assert.False(result.Ok);
        Assert.Contains("VendInvoiceInfoTable already has full-text index 'FullTextIdx'", result.Error!.Message, StringComparison.Ordinal);
        Assert.Null(capture.WriteArgs);
    }

    // CustInvoiceStandardLineTemplate maps CustInvoiceLineMap.TaxItemGroup to a field it inherits.
    [Fact]
    public void Add_mapping_takes_a_field_the_table_inherits()
    {
        SeedRentalMap();
        _repo.ApplyExtract(ExtractBatch.Empty("FleetBase") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmContract", null, "x", new[] { new ExtractedTableField("Owner", "String", null, null, false) }) },
        });
        var xml = RentalTableXml.Replace("</Name><Fields>", "</Name><Extends>FmContract</Extends><Fields>", StringComparison.Ordinal);

        var inherited = ModifyTableMapping(new BridgeCapture(xml), ObjectModifyEngine.Operation.AddMapping, "FmRentalMap", ["AccountNum=Owner"]);
        Assert.True(inherited.Ok, inherited.Error?.Message);

        var unknown = ModifyTableMapping(new BridgeCapture(xml), ObjectModifyEngine.Operation.AddMapping, "FmRentalMap", ["AccountNum=Nonsense"]);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, unknown.Error!.Code);
    }

    [Fact]
    public void Add_mapping_pairs_the_map_field_with_the_table_field()
    {
        SeedRentalMap();
        var capture = new BridgeCapture(RentalTableXml);

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddMapping, "FmRentalMap",
            ["Id=RentalId", "AccountNum=CustAccount"]);

        Assert.True(result.Ok, result.Error?.Message);
        var mapping = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Mappings")!.Element("AxTableMapping")!;
        Assert.Equal("FmRentalMap", mapping.Element("MappingTable")!.Value);
        var first = mapping.Element("Connections")!.Elements("AxTableMappingConnection").First();
        // MapField is the map's field, MapFieldTo the table's, as CustTrans maps to CustVendTrans.
        Assert.Equal("Id", first.Element("MapField")!.Value);
        Assert.Equal("RentalId", first.Element("MapFieldTo")!.Value);
    }

    [Fact]
    public void Add_mapping_adds_to_and_repoints_an_existing_mapping()
    {
        SeedRentalMap();
        var capture = new BridgeCapture(RentalTableXml.Replace("</AxTable>",
            "<Mappings><AxTableMapping><MappingTable>FmRentalMap</MappingTable><Connections>"
            + "<AxTableMappingConnection><MapField>Id</MapField><MapFieldTo>Description</MapFieldTo></AxTableMappingConnection>"
            + "</Connections></AxTableMapping></Mappings></AxTable>"));

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddMapping, "FmRentalMap",
            ["Id=RentalId", "AccountNum=CustAccount"]);

        Assert.True(result.Ok, result.Error?.Message);
        var mappings = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Mappings")!.Elements().ToList();
        var connections = Assert.Single(mappings).Element("Connections")!.Elements().ToList();
        Assert.Equal(2, connections.Count);
        Assert.Equal("RentalId", connections.Single(c => c.Element("MapField")!.Value == "Id").Element("MapFieldTo")!.Value);
    }

    [Fact]
    public void Add_mapping_refuses_a_field_the_indexed_map_lacks()
    {
        SeedRentalMap();
        var capture = new BridgeCapture(RentalTableXml);

        var result = ModifyTableMapping(capture, ObjectModifyEngine.Operation.AddMapping, "FmRentalMap", ["Code=RentalId"]);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
        Assert.Contains("AccountNum, Id", result.Error.Hint, StringComparison.Ordinal);   // there is no `get map` to send the caller to
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Remove_mapping_and_full_text_index_take_the_member_out()
    {
        var xml = RentalTableXml.Replace("</AxTable>",
            "<FullTextIndexes><AxTableFullTextIndex><Name>FullTextIdx</Name></AxTableFullTextIndex></FullTextIndexes>"
            + "<Mappings><AxTableMapping><MappingTable>FmRentalMap</MappingTable></AxTableMapping></Mappings></AxTable>");

        var capture = new BridgeCapture(xml);
        var mapping = ModifyTableMapping(capture, ObjectModifyEngine.Operation.RemoveMapping, "fmrentalmap");
        Assert.True(mapping.Ok, mapping.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Mappings"));

        var capture2 = new BridgeCapture(xml);
        var index = ModifyTableMapping(capture2, ObjectModifyEngine.Operation.RemoveFullTextIndex, "FullTextIdx");
        Assert.True(index.Ok, index.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture2.WriteArgs!["xml"]!).Root!.Element("FullTextIndexes"));
    }

    [Theory]
    [InlineData(ObjectModifyEngine.Operation.AddMapping, "Id")]         // no '='
    [InlineData(ObjectModifyEngine.Operation.AddMapping, "=RentalId")]  // no map field
    public void Add_mapping_refuses_a_connection_it_cannot_read(ObjectModifyEngine.Operation operation, string connection)
    {
        var capture = new BridgeCapture(RentalTableXml);

        var result = ModifyTableMapping(capture, operation, "FmRentalMap", [connection]);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    // ---- query data sources and fields -------------------------------------------

    private const string RentalQueryXml =
        "<AxQuery xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" i:type=\"AxQuerySimple\"><Name>FmRentalQuery</Name>"
        + "<DataSources><AxQuerySimpleRootDataSource><Name>FmRental</Name><DynamicFields>Yes</DynamicFields><Table>FmRental</Table>"
        + "<DataSources><AxQuerySimpleEmbeddedDataSource><Name>FmVehicle</Name><DynamicFields>Yes</DynamicFields>"
        + "<Table>FmVehicle</Table><JoinMode>InnerJoin</JoinMode><UseRelations>Yes</UseRelations></AxQuerySimpleEmbeddedDataSource>"
        + "</DataSources></AxQuerySimpleRootDataSource></DataSources></AxQuery>";

    private ToolResult<object> ModifyQuery(BridgeCapture capture, ObjectModifyEngine.Operation operation, string member,
        string? table = null, string? parent = null, string? joinMode = null, string[]? links = null,
        string? dataSource = null, string model = "FleetCustom", string? extensionModel = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = "query", ObjectName = "FmRentalQuery", Member = member,
            Table = table, JoinSource = parent, LinkType = joinMode, Fields = links, DataSourceName = dataSource,
            Model = model, ExtensionModel = extensionModel,
        }, _repo, harness.Client, _journalDb);
    }

    private static XElement QueryDataSource(BridgeCapture capture, string name) =>
        XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants()
            .Single(e => e.Name.LocalName.EndsWith("DataSource", StringComparison.Ordinal) && e.Element("Name")?.Value == name);

    [Fact]
    public void Add_query_data_source_joins_under_a_nested_data_source_with_explicit_links()
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryDataSource, "FmTruck",
            table: "FmTruck", parent: "FmVehicle", joinMode: "outerjoin", links: ["VehicleId=VehicleId"]);

        Assert.True(result.Ok, result.Error?.Message);
        var added = QueryDataSource(capture, "FmTruck");
        Assert.Equal("AxQuerySimpleEmbeddedDataSource", added.Name.LocalName);
        Assert.Equal("FmVehicle", added.Parent!.Parent!.Element("Name")!.Value);
        Assert.Equal("OuterJoin", added.Element("JoinMode")!.Value);
        Assert.Null(added.Element("UseRelations"));
        var relation = added.Element("Relations")!.Element("AxQuerySimpleDataSourceRelation")!;
        // Field is the parent's field, RelatedField the joined data source's, as shipped queries have it.
        Assert.Equal("VehicleId", relation.Element("Field")!.Value);
        Assert.Equal("FmVehicle", relation.Element("JoinDataSource")!.Value);
        Assert.Equal("VehicleId", relation.Element("RelatedField")!.Value);
        Assert.Equal("VehicleId", relation.Element("Name")!.Value);
    }

    [Fact]
    public void Add_query_data_source_without_links_uses_the_table_relations_under_the_only_root()
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryDataSource, "CustTable", table: "CustTable");

        Assert.True(result.Ok, result.Error?.Message);
        var added = QueryDataSource(capture, "CustTable");
        Assert.Equal("FmRental", added.Parent!.Parent!.Element("Name")!.Value);
        Assert.Equal("InnerJoin", added.Element("JoinMode")!.Value);
        Assert.Equal("Yes", added.Element("UseRelations")!.Value);
        Assert.Equal("Yes", added.Element("DynamicFields")!.Value);
    }

    [Fact]
    public void The_first_data_source_of_an_empty_query_is_its_root()
    {
        var capture = new BridgeCapture("<AxQuery xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" i:type=\"AxQuerySimple\"><Name>FmRentalQuery</Name></AxQuery>");

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryDataSource, "FmVehicle", table: "FmVehicle");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("AxQuerySimpleRootDataSource", QueryDataSource(capture, "FmVehicle").Name.LocalName);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("TABLE_NOT_INDEXED", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FmVehicle", "FmTruck", null, null)]          // name taken by a nested data source
    [InlineData("FmTruck", "FmTruck", "NoSuchParent", null)]  // unknown parent
    [InlineData("FmTruck", "FmTruck", null, "Sideways")]      // unknown join mode
    public void Add_query_data_source_refuses_what_it_cannot_write(string name, string table, string? parent, string? joinMode)
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryDataSource, name,
            table: table, parent: parent, joinMode: joinMode);

        Assert.False(result.Ok);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void A_query_of_another_model_is_not_changed_through_its_extension()
    {
        var capture = new BridgeCapture(readXml: null);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryDataSource, "FmTruck",
            table: "FmTruck", model: "ApplicationSuite", extensionModel: "FleetCustom");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("generate extension Query", result.Error.Hint, StringComparison.Ordinal);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Remove_query_data_source_removes_a_nested_one_and_drops_the_empty_container()
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.RemoveQueryDataSource, "fmvehicle");

        Assert.True(result.Ok, result.Error?.Message);
        var root = QueryDataSource(capture, "FmRental");
        Assert.Null(root.Element("DataSources"));
    }

    [Fact]
    public void Add_query_field_lists_the_field_and_turns_dynamic_fields_off()
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryField, "VehicleId", dataSource: "FmVehicle");

        Assert.True(result.Ok, result.Error?.Message);
        var ds = QueryDataSource(capture, "FmVehicle");
        Assert.Equal("No", ds.Element("DynamicFields")!.Value);
        var field = ds.Element("Fields")!.Element("AxQuerySimpleDataSourceField")!;
        Assert.Equal("VehicleId", field.Element("Field")!.Value);
        Assert.Equal("VehicleId", field.Element("Name")!.Value);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("DYNAMIC_FIELDS_OFF", StringComparison.Ordinal));
    }

    // The metadata model keys fields and relations by Name: with two that have none, the provider
    // refuses the query ("Element named: '' of type 'AxQuerySimpleDataSourceField' already exists").
    [Fact]
    public void Query_fields_and_links_each_have_a_name_of_their_own()
    {
        var links = new BridgeCapture(RentalQueryXml);
        var joined = ModifyQuery(links, ObjectModifyEngine.Operation.AddQueryDataSource, "FmTruck",
            table: "FmTruck", links: ["VehicleId=VehicleId", "VehicleId=TruckId", "Plate=Plate"]);
        Assert.True(joined.Ok, joined.Error?.Message);
        Assert.Equal(["VehicleId", "VehicleId_1", "Plate"],
            QueryDataSource(links, "FmTruck").Element("Relations")!.Elements().Select(e => e.Element("Name")?.Value));

        var fields = new BridgeCapture(RentalQueryXml);
        using var harness = FakeBridge.Create(fields.Respond);
        ObjectModifyEngine.ModifyRequest Step(string field) => new()
        {
            Operation = ObjectModifyEngine.Operation.AddQueryField, Kind = "query", ObjectName = "FmRentalQuery",
            Member = field, DataSourceName = "FmVehicle",
        };
        var listed = ObjectModifyEngine.ModifyCore(Step("batch") with
        {
            Model = "FleetCustom", Batch = [Step("VehicleId"), Step("Plate")],
        }, _repo, harness.Client, _journalDb);
        Assert.True(listed.Ok, listed.Error?.Message);
        Assert.Equal(["VehicleId", "Plate"],
            QueryDataSource(fields, "FmVehicle").Element("Fields")!.Elements().Select(e => e.Element("Name")?.Value));
    }

    [Fact]
    public void Removing_a_query_data_source_names_what_still_uses_it()
    {
        var capture = new BridgeCapture(RentalQueryXml.Replace("</AxQuerySimpleRootDataSource>",
            "<OrderBy><AxQuerySimpleOrderByField><Name>Plate</Name><DataSource>FmVehicle</DataSource><Field>Plate</Field>"
            + "</AxQuerySimpleOrderByField></OrderBy></AxQuerySimpleRootDataSource>", StringComparison.Ordinal));

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.RemoveQueryDataSource, "FmVehicle");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings ?? [], w =>
            w.StartsWith("DATA_SOURCE_STILL_USED", StringComparison.Ordinal) && w.Contains("OrderBy 'Plate' (FmVehicle)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_query_field_the_table_inherits_is_not_reported_as_unknown()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            IsCustom = true,
            Tables = new[]
            {
                new ExtractedTable("FmAsset", null, "x", new[] { new ExtractedTableField("Owner", "String", null, null, false) }),
                new ExtractedTable("FmVehicle", null, "x", new[] { new ExtractedTableField("Plate", "String", null, null, false) }) { TableExtends = "FmAsset" },
            },
        });
        string[] Unknown(string field) => (ModifyQuery(new BridgeCapture(RentalQueryXml), ObjectModifyEngine.Operation.AddQueryField,
            field, dataSource: "FmVehicle").Warnings ?? []).Where(w => w.StartsWith("FIELD_NOT_INDEXED", StringComparison.Ordinal)).ToArray();

        Assert.Empty(Unknown("Owner"));
        Assert.Single(Unknown("Nonsense"));
    }

    [Fact]
    public void Add_query_field_needs_the_data_source_when_the_query_has_several()
    {
        var capture = new BridgeCapture(RentalQueryXml);

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.AddQueryField, "VehicleId");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void Removing_the_last_listed_field_turns_dynamic_fields_back_on()
    {
        var capture = new BridgeCapture(
            "<AxQuery xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" i:type=\"AxQuerySimple\"><Name>FmRentalQuery</Name>"
            + "<DataSources><AxQuerySimpleRootDataSource><Name>FmRental</Name><DynamicFields>No</DynamicFields>"
            + "<Fields><AxQuerySimpleDataSourceField><Field>RentalId</Field></AxQuerySimpleDataSourceField></Fields>"
            + "<Table>FmRental</Table></AxQuerySimpleRootDataSource></DataSources></AxQuery>");

        var result = ModifyQuery(capture, ObjectModifyEngine.Operation.RemoveQueryField, "RentalId");

        Assert.True(result.Ok, result.Error?.Message);
        var ds = QueryDataSource(capture, "FmRental");
        Assert.Null(ds.Element("Fields"));
        Assert.Equal("Yes", ds.Element("DynamicFields")!.Value);
    }

    // ---- service operations and service group members ---------------------------

    private const string ServiceXml =
        "<AxService><Name>FmRentalService</Name><Class>FmRentalServiceClass</Class>"
        + "<ExternalName>FmRentalService</ExternalName><ServiceOperations>"
        + "<AxServiceOperation><Name>getRental</Name><Method>getRental</Method></AxServiceOperation>"
        + "</ServiceOperations></AxService>";

    private void SeedRentalService() =>
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            Publisher = "Contoso",
            Layer = "usr",
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmVehicle", null, "x", Array.Empty<ExtractedTableField>()) },
            Classes = new[]
            {
                new ExtractedClass("FmRentalServiceClass", null, false, false, null, new[]
                {
                    new ExtractedMethod("getRental", "public FmRentalContract getRental(str _id)", "FmRentalContract", false),
                    new ExtractedMethod("closeRental", "public void closeRental(str _id)", "void", false),
                }),
            },
            Services = new[]
            {
                new ExtractedService("FmRentalService", "FmRentalServiceClass", null,
                    new[] { new ExtractedServiceOperation("getRental", "getRental") }),
            },
            ServiceGroups = new[] { new ExtractedServiceGroup("FmRentalServices", null, new[] { "FmRentalService" }) },
        });

    private ToolResult<object> ModifyService(BridgeCapture capture, ObjectModifyEngine.Operation operation,
        string kind, string name, string member, string? method = null, string? subscriberAccess = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = kind, ObjectName = name, Member = member,
            ServiceMethod = method, SubscriberAccess = subscriberAccess, Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void Add_service_operation_names_the_operation_and_the_method_it_calls()
    {
        SeedRentalService();
        var capture = new BridgeCapture(ServiceXml);

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddServiceOperation,
            "service", "FmRentalService", "close", method: "closeRental");

        Assert.True(result.Ok, result.Error?.Message);
        var added = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Element("ServiceOperations")!.Elements("AxServiceOperation").Last();
        Assert.Equal("close", added.Element("Name")!.Value);
        Assert.Equal("closeRental", added.Element("Method")!.Value);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("SERVICE_METHOD_NOT_FOUND", StringComparison.Ordinal));
    }

    [Fact]
    public void An_operation_whose_method_the_class_lacks_is_written_with_a_warning()
    {
        SeedRentalService();
        var capture = new BridgeCapture(ServiceXml);

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddServiceOperation,
            "service", "FmRentalService", "extendRental");

        Assert.True(result.Ok, result.Error?.Message);
        var added = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Element("ServiceOperations")!.Elements().Last();
        Assert.Equal("extendRental", added.Element("Method")!.Value);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("SERVICE_METHOD_NOT_FOUND", StringComparison.Ordinal));
    }

    private static readonly string[] SixPermissions = ["Correct", "Create", "Delete", "Invoke", "Read", "Update"];

    private static void AssertGrant(XElement? grant, string expected)
    {
        Assert.NotNull(grant);
        Assert.Equal(SixPermissions, grant!.Elements().Select(e => e.Name.LocalName));
        Assert.All(grant.Elements(), e => Assert.Equal(expected, e.Value));
    }

    [Theory]
    [InlineData("Invoke", "Allow")]
    [InlineData("No Access", "Deny")]
    public void Subscriber_access_is_written_as_the_six_permissions_visual_studio_writes(string level, string expected)
    {
        var capture = new BridgeCapture(ServiceXml);

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddServiceOperation,
            "service", "FmRentalService", "closeRental", subscriberAccess: level);

        Assert.True(result.Ok, result.Error?.Message);
        var added = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("ServiceOperations")!.Elements().Last();
        AssertGrant(added.Element("SubscriberAccessLevel"), expected);
    }

    [Fact]
    public void A_subscriber_access_level_an_operation_does_not_take_is_refused()
    {
        var capture = new BridgeCapture(ServiceXml);

        var added = ModifyService(capture, ObjectModifyEngine.Operation.AddServiceOperation,
            "service", "FmRentalService", "closeRental", subscriberAccess: "Read");
        var changed = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetServiceOperationProperty,
            "service", "FmRentalService", "getRental", "SubscriberAccessLevel", "Read");

        Assert.All(new[] { added, changed }, r =>
        {
            Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
            Assert.Contains("Unset, NoAccess, Invoke", r.Error.Hint);
        });
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Service_operation_property_replaces_the_subscriber_access_of_an_existing_operation()
    {
        var capture = new BridgeCapture(ServiceXml.Replace("<Method>getRental</Method>",
            "<Method>getRental</Method><SubscriberAccessLevel><Read>Allow</Read></SubscriberAccessLevel>"));

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetServiceOperationProperty,
            "service", "FmRentalService", "getRental", "subscriberaccesslevel", "Invoke");

        Assert.True(result.Ok, result.Error?.Message);
        var operation = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxServiceOperation").Single();
        AssertGrant(Assert.Single(operation.Elements("SubscriberAccessLevel")), "Allow");
        Assert.Contains("oldValue = Read=Allow", result.Data!.ToString());
    }

    [Fact]
    public void Unset_subscriber_access_removes_the_element()
    {
        var capture = new BridgeCapture(ServiceXml.Replace("<Method>getRental</Method>",
            "<Method>getRental</Method><SubscriberAccessLevel><Invoke>Allow</Invoke></SubscriberAccessLevel>"));

        var result = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetServiceOperationProperty,
            "service", "FmRentalService", "getRental", "SubscriberAccessLevel", "Unset");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("SubscriberAccessLevel"));
    }

    [Fact]
    public void An_operation_cannot_lose_its_method_and_a_method_the_class_lacks_is_reported()
    {
        SeedRentalService();
        var capture = new BridgeCapture(ServiceXml);

        var cleared = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetServiceOperationProperty,
            "service", "FmRentalService", "getRental", "Method", clear: true);
        Assert.Equal(D365FoErrorCodes.BadInput, cleared.Error!.Code);
        Assert.Null(capture.WriteArgs);

        var changed = ModifyMemberProperty(capture, ObjectModifyEngine.Operation.SetServiceOperationProperty,
            "service", "FmRentalService", "getRental", "Method", "noSuchMethod");
        Assert.True(changed.Ok, changed.Error?.Message);
        Assert.Contains(changed.Warnings ?? [], w => w.StartsWith("SERVICE_METHOD_NOT_FOUND", StringComparison.Ordinal));
    }

    [Fact]
    public void Setting_an_operation_property_on_the_service_names_the_command_that_does_it()
    {
        var capture = new BridgeCapture(ServiceXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty, Kind = "service", ObjectName = "FmRentalService",
            Member = "SubscriberAccessLevel", Value = "Invoke", Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Contains("modify service-operation-property FmRentalService", result.Error!.Hint);
    }

    // ---- service operation entry points ----------------------------------------

    private const string RentalPrivilegeXml = "<AxSecurityPrivilege><Name>FmRentalProcess</Name></AxSecurityPrivilege>";

    private ToolResult<object> ModifyEntryPoint(BridgeCapture capture, ObjectModifyEngine.Operation operation,
        string member, string? entryMethod, string? access = null, string? type = "ServiceOperation")
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = "securityprivilege", ObjectName = "FmRentalProcess", Member = member,
            EntryPointType = type, EntryMethod = entryMethod, Access = access, Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void A_service_operation_entry_point_names_its_operation_and_grants_invoke()
    {
        SeedRentalService();
        var capture = new BridgeCapture(RentalPrivilegeXml);

        var result = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.AddEntryPoint, "FmRentalService", "getRental");

        Assert.True(result.Ok, result.Error?.Message);
        var entry = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxSecurityEntryPointReference").Single();
        Assert.Equal(new[] { "Name", "Grant", "ObjectChildName", "ObjectName", "ObjectType" }, entry.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("getRental", entry.Element("ObjectChildName")!.Value);
        Assert.Equal("FmRentalService", entry.Element("ObjectName")!.Value);
        AssertGrant(entry.Element("Grant"), "Allow");
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("SERVICE_", StringComparison.Ordinal));
    }

    [Fact]
    public void A_service_operation_entry_point_without_its_operation_is_refused_with_the_operations()
    {
        SeedRentalService();
        var capture = new BridgeCapture(RentalPrivilegeXml);

        var result = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.AddEntryPoint, "FmRentalService", null);

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("getRental", result.Error.Hint);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void An_entry_method_on_a_menu_item_is_refused_instead_of_dropped()
    {
        var capture = new BridgeCapture(RentalPrivilegeXml);

        var result = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.AddEntryPoint, "FmRental", "getRental", type: "MenuItemDisplay");

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void A_service_grant_without_invoke_or_with_an_unknown_operation_is_written_with_a_warning()
    {
        SeedRentalService();
        var capture = new BridgeCapture(RentalPrivilegeXml);

        var result = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.AddEntryPoint, "FmRentalService", "extendRental", "Delete");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("SERVICE_INVOKE_NOT_GRANTED", StringComparison.Ordinal));
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("SERVICE_OPERATION_NOT_FOUND", StringComparison.Ordinal));
        Assert.Empty(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("Invoke"));
    }

    private const string TwoOperationsPrivilegeXml =
        "<AxSecurityPrivilege><Name>FmRentalProcess</Name><EntryPoints>"
        + "<AxSecurityEntryPointReference><Name>getRental</Name><ObjectChildName>getRental</ObjectChildName>"
        + "<ObjectName>FmRentalService</ObjectName><ObjectType>ServiceOperation</ObjectType></AxSecurityEntryPointReference>"
        + "<AxSecurityEntryPointReference><Name>closeRental</Name><ObjectChildName>closeRental</ObjectChildName>"
        + "<ObjectName>FmRentalService</ObjectName><ObjectType>ServiceOperation</ObjectType></AxSecurityEntryPointReference>"
        + "</EntryPoints></AxSecurityPrivilege>";

    [Fact]
    public void The_same_operation_twice_is_refused_and_the_same_name_on_another_service_is_not()
    {
        var twice = new BridgeCapture(TwoOperationsPrivilegeXml);
        var again = ModifyEntryPoint(twice, ObjectModifyEngine.Operation.AddEntryPoint, "FmRentalService", "GETRENTAL");
        Assert.Equal(D365FoErrorCodes.AlreadyExists, again.Error!.Code);
        Assert.Null(twice.WriteArgs);

        var other = new BridgeCapture(TwoOperationsPrivilegeXml);
        var result = ModifyEntryPoint(other, ObjectModifyEngine.Operation.AddEntryPoint, "FmOtherService", "getRental");
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("FmOtherServicegetRental", XDocument.Parse((string)other.WriteArgs!["xml"]!)
            .Descendants("AxSecurityEntryPointReference").Last().Element("Name")!.Value);
    }

    [Fact]
    public void Revoking_a_service_with_several_operations_does_not_guess_which_one()
    {
        var capture = new BridgeCapture(TwoOperationsPrivilegeXml);
        var guess = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.RemoveEntryPoint, "FmRentalService", null, type: null);
        Assert.Equal(D365FoErrorCodes.BadInput, guess.Error!.Code);
        Assert.Contains("closeRental", guess.Error.Hint);
        Assert.Null(capture.WriteArgs);

        var named = ModifyEntryPoint(capture, ObjectModifyEngine.Operation.RemoveEntryPoint, "FmRentalService", "closeRental", type: null);
        Assert.True(named.Ok, named.Error?.Message);
        Assert.Equal("getRental", XDocument.Parse((string)capture.WriteArgs!["xml"]!)
            .Descendants("AxSecurityEntryPointReference").Single().Element("Name")!.Value);
    }

    [Fact]
    public void A_batch_step_carries_the_entry_method_and_the_subscriber_access()
    {
        var steps = BatchStepParser.Parse(
            """
            [{"op":"add-entry-point","member":"FmRentalService","type":"ServiceOperation","entryMethod":"getRental"},
             {"op":"add-service-operation","member":"closeRental","subscriberAccess":"Invoke"}]
            """,
            "securityprivilege", "FmRentalProcess", null);

        Assert.Equal("getRental", steps[0].EntryMethod);
        Assert.Equal("Invoke", steps[1].SubscriberAccess);
    }

    [Fact]
    public void An_operation_the_service_already_has_is_refused()
    {
        var capture = new BridgeCapture(ServiceXml);

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddServiceOperation,
            "service", "FmRentalService", "GETRENTAL");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Remove_service_operation_takes_it_out_and_drops_the_empty_collection()
    {
        var capture = new BridgeCapture(ServiceXml);

        var result = ModifyService(capture, ObjectModifyEngine.Operation.RemoveServiceOperation,
            "service", "FmRentalService", "getRental");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("ServiceOperations"));
    }

    [Fact]
    public void Add_group_service_names_the_service_twice_as_shipped_groups_do()
    {
        SeedRentalService();
        var capture = new BridgeCapture("<AxServiceGroup><Name>FmRentalServices</Name><AutoDeploy>Yes</AutoDeploy></AxServiceGroup>");

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddGroupService,
            "servicegroup", "FmRentalServices", "FmRentalService");

        Assert.True(result.Ok, result.Error?.Message);
        var member = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Element("Services")!.Element("AxServiceGroupService")!;
        Assert.Equal("FmRentalService", member.Element("Name")!.Value);
        Assert.Equal("FmRentalService", member.Element("Service")!.Value);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("SERVICE_NOT_INDEXED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_group_service_warns_about_a_service_the_index_does_not_have()
    {
        var capture = new BridgeCapture("<AxServiceGroup><Name>FmRentalServices</Name></AxServiceGroup>");

        var result = ModifyService(capture, ObjectModifyEngine.Operation.AddGroupService,
            "servicegroup", "FmRentalServices", "FmNoSuchService");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("SERVICE_NOT_INDEXED", StringComparison.Ordinal));
    }

    [Fact]
    public void Remove_group_service_finds_the_member_by_its_service()
    {
        var capture = new BridgeCapture("<AxServiceGroup><Name>FmRentalServices</Name><Services>"
            + "<AxServiceGroupService><Name>Rental</Name><Service>FmRentalService</Service></AxServiceGroupService>"
            + "<AxServiceGroupService><Name>FmTruckService</Name><Service>FmTruckService</Service></AxServiceGroupService>"
            + "</Services></AxServiceGroup>");

        var result = ModifyService(capture, ObjectModifyEngine.Operation.RemoveGroupService,
            "servicegroup", "FmRentalServices", "FmRentalService");

        Assert.True(result.Ok, result.Error?.Message);
        var left = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Services")!.Elements().ToList();
        Assert.Equal("FmTruckService", Assert.Single(left).Element("Service")!.Value);

        // The command is `get service-group`; `get servicegroup` does not exist.
        var missing = ModifyService(capture, ObjectModifyEngine.Operation.RemoveGroupService,
            "servicegroup", "FmRentalServices", "FmNoSuchService");
        Assert.Contains("d365fo get service-group FmRentalServices", missing.Error!.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ObjectModifyEngine.Operation.AddServiceOperation, "servicegroup")]
    [InlineData(ObjectModifyEngine.Operation.RemoveServiceOperation, "class")]
    [InlineData(ObjectModifyEngine.Operation.AddGroupService, "service")]
    [InlineData(ObjectModifyEngine.Operation.RemoveGroupService, "table")]
    public void Service_operations_refuse_other_kinds(ObjectModifyEngine.Operation operation, string kind)
    {
        var capture = new BridgeCapture(readXml: null);

        var result = ModifyService(capture, operation, kind, "FmRentalService", "x");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void A_batch_step_takes_the_service_method()
    {
        var steps = BatchStepParser.Parse(
            """[{"operation":"add-service-operation","member":"close","method":"closeRental"}]""",
            "service", "FmRentalService", "FleetCustom");

        var step = Assert.Single(steps);
        Assert.Equal(ObjectModifyEngine.Operation.AddServiceOperation, step.Operation);
        Assert.Equal("closeRental", step.ServiceMethod);
    }

    // ---- privileges in duties and roles, duties in roles ---------------------------

    /// <summary>A Microsoft duty and role, as the index has them, for the extension cases.</summary>
    private void SeedStandardSecurity() =>
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
        {
            Publisher = "Microsoft",
            Layer = "app",
            IsCustom = false,
            Tables = new[] { new ExtractedTable("CustTable", null, "x", Array.Empty<ExtractedTableField>()) },
            Duties = new[] { new ExtractedSecurityDuty("CustInvoiceInvoiceMaintain", null, new[] { "CustInvoiceJournalView" }) },
            Roles = new[] { new ExtractedSecurityRole("AccountsReceivableClerk", null, new[] { "CustInvoiceInvoiceMaintain" }, Array.Empty<string>()) },
            Privileges = new[] { new ExtractedSecurityPrivilege("CustTableMaintain", null, Array.Empty<ExtractedSecurityEntryPoint>()) },
        });

    private ToolResult<object> ModifySecurity(BridgeCapture capture, ObjectModifyEngine.Operation operation,
        string kind, string name, string member, string? model = null, string? extensionModel = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = kind, ObjectName = name, Member = member,
            Model = model ?? "FleetCustom", ExtensionModel = extensionModel,
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void Add_privilege_puts_a_privilege_reference_in_the_duty()
    {
        var capture = new BridgeCapture("<AxSecurityDuty><Name>FmVehicleMaintain</Name></AxSecurityDuty>");

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.AddPrivilegeReference,
            "duty", "FmVehicleMaintain", "FmVehicleListMaintain");

        Assert.True(result.Ok, result.Error?.Message);
        var reference = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Element("Privileges")!.Elements().Single();
        Assert.Equal("AxSecurityPrivilegeReference", reference.Name.LocalName);
        Assert.Equal("FmVehicleListMaintain", reference.Element("Name")!.Value);
        // The privilege is not indexed: written as given, and said so.
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("PRIVILEGE_NOT_INDEXED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_duty_puts_a_duty_reference_in_the_role()
    {
        SeedStandardSecurity();
        var capture = new BridgeCapture("<AxSecurityRole><Name>FmFleetManager</Name></AxSecurityRole>");

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.AddDutyReference,
            "role", "FmFleetManager", "CustInvoiceInvoiceMaintain");

        Assert.True(result.Ok, result.Error?.Message);
        var reference = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Element("Duties")!.Elements().Single();
        Assert.Equal("AxSecurityDutyReference", reference.Name.LocalName);
        Assert.Equal("CustInvoiceInvoiceMaintain", reference.Element("Name")!.Value);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.Contains("NOT_INDEXED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_privilege_to_a_role_writes_the_role_privileges_collection()
    {
        SeedStandardSecurity();
        var capture = new BridgeCapture("<AxSecurityRole><Name>FmFleetManager</Name></AxSecurityRole>");

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.AddPrivilegeReference,
            "role", "FmFleetManager", "CustTableMaintain");

        Assert.True(result.Ok, result.Error?.Message);
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        Assert.Null(root.Element("Duties"));
        Assert.Equal("CustTableMaintain", root.Element("Privileges")!.Element("AxSecurityPrivilegeReference")!.Element("Name")!.Value);
    }

    [Fact]
    public void A_privilege_the_duty_already_has_is_refused()
    {
        var capture = new BridgeCapture("<AxSecurityDuty><Name>FmVehicleMaintain</Name><Privileges>"
            + "<AxSecurityPrivilegeReference><Name>FmVehicleListMaintain</Name></AxSecurityPrivilegeReference>"
            + "</Privileges></AxSecurityDuty>");

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.AddPrivilegeReference,
            "duty", "FmVehicleMaintain", "FmVehicleListMaintain");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Null(capture.WriteArgs);
    }

    [Fact]
    public void Remove_privilege_takes_the_reference_out_and_drops_the_empty_collection()
    {
        var capture = new BridgeCapture("<AxSecurityDuty><Name>FmVehicleMaintain</Name><Privileges>"
            + "<AxSecurityPrivilegeReference><Name>FmVehicleListMaintain</Name></AxSecurityPrivilegeReference>"
            + "</Privileges></AxSecurityDuty>");

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.RemovePrivilegeReference,
            "duty", "FmVehicleMaintain", "fmvehiclelistmaintain");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("Privileges"));
    }

    [Fact]
    public void A_duty_of_another_model_gets_the_privilege_in_its_extension()
    {
        SeedStandardSecurity();
        var capture = new BridgeCapture(readXml: null);

        var result = ModifySecurity(capture, ObjectModifyEngine.Operation.AddPrivilegeReference,
            "duty", "CustInvoiceInvoiceMaintain", "CustTableMaintain", model: "ApplicationSuite", extensionModel: "FleetCustom");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("securitydutyextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("CustInvoiceInvoiceMaintain.Extension", (string?)capture.WriteArgs["name"]);
        var root = XDocument.Parse((string)capture.WriteArgs["xml"]!).Root!;
        Assert.Equal("CustTableMaintain", root.Descendants().Single(e => e.Name.LocalName == "AxSecurityPrivilegeReference")
            .Elements().Single(e => e.Name.LocalName == "Name").Value);
    }

    [Fact]
    public void An_extension_does_not_repeat_or_remove_a_grant_of_the_object_it_extends()
    {
        SeedStandardSecurity();

        var add = ModifySecurity(new BridgeCapture(readXml: null), ObjectModifyEngine.Operation.AddDutyReference,
            "role", "AccountsReceivableClerk", "CustInvoiceInvoiceMaintain", model: "ApplicationSuite", extensionModel: "FleetCustom");
        Assert.False(add.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, add.Error!.Code);

        var remove = ModifySecurity(new BridgeCapture(readXml: null), ObjectModifyEngine.Operation.RemoveDutyReference,
            "role", "AccountsReceivableClerk", "CustInvoiceInvoiceMaintain", model: "ApplicationSuite", extensionModel: "FleetCustom");
        Assert.False(remove.Ok);
        Assert.Equal(D365FoErrorCodes.MemberNotFound, remove.Error!.Code);
        Assert.Contains("extension only adds", remove.Error.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("duty")]
    [InlineData("privilege")]
    public void Add_duty_applies_to_roles_only(string kind)
    {
        var result = ModifySecurity(new BridgeCapture(readXml: null), ObjectModifyEngine.Operation.AddDutyReference,
            kind, "FmVehicleMaintain", "FmVehicleDuty");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void Add_privilege_does_not_apply_to_a_privilege()
    {
        var result = ModifySecurity(new BridgeCapture(readXml: null), ObjectModifyEngine.Operation.AddPrivilegeReference,
            "privilege", "FmVehicleListMaintain", "FmOther");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    // ---- entity method (OData action) grants -----------------------------------

    private ToolResult<object> GrantMethod(BridgeCapture capture, string method, string? entityAccess = null,
        ObjectModifyEngine.Operation op = ObjectModifyEngine.Operation.AddEntityMethodGrant)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = op,
            Kind = "securityprivilege",
            ObjectName = "FmVehicleEntityMaintain",
            Member = method,
            DataEntity = "FmVehicleEntity",
            Access = entityAccess,
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void Add_entity_method_grant_fits_the_privilege_generate_entity_writes()
    {
        // generate entity writes View and Maintain privileges with an empty <Methods/>; an action
        // added to the entity later is granted into that element.
        var privilege = D365FO.Core.Scaffolding.XppScaffolder.Privilege(
            "FmVehicleEntityMaintain", null, null, dataEntity: "FmVehicleEntity", dataEntityAccess: "maintain");
        var capture = new BridgeCapture(privilege.ToString());

        var result = GrantMethod(capture, "resetCounter");

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var permission = written.Descendants().Single(e => e.Name.LocalName == "AxSecurityDataEntityPermission");
        Assert.Equal(new[] { "Grant", "Name", "Fields", "Methods" }, permission.Elements().Select(e => e.Name.LocalName).ToArray());
        var grant = permission.Descendants().Single(e => e.Name.LocalName == "AxSecurityDataEntityMethodPermission");
        Assert.Equal(new[] { "Grant", "Name" }, grant.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("resetCounter", grant.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal(new[] { "Invoke" }, grant.Elements().First().Elements().Select(e => e.Name.LocalName).ToArray());
        // The entity grant itself is left as it was.
        Assert.Equal(5, permission.Elements().First().Elements().Count());
    }

    [Fact]
    public void Add_entity_method_grant_refuses_a_privilege_without_the_entity_unless_told_which_entity_grant_to_add()
    {
        const string bare = "<AxSecurityPrivilege><Name>FmVehicleEntityMaintain</Name></AxSecurityPrivilege>";

        var refused = GrantMethod(new BridgeCapture(bare), "resetCounter");
        Assert.False(refused.Ok);
        Assert.Equal(D365FoErrorCodes.MemberNotFound, refused.Error!.Code);
        Assert.Contains("--entity-access", refused.Error.Hint);

        var capture = new BridgeCapture(bare);
        var result = GrantMethod(capture, "resetCounter", entityAccess: "view");
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings!, w => w.Contains("added a view grant"));
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var permission = written.Descendants().Single(e => e.Name.LocalName == "AxSecurityDataEntityPermission");
        Assert.Equal(new[] { "Read" }, permission.Elements().First().Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Single(permission.Descendants(), e => e.Name.LocalName == "AxSecurityDataEntityMethodPermission");
    }

    [Fact]
    public void Add_entity_method_grant_refuses_a_duplicate_and_turns_a_listed_grant_without_invoke_into_allow()
    {
        var granted = D365FO.Core.Scaffolding.XppScaffolder.Privilege(
            "FmVehicleEntityMaintain", null, null, dataEntity: "FmVehicleEntity", dataEntityMethods: ["resetCounter"]);
        var duplicate = GrantMethod(new BridgeCapture(granted.ToString()), "ResetCounter");
        Assert.False(duplicate.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, duplicate.Error!.Code);

        var denied = granted.ToString().Replace("<Invoke>Allow</Invoke>", "<Invoke>Deny</Invoke>");
        var capture = new BridgeCapture(denied);
        var result = GrantMethod(capture, "resetCounter");
        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var invoke = written.Descendants().Single(e => e.Name.LocalName == "Invoke");
        Assert.Equal("Allow", invoke.Value);
    }

    [Fact]
    public void Remove_entity_method_grant_takes_out_only_that_method()
    {
        var granted = D365FO.Core.Scaffolding.XppScaffolder.Privilege(
            "FmVehicleEntityMaintain", null, null, dataEntity: "FmVehicleEntity", dataEntityMethods: ["resetCounter", "closeAll"]);
        var capture = new BridgeCapture(granted.ToString());

        var result = GrantMethod(capture, "closeAll", op: ObjectModifyEngine.Operation.RemoveEntityMethodGrant);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var left = written.Descendants().Where(e => e.Name.LocalName == "AxSecurityDataEntityMethodPermission")
            .Select(e => e.Elements().Single(c => c.Name.LocalName == "Name").Value);
        Assert.Equal(new[] { "resetCounter" }, left.ToArray());

        var missing = GrantMethod(new BridgeCapture(granted.ToString()), "nothing", op: ObjectModifyEngine.Operation.RemoveEntityMethodGrant);
        Assert.Equal(D365FoErrorCodes.MemberNotFound, missing.Error!.Code);
    }

    [Fact]
    public void Entity_method_grant_operations_refuse_an_object_that_is_not_a_privilege_and_a_missing_entity()
    {
        using var harness = FakeBridge.Create(new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>").Respond);
        var onTable = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntityMethodGrant,
            Kind = "table", ObjectName = "FmVehicle", Member = "x", DataEntity = "FmVehicleEntity", Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
        Assert.Equal(D365FoErrorCodes.BadInput, onTable.Error!.Code);

        var noEntity = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntityMethodGrant,
            Kind = "securityprivilege", ObjectName = "FmVehicleEntityMaintain", Member = "x", Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
        Assert.Equal(D365FoErrorCodes.BadInput, noEntity.Error!.Code);
        Assert.Equal("add-entity-method-grant", ObjectModifyEngine.OperationName(ObjectModifyEngine.Operation.AddEntityMethodGrant));
    }

    // ---- entity permissions (gap: only view or maintain) -----------------------

    private static string[] EntityGrant(BridgeCapture capture)
    {
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var permission = written.Descendants().Single(e => e.Name.LocalName == "AxSecurityDataEntityPermission");
        Assert.Equal(new[] { "Grant", "Name", "Fields", "Methods" }, permission.Elements().Select(e => e.Name.LocalName).ToArray());
        return permission.Elements().First().Elements()
            .Select(e => $"{e.Name.LocalName}={e.Value}").ToArray();
    }

    [Fact]
    public void Add_entity_permission_adds_the_grant_to_a_privilege_without_the_entity()
    {
        var capture = new BridgeCapture("<AxSecurityPrivilege><Name>FmVehicleEntityMaintain</Name></AxSecurityPrivilege>");

        var result = GrantMethod(capture, "FmVehicleEntity", entityAccess: "Read,Update",
            op: ObjectModifyEngine.Operation.AddEntityPermission);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Read=Allow", "Update=Allow" }, EntityGrant(capture));
    }

    [Fact]
    public void Add_entity_permission_takes_the_entity_as_data_entity_alone_as_a_batch_step_gives_it()
    {
        // A batch or MCP step names the entity with dataEntity, as for the method grants, and no member.
        var capture = new BridgeCapture("<AxSecurityPrivilege><Name>FmVehicleEntityMaintain</Name></AxSecurityPrivilege>");

        var result = GrantMethod(capture, "", entityAccess: "maintain", op: ObjectModifyEngine.Operation.AddEntityPermission);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(5, EntityGrant(capture).Length);
    }

    [Fact]
    public void Add_entity_permission_replaces_the_grant_and_keeps_the_method_grants()
    {
        var maintain = D365FO.Core.Scaffolding.XppScaffolder.Privilege(
            "FmVehicleEntityMaintain", null, null, dataEntity: "FmVehicleEntity", dataEntityAccess: "maintain",
            dataEntityMethods: ["resetCounter"]);
        var capture = new BridgeCapture(maintain.ToString());

        var result = GrantMethod(capture, "FmVehicleEntity", entityAccess: "update",
            op: ObjectModifyEngine.Operation.AddEntityPermission);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Read=Allow", "Update=Allow" }, EntityGrant(capture));
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Single(written.Descendants(), e => e.Name.LocalName == "AxSecurityDataEntityMethodPermission");
        Assert.Contains("\"previousAccess\":\"Correct,Create,Delete,Read,Update\"", System.Text.Json.JsonSerializer.Serialize(result.Data));
    }

    [Fact]
    public void Add_entity_permission_refuses_the_same_grant_invoke_and_a_missing_access()
    {
        var view = D365FO.Core.Scaffolding.XppScaffolder.Privilege(
            "FmVehicleEntityMaintain", null, null, dataEntity: "FmVehicleEntity", dataEntityAccess: "view").ToString();

        var same = GrantMethod(new BridgeCapture(view), "FmVehicleEntity", entityAccess: "Read",
            op: ObjectModifyEngine.Operation.AddEntityPermission);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, same.Error!.Code);

        var invoke = GrantMethod(new BridgeCapture(view), "FmVehicleEntity", entityAccess: "Read,Invoke",
            op: ObjectModifyEngine.Operation.AddEntityPermission);
        Assert.Equal(D365FoErrorCodes.BadInput, invoke.Error!.Code);
        Assert.Contains("add-entity-method-grant", invoke.Error.Message);

        var none = GrantMethod(new BridgeCapture(view), "FmVehicleEntity",
            op: ObjectModifyEngine.Operation.AddEntityPermission);
        Assert.Equal(D365FoErrorCodes.BadInput, none.Error!.Code);
        Assert.Equal("add-entity-permission", ObjectModifyEngine.OperationName(ObjectModifyEngine.Operation.AddEntityPermission));
    }

    [Fact]
    public void Add_entity_method_grant_takes_a_permission_list_for_the_entity_grant()
    {
        var capture = new BridgeCapture("<AxSecurityPrivilege><Name>FmVehicleEntityMaintain</Name></AxSecurityPrivilege>");

        var result = GrantMethod(capture, "resetCounter", entityAccess: "Read,Update");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Read=Allow", "Update=Allow" }, EntityGrant(capture));
    }

    // ---- contract order (the write path had no canonicalisation) --------------

    [Fact]
    public void A_created_collection_lands_in_contract_order_not_at_the_end()
    {
        // AxTable member order ends: DeleteActions, FieldGroups, Fields, FullTextIndexes,
        // Indexes, Mappings, Relations. This table declares Indexes but no Fields, so a naive
        // append puts <Fields> AFTER <Indexes> - and DataContractSerializer skips a child that
        // arrives out of turn, so the field is DROPPED on read while the write reports ok.
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name>" +
            "<Indexes><AxTableIndex><Name>Idx</Name></AxTableIndex></Indexes></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "LicensePlate",
            Type = "Name",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal(
            new[] { "Name", "Fields", "Indexes" },
            written.Root!.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    [Fact]
    public void Add_field_on_a_base_enum_writes_EnumType_not_an_EDT_reference()
    {
        // Issue #233: a base enum is not an EDT. Written as <ExtendedDataType>CustAccountStatus
        // on an AxTableFieldString it is a dangling reference with the wrong column type.
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "AccountStatus",
            Type = "CustAccountStatus",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var field = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxTableField").Single();
        Assert.Equal("AxTableFieldEnum", field.Attribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance"))!.Value);
        Assert.Null(field.Element("ExtendedDataType"));
        Assert.Equal("CustAccountStatus", field.Element("EnumType")!.Value);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("EDT_BASETYPE_UNRESOLVED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_field_on_an_unindexed_type_warns_that_its_type_was_guessed()
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "Odometer",
            Type = "NotIndexedReading",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("EDT_BASETYPE_UNRESOLVED", StringComparison.Ordinal)
                                                  && w.Contains("NotIndexedReading → String", StringComparison.Ordinal));
    }

    [Fact]
    public void A_property_added_to_the_root_lands_in_contract_order()
    {
        // SetProperty inserted straight after <Name>, which for most properties is too early:
        // CacheLookup sorts long after Label in the AxTable contract.
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name><Label>@SYS1</Label></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "CacheLookup",
            Value = "Found",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal(
            new[] { "Name", "Label", "CacheLookup" },
            written.Root!.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    // ---- table structure ------------------------------------------------------

    [Fact]
    public void Add_index_is_unique_by_default_and_keeps_the_field_order_given()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VehicleIdx",
            Fields = new[] { "VIN", "RecId" },
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var index = written.Descendants("AxTableIndex").Single(e => e.Element("Name")?.Value == "VehicleIdx");
        Assert.Equal("No", index.Element("AllowDuplicates")!.Value);
        Assert.Equal(
            new[] { "VIN", "RecId" },
            index.Element("Fields")!.Elements("AxTableIndexField").Select(f => f.Element("DataField")!.Value).ToArray());
    }

    [Fact]
    public void Add_index_refuses_a_field_the_table_does_not_have()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "BadIdx",
            Fields = new[] { "NoSuchField" },
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("FIELD_NOT_FOUND", result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_index_with_duplicates_allowed_says_so_in_the_xml()
    {
        // An absent AllowDuplicates is read back as No, so writing nothing for a non-unique index
        // produced a UNIQUE one while the response said unique:false.
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VinIdx",
            Fields = new[] { "VIN" },
            AllowDuplicates = true,
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var index = written.Descendants("AxTableIndex").Single(e => e.Element("Name")?.Value == "VinIdx");
        Assert.Equal("Yes", index.Element("AllowDuplicates")?.Value);
    }

    private const string VendInvoiceInfoExtensionXml =
        "<AxTableExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>VendInvoiceInfoTable.Extension</Name>" +
        "<Fields><AxTableField i:type=\"AxTableFieldEnum\"><Name>FleetProcessed</Name></AxTableField></Fields>" +
        "</AxTableExtension>";

    /// <summary>Index table extensions the way an extract of their models would.</summary>
    private void IndexTableExtensions(string model, params (string Name, string? SourcePath)[] extensions) =>
        _repo.ApplyExtract(ExtractBatch.Empty(model) with
        {
            Publisher = model,
            Layer = "isv",
            IsCustom = model == "FleetCustom",
            Extensions = extensions
                .Select(e => new ExtractedObjectExtension("Table", "VendInvoiceInfoTable", e.Name, e.SourcePath))
                .ToArray(),
        });

    [Fact]
    public void Add_index_on_an_extension_accepts_the_base_tables_fields()
    {
        // The extension declares a field of its own, which used to make that the ONLY known
        // field: Num and InvoiceAccount, both on the base table, came back FIELD_NOT_FOUND.
        IndexTableExtensions("FleetCustom", ("VendInvoiceInfoTable.Extension", null));
        var capture = new BridgeCapture(VendInvoiceInfoExtensionXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "VendInvoiceInfoTable",
            Member = "FleetNumInvoiceAccountIdx",
            Fields = new[] { "Num", "InvoiceAccount", "FleetProcessed" },
            AllowDuplicates = true,
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("tableextension", (string?)capture.WriteArgs!["kind"]);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var index = written.Descendants("AxTableIndex").Single();
        Assert.Equal("Yes", index.Element("AllowDuplicates")?.Value);
        Assert.Equal(
            new[] { "Num", "InvoiceAccount", "FleetProcessed" },
            index.Element("Fields")!.Elements("AxTableIndexField").Select(f => f.Element("DataField")!.Value).ToArray());
    }

    [Fact]
    public void Add_index_on_an_extension_without_fields_still_checks_them()
    {
        // With no <Fields> of its own the extension skipped the check, so any name went through.
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "VendInvoiceInfoTable",
            Member = "BadIdx",
            Fields = new[] { "Num", "NoSuchField" },
            AllowDuplicates = true,
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("FIELD_NOT_FOUND", result.Error!.Code);
        Assert.Contains("'NoSuchField'", result.Error.Message);
        Assert.DoesNotContain("'Num'", result.Error.Message);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_index_on_an_extension_accepts_a_field_another_extension_adds()
    {
        var siblingPath = Path.Combine(_journalRoot, "VendInvoiceInfoTable.OtherIsv.xml");
        File.WriteAllText(siblingPath,
            "<AxTableExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>VendInvoiceInfoTable.OtherIsv</Name>" +
            "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>IsvReference</Name></AxTableField></Fields>" +
            "</AxTableExtension>");
        IndexTableExtensions("FleetCustom", ("VendInvoiceInfoTable.Extension", null));
        IndexTableExtensions("OtherIsv", ("VendInvoiceInfoTable.OtherIsv", siblingPath));

        var capture = new BridgeCapture(VendInvoiceInfoExtensionXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "table",
            ObjectName = "VendInvoiceInfoTable",
            ExtensionSuffix = "Extension",
            Member = "FleetIsvRefIdx",
            Fields = new[] { "IsvReference", "Num" },
            AllowDuplicates = true,
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
    }

    [Fact]
    public void Add_relation_pins_the_concrete_constraint_subtype()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddRelation,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VIN",
            RelatedTable = "CustTable",
            RelatedField = "AccountNum",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var constraint = written.Descendants("AxTableRelationConstraint").Single();
        var xsi = XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance");
        Assert.Equal("AxTableRelationConstraintField", (string?)constraint.Attribute(xsi + "type"));
        Assert.Equal("AccountNum", constraint.Element("RelatedField")!.Value);
    }

    // ---- add-relation options and relation-property ------------------------------

    private const string ChargeTableXml =
        "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name><Fields>" +
        "<AxTableField i:type=\"AxTableFieldString\"><Name>MarkupCode</Name></AxTableField>" +
        "<AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name><Mandatory>Yes</Mandatory></AxTableField>" +
        "</Fields><Relations><AxTableRelation><Name>VinLookup</Name><Cardinality>ZeroMore</Cardinality>" +
        "<RelatedTable>FmVin</RelatedTable><RelatedTableCardinality>ExactlyOne</RelatedTableCardinality>" +
        "<RelationshipType>Association</RelationshipType><Constraints /></AxTableRelation></Relations></AxTable>";

    private (ToolResult<object> Result, BridgeCapture Capture) AddRelation(
        string field, Func<ObjectModifyEngine.ModifyRequest, ObjectModifyEngine.ModifyRequest>? with = null)
    {
        var capture = new BridgeCapture(ChargeTableXml);
        using var harness = FakeBridge.Create(capture.Respond);
        var request = new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddRelation,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = field,
            RelatedTable = "MarkupTable",
            RelatedField = field,
            Model = "FleetCustom",
        };
        return (ObjectModifyEngine.ModifyCore(with?.Invoke(request) ?? request, _repo, harness.Client, _journalDb), capture);
    }

    private static XElement WrittenRelation(BridgeCapture capture, string name) =>
        XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxTableRelation")
            .Single(r => r.Element("Name")?.Value == name);

    [Fact]
    public void Add_relation_writes_fixed_and_related_fixed_constraints_as_Visual_Studio_does()
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with
        {
            RelatedFixedConstraints = new[] { "ModuleType=MarkupModuleType::Vend" },
            FixedConstraints = new[] { "VIN=2" },
        });

        Assert.True(result.Ok, result.Error?.Message);
        var xsi = XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance");
        var constraints = WrittenRelation(capture, "MarkupCode").Element("Constraints")!.Elements().ToList();
        Assert.Equal(new[] { "AxTableRelationConstraintField", "AxTableRelationConstraintFixed", "AxTableRelationConstraintRelatedFixed" },
            constraints.Select(c => (string?)c.Attribute(xsi + "type")).ToArray());
        Assert.Equal("VIN", constraints[1].Element("Field")!.Value);
        Assert.Equal("2", constraints[1].Element("Value")!.Value);
        Assert.Equal("ModuleType", constraints[2].Element("RelatedField")!.Value);
        Assert.Equal("MarkupModuleType::Vend", constraints[2].Element("ValueStr")!.Value);
    }

    [Theory]
    [InlineData("ModuleType")]          // no value
    [InlineData("=2")]                  // no field
    [InlineData("ModuleType=Vend")]     // an enum value without its enum
    public void Add_relation_refuses_a_fixed_constraint_it_cannot_write(string raw)
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with { RelatedFixedConstraints = new[] { raw } });

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("--related-fixed", result.Error.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Theory]
    [InlineData("MarkupCode", "ZeroOne")]   // optional field
    [InlineData("VIN", "ExactlyOne")]       // mandatory field
    [InlineData("TableId", "ExactlyOne")]   // a field this file does not hold
    public void Add_relation_defaults_the_related_cardinality_from_the_field(string field, string expected)
    {
        var (result, capture) = AddRelation(field);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(expected, WrittenRelation(capture, field).Element("RelatedTableCardinality")!.Value);
    }

    [Theory]
    [InlineData("NoSuchField", null, null)]
    [InlineData("MarkupCode", "NoSuchField=Code", null)]
    [InlineData("MarkupCode", null, "NoSuchField=2")]
    [InlineData("NoSuchField[1]", null, null)]
    public void Add_relation_refuses_a_field_the_table_does_not_have(string field, string? constraint, string? fixedValue)
    {
        var (result, capture) = AddRelation(field, r => r with
        {
            RelationConstraints = constraint is null ? null : [constraint],
            FixedConstraints = fixedValue is null ? null : [fixedValue],
        });

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
        Assert.Contains("'NoSuchField", result.Error.Message);
        Assert.DoesNotContain("'MarkupCode'", result.Error.Message);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_relation_accepts_an_element_of_an_array_field()
    {
        // ProjTable relates sortingId[1] .. sortingId[3], one relation per element.
        var (result, capture) = AddRelation("MarkupCode[2]", r => r with { RelatedField = "Code" });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("MarkupCode[2]", WrittenRelation(capture, "MarkupCode[2]").Descendants("Field").Single().Value);
    }

    [Theory]
    [InlineData("Num", true)]            // on the base table
    [InlineData("FleetProcessed", true)] // on the extension
    [InlineData("NoSuchField", false)]
    public void Add_relation_on_an_extension_checks_the_base_tables_fields(string field, bool accepted)
    {
        IndexTableExtensions("FleetCustom", ("VendInvoiceInfoTable.Extension", null));
        var capture = new BridgeCapture(VendInvoiceInfoExtensionXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddRelation,
            Kind = "table",
            ObjectName = "VendInvoiceInfoTable",
            Member = field,
            RelatedTable = "FmHeader",
            RelatedField = "Code",
        }, _repo, harness.Client, _journalDb);

        Assert.Equal(accepted, result.Ok);
        if (accepted) Assert.Equal("tableextension", (string?)capture.WriteArgs!["kind"]);
        else
        {
            Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
            Assert.Null(capture.WriteVerb);
        }
    }

    [Theory]
    [InlineData("VendInvoiceInfoTable", "Num", true)]          // inherited
    [InlineData("VendInvoiceInfoTable", "NoSuchField", false)]
    [InlineData("NotIndexedBase", "Anything", true)]           // the base is unknown: no check
    public void Add_relation_on_a_derived_table_counts_the_base_tables_fields(string extends, string field, bool accepted)
    {
        var capture = new BridgeCapture(CustomTableXml.Replace("<Fields>", $"<Extends>{extends}</Extends><Fields>"));
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddRelation,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = field,
            RelatedTable = "FmHeader",
            RelatedField = "Code",
        }, _repo, harness.Client, _journalDb);

        Assert.Equal(accepted, result.Ok);
        Assert.Equal(accepted ? null : D365FoErrorCodes.FieldNotFound, result.Error?.Code);
    }

    [Fact]
    public void Add_relation_takes_cardinalities_relationship_type_and_no_validate()
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with
        {
            Cardinality = "zeroone",
            RelatedCardinality = "ExactlyOne",
            RelationshipType = "composition",
            NoValidate = true,
        });

        Assert.True(result.Ok, result.Error?.Message);
        var relation = WrittenRelation(capture, "MarkupCode");
        Assert.Equal("ZeroOne", relation.Element("Cardinality")!.Value);
        Assert.Equal("ExactlyOne", relation.Element("RelatedTableCardinality")!.Value);
        Assert.Equal("Composition", relation.Element("RelationshipType")!.Value);
        Assert.Equal("No", relation.Element("Validate")!.Value);
    }

    [Fact]
    public void Add_relation_writes_several_field_pairs_a_name_OnDelete_and_a_foreign_key_type()
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with
        {
            RelatedTable = "FmHeader", RelatedField = "Code",
            RelationConstraints = ["VIN=Vin", "RecId"], RelationName = "FmHeader", OnDelete = "cascade", ForeignKey = true,
        });

        Assert.True(result.Ok, result.Error?.Message);
        var xsi = XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance");
        var relation = WrittenRelation(capture, "FmHeader");
        Assert.Equal("AxTableRelationForeignKey", (string?)relation.Attribute(xsi + "type"));
        Assert.Equal("Cascade", relation.Element("OnDelete")!.Value);
        Assert.Equal(new[] { "Name", "Cardinality", "OnDelete", "RelatedTable", "RelatedTableCardinality", "RelationshipType", "Constraints" },
            relation.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(new[] { ("MarkupCode", "Code"), ("VIN", "Vin"), ("RecId", "RecId") },
            relation.Element("Constraints")!.Elements()
                .Select(c => (c.Element("Field")!.Value, c.Element("RelatedField")!.Value)));
    }

    [Theory]
    [InlineData("MarkupCode=Code", null, null)]
    [InlineData("=Code", null, null)]
    [InlineData(null, "Sometimes", null)]
    [InlineData(null, null, "VinLookup")]
    public void Add_relation_refuses_a_repeated_field_a_bad_pair_a_bad_OnDelete_and_a_name_in_use(
        string? constraint, string? onDelete, string? name)
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with
        {
            RelationConstraints = constraint is null ? null : [constraint], OnDelete = onDelete, RelationName = name,
        });

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_batch_step_carries_the_relation_options()
    {
        var step = Assert.Single(BatchStepParser.Parse(
            """[{"operation":"add-relation","member":"ImportId","relatedTable":"FmHeader","constraints":["InvoiceId"],"relationName":"FmHeader","onDelete":"Cascade","foreignKey":true}]""",
            "table", "FmLine", null));
        Assert.Equal(new[] { "InvoiceId" }, step.RelationConstraints);
        Assert.Equal(("FmHeader", "Cascade", true), (step.RelationName, step.OnDelete, step.ForeignKey));
    }

    [Fact]
    public void Add_relation_refuses_a_cardinality_outside_its_enum()
    {
        var (result, capture) = AddRelation("MarkupCode", r => r with { RelatedCardinality = "ZeroToOne" });

        Assert.False(result.Ok);
        Assert.Contains("ZeroOne", result.Error!.Hint);
        Assert.Null(capture.WriteVerb);
    }

    private (ToolResult<object> Result, BridgeCapture Capture) SetRelationProperty(string relation, string property, string value)
    {
        var capture = new BridgeCapture(ChargeTableXml);
        using var harness = FakeBridge.Create(capture.Respond);
        return (ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetRelationProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = relation,
            Property = property,
            Value = value,
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb), capture);
    }

    [Theory]
    [InlineData("validate", "false", "Validate", "No")]
    [InlineData("RelatedTableCardinality", "zeroone", "RelatedTableCardinality", "ZeroOne")]
    public void Relation_property_sets_a_value_in_the_contracts_spelling(string property, string value, string element, string expected)
    {
        var (result, capture) = SetRelationProperty("vinlookup", property, value);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(expected, WrittenRelation(capture, "VinLookup").Element(element)!.Value);
    }

    [Theory]
    [InlineData("VinLookup", "Validat", "Yes")]                     // not a relation property
    [InlineData("VinLookup", "Cardinality", "Lots")]                // not a Cardinality value
    [InlineData("VinLookup", "Constraints", "x")]                   // a collection
    [InlineData("VinLookup", "Name", "Other")]                      // the name
    [InlineData("NoSuchRelation", "Validate", "No")]          // no such relation
    public void Relation_property_refuses_what_it_cannot_write(string relation, string property, string value)
    {
        var (result, capture) = SetRelationProperty(relation, property, value);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Hint));
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_batch_step_takes_the_relation_options()
    {
        var step = Assert.Single(BatchStepParser.Parse(
            """[{"operation":"add-relation","member":"MarkupCode","relatedTable":"MarkupTable","relatedFixed":["ModuleType=2"],"relatedCardinality":"ZeroOne","noValidate":true}]""",
            "table", "FmVehicle", null));

        Assert.Equal(new[] { "ModuleType=2" }, step.RelatedFixedConstraints);
        Assert.Equal("ZeroOne", step.RelatedCardinality);
        Assert.True(step.NoValidate);
        Assert.True(ObjectModifyEngine.TryParseOperation("relation-property", out var op));
        Assert.Equal(ObjectModifyEngine.Operation.SetRelationProperty, op);
    }

    [Fact]
    public void Add_delete_action_refuses_an_action_the_platform_does_not_define()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddDeleteAction,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "FmVehicleLine",
            RelatedTable = "FmVehicleLine",
            DeleteAction = "CascadeAll",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Rename_field_rewrites_the_index_that_names_it()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name>" +
            "<Fields><AxTableField><Name>VehicleId</Name></AxTableField></Fields>" +
            "<Indexes><AxTableIndex><Name>Idx</Name><Fields>" +
            "<AxTableIndexField><DataField>VehicleId</DataField></AxTableIndexField>" +
            "</Fields></AxTableIndex></Indexes></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RenameField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VehicleId",
            NewName = "VehicleNumber",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal("VehicleNumber", written.Descendants("AxTableField").Single().Element("Name")!.Value);
        // Leaving the index behind gives a table that cannot resolve its own index.
        Assert.Equal("VehicleNumber", written.Descendants("AxTableIndexField").Single().Element("DataField")!.Value);
    }

    [Fact]
    public void Remove_index_refuses_a_name_that_is_not_there_and_writes_nothing()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveIndex,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "NoSuchIdx",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("MEMBER_NOT_FOUND", result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Remove_control_takes_its_nested_controls_with_it()
    {
        var capture = new BridgeCapture(
            "<AxForm><Name>FmVehicleForm</Name><Design>" +
            "<Controls><AxFormControlGroup><Name>Grp</Name><Controls>" +
            "<AxFormControlString><Name>Inner1</Name></AxFormControlString>" +
            "<AxFormControlString><Name>Inner2</Name></AxFormControlString>" +
            "</Controls></AxFormControlGroup></Controls></Design></AxForm>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveControl,
            Kind = "form",
            ObjectName = "FmVehicleForm",
            Member = "Grp",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.DoesNotContain(written.Descendants(),
            e => e.Name.LocalName.StartsWith("AxFormControl", StringComparison.Ordinal));
    }

    [Fact]
    public void A_table_operation_on_a_form_is_refused_by_the_name_the_caller_typed()
    {
        var capture = new BridgeCapture(FormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex,
            Kind = "form",
            ObjectName = "FmVehicleForm",
            Member = "Idx",
            Fields = new[] { "A" },
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Contains("add-index", result.Error!.Message);
        Assert.Null(capture.WriteVerb);
    }

    // ---- base-object writes (custom model) ----------------------------------

    [Fact]
    public void Add_field_writes_the_concrete_subtype_into_the_base_table()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "LicensePlate",
            Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("updateObject", capture.WriteVerb);
        Assert.Equal("table", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("FmVehicle", (string?)capture.WriteArgs!["name"]);
        Assert.Equal("FleetCustom", (string?)capture.WriteArgs!["model"]);

        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var field = written.Descendants("AxTableField")
            .Single(e => e.Element("Name")?.Value == "LicensePlate");
        var xsi = XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance");
        // A plain <AxTableField> is an abstract type — the discriminator is mandatory.
        Assert.Equal("AxTableFieldString", (string?)field.Attribute(xsi + "type"));
        Assert.Equal("Name", field.Element("ExtendedDataType")!.Value);
    }

    [Fact]
    public void Add_field_rejects_a_duplicate_rather_than_writing_two()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VIN",
            Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    // ---- data entities ------------------------------------------------------

    /// <summary>
    /// A custom entity over FmVehicle, with FmDriver nested under it, a staging table, and a
    /// <c>SourceCode</c> inside ViewMetadata as every designer-saved entity has.
    /// </summary>
    private const string EntityXml =
        "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleEntity</Name>" +
        "<SourceCode><Declaration><![CDATA[\npublic class FmVehicleEntity extends common\n{\n}\n]]></Declaration></SourceCode>" +
        "<DataManagementEnabled>Yes</DataManagementEnabled><DataManagementStagingTable>FmVehicleStaging</DataManagementStagingTable>" +
        "<PublicCollectionName>FmVehicles</PublicCollectionName><PublicEntityName>FmVehicle</PublicEntityName>" +
        "<Fields><AxDataEntityViewField i:type=\"AxDataEntityViewMappedField\"><Name>VIN</Name>" +
        "<DataField>VIN</DataField><DataSource>FmVehicle</DataSource></AxDataEntityViewField></Fields>" +
        "<ViewMetadata><Name>Metadata</Name><SourceCode><Methods /></SourceCode><DataSources>" +
        "<AxQuerySimpleRootDataSource><Name>FmVehicle</Name><Table>FmVehicle</Table><DataSources>" +
        "<AxQuerySimpleEmbeddedDataSource><Name>FmDriver</Name><Table>FmDriver</Table></AxQuerySimpleEmbeddedDataSource>" +
        "</DataSources></AxQuerySimpleRootDataSource></DataSources></ViewMetadata></AxDataEntityView>";

    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>Re-seeds the custom model with FmVehicle's fields and an entity over it.</summary>
    private void SeedEntity() =>
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            Publisher = "Contoso",
            Layer = "usr",
            IsCustom = true,
            Tables = new[]
            {
                new ExtractedTable("FmVehicle", null, "x", new[]
                {
                    new ExtractedTableField("VIN", "String", "Name", null, false),
                    new ExtractedTableField("Odometer", "Real", "Qty", null, false),
                }),
                new ExtractedTable("FmTruck", null, "x", new[]
                {
                    new ExtractedTableField("Payload", "Real", "Qty", null, false),
                }) { TableExtends = "FmVehicle" },
                new ExtractedTable("FmVehicleStaging", null, "x", new[]
                {
                    new ExtractedTableField("VIN", "String", "Name", null, false),
                    new ExtractedTableField("Mileage", "Real", "Qty", null, false),
                }),
            },
            DataEntities = new[]
            {
                new ExtractedDataEntity("FmVehicleEntity", "FmVehicle", "FmVehicles", "FmVehicleStaging", null, null, "x",
                    new[] { new ExtractedDataEntityField("VIN", "FmVehicle", "VIN", false, false) }),
            },
        });

    private ToolResult<object> AddEntityField(BridgeCapture capture, string member,
        string? dataSource = null, string? dataField = null, bool isVirtual = false, string? type = null, string? label = null,
        string kind = "dataentityview")
    {
        SeedEntity();
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = kind,
            ObjectName = "FmVehicleEntity",
            Member = member,
            DataSource = dataSource,
            DataField = dataField,
            Virtual = isVirtual,
            Type = type,
            Label = label,
        }, _repo, harness.Client, _journalDb);
    }

    private static XElement WrittenEntityField(BridgeCapture capture, string name) =>
        XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxDataEntityViewField")
            .Single(e => e.Element("Name")?.Value == name);

    [Fact]
    public void An_entity_resolves_its_model_from_the_index_without_a_model_override()
    {
        // ResolveModel knew five kinds, so every entity edit failed "not found in the SQLite
        // index" although the bridge can read and write entities and the index holds them.
        SeedEntity();
        var capture = new BridgeCapture(EntityXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "entity",
            ObjectName = "FmVehicleEntity",
            Member = "IsPublic",
            Value = "Yes",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("dataentityview", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("FleetCustom", (string?)capture.WriteArgs!["model"]);
        Assert.Equal("Yes", XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("IsPublic")!.Value);
    }

    [Fact]
    public void An_entitys_public_collection_name_is_not_taken_for_its_AOT_name()
    {
        // The index finds an entity by its public names too, but the bridge writes by AOT name:
        // resolving "FmVehicles" would send the write to an object that does not exist.
        SeedEntity();
        var capture = new BridgeCapture(EntityXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "dataentityview",
            ObjectName = "FmVehicles",
            Member = "IsPublic",
            Value = "Yes",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.EntityNotFound, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_field_maps_an_entity_field_with_the_discriminator_and_contract_order()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "Mileage", dataSource: "FmVehicle", dataField: "Odometer", label: "@Fleet:Mileage");

        Assert.True(result.Ok, result.Error?.Message);
        var field = WrittenEntityField(capture, "Mileage");
        Assert.Equal("AxDataEntityViewMappedField", (string?)field.Attribute(Xsi + "type"));
        Assert.Equal("Odometer", field.Element("DataField")!.Value);
        Assert.Equal("FmVehicle", field.Element("DataSource")!.Value);
        // Label is a member of the base field type, so it precedes DataField: appended after it,
        // the reader would drop it.
        Assert.Equal(new[] { "Name", "Label", "DataField", "DataSource" },
            field.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    [Fact]
    public void Add_field_defaults_the_data_field_to_the_field_name_and_asks_for_the_staging_field()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "Odometer", dataSource: "FmVehicle");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Odometer", WrittenEntityField(capture, "Odometer").Element("DataField")!.Value);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("STAGING_FIELD_MISSING", StringComparison.Ordinal)
                                                  && w.Contains("FmVehicleStaging", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_field_does_not_ask_for_a_staging_field_the_staging_table_has()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "MILEAGE", dataSource: "FmVehicle", dataField: "Odometer");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("STAGING_FIELD", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("entity", "dataentityview")]
    [InlineData("data-entity", "dataentityview")]
    [InlineData("privilege", "securityprivilege")]
    [InlineData("Duty", "securityduty")]
    [InlineData("role", "securityrole")]
    [InlineData("table", "table")]
    public void Kinds_take_the_names_the_other_commands_use(string given, string expected)
        => Assert.Equal(expected, ObjectModifyEngine.NormalizeKind(given));

    private ToolResult<object> ModifyEntity(BridgeCapture capture, ObjectModifyEngine.Operation operation, string member,
        string? table = null, string? joinSource = null, string? joinMode = null, string[]? links = null, bool readOnly = false,
        string? property = null, string? value = null)
    {
        SeedEntity();
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation,
            Kind = "entity",
            ObjectName = "FmVehicleEntity",
            Member = member,
            Table = table,
            JoinSource = joinSource,
            LinkType = joinMode,
            Fields = links,
            NoEdit = readOnly,
            Property = property,
            Value = value,
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void Add_data_source_joins_a_table_into_the_entity_query()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = ModifyEntity(capture, ObjectModifyEngine.Operation.AddDataSource, "FmTruck",
            table: "FmTruck", joinMode: "outerjoin", links: ["VIN=Payload"], readOnly: true);

        Assert.True(result.Ok, result.Error?.Message);
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        var added = root.Descendants("AxQuerySimpleEmbeddedDataSource").Single(e => e.Element("Name")?.Value == "FmTruck");
        // Under the root data source, the default join source.
        Assert.Equal("FmVehicle", added.Parent!.Parent!.Element("Name")!.Value);
        Assert.Equal("OuterJoin", added.Element("JoinMode")!.Value);
        Assert.Equal("Yes", added.Element("IsReadOnly")!.Value);
        var relation = added.Element("Relations")!.Element("AxQuerySimpleDataSourceRelation")!;
        Assert.Equal("VIN", relation.Element("Field")!.Value);
        Assert.Equal("FmVehicle", relation.Element("JoinDataSource")!.Value);
        Assert.Equal("Payload", relation.Element("RelatedField")!.Value);
    }

    [Theory]
    [InlineData("FmDriver", "FmTruck", "VIN=Payload", null, D365FoErrorCodes.AlreadyExists)]
    [InlineData("FmTruck", "FmTruck", "VIN=Payload", "Sideways", D365FoErrorCodes.BadInput)]
    [InlineData("FmTruck", "FmTruck", "VIN=Nothing", null, D365FoErrorCodes.FieldNotFound)]
    [InlineData("FmTruck", "FmTruck", null, null, D365FoErrorCodes.BadInput)]
    public void Add_data_source_on_an_entity_refuses_what_would_not_build(string name, string table, string? link, string? mode, string code)
    {
        var capture = new BridgeCapture(EntityXml);

        var result = ModifyEntity(capture, ObjectModifyEngine.Operation.AddDataSource, name,
            table: table, joinMode: mode, links: link is null ? [] : [link]);

        Assert.False(result.Ok);
        Assert.Equal(code, result.Error!.Code);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void Field_property_sets_a_property_of_an_entity_field()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = ModifyEntity(capture, ObjectModifyEngine.Operation.SetFieldProperty, "VIN",
            property: "allowEditOnCreate", value: "true");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Yes", WrittenEntityField(capture, "VIN").Element("AllowEditOnCreate")!.Value);
    }

    [Fact]
    public void Add_field_refuses_a_data_source_the_entity_does_not_have()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "Odometer", dataSource: "FmTrailer");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.DataSourceNotFound, result.Error!.Code);
        Assert.Contains("FmVehicle, FmDriver", result.Error.Hint, StringComparison.Ordinal);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_field_refuses_a_data_field_the_indexed_table_does_not_have()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "Colour", dataSource: "FmVehicle");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_field_accepts_a_field_the_data_sources_table_inherits()
    {
        // Found on a real installation: EcoResDistinctProductVariant maps DisplayProductNumber,
        // which EcoResProduct declares. Reading the derived table alone refused it.
        var capture = new BridgeCapture(EntityXml.Replace("<Table>FmDriver</Table>", "<Table>FmTruck</Table>"));

        var result = AddEntityField(capture, "TruckOdometer", dataSource: "FmDriver", dataField: "Odometer");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Odometer", WrittenEntityField(capture, "TruckOdometer").Element("DataField")!.Value);
        Assert.DoesNotContain(result.Warnings ?? [], w => w.StartsWith("DATA_FIELD_UNCHECKED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_field_accepts_a_nested_data_source_and_says_its_field_went_unchecked()
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "DriverName", dataSource: "FmDriver", dataField: "Name");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("FmDriver", WrittenEntityField(capture, "DriverName").Element("DataSource")!.Value);
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("DATA_FIELD_UNCHECKED", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_virtual_field_takes_the_typed_unmapped_subtype_from_its_EDT()
    {
        // The designer writes AxDataEntityViewUnmappedFieldString for a string EDT; the plain
        // AxDataEntityViewField would read back without ExtendedDataType or IsComputedField.
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "OwnerAccount", isVirtual: true, type: "CustAccount");

        Assert.True(result.Ok, result.Error?.Message);
        var field = WrittenEntityField(capture, "OwnerAccount");
        Assert.Equal("AxDataEntityViewUnmappedFieldString", (string?)field.Attribute(Xsi + "type"));
        Assert.Equal("CustAccount", field.Element("ExtendedDataType")!.Value);
        Assert.Equal("No", field.Element("IsComputedField")!.Value);
        Assert.Null(field.Element("DataSource"));
        Assert.Contains(result.Warnings ?? [], w => w.StartsWith("VIRTUAL_FIELD_UNSET", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FmVehicle", true, "CustAccount", null)]   // mapped and virtual at once
    [InlineData(null, false, null, null)]                  // neither
    [InlineData(null, true, null, null)]                   // virtual with nothing to type it
    [InlineData("FmVehicle", false, "CustAccount", null)]  // mapped fields take the mapped field's type
    [InlineData(null, true, "CustAccount", "Odometer")]    // a virtual field maps nothing
    public void Add_field_on_an_entity_refuses_a_contradictory_request_and_writes_nothing(
        string? dataSource, bool isVirtual, string? type, string? dataField)
    {
        var capture = new BridgeCapture(EntityXml);

        var result = AddEntityField(capture, "Odometer", dataSource: dataSource, dataField: dataField, isVirtual: isVirtual, type: type);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_field_on_a_Microsoft_entity_goes_to_a_new_entity_extension()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationFoundation") with
        {
            Publisher = "Microsoft",
            Layer = "app",
            IsCustom = false,
            DataEntities = new[]
            {
                new ExtractedDataEntity("SystemUserEntity", null, null, null, null, null, "x", Array.Empty<ExtractedDataEntityField>()),
            },
        });
        // No extension exists yet: only the base entity reads back.
        var capture = new BridgeCapture(null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "entity",
            ObjectName = "SystemUserEntity",
            Member = "FleetDepot",
            Virtual = true,
            Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("dataentityviewextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("FleetCustom", (string?)capture.WriteArgs!["model"]);
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        Assert.Equal("AxDataEntityViewExtension", root.Name.LocalName);
        Assert.Equal("AxDataEntityViewUnmappedFieldString",
            (string?)root.Descendants("AxDataEntityViewField").Single().Attribute(Xsi + "type"));
    }

    [Fact]
    public void Add_field_on_a_table_refuses_entity_options_instead_of_dropping_them()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "Mileage",
            Type = "Qty",
            DataSource = "FmVehicle",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    // ---- field properties (#232) --------------------------------------------

    private ToolResult<object> ModifyField(BridgeCapture capture, string field, string property, string value)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetFieldProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = field,
            Property = property,
            Value = value,
        }, _repo, harness.Client, _journalDb);
    }

    private static XElement WrittenField(BridgeCapture capture, string name) =>
        XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxTableField")
            .Single(e => e.Element("Name")?.Value == name);

    [Fact]
    public void Field_property_sets_allow_edit_with_the_contract_spelling_and_order()
    {
        var capture = new BridgeCapture(
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
            "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name>" +
            "<ExtendedDataType>Name</ExtendedDataType><Mandatory>Yes</Mandatory></AxTableField></Fields></AxTable>");

        var result = ModifyField(capture, "vin", "allowedit", "false");

        Assert.True(result.Ok, result.Error?.Message);
        var field = WrittenField(capture, "VIN");
        Assert.Equal("No", field.Element("AllowEdit")!.Value);
        // Contract order: AllowEdit comes before ExtendedDataType and Mandatory, or the reader drops it.
        Assert.Equal(["Name", "AllowEdit", "ExtendedDataType", "Mandatory"], field.Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void Field_property_replaces_an_existing_value()
    {
        var capture = new BridgeCapture(
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
            "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name><AllowEditOnCreate>No</AllowEditOnCreate>" +
            "</AxTableField></Fields></AxTable>");

        var result = ModifyField(capture, "VIN", "AllowEditOnCreate", "Yes");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Yes", WrittenField(capture, "VIN").Elements("AllowEditOnCreate").Single().Value);
    }

    [Theory]
    [InlineData("AllowEditt", "Yes", "AllowEdit")]   // a typo names the near miss
    [InlineData("AllowEdit", "Maybe", "is not a value of NoYes")]     // a NoYes property takes Yes/No only
    [InlineData("StringSize", "10", "StringSize")]   // a Real field has no StringSize
    [InlineData("Name", "Other", "rename-field")]    // renaming is its own operation
    public void Field_property_refuses_what_the_contract_does_not_allow(string property, string value, string expected)
    {
        var capture = new BridgeCapture(
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
            "<Fields><AxTableField i:type=\"AxTableFieldReal\"><Name>Mileage</Name></AxTableField></Fields></AxTable>");

        var result = ModifyField(capture, "Mileage", property, value);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains(expected, result.Error.Message + " " + result.Error.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Field_property_on_a_missing_field_is_refused()
    {
        var capture = new BridgeCapture(CustomTableXml);

        var result = ModifyField(capture, "NoSuchField", "AllowEdit", "No");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.FieldNotFound, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Field_property_through_an_extension_is_refused_for_a_base_field()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetFieldProperty,
            Kind = "table",
            ObjectName = "CustTable",
            Member = "AccountNum",
            Property = "AllowEdit",
            Value = "No",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Field_property_is_reachable_by_its_command_name()
    {
        Assert.True(ObjectModifyEngine.TryParseOperation("field-property", out var op));
        Assert.Equal(ObjectModifyEngine.Operation.SetFieldProperty, op);
    }

    [Fact]
    public void Add_field_can_write_a_key_field_that_is_not_editable()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "VehicleId",
            Type = "Name",
            Mandatory = true,
            NoEdit = true,
            NoEditOnCreate = true,
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var field = WrittenField(capture, "VehicleId");
        Assert.Equal("No", field.Element("AllowEdit")!.Value);
        Assert.Equal("No", field.Element("AllowEditOnCreate")!.Value);
        Assert.Equal("Yes", field.Element("Mandatory")!.Value);
    }

    [Fact]
    public void Set_property_replaces_an_existing_value_and_reports_the_old_one()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><Label>@SYS1</Label></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "Label",
            Value = "@Fleet:Vehicles",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal("@Fleet:Vehicles", written.Root!.Element("Label")!.Value);
    }

    [Fact]
    public void Set_property_adds_the_element_when_it_is_absent()
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "TableGroup",
            Value = "Main",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal("Main", written.Root!.Element("TableGroup")!.Value);
    }

    // ---- add-control without --type ----------------------------------------------------

    private const string StoreFormXml =
        "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ConStoreForm</Name><DataSources>" +
        "<AxFormDataSource><Name>Store</Name><Table>ConStore</Table></AxFormDataSource>" +
        "</DataSources><Design><Controls>" +
        "<AxFormControl i:type=\"AxFormGridControl\"><Name>Grid</Name><Type>Grid</Type><Controls /></AxFormControl>" +
        "</Controls></Design></AxForm>";

    private (ToolResult<object> Result, BridgeCapture Capture) AddInferredControl(string? dataSource, string dataField)
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ConStoreModel") with
        {
            Edts = new[] { new ExtractedEdt("ConFlag", null, "Enum", null, null) { EnumType = "NoYes" } },
            Tables = new[]
            {
                new ExtractedTable("ConStore", null, "x", new[]
                {
                    new ExtractedTableField("WebStore", "ExtendedDataType", "ConFlag", null, false),
                    new ExtractedTableField("Kind", null, null, null, false, EnumType: "ConStoreKind"),
                }),
            },
        });
        var capture = new BridgeCapture(StoreFormXml);
        using var harness = FakeBridge.Create(capture.Respond);
        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl, Kind = "form", ObjectName = "ConStoreForm",
            Member = "Grid_" + dataField, Parent = "Grid", DataSource = dataSource, DataField = dataField,
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
        return (result, capture);
    }

    [Theory]
    [InlineData("WebStore", "AxFormCheckBoxControl")]  // EDT on NoYes
    [InlineData("Kind", "AxFormComboBoxControl")]      // another enum
    public void Add_control_without_a_type_takes_it_from_the_bound_field(string field, string axType)
    {
        var (result, capture) = AddInferredControl("store", field);

        Assert.True(result.Ok, result.Error?.Message);
        var control = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants()
            .Single(e => e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == "Grid_" + field));
        Assert.Equal(axType, (string?)control.Attribute(Xsi + "type"));
        Assert.Equal(field, control.Elements().Single(e => e.Name.LocalName == "DataField").Value);
        Assert.Contains("ConStore." + field, JsonSerializer.Serialize(result.Data, D365Json.Options));
    }

    [Theory]
    [InlineData(null, "WebStore")]        // no datasource to find the table
    [InlineData("Store", "NoSuchField")]  // field not in the index
    [InlineData("Other", "WebStore")]     // no such datasource
    public void Add_control_without_a_type_refuses_when_the_field_cannot_be_read(string? dataSource, string field)
    {
        var (result, capture) = AddInferredControl(dataSource, field);

        Assert.False(result.Ok);
        Assert.Contains("--type", result.Error!.Hint);
        Assert.Null(capture.WriteVerb);
    }


    // ---- --after / --before and move-control ------------------------------------------

    private const string GridFormXml =
        "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleList</Name><Design><Controls>" +
        "<AxFormControl i:type=\"AxFormGridControl\"><Name>Grid</Name><Type>Grid</Type><Controls>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>Grid_A</Name><Type>String</Type></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>Grid_B</Name><Type>String</Type></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>Grid_C</Name><Type>String</Type></AxFormControl>" +
        "</Controls></AxFormControl></Controls></Design></AxForm>";

    private const string GroupTableXml =
        "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
        "<FieldGroups>" +
        "<AxTableFieldGroup><Name>Overview</Name><Fields>" +
        "<AxTableFieldGroupField><DataField>VIN</DataField></AxTableFieldGroupField>" +
        "<AxTableFieldGroupField><DataField>Make</DataField></AxTableFieldGroupField>" +
        "</Fields></AxTableFieldGroup>" +
        "<AxTableFieldGroup><Name>Details</Name><Fields /></AxTableFieldGroup>" +
        "</FieldGroups>" +
        "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name></AxTableField>" +
        "<AxTableField i:type=\"AxTableFieldString\"><Name>Make</Name></AxTableField></Fields></AxTable>";

    private (ToolResult<object> Result, BridgeCapture Capture) Positioned(
        string xml, ObjectModifyEngine.ModifyRequest request, string? baseFormXml = null)
    {
        var capture = new BridgeCapture(xml) { BaseFormXml = baseFormXml };
        using var harness = FakeBridge.Create(capture.Respond);
        return (ObjectModifyEngine.ModifyCore(request, _repo, harness.Client, _journalDb), capture);
    }

    private static string[] Names(BridgeCapture capture, string containerName, string collection = "Controls", string nameElement = "Name")
    {
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        var container = containerName == "Design"
            ? root.Elements().First(e => e.Name.LocalName == "Design")
            : root.DescendantsAndSelf().First(e => e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == containerName)
                                            && e.Elements().Any(c => c.Name.LocalName == collection));
        return container.Elements().First(e => e.Name.LocalName == collection).Elements()
            .Select(e => e.Elements().First(c => c.Name.LocalName == nameElement).Value).ToArray();
    }

    [Theory]
    [InlineData("Grid_A", null, new[] { "Grid_A", "Grid_New", "Grid_B", "Grid_C" })]
    [InlineData(null, "Grid_A", new[] { "Grid_New", "Grid_A", "Grid_B", "Grid_C" })]
    [InlineData("grid_c", null, new[] { "Grid_A", "Grid_B", "Grid_C", "Grid_New" })]
    public void Add_control_places_the_control_after_or_before_a_sibling(string? after, string? before, string[] expected)
    {
        var (result, capture) = Positioned(GridFormXml, AddControlStep("Grid_New", "String", "Grid") with { After = after, Before = before });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(expected, Names(capture, "Grid"));
    }

    [Theory]
    [InlineData("Grid_B", null, "AfterItem", "Grid_B")]
    [InlineData(null, "Grid_B", "AfterItem", "Grid_A")]
    [InlineData(null, "Grid_A", "Begin", null)]
    public void Add_control_in_an_extension_writes_PositionType_and_PreviousSibling(
        string? after, string? before, string position, string? sibling)
    {
        var (result, capture) = Positioned(null!, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl, Kind = "form", ObjectName = "FmVehicleList",
            Member = "Grid_New", Type = "String", Parent = "Grid", After = after, Before = before,
            ExtensionModel = "FleetCustom",
        }, baseFormXml: GridFormXml);

        Assert.True(result.Ok, result.Error?.Message);
        var wrapper = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants()
            .Single(e => e.Name.LocalName == "AxFormExtensionControl");
        Assert.Equal(position, wrapper.Elements().Single(e => e.Name.LocalName == "PositionType").Value);
        Assert.Equal(sibling, wrapper.Elements().SingleOrDefault(e => e.Name.LocalName == "PreviousSibling")?.Value);
    }

    [Fact]
    public void Add_control_refuses_an_anchor_that_is_not_in_the_container_and_lists_the_siblings()
    {
        var (result, capture) = Positioned(GridFormXml, AddControlStep("Grid_New", "String", "Grid") with { After = "Grid_Z" });

        Assert.False(result.Ok);
        Assert.Contains("Grid_A, Grid_B, Grid_C", result.Error!.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Move_control_reorders_within_its_container_and_moves_into_another()
    {
        var request = new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.MoveControl, Kind = "form", ObjectName = "FmVehicleList",
            Member = "Grid_C", Before = "Grid_A", Model = "FleetCustom",
        };
        var (result, capture) = Positioned(GridFormXml, request);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Grid_C", "Grid_A", "Grid_B" }, Names(capture, "Grid"));

        (result, capture) = Positioned(GridFormXml, request with { Before = null, Parent = "Design" });
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Grid", "Grid_C" }, Names(capture, "Design"));
        Assert.Equal(new[] { "Grid_A", "Grid_B" }, Names(capture, "Grid"));
    }

    [Theory]
    [InlineData("Grid", "Grid_A", null)]             // into its own child
    [InlineData("Grid_B", null, null)]               // into itself (--parent Grid_B)
    [InlineData(null, null, null)]                   // nowhere to go
    [InlineData(null, null, "ApplicationSuite")]     // a form of another model
    public void Move_control_refuses_what_it_cannot_do(string? member, string? parent, string? model)
    {
        var (result, capture) = Positioned(GridFormXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.MoveControl, Kind = "form", ObjectName = "FmVehicleList",
            Member = member ?? "Grid_A", Parent = parent ?? (member == "Grid_B" ? "Grid_B" : null),
            After = model is null ? null : "Grid_B", Model = model ?? "FleetCustom",
        });

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_field_places_the_field_before_a_sibling()
    {
        var (result, capture) = Positioned(GroupTableXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField, Kind = "table", ObjectName = "FmVehicle",
            Member = "LicensePlate", Type = "Name", Before = "Make", Model = "FleetCustom",
        });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "VIN", "LicensePlate", "Make" }, Names(capture, "FmVehicle", "Fields"));
    }

    [Fact]
    public void Add_field_group_places_new_fields_in_a_group_and_a_new_group_among_groups()
    {
        var (result, capture) = Positioned(GroupTableXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddFieldGroup, Kind = "table", ObjectName = "FmVehicle",
            Member = "Overview", Fields = ["Plate", "Colour"], After = "VIN", Model = "FleetCustom",
        });
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "VIN", "Plate", "Colour", "Make" }, Names(capture, "Overview", "Fields", "DataField"));

        (result, capture) = Positioned(GroupTableXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddFieldGroup, Kind = "table", ObjectName = "FmVehicle",
            Member = "Identification", Fields = ["VIN"], Before = "Details", Model = "FleetCustom",
        });
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "Overview", "Identification", "Details" }, Names(capture, "FmVehicle", "FieldGroups"));
    }

    [Fact]
    public void After_and_before_are_refused_together_and_on_operations_that_do_not_place()
    {
        var (both, _) = Positioned(GridFormXml, AddControlStep("Grid_New", "String", "Grid") with { After = "Grid_A", Before = "Grid_B" });
        Assert.False(both.Ok);

        var (index, capture) = Positioned(GroupTableXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddIndex, Kind = "table", ObjectName = "FmVehicle",
            Member = "VinIdx", Fields = ["VIN"], After = "X", Model = "FleetCustom",
        });
        Assert.False(index.Ok);
        Assert.Null(capture.WriteVerb);

        var step = Assert.Single(BatchStepParser.Parse(
            """[{"operation":"move-control","member":"Grid_C","before":"Grid_A"}]""", "form", "FmVehicleList", null));
        Assert.Equal((ObjectModifyEngine.Operation.MoveControl, "Grid_A"), (step.Operation, step.Before));
    }

    // ---- add-menu-element -----------------------------------------------------------

    private const string MenuXml =
        "<AxMenu xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ConMenu</Name><Label>@Con:Menu</Label><Elements>" +
        "<AxMenuElement i:type=\"AxMenuElementSubMenu\"><Name>Imports</Name><Elements>" +
        "<AxMenuElement i:type=\"AxMenuElementMenuItem\"><Name>ConImportA</Name><MenuItemName>ConImportA</MenuItemName></AxMenuElement>" +
        "<AxMenuElement i:type=\"AxMenuElementMenuItem\"><Name>ConImportB</Name><MenuItemName>ConImportB</MenuItemName></AxMenuElement>" +
        "</Elements></AxMenuElement>" +
        "<AxMenuElement i:type=\"AxMenuElementSubMenu\"><Name>Setup</Name><Elements /></AxMenuElement>" +
        "</Elements></AxMenu>";

    // The layout Visual Studio writes: the menu in the metadata namespace, each menu element in none.
    private const string NamespacedMenuXml =
        "<AxMenu xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns=\"Microsoft.Dynamics.AX.Metadata.V1\"><Name>ConMenu</Name><Elements>" +
        "<AxMenuElement xmlns=\"\" i:type=\"AxMenuElementSubMenu\"><Name>Periodic</Name><Elements>" +
        "<AxMenuElement xmlns=\"\" i:type=\"AxMenuElementSubMenu\"><Name>Imports</Name><Elements>" +
        "<AxMenuElement xmlns=\"\" i:type=\"AxMenuElementMenuItem\"><Name>ConImportA</Name><MenuItemName>ConImportA</MenuItemName></AxMenuElement>" +
        "</Elements></AxMenuElement>" +
        "<AxMenuElement xmlns=\"\" i:type=\"AxMenuElementSubMenu\"><Name>Empty</Name></AxMenuElement>" +
        "</Elements></AxMenuElement>" +
        "</Elements></AxMenu>";

    private (ToolResult<object> Result, BridgeCapture Capture) AddMenuElement(
        string name, Func<ObjectModifyEngine.ModifyRequest, ObjectModifyEngine.ModifyRequest>? with = null, string model = "FleetCustom",
        string menuXml = MenuXml)
    {
        var capture = new BridgeCapture(menuXml);
        using var harness = FakeBridge.Create(capture.Respond);
        var request = new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddMenuElement,
            Kind = "menu",
            ObjectName = "ConMenu",
            Member = name,
            Model = model,
        };
        return (ObjectModifyEngine.ModifyCore(with?.Invoke(request) ?? request, _repo, harness.Client, _journalDb), capture);
    }

    private static XElement WrittenMenuContainer(BridgeCapture capture, string? submenu)
    {
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        return submenu is null
            ? root.Element("Elements")!
            : root.Descendants("AxMenuElement").Single(e => e.Element("Name")?.Value == submenu).Element("Elements")!;
    }

    [Theory]
    [InlineData("Imports")]   // a submenu inside a submenu
    [InlineData("Periodic")]  // a submenu of the menu
    [InlineData("Empty")]     // a submenu with no Elements list yet
    [InlineData(null)]        // the menu itself
    public void Add_menu_element_writes_the_element_in_no_namespace_as_visual_studio_does(string? parent)
    {
        var (result, capture) = AddMenuElement("ConImportNew",
            r => r with { Parent = parent, MenuItemType = "action" }, menuXml: NamespacedMenuXml);

        Assert.True(result.Ok, result.Error?.Message);
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        var added = root.Descendants().Single(e => e.Name.LocalName == "AxMenuElement"
                                                   && e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == "ConImportNew"));
        Assert.Equal(XNamespace.None, added.Name.Namespace);
        Assert.All(added.Elements(), c => Assert.Equal(XNamespace.None, c.Name.Namespace));
        // The list it went into keeps its parent's namespace: the metadata one under the menu, none under a submenu.
        Assert.Equal(added.Parent!.Parent!.Name.Namespace, added.Parent.Name.Namespace);
        Assert.Contains("<AxMenuElement xmlns=\"\"", (string)capture.WriteArgs!["xml"]!);
    }

    [Fact]
    public void Add_menu_element_puts_an_action_item_in_a_submenu_after_a_sibling()
    {
        var (result, capture) = AddMenuElement("ConImportNew", r => r with
        {
            Parent = "imports", After = "ConImportA", MenuItemType = "action",
        });

        Assert.True(result.Ok, result.Error?.Message);
        var items = WrittenMenuContainer(capture, "Imports").Elements().ToList();
        Assert.Equal(new[] { "ConImportA", "ConImportNew", "ConImportB" }, items.Select(e => e.Element("Name")!.Value).ToArray());
        var added = items[1];
        Assert.Equal("AxMenuElementMenuItem", (string?)added.Attribute(Xsi + "type"));
        Assert.Equal("ConImportNew", added.Element("MenuItemName")!.Value);
        Assert.Equal("Action", added.Element("MenuItemType")!.Value);
    }

    [Fact]
    public void Add_menu_element_adds_a_labelled_submenu_at_the_end_of_the_menu()
    {
        var (result, capture) = AddMenuElement("Exports", r => r with { MenuElementType = "submenu", Label = "@Con:Exports" });

        Assert.True(result.Ok, result.Error?.Message);
        var added = WrittenMenuContainer(capture, null).Elements().Last();
        Assert.Equal("AxMenuElementSubMenu", (string?)added.Attribute(Xsi + "type"));
        Assert.Equal("@Con:Exports", added.Element("Label")!.Value);
        Assert.NotNull(added.Element("Elements"));
    }

    [Theory]
    [InlineData("Tile", "Tile")]
    [InlineData("MenuReference", "MenuName")]
    public void Add_menu_element_writes_tiles_and_menu_references_with_their_target(string type, string element)
    {
        var (result, capture) = AddMenuElement("Dashboard", r => r with { MenuElementType = type, MenuTarget = "ConTarget", Parent = "Setup" });

        Assert.True(result.Ok, result.Error?.Message);
        var added = WrittenMenuContainer(capture, "Setup").Elements().Single();
        Assert.Equal("ConTarget", added.Element(element)!.Value);
        Assert.Equal("Dashboard", added.Element("Name")!.Value);
    }

    [Theory]
    [InlineData("ConImportA", "Imports", null, null)]        // name taken in that container
    [InlineData("ConNew", "NoSuchSubmenu", null, null)]      // no such submenu
    [InlineData("ConNew", "Imports", "NoSuchSibling", null)] // no such sibling
    [InlineData("ConNew", null, null, "Button")]             // not an element type
    public void Add_menu_element_refuses_what_it_cannot_place(string name, string? parent, string? after, string? type)
    {
        var (result, capture) = AddMenuElement(name, r => r with { Parent = parent, After = after, MenuElementType = type });

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_menu_element_on_a_menu_of_another_model_points_at_a_menu_extension()
    {
        var (result, capture) = AddMenuElement("ConNew", model: "ApplicationSuite");

        Assert.False(result.Ok);
        Assert.Contains("generate extension Menu", result.Error!.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_menu_element_applies_to_menus_only_and_batches_take_its_keys()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);
        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddMenuElement,
            Kind = "table", ObjectName = "FmVehicle", Member = "X", Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);

        var step = Assert.Single(BatchStepParser.Parse(
            """[{"operation":"add-menu-element","member":"ConNew","type":"MenuItem","target":"ConMI","menuItemType":"Output","parent":"Imports","after":"ConImportA"}]""",
            "menu", "ConMenu", null));
        Assert.Equal(("MenuItem", "ConMI", "Output", "Imports", "ConImportA"),
            (step.MenuElementType, step.MenuTarget, step.MenuItemType, step.Parent, step.After));
    }

    // ---- modify property --clear ---------------------------------------------------

    private ToolResult<object> ClearTableProperty(BridgeCapture capture, string member, string? value = null)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = member,
            Value = value,
            Clear = true,
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
    }

    [Theory]
    [InlineData("<ClusteredIndex>VinIdx</ClusteredIndex>", "VinIdx")]
    // The old workaround, --value "" through cmd /c, left an empty element behind.
    [InlineData("<ClusteredIndex></ClusteredIndex>", "")]
    public void Clear_removes_the_property_element_so_it_is_back_at_its_default(string element, string oldValue)
    {
        var capture = new BridgeCapture(
            $"<AxTable><Name>FmVehicle</Name><Label>@SYS1</Label>{element}<TableGroup>Main</TableGroup></AxTable>");

        var result = ClearTableProperty(capture, "clusteredindex");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains($"oldValue = {oldValue},", result.Data!.ToString());
        Assert.Contains("cleared = True", result.Data!.ToString());
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal(new[] { "Name", "Label", "TableGroup" },
            written.Root!.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    [Fact]
    public void Clear_of_a_property_that_is_not_set_changes_nothing()
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name><TableGroup>Main</TableGroup></AxTable>");

        var result = ClearTableProperty(capture, "ClusteredIndex");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("cleared = False", result.Data!.ToString());
        if (capture.WriteArgs is not null)
            Assert.Null(XDocument.Parse((string)capture.WriteArgs["xml"]!).Root!.Element("ClusteredIndex"));
    }

    [Fact]
    public void Clear_of_the_last_child_also_removes_the_parent_it_leaves_empty()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Read>Allow</Read></SubscriberAccessLevel></AxTable>");

        var result = ClearTableProperty(capture, "SubscriberAccessLevel.Read");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("SubscriberAccessLevel"));
    }

    [Fact]
    public void Clear_of_one_child_keeps_its_siblings()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Create>Deny</Create><Read>Allow</Read></SubscriberAccessLevel></AxTable>");

        var result = ClearTableProperty(capture, "SubscriberAccessLevel.Read");

        Assert.True(result.Ok, result.Error?.Message);
        var grant = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("SubscriberAccessLevel")!;
        Assert.Equal(new[] { "Create" }, grant.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    [Fact]
    public void Clear_under_a_parent_that_is_not_there_does_not_create_it()
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");

        var result = ClearTableProperty(capture, "SubscriberAccessLevel.Read");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("property = SubscriberAccessLevel.Read", result.Data!.ToString());
        if (capture.WriteArgs is not null)
            Assert.Null(XDocument.Parse((string)capture.WriteArgs["xml"]!).Root!.Element("SubscriberAccessLevel"));
    }

    [Theory]
    [InlineData("SubscriberAccessLevel", "SubscriberAccessLevel.<CHILD> --clear")]
    [InlineData("Fields", "remove-field")]
    public void Clear_of_a_property_that_holds_child_elements_is_refused_before_any_write(string member, string hint)
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Read>Allow</Read></SubscriberAccessLevel>" +
            "<Fields><AxTableField><Name>VIN</Name></AxTableField></Fields></AxTable>");

        var result = ClearTableProperty(capture, member);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains(hint, result.Error.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Clear_with_a_value_is_refused_and_a_missing_value_points_at_clear()
    {
        var both = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");
        var result = ClearTableProperty(both, "ClusteredIndex", value: "VinIdx");
        Assert.False(result.Ok);
        Assert.Contains("not both", result.Error!.Message);
        Assert.Null(both.WriteVerb);

        var neither = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");
        using var harness = FakeBridge.Create(neither.Respond);
        var missing = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table", ObjectName = "FmVehicle", Member = "ClusteredIndex", Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
        Assert.False(missing.Ok);
        Assert.Contains("--clear", missing.Error!.Hint);
    }

    [Fact]
    public void Clear_on_an_object_changed_through_an_extension_is_refused_before_any_write()
    {
        // CustTable is ApplicationSuite's, so the change would go to an extension, where removing
        // an element reports "not set" while the table keeps its value.
        var capture = new BridgeCapture("<AxTableExtension><Name>CustTable.Extension</Name></AxTableExtension>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table", ObjectName = "CustTable", Member = "ClusteredIndex", Clear = true,
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("--clear removes a property of the object itself", result.Error.Message);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_property_of_a_menu_item_of_another_model_goes_into_a_menu_item_extension()
    {
        // ReqCalcExplode is a Microsoft menu item. The property used to be written on the menu
        // item itself, in Microsoft's model, because its type had no extension.
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "menuitemaction", ObjectName = "ReqCalcExplode", Member = "object",
            Value = "ContosoPlanningRunner", Model = "ApplicationSuite", ExtensionModel = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("menuitemactionextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("ReqCalcExplode.Extension", (string?)capture.WriteArgs["name"]);
        var root = XDocument.Parse((string)capture.WriteArgs["xml"]!).Root!;
        var mod = Assert.Single(root.Elements().Single(e => e.Name.LocalName == "PropertyModifications").Elements());
        Assert.Equal("AxPropertyModification", mod.Name.LocalName);
        // Spelled as the menu item's contract spells it.
        Assert.Equal("Object", mod.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("ContosoPlanningRunner", mod.Elements().Single(e => e.Name.LocalName == "Value").Value);
        // Nothing of the base menu item lands on the extension's root.
        Assert.DoesNotContain(root.Elements(), e => e.Name.LocalName == "Object");
    }

    [Fact]
    public void A_property_modification_the_extension_already_has_is_updated_not_repeated()
    {
        var capture = new BridgeCapture(
            "<AxTableExtension><Name>CustTable.Extension</Name><PropertyModifications>"
            + "<AxPropertyModification><Name>Label</Name><Value>@SYS1</Value></AxPropertyModification>"
            + "</PropertyModifications></AxTableExtension>");
        using var harness = FakeBridge.Create(capture.Respond);
        IndexTableExtensions("FleetCustom", ("CustTable.Extension", null));

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table", ObjectName = "CustTable", Member = "Label", Value = "@SYS2",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var mods = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!
            .Elements().Single(e => e.Name.LocalName == "PropertyModifications").Elements().ToList();
        var mod = Assert.Single(mods);
        Assert.Equal("@SYS2", mod.Elements().Single(e => e.Name.LocalName == "Value").Value);
    }

    [Fact]
    public void A_property_modification_the_base_type_does_not_have_is_refused()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "menuitemaction", ObjectName = "ReqCalcExplode", Member = "Objekt",
            Value = "X", Model = "ApplicationSuite", ExtensionModel = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_batch_step_takes_clear()
    {
        var step = Assert.Single(BatchStepParser.Parse(
            """[{"operation":"property","member":"ClusteredIndex","clear":true}]""", "table", "FmVehicle", null));

        Assert.True(step.Clear);
        Assert.Null(step.Value);
    }

    // ---- properties with child elements (SubscriberAccessLevel) ------------------

    private ToolResult<object> SetTableProperty(BridgeCapture capture, string member, string value)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = member,
            Value = value,
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);
    }

    [Fact]
    public void A_dotted_property_creates_the_missing_parent_and_child_in_contract_order()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><Label>@SYS1</Label><TableGroup>Main</TableGroup></AxTable>");

        var result = SetTableProperty(capture, "SubscriberAccessLevel.Read", "allow");

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        // SubscriberAccessLevel sorts between Label and TableGroup in the AxTable contract.
        Assert.Equal(new[] { "Name", "Label", "SubscriberAccessLevel", "TableGroup" },
            written.Root!.Elements().Select(e => e.Name.LocalName).ToArray());
        // The enum value is written in the contract's spelling.
        Assert.Equal("Allow", written.Root.Element("SubscriberAccessLevel")!.Element("Read")!.Value);
    }

    [Fact]
    public void A_dotted_property_updates_an_existing_child_and_keeps_its_siblings()
    {
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Read>Deny</Read></SubscriberAccessLevel></AxTable>");

        var result = SetTableProperty(capture, "subscriberaccesslevel.create", "Allow");
        Assert.True(result.Ok, result.Error?.Message);
        var grant = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!.Element("SubscriberAccessLevel")!;
        // Create precedes Read in AccessGrant, and the name is written in the contract's case.
        Assert.Equal(new[] { "Create", "Read" }, grant.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("Deny", grant.Element("Read")!.Value);

        var update = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Read>Deny</Read></SubscriberAccessLevel></AxTable>");
        var second = SetTableProperty(update, "SubscriberAccessLevel.Read", "Allow");
        Assert.True(second.Ok, second.Error?.Message);
        Assert.Contains("oldValue = Deny", second.Data!.ToString());
        Assert.Equal("Allow", XDocument.Parse((string)update.WriteArgs!["xml"]!)
            .Root!.Element("SubscriberAccessLevel")!.Element("Read")!.Value);
    }

    [Fact]
    public void A_plain_value_for_a_property_with_child_elements_is_refused_before_any_write()
    {
        // The real failure: the text replaced AccessGrant's children and the bridge could not
        // deserialize the result ("Expecting state 'Element'.. Encountered 'Text'").
        var capture = new BridgeCapture(
            "<AxTable><Name>FmVehicle</Name><SubscriberAccessLevel><Read>Allow</Read></SubscriberAccessLevel></AxTable>");

        var result = SetTableProperty(capture, "SubscriberAccessLevel", "Allow");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("SubscriberAccessLevel.<CHILD>", result.Error.Hint);
        Assert.Contains("Correct, Create, Delete, Invoke, Read, Update", result.Error.Hint);
        Assert.Contains("Allow, Deny, Unset", result.Error.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Theory]
    [InlineData("SubscriberAcessLevel")]          // misspelled property
    [InlineData("SubscriberAccessLevel.Reed")]    // misspelled child
    [InlineData("Fields.Name")]                   // a collection, not a property with children
    [InlineData("Label.Text")]                    // a value, not a property with children
    public void A_property_path_the_contract_does_not_declare_is_refused_and_nothing_is_written(string member)
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");

        var result = SetTableProperty(capture, member, "Allow");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Hint));
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void A_child_value_outside_its_enum_is_refused_with_the_allowed_values()
    {
        var capture = new BridgeCapture("<AxTable><Name>FmVehicle</Name></AxTable>");

        var result = SetTableProperty(capture, "SubscriberAccessLevel.Read", "Maybe");

        Assert.False(result.Ok);
        Assert.Contains("AccessGrantPermission", result.Error!.Message);
        Assert.Contains("Allow, Deny, Unset", result.Error.Hint);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Add_control_appends_a_bound_control_to_the_named_container()
    {
        var capture = new BridgeCapture(FormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        // The form is in a Microsoft model per the index; --model pins it to the custom
        // one so this test exercises the control edit, not the extension fallback.
        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "Grid_Make",
            Type = "String",
            Parent = "Grid",
            DataSource = "FmVehicle",
            DataField = "Make",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var control = written.Descendants()
            .Single(e => e.Name.LocalName == "AxFormControl" && e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == "Grid_Make"));
        Assert.Equal("Grid", control.Parent!.Parent!.Elements().First(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("Make", control.Elements().First(e => e.Name.LocalName == "DataField").Value);
    }

    [Fact]
    public void Add_field_on_a_data_entity_says_where_the_field_goes_instead_of_table_not_found()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuiteEntities") with
        {
            DataEntities = new[]
            {
                new ExtractedDataEntity("ForecastModelEntity", null, null, "ForecastModelStaging", null, null, "x",
                    Array.Empty<ExtractedDataEntityField>()),
            },
        });
        var capture = new BridgeCapture(null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField, Kind = "table", ObjectName = "ForecastModelEntity",
            Member = "FABX", Type = "Name", ExtensionSuffix = "FAB",
        }, _repo, harness.Client, _journalDb);

        Assert.Equal(D365FoErrorCodes.NotSupportedForEntity, result.Error?.Code);
        Assert.Contains("ForecastModelStaging", result.Error!.Hint);
        Assert.Equal(0, capture.WriteCount);
    }

    // ---- control properties and the form-pattern check (C1/C2) ------------------

    private ToolResult<object> RunOnForm(BridgeCapture capture, ObjectModifyEngine.ModifyRequest request)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(request with { Kind = "form", ObjectName = "FmVehicleList", Model = "FleetCustom" },
            _repo, harness.Client, _journalDb);
    }

    private static XElement Control(BridgeCapture capture, string name)
        => XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants()
            .Single(e => e.Name.LocalName == "AxFormControl" && e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == name));

    [Fact]
    public void Control_property_sets_a_property_the_control_type_declares()
    {
        var capture = new BridgeCapture(FormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty, Kind = "form", ObjectName = "x",
            Member = "Grid", Property = "multiselect", Value = "true",
        });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Yes", Control(capture, "Grid").Elements().Single(e => e.Name.LocalName == "MultiSelect").Value);
    }

    [Theory]
    [InlineData("ForecastShipDate", "x", "has no property")]
    [InlineData("MultiSelect", "maybe", "is not a value of NoYes")]
    public void Control_property_refuses_what_the_control_type_does_not_take(string property, string value, string message)
    {
        var capture = new BridgeCapture(FormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty, Kind = "form", ObjectName = "x",
            Member = "Grid", Property = property, Value = value,
        });

        Assert.False(result.Ok);
        Assert.Contains(message, result.Error!.Message);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void Add_control_writes_the_properties_it_is_given()
    {
        var capture = new BridgeCapture(FormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl, Kind = "form", ObjectName = "x",
            Member = "DetailsGroup", Type = "Group",
            Properties = new Dictionary<string, string> { ["Caption"] = "@Fleet:Details", ["Pattern"] = "FieldsFieldGroups", ["PatternVersion"] = "1.1" },
        });

        Assert.True(result.Ok, result.Error?.Message);
        var group = Control(capture, "DetailsGroup");
        Assert.Equal("@Fleet:Details", group.Elements().Single(e => e.Name.LocalName == "Caption").Value);
        Assert.Equal("FieldsFieldGroups", group.Elements().Single(e => e.Name.LocalName == "Pattern").Value);
        // The sub-pattern brings what it requires (VS: "ColumnsMode … must have value 'Fill'").
        Assert.Equal("Fill", group.Elements().Single(e => e.Name.LocalName == "ColumnsMode").Value);
    }

    [Fact]
    public void A_batch_step_with_a_key_nothing_reads_is_refused()
    {
        const string steps = "[{\"operation\":\"add-control\",\"member\":\"G\",\"type\":\"Group\",\"captoin\":\"@X\"}]";

        var ex = Assert.Throws<InvalidOperationException>(() => BatchStepParser.Parse(steps, "form", "FmVehicleList", null));

        Assert.Contains("captoin", ex.Message);
    }

    [Fact]
    public void A_batch_step_carries_control_properties()
    {
        const string steps = "[{\"operation\":\"add-control\",\"member\":\"G\",\"type\":\"Group\",\"properties\":{\"Caption\":\"@X\",\"Skip\":true}}," +
                             "{\"operation\":\"control-property\",\"control\":\"G\",\"property\":\"Style\",\"value\":\"Auto\"}]";

        var parsed = BatchStepParser.Parse(steps, "form", "FmVehicleList", null);

        Assert.Equal("@X", parsed[0].Properties!["caption"]);
        Assert.Equal("Yes", parsed[0].Properties!["Skip"]);
        Assert.Equal(ObjectModifyEngine.Operation.SetControlProperty, parsed[1].Operation);
        Assert.Equal("G", parsed[1].Member);
    }

    [Fact]
    public void A_form_write_reports_the_pattern_rules_it_newly_breaks()
    {
        var toc = D365FO.Core.Scaffolding.XppScaffolder.Form("FmVehicleList", "FmVehicle",
            D365FO.Core.Scaffolding.FormPattern.TableOfContents, "@X",
            gridFields: new[] { "VIN" }, sections: new[] { new D365FO.Core.Scaffolding.FormSectionSpec("TabPageGeneral", "General") });
        var capture = new BridgeCapture(toc);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveControl, Kind = "form", ObjectName = "x",
            Member = "TabPageGeneralTitleGroup",
        });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, capture.WriteCount);
        Assert.NotNull(result.Warnings);
        Assert.Contains(result.Warnings!, w => w.StartsWith("form-pattern FP003", StringComparison.Ordinal) && w.Contains("[TabPageGeneral]"));
        Assert.Contains(result.Warnings!, w => w.Contains("form-pattern spec TableOfContents"));
    }

    private const string TileFormXml =
        "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleList</Name><Design><Controls>" +
        "<AxFormControl i:type=\"AxFormGridControl\"><Name>Grid</Name><Type>Grid</Type><Controls /></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormMenuFunctionButtonControl\"><Name>VehicleTile</Name><Type>MenuFunctionButton</Type>" +
        "<FormControlExtension><Name>TileButtonControl</Name><ExtensionComponents /><ExtensionProperties /></FormControlExtension></AxFormControl>" +
        "<AxFormControl><Name>VehiclePart</Name>" +
        "<FormControlExtension><Name>FormPartControl</Name><ExtensionComponents /><ExtensionProperties /></FormControlExtension></AxFormControl>" +
        "</Controls></Design></AxForm>";

    [Fact]
    public void Add_control_types_a_tile_as_the_menu_function_button_it_extends()
    {
        var capture = new BridgeCapture(FormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl, Kind = "form", ObjectName = "x",
            Member = "NewTile", Type = "TileButtonControl",
        });

        Assert.True(result.Ok, result.Error?.Message);
        var tile = Control(capture, "NewTile");
        Assert.Equal("AxFormMenuFunctionButtonControl", (string?)tile.Attribute(D365FO.Core.FormPatterns.FormControlFactory.Xsi + "type"));
        Assert.Equal("MenuFunctionButton", tile.Elements().Single(e => e.Name.LocalName == "Type").Value);
        Assert.Equal("TileButtonControl", tile.Elements().Single(e => e.Name.LocalName == "FormControlExtension")
            .Elements().Single(e => e.Name.LocalName == "Name").Value);
        var node = D365FO.Core.FormPatterns.FormDesignWalker.Walk(new XElement("Design", new XElement("Controls", new XElement(tile))))
            .Controls.Single();
        Assert.Equal("TileButtonControl", node.Type);
    }

    [Fact]
    public void Add_control_types_a_form_part_as_the_container_it_extends()
    {
        var capture = new BridgeCapture(FormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl, Kind = "form", ObjectName = "x",
            Member = "NewPart", Type = "FormPartControl",
        });

        Assert.True(result.Ok, result.Error?.Message);
        // The shape of all 734 form parts of the shipped forms.
        var part = Control(capture, "NewPart");
        Assert.Equal("AxFormContainerControl", (string?)part.Attribute(D365FO.Core.FormPatterns.FormControlFactory.Xsi + "type"));
        Assert.Equal("Container", part.Elements().Single(e => e.Name.LocalName == "Type").Value);
        Assert.Equal("FormPartControl", part.Elements().Single(e => e.Name.LocalName == "FormControlExtension")
            .Elements().Single(e => e.Name.LocalName == "Name").Value);
    }

    [Theory]
    [InlineData("VehicleTile", "TILE", "tile", "FmVehicleTile", "TileButtonControl")]
    [InlineData("VehiclePart", "targetname", "targetName", "FmVehiclePart", "FormPartControl")]
    public void Control_property_writes_a_binding_into_the_controls_extension(
        string control, string property, string canonical, string value, string extension)
    {
        var capture = new BridgeCapture(TileFormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty, Kind = "form", ObjectName = "x",
            Member = control, Property = property, Value = value,
        });

        Assert.True(result.Ok, result.Error?.Message);
        var ext = Control(capture, control).Elements().Single(e => e.Name.LocalName == "FormControlExtension");
        Assert.Equal(extension, ext.Elements().Single(e => e.Name.LocalName == "Name").Value);
        var entry = ext.Descendants().Single(e => e.Name.LocalName == "AxFormControlExtensionProperty");
        Assert.Equal(canonical, entry.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("String", entry.Elements().Single(e => e.Name.LocalName == "Type").Value);
        Assert.Equal(value, entry.Elements().Single(e => e.Name.LocalName == "Value").Value);
    }

    [Theory]
    [InlineData("VehicleTile", "tile", """<Value i:nil="true" />""")]
    [InlineData("VehiclePart", "targetName", """<Value i:nil="1" />""")]
    [InlineData("VehicleTile", "tile", "")]
    public void Control_property_updates_an_unset_binding_without_discarding_metadata(
        string control, string property, string previousValueXml)
    {
        var form = XDocument.Parse(TileFormXml);
        var properties = form.Descendants("AxFormControl").Single(e => (string?)e.Element("Name") == control)
            .Descendants("ExtensionProperties").Single();
        properties.Add(XElement.Parse($"""
            <AxFormControlExtensionProperty xmlns:i="http://www.w3.org/2001/XMLSchema-instance" marker="keep">
              <Name>{property}</Name>
              <Type>String</Type>
              <TypeName>ExampleBinding</TypeName>
              <Tags>example</Tags>
              {previousValueXml}
            </AxFormControlExtensionProperty>
            """));
        var capture = new BridgeCapture(form.ToString());

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty, Kind = "form", ObjectName = "x",
            Member = control, Property = property, Value = "ExampleTarget",
        });

        Assert.True(result.Ok, result.Error?.Message);
        var entry = Control(capture, control).Descendants("AxFormControlExtensionProperty").Single();
        Assert.Equal("keep", (string?)entry.Attribute("marker"));
        Assert.Equal("ExampleBinding", (string?)entry.Element("TypeName"));
        Assert.Equal("example", (string?)entry.Element("Tags"));
        var design = D365FO.Core.Scaffolding.FormDesignReader.Parse((string)capture.WriteArgs!["xml"]!);
        var updated = Assert.Single(design!.Controls, c => c.Name == control);
        Assert.Equal("ExampleTarget", property == "tile" ? updated.Tile : updated.Part);
    }

    [Theory]
    [InlineData("Grid", "tile")]
    [InlineData("VehiclePart", "tile")]
    [InlineData("VehicleTile", "targetName")]
    public void Control_property_refuses_a_binding_the_control_does_not_carry(string control, string property)
    {
        var capture = new BridgeCapture(TileFormXml);

        var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty, Kind = "form", ObjectName = "x",
            Member = control, Property = property, Value = "FmVehicleTile",
        });

        Assert.False(result.Ok);
        Assert.Contains("binding", result.Error!.Message);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void With_enforcement_switched_on_a_pattern_breaking_form_write_is_refused()
    {
        var toc = D365FO.Core.Scaffolding.XppScaffolder.Form("FmVehicleList", "FmVehicle",
            D365FO.Core.Scaffolding.FormPattern.TableOfContents, "@X",
            gridFields: new[] { "VIN" }, sections: new[] { new D365FO.Core.Scaffolding.FormSectionSpec("TabPageGeneral", "General") });
        var capture = new BridgeCapture(toc);
        var previous = Environment.GetEnvironmentVariable(ObjectModifyEngine.FormPatternEnforceKey);
        Environment.SetEnvironmentVariable(ObjectModifyEngine.FormPatternEnforceKey, "true");
        try
        {
            var result = RunOnForm(capture, new ObjectModifyEngine.ModifyRequest
            {
                Operation = ObjectModifyEngine.Operation.RemoveControl, Kind = "form", ObjectName = "x",
                Member = "TabPageGeneralTitleGroup",
            });

            Assert.Equal("FORM_PATTERN_VIOLATION", result.Error?.Code);
            Assert.Equal(0, capture.WriteCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ObjectModifyEngine.FormPatternEnforceKey, previous);
        }
    }

    [Theory]
    [InlineData("Integer")]
    [InlineData("Int")]
    public void Add_control_writes_an_integer_control_the_metadata_model_declares(string requested)
    {
        var capture = new BridgeCapture(FormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "Grid_Seats",
            Type = requested,
            Parent = "Grid",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var control = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants()
            .Single(e => e.Name.LocalName == "AxFormControl" && e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == "Grid_Seats"));
        Assert.Equal("AxFormIntegerControl", (string?)control.Attribute(xsi + "type"));
        Assert.Equal("Integer", control.Elements().Single(e => e.Name.LocalName == "Type").Value);
    }

    [Fact]
    public void Add_control_reports_an_unknown_parent_instead_of_writing_at_the_root()
    {
        var capture = new BridgeCapture(FormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "Foo",
            Type = "String",
            Parent = "NoSuchContainer",
            Model = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ControlNotFound, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Theory]
    [InlineData(false, "createObject")]
    [InlineData(true, "updateObject")]
    public void Add_control_places_a_bound_checkbox_under_an_inherited_group(bool extensionExists, string writeVerb)
    {
        const string ns = "Microsoft.Dynamics.AX.Metadata.V6";
        const string extensionXml = "<AxFormExtension xmlns=\"" + ns + "\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">" +
            "<Name>FmVehicleList.Fleet</Name><Controls i:nil=\"true\" /><PropertyModifications /></AxFormExtension>";
        if (extensionExists)
        {
            _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
            {
                Extensions = [new ExtractedObjectExtension("Form", "FmVehicleList", "FmVehicleList.Fleet", null)],
            });
        }

        var capture = new BridgeCapture(extensionExists ? extensionXml : null) { BaseFormXml = FormXml };
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "Grid_Validated",
            Type = "CheckBox",
            Parent = "grid",
            DataSource = "FmVehicle",
            DataField = "Validated",
            ExtensionSuffix = "Fleet",
            ExtensionModel = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, capture.WriteCount);
        Assert.Equal(writeVerb, capture.WriteVerb);
        Assert.Equal("formextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("FmVehicleList.Fleet", (string?)capture.WriteArgs!["name"]);
        Assert.Equal("FleetCustom", (string?)capture.WriteArgs!["model"]);

        XNamespace formNamespace = ns;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var root = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Root!;
        Assert.Equal(formNamespace + "AxFormExtension", root.Name);
        Assert.Equal("FmVehicleList.Fleet", root.Element(formNamespace + "Name")!.Value);
        var controls = root.Element(formNamespace + "Controls")!;
        Assert.Null(controls.Attribute(xsi + "nil"));
        var addition = Assert.Single(controls.Elements());
        Assert.Equal("AxFormExtensionControl", addition.Name);
        Assert.False(string.IsNullOrWhiteSpace((string?)addition.Element("Name")));
        Assert.Equal("Grid", (string?)addition.Element("Parent"));
        var control = addition.Element("FormControl")!;
        Assert.Equal("AxFormCheckBoxControl", (string?)control.Attribute(xsi + "type"));
        Assert.Equal("Grid_Validated", (string?)control.Element("Name"));
        Assert.Equal("CheckBox", (string?)control.Element("Type"));
        Assert.Equal("Validated", (string?)control.Element("DataField"));
        Assert.Equal("FmVehicle", (string?)control.Element("DataSource"));
        if (extensionExists)
            Assert.Equal(formNamespace + "PropertyModifications", root.Elements().Last().Name);
    }

    private const string NestedFormXml =
        "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleList</Name><Design><Controls>" +
        "<AxFormControl i:type=\"AxFormGridControl\"><Name>Grid</Name><Type>Grid</Type><Controls>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>Grid_VIN</Name><Type>String</Type></AxFormControl>" +
        "</Controls></AxFormControl></Controls></Design></AxForm>";

    private static ObjectModifyEngine.ModifyRequest AddControlStep(string member, string type, string? parent) => new()
    {
        Operation = ObjectModifyEngine.Operation.AddControl,
        Kind = "form",
        ObjectName = "FmVehicleList",
        Member = member,
        Type = type,
        Parent = parent,
        Model = "FleetCustom",
    };

    [Theory]
    [InlineData("RadioButton", "Grid", "AxFormGridControl")]
    [InlineData("Radio", "grid", "AxFormGridControl")]
    [InlineData("ListBox", "Grid", "AxFormGridControl")]
    [InlineData("String", "Grid_VIN", "AxFormStringControl")]
    [InlineData("TabPage", null, "Design root")]
    public void Add_control_refuses_a_control_its_parent_cannot_take(string type, string? parent, string under)
    {
        var capture = new BridgeCapture(NestedFormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(
            AddControlStep("NewControl", type, parent), _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ControlNotAllowed, result.Error!.Code);
        Assert.Contains(under, result.Error.Message);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void A_refused_placement_names_the_parents_that_do_accept_the_control()
    {
        var capture = new BridgeCapture(NestedFormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(
            AddControlStep("Grid_Choice", "RadioButton", "Grid"), _repo, harness.Client, _journalDb);

        var hint = result.Error!.Hint!;
        var parents = hint[(hint.IndexOf(':') + 1)..hint.IndexOf('.')].Split(',', StringSplitOptions.TrimEntries);
        Assert.Equal("Design", parents[0]);
        Assert.Contains("Group", parents);
        Assert.Contains("TabPage", parents);
        Assert.DoesNotContain("Grid", parents);
        Assert.DoesNotContain("String", parents);
    }

    [Fact]
    public void A_batch_judges_a_control_against_a_parent_an_earlier_step_added()
    {
        var capture = new BridgeCapture(NestedFormXml);
        using var harness = FakeBridge.Create(capture.Respond);

        // The compiler asks the direct parent only: a column group inside the grid takes the
        // RadioButton the grid itself refuses.
        var request = AddControlStep("batch", "Group", null) with
        {
            Batch = new[]
            {
                AddControlStep("Grid_Group", "Group", "Grid"),
                AddControlStep("Grid_Choice", "RadioButton", "Grid_Group"),
            },
        };
        var allowed = ObjectModifyEngine.ModifyCore(request, _repo, harness.Client, _journalDb);

        Assert.True(allowed.Ok, allowed.Error?.Message);
        Assert.Equal(1, capture.WriteCount);

        var refused = ObjectModifyEngine.ModifyCore(request with
        {
            Batch = new[]
            {
                AddControlStep("Pages", "Tab", null),
                AddControlStep("Pages_Name", "String", "Pages"),
            },
        }, _repo, harness.Client, _journalDb);

        Assert.False(refused.Ok);
        Assert.Contains("AxFormTabControl", refused.Error!.Message);
        Assert.Equal(1, capture.WriteCount);
    }

    [Theory]
    [InlineData("RadioButton", "Grid")]
    [InlineData("String", "Grid_VIN")]
    [InlineData("TabPage", null)]
    public void Add_control_on_an_extension_judges_the_parent_inherited_from_the_base_form(string type, string? parent)
    {
        var capture = new BridgeCapture(readXml: null) { BaseFormXml = NestedFormXml };
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "NewControl",
            Type = type,
            Parent = parent,
            ExtensionModel = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ControlNotAllowed, result.Error!.Code);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void Add_control_refuses_an_unknown_inherited_parent_without_creating_the_extension()
    {
        var capture = new BridgeCapture(readXml: null) { BaseFormXml = FormXml };
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddControl,
            Kind = "form",
            ObjectName = "FmVehicleList",
            Member = "Foo",
            Type = "CheckBox",
            Parent = "NotOnBaseForm",
            ExtensionModel = "FleetCustom",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ControlNotFound, result.Error!.Code);
        Assert.Equal(0, capture.WriteCount);
    }

    // ---- the default extension suffix (issue 407) ----------------------------

    /// <summary>Add a field to CustTable with <c>D365FO_EXTENSION_SUFFIX</c> set; the extension name written.</summary>
    private (string? Name, string? Verb, IReadOnlyList<string> Warnings) ExtendCustTable(
        string? setting, string? requested = null, bool extensionExists = true)
    {
        var previous = Environment.GetEnvironmentVariable(ExtensionSuffix.SettingKey);
        Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, setting);
        try
        {
            var capture = new BridgeCapture(extensionExists ? "<AxTableExtension><Name>CustTable.Read</Name></AxTableExtension>" : null);
            using var harness = FakeBridge.Create(capture.Respond);
            var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
            {
                Operation = ObjectModifyEngine.Operation.AddField,
                Kind = "table",
                ObjectName = "CustTable",
                Member = "FleetRating",
                Type = "Name",
                ExtensionSuffix = requested,
            }, _repo, harness.Client, _journalDb);
            Assert.True(result.Ok, result.Error?.Message);
            return ((string?)capture.WriteArgs!["name"], capture.WriteVerb, result.Warnings ?? []);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, previous);
        }
    }

    private void IndexExtensions(string model, bool isCustom, params (string Kind, string Target, string Name)[] extensions) =>
        _repo.ApplyExtract(ExtractBatch.Empty(model) with
        {
            IsCustom = isCustom,
            Extensions = extensions.Select(e => new ExtractedObjectExtension(e.Kind, e.Target, e.Name, null)).ToArray(),
        });

    [Theory]
    [InlineData("CNT", null, "CustTable.CNT")]
    [InlineData(".CNT", null, "CustTable.CNT")]
    [InlineData("CNT", "", "CustTable.CNT")]        // a bare --extension
    [InlineData("CNT", ".FAB", "CustTable.FAB")]    // the caller's suffix wins
    public void A_new_extension_takes_the_configured_suffix(string setting, string? requested, string expected)
        => Assert.Equal(expected, ExtendCustTable(setting, requested).Name);

    [Fact]
    public void The_target_models_own_extension_wins_over_the_setting()
    {
        IndexExtensions("FleetCustom", true, ("Table", "CustTable", "CustTable.Fleet"));

        var (name, verb, _) = ExtendCustTable("CNT");

        Assert.Equal("CustTable.Fleet", name);
        Assert.NotEqual("createObject", verb);
        Assert.Equal("CustTable.Fleet", ExtendCustTable("CNT", "").Name);
    }

    [Fact]
    public void Extensions_of_another_model_or_another_kind_do_not_name_a_new_one()
    {
        IndexExtensions("CreditManagement", false, ("Table", "CustTable", "CustTable.CredMan"));
        IndexExtensions("FleetCustom", true, ("Form", "CustTable", "CustTable.FleetForm"));

        Assert.Equal("CustTable.CNT", ExtendCustTable("CNT").Name);
    }

    [Fact]
    public void A_form_extension_of_the_same_name_is_not_taken_for_the_table_extension()
    {
        IndexExtensions("FleetCustom", true, ("Form", "CustTable", "CustTable.CNT"));

        Assert.Equal("createObject", ExtendCustTable("CNT", extensionExists: false).Verb);
    }

    // ---- extension fallback --------------------------------------------------

    [Fact]
    public void A_table_in_a_microsoft_model_is_extended_not_modified_in_place()
    {
        var capture = new BridgeCapture(readXml: null); // extension does not exist yet
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "CustTable",
            Member = "FleetRating",
            Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        // A new extension object is *created*, never an update of CustTable itself.
        Assert.Equal("createObject", capture.WriteVerb);
        Assert.Equal("tableextension", (string?)capture.WriteArgs!["kind"]);
        Assert.Equal("CustTable.Extension", (string?)capture.WriteArgs!["name"]);
        Assert.Equal("FleetCustom", (string?)capture.WriteArgs!["model"]);

        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal("AxTableExtension", written.Root!.Name.LocalName);
        Assert.Equal("CustTable.Extension", written.Root.Element("Name")!.Value);
        Assert.Contains(written.Descendants("AxTableField"), e => e.Element("Name")?.Value == "FleetRating");

        // …and the caller is told, rather than silently redirected.
        Assert.Contains(result.Warnings!, w => w.Contains("extension") && w.Contains("CustTable.Extension"));
    }

    [Fact]
    public void An_enum_in_a_microsoft_model_is_extended_without_a_hard_coded_ordinal()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEnumValue,
            Kind = "enum",
            ObjectName = "CustAccountStatus",
            Member = "Impounded",
            Label = "@Fleet:Impounded",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("enumextension", (string?)capture.WriteArgs!["kind"]);

        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        var value = written.Descendants("AxEnumValue").Single();
        Assert.Equal("Impounded", value.Element("Name")!.Value);
        // An extensible enum is position-based; a written <Value> breaks when another
        // model inserts a member ahead of this one.
        Assert.Null(value.Element("Value"));
    }

    /// <summary>
    /// A member of an enum that stores values needs one: without a &lt;Value&gt; it reads as 0, the
    /// first member's, and xppc refuses the enum with "Duplicate value '0' detected". An enum with
    /// <c>UseEnumValue=No</c> is numbered by the platform and compiles without.
    /// </summary>
    [Theory]
    [InlineData("", "<AxEnumValue><Name>None</Name></AxEnumValue><AxEnumValue><Name>Open</Name><Value>4</Value></AxEnumValue>", "5")]
    [InlineData("<UseEnumValue>Yes</UseEnumValue>", "<AxEnumValue><Name>None</Name></AxEnumValue>", "1")]
    [InlineData("", "<AxEnumValue><Name>Open</Name><Value>254</Value></AxEnumValue>", "256")] // xppc reserves 255
    [InlineData("", "", null)] // the first member is 0, which is left out
    [InlineData("<UseEnumValue>No</UseEnumValue>", "<AxEnumValue><Name>None</Name></AxEnumValue><AxEnumValue><Name>Open</Name><Value>1</Value></AxEnumValue>", null)]
    public void A_new_member_is_numbered_when_the_enum_stores_values(string useEnumValue, string members, string? expected)
    {
        var capture = new BridgeCapture(
            $"<AxEnum><Name>ConStatus</Name>{useEnumValue}<EnumValues>{members}</EnumValues></AxEnum>");
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEnumValue,
            Kind = "enum",
            ObjectName = "ConStatus",
            Model = "FleetCustom",
            Member = "Closed",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("enum", (string?)capture.WriteArgs!["kind"]);
        var added = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants("AxEnumValue")
            .Single(v => v.Element("Name")!.Value == "Closed");
        Assert.Equal(expected, added.Element("Value")?.Value);
    }

    [Fact]
    public void An_edt_extension_is_scaffolded_with_the_root_element_the_metamodel_declares()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "edt",
            ObjectName = "CustAccount",
            Member = "StringSize",
            Value = "30",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("edtextension", (string?)capture.WriteArgs!["kind"]);

        // The table this replaced had no "edt" row, so the root fell through to
        // $"Ax{kind}Extension" and emitted a mis-cased <AxedtExtension>.
        var written = XDocument.Parse((string)capture.WriteArgs!["xml"]!);
        Assert.Equal("AxEdtExtension", written.Root!.Name.LocalName);
    }

    // ------------------------------------------- changes the metadata model would drop

    private const string NoSuchProperty = "StringSize — no such property on AxEdtExtension";

    private ToolResult<object> SetStringSize(BridgeCapture capture, bool dryRun = false)
    {
        using var harness = FakeBridge.Create(capture.Respond);
        return ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "edt",
            ObjectName = "CustAccount",
            Member = "StringSize",
            Value = "30",
            DryRun = dryRun,
        }, _repo, harness.Client, _journalDb);
    }

    private static string[] DropsStringSize(string xml, string drop)
        // The edit writes StringSize as a property modification of the extension, so the fake
        // drops it wherever it appears.
        => xml.Contains("StringSize", StringComparison.Ordinal) ? [drop] : [];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_change_the_provider_would_drop_is_refused_before_it_is_written(bool dryRun)
    {
        var capture = new BridgeCapture(readXml: null) { Dropped = x => DropsStringSize(x, NoSuchProperty) };

        var result = SetStringSize(capture, dryRun);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ChangeNotApplied, result.Error!.Code);
        Assert.Contains(NoSuchProperty, result.Error.Message);
        Assert.Equal(0, capture.WriteCount);
    }

    [Fact]
    public void What_the_object_already_dropped_before_the_edit_does_not_block_it()
    {
        var capture = new BridgeCapture("<AxEdtExtension><Name>CustAccount.Extension</Name></AxEdtExtension>")
        {
            Dropped = _ => ["Legacy — no such property on AxEdtExtension"],
        };

        var result = SetStringSize(capture);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, capture.WriteCount);
    }

    [Fact]
    public void A_value_the_provider_normalises_is_written_and_reported()
    {
        const string mismatch = "StringSize = 30 (object has 10)";
        var capture = new BridgeCapture(readXml: null) { Dropped = x => DropsStringSize(x, mismatch) };

        var result = SetStringSize(capture);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, capture.WriteCount);
        Assert.Contains(result.Warnings!, w => w.Contains(mismatch, StringComparison.Ordinal));
    }

    [Fact]
    public void An_invalid_kind_from_the_bridge_points_at_the_bridge_build_not_the_platform()
    {
        using var harness = FakeBridge.Create(request =>
        {
            // An older bridge: its kind table predates the extension entries, so it
            // rejects the redirect target on whichever leg reaches it first.
            var result = new JsonObject
            {
                ["ok"] = false,
                ["error"] = "INVALID_KIND",
                ["message"] = "kind must be one of: class, table, edt, enum, form",
            };
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]?.DeepClone(),
                ["result"] = result,
            };
        });

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "CustTable",
            Member = "FleetRating",
            Type = "Name",
            ExtensionSuffix = "Fleet",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal("INVALID_KIND", result.Error!.Code);
        // #171 blamed the platform for a collection it does in fact expose. The
        // registry both halves read says this kind is writable, so the two
        // binaries disagreeing is the only thing left.
        Assert.Contains("older build", result.Error.Hint);
        Assert.Contains("TableExtensions", result.Error.Hint);
        Assert.DoesNotContain("platform build", result.Error.Hint);
    }

    [Fact]
    public void An_explicit_extension_suffix_forces_the_extension_path_for_a_custom_object()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table",
            ObjectName = "FmVehicle",
            Member = "Telemetry",
            Type = "Name",
            ExtensionSuffix = "Telematics",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("FmVehicle.Telematics", (string?)capture.WriteArgs!["name"]);
    }

    [Fact]
    public void Require_extension_fails_for_a_kind_that_cannot_be_extended()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "class",
            ObjectName = "SomeClass",
            Member = "Label",
            Value = "x",
            Model = "ApplicationSuite",
            RequireExtension = true,
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    // ---- journaling ----------------------------------------------------------

    [Fact]
    public void An_update_is_journaled_with_the_exact_pre_image_so_undo_can_restore_it()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table", ObjectName = "FmVehicle", Member = "LicensePlate", Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);

        var stored = Assert.Single(ModificationJournal.ForIndex(_journalDb).List(10));
        Assert.Equal(JournalOperation.Update, stored.Operation);
        Assert.Equal(JournalWritePath.Bridge, stored.WritePath);
        Assert.Equal("table", stored.Kind);
        Assert.Equal("FmVehicle", stored.ObjectName);
        Assert.Equal("FleetCustom", stored.Model);
        // Undo replays this straight back through updateObject — it has to be the
        // byte-exact document the bridge handed us, not a re-serialization of it.
        Assert.Equal(CustomTableXml, stored.PreImage);
        Assert.False(stored.IsTombstone);
    }

    [Fact]
    public void A_newly_created_extension_is_journaled_as_a_tombstone()
    {
        var capture = new BridgeCapture(readXml: null);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = "table", ObjectName = "CustTable", Member = "FleetRating", Type = "Name",
        }, _repo, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);

        var stored = Assert.Single(ModificationJournal.ForIndex(_journalDb).List(10));
        // Undoing a create means deleting the object; there is no prior state to keep,
        // and a non-tombstone entry would make undo try to restore null XML.
        Assert.Equal(JournalOperation.Create, stored.Operation);
        Assert.True(stored.IsTombstone);
        Assert.Null(stored.PreImage);
        Assert.Equal("CustTable.Extension", stored.ObjectName);
    }

    [Fact]
    public void Modify_method_is_journaled_too()
    {
        // This was the one write path in the CLI that captured a pre-image and then
        // discarded it, leaving `d365fo undo` unable to revert a method edit.
        const string classXml =
            "<AxClass><Name>FmVehicleService</Name><SourceCode><Methods>" +
            "<Method><Name>run</Name><Source><![CDATA[\n    void run()\n    {\n    }\n]]></Source></Method>" +
            "</Methods></SourceCode></AxClass>";

        var capture = new BridgeCapture(classXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "FmVehicleService", "run", "// replaced", "FleetCustom"),
            null, harness.Client, _journalDb);

        Assert.True(result.Ok, result.Error?.Message);

        var stored = Assert.Single(ModificationJournal.ForIndex(_journalDb).List(10));
        Assert.Equal(JournalOperation.Update, stored.Operation);
        Assert.Equal("FmVehicleService", stored.ObjectName);
        Assert.Equal(classXml, stored.PreImage);
    }

    // ---- validation ----------------------------------------------------------

    [Theory]
    [InlineData(ObjectModifyEngine.Operation.AddField, "form", "--edt")]
    [InlineData(ObjectModifyEngine.Operation.AddEnumValue, "table", "applies to enums")]
    [InlineData(ObjectModifyEngine.Operation.AddControl, "table", "applies to forms")]
    public void An_operation_is_rejected_for_the_wrong_kind(ObjectModifyEngine.Operation op, string kind, string _)
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = op, Kind = kind, ObjectName = "X", Member = "Y",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void An_unknown_object_with_no_model_override_is_reported_before_the_bridge_is_touched()
    {
        var capture = new BridgeCapture(CustomTableXml);
        using var harness = FakeBridge.Create(capture.Respond);

        var result = ObjectModifyEngine.ModifyCore(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = "table", ObjectName = "NoSuchTable", Member = "Label", Value = "x",
        }, _repo, harness.Client, _journalDb);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.TableNotFound, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    // ---- fake bridge ---------------------------------------------------------

    /// <summary>
    /// Answers <c>readObjectXml</c> with a fixed document (or NOT_FOUND when
    /// <c>readXml</c> is null) and records the create/update call.
    /// </summary>
    private sealed class BridgeCapture
    {
        private readonly string? _readXml;

        public BridgeCapture(string? readXml) => _readXml = readXml;

        public string? BaseFormXml { get; init; }

        /// <summary>What <c>validateArtifact</c> reports as dropped for a document; none when null.</summary>
        public Func<string, string[]>? Dropped { get; init; }

        public string? WriteVerb { get; private set; }

        public JsonObject? WriteArgs { get; private set; }

        /// <summary>How many writes reached the bridge. A batch must produce exactly one.</summary>
        public int WriteCount { get; private set; }

        public JsonObject Respond(JsonObject request)
        {
            var method = (string?)request["method"];
            JsonObject result;
            switch (method)
            {
                case "readObjectXml":
                    var xml = BaseFormXml is not null && (string?)request["params"]?["kind"] == "form"
                        ? BaseFormXml : _readXml;
                    // As the provider does: a base object is no answer to a read of its extension.
                    if (((string?)request["params"]?["kind"])?.EndsWith("extension", StringComparison.Ordinal) == true
                        && xml is not null && !XDocument.Parse(xml).Root!.Name.LocalName.EndsWith("Extension", StringComparison.Ordinal))
                        xml = null;
                    result = xml is null
                        ? new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND", ["message"] = "not found" }
                        : new JsonObject { ["ok"] = true, ["xml"] = xml };
                    break;
                case "createObject":
                case "updateObject":
                    WriteVerb = method;
                    WriteArgs = (JsonObject?)request["params"]?.DeepClone();
                    WriteCount++;
                    result = new JsonObject { ["ok"] = true };
                    break;
                case "validateArtifact" when Dropped is not null:
                    var dropped = Dropped((string)request["params"]!["xml"]!);
                    result = new JsonObject
                    {
                        ["ok"] = true,
                        ["deserialized"] = true,
                        ["valid"] = dropped.Length == 0,
                        ["dropped"] = new JsonArray(dropped.Select(d => (JsonNode?)d).ToArray()),
                    };
                    break;
                default:
                    result = new JsonObject { ["ok"] = true };
                    break;
            }
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]?.DeepClone(),
                ["result"] = result,
            };
        }
    }

    internal sealed class FakeBridge : IDisposable
    {
        public BridgeClient Client { get; }

        private FakeBridge(BridgeClient client) => Client = client;

        public static FakeBridge Create(Func<JsonObject, JsonObject> respondWith)
        {
            var reader = new DeferredResponseReader(respondWith);
            return new FakeBridge(new BridgeClient(writer: new TeeWriter(reader), reader: reader));
        }

        public void Dispose() => Client.Dispose();
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly DeferredResponseReader _signal;
        private readonly StringBuilder _buffer = new();

        public TeeWriter(DeferredResponseReader signal) => _signal = signal;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                var line = _buffer.ToString();
                _buffer.Clear();
                _signal.OnRequest(line);
            }
            else
            {
                _buffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            foreach (var ch in value) Write(ch);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }
    }

    private sealed class DeferredResponseReader : TextReader
    {
        private readonly Func<JsonObject, JsonObject> _respondWith;
        private readonly Queue<string> _queued = new();

        public DeferredResponseReader(Func<JsonObject, JsonObject> respondWith) => _respondWith = respondWith;

        public void OnRequest(string requestLine)
        {
            var parsed = JsonNode.Parse(requestLine) as JsonObject
                ?? throw new InvalidOperationException("bad request JSON");
            _queued.Enqueue(_respondWith(parsed).ToJsonString());
        }

        public override string? ReadLine() => _queued.Count == 0 ? null : _queued.Dequeue();
    }

    // ---- datasource-property and rename-control (gaps 14, 18) ----

    private const string RenameFormXml =
        "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleList</Name>" +
        "<SourceCode><Methods><Method><Name>init</Name><Source><![CDATA[\n    public void init()\n    {\n        super();\n" +
        "        str c = formControlStr(FmVehicleList, OldGrid);\n        OldGrid.visible(true);\n    }\n]]></Source></Method></Methods>" +
        "<DataControls><Control><Name>OldGrid</Name><Methods /></Control></DataControls></SourceCode>" +
        "<DataSources><AxFormDataSource><Name>FmVehicle</Name><Table>FmVehicle</Table><Fields /></AxFormDataSource></DataSources>" +
        "<Design><DefaultAction>OldGrid</DefaultAction><Controls>" +
        "<AxFormControl><Name>QuickFilter</Name><FormControlExtension><Name>QuickFilterControl</Name><ExtensionProperties>" +
        "<AxFormControlExtensionProperty><Name>targetControlName</Name><Type>String</Type><Value>OldGrid</Value></AxFormControlExtensionProperty>" +
        "</ExtensionProperties></FormControlExtension></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormGridControl\"><Name>OldGrid</Name><Type>Grid</Type><Controls>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>Grid_A</Name><Type>String</Type></AxFormControl>" +
        "</Controls></AxFormControl></Controls></Design></AxForm>";

    [Fact]
    public void Datasource_property_sets_a_property_of_a_form_data_source()
    {
        var (result, capture) = Positioned(RenameFormXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetDataSourceProperty, Kind = "form", ObjectName = "FmVehicleList",
            Member = "fmvehicle", Property = "allowCreate", Value = "false", Model = "FleetCustom",
        });

        Assert.True(result.Ok, result.Error?.Message);
        var ds = XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants().Single(e => e.Name.LocalName == "AxFormDataSource");
        Assert.Equal("No", ds.Elements().Single(e => e.Name.LocalName == "AllowCreate").Value);
    }

    [Theory]
    [InlineData("FmVehicle", "Fields", "x")]
    [InlineData("FmVehicle", "Nonsense", "x")]
    [InlineData("FmVehicle", "AllowCreate", "Sometimes")]
    [InlineData("FmDriver", "AllowCreate", "No")]
    public void Datasource_property_refuses_a_collection_an_unknown_property_a_bad_value_and_a_missing_source(
        string dataSource, string property, string value)
    {
        var (result, capture) = Positioned(RenameFormXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetDataSourceProperty, Kind = "form", ObjectName = "FmVehicleList",
            Member = dataSource, Property = property, Value = value, Model = "FleetCustom",
        });

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Rename_control_follows_the_control_into_the_forms_references()
    {
        var (result, capture) = Positioned(RenameFormXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RenameControl, Kind = "form", ObjectName = "FmVehicleList",
            Member = "oldgrid", NewName = "VehicleGrid", Model = "FleetCustom",
        });

        Assert.True(result.Ok, result.Error?.Message);
        var xml = (string)capture.WriteArgs!["xml"]!;
        var doc = XDocument.Parse(xml);
        Assert.Single(doc.Descendants(), e => e.Name.LocalName == "AxFormControl" && e.Elements().Any(c => c.Name.LocalName == "Name" && c.Value == "VehicleGrid"));
        Assert.Contains("<DefaultAction>VehicleGrid</DefaultAction>", xml);
        Assert.Contains("<Value>VehicleGrid</Value>", xml);
        Assert.Contains("<Control><Name>VehicleGrid</Name>", xml);
        Assert.Contains("formControlStr(FmVehicleList, VehicleGrid)", xml);
        Assert.Contains("OldGrid.visible(true);", xml);
        Assert.Contains(result.Warnings!, w => w.Contains("init", StringComparison.Ordinal) && w.Contains("OldGrid", StringComparison.Ordinal));
    }

    /// <summary>
    /// A form part named like the form it hosts (QMSCAPACaseDetail), a button named like the NoYes value
    /// <c>DefaultButton</c> takes (SysUserManagementDialog) and a tab page's label action.
    /// </summary>
    [Fact]
    public void Rename_control_leaves_the_hosted_form_and_enum_values_and_follows_a_label_action()
    {
        const string form =
            "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleList</Name><Design><Controls>" +
            "<AxFormControl i:type=\"AxFormTabPageControl\"><Name>Page</Name><Type>TabPage</Type><LabelAction>Edit</LabelAction></AxFormControl>" +
            "<AxFormControl i:type=\"AxFormContainerControl\"><Name>FmPart</Name><Type>Container</Type><FormControlExtension><Name>FormPartControl</Name><ExtensionProperties>" +
            "<AxFormControlExtensionProperty><Name>targetName</Name><Type>String</Type><Value>FmPart</Value></AxFormControlExtensionProperty>" +
            "</ExtensionProperties></FormControlExtension></AxFormControl>" +
            "<AxFormControl i:type=\"AxFormButtonControl\"><Name>Yes</Name><Type>Button</Type><DefaultButton>Yes</DefaultButton></AxFormControl>" +
            "<AxFormControl i:type=\"AxFormButtonControl\"><Name>Edit</Name><Type>Button</Type></AxFormControl>" +
            "</Controls></Design></AxForm>";
        string Rename(string member, string newName)
        {
            var (result, capture) = Positioned(form, new ObjectModifyEngine.ModifyRequest
            {
                Operation = ObjectModifyEngine.Operation.RenameControl, Kind = "form", ObjectName = "FmVehicleList",
                Member = member, NewName = newName, Model = "FleetCustom",
            });
            Assert.True(result.Ok, result.Error?.Message);
            return (string)capture.WriteArgs!["xml"]!;
        }

        Assert.Contains("<Value>FmPart</Value>", Rename("FmPart", "VehiclePart"));
        Assert.Contains("<DefaultButton>Yes</DefaultButton>", Rename("Yes", "YesButton"));
        Assert.Contains("<LabelAction>EditButton</LabelAction>", Rename("Edit", "EditButton"));
    }

    [Theory]
    [InlineData("OldGrid", "Grid_A")]
    [InlineData("OldGrid", "1Grid")]
    [InlineData("NoSuchControl", "Other")]
    public void Rename_control_refuses_a_name_in_use_a_bad_name_and_a_missing_control(string member, string newName)
    {
        var (result, capture) = Positioned(RenameFormXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RenameControl, Kind = "form", ObjectName = "FmVehicleList",
            Member = member, NewName = newName, Model = "FleetCustom",
        });

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    // ---- clearing member properties, delete-action and entity relation properties (gaps 55, 57, 58) ----

    private const string MemberTableXml =
        "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>" +
        "<DeleteActions><AxTableDeleteAction><Name>FmTrip</Name><DeleteAction>Cascade</DeleteAction>" +
        "<Relation></Relation><Table>FmTrip</Table></AxTableDeleteAction></DeleteActions>" +
        "<FieldGroups><AxTableFieldGroup><Name>Overview</Name><Fields>" +
        "<AxTableFieldGroupField><DataField>VIN</DataField></AxTableFieldGroupField></Fields></AxTableFieldGroup>" +
        "<AxTableFieldGroup><Name>General</Name><Label>@Fleet:Old</Label><Fields /></AxTableFieldGroup></FieldGroups>" +
        "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>VIN</Name><ExtendedDataType>VIN</ExtendedDataType>" +
        "<Label>@Fleet:VIN</Label></AxTableField></Fields>" +
        "<Relations><AxTableRelation i:type=\"AxTableRelationForeignKey\"><Name>FmVin</Name><OnDelete>Cascade</OnDelete>" +
        "<RelatedTable>FmVin</RelatedTable><Constraints /></AxTableRelation></Relations></AxTable>";

    private (ToolResult<object> Result, BridgeCapture Capture) ModifyMember(
        ObjectModifyEngine.Operation operation, string member, string? property = null, string? value = null,
        bool clear = false, string[]? fields = null, string? label = null) =>
        Positioned(MemberTableXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = operation, Kind = "table", ObjectName = "FmVehicle", Member = member,
            Property = property, Value = value, Clear = clear, Fields = fields, Label = label, Model = "FleetCustom",
        });

    private static XElement Written(BridgeCapture capture, string element, string name) =>
        XDocument.Parse((string)capture.WriteArgs!["xml"]!).Descendants(element)
            .Single(e => e.Element("Name")?.Value == name);

    [Fact]
    public void Field_property_clear_removes_the_property()
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetFieldProperty, "VIN", "label", clear: true);

        Assert.True(result.Ok, result.Error?.Message);
        var field = Written(capture, "AxTableField", "VIN");
        Assert.Null(field.Element("Label"));
        Assert.Equal("VIN", field.Element("ExtendedDataType")!.Value);
    }

    [Fact]
    public void Clear_of_a_property_that_is_not_set_changes_nothing_and_says_so()
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetFieldProperty, "VIN", "HelpText", clear: true);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(capture.WriteVerb);   // no write, so no journal entry for the next undo to spend itself on
        Assert.Contains("\"cleared\":false", System.Text.Json.JsonSerializer.Serialize(result.Data), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ObjectModifyEngine.Operation.SetFieldProperty, "VIN", "Label")]
    [InlineData(ObjectModifyEngine.Operation.SetRelationProperty, "FmVin", "OnDelete")]
    [InlineData(ObjectModifyEngine.Operation.SetDeleteActionProperty, "FmTrip", "Relation")]
    public void Value_and_clear_together_are_refused(ObjectModifyEngine.Operation operation, string member, string property)
    {
        var (result, capture) = ModifyMember(operation, member, property, value: "X", clear: true);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Relation_property_clear_and_a_foreign_key_member_use_the_relations_own_contract()
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetRelationProperty, "FmVin", "onDelete", clear: true);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(Written(capture, "AxTableRelation", "FmVin").Element("OnDelete"));

        (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetRelationProperty, "FmVin", "EDTRelation", "true");
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Yes", Written(capture, "AxTableRelation", "FmVin").Element("EDTRelation")!.Value);
    }

    [Fact]
    public void Delete_action_property_sets_the_relation_it_follows()
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetDeleteActionProperty, "fmtrip", "relation", "FmVehicle");

        Assert.True(result.Ok, result.Error?.Message);
        var action = Written(capture, "AxTableDeleteAction", "FmTrip");
        Assert.Equal("FmVehicle", action.Element("Relation")!.Value);
        Assert.Single(action.Elements("Relation"));
    }

    [Theory]
    [InlineData("Name", null)]
    [InlineData("Nonsense", null)]
    [InlineData("DeleteAction", "Sometimes")]
    public void Delete_action_property_refuses_a_name_an_unknown_property_and_a_bad_value(string property, string? value)
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.SetDeleteActionProperty, "FmTrip", property, value ?? "X");

        Assert.False(result.Ok);
        Assert.Null(capture.WriteVerb);
    }

    [Fact]
    public void Delete_action_property_names_a_missing_delete_action()
    {
        var (result, _) = ModifyMember(ObjectModifyEngine.Operation.SetDeleteActionProperty, "FmDriver", "Relation", "X");

        Assert.False(result.Ok);
        Assert.Contains("delete action", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_field_group_with_only_a_label_labels_a_group_the_table_has()
    {
        var (result, capture) = ModifyMember(ObjectModifyEngine.Operation.AddFieldGroup, "Overview", label: "@Fleet:Overview");
        Assert.True(result.Ok, result.Error?.Message);
        var group = Written(capture, "AxTableFieldGroup", "Overview");
        Assert.Equal("@Fleet:Overview", group.Element("Label")!.Value);
        Assert.Equal("Label", group.Elements().ElementAt(1).Name.LocalName);
        Assert.Single(group.Element("Fields")!.Elements());

        (result, capture) = ModifyMember(ObjectModifyEngine.Operation.AddFieldGroup, "General", label: "@Fleet:General");
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("@Fleet:General", Written(capture, "AxTableFieldGroup", "General").Element("Label")!.Value);
    }

    [Fact]
    public void Add_field_group_with_only_a_label_refuses_a_missing_group_and_an_unchanged_label()
    {
        var (missing, capture) = ModifyMember(ObjectModifyEngine.Operation.AddFieldGroup, "Details", label: "@Fleet:Details");
        Assert.False(missing.Ok);
        Assert.Null(capture.WriteVerb);

        var (same, _) = ModifyMember(ObjectModifyEngine.Operation.AddFieldGroup, "General", label: "@Fleet:Old");
        Assert.False(same.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, same.Error!.Code);
    }

    // AxTableFieldGroupExtension has Name, Tags and Fields: a Label written there is dropped, and
    // the provider check then refuses the fields that came with it.
    [Fact]
    public void A_label_is_not_written_on_a_base_group_the_extension_already_extends()
    {
        const string ext = "<AxTableExtension><Name>FmVehicle.Extension</Name><FieldGroupExtensions><AxTableFieldGroupExtension>"
            + "<Name>Overview</Name><Fields /></AxTableFieldGroupExtension></FieldGroupExtensions></AxTableExtension>";
        (XDocument Doc, string Error, IReadOnlyList<string> Warnings) Apply(string[]? fields)
        {
            var doc = XDocument.Parse(ext);
            var warnings = new List<string>();
            var request = new ObjectModifyEngine.ModifyRequest
            {
                Operation = ObjectModifyEngine.Operation.AddFieldGroup, Kind = "table", ObjectName = "FmVehicle",
                Member = "Overview", Fields = fields, Label = "@Fleet:Overview",
            };
            using var harness = FakeBridge.Create(new BridgeCapture(ext).Respond);
            var (_, failure) = ObjectModifyEngine.AddFieldGroup(doc, request,
                new ObjectModifyEngine.WriteTarget("tableextension", "FmVehicle.Extension", "FleetCustom", true, true), warnings, harness.Client);
            return (doc, failure?.Error?.Message ?? "", warnings);
        }

        var labelOnly = Apply(null);
        Assert.Contains("cannot change the label", labelOnly.Error, StringComparison.Ordinal);

        var withField = Apply(["Plate"]);
        Assert.Equal("", withField.Error);
        Assert.Empty(withField.Doc.Descendants("Label"));
        Assert.Contains(withField.Warnings, w => w.Contains("The label was not written", StringComparison.Ordinal));
    }

    private const string EntityRelationXml =
        "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleEntity</Name>" +
        "<Fields /><Relations><AxDataEntityViewRelation i:type=\"AxDataEntityViewRelationForeignKey\">" +
        "<Name>Driver</Name><RelatedDataEntity>FmDriverEntity</RelatedDataEntity><Constraints /></AxDataEntityViewRelation>" +
        "</Relations></AxDataEntityView>";

    [Fact]
    public void Relation_property_sets_a_role_on_a_data_entity_relation()
    {
        SeedEntity();
        var (result, capture) = Positioned(EntityRelationXml, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetRelationProperty, Kind = "entity", ObjectName = "FmVehicleEntity",
            Member = "driver", Property = "relatedDataEntityRole", Value = "Vehicles",
        });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("Vehicles", Written(capture, "AxDataEntityViewRelation", "Driver").Element("RelatedDataEntityRole")!.Value);
    }
}
