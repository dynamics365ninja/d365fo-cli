using System.Xml.Linq;
using System.Xml;
using D365FO.Core.Guardrails;
using D365FO.Core.Journal;
using D365FO.Core.Metadata;
using D365FO.Core.Validation;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// Generates AOT-shaped XML for new D365FO objects. Outputs are intentionally
/// minimal; the point is to scaffold a compile-safe skeleton that Visual
/// Studio / the workspace tooling can pick up. All generators return the XML
/// as <see cref="XDocument"/> so the caller can validate, format, or round-trip
/// before writing to disk (see <see cref="ScaffoldFileWriter"/>).
/// </summary>
public static class XppScaffolder
{
    /// <summary>Discriminator namespace: how a document pins a subtype the element name cannot.</summary>
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>
    /// Scaffolds an <c>AxTable</c> XML skeleton: fields (from <paramref name="fields"/>
    /// or the <paramref name="pattern"/> preset), an alternate-key index, and the
    /// table group/type implied by the pattern and storage.
    /// </summary>
    /// <param name="name">Table name (the AOT <c>&lt;Name&gt;</c> and file stem).</param>
    /// <param name="label">Optional label; emitted as <c>&lt;Label&gt;</c> when set.</param>
    /// <param name="fields">
    /// Explicit field list. Wins over the pattern preset; when null/empty the preset
    /// for <paramref name="pattern"/> is used.
    /// </param>
    /// <param name="pattern">Table pattern preset driving default fields and table group.</param>
    /// <param name="storage">Storage kind; anything other than a regular table stamps <c>&lt;TableType&gt;</c>.</param>
    /// <param name="primaryKeyFields">
    /// Optional field names for the primary/alternate-key index. Names that don't match
    /// an effective field are ignored. With a <paramref name="pattern"/> the key falls back to the
    /// mandatory fields, then the first field; without one no key is written, because nothing says
    /// what makes a row unique.
    /// </param>
    /// <param name="configurationKey">
    /// Optional <c>AxConfigurationKey</c> name gating the whole table. Emitted as
    /// <c>&lt;ConfigurationKey&gt;</c> only when supplied — an absent element means
    /// "not gated", which is the AOT default, so we never stamp one by accident.
    /// </param>
    /// <param name="formRef">
    /// Optional display menu item opened when a user drills into a record of this
    /// table ("Go to main table form"). Emitted as <c>&lt;FormRef&gt;</c> only when
    /// supplied.
    /// </param>
    /// <param name="edtBaseTypeResolver">
    /// Optional callback resolving an EDT name to its primitive base type
    /// (<c>String</c>, <c>Int</c>, <c>Enum</c>, …) — typically backed by the
    /// SQLite index (<see cref="FieldTypeResolver.Resolve"/>). Used to
    /// stamp each <c>&lt;AxTableField&gt;</c> with the concrete
    /// <c>i:type="AxTableField{Suffix}"</c> discriminator. <c>AxTableField</c>
    /// is an abstract base in <c>Microsoft.Dynamics.AX.Metadata.MetaModel</c>;
    /// without the discriminator the metadata reader throws "Cannot create an
    /// abstract class" and the table is invalid (issue #91). A field whose type
    /// resolves to <see cref="FieldTypeResolver.BaseEnum"/> is written as
    /// <c>AxTableFieldEnum</c> with <c>&lt;EnumType&gt;</c> (issue #233). When the
    /// resolver is null or returns null, a heuristic over well-known system EDTs
    /// is the last resort, defaulting to <c>AxTableFieldString</c>.
    /// </param>
    /// <param name="fieldGroups">
    /// Caller-defined field groups, appended after the scaffold's built-ins. A group named
    /// Overview or General replaces the built-in one; one named like an Auto* group is skipped
    /// rather than duplicated — upstream measured that a silently dropped caller group surfaces later as
    /// "Field group 'X' does not exist" on the FORM, pointing away from the table that lost it.
    /// </param>
    /// <param name="indexes">
    /// Caller-defined indexes, appended after the derived primary-key index. Supports the
    /// valid-time-state properties (<c>ValidTimeStateKey</c>/<c>Mode</c>) the AOT accepts on
    /// an index; <c>NoGap</c> is the SDK default the serializer omits, so only <c>Gap</c> is
    /// written explicitly.
    /// </param>
    /// <param name="edtEnumTypeResolver">The base enum behind an enum EDT (NoYesId → NoYes), written as the field's EnumType.</param>
    /// <param name="clusteredIndex">The index to cluster on, written as ClusteredIndex. Null leaves it unset: clustered on RecId.</param>
    public static XDocument Table(
        string name,
        string? label = null,
        IEnumerable<TableFieldSpec>? fields = null,
        TablePattern pattern = TablePattern.None,
        TableStorage storage = TableStorage.RegularTable,
        IEnumerable<string>? primaryKeyFields = null,
        string? configurationKey = null,
        string? formRef = null,
        Func<string, string?>? edtBaseTypeResolver = null,
        IEnumerable<TableFieldGroupSpec>? fieldGroups = null,
        IEnumerable<TableIndexSpec>? indexes = null,
        Func<string, string?>? edtEnumTypeResolver = null,
        string? clusteredIndex = null)
    {
        // Resolve effective field list: caller-supplied wins; otherwise use the
        // pattern preset (if any). When neither is supplied, emit nothing —
        // the AOT will not compile a table with zero fields, but that is the
        // correct error for the caller, not something we silently paper over.
        var supplied = (fields ?? Enumerable.Empty<TableFieldSpec>()).ToList();
        var effectiveFields = supplied.Count > 0
            ? supplied
            : TablePatternPresets.DefaultFieldsFor(pattern).ToList();

        // A parameter table is one row per company, found by its Key field; find() depends on it,
        // so caller fields add to it rather than replace it.
        var isParameter = pattern == TablePattern.Parameter;
        if (isParameter && !effectiveFields.Any(f => string.Equals(f.Name, ParameterKeyField, StringComparison.OrdinalIgnoreCase)))
            effectiveFields.Insert(0, new TableFieldSpec(ParameterKeyField, "ParametersKey", null, false));
        if (isParameter && (primaryKeyFields is null || !primaryKeyFields.Any()))
            primaryKeyFields = new[] { ParameterKeyField };

        // Microsoft's metadata reader requires the XMLSchema-instance namespace
        // and a concrete i:type on every polymorphic AxTableField (abstract base).
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var fieldEls = effectiveFields.Select(f =>
        {
            var el = TableFieldElement(f, edtBaseTypeResolver, edtEnumTypeResolver);
            // The Key field is the platform's; nobody types into it or sees it.
            if (isParameter && string.Equals(f.Name, ParameterKeyField, StringComparison.OrdinalIgnoreCase))
            {
                // Always 0: Mandatory would make validateWrite refuse the row createParameter inserts.
                el.Element("Mandatory")?.Remove();
                el.Element("Name")!.AddAfterSelf(new XElement("AllowEdit", "No"), new XElement("AllowEditOnCreate", "No"));
                el.Add(new XElement("Visible", "No"));
            }
            return el;
        });

        // Pick the primary-key / alternate-key index. Order of preference:
        //   1. caller-supplied --primary-key list (must reference real fields).
        //   2. with a pattern, all mandatory fields (typical D365FO shape).
        //   3. with a pattern, the first field, so BPCheckAlternateKeyAbsent never trips.
        // Without a pattern the table may as well be the lines of something: keyed on its one
        // mandatory field (the header id) it takes one line per header and fails on the second.
        var pkNames = (primaryKeyFields ?? Enumerable.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n) &&
                        effectiveFields.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (pkNames.Count == 0 && pattern != TablePattern.None)
        {
            pkNames = effectiveFields.Where(f => f.Mandatory).Select(f => f.Name).ToList();
        }
        if (pkNames.Count == 0 && effectiveFields.Count > 0 && pattern != TablePattern.None)
        {
            pkNames = new List<string> { effectiveFields[0].Name };
        }

        // A group table's key is typed once, on create (CustGroup.CustGroup): editable afterwards
        // it is BPErrorTablePrimaryKeyEditable.
        if (pattern == TablePattern.Group)
        {
            var keyFields = pkNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            fieldEls = fieldEls.Select(el =>
            {
                if (keyFields.Contains((string?)el.Element("Name") ?? "") && el.Element("AllowEdit") is null)
                    el.Element("Name")!.AddAfterSelf(new XElement("AllowEdit", "No"));
                return el;
            }).ToList();
        }

        var indexEls = new List<XElement>();
        if (pkNames.Count > 0)
        {
            indexEls.Add(new XElement("AxTableIndex",
                new XElement("Name", "PrimaryIdx"),
                new XElement("AlternateKey", "Yes"),
                new XElement("AllowDuplicates", "No"),
                new XElement("Fields",
                    pkNames.Select(n => new XElement("AxTableIndexField",
                        new XElement("DataField", n))))));
        }
        foreach (var idx in indexes ?? Enumerable.Empty<TableIndexSpec>())
        {
            if (string.IsNullOrWhiteSpace(idx.Name) || idx.Fields.Count == 0) continue;
            if (indexEls.Any(e => string.Equals(e.Element("Name")?.Value, idx.Name, StringComparison.OrdinalIgnoreCase))) continue;
            indexEls.Add(new XElement("AxTableIndex",
                new XElement("Name", idx.Name),
                idx.AlternateKey ? new XElement("AlternateKey", "Yes") : null,
                // Absent means No (unique), so a non-unique index must spell out Yes. A
                // valid-time-state key is always unique — it relied on that default before.
                new XElement("AllowDuplicates", idx.Unique || idx.AlternateKey || idx.ValidTimeStateKey ? "No" : "Yes"),
                // NoGap is the SDK default the serializer omits — only Gap is written.
                idx.ValidTimeStateKey ? new XElement("ValidTimeStateKey", "Yes") : null,
                idx.ValidTimeStateKey && string.Equals(idx.ValidTimeStateMode, "Gap", StringComparison.OrdinalIgnoreCase)
                    ? new XElement("ValidTimeStateMode", "Gap") : null,
                new XElement("Fields",
                    idx.Fields.Select(n => new XElement("AxTableIndexField",
                        new XElement("DataField", n))))));
        }
        XElement? indexesEl = indexEls.Count > 0 ? new XElement("Indexes", indexEls) : null;

        // TableGroup / TableType: only emit when the caller asked for them.
        // An absent element means the AOT default applies (Miscellaneous /
        // Regular) — we never want to flip a default by accident.
        var tableGroup = TablePatternPresets.TableGroupFor(pattern);
        var tableType  = storage == TableStorage.RegularTable ? null : TablePatternPresets.TableTypeFor(storage);

        // Parameter and group tables are read far more than written and keyed by their
        // alternate key: cache found records, and make that key the primary index and the
        // replacement key, as the shipped ones do (CustParameters, CustGroup).
        var keyed = (pattern is TablePattern.Parameter or TablePattern.Group) && indexesEl is not null;
        var visibleFields = isParameter
            ? effectiveFields.Where(f => !string.Equals(f.Name, ParameterKeyField, StringComparison.OrdinalIgnoreCase)).ToList()
            : effectiveFields;
        var callerGroups = (fieldGroups ?? Enumerable.Empty<TableFieldGroupSpec>())
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .ToList();
        XElement BuiltInGroup(string groupName)
        {
            // A caller group named like a built-in one replaces it instead of being dropped.
            var own = callerGroups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
            return own is null
                ? BuildFieldGroup(groupName, visibleFields)
                : new XElement("AxTableFieldGroup",
                    new XElement("Name", groupName),
                    new XElement("Fields", own.Fields.Select(f => new XElement("AxTableFieldGroupField", new XElement("DataField", f)))));
        }

        return new XDocument(
            new XElement("AxTable",
                // Declare the i: prefix once on the root so every field's
                // i:type discriminator resolves without re-declaring per element.
                new XAttribute(XNamespace.Xmlns + "i", xsi.NamespaceName),
                new XElement("Name", name),
                // Every table Visual Studio writes carries its class declaration, right after Name;
                // without it the table's own methods misbehave at runtime (e.g. saving from a form).
                TableSourceCode(name, isParameter),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                // ConfigurationKey / FormRef join the same scalar-property block as
                // Label/TableGroup/TableType — omitted entirely when not supplied so
                // the AOT default (ungated, no drill-down form) still applies.
                string.IsNullOrEmpty(configurationKey) ? null : new XElement("ConfigurationKey", configurationKey),
                string.IsNullOrEmpty(formRef) ? null : new XElement("FormRef", formRef),
                tableGroup is null ? null : new XElement("TableGroup", tableGroup),
                pattern == TablePattern.Group && effectiveFields.Count > 0 ? new XElement("TitleField1", effectiveFields[0].Name) : null,
                pattern == TablePattern.Group && effectiveFields.Count > 1 ? new XElement("TitleField2", effectiveFields[1].Name) : null,
                keyed ? new XElement("CacheLookup", "Found") : null,
                keyed ? new XElement("PrimaryIndex", "PrimaryIdx") : null,
                keyed ? new XElement("ReplacementKey", "PrimaryIdx") : null,
                tableType  is null ? null : new XElement("TableType",  tableType),
                // Only when asked for. This used to pin every table to PrimaryIdx, said to be what
                // standard models do: 69% of the 18,535 shipped tables leave ClusteredIndex unset
                // (clustered on RecId), and a caller who passed --primary-key got a clustered
                // alternate key without being told.
                string.IsNullOrWhiteSpace(clusteredIndex) ? null : new XElement("ClusteredIndex", clusteredIndex),
                new XElement("Fields", fieldEls),
                // Visual Studio / the AOT stamps every new table with five default
                // field groups, all initially empty (issue #110). Ground-truthed
                // against shipped standard-model tables on a real AOS
                // (e.g. ApplicationCommon\AgentFeedUserPreference.xml,
                // ApplicationSuite\Foundation\AssetAddition.xml): VS does NOT
                // auto-populate AutoReport (or any of the five) with fields, even
                // once the table has real fields — the developer assigns them
                // later in the AOT designer. AutoIdentification is the only one
                // that carries a property, <AutoPopulate>Yes</AutoPopulate>. We
                // match that shape exactly instead of pre-populating AutoReport.
                //
                // "Overview" and "General" are NOT part of the AOT default
                // scaffold — they exist here only because this CLI's own
                // generated forms need them: every form pattern (SimpleList,
                // SimpleListDetails, DetailsMaster, DetailsTransaction)
                // references them via <DataGroup>, and the metadata reader
                // rejects the form with "Field group 'Overview' does not exist"
                // when the underlying table lacks them (issue #91 follow-up). They
                // are populated with every effective field so the grid/group
                // controls resolve.
                new XElement("FieldGroups",
                    BuildEmptyFieldGroup("AutoReport"),
                    BuildEmptyFieldGroup("AutoLookup"),
                    BuildEmptyFieldGroup("AutoIdentification", autoPopulate: true),
                    BuildEmptyFieldGroup("AutoSummary"),
                    BuildEmptyFieldGroup("AutoBrowse"),
                    BuiltInGroup("Overview"),
                    BuiltInGroup("General"),
                    callerGroups
                        .Where(g => !ReservedFieldGroupNames.Contains(g.Name))
                        .Select(g => new XElement("AxTableFieldGroup",
                            new XElement("Name", g.Name),
                            new XElement("Fields",
                                g.Fields.Select(f => new XElement("AxTableFieldGroupField",
                                    new XElement("DataField", f))))))),
                indexesEl));
    }

    /// <summary>
    /// One <c>&lt;AxTableField&gt;</c>, carrying the concrete <c>i:type</c> discriminator
    /// the metadata reader requires on the abstract base.
    /// </summary>
    /// <remarks>
    /// Shared by <see cref="Table"/> and <see cref="Extension"/>: a field added through a
    /// table extension has exactly the shape it would have on the table itself, and two
    /// copies of that rule is one copy too many.
    /// </remarks>
    private static XElement TableFieldElement(
        TableFieldSpec spec, Func<string, string?>? edtBaseTypeResolver, Func<string, string?>? edtEnumTypeResolver)
    {
        var edtName = spec.Edt ?? "Name";
        var suffix = TableFieldConcreteSuffix(edtName, edtBaseTypeResolver);
        // A base enum is not an EDT: naming it in <ExtendedDataType> is a dangling reference, and
        // the field is typed by <EnumType> instead (issue #233). The AxTableFieldEnum member
        // comes after the base AxTableField members, as the serializer writes it.
        var isBaseEnum = IsBaseEnum(edtName, edtBaseTypeResolver);
        var el = new XElement("AxTableField",
            new XAttribute(XName.Get("type", Xsi.NamespaceName), $"AxTableField{suffix}"),
            new XElement("Name", spec.Name),
            isBaseEnum ? null : new XElement("ExtendedDataType", edtName));
        if (!string.IsNullOrEmpty(spec.Label)) el.Add(new XElement("Label", spec.Label));
        if (spec.Mandatory) el.Add(new XElement("Mandatory", "Yes"));
        if (isBaseEnum) el.Add(new XElement("EnumType", edtName));
        // An enum EDT names its enum too, as Visual Studio writes it (BPErrorTableFieldNotDefinedUsingType).
        else if (EnumTypeBehind(edtName, suffix, edtEnumTypeResolver) is { } enumType)
            el.Add(new XElement("EnumType", enumType));
        return el;
    }

    /// <summary>
    /// The base enum to write as <c>EnumType</c> next to an enum EDT, or null when the field is not
    /// an enum (<paramref name="suffix"/>) or nothing names the enum.
    /// </summary>
    internal static string? EnumTypeBehind(string edt, string suffix, Func<string, string?>? edtEnumTypeResolver)
        => suffix == "Enum" ? edtEnumTypeResolver?.Invoke(edt) ?? InferEnumTypeFromExtends(edt) : null;

    /// <summary>
    /// Builds one of the five default, initially-empty <c>AxTableFieldGroup</c>
    /// elements VS/AOT stamps on every new table (AutoReport, AutoLookup,
    /// AutoIdentification, AutoSummary, AutoBrowse). Only AutoIdentification
    /// carries <c>AutoPopulate</c>.
    /// </summary>
    private static XElement BuildEmptyFieldGroup(string name, bool autoPopulate = false) =>
        new XElement("AxTableFieldGroup",
            new XElement("Name", name),
            autoPopulate ? new XElement("AutoPopulate", "Yes") : null,
            new XElement("Fields"));

    /// <summary>The field that keys a parameter table's one row per company.</summary>
    private const string ParameterKeyField = "Key";

    /// <summary>
    /// The table's class declaration, and for a parameter table its <c>find()</c>: the
    /// company's one row, created on first use by <c>Company::createParameter</c>, as every
    /// shipped parameter table does.
    /// </summary>
    private static XElement TableSourceCode(string table, bool isParameter) =>
        new XElement("SourceCode",
            new XElement("Declaration", new XCData($"public class {table} extends common\n{{\n}}\n")),
            !isParameter ? null : new XElement("Methods",
                new XElement("Method",
                    new XElement("Name", "find"),
                    new XElement("Source", new XCData(
                        "    /// <summary>\n" +
                        "    /// Finds the parameter record of the current company, creating it on first use.\n" +
                        "    /// </summary>\n" +
                        "    /// <param name=\"_forupdate\">True to select the record for update.</param>\n" +
                        $"    /// <returns>The {table} record.</returns>\n" +
                        $"    public static {table} find(boolean _forupdate = false)\n" +
                        "    {\n" +
                        $"        {table} parameter;\n\n" +
                        "        parameter.selectForUpdate(_forupdate);\n\n" +
                        "        select firstonly parameter\n" +
                        "            where parameter.Key == 0;\n\n" +
                        "        if (!parameter && !parameter.isTmp())\n" +
                        "        {\n" +
                        "            Company::createParameter(parameter);\n" +
                        "        }\n\n" +
                        "        return parameter;\n" +
                        "    }\n")))));

    /// <summary>Group names the scaffold always emits itself — a caller group by one of these names would be a duplicate.</summary>
    private static readonly HashSet<string> ReservedFieldGroupNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AutoReport", "AutoLookup", "AutoIdentification", "AutoSummary", "AutoBrowse", "Overview", "General",
    };

    private static XElement BuildFieldGroup(string name, IReadOnlyList<TableFieldSpec> fields) =>
        new XElement("AxTableFieldGroup",
            new XElement("Name", name),
            new XElement("Fields",
                fields.Select(f => new XElement("AxTableFieldGroupField",
                    new XElement("DataField", f.Name)))));

    /// <summary>Reads a class access modifier: null, empty or <c>public</c> is public, <c>internal</c> is internal.</summary>
    /// <returns>False when the value is neither.</returns>
    public static bool TryParseClassAccess(string? access, out bool isInternal)
    {
        var value = access?.Trim() ?? string.Empty;
        isInternal = string.Equals(value, "internal", StringComparison.OrdinalIgnoreCase);
        return isInternal || value.Length == 0 || string.Equals(value, "public", StringComparison.OrdinalIgnoreCase);
    }

    public static XDocument Class(string name, string? extends = null, bool isFinal = true)
        => Class(name, extends, isFinal, summary: null, attributes: null, members: null);

    /// <param name="name">Class name.</param>
    /// <param name="extends">Base class, or null.</param>
    /// <param name="isFinal">Declare the class <c>final</c>.</param>
    /// <param name="summary">Text of a <c>/// &lt;summary&gt;</c> doc comment over the declaration.</param>
    /// <param name="attributes">Attributes as written between the brackets, e.g. <c>ExportMetadata("x", "y")</c>.</param>
    /// <param name="members">Member variable declarations, e.g. <c>CustAccount custAccount</c>; a trailing semicolon is added.</param>
    /// <param name="isInternal">Declare the class <c>internal</c> instead of <c>public</c>.</param>
    /// <param name="isAbstract">Declare the class <c>abstract</c>. An abstract class is never <c>final</c>, so this wins over <paramref name="isFinal"/>.</param>
    public static XDocument Class(
        string name, string? extends, bool isFinal, string? summary,
        IReadOnlyList<string>? attributes, IReadOnlyList<string>? members,
        bool isInternal = false, bool isAbstract = false)
    {
        var access = isInternal ? "internal" : "public";
        var modifier = isAbstract ? " abstract" : isFinal ? " final" : string.Empty;
        var decl = $"{access}{modifier} class";
        var extendsClause = string.IsNullOrEmpty(extends) ? string.Empty : $" extends {extends}";
        var text = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(summary))
        {
            text.Append("/// <summary>\n");
            foreach (var line in summary.Trim().Split('\n')) text.Append("/// ").Append(line.TrimEnd('\r')).Append('\n');
            text.Append("/// </summary>\n");
        }
        foreach (var attribute in attributes ?? Array.Empty<string>())
            text.Append('[').Append(attribute.Trim().TrimStart('[').TrimEnd(']')).Append("]\n");
        text.Append($"{decl} {name}{extendsClause}\n{{\n");
        foreach (var member in members ?? Array.Empty<string>())
            text.Append("    ").Append(member.Trim().TrimEnd(';')).Append(";\n");
        text.Append('}');
        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", name),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(text.ToString())))));
    }

    public static XDocument CocExtension(string targetClass, params string[] wrappedMethods)
        => CocExtension(targetClass, targetKind: "class", wrappedMethods);

    /// <param name="targetClass">Name of the CoC target object.</param>
    /// <param name="targetKind">AOT kind of the CoC target: class | table | form | data-entity | map.
    /// Selects the [ExtensionOf] intrinsic — classStr/tableStr/formStr/… — which the
    /// X++ compiler verifies at compile time.</param>
    /// <param name="wrappedMethods">Methods that get a `next` wrapper.</param>
    public static XDocument CocExtension(string targetClass, string targetKind, params string[] wrappedMethods)
        => CocExtension(targetClass, targetKind, targetClass + "_Extension",
            wrappedMethods.Select(m => CocPlanner.Render(
                new Validation.XppDeclaration(["public"], "void", m, [], null, null, null))).ToList());

    /// <summary>A CoC extension class named <paramref name="name"/> with the given wrappers (see <see cref="CocPlanner"/>).</summary>
    public static XDocument CocExtension(
        string targetClass, string targetKind, string name, IReadOnlyList<CocPlanner.Wrapper> wrappers)
    {
        var intrinsic = targetKind.ToLowerInvariant() switch
        {
            // Data entities are table-like — their CoC uses tableStr too.
            "table" or "view" or "table-extension" or "data-entity" or "entity" => "tableStr",
            "form" => "formStr",
            "map" => "mapStr",
            _ => "classStr",
        };
        var methodEls = wrappers.Select(w => new XElement("Method",
            new XElement("Name", w.Method),
            new XElement("Source", new XCData(w.Source))));

        // <Methods> MUST be nested inside <SourceCode> (after <Declaration>) —
        // this is the canonical AxClass shape the metadata deserializer expects.
        // When emitted as a sibling of <SourceCode> the AOT/Visual Studio loads
        // the class with no methods at all (it looks "empty"). See issue #65.
        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", name),
                new XElement("SourceCode",
                    new XElement("Declaration",
                        // The summary keeps Visual Studio's BPXmlDocNoDocumentationComments quiet.
                        new XCData($"/// <summary>\n/// Chain of Command extension of {targetClass}.\n/// </summary>\n" +
                                   $"[ExtensionOf({intrinsic}({targetClass}))]\nfinal class {name}\n{{\n}}")),
                    new XElement("Methods", methodEls))));
    }

    /// <summary>
    /// Scaffolds a pattern-correct <c>AxForm</c>. Returns the rendered XML as
    /// a string (preserving the exact element ordering expected by the AOT)
    /// so the caller can hand it to <see cref="ScaffoldFileWriter.Write(string, string, bool, string)"/>.
    /// Mirrors upstream MCP <c>generate_smart_form</c>.
    /// </summary>
    /// <param name="formName">AOT form name (also used for <c>classDeclaration</c>).</param>
    /// <param name="dataSourceTable">Primary datasource table (optional).</param>
    /// <param name="pattern">D365FO form pattern; defaults to <see cref="FormPattern.SimpleList"/>.</param>
    /// <param name="caption">Optional caption / label string.</param>
    /// <param name="gridFields">Field names rendered as grid / detail columns.</param>
    /// <param name="sections">Sections for <c>TableOfContents</c> / <c>Dialog</c> / <c>Workspace</c>.</param>
    /// <param name="linesTable">
    /// Lines datasource table for <see cref="FormPattern.DetailsTransaction"/> and <see cref="FormPattern.TaskParentChild"/>.
    /// </param>
    /// <param name="controlTypeResolver">
    /// Field name → form control type (issue #164 / R5). Without it every bound field is
    /// rendered as a string control, whatever the field really is.
    /// </param>
    /// <param name="omitDataGroups">
    /// Field groups the bound table has been POSITIVELY established not to declare. The
    /// templates bind grids/groups to <c>Overview</c>/<c>General</c> the way shipped forms do,
    /// but naming a group the table does not declare is a build error that an incremental
    /// build passes silently — so a caller that has read the table's XML and proven the group
    /// absent passes it here and the binding is omitted. A table that could not be read passes
    /// nothing: absence of evidence is not evidence of absence.
    /// </param>
    /// <param name="linesFields">Field names rendered as columns of the lines grid.</param>
    /// <param name="linesControlTypeResolver"><paramref name="controlTypeResolver"/> for the lines table.</param>
    public static string Form(
        string formName,
        string? dataSourceTable = null,
        FormPattern pattern = FormPattern.SimpleList,
        string? caption = null,
        IReadOnlyList<string>? gridFields = null,
        IReadOnlyList<FormSectionSpec>? sections = null,
        string? linesTable = null,
        Func<string, (string AxType, string TypeElement)>? controlTypeResolver = null,
        IReadOnlyCollection<string>? omitDataGroups = null,
        IReadOnlyList<string>? linesFields = null,
        Func<string, (string AxType, string TypeElement)>? linesControlTypeResolver = null)
    {
        var opt = new FormTemplateOptions
        {
            FormName     = formName,
            DsName       = dataSourceTable,
            DsTable      = dataSourceTable,
            Caption      = caption,
            GridFields   = gridFields ?? Array.Empty<string>(),
            Sections     = sections ?? Array.Empty<FormSectionSpec>(),
            LinesDsName  = linesTable,
            LinesDsTable = linesTable,
            LinesFields  = linesFields ?? Array.Empty<string>(),
            LinesControlTypeResolver = linesControlTypeResolver,
            ControlTypeResolver = controlTypeResolver,
        };
        var xml = FormPatternTemplates.Build(pattern, opt);
        if (omitDataGroups is { Count: > 0 })
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml, System.Xml.Linq.LoadOptions.PreserveWhitespace);
            var drop = doc.Descendants("DataGroup")
                .Where(e => omitDataGroups.Contains(e.Value.Trim(), StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (drop.Count > 0)
            {
                foreach (var e in drop) e.Remove();
                xml = doc.Declaration is not null
                    ? doc.Declaration + Environment.NewLine + doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)
                    : doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            }
        }
        return xml;
    }

    /// <summary>
    /// Legacy <c>SimpleList</c> scaffolder kept for backwards compatibility.
    /// Prefer <see cref="Form"/> with an explicit <see cref="FormPattern"/>.
    /// </summary>
    [Obsolete("Use XppScaffolder.Form(name, table, FormPattern.SimpleList, ...) instead.")]
    public static XDocument SimpleList(string formName, string dataSourceTable)
    {
        return new XDocument(
            new XElement("AxForm",
                new XElement("Name", formName),
                new XElement("DataSources",
                    new XElement("AxFormDataSource",
                        new XElement("Name", dataSourceTable),
                        new XElement("Table", dataSourceTable))),
                new XElement("Design",
                    new XElement("Pattern", "SimpleList"),
                    new XElement("PatternVersion", "1.0"))));
    }

    /// <summary>
    /// Scaffolds a minimal <c>AxDataEntityView</c> — data entity with a
    /// single table datasource and public OData names derived from the table
    /// by convention (<c>&lt;Table&gt;Entity</c>, collection plural).
    /// <para>
    /// <c>DataManagementEnabled</c> defaults to <c>No</c>: nothing here creates
    /// the DIXF staging table, and <c>Yes</c> with a non-existent
    /// <c>&lt;Name&gt;Staging</c> table fails the very next build. Opting in via
    /// <paramref name="dataManagementEnabled"/> makes the caller responsible for
    /// the staging table existing (create it as its own table).
    /// </para>
    /// </summary>
    /// <param name="entityName">AOT name of the entity and its generated X++ class.</param>
    /// <param name="table">Table bound to the entity's single datasource, also used as the datasource name.</param>
    /// <param name="publicEntityName">Public OData entity name; omitted or empty defaults to <paramref name="entityName"/>.</param>
    /// <param name="publicCollectionName">Public OData collection name; omitted or empty appends <c>s</c> to the effective public entity name.</param>
    /// <param name="fields">Mapped entity fields; omitted emits no mapped fields.</param>
    /// <param name="dataManagementEnabled">Whether to enable data management; the caller must provide the staging table separately.</param>
    /// <param name="dataManagementStagingTable">Staging table name when data management is enabled; omitted or empty defaults to the entity name plus <c>Staging</c>.</param>
    /// <param name="entityCategory">Optional entity category; omitted or empty leaves the property unset.</param>
    /// <param name="keyFields">Fields of the generated <c>EntityKey</c>; a nonempty key also makes the entity public and sets its primary key.</param>
    /// <param name="relations">
    /// Relations to other entities (issue #162). An entity's relations are what make it
    /// navigable over OData and what the DMF uses to resolve a lookup to a surrogate key;
    /// without them the entity is an isolated table projection.
    /// </param>
    /// <param name="computedFields">
    /// Unmapped fields whose value comes from a static X++ method rather than a column.
    /// </param>
    /// <param name="label">The entity's <c>Label</c>, or null for none.</param>
    /// <param name="primaryCompanyContext">
    /// <c>PrimaryCompanyContext</c>, <c>DataAreaId</c> for a company table's entity, or null for none.
    /// </param>
    /// <param name="supportsSetBasedSqlOperations">Write <c>SupportsSetBasedSqlOperations=Yes</c>.</param>
    public static XDocument DataEntity(
        string entityName,
        string table,
        string? publicEntityName = null,
        string? publicCollectionName = null,
        IEnumerable<EntityFieldSpec>? fields = null,
        bool dataManagementEnabled = false,
        string? dataManagementStagingTable = null,
        string? entityCategory = null,
        IEnumerable<string>? keyFields = null,
        IEnumerable<EntityRelationSpec>? relations = null,
        IEnumerable<EntityComputedFieldSpec>? computedFields = null,
        string? label = null,
        string? primaryCompanyContext = null,
        bool supportsSetBasedSqlOperations = false)
    {
        var pubEntity = string.IsNullOrEmpty(publicEntityName) ? entityName : publicEntityName;
        var pubColl = string.IsNullOrEmpty(publicCollectionName) ? pubEntity + "s" : publicCollectionName;
        var fieldList = (fields ?? []).ToList();

        // A field that names a table column is an AxDataEntityViewMappedField, and saying so is
        // not optional: AxDataEntityViewField is concrete, so without the discriminator the
        // reader instantiates the plain field type and DataField/DataSource — the entire mapping
        // — are dropped. The entity then exposes columns bound to nothing.
        var fieldEls = fieldList.Select(f =>
            new XElement("AxDataEntityViewField",
                new XAttribute(Xsi + "type", "AxDataEntityViewMappedField"),
                new XElement("Name", f.Name),
                // The member is Mandatory; IsMandatory is not one, and was silently discarded.
                f.IsMandatory ? new XElement("Mandatory", "Yes") : null,
                new XElement("DataField", f.DataField ?? f.Name),
                new XElement("DataSource", table)))
            .Concat((computedFields ?? []).Select(ComputedFieldElement));

        var keys = keyFields?.ToList() ?? [];
        XElement? keysEl = null;
        if (keys.Count > 0)
        {
            keysEl = new XElement("Keys",
                new XElement("AxDataEntityViewKey",
                    new XElement("Name", "EntityKey"),
                    new XElement("Fields",
                        keys.Select(k => new XElement("AxDataEntityViewKeyField",
                            new XElement("DataField", k))))));
        }

        var stagingTable = dataManagementEnabled
            ? new XElement("DataManagementStagingTable",
                string.IsNullOrEmpty(dataManagementStagingTable) ? entityName + "Staging" : dataManagementStagingTable)
            : new XElement("DataManagementStagingTable");

        // A public entity must declare a key: the metadata validator rejects it with
        // "There must be a key defined for a public data entity" and "The Primary Key
        // property must be set…". IsPublic was hard-coded Yes here while Keys stayed
        // optional, so every entity generated without keys was invalid — found by
        // `eval verify-build` on L2-virtual-entity-basic. Keeping the two in step is
        // the scaffolder's job; the caller is asked for a key before it gets here.
        var isPublic = keys.Count > 0;

        return new XDocument(
            new XElement("AxDataEntityView",
                // Every field here carries an i:type, and a discriminator with no namespace in
                // scope is just an unknown attribute — the mapped fields read back as the plain
                // field type with DataField/DataSource gone. The write path hoists the
                // declaration, but a scaffolder that only produces a readable document once
                // something else has fixed it is a scaffolder whose output cannot be trusted on
                // its own (XML011, issue #163).
                new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
                new XElement("Name", entityName),
                // Without a declaration the entity builds and reads, but its compiled insert,
                // update and delete never persist a row (ENT001), so every DMF import fails.
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData($"public class {entityName} extends common\n{{\n}}")),
                    new XElement("Methods")),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                string.IsNullOrEmpty(entityCategory) ? null : new XElement("EntityCategory", entityCategory),
                new XElement("PublicEntityName", pubEntity),
                new XElement("PublicCollectionName", pubColl),
                new XElement("DataManagementEnabled", dataManagementEnabled ? "Yes" : "No"),
                stagingTable,
                new XElement("IsPublic", isPublic ? "Yes" : "No"),
                isPublic ? new XElement("PrimaryKey", "EntityKey") : null,
                // A company table's entity without it reads and writes across companies.
                string.IsNullOrEmpty(primaryCompanyContext) ? null : new XElement("PrimaryCompanyContext", primaryCompanyContext),
                supportsSetBasedSqlOperations ? new XElement("SupportsSetBasedSqlOperations", "Yes") : null,
                new XElement("Fields", fieldEls),
                keysEl,
                RelationsElement(relations),
                // An entity's data sources are not its own member — they belong to the embedded
                // query in ViewMetadata. A <DataSources> element on the entity is discarded, and
                // the entity loads with nothing to select from.
                new XElement("ViewMetadata",
                    new XElement("Name", "Metadata"),
                    // Visual Studio gives the embedded query its own declaration (ENT003).
                    EntityQuerySourceCode(),
                    new XElement("DataSources",
                        new XElement("AxQuerySimpleRootDataSource",
                            new XElement("Name", table),
                            new XElement("DynamicFields", "Yes"),
                            new XElement("Table", table))))));
    }

    /// <summary>The declaration of an entity's embedded query, as Visual Studio writes it.</summary>
    internal const string EntityQueryDeclaration = "\n[Query]\npublic class Metadata extends QueryRun\n{\n}\n";

    /// <summary>
    /// The <c>SourceCode</c> of an entity's <c>ViewMetadata</c>: one <c>classDeclaration</c> method
    /// that declares the embedded query. Every shipped entity but one has it.
    /// </summary>
    /// <param name="ns">The namespace of the document it goes into.</param>
    internal static XElement EntityQuerySourceCode(XNamespace? ns = null)
    {
        ns ??= XNamespace.None;
        return new XElement(ns + "SourceCode",
            new XElement(ns + "Methods",
                new XElement(ns + "Method",
                    new XElement(ns + "Name", "classDeclaration"),
                    new XElement(ns + "Source", new XCData(EntityQueryDeclaration)))));
    }

    /// <summary>
    /// An unmapped field whose value comes from a static X++ method on the entity.
    /// </summary>
    /// <remarks>
    /// Issue #162. The concrete type is <c>AxDataEntityViewUnmappedField</c> — the only one of
    /// the two <c>AxDataEntityViewField</c> subtypes that declares <c>ComputedFieldMethod</c>
    /// and <c>IsComputedField</c>. Written without the discriminator the reader instantiates
    /// the plain field type, and both of those members are gone: the entity exposes a column
    /// that is always null, with nothing in the file to explain why. The method itself must
    /// exist on the entity's <c>SourceCode</c> and return the SQL text of the expression —
    /// that is the developer's to write; this only wires the field to it.
    /// </remarks>
    private static XElement ComputedFieldElement(EntityComputedFieldSpec spec)
        => new("AxDataEntityViewField",
            new XAttribute(Xsi + "type", "AxDataEntityViewUnmappedField"),
            new XElement("Name", spec.Name),
            string.IsNullOrWhiteSpace(spec.Label) ? null : new XElement("Label", spec.Label),
            new XElement("ComputedFieldMethod", spec.Method),
            string.IsNullOrWhiteSpace(spec.Edt) ? null : new XElement("ExtendedDataType", spec.Edt),
            new XElement("IsComputedField", "Yes"));

    private static XElement? RelationsElement(IEnumerable<EntityRelationSpec>? relations)
    {
        var list = (relations ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Name)).ToList();
        return list.Count == 0 ? null : new XElement("Relations", list.Select(RelationElement));
    }

    /// <summary>
    /// One <c>AxDataEntityViewRelation</c> and its field constraints.
    /// </summary>
    /// <remarks>
    /// The constraint items are polymorphic: <c>AxDataEntityViewRelationConstraint</c> is the
    /// element name, and the concrete subtype (<c>…ConstraintField</c> for a field-to-field
    /// link, <c>…ConstraintFixed</c> / <c>…ConstraintRelatedFixed</c> for a literal) has to be
    /// pinned via <c>i:type</c> — the base declares only Name and Tags, so an unpinned
    /// constraint reads back with neither field and the relation joins on nothing.
    /// </remarks>
    private static XElement RelationElement(EntityRelationSpec spec)
        => new("AxDataEntityViewRelation",
            new XElement("Name", spec.Name),
            string.IsNullOrWhiteSpace(spec.Cardinality) ? null : new XElement("Cardinality", spec.Cardinality),
            new XElement("RelatedDataEntity", spec.RelatedDataEntity),
            string.IsNullOrWhiteSpace(spec.RelatedCardinality) ? null : new XElement("RelatedDataEntityCardinality", spec.RelatedCardinality),
            string.IsNullOrWhiteSpace(spec.RelatedRole) ? null : new XElement("RelatedDataEntityRole", spec.RelatedRole),
            string.IsNullOrWhiteSpace(spec.RelationshipType) ? null : new XElement("RelationshipType", spec.RelationshipType),
            string.IsNullOrWhiteSpace(spec.Role) ? null : new XElement("Role", spec.Role),
            new XElement("Constraints",
                spec.Constraints.Select(c =>
                    new XElement("AxDataEntityViewRelationConstraint",
                        new XAttribute(Xsi + "type", "AxDataEntityViewRelationConstraintField"),
                        new XElement("Name", c.Field),
                        new XElement("Field", c.Field),
                        new XElement("RelatedField", c.RelatedField)))));

    /// <summary>
    /// The DMF staging table that goes with a data-management-enabled entity.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Issue #162. <c>DataManagementEnabled=Yes</c> names a staging table, and the build fails
    /// on the very next compile if that table does not exist — so an entity generated with data
    /// management on used to be a guaranteed broken build unless the developer knew to hand-write
    /// the table. This emits it.
    /// </para>
    /// <para>
    /// The shape is not a guess and not a copy of the entity. It is what 398 of the 400 shipped
    /// <c>*Staging</c> tables sampled from <c>PackagesLocalDirectory</c> on a real AOS all do:
    /// <c>TableGroup=Staging</c>, <c>SaveDataPerCompany=No</c>, the four DMF bookkeeping columns
    /// (<c>DefinitionGroup</c> / <c>ExecutionId</c> as <c>DMF*</c> string EDTs, <c>IsSelected</c>
    /// and <c>TransferStatus</c> as the <c>DMFIsSelected</c> / <c>DMFTransferStatus</c> enums),
    /// and a <c>StagingIdx</c> alternate key over
    /// <c>DefinitionGroup, ExecutionId, &lt;business key&gt;</c> that is also the primary index
    /// and the replacement key. A staging table missing those columns compiles and is then
    /// rejected by the framework at run time, which is the worst place to find out.
    /// </para>
    /// </remarks>
    /// <param name="stagingTableName">The staging table's name.</param>
    /// <param name="fields">The entity's fields.</param>
    /// <param name="label">The table label.</param>
    /// <param name="entityName">The entity, for the <c>DataEntity</c> relation the framework follows.</param>
    /// <param name="keyFields">The entity key; the first field stands in when none is given.</param>
    /// <param name="columnType">
    /// The type of the column a field maps. A field it answers null for is left out: a guessed
    /// type compiles and then fails the import. Without a resolver every field is a string.
    /// </param>
    /// <param name="rootTitleFields">The root table's TitleField1 / TitleField2; the entity fields mapping them title the staging table.</param>
    public static XDocument EntityStagingTable(
        string stagingTableName, IEnumerable<EntityFieldSpec>? fields = null, string? label = null,
        string? entityName = null, IReadOnlyList<string>? keyFields = null,
        Func<EntityFieldSpec, StagingColumnType?>? columnType = null,
        IReadOnlyList<string?>? rootTitleFields = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingTableName);

        var declared = (fields ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Name)).ToList();
        var types = columnType is null
            ? null
            : declared.Select(f => (Field: f, Type: columnType(f)))
                .Where(x => x.Type is not null)
                .ToDictionary(x => x.Field.Name, x => x.Type!, StringComparer.OrdinalIgnoreCase);
        var entityFields = declared
            .Where(f => types is null || types.ContainsKey(f.Name))
            .Select(f => new TableFieldSpec(f.Name, null, null, Mandatory: false))
            .ToList();
        // Keys name the entity field; a caller that derived them from the table names its column.
        var keys = declared
            .Where(f => keyFields is not null
                        && (keyFields.Contains(f.Name, StringComparer.OrdinalIgnoreCase)
                            || (f.DataField is not null && keyFields.Contains(f.DataField, StringComparer.OrdinalIgnoreCase))))
            .Select(f => f.Name)
            .Where(n => entityFields.Any(e => e.Name == n))
            .ToList();

        var framework = new List<TableFieldSpec>
        {
            // The run key of StagingIdx: mandatory and read-only, as the VS entity wizard writes it
            // (BPErrorTablePrimaryKeyNotMandatory / BPErrorTablePrimaryKeyEditable otherwise).
            new("DefinitionGroup", "DMFDefinitionGroupName", null, true),
            new("ExecutionId", "DMFExecutionId", null, true),
            new("IsSelected", "DMFIsSelected", null, false),
            new("TransferStatus", "DMFTransferStatus", null, false),
        };

        var doc = Table(
            stagingTableName,
            label,
            entityFields.Concat(framework).ToList(),
            TablePattern.None);

        var root = doc.Root!;
        var fieldEls = root.Element("Fields")!.Elements().ToList();

        // IsSelected is the EDT DMFIsSelected over NoYes; TransferStatus is the base enum
        // DMFTransferStatus and has no EDT.
        foreach (var (fieldName, edt, enumName) in new[]
                 {
                     ("IsSelected", (string?)"DMFIsSelected", "NoYes"),
                     ("TransferStatus", null, "DMFTransferStatus"),
                 })
        {
            var el = fieldEls.FirstOrDefault(f => f.Element("Name")?.Value == fieldName);
            if (el is null) continue;
            Retype(el, new StagingColumnType("Enum", edt, enumName));
        }

        foreach (var el in fieldEls.Where(f => f.Element("Name")?.Value is "DefinitionGroup" or "ExecutionId"))
            el.Add(new XElement("AllowEdit", "No"));

        foreach (var (fieldName, type) in types ?? [])
        {
            var el = fieldEls.FirstOrDefault(f => f.Element("Name")?.Value == fieldName);
            if (el is null) continue;
            Retype(el, type);
            if (!keys.Contains(fieldName, StringComparer.OrdinalIgnoreCase)) continue;
            el.Add(new XElement("AllowEdit", "No"), new XElement("Mandatory", "Yes"));
        }

        // StagingIdx, not the generic PrimaryIdx the table scaffolder emits: the DMF looks the
        // index up by name, and it keys on the run (DefinitionGroup + ExecutionId) before the
        // entity's own key — a staging row is unique within a run, not across the table.
        var businessKey = keys.Count > 0 ? keys : entityFields.Select(f => f.Name).Take(1).ToList();
        var indexFields = new List<string> { "DefinitionGroup", "ExecutionId" };
        indexFields.AddRange(businessKey);

        // As the VS wizard titles it: the entity fields that map the root table's own TitleField1/2
        // (BPErrorTableTitleField1NotDeclared); none when the root's title fields are not mapped.
        var titles = (rootTitleFields ?? [])
            .Select(t => t is null ? null : declared.FirstOrDefault(f =>
                string.Equals(f.DataField ?? f.Name, t, StringComparison.OrdinalIgnoreCase)
                && entityFields.Any(e => e.Name == f.Name))?.Name)
            .TakeWhile(n => n is not null)
            .Select(n => n!)
            .ToList();

        root.Element("Indexes")?.Remove();
        root.Element("ClusteredIndex")?.Remove();
        root.Add(
            new XElement("TableGroup", "Staging"),
            titles.Count > 0 ? new XElement("TitleField1", titles[0]) : null,
            titles.Count > 1 ? new XElement("TitleField2", titles[1]) : null,
            new XElement("SaveDataPerCompany", "No"),
            new XElement("PrimaryIndex", "StagingIdx"),
            new XElement("ReplacementKey", "StagingIdx"),
            new XElement("ClusteredIndex", "StagingIdx"),
            new XElement("Indexes",
                new XElement("AxTableIndex",
                    new XElement("Name", "StagingIdx"),
                    new XElement("AlternateKey", "Yes"),
                    new XElement("AllowDuplicates", "No"),
                    new XElement("Fields",
                        indexFields.Select(n => new XElement("AxTableIndexField", new XElement("DataField", n)))))));

        if (!string.IsNullOrWhiteSpace(entityName) && keys.Count > 0)
        {
            root.Element("Relations")?.Remove();
            root.Add(new XElement("Relations",
                new XElement("AxTableRelation",
                    new XAttribute(Xsi + "type", "AxTableRelationForeignKey"),
                    new XElement("Name", "DataEntity"),
                    new XElement("Cardinality", "ExactlyOne"),
                    new XElement("EntityRelationshipRole", "@DMF:StagingToDataEntityRelationshipRole"),
                    new XElement("RelatedTable", entityName),
                    new XElement("RelatedTableCardinality", "ZeroOne"),
                    new XElement("RelationshipType", "Link"),
                    new XElement("Validate", "No"),
                    new XElement("Constraints",
                        keys.Select(k => new XElement("AxTableRelationConstraint",
                            new XAttribute(Xsi + "type", "AxTableRelationConstraintField"),
                            new XElement("Name", k),
                            new XElement("Field", k),
                            new XElement("RelatedField", k)))))));
        }

        // Members were appended, so put the document back into contract order before anyone
        // sees it — a misordered member is dropped on read and the file still looks right.
        ContractOrderCanonicalizer.Apply(doc);
        return doc;
    }

    /// <summary>Give a scaffolded table field the subtype, EDT and enum of <paramref name="type"/>.</summary>
    private static void Retype(XElement field, StagingColumnType type)
    {
        field.SetAttributeValue(Xsi + "type", "AxTableField" + type.Kind);
        field.Element("ExtendedDataType")?.Remove();
        field.Element("EnumType")?.Remove();
        if (type.Edt is not null) field.Add(new XElement("ExtendedDataType", type.Edt));
        if (type.StringSize is not null) field.Add(new XElement("StringSize", type.StringSize));
        if (type.EnumType is not null) field.Add(new XElement("EnumType", type.EnumType));
    }

    /// <summary>
    /// Scaffolds a Table/Form/Edt/Enum extension. Name follows the D365FO
    /// convention <c>&lt;Target&gt;.&lt;Suffix&gt;</c> (dot-separated).
    ///
    /// <para>Unlike <c>AxEdt</c>, <c>AxEdtExtension</c> is <em>not</em> polymorphic: the
    /// metadata assembly declares exactly one concrete <c>AxEdtExtension</c> type and no
    /// per-base-type subtypes at all. This code used to pin
    /// <c>i:type="AxEdtStringExtension"</c> (and <see cref="ScaffoldFileWriter"/> refused the
    /// write without one) — a type that exists in no D365FO build, so every EDT extension it
    /// produced was unreadable. Shipped extensions carry no discriminator; they express their
    /// changes as <c>PropertyModifications</c>, which is why an EDT extension can retype
    /// nothing and only override properties.</para>
    /// </summary>
    /// <param name="kind">Base AOT kind selecting the extension root; unsupported kinds and menu extensions without content are rejected.</param>
    /// <param name="targetName">AOT name of the object being extended.</param>
    /// <param name="suffix">Extension name suffix, appended to the target name after a dot.</param>
    /// <param name="edtBaseTypeResolver">Optional EDT base-type resolver for concrete table field types, including base-enum detection.</param>
    /// <param name="tableFields">
    /// Fields to add through a <c>table</c> extension. Any other kind rejects them rather
    /// than dropping them silently — an <c>AxFormExtension</c> has no <c>Fields</c> member,
    /// so anything written there vanishes on read. Omit for the bare skeleton.
    /// </param>
    /// <param name="edtEnumTypeResolver">The base enum behind an enum EDT, for the table fields' EnumType.</param>
    public static XDocument Extension(
        string kind, string targetName, string suffix, Func<string, string?>? edtBaseTypeResolver = null,
        IEnumerable<TableFieldSpec>? tableFields = null, Func<string, string?>? edtEnumTypeResolver = null)
    {
        // The type name is not derivable from the kind: a query's extension is
        // AxQuerySimpleExtension, not AxQueryExtension — there is no type or AOT folder of the
        // latter name anywhere on an AOS.
        var elementName = kind.ToLowerInvariant() switch
        {
            "table"           => "AxTableExtension",
            "form"            => "AxFormExtension",
            "edt"             => "AxEdtExtension",
            "enum"            => "AxEnumExtension",
            "view"            => "AxViewExtension",
            "query"           => "AxQuerySimpleExtension",
            "dataentityview"  => "AxDataEntityViewExtension",
            // The contract declares nothing beyond Name, IsObsolete, Visibility and Tags, and
            // the installation ships no instance at all (census: 0 files) — a map extension is
            // the shell a later edit hangs on, not a carrier of modifications.
            "map"             => "AxMapExtension",
            "menu"            => "AxMenuExtension",
            _ => throw new ArgumentException(
                $"Unsupported extension kind: {kind}. Extensible: table, form, edt, enum, view, query, dataEntityView, map, menu.",
                nameof(kind)),
        };

        // A menu extension is its additions; the bare shell is a menu extension that adds
        // nothing, which the scaffolder refuses. Callers with content use NavigationScaffolder
        // directly; this path exists so the generic kind table stays complete.
        if (elementName == "AxMenuExtension")
            throw new ArgumentException(
                "A menu extension adds elements to the base menu — pass --item, --tile, --menu-ref or --submenu " +
                "(generate extension Menu <BaseMenu> --suffix <S> --item <Parent>/<MenuItem>).", nameof(kind));

        var root = new XElement(elementName, new XElement("Name", $"{targetName}.{suffix}"));

        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        root.SetAttributeValue(XNamespace.Xmlns + "i", xsi.NamespaceName);

        var fields = (tableFields ?? Enumerable.Empty<TableFieldSpec>())
            .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Name))
            .ToList();
        if (fields.Count > 0 && elementName != "AxTableExtension")
        {
            throw new ArgumentException(
                $"Fields can only be added through a table extension; {elementName} has no Fields member.",
                nameof(tableFields));
        }

        // The empty collections a shipped extension of each kind carries. They are not
        // decoration: an extension is a list of modifications, and the collections are where a
        // caller's later edits go — emitting the container means the next tool has somewhere to
        // write instead of guessing at the order itself.
        foreach (var collection in ExtensionCollections(elementName))
            root.Add(new XElement(collection));

        // AxTableExtension declares no collection up front — a shipped one carries only the
        // members it actually modifies — so <Fields> appears exactly when there are fields
        // to put in it. This is the same shape `modify add-field` builds when it creates the
        // extension against a live AOT; the two paths differ only in reaching disk.
        if (fields.Count > 0)
        {
            root.Add(new XElement("Fields",
                fields.Select(f => TableFieldElement(f, edtBaseTypeResolver, edtEnumTypeResolver))));
        }

        return new XDocument(root);
    }

    /// <summary>Collections a freshly scaffolded extension of <paramref name="elementName"/> declares.</summary>
    private static IEnumerable<string> ExtensionCollections(string elementName) => elementName switch
    {
        // Shape of every shipped AxEdtExtension: array elements, then property overrides.
        "AxEdtExtension"           => ["ArrayElements", "PropertyModifications"],
        "AxViewExtension"          => ["DataSources", "FieldGroupExtensions", "FieldGroups", "FieldModifications", "Fields", "PropertyModifications"],
        "AxDataEntityViewExtension" => ["DataSources", "FieldGroupExtensions", "FieldGroups", "FieldModifications", "Fields", "PropertyModifications"],
        "AxQuerySimpleExtension"   => ["DataSources", "Fields", "PropertyModifications", "Ranges"],
        _                          => [],
    };

    /// <summary>
    /// Scaffolds an <c>AxSecurityDutyExtension</c> — adds privileges to an
    /// EXISTING (often Microsoft-owned) duty without overlaying it. Name follows
    /// the dot-notation convention <c>&lt;BaseDuty&gt;.&lt;Suffix&gt;</c>, same
    /// as table/menu extensions.
    /// </summary>
    /// <remarks>
    /// Issue #162: <c>PropertyModifications</c> was emitted as an empty element and could not be
    /// filled. That collection is the only way an extension can change a property of the base
    /// duty — switch a Microsoft duty off, relabel it, retarget its context string — without
    /// overlaying the object. Each entry is an <c>AxPropertyModification</c> naming a member of
    /// the base <c>AxSecurityDuty</c> and the value to put there.
    /// </remarks>
    public static XDocument SecurityDutyExtension(
        string targetDuty, string suffix, IEnumerable<string>? privileges = null,
        IEnumerable<PropertyModificationSpec>? propertyModifications = null)
    {
        return new XDocument(
            new XElement("AxSecurityDutyExtension",
                new XElement("Name", $"{targetDuty}.{suffix}"),
                new XElement("Privileges",
                    (privileges ?? Enumerable.Empty<string>())
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(p => new XElement("AxSecurityPrivilegeReference", new XElement("Name", p)))),
                PropertyModifications(propertyModifications)));
    }

    /// <summary>
    /// Scaffolds an <c>AxSecurityRoleExtension</c> — adds duties and/or
    /// privileges to an EXISTING (often Microsoft-owned) role without
    /// overlaying it. Name follows <c>&lt;BaseRole&gt;.&lt;Suffix&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Issue #162, same as the duty extension: <c>PropertyModifications</c> is what lets an
    /// extension change the base role rather than only add to it. <c>AxSecurityRoleExtension</c>
    /// has no <c>SubRoles</c> member — role composition is expressible on the role itself but
    /// not through an extension, so asking for it here would write an element the reader drops.
    /// </remarks>
    public static XDocument SecurityRoleExtension(
        string targetRole, string suffix,
        IEnumerable<string>? duties = null, IEnumerable<string>? privileges = null,
        IEnumerable<PropertyModificationSpec>? propertyModifications = null)
    {
        return new XDocument(
            new XElement("AxSecurityRoleExtension",
                new XElement("Name", $"{targetRole}.{suffix}"),
                new XElement("DirectAccessPermissions"),
                new XElement("Duties",
                    (duties ?? Enumerable.Empty<string>())
                        .Where(d => !string.IsNullOrWhiteSpace(d))
                        .Select(d => new XElement("AxSecurityDutyReference", new XElement("Name", d)))),
                new XElement("Privileges",
                    (privileges ?? Enumerable.Empty<string>())
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(p => new XElement("AxSecurityPrivilegeReference", new XElement("Name", p)))),
                PropertyModifications(propertyModifications)));
    }

    /// <summary>The three menu item types an extension can be written for.</summary>
    public static readonly IReadOnlyList<string> MenuItemExtensionTypes = ["Display", "Action", "Output"];

    /// <summary>
    /// Scaffolds an <c>AxMenuItemDisplayExtension</c>, <c>AxMenuItemActionExtension</c> or
    /// <c>AxMenuItemOutputExtension</c>: property overrides on an EXISTING menu item, without
    /// overlaying it.
    /// </summary>
    /// <remarks>
    /// The contract of a menu item extension is Name, IsObsolete, Tags, Visibility and
    /// <c>PropertyModifications</c>, so the overrides are all it can carry. Every shipped one
    /// (MasterPlanningService's <c>ReqCalcExplode.MasterPlanningService</c> and its siblings)
    /// retargets <c>Object</c> this way. Each modification names a member of the base menu item
    /// type and is checked against that contract, because a member the type does not have is
    /// dropped when the extension is read and the override silently does nothing.
    /// </remarks>
    /// <param name="menuItemType">Display, Action or Output.</param>
    /// <param name="targetMenuItem">The menu item being extended.</param>
    /// <param name="suffix">Extension name suffix, after the dot.</param>
    /// <param name="propertyModifications">The members of the base menu item to override, with their new values.</param>
    public static XDocument MenuItemExtension(
        string menuItemType, string targetMenuItem, string suffix,
        IEnumerable<PropertyModificationSpec>? propertyModifications = null)
    {
        var type = MenuItemExtensionTypes.FirstOrDefault(t => string.Equals(t, menuItemType?.Trim(), StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException(
                       $"Unknown menu item type '{menuItemType}'. Use one of: {string.Join(", ", MenuItemExtensionTypes)}.",
                       nameof(menuItemType));
        var baseContract = MetadataContracts.Find("AxMenuItem" + type);
        var mods = (propertyModifications ?? []).Where(m => !string.IsNullOrWhiteSpace(m.Name)).ToList();
        // The overrides are all a menu item extension can carry, so one without them changes
        // nothing and is refused rather than written as an inert shell, as a menu extension is.
        if (mods.Count == 0)
            throw new ArgumentException(
                $"A menu item extension changes the menu item through its property modifications: pass at least one " +
                $"<Member>=<Value> (generate extension MenuItem{type} {targetMenuItem} --set-property Object=<Class>).",
                nameof(propertyModifications));
        var resolved = new List<PropertyModificationSpec>(mods.Count);
        foreach (var mod in mods)
        {
            if (string.Equals(mod.Name, "Name", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("An extension cannot rename the menu item it extends.", nameof(propertyModifications));

            var member = baseContract?.Members.FirstOrDefault(m => string.Equals(m, mod.Name, StringComparison.OrdinalIgnoreCase));
            if (baseContract is not null && member is null)
                throw new ArgumentException(
                    $"AxMenuItem{type} has no property '{mod.Name}', so the override would be dropped on read.",
                    nameof(propertyModifications));
            member ??= mod.Name;
            if (baseContract is not null && MetadataContracts.MemberContract(baseContract, member) is not null)
                throw new ArgumentException(
                    $"{member} holds child elements, not a value, so a property modification cannot set it.",
                    nameof(propertyModifications));

            if (resolved.Any(r => string.Equals(r.Name, member, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"'{member}' is overridden twice.", nameof(propertyModifications));

            var value = mod.Value;
            if (baseContract is not null && MetadataContracts.EnumForMember(baseContract, member) is { } enumName
                && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
            {
                value = allowed.FirstOrDefault(v => string.Equals(v, value.Trim(), StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException(
                            $"'{mod.Value}' is not a value of {enumName}, which {member} takes. Use one of: {string.Join(", ", allowed)}.",
                            nameof(propertyModifications));
            }
            resolved.Add(new PropertyModificationSpec(member, value));
        }

        return new XDocument(
            new XElement($"AxMenuItem{type}Extension",
                new XElement("Name", $"{targetMenuItem}.{suffix}"),
                PropertyModifications(resolved)));
    }

    /// <summary>
    /// Scaffolds an event-handler class (SubscribesTo on a form/table/class
    /// delegate). Body is a <c>next</c>-free stub; handlers intentionally
    /// don't chain like CoC.
    /// </summary>
    /// <remarks>
    /// The handler method is an XML <c>&lt;Method&gt;</c> with its own
    /// <c>&lt;Name&gt;</c>, and <c>&lt;Declaration&gt;</c> carries only the class
    /// shell — the same shape <see cref="CocExtension(string, string[])"/> and every other class
    /// scaffolder here already emit, and the one shipped classes use. Writing the
    /// method inline in the declaration instead looks fine to a golden diff and to
    /// every offline validator, and the compiler rejects it: <c>"The method name in
    /// the source code, 'run', does not match the name in the XML file, ''"</c>.
    /// Found by <c>eval verify-build</c> (the L3 oracle), case
    /// <c>L2-event-handler-basic</c>.
    /// <para>
    /// The parameters follow the event source: the platform calls a data event handler with
    /// <c>(Common, DataEventArgs)</c> for every <c>DataEventType</c>, the validating ones included.
    /// <c>XppPrePostArgs</c> belongs to <c>[PreHandlerFor]</c> / <c>[PostHandlerFor]</c> only.
    /// </para>
    /// </remarks>
    /// <param name="className">The handler class.</param>
    /// <param name="sourceKind">One of <see cref="EventSourceKinds"/>.</param>
    /// <param name="sourceObject">The object that raises the event.</param>
    /// <param name="eventName">The event type's member, or the delegate.</param>
    /// <param name="handlerMethod">The handler method.</param>
    /// <param name="delegateParameters">
    /// For a class delegate, the delegate's own parameter list, which the handler must repeat
    /// (<see cref="DelegateParameters"/>). Null writes a placeholder the caller has to warn about.
    /// </param>
    public static XDocument EventHandler(
        string className,
        string sourceKind,
        string sourceObject,
        string eventName,
        string handlerMethod = "OnEvent",
        string? delegateParameters = null)
    {
        sourceKind = NormalizeEventSourceKind(sourceKind)
            ?? throw new ArgumentException($"Unknown event source kind '{sourceKind}'.", nameof(sourceKind));
        var parameters = sourceKind switch
        {
            "Form" => "xFormRun _sender, FormEventArgs _e",
            "FormDataSource" => "FormDataSource _sender, FormDataSourceEventArgs _e",
            "Table" => "Common _sender, DataEventArgs _e",
            _ => delegateParameters ?? "XppPrePostArgs args",
        };
        var attr = sourceKind switch
        {
            "Form" => $"FormEventHandler(formStr({sourceObject}), FormEventType::{eventName})",
            "FormDataSource" => $"FormDataSourceEventHandler(formDataSourceStr({sourceObject}), FormDataSourceEventType::{eventName})",
            "Table" => $"DataEventHandler(tableStr({sourceObject}), DataEventType::{eventName})",
            _ => $"SubscribesTo(classStr({sourceObject}), delegateStr({sourceObject}, {eventName}))",
        };

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", className),
                new XElement("SourceCode",
                    new XElement("Declaration",
                        new XCData(XppDocComment.Class($"Event handlers for <c>{sourceObject}</c>.") +
                                   $"public static class {className}\n{{\n}}\n")),
                    new XElement("Methods",
                        new XElement("Method",
                            new XElement("Name", handlerMethod),
                            new XElement("Source",
                                new XCData(
                                XppDocComment.Method($"Handles the <c>{eventName}</c> event of <c>{sourceObject}</c>.",
                                    EventHandlerParameterDocs(parameters), indent: "    ") +
                                $"    [{attr}]\n" +
                                $"    public static void {handlerMethod}({parameters})\n" +
                                "    {\n        // handler logic here\n    }\n")))))));
    }

    /// <summary>One documented parameter for each name in the handler's parameter list.</summary>
    private static (string Name, string Description)[] EventHandlerParameterDocs(string parameters)
        => parameters.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=')[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1])
            .Select(name => (name, name switch
            {
                "_sender" => "The object that raised the event.",
                "_e" or "args" or "_args" => "The arguments the event was raised with.",
                _ => $"The <c>{name}</c> argument of the event.",
            }))
            .ToArray();

    /// <summary>What an event handler can subscribe to.</summary>
    public static IReadOnlyList<string> EventSourceKinds { get; } = new[] { "Form", "FormDataSource", "Table", "Class" };

    /// <summary>The <see cref="EventSourceKinds"/> spelling of a caller's kind (case ignored), or null.</summary>
    public static string? NormalizeEventSourceKind(string? kind)
        => EventSourceKinds.FirstOrDefault(k => string.Equals(k, kind?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The parameter list of delegate <paramref name="delegateName"/> of a class, from its source or
    /// its indexed signature. Null when neither shows such a delegate.
    /// </summary>
    public static string? DelegateParameters(D365FO.Core.Index.MetadataRepository? repo, string className, string delegateName)
    {
        try
        {
            var details = repo?.GetClassDetails(className);
            if (details is null) return null;
            var source = D365FO.Core.Extract.XppSourceReader.Read(details.Class.SourcePath ?? string.Empty)?.Methods
                .FirstOrDefault(m => string.Equals(m.Name, delegateName, StringComparison.OrdinalIgnoreCase))?.Body;
            if (source is null || D365FO.Core.Validation.XppDeclaration.Parse(source, delegateName) is not { IsDelegate: true } declaration)
                return null;
            return string.Join(", ", declaration.Parameters.Select(p => $"{p.Type} {p.Name}"));
        }
        catch { return null; } // no usable index or file: the caller warns instead
    }

    /// <summary>The warning for a delegate handler whose parameters could not be read.</summary>
    public static string DelegateSignatureWarning(string className, string delegateName)
        => $"DELEGATE_SIGNATURE_UNKNOWN: {className} has no readable delegate '{delegateName}', so the handler's parameter list is a " +
           $"placeholder. Replace it with the delegate's own parameters (`d365fo get class {className}`), or the class does not compile.";

    /// <summary>
    /// Scaffolds an <c>AxSecurityPrivilege</c> with an optional entry point and
    /// an optional data-entity permission (for OData/DMF access).
    /// <para>
    /// <c>AxSecurityDataEntityPermission</c> child order matches the Microsoft
    /// metadata serializer (verified against shipped ApplicationCommon
    /// privileges <c>AgentFeedEntityMaintain/View</c>): <c>Grant</c> FIRST,
    /// then <c>Name</c>, <c>Fields</c>, <c>Methods</c> — unlike
    /// <c>AxSecurityEntryPointReference</c>, which is Name-first. The
    /// <c>&lt;Grant&gt;</c> CRUD elements are alphabetical (Correct, Create,
    /// Delete, Read, Update). Non-canonical order re-sorts noisily on first
    /// save in Visual Studio.
    /// </para>
    /// <para>
    /// <paramref name="dataEntityMethods"/> are entity methods (OData actions) to grant
    /// <c>Invoke</c> on, each an <c>AxSecurityDataEntityMethodPermission</c> under
    /// <c>Methods</c>. The entity grant does not cover them: without one, a call to the action
    /// fails at run time with a permission error. See <see cref="EntityMethodGrants"/>.
    /// </para>
    /// <para>
    /// A <c>ServiceOperation</c> entry point names its operation in
    /// <paramref name="entryPointMethod"/>; see <see cref="ServiceOperationSecurity"/>. Callers
    /// check the request with <see cref="ServiceOperationSecurity.Validate"/> first.
    /// </para>
    /// </summary>
    public static XDocument Privilege(
        string name, string? entryPointName, string? entryPointKind,
        string? entryPointObject = null, string? access = "Read", string? label = null,
        string? dataEntity = null, string? dataEntityAccess = "view",
        IEnumerable<string>? dataEntityMethods = null, string? entryPointMethod = null)
    {
        XElement? dataEntityPermissions = null;
        if (!string.IsNullOrEmpty(dataEntity))
        {
            // view, maintain, a level or a list (Read,Update). The callers check it first; an
            // access that does not parse falls back to Read, the smallest grant.
            var grant = EntityAccess.Grant(
                EntityAccess.TryParse(dataEntityAccess ?? "view", out var permissions, out _) ? permissions : ["Read"]);
            dataEntityPermissions = new XElement("DataEntityPermissions",
                new XElement("AxSecurityDataEntityPermission",
                    grant,
                    new XElement("Name", dataEntity),
                    new XElement("Fields"),
                    new XElement("Methods",
                        (dataEntityMethods ?? [])
                            .Where(m => !string.IsNullOrWhiteSpace(m))
                            .Select(m => m.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Select(m => EntityMethodGrants.MethodPermission(m)))));
        }

        return new XDocument(
            new XElement("AxSecurityPrivilege",
                new XElement("Name", name),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                dataEntityPermissions,
                new XElement("EntryPoints",
                    string.IsNullOrEmpty(entryPointName) ? null :
                    ServiceOperationSecurity.IsServiceOperation(entryPointKind) && !string.IsNullOrWhiteSpace(entryPointMethod)
                        // Without an object of its own, the entry point name is the service, and the
                        // reference takes the operation's name as shipped privileges do.
                        ? ServiceOperationSecurity.EntryPoint(
                            entryPointObject is null ? entryPointMethod!.Trim() : entryPointName!,
                            entryPointObject ?? entryPointName!, entryPointMethod!, access)
                        : new XElement("AxSecurityEntryPointReference",
                        new XElement("Name", entryPointName),
                        SecurityGrant(access),
                        new XElement("ObjectName", entryPointObject ?? entryPointName),
                        new XElement("ObjectType", entryPointKind ?? "MenuItemDisplay")))));
    }

    /// <summary>
    /// The <c>&lt;Grant&gt;</c> block for an access level, as an <c>AccessGrant</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no <c>AccessLevel</c> member anywhere in the security model — access is six
    /// independent permissions (<c>Correct</c>, <c>Create</c>, <c>Delete</c>, <c>Invoke</c>,
    /// <c>Read</c>, <c>Update</c>), each Allow, Deny or unset. Writing
    /// <c>&lt;AccessLevel&gt;Update&lt;/AccessLevel&gt;</c> produced a privilege that granted
    /// nothing at all: the element was discarded on read and the entry point came back with an
    /// empty grant, which is indistinguishable from a deliberate no-access privilege.
    /// </para>
    /// <para>
    /// The levels are cumulative, which is how shipped privileges use them — of ~760 sampled
    /// entry points, every grant is one of these five shapes.
    /// </para>
    /// </remarks>
    internal static XElement SecurityGrant(string? access)
    {
        var allow = (access ?? "Read").Trim().ToLowerInvariant() switch
        {
            "delete" or "full" or "maintain" => new[] { "Correct", "Create", "Delete", "Read", "Update" },
            "invoke"                         => new[] { "Invoke" },
            "create"                         => new[] { "Create", "Read", "Update" },
            "correct"                        => new[] { "Correct", "Read", "Update" },
            "update" or "edit"               => new[] { "Read", "Update" },
            _                                => new[] { "Read" },
        };

        // Contract order — Correct, Create, Delete, Invoke, Read, Update — which is what the
        // array literals above already follow.
        return new XElement("Grant", allow.Select(p => new XElement(p, "Allow")));
    }

    /// <summary>
    /// A reference from a duty/role to another security object.
    /// </summary>
    /// <param name="Name">The referenced object.</param>
    /// <param name="Enabled">
    /// Whether the reference is live. <c>AxSecurity*Reference</c> carries an <c>Enabled</c> of
    /// its own, which is how a shipped role keeps a duty listed but switched off — omitted here
    /// unless asked for, because the AOT default is enabled and writing it everywhere makes
    /// every generated file differ from the shipped ones for no reason.
    /// </param>
    public sealed record SecurityReferenceSpec(string Name, bool? Enabled = null);

    /// <summary>A single property override carried by a duty/role extension.</summary>
    public sealed record PropertyModificationSpec(string Name, string Value);

    private static XElement SecurityReference(string itemType, SecurityReferenceSpec spec)
        => new(itemType,
            // Contract order for AxSecurity*Reference is Enabled, Name, Tags — a reference that
            // lists Name first loses its Enabled on read.
            spec.Enabled is null ? null : new XElement("Enabled", spec.Enabled.Value ? "Yes" : "No"),
            new XElement("Name", spec.Name));

    private static List<XElement> SecurityReferences(string itemType, IEnumerable<SecurityReferenceSpec>? specs)
        => (specs ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => SecurityReference(itemType, s))
            .ToList();

    private static XElement? PropertyModifications(IEnumerable<PropertyModificationSpec>? mods)
    {
        var items = (mods ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .Select(m => new XElement("AxPropertyModification",
                new XElement("Name", m.Name),
                new XElement("Value", m.Value)))
            .ToList();
        return new XElement("PropertyModifications", items);
    }

    /// <summary>Scaffolds an <c>AxSecurityDuty</c> grouping given privileges.</summary>
    /// <remarks>
    /// Issue #162: a duty is more than a list of privileges. <c>Description</c> is what the
    /// security-configuration UI shows an administrator, <c>Enabled</c> is how a duty ships
    /// switched off, and <c>ContextString</c> is the string the role-assignment rules match on.
    /// All three are members of <c>AxSecurityDuty</c> and none of them could be generated.
    /// </remarks>
    public static XDocument Duty(
        string name,
        IEnumerable<string> privileges,
        string? label = null,
        string? description = null,
        bool? enabled = null,
        string? contextString = null,
        IEnumerable<SecurityReferenceSpec>? privilegeRefs = null)
    {
        var refs = privilegeRefs is not null
            ? SecurityReferences("AxSecurityPrivilegeReference", privilegeRefs)
            : SecurityReferences("AxSecurityPrivilegeReference",
                (privileges ?? []).Select(p => new SecurityReferenceSpec(p)));

        return new XDocument(
            new XElement("AxSecurityDuty",
                new XElement("Name", name),
                string.IsNullOrEmpty(contextString) ? null : new XElement("ContextString", contextString),
                string.IsNullOrEmpty(description) ? null : new XElement("Description", description),
                enabled is null ? null : new XElement("Enabled", enabled.Value ? "Yes" : "No"),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                // AxSecurityDuty's collection is Privileges; "PrivilegeReferences" (the item
                // type's name, near enough to look right) is not a member, so every privilege
                // listed here was discarded when the AOT read the duty back.
                new XElement("Privileges", refs)));
    }

    /// <summary>
    /// Scaffolds an <c>AxSecurityRole</c> that aggregates duties and/or
    /// privileges. D365FO best practice is to prefer duties, but a role may
    /// reference privileges directly for narrow use-cases.
    /// </summary>
    /// <remarks>
    /// Issue #162. Beyond the two reference lists, <c>AxSecurityRole</c> carries
    /// <c>SubRoles</c> — role composition, which is how the shipped roles are actually built —
    /// plus <c>ContextString</c>, <c>Enabled</c> and <c>CanBeDeletedFromUI</c>. A role that can
    /// only list duties and privileges cannot express any of that.
    /// </remarks>
    public static XDocument Role(
        string name,
        IEnumerable<string>? duties = null,
        IEnumerable<string>? privileges = null,
        string? label = null,
        string? description = null,
        IEnumerable<string>? subRoles = null,
        string? contextString = null,
        bool? enabled = null,
        bool? canBeDeletedFromUI = null)
    {
        var dutyRefs = SecurityReferences("AxSecurityDutyReference",
            (duties ?? []).Select(d => new SecurityReferenceSpec(d)));
        var privRefs = SecurityReferences("AxSecurityPrivilegeReference",
            (privileges ?? []).Select(p => new SecurityReferenceSpec(p)));
        var subRoleRefs = SecurityReferences("AxSecurityRoleReference",
            (subRoles ?? []).Select(r => new SecurityReferenceSpec(r)));

        return new XDocument(
            new XElement("AxSecurityRole",
                new XElement("Name", name),
                canBeDeletedFromUI is null ? null : new XElement("CanBeDeletedFromUI", canBeDeletedFromUI.Value ? "Yes" : "No"),
                string.IsNullOrEmpty(contextString) ? null : new XElement("ContextString", contextString),
                string.IsNullOrEmpty(description) ? null : new XElement("Description", description),
                enabled is null ? null : new XElement("Enabled", enabled.Value ? "Yes" : "No"),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                dutyRefs.Count == 0 ? null : new XElement("Duties", dutyRefs),
                privRefs.Count == 0 ? null : new XElement("Privileges", privRefs),
                subRoleRefs.Count == 0 ? null : new XElement("SubRoles", subRoleRefs)));
    }

    /// <summary>
    /// Add duty / privilege references to an existing <c>AxSecurityRole</c>
    /// document. Idempotent: duplicate refs are not appended. Returns
    /// <c>true</c> when the document was modified.
    /// </summary>
    public static bool AddToRole(
        XDocument roleDoc,
        IEnumerable<string>? duties = null,
        IEnumerable<string>? privileges = null)
    {
        ArgumentNullException.ThrowIfNull(roleDoc);
        var root = roleDoc.Root ?? throw new ArgumentException("Role document has no root.", nameof(roleDoc));
        if (root.Name.LocalName != "AxSecurityRole")
            throw new ArgumentException($"Expected <AxSecurityRole>, got <{root.Name.LocalName}>.", nameof(roleDoc));

        var changed = false;
        changed |= AppendRefs(root, "Duties", "AxSecurityDutyReference", duties);
        changed |= AppendRefs(root, "Privileges", "AxSecurityPrivilegeReference", privileges);
        return changed;
    }

    /// <summary>
    /// Scaffolds an <c>AxReport</c>: one <c>AxReportDataSet</c> per data provider and an
    /// auto-design with a table data region over each.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is modelled on what an AOS actually holds, not on RDL. The previous version emitted
    /// <c>&lt;Datasets&gt;</c> (the member is <c>DataSets</c>), <c>&lt;ReportParameters&gt;</c>
    /// (parameters live in <c>DefaultParameterGroup</c>), and a hand-rolled
    /// <c>AxReportTablix</c>/<c>TablixBody</c> tree — none of which are AOT types. Every one of
    /// those elements was discarded on read, so the report loaded with no datasets and no
    /// design at all while the file looked complete.
    /// </para>
    /// <para>
    /// Designs come in two kinds. <c>AxReportAutoDesign</c> describes the layout in AOT terms
    /// and is what this emits; <c>AxReportPrecisionDesign</c> carries a full RDL document as an
    /// escaped string in its <c>Text</c> member. Precision is the more common of the two in
    /// shipped code, but generating a correct RDL 2016 body is a separate problem from
    /// generating correct AOT, and a wrong one is far harder to detect — so it is left to the
    /// designer rather than guessed at here.
    /// </para>
    /// </remarks>
    public static XDocument Report(ReportSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var datasets = spec.EffectiveDatasets;

        var dataSetsEl = new XElement("DataSets", datasets.Select(BuildDataSet));

        // Parameters hang off the report's default group, not off the report — and the
        // group itself is not optional. Without it the metadata validator reports
        // "Report default parameter group is not found" plus one error per missing
        // framework parameter; a report generated without `--parameter` had neither.
        var parameterGroupEl = new XElement("DefaultParameterGroup",
            new XElement("Name", "Parameters"),
            new XElement("ReportParameterBases",
                FrameworkParameters().Concat(
                    (spec.Parameters ?? []).Select(p => new XElement("AxReportParameterBase",
                        new XAttribute(Xsi + "type", "AxReportParameter"),
                        new XElement("Name",       p.Name),
                        new XElement("AllowBlank", p.AllowBlank ? "true" : "false"),
                        new XElement("DataType",   ReportDataType(p.DataType)),
                        p.Prompt ? null : new XElement("UserVisibility", "Hidden"))))));

        var designEl = new XElement("Designs",
            new XElement("AxReportDesign",
                new XAttribute(Xsi + "type", "AxReportAutoDesign"),
                new XElement("Name", "AutoDesign"),
                new XElement("LayoutTemplate", "ReportLayoutStyleTemplate"),
                string.IsNullOrEmpty(spec.Caption)
                    ? null
                    : new XElement("Title", spec.Caption),
                string.IsNullOrEmpty(spec.Caption)
                    ? null
                    : new XElement("TitleOverridden", "true"),
                new XElement("DataRegions",
                    datasets.Select((ds, i) => BuildTableDataRegion(ds, i))),
                // Page geometry, in contract order after DataRegions. Without it the
                // design's height and width are zero and the metadata validator refuses
                // the report: "Invalid page size. The page height and the page width
                // cannot be less than or equal to 0." Values are portrait Letter with
                // half-inch margins — what every shipped auto design carries.
                ReportSize("InteractiveSize"),
                new XElement("Margin",
                    new XElement("Name", "Margin"),
                    new XElement("Bottom", PageMargin),
                    new XElement("Left", PageMargin),
                    new XElement("Right", PageMargin),
                    new XElement("Top", PageMargin)),
                ReportSize("PageSize")));

        return new XDocument(
            new XElement("AxReport",
                new XElement("Name", spec.Name),
                new XElement("DataMethods"),
                dataSetsEl,
                parameterGroupEl,
                designEl));
    }

    private const string PageHeight = "11in";
    private const string PageWidth = "8.5in";
    private const string PageMargin = ".5in";

    /// <summary>
    /// One <c>AxReportSize</c>-valued member of the design (<c>PageSize</c>,
    /// <c>InteractiveSize</c>) — the element is named after the member, not the type.
    /// </summary>
    private static XElement ReportSize(string member) =>
        new(member,
            new XElement("Name", member),
            new XElement("Height", PageHeight),
            new XElement("Width", PageWidth));

    /// <summary>
    /// The framework parameters the SSRS runtime injects into every report. Their
    /// absence is an error per parameter, not a warning: the metadata validator says
    /// "The report &lt;name&gt; does not have the mandatory framework parameter
    /// AX_PartitionKey" and so on for five of them.
    /// </summary>
    /// <remarks>
    /// Names, order and per-parameter flags are copied from a shipped auto-design
    /// report (<c>QMSDispBatchProdReport</c>); <c>AX_CompanyName</c> genuinely does
    /// carry neither <c>AllowBlank</c> nor <c>Nullable</c> there, and none of them
    /// carries a <c>DataType</c>.
    /// </remarks>
    private static IEnumerable<XElement> FrameworkParameters()
    {
        string[] nullable = ["AX_PartitionKey", "AX_UserContext", "AX_RenderingCulture", "AX_ReportContext"];

        foreach (var name in (string[])["AX_PartitionKey", "AX_CompanyName", "AX_UserContext", "AX_RenderingCulture", "AX_ReportContext"])
        {
            yield return new XElement("AxReportParameterBase",
                new XAttribute(Xsi + "type", "AxReportParameter"),
                new XElement("Name", name),
                nullable.Contains(name) ? new XElement("AllowBlank", "true") : null,
                nullable.Contains(name) ? new XElement("Nullable", "true") : null,
                new XElement("UserVisibility", "Hidden"),
                new XElement("DefaultValue"),
                new XElement("Values"));
        }
    }

    /// <summary>
    /// One <c>AxReportDataSet</c> bound to a report data provider.
    /// </summary>
    /// <remarks>
    /// A DP-backed dataset is not described by naming the class — the binding is the
    /// pseudo-query <c>SELECT * FROM &lt;DpClass&gt;.&lt;TmpTable&gt;</c> in <c>Query</c>, with
    /// <c>DataSourceType</c> saying how to read it. That is the form every shipped
    /// DP-backed report uses.
    /// </remarks>
    private static XElement BuildDataSet(ReportDatasetSpec ds)
    {
        var tmpTable = ds.DpClass + "Tmp";

        return new XElement("AxReportDataSet",
            new XElement("Name",           ds.Name),
            new XElement("DataSourceType", "ReportDataProvider"),
            new XElement("DynamicFilters", "true"),
            new XElement("Query",          $"SELECT * FROM {ds.DpClass}.{tmpTable}"),
            new XElement("FieldGroups"),
            new XElement("Fields",
                (ds.Fields ?? []).Select(f => BuildDataSetField(f, tmpTable))),
            new XElement("Parameters"));
    }

    /// <summary>
    /// One <c>AxReportDataSetField</c>. <paramref name="field"/> may carry an explicit type as
    /// <c>Name:XppType</c>; without one the field is typed as a string, which is the safe
    /// default for display but is worth correcting when the temp table says otherwise.
    /// </summary>
    private static XElement BuildDataSetField(string field, string tmpTable)
    {
        var (name, xppType) = SplitTyped(field);

        return new XElement("AxReportDataSetField",
            new XElement("Name",        name),
            // The alias is positional: <table>.<ordinal>.<field>, and the designer relies on it.
            new XElement("Alias",       $"{tmpTable}.1.{name}"),
            new XElement("DataType",    ReportDataType(xppType)),
            new XElement("UserDefined", "false"));
    }

    private static XElement BuildTableDataRegion(ReportDatasetSpec ds, int index)
    {
        var fields = ds.Fields ?? [];

        return new XElement("AxReportDataRegion",
            new XAttribute(Xsi + "type", "AxReportTable"),
            new XElement("Name",    index == 0 ? "Table" : $"Table{index + 1}"),
            new XElement("DataSet", ds.Name),
            new XElement("Title",   ds.Name),
            new XElement("Filters"),
            new XElement("RepeatHeaderOnEachPage", "true"),
            new XElement("StyleTemplate",          "TableStyleTemplate"),
            new XElement("Data",
                new XElement("Name", "Data"),
                new XElement("DetailData",
                    fields.Select(f =>
                    {
                        var (name, _) = SplitTyped(f);
                        return new XElement("AxReportItem",
                            new XAttribute(Xsi + "type", "AxReportTableDetailData"),
                            new XElement("Name",       name),
                            new XElement("Caption",    name),
                            new XElement("Expression", $"=Fields!{name}.Value"));
                    }))),
            new XElement("Groupings"),
            new XElement("Sorting"));
    }

    /// <summary>Splits <c>Name:Type</c>, tolerating a bare name.</summary>
    private static (string Name, string? Type) SplitTyped(string raw)
    {
        var parts = raw.Split(':', 2);
        return parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
            ? (parts[0].Trim(), parts[1].Trim())
            : (raw.Trim(), null);
    }

    /// <summary>
    /// The TempDB table a report's data provider fills and its dataset selects from.
    /// </summary>
    /// <remarks>
    /// Every report generated before this referenced <c>&lt;DpClass&gt;Tmp</c> from the DP's
    /// declaration, its getter and its dataset query, and nothing created it — the model did not
    /// compile until someone noticed and wrote the table by hand.
    /// </remarks>
    public static XDocument ReportTmpTable(ReportDatasetSpec dataset, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(dataset);

        var fields = (dataset.Fields ?? [])
            .Select(f =>
            {
                var (name, xppType) = SplitTyped(f);
                return new TableFieldSpec(name, TableFieldEdt(xppType), null, Mandatory: false);
            })
            .ToList();

        return Table(
            dataset.DpClass + "Tmp",
            label,
            fields,
            TablePattern.None,
            TableStorage.TempDB,
            // Named here: without a pattern the scaffold no longer derives a key by itself.
            primaryKeyFields: fields.Take(1).Select(f => f.Name));
    }

    /// <summary>An EDT that carries the X++ type a report field was declared with.</summary>
    private static string TableFieldEdt(string? xppType) => (xppType ?? string.Empty).ToLowerInvariant() switch
    {
        "int" or "integer" or "int32" => "Integer",
        "int64" or "long"             => "Int64",
        "real" or "decimal"           => "Amount",
        "date"                        => "TransDate",
        "datetime" or "utcdatetime"   => "TransDateTime",
        "boolean" or "bool" or "noyes" => "NoYesId",
        "guid"                        => "GUID",
        _                             => "Description255",
    };

    /// <summary>
    /// The <c>SrsReportRunController</c> that launches the report, which is what an output menu
    /// item points at when the report needs code to run before it (parameter defaults, caller
    /// context, a chosen design).
    /// </summary>
    public static XDocument ReportController(ReportSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var controller = spec.EffectiveController;
        var baseClass = spec.PrintMgmtController ? "SrsPrintMgmtController" : "SrsReportRunController";
        var declaration =
            XppDocComment.Class($"Runs the <c>{spec.Name}</c> report.") +
            $"public class {controller} extends {baseClass}\n" +
            "{\n" +
            "}\n";

        var main = XppDocComment.Method($"Entry point: runs the <c>{spec.Name}</c> report.",
            [("_args", "The arguments the menu item was started with.")]) + (spec.PrintMgmtController
            ? "public static void main(Args _args)\n" +
              "{\n" +
              $"    {controller} controller = new {controller}();\n" +
              "\n" +
              "    controller.parmArgs(_args);\n" +
              $"    controller.parmReportName(ssrsReportStr({spec.Name}, AutoDesign));\n" +
              "    controller.startOperation();\n" +
              "}\n"
            : "public static void main(Args _args)\n" +
              "{\n" +
              $"    {controller} controller = new {controller}();\n" +
              "\n" +
              $"    controller.parmReportName(ssrsReportStr({spec.Name}, AutoDesign));\n" +
              "    controller.parmArgs(_args);\n" +
              "    controller.startOperation();\n" +
              "}\n");

        var methods = new List<XElement>
        {
            new("Method",
                new XElement("Name", "main"),
                new XElement("Source", new XCData(main))),
        };

        if (spec.PrintMgmtController)
        {
            // SrsPrintMgmtController declares runPrintMgmt() abstract — a subclass that does
            // not implement it does not compile. initPrintMgmtReportRun() is where shipped
            // subclasses construct the PrintMgmtReportRun for their hierarchy/node/document
            // type and hand the controller to it before super(); the placeholders are the
            // ones to replace. There is NO parmPrintMgmtDocType (xppc: "does not contain a
            // definition for method 'parmPrintMgmtDocType'").
            var initPrintMgmt =
                "/// <summary>\n" +
                "/// Creates the print-management run for this document type and hands it the controller.\n" +
                "/// </summary>\n" +
                "protected void initPrintMgmtReportRun()\n" +
                "{\n" +
                "    // TODO: replace the hierarchy, node and document type with the ones this document belongs to\n" +
                "    printMgmtReportRun = PrintMgmtReportRun::construct(\n" +
                "        PrintMgmtHierarchyType::Sales,\n" +
                "        PrintMgmtNodeType::SalesTable,\n" +
                "        PrintMgmtDocumentType::SalesOrderConfirmation);\n" +
                "    printMgmtReportRun.parmReportRunController(this);\n" +
                "\n" +
                "    super();\n" +
                "}\n";
            var runPrintMgmt =
                "/// <summary>\n" +
                "/// Loads the print-management settings for the record being printed and outputs the report.\n" +
                "/// </summary>\n" +
                "protected void runPrintMgmt()\n" +
                "{\n" +
                "    // TODO: pass the query buffer, the referenced buffer and the language the settings are resolved for\n" +
                "    printMgmtReportRun.load(this.parmArgs().record(), this.parmArgs().record(), Global::currentUserLanguage());\n" +
                "\n" +
                "    this.outputReports();\n" +
                "}\n";
            methods.Add(new XElement("Method",
                new XElement("Name", "initPrintMgmtReportRun"),
                new XElement("Source", new XCData(initPrintMgmt))));
            methods.Add(new XElement("Method",
                new XElement("Name", "runPrintMgmt"),
                new XElement("Source", new XCData(runPrintMgmt))));
        }

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", controller),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(declaration)),
                    new XElement("Methods", methods))));
    }

    /// <summary>
    /// Scaffolds the companion UI-builder class for a report whose dialog needs behaviour
    /// the contract attributes cannot express — a custom lookup, a field that reacts to
    /// another. Bound on the contract via <c>[SysOperationContractProcessing]</c>
    /// (see <see cref="ReportContract"/>); returns null when the spec does not ask for one.
    /// </summary>
    public static XDocument? ReportUiBuilder(ReportSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.UiBuilder) return null;

        var name = spec.UiBuilderClass;
        var exampleParm = spec.Parameters is { Count: > 0 } ? $"parm{spec.Parameters[0].Name}" : "parmMyParameter";
        var declaration =
            "/// <summary>\n" +
            $"/// UI builder for the {spec.Name} report dialog — custom lookups, dependent fields, events.\n" +
            "/// </summary>\n" +
            $"public class {name} extends SrsReportDataContractUIBuilder\n" +
            "{\n" +
            "}\n";

        var build =
            "/// <summary>\n" +
            "/// Builds the dialog and customizes its fields.\n" +
            "/// </summary>\n" +
            "public void build()\n" +
            "{\n" +
            "    super();\n" +
            "\n" +
            "    // TODO: customize dialog fields, e.g.:\n" +
            $"    // {spec.ContractClass} contract = this.dataContractObject() as {spec.ContractClass};\n" +
            $"    // DialogField df = this.bindInfo().getDialogField(contract, methodStr({spec.ContractClass}, {exampleParm}));\n" +
            $"    // df.registerOverrideMethod(methodStr(FormStringControl, lookup), methodStr({name}, myParameterLookup), this);\n" +
            "}\n";

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", name),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(declaration)),
                    new XElement("Methods",
                        new XElement("Method",
                            new XElement("Name", "build"),
                            new XElement("Source", new XCData(build)))))));
    }

    /// <summary>
    /// Maps an X++ (or plain) type name onto the CLR type name SSRS datasets are written in.
    /// Unknown and absent types become <c>System.String</c> — a string column renders, where a
    /// wrong numeric type does not.
    /// </summary>
    internal static string ReportDataType(string? xppType) => (xppType ?? string.Empty).ToLowerInvariant() switch
    {
        "int" or "integer" or "int32" or "enum"        => "System.Int32",
        "int64" or "long" or "recid"                   => "System.Int64",
        "real" or "decimal" or "amount"                => "System.Decimal",
        "date" or "datetime" or "utcdatetime"          => "System.DateTime",
        "boolean" or "bool" or "noyes"                 => "System.Boolean",
        "guid"                                         => "System.Guid",
        "container" or "bytes"                         => "System.Byte[]",
        _                                              => "System.String",
    };

    /// <summary>
    /// Scaffolds an <c>AxClass</c> implementing <c>SrsReportDataProviderBase</c>
    /// with a <c>[SRSReportDataSet]</c> getter per dataset and a
    /// <c>processReport()</c> override with a <c>QueryRun</c> skeleton.
    /// When <see cref="ReportSpec.Parameters"/> is non-empty, the declaration
    /// includes a typed cast to the companion contract. Companion: <see cref="ReportContract"/>.
    /// </summary>
    public static XDocument ReportDp(ReportSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var dp       = spec.EffectiveDpClass;
        var tmp      = spec.EffectiveTmpTable;
        var datasets = spec.EffectiveDatasets;

        // Member fields for every dataset's temp table.
        var memberDecls = string.Join("\n", datasets.Select(ds =>
            $"    {ds.DpClass + "Tmp"} {char.ToLower(ds.DpClass[0]) + ds.DpClass[1..]}Tmp;"));

        // PreProcessTempDB, not PreProcess: the scaffolded tmp table is TempDB, and that is
        // the base shipped code pairs it with (upstream measured 332 of 370 pre-processed
        // DPs; xppc accepts either pairing, so the compiler is no guard here).
        var dpBase = spec.PreProcess ? "SrsReportDataProviderPreProcessTempDB" : "SrsReportDataProviderBase";
        // The contract is bound with SRSReportParameterAttribute(classStr(...)) — the shape
        // every shipped DP uses (AssetCardDP, AgreementFollowUpDP, …). There is no
        // SRSReportDataContract attribute: xppc rejects the name outright ("denotes a class
        // that is not derived from the 'SysAttribute' class"). It is emitted only when
        // ReportContract() actually produces a contract, or the DP would name a class that
        // was never generated.
        var contractAttribute = spec.Parameters is { Count: > 0 }
            ? $"[SRSReportParameterAttribute(classStr({spec.ContractClass}))]\n"
            : string.Empty;
        var declaration =
            XppDocComment.Class($"Supplies the data of the <c>{spec.Name}</c> report.") +
            contractAttribute +
            $"class {dp} extends {dpBase}\n" +
            "{\n" +
            memberDecls + "\n" +
            "}\n";

        // Build one getter method per dataset.
        var getterMethods = datasets.Select((ds, i) =>
        {
            var dsTmp    = ds.DpClass + "Tmp";
            var dsField  = char.ToLower(ds.DpClass[0]) + ds.DpClass[1..] + "Tmp";
            var dsGetter = "get" + dsTmp;
            var src =
                XppDocComment.Method($"Supplies the rows of the <c>{ds.Name}</c> dataset to the report.",
                    returns: $"The <c>{dsTmp}</c> buffer filled by <c>processReport</c>.") +
                $"[SRSReportDataSet(\"{ds.Name}\")]\n" +
                $"public {dsTmp} {dsGetter}()\n" +
                "{\n" +
                $"    select {dsField};\n" +
                $"    return {dsField};\n" +
                "}\n";
            return new XElement("Method",
                new XElement("Name",   dsGetter),
                new XElement("Source", new XCData(src)));
        }).ToList();

        // processReport — contract cast only when parameters are defined.
        var contractLine = spec.Parameters is { Count: > 0 }
            ? $"\n    {spec.ContractClass} contract = this.parmDataContract() as {spec.ContractClass};\n"
            : "\n";

        var processReportSrc =
            XppDocComment.Method("Fills the temporary table(s) the report reads from.") +
            "public void processReport()\n" +
            "{\n" +
            contractLine +
            "    QueryRun qr = new QueryRun(this.parmQuery());\n" +
            "\n" +
            "    ttsbegin;\n" +
            "    while (qr.next())\n" +
            "    {\n" +
            "        // Retrieve the primary source buffer:\n" +
            "        // MyTable src = qr.get(tableNum(MyTable));\n" +
            "\n" +
            "        // Populate the staging table and insert:\n" +
            // char.ToLower, not `| 0x20`: the bitwise form promotes the char to int, so the
            // comment rendered as "99onFooTmp.insert();" instead of "conFooTmp.insert();".
            "        // " + char.ToLower(datasets[0].DpClass[0]) + datasets[0].DpClass[1..] + "Tmp.Field1 = src.Field1;\n" +
            "        // " + char.ToLower(datasets[0].DpClass[0]) + datasets[0].DpClass[1..] + "Tmp.insert();\n" +
            "    }\n" +
            "    ttscommit;\n" +
            "}\n";

        getterMethods.Add(new XElement("Method",
            new XElement("Name",   "processReport"),
            new XElement("Source", new XCData(processReportSrc))));

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name",    dp),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(declaration)),
                    new XElement("Methods", getterMethods))));
    }

    /// <summary>
    /// Scaffolds the companion <c>[DataContract]</c> class for
    /// <see cref="ReportDp"/>. Emits one <c>parm*()</c> accessor per entry in
    /// <see cref="ReportSpec.Parameters"/>. Returns <see langword="null"/> when the
    /// spec has no parameters (no contract class needed).
    /// </summary>
    public static XDocument? ReportContract(ReportSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Parameters is not { Count: > 0 }) return null;

        var contractName = spec.ContractClass;

        // Map SSRS DataType to X++ primitive.
        static string XppType(string dt) => dt switch
        {
            "Integer"              => "int",
            "DateTime"             => "utcDateTime",
            "Boolean"              => "boolean",
            "Decimal" or "Float"   => "real",
            _                      => "str",
        };

        var memberDecls = string.Join("\n",
            spec.Parameters.Select(p => $"    {XppType(p.DataType)} {char.ToLower(p.Name[0])}{p.Name[1..]};"));

        // With a UI builder the contract binds it via SysOperationContractProcessing —
        // the framework instantiates the builder from this attribute; nothing else wires it.
        var contractAttributes = spec.UiBuilder
            ? "[\n    DataContractAttribute,\n    SysOperationContractProcessing(classStr(" + spec.UiBuilderClass + "))\n]\n"
            : "[DataContractAttribute]\n";
        var declaration =
            XppDocComment.Class($"The parameters of the <c>{spec.Name}</c> report.") +
            contractAttributes +
            // Shipped report contracts (AgreementConfirmationRDPContract,
            // JmgWorkPlannerEmployeeRDPContract, …) extend nothing — the DataContract
            // attribute is the whole contract. "extends SrsReportDataContractBase" named a
            // class that is in no model, and xppc failed the file outright.
            $"public class {contractName}\n" +
            "{\n" +
            memberDecls + "\n" +
            "}\n";

        var parmMethods = spec.Parameters.Select(p =>
        {
            var member  = char.ToLower(p.Name[0]) + p.Name[1..];
            var xppType = XppType(p.DataType);
            var src =
                XppDocComment.Parm(member) +
                $"[DataMemberAttribute('{p.Name}')]\n" +
                $"public {xppType} parm{p.Name}({xppType} _{member} = {member})\n" +
                "{\n" +
                $"    {member} = _{member};\n" +
                $"    return {member};\n" +
                "}\n";
            return new XElement("Method",
                new XElement("Name",   $"parm{p.Name}"),
                new XElement("Source", new XCData(src)));
        }).ToList();

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name",    contractName),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(declaration)),
                    new XElement("Methods", parmMethods))));
    }

    /// <summary>
    /// Scaffolds an <c>AxEdt</c>. When neither <paramref name="extends"/> nor
    /// <paramref name="baseType"/> is supplied the EDT is created without an extends
    /// clause, which is valid for root EDTs. When <paramref name="baseType"/> is
    /// supplied without <paramref name="extends"/>, a sensible standard parent is
    /// inferred (e.g. <c>String → Name</c>, <c>Int → Integer</c>).
    /// For Enum-type EDTs, supply <paramref name="enumType"/> with the backing X++ enum
    /// name (e.g. <c>NoYes</c>). When omitted, the value is inferred from
    /// <paramref name="extends"/> (e.g. <c>NoYesId -> NoYes</c>). If neither
    /// <paramref name="enumType"/> nor <paramref name="extends"/> is supplied,
    /// no <c>EnumType</c> element is emitted.
    /// </summary>
    public static XDocument Edt(
        string name,
        string? extends = null,
        string? baseType = null,
        int? stringSize = null,
        string? label = null,
        string? enumType = null)
    {
        var effectiveExtends = extends;
        if (string.IsNullOrEmpty(effectiveExtends) && !string.IsNullOrEmpty(baseType))
        {
            effectiveExtends = null; // Root EDTs stay root-level unless --extends is explicit.
        }

        // D365FO's DataContractSerializer uses the i:type attribute to indicate the concrete
        // type (e.g. AxEdtString). Derive the concrete type suffix from --base-type; when only
        // --extends is given, apply a heuristic over well-known system EDTs so common cases
        // work without flags.
        var concreteTypeSuffix = !string.IsNullOrEmpty(baseType)
            ? baseType.ToLowerInvariant() switch
            {
                "int" or "integer"          => "Int",
                "int64"                     => "Int64",
                "real"                      => "Real",
                "date"                      => "Date",
                "utcdatetime" or "datetime" => "UtcDateTime",
                "boolean" or "bool"         => "Enum",
                "time"                      => "Time",
                "guid"                      => "Guid",
                "container"                 => "Container",
                "enum"                      => "Enum",
                _                           => "String",
            }
            : InferConcreteTypeSuffixFromExtends(effectiveExtends);

        // D365FO's metadata reader requires the XMLSchema-instance namespace declaration on
        // the root element (Visual Studio emits it on every AxEdt* file). The i:type
        // attribute specifies the concrete type (e.g. AxEdtString).
        // Element order matters: Name/Extends/Label/StringSize first, then collection
        // elements, then EnumType (when present) to match VS metadata shape.
        // For Enum-type EDTs the backing X++ enum name is required (<EnumType> element).
        // Resolve in this order:
        //   1) explicit --enum-type
        //   2) infer from --extends (NoYesId -> NoYes, otherwise use extends as enum name)
        //   3) no value when neither is supplied
        var effectiveEnumType = concreteTypeSuffix == "Enum"
            ? (!string.IsNullOrEmpty(enumType)
                ? enumType
                : (!string.IsNullOrEmpty(effectiveExtends)
                    ? InferEnumTypeFromExtends(effectiveExtends)
                    : (string.Equals(baseType, "Boolean", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(baseType, "Bool", StringComparison.OrdinalIgnoreCase)
                        ? "NoYes"
                        : null)))
            : null;

        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var root = new XElement("AxEdt",
            new XAttribute(XNamespace.Xmlns + "i", xsi.NamespaceName),
            new XAttribute(XName.Get("type", xsi.NamespaceName), $"AxEdt{concreteTypeSuffix}"),
            new XElement("Name", name),
            string.IsNullOrEmpty(effectiveExtends) ? null : new XElement("Extends", effectiveExtends),
            string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
            stringSize.HasValue ? new XElement("StringSize", stringSize.Value.ToString()) : null,
            concreteTypeSuffix == "String" ? null : new XElement("ArrayElements"),
            concreteTypeSuffix == "String" ? null : new XElement("Relations"),
            concreteTypeSuffix == "String" ? null : new XElement("TableReferences"),
            string.IsNullOrEmpty(effectiveEnumType) ? null : new XElement("EnumType", effectiveEnumType));
        return new XDocument(root);
    }

    /// <summary>
    /// Infers the backing X++ enum name from a well-known system EDT name used as Extends.
    /// For unknown names, returns null to avoid guessing an invalid enum name.
    /// </summary>
    private static string? InferEnumTypeFromExtends(string? extends) =>
        extends?.ToLowerInvariant() switch
        {
            "noyesid" or "noyes"   => "NoYes",
            "boolean"              => "NoYes",
            _                      => null,
        };

    /// <summary>
    /// Resolve the concrete <c>AxTableField{Suffix}</c> discriminator for a
    /// field's EDT. Prefers the index-backed base type; falls back to a
    /// heuristic over well-known system EDTs (defaulting to <c>String</c>).
    /// </summary>
    private static string TableFieldConcreteSuffix(string edtName, Func<string, string?>? resolver)
        => ConcreteFieldSuffix(edtName, resolver);

    /// <summary>
    /// Resolve the concrete field-subtype suffix (<c>String</c>, <c>Int64</c>, …) for an
    /// EDT. Shared by every polymorphic AOT field family that uses the same suffix
    /// vocabulary — <c>AxTableField*</c>, <c>AxMapField*</c> — so a map field and a table
    /// field on the same EDT can never disagree about its primitive type. Prefers the
    /// index-backed base type; falls back to a heuristic over well-known system EDT names.
    /// </summary>
    internal static string ConcreteFieldSuffix(string edtName, Func<string, string?>? resolver)
    {
        var baseType = resolver?.Invoke(edtName);
        var fromIndex = SuffixFromBaseType(baseType);
        if (fromIndex is not null) return fromIndex;
        return InferConcreteTypeSuffixFromExtends(edtName);
    }

    /// <summary>
    /// True when <paramref name="typeName"/> is a base enum rather than an EDT — the resolver
    /// answered <see cref="FieldTypeResolver.BaseEnum"/>. Such a field carries
    /// <c>&lt;EnumType&gt;</c> and no <c>&lt;ExtendedDataType&gt;</c>.
    /// </summary>
    internal static bool IsBaseEnum(string typeName, Func<string, string?>? resolver)
        => string.Equals(resolver?.Invoke(typeName), FieldTypeResolver.BaseEnum, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The suffix the name heuristic picks for a type the index cannot resolve. The last
    /// resort only: <see cref="FieldTypeResolver.Warning"/> reports every use of it.
    /// </summary>
    internal static string HeuristicFieldSuffix(string typeName) => InferConcreteTypeSuffixFromExtends(typeName);

    /// <summary>
    /// Map an EDT primitive base type (as stored in the index — the concrete
    /// <c>AxEdt*</c> root element name minus the prefix) to the matching
    /// <c>AxTableField</c> subtype suffix. Returns null for unknown/empty input
    /// so the caller can fall back to the name heuristic.
    /// </summary>
    private static string? SuffixFromBaseType(string? baseType) =>
        string.IsNullOrWhiteSpace(baseType)
            ? null
            : baseType.ToLowerInvariant() switch
            {
                "string"              => "String",
                "int" or "integer"    => "Int",
                "int64"               => "Int64",
                "real"                => "Real",
                "date"                => "Date",
                "time"                => "Time",
                "utcdatetime"         => "UtcDateTime",
                "enum"                => "Enum",
                "baseenum"            => "Enum",
                "guid"                => "Guid",
                "container"           => "Container",
                _                     => null,
            };

    private static string InferConcreteTypeSuffixFromExtends(string? extends)
    {
        var e = (Knowledge.KernelEdts.BaseType(extends) ?? extends)?.ToLowerInvariant();
        if (string.IsNullOrEmpty(e)) return "String";
        var exact = e switch
        {
            "integer" or "int"                                      => "Int",
            "int64" or "recid" or "refrecid"                         => "Int64",
            "amount" or "amountmst" or "qty" or "weight" or "real"  => "Real",
            "date" or "transdate"                                   => "Date",
            "utcdatetime" or "transdatetime"                        => "UtcDateTime",
            "noyes" or "noyesid" or "boolean"                       => "Enum",
            "timeofday" or "time"                                   => "Time",
            "guid" or "sysguid"                                      => "Guid",
            "container"                                              => "Container",
            _                                                        => null,
        };
        if (exact is not null) return exact;
        // Name-shape fallback for unindexed custom EDTs. Any *DateTime* name is
        // a utcDateTime EDT — an exclusion-based variant of this check upstream
        // mistyped exactly "TransDateTime" (contains both markers) as String.
        if (e.Contains("datetime")) return "UtcDateTime";
        if (e.EndsWith("date")) return "Date";
        return "String";
    }

    /// <summary>
    /// The one enum value xppc refuses: "Value '255' is reserved and cannot be used". 254 and 256
    /// and higher compile.
    /// </summary>
    public const int ReservedEnumValue = 255;

    /// <summary>Scaffolds an <c>AxEnum</c> with optional values.</summary>
    public static XDocument Enum(
        string name,
        IEnumerable<EnumValueSpec>? values = null,
        bool isExtensible = true,
        string? label = null)
    {
        var enumVals = (values ?? Enumerable.Empty<EnumValueSpec>()).ToList();

        var valEls = enumVals.Select(v =>
        {
            var el = new XElement("AxEnumValue",
                new XElement("Name", v.Name),
                new XElement("Value", v.IntValue.ToString()));
            if (!string.IsNullOrEmpty(v.Label))
                el.Add(new XElement("Label", v.Label));
            return el;
        });

        // D365FO's metadata reader requires the XMLSchema-instance namespace declaration on
        // the root element (it is emitted by Visual Studio on every AxEnum file). IsExtensible
        // is a CLR bool, so the DataContractSerializer expects "true"/"false" — the NoYes-style
        // "Yes"/"No" written previously produced an invalid file VS refused to read.
        // VS's build-time validation additionally rejects IsExtensible=true unless
        // UseEnumValue is explicitly "No" ("UseEnumValue property must be set to 'No' when
        // the IsExtensible property is 'True'."). UseEnumValue is itself a NoYes-style enum
        // property (unlike IsExtensible), so it takes "Yes"/"No", not "true"/"false".
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        return new XDocument(
            new XElement("AxEnum",
                new XAttribute(XNamespace.Xmlns + "i", xsi.NamespaceName),
                new XElement("Name", name),
                string.IsNullOrEmpty(label) ? null : new XElement("Label", label),
                new XElement("IsExtensible", isExtensible ? "true" : "false"),
                isExtensible ? new XElement("UseEnumValue", "No") : null,
                enumVals.Count > 0 ? new XElement("EnumValues", valEls) : null));
    }

    private static bool AppendRefs(XElement root, string containerName, string itemName, IEnumerable<string>? values)
    {
        var items = (values ?? Enumerable.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        if (items.Count == 0) return false;

        var container = root.Element(containerName);
        if (container is null)
        {
            container = new XElement(containerName);
            root.Add(container);
        }

        var existing = new HashSet<string>(
            container.Elements(itemName).Select(e => e.Element("Name")?.Value ?? "")
                     .Where(n => !string.IsNullOrEmpty(n)),
            StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var v in items)
        {
            if (existing.Add(v))
            {
                container.Add(new XElement(itemName, new XElement("Name", v)));
                changed = true;
            }
        }
        return changed;
    }
}

public sealed record EntityFieldSpec(string Name, string? DataField, bool IsMandatory);

/// <summary>One field-to-field constraint of a data-entity relation.</summary>
public sealed record EntityRelationConstraintSpec(string Field, string RelatedField);

/// <summary>
/// A relation from a data entity to another entity (issue #162).
/// </summary>
/// <param name="Name">Relation name — conventionally the related entity's role.</param>
/// <param name="RelatedDataEntity">The entity on the other end.</param>
/// <param name="Constraints">Field pairs that join the two.</param>
/// <param name="Cardinality">
/// This entity's side: ExactlyOne | NotSpecified | OneMore | ZeroMore | ZeroOne.
/// </param>
/// <param name="RelatedCardinality">The other side: ExactlyOne | NotSpecified | ZeroOne.</param>
/// <param name="RelationshipType">
/// Aggregation | Association | Composition | Link | NotSpecified | Specialization.
/// </param>
/// <param name="Role">Role name on this side; <paramref name="RelatedRole"/> is the other.</param>
/// <param name="RelatedRole">Role name on the related entity's side, emitted as <c>RelatedDataEntityRole</c>.</param>
public sealed record EntityRelationSpec(
    string Name,
    string RelatedDataEntity,
    IReadOnlyList<EntityRelationConstraintSpec> Constraints,
    string? Cardinality = null,
    string? RelatedCardinality = null,
    string? RelationshipType = null,
    string? Role = null,
    string? RelatedRole = null);

/// <summary>
/// A computed (unmapped) data-entity column, backed by a static X++ method that returns the
/// SQL text of its expression.
/// </summary>
public sealed record EntityComputedFieldSpec(string Name, string Method, string? Edt = null, string? Label = null);

/// <summary>One dataset within an <c>AxReport</c>, bound to a DP class.</summary>
public sealed record ReportDatasetSpec(
    string Name,
    string DpClass,
    IReadOnlyList<string>? Fields = null);

/// <summary>One SSRS report parameter exposed on the report dialog.</summary>
public sealed record ReportParameterSpec(
    string Name,
    string DataType = "String",
    bool AllowBlank = true,
    bool Prompt = true);

/// <summary>
/// Parameters for <see cref="XppScaffolder.Report"/>, <see cref="XppScaffolder.ReportDp"/>,
/// and <see cref="XppScaffolder.ReportContract"/>.
/// Derived effective names are computed by the <c>Effective*</c> properties when the caller
/// does not supply an explicit override.
/// </summary>
public sealed record ReportSpec(
    string Name,
    string? DpClass = null,
    string? TmpTable = null,
    string? DatasetName = null,
    string? Caption = null,
    IReadOnlyList<ReportDatasetSpec>? Datasets = null,
    IReadOnlyList<string>? Fields = null,
    IReadOnlyList<ReportParameterSpec>? Parameters = null)
{
    public string EffectiveDpClass  => string.IsNullOrWhiteSpace(DpClass)     ? Name + "DP"  : DpClass!;
    public string EffectiveTmpTable => string.IsNullOrWhiteSpace(TmpTable)    ? Name + "Tmp" : TmpTable!;
    public string EffectiveDataset  => string.IsNullOrWhiteSpace(DatasetName) ? Name + "DS"  : DatasetName!;

    /// <summary>
    /// Effective dataset list: either caller-supplied multi-dataset list, or the single
    /// primary dataset derived from <see cref="EffectiveDataset"/> / <see cref="EffectiveDpClass"/>.
    /// </summary>
    public IReadOnlyList<ReportDatasetSpec> EffectiveDatasets =>
        (Datasets is { Count: > 0 })
            ? Datasets
            : [new ReportDatasetSpec(EffectiveDataset, EffectiveDpClass, Fields)];

    /// <summary>Name of the companion DataContract class.</summary>
    public string ContractClass => EffectiveDpClass + "Contract";

    /// <summary>Name of the controller class that launches the report.</summary>
    public string EffectiveController => Name + "Controller";

    /// <summary>
    /// When true, the DP extends <c>SrsReportDataProviderPreProcessTempDB</c>: rows are
    /// written to the TempDB table BEFORE SSRS renders, so the report session reads a
    /// finished set — the route for heavy computations and multi-dataset consistency.
    /// PreProcessTempDB, not PreProcess: the scaffolded tmp table is TempDB, and that is
    /// the base shipped code pairs it with (upstream measured 332 of 370 pre-processed
    /// DPs; xppc accepts either, so the compiler is no guard here).
    /// </summary>
    public bool PreProcess { get; init; }

    /// <summary>
    /// When true, the controller extends <c>SrsPrintMgmtController</c> and implements the
    /// abstract <c>runPrintMgmt()</c> plus <c>initPrintMgmtReportRun()</c> — the shape every
    /// shipped direct subclass uses. There is no <c>parmPrintMgmtDocType</c> on the
    /// controller (xppc-verified upstream); the document type is fixed in
    /// <c>initPrintMgmtReportRun()</c>.
    /// </summary>
    public bool PrintMgmtController { get; init; }

    /// <summary>
    /// When true, a <c>&lt;Name&gt;UIBuilder</c> class (extends
    /// <c>SrsReportDataContractUIBuilder</c>) is emitted and bound on the contract via
    /// <c>[SysOperationContractProcessing]</c> — for custom dialog lookups and dependent
    /// fields the attribute set cannot express.
    /// </summary>
    public bool UiBuilder { get; init; }

    /// <summary>Name of the companion UI-builder class.</summary>
    public string UiBuilderClass => Name + "UIBuilder";

    /// <summary>Name of the output menu item that opens the report.</summary>
    public string EffectiveMenuItem => Name + "MenuItem";
}

public sealed record TableFieldSpec(string Name, string? Edt, string? Label, bool Mandatory);

/// <summary>A caller-defined field group on a generated table.</summary>
public sealed record TableFieldGroupSpec(string Name, IReadOnlyList<string> Fields);

/// <summary>
/// A caller-defined index on a generated table. <paramref name="ValidTimeStateMode"/> is
/// <c>Gap</c> or <c>NoGap</c>; NoGap is the SDK default and is not written explicitly.
/// </summary>
public sealed record TableIndexSpec(
    string Name,
    IReadOnlyList<string> Fields,
    bool Unique = false,
    bool AlternateKey = false,
    bool ValidTimeStateKey = false,
    string? ValidTimeStateMode = null);

/// <summary>One value within an <c>AxEnum</c>.</summary>
public sealed record EnumValueSpec(string Name, int IntValue, string? Label = null);

/// <summary>
/// Writes a scaffolded XML document atomically: a .tmp sibling is written and
/// then moved onto the target path. Any pre-existing file is kept as .bak
/// unless the <c>overwrite</c> flag is false (in which case the operation
/// fails before touching disk).
/// </summary>
public static class ScaffoldFileWriter
{
    public sealed record WriteResult(string Path, long Bytes, string? BackupPath)
    {
        /// <summary>The <c>--project</c> registration, when one was asked for and succeeded.</summary>
        public RnrProjRegistry.ProjectRegistration? Project { get; init; }

        /// <summary>Why the <c>--project</c> registration did not happen, when one was asked for.</summary>
        /// <remarks>
        /// Reported rather than thrown: the object is on disk by the time the project is touched,
        /// and failing the command there would hide a write that did happen.
        /// </remarks>
        public string? ProjectError { get; init; }

        /// <summary>The companion files written beside the object, as full paths.</summary>
        public IReadOnlyList<string> Companions { get; init; } = [];
    }

    /// <summary>
    /// A file that belongs to the object without being its XML, written into the object's own
    /// folder beside it (an <c>AxSkill</c>'s <c>SKILL.md</c>). Journaled with the object, so one
    /// <c>undo</c> step takes both back.
    /// </summary>
    /// <param name="RelativePath">Path inside the companion folder, forward slashes.</param>
    /// <param name="Content">The exact bytes to write.</param>
    public sealed record CompanionFile(string RelativePath, byte[] Content);

    // AOT root elements that are abstract bases in Microsoft.Dynamics.AX.Metadata.MetaModel.
    // Writing one of these as the document root makes VS metadata reader throw
    // "Cannot create an abstract class" when the file is opened — callers must use the
    // concrete subtype (AxEdtString, AxEdtInt, AxEdtStringExtension, AxQuerySimple, …).
    // AxEdt itself is handled separately by EnsureValidEdtRoot, which explains the
    // concrete subtypes on offer.
    private static readonly HashSet<string> _abstractAxRoots =
        D365FO.Core.ObjectTypes.ObjectTypeRegistry.AbstractRoots();

    private const string XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";

    // AOT roots whose files are unreadable without the XMLSchema-instance namespace
    // declared on the root element. AxEdt* and AxQuery carry i:type on the root itself,
    // while AxTable / AxView / AxMap carry it on every field (AxTableField, AxViewField,
    // AxMapBaseField are all polymorphic, abstract-based types — see issue #91);
    // AxEnum needs it because Visual Studio's metadata reader rejects the file
    // outright when the declaration is absent (issue #70). Every entry is
    // ground-truthed against shipped standard-model files on a real AOS and lives in
    // ObjectTypeRegistry, not here.
    // Deliberately NOT a blanket rule for every AxXxx root: AxClass/AxMenuItem/…
    // are written without it today and are read back fine.
    private static readonly HashSet<string> _xsiRequiredAxRoots =
        D365FO.Core.ObjectTypes.ObjectTypeRegistry.XsiRequiredRoots();

    // AOT elements that deserialize into a CLR bool, not a NoYes-style enum. The
    // DataContractSerializer reads these with XmlConvert.ToBoolean, so the NoYes
    // spelling ("Yes"/"No") that most AOT properties use produces a file Visual
    // Studio refuses to open (issue #70). Sibling properties like UseEnumValue
    // really are NoYes enums and must NOT be listed here.
    private static readonly HashSet<string> _clrBoolElements = new(StringComparer.Ordinal)
    {
        "IsExtensible",
    };

    // Exactly what XmlConvert.ToBoolean accepts for xs:boolean; "True"/"Yes"/"1 "
    // and friends all throw at deserialization time.
    private static readonly HashSet<string> _xmlBoolLiterals = new(StringComparer.Ordinal)
    {
        "true", "false", "1", "0",
    };

    /// <param name="doc">The document to write.</param>
    /// <param name="path">Target file.</param>
    /// <param name="overwrite">
    /// Replace an existing file. Its pre-image goes to the journal (<c>d365fo undo</c>); a
    /// <c>.bak</c> is kept only when the journal could not be written.
    /// </param>
    /// <param name="project">
    /// A <c>.rnrproj</c> to list the object in (<c>generate --project</c>). The outcome is on
    /// <see cref="WriteResult.Project"/> / <see cref="WriteResult.ProjectError"/>.
    /// </param>
    /// <param name="companions">
    /// Files written into the folder named like the object (<c>AxSkill\X.xml</c> → <c>AxSkill\X\</c>)
    /// and journaled with it. Checked before anything is written: one that exists without
    /// <paramref name="overwrite"/>, or a path that leaves the folder, refuses the whole write.
    /// </param>
    public static WriteResult Write(XDocument doc, string path, bool overwrite = false, string? project = null,
        IReadOnlyList<CompanionFile>? companions = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        Finalize(doc, path);
        return WriteCore(doc.ToString(SaveOptions.None), path, overwrite, declarationOnSaveFromXDoc: true, doc, project, companions);
    }

    /// <summary>
    /// Puts a scaffolded document into its final on-disk form and returns it, without writing.
    /// </summary>
    /// <remarks>
    /// The same treatment a written file gets — contract namespace, contract member order, and
    /// the shape rules — for callers that hand the XML somewhere other than a path: MCP returns
    /// it to the agent, and the bridge install path passes it straight to
    /// <c>IMetadataProvider</c>. Those callers used to render the raw scaffold, so the same
    /// request could produce a correct file through the CLI and a silently lossy document
    /// through MCP, with nothing on disk afterwards to explain the difference.
    /// </remarks>
    public static string ToAotXml(XDocument doc, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        Finalize(doc, name ?? doc.Root?.Name.LocalName ?? "document");
        return doc.ToString(SaveOptions.None);
    }

    /// <summary>
    /// Canonicalises <paramref name="doc"/> and refuses it if the AOT reader would mangle it.
    /// </summary>
    /// <remarks>
    /// Order matters here. The namespace a DataContract declares and the member order it
    /// expects are not formatting — the wrong namespace makes the file unreadable, and a
    /// misordered element is silently dropped on read, which is worse because nothing
    /// complains. Both are applied before anything judges the document, so the shape rules see
    /// what the reader will see.
    /// </remarks>
    private static void Finalize(XDocument doc, string path)
    {
        ContractNamespaceApplier.Apply(doc);
        ContractOrderCanonicalizer.Apply(doc);
        EnsureConcreteAxRoot(doc.Root);
        EnsureValidEdtRoot(doc.Root);
        EnsureValueShapes(doc.Root);
        EnsureContractShape(doc.ToString(SaveOptions.DisableFormatting), path);
    }

    /// <summary>
    /// Writes a pre-rendered XML string atomically. Used by
    /// <see cref="FormPatternTemplates"/>, which renders AOT XML from formatted templates.
    /// </summary>
    /// <remarks>
    /// The templates were written to preserve element order by hand, which is exactly the
    /// kind of invariant that drifts: a member out of contract order is silently dropped on
    /// read, so a template edit could delete a control with nothing to show for it. The
    /// document is therefore canonicalised here too, and only re-rendered when that actually
    /// changed something — a template already in order keeps its byte-for-byte formatting.
    /// </remarks>
    public static WriteResult Write(string xml, string path, bool overwrite = false, string? project = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(xml);
        var effective = CanonicalizeIfNeeded(xml);
        var root = ParseRootElement(effective);
        EnsureConcreteAxRoot(root);
        EnsureValidEdtRoot(root);
        EnsureValueShapes(root);
        EnsureContractShape(effective, path);
        return WriteCore(effective, path, overwrite, declarationOnSaveFromXDoc: false, null, project);
    }

    /// <summary>
    /// <paramref name="xml"/> in contract member order, or unchanged when it already is (or is not
    /// well-formed). What <see cref="Write(string, string, bool, string?)"/> writes to disk.
    /// </summary>
    public static string CanonicalizeIfNeeded(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return xml; // Not well-formed: let the downstream guards produce the real error.
        }

        var before = doc.ToString(SaveOptions.DisableFormatting);
        ContractOrderCanonicalizer.Apply(doc);
        if (doc.ToString(SaveOptions.DisableFormatting) == before) return xml;

        var declaration = doc.Declaration?.ToString() ?? "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        return declaration + Environment.NewLine + doc.ToString(SaveOptions.None);
    }

    public sealed record DeleteResult(string Path, string PreImage)
    {
        /// <summary>The companion folder removed with the object (an AxSkill's SKILL.md folder), or null.</summary>
        public string? CompanionDirectory { get; init; }
    }

    /// <summary>
    /// Delete an on-disk AOT object file, capturing its exact pre-image bytes and journaling the
    /// delete (best-effort) so <c>d365fo undo</c> can restore it. Counterpart to <c>Write</c>
    /// for the disk write path's create/delete symmetry — see <see cref="D365FO.Core.Journal.UndoEngine"/>.
    /// </summary>
    public static DeleteResult Delete(string path, string? model = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);

        var cfg = D365FoSettings.FromEnvironment();
        PathGuard.EnsureWritable(full, cfg);

        if (!File.Exists(full))
            throw new FileNotFoundException($"Target does not exist: {full}", full);

        var preImage = SafeReadAllText(full);
        var preImageHadBom = DetectUtf8Bom(full);
        var (kind, objectName) = InferKindAndName(full);
        var effectiveModel = model ?? InferModel(full);

        RnrProjDelta? delta = null;
        if (effectiveModel is not null)
        {
            var modelFolder = Path.GetDirectoryName(Path.GetDirectoryName(full));
            var axSubfolder = Path.GetFileName(Path.GetDirectoryName(full));
            if (!string.IsNullOrEmpty(modelFolder) && !string.IsNullOrEmpty(axSubfolder))
                delta = RnrProjRegistry.TryRegisterDelete(modelFolder!, axSubfolder!, objectName);
        }

        // An AxSkill's SKILL.md and resources sit in AxSkill\<Name>\ beside the element. Left
        // behind, the folder is packaged with nothing pointing at it, and a later create of the
        // same name finds it. Captured byte for byte so undo puts it back with the element.
        JournalCompanions? companions = null;
        var companionDir = CompanionDirectory(full);
        if (SkillScaffolder.IsElementPath(full) && Directory.Exists(companionDir))
        {
            companions = new JournalCompanions(companionDir, DirectoryCreated: false,
                Directory.GetFiles(companionDir, "*", SearchOption.AllDirectories)
                    .OrderBy(f => f, StringComparer.Ordinal)
                    .Select(f => new CompanionPreImage(
                        Path.GetRelativePath(companionDir, f).Replace('\\', '/'),
                        Convert.ToBase64String(File.ReadAllBytes(f))))
                    .ToList());
        }

        File.Delete(full);

        try
        {
            var entry = new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: "delete",
                TargetType: JournalTargetType.AotObject,
                Kind: kind,
                ObjectName: objectName,
                SecondaryKey: null,
                Model: effectiveModel,
                Operation: JournalOperation.Delete,
                WritePath: JournalWritePath.Disk,
                TargetPath: full,
                PreImage: preImage,
                IsTombstone: false,
                RnrProjDelta: delta,
                PreImageHadBom: preImageHadBom,
                Companions: companions);
            ModificationJournal.ForIndex().Append(entry);
        }
        catch { /* best-effort */ }

        // After the entry that holds their bytes: a file another program has open stops this half
        // way, and undo then puts back both the element and what was already removed.
        if (companions is not null) Directory.Delete(companionDir, recursive: true);

        return new DeleteResult(full, preImage) { CompanionDirectory = companions?.Directory };
    }

    /// <summary>
    /// An abstract root is writable only when the concrete subtype is pinned via
    /// <c>i:type</c> — the same escape hatch the bridge's <c>WriteArtifact</c> honours for
    /// <c>&lt;AxEdt i:type="AxEdtString"&gt;</c>. Without that discriminator the file is
    /// unreadable, so refusing outright is right; with it the document is well-formed and
    /// blocking it would make <c>generate extension edt</c> impossible to satisfy.
    /// </summary>
    private static void EnsureConcreteAxRoot(XElement? root)
    {
        var rootLocalName = root?.Name.LocalName;
        if (rootLocalName is null || !_abstractAxRoots.Contains(rootLocalName)) return;
        // The AxEdt family gets the more specific diagnostic from EnsureValidEdtRoot,
        // which can name the concrete subtypes on offer.
        if (rootLocalName is "AxEdt" or "AxEdtExtension") return;
        if (HasConcreteXsiType(root!, rootLocalName)) return;

        throw new InvalidOperationException(
            $"Refusing to write AOT XML with abstract root element <{rootLocalName}> and no concrete i:type. " +
            "Pin the concrete subtype (e.g. AxEdtStringExtension, AxEdtIntExtension) via the " +
            "XMLSchema-instance type attribute, or use a concrete root element. Visual Studio's " +
            "metadata reader throws \"Cannot create an abstract class\" otherwise.");
    }

    /// <summary>
    /// <c>AxEdt</c> is an abstract base and must name its concrete subtype. <c>AxEdtExtension</c>
    /// is not: the metadata assembly declares one concrete type and no <c>AxEdt*Extension</c>
    /// subtypes, so a discriminator here would name a type that does not exist — which is
    /// exactly what this guard used to demand.
    /// </summary>
    private static void EnsureValidEdtRoot(XElement? root)
    {
        var rootLocalName = root?.Name.LocalName;
        if (rootLocalName is not "AxEdt") return;
        if (HasConcreteXsiType(root!, rootLocalName!)) return;

        throw new InvalidOperationException(
            "Refusing to write <AxEdt> without a concrete XMLSchema-instance type. " +
            "Set i:type to a concrete subtype (e.g. AxEdtString, AxEdtInt, AxEdtReal, " +
            "AxEdtDate, AxEdtUtcDateTime, AxEdtTime, AxEdtGuid, AxEdtContainer, AxEdtEnum). " +
            "Visual Studio's metadata reader throws \"Cannot create an abstract class\" when " +
            "type metadata is missing.");
    }

    /// <summary>True when the root pins a concrete <c>Ax*</c> subtype that is not the abstract base itself.</summary>
    private static bool HasConcreteXsiType(XElement root, string rootLocalName)
    {
        var typeValue = root.Attribute(XName.Get("type", XsiNamespace))?.Value;
        return !string.IsNullOrWhiteSpace(typeValue)
               && !string.Equals(typeValue, rootLocalName, StringComparison.Ordinal)
               && typeValue!.StartsWith("Ax", StringComparison.Ordinal);
    }

    /// <summary>
    /// Runtime-free shape checks over the document about to be written: the
    /// XMLSchema-instance declaration the polymorphic AOT roots depend on, and
    /// primitive values whose encoding the metadata reader would reject. Both
    /// run before anything touches disk, in either <c>Write</c> overload.
    /// </summary>
    /// <summary>
    /// Refuses to write a document the AOT reader would mangle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two failures this catches are the ones nothing else does. A member the type does not
    /// declare (XML007) is discarded in silence — the file parses, every other check passes, and
    /// the property is simply absent. A value outside its enum (XML008) is worse still: the
    /// reader throws and abandons the document, so the object does not exist as far as the rest
    /// of the toolchain is concerned.
    /// </para>
    /// <para>
    /// Both were previously discoverable only by installing the artifact on a machine with the
    /// metadata assemblies and reading it back. Failing here turns "generated successfully, and
    /// then nothing worked" into an error at the point of the mistake.
    /// </para>
    /// </remarks>
    private static void EnsureContractShape(string xml, string path)
    {
        var violations = new List<XppViolation>();
        ContractShapeRules.Check(xml, violations);

        // The root's own shape, from the same catalog (issue #163). Only the two rules nothing
        // else on this path covers: an unreal root (XML009) and the wrong contract namespace
        // (XML012) — ContractNamespaceApplier *fixes* a missing namespace but stands aside when
        // the document already declares one, so a document carrying the wrong one used to be
        // written unchallenged. The abstract-root and xmlns:i policies (XML010/XML011) are left
        // to EnsureConcreteAxRoot / EnsureXsiNamespaceDeclared above, whose messages name the
        // concrete EDT subtype to use; the folder rule (XML013) belongs to `validate xpp`, where
        // a wrong guess is advice rather than a refused write.
        var rootShape = new List<XppViolation>();
        ObjectShapeRules.Check(xml, rootShape);
        violations.AddRange(rootShape.Where(v =>
            v.Rule is ObjectShapeRules.RuleUnknownRoot or ObjectShapeRules.RuleContractNamespace));

        if (violations.Count == 0) return;

        var first = violations[0];
        throw new InvalidOperationException(
            $"Refusing to write {System.IO.Path.GetFileName(path)}: the metadata reader would not "
            + $"load it as written. {first.Fix} ({first.Rule} at {first.Excerpt})"
            + (violations.Count > 1 ? $" — and {violations.Count - 1} more." : string.Empty));
    }

    private static void EnsureValueShapes(XElement? root)
    {
        if (root is null) return;
        EnsureXsiNamespaceDeclared(root);
        EnsureClrBoolValues(root);
    }

    private static void EnsureXsiNamespaceDeclared(XElement root)
    {
        var rootName = root.Name.LocalName;
        var required = _xsiRequiredAxRoots.Contains(rootName) ||
                       rootName.StartsWith("AxEdt", StringComparison.Ordinal);
        if (!required) return;

        // Any prefix bound to the XMLSchema-instance URI counts; Visual Studio
        // always writes "i", but the prefix carries no meaning of its own.
        var declared = root.Attributes()
            .Any(a => a.IsNamespaceDeclaration &&
                      string.Equals(a.Value, XsiNamespace, StringComparison.Ordinal));
        if (declared) return;

        throw new InvalidOperationException(
            $"Refusing to write <{rootName}> without the XMLSchema-instance namespace on the root. " +
            $"Declare xmlns:i=\"{XsiNamespace}\" so the i:type discriminators resolve. " +
            "Visual Studio's metadata reader cannot open the file without it.");
    }

    private static void EnsureClrBoolValues(XElement root)
    {
        foreach (var el in root.DescendantsAndSelf())
        {
            if (!_clrBoolElements.Contains(el.Name.LocalName)) continue;
            if (el.HasElements) continue;

            var value = el.Value;
            if (_xmlBoolLiterals.Contains(value)) continue;

            throw new InvalidOperationException(
                $"Refusing to write AOT XML with <{el.Name.LocalName}>{value}</{el.Name.LocalName}>. " +
                $"{el.Name.LocalName} maps to a CLR bool, so it takes \"true\"/\"false\" — not the " +
                "NoYes spelling \"Yes\"/\"No\" that enum-typed AOT properties use. Visual Studio's " +
                "metadata reader refuses to open the file otherwise.");
        }
    }

    private static XElement? ParseRootElement(string xml)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };
            using var sr = new StringReader(xml);
            using var xr = XmlReader.Create(sr, settings);
            return XDocument.Load(xr, LoadOptions.PreserveWhitespace).Root;
        }
        catch
        {
            return null;
        }
    }

    private static WriteResult WriteCore(string xml, string path, bool overwrite, bool declarationOnSaveFromXDoc, XDocument? doc, string? project = null,
        IReadOnlyList<CompanionFile>? companions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);

        // Prevent directory traversal: output must stay within packages or workspace.
        var cfg = D365FoSettings.FromEnvironment();
        PathGuard.EnsureWritable(full, cfg);

        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Captured BEFORE any mutation so the journal entry holds the exact pre-image bytes —
        // independent of the .bak file below, which the write path keeps for immediate manual
        // recovery but is not itself part of the journal's reversible-write contract.
        string? preImage = File.Exists(full) ? SafeReadAllText(full) : null;
        bool? preImageHadBom = File.Exists(full) ? DetectUtf8Bom(full) : null;

        if (File.Exists(full) && !overwrite)
            throw new IOException($"Target exists; pass --overwrite to replace: {full}");

        var companionPlan = companions is { Count: > 0 } ? PlanCompanions(full, companions, overwrite, cfg.WriteRoots) : null;

        var backup = ReplaceAtomically(full, tmp =>
        {
            if (declarationOnSaveFromXDoc && doc is not null)
            {
                using var fs = File.Create(tmp);
                doc.Save(fs);
            }
            else
            {
                File.WriteAllText(tmp, xml);
            }
        });

        var bytes = new FileInfo(full).Length;
        var (registration, projectError) = project is null ? (null, null) : RegisterInProject(full, project);
        var journaled = RecordJournalEntry(full, preImage, preImageHadBom, registration?.Delta, explicitProject: project is not null,
            companionPlan?.Journal);

        // Written after the entry that records them, so a failure half way through is still
        // undone in full: the entry already names every file and the folder.
        var written = companionPlan is null ? [] : WriteCompanions(companionPlan);

        // The .bak is the swap's rollback copy. Left beside the object it sits in the model folder,
        // where version control offers it as a new file (an --overwrite of an entity left one per
        // entity and privilege). The journal holds the same pre-image, so once that is written the
        // .bak goes; without a journal entry it is the only way back, so it stays and is reported.
        if (backup is not null && journaled)
        {
            try { File.Delete(backup); backup = null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* reported as kept */ }
        }
        return new WriteResult(full, bytes, backup) { Project = registration, ProjectError = projectError, Companions = written };
    }

    private sealed record CompanionPlan(string Directory, IReadOnlyList<(string Full, byte[] Content)> Files, JournalCompanions Journal);

    /// <summary>The folder an object's companions live in: its path without <c>.xml</c>.</summary>
    public static string CompanionDirectory(string objectPath)
    {
        var full = Path.GetFullPath(objectPath);
        return full.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? full[..^4] : full;
    }

    /// <summary>
    /// Check every companion and capture what each one replaces, before anything is written.
    /// </summary>
    private static CompanionPlan PlanCompanions(string objectPath, IReadOnlyList<CompanionFile> companions, bool overwrite, string?[] writeRoots)
    {
        var dir = CompanionDirectory(objectPath);
        var files = new List<(string, byte[])>();
        var preImages = new List<CompanionPreImage>();
        foreach (var c in companions)
        {
            var target = CompanionTarget(dir, c.RelativePath);
            PathGuard.EnsureWithinBoundary(target, writeRoots);
            if (File.Exists(target) && !overwrite)
                throw new IOException($"Target exists; pass --overwrite to replace: {target}");
            preImages.Add(new CompanionPreImage(c.RelativePath,
                File.Exists(target) ? Convert.ToBase64String(File.ReadAllBytes(target)) : null));
            files.Add((target, c.Content));
        }
        return new CompanionPlan(dir, files, new JournalCompanions(dir, !Directory.Exists(dir), preImages));
    }

    /// <summary>
    /// The full path of a companion, refusing one that is absolute or climbs out of
    /// <paramref name="directory"/>. Shared with undo, which reads relative paths back out of
    /// the journal store and must not trust them.
    /// </summary>
    public static string CompanionTarget(string directory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidOperationException("A companion file has no relative path.");
        var segments = relativePath.Replace('\\', '/').Split('/');
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':') || segments.Any(s => s is "" or "." or ".."))
            throw new InvalidOperationException($"Companion path '{relativePath}' must stay inside {directory}.");
        return Path.Combine([directory, .. segments]);
    }

    private static IReadOnlyList<string> WriteCompanions(CompanionPlan plan)
    {
        var written = new List<string>();
        foreach (var (target, content) in plan.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, content);
            File.Move(tmp, target, overwrite: true);
            written.Add(target);
        }
        return written;
    }

    /// <summary>
    /// Replace (or create) <paramref name="path"/> with <paramref name="doc"/> through the same
    /// stage-then-rename as <see cref="Write(XDocument, string, bool, string?, IReadOnlyList{CompanionFile}?)"/>, keeping a <c>.bak</c>
    /// of any prior file — without the scaffold checks, the boundary guard or the journal entry.
    /// </summary>
    /// <remarks>
    /// For commands that edit an existing object in place (<c>generate datasource-method</c> / <c>control-method</c>,
    /// <c>generate role --add-to</c>, <c>--into-role</c>) and journal the edit themselves. They had their
    /// own copies of the pre-#158 write: a fixed <c>&lt;target&gt;.tmp</c> shared by every
    /// concurrent writer, and a move pair that left the target missing if the second move
    /// failed.
    /// </remarks>
    /// <returns>The <c>.bak</c> path when a prior file was kept, otherwise null.</returns>
    public static string? SaveInPlace(XDocument doc, string path)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        PathGuard.EnsureNotReadOnly(full);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        return ReplaceAtomically(full, tmp =>
        {
            using var fs = File.Create(tmp);
            doc.Save(fs);
        });
    }

    /// <summary>
    /// Stage the new content under a per-call name, move any existing target to <c>.bak</c>,
    /// publish the staged file, and put the original back if publishing fails.
    /// </summary>
    /// <returns>The <c>.bak</c> path when a prior file was kept, otherwise null.</returns>
    private static string? ReplaceAtomically(string full, Action<string> stage)
    {
        // The staging name is unique per call, not the deterministic "<target>.tmp" it used to
        // be (issue #158). Two writers aiming at the same path shared that sibling: the second
        // File.Create truncated the first one's staged bytes, so whichever move landed first
        // published the *other* writer's content, and the loser threw a FileNotFoundException
        // from a path that looks like a successful atomic write. A per-call name makes the
        // stage-then-rename genuinely private to the call, which is what "atomic" claimed.
        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";

        // Staged before the target is moved aside, so a failed or interrupted serialisation
        // leaves the original untouched rather than parked under .bak.
        try
        {
            stage(tmp);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch { /* best-effort cleanup */ }
            throw;
        }

        string? backup = null;
        try
        {
            if (File.Exists(full))
            {
                backup = full + ".bak";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(full, backup);
            }

            MoveOntoTarget(tmp, full);
        }
        catch
        {
            // Rollback: restore original from backup if the final move failed.
            if (backup is not null && File.Exists(backup) && !File.Exists(full))
            {
                try { File.Move(backup, full); }
                catch { /* best-effort restore */ }
            }

            // Clean up temp file if it was left behind.
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch { /* best-effort cleanup */ }

            throw;
        }

        return backup;
    }

    /// <summary>
    /// Publish the staged file onto its target, and refuse to report success unless the target
    /// is actually there afterwards.
    /// </summary>
    /// <remarks>
    /// Issue #158: a scaffold write returned normally and the file was gone by the time the
    /// caller looked. <c>File.Move</c> is the only step that can fail without an exception in
    /// practice — a scanner or indexer holding the source or the target makes the rename fail
    /// transiently, and the surrounding code treated "no exception" as "written". Retrying a
    /// handful of times covers the transient case; a post-move existence check turns the
    /// non-transient case into a loud error at the write, naming the directory's real contents,
    /// instead of a mystery count mismatch somewhere downstream.
    /// </remarks>
    private static void MoveOntoTarget(string tmp, string full)
    {
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, full);
                if (File.Exists(full)) return;
            }
            catch (IOException) when (attempt < attempts)
            {
                // Transient sharing violation — fall through to the backoff below.
            }
            catch (UnauthorizedAccessException) when (attempt < attempts)
            {
                // Same shape, different exception type depending on who holds the handle.
            }

            if (attempt >= attempts)
            {
                var dir = Path.GetDirectoryName(full);
                var siblings = SafeListDirectory(dir);
                throw new IOException(
                    $"Wrote the staged file but '{full}' is not on disk afterwards. " +
                    $"Staged file {(File.Exists(tmp) ? "still present" : "gone")}: {tmp}. " +
                    $"Directory now contains [{siblings}].");
            }

            Thread.Sleep(20 * attempt);
        }
    }

    private static string SafeListDirectory(string? dir)
    {
        try
        {
            return string.IsNullOrEmpty(dir)
                ? "<no directory>"
                : string.Join(", ", Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName));
        }
        catch (Exception ex) { return $"<unreadable: {ex.GetType().Name}>"; }
    }

    /// <summary>
    /// Best-effort modification-journal append (issue #113) — never lets a journal failure
    /// fail the write it is recording. Fires for EVERY caller of <see cref="Write(XDocument, string, bool, string?, IReadOnlyList{CompanionFile}?)"/>
    /// / <see cref="Write(string,string,bool,string)"/>: the CLI `generate *` commands, the MCP
    /// `generate_object` tool, and any future disk-scaffold caller — this is the single choke
    /// point the journal's "shared by every write path" design relies on for on-disk writes.
    /// Kind/ObjectName/Model are inferred from the written XML and the D365FO packages layout
    /// convention (&lt;root&gt;\&lt;Model&gt;\&lt;Model&gt;\Ax&lt;Kind&gt;\&lt;Name&gt;.xml) —
    /// best-effort: when the path doesn't match that convention, Model is left null and the
    /// entry is still recorded (disk replay only needs the path + pre-image, not the model).
    /// </summary>
    /// <returns>True when the entry was written.</returns>
    private static bool RecordJournalEntry(
        string fullPath, string? preImage, bool? preImageHadBom = null,
        RnrProjDelta? explicitDelta = null, bool explicitProject = false,
        JournalCompanions? companions = null)
    {
        try
        {
            var (kind, objectName) = InferKindAndName(fullPath);
            var model = InferModel(fullPath);
            // A project the caller named replaces the guess next to the model folder: they said
            // which project the object belongs to. Recorded only for a create, because undoing an
            // update leaves the file in place and its project entry with it.
            RnrProjDelta? delta = preImage is null ? explicitDelta : null;
            if (!explicitProject && preImage is null && model is not null)
            {
                var modelFolder = Path.GetDirectoryName(Path.GetDirectoryName(fullPath));
                var axSubfolder = Path.GetFileName(Path.GetDirectoryName(fullPath));
                if (!string.IsNullOrEmpty(modelFolder) && !string.IsNullOrEmpty(axSubfolder))
                    delta = RnrProjRegistry.TryRegisterCreate(modelFolder!, axSubfolder!, objectName);
            }

            var entry = new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: "scaffold-write",
                TargetType: JournalTargetType.AotObject,
                Kind: kind,
                ObjectName: objectName,
                SecondaryKey: null,
                Model: model,
                Operation: preImage is null ? JournalOperation.Create : JournalOperation.Update,
                WritePath: JournalWritePath.Disk,
                TargetPath: fullPath,
                PreImage: preImage,
                IsTombstone: preImage is null,
                RnrProjDelta: delta,
                PreImageHadBom: preImageHadBom,
                Companions: companions);

            ModificationJournal.ForIndex().Append(entry);
            return true;
        }
        catch
        {
            // Best-effort: the journal is a convenience, not a correctness requirement of the
            // write itself. Never let it turn a successful scaffold write into a failure.
            return false;
        }
    }

    private static string SafeReadAllText(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Whether <paramref name="path"/> starts with a UTF-8 BOM. Recorded alongside the pre-image
    /// so <c>d365fo undo</c> can restore the file byte-for-byte: the pre-image is a decoded string
    /// and the decoder swallows the BOM, so without this the restored AOT XML would be three bytes
    /// shorter than the original that D365FO and Visual Studio wrote.
    /// </summary>
    internal static bool? DetectUtf8Bom(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[3];
            return fs.ReadAtLeast(head, 3, throwOnEndOfStream: false) == 3
                   && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        }
        catch { return null; }
    }

    /// <summary>
    /// List a just-written object in the project the caller named. Only an object that sits in
    /// its own AOT folder of a model can be listed: a project item is <c>AxClass\Name</c>
    /// relative to the model, so a file parked anywhere else has no entry that would be true.
    /// </summary>
    private static (RnrProjRegistry.ProjectRegistration? Registration, string? Error) RegisterInProject(string fullPath, string project)
    {
        try
        {
            var axFolder = Path.GetFileName(Path.GetDirectoryName(fullPath)) ?? string.Empty;
            var rootName = XElement.Load(fullPath).Name.LocalName;
            var expected = D365FO.Core.ObjectTypes.ObjectTypeRegistry.Find(rootName)?.AotSubfolder;
            if (expected is null || !string.Equals(axFolder, expected, StringComparison.OrdinalIgnoreCase))
            {
                return (null,
                    $"not registered in {Path.GetFileName(project)}: '{fullPath}' is not in the model's " +
                    $"{expected ?? "Ax*"} folder, so no project item would point at it. " +
                    "Write it with --install-to, or with an --out inside the model folder, to register it.");
            }

            var (_, objectName) = InferKindAndName(fullPath);
            return (RnrProjRegistry.RegisterInProject(project, axFolder, objectName, InferModel(fullPath)), null);
        }
        catch (Exception ex)
        {
            return (null, $"not registered in {Path.GetFileName(project)}: {ex.Message}");
        }
    }

    /// <summary>
    /// Best-effort Kind/Name inference from the just-written XML: Kind from the root element's
    /// local name (leading "Ax" stripped — purely descriptive, not the bridge kind vocabulary,
    /// since disk-only journal entries never need to name a bridge collection), Name from the
    /// root's child &lt;Name&gt; element (the universal AOT convention), falling back to the
    /// file name when either is missing.
    /// </summary>
    private static (string kind, string objectName) InferKindAndName(string fullPath)
    {
        var fallbackName = Path.GetFileNameWithoutExtension(fullPath);
        try
        {
            var root = XElement.Load(fullPath);
            var localName = root.Name.LocalName;
            var kind = localName.StartsWith("Ax", StringComparison.Ordinal) && localName.Length > 2
                ? localName[2..]
                : localName;
            var name = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            return (string.IsNullOrEmpty(kind) ? "object" : kind, string.IsNullOrWhiteSpace(name) ? fallbackName : name);
        }
        catch
        {
            return ("object", fallbackName);
        }
    }

    /// <summary>
    /// Best-effort Model inference from the D365FO packages layout convention
    /// (&lt;root&gt;\&lt;Model&gt;\&lt;Model&gt;\Ax&lt;Kind&gt;\&lt;Name&gt;.xml — see
    /// <c>GenerateInstaller.ResolveInstallPath</c>). Only trusts the inference when the two
    /// model-name path segments actually match; otherwise returns null rather than guessing.
    /// </summary>
    private static string? InferModel(string fullPath)
    {
        try
        {
            var axSubfolderDir = Path.GetDirectoryName(fullPath); // .../<Model>/<Model>/Ax<Kind>
            var modelDir = Path.GetDirectoryName(axSubfolderDir); // .../<Model>/<Model>
            var modelParentDir = Path.GetDirectoryName(modelDir); // .../<Model>
            var inner = modelDir is null ? null : Path.GetFileName(modelDir);
            var outer = modelParentDir is null ? null : Path.GetFileName(modelParentDir);
            return !string.IsNullOrEmpty(inner) && string.Equals(inner, outer, StringComparison.OrdinalIgnoreCase)
                ? inner
                : null;
        }
        catch
        {
            return null;
        }
    }
}
