using System.Diagnostics;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>install.ps1</c> publishes over <c>d365fo.exe</c>, <c>d365fo-cli-mcp.exe</c> and the bridge.
/// An editor keeps the MCP server running for as long as it is open, so a re-install failed on a
/// file in use until every session was closed. The installer now moves a file in use aside
/// (Windows allows renaming a running image) and removes such copies on a later run.
/// </summary>
/// <remarks>
/// Runs the installer's own <c>Move-InUseFiles</c>, lifted out of the script by the PowerShell
/// parser, so the test cannot drift from what ships. Windows only, and only where <c>pwsh</c> is
/// on PATH (GitHub's Windows runners have it).
/// </remarks>
public sealed class InstallMovesInUseFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-install-inuse-{Guid.NewGuid():N}");

    public InstallMovesInUseFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void A_file_in_use_is_moved_aside_and_a_free_one_is_left_for_the_publish()
    {
        if (!OperatingSystem.IsWindows()) return;
        var running = Path.Combine(_dir, "d365fo-cli-mcp.exe");
        var idle = Path.Combine(_dir, "d365fo.exe");
        File.WriteAllText(running, "old build");
        File.WriteAllText(idle, "old build");

        string output;
        // A loaded executable is shared for read and delete, not for write: an exclusive open
        // fails, a rename succeeds. This handle stands in for the running MCP server.
        using (new FileStream(running, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (RunMoveInUseFiles() is not { } result) return; // no pwsh on this machine
            output = result;
        }

        Assert.Equal("1", output.Trim());
        Assert.False(File.Exists(running));
        Assert.Single(Directory.GetFiles(_dir, "d365fo-cli-mcp.exe.old-*"));
        Assert.True(File.Exists(idle));
    }

    [Fact]
    public void A_moved_copy_that_nothing_holds_any_more_is_removed_by_the_next_run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stale = Path.Combine(_dir, "d365fo.exe.old-20260101000000");
        File.WriteAllText(stale, "older build");

        if (RunMoveInUseFiles() is not { } output) return;

        Assert.Equal("0", output.Trim());
        Assert.False(File.Exists(stale));
    }

    private string? RunMoveInUseFiles()
    {
        var install = Path.Combine(RepoRoot(), "install.ps1");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{install}}', [ref]$null, [ref]$null)
            foreach ($name in 'Write-Note', 'Move-InUseFiles') {
                $fn = $ast.Find({ param($a) $a -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $name }, $true)
                . ([scriptblock]::Create($fn.Extent.Text))
            }
            Move-InUseFiles '{{_dir}}' @('*.exe', '*.dll')
            """;
        var psi = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        Process? p;
        try { p = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using (p)
        {
            var stdout = p!.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, stderr);
            return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "install.ps1")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("install.ps1 not found above the test binaries.");
    }
}
