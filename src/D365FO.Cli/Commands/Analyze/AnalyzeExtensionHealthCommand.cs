using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Analyze;

/// <summary><c>d365fo analyze extension-health</c> — a model's extensions checked against the objects they extend.</summary>
public sealed class AnalyzeExtensionHealthCommand : Command<AnalyzeExtensionHealthCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("The model whose chain-of-command classes, event handlers and object extensions are checked. Required.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most findings listed (default 200, 0 = all). The summary counts them all.")]
        public int Limit { get; init; } = 200;
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            ExtensionHealthAnalysis.Run(RepoFactory.Create(), settings.Model, settings.Limit));
}
