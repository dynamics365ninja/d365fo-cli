using D365FO.Core;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Analyze;

/// <summary>
/// Change-impact analysis: given an AOT object name, produces a ranked list of
/// all downstream consumers that would be affected by a modification.
/// Covers: CoC wrappers, event handlers, AOT extensions, form datasources,
/// data entities, and queries. With <c>--git &lt;base&gt;[..&lt;head&gt;]</c> it classifies a whole change set
/// instead (<see cref="ChangeSetImpact"/>, shared with MCP <c>analyze</c> <c>mode=impact</c> and <c>gitBase</c>).
/// </summary>
public sealed class AnalyzeImpactCommand : Command<AnalyzeImpactCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "[OBJECT]")]
        [System.ComponentModel.Description("AOT object name to analyse (Table, Class, Form, etc.). Leave it out with --git.")]
        public string ObjectName { get; init; } = "";

        [CommandOption("--git <RANGE>")]
        [System.ComponentModel.Description("Classify a change set instead of one object: <base> or <base>..<head>. From the merge base, like a pull request. Without a head: the working tree, untracked files included.")]
        public string? Git { get; init; }

        [CommandOption("--repo <PATH>")]
        [System.ComponentModel.Description("With --git: the git work tree (root, subfolder or linked worktree). Default: the current folder.")]
        public string? RepoPath { get; init; }

        [CommandOption("--limit <N>")]
        [System.ComponentModel.Description("With --git: most dependents and tests listed. Counts stay complete. Default 50.")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        if (settings.Git is not null)
        {
            if (!string.IsNullOrWhiteSpace(settings.ObjectName))
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "Pass an object or --git, not both.", "`analyze impact <OBJECT>` lists one object's consumers. `analyze impact --git <base>` classifies a change set."));
            if (!ChangeSetImpact.TryParseRange(settings.Git, out var baseRev, out var headRev))
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{settings.Git}' is not a revision range.", "Use <base> or <base>..<head>, for example origin/main or HEAD~5..HEAD."));
            return RenderHelpers.Render(kind, ChangeSetImpact.Run(RepoFactory.Create(), settings.RepoPath, baseRev, headRev, settings.Limit));
        }

        if (string.IsNullOrWhiteSpace(settings.ObjectName))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name required.",
                "Pass an object name, or --git <base> (or <base>..<head>) to classify a change set."));

        var report = RepoFactory.Create().AnalyzeImpact(settings.ObjectName);

        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            objectName   = report.ObjectName,
            directCount  = report.CocWrappers.Count + report.EventHandlers.Count + report.Extensions.Count,
            indirectCount = report.FormDataSources.Count + report.DataEntities.Count + report.Queries.Count,
            direct = new
            {
                cocWrappers   = report.CocWrappers,
                eventHandlers = report.EventHandlers,
                extensions    = report.Extensions,
            },
            indirect = new
            {
                formDataSources = report.FormDataSources,
                dataEntities    = report.DataEntities,
                queries         = report.Queries,
            },
        }));
    }
}
