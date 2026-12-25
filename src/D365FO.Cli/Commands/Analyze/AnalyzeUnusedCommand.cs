using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Analyze;

/// <summary><c>d365fo analyze unused</c> — classes and methods of a model that nothing names. Report only.</summary>
public sealed class AnalyzeUnusedCommand : Command<AnalyzeUnusedCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("The model whose classes and methods are checked. Its X++ and that of the models depending on it are searched. Required.")]
        public string? Model { get; init; }

        [CommandOption("--include-low")]
        [System.ComponentModel.Description("Also list low-confidence candidates: classes that extend or implement another model's type, carry an attribute or declare a static main (they may be reached by name), and methods of a class with an ancestor or interface the index does not know.")]
        public bool IncludeLow { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most classes and most methods listed (default 100, 0 = all).")]
        public int Limit { get; init; } = 100;
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            UnusedAnalysis.Run(RepoFactory.Create(), settings.Model, settings.IncludeLow, settings.Limit));
}
