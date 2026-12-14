using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate table</c> leaves <c>ClusteredIndex</c> unset unless asked, says what the table is keyed
/// and clustered on, and <c>validate</c> warns about a clustered index that starts with a GUID.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateTableClusteredIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-tablecluster-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateTableClusteredIndexTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        new MetadataRepository(db).EnsureSchema();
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

    private string Out => Path.Combine(_root, "ZzImportLine.xml");

    private static readonly string[] Table =
    [
        "generate", "table", "ZzImportLine", "--pattern", "transaction",
        "--field", "ImportId:Num:mandatory", "--field", "LineNum:LineNum:mandatory",
        "--primary-key", "ImportId", "--primary-key", "LineNum",
    ];

    [Fact]
    public void A_primary_key_does_not_make_the_table_clustered_on_it()
    {
        var (exit, json) = Run([.. Table, "--out", Out]);

        Assert.True(exit == 0, json.ToString());
        Assert.Null(XDocument.Load(Out).Root!.Element("ClusteredIndex"));
        var indexes = json.GetProperty("data").GetProperty("indexes");
        Assert.Equal("PrimaryIdx", indexes.GetProperty("alternateKey").GetString());
        Assert.Equal(new[] { "ImportId", "LineNum" }, indexes.GetProperty("alternateKeyFields").EnumerateArray().Select(e => e.GetString()));
        Assert.StartsWith("RecId", indexes.GetProperty("clustered").GetString());
    }

    [Fact]
    public void Clustered_index_sets_the_named_index_and_refuses_an_unknown_one()
    {
        var (exit, json) = Run([.. Table, "--index", "LineIdx:LineNum", "--clustered-index", "LineIdx", "--out", Out]);

        Assert.True(exit == 0, json.ToString());
        Assert.Equal("LineIdx", XDocument.Load(Out).Root!.Element("ClusteredIndex")!.Value);
        Assert.Equal("LineIdx", json.GetProperty("data").GetProperty("indexes").GetProperty("clustered").GetString());

        var (badExit, bad) = Run([.. Table, "--clustered-index", "NoSuchIdx", "--overwrite", "--out", Out]);
        Assert.NotEqual(0, badExit);
        Assert.Contains("PrimaryIdx", bad.GetProperty("error").GetProperty("hint").GetString());
    }

    [Theory]
    [InlineData("GuidIdx", true)]
    [InlineData("CodeIdx", false)]
    [InlineData(null, false)]
    public void Validate_warns_about_a_clustered_index_that_starts_with_a_guid(string? clustered, bool warns)
    {
        var xml =
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ZzT</Name>" +
            "<SourceCode><Declaration><![CDATA[public class ZzT extends common { }]]></Declaration></SourceCode>" +
            (clustered is null ? "" : $"<ClusteredIndex>{clustered}</ClusteredIndex>") +
            "<Fields><AxTableField i:type=\"AxTableFieldGuid\"><Name>Ref</Name></AxTableField>" +
            "<AxTableField i:type=\"AxTableFieldString\"><Name>Code</Name></AxTableField></Fields><Indexes>" +
            "<AxTableIndex><Name>GuidIdx</Name><Fields><AxTableIndexField><DataField>Ref</DataField></AxTableIndexField>" +
            "<AxTableIndexField><DataField>Code</DataField></AxTableIndexField></Fields></AxTableIndex>" +
            "<AxTableIndex><Name>CodeIdx</Name><Fields><AxTableIndexField><DataField>Code</DataField></AxTableIndexField>" +
            "<AxTableIndexField><DataField>Ref</DataField></AxTableIndexField></Fields></AxTableIndex></Indexes></AxTable>";

        var found = XppValidator.Validate(xml, XppValidator.CodeTypeXmlTable).Any(v => v.Rule == TableShapeRules.RuleGuidClusteredIndex);

        Assert.Equal(warns, found);
    }
}
