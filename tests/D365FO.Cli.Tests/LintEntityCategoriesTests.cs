using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Mcp;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// The data entity lint categories (<c>entity-no-declaration</c>, <c>entity-relation-not-written</c>,
/// <c>staging-index-shape</c>) give the same answer through <c>d365fo lint</c> and the MCP
/// <c>lint</c> tool, and a staging table the index does not have is named in <c>warnings</c>
/// rather than counted as clean.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class LintEntityCategoriesTests : IDisposable
{
    private const string Model = "ContosoExt";
    private const string Categories = "entity-no-declaration,entity-relation-not-written,staging-index-shape";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-lint-entity-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly Dictionary<string, string?> _saved = new();

    public LintEntityCategoriesTests()
    {
        var store = Path.Combine(_root, "Metadata");
        var entities = Path.Combine(store, Model, Model, "AxDataEntityView");
        Directory.CreateDirectory(entities);
        File.WriteAllText(Path.Combine(entities, "ContosoVehicleEntity.xml"), Entity("ContosoVehicleEntity", "ContosoVehicleStaging", declaration: false));
        File.WriteAllText(Path.Combine(entities, "ContosoTripEntity.xml"), Entity("ContosoTripEntity", "ContosoTripStaging", declaration: true));

        _db = Path.Combine(_root, "index.sqlite");
        Set(D365FoSettings.ConfigDirKey, Path.Combine(_root, "config"));
        Set(D365FoProfiles.ProfileKey, null);
        Set("D365FO_INDEX_DB", _db);
        Set("D365FO_PACKAGES_PATH", null);
        Set("D365FO_WORKSPACE_PATH", null);
        Set("D365FO_BRIDGE_ENABLED", "0");
        Set("D365FO_AUTO_REFRESH", "0");
        Set("D365FO_CUSTOM_PACKAGES_PATH", store);
        D365FoProfiles.FlagProfile = null;

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty(Model) with
        {
            IsCustom = true,
            // ContosoTripStaging is deliberately not indexed.
            Tables = [new ExtractedTable("ContosoVehicleStaging", null, null, [])
            {
                Indexes = [new ExtractedTableIndex("StagingIdx", false, true, ["ExecutionId", "VehicleId"])],
            }],
        });
    }

    public void Dispose()
    {
        foreach (var (key, value) in _saved) Environment.SetEnvironmentVariable(key, value);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Cli_and_mcp_report_the_same_entity_findings_and_the_unchecked_staging_table()
    {
        var cli = JsonDocument.Parse(RunCli("lint", "--category", Categories, "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Lint(Categories.Split(',')), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
            var counts = answer.GetProperty("data").GetProperty("sections").EnumerateArray()
                .ToDictionary(s => s.GetProperty("category").GetString()!, s => s.GetProperty("count").GetInt32());
            Assert.Equal(1, counts["entity-no-declaration"]);
            Assert.Equal(0, counts["entity-relation-not-written"]);
            Assert.Equal(1, counts["staging-index-shape"]);
            var warning = Assert.Single(answer.GetProperty("warnings").EnumerateArray()).GetString()!;
            Assert.Contains("ContosoTripEntity → ContosoTripStaging", warning);
            Assert.Contains("not checked", warning);
        }
    }

    [Fact]
    public void The_staging_warning_appears_only_when_its_category_runs()
    {
        var result = new ToolHandlers(new MetadataRepository(_db)).Lint(["entity-no-declaration"]);

        Assert.True(result.Ok);
        Assert.Null(result.Warnings);
    }

    private void Set(string key, string? value)
    {
        if (!_saved.ContainsKey(key)) _saved[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }

    private static string RunCli(params string[] args)
    {
        var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
        }));
        var originalOut = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            app.Run(args);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return writer.ToString();
    }

    private static string Entity(string name, string staging, bool declaration)
        => "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">"
           + $"<Name>{name}</Name><SourceCode>"
           + (declaration ? $"<Declaration><![CDATA[public class {name} extends common\n{{\n}}]]></Declaration>" : "")
           + "<Methods /></SourceCode><DataManagementEnabled>Yes</DataManagementEnabled>"
           + $"<DataManagementStagingTable>{staging}</DataManagementStagingTable><Fields /><ViewMetadata><Name>Metadata</Name>"
           + "<DataSources /></ViewMetadata></AxDataEntityView>";
}
