using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Validation;

/// <summary>
/// <b>TBL001</b> (warning): an <c>AxTable</c> with no <c>SourceCode/Declaration</c>
/// (<c>public class &lt;Table&gt; extends common { }</c>). The table builds and syncs, but its own
/// methods misbehave at run time: a form that uses it as a data source could not save, and an
/// entity over two such tables failed every OData insert with "Write returned RecId 0".
/// </summary>
/// <remarks>
/// Staging tables (<c>TableGroup=Staging</c>) are not reported: 3,058 shipped staging tables have
/// no declaration and DMF uses them. Over the 18,530 shipped table files, the rule finds 5 other
/// tables, and none of them has a method.
/// </remarks>
public static class TableShapeRules
{
    /// <summary>A table with no class declaration.</summary>
    public const string RuleMissingDeclaration = "TBL001";

    /// <summary>
    /// A table clustered on an index whose first field is a GUID: rows land at random places in
    /// the clustered index, so inserts split pages and fragment it. 37 shipped tables do
    /// this (platform 10.0.2919.42), so it is a warning about cost, not an error.
    /// </summary>
    public const string RuleGuidClusteredIndex = "TBL002";

    /// <summary>The TBL001 fix, shared with the lint category.</summary>
    public static string MissingDeclarationFix(string table)
        => $"Add <Declaration><![CDATA[public class {table} extends common {{ }}]]></Declaration> as the first child of "
           + $"<SourceCode>, or run `d365fo modify declaration table {table} --source-file <file>`. Without it the table builds "
           + "and syncs, but its methods misbehave at run time (a form cannot save it, an entity over it cannot insert).";

    /// <summary>Appends TBL001 when <paramref name="xml"/> is a table that is not a staging table and has no declaration.</summary>
    public static void Check(string xml, List<XppViolation> violations)
    {
        XElement root;
        try
        {
            root = XElement.Parse(xml, LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return;
        }
        CheckGuidClusteredIndex(root, violations);
        if (!IsMissingDeclaration(root)) return;

        var name = Child(root, "Name")?.Value.Trim();
        var at = Child(root, "SourceCode") ?? root;
        violations.Add(new XppViolation(
            RuleMissingDeclaration,
            "warning",
            ((IXmlLineInfo)at).LineNumber is var n && n > 0 ? n : null,
            "AxTable/SourceCode",
            MissingDeclarationFix(string.IsNullOrEmpty(name) ? "<Table>" : name)));
    }

    private static void CheckGuidClusteredIndex(XElement root, List<XppViolation> violations)
    {
        if (root.Name.LocalName != "AxTable") return;
        var clustered = Child(root, "ClusteredIndex")?.Value.Trim();
        if (string.IsNullOrEmpty(clustered)) return;
        var index = Child(root, "Indexes")?.Elements().FirstOrDefault(i =>
            string.Equals(Child(i, "Name")?.Value.Trim(), clustered, StringComparison.OrdinalIgnoreCase));
        var first = Child(Child(index, "Fields"), "AxTableIndexField") is { } f ? Child(f, "DataField")?.Value.Trim() : null;
        if (first is null) return;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var field = Child(root, "Fields")?.Elements().FirstOrDefault(e =>
            string.Equals(Child(e, "Name")?.Value.Trim(), first, StringComparison.OrdinalIgnoreCase));
        var type = (string?)field?.Attribute(xsi + "type") ?? "";
        if (!type.EndsWith("AxTableFieldGuid", StringComparison.Ordinal)) return;

        violations.Add(new XppViolation(
            RuleGuidClusteredIndex,
            "warning",
            ((IXmlLineInfo)Child(root, "ClusteredIndex")!).LineNumber is var n && n > 0 ? n : null,
            $"<ClusteredIndex>{clustered}</ClusteredIndex>",
            $"{clustered} starts with the GUID field {first}, so new rows land at random places in the clustered index and " +
            "inserts split pages. Leave ClusteredIndex unset (the table is then clustered on RecId, as most shipped tables " +
            $"are): `d365fo modify property table {Child(root, "Name")?.Value.Trim()} ClusteredIndex --clear`."));
    }

    /// <summary>True when <paramref name="root"/> is an <c>AxTable</c>, not a staging table, with no non-empty declaration.</summary>
    public static bool IsMissingDeclaration(XElement root)
    {
        if (root.Name.LocalName != "AxTable") return false;
        if (string.Equals(Child(root, "TableGroup")?.Value.Trim(), "Staging", StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrWhiteSpace(Child(Child(root, "SourceCode"), "Declaration")?.Value);
    }

    private static XElement? Child(XElement? parent, string localName)
        => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
}
