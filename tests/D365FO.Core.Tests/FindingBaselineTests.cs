using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>The baseline that lets a run report only new findings: matching, counting and the file.</summary>
public sealed class FindingBaselineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-baseline-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static BaselineFinding F(string rule, string target, string? detail) => new(rule, target, detail);

    [Fact]
    public void A_finding_that_moved_down_the_file_is_still_known()
    {
        var baseline = FindingBaseline.Of("lint", [F("jobject-add-anytype", "FmVehicleJson::toJson", "line 4: conPeek(…) passed to JObject.Add")]);

        var (fresh, known) = baseline.Split([F("jobject-add-anytype", "FmVehicleJson::toJson", "line 12: conPeek(…) passed to JObject.Add")], f => f);

        Assert.Empty(fresh);
        Assert.Equal(1, known);
    }

    [Fact]
    public void Matching_counts_so_a_second_identical_finding_is_new()
    {
        var baseline = FindingBaseline.Of("lint", [F("today-usage", "FmRental::post", null)]);
        var run = new[] { F("today-usage", "FmRental::post", null), F("today-usage", "FmRental::post", null), F("today-usage", "FmRental::close", null) };

        var (fresh, known) = baseline.Split(run, f => f);

        Assert.Equal(1, known);
        Assert.Equal(["FmRental::post", "FmRental::close"], fresh.Select(f => f.Target));
    }

    [Fact]
    public void Rule_and_text_are_part_of_the_match_and_case_is_not()
    {
        var baseline = FindingBaseline.Of("lint", [F("label-is-text", "FmVehicle", "Label is the text 'Vehicles'")]);

        Assert.Equal(1, baseline.Split([F("label-is-text", "fmvehicle", "label is the text 'vehicles'")], f => f).Known);
        Assert.Equal(0, baseline.Split([F("label-is-text", "FmVehicle", "Label is the text 'Cars'")], f => f).Known);
        Assert.Equal(0, baseline.Split([F("string-without-edt", "FmVehicle", "Label is the text 'Vehicles'")], f => f).Known);
    }

    [Fact]
    public void Findings_the_run_no_longer_has_are_counted()
    {
        var baseline = FindingBaseline.Of("lint", [F("a", "X", null), F("b", "Y", null)]);

        Assert.Equal(1, baseline.Unmatched([F("a", "X", null)], f => f));
    }

    [Fact]
    public void Save_and_load_round_trip_and_the_tool_must_match()
    {
        var path = Path.Combine(_dir, "nested", "baseline.json");
        FindingBaseline.Of("bp check", [F("BPErrorLabelIsText", "dynamics://Table/FmVehicle", "Property 'Label'")]).Save(path);

        var (loaded, error) = FindingBaseline.Load(path, "bp check");
        Assert.Null(error);
        Assert.Equal(1, loaded!.Findings.Count);
        Assert.Equal("dynamics://Table/FmVehicle", loaded.Findings[0].Target);

        var (wrong, why) = FindingBaseline.Load(path, "lint");
        Assert.Null(wrong);
        Assert.Contains("`bp check`", why);
    }

    [Fact]
    public void A_missing_or_foreign_file_is_an_error_not_an_empty_baseline()
    {
        Directory.CreateDirectory(_dir);
        var other = Path.Combine(_dir, "other.json");
        File.WriteAllText(other, "{ \"rules\": [] }");

        Assert.Null(FindingBaseline.Load(Path.Combine(_dir, "none.json"), "lint").Baseline);
        Assert.Contains("not a findings baseline", FindingBaseline.Load(other, "lint").Error);
    }
}
