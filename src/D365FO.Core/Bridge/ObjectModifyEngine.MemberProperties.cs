// <copyright file="ObjectModifyEngine.MemberProperties.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Metadata;

namespace D365FO.Core.Bridge;

/// <summary>
/// One property of a table index, of an enum value (<c>modify index-property</c>,
/// <c>modify enum-value-property</c>), or of a service operation
/// (<c>modify service-operation-property</c>), checked against the <c>AxTableIndex</c>,
/// <c>AxEnumValue</c> and <c>AxServiceOperation</c> contracts like <c>relation-property</c> checks a relation.
/// </summary>
/// <remarks>
/// In an extension only the indexes and values the extension adds are there to change. An
/// enum extension can also change a value of the base enum through <c>ValueModifications</c>
/// (<c>InventAccountTypeSales.LTM</c> sets its <c>CountryRegionCodes</c>), which these
/// commands do not write.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private sealed record MemberPropertyShape(
        string Collection, string AxType, string Noun, string ObjectKind, string[] Fixed, string FixedHint);

    private static readonly MemberPropertyShape IndexProperty = new(
        "Indexes", "AxTableIndex", "index", "table", ["Name", "Fields"],
        "Remove the index and add it again with `modify remove-index` and `modify add-index`.");

    private static readonly MemberPropertyShape EnumValueProperty = new(
        "EnumValues", "AxEnumValue", "enum value", "enum", ["Name", "Value"],
        "Stored rows keep the number they were saved with, so renumbering or renaming a value changes what they mean. " +
        "Add a new value with `modify add-enum-value` instead.");

    private static readonly MemberPropertyShape ServiceOperationProperty = new(
        "ServiceOperations", "AxServiceOperation", "operation", "service", ["Name"],
        "The name is what callers and privileges use. Add the operation under the new name with `modify add-service-operation` " +
        "and take the old one out with `modify remove-service-operation`.");

    private static MemberPropertyShape? MemberPropertyShapeFor(Operation operation) => operation switch
    {
        Operation.SetIndexProperty => IndexProperty,
        Operation.SetEnumValueProperty => EnumValueProperty,
        Operation.SetServiceOperationProperty => ServiceOperationProperty,
        _ => null,
    };

    /// <summary>The refusal for an index or enum value property request that cannot be applied, or null.</summary>
    private static ToolResult<object>? ValidateMemberPropertyRequest(ModifyRequest request, string kind)
    {
        if (MemberPropertyShapeFor(request.Operation) is not { } shape) return null;
        var command = CommandNameFor(request.Operation);
        if (kind != shape.ObjectKind)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify {command}` applies to {shape.ObjectKind}s, not {kind}.");
        if (string.IsNullOrWhiteSpace(request.Member))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The {shape.Noun} name is required for `modify {command}`.");
        if (string.IsNullOrWhiteSpace(request.Property))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The property name is required for `modify {command}`.");
        if (request.Clear && request.Value is not null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Pass --value or --clear, not both.");
        if (!request.Clear && request.Value is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--value (or --clear) is required for `modify {command}`.");
        return null;
    }

    private static (object?, ToolResult<object>?) SetMemberProperty(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        var shape = MemberPropertyShapeFor(request.Operation)!;
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var member = root.Elements().FirstOrDefault(e => e.Name.LocalName == shape.Collection)?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member.Trim(), StringComparison.OrdinalIgnoreCase));
        if (member is null)
        {
            return (null, target.IsExtension
                ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{Capitalized(shape.Noun)} '{request.Member}' is not one the extension '{target.Name}' adds, and one of " +
                    $"{request.ObjectName}'s own model cannot be changed from here.",
                    $"Only {shape.Noun}s an extension adds can be changed through it.")
                : ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"{request.ObjectName} has no {shape.Noun} named '{request.Member}'.",
                    $"See them with `d365fo get {shape.ObjectKind} {request.ObjectName}`."));
        }

        var contract = MetadataContracts.Find(shape.AxType);
        var property = request.Property!.Trim();
        if (contract is not null)
        {
            var canonical = contract.Members.FirstOrDefault(m => string.Equals(m, property, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{shape.AxType} has no property '{property}'.",
                    $"Settable on {Article(shape.Noun)} {shape.Noun}: {string.Join(", ", contract.Members.Where(m => !shape.Fixed.Contains(m)))}."));
            }
            property = canonical;
        }
        if (shape.Fixed.Contains(property, StringComparer.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The {property} of {Article(shape.Noun)} {shape.Noun} is not a property to overwrite.", shape.FixedHint));
        }

        var existing = member.Elements().FirstOrDefault(e => e.Name.LocalName == property);
        if (request.Operation == Operation.SetServiceOperationProperty && property == "SubscriberAccessLevel")
            return SetSubscriberAccess(member, existing, request);
        var oldValue = existing?.Value;
        if (request.Clear)
        {
            if (existing is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"{Capitalized(shape.Noun)} '{LocalValue(member, "Name")}' does not set {property}, so there is nothing to clear.",
                    "Nothing was changed."));
            }
            existing.Remove();
            return (new { member = LocalValue(member, "Name"), of = shape.Noun, property, oldValue, cleared = true }, null);
        }

        var (value, fail) = ContractValue(contract, shape.AxType, property, request.Value!, "--value");
        if (fail is not null) return (null, fail);

        if (existing is not null) existing.SetValue(value!);
        else member.Add(new XElement(ns + property, value));
        return (new { member = LocalValue(member, "Name"), of = shape.Noun, property, oldValue, newValue = value }, null);
    }

    private static string Capitalized(string noun) => char.ToUpperInvariant(noun[0]) + noun[1..];

    private static string Article(string noun) => "aeiou".Contains(noun[0]) ? "an" : "a";
}
