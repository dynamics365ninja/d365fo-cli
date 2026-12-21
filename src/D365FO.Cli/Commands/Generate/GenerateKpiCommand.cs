using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;

namespace D365FO.Cli.Commands.Generate;

/// <summary>Scaffolds an <c>AxKPI</c> over one measure of an aggregate measurement.</summary>
public sealed class GenerateKpiCommand : Command<GenerateKpiCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("KPI name.")]
        public string Name { get; init; } = "";

        [CommandOption("--measurement <NAME>")]
        [System.ComponentModel.Description("AxAggregateMeasurement the KPI reads. Required.")]
        public string? Measurement { get; init; }

        [CommandOption("--measure-group <NAME>")]
        [System.ComponentModel.Description("Measure group of the measurement that holds the value. Required.")]
        public string? MeasureGroup { get; init; }

        [CommandOption("--measure <NAME>")]
        [System.ComponentModel.Description("Measure the KPI shows. Required.")]
        public string? Measure { get; init; }

        [CommandOption("--goal <NUMBER>")]
        [System.ComponentModel.Description("Fixed goal value. Pass this or --goal-measure.")]
        public string? Goal { get; init; }

        [CommandOption("--goal-measure <NAME>")]
        [System.ComponentModel.Description("Measure the goal is read from (GoalType BasedOnMeasure). Pass this or --goal.")]
        public string? GoalMeasure { get; init; }

        [CommandOption("--goal-measure-group <NAME>")]
        [System.ComponentModel.Description("Measure group of --goal-measure. Defaults to --measure-group.")]
        public string? GoalMeasureGroup { get; init; }

        [CommandOption("--label <KEY>")]
        public string? Label { get; init; }

        [CommandOption("--help-text <KEY>")]
        public string? HelpText { get; init; }

        [CommandOption("--scoring-pattern <PATTERN>")]
        [System.ComponentModel.Description("MoreIsBetter (default), LessIsBetter or CloserToGoalIsBetter.")]
        public string? ScoringPattern { get; init; }

        [CommandOption("--threshold-type <TYPE>")]
        [System.ComponentModel.Description("Value or Percentage: how --good-threshold and --bad-threshold compare the value with the goal.")]
        public string? ThresholdType { get; init; }

        [CommandOption("--good-threshold <NUMBER>")]
        public string? GoodThreshold { get; init; }

        [CommandOption("--bad-threshold <NUMBER>")]
        public string? BadThreshold { get; init; }

        [CommandOption("--refresh-frequency <FREQUENCY>")]
        [System.ComponentModel.Description("AsFastAsPermissible, TenMinutes or TwentyFourHours.")]
        public string? RefreshFrequency { get; init; }

        [CommandOption("--range <SPEC>")]
        [System.ComponentModel.Description("Repeatable filter on the value: <Dimension>:<Attribute>=<value>, or <Dimension>:<Attribute>:<offset> for a period (0 current, 1 previous).")]
        public string[] Ranges { get; init; } = Array.Empty<string>();

        [CommandOption("--goal-range <SPEC>")]
        [System.ComponentModel.Description("Repeatable filter on the goal, same format as --range.")]
        public string[] GoalRanges { get; init; } = Array.Empty<string>();

        [CommandOption("--trend <SPEC>")]
        [System.ComponentModel.Description("Repeatable trend: <Dimension>:<Attribute>[[:TopTrend|BottomTrend|TimeTrend]]. Example: --trend TransationDate:Month")]
        public string[] Trends { get; init; } = Array.Empty<string>();
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        XDocument doc;
        try
        {
            doc = KpiScaffolder.Kpi(new KpiSpec(
                settings.Name, settings.Measurement!, settings.MeasureGroup!, settings.Measure!,
                settings.Goal, settings.GoalMeasure, settings.GoalMeasureGroup, settings.Label, settings.HelpText,
                settings.ScoringPattern, settings.ThresholdType, settings.GoodThreshold, settings.BadThreshold,
                settings.RefreshFrequency,
                settings.Ranges.Select(KpiScaffolder.ParseRange).ToList(),
                settings.GoalRanges.Select(KpiScaffolder.ParseRange).ToList(),
                settings.Trends.Select(KpiScaffolder.ParseTrend).ToList()));
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                "A KPI reads one measure of an existing AxAggregateMeasurement and scores it against a goal value or a goal measure."));
        }

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.Kpi, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        try
        {
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxKPI",
                name = settings.Name,
                measurement = settings.Measurement,
                value = $"{settings.MeasureGroup}.{settings.Measure}",
                goal = settings.GoalMeasure is null ? settings.Goal : $"{settings.GoalMeasureGroup ?? settings.MeasureGroup}.{settings.GoalMeasure}",
                trends = settings.Trends.Length,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            }, new[]
            {
                $"The measurement '{settings.Measurement}', its measure groups, measures and dimension attributes are not in the index and were not verified. "
                + "The build is what proves them. Run `d365fo build` before showing the KPI on a tile.",
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}
