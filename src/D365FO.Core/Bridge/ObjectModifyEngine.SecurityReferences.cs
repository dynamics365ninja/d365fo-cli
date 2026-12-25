// <copyright file="ObjectModifyEngine.SecurityReferences.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Bridge;

/// <summary>
/// The references that build the security hierarchy: privileges in a duty or a role, and
/// duties in a role (<c>modify add-privilege</c>, <c>remove-privilege</c>, <c>add-duty</c>,
/// <c>remove-duty</c>).
/// </summary>
/// <remarks>
/// A reference carries only the name of what it grants: <c>AxSecurityPrivilegeReference</c>
/// under <c>Privileges</c>, <c>AxSecurityDutyReference</c> under <c>Duties</c>, as
/// <c>SystemAdministrator</c> and <c>CustInvoiceInvoiceMaintain</c> ship. The duty and role
/// extensions have the same collections, so a duty or role of another model gets the
/// reference in its extension. An extension only adds: it cannot take away a grant of the
/// object it extends.
/// </remarks>
public static partial class ObjectModifyEngine
{
    /// <summary>Where one kind of security reference sits, and what the error text calls it.</summary>
    private sealed record SecurityReferenceShape(string Collection, string Item, string Noun, string IndexKind);

    private static readonly SecurityReferenceShape PrivilegeReference =
        new("Privileges", "AxSecurityPrivilegeReference", "privilege", "privilege");

    private static readonly SecurityReferenceShape DutyReference =
        new("Duties", "AxSecurityDutyReference", "duty", "duty");

    /// <summary>Operations that add or remove a security reference, and the reference each handles.</summary>
    private static readonly IReadOnlyDictionary<Operation, (SecurityReferenceShape Shape, bool Add)> SecurityReferenceOperations =
        new Dictionary<Operation, (SecurityReferenceShape, bool)>
        {
            [Operation.AddPrivilegeReference] = (PrivilegeReference, true),
            [Operation.RemovePrivilegeReference] = (PrivilegeReference, false),
            [Operation.AddDutyReference] = (DutyReference, true),
            [Operation.RemoveDutyReference] = (DutyReference, false),
        };

    /// <summary>The refusal for a security reference request on the wrong kind, or null.</summary>
    private static ToolResult<object>? ValidateSecurityReference(ModifyRequest request, string kind)
    {
        if (!SecurityReferenceOperations.TryGetValue(request.Operation, out var op)) return null;

        var command = CommandNameFor(request.Operation);
        if (op.Shape == DutyReference && kind != "securityrole")
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"`modify {command}` applies to security roles, not {kind}.",
                "A duty sits in a role. Put a privilege in a duty with `modify add-privilege`.");
        }
        if (op.Shape == PrivilegeReference && kind is not ("securityduty" or "securityrole"))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"`modify {command}` applies to security duties and roles, not {kind}.",
                "Grant an entry point on a privilege with `modify add-entry-point`.");
        }
        if (string.IsNullOrWhiteSpace(request.Member))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The {op.Shape.Noun} name is required for `modify {command}`.");
        }
        return null;
    }

    private static (object?, ToolResult<object>?) ModifySecurityReference(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        var (shape, add) = SecurityReferenceOperations[request.Operation];
        var root = doc.Root!;
        var owner = request.Kind == "securityrole" ? "Role" : "Duty";
        var granted = GrantedByBase(request, shape, repo);

        if (!add)
        {
            var collection = root.Elements().FirstOrDefault(e => e.Name.LocalName == shape.Collection);
            var reference = collection?.Elements().FirstOrDefault(e =>
                string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
            if (reference is null)
            {
                var hint = target.IsExtension && granted
                    ? $"{request.ObjectName} grants it itself, and an extension only adds to the object it extends. " +
                      "The grant can be removed only in the model that owns it."
                    : $"See what it grants with `d365fo get {owner.ToLowerInvariant()} {request.ObjectName}`.";
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"{owner} '{target.Name}' has no {shape.Noun} '{request.Member}'.", hint));
            }

            var removedName = LocalValue(reference, "Name");
            reference.Remove();
            // An empty collection is dropped, as the designer saves an object with nothing in it.
            if (collection is not null && !collection.HasElements) collection.Remove();
            return (new { removed = removedName, of = shape.Noun, from = target.Name }, null);
        }

        var name = request.Member.Trim();
        if (repo is not null && KnownSecurityName(shape, name, repo) is null)
        {
            warnings.Add($"{shape.Noun.ToUpperInvariant()}_NOT_INDEXED: {shape.Noun} '{name}' is not in the index. " +
                         "The reference was written as given. Check the name, or refresh the index if it is new.");
        }

        var references = EnsureCollection(root, shape.Collection);
        if (HasNamed(references, "Name", name) || (target.IsExtension && granted))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{owner} '{request.ObjectName}' already grants {shape.Noun} '{name}'" +
                (target.IsExtension && granted ? " itself." : "."),
                "Nothing was changed."));
        }

        references.Add(new XElement(root.Name.Namespace + shape.Item,
            new XElement(root.Name.Namespace + "Name", name)));

        return (new { added = name, of = shape.Noun, to = target.Name }, null);
    }

    /// <summary>Whether the base duty or role already grants the reference, as the index has it.</summary>
    private static bool GrantedByBase(ModifyRequest request, SecurityReferenceShape shape, MetadataRepository? repo)
    {
        if (repo is null) return false;
        try
        {
            IReadOnlyList<string>? names = request.Kind switch
            {
                "securityduty" => repo.GetSecurityDuty(request.ObjectName)?.Privileges,
                "securityrole" when shape == DutyReference => repo.GetSecurityRole(request.ObjectName)?.Duties,
                "securityrole" => repo.GetSecurityRole(request.ObjectName)?.Privileges,
                _ => null,
            };
            return names?.Contains(request.Member.Trim(), StringComparer.OrdinalIgnoreCase) == true;
        }
        catch
        {
            return false; // an index without the security tables answers nothing, which is not a grant
        }
    }

    /// <summary>The indexed name of the privilege or duty, or null when the index does not have it.</summary>
    private static string? KnownSecurityName(SecurityReferenceShape shape, string name, MetadataRepository? repo)
    {
        if (repo is null) return null;
        try
        {
            return shape == DutyReference
                ? repo.GetSecurityDuty(name)?.Name
                : repo.GetSecurityPrivilege(name)?.Name;
        }
        catch
        {
            return null;
        }
    }
}
