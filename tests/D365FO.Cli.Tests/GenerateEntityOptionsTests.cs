using System.Text.Json;
using System.Xml.Linq;
using D365FO.Cli.Commands.Generate;
using D365FO.Core.Index;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate entity</c> keys, fields and relations as the caller wrote them: comma-separated keys,
/// <c>--field</c> next to <c>--all-fields</c>, <c>--key-recid</c>, and both relation cardinalities.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateEntityOptionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-entityopts-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateEntityOptionsTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        repo.ApplyExtract(D365FO.Core.Index.ExtractBatch.Empty("ZzModel") with
        {
            IsCustom = true,
            Tables = new[]
            {
                new D365FO.Core.Index.ExtractedTable("ZzJournalLine", null, "x", new[]
                {
                    new D365FO.Core.Index.ExtractedTableField("JournalId", "String", "Name", null, true),
                    new D365FO.Core.Index.ExtractedTableField("LineNum", "Real", "LineNum", null, true),
                    new D365FO.Core.Index.ExtractedTableField("ItemId", "String", "ItemId", null, false),
                }),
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
            var exit = app.Run([.. args, "--no-privileges", "--output", "json"]);
            return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private string Out => Path.Combine(_root, "AxDataEntityView", "ZzJournalLineEntity.xml");

    private static string[] Names(XElement root, string list, string item, string member) =>
        root.Element(list)!.Descendants(item).Select(e => e.Element(member)!.Value).ToArray();

    [Fact]
    public void A_comma_separated_key_is_one_key_field_per_name()
    {
        var (exit, json) = Run("generate", "entity", "ZzJournalLineEntity", "--table", "ZzJournalLine",
            "--field", "JournalId", "--field", "LineNum", "--key", "JournalId,LineNum", "--out", Out);

        Assert.True(exit == 0, json.ToString());
        Assert.Equal(new[] { "JournalId", "LineNum" },
            Names(XDocument.Load(Out).Root!, "Keys", "AxDataEntityViewKeyField", "DataField"));
    }

    [Fact]
    public void A_key_that_is_not_a_field_is_refused()
    {
        var (exit, json) = Run("generate", "entity", "ZzJournalLineEntity", "--table", "ZzJournalLine",
            "--field", "JournalId", "--key", "JournalId,LineNo", "--out", Out);

        Assert.NotEqual(0, exit);
        Assert.Contains("LineNo", json.GetProperty("error").GetProperty("message").GetString());
        Assert.False(File.Exists(Out));
    }

    [Fact]
    public void Field_adds_to_all_fields_and_key_recid_keys_on_RecId()
    {
        var (exit, json) = Run("generate", "entity", "ZzJournalLineEntity", "--table", "ZzJournalLine",
            "--all-fields", "--field", "ItemNumber:ItemId", "--key-recid", "--out", Out);

        Assert.True(exit == 0, json.ToString());
        var root = XDocument.Load(Out).Root!;
        var fields = root.Element("Fields")!.Elements().ToDictionary(f => f.Element("Name")!.Value, f => f.Element("DataField")!.Value);
        Assert.Equal("JournalId", fields["JournalId"]);
        Assert.Equal("ItemId", fields["ItemNumber"]);
        Assert.Equal("RecId", fields["RecId1"]);
        Assert.Equal(new[] { "RecId1" }, Names(root, "Keys", "AxDataEntityViewKeyField", "DataField"));
    }

    [Fact]
    public void A_relation_takes_both_cardinalities()
    {
        var (exit, json) = Run("generate", "entity", "ZzJournalLineEntity", "--table", "ZzJournalLine",
            "--field", "JournalId", "--key", "JournalId",
            "--relation", "Header:ZzJournalEntity:JournalId=JournalId:ZeroMore:Association:ExactlyOne", "--out", Out);

        Assert.True(exit == 0, json.ToString());
        var relation = XDocument.Load(Out).Root!.Element("Relations")!.Elements().Single();
        Assert.Equal("ZeroMore", relation.Element("Cardinality")!.Value);
        Assert.Equal("ExactlyOne", relation.Element("RelatedDataEntityCardinality")!.Value);

        var (badExit, _) = Run("generate", "entity", "ZzJournalLineEntity", "--table", "ZzJournalLine",
            "--field", "JournalId", "--key", "JournalId", "--overwrite",
            "--relation", "Header:ZzJournalEntity:JournalId=JournalId:ZeroMore:Association:Lots", "--out", Out);
        Assert.NotEqual(0, badExit);
    }

    [Fact]
    public void An_option_left_at_its_default_is_not_a_request()
    {
        var requested = GenerateInstaller.RequestedValues(new GeneratePrivilegeCommand.Settings
        {
            Name = "ZzMaintain", EntryPoint = "ZzMenuItem",
        });

        Assert.DoesNotContain(requested, r => r.Option == "--data-entity-access");
        Assert.Contains(requested, r => r.Option == "--entry-point");
    }
}
