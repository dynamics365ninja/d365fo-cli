using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;

namespace D365FO.Cli.Commands.Generate;

/// <summary>Scaffolds an <c>AxAggregateDimension</c>: the attributes a measure can be sliced by.</summary>
public sealed class GenerateAggregateDimensionCommand : Command<GenerateAggregateDimensionCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Aggregate dimension name.")]
        public string Name { get; init; } = "";

        [CommandOption("--table <NAME>")]
        [System.ComponentModel.Description("Table or view the dimension reads. Required.")]
        public string? Table { get; init; }

        [CommandOption("--attribute <SPEC>")]
        [System.ComponentModel.Description("Repeatable attribute: <Field>, or <Name>:<Field>, with :key on the key attribute (the first one when none is marked). Example: --attribute CustomerID:CustomerAccountNo:key")]
        public string[] Attributes { get; init; } = Array.Empty<string>();

        [CommandOption("--label <KEY>")]
        public string? Label { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        XDocument doc;
        try
        {
            doc = AggregateScaffolder.AggregateDimension(settings.Name, settings.Table!,
                settings.Attributes.Select(AggregateScaffolder.ParseAttribute).ToList(), settings.Label);
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                "An aggregate dimension reads a table or view: --table, and at least one --attribute <Name>:<Field>[:key]."));
        }

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.AggregateDimension, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        try
        {
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc, requiredSymbols: new[] { settings.Table! });
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxAggregateDimension",
                name = settings.Name,
                table = settings.Table,
                attributes = settings.Attributes.Length,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            }, new[]
            {
                $"The fields of '{settings.Table}' behind the attributes were not checked against the index. The build proves them.",
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>Scaffolds an <c>AxAggregateMeasurement</c>: measure groups, their measures and the dimensions they join.</summary>
public sealed class GenerateAggregateMeasurementCommand : Command<GenerateAggregateMeasurementCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Aggregate measurement name.")]
        public string Name { get; init; } = "";

        [CommandOption("--measure-group <SPEC>")]
        [System.ComponentModel.Description("Repeatable measure group: <Group>:<Table>. At least one.")]
        public string[] MeasureGroups { get; init; } = Array.Empty<string>();

        [CommandOption("--measure <SPEC>")]
        [System.ComponentModel.Description("Repeatable measure: <Group>:<Measure>:<Field>[[:<Aggregate>]]. Aggregate is Count when left out, or Sum, Min, Max, DistinctCount, AverageOfChildren, …")]
        public string[] Measures { get; init; } = Array.Empty<string>();

        [CommandOption("--dimension <SPEC>")]
        [System.ComponentModel.Description("Repeatable dimension: <Group>:<Dimension>:<AggregateDimension>:<Attribute>:<DimensionField>=<GroupField>. Example: --dimension FmRentals:Customer:FMCustomerProfile:CustomerID:CustomerAccountNo=Customer")]
        public string[] Dimensions { get; init; } = Array.Empty<string>();

        [CommandOption("--label <KEY>")]
        public string? Label { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        XDocument doc;
        List<MeasureGroupSpec> groups;
        List<MeasureDimensionSpec> dimensions;
        try
        {
            groups = settings.MeasureGroups.Select(AggregateScaffolder.ParseMeasureGroup).ToList();
            dimensions = settings.Dimensions.Select(AggregateScaffolder.ParseDimension).ToList();
            doc = AggregateScaffolder.AggregateMeasurement(settings.Name, groups,
                settings.Measures.Select(AggregateScaffolder.ParseMeasure).ToList(), dimensions, settings.Label);
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                "An aggregate measurement has at least one --measure-group <Group>:<Table>, each with at least one --measure."));
        }

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.AggregateMeasurement, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        try
        {
            // The group tables are AOT objects the index knows. The aggregate dimensions are not
            // indexed, so they are reported as unverified rather than pretended checked.
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc,
                requiredSymbols: groups.Select(g => g.Table).Distinct(StringComparer.OrdinalIgnoreCase));
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            var unverified = dimensions.Select(d => d.DimensionName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxAggregateMeasurement",
                name = settings.Name,
                measureGroups = groups.Count,
                measures = settings.Measures.Length,
                dimensions = dimensions.Count,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            }, unverified.Count == 0 ? Array.Empty<string>() : new[]
            {
                $"The aggregate dimensions {string.Join(", ", unverified)}, their attributes and the joined fields are not in the index and were not verified. "
                + "The build proves them.",
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}
