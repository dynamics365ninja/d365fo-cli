using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace D365FO.Core.Xref;

/// <summary>What one run of an external program returned.</summary>
/// <param name="ExitCode">The exit code, or -1 when the program could not be started or did not end in time.</param>
/// <param name="Output">Standard output and standard error, in that order.</param>
/// <param name="TimedOut">The program did not end within its timeout. It is left running.</param>
public sealed record ProcessOutcome(int ExitCode, string Output, bool TimedOut = false);

/// <summary>Runs an external program. Tests pass their own, so no test starts <c>SqlLocalDB</c>.</summary>
public delegate ProcessOutcome ProcessRunner(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout);

/// <summary>
/// The LocalDB instance behind a cross-reference connection string: its state, and the opt-in
/// stop and start that clears a wedged instance.
/// </summary>
/// <remarks>
/// LocalDB stops itself when idle and starts on the next connection. When a process of the
/// previous run is left behind, <c>SqlLocalDB info</c> says <c>Stopped</c> and every connection
/// fails with "Error occurred during LocalDB instance startup: SQL Server process failed to
/// start" until the instance is stopped explicitly. Stopping it is a machine-level action that
/// affects every other tool on the instance, so <see cref="Restart"/> runs only when the caller
/// opted in (<see cref="RecoverEnabled"/>).
/// </remarks>
public static class LocalDbControl
{
    /// <summary>The setting that opts every xref query in to the stop and start.</summary>
    public const string RecoverSetting = "D365FO_XREF_LOCALDB_RECOVER";

    /// <summary>The LocalDB command-line tool, found on PATH.</summary>
    public const string Tool = "SqlLocalDB";

    private static readonly TimeSpan InfoTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    /// <summary>One stop and start, and how it went.</summary>
    /// <param name="Instance">The LocalDB instance name.</param>
    /// <param name="Recovered">The retried query answered.</param>
    /// <param name="ElapsedMs">Stop, start and the retried query, in milliseconds.</param>
    /// <param name="Detail">What <c>SqlLocalDB</c> said when a step failed, else null.</param>
    public sealed record Recovery(string Instance, bool Recovered, long ElapsedMs, string? Detail);

    /// <summary>
    /// The instance name of a <c>(localdb)\&lt;instance&gt;</c> data source, or null for any other
    /// server or a string that does not parse.
    /// </summary>
    public static string? InstanceOf(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        string dataSource;
        try { dataSource = new SqlConnectionStringBuilder(connectionString).DataSource ?? ""; }
        catch { return null; }

        const string prefix = "(localdb)\\";
        if (!dataSource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var instance = dataSource[prefix.Length..].Trim();
        return instance.Length == 0 ? null : instance;
    }

    /// <summary>
    /// Whether a connection error is LocalDB failing to start its instance (SNI error 50,
    /// "Error occurred during LocalDB instance startup: SQL Server process failed to start").
    /// Not "the instance does not exist" or a timeout: a stop and start does not fix those.
    /// </summary>
    public static bool IsInstanceStartupFailure(string? error) =>
        error is not null
        && (error.Contains("LocalDB instance startup", StringComparison.OrdinalIgnoreCase)
            || error.Contains("SQL Server process failed to start", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the stop and start may run: asked for on this call (<c>--repair-localdb</c>), or
    /// <see cref="RecoverSetting"/> set to <c>1</c> or <c>true</c>. Off by default.
    /// </summary>
    public static bool RecoverEnabled(bool requested) =>
        requested || D365FoSettings.ResolveFlag(RecoverSetting);

    /// <summary>
    /// The instance state from <c>SqlLocalDB info &lt;instance&gt;</c> (<c>Running</c>,
    /// <c>Stopped</c>), or null with the reason when it could not be read. Read-only.
    /// </summary>
    public static (string? State, string? Problem) State(string instance, ProcessRunner runner)
    {
        var outcome = runner(Tool, ["info", instance], InfoTimeout);
        if (outcome.TimedOut) return (null, $"`{Tool} info {instance}` did not answer within {InfoTimeout.TotalSeconds:0} s.");
        if (outcome.ExitCode != 0) return (null, $"`{Tool} info {instance}` failed: {FirstLine(outcome.Output)}");

        foreach (var line in outcome.Output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("State:", StringComparison.OrdinalIgnoreCase)) continue;
            var state = trimmed["State:".Length..].Trim();
            return state.Length == 0 ? (null, $"`{Tool} info {instance}` reported no state.") : (state, null);
        }
        return (null, $"`{Tool} info {instance}` reported no state.");
    }

    /// <summary>
    /// <c>SqlLocalDB stop &lt;instance&gt;</c>, then <c>SqlLocalDB start &lt;instance&gt;</c>.
    /// Returns false with what the failing step said. Only call it when <see cref="RecoverEnabled"/>.
    /// </summary>
    public static (bool Ok, string? Detail) Restart(string instance, ProcessRunner runner)
    {
        foreach (var (verb, timeout) in new[] { ("stop", StopTimeout), ("start", StartTimeout) })
        {
            var outcome = runner(Tool, [verb, instance], timeout);
            if (outcome.TimedOut)
                return (false, $"`{Tool} {verb} {instance}` did not end within {timeout.TotalSeconds:0} s.");
            if (outcome.ExitCode != 0)
                return (false, $"`{Tool} {verb} {instance}` failed: {FirstLine(outcome.Output)}");
        }
        return (true, null);
    }

    /// <summary>
    /// Run <paramref name="attempt"/>. When it fails with a LocalDB instance-startup error and
    /// <paramref name="enabled"/> is set, stop and start the instance of
    /// <paramref name="connectionString"/> and run it once more.
    /// </summary>
    /// <returns>The last attempt's result, and the recovery when one ran.</returns>
    internal static (T Result, Recovery? Recovery) WithRecovery<T>(
        Func<T> attempt, Func<T, string?> errorOf, bool enabled, string? connectionString, ProcessRunner runner)
    {
        var result = attempt();
        if (!enabled || !IsInstanceStartupFailure(errorOf(result))) return (result, null);
        if (InstanceOf(connectionString) is not { } instance) return (result, null);

        var watch = Stopwatch.StartNew();
        var (ok, detail) = Restart(instance, runner);
        if (!ok) return (result, new Recovery(instance, false, watch.ElapsedMilliseconds, detail));

        result = attempt();
        var error = errorOf(result);
        return (result, new Recovery(instance, error is null, watch.ElapsedMilliseconds, error is null ? null : "the retried query failed too."));
    }

    /// <summary>The default <see cref="ProcessRunner"/>: starts the program with no window and waits for it.</summary>
    public static ProcessOutcome RunProcess(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);

        Process? process;
        try { process = Process.Start(info); }
        catch (Exception ex) { return new ProcessOutcome(-1, $"{fileName} could not be started: {ex.Message}"); }
        if (process is null) return new ProcessOutcome(-1, $"{fileName} could not be started.");

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            // Left running on a timeout: killing SqlLocalDB half way through a stop or start can
            // leave the instance in a worse state than waiting.
            if (!process.WaitForExit(timeout)) return new ProcessOutcome(-1, "", TimedOut: true);
            process.WaitForExit();
            return new ProcessOutcome(process.ExitCode, stdout.Result + stderr.Result);
        }
    }

    private static string FirstLine(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line ?? "(no output)";
    }
}
