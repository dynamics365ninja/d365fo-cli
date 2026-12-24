using System.Text.Json.Nodes;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// The brief shape of a table: its properties, each field's name, type and EDT, index names
/// with their fields, and relation names with the related table. <c>get table --brief</c> and
/// MCP <c>get_object_info(objectType=table, detail=brief)</c> return it.
/// </summary>
/// <remarks>
/// The full answer is the right one when an agent is about to change a table, and the wrong
/// one when it only needs to know what the table holds. Measured on a real installation:
/// <c>get table</c> for one 60-field custom table returned 42.7k characters through the
/// bridge, of which fields were 24k, field groups 12k and relations 7k — mostly per-field
/// property bags and relation constraints nobody asked about. The brief keeps the facts a
/// caller needs to write a select or a join and drops the rest. The default output is
/// unchanged: existing callers depend on its shape.
/// </remarks>
/// <summary>A method in a brief: <c>static</c> only when true, and the return type's kind and base type when known.</summary>
public sealed record BriefMethod(string Name, bool? Static, string? ReturnType, string? ReturnKind, string? ReturnBaseType);

public static class TableBrief
{
    /// <summary>The value of <c>detail</c> in a brief answer.</summary>
    public const string Detail = "brief";

    /// <summary>Brief shape from the index.</summary>
    /// <param name="details">The indexed table.</param>
    /// <param name="edtBaseType">
    /// EDT → primitive base type (<see cref="MetadataRepository.GetEdtBaseType"/>). The index
    /// records an EDT-typed field's kind (<c>ExtendedDataType</c>), not its type; with this the
    /// brief reports <c>Real</c>, <c>Int64</c>, … instead (issue #233). Without it, or when the
    /// EDT has no indexed base type, the recorded kind is reported as before.
    /// </param>
    /// <param name="methods">
    /// Each method's name, static flag, return type and what that type is (<see cref="TypeDescriber"/>);
    /// null leaves methods out, as before, with only their count.
    /// </param>
    public static object FromIndex(TableDetails details, Func<string, string?>? edtBaseType = null, TypeDescriber? methods = null)
    {
        var typeOf = FieldTypes(edtBaseType);
        return new
        {
            detail = Detail,
            table = details.Table,
            fields = details.Fields.Select(f => new { name = f.Name, type = typeOf(f), edt = f.EdtName }).ToList(),
            indexes = details.Indexes.Select(i => new
            {
                name = i.Name,
                fields = SplitCsv(i.FieldsCsv),
                unique = i.AllowDuplicates ? (bool?)null : true,
            }).ToList(),
            // The index also records relations other tables declare TO this one; the brief is the
            // table's own shape, so only the relations it declares.
            relations = details.Relations
                .Where(r => string.Equals(r.FromTable, details.Table.Name, StringComparison.OrdinalIgnoreCase))
                .Select(r => new { name = r.RelationName, relatedTable = r.ToTable })
                .ToList(),
            methodCount = details.Methods.Count,
            methods = methods is null ? null : Methods(details.Methods, methods),
        };
    }

    /// <summary>The brief method list: name, static flag, return type, its kind and its base type.</summary>
    public static IReadOnlyList<BriefMethod> Methods(IEnumerable<TableMethodInfo> methods, TypeDescriber types)
        => methods.Select(m =>
        {
            var (kind, baseType) = types.Describe(m.ReturnType);
            return new BriefMethod(m.Name, m.IsStatic ? true : null, m.ReturnType, kind, baseType);
        }).ToList();

    /// <summary>
    /// A field's type for the brief: the base type of its EDT when it is known, else what the
    /// index recorded. Memoised per EDT, since a table's fields share a handful of them.
    /// </summary>
    private static Func<TableFieldInfo, string?> FieldTypes(Func<string, string?>? edtBaseType)
    {
        var cache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        return f =>
        {
            if (edtBaseType is null || string.IsNullOrWhiteSpace(f.EdtName)) return f.Type;
            if (!cache.TryGetValue(f.EdtName, out var baseType))
            {
                try { baseType = edtBaseType(f.EdtName); }
                catch { baseType = null; }
                cache[f.EdtName] = baseType;
            }
            return string.IsNullOrWhiteSpace(baseType) ? f.Type : baseType;
        };
    }

    /// <summary>
    /// Brief shape from the bridge payload (the serialised AxTable, PascalCase members).
    /// <paramref name="indexed"/> supplies each field's type, which the payload does not carry
    /// (it is the concrete <c>AxTableField*</c> subclass); without it only enum fields are typed.
    /// <paramref name="edtBaseType"/> turns an indexed EDT field's type into its base type, as in
    /// <see cref="FromIndex"/>.
    /// </summary>
    public static JsonObject FromBridge(JsonObject payload, TableDetails? indexed, Func<string, string?>? edtBaseType = null,
        TypeDescriber? methods = null)
    {
        var typeOf = FieldTypes(edtBaseType);
        var types = indexed?.Fields
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => typeOf(g.First()), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var properties = new JsonObject();
        foreach (var (key, value) in payload)
            if (value is JsonValue) properties[key] = value.DeepClone();

        var fields = new JsonArray();
        foreach (var field in Items(payload, "Fields"))
        {
            var name = Text(field, "Name");
            var enumType = Text(field, "EnumType");
            var type = name is not null && types.TryGetValue(name, out var t) ? t : null;
            fields.Add(Compact(new JsonObject
            {
                ["name"] = name,
                ["type"] = type ?? (enumType is not null ? "Enum" : null),
                ["edt"] = Text(field, "ExtendedDataType"),
                ["enumType"] = enumType,
            }));
        }

        var indexes = new JsonArray();
        foreach (var index in Items(payload, "Indexes"))
        {
            var columns = new JsonArray();
            foreach (var column in Items(index, "Fields"))
                if ((Text(column, "DataField") ?? Text(column, "Name")) is { } c) columns.Add(c);
            indexes.Add(Compact(new JsonObject
            {
                ["name"] = Text(index, "Name"),
                ["fields"] = columns,
                ["unique"] = string.Equals(Text(index, "AllowDuplicates"), "Yes", StringComparison.OrdinalIgnoreCase)
                    ? null : (JsonNode)true,
            }));
        }

        var relations = new JsonArray();
        foreach (var relation in Items(payload, "Relations"))
            relations.Add(Compact(new JsonObject
            {
                ["name"] = Text(relation, "Name"),
                ["relatedTable"] = Text(relation, "RelatedTable"),
            }));

        var brief = new JsonObject
        {
            ["detail"] = Detail,
            ["properties"] = properties,
            ["fields"] = fields,
            ["indexes"] = indexes,
            ["relations"] = relations,
            ["methodCount"] = Items(payload, "Methods").Count(),
        };
        // From the index: the payload's methods carry source, not a parsed return type.
        if (methods is not null && indexed is not null)
            brief["methods"] = System.Text.Json.JsonSerializer.SerializeToNode(Methods(indexed.Methods, methods), D365FO.Core.D365Json.Options);
        return brief;
    }

    private static IReadOnlyList<string> SplitCsv(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? Array.Empty<string>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static JsonNode? Member(JsonObject obj, string name) =>
        obj.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static IEnumerable<JsonObject> Items(JsonObject obj, string name) =>
        Member(obj, name) is JsonArray array ? array.OfType<JsonObject>() : Enumerable.Empty<JsonObject>();

    private static string? Text(JsonObject obj, string name) =>
        Member(obj, name) is JsonValue value && value.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) ? s : null;

    /// <summary>Drop null members, as the index answer does (D365Json ignores nulls).</summary>
    private static JsonObject Compact(JsonObject obj)
    {
        foreach (var key in obj.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            obj.Remove(key);
        return obj;
    }
}
