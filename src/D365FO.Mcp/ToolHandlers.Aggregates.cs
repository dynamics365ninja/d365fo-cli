using D365FO.Core;
using D365FO.Core.Scaffolding;

namespace D365FO.Mcp;

/// <summary>
/// <c>generate_object</c> with <c>objectType=aggregate-measurement</c> and <c>aggregate-dimension</c>:
/// the analytics objects KPIs and aggregate entities read, XML-only.
/// </summary>
public sealed partial class ToolHandlers
{
    public ToolResult<object> GenerateAggregateMeasurement(
        string name, string[]? measureGroups, string[]? measures, string[]? dimensions, string? label)
    {
        if (string.IsNullOrWhiteSpace(name)) return Required("name", "objectType=aggregate-measurement");
        if (measureGroups is not { Length: > 0 }) return Required("measureGroups", "objectType=aggregate-measurement");
        try
        {
            var dims = (dimensions ?? []).Select(AggregateScaffolder.ParseDimension).ToList();
            var doc = AggregateScaffolder.AggregateMeasurement(name,
                measureGroups.Select(AggregateScaffolder.ParseMeasureGroup).ToList(),
                (measures ?? []).Select(AggregateScaffolder.ParseMeasure).ToList(), dims, label);
            return ToolResult<object>.Success(new
            {
                name,
                kind = "AxAggregateMeasurement",
                xml = Aot(doc),
                unverifiedDimensions = dims.Select(d => d.DimensionName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            });
        }
        catch (ArgumentException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message); }
    }

    public ToolResult<object> GenerateAggregateDimension(string name, string? table, string[]? attributes, string? label)
    {
        if (string.IsNullOrWhiteSpace(name)) return Required("name", "objectType=aggregate-dimension");
        if (string.IsNullOrWhiteSpace(table)) return Required("table", "objectType=aggregate-dimension");
        if (attributes is not { Length: > 0 }) return Required("attributes", "objectType=aggregate-dimension");
        try
        {
            var doc = AggregateScaffolder.AggregateDimension(name, table!,
                attributes.Select(AggregateScaffolder.ParseAttribute).ToList(), label);
            return ToolResult<object>.Success(new { name, kind = "AxAggregateDimension", table, xml = Aot(doc) });
        }
        catch (ArgumentException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message); }
    }
}
