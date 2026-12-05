using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Mcp;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>verify --projects</c> through the real command parser, and <c>verify_project</c> with
/// <c>projects</c> over MCP: the same answer on both.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class VerifyProjectsCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-vpc-{Guid.NewGuid():N}");
    private readonly string _model;
    private readonly string _projects;
    private readonly string _core;

    public VerifyProjectsCommandTests()
    {
        _model = Path.Combine(_root, "Metadata", "ConFleet", "ConFleet");
        _projects = Path.Combine(_root, "Projects", "ConFleet");
        foreach (var name in new[] { "ConFleetA", "ConFleetB" })
        {
            Directory.CreateDirectory(Path.Combine(_model, "AxClass"));
            File.WriteAllText(Path.Combine(_model, "AxClass", name + ".xml"), $"<AxClass><Name>{name}</Name></AxClass>");
        }
        Directory.CreateDirectory(Path.Combine(_projects, "ConFleetCore"));
        _core = Path.Combine(_projects, "ConFleetCore", "ConFleetCore.rnrproj");
        File.WriteAllText(_core,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n" +
            "  <PropertyGroup>\r\n    <Model>ConFleet</Model>\r\n  </PropertyGroup>\r\n" +
            "  <ItemGroup>\r\n    <Folder Include=\"Classes\\\" />\r\n  </ItemGroup>\r\n" +
            "  <ItemGroup>\r\n    <Content Include=\"AxClass\\ConFleetA\">\r\n      <SubType>Content</SubType>\r\n" +
            "      <Name>ConFleetA</Name>\r\n      <Link>Classes\\ConFleetA</Link>\r\n    </Content>\r\n  </ItemGroup>\r\n" +
            "</Project>\r\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static (int Exit, JsonElement Envelope) Run(params string[] args)
    {
        var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
        }));
        var originalOut = Console.Out;
        var writer = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(writer);
            exit = app.Run([.. args, "--output", "json"]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
    }

    [Fact]
    public void Cli_and_mcp_report_the_same_orphan_from_a_split_layout()
    {
        var (exit, viaCli) = Run("verify", "--path", _model, "--projects", _projects);

        Assert.Equal(2, exit); // a finding, not a clean result
        var issue = viaCli.GetProperty("data").GetProperty("issues").EnumerateArray().Single();
        Assert.Equal("UNREGISTERED", issue.GetProperty("finding").GetString());
        Assert.Equal("ConFleetB", issue.GetProperty("object").GetString());

        var handlers = new ToolHandlers(new MetadataRepository(Path.Combine(_root, "index.sqlite")));
        var descriptor = ToolCatalog.All.Single(d => d.Name == "verify_project");
        var args = JsonDocument.Parse(JsonSerializer.Serialize(new { path = _model, projects = _projects })).RootElement;
        var viaMcp = Assert.IsType<ToolResult<object>>(descriptor.Invoke(handlers, args));

        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(D365Json.Serialize(viaMcp)),
            System.Text.Json.Nodes.JsonNode.Parse(viaCli.GetRawText())));
    }

    [Fact]
    public void Fix_through_the_cli_registers_the_orphan_and_answers_clean()
    {
        var (exit, envelope) = Run("verify", "--path", _model, "--projects", _projects, "--fix", "--project", _core);

        Assert.Equal(0, exit);
        var data = envelope.GetProperty("data");
        Assert.Equal(0, data.GetProperty("issueCount").GetInt32());
        Assert.Equal(@"AxClass\ConFleetB",
            data.GetProperty("fixed").GetProperty("added").EnumerateArray().Single().GetString());
        Assert.Contains("<Content Include=\"AxClass\\ConFleetB\">", File.ReadAllText(_core));
    }

    [Theory]
    [InlineData("--fix")]
    [InlineData("--project")]
    public void Fix_and_project_are_refused_on_their_own(string flag)
    {
        var before = File.ReadAllText(_core);
        string[] args = flag == "--fix"
            ? ["verify", "--path", _model, "--projects", _projects, "--fix"]
            : ["verify", "--path", _model, "--projects", _projects, "--project", _core];

        var (exit, envelope) = Run(args);

        Assert.NotEqual(0, exit);
        Assert.Equal(D365FoErrorCodes.BadInput, envelope.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(_core));
    }
}
