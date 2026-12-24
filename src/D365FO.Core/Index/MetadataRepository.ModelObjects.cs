using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>One object of a model, as <c>models objects</c> lists it.</summary>
    /// <param name="Kind">Object kind: Class, Table, Form, Edt, Enum, MenuItem, …</param>
    /// <param name="Name">Object name.</param>
    /// <param name="Detail">Class: its base class. MenuItem: Display/Action/Output. Extension: the object it extends.</param>
    /// <param name="SourcePath">The object's XML, when the index records it (classes, tables, forms).</param>
    /// <param name="IsAbstract">Class only.</param>
    /// <param name="IsFinal">Class only.</param>
    public sealed record ModelObjectRow(
        string Kind, string Name, string? Detail, string? SourcePath, bool IsAbstract, bool IsFinal);

    private sealed class ModelObjectRaw
    {
        public string? Name { get; set; }
        public string? Detail { get; set; }
        public string? SourcePath { get; set; }
        public long IsAbstract { get; set; }
        public long IsFinal { get; set; }
    }

    /// <summary>The kinds <see cref="ListModelObjects"/> knows, each with its table and columns.</summary>
    private static readonly (string Kind, string Sql)[] ModelObjectQueries =
    [
        ("Class", "SELECT o.Name, o.ExtendsName AS Detail, o.SourcePath, o.IsAbstract, o.IsFinal FROM Classes o"),
        ("Table", "SELECT o.Name, NULL AS Detail, o.SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Tables o"),
        ("Form", "SELECT o.Name, NULL AS Detail, o.SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Forms o"),
        ("Edt", "SELECT o.Name, o.ExtendsName AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Edts o"),
        ("Enum", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Enums o"),
        ("MenuItem", "SELECT o.Name, o.Kind AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM MenuItems o"),
        ("DataEntity", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM DataEntities o"),
        ("View", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Views o"),
        ("Query", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Queries o"),
        ("Map", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Maps o"),
        ("Report", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Reports o"),
        ("Service", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Services o"),
        ("ServiceGroup", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM ServiceGroups o"),
        ("SecurityRole", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM SecurityRoles o"),
        ("SecurityDuty", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM SecurityDuties o"),
        ("SecurityPrivilege", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM SecurityPrivileges o"),
        ("SecurityPolicy", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM SecurityPolicies o"),
        ("ConfigurationKey", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM ConfigurationKeys o"),
        ("Tile", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Tiles o"),
        ("Workspace", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM Workspaces o"),
        ("BusinessEvent", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM BusinessEvents o"),
        ("WorkflowType", "SELECT o.Name, NULL AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM WorkflowTypes o"),
        ("Extension", "SELECT o.ExtensionName AS Name, o.Kind || ' ' || o.TargetName AS Detail, NULL AS SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM ObjectExtensions o"),
        AotObjectQuery("Kpi"),
        AotObjectQuery("AggregateMeasurement"),
        AotObjectQuery("AggregateDimension"),
        AotObjectQuery("LicenseCode"),
        AotObjectQuery("MacroDictionary"),
        AotObjectQuery("Resource"),
    ];

    private static (string Kind, string Sql) AotObjectQuery(string kind) =>
        (kind, $"SELECT o.Name, o.Detail, o.SourcePath, 0 AS IsAbstract, 0 AS IsFinal FROM (SELECT * FROM AotObjects WHERE Kind = '{kind}') o");

    /// <summary>The kinds <see cref="ListModelObjects"/> accepts, in the order it lists them.</summary>
    public static IReadOnlyList<string> ModelObjectKinds { get; } = ModelObjectQueries.Select(q => q.Kind).ToArray();

    /// <summary>
    /// Every indexed object of <paramref name="model"/>, by kind then name; one kind when
    /// <paramref name="kind"/> names one (see <see cref="ModelObjectKinds"/>, case ignored).
    /// </summary>
    public IReadOnlyList<ModelObjectRow> ListModelObjects(string model, string? kind = null)
    {
        using var conn = OpenReadOnly();
        var rows = new List<ModelObjectRow>();
        foreach (var (k, sql) in ModelObjectQueries)
        {
            if (kind is not null && !string.Equals(k, kind, StringComparison.OrdinalIgnoreCase)) continue;
            rows.AddRange(conn.Query<ModelObjectRaw>(
                    sql + " JOIN Models m ON m.ModelId = o.ModelId WHERE m.Name = @model COLLATE NOCASE ORDER BY 1 COLLATE NOCASE",
                    new { model })
                .Select(r => new ModelObjectRow(k, r.Name ?? "", r.Detail, r.SourcePath, r.IsAbstract != 0, r.IsFinal != 0)));
        }
        return rows;
    }
}
