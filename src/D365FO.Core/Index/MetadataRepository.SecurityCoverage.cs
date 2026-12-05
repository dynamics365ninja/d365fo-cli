using Dapper;

namespace D365FO.Core.Index;

/// <summary>
/// An object a user reaches through security: a menu item, a data entity or a service
/// operation. <see cref="EntryPointType"/> is the ObjectType a privilege grants it under
/// (MenuItemDisplay, MenuItemAction, MenuItemOutput, DataEntity, ServiceOperation), and
/// <see cref="Operation"/> is set for a service operation only.
/// </summary>
public sealed record SecurityEntryPointRef(string EntryPointType, string Name, string? Operation, string? Model);

/// <summary>
/// Every grant the index knows, as name sets, for the reachability check of
/// <see cref="D365FO.Core.Analysis.SecurityCoverageCheck"/>. Names are compared without case.
/// </summary>
public sealed class SecurityGrantGraph
{
    /// <summary>Privileges that grant each entry point, keyed by <see cref="Key"/>.</summary>
    public Dictionary<string, List<string>> EntryPointPrivileges { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Duties that hold each privilege, from duties and duty extensions.</summary>
    public Dictionary<string, List<string>> PrivilegeDuties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Privileges a role (or a role extension) holds directly.</summary>
    public HashSet<string> PrivilegesInRole { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Duties a role (or a role extension) holds.</summary>
    public HashSet<string> DutiesInRole { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rows in SecurityExtensionGrants. Zero on an index built before schema v25.</summary>
    public long ExtensionGrantRows { get; init; }

    /// <summary>Data entity grants in the index. Zero on an index built before schema v25.</summary>
    public long DataEntityGrantRows { get; init; }

    public static string Key(string entryPointType, string name, string? operation) =>
        string.IsNullOrEmpty(operation) ? $"{entryPointType}|{name}" : $"{entryPointType}|{name}|{operation}";
}

public sealed partial class MetadataRepository
{
    /// <summary>Load every privilege, duty and role grant in the index.</summary>
    public SecurityGrantGraph LoadSecurityGrantGraph()
    {
        using var conn = OpenReadOnly();
        var graph = new SecurityGrantGraph
        {
            ExtensionGrantRows = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM SecurityExtensionGrants"),
            DataEntityGrantRows = conn.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM SecurityPrivilegeEntryPoints WHERE ObjectType = 'DataEntity'"),
        };

        foreach (var ep in conn.Query<(string Privilege, string ObjectName, string? ObjectType, string? ObjectChild)>(
                     "SELECT Privilege, ObjectName, ObjectType, ObjectChild FROM SecurityPrivilegeEntryPoints"))
        {
            if (string.IsNullOrEmpty(ep.ObjectType)) continue;
            // A child only names an entry point for a service operation. Menu item grants carry
            // no child, and form-level children are not separate entry points.
            var child = string.Equals(ep.ObjectType, "ServiceOperation", StringComparison.OrdinalIgnoreCase)
                ? ep.ObjectChild : null;
            Add(graph.EntryPointPrivileges, SecurityGrantGraph.Key(ep.ObjectType!, ep.ObjectName, child), ep.Privilege);
        }

        foreach (var dp in conn.Query<(string Duty, string Privilege)>(
                     @"SELECT Duty, Privilege FROM SecurityDutyPrivileges
                       UNION SELECT Target, GrantName FROM SecurityExtensionGrants
                             WHERE TargetKind = 'Duty' AND GrantKind = 'Privilege'"))
            Add(graph.PrivilegeDuties, dp.Privilege, dp.Duty);

        foreach (var p in conn.Query<string>(
                     @"SELECT Privilege FROM SecurityRolePrivileges
                       UNION SELECT GrantName FROM SecurityExtensionGrants
                             WHERE TargetKind = 'Role' AND GrantKind = 'Privilege'"))
            graph.PrivilegesInRole.Add(p);

        foreach (var d in conn.Query<string>(
                     @"SELECT Duty FROM SecurityRoleDuties
                       UNION SELECT GrantName FROM SecurityExtensionGrants
                             WHERE TargetKind = 'Role' AND GrantKind = 'Duty'"))
            graph.DutiesInRole.Add(d);

        return graph;

        static void Add(Dictionary<string, List<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
            if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
        }
    }

    /// <summary>
    /// The menu items, data entities and service operations of <paramref name="model"/> (its
    /// indexed spelling), in that order.
    /// </summary>
    public IReadOnlyList<SecurityEntryPointRef> ListSecurityEntryPoints(string model)
    {
        using var conn = OpenReadOnly();
        var list = new List<SecurityEntryPointRef>();
        list.AddRange(conn.Query<(string Name, string Kind)>(
                @"SELECT mi.Name, mi.Kind FROM MenuItems mi JOIN Models m ON m.ModelId = mi.ModelId
                  WHERE m.Name = @model ORDER BY mi.Kind, mi.Name", new { model })
            .Select(r => new SecurityEntryPointRef("MenuItem" + r.Kind, r.Name, null, model)));
        list.AddRange(conn.Query<string>(
                @"SELECT e.Name FROM DataEntities e JOIN Models m ON m.ModelId = e.ModelId
                  WHERE m.Name = @model ORDER BY e.Name", new { model })
            .Select(n => new SecurityEntryPointRef("DataEntity", n, null, model)));
        list.AddRange(conn.Query<(string Name, string Operation)>(
                @"SELECT s.Name, o.OperationName FROM Services s
                  JOIN ServiceOperations o ON o.ServiceId = s.ServiceId
                  JOIN Models m ON m.ModelId = s.ModelId
                  WHERE m.Name = @model ORDER BY s.Name, o.OperationName", new { model })
            .Select(r => new SecurityEntryPointRef("ServiceOperation", r.Name, r.Operation, model)));
        return list;
    }

    /// <summary>The indexed operations of a service, empty when the service is not indexed.</summary>
    public IReadOnlyList<string> GetServiceOperationNames(string service)
    {
        using var conn = OpenReadOnly();
        return conn.Query<string>(
            @"SELECT o.OperationName FROM Services s JOIN ServiceOperations o ON o.ServiceId = s.ServiceId
              WHERE s.Name = @service COLLATE NOCASE ORDER BY o.OperationName", new { service }).ToList();
    }
}
