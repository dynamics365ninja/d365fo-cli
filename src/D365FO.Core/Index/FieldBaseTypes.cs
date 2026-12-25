namespace D365FO.Core.Index;

/// <summary>
/// The primitive base type of a table or map field (<c>String</c>, <c>Real</c>, <c>Enum</c>, …).
/// The index records an EDT-typed field as <c>ExtendedDataType</c> and a map field by its EDT or
/// its <c>AxMapField*</c> element, neither of which is the type a caller wants to write a
/// mapping or a select against.
/// </summary>
public sealed class FieldBaseTypes
{
    private readonly Func<string, string?> _edtBaseType;
    private readonly Dictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="edtBaseType">EDT → base type, usually <see cref="MetadataRepository.GetEdtBaseType"/>.</param>
    public FieldBaseTypes(Func<string, string?> edtBaseType) => _edtBaseType = edtBaseType;

    /// <summary>
    /// The base type of a field typed with <paramref name="edtName"/> or <paramref name="enumType"/>,
    /// else what <paramref name="recordedType"/> says when that is a primitive (an
    /// <c>AxTableField*</c> / <c>AxMapField*</c> element name is reduced to its suffix). Null
    /// when nothing is known.
    /// </summary>
    public string? Of(string? recordedType, string? edtName, string? enumType = null)
    {
        if (!string.IsNullOrWhiteSpace(edtName) && Edt(edtName) is { } fromEdt) return fromEdt;
        if (!string.IsNullOrWhiteSpace(enumType)) return "Enum";
        return Primitive(recordedType);
    }

    private string? Edt(string name)
    {
        if (_cache.TryGetValue(name, out var cached)) return cached;
        string? baseType;
        try { baseType = _edtBaseType(name); }
        catch { baseType = null; }
        return _cache[name] = string.IsNullOrWhiteSpace(baseType) ? null : baseType;
    }

    private static readonly string[] Primitives =
        ["String", "Integer", "Int64", "Real", "Date", "UtcDateTime", "Time", "Enum", "Container", "Guid", "GUID"];

    private static string? Primitive(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        foreach (var prefix in new[] { "AxTableField", "AxMapField", "AxViewField" })
            if (type.StartsWith(prefix, StringComparison.Ordinal)) type = type[prefix.Length..];
        return Primitives.FirstOrDefault(p => p.Equals(type, StringComparison.OrdinalIgnoreCase));
    }
}
