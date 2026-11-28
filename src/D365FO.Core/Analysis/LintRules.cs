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
    /// The requested categories, lower-cased, or every category when none is named. Unknown names
    /// come back in <paramref name="unknown"/> so the caller can refuse them.
    /// </summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<string>? requested, out IReadOnlyList<string> unknown)
    {
        var names = (requested ?? [])
            .SelectMany(r => r.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(r => r.ToLowerInvariant())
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
    /// under the configured packages roots, once per run.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Run(MetadataRepository repo, IReadOnlyList<string> categories, bool onlyCustom)
    {
        IReadOnlyList<(string Model, string ModelDir)>? modelDirs = null;
        IReadOnlyList<(string Model, string ModelDir)> ModelDirs() => modelDirs ??= ModelFolders(repo, onlyCustom);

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
                "interface-method-no-body" => AotFileLint.InterfaceMethodsWithoutBody(ModelDirs()),
                _ => throw new ArgumentException($"Unknown lint category '{cat}'.", nameof(categories)),
            };
        }
        return hits;
    }

    /// <summary>The folder of each indexed model in scope, under the configured packages roots.</summary>
    private static IReadOnlyList<(string Model, string ModelDir)> ModelFolders(MetadataRepository repo, bool onlyCustom)
    {
        var roots = IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath);
        var dirs = new List<(string, string)>();
        foreach (var m in repo.GetModelSourceStates())
        {
            if (onlyCustom && !m.IsCustom) continue;
            if (IndexSync.FindModelDir(roots, m.Name) is { } dir) dirs.Add((m.Name, dir));
        }
        return dirs;
    }
}
