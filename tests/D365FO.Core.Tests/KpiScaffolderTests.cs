using System.Xml.Linq;
using D365FO.Core.Eval;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate kpi</c>: the shape is the one FleetManagement ships (<c>FMRevenue</c>,
/// <c>FMRevenueExecutiveCurrentPrevious</c>).
/// </summary>
public class KpiScaffolderTests
{
    private static XElement Written(KpiSpec spec)
    {
        var doc = KpiScaffolder.Kpi(spec);
        ContractNamespaceApplier.Apply(doc);
        ContractOrderCanonicalizer.Apply(doc);
        return doc.Root!;
    }

    [Fact]
    public void A_goal_value_kpi_has_the_shipped_shape()
    {
        var root = Written(new KpiSpec("ConFmRevenue", "FMAggregateMeasurements", "FMRentalCharges", "TotalRevenue",
            GoalValue: "4000", Label: "@SYS79268", HelpText: "@SYS79268",
            Trends: [KpiScaffolder.ParseTrend("TransationDate:Month"), KpiScaffolder.ParseTrend("FMCustomerProflie:CustomerGroup:BottomTrend")]));

        Assert.Equal("AxKPI", root.Name.LocalName);
        Assert.Equal(
            ["Name", "HelpText", "Label", "Measurement", "Goal", "Trends", "Value"],
            root.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("4000", root.Element("Goal")!.Element("Value")!.Value);
        Assert.Null(root.Element("Goal")!.Element("GoalType"));
        Assert.NotNull(root.Element("Goal")!.Element("Ranges"));
        Assert.Equal("TotalRevenue", root.Element("Value")!.Element("Measure")!.Value);
        Assert.Equal("FMRentalCharges", root.Element("Value")!.Element("MeasureGroup")!.Value);

        var trends = root.Element("Trends")!.Elements("AxKPITrend").ToList();
        Assert.Equal("Month", trends[0].Element("Name")!.Value);
        Assert.Null(trends[0].Element("TrendType"));
        Assert.Equal("CustomerGroupBottomTrend", trends[1].Element("Name")!.Value);
        Assert.Equal("BottomTrend", trends[1].Element("TrendType")!.Value);
    }

    [Fact]
    public void A_goal_measure_kpi_writes_goal_type_thresholds_and_ranges()
    {
        var root = Written(new KpiSpec("ConFmRevenueYoY", "FMAggregateMeasurements", "FMRentalCharges", "TotalRevenue",
            GoalMeasure: "TotalRevenue", ThresholdType: "percentage", GoodThreshold: "80", BadThreshold: "50",
            ScoringPattern: "lessisbetter",
            Ranges: [KpiScaffolder.ParseRange("FMCustomerProflie:CustomerGroup=Executive Member"), KpiScaffolder.ParseRange("TransationDate:Year:0")],
            GoalRanges: [KpiScaffolder.ParseRange("TransationDate:Year:1")]));

        Assert.Equal("80", root.Element("GoodThreshold")!.Value);
        Assert.Equal("50", root.Element("BadThreshold")!.Value);
        Assert.Equal("Percentage", root.Element("ThresholdType")!.Value);
        Assert.Equal("LessIsBetter", root.Element("ScoringPattern")!.Value);

        var goal = root.Element("Goal")!;
        Assert.Equal("BasedOnMeasure", goal.Element("GoalType")!.Value);
        Assert.Equal("FMRentalCharges", goal.Element("MeasureGroup")!.Value);
        var goalRange = goal.Element("Ranges")!.Element("AxKPIRange")!;
        Assert.Equal("1", goalRange.Element("DefaultValue")!.Value);
        Assert.Null(goalRange.Element("FilterType"));

        var ranges = root.Element("Value")!.Element("Ranges")!.Elements("AxKPIRange").ToList();
        Assert.Equal("Executive Member", ranges[0].Element("DefaultValue")!.Value);
        Assert.Equal("Value", ranges[0].Element("FilterType")!.Value);
        Assert.Equal(["Name", "Attribute", "DefaultValue", "Dimension", "FilterType"], ranges[0].Elements().Select(e => e.Name.LocalName));
    }

    [Theory]
    [InlineData(null, null)]          // no goal
    [InlineData("4000", "TotalRevenue")] // two goals
    [InlineData("a lot", null)]       // not a number
    public void The_goal_is_one_number_or_one_measure(string? goalValue, string? goalMeasure)
    {
        Assert.Throws<ArgumentException>(() => KpiScaffolder.Kpi(new KpiSpec(
            "ConFmRevenue", "FMAggregateMeasurements", "FMRentalCharges", "TotalRevenue", GoalValue: goalValue, GoalMeasure: goalMeasure)));
    }

    [Fact]
    public void Enumerations_are_checked_against_the_contract()
    {
        Assert.Throws<ArgumentException>(() => KpiScaffolder.Kpi(new KpiSpec(
            "ConFmRevenue", "FMAggregateMeasurements", "FMRentalCharges", "TotalRevenue", GoalValue: "1", ScoringPattern: "HigherIsBetter")));
        Assert.Throws<ArgumentException>(() => KpiScaffolder.ParseTrend("TransationDate:Month:Sideways"));
    }

    [Theory]
    [InlineData("TransationDate")]
    [InlineData("TransationDate:Year:last")]
    [InlineData("FMCustomerProflie:CustomerGroup=")]
    public void Malformed_ranges_are_refused(string raw)
    {
        Assert.Throws<ArgumentException>(() => KpiScaffolder.ParseRange(raw));
    }

    /// <summary>The value is a Double in the metadata: "4,000" and "1,5" make the KPI unreadable.</summary>
    [Theory]
    [InlineData("4,000", null)]
    [InlineData("5-", null)]
    [InlineData("10", "1,5")]
    public void A_number_the_metadata_reader_cannot_parse_is_refused(string goal, string? goodThreshold)
        => Assert.Throws<ArgumentException>(() => KpiScaffolder.Kpi(
            new KpiSpec("K", "M", "G", "X", GoalValue: goal, GoodThreshold: goodThreshold)));
}
