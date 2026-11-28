namespace D365FO.Core.Index;

/// <summary>
/// Why <c>index extract</c> / <c>index refresh</c> read a model, so a long run can be told apart
/// from a hang. A refresh with nothing to do skips every model in seconds. When it instead reads
/// a hundred models, the caller (often an agent or a scheduled task with no terminal) sees only
/// the elapsed time, and an index upgrade that clears fingerprints on purpose looks exactly like
/// a refresh that stopped recognising unchanged models.
/// </summary>
public static class RefreshReason
{
    /// <summary>A plain <c>index extract</c>: every model is read.</summary>
    public const string Extract = "extract";

    /// <summary><c>index refresh --force</c>.</summary>
    public const string Forced = "forced";

    /// <summary>The model is not in the index yet.</summary>
    public const string NewModel = "new-model";

    /// <summary>
    /// The model is indexed but has no stored fingerprint. An index upgrade clears it on purpose
    /// when the extractor learned to read something the old rows lack, and a model whose last
    /// extract did not finish has none either.
    /// </summary>
    public const string NoFingerprint = "no-fingerprint";

    /// <summary>The model's files differ from the stored fingerprint.</summary>
    public const string Changed = "changed";

    /// <summary>No fingerprints to compare: a file is newer than the <c>--since</c> threshold.</summary>
    public const string NewerThanSince = "newer-than-since";

    /// <summary>
    /// The reason for one model that the run is about to read (it was not skipped).
    /// </summary>
    /// <param name="model">The model folder name.</param>
    /// <param name="storedFingerprints">The index's fingerprints, or null when the run does not compare them.</param>
    /// <param name="forced">The caller asked for every model to be read.</param>
    /// <param name="hasSince">The run filters on a <c>--since</c> threshold.</param>
    public static string For(string model, IReadOnlyDictionary<string, string?>? storedFingerprints, bool forced, bool hasSince)
    {
        if (forced) return Forced;
        if (storedFingerprints is null) return hasSince ? NewerThanSince : Extract;
        if (!storedFingerprints.TryGetValue(model, out var stored)) return NewModel;
        return string.IsNullOrEmpty(stored) ? NoFingerprint : Changed;
    }

    /// <summary>
    /// A sentence for the run's answer when its reasons need one, or null. Only the case that
    /// surprises people is explained: many models read by a refresh because their fingerprint
    /// was cleared.
    /// </summary>
    public static string? Note(IReadOnlyDictionary<string, int> counts)
    {
        if (!counts.TryGetValue(NoFingerprint, out var n) || n == 0) return null;
        return $"{n} model(s) had no stored fingerprint, so they were read in full. An index upgrade clears "
            + "the fingerprint on purpose when the extractor learned to read something the old rows lack, "
            + "and a model whose last extract did not finish has none either. Each is read once. The next "
            + "refresh skips unchanged models again.";
    }
}
