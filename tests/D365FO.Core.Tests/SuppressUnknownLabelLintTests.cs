using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --category suppress-unknown-label</c>: a method-level
/// <c>[SuppressBPWarning('BPErrorUnknownLabel', …)]</c> hides every unknown label of the method,
/// so a label of the method's own model that was never created builds clean and users see the raw
/// label id. A method whose labels all come from another package and resolve is the use the
/// attribute is meant for (xppbp cannot read that package) and stays silent.
/// </summary>
public sealed class SuppressUnknownLabelLintTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-label-lint-{Guid.NewGuid():N}", "Fleet", "Fleet");

    // The index in these tests: Fleet:VehicleId and @SYS1234 exist, nothing else.
    private static bool Exists(string? file, string key)
        => (file, key) is ("Fleet", "VehicleId") or (null, "@SYS1234");

    public SuppressUnknownLabelLintTests()
    {
        Directory.CreateDirectory(Path.Combine(_model, "AxClass"));
        Directory.CreateDirectory(Path.Combine(_model, "AxLabelFile"));
        File.WriteAllText(Path.Combine(_model, "AxLabelFile", "Fleet_en-US.xml"), "<AxLabelFile />");
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_model))!, recursive: true); } catch { }
    }

    [Fact]
    public void A_method_suppression_that_hides_a_missing_own_label_is_reported_with_each_label_sorted()
    {
        WriteClass("FleetVehicleCheck", ("check",
            "[SuppressBPWarning('BPErrorUnknownLabel', 'Label of another model')]\npublic boolean check()\n{\n"
            + "    warning(\"@Fleet:VehicleId\");\n    warning(\"@Fleet:VehicleMissing\");\n    warning(\"@Other:TripId\");\n    return checkFailed(\"@SYS1234\");\n}"));

        var hit = Assert.Single(Run());

        Assert.Equal("FleetVehicleCheck::check", hit.TargetName);
        Assert.Contains("Do not resolve in the index: @Fleet:VehicleMissing, @Other:TripId.", hit.Detail);
        Assert.Contains("Of the model's own label file, which the build can check: @Fleet:VehicleId.", hit.Detail);
        Assert.Contains("Of another label file, which the suppression is meant for: @SYS1234.", hit.Detail);
        Assert.Contains("Create the missing label", hit.Detail);
    }

    [Fact]
    public void An_unused_strfmt_argument_suppression_counts_too()
    {
        WriteClass("FleetTripInfo", ("info",
            "[SuppressBPWarning(\"BPUnusedStrFmtArgument\", \"\")]\npublic void info(str _id)\n{\n    info(strFmt(\"@Fleet:VehicleId\", _id));\n}"));

        var hit = Assert.Single(Run());

        Assert.StartsWith("[SuppressBPWarning('BPUnusedStrFmtArgument', …)]", hit.Detail);
        Assert.Contains("Remove the attribute", hit.Detail);
    }

    [Fact]
    public void A_suppression_for_labels_of_another_package_that_resolve_is_silent()
    {
        // The intended use: xppbp cannot read the other package's label file.
        WriteClass("FleetFeature",
            ("label", "[SuppressBPWarning('BPErrorUnknownLabel', 'Label of another package')]\npublic str label()\n{\n    return \"@SYS1234\";\n}"),
            ("summary", "[SuppressBPWarning('BPErrorUnknownLabel', 'Nothing to hide')]\npublic str summary()\n{\n    return '';\n}"));

        Assert.Empty(Run());
    }

    [Fact]
    public void Other_suppressions_and_one_in_a_comment_or_the_body_are_not_reported()
    {
        WriteClass("FleetQuiet",
            ("a", "[SuppressBPWarning('BPParameterNotUsed', 'Interface')]\npublic void a(str _x)\n{\n    info(\"@Fleet:Missing\");\n}"),
            ("b", "// [SuppressBPWarning('BPErrorUnknownLabel', 'old')]\npublic void b()\n{\n}"),
            ("c", "public void c()\n{\n    str s = \"[SuppressBPWarning('BPErrorUnknownLabel', '')]\";\n}"));

        Assert.Empty(Run());
    }

    [Fact]
    public void The_attributes_own_arguments_and_commented_labels_are_not_labels_of_the_method()
    {
        var labels = AotFileLint.LabelsIn(
            "[SuppressBPWarning('BPErrorUnknownLabel', '@Other:Justification')]\npublic void m()\n{\n    // info(\"@Fleet:Old\");\n    info(\"@Fleet:VehicleId\");\n}");

        Assert.Equal(["@Fleet:VehicleId"], labels);
    }

    [Fact]
    public void The_category_is_in_the_shared_rule_table()
        => Assert.Contains(AotFileLint.SuppressUnknownLabel, LintRules.All);

    private IReadOnlyList<D365FO.Core.Index.LintHit> Run()
        => AotFileLint.SuppressedUnknownLabels([("Fleet", _model)], Exists);

    private void WriteClass(string name, params (string Name, string Source)[] methods)
    {
        var methodXml = string.Concat(methods.Select(m =>
            $"<Method><Name>{m.Name}</Name><Source><![CDATA[{m.Source}]]></Source></Method>"));
        File.WriteAllText(Path.Combine(_model, "AxClass", name + ".xml"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[class {name}\n{{\n}}]]></Declaration><Methods>{methodXml}</Methods></SourceCode></AxClass>");
    }
}
