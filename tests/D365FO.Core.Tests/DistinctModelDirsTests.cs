using System.Diagnostics;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>index refresh</c> extracts each model folder once, also when the packages root reaches a
/// custom root's folder through a link (field gap: <c>--model</c> reported the model twice).
/// </summary>
public class DistinctModelDirsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-distinct-{Guid.NewGuid():N}");

    public void Dispose()
    {
        // Delete the link first, so the delete does not follow it into the real folder.
        var link = Path.Combine(_root, "packages", "ConModel");
        try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A directory link: a junction on Windows (no privilege needed), a symlink elsewhere.</summary>
    private static bool TryLink(string link, string target)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(link, target);
                return true;
            }
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            })!;
            mklink.WaitForExit();
            return mklink.ExitCode == 0 && Directory.Exists(link);
        }
        catch { return false; }
    }

    [Fact]
    public void A_model_folder_reached_through_a_link_is_kept_once_under_its_first_path()
    {
        var source = Path.Combine(_root, "source");
        var real = Path.Combine(source, "ConModel", "ConModel");
        Directory.CreateDirectory(Path.Combine(real, "AxClass"));
        var packages = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packages);
        Assert.True(TryLink(Path.Combine(packages, "ConModel"), Path.Combine(source, "ConModel")), "could not create a directory link");

        var viaLink = Path.Combine(packages, "ConModel", "ConModel");
        var dirs = IndexSync.EnumerateModelDirs(packages, "ConModel")
            .Concat(IndexSync.EnumerateModelDirs(source, "ConModel"))
            .ToList();
        Assert.Equal(2, dirs.Count);

        var kept = Assert.Single(IndexSync.DistinctModelDirs(dirs));
        Assert.Equal(viaLink, kept, ignoreCase: true);
    }

    [Fact]
    public void Different_folders_and_repeated_paths_are_judged_by_the_folder()
    {
        var a = Path.Combine(_root, "a", "ConA", "ConA");
        var b = Path.Combine(_root, "b", "ConA", "ConA");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);

        Assert.Equal(new[] { a, b }, IndexSync.DistinctModelDirs(new[] { a, b, a.ToUpperInvariant(), a + Path.DirectorySeparatorChar }));
    }

    [Fact]
    public void A_path_that_does_not_exist_is_compared_as_written()
    {
        var gone = Path.Combine(_root, "gone", "ConX", "ConX");
        Assert.Single(IndexSync.DistinctModelDirs(new[] { gone, gone }));
    }
}
