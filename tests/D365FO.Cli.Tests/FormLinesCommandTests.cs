using System.Text.Json;
using D365FO.Cli.Commands.Generate;
using D365FO.Core.Extract;
using D365FO.Core.Index;

namespace D365FO.Cli.Tests;

/// <summary><c>generate form --pattern TaskParentChild</c> through the command and the MCP tool, against a real index.</summary>
[Collection("EnvIndexDb")]
public sealed class FormLinesCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-formlines-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");
    private readonly MetadataRepository _repo;

    public FormLinesCommandTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        _repo = new MetadataRepository(db);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("Contoso") with
        {
            IsCustom = true,
            Tables = new[]
            {
                new ExtractedTable("ContosoDealTable", null, null, new[] { new ExtractedTableField("DealId", "String", null, null, true) }),
                new ExtractedTable("ContosoDealLine", null, null, new[] { new ExtractedTableField("Qty", "Real", null, null, false) })
                {
                    Relations = new[] { new ExtractedTableRelation("ContosoDealTable", "ContosoDealTable", "ZeroMore", "Association") },
                },
                new ExtractedTable("ContosoOther", null, null, new[] { new ExtractedTableField("Code", "String", null, null, false) }),
            },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string OutPath => Path.Combine(_root, "ContosoDeals.xml");

    private (int Exit, JsonElement Json) Run(string? linesTable, string pattern = "TaskParentChild")
    {
        var original = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var exit = new GenerateFormCommand().Execute(null!, new GenerateFormCommand.Settings
            {
                FormName = "ContosoDeals", Pattern = pattern, Table = "ContosoDealTable", LinesTable = linesTable,
                Fields = new[] { "DealId" }, LinesFields = new[] { "Qty" }, Out = OutPath, Output = "json",
            });
            return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
        }
        finally { Console.SetOut(original); }
    }

    [Fact]
    public void Related_tables_give_a_form_without_warnings()
    {
        var (exit, json) = Run("ContosoDealLine");

        Assert.Equal(0, exit);
        Assert.False(json.TryGetProperty("warnings", out _), json.ToString());
        Assert.Equal(1, json.GetProperty("data").GetProperty("linesFieldCount").GetInt32());
        Assert.Contains("<Name>LinesGrid_Qty</Name>", File.ReadAllText(OutPath));
    }

    [Fact]
    public void Tables_without_a_relation_are_reported()
    {
        var (exit, json) = Run("ContosoOther");

        Assert.Equal(0, exit);
        Assert.Contains("no relation between", json.GetProperty("warnings").ToString());
    }

    [Theory]
    [InlineData("TaskParentChild", null)]
    [InlineData("SimpleList", "ContosoDealLine")]
    [InlineData("TaskSingle", null)]
    public void Input_the_form_could_not_show_is_refused_and_writes_nothing(string pattern, string? linesTable)
    {
        var (exit, json) = Run(linesTable, pattern);

        Assert.NotEqual(0, exit);
        Assert.Equal("BAD_INPUT", json.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(OutPath));
    }

    [Fact]
    public void The_MCP_tool_follows_the_same_rules()
    {
        var handlers = new D365FO.Mcp.ToolHandlers(_repo);

        var refused = handlers.GenerateForm("ContosoDeals", "ContosoDealTable", "TaskParentChild", null,
            new[] { "DealId" }, null, null, OutPath, overwrite: false);
        Assert.False(refused.Ok);
        Assert.Contains("linesTable", refused.Error!.Message);

        var written = handlers.GenerateForm("ContosoDeals", "ContosoDealTable", "TaskParentChild", null,
            new[] { "DealId" }, "ContosoDealLine", null, OutPath, overwrite: false, linesFields: new[] { "Qty" });
        Assert.True(written.Ok, written.Error?.Message);
        Assert.Contains("<Name>LinesGrid_Qty</Name>", File.ReadAllText(OutPath));
    }
}
