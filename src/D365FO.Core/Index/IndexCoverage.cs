namespace D365FO.Core.Index;

/// <summary>Models present under the packages roots versus models the index actually holds.</summary>
/// <param name="ModelsOnDisk">Distinct AOT model folders discovered under the roots.</param>
/// <param name="ModelsIndexed">Of those, how many have a row in the index.</param>
/// <param name="MissingModels">Model folders on disk the index has never extracted (capped sample).</param>
/// <param name="MissingCount">Total number of missing models.</param>
/// <param name="RootsInspected">The packages roots that were swept.</param>
/// <param name="MissingRoots">Configured packages roots that were unavailable.</param>
public sealed record IndexCoverageResult(
    int ModelsOnDisk,
    int ModelsIndexed,
    IReadOnlyList<string> MissingModels,
    int MissingCount,
    IReadOnlyList<string> RootsInspected,
    IReadOnlyList<string> MissingRoots)
{
    public bool IsComplete => MissingCount == 0 && MissingRoots.Count == 0;
}

/// <summary>
/// Answers "does the index hold everything the installation has?" — which is a different question
/// from staleness (has anything changed since the last extract) and from the catalog cross-check
/// (are the shipped catalogs wide enough). A partial index is healthy by both of those measures.
/// </summary>
public static class IndexCoverage
{
    private const int MissingSampleLimit = 25;

    public static IndexCoverageResult? Compute(MetadataRepository repo, IReadOnlyCollection<string> packagesRoots)
    {
        var roots = new List<string>();
        var missingRoots = new List<string>();
        foreach (var root in packagesRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            (Directory.Exists(root) ? roots : missingRoots).Add(root);
        }
        if (roots.Count == 0)
            return missingRoots.Count == 0 ? null : new IndexCoverageResult(0, 0, [], 0, roots, missingRoots);

        var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            foreach (var dir in IndexSync.EnumerateModelDirs(root, null))
                onDisk.Add(Path.GetFileName(dir));

        var indexed = new HashSet<string>(repo.ListModels().Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        var missing = onDisk.Where(m => !indexed.Contains(m)).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        return new IndexCoverageResult(
            onDisk.Count,
            onDisk.Count - missing.Count,
            missing.Take(MissingSampleLimit).ToList(),
            missing.Count,
            roots,
            missingRoots);
    }
}
