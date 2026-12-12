using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// What <c>generate entity</c> fills in when the caller does not: the label and the privilege labels,
/// the company context, set-based operations, the staging table's name, and a note on what an
/// <c>--overwrite</c> drops.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateEntityDefaultsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-entitydef-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateEntityDefaultsTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        var lineFile = Path.Combine(_root, "ZzLineTable.xml");
        File.WriteAllText(lineFile, "<AxTable><Name>ZzLineTable</Name><Fields>"
            + "<AxTableField><Name>Code</Name></AxTableField>"
            + "<AxTableField><Name>LineNum</Name><AllowEditOnCreate>No</AllowEditOnCreate></AxTableField>"
            + "</Fields></AxTable>");
        repo.ApplyExtract(ExtractBatch.Empty("ZzModel") with
        {
            IsCustom = true,
            Tables = new[]
            {
                new ExtractedTable("ZzCompanyTable", null, "x", new[] { new ExtractedTableField("Code", "String", "Name", null, true) }),
                new ExtractedTable("ZzLineTable", null, lineFile, new[]
                {
                    new ExtractedTableField("Code", "String", "Name", null, true),
                    new ExtractedTableField("LineNum", "Real", "LineNum", null, false),
                }),
                new ExtractedTable("ZzSharedTable", null, "x", new[] { new ExtractedTableField("Code", "String", "Name", null, true) })
                    { SaveDataPerCompany = "No" },
            },
            Labels = new[] { new ExtractedLabel("ZzLabels", "en-US", "ZzThingEntityView", "Thing view") },
            DataEntities = new[]
            {
                new ExtractedDataEntity("ZzSeededEntity", "ZzSeeded", "ZzSeededs", null, null, null, "x",
                    Array.Empty<ExtractedDataEntityField>()),
            },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static (int Exit, JsonElement Json) Run(params string[] args)
    {
        var originalOut = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(new StringWriter()),
            }));
            var exit = app.Run([.. args, "--output", "json"]);
            return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private string EntityPath => Path.Combine(_root, "AxDataEntityView", "ZzThingEntity.xml");

    private static string? Value(XElement root, string name) => root.Element(name)?.Value;

    private static IEnumerable<string> Warnings(JsonElement json) =>
        json.TryGetProperty("warnings", out var w) ? w.EnumerateArray().Select(x => x.GetString() ?? "") : [];

    [Fact]
    public void Label_company_context_and_set_based_are_written_and_the_privilege_label_is_derived()
    {
        var (exit, json) = Run("generate", "entity", "ZzThingEntity", "--table", "ZzCompanyTable",
            "--field", "Code", "--key", "Code", "--label", "@ZzLabels:ZzThingEntity", "--set-based", "--out", EntityPath);

        Assert.True(exit == 0, json.ToString());
        var root = XDocument.Load(EntityPath).Root!;
        Assert.Equal("@ZzLabels:ZzThingEntity", Value(root, "Label"));
        Assert.Equal("DataAreaId", Value(root, "PrimaryCompanyContext"));
        Assert.Equal("Yes", Value(root, "SupportsSetBasedSqlOperations"));

        var privileges = Path.Combine(_root, "AxSecurityPrivilege");
        Assert.Equal("@ZzLabels:ZzThingEntityView", Value(XDocument.Load(Path.Combine(privileges, "ZzThingEntityView.xml")).Root!, "Label"));
        // No such label: not written blind, and the caller is told.
        Assert.Null(XDocument.Load(Path.Combine(privileges, "ZzThingEntityMaintain.xml")).Root!.Element("Label"));
        Assert.Contains(Warnings(json), w => w.StartsWith("PRIVILEGE_LABEL_MISSING", StringComparison.Ordinal) && w.Contains("ZzThingEntityMaintain"));
    }

    [Theory]
    [InlineData("ZzSharedTable", null)]
    [InlineData("ZzCompanyTable", "none")]
    public void A_shared_table_or_none_leaves_the_company_context_out(string table, string? option)
    {
        string[] args = ["generate", "entity", "ZzThingEntity", "--table", table, "--field", "Code", "--key", "Code", "--no-privileges", "--out", EntityPath];
        var (exit, json) = Run(option is null ? args : [.. args, "--primary-company-context", option]);

        Assert.True(exit == 0, json.ToString());
        Assert.Null(XDocument.Load(EntityPath).Root!.Element("PrimaryCompanyContext"));
    }

    [Fact]
    public void An_overwrite_says_what_it_drops()
    {
        Run("generate", "entity", "ZzThingEntity", "--table", "ZzCompanyTable", "--field", "Code", "--key", "Code",
            "--no-privileges", "--label", "@ZzLabels:ZzThingEntity", "--out", EntityPath);

        var (exit, json) = Run("generate", "entity", "ZzThingEntity", "--table", "ZzCompanyTable", "--field", "Code", "--key", "Code",
            "--no-privileges", "--overwrite", "--out", EntityPath);

        Assert.True(exit == 0, json.ToString());
        Assert.Contains(Warnings(json), w => w.StartsWith("OVERWRITE_DROPS", StringComparison.Ordinal) && w.Contains("Label (@ZzLabels:ZzThingEntity)"));
    }

    [Fact]
    public void A_mapped_field_the_table_locks_on_create_is_reported()
    {
        var (exit, json) = Run("generate", "entity", "ZzThingEntity", "--table", "ZzLineTable",
            "--field", "Code", "--field", "LineNumber:LineNum", "--key", "Code", "--no-privileges", "--out", EntityPath);

        Assert.True(exit == 0, json.ToString());
        Assert.Contains(Warnings(json), w => w.StartsWith("FIELD_NOT_EDITABLE_ON_CREATE", StringComparison.Ordinal)
                                             && w.Contains("LineNum") && !w.Contains("Code,"));
    }

    [Fact]
    public void Modify_commands_pick_the_entity_kind_from_the_index()
    {
        Assert.Equal("dataentityview", D365FO.Cli.Commands.Modify.ModifyKinds.TableOrEntity(null, "ZzSeededEntity"));
        Assert.Equal("table", D365FO.Cli.Commands.Modify.ModifyKinds.TableOrEntity(null, "ZzCompanyTable"));
        Assert.Equal("dataentityview", D365FO.Cli.Commands.Modify.ModifyKinds.FormOrEntity(null, "ZzSeededEntity"));
        // A public entity name is not the entity's AOT name: a form may have it.
        Assert.Equal("form", D365FO.Cli.Commands.Modify.ModifyKinds.FormOrEntity(null, "ZzSeeded"));
        Assert.Equal("entity", D365FO.Cli.Commands.Modify.ModifyKinds.FormOrEntity("entity", "Anything"));
    }

    [Fact]
    public void The_staging_name_follows_a_clear_pattern_of_the_model()
    {
        Assert.Equal(("ZzThingStaging", "model-pattern"), EntityDefaults.StagingTableName("ZzThingEntity",
            [("AEntity", "AStaging"), ("BEntity", "BStaging"), ("CEntity", "CEntityStaging")]));
        Assert.Equal(("ZzThingEntityStaging", "default"), EntityDefaults.StagingTableName("ZzThingEntity",
            [("AEntity", "AStaging"), ("CEntity", "CEntityStaging")]));
        Assert.Equal(("ZzThingStaging", "default"), EntityDefaults.StagingTableName("ZzThing",
            [("AEntity", "AStaging"), ("BEntity", "BStaging")]));
    }

    [Fact]
    public void Dropped_on_overwrite_names_properties_and_methods()
    {
        const string old = "<AxDataEntityView><Name>E</Name><SourceCode><Declaration>x</Declaration><Methods><Method><Name>postLoad</Name></Method></Methods></SourceCode>"
                         + "<Label>@F:E</Label><IsPublic>Yes</IsPublic></AxDataEntityView>";
        var fresh = XDocument.Parse("<AxDataEntityView><Name>E</Name><SourceCode><Methods /></SourceCode><IsPublic>No</IsPublic></AxDataEntityView>");

        var dropped = EntityDefaults.DroppedOnOverwrite(old, fresh);

        Assert.Contains("Label (@F:E)", dropped);
        Assert.Contains("IsPublic (Yes → No)", dropped);
        Assert.Contains("method postLoad", dropped);
    }
}
