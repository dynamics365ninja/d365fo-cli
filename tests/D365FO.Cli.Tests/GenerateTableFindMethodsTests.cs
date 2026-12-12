using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate table</c> writes <c>find()</c> and <c>exist()</c> keyed on the table's alternate key,
/// as the other tables of a model have them, instead of leaving them to a separate
/// <c>generate find-methods</c> step that was easy to skip.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateTableFindMethodsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-tablefind-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateTableFindMethodsTests()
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

    private string Out => Path.Combine(_root, "ZzJournalLine.xml");

    private string[] MethodNames() =>
        XDocument.Load(Out).Root!.Element("SourceCode")?.Element("Methods")?.Elements("Method")
            .Select(m => m.Element("Name")!.Value).ToArray() ?? [];

    private string Source(string method) =>
        XDocument.Load(Out).Root!.Element("SourceCode")!.Element("Methods")!.Elements("Method")
            .Single(m => m.Element("Name")!.Value == method).Element("Source")!.Value;

    [Fact]
    public void A_regular_table_gets_find_and_exist_on_its_alternate_key()
    {
        var (exit, json) = Run("generate", "table", "ZzJournalLine", "--pattern", "transaction",
            "--field", "JournalId:Num:mandatory", "--field", "LineNum:LineNum:mandatory", "--field", "Notes:Notes",
            "--out", Out);

        Assert.True(exit == 0, json.ToString());
        Assert.Equal(new[] { "find", "exist" }, MethodNames());
        Assert.Contains("find(Num _journalId, LineNum _lineNum, boolean _forUpdate = false)", Source("find"));
        Assert.Contains("exist(Num _journalId, LineNum _lineNum)", Source("exist"));
        Assert.Equal(2, json.GetProperty("data").GetProperty("findMethods").GetArrayLength());
    }

    [Theory]
    [InlineData("--no-find-methods")]
    [InlineData("--table-type", "TempDB")]
    public void Opting_out_or_a_temporary_table_gets_none(params string[] extra)
    {
        var (exit, json) = Run(["generate", "table", "ZzJournalLine", "--pattern", "transaction",
            "--field", "JournalId:Num:mandatory", "--out", Out, .. extra]);

        Assert.True(exit == 0, json.ToString());
        Assert.Empty(MethodNames());
    }

    [Fact]
    public void A_parameter_table_keeps_its_own_find_only()
    {
        var (exit, json) = Run("generate", "table", "ZzJournalLine", "--pattern", "parameter", "--out", Out);

        Assert.True(exit == 0, json.ToString());
        Assert.Equal(new[] { "find" }, MethodNames());
        Assert.Contains("find(boolean _forupdate = false)", Source("find"));
    }

    [Fact]
    public void Key_fields_are_read_from_the_document_with_their_types()
    {
        var doc = XDocument.Parse(
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>T</Name><Fields>" +
            "<AxTableField i:type=\"AxTableFieldString\"><Name>Code</Name><ExtendedDataType>Name</ExtendedDataType></AxTableField>" +
            "<AxTableField i:type=\"AxTableFieldEnum\"><Name>Kind</Name><EnumType>NoYes</EnumType></AxTableField>" +
            "<AxTableField i:type=\"AxTableFieldInt\"><Name>Seq</Name></AxTableField></Fields><Indexes>" +
            "<AxTableIndex><Name>Other</Name><Fields><AxTableIndexField><DataField>Seq</DataField></AxTableIndexField></Fields></AxTableIndex>" +
            "<AxTableIndex><Name>Key</Name><AlternateKey>Yes</AlternateKey><Fields>" +
            "<AxTableIndexField><DataField>Code</DataField></AxTableIndexField><AxTableIndexField><DataField>Kind</DataField></AxTableIndexField>" +
            "<AxTableIndexField><DataField>Seq</DataField></AxTableIndexField></Fields></AxTableIndex></Indexes></AxTable>");

        Assert.Equal(
            new[] { new FindKeyField("Code", "Name"), new FindKeyField("Kind", "NoYes"), new FindKeyField("Seq", "int") },
            TableAugmentScaffolder.KeyFieldsOf(doc));
    }
}
