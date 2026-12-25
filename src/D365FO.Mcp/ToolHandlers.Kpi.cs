using D365FO.Core;
using D365FO.Core.Scaffolding;

namespace D365FO.Mcp;

/// <summary><c>generate_object</c> with <c>objectType=kpi</c>: the <c>AxKPI</c> document, XML-only.</summary>
public sealed partial class ToolHandlers
{
    public ToolResult<object> GenerateKpi(
        string name, string? measurement, string? measureGroup, string? measure, string? goal, string? goalMeasure,
        string? goalMeasureGroup, string? label, string? helpText, string? scoringPattern, string? thresholdType,
        string? goodThreshold, string? badThreshold, string? refreshFrequency, string[]? ranges, string[]? goalRanges,
        string[]? trends)
    {
        if (string.IsNullOrWhiteSpace(name)) return Required("name", "objectType=kpi");
        if (string.IsNullOrWhiteSpace(measurement)) return Required("measurement", "objectType=kpi");
        if (string.IsNullOrWhiteSpace(measureGroup)) return Required("measureGroup", "objectType=kpi");
        if (string.IsNullOrWhiteSpace(measure)) return Required("measure", "objectType=kpi");
        try
        {
            var doc = KpiScaffolder.Kpi(new KpiSpec(
                name, measurement!, measureGroup!, measure!, goal, goalMeasure, goalMeasureGroup, label, helpText,
                scoringPattern, thresholdType, goodThreshold, badThreshold, refreshFrequency,
                (ranges ?? []).Select(KpiScaffolder.ParseRange).ToList(),
                (goalRanges ?? []).Select(KpiScaffolder.ParseRange).ToList(),
                (trends ?? []).Select(KpiScaffolder.ParseTrend).ToList()));
            return ToolResult<object>.Success(new
            {
                name,
                kind = "AxKPI",
                measurement,
                xml = Aot(doc),
                warnings = new[]
                {
                    $"The measurement '{measurement}', its measure groups, measures and dimension attributes are not indexed and were not verified. The build proves them.",
                },
            });
        }
        catch (ArgumentException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message); }
    }
}
