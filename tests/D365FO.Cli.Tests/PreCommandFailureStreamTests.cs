using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// A failure found before a command runs is written to stdout, like a command's own failure, so a
/// script that parses stdout gets the envelope. PowerShell's <c>2>&amp;1</c> wraps a stderr line in
/// an error record, which <c>ConvertFrom-Json</c> cannot read.
/// </summary>
public class PreCommandFailureStreamTests
{
    [Theory]
    [InlineData("resolve", "@SYS2952", "-o", "json")]           // no sub-command: "Unknown command"
    [InlineData("search", "class", "Cust", "--no-such-option")] // unknown option
    public void A_parse_failure_is_a_json_envelope_on_stdout_and_nothing_on_stderr(params string[] args)
    {
        var (exit, stdout, stderr) = Run(args);

        Assert.Equal(2, exit);
        Assert.Equal("", stderr.Trim());
        var root = JsonDocument.Parse(stdout).RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", root.GetProperty("error").GetProperty("code").GetString());
    }

    private static (int Exit, string Stdout, string Stderr) Run(string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "d365fo.dll");
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dll);
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Keep the run away from the user's index and bridge.
        psi.Environment["D365FO_INDEX_DB"] = Path.Combine(Path.GetTempPath(), $"d365fo-stream-{Guid.NewGuid():N}.sqlite");
        psi.Environment["D365FO_BRIDGE_ENABLED"] = "0";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout.Result, stderr);
    }
}
