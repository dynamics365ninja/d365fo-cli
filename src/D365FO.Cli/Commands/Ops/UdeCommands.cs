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

/// <summary>
/// <c>d365fo ude deploy</c>: deploy X++ packages to a UDE with <c>pac package deploy --package-type erp</c>.
/// Runs only with <c>--confirm</c> naming the target environment. <c>--dry-run</c> shows the plan.
/// </summary>
public sealed class UdeDeployCommand : Command<UdeDeployCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--package <ZIP>")]
        [Description("The deployable package .zip (from `pac package compile --package-type erp` or a build pipeline).")]
        public string? Package { get; init; }

        [CommandOption("--solution-root <DIR>")]
        [Description("Instead of --package: a folder with .erp/xpp.json. pac deploys its models in dependency order.")]
        public string? SolutionRoot { get; init; }

        [CommandOption("--environment <URL_OR_ID>")]
        [Description("The target environment. Default: the one pac is connected to. Always passed to pac explicitly.")]
        public string? Environment { get; init; }

        [CommandOption("--db-sync <MODE>")]
        [Description("Database synchronization after the deploy: None (default), Full or Module.")]
        public string? DbSync { get; init; }

        [CommandOption("--modules <MODULES>")]
        [Description("With --db-sync Module: the modules to sync, comma-separated or repeated.")]
        public string[]? Modules { get; init; }

        [CommandOption("--confirm <ENVIRONMENT>")]
        [Description("Required to deploy: the target's host, the first label of its host, its URL or its id. Anything else refuses.")]
        public string? Confirm { get; init; }

        [CommandOption("--dry-run")]
        [Description("Show the target, the database sync and the pac command line. Deploy nothing.")]
        public bool DryRun { get; init; }

        [CommandOption("--log-file <PATH>")]
        [Description("pac's log file.")]
        public string? LogFile { get; init; }

        [CommandOption("--pac <PATH>")]
        [Description("The pac executable. Default: D365FO_PAC_PATH, then pac on PATH.")]
        public string? Pac { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        PlatformStatus? xpp = null;
        try { xpp = PlatformCommandSupport.CurrentStatus(); } catch (IOException) { /* compared when readable */ }
        return RenderHelpers.Render(kind, UdeDeploy.Run(
            ProcessRunner.Instance, UdeEnvironment.ResolvePac(settings.Pac),
            new UdeDeployRequest(settings.Package, settings.SolutionRoot, settings.Environment, settings.DbSync,
                settings.Modules ?? [], settings.Confirm, settings.DryRun, settings.LogFile),
            xpp, OperatingSystem.IsWindows()));
    }
}
