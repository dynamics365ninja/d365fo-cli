using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Analyze;

/// <summary><c>d365fo analyze calls</c> — a tree of the callers and callees of one method.</summary>
public sealed class AnalyzeCallsCommand : Command<AnalyzeCallsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<METHOD>")]
        [System.ComponentModel.Description("The method, as Owner::method or Owner.method, e.g. CustTable::find or SalesFormLetter.run.")]
        public string Target { get; init; } = "";

        [CommandOption("--direction <DIR>")]
        [System.ComponentModel.Description("both (default), callees or callers.")]
        public string Direction { get; init; } = "both";

        [CommandOption("--depth <N>")]
        [System.ComponentModel.Description("How many levels of callees to follow, 1 to 5 (default 2).")]
        public int Depth { get; init; } = 2;

        [CommandOption("--caller-depth <N>")]
        [System.ComponentModel.Description("How many levels of callers to follow, 1 to 3 (default 1). Each level is one source search.")]
        public int CallerDepth { get; init; } = 1;

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Search callers in this model only.")]
        public string? Model { get; init; }

        [CommandOption("--all-models")]
        [System.ComponentModel.Description("Search callers in every indexed model, standard ones included. Slower.")]
        public bool AllModels { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most nodes in the whole tree (default 200).")]
        public int Limit { get; init; } = CallsAnalysis.DefaultNodeBudget;
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            CallsAnalysis.Run(RepoFactory.Create(), settings.Target, settings.Direction, settings.Depth,
                settings.CallerDepth, settings.Model, settings.AllModels, settings.Limit));
}
