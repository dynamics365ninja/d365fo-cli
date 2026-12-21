using System.ComponentModel;
using D365FO.Core.Platform;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

/// <summary>
/// <c>d365fo ude status</c>: the environment the Power Platform CLI is connected to, the XPP
/// config of this machine, whether they are the same environment, and whether the endpoint
/// answers. Reads only: runs <c>pac env who</c> and one unauthenticated request.
/// </summary>
public sealed class UdeStatusCommand : Command<UdeStatusCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--pac <PATH>")]
        [Description("The pac executable. Default: D365FO_PAC_PATH, then pac on PATH.")]
        public string? Pac { get; init; }

        [CommandOption("--environment <URL>")]
        [Description("Probe this environment URL instead of the one pac is connected to.")]
        public string? Environment { get; init; }

        [CommandOption("--no-network")]
        [Description("Do not probe the endpoint. pac env who still runs.")]
        public bool NoNetwork { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind, UdeEnvironment.Status(
            ProcessRunner.Instance, UdeEnvironment.ResolvePac(settings.Pac),
            PlatformCommandSupport.CurrentStatus(), settings.Environment, !settings.NoNetwork));
    }
}
