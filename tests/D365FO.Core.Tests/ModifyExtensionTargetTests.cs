using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.ObjectTypes;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// What <c>modify</c> does to an extension the index does not know: the index reads no data entity
/// or query extension, and treating "not in the index" as "does not exist" replaced the file.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ModifyExtensionTargetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-exttarget-{Guid.NewGuid():N}");
    private readonly string _journalDb;
    private readonly MetadataRepository _repo;
    private readonly Dictionary<string, string?> _previous = new();

    public ModifyExtensionTargetTests()
    {
        Directory.CreateDirectory(_root);
        Set("D365FO_CUSTOM_MODELS", "FleetCustom");
        Set("D365FO_PACKAGES_PATH", Path.Combine(_root, "packages"));
        Set("D365FO_CUSTOM_PACKAGES_PATH", null);
        _journalDb = Path.Combine(_root, "journal", "index.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(_journalDb)!);
        _repo = new MetadataRepository(Path.Combine(_root, "index.sqlite"));
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("IsvModel") with
        {
            IsCustom = false,
            Tables = new[] { new ExtractedTable("IsvSetup", null, "x", Array.Empty<ExtractedTableField>()) },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmVehicle", null, "x", Array.Empty<ExtractedTableField>()) },
            Edts = new[]
            {
                new ExtractedEdt("NoYesId", null, "Enum", null, null) { EnumType = "NoYes" },
                new ExtractedEdt("FmActiveId", "NoYesId", "Enum", null, null),
            },
        });
    }

    private void Set(string name, string? value)
    {
        _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        SqlitePool.ReleaseFor(Path.Combine(_root, "index.sqlite"));
        try { Directory.Delete(_root, true); } catch { }
    }

    private const string EntityExtension =
        "<AxDataEntityViewExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>IsvSetupEntity.FleetCustom</Name><Fields>" +
        "<AxDataEntityViewField i:type=\"AxDataEntityViewMappedField\"><Name>First</Name><DataField>First</DataField><DataSource>IsvSetup</DataSource></AxDataEntityViewField>" +
        "<AxDataEntityViewField i:type=\"AxDataEntityViewMappedField\"><Name>Second</Name><DataField>Second</DataField><DataSource>IsvSetup</DataSource></AxDataEntityViewField>" +
        "</Fields></AxDataEntityViewExtension>";

    private (ToolResult<object> Result, List<(string Verb, JsonObject Params)> Writes, int Calls) Modify(
        ObjectModifyEngine.ModifyRequest request, string? liveXml, string readError = "NOT_FOUND")
    {
        var writes = new List<(string, JsonObject)>();
        var calls = 0;
        using var bridge = ObjectModifyEngineTests.FakeBridge.Create(r =>
        {
            calls++;
            var verb = (string)r["method"]!;
            var answer = new JsonObject { ["ok"] = true };
            if (verb == "readObjectXml")
                answer = liveXml is null
                    ? new JsonObject { ["ok"] = false, ["error"] = readError, ["message"] = "no" }
                    : new JsonObject { ["ok"] = true, ["xml"] = liveXml };
            else if (verb is "createObject" or "updateObject")
                writes.Add((verb, (JsonObject)r["params"]!.DeepClone()));
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = r["id"]?.DeepClone(), ["result"] = answer };
        });
        return (ObjectModifyEngine.ModifyCore(request, _repo, bridge.Client, _journalDb), writes, calls);
    }

    private static ObjectModifyEngine.ModifyRequest EntityField => new()
    {
        Operation = ObjectModifyEngine.Operation.AddField,
        Kind = "entity",
        ObjectName = "IsvSetupEntity",
        Member = "NewFlag",
        DataSource = "IsvSetup",
        Model = "IsvModel",
        ExtensionSuffix = "FleetCustom",
        RequireExtension = true,
    };

    [Fact]
    public void An_entity_extension_the_index_does_not_know_keeps_its_fields()
    {
        var (result, writes, _) = Modify(EntityField, EntityExtension);

        Assert.True(result.Ok, result.Error?.Message);
        var (verb, args) = Assert.Single(writes);
        Assert.Equal("updateObject", verb);
        Assert.Equal(new[] { "First", "Second", "NewFlag" },
            XDocument.Parse((string)args["xml"]!).Root!.Element("Fields")!.Elements().Select(f => f.Element("Name")!.Value));
    }

    [Fact]
    public void An_extension_file_the_provider_does_not_return_is_never_written_over()
    {
        var folder = Path.Combine(_root, "packages", "FleetCustom", "FleetCustom", "AxDataEntityViewExtension");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "IsvSetupEntity.FleetCustom.xml"), EntityExtension);

        var (result, writes, _) = Modify(EntityField, liveXml: null);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ExtensionUnreadable, result.Error!.Code);
        Assert.Empty(writes);
    }

    [Fact]
    public void Another_models_extension_of_the_same_name_is_not_copied_into_the_custom_model()
    {
        var folder = Path.Combine(_root, "packages", "IsvModel", "IsvModel", "AxDataEntityViewExtension");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "IsvSetupEntity.FleetCustom.xml"), EntityExtension);

        var (result, writes, _) = Modify(EntityField, EntityExtension);

        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error?.Code);
        Assert.Empty(writes);
    }

    [Fact]
    public void An_extension_the_provider_fails_to_read_is_not_taken_for_a_new_one()
    {
        var (result, writes, _) = Modify(EntityField, liveXml: null, readError: "READ_FAILED");

        Assert.False(result.Ok);
        Assert.Equal("READ_FAILED", result.Error!.Code);
        Assert.Empty(writes);
    }

    [Fact]
    public void An_extension_that_exists_nowhere_is_still_created()
    {
        var (result, writes, _) = Modify(EntityField, liveXml: null);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("createObject", Assert.Single(writes).Verb);
    }

    [Theory]
    [InlineData("FleetCustom")]
    [InlineData(null)]
    public void A_delete_action_on_a_table_extension_is_refused_before_the_bridge_is_asked(string? suffix)
    {
        var (result, writes, calls) = Modify(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddDeleteAction,
            Kind = "table", ObjectName = "IsvSetup", Member = "FmVehicle", RelatedTable = "FmVehicle",
            DeleteAction = "Cascade", ExtensionSuffix = suffix,
        }, "<AxTableExtension><Name>IsvSetup.FleetCustom</Name></AxTableExtension>");

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("table extension", result.Error.Message);
        Assert.Contains("--event Deleted", result.Error.Hint);
        Assert.Empty(writes);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("table")]
    [InlineData("entity")]
    public void A_field_on_an_enum_edt_names_the_enum_too(string kind)
    {
        var entity = kind == "entity";
        var (result, writes, _) = Modify(new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            Kind = kind, ObjectName = "FmVehicle", Member = "IsActive", Type = "FmActiveId",
            Virtual = entity, Model = "FleetCustom",
        }, entity ? "<AxDataEntityView><Name>FmVehicle</Name></AxDataEntityView>" : "<AxTable><Name>FmVehicle</Name></AxTable>");

        Assert.True(result.Ok, result.Error?.Message);
        var field = XDocument.Parse((string)Assert.Single(writes).Params["xml"]!).Root!.Element("Fields")!.Elements().Single();
        Assert.Equal("FmActiveId", field.Element("ExtendedDataType")?.Value);
        Assert.Equal("NoYes", field.Element("EnumType")?.Value);
    }

    [Theory]
    [InlineData("data-entity-extension", "dataentityviewextension")]
    [InlineData("table-extension", "tableextension")]
    [InlineData("dataentityviewextension", "dataentityviewextension")]
    [InlineData("privilege", "securityprivilege")]
    [InlineData("duty-extension", "securitydutyextension")]
    [InlineData("role-extension", "securityroleextension")]
    public void Every_command_takes_the_same_kind_names(string spelling, string kind)
    {
        Assert.Equal(kind, ObjectTypeRegistry.Find(spelling)?.Kind);
        Assert.Equal(kind, ObjectModifyEngine.NormalizeKind(spelling));
    }

    [Theory]
    [InlineData("table", "ValidatedWrite", "Common _sender, DataEventArgs _e")]
    [InlineData("Table", "Deleted", "Common _sender, DataEventArgs _e")]
    [InlineData("Form", "Initialized", "xFormRun _sender, FormEventArgs _e")]
    [InlineData("FormDataSource", "Activated", "FormDataSource _sender, FormDataSourceEventArgs _e")]
    public void An_event_handler_takes_the_parameters_its_event_passes(string kind, string @event, string parameters)
    {
        var source = XppScaffolder.EventHandler("ConHandler", kind, "FmVehicle", @event, "onEvent").Descendants("Source").Single().Value;

        Assert.Contains($"void onEvent({parameters})", source);
        Assert.DoesNotContain("XppPrePostArgs", source);
    }

    [Fact]
    public void A_delegate_handler_repeats_the_delegates_parameters()
    {
        var path = Path.Combine(_root, "ConPoster.xml");
        File.WriteAllText(path, "<AxClass><Name>ConPoster</Name><SourceCode><Methods>" +
            "<Method><Name>posted</Name><Source>delegate void posted(FmVehicle _vehicle, boolean _ok)\n{\n}</Source></Method>" +
            "<Method><Name>run</Name><Source>public void run()\n{\n}</Source></Method>" +
            "</Methods></SourceCode></AxClass>");
        _repo.ApplyExtract(ExtractBatch.Empty("ConModel") with
        {
            Classes = new[] { new ExtractedClass("ConPoster", null, false, false, path, Array.Empty<ExtractedMethod>()) },
        });

        Assert.Equal("FmVehicle _vehicle, boolean _ok", XppScaffolder.DelegateParameters(_repo, "ConPoster", "posted"));
        Assert.Null(XppScaffolder.DelegateParameters(_repo, "ConPoster", "run"));
    }

    [Fact]
    public void A_table_without_a_pattern_gets_no_guessed_unique_key()
    {
        var fields = new[]
        {
            new TableFieldSpec("MessageId", "Name", null, true),
            new TableFieldSpec("LineNum", "LineNum", null, false),
        };

        var unkeyed = XppScaffolder.Table("ConLine", fields: fields);
        Assert.Null(unkeyed.Root!.Element("Indexes"));
        Assert.Contains("--primary-key", TableAugmentScaffolder.MissingKeyWarning(unkeyed, "ConLine", TableStorage.RegularTable));

        var keyed = XppScaffolder.Table("ConLine", fields: fields, primaryKeyFields: new[] { "MessageId", "LineNum" });
        Assert.Equal(new[] { "MessageId", "LineNum" }, keyed.Descendants("DataField")
            .Where(d => d.Parent!.Name == "AxTableIndexField").Select(d => d.Value));
        Assert.Null(TableAugmentScaffolder.MissingKeyWarning(keyed, "ConLine", TableStorage.RegularTable));

        // A pattern still implies its key.
        var group = XppScaffolder.Table("ConGroup", fields: fields, pattern: TablePattern.Group);
        Assert.Equal("Yes", group.Descendants("AxTableIndex").Single().Element("AlternateKey")?.Value);
    }

    [Fact]
    public void Methods_are_found_by_name_only_when_asked_for()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ConModel") with
        {
            Classes = new[]
            {
                new ExtractedClass("ConPacker", null, false, false, "x",
                    new[] { new ExtractedMethod("getContainerType", "str getContainerType()", "str", false) }),
            },
        });

        Assert.Empty(_repo.FindUsages("getContainerType"));
        Assert.Contains("ConPacker.getContainerType", _repo.MethodSearchHint("getContainerType"));
        Assert.Equal(("Method", "ConPacker.getContainerType", "ConModel"),
            Assert.Single(_repo.FindUsagesFiltered("containertype", ["method"])));
        Assert.Null(_repo.MethodSearchHint("noSuchMethod"));
    }
}
