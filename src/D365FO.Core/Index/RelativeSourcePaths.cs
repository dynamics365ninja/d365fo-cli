using System.Text.Json.Nodes;
using D365FO.Core.ObjectTypes;

namespace D365FO.Core.Index;

/// <summary>
/// Opt-in compaction of list answers: every <c>sourcePath</c> (and file <c>path</c>) becomes relative to the packages
/// root it lives under, and the answer's <c>data</c> names those roots once, in
/// <c>sourceRoots</c>.
/// </summary>
/// <remarks>
/// <para>
/// A search or where-used hit carries the absolute file of the object it found, and every hit
/// repeats the same packages root. On a real installation that root is 60 to 80 characters, so in
/// an answer of 44 class hits about 40% of the bytes were the same prefix 44 times, paid for in
/// the tokens of every agent that read it.
/// </para>
/// <para>
/// The root is found from the path's own shape, <c>&lt;root&gt;\&lt;Package&gt;\&lt;Model&gt;\&lt;AxFolder&gt;\…</c>,
/// with the AOT folder taken from <see cref="ObjectTypeRegistry"/>. So a path from
/// <c>PackagesLocalDirectory</c> and one from a custom metadata folder each get their own root,
/// and no setting has to name either. A path that does not have that shape is left absolute,
/// which a reader tells apart with <see cref="Path.IsPathRooted(string)"/>.
/// </para>
/// <para>
/// <c>Path.Combine(sourceRoots[i], sourcePath)</c> is the original file. When an answer spans
/// more than one root, each relative hit also carries <c>sourceRoot</c>, the index of its root in
/// <c>sourceRoots</c>. With one root there is nothing to choose and the field is left out.
/// </para>
/// <para>
/// Off unless asked for: <c>--relative-paths</c> on the CLI, <c>relativePaths: true</c> on the MCP
/// tools that take it, or <see cref="SettingKey"/> for every such call. An answer whose
/// <c>data</c> is not a JSON object is returned unchanged, since it has nowhere to put the roots.
/// </para>
/// </remarks>
public static class RelativeSourcePaths
{
    /// <summary>Turns relative paths on by default for the commands and MCP tools that support them (<c>1</c> / <c>true</c>).</summary>
    public const string SettingKey = "D365FO_RELATIVE_PATHS";

    /// <summary>
    /// The properties rewritten in each hit: <c>sourcePath</c> in the index records, <c>path</c> in
    /// <c>find object</c> items and the per-method rows of <c>find refs --lines</c>. A value is
    /// rewritten only when it is an absolute AOT file path, so a <c>path</c> that means something else
    /// is left alone.
    /// </summary>
    public static readonly IReadOnlyList<string> PathProperties = ["sourcePath", "path"];

    /// <summary>The property added to <c>data</c>: the distinct roots, in first-seen order.</summary>
    public const string RootsProperty = "sourceRoots";

    /// <summary>The per-hit index into <see cref="RootsProperty"/>, present only when there is more than one root.</summary>
    public const string RootIndexProperty = "sourceRoot";

    /// <summary>Whether <see cref="SettingKey"/> turns the compaction on for calls that do not say.</summary>
    public static bool EnabledBySetting => D365FoSettings.ResolveFlag(SettingKey);

    private static readonly Lazy<HashSet<string>> s_aotFolders = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in ObjectTypeRegistry.All) set.Add(t.AotSubfolder);
        return set;
    });

    /// <summary>
    /// Split an absolute AOT file path into its packages root and the part below it
    /// (<c>&lt;Package&gt;\&lt;Model&gt;\&lt;AxFolder&gt;\…</c>).
    /// </summary>
    /// <returns>False when the path is not rooted or has no AOT folder with a package and a model above it.</returns>
    public static bool TrySplit(string? path, out string root, out string relative)
    {
        root = relative = string.Empty;
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return false;

        // Separator positions, either kind, so an index built on one OS still splits on another.
        var seps = new List<int>();
        for (var i = 0; i < path.Length; i++)
            if (path[i] is '\\' or '/') seps.Add(i);

        // Segment k runs from seps[k-1]+1 to seps[k]-1; the last segment is the file name and is
        // never the AOT folder. The rightmost AOT folder wins, so a label file
        // (AxLabelFile\LabelResources\en-us\X.label.txt) splits at AxLabelFile.
        for (var k = seps.Count - 1; k >= 1; k--)
        {
            var start = seps[k - 1] + 1;
            var segment = path[start..seps[k]];
            if (!s_aotFolders.Value.Contains(segment)) continue;

            // <root>\<Package>\<Model>\<AxFolder>: the root ends at the separator three before it.
            if (k < 3) return false;
            var rootEnd = seps[k - 3];
            root = path[..rootEnd];
            // A root that is the volume itself keeps its separator: "C:\", "/".
            if (root.Length == 0 || root.EndsWith(':')) root = path[..(rootEnd + 1)];
            relative = path[(rootEnd + 1)..];
            return true;
        }
        return false;
    }

    /// <summary>
    /// Rewrite every <see cref="PathProperties"/> value under <paramref name="data"/> in place and add
    /// <see cref="RootsProperty"/> to it.
    /// </summary>
    /// <returns>The number of paths made relative. Zero leaves <paramref name="data"/> untouched.</returns>
    public static int Apply(JsonObject data)
    {
        var hits = new List<(JsonObject Owner, string Key, string Root, string Relative)>();
        Collect(data, hits);
        if (hits.Count == 0) return 0;

        var roots = new List<string>();
        foreach (var (_, _, root, _) in hits)
            if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);

        foreach (var (owner, key, root, relative) in hits)
        {
            owner[key] = relative;
            if (roots.Count > 1)
                owner[RootIndexProperty] = roots.FindIndex(r => string.Equals(r, root, StringComparison.OrdinalIgnoreCase));
        }

        var array = new JsonArray();
        foreach (var r in roots) array.Add(r);
        data[RootsProperty] = array;
        return hits.Count;
    }

    /// <summary>
    /// The envelope with relative paths in its <c>data</c>, or <paramref name="result"/> itself
    /// when it failed, has no object <c>data</c> or carries no path to shorten.
    /// </summary>
    public static ToolResult<object> Apply<T>(ToolResult<T> result)
    {
        if (!result.Ok || result.Data is null)
            return result as ToolResult<object> ?? Rewrap(result, result.Data);
        if (System.Text.Json.JsonSerializer.SerializeToNode(result.Data, D365Json.Options) is not JsonObject data
            || Apply(data) == 0)
            return result as ToolResult<object> ?? Rewrap(result, result.Data);
        return Rewrap(result, data);
    }

    private static ToolResult<object> Rewrap<T>(ToolResult<T> result, object? data) =>
        new(result.Ok, data, result.Error, result.Warnings) { Freshness = result.Freshness };

    private static void Collect(JsonNode? node, List<(JsonObject, string, string, string)> hits)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (PathProperties.Contains(key)
                        && value is JsonValue v && v.TryGetValue<string>(out var path)
                        && TrySplit(path, out var root, out var relative))
                        hits.Add((obj, key, root, relative));
                    else
                        Collect(value, hits);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) Collect(item, hits);
                break;
        }
    }
}
