using System.Text.Json;
using D365FO.Core.Index;
using D365FO.Mcp;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// XML015 answers the same on both surfaces: <c>d365fo validate xpp</c> on the CLI, and the
/// <c>validate</c> tool over MCP in <c>xpp</c> and <c>metadata-shape</c> mode.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class MemberReadOrderSurfaceTests : IDisposable
{
    // OperationalDomain written after CacheLookup: the metadata provider drops it.
    private const string LateOperationalDomain = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>FmVehicle</Name>
        	<Label>@Fleet:Vehicle</Label>
        	<TableGroup>Main</TableGroup>
        	<CacheLookup>Found</CacheLookup>
        	<OperationalDomain>Company</OperationalDomain>
        	<Fields />
        </AxTable>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-readorder-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public MemberReadOrderSurfaceTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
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

    private static string[] Rules(JsonElement data)
        => data.GetProperty("violations").EnumerateArray()
            .Select(v => v.GetProperty("rule").GetString()!)
            .ToArray();

    [Fact]
    public void Cli_validate_xpp_reports_the_late_member()
    {
        var file = Path.Combine(_root, "FmVehicle.xml");
        File.WriteAllText(file, LateOperationalDomain);

        var (_, envelope) = Run("validate", "xpp", file);

        var data = envelope.GetProperty("data");
        Assert.Contains("XML015", Rules(data));
        var finding = data.GetProperty("violations").EnumerateArray()
            .Single(v => v.GetProperty("rule").GetString() == "XML015");
        Assert.Equal("error", finding.GetProperty("severity").GetString());
    }

    [Theory]
    [InlineData("xpp")]
    [InlineData("metadata-shape")]
    public void Mcp_validate_reports_the_late_member(string mode)
    {
        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        var result = new ToolHandlers(repo).Validate(mode, LateOperationalDomain, null, null);

        Assert.True(result.Ok);
        var json = JsonSerializer.SerializeToElement(result.Data);
        Assert.Contains("XML015", Rules(json));
        Assert.True(json.GetProperty("errors").GetInt32() >= 1);
    }

    [Fact]
    public void Both_surfaces_stay_silent_on_contract_order()
    {
        var inOrder = LateOperationalDomain
            .Replace("<OperationalDomain>Company</OperationalDomain>", "")
            .Replace("<Label>@Fleet:Vehicle</Label>", "<Label>@Fleet:Vehicle</Label><OperationalDomain>Company</OperationalDomain>");
        var file = Path.Combine(_root, "FmVehicleOk.xml");
        File.WriteAllText(file, inOrder);

        var (_, envelope) = Run("validate", "xpp", file);
        Assert.DoesNotContain("XML015", Rules(envelope.GetProperty("data")));

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        var result = new ToolHandlers(repo).Validate("metadata-shape", inOrder, null, null);
        Assert.DoesNotContain("XML015", Rules(JsonSerializer.SerializeToElement(result.Data)));
    }
}
