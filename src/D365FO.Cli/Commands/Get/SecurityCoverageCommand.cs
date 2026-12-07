using D365FO.Core;
using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Get;

/// <summary>
/// <c>security coverage</c>. With an object it lists the role, duty and privilege routes that
/// reach it, as before. With <c>--model</c> or <c>--changed</c> and no object it checks that each
/// menu item, data entity and service operation in scope is reachable from a role, and lists the
/// ones that are not with the link that is missing.
/// </summary>
public sealed class SecurityCoverageCommand : Command<SecurityCoverageCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "[OBJECT]")]
        [System.ComponentModel.Description("Object whose routes to list (with --type). Omit it and pass --model or --changed to check a whole scope.")]
        public string? Object { get; init; }

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("With <OBJECT>: the indexed ObjectType, e.g. MenuItemDisplay|MenuItemAction|MenuItemOutput|DataEntity|ServiceOperation.")]
        public string? Type { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Check every menu item, data entity and service operation of this model. With --changed it narrows the changed objects to this model.")]
        public string? Model { get; init; }

        [CommandOption("--changed")]
        [System.ComponentModel.Description("Check only the menu items, data entities and services changed in git (untracked files included).")]
        public bool Changed { get; init; }

        [CommandOption("--base <REV>")]
        [System.ComponentModel.Description("With --changed: compare from the merge base of this revision and HEAD. Default HEAD.")]
        public string? BaseRev { get; init; }

        [CommandOption("--repo <PATH>")]
        [System.ComponentModel.Description("With --changed: a path in the git work tree. Default the current directory.")]
        public string? RepoPath { get; init; }

        [CommandOption("--limit <N>")]
        [System.ComponentModel.Description("Most gaps to list (default 100). 0 lists every gap. The counts always cover all of them.")]
        public int Limit { get; init; } = 100;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var scoped = settings.Changed || !string.IsNullOrWhiteSpace(settings.Model);

        if (!string.IsNullOrWhiteSpace(settings.Object))
        {
            if (scoped)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "Pass an object, or --model / --changed, not both.",
                    "`security coverage <OBJECT> --type <TYPE>` lists the routes to one object. `security coverage --model <MODEL>` checks a model."));
            if (string.IsNullOrWhiteSpace(settings.Type))
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--type is required. Use the specific indexed ObjectType, e.g. MenuItemDisplay|MenuItemAction|MenuItemOutput|Table|Form|Report|Class."));
            var coverage = RepoFactory.Create().GetSecurityCoverage(settings.Object!, settings.Type!);
            return RenderHelpers.Render(kind, ToolResult<object>.Success(coverage));
        }

        if (scoped && !string.IsNullOrWhiteSpace(settings.Type))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--type goes with <OBJECT>. A --model or --changed check covers menu items, data entities and service operations together."));

        if (!scoped)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Name an object, a model or the changed objects.",
                "`security coverage <OBJECT> --type <TYPE>`, `security coverage --model <MODEL>` or `security coverage --changed [--base <REV>]`."));

        return RenderHelpers.Render(kind, SecurityCoverageCheck.Run(RepoFactory.Create(), settings.Model,
            settings.Changed, settings.BaseRev, settings.RepoPath, settings.Limit));
    }
}
