using Dapper;

namespace D365FO.Core.Index;

/// <summary>
/// Keep each model's custom flag (<c>Models.IsCustom</c>) in step with the
/// <c>D365FO_CUSTOM_MODELS</c> setting.
/// </summary>
/// <remarks>
/// <para>
/// The flag is written when a model is extracted, and <c>index refresh</c> skips a model whose
/// files did not change. So a model added to the setting stayed standard in the index until
/// <c>index refresh --model &lt;M&gt; --force</c> read it again: the lint checks and
/// <c>models list --custom</c> left it out, and nothing said why. The flag depends only on the
/// model's name and the setting, so no XML has to be read to correct it.
/// </para>
/// <para>
/// <see cref="Apply"/> runs when a command opens the index. It compares every indexed model with
/// the setting and updates the rows that differ, in one short write under the index write lock.
/// When another process holds that lock it changes nothing; the next command tries again.
/// </para>
/// <para>
/// An empty setting changes nothing. It most often means the setting did not load (another
/// profile, a shell without the variable), and clearing every custom flag then would hide the
/// custom models from every check.
/// </para>
/// </remarks>
public static class CustomModelFlags
{
    /// <summary>One model whose flag differs from the setting, and the value the setting gives.</summary>
    public sealed record Change(string Model, bool IsCustom);

    /// <summary>The changes the last <see cref="Apply"/> in this process wrote, for <c>index status</c> to report.</summary>
    public static IReadOnlyList<Change> LastApplied { get; private set; } = [];

    /// <summary>The indexed models whose flag differs from <paramref name="customModelPatterns"/>. Reads only.</summary>
    public static IReadOnlyList<Change> Find(MetadataRepository repo, IReadOnlyList<string> customModelPatterns)
    {
        var matcher = new ModelMatcher(customModelPatterns);
        if (matcher.IsEmpty) return [];
        return repo.ModelCustomFlags()
            .Where(m => m.IsCustom != matcher.IsMatch(m.Name))
            .Select(m => new Change(m.Name, !m.IsCustom))
            .ToList();
    }

    /// <summary>
    /// Correct the flags that differ from <paramref name="customModelPatterns"/> and return the
    /// changes. Returns no changes when the flags already match, or when another writer holds the
    /// index. Never throws: a read must not fail because this did.
    /// </summary>
    public static IReadOnlyList<Change> Apply(MetadataRepository repo, IReadOnlyList<string> customModelPatterns)
    {
        try
        {
            var changes = Find(repo, customModelPatterns);
            if (changes.Count == 0) return [];

            using var writeLock = IndexWriteLock.TryAcquire(repo.DatabasePath, TimeSpan.Zero);
            if (writeLock is null) return [];
            repo.SetCustomFlags(changes);
            LastApplied = changes;
            return changes;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>The <c>index status</c> warning for <paramref name="changes"/>, or null when there are none.</summary>
    public static string? Warning(IReadOnlyList<Change> changes)
    {
        if (changes.Count == 0) return null;
        string Names(bool custom) => string.Join(", ", changes.Where(c => c.IsCustom == custom).Select(c => c.Model));
        var parts = new List<string>();
        if (changes.Any(c => c.IsCustom)) parts.Add($"now custom: {Names(true)}");
        if (changes.Any(c => !c.IsCustom)) parts.Add($"now standard: {Names(false)}");
        return $"custom-flags-updated: the custom flag of {changes.Count} model(s) did not match D365FO_CUSTOM_MODELS "
            + $"and was corrected ({string.Join("; ", parts)}). No re-extract is needed.";
    }
}

public sealed partial class MetadataRepository
{
    /// <summary>Every indexed model's name and custom flag.</summary>
    public IReadOnlyList<(string Name, bool IsCustom)> ModelCustomFlags()
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string, long)>("SELECT Name, IsCustom FROM Models")
            .Select(r => (r.Item1, r.Item2 != 0))
            .ToList();
    }

    /// <summary>Set the custom flag of the named models, in one transaction.</summary>
    public void SetCustomFlags(IEnumerable<CustomModelFlags.Change> changes)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var change in changes)
            conn.Execute("UPDATE Models SET IsCustom = @custom WHERE Name = @name",
                new { custom = change.IsCustom ? 1 : 0, name = change.Model }, tx);
        tx.Commit();
    }
}
