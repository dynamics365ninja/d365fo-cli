using D365FO.Core;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Review;

/// <summary>
/// <c>d365fo review branch --base &lt;rev&gt;</c> — is this branch complete? Impact, security
/// coverage, label parity, project membership and lint over what the branch changed, in one
/// envelope with a <c>ready</c> verdict and the items that block it.
/// </summary>
/// <remarks>
/// The composition is <see cref="BranchReview"/>, shared with the MCP
/// <c>get_workspace_info(review=branch)</c> tool. Exit code 2 when the branch is not ready, like
/// <c>verify</c>, so a script does not read a finding as success.
/// </remarks>
public sealed class ReviewBranchCommand : Command<ReviewBranchCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--base <REV>")]
        [System.ComponentModel.Description("Revision the branch is compared with, from their merge base (for example origin/main). The head is the working tree, untracked files included.")]
        public string BaseRev { get; init; } = "";

        [CommandOption("-m|--model <MODEL>")]
        [System.ComponentModel.Description("Only this model's changed objects. Default every model the branch changed.")]
        public string? Model { get; init; }

        [CommandOption("--projects <PATH>")]
        [System.ComponentModel.Description("Folder (searched recursively) or .sln holding the models' .rnrproj files. Without it a project is looked for beside each model folder, and the projects check is skipped when none is found.")]
        public string? Projects { get; init; }

        [CommandOption("--repo <PATH>")]
        [System.ComponentModel.Description("The git work tree (root, subfolder or linked worktree). Default: the current folder.")]
        public string? RepoPath { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most items listed per section and in `blocking` (default 50). The counts are always complete.")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* the review says which checks needed the index */ }

        var result = BranchReview.Run(repo, settings.RepoPath, settings.BaseRev, settings.Model, settings.Projects, settings.Limit);
        var rc = RenderHelpers.Render(kind, result, data =>
        {
            var ready = (bool)data.GetType().GetProperty("ready")!.GetValue(data)!;
            var blocking = (IEnumerable<BranchReview.Blocker>)data.GetType().GetProperty("blocking")!.GetValue(data)!;
            AnsiConsole.MarkupLine(ready ? "[green]ready[/]" : "[red]not ready[/]");
            foreach (var b in blocking)
                AnsiConsole.MarkupLine($"  [yellow]{Markup.Escape(b.Check)}[/] {Markup.Escape(b.Kind)} {Markup.Escape(b.Name)}: {Markup.Escape(b.Reason)}");
            foreach (var w in result.Warnings ?? [])
                AnsiConsole.MarkupLine($"[yellow]warning:[/] {Markup.Escape(w)}");
        });

        if (rc != 0) return rc;
        return result.Ok && result.Data?.GetType().GetProperty("ready")?.GetValue(result.Data) is false ? 2 : 0;
    }
}
