using System.Text.Json;
using System.Text.Json.Nodes;
using D365FO.Core;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>security coverage --model</c> on the CLI and <c>security_info(mode=coverage)</c> with no
/// object over MCP give the same answer, and the object form of the command is unchanged.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class SecurityCoverageCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-seccov-cli-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public SecurityCoverageCommandTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            MenuItems = new[]
            {
                new ExtractedMenuItem("FleetVehicle", "Display", "FleetVehicle", "Form", null),
                new ExtractedMenuItem("FleetVehicleOrphan", "Display", "FleetVehicle", "Form", null),
            },
            Roles = new[] { new ExtractedSecurityRole("FleetManager", null, new[] { "FleetMaintain" }, Array.Empty<string>()) },
            Duties = new[] { new ExtractedSecurityDuty("FleetMaintain", null, new[] { "FleetVehicleView" }) },
            Privileges = new[]
            {
                new ExtractedSecurityPrivilege("FleetVehicleView", null, new[]
                {
                    new ExtractedSecurityEntryPoint("FleetVehicle", "MenuItemDisplay", null, "Read"),
                }),
            },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static (int Exit, JsonElement Envelope) Run(params string[] args)
    {
        var originalOut = Console.Out;
        var writer = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(writer);
            exit = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(new StringWriter()),
            })).Run(ArgumentShapes.Normalize([.. args, "--output", "json"]));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
    }

    private ToolResult<object> Mcp(string json) =>
        (ToolResult<object>)D365FO.Mcp.ToolCatalog.All.Single(d => d.Name == "security_info")
            .Invoke(new D365FO.Mcp.ToolHandlers(new MetadataRepository(_db)), JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Model_check_matches_the_mcp_security_info_coverage_mode()
    {
        var (exit, viaCli) = Run("security", "coverage", "--model", "Fleet");
        var viaMcp = Mcp("""{"mode":"coverage","model":"Fleet"}""");

        Assert.Equal(0, exit);
        var gap = Assert.Single(viaCli.GetProperty("data").GetProperty("gaps").EnumerateArray());
        Assert.Equal("FleetVehicleOrphan", gap.GetProperty("name").GetString());
        Assert.Equal("privilege", gap.GetProperty("missingLink").GetString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(D365Json.Serialize(viaMcp)), JsonNode.Parse(viaCli.GetRawText())));
    }

    [Fact]
    public void Object_form_still_lists_the_routes()
    {
        var (exit, envelope) = Run("security", "coverage", "FleetVehicle", "--type", "MenuItemDisplay");

        Assert.Equal(0, exit);
        Assert.Contains("FleetManager", envelope.GetProperty("data").GetRawText());
    }

    [Theory]
    [InlineData("security", "coverage")]
    [InlineData("security", "coverage", "FleetVehicle", "--model", "Fleet")]
    [InlineData("security", "coverage", "--model", "Fleet", "--type", "MenuItemDisplay")]
    public void Ambiguous_or_missing_scope_is_refused(params string[] args)
    {
        var (exit, envelope) = Run(args);

        Assert.NotEqual(0, exit);
        Assert.Equal(D365FoErrorCodes.BadInput, envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_coverage_with_no_object_and_no_scope_is_refused_instead_of_an_empty_answer()
    {
        var r = Mcp("""{"mode":"coverage"}""");

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
    }

    [Fact]
    public void Unknown_model_is_refused_on_both_paths()
    {
        var (_, viaCli) = Run("security", "coverage", "--model", "NoSuchModel");
        var viaMcp = Mcp("""{"mode":"coverage","model":"NoSuchModel"}""");

        Assert.Equal(D365FoErrorCodes.ModelNotFound, viaCli.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(D365FoErrorCodes.ModelNotFound, viaMcp.Error!.Code);
    }
}
