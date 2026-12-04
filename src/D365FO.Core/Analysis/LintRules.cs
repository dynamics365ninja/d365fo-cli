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
        "interface-method-no-body",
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
    /// for a clean result.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Run(
        MetadataRepository repo, IReadOnlyList<string> categories, bool onlyCustom, ICollection<string>? warnings = null)
    {
        IReadOnlyList<(string Model, string ModelDir)>? modelDirs = null;
        IReadOnlyList<(string Model, string ModelDir)> ModelDirs(string category)
        {
            if (modelDirs is not null) return modelDirs;
            modelDirs = ModelFolders(repo, onlyCustom, out var missing);
            if (missing.Count > 0) warnings?.Add(NotChecked(category, missing));
            return modelDirs;
        }

        var hits = new Dictionary<string, IReadOnlyList<LintHit>>();
        foreach (var cat in categories)
        {
            hits[cat] = cat switch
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
                "interface-method-no-body" => AotFileLint.InterfaceMethodsWithoutBody(ModelDirs(cat)),
                _ => throw new ArgumentException($"Unknown lint category '{cat}'.", nameof(categories)),
            };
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
    /// The folder of each indexed model in scope, under the configured packages roots. A model
    /// with no folder there comes back in <paramref name="missing"/>.
    /// </summary>
    private static IReadOnlyList<(string Model, string ModelDir)> ModelFolders(
        MetadataRepository repo, bool onlyCustom, out IReadOnlyList<string> missing)
    {
        var roots = IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath);
        var dirs = new List<(string, string)>();
        var notFound = new List<string>();
        foreach (var m in repo.GetModelSourceStates())
        {
            if (onlyCustom && !m.IsCustom) continue;
            if (IndexSync.FindModelDir(roots, m.Name) is { } dir) dirs.Add((m.Name, dir));
            else notFound.Add(m.Name);
        }
        missing = notFound;
        return dirs;
    }

    private static string NotChecked(string category, IReadOnlyList<string> models)
    {
        const int shown = 5;
        var names = string.Join(", ", models.Take(shown)) + (models.Count > shown ? ", …" : "");
        return $"{category} reads the AOT files: {models.Count} model(s) have no folder under the configured "
            + $"packages roots and were not checked ({names}). Set D365FO_PACKAGES_PATH or D365FO_CUSTOM_PACKAGES_PATH.";
    }
}
