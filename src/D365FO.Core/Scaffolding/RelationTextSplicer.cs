// <copyright file="RelationTextSplicer.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Security;
using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>A relation a table already has.</summary>
/// <param name="Name">The relation's name.</param>
/// <param name="RelatedTable">The table it relates to.</param>
/// <param name="Fields">The fields of this table its field constraints use.</param>
/// <param name="EdtRelation">True when it is marked <c>EDTRelation=Yes</c>.</param>
public sealed record ExistingRelation(string Name, string RelatedTable, IReadOnlyList<string> Fields, bool EdtRelation = false);

/// <summary>
/// Changes the relations of an <c>AxTable</c> file as text, so that every line it does not
/// change stays byte for byte as it was.
/// </summary>
/// <remarks>
/// Loading the table into an <see cref="XDocument"/> and saving it again re-indented the whole
/// file (two spaces for Visual Studio's tabs) and put each <c>i:type</c> back on its element's
/// line: one relation added through <c>generate table-relation --apply-to</c> showed in TFVC as
/// +524 / -547 lines. This class reads the document only to find where to write, and writes new
/// lines in the layout and line endings the file already uses.
/// </remarks>
public static class RelationTextSplicer
{
    /// <summary>The relations <paramref name="xml"/> declares.</summary>
    public static IReadOnlyList<ExistingRelation> Read(string xml)
    {
        var relations = RelationsElement(XDocument.Parse(xml));
        return relations is null ? [] : relations.Elements()
            .Where(e => e.Name.LocalName == "AxTableRelation")
            .Select(r => new ExistingRelation(
                Child(r, "Name")?.Value.Trim() ?? "",
                Child(r, "RelatedTable")?.Value.Trim() ?? "",
                (Child(r, "Constraints")?.Elements() ?? [])
                    .Select(c => Child(c, "Field")?.Value.Trim())
                    .OfType<string>()
                    .ToList(),
                string.Equals(Child(r, "EDTRelation")?.Value.Trim(), "Yes", StringComparison.OrdinalIgnoreCase)))
            .Where(r => r.Name.Length > 0)
            .ToList();
    }

    /// <summary>
    /// The fields of <paramref name="xml"/> set to <c>IgnoreEDTRelation=Yes</c>: they need no
    /// relation, and BP does not ask for one (13,180 shipped fields, such as <c>SalesLine.ItemId</c>).
    /// </summary>
    public static IReadOnlySet<string> FieldsIgnoringEdtRelation(string xml)
        => (Child(XDocument.Parse(xml).Root, "Fields")?.Elements() ?? [])
            .Where(f => string.Equals(Child(f, "IgnoreEDTRelation")?.Value.Trim(), "Yes", StringComparison.OrdinalIgnoreCase))
            .Select(f => Child(f, "Name")?.Value.Trim())
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Add <paramref name="relations"/> at the end of the table's <c>&lt;Relations&gt;</c>, in the
    /// shape of <see cref="TableAugmentScaffolder.RelationElement"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The document is not a table, or its
    /// <c>Relations</c> block is not laid out one element per line.</exception>
    public static string Add(string xml, IReadOnlyList<TableRelationInfo> relations)
    {
        if (relations.Count == 0) return xml;
        var (lines, nl, trailing) = Split(xml);
        var doc = Parse(xml);
        var relationsEl = RelationsElement(doc)
            ?? throw new InvalidOperationException("The table has no <Relations> element to add the relations to.");
        var at = LineOf(relationsEl);
        var unit = Indent(lines[at]);
        if (unit.Length == 0) unit = "\t";

        var block = relations.SelectMany(r => RelationLines(r, unit)).ToList();
        if (!relationsEl.HasElements && lines[at].Trim() is "<Relations />" or "<Relations/>")
        {
            lines.RemoveAt(at);
            lines.InsertRange(at, [unit + "<Relations>", .. block, unit + "</Relations>"]);
        }
        else
        {
            var close = FindLine(lines, at, unit + "</Relations>")
                ?? throw new InvalidOperationException("Could not find the line that closes <Relations>; the file is not laid out one element per line.");
            lines.InsertRange(close, block);
        }
        return Join(lines, nl, trailing);
    }

    /// <summary>
    /// Mark existing relations as migrated EDT relations: add <c>EDTRelation=Yes</c>, and the
    /// field's EDT as <c>SourceEDT</c> on the constraint of that field. A relation already marked
    /// is left alone.
    /// </summary>
    /// <param name="xml">The table file.</param>
    /// <param name="relations">One entry per relation to mark: its name, field and EDT.</param>
    /// <param name="migrated">The names of the relations that were changed.</param>
    public static string Migrate(string xml, IReadOnlyList<TableRelationInfo> relations, out List<string> migrated)
    {
        migrated = [];
        if (relations.Count == 0) return xml;
        var (lines, nl, trailing) = Split(xml);
        var relationsEl = RelationsElement(Parse(xml));
        if (relationsEl is null) return xml;

        // Every edit is found in the file as it was read and applied from the bottom up, so no
        // line number goes stale. One relation can carry several fields: it is marked once, and
        // each of its constraints gets its own SourceEDT.
        var edits = new List<(int Line, bool Replace, string Text)>();
        foreach (var group in relations.GroupBy(r => r.RelationName, StringComparer.OrdinalIgnoreCase))
        {
            var el = relationsEl.Elements().FirstOrDefault(e =>
                e.Name.LocalName == "AxTableRelation"
                && string.Equals(Child(e, "Name")?.Value.Trim(), group.Key, StringComparison.OrdinalIgnoreCase));
            var flag = Child(el, "EDTRelation");
            if (el is null || string.Equals(flag?.Value.Trim(), "Yes", StringComparison.OrdinalIgnoreCase)) continue;

            // Before the first member that follows EDTRelation in the contract. Out of that order
            // the reader drops it, and the writer re-serialises the whole file to repair it.
            var next = flag ?? el.Elements().FirstOrDefault(e => !BeforeEdtRelation.Contains(e.Name.LocalName));
            if (next is null) continue;
            var line = OwnLine(lines, next);
            edits.Add((line, flag is not null, Indent(lines[line]) + Element("EDTRelation", "Yes")));

            foreach (var rel in group.DistinctBy(r => r.Field, StringComparer.OrdinalIgnoreCase))
            {
                var constraint = (Child(el, "Constraints")?.Elements() ?? []).FirstOrDefault(c =>
                    string.Equals(Child(c, "Field")?.Value.Trim(), rel.Field, StringComparison.OrdinalIgnoreCase));
                if (constraint is null || Child(constraint, "SourceEDT") is not null) continue;
                var at = OwnLine(lines, constraint.Elements().First(e => e.Name.LocalName != "Name"));
                edits.Add((at, false, Indent(lines[at]) + Element("SourceEDT", rel.Edt)));
            }
            migrated.Add(group.Key);
        }
        foreach (var (line, replace, text) in edits.OrderByDescending(e => e.Line))
        {
            if (replace) lines[line] = text;
            else lines.Insert(line, text);
        }
        return Join(lines, nl, trailing);
    }

    /// <summary>The members of a relation that precede <c>EDTRelation</c> in its contract.</summary>
    private static readonly string[] BeforeEdtRelation = ["Name", "Cardinality", "CreateNavigationPropertyMethods"];

    /// <summary>The 0-based line of an element that starts its line, or a refusal.</summary>
    private static int OwnLine(List<string> lines, XElement element)
    {
        var line = LineOf(element);
        return line < lines.Count && lines[line].TrimStart().StartsWith("<" + element.Name.LocalName, StringComparison.Ordinal)
            ? line
            : throw new InvalidOperationException($"<{element.Name.LocalName}> does not start a line; the file is not laid out one element per line.");
    }

    private static IEnumerable<string> RelationLines(TableRelationInfo r, string unit)
    {
        string L(int level, string text) => string.Concat(Enumerable.Repeat(unit, level)) + text;
        yield return L(2, "<AxTableRelation xmlns=\"\"");
        yield return L(3, "i:type=\"AxTableRelationForeignKey\">");
        yield return L(3, Element("Name", r.RelationName));
        yield return L(3, Element("Cardinality", "ZeroMore"));
        yield return L(3, Element("EDTRelation", "Yes"));
        yield return L(3, Element("RelatedTable", r.RelatedTable));
        yield return L(3, Element("RelatedTableCardinality", "ZeroOne"));
        yield return L(3, Element("RelationshipType", "Association"));
        yield return L(3, "<Constraints>");
        yield return L(4, "<AxTableRelationConstraint xmlns=\"\"");
        yield return L(5, "i:type=\"AxTableRelationConstraintField\">");
        yield return L(5, Element("Name", r.Field));
        yield return L(5, Element("SourceEDT", r.Edt));
        yield return L(5, Element("Field", r.Field));
        yield return L(5, Element("RelatedField", r.RelatedField));
        yield return L(4, "</AxTableRelationConstraint>");
        yield return L(3, "</Constraints>");
        if (!string.IsNullOrWhiteSpace(r.Index)) yield return L(3, Element("Index", r.Index!));
        yield return L(2, "</AxTableRelation>");
    }

    private static string Element(string name, string value) => $"<{name}>{SecurityElement.Escape(value)}</{name}>";

    private static XDocument Parse(string xml)
    {
        var doc = XDocument.Parse(xml, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        if (doc.Root?.Name.LocalName != "AxTable")
            throw new InvalidOperationException($"Expected an <AxTable> root, found <{doc.Root?.Name.LocalName}>.");
        return doc;
    }

    private static XElement? RelationsElement(XDocument doc) => Child(doc.Root, "Relations");

    private static XElement? Child(XElement? parent, string localName)
        => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

    /// <summary>The 0-based line an element starts on.</summary>
    private static int LineOf(XElement element)
        => ((IXmlLineInfo)element).HasLineInfo() ? ((IXmlLineInfo)element).LineNumber - 1
            : throw new InvalidOperationException("No line information.");

    private static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];

    private static int? FindLine(List<string> lines, int from, string exact)
    {
        for (var i = from; i < lines.Count; i++)
            if (lines[i].TrimEnd() == exact) return i;
        return null;
    }

    private static (List<string> Lines, string NewLine, bool Trailing) Split(string xml)
    {
        var nl = xml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        // A file with both kinds of line ending has more lines for the XML reader than for this
        // split, and an edit would land on the wrong one.
        if (nl == "\r\n" && xml.Replace("\r\n", "", StringComparison.Ordinal).AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new InvalidOperationException("The file mixes line endings; save it with one kind first.");
        var trailing = xml.EndsWith(nl, StringComparison.Ordinal);
        var body = trailing ? xml[..^nl.Length] : xml;
        return (body.Split(nl).ToList(), nl, trailing);
    }

    private static string Join(List<string> lines, string nl, bool trailing)
        => string.Join(nl, lines) + (trailing ? nl : "");
}
