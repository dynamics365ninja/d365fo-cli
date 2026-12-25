using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A pack's <c>overrides</c> set the severity of built-in rules (lint categories and
/// <c>validate xpp</c> rule ids), and <c>validate xpp</c> runs the pack rules that fit the
/// document it is given. Before, a team could only add rules: a built-in rule it treats as an
/// error stayed a warning, and the rules it added ran in lint but never in validate.
/// </summary>
public sealed class LintRulePackOverrideTests : IDisposable
{
    private static readonly string Fixture =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Samples", "RulePacks", "fleet.json"));

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-pack-overrides-{Guid.NewGuid():N}");

    public LintRulePackOverrideTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void An_override_changes_the_level_of_a_built_in_category_and_the_catalog_names_the_pack()
    {
        var pack = Pack("levels.json", """{ "rule": "today-usage", "severity": "error" }""", """{ "rule": "DO-INSERT-UPDATE", "severity": "note" }""");
        var packs = LintRulePacks.Load([pack]);

        Assert.Equal("error", LintRules.Level("today-usage", packs));
        Assert.Equal("note", LintRules.Level("do-insert-update", packs));
        Assert.Equal(LintRules.Meta["table-no-index"].Level, LintRules.Level("table-no-index", packs));

        var catalog = JsonSerializer.SerializeToElement(LintRules.Catalog(packs)).EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal("error", catalog["today-usage"].GetProperty("severity").GetString());
        Assert.Equal(pack, catalog["today-usage"].GetProperty("severitySetIn").GetString());
        Assert.Equal(LintRules.Meta["today-usage"].Level, catalog["today-usage"].GetProperty("defaultSeverity").GetString());
        Assert.Equal(JsonValueKind.Null, catalog["table-no-index"].GetProperty("severitySetIn").ValueKind);
    }

    [Fact]
    public void A_pack_with_only_overrides_loads()
    {
        var packs = LintRulePacks.Load([Pack("only.json", """{ "rule": "SEL001", "severity": "error" }""")]);

        Assert.Empty(packs.Rules);
        Assert.Equal("SEL001", Assert.Single(packs.Overrides).Rule);
    }

    [Theory]
    [InlineData("""{ "rule": "fleet/table-needs-label", "severity": "error" }""", "built-in lint category")]
    [InlineData("""{ "rule": "no-such-rule", "severity": "error" }""", "built-in lint category")]
    [InlineData("""{ "rule": "today-usage", "severity": "fatal" }""", "\"note\", \"warning\" or \"error\"")]
    [InlineData("""{ "rule": "today-usage" }""", "\"note\", \"warning\" or \"error\"")]
    public void An_override_of_an_unknown_rule_or_with_an_unknown_severity_is_refused(string entry, string reason)
    {
        var pack = Pack("bad.json", entry);

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([pack]));

        Assert.Equal(pack, ex.File);
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void Two_packs_that_set_the_same_rule_are_refused_naming_both_files()
    {
        var first = Pack("first.json", """{ "rule": "today-usage", "severity": "error" }""");
        var second = Pack("second.json", """{ "rule": "Today-Usage", "severity": "note" }""");

        var ex = Assert.Throws<LintRulePackException>(() => LintRulePacks.Load([first, second]));

        Assert.Contains(first, ex.Message);
        Assert.Contains(second, ex.Message);
    }

    [Fact]
    public void An_override_changes_the_severity_of_a_validator_rule()
    {
        const string code = "public void stamp()\n{\n    date d = today();\n}";
        var builtIn = Assert.Single(XppValidator.Validate(code), v => v.Rule == "SEL001");
        Assert.Equal("warning", builtIn.Severity);

        var packs = LintRulePacks.Load([Pack("sel.json", """{ "rule": "sel001", "severity": "error" }""")]);
        var applied = XppPackRules.Apply(XppValidator.Validate(code), code, packs);

        Assert.Equal("error", Assert.Single(applied, v => v.Rule == "SEL001").Severity);
    }

    [Fact]
    public void Validate_runs_the_element_rules_of_the_document_kind()
    {
        var packs = LintRulePacks.Load([Fixture]);
        const string trip = "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmTrip</Name></AxTable>";
        const string vehicle = "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name><Label>@Fleet:Vehicle</Label></AxTable>";

        var hit = Assert.Single(XppPackRules.Apply([], trip, packs));
        Assert.Equal("fleet/table-needs-label", hit.Rule);
        Assert.Equal("warning", hit.Severity);
        Assert.StartsWith("FmTrip: ", hit.Excerpt);
        Assert.Contains("Label is missing", hit.Excerpt);
        Assert.Equal("Set the table's Label property to a label id.", hit.Fix);

        Assert.Empty(XppPackRules.Apply([], vehicle, packs));
    }

    [Fact]
    public void Validate_runs_the_source_rules_of_the_document_kind_on_each_method_with_its_line()
    {
        var packs = LintRulePacks.Load([Fixture]);
        var cleanup = "<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">\n<Name>FmCleanup</Name>\n<SourceCode>\n<Methods>\n"
            + "<Method>\n<Name>purgeTrips</Name>\n<Source><![CDATA[public void purgeTrips()\n{\n    FmTrip t;\n    delete_from t;\n}]]></Source>\n</Method>\n"
            + "<Method>\n<Name>purge</Name>\n<Source><![CDATA[public void purge()\n{\n    FmVehicle v;\n    delete_from v;\n}]]></Source>\n</Method>\n"
            + "</Methods>\n</SourceCode>\n</AxClass>";

        var hit = Assert.Single(XppPackRules.Apply([], cleanup, packs));

        Assert.Equal("fleet/vehicle-delete-from", hit.Rule);
        Assert.Equal("error", hit.Severity);
        Assert.StartsWith("FmCleanup::purge: ", hit.Excerpt);
        Assert.Equal(15, hit.Line);
    }

    [Fact]
    public void Plain_xpp_is_checked_by_the_class_source_rules_and_by_no_element_rule()
    {
        var packs = LintRulePacks.Load([Fixture]);

        var hit = Assert.Single(XppPackRules.Apply([], "public void purge()\n{\n    FmVehicle v;\n    delete_from v;\n}", packs));
        Assert.Equal("fleet/vehicle-delete-from", hit.Rule);
        Assert.Null(hit.Line);

        Assert.Empty(XppPackRules.Apply([], "public void purge()\n{\n    // delete_from FmVehicle was the old way\n}", packs));
    }

    [Fact]
    public void A_document_of_another_kind_is_not_checked_by_the_rules_of_a_kind_it_is_not()
    {
        var packs = LintRulePacks.Load([Fixture]);
        const string form = "<AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleForm</Name></AxForm>";

        Assert.Empty(XppPackRules.Apply([], form, packs));
    }

    private string Pack(string name, params string[] overrides)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, $$"""{ "overrides": [ {{string.Join(", ", overrides)}} ] }""");
        return path;
    }
}
