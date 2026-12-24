using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The permissions a privilege grants on a data entity, from the access a caller gives:
/// <c>view</c>, <c>maintain</c>, one cumulative level, or a list of permissions.
/// </summary>
/// <remarks>
/// <para>
/// <c>generate privilege --data-entity-access</c> took only <c>view</c> (Read) and <c>maintain</c>
/// (Correct, Create, Delete, Read and Update). An entity whose OData action changes data needs
/// Read and Update, the smallest grant that lets the action run, and that grant had to be added
/// by hand.
/// </para>
/// <para>
/// One word is a level, cumulative as for entry points: <c>Update</c> is Read and Update.
/// A list (<c>Read,Update</c>) is the exact permissions, written in contract order. Invoke is not
/// an entity permission: it is granted per method (<c>--data-entity-method</c>).
/// </para>
/// </remarks>
public static class EntityAccess
{
    /// <summary>The entity permissions, in contract order.</summary>
    public static readonly IReadOnlyList<string> Permissions = ["Correct", "Create", "Delete", "Read", "Update"];

    /// <summary>What the access may be, for help and error text.</summary>
    public const string Accepted =
        "view (Read) | maintain (Correct, Create, Delete, Read, Update) | one level (Read, Update, Create, Correct, Delete; cumulative) " +
        "| a comma-separated list of permissions (Read,Update)";

    /// <summary>Read <paramref name="access"/>; on success <paramref name="permissions"/> is in contract order.</summary>
    public static bool TryParse(string? access, out IReadOnlyList<string> permissions, out string? error)
    {
        permissions = [];
        error = null;
        var parts = (access ?? string.Empty).Split([',', ';', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = $"The data entity access is empty. Use {Accepted}.";
            return false;
        }

        if (parts.Length == 1)
        {
            var level = parts[0].ToLowerInvariant();
            if (level is "view") { permissions = ["Read"]; return true; }
            if (level is "maintain" or "full") { permissions = Permissions; return true; }
            if (level is "invoke") { error = InvokeError; return false; }
            if (Permissions.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            {
                // A level, cumulative as for entry points (XppScaffolder.SecurityGrant).
                permissions = XppScaffolder.SecurityGrant(parts[0]).Elements().Select(e => e.Name.LocalName).ToList();
                return true;
            }
            error = $"'{parts[0]}' is not a data entity access. Use {Accepted}.";
            return false;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            if (string.Equals(part, "Invoke", StringComparison.OrdinalIgnoreCase)) { error = InvokeError; return false; }
            if (!Permissions.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                error = $"'{part}' is not a data entity permission. A list names permissions: {string.Join(", ", Permissions)}.";
                return false;
            }
            set.Add(part);
        }
        permissions = Permissions.Where(set.Contains).ToList();
        return true;
    }

    /// <summary>The <c>&lt;Grant&gt;</c> for <paramref name="permissions"/>, in <paramref name="ns"/>.</summary>
    public static XElement Grant(IEnumerable<string> permissions, XNamespace? ns = null)
    {
        ns ??= XNamespace.None;
        var set = new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase);
        return new XElement(ns + "Grant", Permissions.Where(set.Contains).Select(p => new XElement(ns + p, "Allow")));
    }

    /// <summary>The permissions a <c>&lt;Grant&gt;</c> allows, in contract order.</summary>
    public static IReadOnlyList<string> Allowed(XElement? grant) =>
        grant is null ? [] :
        grant.Elements()
            .Where(e => string.Equals(e.Value.Trim(), "Allow", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name.LocalName)
            .ToList();

    /// <summary>The permissions as one string: <c>Read,Update</c>.</summary>
    public static string Describe(IEnumerable<string> permissions) => string.Join(",", permissions);

    private const string InvokeError =
        "Invoke is not a data entity permission: it is granted on each entity method (OData action). " +
        "Use --data-entity-method <METHOD> or `d365fo modify add-entity-method-grant`.";
}
