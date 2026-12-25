using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Bridge;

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
    /// <summary>The changed files and the rule findings among them.</summary>
    /// <param name="repoPath">A path inside the work tree, or null for the current directory.</param>
    /// <param name="baseRev">The revision to compare from.</param>
    /// <param name="headRev">The revision to compare to, or null for the working tree.</param>
    /// <param name="metadata">Also round-trip every changed AOT file through the metadata provider
    /// (<c>validate metadata</c>) and report the members it did not read. Needs the bridge.</param>
    public static ToolResult<object> Diff(string? repoPath, string baseRev = "HEAD", string? headRev = null,
        bool metadata = false)
    {
        if (!metadata) return Diff(repoPath, baseRev, headRev, roundTrip: null, skipReason: null);
        // The same gate and the same call as `validate metadata`, so the two never disagree about
        // a file. A disabled bridge answers every file with null, which the review reports as a
        // skip with the reason rather than as a pass.
        return BridgeGate.ShouldTry()
            ? Diff(repoPath, baseRev, headRev, xml => BridgeGate.TryValidateArtifact(null, xml), BridgeDidNotAnswer)
            : Diff(repoPath, baseRev, headRev, _ => null, BridgeNotEnabled);
    }

    internal const string BridgeNotEnabled =
        "The metadata provider is not enabled here, so no changed file was round-tripped.";

    internal const string BridgeDidNotAnswer =
        "The bridge did not answer, so the metadata check stopped.";

    internal const string BridgeHint =
        "Set D365FO_BRIDGE_ENABLED=1, D365FO_BRIDGE_PATH to D365FO.Bridge.exe and " +
        "D365FO_BIN_PATH to the folder holding Microsoft.Dynamics.AX.Metadata.dll, then run it again. " +
        "`d365fo doctor` reports which of the three is missing.";

    /// <summary>
    /// The review with the metadata round-trip as a seam: <paramref name="roundTrip"/> is
    /// <see cref="BridgeGate.TryValidateArtifact"/> in production and a fake in tests, so the
    /// check is testable on a machine with no bridge. Null skips the check. A null verdict means
    /// the provider did not answer, and <paramref name="skipReason"/> says why.
    /// </summary>
    internal static ToolResult<object> Diff(string? repoPath, string baseRev, string? headRev,
        Func<string, BridgeGate.MetadataVerdict?>? roundTrip, string? skipReason)
    {
        var failure = TryListChangedFiles(repoPath, baseRev, headRev, includeUntracked: false,
            fromMergeBase: false, out var repo, out var changed, out _);
        if (failure is not null) return failure;

        // Against the working tree, a new object nobody has `git add`ed yet is as much a change
        // as an edited one — and an agent's new objects usually are exactly that.
        var untracked = new List<string>();
        if (string.IsNullOrEmpty(headRev))
        {
            if (TryListChangedFiles(repoPath, baseRev, null, includeUntracked: true,
                    fromMergeBase: false, out _, out var withUntracked, out _) is { } untrackedFailure)
                return untrackedFailure;
            untracked = withUntracked.Where(f => !changed.Contains(f, StringComparer.Ordinal)).ToList();
            changed.AddRange(untracked);
        }

        var violations = new List<object>();
        var skipped = new List<string>();
        var roundTripped = new HashSet<string>(StringComparer.Ordinal);
        var metadataInvalid = 0;
        string? metadataSkipped = null;

        foreach (var rel in changed)
        {
            var full = Path.Combine(repo, rel);

            if (roundTrip is not null && metadataSkipped is null && IsAotXml(rel) && File.Exists(full))
            {
                string xml;
                try { xml = File.ReadAllText(full); } catch (IOException) { xml = ""; }
                if (xml.Length > 0)
                {
                    var verdict = roundTrip(xml);
                    if (verdict is null)
                    {
                        // Stop at the first file the provider does not answer: the files after it
                        // would be skipped for the same reason, one by one.
                        metadataSkipped = skipReason ?? BridgeDidNotAnswer;
                    }
                    else
                    {
                        roundTripped.Add(rel);
                        if (!verdict.Valid)
                        {
                            metadataInvalid++;
                            violations.Add(MetadataViolation(rel, verdict));
                        }
                    }
                }
            }
            var table = rel.Contains("/AxTable/", StringComparison.Ordinal);
            var cls = rel.Contains("/AxClass/", StringComparison.Ordinal);
            if (!(table || cls) || !rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                // A file the provider read back is reviewed, even when no rule reads it.
                if (!roundTripped.Contains(rel)) skipped.Add(rel);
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
            // Present only when the check was asked for. A skip is stated with its fix, never
            // left to look like a clean pass.
            metadata = roundTrip is null ? null : (object)new
            {
                @checked = roundTripped.Count,
                invalid = metadataInvalid,
                skipped = metadataSkipped is not null,
                reason = metadataSkipped,
                hint = metadataSkipped is not null ? BridgeHint : null,
            },
        });
    }

    /// <summary>
    /// An AOT object file: <c>…/Ax&lt;Type&gt;/&lt;Name&gt;.xml</c>. Descriptors, label text and
    /// anything outside an Ax folder are not metadata the provider reads as an object.
    /// </summary>
    internal static bool IsAotXml(string rel)
    {
        if (!rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = rel.Split('/');
        return parts.Length >= 2
               && parts[^2].StartsWith("Ax", StringComparison.Ordinal)
               && parts[^2].Length > 2 && char.IsUpper(parts[^2][2]);
    }

    private static object MetadataViolation(string file, BridgeGate.MetadataVerdict v) => new
    {
        file,
        rule = "METADATA_ROUNDTRIP",
        severity = "error",
        rootElement = v.RootElement,
        errorCode = v.ErrorCode,
        dropped = v.Dropped.Count > 0 ? v.Dropped : null,
        message = !v.Deserialized
            ? $"The metadata provider cannot read this file: {v.ErrorCode} {v.ErrorMessage}".TrimEnd()
            : $"The metadata provider dropped {v.Dropped.Count} member(s) on read: a member written after one the " +
              "reader reads later, or one the type does not declare. The build stays clean and the value is lost.",
    };

    /// <summary>
    /// The files <c>git diff --name-only</c> reports from <paramref name="baseRev"/> to
    /// <paramref name="headRev"/> (the working tree when it is empty), relative to the top of the
    /// work tree that holds <paramref name="repoPath"/> (the current directory when empty).
    /// </summary>
    /// <param name="repoPath">A path inside the work tree, or null for the current directory.</param>
    /// <param name="baseRev">The revision to compare from. Empty means <c>HEAD</c>.</param>
    /// <param name="headRev">The revision to compare to, or null for the working tree.</param>
    /// <param name="includeUntracked">Also list untracked files that are not ignored, when comparing
    /// to the working tree. <c>git diff</c> alone does not see a file that was never added.</param>
    /// <param name="fromMergeBase">Compare from the merge base of <paramref name="baseRev"/> and the
    /// compared side, so that what the base branch changed since the fork is not listed. A
    /// <c>HEAD</c> base is its own merge base.</param>
    /// <param name="repo">The top of the work tree.</param>
    /// <param name="files">The changed files, with forward slashes.</param>
    /// <param name="mergeBase">The commit compared from when <paramref name="fromMergeBase"/> found
    /// one, else null.</param>
    /// <returns>Null on success, else the failure to return.</returns>
    public static ToolResult<object>? TryListChangedFiles(string? repoPath, string baseRev, string? headRev,
        bool includeUntracked, bool fromMergeBase, out string repo, out List<string> files, out string? mergeBase)
    {
        mergeBase = null;
        repo = "";
        files = new List<string>();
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
        var root = top.StdOut.Trim();
        if (top.Exit != 0 || root.Length == 0)
            return NotAGitRepo(start);
        repo = Path.GetFullPath(root);

        // git reads a revision that starts with '-' as an option (--output=<file> writes a file),
        // and both revisions come from an MCP caller too.
        foreach (var rev in new[] { baseRev, headRev })
            if (rev is not null && rev.StartsWith('-'))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{rev}' is not a revision.",
                    "Pass a branch, tag or commit.");

        var from = string.IsNullOrWhiteSpace(baseRev) ? "HEAD" : baseRev;
        if (fromMergeBase && from != "HEAD")
        {
            var verify = RunGit(new[] { "-C", repo, "rev-parse", "--verify", "--quiet", from + "^{commit}" });
            if (verify.Exit != 0)
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{from}' is not a commit in {repo}.",
                    "Check the name with `git rev-parse " + from + "`. Fetch first if it is a remote branch.");
            var to = string.IsNullOrEmpty(headRev) ? "HEAD" : headRev;
            var found = RunGit(new[] { "-C", repo, "merge-base", from, to });
            if (found.Exit != 0)
                return ToolResult<object>.Fail(D365FoErrorCodes.GitFailed,
                    $"'{from}' and '{to}' have no merge base.", found.StdErr.Trim());
            from = mergeBase = found.StdOut.Trim();
        }

        var args = new List<string> { "-C", repo, "--no-pager", "diff", "--name-only" };
        args.Add(from);
        if (!string.IsNullOrEmpty(headRev)) args.Add(headRev!);
        args.Add("--");

        var (exit, stdout, stderr) = RunGit(args);
        if (exit != 0)
            return ToolResult<object>.Fail("GIT_FAILED", stderr.Trim());
        files = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        if (includeUntracked && string.IsNullOrEmpty(headRev))
        {
            var (uExit, uOut, uErr) = RunGit(new[] { "-C", repo, "ls-files", "--others", "--exclude-standard" });
            if (uExit != 0)
                return ToolResult<object>.Fail("GIT_FAILED", uErr.Trim());
            foreach (var f in uOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!files.Contains(f, StringComparer.Ordinal)) files.Add(f);
        }
        return null;
    }

    internal static ToolResult<object> NotAGitRepo(string path) =>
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
    /// Files under <paramref name="path"/> that differ from <paramref name="baseRef"/> (HEAD when
    /// omitted) or are untracked (ignored files excluded), as <paramref name="path"/> joined with
    /// what git reports relative to it — so they compare with paths built from the same spelling
    /// (git resolves symlinks such as macOS's /var → /private/var, the caller's path may not).
    /// Null with the reason when git cannot answer.
    /// </summary>
    public static (IReadOnlyList<string>? Files, string? Error) ChangedFiles(string path, string? baseRef = null)
    {
        var rev = string.IsNullOrWhiteSpace(baseRef) ? "HEAD" : baseRef.Trim();
        // git reads a revision that starts with '-' as an option.
        if (rev.StartsWith('-')) return (null, $"'{rev}' is not a git revision");
        try
        {
            var diff = RunGit(new[] { "-C", path, "--no-pager", "diff", "--name-only", "--relative", rev, "--", "." });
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

    internal static (int Exit, string StdOut, string StdErr) RunGit(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // git writes file content and paths as UTF-8, not in the console code page.
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch git");
        // Both pipes at once: a warning per file on stderr fills its buffer and blocks git
        // while stdout is still being read.
        var se = p.StandardError.ReadToEndAsync();
        var so = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, so, se.GetAwaiter().GetResult());
    }
}
