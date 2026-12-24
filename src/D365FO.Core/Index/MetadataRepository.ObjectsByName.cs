using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>One indexed object whose name matched exactly.</summary>
    /// <param name="Kind">Object kind, as <see cref="ObjectTypes.ObjectTypeRegistry"/> spells it (class, table, menuitemdisplay, tableextension, …).</param>
    /// <param name="Name">Object name, as the index spells it.</param>
    /// <param name="Model">Owning model.</param>
    /// <param name="SourcePath">The object's XML, when the index records it.</param>
    public sealed record NamedObjectRow(string Kind, string Name, string Model, string? SourcePath);

    private static readonly string[] NamedObjectQueries =
    [
        "SELECT 'class' AS Kind, o.Name, m.Name AS Model, o.SourcePath FROM Classes o",
        "SELECT 'table' AS Kind, o.Name, m.Name AS Model, o.SourcePath FROM Tables o",
        "SELECT 'form' AS Kind, o.Name, m.Name AS Model, o.SourcePath FROM Forms o",
        "SELECT 'edt' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Edts o",
        "SELECT 'enum' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Enums o",
        "SELECT 'menuitem' || lower(o.Kind) AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM MenuItems o",
        "SELECT 'dataentityview' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM DataEntities o",
        "SELECT 'view' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Views o",
        "SELECT 'query' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Queries o",
        "SELECT 'map' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Maps o",
        "SELECT 'report' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Reports o",
        "SELECT 'service' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Services o",
        "SELECT 'servicegroup' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM ServiceGroups o",
        "SELECT 'securityrole' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM SecurityRoles o",
        "SELECT 'securityduty' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM SecurityDuties o",
        "SELECT 'securityprivilege' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM SecurityPrivileges o",
        "SELECT 'securitypolicy' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM SecurityPolicies o",
        "SELECT 'configurationkey' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM ConfigurationKeys o",
        "SELECT 'tile' AS Kind, o.Name, m.Name AS Model, NULL AS SourcePath FROM Tiles o",
        "SELECT lower(o.Kind) AS Kind, o.Name, m.Name AS Model, o.SourcePath FROM AotObjects o",
        "SELECT lower(o.Kind) || 'extension' AS Kind, o.ExtensionName AS Name, m.Name AS Model, o.SourcePath FROM ObjectExtensions o",
    ];

    /// <summary>
    /// Every indexed object named <paramref name="name"/> (case ignored), of any kind and model.
    /// An extension matches by its own name (<c>CustTable.MyModel</c>), not by the object it extends.
    /// </summary>
    public IReadOnlyList<NamedObjectRow> FindObjectsByName(string name)
    {
        using var conn = OpenReadOnly();
        var rows = new List<NamedObjectRow>();
        foreach (var sql in NamedObjectQueries)
        {
            var nameColumn = sql.Contains("ExtensionName AS Name", StringComparison.Ordinal) ? "o.ExtensionName" : "o.Name";
            rows.AddRange(conn.Query<NamedObjectRaw>(
                    sql + $" JOIN Models m ON m.ModelId = o.ModelId WHERE {nameColumn} = @name COLLATE NOCASE", new { name })
                .Select(r => new NamedObjectRow(r.Kind ?? "", r.Name ?? "", r.Model ?? "", r.SourcePath)));
        }
        return rows;
    }

    private sealed class NamedObjectRaw
    {
        public string? Kind { get; set; }
        public string? Name { get; set; }
        public string? Model { get; set; }
        public string? SourcePath { get; set; }
    }
}
