using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.FormPatterns;

/// <summary>The outcome of cloning a form.</summary>
/// <param name="Xml">The cloned document.</param>
/// <param name="RenamedDataSources">Datasources whose name changed because their table did.</param>
/// <param name="Rebound">Table rebinds that were actually applied.</param>
/// <param name="Warnings">Things the caller has to finish by hand.</param>
/// <param name="DroppedFields">Datasource fields removed because the rebound table does not have them, as <c>DataSource.Field</c>.</param>
/// <param name="StaleControls">Controls still bound to a field the rebound table does not have, as <c>Control (DataSource.Field)</c>.</param>
public sealed record FormCloneResult(
    string Xml,
    IReadOnlyList<string> RenamedDataSources,
    IReadOnlyList<string> Rebound,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string>? DroppedFields = null,
    IReadOnlyList<string>? StaleControls = null);

/// <summary>Raised when the source is not a form, or the clone would produce a broken one.</summary>
public sealed class FormCloneException(string message) : Exception(message);

/// <summary>
/// Clones a reference form under a new name, optionally re-binding its datasources to other
/// tables.
/// </summary>
/// <remarks>
/// <para>
/// Issue #164 / R5's <c>formCloner</c>. Starting from a Microsoft form that already has the
/// pattern, the control tree and the wiring right is a far better starting point than a template,
/// and it is what a developer does by hand anyway.
/// </para>
/// <para>
/// <b>String-level by design, and this repo has the evidence for it.</b> An <c>AxForm</c> is a V6
/// contract whose Design subtree is written in the empty namespace, carries
/// <c>i:type</c> discriminators on every control and <c>&lt;FormControlExtension i:nil="true" /&gt;</c>
/// on all of them. Loading that into an <see cref="XDocument"/> and writing it back reorders
/// namespace declarations and rewrites prefixes, which is why <c>FormPatternTemplates</c> renders
/// forms as strings rather than building them as documents. A cloner that round-tripped would
/// return a form that differs from the original in ways nobody asked for, on every clone.
/// </para>
/// <para>
/// So every edit here is anchored and narrow. The one thing this deliberately does not do is a
/// blind replace of the old form name: form names are short and appear inside unrelated
/// identifiers (<c>CustTable</c> inside <c>CustTableListPage</c>), and a global replace would
/// quietly corrupt references to other objects. What it changes is the root
/// <c>&lt;Name&gt;</c>, the class declaration, and <c>formStr()</c> self-references — anything
/// else it finds, it reports rather than touches.
/// </para>
/// </remarks>
public static class FormCloner
{
    /// <summary>
    /// Clone <paramref name="sourceXml"/> as <paramref name="newName"/>.
    /// </summary>
    /// <param name="sourceXml">The reference form's XML, exactly as on disk.</param>
    /// <param name="newName">Name for the clone.</param>
    /// <param name="tableRebinds">
    /// Old table name → new table name. A datasource whose name matched its old table is renamed
    /// with it, and every control bound to that datasource follows.
    /// </param>
    /// <param name="fieldsOf">
    /// The fields of a table, inherited ones included, or null when it is not known. With it, a
    /// rebound datasource loses the <c>&lt;Fields&gt;</c> entries its new table does not have, and
    /// controls still bound to such a field are reported. Without it, nothing is checked.
    /// </param>
    /// <param name="caption">New design caption (a label token or text), or null to keep the source's.</param>
    public static FormCloneResult Clone(
        string sourceXml, string newName, IReadOnlyDictionary<string, string>? tableRebinds = null,
        Func<string, IReadOnlySet<string>?>? fieldsOf = null, string? caption = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceXml);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        var sourceName = ReadFormName(sourceXml)
            ?? throw new FormCloneException("Source is not an AxForm document: no root <Name> found.");

        if (string.Equals(sourceName, newName, StringComparison.Ordinal))
            throw new FormCloneException($"The clone's name is the same as the source's ('{sourceName}').");

        var warnings = new List<string>();
        var xml = sourceXml;

        // 1. The root <Name>. Anchored to the first one in the document, which is the form's own:
        //    every nested Name belongs to a datasource, a control or a method.
        xml = ReplaceFirst(xml, $"<Name>{Regex.Escape(sourceName)}</Name>", $"<Name>{newName}</Name>")
              ?? throw new FormCloneException($"Could not rewrite the root <Name> of '{sourceName}'.");

        // 2. The X++ class declaration. A form's class is named after the form, and a clone whose
        //    declaration still names the original does not compile.
        xml = Regex.Replace(
            xml,
            $@"(?<=\bclass\s+){Regex.Escape(sourceName)}(?=\s+extends\b)",
            newName);

        // 3. formStr() self-references — a form that hands its own name to the framework.
        xml = Regex.Replace(
            xml,
            $@"(?<=\bformStr\s*\(\s*){Regex.Escape(sourceName)}(?=\s*\))",
            newName);

        var (rebound, renamed) = RebindTables(ref xml, tableRebinds, warnings, fieldsOf is not null);
        var dropped = new List<string>();
        var stale = new List<string>();
        if (fieldsOf is not null && tableRebinds is { Count: > 0 })
            CheckReboundFields(ref xml, tableRebinds, fieldsOf, dropped, stale, warnings);

        if (!string.IsNullOrWhiteSpace(caption))
            xml = SetDesignCaption(xml, caption.Trim());

        // Menu items, security privileges and display-menu references point at the source by
        // name and live outside this document; nothing here can fix them.
        warnings.Add(
            $"'{newName}' is a copy of '{sourceName}'. Anything outside the form that referenced " +
            $"'{sourceName}' — menu items, privileges, extensions, callers using formStr — still " +
            "points at the original.");

        EnsureStillWellFormed(xml, newName);

        return new FormCloneResult(xml, renamed, rebound, warnings, dropped, stale);
    }

    /// <summary>The form's own name, or null when the document is not a form.</summary>
    public static string? ReadFormName(string xml)
    {
        var match = Regex.Match(xml, @"<Name>(?<n>[^<]+)</Name>");
        return match.Success ? match.Groups["n"].Value.Trim() : null;
    }

    /// <summary>
    /// Point the clone's datasources at different tables.
    /// </summary>
    /// <remarks>
    /// A datasource is conventionally named after its table, and controls refer to it by that
    /// name — so rebinding the table without renaming the datasource leaves a form whose
    /// datasource is called <c>CustTable</c> and reads <c>VendTable</c>, which compiles and is
    /// a lie. When the names do not match, the datasource keeps its name and only the table
    /// moves, because the name was chosen deliberately.
    /// </remarks>
    private static (List<string> Rebound, List<string> Renamed) RebindTables(
        ref string xml, IReadOnlyDictionary<string, string>? rebinds, List<string> warnings, bool fieldsChecked = false)
    {
        var rebound = new List<string>();
        var renamed = new List<string>();
        if (rebinds is null || rebinds.Count == 0) return (rebound, renamed);

        foreach (var (oldTable, newTable) in rebinds)
        {
            if (string.IsNullOrWhiteSpace(oldTable) || string.IsNullOrWhiteSpace(newTable)) continue;

            var tableTag = $"<Table>{Regex.Escape(oldTable)}</Table>";
            if (!Regex.IsMatch(xml, tableTag))
            {
                warnings.Add($"No datasource is bound to '{oldTable}', so that rebind did nothing.");
                continue;
            }

            xml = Regex.Replace(xml, tableTag, $"<Table>{newTable}</Table>");
            rebound.Add($"{oldTable} -> {newTable}");

            // The datasource element that carried the table, and everything pointing at it.
            var dsName = $"<Name>{Regex.Escape(oldTable)}</Name>";
            if (Regex.IsMatch(xml, dsName))
            {
                xml = Regex.Replace(xml, dsName, $"<Name>{newTable}</Name>");
                xml = RenameDataSourceReferences(xml, oldTable, newTable);
                renamed.Add($"{oldTable} -> {newTable}");
            }

            if (!fieldsChecked)
            {
                warnings.Add(
                    $"Fields bound through '{oldTable}' were not checked against '{newTable}'. A " +
                    "<DataField> naming a column the new table does not have is a form that compiles " +
                    "and fails at runtime — run `d365fo validate references` over the result.");
            }
        }

        return (rebound, renamed);
    }

    /// <summary>
    /// After a rebind, drop the datasource <c>&lt;Fields&gt;</c> entries the new table does not have,
    /// and report the controls still bound to such a field.
    /// </summary>
    /// <remarks>
    /// A clone of a form over another table kept every <c>AxFormDataSourceField</c> of the old
    /// table: 24 on a header and 23 on its lines in one case, none of which the new tables had.
    /// The datasource entries are only a list of field names, so they are removed. A control
    /// bound to a missing field is a design decision (remove it, or bind it to another field), so
    /// it is reported and left alone. Only the datasource's own <c>&lt;Fields&gt;</c> is edited:
    /// the fields of its <c>&lt;ReferencedDataSources&gt;</c> belong to other tables.
    /// </remarks>
    private static void CheckReboundFields(
        ref string xml, IReadOnlyDictionary<string, string> rebinds, Func<string, IReadOnlySet<string>?> fieldsOf,
        List<string> dropped, List<string> stale, List<string> warnings)
    {
        var newTables = new HashSet<string>(rebinds.Values.Where(v => !string.IsNullOrWhiteSpace(v)), StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.OrdinalIgnoreCase);
        IReadOnlySet<string>? Known(string table)
        {
            if (!known.TryGetValue(table, out var set)) known[table] = set = fieldsOf(table);
            return set;
        }

        // Datasource name -> its table's fields, for the rebound datasources whose table is known.
        var checkedSources = new Dictionary<string, (string Table, IReadOnlySet<string> Fields)>(StringComparer.OrdinalIgnoreCase);
        var unknownTables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        xml = Regex.Replace(xml, @"<AxFormDataSource\b[^>]*>.*?</AxFormDataSource>", block =>
        {
            var text = block.Value;
            var name = Regex.Match(text, @"<Name>(?<n>[^<]+)</Name>").Groups["n"].Value.Trim();
            var table = Regex.Match(text, @"<Table>(?<t>[^<]+)</Table>").Groups["t"].Value.Trim();
            if (!newTables.Contains(table)) return text;
            var fields = Known(table);
            if (fields is null) { unknownTables.Add(table); return text; }
            checkedSources[name] = (table, fields);

            var fieldsOpen = Regex.Match(text, @"<Fields>");
            var referenced = text.IndexOf("<ReferencedDataSources", StringComparison.Ordinal);
            if (!fieldsOpen.Success || (referenced >= 0 && fieldsOpen.Index > referenced)) return text;
            var fieldsClose = text.IndexOf("</Fields>", fieldsOpen.Index, StringComparison.Ordinal);
            if (fieldsClose < 0) return text;

            var region = text[fieldsOpen.Index..fieldsClose];
            var kept = Regex.Replace(region,
                @"\r?\n[ \t]*<AxFormDataSourceField\b[^>]*>(?<body>(?:(?!</AxFormDataSourceField>).)*)</AxFormDataSourceField>",
                field =>
                {
                    var dataField = Regex.Match(field.Groups["body"].Value, @"<DataField>(?<f>[^<]+)</DataField>").Groups["f"].Value.Trim();
                    if (dataField.Length == 0 || HasField(fields, dataField)) return field.Value;
                    dropped.Add($"{name}.{dataField}");
                    return string.Empty;
                },
                RegexOptions.Singleline);
            return text[..fieldsOpen.Index] + kept + text[fieldsClose..];
        }, RegexOptions.Singleline);

        foreach (var table in unknownTables)
        {
            warnings.Add($"'{table}' is not in the index, so the fields of its datasource were not checked. " +
                         "Run `d365fo index refresh`, or check them with `d365fo validate references`.");
        }
        if (dropped.Count > 0)
        {
            warnings.Add($"Removed {dropped.Count} datasource field(s) the rebound table(s) do not have: " +
                         $"{string.Join(", ", dropped.Take(10))}{(dropped.Count > 10 ? ", …" : string.Empty)}.");
        }
        if (checkedSources.Count == 0) return;

        // Controls: read-only. A control without a DataSource of its own takes its container's,
        // and the top of the tree takes the design's.
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return; }
        var design = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Design");
        if (design is null) return;
        var designSource = design.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSource")?.Value.Trim();
        foreach (var control in design.Descendants().Where(e => e.Name.LocalName == "AxFormControl"))
        {
            var dataField = control.Elements().FirstOrDefault(e => e.Name.LocalName == "DataField")?.Value.Trim();
            if (string.IsNullOrEmpty(dataField)) continue;
            var source = control.AncestorsAndSelf().Where(e => e.Name.LocalName == "AxFormControl")
                .Select(e => e.Elements().FirstOrDefault(c => c.Name.LocalName == "DataSource")?.Value.Trim())
                .FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? designSource;
            if (source is null || !checkedSources.TryGetValue(source, out var bound) || HasField(bound.Fields, dataField)) continue;
            var controlName = control.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim() ?? "?";
            stale.Add($"{controlName} ({source}.{dataField})");
        }
        if (stale.Count > 0)
        {
            warnings.Add($"{stale.Count} control(s) are bound to a field the rebound table does not have: " +
                         $"{string.Join(", ", stale.Take(10))}{(stale.Count > 10 ? ", …" : string.Empty)}. " +
                         "Remove them (`d365fo modify remove-control`) or bind them to another field " +
                         "(`d365fo modify control-property <FORM> <CONTROL> DataField --value <FIELD>`).");
        }
    }

    /// <summary>
    /// Fields the kernel puts on every table, which no table declares. Visual Studio lists them
    /// on a datasource too: <c>TableId</c> and <c>RecId</c> are on every shipped datasource.
    /// </summary>
    private static readonly HashSet<string> KernelFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "TableId", "RecId", "RecVersion", "DataAreaId", "Partition", "createdBy", "createdDateTime",
        "modifiedBy", "modifiedDateTime", "createdTransactionId", "modifiedTransactionId",
    };

    private static bool HasField(IReadOnlySet<string> fields, string field)
        => fields.Contains(field) || KernelFields.Contains(field);

    /// <summary>The <c>AxFormDesign</c> members that come before <c>Caption</c> in contract order.</summary>
    private static readonly HashSet<string> BeforeCaption = new(StringComparer.Ordinal)
    {
        "AlignChild", "AlignChildren", "AllowDocking", "AllowFormCompanyChange", "AllowUserSetup", "AlwaysOnTop",
        "ArrangeMethod", "ArrangeWhen", "BackgroundColor", "BackgroundColorRGB", "Bold", "BottomMargin", "BottomMarginMode",
    };

    /// <summary>
    /// Set the design's <c>Caption</c>: replace it when the design has one, or insert it in contract
    /// order (after the alignment members, before the rest) with its siblings' indent and namespace.
    /// </summary>
    private static string SetDesignCaption(string xml, string caption)
    {
        var design = Regex.Match(xml, @"<Design(?:\s[^>]*)?>");
        if (!design.Success) throw new FormCloneException("The form has no <Design>, so --caption has nowhere to go.");
        var controls = xml.IndexOf("<Controls", design.Index, StringComparison.Ordinal);
        var end = controls >= 0 ? controls : xml.IndexOf("</Design>", design.Index, StringComparison.Ordinal);
        if (end < 0) end = xml.Length;

        var escaped = System.Security.SecurityElement.Escape(caption);
        var head = xml[design.Index..end];
        var existing = Regex.Match(head, @"<Caption(?<attrs>\s[^>]*)?>[^<]*</Caption>");
        if (existing.Success)
        {
            var at = design.Index + existing.Index;
            return xml[..at] + $"<Caption{existing.Groups["attrs"].Value}>{escaped}</Caption>" + xml[(at + existing.Length)..];
        }

        // The first direct child that does not come before Caption; Caption goes in front of it.
        foreach (Match child in Regex.Matches(head, @"(?<nl>\r?\n)(?<indent>[ \t]*)<(?<name>\w+)(?<attrs>\s[^>]*)?>"))
        {
            if (BeforeCaption.Contains(child.Groups["name"].Value)) continue;
            var ns = child.Groups["attrs"].Value.Contains("xmlns=\"\"", StringComparison.Ordinal) ? " xmlns=\"\"" : string.Empty;
            var at = design.Index + child.Index;
            return xml[..at] + $"{child.Groups["nl"].Value}{child.Groups["indent"].Value}<Caption{ns}>{escaped}</Caption>" + xml[at..];
        }
        var insertAt = design.Index + design.Length;
        return xml[..insertAt] + $"<Caption xmlns=\"\">{escaped}</Caption>" + xml[insertAt..];
    }

    /// <summary>
    /// Elements whose text is the name of a datasource, so a renamed datasource has to be
    /// followed into all of them.
    /// </summary>
    /// <remarks>
    /// Grounded on a live installation rather than guessed: across 300 shipped
    /// <c>ApplicationSuite\Foundation\AxForm</c> forms these are the only elements carrying a
    /// datasource name as their value. The rest of the <c>*DataSource*</c> family is either a
    /// container (<c>DataSources</c>, <c>DataSourceLinks</c>, <c>ReferencedDataSources</c>) or
    /// holds something else entirely (<c>DataSourceChangeGroupMode</c> is an enum,
    /// <c>DataSourceRelation</c> names a relation). Datasource names reached through a nested
    /// <c>&lt;Name&gt;</c> — root links, referenced and derived datasources — are already covered
    /// by the <c>&lt;Name&gt;</c> rewrite above.
    /// </remarks>
    private static readonly string[] DataSourceRefElements =
        ["DataSource", "TitleDataSource", "WorkflowDataSource", "PresenceDataSource", "JoinSource"];

    /// <summary>
    /// Repoint every reference to a renamed datasource, whatever attributes the tag carries.
    /// </summary>
    /// <remarks>
    /// The attribute tolerance is the whole point. A <c>&lt;Design&gt;</c>'s own
    /// <c>DataSource</c>/<c>TitleDataSource</c> are first-level children written in the empty
    /// namespace, so they appear as <c>&lt;DataSource xmlns=""&gt;</c>, while the control-level
    /// ones nested under <c>&lt;Controls xmlns=""&gt;</c> inherit it and appear bare. Matching only
    /// the bare form rebinds the controls and leaves the design pointing at a datasource the
    /// clone no longer has.
    /// <para>
    /// The alternation cannot bleed into a longer tag: the group must be followed immediately by
    /// whitespace or <c>&gt;</c>, so <c>DataSource</c> never matches the start of
    /// <c>DataSourceLinks</c>. The closing tag is a backreference, so the two always agree.
    /// </para>
    /// </remarks>
    private static string RenameDataSourceReferences(string xml, string oldName, string newName)
    {
        var tags = string.Join('|', DataSourceRefElements);
        return Regex.Replace(
            xml,
            $@"<({tags})((?:\s[^>]*)?)>{Regex.Escape(oldName)}</\1>",
            m => $"<{m.Groups[1].Value}{m.Groups[2].Value}>{newName}</{m.Groups[1].Value}>");
    }

    /// <summary>
    /// The clone has to still be a parseable form carrying its new name.
    /// </summary>
    /// <remarks>
    /// The edits are regex-driven over a document this code does not own, so the cheap
    /// structural assertion is worth its cost: returning a corrupted form would be worse than
    /// refusing to clone.
    /// </remarks>
    private static void EnsureStillWellFormed(string xml, string newName)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException ex)
        {
            throw new FormCloneException($"The clone is not well-formed XML: {ex.Message}");
        }

        var root = doc.Root ?? throw new FormCloneException("The clone has no root element.");
        if (root.Name.LocalName != "AxForm")
            throw new FormCloneException($"Expected an <AxForm> root, got <{root.Name.LocalName}>.");

        var name = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
        if (!string.Equals(name, newName, StringComparison.Ordinal))
            throw new FormCloneException($"The clone's root <Name> is '{name}', expected '{newName}'.");
    }

    private static string? ReplaceFirst(string haystack, string pattern, string replacement)
    {
        var match = Regex.Match(haystack, pattern);
        return match.Success
            ? haystack[..match.Index] + replacement + haystack[(match.Index + match.Length)..]
            : null;
    }
}
