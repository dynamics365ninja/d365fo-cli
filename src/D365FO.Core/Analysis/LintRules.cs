using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// The lint categories and the query behind each, shared by <c>d365fo lint</c> and the MCP
/// <c>lint</c> tool. The MCP tool used to keep its own switch with three of the categories, so the
/// other thirteen answered an empty section there, the same as a clean result.
/// </summary>
public static class LintRules
{
    /// <summary>Every category, in the order a full run reports them.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "table-no-index", "ext-named-not-attributed", "string-without-edt",
        "today-usage", "do-insert-update", "doc-comment-missing",
        "nested-select", "insert-in-loop", "tts-try-catch", "empty-table-method",
        "batch-no-cango", "force-literals", "public-instance-field",
        "cache-lookup-mismatch", "missing-delete-action", "no-alternate-key",
        "interface-method-no-body", AotFileLint.TableNoDeclaration,
        AotFileLint.EntityNoDeclaration, AotFileLint.EntityNoQueryDeclaration, AotFileLint.EntityRelationNotWritten,
        AotFileLint.StagingIndexShape, AotFileLint.EntityActionNotGranted, AotFileLint.SuppressUnknownLabel,
    ];

    /// <summary>The categories that read the AOT files of the models rather than the index.</summary>
    private static readonly HashSet<string> FileBased =
    [
        "interface-method-no-body", AotFileLint.TableNoDeclaration,
        AotFileLint.EntityNoDeclaration, AotFileLint.EntityNoQueryDeclaration, AotFileLint.EntityRelationNotWritten,
        AotFileLint.StagingIndexShape, AotFileLint.EntityActionNotGranted, AotFileLint.SuppressUnknownLabel,
    ];

    /// <summary>
    /// The requested categories, lower-cased and each once, or every category when none is named.
    /// Unknown names come back in <paramref name="unknown"/> so the caller can refuse them.
    /// </summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<string>? requested, out IReadOnlyList<string> unknown)
    {
        var names = (requested ?? [])
            .SelectMany(r => r.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(r => r.ToLowerInvariant())
            .Distinct()
            .ToList();
        unknown = names.Where(n => !All.Contains(n)).ToList();
        return names.Count == 0 ? All : names;
    }

    /// <summary>The refusal for <paramref name="unknown"/> categories.</summary>
    public static ToolResult<object> Unknown(IReadOnlyList<string> unknown)
        => ToolResult<object>.Fail("BAD_INPUT",
            $"Unknown lint category '{string.Join("', '", unknown)}'.",
            $"Use any of: {string.Join(", ", All)}.");

    /// <summary>
    /// Run the categories. The file-based rules read the folders of the models in scope, found
    /// under the configured packages roots, once per run. <paramref name="warnings"/> receives a
    /// line when such a rule could not read some models, so that its empty section is not taken
    /// for a clean result. <paramref name="model"/> (the indexed name, see <see cref="FindModel"/>)
    /// limits the run to one model, custom or not, and then <paramref name="onlyCustom"/> does not apply.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Run(
        MetadataRepository repo, IReadOnlyList<string> categories, bool onlyCustom,
        ICollection<string>? warnings = null, string? model = null)
    {
        // The index queries filter on custom or all models only. For one model they run over the
        // smallest of those that holds it, and only that model's hits are kept.
        var models = repo.GetModelSourceStates();
        if (model is not null)
            onlyCustom = models.Any(m => m.IsCustom && string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<(string Model, string ModelDir)>? modelDirs = null;
        IReadOnlyList<(string Model, string ModelDir)> ModelDirs()
        {
            if (modelDirs is not null) return modelDirs;
            modelDirs = ModelFolders(repo, models, onlyCustom, model, out var missing);
            if (missing.Count > 0) warnings?.Add(NotChecked(categories.Where(FileBased.Contains).ToList(), missing));
            return modelDirs;
        }

        // The entity categories share one read of the AxDataEntityView (and privilege) files.
        AotFileLint.EntityLintResult? entities = null;
        IReadOnlyList<LintHit> Entities(string category)
        {
            if (entities is null)
            {
                entities = AotFileLint.DataEntities(ModelDirs(), repo.GetIndexFieldLists);
                if (entities.StagingNotChecked.Count > 0 && categories.Contains(AotFileLint.StagingIndexShape))
                    warnings?.Add(StagingNotChecked(entities.StagingNotChecked));
            }
            return entities.Hits[category];
        }

        var hits = new Dictionary<string, IReadOnlyList<LintHit>>();
        foreach (var cat in categories)
        {
            var found = cat switch
            {
                "table-no-index"           => repo.FindTablesWithoutIndex(onlyCustom),
                "ext-named-not-attributed" => repo.FindExtensionNamedButNotAttributed(onlyCustom),
                "string-without-edt"       => repo.FindStringFieldsWithoutEdt(onlyCustom),
                "today-usage"              => repo.FindTodayCallMethods(onlyCustom),
                "do-insert-update"         => repo.FindDoInsertOrUpdateMethods(onlyCustom),
                "doc-comment-missing"      => repo.FindMissingDocCommentMethods(onlyCustom),
                "nested-select"            => repo.FindNestedSelectMethods(onlyCustom),
                "insert-in-loop"           => repo.FindInsertInLoopMethods(onlyCustom),
                "tts-try-catch"            => repo.FindTtsTryCatchMethods(onlyCustom),
                "empty-table-method"       => repo.FindEmptyTableMethodOverrides(onlyCustom),
                "batch-no-cango"           => repo.FindRunBaseBatchWithoutCanGoBatch(onlyCustom),
                "force-literals"           => repo.FindForceLiteralsMethods(onlyCustom),
                "public-instance-field"    => repo.FindPublicInstanceFieldClasses(onlyCustom),
                "cache-lookup-mismatch"    => repo.FindCacheLookupMismatches(onlyCustom),
                "missing-delete-action"    => repo.FindMissingDeleteActions(onlyCustom),
                "no-alternate-key"         => repo.FindTablesWithoutAlternateKey(onlyCustom),
                "interface-method-no-body" => AotFileLint.InterfaceMethodsWithoutBody(ModelDirs()),
                AotFileLint.TableNoDeclaration => AotFileLint.TablesWithoutDeclaration(ModelDirs()),
                AotFileLint.EntityNoDeclaration or AotFileLint.EntityNoQueryDeclaration or AotFileLint.EntityRelationNotWritten or AotFileLint.StagingIndexShape
                    or AotFileLint.EntityActionNotGranted
                    => Entities(cat),
                AotFileLint.SuppressUnknownLabel => AotFileLint.SuppressedUnknownLabels(ModelDirs(), (file, key) => repo.LabelExists(key, file)),
                _ => throw new ArgumentException($"Unknown lint category '{cat}'.", nameof(categories)),
            };
            hits[cat] = model is null
                ? found
                : found.Where(h => string.Equals(h.Model, model, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return hits;
    }

    /// <summary>
    /// Keep the findings in <paramref name="model"/> and on <paramref name="objects"/> (each
    /// filter applies when given). A finding's object is its target up to <c>::</c> or the first
    /// dot: <c>ConClass::run</c> and <c>ConTable.Field</c> belong to ConClass and ConTable.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Filter(
        Dictionary<string, IReadOnlyList<LintHit>> hits, string? model, IReadOnlyCollection<string>? objects)
    {
        var wanted = objects is { Count: > 0 } ? objects.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (string.IsNullOrWhiteSpace(model) && wanted is null) return hits;
        return hits.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<LintHit>)kv.Value
            .Where(h => string.IsNullOrWhiteSpace(model) || string.Equals(h.Model, model, StringComparison.OrdinalIgnoreCase))
            .Where(h => wanted is null || wanted.Contains(ObjectOf(h.TargetName)))
            .ToList());
    }

    /// <summary>The object a finding's target names.</summary>
    public static string ObjectOf(string target)
    {
        var at = target.IndexOf("::", StringComparison.Ordinal);
        if (at > 0) return target[..at];
        at = target.IndexOf('.');
        return at > 0 ? target[..at] : target;
    }

    /// <summary>
    /// The objects of <paramref name="model"/> changed against HEAD or untracked, per git, named
    /// as their files are (<c>AxTable\ConTable.xml</c> → ConTable); null with the reason when the
    /// model folder or git cannot say.
    /// </summary>
    public static (IReadOnlyList<string>? Objects, string? Error) ChangedObjects(MetadataRepository repo, string model)
    {
        var dir = IndexSync.FindModelDir(IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath), model);
        if (dir is null) return (null, $"model '{model}' has no folder under the configured packages roots");
        var (files, error) = WorkspaceReview.ChangedFiles(dir);
        if (files is null) return (null, error);
        return (files
            .Where(f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        && Path.GetFileName(Path.GetDirectoryName(f))?.StartsWith("Ax", StringComparison.Ordinal) == true)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(), null);
    }

    /// <summary>
    /// One category's section. <c>count</c> is every finding. With <paramref name="limit"/> above
    /// zero, <c>items</c> holds the first <paramref name="limit"/> and the section says it was cut.
    /// </summary>
    public static object Section<T>(string category, IReadOnlyList<T> items, int limit)
    {
        if (limit <= 0 || items.Count <= limit) return new { category, count = items.Count, items };
        return new
        {
            category,
            count = items.Count,
            shown = limit,
            truncated = true,
            items = items.Take(limit).ToList(),
        };
    }

    /// <summary>The indexed name of <paramref name="name"/>, matched without case, or null when no model has it.</summary>
    public static string? FindModel(MetadataRepository repo, string name)
        => repo.GetModelSourceStates()
            .FirstOrDefault(m => string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>The refusal for a model that is not in the index.</summary>
    public static ToolResult<object> UnknownModel(string name)
        => ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
            $"No indexed model is named '{name}'.",
            "List the models with `d365fo models list` (MCP `models`), or refresh the index if the model is new.");

    /// <summary>
    /// The folder of each indexed model in scope, under the configured packages roots. A model
    /// with no folder there comes back in <paramref name="missing"/>.
    /// </summary>
    private static IReadOnlyList<(string Model, string ModelDir)> ModelFolders(
        MetadataRepository repo, IReadOnlyList<ModelSourceState> models, bool onlyCustom, string? model,
        out IReadOnlyList<string> missing)
    {
        var roots = IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath);
        var dirs = new List<(string, string)>();
        var notFound = new List<string>();
        foreach (var m in models)
        {
            if (onlyCustom && !m.IsCustom) continue;
            if (model is not null && !string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase)) continue;
            if (IndexSync.FindModelDir(roots, m.Name) is { } dir) dirs.Add((m.Name, dir));
            else notFound.Add(m.Name);
        }
        missing = notFound;
        return dirs;
    }

    private static string NotChecked(IReadOnlyList<string> categories, IReadOnlyList<string> models)
    {
        var what = categories.Count == 1 ? $"{categories[0]} reads" : $"{string.Join(", ", categories)} read";
        return $"{what} the AOT files: {models.Count} model(s) have no folder under the configured "
            + $"packages roots and were not checked ({Sample(models)}). Set D365FO_PACKAGES_PATH or D365FO_CUSTOM_PACKAGES_PATH.";
    }

    private static string StagingNotChecked(IReadOnlyList<string> pairs)
        => $"{AotFileLint.StagingIndexShape}: {pairs.Count} staging table(s) named by an entity are not in the index and "
            + $"were not checked ({Sample(pairs)}). Index the model that holds them.";

    private static string Sample(IReadOnlyList<string> items)
    {
        const int shown = 5;
        return string.Join(", ", items.Take(shown)) + (items.Count > shown ? ", …" : "");
    }
}
