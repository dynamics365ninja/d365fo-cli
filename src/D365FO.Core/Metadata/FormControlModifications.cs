// <copyright file="FormControlModifications.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

namespace D365FO.Core.Metadata;

/// <summary>
/// Which properties of a base form's control a form extension may change through
/// <c>ControlModifications</c>.
/// </summary>
/// <remarks>
/// The platform decides this with a fixed list, <c>AxFormExtension.AllowedModificationProperties</c>,
/// of property ids. When it merges an extension, a modification of any other property is "not
/// allowed and ignored": the file loads, the build passes, and the form does not change. The list
/// is per declaring type, so the same name can be mergeable on one control type and not on another.
/// Captured by mapping the ids to each <c>AxForm*Control</c> of the platform's own metadata assembly;
/// <c>FormControlModificationsAotTests</c> holds it to the modifications Microsoft ships.
/// </remarks>
public static class FormControlModifications
{
    /// <summary>Mergeable on every control type that has the property, bar <see cref="Except"/>.</summary>
    private static readonly IReadOnlySet<string> Everywhere = new HashSet<string>(StringComparer.Ordinal)
    {
        "AllowEdit", "Caption", "CountryRegionCodes", "EnableFormRef", "Enabled", "HelpText", "Label",
        "NeededPermission", "Pattern", "PatternVersion", "Style", "Text", "Visible",
    };

    /// <summary>Mergeable on the named control type only, although other types have the property too.</summary>
    private static readonly IReadOnlySet<(string Type, string Property)> Only = new HashSet<(string, string)>
    {
        ("AxFormGridControl", "DataGroup"),
        ("AxFormButtonControl", "NeedsRecord"),
        ("AxFormButtonControl", "SaveRecord"),
    };

    /// <summary>Not mergeable on the named control type, although it is on the others.</summary>
    private static readonly IReadOnlySet<(string Type, string Property)> Except = new HashSet<(string, string)>
    {
        ("AxFormMenuFunctionButtonControl", "Style"),
    };

    /// <summary>
    /// Whether the platform merges a modification of <paramref name="property"/> (AOT spelling) on a
    /// control of <paramref name="controlType"/> (<c>AxFormStringControl</c>, …).
    /// </summary>
    public static bool Merges(string controlType, string property)
        => Only.Contains((controlType, property))
           || (Everywhere.Contains(property) && !Except.Contains((controlType, property)));

    /// <summary>The properties of <paramref name="contract"/> a form extension may change.</summary>
    public static IReadOnlyList<string> For(MetadataContract contract)
        => contract.Members.Where(m => Merges(contract.Name, m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
}
