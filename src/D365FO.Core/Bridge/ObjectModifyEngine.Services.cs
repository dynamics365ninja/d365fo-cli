// <copyright file="ObjectModifyEngine.Services.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Metadata;
using D365FO.Core.Scaffolding;

namespace D365FO.Core.Bridge;

/// <summary>
/// The operations of a custom service and the services of a service group
/// (<c>modify add-service-operation</c>, <c>remove-service-operation</c>,
/// <c>add-group-service</c>, <c>remove-group-service</c>).
/// </summary>
/// <remarks>
/// Shapes as the standard application ships them: an <c>AxServiceOperation</c> under
/// <c>ServiceOperations</c> names the operation and the method of the service class behind it
/// (<c>Name</c>, <c>Method</c>); an <c>AxServiceGroupService</c> under <c>Services</c> names the
/// member and the service (<c>Name</c>, <c>Service</c>), the same value in both. Services and
/// service groups have no extension type, so a service of another model is edited in place,
/// with the warning every such kind gets.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private static readonly IReadOnlySet<Operation> ServiceOperations = new HashSet<Operation>
    {
        Operation.AddServiceOperation, Operation.RemoveServiceOperation,
    };

    private static readonly IReadOnlySet<Operation> GroupServiceOperations = new HashSet<Operation>
    {
        Operation.AddGroupService, Operation.RemoveGroupService,
    };

    /// <summary>The refusal for a service request on the wrong kind, or null.</summary>
    private static ToolResult<object>? ValidateServiceRequest(ModifyRequest request, string kind)
    {
        var command = CommandNameFor(request.Operation);
        if (ServiceOperations.Contains(request.Operation))
        {
            if (kind != "service")
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {command}` applies to services, not {kind}.",
                    kind == "servicegroup" ? "Put a service in a group with `modify add-group-service`." : null);
            }
            if (string.IsNullOrWhiteSpace(request.Member))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The operation name is required for `modify {command}`.");
        }
        else if (GroupServiceOperations.Contains(request.Operation))
        {
            if (kind != "servicegroup")
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {command}` applies to service groups, not {kind}.",
                    kind == "service" ? "Add an operation to a service with `modify add-service-operation`." : null);
            }
            if (string.IsNullOrWhiteSpace(request.Member))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The service name is required for `modify {command}`.");
        }
        return null;
    }

    private static (object?, ToolResult<object>?) AddServiceOperation(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var operation = request.Member.Trim();
        var method = string.IsNullOrWhiteSpace(request.ServiceMethod) ? operation : request.ServiceMethod!.Trim();

        var operations = EnsureCollection(root, "ServiceOperations");
        if (HasNamed(operations, "Name", operation))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Service '{request.ObjectName}' already has operation '{operation}'.",
                "Nothing was changed."));
        }

        string? subscriberAccess = null;
        if (!string.IsNullOrWhiteSpace(request.SubscriberAccess))
        {
            subscriberAccess = ServiceOperationSecurity.ParseSubscriberAccess(request.SubscriberAccess!);
            if (subscriberAccess is null) return (null, ServiceOperationSecurity.SubscriberAccessError(request.SubscriberAccess!));
        }

        var serviceClass = LocalValue(root, "Class");
        CheckServiceMethod(serviceClass, method, repo, warnings);

        operations.Add(new XElement(ns + "AxServiceOperation",
            new XElement(ns + "Name", operation),
            new XElement(ns + "Method", method),
            ServiceOperationSecurity.SubscriberAccess(subscriberAccess, ns)));

        return (new { operation, method, serviceClass, subscriberAccess = subscriberAccess ?? "Unset" }, null);
    }

    /// <summary>
    /// <c>modify service-operation-property</c>. An operation always calls a method, so
    /// <c>Method</c> can be changed but not emptied, and a method the class lacks is reported.
    /// </summary>
    private static (object?, ToolResult<object>?) SetServiceOperationProperty(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        var isMethod = string.Equals(request.Property!.Trim(), "Method", StringComparison.OrdinalIgnoreCase);
        if (isMethod && string.IsNullOrWhiteSpace(request.Value))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "An operation must name the method it calls, so Method cannot be cleared.",
                "Give the method with --value, or take the operation out with `modify remove-service-operation`."));
        }

        var result = SetMemberProperty(doc, request, target);
        if (isMethod && result.Item2 is null)
            CheckServiceMethod(LocalValue(doc.Root!, "Class"), request.Value!.Trim(), repo, warnings);
        return result;
    }

    /// <summary>
    /// Set the <c>SubscriberAccessLevel</c> of an operation as one level, the way Visual Studio
    /// offers it, replacing whatever permissions it had. Unset removes the element.
    /// </summary>
    private static (object?, ToolResult<object>?) SetSubscriberAccess(XElement operation, XElement? existing, ModifyRequest request)
    {
        var level = request.Clear ? "Unset" : ServiceOperationSecurity.ParseSubscriberAccess(request.Value!);
        if (level is null) return (null, ServiceOperationSecurity.SubscriberAccessError(request.Value!));

        var oldValue = ServiceOperationSecurity.DescribeSubscriberAccess(existing);
        existing?.Remove();
        if (ServiceOperationSecurity.SubscriberAccess(level, operation.Name.Namespace) is { } element) operation.Add(element);
        return (new { member = LocalValue(operation, "Name"), of = "operation", property = "SubscriberAccessLevel", oldValue, newValue = level }, null);
    }

    /// <summary>The refusal for <c>modify property service</c> on a property its operations have, or null.</summary>
    private static ToolResult<object>? ServiceOperationPropertyHint(XElement root, ModifyRequest request, string segment)
    {
        if (root.Name.LocalName != "AxService") return null;
        var property = MetadataContracts.Find("AxServiceOperation")?.Members
            .FirstOrDefault(m => string.Equals(m, segment, StringComparison.OrdinalIgnoreCase));
        return property is null ? null : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"AxService has no property '{property}': each operation of the service has its own.",
            $"Set it per operation: `d365fo modify service-operation-property {request.ObjectName} <OPERATION> {property} --value <VALUE>`.");
    }

    /// <summary>
    /// Grant one operation of a service. The entry point is named after the operation, as most
    /// shipped privileges name it, or after the service and the operation when that name is taken.
    /// </summary>
    private static (object?, ToolResult<object>?) AddServiceEntryPoint(
        XElement entryPoints, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var service = request.Member.Trim();
        var operation = request.EntryMethod!.Trim();
        bool Is(XElement e, string key, string value) => string.Equals(LocalValue(e, key), value, StringComparison.OrdinalIgnoreCase);

        if (entryPoints.Elements().Any(e => ServiceOperationSecurity.IsServiceOperation(LocalValue(e, "ObjectType"))
                                            && Is(e, "ObjectName", service) && Is(e, "ObjectChildName", operation)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Privilege '{request.ObjectName}' already grants '{service}.{operation}'.",
                "Remove it and add it back to change the access level."));
        }

        var name = HasNamed(entryPoints, "Name", operation) ? service + operation : operation;
        if (HasNamed(entryPoints, "Name", name))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Privilege '{request.ObjectName}' already has entry points named '{operation}' and '{name}'.",
                "Nothing was changed."));
        }

        entryPoints.Add(ServiceOperationSecurity.EntryPoint(name, service, operation, request.Access, entryPoints.Name.Namespace));
        warnings.AddRange(ServiceOperationSecurity.Warnings(service, operation, request.Access, repo));
        return (new
        {
            entryPoint = name,
            service,
            entryMethod = operation,
            objectType = ServiceOperationSecurity.EntryPointType,
            access = ServiceOperationSecurity.EffectiveAccess(request.Access),
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveServiceOperation(XDocument doc, ModifyRequest request)
    {
        var operations = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "ServiceOperations");
        var operation = operations?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member.Trim(), StringComparison.OrdinalIgnoreCase));
        if (operation is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Service '{request.ObjectName}' has no operation '{request.Member}'.",
                $"See its operations with `d365fo get service {request.ObjectName}`."));
        }

        var name = LocalValue(operation, "Name");
        var method = LocalValue(operation, "Method");
        operation.Remove();
        if (operations is not null && !operations.HasElements) operations.Remove();
        return (new { removedOperation = name, method }, null);
    }

    private static (object?, ToolResult<object>?) AddGroupService(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var service = request.Member.Trim();

        var services = EnsureCollection(root, "Services");
        if (services.Elements().Any(e => NamesService(e, service)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Service group '{request.ObjectName}' already has service '{service}'.",
                "Nothing was changed."));
        }

        if (repo is not null && SafeGetService(repo, service) is null)
        {
            warnings.Add($"SERVICE_NOT_INDEXED: service '{service}' is not in the index. It was added as given. " +
                         "Check the name, or refresh the index if the service is new.");
        }

        services.Add(new XElement(ns + "AxServiceGroupService",
            new XElement(ns + "Name", service),
            new XElement(ns + "Service", service)));

        return (new { added = service, group = request.ObjectName }, null);
    }

    private static (object?, ToolResult<object>?) RemoveGroupService(XDocument doc, ModifyRequest request)
    {
        var services = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "Services");
        var member = services?.Elements().FirstOrDefault(e => NamesService(e, request.Member.Trim()));
        if (member is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Service group '{request.ObjectName}' has no service '{request.Member}'.",
                $"See its services with `d365fo get service-group {request.ObjectName}`."));
        }

        var removed = LocalValue(member, "Service") ?? LocalValue(member, "Name");
        member.Remove();
        if (services is not null && !services.HasElements) services.Remove();
        return (new { removed, group = request.ObjectName }, null);
    }

    /// <summary>A group member is found by its own name or by the service it names.</summary>
    private static bool NamesService(XElement member, string service) =>
        string.Equals(LocalValue(member, "Name"), service, StringComparison.OrdinalIgnoreCase)
        || string.Equals(LocalValue(member, "Service"), service, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Warn when the service class is indexed and has no such method: the service then does
    /// not build. A class the index does not have is not checked.
    /// </summary>
    private static void CheckServiceMethod(string? serviceClass, string method, MetadataRepository? repo, List<string> warnings)
    {
        if (repo is null || string.IsNullOrWhiteSpace(serviceClass)) return;
        ClassDetails? details;
        try { details = repo.GetClassDetails(serviceClass); }
        catch { return; }
        if (details is null) return;

        var all = details.Methods.Concat(details.InheritedMethods);
        if (!all.Any(m => string.Equals(m.Name, method, StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add($"SERVICE_METHOD_NOT_FOUND: class {serviceClass} has no method '{method}' in the index. " +
                         "Add the method before building, or pass --method with the method the operation calls.");
        }
    }

    private static ServiceDetails? SafeGetService(MetadataRepository repo, string name)
    {
        try { return repo.GetService(name); }
        catch { return null; }
    }
}
