// <copyright file="TableAugmentScaffolder.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>One explicit table relation derived from a field's EDT reference.</summary>
/// <param name="Field">Field on the owning table.</param>
/// <param name="Edt">The field's EDT, written as the constraint's <c>SourceEDT</c>.</param>
/// <param name="RelatedTable">Table the EDT (or an EDT it extends) references.</param>
/// <param name="RelatedField">Field on the related table the constraint binds to.</param>
/// <param name="Name">Relation name: the related table, numbered when the table already has one by that name.</param>
/// <param name="Index">The related table's index on <paramref name="RelatedField"/> (<c>RecId</c> for a surrogate key), when known.</param>
public sealed record TableRelationInfo(
    string Field, string Edt, string RelatedTable, string RelatedField, string? Name = null, string? Index = null)
{
    /// <summary>The relation's name: <see cref="Name"/>, else the related table.</summary>
    public string RelationName => string.IsNullOrWhiteSpace(Name) ? RelatedTable : Name!;
}

/// <summary>A key field for the generated find()/exists() pair.</summary>
public sealed record FindKeyField(string Field, string Type);

/// <summary>
/// Augments an EXISTING table the caller owns: explicit relations and the standard static
/// find methods. Ports the upstream MCP server's TRUDUtils-derived
/// <c>generate_object(mode="table-relation")</c> and <c>mode="find-methods"</c>
/// (d365fo-mcp-server 1.0, "port TRUDUtils generators").
/// </summary>
public static class TableAugmentScaffolder
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>Kernel-managed fields no relation is ever derived for.</summary>
    public static readonly HashSet<string> SystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "RecId", "RecVersion", "DataAreaId", "Partition", "CreatedBy", "CreatedDateTime",
        "ModifiedBy", "ModifiedDateTime", "CreatedTransactionId", "ModifiedTransactionId",
    };

    // ── Relations ────────────────────────────────────────────────────────────

    /// <summary>How far up an EDT's <c>Extends</c> chain a reference is looked for.</summary>
    private const int MaxEdtDepth = 20;

    /// <summary>As the overload with an <c>existing</c> list, without that list.</summary>
    /// <inheritdoc cref="DeriveRelations(TableDetails, Func{string, EdtInfo?}, IReadOnlyCollection{string}?, out List{string}, out List{TableRelationInfo}, Func{string, TableDetails?}?, IReadOnlyList{ExistingRelation}?, IReadOnlySet{string}?)"/>
    public static IReadOnlyList<TableRelationInfo> DeriveRelations(
        TableDetails table,
        Func<string, EdtInfo?> edtLookup,
        IReadOnlyCollection<string>? fieldFilter,
        out List<string> skipped,
        Func<string, TableDetails?>? tableLookup = null,
        IReadOnlyList<ExistingRelation>? existingRelations = null,
        IReadOnlySet<string>? ignoredFields = null)
        => DeriveRelations(table, edtLookup, fieldFilter, out skipped, out _, tableLookup, existingRelations, ignoredFields);

    /// <summary>
    /// Derive the explicit relations a table's EDT-backed fields imply, in the shape Visual
    /// Studio writes when it migrates an EDT relation (<c>BPErrorEDTNotMigrated</c>): a foreign
    /// key named after the related table, <c>EDTRelation=Yes</c>, and the field's EDT as the
    /// constraint's <c>SourceEDT</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reference and its field come from the EDT, else from the EDTs it extends: 827 of the
    /// 7,709 migrated relations in the shipped tables take their table from a parent EDT
    /// (<c>QMSExternalCalibratingVendor → VendAccount → VendTable</c>). The related field is the
    /// one a table reference names; else <c>RecId</c> for a RecId-based EDT; else the related
    /// table's one-field unique key; else, when the related table is not indexed, the field
    /// named after the EDT. A related field the indexed related table does not have is not
    /// written: the field is reported in <paramref name="skipped"/> instead.
    /// </para>
    /// <para>
    /// A field that already has a relation to the same table is not derived again. The overload
    /// with an <c>existing</c> list reports it, so that <see cref="RelationTextSplicer.Migrate"/> can add
    /// <c>EDTRelation</c> and <c>SourceEDT</c> to it.
    /// </para>
    /// </remarks>
    /// <param name="table">Owning table whose non-system, EDT-backed fields are examined.</param>
    /// <param name="edtLookup">Resolves an EDT name to its metadata, or null when unavailable.</param>
    /// <param name="fieldFilter">Optional case-insensitive field names to examine; null or empty examines all non-system fields.</param>
    /// <param name="skipped">Fields that produced no relation, with the reason. Reported only for
    /// explicitly requested fields, except a related field that does not exist, which is always reported.</param>
    /// <param name="tableLookup">Resolves a related table's details (fields, indexes), or null when unavailable.</param>
    /// <param name="existingRelations">Relations the table already has, as (name, related table, constrained fields).
    /// Null uses the relation names in <paramref name="table"/>, which carry no fields.</param>
    /// <param name="existing">The relations whose field already has a relation to the same table, named as that relation.</param>
    /// <param name="ignoredFields">Fields set to <c>IgnoreEDTRelation=Yes</c>: they need no relation and are not derived.</param>
    public static IReadOnlyList<TableRelationInfo> DeriveRelations(
        TableDetails table,
        Func<string, EdtInfo?> edtLookup,
        IReadOnlyCollection<string>? fieldFilter,
        out List<string> skipped,
        out List<TableRelationInfo> existing,
        Func<string, TableDetails?>? tableLookup = null,
        IReadOnlyList<ExistingRelation>? existingRelations = null,
        IReadOnlySet<string>? ignoredFields = null)
    {
        skipped = [];
        existing = [];
        var wanted = fieldFilter is { Count: > 0 }
            ? new HashSet<string>(fieldFilter, StringComparer.OrdinalIgnoreCase)
            : null;
        var known = existingRelations
            ?? table.Relations.Where(r => !string.IsNullOrWhiteSpace(r.RelationName))
                .Select(r => new ExistingRelation(r.RelationName!, r.ToTable, [])).ToList();
        var usedNames = known.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var related = new Dictionary<string, TableDetails?>(StringComparer.OrdinalIgnoreCase);
        TableDetails? Related(string name)
        {
            if (tableLookup is null) return null;
            if (!related.TryGetValue(name, out var d))
            {
                try { d = tableLookup(name); } catch { d = null; }
                related[name] = d;
            }
            return d;
        }

        var relations = new List<TableRelationInfo>();
        foreach (var f in table.Fields)
        {
            if (SystemFields.Contains(f.Name)) continue;
            if (wanted is not null && !wanted.Contains(f.Name)) continue;
            if (string.IsNullOrWhiteSpace(f.EdtName))
            {
                if (wanted is not null) skipped.Add($"{f.Name}: no EDT on the field");
                continue;
            }
            if (ignoredFields?.Contains(f.Name) == true)
            {
                if (wanted is not null) skipped.Add($"{f.Name}: IgnoreEDTRelation=Yes, so it needs no relation");
                continue;
            }

            var chain = EdtChain(f.EdtName!, edtLookup);
            var refTable = chain.Select(e => e.ReferenceTable).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
            if (refTable is null)
            {
                if (wanted is not null)
                    skipped.Add($"{f.Name} ({f.EdtName}): the EDT and the EDTs it extends carry no reference table, so there is "
                        + "no EDT relation to migrate. Use `d365fo modify add-relation` for a relation you want.");
                continue;
            }

            var target = Related(refTable);
            var (relatedField, index) = RelatedFieldOf(f.EdtName!, chain, target);
            // The key of the table the EDT names (CustTable.AccountNum is a CustAccount): the
            // field is what others relate to, not a relation of its own.
            if (string.Equals(refTable, table.Table.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(relatedField, f.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (wanted is not null) skipped.Add($"{f.Name} ({f.EdtName}): the EDT references this table's own {f.Name}, so it needs no relation");
                continue;
            }
            if (target is not null
                && !string.Equals(relatedField, "RecId", StringComparison.OrdinalIgnoreCase)
                && !target.Fields.Any(x => string.Equals(x.Name, relatedField, StringComparison.OrdinalIgnoreCase)))
            {
                skipped.Add($"{f.Name} ({f.EdtName}): '{refTable}' has no field '{relatedField}', so no relation was derived. "
                    + $"Use `d365fo modify add-relation {table.Table.Name} {f.Name} --related-table {refTable} --related-field <Field>`.");
                continue;
            }

            var already = known
                .Where(r => string.Equals(r.RelatedTable, refTable, StringComparison.OrdinalIgnoreCase)
                            && r.Fields.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(r => r.EdtRelation)
                .FirstOrDefault();
            if (already is not null)
            {
                existing.Add(new TableRelationInfo(f.Name, f.EdtName!, refTable, relatedField, already.Name, index));
                continue;
            }

            var name = refTable;
            for (var n = 1; usedNames.Contains(name); n++) name = refTable + n;
            usedNames.Add(name);
            relations.Add(new TableRelationInfo(f.Name, f.EdtName!, refTable, relatedField, name, index));
        }
        return relations;
    }

    /// <summary>The EDT and the EDTs it extends, nearest first; stops at an unknown EDT or a cycle.</summary>
    private static List<EdtInfo> EdtChain(string name, Func<string, EdtInfo?> edtLookup)
    {
        var chain = new List<EdtInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var next = name; !string.IsNullOrWhiteSpace(next) && chain.Count < MaxEdtDepth && seen.Add(next!);)
        {
            EdtInfo? edt;
            try { edt = edtLookup(next!); } catch { edt = null; }
            if (edt is null) break;
            chain.Add(edt);
            next = edt.Extends;
        }
        return chain;
    }

    private static (string Field, string? Index) RelatedFieldOf(string edtName, List<EdtInfo> chain, TableDetails? target)
    {
        var field = chain.Select(e => e.ReferenceField).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
        var recIdBased = chain.Any(e => string.Equals(e.Name, "RefRecId", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(e.Name, "RecId", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(e.BaseType, "Int64", StringComparison.OrdinalIgnoreCase));
        if (field is null && recIdBased) field = "RecId";
        if (string.Equals(field, "RecId", StringComparison.OrdinalIgnoreCase)) return ("RecId", "RecId");

        // The unique indexes of the related table with exactly one field, alternate key first.
        var singleKeys = (target?.Indexes ?? [])
            .Where(i => !i.AllowDuplicates && !string.IsNullOrWhiteSpace(i.FieldsCsv) && !i.FieldsCsv!.Contains(','))
            .OrderByDescending(i => i.AlternateKey)
            .ToList();
        field ??= singleKeys.FirstOrDefault()?.FieldsCsv!.Trim() ?? edtName;
        var index = singleKeys.FirstOrDefault(i => string.Equals(i.FieldsCsv!.Trim(), field, StringComparison.OrdinalIgnoreCase))?.Name;
        return (field, index);
    }

    /// <summary>
    /// Render one relation as an <c>&lt;AxTableRelation&gt;</c> element, in the shape Visual Studio
    /// writes when it migrates an EDT relation: a foreign key with <c>EDTRelation=Yes</c>, the
    /// field's EDT as <c>SourceEDT</c>, <c>RelatedTableCardinality=ZeroOne</c> (57% of the shipped
    /// migrated relations; the rest are ExactlyOne) and the related table's index when known.
    /// </summary>
    public static XElement RelationElement(TableRelationInfo rel) => new(
        "AxTableRelation",
        new XAttribute(Xsi + "type", "AxTableRelationForeignKey"),
        new XElement("Name", rel.RelationName),
        new XElement("Cardinality", "ZeroMore"),
        new XElement("EDTRelation", "Yes"),
        new XElement("RelatedTable", rel.RelatedTable),
        new XElement("RelatedTableCardinality", "ZeroOne"),
        new XElement("RelationshipType", "Association"),
        new XElement("Constraints",
            new XElement("AxTableRelationConstraint",
                new XAttribute(Xsi + "type", "AxTableRelationConstraintField"),
                new XElement("Name", rel.Field),
                new XElement("SourceEDT", rel.Edt),
                new XElement("Field", rel.Field),
                new XElement("RelatedField", rel.RelatedField))),
        string.IsNullOrWhiteSpace(rel.Index) ? null : new XElement("Index", rel.Index));

    /// <summary>
    /// Merge relations into an existing AxTable document. A relation whose name the table
    /// already declares is skipped, never duplicated. Members are re-canonicalized to
    /// serializer order afterwards — an out-of-order element is dropped SILENTLY on read.
    /// Returns the relation names actually added.
    /// </summary>
    /// <remarks>This re-serialises the document. To change a file on disk, use
    /// <see cref="RelationTextSplicer"/>, which keeps the file's formatting.</remarks>
    public static IReadOnlyList<string> MergeRelations(XDocument tableDoc, IEnumerable<TableRelationInfo> relations)
    {
        var root = tableDoc.Root ?? throw new InvalidOperationException("Empty document.");
        if (root.Name.LocalName != "AxTable")
            throw new InvalidOperationException($"Expected an <AxTable> root, found <{root.Name.LocalName}>.");

        var relationsEl = root.Element("Relations");
        if (relationsEl is null)
        {
            relationsEl = new XElement("Relations");
            root.Add(relationsEl);
        }

        var existing = relationsEl.Elements("AxTableRelation")
            .Select(r => r.Element("Name")?.Value)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = new List<string>();
        foreach (var rel in relations)
        {
            if (existing.Contains(rel.RelationName)) continue;
            relationsEl.Add(RelationElement(rel));
            added.Add(rel.RelationName);
        }

        if (added.Count > 0) ContractOrderCanonicalizer.Apply(tableDoc);
        return added;
    }

    // ── Find methods ─────────────────────────────────────────────────────────

    /// <summary>
    /// Resolve the key fields find()/exists() should select on. Preference: explicit
    /// override → the alternate-key index → the first unique index. Empty when no unique
    /// key can be determined (findRecId is still valid — RecId always exists).
    /// </summary>
    public static IReadOnlyList<FindKeyField> ResolveKeyFields(TableDetails table, IReadOnlyList<string>? @override)
    {
        string TypeOf(string fieldName)
        {
            var f = table.Fields.FirstOrDefault(x => string.Equals(x.Name, fieldName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(f?.EdtName)) return f!.EdtName!;
            return (f?.Type ?? "").ToLowerInvariant() switch
            {
                "int" or "integer" or "enum" => "int",
                "int64" => "int64",
                "real" => "real",
                "date" => "date",
                "utcdatetime" or "datetime" => "utcdatetime",
                "guid" => "guid",
                _ => "str",
            };
        }

        List<FindKeyField> ToKeys(IEnumerable<string> names) =>
            names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => new FindKeyField(n, TypeOf(n))).ToList();

        if (@override is { Count: > 0 }) return ToKeys(@override);

        var pk = table.Indexes.FirstOrDefault(i => i.AlternateKey && !string.IsNullOrWhiteSpace(i.FieldsCsv))
              ?? table.Indexes.FirstOrDefault(i => !i.AllowDuplicates && !string.IsNullOrWhiteSpace(i.FieldsCsv));
        if (pk is null) return [];
        return ToKeys(pk.FieldsCsv!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Add <c>find()</c> and <c>exist()</c>, keyed on the document's alternate key, to a table that
    /// <c>generate table</c> has just scaffolded. A temporary table (read through its buffer, not
    /// found by key) and a parameter table (which has its own <c>find()</c>) get none.
    /// </summary>
    /// <returns>The methods added, and a warning when the table has no key to find by.</returns>
    /// <remarks>
    /// Every other table of a model has them, and the separate <c>generate find-methods</c> step
    /// was skipped more often than not.
    /// </remarks>
    public static (IReadOnlyList<string> Methods, string? Warning) AddFindMethods(
        XDocument tableDoc, string tableName, TablePattern pattern, TableStorage storage)
    {
        if (storage != TableStorage.RegularTable || pattern == TablePattern.Parameter) return ([], null);
        var keys = KeyFieldsOf(tableDoc);
        if (keys.Count == 0)
            return ([], "FIND_METHODS_SKIPPED: the table has no unique key, so find() and exist() were not written. " +
                        $"Add one, then run `d365fo generate find-methods {tableName} --apply-to <table xml>`.");
        return (MergeMethods(tableDoc, tableName, BuildFindMethods(tableName, keys, includeExists: true, includeFindRecId: false)), null);
    }

    /// <summary>
    /// The warning for a regular table scaffolded with fields but no alternate key, or null. That is
    /// a table without a pattern whose key the caller did not name: one derived from the first
    /// mandatory field was wrong for every line table, and only failed on the second insert.
    /// </summary>
    public static string? MissingKeyWarning(XDocument tableDoc, string tableName, TableStorage storage)
    {
        if (storage != TableStorage.RegularTable) return null;
        var root = tableDoc.Root;
        if (root?.Element("Fields")?.HasElements != true) return null;
        if (root.Element("Indexes")?.Elements().Any(i => (string?)i.Element("AlternateKey") == "Yes") == true) return null;
        return "NO_ALTERNATE_KEY: no field list names the table's key and no pattern implies one, so no unique index was written " +
               "(BPCheckAlternateKeyAbsent reports that). Name the key with `--primary-key <FIELD>` (repeatable), or add it later: " +
               $"`d365fo modify add-index {tableName} <INDEX> --field <FIELD> --alternate-key`.";
    }

    /// <summary>
    /// The key of a table document that has just been scaffolded: the fields of its alternate-key
    /// index (else its first unique index), typed by each field's EDT, else its enum, else its base
    /// type. Empty when the document has no such index.
    /// </summary>
    /// <remarks>
    /// <c>generate table</c> writes <c>find()</c> and <c>exist()</c> from this before the table is in
    /// the index, so <see cref="ResolveKeyFields"/>, which reads the index, cannot be used.
    /// </remarks>
    public static IReadOnlyList<FindKeyField> KeyFieldsOf(XDocument tableDoc)
    {
        var root = tableDoc.Root;
        if (root is null) return [];
        static string? Child(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;
        IEnumerable<XElement> Items(string collection) =>
            root.Elements().FirstOrDefault(e => e.Name.LocalName == collection)?.Elements() ?? [];

        var indexes = Items("Indexes").ToList();
        var key = indexes.FirstOrDefault(i => Child(i, "AlternateKey") == "Yes")
                  ?? indexes.FirstOrDefault(i => Child(i, "AllowDuplicates") == "No");
        if (key is null) return [];

        var fields = Items("Fields").ToList();
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var result = new List<FindKeyField>();
        foreach (var name in (key.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields")?.Elements() ?? [])
                     .Select(f => Child(f, "DataField")).OfType<string>())
        {
            var field = fields.FirstOrDefault(f => string.Equals(Child(f, "Name"), name, StringComparison.OrdinalIgnoreCase));
            var type = field is null ? null : Child(field, "ExtendedDataType") ?? Child(field, "EnumType");
            if (string.IsNullOrWhiteSpace(type))
            {
                var axType = (string?)field?.Attribute(xsi + "type") ?? "";
                type = axType.Replace("AxTableField", "") switch
                {
                    "Int" or "Enum" => "int",
                    "Int64" => "int64",
                    "Real" => "real",
                    "Date" => "date",
                    "UtcDateTime" => "utcdatetime",
                    "Guid" => "guid",
                    _ => "str",
                };
            }
            result.Add(new FindKeyField(name, type));
        }
        return result;
    }

    /// <summary>
    /// The local buffer variable for <paramref name="table"/>: camelCase with a leading acronym
    /// lowered as a whole (<c>CustTable</c> → <c>custTable</c>, <c>XYZPilotTable</c> →
    /// <c>xyzPilotTable</c>), rather than only its first letter (<c>xYZPilotTable</c>).
    /// </summary>
    internal static string BufferName(string table)
    {
        if (table.Length == 0) return table;
        var upper = 0;
        while (upper < table.Length && char.IsUpper(table[upper])) upper++;
        // In "XYZPilot" the run is XYZP, and its last capital starts the next word.
        var lower = upper > 1 && upper < table.Length && char.IsLower(table[upper]) ? upper - 1 : Math.Max(upper, 1);
        return table[..lower].ToLowerInvariant() + table[lower..];
    }

    private static string ParamName(string field)
        => "_" + char.ToLowerInvariant(field[0]) + field[1..];

    /// <summary>The name the standard application gives the existence check (<c>CustTable::exist</c>).</summary>
    public const string DefaultExistName = "exist";

    /// <summary>
    /// Why <paramref name="existName"/> or <paramref name="bufferName"/> cannot be used, or null
    /// when both are fine (or unset).
    /// </summary>
    public static string? ValidateFindMethodNames(string? existName, string? bufferName)
    {
        if (!string.IsNullOrWhiteSpace(existName)
            && !string.Equals(existName.Trim(), "exist", StringComparison.Ordinal)
            && !string.Equals(existName.Trim(), "exists", StringComparison.Ordinal))
            return $"The existence check is named 'exist' (the standard application's convention) or 'exists', not '{existName}'.";
        if (!string.IsNullOrWhiteSpace(bufferName)
            && !System.Text.RegularExpressions.Regex.IsMatch(bufferName.Trim(), "^[A-Za-z_][A-Za-z0-9_]*$"))
            return $"'{bufferName}' is not a valid X++ variable name.";
        return null;
    }

    /// <summary>
    /// Render find()/exist()/findRecId() for a table, following Microsoft's shipped
    /// convention (selectForUpdate guard, firstonly, key null-guard) so the output compiles
    /// and matches BP expectations. When <paramref name="keys"/> is empty, key-based
    /// find()/exist() are skipped and only findRecId() is produced. The existence check is
    /// named <c>exist</c> (the standard application's spelling) unless <paramref name="existName"/>
    /// says <c>exists</c>; the local buffer is derived from the table name unless
    /// <paramref name="bufferName"/> is given.
    /// </summary>
    public static IReadOnlyList<(string Name, string Source)> BuildFindMethods(
        string tableName,
        IReadOnlyList<FindKeyField> keys,
        bool includeExists = true,
        bool includeFindRecId = true,
        string? existName = null,
        string? bufferName = null)
    {
        var buf = string.IsNullOrWhiteSpace(bufferName) ? BufferName(tableName) : bufferName!.Trim();
        var exist = string.IsNullOrWhiteSpace(existName) ? DefaultExistName : existName!.Trim();
        var methods = new List<(string, string)>();
        var forUpdateDoc = ("_forUpdate", "true to select the record for update.");

        if (keys.Count > 0)
        {
            var params_ = string.Join(", ", keys.Select(k => $"{k.Type} {ParamName(k.Field)}"));
            var guard = string.Join(" && ", keys.Select(k => ParamName(k.Field)));
            var whereClause = string.Join("", keys.Select((k, i) =>
                $"{(i == 0 ? "" : "\n           && ")}{buf}.{k.Field} == {ParamName(k.Field)}"));

            var keyDocs = keys.Select(k => (ParamName(k.Field), $"The <c>{k.Field}</c> value to look for.")).ToList();

            methods.Add(("find",
                XppDocComment.Method($"Finds the <c>{tableName}</c> record matching the supplied key.",
                    [.. keyDocs, forUpdateDoc], $"The <c>{tableName}</c> record; an empty buffer when there is none.") +
                $"public static {tableName} find({params_}, boolean _forUpdate = false)\n" +
                "{\n" +
                $"    {tableName} {buf};\n" +
                "\n" +
                $"    if ({guard})\n" +
                "    {\n" +
                $"        {buf}.selectForUpdate(_forUpdate);\n" +
                "\n" +
                $"        select firstonly {buf}\n" +
                $"            where {whereClause};\n" +
                "    }\n" +
                "\n" +
                $"    return {buf};\n" +
                "}\n"));

            if (includeExists)
            {
                var existsWhere = string.Join("", keys.Select((k, i) =>
                    $"{(i == 0 ? "" : "\n               && ")}{buf}.{k.Field} == {ParamName(k.Field)}"));
                methods.Add((exist,
                    XppDocComment.Method($"Determines whether a <c>{tableName}</c> record exists for the supplied key.",
                        keyDocs, "true if the record exists; otherwise, false.") +
                    $"public static boolean {exist}({params_})\n" +
                    "{\n" +
                    $"    return {guard}\n" +
                    $"        && (select firstonly RecId from {buf}\n" +
                    $"               where {existsWhere}).RecId != 0;\n" +
                    "}\n"));
            }
        }

        if (includeFindRecId)
        {
            methods.Add(("findRecId",
                XppDocComment.Method($"Finds the <c>{tableName}</c> record with the supplied <c>RecId</c>.",
                    [("_recId", "The <c>RecId</c> of the record to find."), forUpdateDoc],
                    $"The <c>{tableName}</c> record; an empty buffer when there is none.") +
                $"public static {tableName} findRecId(RefRecId _recId, boolean _forUpdate = false)\n" +
                "{\n" +
                $"    {tableName} {buf};\n" +
                "\n" +
                "    if (_recId)\n" +
                "    {\n" +
                $"        {buf}.selectForUpdate(_forUpdate);\n" +
                "\n" +
                $"        select firstonly {buf}\n" +
                $"            where {buf}.RecId == _recId;\n" +
                "    }\n" +
                "\n" +
                $"    return {buf};\n" +
                "}\n"));
        }

        return methods;
    }

    /// <summary>
    /// Merge methods into an existing AxTable document's <c>&lt;SourceCode&gt;</c>, first giving
    /// a table without one its class declaration and moving root-level methods into the
    /// block (<see cref="MethodModifyEngine.RepairSourceCode"/>). A method whose
    /// name the table already declares is skipped, never overwritten. Returns the method
    /// names actually added.
    /// </summary>
    public static IReadOnlyList<string> MergeMethods(
        XDocument tableDoc, string tableName, IEnumerable<(string Name, string Source)> methods)
    {
        var root = tableDoc.Root ?? throw new InvalidOperationException("Empty document.");
        if (root.Name.LocalName != "AxTable")
            throw new InvalidOperationException($"Expected an <AxTable> root, found <{root.Name.LocalName}>.");

        var ns = root.Name.Namespace;
        if (root.Element(ns + "Methods") is { } stray)
        {
            var existingMethods = root.Element(ns + "SourceCode")?.Element(ns + "Methods")?.Elements(ns + "Method") ?? [];
            var names = existingMethods.Select(m => m.Element(ns + "Name")?.Value.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var method in stray.Elements(ns + "Method"))
            {
                var name = method.Element(ns + "Name")?.Value.Trim();
                if (!string.IsNullOrEmpty(name) && !names.Add(name))
                    throw new InvalidOperationException(
                        $"Cannot repair table '{tableName}': method '{name}' has multiple definitions. Reconcile them before retrying.");
            }
        }

        MethodModifyEngine.RepairSourceCode("table", root, tableName);
        var sourceCode = root.Element("SourceCode")!;

        var methodsEl = sourceCode.Element("Methods");
        if (methodsEl is null)
        {
            methodsEl = new XElement("Methods");
            sourceCode.Add(methodsEl);
        }

        var existing = methodsEl.Elements("Method")
            .Select(m => m.Element("Name")?.Value)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = new List<string>();
        foreach (var (name, source) in methods)
        {
            if (existing.Contains(name)) continue;
            methodsEl.Add(new XElement("Method",
                new XElement("Name", name),
                new XElement("Source", new XCData(source))));
            added.Add(name);
        }

        if (added.Count > 0) ContractOrderCanonicalizer.Apply(tableDoc);
        return added;
    }
}
