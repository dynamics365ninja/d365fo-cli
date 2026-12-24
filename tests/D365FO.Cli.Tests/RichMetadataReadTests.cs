using System.Text.Json;
using D365FO.Cli.Commands.Get;
using D365FO.Cli.Commands.Read;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using D365FO.Mcp;
using Microsoft.Data.Sqlite;

namespace D365FO.Cli.Tests;

[Collection("EnvIndexDb")]
public sealed class RichMetadataReadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-readers-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _environment = new();
    private readonly MetadataRepository _repo;
    private readonly ToolHandlers _handlers;
    private readonly string _db;

    public RichMetadataReadTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "index.sqlite");
        Set("D365FO_CONFIG_DIR", _root);
        Set("D365FO_PROFILE", null);
        Set("D365FO_PACKAGES_PATH", _root);
        Set("D365FO_CUSTOM_PACKAGES_PATH", _root);
        Set("D365FO_EXTRA_PACKAGES_PATH", null);
        Set("D365FO_BRIDGE_ENABLED", "0");
        Set("D365FO_INDEX_DB", _db);
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
        _handlers = new ToolHandlers(_repo);
        ExecuteSql("""
            INSERT INTO Models(Name,IsCustom) VALUES('SampleModel',1);
            INSERT INTO Queries(Name,ModelId) VALUES('SampleQuery',1);
            INSERT INTO QueryDataSources(QueryId,Name,TableName) VALUES(1,'Records','SampleTable');
            INSERT INTO Views(Name,QueryName,ModelId) VALUES('SampleView','SampleQuery',1);
            INSERT INTO ViewFields(ViewId,Name,DataSource,DataField) VALUES(1,'Value','Records','Value');
            INSERT INTO DataEntities(Name,ModelId) VALUES('SampleEntity',1);
            INSERT INTO DataEntityFields(EntityId,Name,IsMandatory,IsReadOnly) VALUES(1,'Value',1,1);
            INSERT INTO SecurityPrivileges(Name,Label,ModelId) VALUES('SamplePrivilege','Sample privilege',1);
            INSERT INTO SecurityPrivilegeEntryPoints(Privilege,ObjectName,ObjectType,AccessLevel)
              VALUES('SamplePrivilege','SampleOpen','MenuItemDisplay','Read');
            INSERT INTO Forms(Name,ModelId) VALUES('SampleForm',1);
            INSERT INTO Tiles(Name,ModelId) VALUES('SampleTile',1);
            """);
    }

    private void Set(string key, string? value)
    {
        _environment.TryAdd(key, Environment.GetEnvironmentVariable(key));
        Environment.SetEnvironmentVariable(key, value);
    }

    private void ExecuteSql(string sql)
    {
        using var connection = new SqliteConnection(_repo.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Write(string folder, string name, string xml, string layout = "")
    {
        var directory = Path.Combine(_root, layout, folder);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name + ".xml"), xml);
    }

    private static JsonElement Json(object result)
    {
        using var document = JsonDocument.Parse(D365Json.Serialize(result));
        return document.RootElement.Clone();
    }

    private static JsonElement Cli(Func<int> command, int exit = 0)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        try { Assert.Equal(exit, command()); }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
        using var document = JsonDocument.Parse(output.ToString());
        return document.RootElement.Clone();
    }

    private JsonElement Mcp(string kind, string name, bool design = false, bool merged = false)
    {
        var tool = ToolCatalog.All.Single(t => t.Name == "get_object_info");
        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { objectType = kind, name, design, merged }));
        return Json(tool.Invoke(_handlers, args.RootElement));
    }

    [Theory]
    [InlineData("query", "SampleQuery")]
    [InlineData("view", "SampleView")]
    [InlineData("entity", "SampleEntity")]
    [InlineData("privilege", "SamplePrivilege")]
    public void Index_only_reads_preserve_payloads_and_report_missing_rich_source(string kind, string name)
    {
        var legacy = Json(ObjectLookup.Fetch(_repo, kind, name).Data!);
        var result = Json(ObjectLookup.FetchResult(_repo, kind, name));
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(legacy.GetRawText(), result.GetProperty("data").GetRawText());
        Assert.Contains("METADATA_SOURCE_UNAVAILABLE", result.GetProperty("warnings")[0].GetString());
        Assert.Equal(result.GetRawText(), Mcp(kind, name).GetRawText());
        var batch = Json(_handlers.BatchGetInfo([$"{kind}:{name}"])).GetProperty("data").GetProperty("items")[0];
        Assert.Equal(result.GetProperty("warnings").GetRawText(), batch.GetProperty("warnings").GetRawText());
    }

    [Theory]
    [InlineData("query", "SampleQuery", "AxQuery", "<AxQuery>")]
    [InlineData("entity", "SampleEntity", "AxDataEntityView", "<AxDataEntityView>")]
    [InlineData("privilege", "SamplePrivilege", "AxSecurityPrivilege", "<AxSecurityPrivilege>")]
    public void Malformed_source_is_an_error_not_an_index_only_success(string kind, string name, string folder, string xml)
    {
        Write(folder, name, xml);
        var result = ObjectLookup.FetchResult(_repo, kind, name);
        Assert.False(result.Ok);
        Assert.Equal("PARSE_ERROR", result.Error!.Code);
        Assert.False(Mcp(kind, name).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void An_enabled_failed_bridge_does_not_fall_back_to_local_or_indexed_metadata()
    {
        WriteRichSources();
        var bridge = Path.Combine(_root, "InvalidBridge.exe");
        File.WriteAllText(bridge, "Not an executable");
        Set("D365FO_BRIDGE_PATH", bridge);
        Set("D365FO_BRIDGE_ENABLED", "1");
        var result = ObjectLookup.FetchResult(_repo, "query", "SampleQuery");
        Assert.False(result.Ok);
        Assert.Equal("METADATA_READ_FAILED", result.Error!.Code);
    }

    [Theory]
    [InlineData("query", "SampleQuery", "sources")]
    [InlineData("view", "SampleView", "sources")]
    [InlineData("entity", "SampleEntity", "keys")]
    [InlineData("privilege", "SamplePrivilege", "dataEntityPermissions")]
    [InlineData("form", "SampleForm", "controls")]
    [InlineData("tile", "SampleTile", "details")]
    [InlineData("menu", "SampleMenu", "menu")]
    public void Dedicated_generic_batch_and_mcp_reads_agree(string kind, string name, string property)
    {
        WriteRichSources();
        var design = kind == "form";
        var merged = kind == "menu";
        var expected = ObjectLookup.FetchResult(_repo, kind, name, design, merged);
        Assert.True(expected.Ok, expected.Error?.Message);
        var data = Json(expected).GetProperty("data");
        Assert.True(data.TryGetProperty(property, out _));
        var generic = Cli(() => new GetObjectCommand().Execute(null!, new()
            { Kind = kind, Name = name, Design = design, Merged = merged, Output = "json" }));
        var dedicated = Cli(() => kind switch
        {
            "query" => new GetQueryCommand().Execute(null!, new() { Name = name, Output = "json" }),
            "view" => new GetViewCommand().Execute(null!, new() { Name = name, Output = "json" }),
            "entity" => new GetEntityCommand().Execute(null!, new() { Name = name, Output = "json" }),
            "privilege" => new GetPrivilegeCommand().Execute(null!, new() { Name = name, Output = "json" }),
            "form" => new GetFormCommand().Execute(null!, new() { Name = name, Design = true, Output = "json" }),
            "tile" => new GetTileCommand().Execute(null!, new() { Name = name, Output = "json" }),
            "menu" => new GetMenuCommand().Execute(null!, new() { Name = name, Merged = true, Output = "json" }),
            _ => throw new InvalidOperationException(kind),
        });
        var batch = Cli(() => new GetBatchCommand().Execute(null!, new()
            { Specs = [$"{kind}:{name}"], Design = design, Merged = merged, Output = "json" }));
        var mcpBatch = Json(_handlers.BatchGetInfo([$"{kind}:{name}"], design, merged));
        Assert.Equal(data.GetRawText(), generic.GetProperty("data").GetRawText());
        Assert.Equal(data.GetRawText(), dedicated.GetProperty("data").GetRawText());
        Assert.Equal(data.GetRawText(), Mcp(kind, name, design, merged).GetProperty("data").GetRawText());
        Assert.Equal(data.GetRawText(), batch.GetProperty("data").GetProperty("items")[0].GetProperty("data").GetRawText());
        Assert.Equal(data.GetRawText(), mcpBatch.GetProperty("data").GetProperty("items")[0].GetProperty("data").GetRawText());
        if (kind == "form")
        {
            var control = data.GetProperty("controls")[0];
            var children = control.GetProperty("children");
            Assert.Equal("SampleTile", children[0].GetProperty("tile").GetString());
            Assert.Equal("SamplePart", children[1].GetProperty("part").GetString());
            Assert.Equal("Owner", children[2].GetProperty("referenceField").GetString());
            Assert.Equal("SampleOpen", children[0].GetProperty("menuItemName").GetString());
            var extension = Assert.Single(children[1].GetProperty("properties").EnumerateArray(),
                p => p.GetProperty("name").GetString() == "FormControlExtension");
            var properties = Assert.Single(extension.GetProperty("children").EnumerateArray(),
                p => p.GetProperty("name").GetString() == "ExtensionProperties");
            var binding = properties.GetProperty("children")[0];
            Assert.Equal("SamplePart", Assert.Single(binding.GetProperty("children").EnumerateArray(),
                p => p.GetProperty("name").GetString() == "Value").GetProperty("value").GetString());
        }
        if (kind == "privilege")
        {
            Assert.Equal("SamplePrivilege", data.GetProperty("name").GetString());
            Assert.Single(data.GetProperty("entryPoints").EnumerateArray());
            Assert.False(data.TryGetProperty("privilege", out _));
        }
    }

    private const string ViewXml = """
        <AxView><Name>SampleView</Name><Query>SampleQuery</Query>
          <SourceCode><Declaration>public class SampleView extends common { }</Declaration>
            <Methods><Method><Name>totalColumn</Name><Source>private static str totalColumn() { return '1'; }</Source></Method></Methods></SourceCode>
          <Fields><AxViewField><Name>Total</Name><ViewMethod>totalColumn</ViewMethod></AxViewField></Fields>
          <ViewMetadata><DataSources /></ViewMetadata></AxView>
        """;

    [Fact]
    public void A_view_on_a_query_shows_the_data_sources_of_the_query()
    {
        Write("AxView", "SampleView", ViewXml);
        var without = ObjectLookup.FetchView(_repo, "SampleView");
        Assert.True(without.Ok);
        Assert.Contains("QUERY_SOURCE_UNAVAILABLE", Assert.Single(without.Warnings!));

        Write("AxQuery", "SampleQuery", """
            <AxQuery><Name>SampleQuery</Name><DataSources><AxQuerySimpleRootDataSource><Name>Records</Name><Table>SampleTable</Table></AxQuerySimpleRootDataSource></DataSources></AxQuery>
            """);
        var data = Json(ObjectLookup.FetchView(_repo, "SampleView")).GetProperty("data");
        Assert.Equal("SampleQuery", data.GetProperty("sourcesFrom").GetString());
        Assert.Equal("SampleTable", data.GetProperty("sources")[0].GetProperty("table").GetString());
        Assert.Equal("totalColumn", data.GetProperty("fields")[0].GetProperty("viewMethod").GetString());
    }

    [Fact]
    public void The_source_of_a_view_method_can_be_read()
    {
        Write("AxView", "SampleView", ViewXml);
        ExecuteSql($"UPDATE Views SET SourcePath='{Path.Combine(_root, "AxView", "SampleView.xml")}'");

        var read = Cli(() => new ReadViewCommand().Execute(null!, new() { Name = "SampleView", Method = "totalColumn", Output = "json" }));
        Assert.Contains("return '1'", read.GetProperty("data").GetProperty("source").GetString());

        var method = Cli(() => new GetMethodCommand().Execute(null!, new() { Owner = "SampleView.totalColumn", Output = "json" }));
        Assert.Equal("view", method.GetProperty("data").GetProperty("kind").GetString());

        var mcp = Json(_handlers.ReadMethod("view", "SampleView", "totalColumn"));
        Assert.Equal("totalColumn", mcp.GetProperty("data").GetProperty("method").GetString());
    }

    [Fact]
    public void A_query_does_not_make_the_method_of_a_form_ambiguous()
    {
        const string method = "<SourceCode><Methods><Method><Name>init</Name><Source>public void init() { }</Source></Method></Methods></SourceCode>";
        Write("AxForm", "Same", $"<AxForm><Name>Same</Name>{method}</AxForm>");
        Write("AxQuery", "Same", $"<AxQuery><Name>Same</Name>{method}</AxQuery>");
        ExecuteSql($"""
            INSERT INTO Forms(Name,ModelId,SourcePath) VALUES('Same',1,'{Path.Combine(_root, "AxForm", "Same.xml")}');
            INSERT INTO Queries(Name,ModelId,SourcePath) VALUES('Same',1,'{Path.Combine(_root, "AxQuery", "Same.xml")}');
            """);

        var form = Cli(() => new GetMethodCommand().Execute(null!, new() { Owner = "Same.init", Output = "json" }));
        Assert.Equal("form", form.GetProperty("data").GetProperty("kind").GetString());
        var query = Cli(() => new GetMethodCommand().Execute(null!, new() { Owner = "Same.init", Kind = "query", Output = "json" }));
        Assert.Equal("query", query.GetProperty("data").GetProperty("kind").GetString());
    }

    [Fact]
    public void Merged_menu_customizations_return_an_explicit_error()
    {
        Write("AxMenu", "SampleMenu", "<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>");
        Write("AxMenuExtension", "SampleMenu.Test", """
            <AxMenuExtension><Name>SampleMenu.Test</Name><Customizations><AxMenuCustomizationElement>
              <Name>Old</Name><Visible>No</Visible>
            </AxMenuCustomizationElement></Customizations></AxMenuExtension>
            """);

        var result = ObjectLookup.FetchResult(_repo, "menu", "SampleMenu", merged: true);

        Assert.False(result.Ok);
        Assert.Equal("METADATA_READ_FAILED", result.Error!.Code);
        Assert.Contains("customizations", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("METADATA_READ_FAILED", Mcp("menu", "SampleMenu", merged: true)
            .GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("SampleModel")]
    [InlineData("SampleModel\\SampleModel")]
    public void Sources_and_extensions_are_found_in_supported_root_layouts(string layout)
    {
        layout = layout.Replace('\\', Path.DirectorySeparatorChar);
        Write("AxMenu", "SampleMenu", "<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>", layout);
        Write("AxMenuExtension", "SampleMenu.Test", NavigationScaffolder.MenuExtension(
            "SampleMenu", "Test", entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "SampleTile")]).ToString(), layout);
        var result = ObjectLookup.FetchResult(_repo, "menu", "SampleMenu", merged: true);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("SampleTile", Json(result).GetProperty("data").GetProperty("menu").GetProperty("elements")[0].GetProperty("tile").GetString());
    }

    [Fact]
    public void A_menu_extension_copied_into_several_roots_is_applied_once_from_the_first_root()
    {
        var custom = Path.Combine(_root, "Custom");
        var primary = Path.Combine(_root, "Primary");
        Set("D365FO_CUSTOM_PACKAGES_PATH", custom);
        Set("D365FO_PACKAGES_PATH", primary);
        Write("AxMenu", "SampleMenu", "<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>", "Primary");
        Write("AxMenuExtension", "SampleMenu.Test", NavigationScaffolder.MenuExtension(
            "SampleMenu", "Test", entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "CustomTile")]).ToString(), "Custom");
        Write("AxMenuExtension", "SampleMenu.Test", NavigationScaffolder.MenuExtension(
            "SampleMenu", "Test", entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "PrimaryTile")]).ToString(), "Primary");

        Assert.Equal(Path.Combine(custom, "AxMenuExtension", "SampleMenu.Test.xml"),
            Assert.Single(AotMetadataReader.ReadMenuExtensions("SampleMenu")));
        var result = ObjectLookup.FetchResult(_repo, "menu", "SampleMenu", merged: true);
        Assert.True(result.Ok, result.Error?.Message);
        var element = Assert.Single(Json(result).GetProperty("data").GetProperty("menu").GetProperty("elements").EnumerateArray());
        Assert.Equal("CustomTile", element.GetProperty("tile").GetString());
    }

    [Fact]
    public void Sources_and_extensions_are_found_in_every_model_of_a_package_not_named_after_it()
    {
        var package = Path.Combine("SamplePackage", "SampleCore");
        var other = Path.Combine("SamplePackage", "SampleFoundation");
        Write("AxMenu", "SampleMenu", "<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>", package);
        Write("AxMenuExtension", "SampleMenu.Test", NavigationScaffolder.MenuExtension(
            "SampleMenu", "Test", entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "SampleTile")]).ToString(), other);
        Write("AxQuery", "SampleQuery", "<AxQuery><Name>SampleQuery</Name><DataSources /></AxQuery>", other);

        var menu = ObjectLookup.FetchResult(_repo, "menu", "SampleMenu", merged: true);
        Assert.True(menu.Ok, menu.Error?.Message);
        Assert.Equal("SampleTile", Json(menu).GetProperty("data").GetProperty("menu").GetProperty("elements")[0].GetProperty("tile").GetString());
        var query = ObjectLookup.FetchResult(_repo, "query", "SampleQuery");
        Assert.True(query.Ok, query.Error?.Message);
        Assert.Null(query.Warnings);
    }

    [Fact]
    public void Form_brief_and_design_do_not_combine()
    {
        var result = Cli(() => new GetFormCommand().Execute(null!,
            new GetFormCommand.Settings { Name = "SampleForm", Brief = true, Design = true, Output = "json" }), 1);
        Assert.Equal("BAD_INPUT", result.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Tile_exact_lookup_is_not_limited_by_substring_search()
    {
        ExecuteSql(string.Join("\n", Enumerable.Range(0, 60).Select(i =>
            $"INSERT INTO Tiles(Name,ModelId) VALUES('ASampleTile{i:D2}',1);")));
        Write("AxTile", "SampleTile", NavigationScaffolder.Tile("SampleTile", "SampleOpen", size: "Wide").ToString());
        Assert.Equal(50, _repo.SearchTiles("SampleTile").Count);
        Assert.Equal("SampleTile", _repo.GetTile("sampletile")!.Name);
        Assert.True(ObjectLookup.FetchResult(_repo, "tile", "SampleTile").Ok);
    }

    [Fact]
    public void Rich_reader_flags_do_not_bypass_mcp_brief_table_validation()
    {
        var tool = ToolCatalog.All.Single(t => t.Name == "get_object_info");
        foreach (var parameters in new[]
        {
            """{"objectType":"table","name":"SampleTable","detail":"brief","design":true}""",
            """{"objectType":"table","name":"SampleTable","detail":"brief","merged":true}""",
            """{"objectType":"form","name":"SampleForm","detail":"brief","design":true}""",
            """{"objectType":"form","name":"SampleForm","detail":"unknown","design":true}""",
        })
        {
            using var args = JsonDocument.Parse(parameters);
            var result = Json(tool.Invoke(_handlers, args.RootElement));
            Assert.False(result.GetProperty("ok").GetBoolean());
            Assert.Equal("BAD_INPUT", result.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public void Invalid_options_fail_and_mixed_batches_only_enrich_matching_kinds()
    {
        WriteRichSources();
        Assert.Equal("BAD_INPUT", ObjectLookup.FetchResult(_repo, "query", "SampleQuery", design: true).Error!.Code);
        Assert.Equal("BAD_INPUT", ObjectLookup.FetchResult(_repo, "entity", "SampleEntity", merged: true).Error!.Code);
        Assert.False(Mcp("query", "SampleQuery", design: true).GetProperty("ok").GetBoolean());
        var result = Json(_handlers.BatchGetInfo(["form:SampleForm", "menu:SampleMenu", "query:SampleQuery", "tile:Missing"], true, true));
        Assert.Equal(3, result.GetProperty("data").GetProperty("found").GetInt32());
        Assert.False(result.GetProperty("data").GetProperty("items")[3].GetProperty("ok").GetBoolean());
    }

    private void WriteRichSources()
    {
        Write("AxView", "SampleView", ViewXml);
        Write("AxQuery", "SampleQuery", """
            <AxQuery><Name>SampleQuery</Name><DataSources><AxQuerySimpleRootDataSource>
              <Name>Records</Name><DynamicFields>Yes</DynamicFields><Ranges>
                <AxQuerySimpleDataSourceRange><Field>Status</Field><Value>1</Value><Status>Locked</Status></AxQuerySimpleDataSourceRange>
              </Ranges></AxQuerySimpleRootDataSource></DataSources></AxQuery>
            """);
        Write("AxDataEntityView", "SampleEntity", """
            <AxDataEntityView><Name>SampleEntity</Name><IsPublic>Yes</IsPublic><DataManagementEnabled>No</DataManagementEnabled>
              <DataManagementStagingTable>SampleStaging</DataManagementStagingTable><Fields><AxDataEntityViewField>
                <Name>Value</Name><IsMandatory>Yes</IsMandatory><AllowEdit>No</AllowEdit>
              </AxDataEntityViewField></Fields><Keys><AxDataEntityViewKey><Name>Key</Name>
                <Fields><AxDataEntityViewKeyField><DataField>Value</DataField></AxDataEntityViewKeyField></Fields>
              </AxDataEntityViewKey></Keys></AxDataEntityView>
            """);
        Write("AxSecurityPrivilege", "SamplePrivilege", """
            <AxSecurityPrivilege><Name>SamplePrivilege</Name><DataEntityPermissions><AxSecurityDataEntityPermission>
              <Name>SampleEntity</Name><Grant><Read>Allow</Read><Update>Deny</Update></Grant>
            </AxSecurityDataEntityPermission></DataEntityPermissions></AxSecurityPrivilege>
            """);
        Write("AxForm", "SampleForm", """
            <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><Name>SampleForm</Name><Design>
              <Pattern>SimpleList</Pattern><Controls><AxFormControl i:type="AxFormGroupControl"><Name>Open</Name>
                <Controls>
                  <AxFormControl i:type="AxFormMenuFunctionButtonControl"><Name>Today</Name>
                    <MenuItemName>SampleOpen</MenuItemName><Type>MenuFunctionButton</Type>
                    <FormControlExtension><Name>TileButtonControl</Name><ExtensionComponents />
                      <ExtensionProperties><AxFormControlExtensionProperty>
                        <Name>tile</Name><Type>String</Type><Value>SampleTile</Value>
                      </AxFormControlExtensionProperty></ExtensionProperties>
                    </FormControlExtension>
                  </AxFormControl>
                  <AxFormControl><Name>RecordsPart</Name>
                    <FormControlExtension><Name>FormPartControl</Name><ExtensionComponents />
                      <ExtensionProperties><AxFormControlExtensionProperty>
                        <Name>targetName</Name><Type>String</Type><Value>SamplePart</Value>
                      </AxFormControlExtensionProperty></ExtensionProperties>
                    </FormControlExtension>
                  </AxFormControl>
                  <AxFormControl i:type="AxFormReferenceGroupControl"><Name>Owner</Name><ReferenceField>Owner</ReferenceField></AxFormControl>
                </Controls>
              </AxFormControl></Controls>
            </Design><SourceCode><DataControls><Control><Name>Open</Name><Methods><Method><Name>clicked</Name></Method></Methods></Control></DataControls></SourceCode></AxForm>
            """);
        Write("AxTile", "SampleTile", NavigationScaffolder.Tile("SampleTile", "SampleOpen", size: "Wide").ToString());
        Write("AxMenu", "SampleMenu", "<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>");
        Write("AxMenuExtension", "SampleMenu.Test", NavigationScaffolder.MenuExtension(
            "SampleMenu", "Test", entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "SampleTile")]).ToString());
    }

    public void Dispose()
    {
        foreach (var (key, value) in _environment) Environment.SetEnvironmentVariable(key, value);
        foreach (var mode in new[] { SqliteOpenMode.ReadOnly, SqliteOpenMode.ReadWriteCreate })
        {
            var builder = new SqliteConnectionStringBuilder(_repo.ConnectionString) { Mode = mode };
            using var connection = new SqliteConnection(builder.ToString());
            SqliteConnection.ClearPool(connection);
        }
        Directory.Delete(_root, recursive: true);
    }
}
