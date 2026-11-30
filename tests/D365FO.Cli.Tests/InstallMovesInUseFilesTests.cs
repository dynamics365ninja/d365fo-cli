using System.Diagnostics;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>install.ps1</c> installs over <c>d365fo.exe</c> and the bridge. A running <c>d365fo</c>, daemon
/// or bridge holds those files, so a re-install failed until every session was closed. The installer
/// now moves a file in use aside (Windows allows renaming a running image), gives it its name back
/// when nothing replaced it, and removes such copies on a later run.
/// </summary>
/// <remarks>
/// Runs the installer's own functions, lifted out of the script by the PowerShell parser, so the
/// test cannot drift from what ships. They run under Windows PowerShell 5.1, which every Windows
/// machine has and which the installer supports. Windows only.
/// </remarks>
public sealed class InstallMovesInUseFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-install-inuse-{Guid.NewGuid():N}");
    private readonly string _install;
    private readonly string _build;

    public InstallMovesInUseFilesTests()
    {
        _install = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        _build = Directory.CreateDirectory(Path.Combine(_dir, "build")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void A_file_in_use_is_replaced_and_the_running_copy_is_kept_aside()
    {
        if (!OperatingSystem.IsWindows()) return;
        var running = Write(_install, "d365fo.exe", "old build");
        Write(_build, "d365fo.exe", "new build");

        using (Hold(running))
            Run($"Copy-OverInstall '{_build}' '{_install}'");

        Assert.Equal("new build", File.ReadAllText(running));
        Assert.Single(Directory.GetFiles(_install, "d365fo.exe.old-*"));
    }

    [Fact]
    public void A_file_in_use_that_the_build_does_not_bring_is_left_alone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var other = Write(_install, "d365fo-cli-mcp.exe", "published by hand");
        Write(_build, "d365fo.exe", "new build");

        using (Hold(other))
            Run($"Copy-OverInstall '{_build}' '{_install}'");

        Assert.Equal("published by hand", File.ReadAllText(other));
        Assert.Empty(Directory.GetFiles(_install, "*.old-*"));
    }

    [Fact]
    public void A_moved_file_that_nothing_replaced_gets_its_name_back()
    {
        if (!OperatingSystem.IsWindows()) return;
        var running = Write(_install, "d365fo.exe", "old build");

        // What a copy that fails part way leaves behind: moved aside, never written.
        using (Hold(running))
            Run($"Complete-MovedFiles @(Move-InUseFiles '{_install}' @('d365fo.exe'))");

        Assert.Equal("old build", File.ReadAllText(running));
        Assert.Empty(Directory.GetFiles(_install, "*.old-*"));
    }

    [Fact]
    public void A_moved_copy_that_nothing_holds_any_more_is_removed_by_the_next_run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stale = Write(_install, "d365fo.exe.old-20260101000000", "older build");
        Write(_build, "d365fo.exe", "new build");

        Run($"Copy-OverInstall '{_build}' '{_install}'");

        Assert.False(File.Exists(stale));
        Assert.Equal("new build", File.ReadAllText(Path.Combine(_install, "d365fo.exe")));
    }

    private static string Write(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // A loaded executable is shared for read and delete, not for write: an exclusive open fails,
    // a rename succeeds. This handle stands in for the running process.
    private static FileStream Hold(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static void Run(string command)
    {
        var install = Path.Combine(RepoRoot(), "install.ps1");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{install}}', [ref]$null, [ref]$null)
            foreach ($name in 'Write-Note', 'Move-InUseFiles', 'Complete-MovedFiles', 'Copy-OverInstall') {
                $fn = $ast.Find({ param($a) $a -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $name }, $true)
                . ([scriptblock]::Create($fn.Extent.Text))
            }
            {{command}}
            """;
        var psi = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // Inherited from a PowerShell 7 parent (a CI step), it points 5.1 at modules it cannot load.
        psi.Environment.Remove("PSModulePath");
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, stderr.Result);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "install.ps1")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("install.ps1 not found above the test binaries.");
    }
}
