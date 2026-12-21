// <copyright file="ObjectModifyEngine.PropertyModifications.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Metadata;
using D365FO.Core.ObjectTypes;

namespace D365FO.Core.Bridge;

/// <summary>
/// <c>modify property</c> on an object that is changed through its extension: the value goes
/// into the extension's <c>PropertyModifications</c>, the only place an extension can hold it.
/// </summary>
/// <remarks>
/// The property used to be written as an element on the extension's root, which holds the
/// extension's own members and not the base object's. The provider dropped it on read, so the
/// write was refused as a change that would not be stored, and a menu item of another model,
/// whose type had no extension at all, was edited in place.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private static (object?, ToolResult<object>?) SetPropertyModification(
        XElement root, ModifyRequest request, WriteTarget target)
    {
        var member = request.Member.Trim();
        if (string.Equals(member, "Name", StringComparison.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"An extension cannot rename {request.ObjectName}.",
                "Rename an object of a configured custom model with `d365fo modify rename`."));
        }

        // The member names a property of the BASE object, so it is checked against the base
        // type's contract, with the same spelling and enum rules as a property set in place.
        var baseRoot = ObjectTypeRegistry.Find(request.Kind)?.RootElement;
        var baseContracts = baseRoot is null ? null : MetadataContracts.Find(baseRoot) is { } c
            ? (IReadOnlyList<MetadataContract>)new[] { c }.Concat(c.IsAbstract ? MetadataContracts.DerivedFrom(c.Name) : []).ToList()
            : null;
        var value = request.Value!;
        if (baseContracts is not null)
        {
            var declaring = baseContracts.FirstOrDefault(k => k.Members.Any(m => string.Equals(m, member, StringComparison.OrdinalIgnoreCase)));
            if (declaring is null)
                return (null, UnknownProperty(baseContracts, [], member));
            member = declaring.Members.First(m => string.Equals(m, member, StringComparison.OrdinalIgnoreCase));
            if (MetadataContracts.MemberContract(declaring, member) is not null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{member} holds child elements, not a value, so a property modification cannot set it.",
                    "Change its items with the dedicated `d365fo modify` operations."));
            }
            if (MetadataContracts.EnumForMember(declaring, member) is { } enumName
                && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
            {
                var trimmed = value.Trim();
                if (enumName == "NoYes" && bool.TryParse(trimmed, out var flag)) trimmed = flag ? "Yes" : "No";
                var match = allowed.FirstOrDefault(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"'{value}' is not a value of {enumName}, which {member} takes.",
                        $"Use one of: {string.Join(", ", allowed)}."));
                }
                value = match;
            }
        }

        var modifications = EnsureCollection(root, "PropertyModifications");
        // The items of PropertyModifications are in no namespace, whatever the root's is
        // (<AxPropertyModification xmlns=""> in every shipped extension).
        var existing = modifications.Elements().FirstOrDefault(e =>
            e.Name.LocalName == "AxPropertyModification"
            && string.Equals(LocalValue(e, "Name"), member, StringComparison.OrdinalIgnoreCase));
        var oldValue = existing is null ? null : LocalValue(existing, "Value");
        if (existing is not null)
        {
            var valueElement = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Value");
            if (valueElement is null) existing.Add(new XElement(existing.Name.Namespace + "Value", value));
            else valueElement.SetValue(value);
        }
        else
        {
            XNamespace itemNs = MetadataContracts.MemberContract(RootContracts(root)![0], "PropertyModifications")?.Namespace ?? "";
            modifications.Add(new XElement(itemNs + "AxPropertyModification",
                new XElement(itemNs + "Name", member),
                new XElement(itemNs + "Value", value)));
        }

        return (new
        {
            property = member,
            oldValue,
            newValue = value,
            propertyModification = target.Name,
        }, null);
    }
}
