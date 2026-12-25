using System.Globalization;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>A filter on the KPI's value or goal: one attribute of a dimension of the measurement.</summary>
/// <param name="Dimension">Dimension of the aggregate measurement (<c>TransationDate</c>, <c>FMCustomerProflie</c>).</param>
/// <param name="Attribute">Attribute of that dimension (<c>Year</c>, <c>CustomerGroup</c>).</param>
/// <param name="DefaultValue">The value to filter on, or the period offset for a time attribute.</param>
/// <param name="IsValue">True when <paramref name="DefaultValue"/> is a value (FilterType=Value), false for a period offset.</param>
public sealed record KpiRangeSpec(string Dimension, string Attribute, string? DefaultValue, bool IsValue);

/// <summary>A trend the KPI tile can show: one attribute of a dimension, as a top, bottom or time trend.</summary>
public sealed record KpiTrendSpec(string Dimension, string Attribute, string? TrendType);

/// <summary>What a KPI scores and how, as <see cref="KpiScaffolder.Kpi"/> takes it.</summary>
public sealed record KpiSpec(
    string Name,
    string Measurement,
    string MeasureGroup,
    string Measure,
    string? GoalValue = null,
    string? GoalMeasure = null,
    string? GoalMeasureGroup = null,
    string? Label = null,
    string? HelpText = null,
    string? ScoringPattern = null,
    string? ThresholdType = null,
    string? GoodThreshold = null,
    string? BadThreshold = null,
    string? RefreshFrequency = null,
    IReadOnlyList<KpiRangeSpec>? Ranges = null,
    IReadOnlyList<KpiRangeSpec>? GoalRanges = null,
    IReadOnlyList<KpiTrendSpec>? Trends = null);

/// <summary>
/// Scaffolds an <c>AxKPI</c>: a value read from one measure of an aggregate measurement, scored
/// against a goal that is either a number or another measure.
/// </summary>
/// <remarks>
/// The shape is the one the installation ships (FleetManagement <c>FMRevenue</c> and
/// <c>FMRevenueExecutiveCurrentPrevious</c>, Enterprise asset management
/// <c>EntAssetWorkOrderKPI</c>): scalar members in alphabetical order, then <c>Goal</c>,
/// <c>Trends</c> and <c>Value</c>, each collection written even when empty. A goal based on a value
/// leaves <c>GoalType</c> out, because <c>BasedOnValue</c> is what the reader assumes. The
/// enumerations are the ones the <c>AxKPI</c> contract declares.
/// </remarks>
public static class KpiScaffolder
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary><c>MoreLessOrCloserIsBetter</c>.</summary>
    public static readonly IReadOnlyList<string> ScoringPatterns = ["MoreIsBetter", "LessIsBetter", "CloserToGoalIsBetter"];

    /// <summary><c>ValuePercentage</c>.</summary>
    public static readonly IReadOnlyList<string> ThresholdTypes = ["Value", "Percentage"];

    /// <summary><c>TrendType</c>.</summary>
    public static readonly IReadOnlyList<string> TrendTypes = ["TimeTrend", "TopTrend", "BottomTrend"];

    /// <summary><c>TileRefreshFrequency</c>.</summary>
    public static readonly IReadOnlyList<string> RefreshFrequencies = ["AsFastAsPermissible", "TenMinutes", "TwentyFourHours"];

    /// <summary>
    /// Parses <c>&lt;Dimension&gt;:&lt;Attribute&gt;</c>, optionally followed by <c>=&lt;value&gt;</c> (a value
    /// filter) or <c>:&lt;offset&gt;</c> (a period: 0 the current one, 1 the one before).
    /// </summary>
    public static KpiRangeSpec ParseRange(string raw)
    {
        raw ??= "";
        var text = raw.Trim();
        var eq = text.IndexOf('=');
        if (eq > 0)
        {
            var value = text[(eq + 1)..].Trim();
            if (value.Length == 0) throw new ArgumentException($"Range '{raw}': the value after '=' is empty.");
            var (d, a) = DimensionAttribute(text[..eq], raw, "range", allowThird: false);
            return new KpiRangeSpec(d, a, value, IsValue: true);
        }
        var parts = Split(text, raw, "range");
        string? offset = null;
        if (parts.Length == 3)
        {
            offset = parts[2];
            if (!int.TryParse(offset, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException($"Range '{raw}': the period offset must be a whole number (0 the current period, 1 the one before).");
        }
        return new KpiRangeSpec(parts[0], parts[1], offset, IsValue: false);
    }

    /// <summary>Parses <c>&lt;Dimension&gt;:&lt;Attribute&gt;</c>, optionally followed by <c>:TopTrend</c>, <c>:BottomTrend</c> or <c>:TimeTrend</c>.</summary>
    public static KpiTrendSpec ParseTrend(string raw)
    {
        var parts = Split((raw ?? "").Trim(), raw ?? "", "trend");
        var type = parts.Length == 3 ? Canonical(parts[2], TrendTypes, $"Trend '{raw}': trend type") : null;
        return new KpiTrendSpec(parts[0], parts[1], type);
    }

    /// <summary>The <c>AxKPI</c> document for <paramref name="spec"/>.</summary>
    public static XDocument Kpi(KpiSpec spec)
    {
        Require(spec.Name, "KPI name");
        Require(spec.Measurement, "Measurement (the AxAggregateMeasurement the KPI reads)");
        Require(spec.MeasureGroup, "Measure group of the value");
        Require(spec.Measure, "Measure of the value");

        var hasGoalValue = !string.IsNullOrWhiteSpace(spec.GoalValue);
        var hasGoalMeasure = !string.IsNullOrWhiteSpace(spec.GoalMeasure);
        if (hasGoalValue == hasGoalMeasure)
            throw new ArgumentException("A KPI is scored against one goal: pass either a goal value or a goal measure.");
        if (hasGoalValue) Number(spec.GoalValue!, "Goal value");
        if (!string.IsNullOrWhiteSpace(spec.GoodThreshold)) Number(spec.GoodThreshold!, "Good threshold");
        if (!string.IsNullOrWhiteSpace(spec.BadThreshold)) Number(spec.BadThreshold!, "Bad threshold");

        var scoring = Optional(spec.ScoringPattern, ScoringPatterns, "Scoring pattern");
        var thresholdType = Optional(spec.ThresholdType, ThresholdTypes, "Threshold type");
        var refresh = Optional(spec.RefreshFrequency, RefreshFrequencies, "Refresh frequency");

        var root = new XElement("AxKPI",
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", spec.Name.Trim()));
        AddIf(root, "BadThreshold", spec.BadThreshold);
        AddIf(root, "GoodThreshold", spec.GoodThreshold);
        AddIf(root, "HelpText", spec.HelpText);
        AddIf(root, "Label", spec.Label);
        root.Add(new XElement("Measurement", spec.Measurement.Trim()));
        AddIf(root, "RefreshFrequency", refresh);
        // MoreIsBetter is the contract default; the shipped KPIs only spell out the others.
        if (scoring is not null and not "MoreIsBetter") root.Add(new XElement("ScoringPattern", scoring));
        AddIf(root, "ThresholdType", thresholdType);

        var goal = new XElement("Goal");
        if (hasGoalMeasure)
        {
            goal.Add(new XElement("GoalType", "BasedOnMeasure"),
                new XElement("Measure", spec.GoalMeasure!.Trim()),
                new XElement("MeasureGroup", (string.IsNullOrWhiteSpace(spec.GoalMeasureGroup) ? spec.MeasureGroup : spec.GoalMeasureGroup)!.Trim()));
        }
        else
        {
            goal.Add(new XElement("Value", spec.GoalValue!.Trim()));
        }
        goal.Add(Ranges(spec.GoalRanges, "goal"));
        root.Add(goal);

        var trends = new XElement("Trends");
        var trendNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in spec.Trends ?? [])
        {
            var name = t.TrendType is null or "TimeTrend" ? t.Attribute : t.Attribute + t.TrendType;
            if (!trendNames.Add(name))
                throw new ArgumentException($"Two trends would both be named '{name}'. Give each attribute and trend type once.");
            var trend = new XElement("AxKPITrend",
                new XElement("Name", name),
                new XElement("Attribute", t.Attribute),
                new XElement("Dimension", t.Dimension));
            // TimeTrend is the reader's default and is left out, as in the shipped files.
            if (t.TrendType is "TopTrend" or "BottomTrend") trend.Add(new XElement("TrendType", t.TrendType));
            trends.Add(trend);
        }
        root.Add(trends);

        root.Add(new XElement("Value",
            new XElement("Measure", spec.Measure.Trim()),
            new XElement("MeasureGroup", spec.MeasureGroup.Trim()),
            Ranges(spec.Ranges, "value")));
        return new XDocument(root);
    }

    private static XElement Ranges(IReadOnlyList<KpiRangeSpec>? ranges, string of)
    {
        var element = new XElement("Ranges");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in ranges ?? [])
        {
            if (!names.Add(r.Attribute))
                throw new ArgumentException($"The {of} filters attribute '{r.Attribute}' twice.");
            var range = new XElement("AxKPIRange",
                new XElement("Name", r.Attribute),
                new XElement("Attribute", r.Attribute));
            if (r.DefaultValue is not null) range.Add(new XElement("DefaultValue", r.DefaultValue));
            range.Add(new XElement("Dimension", r.Dimension));
            if (r.IsValue) range.Add(new XElement("FilterType", "Value"));
            element.Add(range);
        }
        return element;
    }

    private static (string Dimension, string Attribute) DimensionAttribute(string text, string raw, string what, bool allowThird)
    {
        var parts = Split(text, raw, what);
        if (!allowThird && parts.Length != 2)
            throw new ArgumentException($"Invalid {what} '{raw}'. Expected <Dimension>:<Attribute>=<value>.");
        return (parts[0], parts[1]);
    }

    private static string[] Split(string text, string raw, string what)
    {
        var parts = text.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0))
            throw new ArgumentException($"Invalid {what} '{raw}'. Expected <Dimension>:<Attribute>, for example TransationDate:Month.");
        return parts;
    }

    private static string? Optional(string? value, IReadOnlyList<string> allowed, string what)
        => string.IsNullOrWhiteSpace(value) ? null : Canonical(value.Trim(), allowed, what);

    private static string Canonical(string value, IReadOnlyList<string> allowed, string what)
        => allowed.FirstOrDefault(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase))
           ?? throw new ArgumentException($"{what} '{value}' is not one of {string.Join(", ", allowed)}.");

    private static void Number(string value, string what)
    {
        // The text is written as given into a Double member, so it has to be a form the metadata
        // reader takes: with thousands separators or a decimal comma the whole KPI is unreadable.
        if (!decimal.TryParse(value.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException($"{what} '{value}' is not a number. Write it with a decimal point and no thousands separator, for example 4000 or 1.5.");
    }

    private static void Require(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{what} is required.");
    }

    private static void AddIf(XElement root, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) root.Add(new XElement(name, value.Trim()));
    }
}
