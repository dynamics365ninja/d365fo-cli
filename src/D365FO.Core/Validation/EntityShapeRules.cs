using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Validation;

/// <summary>
/// Data entity mistakes that build clean and fail only when data is written.
/// <list type="bullet">
/// <item><b>ENT001</b> (error): an <c>AxDataEntityView</c> whose <c>&lt;SourceCode&gt;</c> has no
/// <c>&lt;Declaration&gt;</c>. Reads work, but the compiled insert, update and delete never
/// persist the row, so every DMF staging-to-target write fails with "Error(s) occurred while
/// writing entity record" and no detail.</item>
/// <item><b>ENT002</b> (warning): a joined data source with <c>UseRelations=Yes</c> and an empty
/// <c>&lt;Relations/&gt;</c> on an entity that writes it. The relation is resolved at run time, so
/// the generated persister cannot place the data source and leaves it out of
/// <c>saveDataSources()</c>. An import then reports success and writes only the other tables.</item>
/// <item><b>ENT003</b> (warning): an <c>AxDataEntityView</c> whose <c>ViewMetadata</c> has no
/// <c>classDeclaration</c> method (<c>[Query] public class Metadata extends QueryRun</c>). Visual
/// Studio writes it on every entity. An entity that had neither declaration built clean and failed
/// every OData insert with "Write returned RecId 0"; both were added at once, so which one the
/// insert needs is not known.</item>
/// </list>
/// </summary>
/// <remarks>
/// Swept over the 6,064 shipped <c>AxDataEntityView</c> files: ENT001 finds none. ENT002 finds six
/// data sources, and in each one the shipped generated persister
/// (<c>bin\GeneratedXppSource\DataEntityView_&lt;Entity&gt;+__Persister__.xpp</c>) maps the data
/// source but never saves it, so all six are the behaviour the rule describes. The same checks run
/// over model folders as the lint categories <c>entity-no-declaration</c> and
/// <c>entity-relation-not-written</c>.
/// </remarks>
public static class EntityShapeRules
{
    /// <summary>A data entity with no class declaration.</summary>
    public const string RuleMissingDeclaration = "ENT001";

    /// <summary>A written data source joined by a run-time relation, which the persister skips.</summary>
    public const string RuleDynamicRelationNotWritten = "ENT002";

    /// <summary>A data entity whose embedded query has no class declaration.</summary>
    public const string RuleMissingQueryDeclaration = "ENT003";

    /// <summary>The ENT001 fix, shared with the lint category.</summary>
    public static string MissingDeclarationFix(string entity)
        => $"Add <Declaration><![CDATA[public class {entity} extends common {{ }}]]></Declaration> as the first child of "
           + "<SourceCode> and run a full build. Without it the entity builds and reads, but inserts, updates and "
           + "deletes never reach the tables (DMF reports \"Error(s) occurred while writing entity record\").";

    /// <summary>The ENT003 fix, shared with the lint category.</summary>
    public static string MissingQueryDeclarationFix(string entity)
        => $"Give the ViewMetadata of '{entity}' the classDeclaration method Visual Studio writes "
           + "(<SourceCode><Methods><Method><Name>classDeclaration</Name><Source>[Query] public class Metadata extends QueryRun { }</Source>), "
           + $"or run `d365fo modify declaration entity {entity}` to add both entity declarations. Every shipped entity but one has it.";

    /// <summary>The ENT002 fix, shared with the lint category.</summary>
    public static string DynamicRelationFix(string dataSource)
        => $"Data source '{dataSource}' has UseRelations=Yes and no <Relations>, so the generated persister never saves it: "
           + "an import reports success and writes only the other tables. Give it an explicit relation "
           + "(AxQuerySimpleDataSourceRelation with Field, JoinDataSource and RelatedField), or set IsReadOnly=Yes on the "
           + "data source if the entity is not meant to write it.";

    /// <summary>Appends ENT001 and ENT002 when <paramref name="xml"/> is a data entity that has them.</summary>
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
        if (root.Name.LocalName != "AxDataEntityView") return;

        if (!HasDeclaration(root))
        {
            var name = Child(root, "Name")?.Value.Trim();
            violations.Add(new XppViolation(
                RuleMissingDeclaration,
                "error",
                LineOf(Child(root, "SourceCode") ?? root),
                "AxDataEntityView/SourceCode",
                MissingDeclarationFix(string.IsNullOrEmpty(name) ? "<Entity>" : name)));
        }

        if (!HasQueryDeclaration(root))
        {
            var name = Child(root, "Name")?.Value.Trim();
            violations.Add(new XppViolation(
                RuleMissingQueryDeclaration,
                "warning",
                LineOf(Child(root, "ViewMetadata") ?? root),
                "AxDataEntityView/ViewMetadata/SourceCode",
                MissingQueryDeclarationFix(string.IsNullOrEmpty(name) ? "<Entity>" : name)));
        }

        foreach (var dataSource in WrittenDynamicRelationDataSources(root))
        {
            var dsName = Child(dataSource, "Name")?.Value.Trim() ?? "?";
            violations.Add(new XppViolation(
                RuleDynamicRelationNotWritten,
                "warning",
                LineOf(Child(dataSource, "UseRelations") ?? dataSource),
                $"AxDataEntityView/ViewMetadata/DataSources/{dsName}",
                DynamicRelationFix(dsName)));
        }
    }

    /// <summary>True when the entity root carries a non-empty <c>SourceCode/Declaration</c>.</summary>
    public static bool HasDeclaration(XElement root)
        => !string.IsNullOrWhiteSpace(Child(Child(root, "SourceCode"), "Declaration")?.Value);

    /// <summary>
    /// True when the entity's <c>ViewMetadata</c> has a <c>classDeclaration</c> method with a body,
    /// or the entity has no <c>ViewMetadata</c> to judge.
    /// </summary>
    public static bool HasQueryDeclaration(XElement root)
    {
        var viewMetadata = Child(root, "ViewMetadata");
        if (viewMetadata is null) return true;
        return Child(Child(viewMetadata, "SourceCode"), "Methods")?.Elements()
            .Any(m => string.Equals(Child(m, "Name")?.Value.Trim(), "classDeclaration", StringComparison.OrdinalIgnoreCase)
                      && !string.IsNullOrWhiteSpace(Child(m, "Source")?.Value)) == true;
    }

    /// <summary>
    /// The joined (non-root) data sources of a writable entity that have <c>UseRelations=Yes</c>,
    /// no relation of their own, are not read-only, and have at least one mapped entity field
    /// that can be written (<c>AllowEdit</c> or <c>AllowEditOnCreate</c> other than <c>No</c>).
    /// </summary>
    public static IEnumerable<XElement> WrittenDynamicRelationDataSources(XElement root)
    {
        if (IsYes(Child(root, "IsReadOnly"))) yield break;

        var writable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in Child(root, "Fields")?.Elements() ?? [])
        {
            var dataSource = Child(field, "DataSource")?.Value.Trim();
            if (string.IsNullOrEmpty(dataSource)) continue;
            if (!IsNo(Child(field, "AllowEdit")) || !IsNo(Child(field, "AllowEditOnCreate"))) writable.Add(dataSource);
        }
        if (writable.Count == 0) yield break;

        var roots = Child(Child(root, "ViewMetadata"), "DataSources")?.Elements() ?? [];
        foreach (var top in roots)
        {
            foreach (var joined in Child(top, "DataSources")?.Elements().SelectMany(SelfAndDescendants) ?? [])
            {
                if (!IsYes(Child(joined, "UseRelations")) || IsYes(Child(joined, "IsReadOnly"))) continue;
                if (Child(joined, "Relations")?.HasElements == true) continue;
                var name = Child(joined, "Name")?.Value.Trim();
                if (name is not null && writable.Contains(name)) yield return joined;
            }
        }
    }

    private static IEnumerable<XElement> SelfAndDescendants(XElement dataSource)
    {
        yield return dataSource;
        foreach (var child in Child(dataSource, "DataSources")?.Elements() ?? [])
            foreach (var nested in SelfAndDescendants(child))
                yield return nested;
    }

    private static bool IsYes(XElement? e) => string.Equals(e?.Value.Trim(), "Yes", StringComparison.OrdinalIgnoreCase);

    private static bool IsNo(XElement? e) => string.Equals(e?.Value.Trim(), "No", StringComparison.OrdinalIgnoreCase);

    private static int? LineOf(XElement e) => ((IXmlLineInfo)e).LineNumber is var n && n > 0 ? n : null;

    private static XElement? Child(XElement? parent, string localName)
        => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
}
