using System.Xml.Linq;
using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Team rule packs (<c>.d365fo/rules/*.json</c>): the loader, the two rule shapes and the
/// refusals. Teams kept their own checks as scripts beside the CLI, out of lint, SARIF and the
/// MCP tool. A pack that cannot be read must be refused, never skipped, because a skipped pack
/// reads as a clean result.
/// </summary>
public sealed class LintRulePackTests : IDisposable
{
    private static readonly string Fixture =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Samples", "RulePacks", "fleet.json"));

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-rule-packs-{Guid.NewGuid():N}");

    public LintRulePackTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void The_fixture_pack_loads_both_shapes_with_its_file_as_origin()
    {
        var packs = LintRulePacks.Load([Fixture]);

        Assert.Equal(["fleet/table-needs-label", "fleet/vehicle-delete-from"], packs.Rules.Select(r => r.Id));
        Assert.All(packs.Rules, r => Assert.Equal(Fixture, r.Pack));
        Assert.Equal("AxTable", packs.Find("fleet/table-needs-label")!.Element!.Folder);
        Assert.Equal("error", packs.Find("FLEET/vehicle-delete-from")!.Severity);
    }

    [Fact]
    public void An_element_rule_fires_on_the_object_that_breaks_it_and_stays_silent_on_the_rest()
    {
        var model = Model(("AxTable", "FmVehicle", Table("FmVehicle", "<Label>@Fleet:Vehicle</Label>")),
                          ("AxTable", "FmTrip", Table("FmTrip", "")));
        var rule = LintRulePacks.Load([Fixture]).Find("fleet/table-needs-label")!;

        var hit = Assert.Single(LintRulePacks.Run(rule, [("FleetModel", model)], null));

        Assert.Equal("FmTrip", hit.TargetName);
        Assert.Equal("FleetModel", hit.Model);
        Assert.Contains("Label is missing", hit.Detail);
        Assert.Contains("Set the table's Label property", hit.Detail);
    }

    [Fact]
    public void A_source_rule_needs_its_pattern_and_its_requires_in_the_same_method()
    {
        var model = Model(("AxClass", "FmCleanup", Class("FmCleanup",
            ("purgeVehicles", "public void purgeVehicles()\n{\n    FmVehicle v;\n    delete_from v;\n}"),
            ("purgeTrips", "public void purgeTrips()\n{\n    FmTrip t;\n    delete_from t;\n}"),
            ("noted", "public void noted()\n{\n    FmVehicle v;\n    // delete_from v; was the old way\n}"))));
        var rule = LintRulePacks.Load([Fixture]).Find("fleet/vehicle-delete-from")!;

        var hit = Assert.Single(LintRulePacks.Run(rule, [("FleetModel", model)], null));

        Assert.Equal("FmCleanup::purgeVehicles", hit.TargetName);
        Assert.Equal("FmCleanup", LintRules.ObjectOf(hit.TargetName));
    }

    [Theory]
    [InlineData("equals", "No", "<SaveDataPerCompany>No</SaveDataPerCompany>", null)]
    [InlineData("equals", "No", "<SaveDataPerCompany>Yes</SaveDataPerCompany>", "SaveDataPerCompany is 'Yes', expected 'No'")]
    [InlineData("equals", "No", "", "SaveDataPerCompany is not set, expected 'No'")]
    [InlineData("notEquals", "Yes", "<SaveDataPerCompany>yes</SaveDataPerCompany>", "SaveDataPerCompany is 'Yes'")]
    [InlineData("notEquals", "Yes", "", null)]
    [InlineData("forbidden", null, "<SaveDataPerCompany>No</SaveDataPerCompany>", "SaveDataPerCompany is present")]
    [InlineData("forbidden", null, "", null)]
    public void Each_element_condition_reads_an_absent_element_the_way_the_aot_does(
        string condition, string? value, string body, string? expected)
    {
        var check = new LintElementCheck("AxTable", "SaveDataPerCompany", ["SaveDataPerCompany"], condition, value);

        Assert.Equal(expected, LintRulePacks.ElementFact(XElement.Parse(Table("FmTrip", body)), check));
    }

    [Fact]
    public void A_wildcard_segment_matches_any_element_at_that_level()
    {
        var check = new LintElementCheck("AxTable", "Fields/*/ExtendedDataType", ["Fields", "*", "ExtendedDataType"], "required", null);
        var table = Table("FmTrip", "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>TripId</Name>"
            + "<ExtendedDataType>FmTripId</ExtendedDataType></AxTableField></Fields>");

        Assert.Null(LintRulePacks.ElementFact(XElement.Parse(table), check));
    }

    [Fact]
    public void A_pattern_that_runs_too_long_is_named_in_warnings_not_counted_clean()
    {
        var pack = Pack("slow.json", Rule("fleet/slow", """ "source": { "kind": "AxClass", "pattern": "^(a+)+$" } """));
        var model = Model(("AxClass", "FmSlow", Class("FmSlow", ("run", new string('a', 40) + "!"))));
        var warnings = new List<string>();

        var hits = LintRulePacks.Run(LintRulePacks.Load([pack]).Rules[0], [("FleetModel", model)], warnings);

        Assert.Empty(hits);
        var warning = Assert.Single(warnings);
        Assert.Contains("fleet/slow", warning);
        Assert.Contains("FmSlow::run", warning);
    }

    [Theory]
    [InlineData("today-usage/extra", "reserved")]
    [InlineData("d365fo/my-rule", "reserved")]
    [InlineData("table-no-index", "<team-prefix>/<name>")]
    [InlineData("Fleet/Upper", "<team-prefix>/<name>")]
    public void An_id_without_a_team_prefix_or_on_a_built_in_prefix_is_refused(string id, string reason)
    {
        var pack = Pack("ids.json", Rule(id, """ "element": { "kind": "AxTable", "path": "Label", "condition": "required" } """));

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([pack]));

        Assert.Equal(pack, ex.File);
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void The_same_id_in_two_packs_is_refused_naming_both_files()
    {
        var copy = Path.Combine(_root, "copy.json");
        File.Copy(Fixture, copy);

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([Fixture, copy]));

        Assert.Contains(copy, ex.Message);
        Assert.Contains(Fixture, ex.Message);
    }

    [Theory]
    [InlineData("{ \"rules\": [ { \"id\": ", "")]
    [InlineData("{ \"rules\": [], \"rulez\": [] }", "rulez")]
    [InlineData("{ }", "neither a \"rules\" nor an \"overrides\" array")]
    public void A_pack_that_is_not_valid_json_or_has_an_unknown_property_is_refused(string json, string reason)
    {
        var pack = Path.Combine(_root, "bad.json");
        File.WriteAllText(pack, json);

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([pack]));

        Assert.Equal(pack, ex.File);
        Assert.Contains(pack, ex.Message);
        Assert.Contains(reason, ex.Message);
    }

    [Theory]
    [InlineData(""" "source": { "kind": "AxClass", "pattern": "(unclosed" } """, "not a valid regular expression")]
    [InlineData(""" "source": { "kind": "AxNoSuchThing", "pattern": "x" } """, "not an AOT object type")]
    [InlineData(""" "element": { "kind": "AxTable", "path": "AxTable/Label", "condition": "required" } """, "drop the leading")]
    [InlineData(""" "element": { "kind": "AxTable", "path": "Label", "condition": "equals" } """, "\"element.value\" is required")]
    [InlineData(""" "element": { "kind": "AxTable", "path": "Label", "condition": "present" } """, "must be one of")]
    public void A_rule_the_engine_cannot_evaluate_is_refused_with_the_reason(string shape, string reason)
    {
        var pack = Pack("shape.json", Rule("fleet/shape", shape));

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([pack]));

        Assert.Contains("fleet/shape", ex.Message);
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void The_nearest_rules_folder_walking_up_is_found_and_a_farther_one_is_not()
    {
        var outer = Path.Combine(_root, ".d365fo", "rules");
        var inner = Path.Combine(_root, "repo", ".d365fo", "rules");
        var start = Path.Combine(_root, "repo", "Metadata", "FleetModel");
        Directory.CreateDirectory(outer);
        Directory.CreateDirectory(inner);
        Directory.CreateDirectory(start);
        File.Copy(Fixture, Path.Combine(outer, "outer.json"));
        File.Copy(Fixture, Path.Combine(inner, "inner.json"));

        var files = LintRulePacks.Discover([start], null);

        Assert.Equal([Path.Combine(inner, "inner.json")], files);
    }

    [Fact]
    public void A_configured_path_that_does_not_exist_is_refused_not_skipped()
    {
        var missing = Path.Combine(_root, "no-such-folder");

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Discover([], missing));

        Assert.Contains(LintRulePacks.SettingKey, ex.Message);
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public void Pack_rules_are_categories_after_the_built_in_ones_and_listed_with_their_origin()
    {
        var packs = LintRulePacks.Load([Fixture]);

        var run = LintRules.Resolve(null, out var unknown, packs);
        Assert.Empty(unknown);
        Assert.Equal([.. LintRules.All, "fleet/table-needs-label", "fleet/vehicle-delete-from"], run);

        LintRules.Resolve(["fleet/nope"], out unknown, packs);
        Assert.Equal(["fleet/nope"], unknown);

        var catalog = System.Text.Json.JsonSerializer.SerializeToElement(LintRules.Catalog(packs), D365Json.Options);
        Assert.Equal(LintRules.All.Count + 2, catalog.GetArrayLength());
        Assert.Equal("built-in", catalog[0].GetProperty("origin").GetString());
        Assert.Equal(Fixture, catalog[LintRules.All.Count].GetProperty("origin").GetString());
    }

    [Fact]
    public void Every_built_in_category_has_its_sarif_metadata()
        => Assert.All(LintRules.All, c => Assert.True(LintRules.Meta.ContainsKey(c), c));

    private string Model(params (string Folder, string Name, string Xml)[] files)
    {
        var dir = Path.Combine(_root, "Metadata", "FleetModel", "FleetModel");
        foreach (var (folder, name, xml) in files)
        {
            Directory.CreateDirectory(Path.Combine(dir, folder));
            File.WriteAllText(Path.Combine(dir, folder, name + ".xml"), xml);
        }
        return dir;
    }

    private string Pack(string name, string rule)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, $$"""{ "rules": [ {{rule}} ] }""");
        return path;
    }

    private static string Rule(string id, string shape)
        => $$"""{ "id": "{{id}}", "severity": "warning", "message": "m", "fix": "f", {{shape}} }""";

    private static string Table(string name, string body)
        => $"<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>{body}</AxTable>";

    private static string Class(string name, params (string Method, string Source)[] methods)
        => $"<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name><SourceCode>"
           + $"<Declaration><![CDATA[public class {name}\n{{\n}}]]></Declaration><Methods>"
           + string.Concat(methods.Select(m => $"<Method><Name>{m.Method}</Name><Source><![CDATA[{m.Source}]]></Source></Method>"))
           + "</Methods></SourceCode></AxClass>";
}
