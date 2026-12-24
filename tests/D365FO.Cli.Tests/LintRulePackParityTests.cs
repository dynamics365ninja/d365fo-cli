using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Mcp;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// Team rule packs through both faces of <c>lint</c>: the CLI and the MCP tool load the same
/// packs, report the same findings under the rule id with the pack file, list the same rules,
/// refuse the same bad pack, and SARIF output carries the pack rules.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class LintRulePackParityTests : IDisposable
{
    private const string Model = "FleetModel";
    private const string Categories = "fleet/table-needs-label,fleet/vehicle-delete-from";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-lint-packs-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly string _pack;
    private readonly Dictionary<string, string?> _saved = new();

    public LintRulePackParityTests()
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
    public void Cli_and_mcp_report_the_same_pack_findings_with_rule_id_and_pack_file()
    {
        var cli = JsonDocument.Parse(RunCli("lint", "--category", Categories, "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Lint(Categories.Split(',')), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
            var sections = answer.GetProperty("data").GetProperty("sections").EnumerateArray()
                .ToDictionary(s => s.GetProperty("category").GetString()!);
            var label = sections["fleet/table-needs-label"];
            Assert.Equal(_pack, label.GetProperty("pack").GetString());
            Assert.Equal("warning", label.GetProperty("severity").GetString());
            Assert.Equal("FmTrip", Target(Assert.Single(label.GetProperty("items").EnumerateArray())));
            var delete = sections["fleet/vehicle-delete-from"];
            Assert.Equal("error", delete.GetProperty("severity").GetString());
            Assert.Equal("FmCleanup::purge", Target(Assert.Single(delete.GetProperty("items").EnumerateArray())));
        }
    }

    [Fact]
    public void A_default_run_includes_the_pack_rules_after_the_built_in_ones()
    {
        var data = JsonSerializer.SerializeToElement(new ToolHandlers(new MetadataRepository(_db)).Lint(), D365Json.Options)
            .GetProperty("data");

        var categories = data.GetProperty("categories").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Equal(["fleet/table-needs-label", "fleet/vehicle-delete-from"], categories.TakeLast(2));
    }

    [Fact]
    public void Cli_and_mcp_list_the_same_rules_with_their_origin()
    {
        var cli = JsonDocument.Parse(RunCli("lint", "--list-rules", "--output", "json")).RootElement.GetProperty("data");
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Lint(listRules: true), D365Json.Options).GetProperty("data");

        Assert.Equal(cli.GetProperty("rules").ToString(), mcp.GetProperty("rules").ToString());
        Assert.Equal(_pack, Assert.Single(cli.GetProperty("packs").EnumerateArray()).GetString());
        var origins = cli.GetProperty("rules").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!, r => r.GetProperty("origin").GetString());
        Assert.Equal("built-in", origins["today-usage"]);
        Assert.Equal(_pack, origins["fleet/vehicle-delete-from"]);
    }

    [Fact]
    public void List_rules_refuses_an_option_it_would_ignore()
    {
        var answer = JsonDocument.Parse(RunCli("lint", "--list-rules", "--model", Model, "--output", "json")).RootElement;

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", answer.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("--model", answer.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void A_bad_pack_is_refused_by_both_naming_the_file_not_skipped()
    {
        File.WriteAllText(_pack, "{ \"rules\": [ { \"id\": \"fleet/x\", ");

        var cli = JsonDocument.Parse(RunCli("lint", "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(new ToolHandlers(new MetadataRepository(_db)).Lint(), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("BAD_INPUT", answer.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains(_pack, answer.GetProperty("error").GetProperty("message").GetString());
        }
    }

    [Fact]
    public void A_pack_named_in_the_setting_loads_as_well()
    {
        var extra = Path.Combine(_root, "extra.json");
        File.WriteAllText(extra, """
            { "rules": [ { "id": "audit/no-label", "severity": "warning", "message": "m", "fix": "f",
              "element": { "kind": "AxTable", "path": "Label", "condition": "forbidden" } } ] }
            """);
        Set("D365FO_LINT_RULES_PATH", extra);

        var result = new ToolHandlers(new MetadataRepository(_db)).Lint(["audit/no-label"]);

        Assert.True(result.Ok, result.Error?.Message);
        var section = JsonSerializer.SerializeToElement(result.Data, D365Json.Options).GetProperty("sections")[0];
        Assert.Equal("FmVehicle", Target(Assert.Single(section.GetProperty("items").EnumerateArray())));
    }

    [Fact]
    public void Sarif_output_carries_the_pack_rules_with_their_severity_and_pack()
    {
        var sarif = JsonDocument.Parse(RunCli("lint", "--category", Categories, "--format", "sarif")).RootElement;

        var run = sarif.GetProperty("runs")[0];
        var rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal(_pack, rules["fleet/vehicle-delete-from"].GetProperty("properties").GetProperty("pack").GetString());
        Assert.Equal("error", rules["fleet/vehicle-delete-from"].GetProperty("defaultConfiguration").GetProperty("level").GetString());
        var result = run.GetProperty("results").EnumerateArray().Single(r => r.GetProperty("ruleId").GetString() == "fleet/vehicle-delete-from");
        Assert.Equal("error", result.GetProperty("level").GetString());
        Assert.Equal(_pack, result.GetProperty("properties").GetProperty("pack").GetString());
    }

    [Fact]
    public void An_override_sets_the_severity_of_a_built_in_category_in_sections_and_sarif()
    {
        WriteOverrides("""{ "rule": "today-usage", "severity": "error" }""");

        var cli = JsonDocument.Parse(RunCli("lint", "--category", "today-usage", "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Lint(["today-usage"]), D365Json.Options);
        foreach (var answer in new[] { cli, mcp })
        {
            Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
            var section = answer.GetProperty("data").GetProperty("sections")[0];
            Assert.Equal("error", section.GetProperty("severity").GetString());
            Assert.Equal(Overrides, section.GetProperty("severitySetIn").GetString());
        }

        var rule = JsonDocument.Parse(RunCli("lint", "--category", "today-usage", "--format", "sarif")).RootElement
            .GetProperty("runs")[0].GetProperty("tool").GetProperty("driver").GetProperty("rules")[0];
        Assert.Equal("error", rule.GetProperty("defaultConfiguration").GetProperty("level").GetString());
        Assert.Equal(Overrides, rule.GetProperty("properties").GetProperty("severitySetIn").GetString());
    }

    [Fact]
    public void Cli_and_mcp_validate_run_the_pack_rules_and_the_overrides()
    {
        WriteOverrides("""{ "rule": "SEL001", "severity": "error" }""");
        const string code = "public void purge()\n{\n    FmVehicle v;\n    date d = today();\n    delete_from v;\n}";
        var file = Path.Combine(_root, "purge.xpp");
        File.WriteAllText(file, code);

        var cli = JsonDocument.Parse(RunCli("validate", "xpp", file, "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Validate("xpp", code, null, null), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
            var violations = answer.GetProperty("data").GetProperty("violations").EnumerateArray()
                .ToDictionary(v => v.GetProperty("rule").GetString()!, v => v.GetProperty("severity").GetString());
            Assert.Equal("error", violations["SEL001"]);
            Assert.Equal("error", violations["fleet/vehicle-delete-from"]);
            Assert.False(violations.ContainsKey("fleet/table-needs-label"));
        }
        Assert.Equal(2, cli.GetProperty("data").GetProperty("errors").GetInt32());
    }

    [Fact]
    public void Validate_refuses_a_bad_pack_as_lint_does()
    {
        File.WriteAllText(_pack, "{ \"rules\": [ { \"id\": \"fleet/x\", ");

        var cli = JsonDocument.Parse(RunCli("validate", "xpp", FixturePack(), "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Validate("xpp", "public void x() {}", null, null), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("BAD_INPUT", answer.GetProperty("error").GetProperty("code").GetString());
        }
    }

    private string Overrides => Path.Combine(_root, "repo", ".d365fo", "rules", "levels.json");

    private void WriteOverrides(params string[] entries)
        => File.WriteAllText(Overrides, $$"""{ "overrides": [ {{string.Join(", ", entries)}} ] }""");

    // The CLI names a finding's object `target`, the MCP tool `targetName` (both before rule packs).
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

    // A rule lowered to a note still lists its violation, so the verdict must not deny it.
    [Fact]
    public void A_rule_lowered_to_a_note_is_not_reported_as_no_violations()
    {
        File.Delete(_pack);
        WriteOverrides("""{ "rule": "SEL001", "severity": "note" }""");
        const string code = "public void stamp()\n{\n    date d = today();\n}";
        var file = Path.Combine(_root, "stamp.xpp");
        File.WriteAllText(file, code);

        var cli = JsonDocument.Parse(RunCli("validate", "xpp", file, "--output", "json")).RootElement;
        var mcp = JsonSerializer.SerializeToElement(
            new ToolHandlers(new MetadataRepository(_db)).Validate("xpp", code, null, null), D365Json.Options);

        foreach (var answer in new[] { cli, mcp })
        {
            var data = answer.GetProperty("data");
            Assert.Equal("note", Assert.Single(data.GetProperty("violations").EnumerateArray()).GetProperty("severity").GetString());
            Assert.Contains("Only notes", data.GetProperty("verdict").GetString());
        }
    }
}
