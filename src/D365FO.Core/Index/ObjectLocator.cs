using D365FO.Core.ObjectTypes;

namespace D365FO.Core.Index;

/// <summary>
/// <c>find &lt;NAME&gt;</c>: what an object name is (kind, model) and where its file is, from the index.
/// </summary>
public static class ObjectLocator
{
    /// <summary>One object the name matched.</summary>
    /// <param name="Kind">Object kind (class, table, form, menuitemdisplay, tableextension, …).</param>
    /// <param name="Name">Object name, as the index spells it.</param>
    /// <param name="Model">Owning model.</param>
    /// <param name="Path">The object's XML file, or null when it could not be found on disk.</param>
    public sealed record Located(string Kind, string Name, string Model, string? Path);

    /// <summary>
    /// Every object named <paramref name="name"/>. The path is the one the index records, or
    /// <c>&lt;model folder&gt;\Ax&lt;Kind&gt;\&lt;name&gt;.xml</c> under <paramref name="modelRoots"/> when that file
    /// exists. Not found is a failure that points at <c>search</c> for a partial name.
    /// </summary>
    public static ToolResult<object> Find(MetadataRepository repo, string name, IReadOnlyList<string> modelRoots)
    {
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A name is required.");
        var rows = repo.FindObjectsByName(name.Trim());
        if (rows.Count == 0)
            return ToolResult<object>.Fail("NOT_FOUND", $"No indexed object is named '{name}'.",
                $"`d365fo search {name}` finds names that contain it. An object created since the last extract needs `d365fo index refresh --model <MODEL>`.");

        var modelDirs = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var items = rows.Select(r => new Located(r.Kind, r.Name, r.Model, PathOf(r, modelRoots, modelDirs))).ToList();
        return ToolResult<object>.Success(new { name, count = items.Count, items });
    }

    private static string? PathOf(MetadataRepository.NamedObjectRow row, IReadOnlyList<string> roots, Dictionary<string, string?> modelDirs)
    {
        if (!string.IsNullOrWhiteSpace(row.SourcePath) && File.Exists(row.SourcePath)) return row.SourcePath;
        string folder;
        try { folder = ObjectTypeRegistry.Subfolder(row.Kind); }
        catch (ArgumentException) { return row.SourcePath; }
        if (!modelDirs.TryGetValue(row.Model, out var modelDir))
            modelDirs[row.Model] = modelDir = IndexSync.FindModelDir(roots, row.Model);
        if (modelDir is null) return row.SourcePath;
        var path = Path.Combine(modelDir, folder, row.Name + ".xml");
        return File.Exists(path) ? path : row.SourcePath;
    }
}
