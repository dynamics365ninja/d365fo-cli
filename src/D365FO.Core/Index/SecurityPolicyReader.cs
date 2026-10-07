using System.Text.Json.Nodes;

namespace D365FO.Core.Index;

/// <summary>
/// Maps the metadata bridge's JSON for an AxSecurityPolicy onto <see cref="SecurityPolicyDetails"/>.
/// The bridge serialises the provider-deserialised object, so properties the XML omitted already
/// carry their effective default; a key that is still absent is reported as unspecified rather than
/// read as "off".
/// </summary>
public static class SecurityPolicyReader
{
    /// <summary>
    /// Bridge-first read (effective provider values), falling back to the index. The bridge result
    /// is annotated with the indexed model/path when the policy is also indexed.
    /// </summary>
    public static SecurityPolicyDetails? Resolve(MetadataRepository repo, string name)
    {
        if (Bridge.BridgeGate.ShouldTry() && Bridge.BridgeGate.TryReadSecurityPolicy(name) is JsonObject node)
        {
            var details = FromBridge(node, name);
            var indexed = repo.GetSecurityPolicy(name);
            return indexed is null
                ? details
                : details with { Model = details.Model ?? indexed.Model, SourcePath = indexed.SourcePath };
        }
        return repo.GetSecurityPolicyDetails(name);
    }

    public static SecurityPolicyDetails FromBridge(JsonObject node, string requestedName)
    {
        var constrainedTable = Str(node, "ConstrainedTable");
        var enabled = Str(node, "Enabled");
        var operation = Str(node, "Operation");
        var contextType = Str(node, "ContextType");

        var unspecified = new List<string>();
        if (constrainedTable is null) unspecified.Add("ConstrainedTable");
        if (enabled is null) unspecified.Add("Enabled");
        if (operation is null) unspecified.Add("Operation");
        if (contextType is null) unspecified.Add("ContextType");

        return new SecurityPolicyDetails(
            Source: "bridge",
            Evidence: unspecified.Count == 0 ? "Complete" : "Partial",
            Name: Str(node, "Name") ?? requestedName,
            PrimaryTable: Str(node, "PrimaryTable"),
            ConstrainedTable: constrainedTable,
            Operation: operation,
            Enabled: enabled,
            ContextType: contextType,
            ContextString: Str(node, "ContextString"),
            RoleName: Str(node, "RoleName"),
            Query: Str(node, "Query"),
            UseNotExistJoin: Str(node, "UseNotExistJoin"),
            Label: Str(node, "Label"),
            ConstrainedTables: ReadTree(Get(node, "ConstrainedTables")),
            Unspecified: unspecified,
            Model: Str(node, "Model") ?? Str(node, "_model"),
            SourcePath: null,
            Note: unspecified.Count == 0
                ? null
                : "The metadata provider did not report: " + string.Join(", ", unspecified) + ".");
    }

    private static IReadOnlyList<PolicyConstrainedTableInfo> ReadTree(JsonNode? array)
    {
        if (array is not JsonArray items || items.Count == 0)
            return Array.Empty<PolicyConstrainedTableInfo>();

        var result = new List<PolicyConstrainedTableInfo>(items.Count);
        foreach (var item in items)
        {
            if (item is not JsonObject o) continue;
            result.Add(new PolicyConstrainedTableInfo(
                Name: Str(o, "Name") ?? "",
                Constrained: Str(o, "Constrained"),
                TableRelation: Str(o, "TableRelation"),
                Kind: null,
                Children: ReadTree(Get(o, "ConstrainedTables"))));
        }
        return result;
    }

    private static JsonNode? Get(JsonObject o, string key)
    {
        foreach (var kv in o)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        return null;
    }

    private static string? Str(JsonObject o, string key)
    {
        var v = Get(o, key);
        if (v is null) return null;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return string.IsNullOrWhiteSpace(s) ? null : s;
            if (jv.TryGetValue<bool>(out var b)) return b ? "Yes" : "No";
            return jv.ToString();
        }
        return null;
    }
}
