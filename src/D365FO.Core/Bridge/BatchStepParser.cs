using System.Text.Json;

namespace D365FO.Core.Bridge;

/// <summary>
/// Parses the JSON step array both write surfaces accept for a batched modification —
/// <c>d365fo modify batch --operations</c> and the MCP <c>modify_object</c> tool's
/// <c>operations</c> argument.
/// </summary>
/// <remarks>
/// <para>
/// It lives in Core rather than beside the CLI command because it is the shape of an input,
/// not of a command. While it was CLI-only, MCP had no batch at all: an agent applying five
/// edits to one table published four intermediate states of that table, each its own bridge
/// read, write and journal entry.
/// </para>
/// <para>
/// Operation names resolve through <see cref="ObjectModifyEngine.TryParseOperation"/>, the same
/// map the sub-commands and the MCP <c>action</c> use. The parser used to derive the enum
/// spelling itself (<c>add-field</c> → <c>AddField</c> → <see cref="ObjectModifyEngine.Operation"/>),
/// which worked for every operation whose command name matched its enum name and failed for the
/// one that does not: <c>property</c> is <c>SetProperty</c>, so a step naming the operation the
/// error text itself recommends was refused as unknown.
/// </para>
/// </remarks>
public static class BatchStepParser
{
    /// <summary>
    /// Turn a JSON array of steps into requests.
    /// </summary>
    /// <remarks>
    /// A step may name its own object with <c>"kind"</c>, <c>"object"</c> and <c>"model"</c>
    /// (issue #268); the arguments are the defaults for a step that does not. Whether the steps
    /// named any object is what <see cref="NamesObjects(JsonElement)"/> reports, and decides
    /// between a batch on one object and a batch over several.
    /// </remarks>
    /// <param name="json">The step array. Anything else throws.</param>
    /// <param name="kind">Object kind a step inherits when it names none.</param>
    /// <param name="objectName">Object a step applies to when it names none.</param>
    /// <param name="model">Model a step inherits when it names none.</param>
    /// <exception cref="InvalidOperationException">The array, or one step, is not usable.</exception>
    public static List<ObjectModifyEngine.ModifyRequest> Parse(
        string json, string kind, string objectName, string? model)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement, kind, objectName, model);
    }

    /// <summary>Step-array overload for callers that already hold the parsed element (MCP).</summary>
    /// <exception cref="InvalidOperationException">The array, or one step, is not usable.</exception>
    public static List<ObjectModifyEngine.ModifyRequest> Parse(
        JsonElement array, string kind, string objectName, string? model)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("expected a JSON array of steps");

        var steps = new List<ObjectModifyEngine.ModifyRequest>();
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            index++;
            if (element.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"step {index} is not an object");
            var name = Str(element, "operation") ?? Str(element, "op")
                       ?? throw new InvalidOperationException($"step {index} has no \"operation\"");
            if (!ObjectModifyEngine.TryParseOperation(name, out var operation))
                throw new InvalidOperationException($"step {index}: unknown operation \"{name}\"");

            // A key nothing reads used to be dropped in silence: `properties` on add-control was
            // accepted by --dry-run and never written.
            var unknown = element.EnumerateObject().Select(p => p.Name).Where(k => !KnownKeys.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"step {index}: unknown key(s) {string.Join(", ", unknown.Select(k => $"\"{k}\""))}; " +
                    $"a step takes: {string.Join(", ", KnownKeys.Order(StringComparer.Ordinal))}");
            }

            steps.Add(new ObjectModifyEngine.ModifyRequest
            {
                Operation = operation,
                Kind = Str(element, "kind") ?? kind,
                ObjectName = Str(element, "object") ?? Str(element, "objectName") ?? objectName,
                Model = Str(element, "model") ?? model,
                Member = Str(element, "member") ?? Str(element, "name") ?? Str(element, "control") ?? "",
                Value = Str(element, "value"),
                Clear = Bool(element, "clear"),
                Type = Str(element, "type") ?? Str(element, "edt"),
                Label = Str(element, "label"),
                Mandatory = Bool(element, "mandatory"),
                NoEdit = Bool(element, "noEdit"),
                NoEditOnCreate = Bool(element, "noEditOnCreate"),
                Property = Str(element, "property"),
                Parent = Str(element, "parent"),
                DataSource = Str(element, "dataSource"),
                DataField = Str(element, "dataField"),
                Virtual = Bool(element, "virtual"),
                DataMethod = Str(element, "dataMethod"),
                Table = Str(element, "table"),
                JoinSource = Str(element, "joinSource"),
                LinkType = Str(element, "linkType"),
                Fields = Strings(element, "fields"),
                RelatedTable = Str(element, "relatedTable"),
                RelatedField = Str(element, "relatedField"),
                FixedConstraints = Strings(element, "fixed"),
                RelatedFixedConstraints = Strings(element, "relatedFixed"),
                Cardinality = Str(element, "cardinality"),
                RelatedCardinality = Str(element, "relatedCardinality"),
                RelationshipType = Str(element, "relationshipType"),
                NoValidate = Bool(element, "noValidate"),
                RelationConstraints = Strings(element, "constraints"),
                RelationName = Str(element, "relationName"),
                OnDelete = Str(element, "onDelete"),
                ForeignKey = Bool(element, "foreignKey"),
                DeleteAction = Str(element, "action") ?? Str(element, "deleteAction"),
                AllowDuplicates = Bool(element, "allowDuplicates"),
                AlternateKey = Bool(element, "alternateKey"),
                NewName = Str(element, "newName"),
                DataSourceName = Str(element, "dataSourceName") ?? Str(element, "dataSource"),
                RangeValue = Str(element, "rangeValue") ?? Str(element, "value"),
                EntryPointType = Str(element, "entryPointType") ?? Str(element, "type"),
                MenuElementType = Str(element, "menuElementType") ?? Str(element, "type"),
                MenuTarget = Str(element, "target"),
                MenuItemType = Str(element, "menuItemType"),
                After = Str(element, "after"),
                Before = Str(element, "before"),
                Access = Str(element, "access") ?? Str(element, "entityAccess"),
                DataEntity = Str(element, "dataEntity") ?? Str(element, "entity"),
                ServiceMethod = Str(element, "method"),
                Properties = Properties(element, index),
            });
        }
        return steps;
    }

    /// <summary>True when any step names its own object (<c>"object"</c> or <c>"objectName"</c>).</summary>
    public static bool NamesObjects(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return NamesObjects(doc.RootElement);
    }

    /// <inheritdoc cref="NamesObjects(string)"/>
    public static bool NamesObjects(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array
        && array.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object
                                           && (Str(e, "object") is not null || Str(e, "objectName") is not null));

    /// <summary>Every key a step may carry; anything else is refused.</summary>
    private static readonly IReadOnlySet<string> KnownKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "operation", "op", "kind", "object", "objectName", "model", "member", "name", "control", "value", "clear",
        "type", "edt", "label", "mandatory", "noEdit", "noEditOnCreate", "property", "parent", "dataSource",
        "dataField", "dataMethod", "table", "joinSource", "linkType", "fields", "relatedTable", "relatedField",
        "fixed", "relatedFixed", "cardinality", "relatedCardinality", "relationshipType", "noValidate",
        "constraints", "relationName", "onDelete", "foreignKey",
        "action", "deleteAction", "allowDuplicates", "alternateKey", "newName", "dataSourceName", "rangeValue",
        "entryPointType", "menuElementType", "target", "menuItemType", "after", "before", "access", "entityAccess", "dataEntity", "entity", "method", "properties",
    };

    /// <summary><c>"properties": {"Caption": "@X", "Style": "Default"}</c>, values as strings.</summary>
    private static IReadOnlyDictionary<string, string>? Properties(JsonElement element, int index)
    {
        if (!element.TryGetProperty("properties", out var value)) return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"step {index}: \"properties\" must be an object of name/value pairs");
        return value.EnumerateObject().ToDictionary(
            p => p.Name,
            p => p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString()!,
                JsonValueKind.True => "Yes",
                JsonValueKind.False => "No",
                JsonValueKind.Number => p.Value.GetRawText(),
                _ => throw new InvalidOperationException($"step {index}: property \"{p.Name}\" must be a string, number or boolean"),
            },
            StringComparer.OrdinalIgnoreCase);
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string>? Strings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        return value.EnumerateArray()
            .Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => v.GetString()!)
            .ToList();
    }
}
