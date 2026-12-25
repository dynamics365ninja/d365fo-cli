using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using D365FO.Core.Validation;

namespace D365FO.Core.Index;

/// <summary>
/// <c>d365fo labels audit</c> (issue #272): the label mistakes an ISV model ships, found before a
/// user sees them.
/// </summary>
/// <remarks>
/// <para>
/// Four checks, each answered where the answer is complete:
/// </para>
/// <list type="bullet">
/// <item><description><b>Undefined</b>: a label token the model uses, in a metadata property or in
/// an X++ string literal, that no label file defines. Every property counts, not only the
/// <c>Label</c> columns. Its own label files are read from disk in every language; every other
/// model's from the index.</description></item>
/// <item><description><b>Untranslated</b>: a key of one of the model's label files that exists in
/// some of the file's languages and not in others. Read from disk, because the index holds only the
/// configured <c>D365FO_LABEL_LANGUAGES</c>.</description></item>
/// <item><description><b>Unused</b>: a key of the model's label files that nothing in the model
/// refers to. With <c>allModels</c>, also nothing in the index: the <c>Label</c> columns of every
/// model, and the method bodies of every model in the source index.</description></item>
/// <item><description><b>Duplicates</b>: keys of one label file that carry the same text in the
/// same language, so a translator translates it twice and the two drift apart, and a key defined
/// twice in one file, where only one of the two texts is ever shown. Read from disk.</description></item>
/// </list>
/// <para>
/// The model's uses come from the index when its last extract recorded them (source-indexed
/// models, see <see cref="MetadataRepository.LabelUsesOf"/>): a file whose size and write time
/// still match the indexed ones is answered from there, every other file of the model (changed,
/// new, or the whole model when it was not recorded) is read from disk. Both give the same uses
/// in the same order, so the findings do not depend on which answered; <c>scanned.usesFrom</c>
/// says which did.
/// </para>
/// <para>
/// Whether a defining label file is in a package the model references is not checked: the index
/// does not record which package a label file belongs to, so a label of an unreferenced model reads
/// as defined. The build reports that case; the audit reports the ones the build cannot (a key
/// missing in one language, a key nobody uses) and the ones xppbp misreports.
/// </para>
/// </remarks>
public static class LabelAudit
{
    /// <summary>A label reference in a code string or text: <c>@File:Key</c> or a legacy <c>@SYS12345</c>.</summary>
    internal static readonly Regex Token = new(
        @"(?<![\w@:])@(?:[A-Za-z_]\w*:[\w.\-]*\w|[A-Za-z]+\d+)(?![\w:])",
        RegexOptions.CultureInvariant);

    /// <summary>A property value that is exactly one label reference.</summary>
    private static readonly Regex WholeToken = new(
        @"^@(?:[A-Za-z_]\w*:[\w.\-]*\w|[A-Za-z]+\d+)$",
        RegexOptions.CultureInvariant);

    /// <summary>Elements whose text is X++, where a label is only a label inside a string literal.</summary>
    private static readonly HashSet<string> CodeElements = new(StringComparer.Ordinal) { "Source", "Declaration" };

    /// <summary>One place a label token is used.</summary>
    /// <param name="Kind">AOT kind of the object (<c>Table</c>, <c>Class</c>, <c>MenuItemDisplay</c>).</param>
    /// <param name="Object">The object.</param>
    /// <param name="Element">Path inside the object (<c>Fields/AccountNum</c>), or null for the object itself.</param>
    /// <param name="Property">The property that holds the token, or <c>Source</c> for X++.</param>
    /// <param name="Method">The method, for a use in X++.</param>
    public sealed record Use(string Kind, string Object, string? Element, string Property, string? Method);

    /// <summary>The uses of one XML file, with the size and write time they were read at.</summary>
    /// <param name="Path">The file.</param>
    /// <param name="LastWriteUtcTicks">Its last write time (UTC ticks) when it was read.</param>
    /// <param name="Length">Its size in bytes when it was read.</param>
    /// <param name="Uses">The tokens it uses, in document order.</param>
    public sealed record FileUses(string Path, long LastWriteUtcTicks, long Length, IReadOnlyList<(string Token, Use Use)> Uses);

    /// <summary>The model's label files as read from disk: file → language → keys.</summary>
    public sealed class LabelFiles
    {
        internal Dictionary<string, Dictionary<string, HashSet<string>>> Files { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        internal void Add(string file, string language, string key)
        {
            if (!Files.TryGetValue(file, out var langs))
                Files[file] = langs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (!langs.TryGetValue(language, out var keys))
                langs[language] = keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            keys.Add(key);
        }

        internal void Touch(string file, string language)
        {
            if (!Files.TryGetValue(file, out var langs))
                Files[file] = langs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (!langs.ContainsKey(language))
                langs[language] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        internal bool Defines(string file, string key) =>
            Files.TryGetValue(file, out var langs) && langs.Values.Any(k => k.Contains(key));
    }

    /// <summary>Which checks to run.</summary>
    [Flags]
    public enum Checks
    {
        /// <summary>Tokens no label file defines.</summary>
        Undefined = 1,

        /// <summary>Keys missing in some of their file's languages.</summary>
        Untranslated = 2,

        /// <summary>Keys nothing refers to.</summary>
        Unused = 4,

        /// <summary>Keys with the same text in one file and language, and keys defined twice.</summary>
        Duplicates = 8,

        /// <summary>All four.</summary>
        All = Undefined | Untranslated | Unused | Duplicates,
    }

    /// <summary>
    /// The CLI and MCP entry: find the model's folder under the configured packages roots (or take
    /// <paramref name="path"/>), parse <paramref name="checks"/>, and run.
    /// </summary>
    /// <param name="repo">The index, or null when there is none.</param>
    /// <param name="model">The model audited.</param>
    /// <param name="path">Its folder, when the caller names it instead of the model being looked up.</param>
    /// <param name="checks">Comma-separated <c>undefined</c>, <c>untranslated</c>, <c>unused</c>, <c>duplicates</c>; all when empty.</param>
    /// <param name="allModels">Count a use anywhere in the index for the unused check.</param>
    /// <param name="limit">Findings listed per check.</param>
    /// <param name="baseRef">A git ref. Adds <c>parity</c>: the label changes since the merge base of the
    /// ref and <c>HEAD</c> made in some languages and not in the others (see <see cref="LabelParity"/>).</param>
    public static ToolResult<object> Run(
        MetadataRepository? repo, string? model, string? path, string? checks, bool allModels, int limit,
        string? baseRef = null)
    {
        if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(path))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <MODEL> (MCP: `model`), or --path <MODEL FOLDER>.");
        }

        var selected = Checks.All;
        if (!string.IsNullOrWhiteSpace(checks))
        {
            selected = 0;
            foreach (var part in checks.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<Checks>(part, ignoreCase: true, out var one) || one == Checks.All)
                {
                    return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown check '{part}'.",
                        "Checks: undefined, untranslated, unused, duplicates (comma-separated; all when omitted).");
                }
                selected |= one;
            }
        }

        var (name, root, failure) = ResolveModel(model, path);
        if (failure is not null) return failure;
        return Run(repo, name!, root!, selected, allModels, limit, baseRef);
    }

    /// <summary>
    /// The model's name and folder: <paramref name="path"/> when given, else the folder called
    /// <paramref name="model"/> under the configured packages roots.
    /// </summary>
    internal static (string? Name, string? Root, ToolResult<object>? Failure) ResolveModel(string? model, string? path)
    {
        if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(path))
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <MODEL> (MCP: `model`), or --path <MODEL FOLDER>."));
        }

        string? root = path;
        if (string.IsNullOrWhiteSpace(root))
        {
            var cfg = D365FoSettings.FromEnvironment();
            var roots = new List<string?>(cfg.CustomPackagesPaths) { cfg.PackagesPath };
            root = IndexSync.FindModelDir(roots, model!);
            if (root is null)
            {
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
                    $"No model folder called '{model}' under the configured packages roots.",
                    "Check the name with `d365fo models list`, or pass --path <MODEL FOLDER>."));
            }
        }

        var name = string.IsNullOrWhiteSpace(model) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(root!)) : model!;
        return (name, root, null);
    }

    /// <summary>Run the audit for one model.</summary>
    /// <param name="repo">The index, for every other model's labels and, with <paramref name="allModels"/>, their uses.</param>
    /// <param name="model">The model audited.</param>
    /// <param name="modelRoot">Its folder: <c>&lt;package&gt;\&lt;model&gt;</c>, holding the <c>Ax*</c> folders.</param>
    /// <param name="checks">Which checks to run.</param>
    /// <param name="allModels">Count a use anywhere in the index, not only in the model, for the unused check.</param>
    /// <param name="limit">Findings listed per check; the counts are always complete.</param>
    /// <param name="baseRef">A git ref to compare the label files with, or null.</param>
    public static ToolResult<object> Run(
        MetadataRepository? repo, string model, string modelRoot, Checks checks = Checks.All,
        bool allModels = false, int limit = 50, string? baseRef = null)
    {
        if (!Directory.Exists(modelRoot))
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound, $"No model folder at {modelRoot}.");
        limit = Math.Clamp(limit, 1, 1000);
        var warnings = new List<string>();

        LabelParity.Result? parity = null;
        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            parity = LabelParity.Run(modelRoot, baseRef.Trim(), limit, out var gitError);
            if (parity is null)
                return ToolResult<object>.Fail(D365FoErrorCodes.GitFailed, gitError!,
                    "Pass a branch, tag or commit that shares history with HEAD, for example --base origin/main.");
        }

        var files = ReadLabelFiles(modelRoot);
        var (uses, filesScanned, filesFromIndex, filesFromDisk, usesNote) = CollectUses(repo, model, modelRoot);

        // ---- 1. Undefined ----
        var undefined = new List<object>();
        var undefinedCount = 0;
        if (checks.HasFlag(Checks.Undefined))
        {
            if (repo is null)
                warnings.Add("No index: a token is checked against the model's own label files only, so a label of another model reads as undefined.");

            var indexed = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (token, at) in uses.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (IsDefined(token, files, repo, indexed)) continue;
                undefinedCount++;
                if (undefined.Count < limit)
                    undefined.Add(new { label = token, uses = at.Count, usedIn = at.Take(5).ToList() });
            }
        }

        // ---- 2. Untranslated ----
        var untranslated = new List<object>();
        var untranslatedCount = 0;
        if (checks.HasFlag(Checks.Untranslated))
        {
            foreach (var (file, langs) in files.Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (langs.Count < 2) continue;
                var allKeys = langs.Values.SelectMany(k => k).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var key in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    var missing = langs.Where(l => !l.Value.Contains(key)).Select(l => l.Key)
                        .OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
                    if (missing.Count == 0) continue;
                    untranslatedCount++;
                    if (untranslated.Count < limit)
                    {
                        untranslated.Add(new
                        {
                            label = $"@{file}:{key}",
                            missingIn = missing,
                            presentIn = langs.Keys.Except(missing, StringComparer.OrdinalIgnoreCase)
                                .OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList(),
                        });
                    }
                }
            }
        }

        // ---- 3. Unused ----
        var unused = new List<object>();
        var unusedCount = 0;
        object? unusedScope = null;
        if (checks.HasFlag(Checks.Unused))
        {
            var found = Unused(repo, model, files, uses, allModels, warnings);
            unusedScope = found.Scope;
            unusedCount = found.Labels.Count;
            unused.AddRange(found.Labels.Take(limit).Select(l => $"@{l.File}:{l.Key}"));
        }

        // ---- 4. Duplicates ----
        var duplicates = new List<object>();
        var duplicateKeys = new List<object>();
        int duplicatesCount = 0, duplicateKeysCount = 0;
        if (checks.HasFlag(Checks.Duplicates))
        {
            var entries = ReadLabelEntries(modelRoot);
            foreach (var group in entries
                         .GroupBy(e => (e.File, e.Language, e.Text), TextKeyComparer.Instance)
                         .Select(g => (g.Key, Keys: g.Select(e => e.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
                         .Where(g => g.Keys.Count > 1 && g.Key.Text.Length > 0)
                         .OrderBy(g => g.Key.File, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(g => g.Key.Language, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(g => g.Key.Text, StringComparer.Ordinal))
            {
                duplicatesCount++;
                if (duplicates.Count < limit)
                {
                    duplicates.Add(new
                    {
                        file = group.Key.File,
                        language = group.Key.Language,
                        text = group.Key.Text,
                        labels = group.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                            .Select(k => $"@{group.Key.File}:{k}").ToList(),
                    });
                }
            }

            foreach (var group in entries
                         .GroupBy(e => (e.File, e.Language, e.Key), KeyComparer.Instance)
                         .Where(g => g.Count() > 1)
                         .OrderBy(g => g.Key.File, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(g => g.Key.Key, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(g => g.Key.Language, StringComparer.OrdinalIgnoreCase))
            {
                duplicateKeysCount++;
                if (duplicateKeys.Count < limit)
                {
                    duplicateKeys.Add(new
                    {
                        label = $"@{group.Key.File}:{group.Key.Key}",
                        language = group.Key.Language,
                        lines = group.Select(e => e.Line).ToList(),
                        texts = group.Select(e => e.Text).ToList(),
                    });
                }
            }
        }

        var data = new
        {
            model,
            counts = new
            {
                undefined = checks.HasFlag(Checks.Undefined) ? undefinedCount : (int?)null,
                untranslated = checks.HasFlag(Checks.Untranslated) ? untranslatedCount : (int?)null,
                unused = checks.HasFlag(Checks.Unused) ? unusedCount : (int?)null,
                duplicates = checks.HasFlag(Checks.Duplicates) ? duplicatesCount : (int?)null,
                duplicateKeys = checks.HasFlag(Checks.Duplicates) ? duplicateKeysCount : (int?)null,
            },
            scanned = new
            {
                xmlFiles = filesScanned,
                usesFrom = new { index = filesFromIndex, disk = filesFromDisk, note = usesNote },
                labelTokensUsed = uses.Count,
                labelFiles = files.Files.Select(f => new
                {
                    file = f.Key,
                    languages = f.Value.Keys.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList(),
                    keys = f.Value.Values.SelectMany(k => k).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                }).OrderBy(f => f.file, StringComparer.OrdinalIgnoreCase).ToList(),
            },
            undefined = checks.HasFlag(Checks.Undefined) ? undefined : null,
            untranslated = checks.HasFlag(Checks.Untranslated) ? untranslated : null,
            unused = checks.HasFlag(Checks.Unused) ? unused : null,
            unusedScope,
            duplicates = checks.HasFlag(Checks.Duplicates) ? duplicates : null,
            duplicateKeys = checks.HasFlag(Checks.Duplicates) ? duplicateKeys : null,
            parity = parity is null ? null : new
            {
                @base = parity.Base,
                mergeBase = parity.MergeBase,
                counts = new { added = parity.AddedCount, changed = parity.ChangedCount, removed = parity.RemovedCount },
                added = parity.Added,
                changed = parity.Changed,
                removed = parity.Removed,
            },
            truncated = undefinedCount > undefined.Count || untranslatedCount > untranslated.Count || unusedCount > unused.Count
                || duplicatesCount > duplicates.Count || duplicateKeysCount > duplicateKeys.Count
                || (parity is not null && (parity.AddedCount > parity.Added.Count || parity.ChangedCount > parity.Changed.Count
                    || parity.RemovedCount > parity.Removed.Count))
                ? true : (bool?)null,
        };
        return ToolResult<object>.Success(data, warnings.Count > 0 ? warnings : null);
    }

    /// <summary>A label key nothing uses: its file and key.</summary>
    public sealed record UnusedLabel(string File, string Key);

    /// <summary>The unused keys of the model's label files, and where uses were looked for.</summary>
    /// <param name="Labels">Every unused key, ordered by file and key.</param>
    /// <param name="Scope">With <c>allModels</c>: how much of the index was searched, or null.</param>
    /// <param name="ModelsWithoutSourceIndex">Models whose X++ the index does not hold.</param>
    internal sealed record UnusedResult(IReadOnlyList<UnusedLabel> Labels, object? Scope, IReadOnlyList<string> ModelsWithoutSourceIndex);

    /// <summary>
    /// The keys of <paramref name="files"/> that no use in <paramref name="uses"/> names, and with
    /// <paramref name="allModels"/> none in the index either.
    /// </summary>
    internal static UnusedResult Unused(
        MetadataRepository? repo, string model, LabelFiles files, IReadOnlyDictionary<string, List<Use>> uses,
        bool allModels, List<string> warnings)
    {
        var used = uses.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        object? scope = null;
        IReadOnlyList<string> notSourceIndexed = Array.Empty<string>();
        if (allModels)
        {
            if (repo is null)
            {
                warnings.Add("--all-models needs the index; only the model's own uses were counted.");
            }
            else
            {
                var (fromIndex, notIndexed) = UsesElsewhere(repo, files.Files.Keys, model);
                used.UnionWith(fromIndex);
                notSourceIndexed = notIndexed;
                scope = new
                {
                    models = "all indexed",
                    modelsWithoutSourceIndex = notIndexed.Count,
                    note = notIndexed.Count == 0
                        ? null
                        : $"The X++ of {notIndexed.Count} model(s) is not in the source index, so a use in their code is not seen "
                          + "(their metadata Label properties are). `d365fo index sync <Model> --index-source` adds a model's code.",
                };
            }
        }

        // A legacy `@SYS12345` names file SYS, whose lines spell the key `@SYS12345` themselves.
        foreach (var token in used.Where(t => !t.Contains(':')).ToList())
        {
            var (file, keys) = Parse(token);
            used.UnionWith(keys.Select(k => $"@{file}:{k}"));
        }

        var result = new List<UnusedLabel>();
        foreach (var (file, langs) in files.Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            var keys = langs.Values.SelectMany(k => k).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (!used.Contains($"@{file}:{key}")) result.Add(new UnusedLabel(file, key));
            }
        }
        return new UnusedResult(result, scope, notSourceIndexed);
    }

    /// <summary>One <c>Key=Text</c> line of a label file.</summary>
    internal sealed record LabelEntry(string File, string Language, string Key, string Text, int Line);

    /// <summary>Every <c>Key=Text</c> line of the model's label files, with its line number, duplicates kept.</summary>
    internal static List<LabelEntry> ReadLabelEntries(string modelRoot)
    {
        var result = new List<LabelEntry>();
        var folder = Path.Combine(modelRoot, "AxLabelFile");
        if (!Directory.Exists(folder)) return result;

        foreach (var path in Directory.EnumerateFiles(folder, "*.label.txt", SearchOption.AllDirectories)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileName(path)[..^".label.txt".Length];
            var dot = stem.LastIndexOf('.');
            if (dot <= 0) continue;
            var file = stem[..dot];
            var language = stem[(dot + 1)..];

            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == ';') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim().TrimStart('\uFEFF');
                if (key.Length > 0) result.Add(new LabelEntry(file, language, key, line[(eq + 1)..].Trim(), number));
            }
        }
        return result;
    }

    /// <summary>File and language without case, text exactly: two texts that differ in case are two labels.</summary>
    private sealed class TextKeyComparer : IEqualityComparer<(string File, string Language, string Text)>
    {
        public static readonly TextKeyComparer Instance = new();

        public bool Equals((string File, string Language, string Text) x, (string File, string Language, string Text) y) =>
            string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Language, y.Language, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Text, y.Text, StringComparison.Ordinal);

        public int GetHashCode((string File, string Language, string Text) o) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.File),
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.Language),
            StringComparer.Ordinal.GetHashCode(o.Text));
    }

    /// <summary>File, language and key without case, as the label compiler compares keys.</summary>
    private sealed class KeyComparer : IEqualityComparer<(string File, string Language, string Key)>
    {
        public static readonly KeyComparer Instance = new();

        public bool Equals((string File, string Language, string Key) x, (string File, string Language, string Key) y) =>
            string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Language, y.Language, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string File, string Language, string Key) o) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.File),
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.Language),
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.Key));
    }

    /// <summary>
    /// The model's <c>*.label.txt</c> files under <c>AxLabelFile/LabelResources/&lt;lang&gt;/</c>,
    /// named <c>&lt;File&gt;.&lt;lang&gt;.label.txt</c>.
    /// </summary>
    internal static LabelFiles ReadLabelFiles(string modelRoot)
    {
        var result = new LabelFiles();
        var folder = Path.Combine(modelRoot, "AxLabelFile");
        if (!Directory.Exists(folder)) return result;

        foreach (var path in Directory.EnumerateFiles(folder, "*.label.txt", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            var stem = name[..^".label.txt".Length];
            var dot = stem.LastIndexOf('.');
            if (dot <= 0) continue;
            var file = stem[..dot];
            var language = stem[(dot + 1)..];
            result.Touch(file, language);

            foreach (var line in File.ReadLines(path))
            {
                // `Key=Text`; a comment line under it starts with whitespace and `;`.
                if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == ';') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim().TrimStart('﻿');
                if (key.Length > 0) result.Add(file, language, key);
            }
        }
        return result;
    }

    /// <summary>Every label token the model's XML uses, with where, read from disk.</summary>
    internal static (Dictionary<string, List<Use>> Uses, int FilesScanned) ScanUses(string modelRoot)
    {
        var (uses, scanned, _, _, _) = CollectUses(null, null, modelRoot);
        return (uses, scanned);
    }

    /// <summary>
    /// Every label token the model's XML uses, with where: from the index for each file that has
    /// not changed since the model's last extract recorded it, from disk for the rest. Files are
    /// walked in the same order either way, so the uses (and the first <c>usedIn</c> of a token)
    /// come out the same.
    /// </summary>
    internal static (Dictionary<string, List<Use>> Uses, int FilesScanned, int FromIndex, int FromDisk, string? Note)
        CollectUses(MetadataRepository? repo, string? model, string modelRoot)
    {
        IReadOnlyDictionary<string, FileUses>? indexed = null;
        if (repo is not null && !string.IsNullOrWhiteSpace(model))
        {
            try { indexed = repo.LabelUsesOf(model); }
            catch { indexed = null; } // an index hiccup costs a disk read, never a wrong answer
        }

        var uses = new Dictionary<string, List<Use>>(StringComparer.OrdinalIgnoreCase);
        int fromIndex = 0, fromDisk = 0;
        foreach (var file in EnumerateUseFiles(modelRoot))
        {
            IReadOnlyList<(string Token, Use Use)> found;
            if (indexed is not null && indexed.TryGetValue(file.FullName, out var hit) && Matches(file, hit))
            {
                found = hit.Uses;
                fromIndex++;
            }
            else
            {
                var read = ScanFile(file);
                if (read is null) continue;
                found = read.Uses;
                fromDisk++;
            }
            foreach (var (token, use) in found)
            {
                if (!uses.TryGetValue(token, out var list)) uses[token] = list = new List<Use>();
                list.Add(use);
            }
        }

        string? note = null;
        if (fromDisk > 0)
        {
            note = indexed is null || indexed.Count == 0
                ? (repo is null
                    ? "No index: every file was read from disk."
                    : "The index holds no label uses for this model, so every file was read from disk. "
                      + "`d365fo index sync <Model> --index-source` records them.")
                : $"{fromDisk} file(s) changed or were added since the model was last extracted, so they were read from disk. "
                  + "`d365fo index refresh` records them again.";
        }
        return (uses, fromIndex + fromDisk, fromIndex, fromDisk, note);
    }

    /// <summary>The XML files whose uses count: every <c>Ax*</c> folder but the label files, in the order the file system lists them.</summary>
    internal static IEnumerable<FileInfo> EnumerateUseFiles(string modelRoot)
    {
        foreach (var dir in Directory.EnumerateDirectories(modelRoot, "Ax*"))
        {
            if (string.Equals(Path.GetFileName(dir), "AxLabelFile", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var path in Directory.EnumerateFiles(dir, "*.xml", SearchOption.AllDirectories))
                yield return new FileInfo(path);
        }
    }

    /// <summary>The uses of one file read from disk, or null when it cannot be read.</summary>
    internal static FileUses? ScanFile(FileInfo file)
    {
        long ticks, length;
        string xml;
        try
        {
            // Size and time first: a write during the read leaves a newer time behind, so the
            // next audit reads the file again instead of trusting what was read here.
            ticks = file.LastWriteTimeUtc.Ticks;
            length = file.Length;
            xml = File.ReadAllText(file.FullName);
        }
        catch (IOException) { return null; }
        var found = xml.Contains('@') ? ScanXml(xml).ToList() : new List<(string, Use)>();
        return new FileUses(file.FullName, ticks, length, found);
    }

    /// <summary>
    /// Every XML file of the model with its uses, for the extractor to record: the same files, in
    /// the same order, as an audit reads.
    /// </summary>
    public static IReadOnlyList<FileUses> ScanModel(string modelRoot)
    {
        if (!Directory.Exists(modelRoot)) return Array.Empty<FileUses>();
        var result = new List<FileUses>();
        foreach (var file in EnumerateUseFiles(modelRoot))
        {
            var read = ScanFile(file);
            if (read is not null) result.Add(read);
        }
        return result;
    }

    private static bool Matches(FileInfo file, FileUses indexed)
    {
        try { return file.LastWriteTimeUtc.Ticks == indexed.LastWriteUtcTicks && file.Length == indexed.Length; }
        catch (IOException) { return false; }
    }

    /// <summary>The label tokens of one AOT XML: whole property values, and string literals in X++.</summary>
    internal static IEnumerable<(string Token, Use Use)> ScanXml(string xml)
    {
        XElement root;
        try { root = XDocument.Parse(xml).Root!; }
        catch (XmlException) { yield break; }
        if (root is null) yield break;

        var kind = LabelPropertySearch.KindOf(root.Name.LocalName);
        var name = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value ?? "";

        foreach (var el in root.Descendants())
        {
            if (el.HasElements) continue;
            var text = el.Value;
            if (text.IndexOf('@') < 0) continue;

            if (CodeElements.Contains(el.Name.LocalName))
            {
                var method = el.Name.LocalName == "Source"
                    ? el.Parent?.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value
                    : "classDeclaration";
                var element = LabelPropertySearch.ElementPath(root, el);
                foreach (var span in XppLexer.Scan(text).Spans)
                {
                    if (span.Kind != XppSpanKind.String) continue;
                    var literal = text[span.Start..Math.Min(span.End, text.Length)];
                    foreach (Match m in Token.Matches(literal))
                        yield return (m.Value, new Use(kind, name, element, "Source", method));
                }
                continue;
            }

            var value = text.Trim();
            if (WholeToken.IsMatch(value))
                yield return (value, new Use(kind, name, LabelPropertySearch.ElementPath(root, el), el.Name.LocalName, null));
        }
    }

    /// <summary>
    /// The label file and the key spellings a token may be stored under. <c>@File:Key</c> is
    /// <c>Key</c> in <c>File</c>. A legacy <c>@SYS12345</c> is in <c>SYS</c>, stored by different
    /// extractor versions as <c>12345</c>, <c>SYS12345</c> or <c>@SYS12345</c>.
    /// </summary>
    internal static (string File, string[] Keys) Parse(string token)
    {
        var raw = token.TrimStart('@');
        var colon = raw.IndexOf(':');
        if (colon > 0) return (raw[..colon], new[] { raw[(colon + 1)..] });

        var split = 0;
        while (split < raw.Length && char.IsLetter(raw[split])) split++;
        return (raw[..split], new[] { raw[split..], raw, "@" + raw });
    }

    private static bool IsDefined(
        string token, LabelFiles own, MetadataRepository? repo, Dictionary<string, IReadOnlySet<string>> indexed)
    {
        var (file, keys) = Parse(token);
        if (keys.Any(k => own.Defines(file, k))) return true;
        if (repo is null) return false;

        if (!indexed.TryGetValue(file, out var known))
        {
            try { known = repo.LabelKeysOf(file); }
            catch { return true; } // an index hiccup must not turn into a wall of false findings
            indexed[file] = known;
        }
        return keys.Any(known.Contains);
    }

    /// <summary>
    /// Tokens into <paramref name="labelFiles"/> used anywhere in the index outside
    /// <paramref name="model"/>: <c>Label</c> columns of every model, and the method bodies of
    /// every model in the source index.
    /// </summary>
    private static (HashSet<string> Tokens, List<string> NotSourceIndexed) UsesElsewhere(
        MetadataRepository repo, IEnumerable<string> labelFiles, string model)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in labelFiles)
        {
            foreach (var (label, _) in repo.FindIndexedLabelTokensInFile(file))
                tokens.Add(label.Trim());
            foreach (var body in repo.MethodBodiesMentioning(file))
                foreach (Match m in Token.Matches(body))
                    tokens.Add(m.Value);
        }

        var notIndexed = repo.GetModelSourceStates()
            .Where(s => s.Level == 0 && !string.Equals(s.Name, model, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Name)
            .ToList();
        return (tokens, notIndexed);
    }
}
