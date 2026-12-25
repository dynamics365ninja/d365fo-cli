using D365FO.Core;
using D365FO.Core.Knowledge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>
/// <c>d365fo modify add-bp-suppression</c> — add a suppression to a custom model's
/// <c>AxIgnoreDiagnosticList/&lt;Model&gt;_BPSuppressions.xml</c>, creating the file when it has none.
/// </summary>
public sealed class ModifyAddBpSuppressionCommand : Command<ModifyAddBpSuppressionCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<MODEL>")]
        [System.ComponentModel.Description("Custom model whose code raised the finding. Its suppressions file is written.")]
        public string Model { get; init; } = "";

        [CommandArgument(1, "<MONIKER>")]
        [System.ComponentModel.Description("Rule to suppress, exactly as xppbp names it. Refused when the BP moniker catalog does not know it.")]
        public string Moniker { get; init; } = "";

        [CommandOption("--path <URI>")]
        [System.ComponentModel.Description("dynamics:// URI of the element the rule fired on, e.g. dynamics://Table/FmVehicle/Method/validateWrite. Required.")]
        public string? Path { get; init; }

        [CommandOption("--justification <TEXT>")]
        [System.ComponentModel.Description("Why the rule does not apply here. Required, because a reviewer reads it.")]
        public string? Justification { get; init; }

        [CommandOption("--message <TEXT>")]
        [System.ComponentModel.Description("Message xppbp reported. Defaults to the catalog's message for the rule.")]
        public string? Message { get; init; }

        [CommandOption("--severity <LEVEL>")]
        [System.ComponentModel.Description("Warning (default) or Error, as xppbp reported it.")]
        public string? Severity { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            BpSuppressionWriter.Add(RepoFactory.Create(), settings.Model, settings.Moniker, settings.Path,
                settings.Justification, settings.Message, settings.Severity));
}

/// <summary><c>d365fo modify remove-bp-suppression</c> — remove a suppression from a custom model's file.</summary>
public sealed class ModifyRemoveBpSuppressionCommand : Command<ModifyRemoveBpSuppressionCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<MODEL>")]
        [System.ComponentModel.Description("Custom model that holds the suppression.")]
        public string Model { get; init; } = "";

        [CommandArgument(1, "<MONIKER>")]
        [System.ComponentModel.Description("Moniker of the suppression to remove.")]
        public string Moniker { get; init; } = "";

        [CommandOption("--path <URI>")]
        [System.ComponentModel.Description("dynamics:// URI of the suppression to remove. Required, since one moniker is often suppressed on many elements.")]
        public string? Path { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            BpSuppressionWriter.Remove(RepoFactory.Create(), settings.Model, settings.Moniker, settings.Path));
}
