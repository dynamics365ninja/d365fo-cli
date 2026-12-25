namespace D365FO.Core.Platform;

/// <summary>What <c>ude deploy</c> is asked to do.</summary>
/// <param name="Package">A deployable package ZIP (from <c>pac package compile --package-type erp</c> or a build pipeline).</param>
/// <param name="SolutionRoot">Instead of a package: a folder with <c>.erp/xpp.json</c>, whose models pac deploys in dependency order.</param>
/// <param name="Environment">The target environment (URL or id). Default: the one pac is connected to.</param>
/// <param name="DbSync">Database synchronization after the deploy: <c>None</c> (default), <c>Full</c> or <c>Module</c>.</param>
/// <param name="Modules">The modules for <c>Module</c> sync.</param>
/// <param name="Confirm">The target environment, typed by the caller: its host, the first label of its host, its URL or its id.</param>
/// <param name="DryRun">Show the plan and the pac command line; run nothing but <c>pac env who</c>.</param>
/// <param name="LogFile">pac's log file.</param>
public sealed record UdeDeployRequest(
    string? Package,
    string? SolutionRoot,
    string? Environment,
    string? DbSync,
    IReadOnlyList<string> Modules,
    string? Confirm,
    bool DryRun,
    string? LogFile);

/// <summary>
/// <c>d365fo ude deploy</c>: deploy X++ packages to a unified developer environment with
/// <c>pac package deploy --package-type erp</c>.
/// </summary>
/// <remarks>
/// <para>
/// A deploy changes a live environment and runs for many minutes, so nothing runs until the
/// caller names the target: <c>--confirm</c> must match the environment the deploy would reach
/// (its host, the first label of the host, the URL or the environment id). Without it, or with
/// <c>--dry-run</c>, the answer is the plan: the target, what <c>pac env who</c> says, the
/// database sync, and the exact pac command line.
/// </para>
/// <para>
/// The target is always passed to pac as <c>--environment</c>, so a <c>pac auth select</c> in
/// another shell between the plan and the deploy cannot redirect it. Database synchronization is
/// <c>None</c> unless asked for. <c>Incremental</c> sync needs an argument file this command does
/// not build, and a <c>Release</c> package forces a full sync, so neither is offered.
/// </para>
/// </remarks>
public static class UdeDeploy
{
    /// <summary>How long pac may run before it is stopped.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromHours(2);

    private static readonly string[] SyncModes = ["None", "Full", "Module"];

    /// <summary>Plan the deploy, and run it when confirmed.</summary>
    /// <param name="runner">Runs pac.</param>
    /// <param name="pac">The pac executable.</param>
    /// <param name="request">What to deploy, where, and the confirmation.</param>
    /// <param name="xpp">This machine's XPP config status, to compare the target with.</param>
    /// <param name="canRun">Whether this platform can run <c>pac package deploy</c> (Windows: it needs the .NET Framework pac).</param>
    /// <param name="timeout">How long pac may run; <see cref="Timeout"/> by default.</param>
    public static ToolResult<object> Run(
        IProcessRunner runner, string pac, UdeDeployRequest request, PlatformStatus? xpp, bool canRun, TimeSpan? timeout = null)
    {
        // ---- what ----
        var hasPackage = !string.IsNullOrWhiteSpace(request.Package);
        var hasRoot = !string.IsNullOrWhiteSpace(request.SolutionRoot);
        if (hasPackage == hasRoot)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasPackage ? "--package and --solution-root both name what to deploy." : "Nothing to deploy.",
                "Pass --package <deployable package .zip>, or --solution-root <folder with .erp/xpp.json>.");
        }
        string source;
        if (hasPackage)
        {
            source = Path.GetFullPath(request.Package!);
            if (!File.Exists(source))
                return ToolResult<object>.Fail("FILE_NOT_FOUND", $"No package at {source}.");
            if (!source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"{Path.GetFileName(source)} is not a .zip package.",
                    "`pac package compile --package-type erp` writes one deployable .zip per model.");
            }
        }
        else
        {
            source = Path.GetFullPath(request.SolutionRoot!);
            if (!File.Exists(Path.Combine(source, ".erp", "xpp.json")))
            {
                return ToolResult<object>.Fail("FILE_NOT_FOUND", $"{source} has no .erp/xpp.json.",
                    "`pac package init --package-type erp` creates one, or pass --package <zip>.");
            }
        }

        // ---- database sync ----
        var sync = SyncModes.FirstOrDefault(m => string.Equals(m, string.IsNullOrWhiteSpace(request.DbSync) ? "None" : request.DbSync!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (sync is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown database sync '{request.DbSync}'.",
                string.Equals(request.DbSync?.Trim(), "Incremental", StringComparison.OrdinalIgnoreCase)
                    ? "Incremental sync needs an argument file this command does not build. Run `pac package deploy --db-sync Incremental --argument-file <json>` yourself."
                    : "Use None (default), Full or Module.");
        }
        var modules = request.Modules.SelectMany(m => m.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sync == "Module" && modules.Count == 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Module sync needs the modules.", "Pass --modules <Module>[,<Module>].");
        if (sync != "Module" && modules.Count > 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--modules is for --db-sync Module.", "Add --db-sync Module, or drop --modules.");

        // ---- where ----
        var (connection, problem, pacFound) = UdeEnvironment.Who(runner, pac);
        if (!pacFound) return ToolResult<object>.Fail("PAC_NOT_FOUND", problem!);
        var target = !string.IsNullOrWhiteSpace(request.Environment) ? request.Environment!.Trim() : connection?.Url;
        if (target is null)
        {
            return ToolResult<object>.Fail("PAC_NOT_CONNECTED", problem ?? "pac names no environment.",
                "Connect pac (`pac auth create --environment <url>`), or pass --environment <url>.");
        }
        var targetHost = Uri.TryCreate(target, UriKind.Absolute, out var targetUri) ? targetUri.Host : null;
        if (targetUri is not null && targetUri.Scheme != Uri.UriSchemeHttps)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"{target} is not an https URL.", "Pass the environment's https URL or its id.");

        var warnings = new List<string>();
        if (problem is not null) warnings.Add(problem);
        var targetConnection = targetHost is not null && connection?.Host is { } h && string.Equals(h, targetHost, StringComparison.OrdinalIgnoreCase)
            ? connection
            : targetHost is not null ? new PacConnection(null, null, null, target, null, null)
            : connection is not null && string.Equals(connection.EnvironmentId, target, StringComparison.OrdinalIgnoreCase) ? connection
            : null;
        if (connection is not null && targetConnection != connection)
            warnings.Add($"The target is not the environment pac is connected to ({connection.Host ?? connection.EnvironmentId}). pac is told --environment {target}.");
        var xppEnvironment = xpp?.Newest?.Environment ?? xpp?.Environment;
        if (UdeEnvironment.Matches(xppEnvironment, targetConnection) == false)
        {
            warnings.Add($"environment-mismatch: the newest XPP config is for {xppEnvironment}, and the target is {targetHost ?? target}. "
                + "Code compiled against another environment's platform may not load.");
        }

        var args = new List<string> { "package", "deploy", "--package-type", "erp" };
        if (hasPackage) args.AddRange(["--package", source]);
        else args.AddRange(["--solution-root", source]);
        args.AddRange(["--environment", target, "--db-sync", sync]);
        if (modules.Count > 0) args.AddRange(["--modules", string.Join(',', modules)]);
        if (!string.IsNullOrWhiteSpace(request.LogFile)) args.AddRange(["--logFile", Path.GetFullPath(request.LogFile!)]);
        args.Add("--logConsole");

        var accepted = Confirms(request.Confirm, target, targetHost, targetConnection);
        var plan = new
        {
            target,
            host = targetHost,
            environmentId = targetConnection?.EnvironmentId,
            pacConnectedTo = connection?.Url ?? connection?.EnvironmentId,
            package = hasPackage ? source : null,
            solutionRoot = hasRoot ? source : null,
            dbSync = sync,
            modules = modules.Count > 0 ? modules : null,
            command = pac + " " + string.Join(' ', args.Select(Quote)),
            confirmWith = targetHost ?? target,
        };

        if (request.DryRun)
            return ToolResult<object>.Success(new { dryRun = true, deployed = false, plan }, warnings.Count > 0 ? warnings : null);

        if (!accepted)
        {
            return ToolResult<object>.Fail("CONFIRMATION_REQUIRED",
                string.IsNullOrWhiteSpace(request.Confirm)
                    ? $"Deploying changes the environment {targetHost ?? target}, so it needs --confirm with that environment's name."
                    : $"--confirm {request.Confirm} does not name the target {targetHost ?? target}, so nothing was deployed.",
                $"Check the plan with --dry-run, then pass --confirm {targetHost ?? target}.");
        }

        if (!canRun)
        {
            return ToolResult<object>.Fail("UNSUPPORTED_PLATFORM",
                "`pac package deploy` runs only in the .NET Framework build of pac, which is Windows-only.",
                "Run ude deploy on the Windows development machine, or use --dry-run here to see the plan.");
        }

        var limit = timeout ?? Timeout;
        var started = DateTimeOffset.UtcNow;
        var run = runner.Run(pac, args, limit);
        var elapsed = DateTimeOffset.UtcNow - started;
        var tail = Tail(run.StdOut + "\n" + run.StdErr, 40);
        if (run.NotFound) return ToolResult<object>.Fail("PAC_NOT_FOUND", $"pac did not start: {run.StdErr}");
        if (run.TimedOut)
        {
            return ToolResult<object>.Fail("DEPLOY_TIMED_OUT",
                $"pac did not finish within {limit.TotalMinutes:0} minutes and was stopped. The deployment may still be running in the environment.",
                "Check Operation History in the Finance and Operations Package Manager app of the environment before deploying again.");
        }
        if (run.ExitCode != 0)
        {
            return ToolResult<object>.Fail("DEPLOY_FAILED",
                $"pac package deploy exited with {run.ExitCode}. Last output:\n{tail}",
                "The operation logs (operationlogs.zip) are under Operation History in the Finance and Operations Package Manager app of the environment.");
        }

        return ToolResult<object>.Success(new
        {
            dryRun = false,
            deployed = true,
            plan,
            elapsedSeconds = (int)elapsed.TotalSeconds,
            output = tail,
        }, warnings.Count > 0 ? warnings : null);
    }

    /// <summary>
    /// Whether <paramref name="confirm"/> names the target: its URL, host, the first label of the
    /// host, or its environment id. Case does not matter, anything else does.
    /// </summary>
    internal static bool Confirms(string? confirm, string target, string? host, PacConnection? connection)
    {
        if (string.IsNullOrWhiteSpace(confirm)) return false;
        var c = confirm.Trim().TrimEnd('/');
        var names = new List<string?> { target.TrimEnd('/'), host, host?.Split('.')[0], connection?.EnvironmentId };
        return names.Any(n => !string.IsNullOrWhiteSpace(n) && string.Equals(n, c, StringComparison.OrdinalIgnoreCase));
    }

    private static string Quote(string arg) => arg.Length > 0 && arg.IndexOfAny([' ', '"', '\t']) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    private static string Tail(string text, int lines) =>
        string.Join('\n', text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(lines));
}
