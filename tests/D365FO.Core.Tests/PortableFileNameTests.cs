using System.Diagnostics;
using System.Text.RegularExpressions;
using D365FO.Core.Eval;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Physical file and directory names must work on every platform the repo is checked out on.
/// <c>+</c>, spaces, <c>:</c>, <c>*</c>, <c>?</c>, quotes, <c>&lt;</c>, <c>&gt;</c>, <c>|</c>,
/// <c>\</c> and non-ASCII characters are rejected by at least one of Windows, macOS, URLs or
/// shells. A knowledge topic about X++ class authoring gets the id <c>xpp-class-authoring</c> —
/// the id doubles as a file name, so it has to be portable.
/// </summary>
public class PortableFileNameTests
{
    private static readonly string RepoRoot =
        EvalPaths.FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root for tests.");

    private static readonly Regex Portable = new(@"^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

    private static readonly Regex WindowsReserved =
        new(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static IReadOnlyList<string> TrackedPaths()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "-c core.quotepath=off ls-files")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0 && output.Length > 0)
                return ParseTrackedPaths(output);
        }
        catch (System.ComponentModel.Win32Exception) { /* no git on PATH — fall through to the walk */ }

        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules", ".vs" };
        var found = new List<string>();
        void Walk(string dir)
        {
            foreach (var d in Directory.GetDirectories(dir))
                if (!skip.Contains(Path.GetFileName(d)))
                {
                    found.Add(Path.GetRelativePath(RepoRoot, d).Replace('\\', '/'));
                    Walk(d);
                }
            foreach (var f in Directory.GetFiles(dir))
                found.Add(Path.GetRelativePath(RepoRoot, f).Replace('\\', '/'));
        }
        Walk(RepoRoot);
        return found;
    }

    private static IReadOnlyList<string> ParseTrackedPaths(string output) =>
        output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static List<string> CaseOnlyClashes(IEnumerable<string> paths) =>
        paths.SelectMany(path =>
            {
                var segments = path.Split('/');
                return Enumerable.Range(1, segments.Length)
                    .Select(length => string.Join("/", segments.Take(length)));
            })
            .Distinct(StringComparer.Ordinal)
            .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(" vs ", group))
            .ToList();

    private static List<string> Offenders(Func<string, bool> badSegment) =>
        TrackedPaths()
            .Where(path => path.Split('/').Any(badSegment))
            .Distinct()
            .ToList();

    [Fact]
    public void Every_tracked_file_and_directory_name_uses_only_portable_characters()
    {
        var offenders = Offenders(seg => !Portable.IsMatch(seg));
        Assert.True(offenders.Count == 0,
            "Non-portable names (allowed: letters, digits, '.', '_', '-'): " + string.Join("; ", offenders));
    }

    [Fact]
    public void No_tracked_name_is_a_windows_reserved_device_name_or_ends_in_a_dot()
    {
        var offenders = Offenders(seg => WindowsReserved.IsMatch(seg) || seg.EndsWith('.'));
        Assert.True(offenders.Count == 0, "Windows-hostile names: " + string.Join("; ", offenders));
    }

    [Fact]
    public void No_two_tracked_paths_differ_only_by_case()
    {
        var clashes = CaseOnlyClashes(TrackedPaths());

        Assert.True(clashes.Count == 0, "Case-only path collisions: " + string.Join("; ", clashes));
    }

    [Fact]
    public void Tracked_paths_preserve_leading_and_trailing_whitespace()
    {
        Assert.Equal(new[] { " README.md", "README.md " }, ParseTrackedPaths(" README.md\r\nREADME.md \r\n"));
    }

    [Fact]
    public void Case_only_directory_names_are_reported()
    {
        var clashes = CaseOnlyClashes(["Topics/one.md", "topics/two.md"]);

        Assert.Contains(clashes, clash => clash.Contains("Topics", StringComparison.Ordinal)
            && clash.Contains("topics", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_knowledge_topic_id_is_a_lowercase_portable_file_name()
    {
        var sourceDir = Path.Combine(RepoRoot, "skills", "_source");
        var bad = Directory.GetFiles(sourceDir, "*.md")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(id => !Regex.IsMatch(id, @"^[a-z0-9][a-z0-9-]*$"))
            .ToList();

        Assert.True(bad.Count == 0, "Topic ids must be lowercase [a-z0-9-]: " + string.Join(", ", bad));
    }
}
