using System.Xml.Linq;

namespace D365FO.Core.Index;

/// <summary>
/// Which indexed models reference which, read from the packages' model descriptors
/// (<c>&lt;Package&gt;/Descriptor/&lt;Model&gt;.xml</c>) and completed with the <c>ModelDependencies</c> rows.
/// </summary>
/// <remarks>
/// <para>
/// <c>ModelDependencies</c> alone does not answer it. <c>index extract</c>, <c>index refresh</c> and
/// <c>index sync</c> parse a model folder without its package's descriptor, so the table is empty in an
/// index they built, and an empty table reads as "nothing depends on this model".
/// </para>
/// <para>
/// A descriptor references modules (packages), not models: <c>ApplicationSuite</c> is a module, and its
/// main model is called <c>Foundation</c>. Models of one module see each other without a reference.
/// </para>
/// </remarks>
public sealed class ModelReferenceMap
{
    private sealed record Entry(string Module, IReadOnlyCollection<string> References);

    private readonly Dictionary<string, Entry> _models = new(StringComparer.OrdinalIgnoreCase);
    // Every model of a module, the ones the index does not hold included.
    private readonly Dictionary<string, HashSet<string>> _modules = new(StringComparer.OrdinalIgnoreCase);

    private ModelReferenceMap() { }

    /// <summary>Read the references of every model in <paramref name="repo"/>.</summary>
    public static ModelReferenceMap Read(MetadataRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var map = new ModelReferenceMap();
        var recorded = repo.GetDependencyGraph();
        var descriptors = new Dictionary<string, IReadOnlyDictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in repo.GetModelLocations())
        {
            var package = location.SamplePath is { Length: > 0 } sample && IndexPrune.ModelFolderOf(sample) is { } folder
                ? Path.GetDirectoryName(folder) : null;
            Entry? described = null;
            if (package is not null)
            {
                if (!descriptors.TryGetValue(package, out var models)) descriptors[package] = models = ReadDescriptors(package);
                models.TryGetValue(location.Model, out described);
                foreach (var (name, entry) in models) map.AddToModule(entry.Module, name);
            }
            var references = new HashSet<string>(recorded.GetValueOrDefault(location.Model) ?? [], StringComparer.OrdinalIgnoreCase);
            if (described is not null) references.UnionWith(described.References);
            var module = described?.Module ?? location.Model;
            map._models[location.Model] = new Entry(module, references);
            map.AddToModule(module, location.Model);
        }
        return map;
    }

    /// <summary>
    /// False when neither a descriptor nor a dependency row says what <paramref name="model"/> references.
    /// Every real model references at least the platform, so that means unknown, not none.
    /// </summary>
    public bool Known(string model) => _models.TryGetValue(model, out var e) && e.References.Count > 0;

    /// <summary>The indexed models <see cref="Known"/> is false for.</summary>
    public IReadOnlyList<string> Unread => _models.Keys.Where(m => !Known(m)).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Whether <paramref name="model"/> references <paramref name="other"/>, by its module or by its own name.</summary>
    public bool References(string model, string other) =>
        _models.TryGetValue(model, out var m)
        && m.References.Any(r => Same(r, other) || (_models.TryGetValue(other, out var o) && Same(r, o.Module)));

    /// <summary>The indexed models whose code can call into <paramref name="model"/>: those that reference its module, and its module's other models.</summary>
    public IReadOnlyList<string> DependentsOf(string model)
    {
        if (!_models.TryGetValue(model, out var own)) return [];
        return _models.Keys
            .Where(m => !Same(m, model) && (Same(_models[m].Module, own.Module) || References(m, model)))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// What <paramref name="model"/> references and the index does not hold: a module with no indexed
    /// model by its name, or <c>Model (Module)</c> for the missing models of a partly indexed one.
    /// </summary>
    public IReadOnlyList<string> NotIndexed(string model)
    {
        if (!_models.TryGetValue(model, out var own)) return [];
        var missing = new List<string>();
        foreach (var reference in own.References.Append(own.Module).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var members = _modules.GetValueOrDefault(reference) ?? [];
            if (!members.Any(_models.ContainsKey))
            {
                if (!_models.ContainsKey(reference)) missing.Add(reference);
                continue;
            }
            missing.AddRange(members.Where(m => !_models.ContainsKey(m)).Select(m => $"{m} ({reference})"));
        }
        return missing.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void AddToModule(string module, string model)
    {
        if (!_modules.TryGetValue(module, out var members)) _modules[module] = members = new(StringComparer.OrdinalIgnoreCase);
        members.Add(model);
    }

    private static IReadOnlyDictionary<string, Entry> ReadDescriptors(string package)
    {
        var models = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        string[] files;
        try { files = Directory.GetFiles(Path.Combine(package, "Descriptor"), "*.xml"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return models; }
        foreach (var file in files)
        {
            XElement? root;
            // A descriptor that cannot be read leaves its model unknown, which Known reports.
            try { root = XDocument.Load(file).Root; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { continue; }
            if (root is null) continue;
            string? Text(string name) => root.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } v ? v : null;
            var references = root.Elements()
                .Where(e => e.Name.LocalName == "ModuleReferences")
                .SelectMany(e => e.Elements())
                .Select(e => e.Value.Trim())
                .Where(v => v.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            models[Text("Name") ?? Path.GetFileNameWithoutExtension(file)] =
                new Entry(Text("ModelModule") ?? Path.GetFileName(package), references);
        }
        return models;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
