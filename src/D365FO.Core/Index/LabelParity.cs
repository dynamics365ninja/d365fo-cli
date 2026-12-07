using System.Diagnostics;
using System.Text;

namespace D365FO.Core.Index;

/// <summary>
/// <c>d365fo labels audit --base &lt;ref&gt;</c>: the label changes a branch made in some languages
/// and not in the others, compared with the merge base of <c>ref</c> and <c>HEAD</c>.
/// </summary>
/// <remarks>
/// The untranslated check reports every key missing in some language, including old debt. In a
/// pull request the question is narrower: did this change leave a language behind? Three cases:
/// <list type="bullet">
/// <item><description><b>Added</b>: a key the branch added in some languages and that is missing in others.</description></item>
/// <item><description><b>Changed</b>: a key whose text the branch changed in some languages while the
/// others kept the old text, so their translation may no longer match.</description></item>
/// <item><description><b>Removed</b>: a key the branch removed from some languages and kept in others.</description></item>
/// </list>
/// The base side is read with <c>git show</c> from the merge base, the branch side from the working
/// tree, so uncommitted edits count.
/// </remarks>
public static class LabelParity
{
    /// <summary>A label file's text per language: language → key → text.</summary>
    internal sealed class Texts
    {
        internal Dictionary<string, Dictionary<string, Dictionary<string, string>>> Files { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        internal Dictionary<string, Dictionary<string, string>> File(string file)
        {
            if (!Files.TryGetValue(file, out var langs))
                Files[file] = langs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            return langs;
        }
    }

    /// <summary>The findings, each list capped at the caller's limit, and the complete counts.</summary>
    public sealed record Result(
        string Base, string MergeBase,
        IReadOnlyList<object> Added, int AddedCount,
        IReadOnlyList<object> Changed, int ChangedCount,
        IReadOnlyList<object> Removed, int RemovedCount);

    /// <summary>
    /// Compare the model's label files on disk with the same files at the merge base of
    /// <paramref name="baseRef"/> and <c>HEAD</c>. Null with <paramref name="error"/> set when the
    /// folder is not in a git repository or the ref does not resolve.
    /// </summary>
    public static Result? Run(string modelRoot, string baseRef, int limit, out string? error)
    {
        error = null;
        var top = Git(modelRoot, "rev-parse", "--show-toplevel");
        if (top.Exit != 0)
        {
            error = $"The model folder is not in a git repository: {modelRoot}.";
            return null;
        }
        var repoRoot = top.Out.Trim();
        // git would read a ref that starts with '-' as one of its options, and the ref comes from
        // an MCP caller too.
        if (baseRef.StartsWith('-'))
        {
            error = $"'{baseRef}' is not a revision.";
            return null;
        }
        var mergeBase = Git(repoRoot, "merge-base", baseRef, "HEAD");
        if (mergeBase.Exit != 0)
        {
            error = $"'{baseRef}' does not resolve to a commit with a common ancestor of HEAD. {mergeBase.Err.Trim()}";
            return null;
        }
        var commit = mergeBase.Out.Trim();

        var now = ReadDisk(modelRoot);
        var then = ReadCommit(repoRoot, commit, modelRoot);
        return Compare(baseRef, commit, then, now, limit);
    }

    /// <summary>The comparison itself, apart from git, so it can be tested on its own.</summary>
    internal static Result Compare(string baseRef, string mergeBase, Texts then, Texts now, int limit)
    {
        var added = new List<object>();
        var changed = new List<object>();
        var removed = new List<object>();
        int addedCount = 0, changedCount = 0, removedCount = 0;

        foreach (var (file, langsNow) in now.Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            then.Files.TryGetValue(file, out var langsThen);
            langsThen ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var languages = langsNow.Keys.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
            if (languages.Count < 2) continue;

            var keys = langsNow.Values.SelectMany(k => k.Keys)
                .Concat(langsThen.Where(l => langsNow.ContainsKey(l.Key)).SelectMany(l => l.Value.Keys))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var label = $"@{file}:{key}";
                List<string> addedIn = [], changedIn = [], keptIn = [], removedIn = [], missingIn = [];
                foreach (var lang in languages)
                {
                    var hasNow = langsNow[lang].TryGetValue(key, out var textNow);
                    string? textThen = null;
                    var hadThen = langsThen.TryGetValue(lang, out var oldKeys) && oldKeys.TryGetValue(key, out textThen);

                    if (hasNow && !hadThen) addedIn.Add(lang);
                    else if (hasNow && hadThen && !string.Equals(textNow, textThen, StringComparison.Ordinal)) changedIn.Add(lang);
                    else if (hasNow && hadThen) keptIn.Add(lang);
                    else if (!hasNow && hadThen) removedIn.Add(lang);
                    if (!hasNow) missingIn.Add(lang);
                }

                var present = languages.Except(missingIn, StringComparer.OrdinalIgnoreCase).ToList();
                if (addedIn.Count > 0 && missingIn.Count > 0)
                {
                    addedCount++;
                    if (added.Count < limit) added.Add(new { label, addedIn, missingIn });
                }
                if (changedIn.Count > 0 && keptIn.Count > 0)
                {
                    changedCount++;
                    if (changed.Count < limit) changed.Add(new { label, changedIn, unchangedIn = keptIn });
                }
                if (removedIn.Count > 0 && present.Count > 0)
                {
                    removedCount++;
                    if (removed.Count < limit) removed.Add(new { label, removedIn, stillIn = present });
                }
            }
        }

        return new Result(baseRef, mergeBase, added, addedCount, changed, changedCount, removed, removedCount);
    }

    /// <summary>The model's label files in the working tree.</summary>
    internal static Texts ReadDisk(string modelRoot)
    {
        var texts = new Texts();
        var folder = Path.Combine(modelRoot, "AxLabelFile");
        if (!Directory.Exists(folder)) return texts;
        foreach (var path in Directory.EnumerateFiles(folder, "*.label.txt", SearchOption.AllDirectories))
        {
            if (Split(Path.GetFileName(path)) is not { } id) continue;
            Parse(File.ReadAllText(path), texts.File(id.File), id.Language);
        }
        return texts;
    }

    /// <summary>The model's label files at <paramref name="commit"/>.</summary>
    private static Texts ReadCommit(string repoRoot, string commit, string modelRoot)
    {
        var texts = new Texts();
        var folder = Path.GetRelativePath(repoRoot, Path.Combine(modelRoot, "AxLabelFile")).Replace('\\', '/');
        var list = Git(repoRoot, "ls-tree", "-r", "--name-only", commit, "--", folder);
        if (list.Exit != 0) return texts;
        foreach (var path in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!path.EndsWith(".label.txt", StringComparison.OrdinalIgnoreCase)) continue;
            if (Split(path[(path.LastIndexOf('/') + 1)..]) is not { } id) continue;
            var show = Git(repoRoot, "show", $"{commit}:{path}");
            if (show.Exit == 0) Parse(show.Out, texts.File(id.File), id.Language);
        }
        return texts;
    }

    /// <summary><c>&lt;File&gt;.&lt;lang&gt;.label.txt</c> → file and language.</summary>
    private static (string File, string Language)? Split(string name)
    {
        if (!name.EndsWith(".label.txt", StringComparison.OrdinalIgnoreCase)) return null;
        var stem = name[..^".label.txt".Length];
        var dot = stem.LastIndexOf('.');
        return dot <= 0 ? null : (stem[..dot], stem[(dot + 1)..]);
    }

    /// <summary>
    /// <c>Key=Text</c> lines into <paramref name="file"/>[<paramref name="language"/>]. A comment
    /// line under a key starts with whitespace and <c>;</c>, and a comment change is not a text change.
    /// </summary>
    internal static void Parse(string content, Dictionary<string, Dictionary<string, string>> file, string language)
    {
        if (!file.TryGetValue(language, out var keys))
            file[language] = keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == ';') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim().TrimStart('﻿');
            if (key.Length > 0) keys[key] = line[(eq + 1)..];
        }
    }

    private static (int Exit, string Out, string Err) Git(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // A non-ASCII path must come back as it is, not quoted and escaped.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=off");
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return (-1, "", "git did not start.");
            var err = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, output, err.Result);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, "", $"git is not on PATH: {ex.Message}");
        }
    }
}
