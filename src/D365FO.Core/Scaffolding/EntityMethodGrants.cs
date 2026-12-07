using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The OData actions of a data entity, and the method grants a privilege gives on them.
/// </summary>
/// <remarks>
/// <para>
/// An entity method marked <c>[SysODataActionAttribute]</c> is an OData action. A caller can only
/// invoke it when a privilege grants <c>Invoke</c> on it, in an
/// <c>AxSecurityDataEntityMethodPermission</c> under the privilege's
/// <c>AxSecurityDataEntityPermission</c> for the entity. A grant on the entity alone (Read, or
/// even the full CRUD set) does not cover its actions: the call fails at run time with a
/// permission error, and nothing at build time says so.
/// </para>
/// <para>
/// The grant names the X++ METHOD, not the OData action name in the attribute. Of 400 shipped
/// method grants sampled, 147 are on a method whose action name is different, and every one of
/// those names the method (for example <c>DocumentRoutingClientAppEntity</c>).
/// </para>
/// </remarks>
public static partial class EntityMethodGrants
{
    /// <summary>One OData action: the X++ method and, when the attribute gives one, the action name.</summary>
    public sealed record ODataAction(string Method, string? ActionName);

    /// <summary>The OData action methods of an <c>AxDataEntityView</c>, in source order.</summary>
    /// <remarks>
    /// Only the attribute block before the method body counts, with comments taken out, so an
    /// attribute that is commented out, or the attribute name used inside a body, is not an action.
    /// Actions that a class extension (<c>[ExtensionOf(dataentityviewstr(…))]</c>) adds are not seen.
    /// </remarks>
    public static IReadOnlyList<ODataAction> Find(XElement entityRoot)
    {
        var result = new List<ODataAction>();
        var methods = entityRoot.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
            ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
        if (methods is null) return result;

        foreach (var method in methods.Elements().Where(e => e.Name.LocalName == "Method"))
        {
            var name = Child(method, "Name");
            var source = Child(method, "Source");
            if (name is null || source is null) continue;

            var head = Comments().Replace(source, " ");
            var brace = head.IndexOf('{');
            if (brace >= 0) head = head[..brace];

            var match = ActionAttribute().Match(head);
            if (!match.Success) continue;
            var actionName = match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value : null;
            result.Add(new ODataAction(name, string.IsNullOrEmpty(actionName) ? null : actionName));
        }
        return result;
    }

    /// <summary>
    /// The OData actions of the entity in <paramref name="path"/>, or null when the file is not
    /// there or is not an entity.
    /// </summary>
    public static IReadOnlyList<ODataAction>? FromFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var root = XElement.Load(path);
            return root.Name.LocalName == "AxDataEntityView" ? Find(root) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>The <c>AxSecurityDataEntityPermission</c> for <paramref name="entity"/> in a privilege, or null.</summary>
    public static XElement? EntityPermission(XElement privilegeRoot, string entity)
        => privilegeRoot.Elements().FirstOrDefault(e => e.Name.LocalName == "DataEntityPermissions")
            ?.Elements().FirstOrDefault(p => string.Equals(Child(p, "Name"), entity, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The methods of <paramref name="entity"/> that the privilege grants <c>Invoke</c> on, or
    /// null when the privilege does not grant the entity at all.
    /// </summary>
    public static IReadOnlySet<string>? InvokeGranted(XElement privilegeRoot, string entity)
    {
        var permission = EntityPermission(privilegeRoot, entity);
        if (permission is null) return null;
        var methods = permission.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
        var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in methods?.Elements() ?? [])
        {
            var name = Child(m, "Name");
            var invoke = m.Elements().FirstOrDefault(e => e.Name.LocalName == "Grant")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Invoke")?.Value.Trim();
            if (name is not null && string.Equals(invoke, "Allow", StringComparison.OrdinalIgnoreCase))
                granted.Add(name);
        }
        return granted;
    }

    /// <summary>An <c>AxSecurityDataEntityMethodPermission</c> granting Invoke on <paramref name="method"/>.</summary>
    /// <remarks>
    /// Contract order is Grant, Name, Tags — Grant FIRST, as on the entity permission. Only
    /// <c>Invoke</c> is written: it is the one permission the runtime checks for an action. Most
    /// shipped method grants carry all six permissions, which is what the designer writes; a few
    /// (for example under <c>Read, Update</c> entity grants) carry Invoke alone, and both work.
    /// </remarks>
    public static XElement MethodPermission(string method, XNamespace? ns = null)
    {
        ns ??= XNamespace.None;
        return new XElement(ns + "AxSecurityDataEntityMethodPermission",
            new XElement(ns + "Grant", new XElement(ns + "Invoke", "Allow")),
            new XElement(ns + "Name", method));
    }

    /// <summary>
    /// The method names to grant, when the caller asked for <paramref name="requested"/>. The
    /// value <c>*</c> (or <c>all</c>) stands for every action in <paramref name="actions"/>.
    /// </summary>
    public static IReadOnlyList<string> Expand(IEnumerable<string>? requested, IReadOnlyList<ODataAction>? actions)
    {
        var result = new List<string>();
        foreach (var raw in requested ?? [])
        {
            foreach (var item in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item is "*" || string.Equals(item, "all", StringComparison.OrdinalIgnoreCase))
                    result.AddRange((actions ?? []).Select(a => a.Method));
                else
                    result.Add(item);
            }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The method grants to write and the warnings about them. An action the entity has and the
    /// privilege does not grant is named, because the entity grant alone does not let a caller
    /// invoke it and nothing at build time says so.
    /// </summary>
    public static (IReadOnlyList<string> Methods, List<string> Warnings) Plan(
        string entity, IReadOnlyList<string> requested, IReadOnlyList<ODataAction>? actions)
    {
        var warnings = new List<string>();
        var methods = EntityMethodGrants.Expand(requested, actions);
        if (actions is null)
        {
            if (EntityMethodGrants.AsksForAll(requested))
                warnings.Add($"ENTITY_ACTIONS_UNKNOWN: '*' grants nothing here: the entity '{entity}' is not in the index or its file " +
                             "cannot be read, so its OData actions are unknown. Name each method with --data-entity-method (MCP `dataEntityMethods`), or " +
                             "refresh the index (`d365fo index refresh --model <model>`) and run again.");
            return (methods, warnings);
        }

        var byMethod = actions.ToDictionary(a => a.Method, StringComparer.OrdinalIgnoreCase);
        var notActions = methods.Where(m => !byMethod.ContainsKey(m)).ToList();
        if (notActions.Count > 0)
            warnings.Add($"ENTITY_METHOD_NOT_ACTION: {string.Join(", ", notActions)} is not a [SysODataActionAttribute] method in " +
                         $"the file of '{entity}'. The grant is written, but check the name: a grant names the X++ method, not the " +
                         "OData action name, and an action that a class extension adds is not seen here.");

        var missing = actions.Where(a => !methods.Contains(a.Method, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0)
            warnings.Add($"ENTITY_ACTION_NOT_GRANTED: '{entity}' has OData action(s) this privilege does not grant: " +
                         $"{string.Join(", ", missing.Select(a => a.Method))}. The entity grant does not cover an action; a caller " +
                         "gets a permission error. Grant them with --data-entity-method <NAME> (MCP `dataEntityMethods`; '*' for all), or later with " +
                         $"`d365fo modify add-entity-method-grant <PRIVILEGE> {entity} <METHOD>`, unless this privilege must not invoke them.");
        return (methods, warnings);
    }

    /// <summary>True when <paramref name="requested"/> holds the "every action" token.</summary>
    public static bool AsksForAll(IEnumerable<string>? requested)
        => (requested ?? []).SelectMany(r => r.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Any(i => i is "*" || string.Equals(i, "all", StringComparison.OrdinalIgnoreCase));

    private static string? Child(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim() is { Length: > 0 } v ? v : null;

    [GeneratedRegex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex(@"\bSysODataAction(?:Attribute)?\s*\(\s*(?:""([^""]*)""|'([^']*)')?", RegexOptions.IgnoreCase)]
    private static partial Regex ActionAttribute();
}
