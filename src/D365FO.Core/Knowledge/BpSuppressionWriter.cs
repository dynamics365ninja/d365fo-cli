using System.Text;
using D365FO.Core.Index;
using D365FO.Core.Journal;

namespace D365FO.Core.Knowledge;

/// <summary>
/// Adds and removes suppressions in a custom model's <c>_BPSuppressions.xml</c>, and lists them
/// with the stale ones. Each write is journaled, so <c>d365fo undo</c> puts the file back.
/// </summary>
/// <remarks>
/// <c>bp-moniker suppress</c> only rendered the block to paste. A pasted block lands in the
/// wrong model, or a second time, and nothing ever told a team that a suppression outlived the
/// code it was written for.
/// </remarks>
public static class BpSuppressionWriter
{
    private static readonly string[] Severities = ["Warning", "Error"];

    public static ToolResult<object> Add(MetadataRepository repo, string model, string moniker, string? path,
        string? justification, string? message, string? severity)
    {
        if (string.IsNullOrWhiteSpace(path) || BpSuppressionFile.Target(path) is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--path must be the dynamics:// URI xppbp reported, e.g. dynamics://Table/FmVehicle/Method/validateWrite.",
                "Without a path the suppression names no element. `d365fo bp check` lists each finding's path.");
        }
        if (string.IsNullOrWhiteSpace(justification))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--justification is required: a reviewer reads why the rule does not apply here.",
                "`d365fo bp-moniker suppress` renders a block with a placeholder when you only want to see it.");
        }
        var level = Severities.FirstOrDefault(s => string.Equals(s, severity?.Trim() ?? "Warning", StringComparison.OrdinalIgnoreCase));
        if (level is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--severity must be Warning or Error, not '{severity}'.");

        var known = BpMonikerCatalog.Find(moniker);
        if (BpMonikerCatalog.IsPopulated && known is null)
        {
            var variants = BpMonikerCatalog.CaseVariants(moniker);
            return ToolResult<object>.Fail(D365FoErrorCodes.TopicNotFound,
                $"'{moniker}' is not a moniker any indexed rule set declares, so suppressing it suppresses nothing.",
                variants.Count > 0
                    ? $"The name exists as: {string.Join(", ", variants)}. Monikers are matched exactly."
                    : "Find the right one with `d365fo bp-moniker search <words>`.");
        }

        if (ModelDir(repo, model, write: true, out var resolved) is { } refusal) return refusal;
        var (dir, name) = resolved;
        var file = BpSuppressionFile.PathIn(dir, name);
        var (before, hadBom) = ReadFile(file);
        var entry = new BpSuppression("BestPractices", level, path.Trim(), moniker.Trim(),
            message ?? (known?.Message is { Length: > 0 } m ? $"{moniker}: {m}" : moniker), justification.Trim(), null);

        string? after;
        try { after = BpSuppressionFile.Add(before, name, entry, out var twin); if (after is null) return Duplicate(twin!); }
        catch (System.Xml.XmlException ex) { return Unreadable(file, ex); }

        Write(file, after, before is null || hadBom);
        Journal(before is null ? JournalOperation.Create : JournalOperation.Update, "modify add-bp-suppression", name, file, before, hadBom);
        var objectMissing = BpSuppressionFile.Stale([entry], Locate(repo, dir)).FirstOrDefault();
        return ToolResult<object>.Success(new
        {
            model = name,
            file,
            created = before is null,
            added = new { moniker = entry.Moniker, path = entry.Path, severity = entry.Severity, justification = entry.Justification },
        }, objectMissing is null ? null : [$"Written, but it looks stale already: {objectMissing.Detail}"]);
    }

    public static ToolResult<object> Remove(MetadataRepository repo, string model, string moniker, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--path is required: the dynamics:// URI of the suppression to remove.");
        if (ModelDir(repo, model, write: true, out var resolved) is { } refusal) return refusal;
        var (dir, name) = resolved;
        var file = BpSuppressionFile.PathIn(dir, name);
        var (before, hadBom) = ReadFile(file);
        if (before is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound, $"{name} has no suppressions file ({file}).");

        var (after, removed) = BpSuppressionFile.Remove(before, moniker, path);
        if (removed == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"{file} does not suppress {moniker} on {path}.",
                $"`d365fo bp-moniker suppressions {name}` lists what it does suppress.");
        }
        Write(file, after, hadBom);
        Journal(JournalOperation.Update, "modify remove-bp-suppression", name, file, before, hadBom);
        return ToolResult<object>.Success(new { model = name, file, removed, moniker, path });
    }

    public static ToolResult<object> List(MetadataRepository repo, string model, bool staleOnly)
    {
        if (ModelDir(repo, model, write: false, out var resolved) is { } refusal) return refusal;
        var (dir, name) = resolved;
        var file = BpSuppressionFile.PathIn(dir, name);
        var (text, _) = ReadFile(file);
        if (text is null)
            return ToolResult<object>.Success(new { model = name, file, exists = false, count = 0, stale = 0, items = Array.Empty<object>() });

        IReadOnlyList<BpSuppression> all;
        try { all = BpSuppressionFile.Read(text); }
        catch (System.Xml.XmlException ex) { return Unreadable(file, ex); }
        var stale = BpSuppressionFile.Stale(all, Locate(repo, dir)).ToDictionary(s => s.Suppression);
        var items = all.Where(s => !staleOnly || stale.ContainsKey(s)).Select(s => new
        {
            moniker = s.Moniker,
            path = s.Path,
            severity = s.Severity,
            line = s.Line,
            justification = s.Justification,
            stale = stale.TryGetValue(s, out var why) ? new { reason = why.Reason, detail = why.Detail } : null,
        }).ToList();
        return ToolResult<object>.Success(new
        {
            model = name,
            file,
            exists = true,
            count = all.Count,
            stale = stale.Count,
            items,
            hint = stale.Count > 0
                ? $"Remove a stale one with `d365fo modify remove-bp-suppression {name} <MONIKER> --path <URI>`."
                : null,
        }, BpMonikerCatalog.IsPopulated ? null : ["The BP moniker catalog is empty, so unknown monikers were not checked."]);
    }

    private static ToolResult<object>? ModelDir(MetadataRepository repo, string model, bool write, out (string Dir, string Model) resolved)
    {
        resolved = default;
        var state = repo.GetModelSourceStates().FirstOrDefault(m => string.Equals(m.Name, model.Trim(), StringComparison.OrdinalIgnoreCase));
        if (state is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound, $"No indexed model is named '{model}'.",
                "List the models with `d365fo models list`, or refresh the index if the model is new.");
        }
        if (write && !state.IsCustom)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{state.Name} is not a custom model, so its suppressions are not yours to change.",
                "Suppressions belong to the model whose code raised the finding. Set D365FO_CUSTOM_MODELS if it is yours.");
        }
        if (IndexSync.FindModelDir(IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath), state.Name) is not { } dir)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
                $"{state.Name} has no folder under the configured packages roots.",
                "Set D365FO_PACKAGES_PATH or D365FO_CUSTOM_PACKAGES_PATH.");
        }
        resolved = (dir, state.Name);
        return null;
    }

    // A model's file also suppresses findings on objects of the models it references, so an
    // object is looked for in every model folder under the configured roots, its own first.
    private static Func<string, string, string?> Locate(MetadataRepository repo, string dir)
        => BpSuppressionFile.Locator(dir, IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath)
            .Where(Directory.Exists).SelectMany(r => IndexSync.EnumerateModelDirs(r, null)));

    private static (string? Text, bool HadBom) ReadFile(string file)
    {
        if (!File.Exists(file)) return (null, false);
        var bytes = File.ReadAllBytes(file);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return (new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    private static void Write(string file, string text, bool bom)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, new UTF8Encoding(bom));
    }

    private static void Journal(JournalOperation op, string command, string model, string file, string? before, bool hadBom)
    {
        try
        {
            ModificationJournal.ForIndex().Append(new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: command,
                TargetType: JournalTargetType.AotObject,
                Kind: BpSuppressionFile.Kind,
                ObjectName: BpSuppressionFile.ObjectName(model),
                SecondaryKey: null,
                Model: model,
                Operation: op,
                WritePath: JournalWritePath.Disk,
                TargetPath: file,
                PreImage: before,
                IsTombstone: before is null,
                RnrProjDelta: null,
                PreImageHadBom: before is null ? null : hadBom));
        }
        catch { /* best-effort, as every journaled write */ }
    }

    private static ToolResult<object> Duplicate(string twin)
        => ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, twin, "Nothing was written. Change the existing entry, or remove it first.");

    private static ToolResult<object> Unreadable(string file, Exception ex)
        => ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"{file} is not readable XML: {ex.Message}", "Fix the file by hand first. Nothing was written.");
}
