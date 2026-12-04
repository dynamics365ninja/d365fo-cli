using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.Analysis;

/// <summary>
/// Reviews what has changed in a working tree: the files <c>git diff</c> reports, and a small
/// rule engine over the AOT XML among them.
/// </summary>
/// <remarks>
/// The rules are deliberately shallow — regex and tree probes, not a compiler. The intent is a
/// fast "cheap pass" that tells a caller whether a deeper check (<c>bp check</c>, a build) is
/// worth its minutes. It lives in Core because "review my changes" is a question asked at least
/// as often through an agent as through a shell, and the shell was the only place that could
/// answer it.
/// </remarks>
public static class WorkspaceReview
{
    public static ToolResult<object> Diff(string? repoPath, string baseRev = "HEAD", string? headRev = null)
    {
        var start = string.IsNullOrWhiteSpace(repoPath) ? Directory.GetCurrentDirectory() : repoPath!;

        // Ask git where the work tree is rather than looking for a .git directory: in a linked
        // worktree (`git worktree add`) .git is a file, and from a subfolder there is no .git at
        // all. git diff names files relative to the top level, so that is the root to read from.
        if (!Directory.Exists(start))
            return NotAGitRepo(start);
        (int Exit, string StdOut, string StdErr) top;
        try { top = RunGit(new[] { "-C", start, "rev-parse", "--show-toplevel" }); }
        catch (System.ComponentModel.Win32Exception)
        {
            return ToolResult<object>.Fail("GIT_NOT_FOUND", "git could not be started.",
                "Install git and make sure it is on PATH.");
        }
        var repo = top.StdOut.Trim();
        if (top.Exit != 0 || repo.Length == 0)
            return NotAGitRepo(start);
        repo = Path.GetFullPath(repo);

        var args = new List<string> { "-C", repo, "--no-pager", "diff", "--name-only" };
        args.Add(string.IsNullOrWhiteSpace(baseRev) ? "HEAD" : baseRev);
        if (!string.IsNullOrEmpty(headRev)) args.Add(headRev!);

        var (exit, stdout, stderr) = RunGit(args);
        if (exit != 0)
            return ToolResult<object>.Fail("GIT_FAILED", stderr.Trim());

        var changed = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        // Against the working tree, a new object nobody has `git add`ed yet is as much a change
        // as an edited one — and an agent's new objects usually are exactly that.
        var untracked = new List<string>();
        if (string.IsNullOrEmpty(headRev))
        {
            var others = RunGit(new[] { "-C", repo, "ls-files", "--others", "--exclude-standard" });
            if (others.Exit == 0)
            {
                untracked = others.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(f => !changed.Contains(f, StringComparer.Ordinal)).ToList();
                changed.AddRange(untracked);
            }
        }

        var violations = new List<object>();
        var skipped = new List<string>();

        foreach (var rel in changed)
        {
            var full = Path.Combine(repo, rel);
            var table = rel.Contains("/AxTable/", StringComparison.Ordinal);
            var cls = rel.Contains("/AxClass/", StringComparison.Ordinal);
            if (!(table || cls) || !rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                skipped.Add(rel);
                continue;
            }

            string text;
            try { text = File.ReadAllText(full); } catch { skipped.Add(rel); continue; }

            if (table)
                InspectTableXml(rel, text, violations);
            if (cls)
                InspectClassXml(rel, text, violations);
        }

        return ToolResult<object>.Success(new
        {
            repo,
            baseRev,
            headRev,
            changedFiles = changed.Count,
            untrackedFiles = untracked.Count,
            violationCount = violations.Count,
            violations,
            // The rules read AxTable and AxClass XML only; everything else changed is named, so
            // "no violations" is not read as "every change was reviewed".
            notInspected = skipped.Count > 0 ? skipped : null,
        });
    }

    private static ToolResult<object> NotAGitRepo(string path) =>
        ToolResult<object>.Fail("NOT_A_GIT_REPO", $"{path} is not inside a git work tree.",
            "Pass a repository path (the root, a subfolder or a linked worktree), or run this from inside a git work tree.");

    public static void InspectTableXml(string path, string text, List<object> bag)
    {
        XDocument doc;
        try { doc = XDocument.Parse(text); }
        catch (Exception ex)
        {
            bag.Add(new { file = path, rule = "XML_PARSE", severity = "error", message = ex.Message });
            return;
        }
        // Real field definitions live only under AxTable/Fields/AxTableField*.
        // Never descend into <FieldGroups> — <AxTableFieldGroup> names and
        // <AxTableFieldGroupField><DataField> references are not fields and
        // must not be evaluated as such.
        var fieldsContainer = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        var fields = fieldsContainer?.Elements().Where(e => e.Name.LocalName.StartsWith("AxTableField", StringComparison.Ordinal))
            ?? Enumerable.Empty<XElement>();
        foreach (var f in fields)
        {
            var name = f.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value ?? "?";
            var edtValue = f.Elements().FirstOrDefault(e => e.Name.LocalName == "ExtendedDataType")?.Value;
            var enumValue = f.Elements().FirstOrDefault(e => e.Name.LocalName == "EnumType")?.Value;
            // EnumType is an equivalent, valid type declaration for AxTableFieldEnum
            // fields — either it or a non-empty ExtendedDataType satisfies the rule,
            // and both also carry an inherited label from their type definition.
            var hasTypeDeclaration = !string.IsNullOrWhiteSpace(edtValue) || !string.IsNullOrWhiteSpace(enumValue);
            var hasLabel = f.Elements().Any(e => e.Name.LocalName == "Label");
            if (!hasTypeDeclaration)
                bag.Add(new { file = path, rule = "FIELD_WITHOUT_EDT", severity = "warning", field = name, message = $"Field '{name}' has no ExtendedDataType; prefer typed EDTs over raw types." });
            if (!hasLabel && !hasTypeDeclaration)
                bag.Add(new { file = path, rule = "FIELD_WITHOUT_LABEL", severity = "info", field = name, message = $"Field '{name}' has no Label; required for user-facing fields." });
        }
    }

    private static readonly Regex HardcodedString = new(@"@""[^""]{3,}""", RegexOptions.Compiled);

    private static void InspectClassXml(string path, string text, List<object> bag)
    {
        foreach (Match m in HardcodedString.Matches(text))
        {
            bag.Add(new
            {
                file = path,
                rule = "HARDCODED_STRING",
                severity = "warning",
                snippet = m.Value,
                message = "Hard-coded string literal found; consider using a labeled resource.",
            });
        }
        if (text.Contains("str2Con(", StringComparison.Ordinal) && text.Contains("new Query", StringComparison.Ordinal))
        {
            bag.Add(new
            {
                file = path,
                rule = "DYNAMIC_QUERY",
                severity = "info",
                message = "Dynamic Query construction detected; ensure security checks are in place.",
            });
        }
    }

    /// <summary>
    /// Files under <paramref name="path"/> that differ from HEAD or are untracked (ignored files
    /// excluded), as <paramref name="path"/> joined with what git reports relative to it — so they
    /// compare with paths built from the same spelling (git resolves symlinks such as macOS's
    /// /var → /private/var, the caller's path may not). Null with the reason when git cannot answer.
    /// </summary>
    public static (IReadOnlyList<string>? Files, string? Error) ChangedFiles(string path)
    {
        try
        {
            var diff = RunGit(new[] { "-C", path, "--no-pager", "diff", "--name-only", "--relative", "HEAD", "--", "." });
            if (diff.Exit != 0) return (null, "git diff failed: " + diff.StdErr.Trim());
            var untracked = RunGit(new[] { "-C", path, "ls-files", "--others", "--exclude-standard", "--", "." });
            if (untracked.Exit != 0) return (null, "git ls-files failed: " + untracked.StdErr.Trim());

            return ((diff.StdOut + "\n" + untracked.StdOut)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(rel => Path.GetFullPath(Path.Combine(path, rel)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(), null);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (null, "git could not be started.");
        }
    }

    private static (int Exit, string StdOut, string StdErr) RunGit(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch git");
        var so = p.StandardOutput.ReadToEnd();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, so, se);
    }
}
