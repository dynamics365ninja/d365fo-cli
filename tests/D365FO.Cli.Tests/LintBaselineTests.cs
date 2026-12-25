using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>lint --write-baseline</c> and <c>lint --baseline</c>: a run against a baseline lists only
/// the findings the baseline does not hold, and a baseline that cannot be read is refused.
/// The findings come from a team rule pack over files, so no index content is needed.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class LintBaselineTests : IDisposable
{
    private const string Model = "FleetModel";
    private const string Categories = "fleet/table-needs-label";
    private string ModelDir => Path.Combine(_root, "Metadata", Model, Model);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-lint-baseline-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly string _pack;
    private readonly Dictionary<string, string?> _saved = new();

    public LintBaselineTests()
    {
        var store = Path.Combine(_root, "Metadata");
        var model = Path.Combine(store, Model, Model);
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxTable", "FmVehicle.xml"),
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name><Label>@Fleet:Vehicle</Label></AxTable>");
        File.WriteAllText(Path.Combine(model, "AxTable", "FmTrip.xml"),
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmTrip</Name></AxTable>");
        File.WriteAllText(Path.Combine(model, "AxClass", "FmCleanup.xml"),
            "<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmCleanup</Name><SourceCode>"
            + "<Declaration><![CDATA[public class FmCleanup\n{\n}]]></Declaration><Methods><Method><Name>purge</Name>"
            + "<Source><![CDATA[public void purge()\n{\n    FmVehicle v;\n    delete_from v;\n}]]></Source></Method></Methods>"
            + "</SourceCode></AxClass>");

        // The pack sits in the workspace's .d365fo/rules, two levels above the configured workspace folder.
        var rules = Path.Combine(_root, "repo", ".d365fo", "rules");
        Directory.CreateDirectory(rules);
        Directory.CreateDirectory(Path.Combine(_root, "repo", "src", "app"));
        _pack = Path.Combine(rules, "fleet.json");
        File.Copy(FixturePack(), _pack);

        _db = Path.Combine(_root, "index.sqlite");
        Set(D365FoSettings.ConfigDirKey, Path.Combine(_root, "config"));
        Set(D365FoProfiles.ProfileKey, null);
        Set("D365FO_INDEX_DB", _db);
        Set("D365FO_PACKAGES_PATH", null);
        Set("D365FO_WORKSPACE_PATH", Path.Combine(_root, "repo", "src", "app"));
        Set("D365FO_LINT_RULES_PATH", null);
        Set("D365FO_BRIDGE_ENABLED", "0");
        Set("D365FO_AUTO_REFRESH", "0");
        Set("D365FO_CUSTOM_PACKAGES_PATH", store);
        D365FoProfiles.FlagProfile = null;

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty(Model) with { IsCustom = true });
    }

    public void Dispose()
    {
        foreach (var (key, value) in _saved) Environment.SetEnvironmentVariable(key, value);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void A_run_against_its_own_baseline_reports_nothing_new_and_a_new_finding_is_listed()
    {
        var file = Path.Combine(_root, "baseline", "lint.json");
        var first = Data(RunCli("lint", "--category", Categories, "--write-baseline", file, "--output", "json"));
        Assert.Equal(1, first.GetProperty("totalFindings").GetInt32());
        Assert.Equal(file, first.GetProperty("baseline").GetProperty("written").GetString());
        Assert.Contains("d365fo-findings-baseline", File.ReadAllText(file));

        var same = Data(RunCli("lint", "--category", Categories, "--baseline", file, "--output", "json"));
        Assert.Equal(0, same.GetProperty("totalFindings").GetInt32());
        Assert.Equal(1, same.GetProperty("baseline").GetProperty("known").GetInt32());

        File.WriteAllText(Path.Combine(ModelDir, "AxTable", "FmCar.xml"),
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmCar</Name></AxTable>");
        var next = Data(RunCli("lint", "--category", Categories, "--baseline", file, "--output", "json"));
        Assert.Equal(1, next.GetProperty("totalFindings").GetInt32());
        var item = Assert.Single(next.GetProperty("sections")[0].GetProperty("items").EnumerateArray());
        Assert.Equal("FmCar", Target(item));
    }

    [Fact]
    public void A_fixed_finding_is_counted_as_not_found()
    {
        var file = Path.Combine(_root, "lint-baseline.json");
        RunCli("lint", "--category", Categories, "--write-baseline", file, "--output", "json");
        File.Delete(Path.Combine(ModelDir, "AxTable", "FmTrip.xml"));

        var data = Data(RunCli("lint", "--category", Categories, "--baseline", file, "--output", "json"));

        Assert.Equal(0, data.GetProperty("totalFindings").GetInt32());
        Assert.Equal(1, data.GetProperty("baseline").GetProperty("notFound").GetInt32());
    }

    [Fact]
    public void Sarif_output_is_filtered_by_the_baseline()
    {
        var file = Path.Combine(_root, "lint-baseline.json");
        RunCli("lint", "--category", Categories, "--write-baseline", file, "--output", "json");

        var sarif = JsonDocument.Parse(RunCli("lint", "--category", Categories, "--baseline", file, "--format", "sarif")).RootElement;

        Assert.Empty(sarif.GetProperty("runs")[0].GetProperty("results").EnumerateArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ \"rules\": [] }")]
    [InlineData("{ \"kind\": \"d365fo-findings-baseline\", \"tool\": \"bp check\", \"findings\": [] }")]
    public void A_baseline_that_cannot_be_read_is_refused_not_taken_as_empty(string? content)
    {
        var file = Path.Combine(_root, "bad-baseline.json");
        if (content is not null) File.WriteAllText(file, content);

        var answer = JsonDocument.Parse(RunCli("lint", "--category", Categories, "--baseline", file, "--output", "json")).RootElement;

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", answer.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("--baseline", answer.GetProperty("error").GetProperty("message").GetString());
    }

    private static JsonElement Data(string output)
    {
        var root = JsonDocument.Parse(output).RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean(), output);
        return root.GetProperty("data");
    }

    private static string? Target(JsonElement item)
        => (item.TryGetProperty("target", out var t) ? t : item.GetProperty("targetName")).GetString();

    private static string FixturePack()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "Samples", "RulePacks", "fleet.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("tests/Samples/RulePacks/fleet.json not found above the test output folder.");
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
}
