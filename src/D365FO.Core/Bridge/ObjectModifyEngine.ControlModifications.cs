// <copyright file="ObjectModifyEngine.ControlModifications.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.FormPatterns;
using D365FO.Core.Index;
using D365FO.Core.Metadata;

namespace D365FO.Core.Bridge;

/// <summary>
/// <c>modify control-property</c> on a control of the base form, written to a form extension as an
/// entry of its <c>ControlModifications</c>.
/// </summary>
public static partial class ObjectModifyEngine
{
    /// <summary>
    /// Change <see cref="ModifyRequest.Property"/> of a base form's control from the extension
    /// <paramref name="doc"/>. The control and the property are checked against the base form, and a
    /// modification the extension already holds is updated rather than added a second time.
    /// </summary>
    private static (object?, ToolResult<object>?) ModifyBaseControl(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, BridgeClient client)
    {
        var (baseForm, _, readFailure) = ReadObjectDocument(client, "form", request.ObjectName);
        if (readFailure is not null) return (null, readFailure);

        var design = FormDesignWalker.Child(baseForm!.Root!, "Design");
        var control = design is null ? null : FindFormControl(design, request.Member);
        if (control is null) return (null, UnknownBaseControl(design, request, target, repo, client));

        var controlName = LocalValue(control, "Name")!;
        var contract = MetadataContracts.ForElement(
            control.Name.LocalName, control.Attribute(FormControlFactory.Xsi + "type")?.Value);
        var property = contract?.Members.FirstOrDefault(m =>
            string.Equals(m, request.Property!.Trim(), StringComparison.OrdinalIgnoreCase));

        // Name, Controls and Methods are not properties; SetControlMember below says so.
        if (contract is not null && property is not null and not ("Name" or "Controls" or "Methods")
            && !FormControlModifications.Merges(contract.Name, property))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{property} of '{controlName}' ({contract.Name}) cannot be changed from a form extension: " +
                "the platform ignores that modification when it merges the extension. Nothing was written.",
                $"An extension can change these on {contract.Name}: {string.Join(", ", FormControlModifications.For(contract))}. " +
                $"Set {property} at run time in X++, in a class with [ExtensionOf(formStr({request.ObjectName}))]."));
        }

        // The same checks as on a control of the form itself, made on a copy: the base form is only read.
        var changed = new XElement(control);
        var (_, failure) = SetControlMember(changed, controlName, property ?? request.Property!, request.Value!);
        if (failure is not null) return (null, failure);
        var value = LocalValue(changed, property!)!;

        // Entries of the collection, and all they hold, are in the empty namespace.
        var modifications = EnsureCollection(doc.Root!, "ControlModifications");
        modifications.Attribute(FormControlFactory.Xsi + "nil")?.Remove();
        var modification = NamedEntry(modifications, controlName);
        if (modification is null)
        {
            modification = new XElement("AxExtensionModification", new XElement("Name", controlName));
            modifications.Add(modification);
        }

        var properties = EnsureCollection(modification, "PropertyModifications");
        properties.Attribute(FormControlFactory.Xsi + "nil")?.Remove();
        var entry = NamedEntry(properties, property!);
        var updated = entry is not null;
        var oldValue = updated ? LocalValue(entry!, "Value") ?? "" : null;
        if (entry is null)
        {
            entry = new XElement("AxPropertyModification", new XElement("Name", property));
            properties.Add(entry);
        }

        // Shipped extensions write an emptied property as an entry without a Value.
        entry.Elements().Where(e => e.Name.LocalName == "Value").Remove();
        if (value.Length > 0) entry.Add(new XElement(entry.Name.Namespace + "Value", value));

        return (new
        {
            control = controlName,
            axType = contract!.Name,
            property,
            baseValue = LocalValue(control, property!),
            oldValue,
            newValue = value,
            modification = updated ? "updated" : "added",
        }, null);
    }

    private static XElement? NamedEntry(XElement collection, string name)
        => collection.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a control name matches nothing an extension can modify, and what to do instead.</summary>
    private static ToolResult<object> UnknownBaseControl(
        XElement? design, ModifyRequest request, WriteTarget target, MetadataRepository? repo, BridgeClient client)
    {
        // Another extension's control merges only if that extension happens to be applied first.
        var owner = SiblingExtensionRoots(request, target, repo, client, new List<string>())
            .FirstOrDefault(root => FindFormControl(root, request.Member) is not null);
        if (owner is not null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Control '{request.Member}' is not on the base form {request.ObjectName}: extension '{LocalValue(owner, "Name")}' adds it.",
                "Whether a change to it merges depends on the order the extensions are applied in. Change it in that extension, " +
                $"or at run time in X++, in a class with [ExtensionOf(formStr({request.ObjectName}))].");
        }

        // Fields a field-group extension brings into a data-bound group are named <Group>_<Field>.
        var group = design?.Descendants().Where(IsFormControl)
            .Where(c => !string.IsNullOrEmpty(LocalValue(c, "DataGroup")))
            .Select(c => LocalValue(c, "Name"))
            .FirstOrDefault(n => !string.IsNullOrEmpty(n) && request.Member.StartsWith(n + "_", StringComparison.OrdinalIgnoreCase));
        return ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
            $"Control '{request.Member}' was found neither on the base form {request.ObjectName} nor among the controls '{target.Name}' adds.",
            $"`d365fo get form {request.ObjectName}` lists the form's controls." +
            (group is null ? "" :
                $" If it is a field that the field group of '{group}' brings in, the form does not store it, so it cannot be checked here: " +
                "change it in the Visual Studio form extension designer."));
    }
}
