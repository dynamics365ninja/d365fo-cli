using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Labels;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Label;

/// <summary>
/// <c>d365fo labels prune --model M --unused</c>: the keys of the model's label files that no
/// indexed model uses. A dry run unless <c>--apply</c> is passed.
/// </summary>
public sealed class LabelPruneCommand : Command<LabelPruneCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("-m|--model <MODEL>")]
        [System.ComponentModel.Description("Model whose label files are pruned. Its folder is found under the configured packages roots.")]
        public string? Model { get; init; }

        [CommandOption("--path <DIR>")]
        [System.ComponentModel.Description("The model folder itself (<package>\\<model>), instead of looking it up.")]
        public string? Path { get; init; }

        [CommandOption("--unused")]
        [System.ComponentModel.Description("Prune the keys nothing in the index uses. Required: it names what is pruned.")]
        public bool Unused { get; init; }

        [CommandOption("--label-file <NAME>")]
        [System.ComponentModel.Description("Only this label file of the model.")]
        public string? LabelFile { get; init; }

        [CommandOption("--dry-run")]
        [System.ComponentModel.Description("List what would be deleted and write nothing. The default: say --apply to delete.")]
        public bool DryRun { get; init; }

        [CommandOption("--apply")]
        [System.ComponentModel.Description("Delete the keys from every language. Each entry is journaled, so `d365fo undo --steps N` restores them.")]
        public bool Apply { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Keys listed (default 50). The counts are always complete.")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (!settings.Unused)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Say what to prune.", "Pass --unused: the keys no indexed model uses."));
        }
        if (settings.Apply && settings.DryRun)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--apply and --dry-run contradict each other.", "Drop one of them. Without either, prune is a dry run."));
        }

        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* prune refuses without an index and says so */ }
        return RenderHelpers.Render(kind,
            LabelPrune.Run(repo, settings.Model, settings.Path, settings.LabelFile, settings.Apply, settings.Limit));
    }
}
