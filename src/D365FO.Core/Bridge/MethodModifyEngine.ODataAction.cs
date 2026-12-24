using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;

namespace D365FO.Core.Bridge;

/// <summary><c>d365fo modify add-odata-action</c>: a new data entity method with its OData attributes.</summary>
/// <remarks>
/// The rules come from the 505 actions on shipped data entities: every one is <c>public</c>; all 198
/// instance actions pass <c>true</c> to the attribute and 275 of the 305 static ones <c>false</c>;
/// each of the 137 <c>List</c>, <c>Set</c> and <c>Array</c> parameters and return values has a
/// <c>SysODataCollectionAttribute</c>; and no class, so no extension class, has an action.
/// </remarks>
public static partial class MethodModifyEngine
{
    /// <param name="Entity">The data entity's AOT name.</param>
    /// <param name="ActionName">The action's name in OData. The X++ method keeps the name in the source.</param>
    /// <param name="Source">The whole method without the OData attributes.</param>
    /// <param name="Collections"><c>return=String</c>, <c>_lines=Record:FmVehicle</c>: the element type of
    /// each collection parameter and of a collection return value.</param>
    /// <param name="Model">Owning model; resolved through the index when null.</param>
    /// <param name="GroundingToken">Token from <c>prepare change</c>, checked when enforcement is on.</param>
    public sealed record ODataActionRequest(
        string Entity,
        string ActionName,
        string Source,
        IReadOnlyList<string>? Collections = null,
        string? Model = null,
        string? GroundingToken = null);

    /// <summary>What the attribute says of a method being added; <see cref="AddCore"/> checks it against the entity.</summary>
    public sealed record ODataActionInfo(string Name, bool Bound);

    private const string ODataExtensionHint =
        "The platform does not support OData actions added through an extension. " +
        "Put the action on a data entity in your own model (`d365fo generate entity`).";

    private static readonly IReadOnlySet<string> ODataCollectionTypes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "List", "Set", "Array" };

    /// <summary>Members of the kernel enum <c>Types</c> that a collection element can have.</summary>
    private static readonly string[] ODataElementTypes =
        ["String", "Integer", "Int64", "Real", "Date", "UtcDateTime", "Guid", "Enum", "Record", "Class"];

    public static ToolResult<object> AddODataAction(ODataActionRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
        => PlanODataAction(request, repo) is var (add, failure) && failure is not null
            ? failure
            : Add(add!, repo, bridgeOptions);

    /// <summary>
    /// The add-method request for the action: the source with its attributes written, or why it
    /// cannot be an action. Needs no bridge.
    /// </summary>
    internal static (AddRequest? Request, ToolResult<object>? Failure) PlanODataAction(ODataActionRequest request, MetadataRepository? repo)
    {
        static (AddRequest?, ToolResult<object>?) Refuse(string message, string? hint = null)
            => (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, message, hint));

        var entity = request.Entity?.Trim() ?? "";
        if (entity.Contains('.') || IsClassNotEntity(entity, repo))
            return Refuse($"'{entity}' is not a data entity but an extension or a class.", ODataExtensionHint);
        if (!Regex.IsMatch(request.ActionName ?? "", @"^[A-Za-z_]\w*$"))
            return Refuse($"'{request.ActionName}' is not a valid OData action name.", "Use letters, digits and underscores, starting with a letter.");

        // The add checks answer for a source that is empty, unbalanced or not one method.
        var names = string.IsNullOrWhiteSpace(request.Source) ? null : MethodSourceSplicer.DeclaredMethodNames(request.Source);
        var method = names is { Count: > 0 } ? names[0] : request.ActionName!;
        var add = new AddRequest("dataentityview", entity, method, request.Source ?? "", request.Model, request.GroundingToken);
        if (CheckAddInput(add) is { } inputFailure) return (null, inputFailure);

        if (XppDeclaration.Parse(request.Source!, method) is not { } declaration)
            return Refuse($"The declaration of '{method}' cannot be read.", "Pass one method with a plain signature: public [static] <type> <name>(<parameters>).");

        var head = AotMethodSourceRules.BlankComments(request.Source!);
        head = head[..head.IndexOf('{')];
        if (Regex.IsMatch(head, @"\bSysOData(Action|Collection)", RegexOptions.IgnoreCase))
        {
            return Refuse("The source already has an OData attribute; this command writes them.",
                $"Take the attribute out, or add the method as it is with `d365fo modify add-method entity {entity} {method} --source-file ...`.");
        }
        if (!declaration.Has("public"))
            return Refuse($"'{method}' is not public, so OData cannot call it.", "Declare it `public`.");

        var (collections, collectionFailure) = CollectionAttributes(request.Collections ?? [], declaration);
        if (collectionFailure is not null) return (null, collectionFailure);

        var bound = !declaration.IsStatic;
        string[] attributes = [$"SysODataActionAttribute(\"{request.ActionName}\", {(bound ? "true" : "false")})", .. collections];
        return (add with
        {
            Source = WithAttributes(request.Source!, head, attributes),
            ODataAction = new ODataActionInfo(request.ActionName!, bound),
        }, null);
    }

    private static bool IsClassNotEntity(string name, MetadataRepository? repo)
    {
        try
        {
            return repo?.SymbolKinds(name) is { Count: > 0 } kinds
                && kinds.Contains("class", StringComparer.OrdinalIgnoreCase)
                && !kinds.Contains("data-entity", StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static (List<string> Attributes, ToolResult<object>? Failure) CollectionAttributes(
        IReadOnlyList<string> specs, XppDeclaration declaration)
    {
        const string hint = "Use --collection <PARAMETER|return>=<TYPE>[:<NAME>], for example return=String or _lines=Record:FmVehicleEntity. " +
                            "Record takes the AOT name of the entity, not its public name, and Enum the name of the enum.";
        (List<string>, ToolResult<object>?) Refuse(string message) => ([], ToolResult<object>.Fail(D365FoErrorCodes.BadInput, message, hint));

        var open = declaration.Parameters.Append(new XppParameter(declaration.ReturnType, "return"))
            .Where(p => ODataCollectionTypes.Contains(p.Type)).ToList();
        var attributes = new List<string>();
        foreach (var spec in specs)
        {
            var m = Regex.Match(spec, @"^\s*(\w+)\s*=\s*(\w+)\s*(?::\s*(\w+)\s*)?$");
            if (!m.Success) return Refuse($"'{spec}' is not a collection type.");

            var target = open.Find(p => p.Name.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return Refuse($"'{m.Groups[1].Value}' is not a List, Set or Array of '{declaration.Name}', or it is given twice.");
            var type = ODataElementTypes.FirstOrDefault(t => t.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase));
            if (type is null)
                return Refuse($"'{m.Groups[2].Value}' is not an element type. Known: {string.Join(", ", ODataElementTypes)}.");
            if (type is "Record" or "Enum" && !m.Groups[3].Success)
                return Refuse($"'{spec}' needs the name of the {(type == "Enum" ? "enum" : "entity")}.");

            open.Remove(target);
            attributes.Add($"SysODataCollectionAttribute(\"{target.Name}\", Types::{type}{(m.Groups[3].Success ? $", \"{m.Groups[3].Value}\"" : "")})");
        }
        return open.Count == 0
            ? (attributes, null)
            : Refuse($"OData needs the element type of each collection: {string.Join(", ", open.Select(p => $"{p.Name} ({p.Type})"))}.");
    }

    /// <summary>
    /// Writes the attributes below the doc comment, inside the attribute block the method already
    /// has or on lines of their own.
    /// </summary>
    private static string WithAttributes(string source, string head, IReadOnlyList<string> attributes)
    {
        var newline = source.Contains("\r\n") ? "\r\n" : "\n";
        var at = head.Length - head.TrimStart().Length;
        var lineStart = source.LastIndexOf('\n', Math.Max(at - 1, 0)) + 1;
        if (at == 0) lineStart = 0;
        var indent = string.IsNullOrWhiteSpace(source[lineStart..at]) ? source[lineStart..at] : "";
        var list = string.Join($",{newline}{indent} ", attributes);
        return head[at] == '['
            ? $"{source[..(at + 1)]}{list},{newline}{indent} {source[(at + 1)..].TrimStart()}"
            : $"{source[..at]}[{list}]{newline}{indent}{source[at..]}";
    }

    /// <summary>Why the live entity cannot take the action, or null; adds what the caller still has to do.</summary>
    private static ToolResult<object>? CheckODataAction(XElement entityRoot, AddRequest request, List<string> warnings)
    {
        if (request.ODataAction is not { } action) return null;

        var taken = EntityMethodGrants.Find(entityRoot)
            .FirstOrDefault(a => string.Equals(a.ActionName, action.Name, StringComparison.OrdinalIgnoreCase));
        if (taken is not null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Entity '{request.ObjectName}' already has the OData action '{taken.ActionName}', on method '{taken.Method}'.",
                "Choose another action name.");
        }

        if (!string.Equals(Local(entityRoot, "IsPublic"), "Yes", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"ENTITY_NOT_PUBLIC: '{request.ObjectName}' has no IsPublic=Yes, so OData does not expose it or its actions. " +
                         $"Set it with `d365fo modify property entity {request.ObjectName} IsPublic --value Yes`.");
        }
        warnings.Add($"ENTITY_ACTION_NOT_GRANTED: no caller can invoke '{action.Name}' until a privilege grants it: " +
                     $"`d365fo modify add-entity-method-grant <PRIVILEGE> {request.ObjectName} {request.MethodName}`.");
        return null;
    }
}
