using System.Collections.Concurrent;
using System.Globalization;

namespace D365FO.Core.Index;

/// <summary>
/// Read-through freshness: before a read answers, re-sync any custom model whose folder changed
/// since the index last read it.
/// </summary>
/// <remarks>
/// <para>
/// A write the CLI makes re-indexes its model itself (<see cref="IndexAutoRefresh"/>), and the
/// daemon's watchers follow the disk while it runs. Any other write did not reach the index: an
/// object saved in Visual Studio, written by another MCP server, or brought in by
/// <c>git checkout</c> stayed invisible until someone ran <c>index sync</c>, and reads answered
/// from the old rows with full confidence.
/// </para>
/// <para>
/// The check compares each custom model's on-disk fingerprint (file count, newest mtime, a hash
/// of the file names, see <see cref="IndexSync.ComputeFingerprint"/>) with the one its last sync
/// stored. It is the comparison <c>index refresh</c> uses to skip untouched models, so it has no
/// tolerance window, and it also notices a deleted or renamed file. <see cref="IndexStaleness"/>
/// is not used here: it allows 60 s of clock skew, so a file saved within a minute of the last
/// sync would never be seen.
/// </para>
/// <para>
/// Only models the index marks custom are looked at. Standard models change only with a platform
/// update, and walking them would cost seconds per check. The check runs at most once per
/// <see cref="TtlEnvVar"/> seconds per index (default <see cref="DefaultTtl"/>), so a burst of
/// reads pays for one walk. A stale model is re-read through
/// <see cref="IndexAutoRefresh.RefreshModel"/>, the same per-model sync a write uses, so method
/// bodies stay in the full-text index when the model had them.
/// </para>
/// <para>
/// A read is never refused because of this. When another process holds the index write lock
/// (<see cref="IndexWriteLock"/>), or a sync fails, the read answers from the index as it is and
/// says so in a warning.
/// </para>
/// <para>Turned off by <c>D365FO_AUTO_REFRESH=0</c> (the switch for write refresh too) or
/// <c>D365FO_READ_FRESHNESS_TTL=0</c>.</para>
/// </remarks>
public static class IndexReadFreshness
{
    /// <summary>Seconds between two checks of one index. <c>0</c> turns the check off.</summary>
    public const string TtlEnvVar = "D365FO_READ_FRESHNESS_TTL";

    /// <summary>Opt-in switch for one-shot CLI reads (<c>1</c> / <c>true</c>). The MCP adapter does not need it.</summary>
    public const string CliEnvVar = "D365FO_READ_FRESHNESS_CLI";

    /// <summary>Check interval when <see cref="TtlEnvVar"/> is unset.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(10);

    /// <summary>Clock, replaceable by tests that need to step past the TTL.</summary>
    internal static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private static readonly ConcurrentDictionary<string, DateTime> s_lastCheck = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, object> s_gates = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> s_modelDirs = new(StringComparer.Ordinal);

    /// <summary>What one check did.</summary>
    /// <param name="Checked">Custom models whose folder was compared with the index.</param>
    /// <param name="Synced">Models re-read because they had changed.</param>
    /// <param name="ElapsedMs">Time the check and the syncs took.</param>
    /// <param name="Warnings">Why a changed model was not re-read (busy index, failed sync), or an unusable setting.</param>
    public sealed record Outcome(
        IReadOnlyList<string> Checked,
        IReadOnlyList<string> Synced,
        long ElapsedMs,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// The check interval, or null when the check is off: <see cref="IndexAutoRefresh.EnvVar"/> turned
    /// off, or <see cref="TtlEnvVar"/> set to <c>0</c>. A value that is not a number of seconds falls
    /// back to <see cref="DefaultTtl"/> and <paramref name="warning"/> says so.
    /// </summary>
    public static TimeSpan? ResolveTtl(out string? warning)
    {
        warning = null;
        if (!IndexAutoRefresh.EnabledByEnvironment()) return null;
        var raw = D365FoSettings.Resolve(TtlEnvVar)?.Trim();
        if (string.IsNullOrEmpty(raw)) return DefaultTtl;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0 && !double.IsInfinity(seconds))
            return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
        warning = $"{TtlEnvVar}='{raw}' is not a number of seconds. Using {DefaultTtl.TotalSeconds:0} s.";
        return DefaultTtl;
    }

    /// <summary>True when <see cref="CliEnvVar"/> opts one-shot CLI reads in.</summary>
    public static bool CliEnabledByEnvironment() => D365FoSettings.ResolveFlag(CliEnvVar);

    /// <summary>
    /// Re-sync the custom models that changed on disk since their last sync, unless the index was
    /// checked less than one TTL ago. Returns null when nothing was checked (off, within the TTL,
    /// no index, no custom model).
    /// </summary>
    /// <param name="databasePath">Index to check. Defaults to the configured one.</param>
    /// <param name="roots">Packages roots to find the custom models in. Defaults to the configured ones (custom roots first).</param>
    public static Outcome? EnsureFresh(string? databasePath = null, IReadOnlyList<string>? roots = null)
    {
        var ttl = ResolveTtl(out var ttlWarning);
        if (ttl is null) return null;

        var cfg = D365FoSettings.FromEnvironment(databasePath);
        var db = cfg.DatabasePath;
        if (string.IsNullOrWhiteSpace(db) || !File.Exists(db)) return null;
        var key = Key(db);

        lock (s_gates.GetOrAdd(key, _ => new object()))
        {
            var now = UtcNow();
            if (s_lastCheck.TryGetValue(key, out var last) && now - last < ttl.Value) return null;
            // Stamped before the work: a check that fails or is refused still waits one TTL before
            // the next try, so a busy index is not hammered by every read.
            s_lastCheck[key] = now;
            return Check(db, roots ?? cfg.ModelRoots, cfg.LabelLanguages, key, ttlWarning);
        }
    }

    /// <summary>
    /// Fold a check's outcome into a result: <c>freshness</c> when models were synced, and the
    /// check's warnings after the result's own. The result is returned as it was when
    /// <paramref name="outcome"/> is null or did nothing worth saying.
    /// </summary>
    public static ToolResult<T> Attach<T>(ToolResult<T> result, Outcome? outcome)
    {
        if (outcome is null || (outcome.Synced.Count == 0 && outcome.Warnings.Count == 0)) return result;
        var warnings = outcome.Warnings.Count == 0
            ? result.Warnings
            : (result.Warnings ?? Array.Empty<string>()).Concat(outcome.Warnings).ToList();
        return result with
        {
            Warnings = warnings,
            Freshness = outcome.Synced.Count > 0
                ? new ReadFreshness(outcome.Synced, outcome.ElapsedMs)
                : result.Freshness,
        };
    }

    /// <summary>The warning a read carries when the check itself threw. The read still answers.</summary>
    public static Outcome Failed(Exception ex) =>
        new(Array.Empty<string>(), Array.Empty<string>(), 0,
            new[] { $"read-freshness-check-failed: {ex.Message}. This answer comes from the index as it was." });

    /// <summary>Forget the last-check times and resolved folders. For tests.</summary>
    internal static void Reset()
    {
        s_lastCheck.Clear();
        s_modelDirs.Clear();
    }

    private static Outcome? Check(string db, IReadOnlyList<string> roots, IReadOnlyList<string> langs,
        string key, string? ttlWarning)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var warnings = new List<string>();
        if (ttlWarning is not null) warnings.Add(ttlWarning);

        IReadOnlyList<MetadataRepository.ModelExtractState> custom;
        IReadOnlyDictionary<string, string?> stored;
        try
        {
            var repo = new MetadataRepository(db);
            custom = repo.GetModelExtractStates().Where(m => m.IsCustom).ToList();
            if (custom.Count == 0) return null;
            stored = repo.GetModelFingerprints();
        }
        catch
        {
            // An index without the tables yet (never extracted) has nothing to keep fresh.
            return null;
        }

        var checkedModels = new List<string>();
        var stale = new List<(string Model, string Dir)>();
        foreach (var model in custom)
        {
            var dir = ModelDir(key, model.Name, roots);
            if (dir is null) continue;  // no folder under the roots: nothing on disk to compare
            checkedModels.Add(model.Name);
            var fingerprint = IndexSync.FormatFingerprint(IndexSync.ScanModel(dir), langs);
            stored.TryGetValue(model.Name, out var known);
            if (!string.Equals(known, fingerprint, StringComparison.Ordinal))
                stale.Add((model.Name, dir));
        }

        var synced = new List<string>();
        if (stale.Count > 0)
        {
            // Zero wait: a read must not stall behind someone else's refresh. The lock is
            // re-entrant on this thread, so the sync below takes it again without waiting.
            using var writeLock = IndexWriteLock.TryAcquire(db, TimeSpan.Zero);
            if (writeLock is null)
            {
                warnings.Add(
                    $"index-busy: {string.Join(", ", stale.Select(s => s.Model))} changed on disk, but another "
                    + "process is writing the index. This answer comes from the index as it was. "
                    + "Ask again in a few seconds.");
            }
            else
            {
                foreach (var (model, dir) in stale)
                {
                    // <root>\<Package>\<Model>: look in the root the folder was found under first.
                    var root = Path.GetDirectoryName(Path.GetDirectoryName(dir));
                    var r = IndexAutoRefresh.RefreshModel(model, root, db);
                    if (r.Ok) synced.Add(model);
                    else
                        warnings.Add(
                            $"index-refresh-failed: model '{model}' changed on disk but could not be re-indexed "
                            + $"({r.Error}). This answer comes from the index as it was. Run `d365fo index sync {model}`.");
                }
            }
        }

        sw.Stop();
        return new Outcome(checkedModels, synced, sw.ElapsedMilliseconds, warnings);
    }

    /// <summary>
    /// The model's folder: the conventional <c>&lt;root&gt;\&lt;Model&gt;\&lt;Model&gt;</c> first, then a
    /// listing of the roots. Kept per process, because a folder rarely moves and listing a standard
    /// packages root costs more than the check itself.
    /// </summary>
    private static string? ModelDir(string key, string model, IReadOnlyList<string> roots)
    {
        var cacheKey = key + "|" + model;
        if (s_modelDirs.TryGetValue(cacheKey, out var known) && Directory.Exists(known)) return known;

        // Root by root, in the order IndexSync looks, so both settle on the same folder.
        string? found = null;
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            var conventional = Path.Combine(root, model, model);
            found = Directory.Exists(conventional) && ObjectTypes.ObjectTypeRegistry.IsModelDirectory(conventional)
                ? conventional
                : IndexSync.FindModelDir([root], model);
            if (found is not null) break;
        }
        if (found is null)
        {
            s_modelDirs.TryRemove(cacheKey, out _);
            return null;
        }
        s_modelDirs[cacheKey] = found;
        return found;
    }

    private static string Key(string db)
    {
        var full = Path.GetFullPath(db);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }
}
