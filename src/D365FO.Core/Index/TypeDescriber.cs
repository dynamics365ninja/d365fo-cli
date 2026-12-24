namespace D365FO.Core.Index;

/// <summary>
/// What a type name in a method signature is: an X++ primitive, an EDT, an enum, a table, a
/// class, …, with its primitive base type where it has one. <c>get table --brief --include
/// methods</c> gives it for each return type, so a caller that types an ER path or a binding
/// needs no second lookup per method.
/// </summary>
public sealed class TypeDescriber
{
    private static readonly Dictionary<string, string?> XppPrimitives = new(StringComparer.OrdinalIgnoreCase)
    {
        ["str"] = "String", ["int"] = "Integer", ["int64"] = "Int64", ["real"] = "Real",
        ["date"] = "Date", ["utcdatetime"] = "UtcDateTime", ["timeofday"] = "Time",
        ["boolean"] = "Boolean", ["container"] = "Container", ["guid"] = "Guid",
        ["anytype"] = null, ["void"] = null, ["var"] = null,
    };

    private readonly MetadataRepository _repo;
    private readonly Dictionary<string, (string? Kind, string? BaseType)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public TypeDescriber(MetadataRepository repo) => _repo = repo;

    /// <summary>
    /// The kind (<c>primitive</c>, <c>edt</c>, <c>enum</c>, <c>table</c>, <c>view</c>,
    /// <c>map</c>, <c>class</c>, …) and base type of <paramref name="typeName"/>; nulls when the
    /// name is unknown. Kernel types count as known.
    /// </summary>
    public (string? Kind, string? BaseType) Describe(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return (null, null);
        var name = typeName.Trim();
        if (_cache.TryGetValue(name, out var cached)) return cached;
        return _cache[name] = Resolve(name);
    }

    private (string? Kind, string? BaseType) Resolve(string name)
    {
        if (XppPrimitives.TryGetValue(name, out var primitive)) return ("primitive", primitive);
        IReadOnlyList<MetadataRepository.NamedObjectRow> rows;
        try { rows = _repo.FindObjectsByName(name); }
        catch { rows = []; }
        string[] order = ["edt", "enum", "table", "view", "map", "dataentityview", "class"];
        foreach (var kind in order)
        {
            if (!rows.Any(r => r.Kind == kind)) continue;
            return kind switch
            {
                "edt" => ("edt", _repo.GetEdtBaseType(name)),
                "enum" => ("enum", "Enum"),
                _ => (kind, null),
            };
        }
        foreach (var kind in new[] { "edt", "enum", "table", "class" })
            if (KernelTypeLookup.Find(kind, name) is { } kernel) return (kind, kernel.BaseType);
        return (null, null);
    }
}
