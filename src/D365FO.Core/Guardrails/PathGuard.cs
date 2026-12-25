// <copyright file="PathGuard.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

namespace D365FO.Core.Guardrails;

/// <summary>
/// Validates that file write paths stay within an allowed boundary
/// (PackagesLocalDirectory or workspace root). Prevents directory traversal
/// attacks where a malicious or malformed path argument could write to
/// arbitrary locations on disk.
/// </summary>
public static class PathGuard
{
    /// <summary>
    /// Ensures <paramref name="targetPath"/> is contained within at least one
    /// of the allowed root directories. Throws <see cref="IOException"/> on
    /// violation.
    /// </summary>
    /// <param name="targetPath">Absolute path to validate.</param>
    /// <param name="allowedRoots">
    /// Allowed root directories. Null/empty entries are ignored.
    /// When no non-null roots are provided, the current working directory is
    /// used as the boundary.
    /// </param>
    public static void EnsureWithinBoundary(string targetPath, params string?[] allowedRoots)
    {
        var full = Path.GetFullPath(targetPath);

        // Collect non-null, non-empty roots; fall back to cwd.
        var roots = allowedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => NormalizeDirPath(Path.GetFullPath(r!)))
            .ToList();

        if (roots.Count == 0)
        {
            roots.Add(NormalizeDirPath(Environment.CurrentDirectory));
        }

        // The system temp directory is always allowed — tests and staging
        // workflows legitimately write to temp before final placement.
        roots.Add(NormalizeDirPath(Path.GetTempPath()));

        foreach (var root in roots)
        {
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return; // Path is within this allowed root.
            }
        }

        throw new IOException(
            $"Path traversal blocked: '{full}' is outside the allowed boundaries " +
            $"[{string.Join(", ", roots.Select(r => r.TrimEnd(Path.DirectorySeparatorChar)))}]. " +
            "A model store outside PackagesLocalDirectory (a unified developer environment, a repo " +
            "checkout) belongs in D365FO_CUSTOM_PACKAGES_PATH, or set D365FO_WORKSPACE_PATH to it.");
    }

    /// <summary>
    /// The check every write path makes: <paramref name="targetPath"/> is inside a write root
    /// (<see cref="EnsureWithinBoundary"/>) and not inside a read-only one.
    /// </summary>
    public static void EnsureWritable(string targetPath, D365FoSettings settings)
    {
        EnsureNotReadOnly(targetPath, settings);
        EnsureWithinBoundary(targetPath, settings.WriteRoots);
    }

    /// <summary>
    /// Throws <see cref="ReadOnlyRootException"/> when <paramref name="targetPath"/> is in a root
    /// of <see cref="D365FoSettings.ReadOnlyPackagesKey"/>. For writers that may otherwise write
    /// anywhere, such as a form repaired at a path the user gave.
    /// </summary>
    public static void EnsureNotReadOnly(string targetPath, D365FoSettings? settings = null)
    {
        if (ReadOnlyRootOf(targetPath, settings ?? D365FoSettings.FromEnvironment()) is { } root)
            throw new ReadOnlyRootException(targetPath, root);
    }

    /// <summary>
    /// The read-only root that holds <paramref name="path"/>, or null when it may be written.
    /// </summary>
    /// <remarks>
    /// Compared with links resolved: a packages folder often holds a junction to a repo, and the
    /// file reached through it is still that repo's. When a writable root lies inside a read-only
    /// one, or the other way round, the deeper of the two decides.
    /// </remarks>
    public static string? ReadOnlyRootOf(string path, D365FoSettings settings)
    {
        if (settings.ReadOnlyPackagesPaths.Count == 0) return null;
        // `\\?\C:\x` is C:\x to the file system, and GetFullPath leaves the prefix alone.
        if (OperatingSystem.IsWindows() && path.Length > 6 && path[5] == ':'
            && (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)))
            path = path[4..];
        var full = Index.IndexSync.RealPath(path);
        int Depth(string root)
        {
            var real = Index.IndexSync.RealPath(root);
            return NormalizeDirPath(full).StartsWith(NormalizeDirPath(real), StringComparison.OrdinalIgnoreCase) ? real.Length : -1;
        }

        var holder = settings.ReadOnlyPackagesPaths
            .Select(r => (Root: r, Depth: Depth(r))).Where(r => r.Depth >= 0)
            .OrderByDescending(r => r.Depth).FirstOrDefault();
        if (holder.Root is null) return null;
        var writable = settings.WriteRoots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Depth(r!)).DefaultIfEmpty(-1).Max();
        return writable > holder.Depth ? null : holder.Root;
    }

    /// <summary>
    /// The read-only root that holds <paramref name="model"/>, or null when the model may be
    /// written or is not under any configured root.
    /// </summary>
    public static string? ReadOnlyRootOfModel(string? model, D365FoSettings? settings = null)
    {
        settings ??= D365FoSettings.FromEnvironment();
        if (string.IsNullOrWhiteSpace(model) || settings.ReadOnlyPackagesPaths.Count == 0) return null;
        return Index.IndexSync.FindWritableModelDir(settings.ModelRoots, model) is { } dir
            ? ReadOnlyRootOf(dir, settings) : null;
    }

    internal static bool SamePath(string a, string b)
        => string.Equals(Index.IndexSync.RealPath(a), Index.IndexSync.RealPath(b), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDirPath(string dir)
    {
        // Ensure trailing separator so "/foo" doesn't match "/foobar".
        if (!dir.EndsWith(Path.DirectorySeparatorChar))
            return dir + Path.DirectorySeparatorChar;
        return dir;
    }
}

/// <summary>A write was aimed at a root of <see cref="D365FoSettings.ReadOnlyPackagesKey"/>.</summary>
public sealed class ReadOnlyRootException(string path, string root)
    : IOException($"'{path}' is in '{root}', which {D365FoSettings.ReadOnlyPackagesKey} lists as read-only. " + Hint)
{
    /// <summary>What to do instead.</summary>
    public const string Hint =
        "Put the change in a model of your own, for example as an extension, or make it in that repo's own workspace.";
}
