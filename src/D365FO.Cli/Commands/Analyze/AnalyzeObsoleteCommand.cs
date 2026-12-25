using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Analyze;

/// <summary><c>d365fo analyze obsolete</c> — where a model still uses classes and methods marked [SysObsolete].</summary>
public sealed class AnalyzeObsoleteCommand : Command<AnalyzeObsoleteCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("The model whose X++ is checked. Required.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most obsolete members listed, errors first (default 50, 0 = all). A cut answer carries total and truncated.")]
        public int Limit { get; init; } = 50;

        [CommandOption("--sites <N>")]
        [System.ComponentModel.Description("Most use sites listed per obsolete member (default 5, 0 = all). `uses` always counts them all.")]
        public int Sites { get; init; } = 5;

        [CommandOption("--include-name-only")]
        [System.ComponentModel.Description("Also report x.method() calls whose receiver type is unknown, pinned by the method name alone when every indexed method of that name is obsolete. Kernel classes are not indexed, so these need checking.")]
        public bool IncludeNameOnly { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            ObsoleteAnalysis.Run(RepoFactory.Create(), settings.Model, settings.Limit, settings.Sites, settings.IncludeNameOnly));
}
