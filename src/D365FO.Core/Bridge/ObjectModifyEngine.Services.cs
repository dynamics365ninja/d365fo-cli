// <copyright file="ObjectModifyEngine.Services.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;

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

        var serviceClass = LocalValue(root, "Class");
        CheckServiceMethod(serviceClass, method, repo, warnings);

        operations.Add(new XElement(ns + "AxServiceOperation",
            new XElement(ns + "Name", operation),
            new XElement(ns + "Method", method)));

        return (new { operation, method, serviceClass }, null);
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
