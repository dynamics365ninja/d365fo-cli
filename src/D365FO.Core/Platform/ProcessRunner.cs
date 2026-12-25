using System.ComponentModel;
using System.Diagnostics;

namespace D365FO.Core.Platform;

/// <summary>What a child process did.</summary>
/// <param name="ExitCode">Its exit code; -1 when it did not start or was stopped.</param>
/// <param name="StdOut">Everything it wrote to standard output.</param>
/// <param name="StdErr">Everything it wrote to standard error.</param>
/// <param name="NotFound">The executable could not be found or started.</param>
/// <param name="TimedOut">It ran past the timeout and was stopped.</param>
public sealed record ProcessOutcome(int ExitCode, string StdOut, string StdErr, bool NotFound = false, bool TimedOut = false)
{
    /// <summary>It ran and exited with 0.</summary>
    public bool Succeeded => !NotFound && !TimedOut && ExitCode == 0;
}

/// <summary>
/// Runs an external tool. The seam the UDE commands call <c>pac</c> through, so their tests
/// replace it and never start a process or reach an environment.
/// </summary>
public interface IProcessRunner
{
    /// <summary>Run <paramref name="fileName"/> with <paramref name="args"/> and wait, at most <paramref name="timeout"/>.</summary>
    ProcessOutcome Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout);
}

/// <summary>The real <see cref="IProcessRunner"/>: starts the process, reads both streams, waits.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>The one instance; it holds no state.</summary>
    public static readonly ProcessRunner Instance = new();

    /// <inheritdoc />
    public ProcessOutcome Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            return new ProcessOutcome(-1, "", ex.Message, NotFound: true);
        }
        if (p is null) return new ProcessOutcome(-1, "", $"{fileName} did not start.", NotFound: true);

        using (p)
        {
            // Both streams at once: reading one to the end first deadlocks when the tool fills the other's pipe.
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
                return new ProcessOutcome(-1, stdout.IsCompleted ? stdout.Result : "", stderr.IsCompleted ? stderr.Result : "", TimedOut: true);
            }
            p.WaitForExit();
            return new ProcessOutcome(p.ExitCode, stdout.Result, stderr.Result);
        }
    }
}
