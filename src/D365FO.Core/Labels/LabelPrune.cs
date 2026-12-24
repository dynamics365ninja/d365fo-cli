using System.Text.RegularExpressions;
using D365FO.Core.Index;
using D365FO.Core.Journal;

namespace D365FO.Core.Labels;

/// <summary>
/// <c>d365fo labels prune --unused</c>: remove the keys of a model's label files that nothing
/// uses. A dry run unless the caller applies it.
/// </summary>
/// <remarks>
/// <para>
/// "Unused" is the <c>labels audit</c> answer with <c>--all-models</c>: no use in the model's
/// metadata or X++ string literals, and none in any other indexed model. A key of a label file is
/// shared by every model that references the package, so the index is required: without it the
/// answer would be "unused by this model", and deleting on that breaks the build of another.
/// </para>
/// <para>
/// Before anything is deleted, the files are read once more for the token anywhere in their text:
/// the model's own XML and text resources, and those of every model on disk whose package
/// references this one. The index holds only the <c>Label</c> properties of another model (not
/// <c>HelpText</c>, <c>Caption</c> or a control's <c>Text</c>), and its X++ only when it is
/// source-indexed. A key that is mentioned is kept and listed, and so is one an id built at run
/// time could name (<c>"@Fleet:Status" + â€¦</c>, <c>strFmt("@Fleet:Status%1", â€¦)</c>).
/// </para>
/// <para>
/// Each key removed from each language is one journal entry, so <c>d365fo undo --steps N</c>
/// restores the files.
/// </para>
/// </remarks>
public static class LabelPrune
{
    /// <summary>
    /// Plan, and with <paramref name="apply"/> perform, the removal of the unused keys of a model.
    /// </summary>
    /// <param name="repo">The index. Required: uses in other models decide what is unused.</param>
    /// <param name="model">The model, looked up under the configured packages roots.</param>
    /// <param name="path">Its folder, instead of looking it up.</param>
    /// <param name="labelFile">Only this label file of the model, or null for all of them.</param>
    /// <param name="apply">Delete. Without it nothing is written.</param>
    /// <param name="limit">Keys listed in the answer; the counts are always complete.</param>
    /// <param name="command">The command recorded in the journal.</param>
    public static ToolResult<object> Run(
        MetadataRepository? repo, string? model, string? path, string? labelFile, bool apply, int limit,
        string command = "labels prune")
    {
        var (name, root, failure) = LabelAudit.ResolveModel(model, path);
        if (failure is not null) return failure;
        if (!Directory.Exists(root))
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound, $"No model folder at {root}.");
        limit = Math.Clamp(limit, 1, 1000);

        if (repo is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.NoIndex,
                "Pruning needs the index: a label file is shared by every model that references it, "
                + "and only the index says whether another model uses a key.",
                "Run `d365fo index build` and `d365fo index extract` first. `d365fo labels audit --check unused` "
                + "lists what this model alone does not use.");
        }

        if (LabelDeletion.IsForeignModel(root!, repo))
        {
            return ToolResult<object>.Fail("FOREIGN_MODEL",
                $"Model '{name}' is not one of your custom models, so its labels are not pruned.",
                "If the model is yours, add it to D365FO_CUSTOM_MODELS.");
        }

        var warnings = new List<string>();
        var files = LabelAudit.ReadLabelFiles(root!);
        if (!string.IsNullOrWhiteSpace(labelFile)
            && !files.Files.Keys.Contains(labelFile, StringComparer.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail("FILE_NOT_FOUND",
                $"Model '{name}' has no label file '{labelFile}'.",
                files.Files.Count == 0
                    ? "The model has no label files."
                    : $"Its label files: {string.Join(", ", files.Files.Keys.Order(StringComparer.OrdinalIgnoreCase))}.");
        }

        var (uses, _, _, _, _) = LabelAudit.CollectUses(repo, name, root!);
        var unused = LabelAudit.Unused(repo, name!, files, uses, allModels: true, warnings);
        if (unused.ModelsWithoutSourceIndex.Count > 0)
        {
            warnings.Add($"The X++ of {unused.ModelsWithoutSourceIndex.Count} model(s) is not in the source index, "
                + "so a use in their code is not seen. `d365fo index sync <Model> --index-source` adds a model's code.");
        }

        var own = Mentions([root!]);
        var others = Mentions(ReferencingModelDirs(root!));
        var candidates = new List<LabelAudit.UnusedLabel>();
        var kept = new List<object>();
        var extensionFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var label in unused.Labels)
        {
            if (!string.IsNullOrWhiteSpace(labelFile)
                && !string.Equals(label.File, labelFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (LabelFileWriter.IsExtensionLabelFile(label.File))
            {
                extensionFiles.Add(label.File);
                continue;
            }
            var token = $"@{label.File}:{label.Key}";
            if (own.Names(files, label) is { } why)
            {
                kept.Add(new { label = token, reason = $"{why} in the model" });
                continue;
            }
            if (others.Names(files, label) is { } elsewhere)
            {
                kept.Add(new { label = token, reason = $"{elsewhere} in a model that references this one" });
                continue;
            }
            candidates.Add(label);
        }
        if (extensionFiles.Count > 0)
        {
            warnings.Add($"Label file extension(s) {string.Join(", ", extensionFiles.Order(StringComparer.OrdinalIgnoreCase))} "
                + "were left alone: they extend a label file another model owns.");
        }

        var plan = candidates
            .Select(l => (Label: l, Files: LabelDeletion.FilesOf(root!, l.File)
                .Where(f => LabelFileWriter.ReadValue(f, l.Key) is not null).ToList()))
            .Where(p => p.Files.Count > 0)
            .ToList();

        // One journal entry per language: past the journal's cap the first ones are dropped as the
        // last ones are written, and undo could not bring those keys back.
        var entries = plan.Sum(p => p.Files.Count);
        var journalCap = ModificationJournal.ForIndex().MaxEntries;
        if (entries > journalCap)
        {
            var tooMany = $"{entries} entries would be removed, and the undo journal keeps {journalCap}.";
            const string raise = "Narrow it with --label-file, or raise D365FO_JOURNAL_MAX_ENTRIES.";
            if (apply) return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, tooMany + " Nothing was removed.", raise);
            warnings.Add($"{tooMany} --apply refuses until it fits. {raise}");
        }

        if (!apply)
        {
            return ToolResult<object>.Success((object)new
            {
                model = name,
                dryRun = true,
                counts = new { prune = plan.Count, kept = kept.Count, entries },
                prune = plan.Take(limit).Select(p => new
                {
                    label = $"@{p.Label.File}:{p.Label.Key}",
                    languages = p.Files.Select(f => LabelFileWriter.LanguageOf(f)).ToList(),
                    text = LabelFileWriter.ReadValue(p.Files[0], p.Label.Key),
                }).ToList(),
                kept = kept.Take(limit).ToList(),
                truncated = plan.Count > limit || kept.Count > limit ? true : (bool?)null,
                next = plan.Count == 0 ? null : "Run again with --apply (MCP: dryRun=false) to delete them.",
            }, warnings.Count > 0 ? warnings : null);
        }

        var removed = 0;
        var failed = new List<string>();
        foreach (var (label, labelFiles) in plan)
        {
            foreach (var file in labelFiles)
            {
                try
                {
                    var res = LabelFileWriter.Delete(file, label.Key);
                    LabelJournalRecorder.RecordDelete(res, command);
                    if (res.Outcome == WriteOutcome.Deleted) removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add($"{file} ({label.Key}): {ex.Message}");
                }
            }
        }

        if (failed.Count > 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                $"{removed} entries were removed, {failed.Count} failed: {string.Join("; ", failed.Take(10))}",
                removed == 0 ? null : $"`d365fo undo --steps {removed}` restores the entries that were removed.");
        }

        return ToolResult<object>.Success((object)new
        {
            model = name,
            dryRun = false,
            counts = new { pruned = plan.Count, kept = kept.Count, entries = removed },
            pruned = plan.Take(limit).Select(p => $"@{p.Label.File}:{p.Label.Key}").ToList(),
            kept = kept.Take(limit).ToList(),
            truncated = plan.Count > limit || kept.Count > limit ? true : (bool?)null,
            undo = removed == 0 ? null : $"d365fo undo --steps {removed}",
            next = removed == 0 ? null : $"Build the model (`d365fo build --model {name}`) so the compiled labels follow.",
        }, warnings.Count > 0 ? warnings : null);
    }

    /// <summary>The label ids written in some files, and the beginnings of ids built at run time.</summary>
    private sealed class Mentioned
    {
        public HashSet<string> Tokens { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<(string File, string Prefix, bool Literal)> Built { get; } = [];

        /// <summary>Why <paramref name="label"/> may be used, or null when nothing names it.</summary>
        public string? Names(LabelAudit.LabelFiles files, LabelAudit.UnusedLabel label)
        {
            if (Tokens.Contains($"@{label.File}:{label.Key}")) return "mentioned";
            foreach (var (file, prefix, literal) in Built)
            {
                if (!string.Equals(file, label.File, StringComparison.OrdinalIgnoreCase)
                    || !label.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                // "@Fleet:Status" is a whole id when that key exists, and a beginning when it does not.
                if (literal && prefix.Length > 0 && files.Defines(file, prefix)) continue;
                return $"an id that starts with '@{file}:{prefix}' is built at run time";
            }
            return null;
        }
    }

    private static Mentioned Mentions(IEnumerable<string> modelRoots)
    {
        var found = new Mentioned();
        foreach (var path in modelRoots.SelectMany(FilesThatMayNameLabels))
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (!text.Contains('@')) continue;
            foreach (Match m in Loose.Matches(text)) found.Tokens.Add(m.Value);
            foreach (Match m in Legacy.Matches(text))
            {
                var (file, keys) = LabelAudit.Parse(m.Value);
                found.Tokens.UnionWith(keys.Select(k => $"@{file}:{k}"));
            }
            foreach (Match m in BuiltId.Matches(text))
                found.Built.Add((m.Groups["file"].Value, m.Groups["key"].Value, m.Groups["end"].Value != "%"));
        }
        return found;
    }

    /// <summary>A model's XML, label files excepted, and the text files among its resources.</summary>
    private static IEnumerable<string> FilesThatMayNameLabels(string modelRoot) =>
        LabelAudit.EnumerateUseFiles(modelRoot).Select(f => f.FullName)
            .Concat(Directory.Exists(Path.Combine(modelRoot, "AxResource"))
                ? Directory.EnumerateFiles(Path.Combine(modelRoot, "AxResource"), "*", SearchOption.AllDirectories)
                    .Where(f => ResourceText.Contains(Path.GetExtension(f)))
                : []);

    private static readonly HashSet<string> ResourceText = new(StringComparer.OrdinalIgnoreCase)
    {
        ".htm", ".html", ".js", ".ts", ".json", ".txt", ".csv", ".rdl", ".xsl", ".xslt", ".config",
    };

    /// <summary>
    /// The other model folders of this model's package, and those of every package on disk with a
    /// descriptor that references it. Only they can use its labels.
    /// </summary>
    private static IEnumerable<string> ReferencingModelDirs(string modelRoot)
    {
        var self = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelRoot));
        var package = Path.GetDirectoryName(self);
        if (package is null) yield break;
        var reference = new Regex($@">\s*{Regex.Escape(Path.GetFileName(package))}\s*<", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var roots = D365FoSettings.FromEnvironment().ModelRoots.ToList();
        if (Directory.Exists(Path.Combine(package, "Descriptor")) && Path.GetDirectoryName(package) is { } parent) roots.Add(parent);
        foreach (var candidate in roots.Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories)
                     .Append(package).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.Equals(candidate, package, StringComparison.OrdinalIgnoreCase) && !References(candidate, reference)) continue;
            foreach (var model in Directory.EnumerateDirectories(candidate))
                if (!string.Equals(model, self, StringComparison.OrdinalIgnoreCase)) yield return model;
        }
    }

    private static bool References(string package, Regex reference)
    {
        var descriptors = Path.Combine(package, "Descriptor");
        try
        {
            return Directory.Exists(descriptors)
                && Directory.EnumerateFiles(descriptors, "*.xml").Any(f => reference.IsMatch(File.ReadAllText(f)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary><c>@File:Key</c> without the audit's rule that it stand alone.</summary>
    private static readonly Regex Loose = new(@"@[A-Za-z_]\w*:[\w.\-]*\w", RegexOptions.CultureInvariant);

    /// <summary>An id of a legacy label file: <c>@SYS12345</c>.</summary>
    private static readonly Regex Legacy = new(@"@[A-Za-z]+[0-9]+", RegexOptions.CultureInvariant);

    /// <summary>An id that ends at a placeholder or a closing quote, so its rest may be added at run time.</summary>
    private static readonly Regex BuiltId = new(@"@(?<file>[A-Za-z_]\w*):(?<key>[\w.\-]*)(?<end>%|[""'])", RegexOptions.CultureInvariant);
}
