// <copyright file="ServiceOperationSecurity.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The two security settings of a custom service operation: the entry point a privilege grants it
/// with, and the <c>SubscriberAccessLevel</c> of the operation itself.
/// </summary>
/// <remarks>
/// <para>
/// A service operation entry point names the service in <c>ObjectName</c> and the operation in
/// <c>ObjectChildName</c>, which Visual Studio labels Method Name. The value is the operation's
/// <c>Name</c>, not the X++ method behind it: where a shipped service has two different names, its
/// privileges name the operation. Every shipped service operation entry point has one, and
/// without it the privilege does not say what it grants.
/// </para>
/// <para>
/// Both settings are an <c>AccessGrant</c>, and Visual Studio shows its six permissions as one
/// level: Invoke is all six Allow, No Access all six Deny, Unset none of them. On an operation it
/// offers only those three.
/// </para>
/// </remarks>
public static class ServiceOperationSecurity
{
    /// <summary>The <c>ObjectType</c> of a service operation entry point.</summary>
    public const string EntryPointType = "ServiceOperation";

    /// <summary>The values <c>SubscriberAccessLevel</c> of an operation takes.</summary>
    public static IReadOnlyList<string> SubscriberAccessLevels { get; } = ["Unset", "NoAccess", "Invoke"];

    private static readonly string[] Permissions = ["Correct", "Create", "Delete", "Invoke", "Read", "Update"];

    private static readonly string[] CrudLevels = ["Read", "Update", "Create", "Correct", "Delete"];

    /// <summary>True for the service operation entry point type, in any case.</summary>
    public static bool IsServiceOperation(string? entryPointType) =>
        string.Equals(entryPointType?.Trim(), EntryPointType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check an entry point request before anything is written: a service operation needs the
    /// operation and a known access level, and no other type takes an operation.
    /// </summary>
    /// <returns>The refusal, or null.</returns>
    public static ToolResult<object>? Validate(
        string? entryPointType, string service, string? operation, string? access, MetadataRepository? repo)
    {
        if (!IsServiceOperation(entryPointType))
        {
            return string.IsNullOrWhiteSpace(operation)
                ? null
                : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"An entry method belongs to a {EntryPointType} entry point, not to {entryPointType}.",
                    $"Leave --entry-method out, or make the entry point type {EntryPointType}.");
        }

        if (string.IsNullOrWhiteSpace(operation))
        {
            var known = Operations(service, repo);
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--entry-method is required for a {EntryPointType} entry point: without it the privilege does not say which operation of '{service}' it grants.",
                known.Count > 0
                    ? $"Operations of {service}: {string.Join(", ", known.Select(o => o.OperationName))}."
                    : $"See the operations with `d365fo get service {service}`. MCP and batch steps take it as `entryMethod`.");
        }

        return ParseLevel(access) is null
            ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{access}' is not an access level of a {EntryPointType} entry point.",
                $"Use one of: Invoke, NoAccess, {string.Join(", ", CrudLevels)}.")
            : null;
    }

    /// <summary>The level written when the caller names <paramref name="access"/>: Invoke when none is named.</summary>
    public static string EffectiveAccess(string? access) => ParseLevel(access) ?? "Invoke";

    /// <summary>
    /// The entry point element, in contract order. The levels below Invoke are written without the
    /// Invoke permission, as Visual Studio writes them; <see cref="Warnings"/> says so.
    /// </summary>
    public static XElement EntryPoint(string name, string service, string operation, string? access, XNamespace? ns = null)
    {
        ns ??= XNamespace.None;
        var level = EffectiveAccess(access);
        var grant = Level("Grant", level, ns)
            ?? new XElement(ns + "Grant", XppScaffolder.SecurityGrant(level).Elements().Select(p => new XElement(ns + p.Name.LocalName, p.Value)));
        return new XElement(ns + "AxSecurityEntryPointReference",
            new XElement(ns + "Name", name),
            grant,
            new XElement(ns + "ObjectChildName", operation.Trim()),
            new XElement(ns + "ObjectName", service),
            new XElement(ns + "ObjectType", EntryPointType));
    }

    /// <summary>
    /// What a written service operation entry point should make the caller look at: a level that
    /// leaves Invoke out, and an operation the indexed service does not have.
    /// </summary>
    public static IReadOnlyList<string> Warnings(string service, string operation, string? access, MetadataRepository? repo)
    {
        var warnings = new List<string>();
        var level = EffectiveAccess(access);
        if (CrudLevels.Contains(level))
        {
            warnings.Add($"SERVICE_INVOKE_NOT_GRANTED: access {level} leaves the Invoke permission of '{service}.{operation}' unset. " +
                         "Use access Invoke, which grants all six permissions, as nearly every shipped service operation privilege does.");
        }

        var known = Operations(service, repo);
        if (known.Count > 0 && !known.Any(o => Same(o.OperationName, operation)))
        {
            var behind = known.FirstOrDefault(o => Same(o.MethodName, operation));
            warnings.Add(behind is not null
                ? $"SERVICE_OPERATION_NOT_FOUND: '{operation.Trim()}' is the X++ method behind operation '{behind.OperationName}' of service '{service}'. " +
                  $"A privilege names the operation: use '{behind.OperationName}'."
                : $"SERVICE_OPERATION_NOT_FOUND: service '{service}' has no operation '{operation.Trim()}' in the index " +
                  $"(its operations: {string.Join(", ", known.Select(o => o.OperationName))}).");
        }
        return warnings;
    }

    /// <summary>Read a <c>SubscriberAccessLevel</c> value: Unset, NoAccess (or "No Access") or Invoke.</summary>
    /// <returns>The canonical level, or null when it is not one of the three.</returns>
    public static string? ParseSubscriberAccess(string value) =>
        SubscriberAccessLevels.FirstOrDefault(l => Same(l, value.Replace(" ", "", StringComparison.Ordinal)));

    /// <summary>The refusal for a value <see cref="ParseSubscriberAccess"/> does not know.</summary>
    public static ToolResult<object> SubscriberAccessError(string value) =>
        ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"'{value}' is not a SubscriberAccessLevel of a service operation.",
            $"Use one of: {string.Join(", ", SubscriberAccessLevels)}.");

    /// <summary>The <c>SubscriberAccessLevel</c> element of a canonical level, or null for Unset.</summary>
    public static XElement? SubscriberAccess(string? level, XNamespace? ns = null) =>
        level is null ? null : Level("SubscriberAccessLevel", level, ns ?? XNamespace.None);

    /// <summary>An existing <c>SubscriberAccessLevel</c> as a level, or its permissions when they are none.</summary>
    public static string DescribeSubscriberAccess(XElement? element)
    {
        var set = element?.Elements().Where(e => !Same(e.Value, "Unset")).ToList() ?? [];
        if (set.Count == 0) return "Unset";
        if (set.Any(e => e.Name.LocalName == "Invoke" && Same(e.Value, "Allow"))) return "Invoke";
        if (Permissions.All(p => set.Any(e => e.Name.LocalName == p && Same(e.Value, "Deny")))) return "NoAccess";
        return string.Join(", ", set.Select(e => $"{e.Name.LocalName}={e.Value.Trim()}"));
    }

    /// <summary>All six permissions for Invoke and NoAccess, null for any other level.</summary>
    private static XElement? Level(string element, string level, XNamespace ns) => level switch
    {
        "Invoke" => new XElement(ns + element, Permissions.Select(p => new XElement(ns + p, "Allow"))),
        "NoAccess" => new XElement(ns + element, Permissions.Select(p => new XElement(ns + p, "Deny"))),
        _ => null,
    };

    private static string? ParseLevel(string? access)
    {
        if (string.IsNullOrWhiteSpace(access)) return "Invoke";
        var value = access.Replace(" ", "", StringComparison.Ordinal);
        return CrudLevels.Concat(["Invoke", "NoAccess"]).FirstOrDefault(l => Same(l, value));
    }

    private static IReadOnlyList<ServiceOperationInfo> Operations(string service, MetadataRepository? repo)
    {
        try { return repo?.GetService(service)?.Operations ?? []; }
        catch (Exception) { return []; } // no usable index: the operations are unknown, not absent
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
