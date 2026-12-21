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
/// Before anything is deleted, the model's XML is read once more for the token anywhere in its
/// text: in an X++ comment, inside a longer property value, in a macro. The audit does not count
/// those as uses (they are not), but a key that is mentioned is kept and listed, because a
/// mention is often a use the audit's rules do not see.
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

        var mentioned = Mentions(root!);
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
            if (mentioned.Contains(token))
            {
                kept.Add(new { label = token, reason = "mentioned in the model's XML outside a property value or string literal" });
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

        if (!apply)
        {
            return ToolResult<object>.Success((object)new
            {
                model = name,
                dryRun = true,
                counts = new { prune = plan.Count, kept = kept.Count, entries = plan.Sum(p => p.Files.Count) },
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

    /// <summary>Every <c>@File:Key</c> written anywhere in the model's XML, label files excepted.</summary>
    private static HashSet<string> Mentions(string modelRoot)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in LabelAudit.EnumerateUseFiles(modelRoot))
        {
            string text;
            try { text = File.ReadAllText(file.FullName); }
            catch (IOException) { continue; }
            if (!text.Contains('@')) continue;
            foreach (Match m in Loose.Matches(text)) tokens.Add(m.Value);
        }
        return tokens;
    }

    /// <summary><c>@File:Key</c> without the audit's rule that it stand alone.</summary>
    private static readonly Regex Loose = new(@"@[A-Za-z_]\w*:[\w.\-]*\w", RegexOptions.CultureInvariant);
}
