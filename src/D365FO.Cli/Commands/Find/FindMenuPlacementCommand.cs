using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Find;

/// <summary>
/// "Where in the navigation is menu item X": every menu that holds it after extensions are
/// merged, with the sub-menu path and the routes from MainMenu.
/// </summary>
public sealed class FindMenuPlacementCommand : Command<FindMenuPlacementCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("A menu item, e.g. CustTableListPage, or the form, class or report its menu items open, e.g. CustTable.")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output), MenuPlacement.Find(RepoFactory.Create(), settings.Name));
}
