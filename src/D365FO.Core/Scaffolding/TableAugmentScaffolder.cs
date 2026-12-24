// <copyright file="TableAugmentScaffolder.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>One explicit table relation derived from a field's EDT reference.</summary>
/// <param name="Field">Field on the owning table.</param>
/// <param name="Edt">The field's EDT (its name is the canonical PK field on the target).</param>
/// <param name="RelatedTable">Table the EDT references.</param>
/// <param name="RelatedField">PK field on the related table the constraint binds to.</param>
public sealed record TableRelationInfo(string Field, string Edt, string RelatedTable, string RelatedField);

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

    /// <summary>
    /// Derive the explicit relations a table's EDT-backed fields imply. For a field whose
    /// EDT declares a reference table, D365FO requires the implicit EDT relation to be
    /// migrated to an explicit <c>&lt;AxTableRelation&gt;</c> (<c>BPErrorEDTNotMigrated</c>).
    /// The related field is the one the EDT's table reference names (<c>RecId</c> for a
    /// surrogate key); an EDT that records none joins on the field named after it
    /// (<c>ItemId → InventTable.ItemId</c>).
    /// </summary>
    /// <param name="table">Owning table whose non-system, EDT-backed fields are examined.</param>
    /// <param name="edtLookup">Resolves an EDT name to its reference table and field metadata, or null when unavailable.</param>
    /// <param name="fieldFilter">Optional case-insensitive field names to examine; null or empty examines all non-system fields.</param>
    /// <param name="skipped">Fields that produced no relation, with the reason — reported
    /// only for explicitly requested fields, matching the upstream behaviour.</param>
    public static IReadOnlyList<TableRelationInfo> DeriveRelations(
        TableDetails table,
        Func<string, EdtInfo?> edtLookup,
        IReadOnlyCollection<string>? fieldFilter,
        out List<string> skipped)
    {
        skipped = [];
        var wanted = fieldFilter is { Count: > 0 }
            ? new HashSet<string>(fieldFilter, StringComparer.OrdinalIgnoreCase)
            : null;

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
            var edt = edtLookup(f.EdtName!);
            if (string.IsNullOrWhiteSpace(edt?.ReferenceTable))
            {
                if (wanted is not null) skipped.Add($"{f.Name} ({f.EdtName}): EDT carries no reference table");
                continue;
            }
            relations.Add(new TableRelationInfo(f.Name, edt!.Name, edt.ReferenceTable!,
                string.IsNullOrWhiteSpace(edt.ReferenceField) ? edt.Name : edt.ReferenceField!));
        }
        return relations;
    }

    /// <summary>
    /// Render one <c>&lt;AxTableRelation&gt;</c> element in the shape the serializer reads
    /// (concrete constraint type pinned via <c>i:type="AxTableRelationConstraintField"</c>).
    /// </summary>
    public static XElement RelationElement(TableRelationInfo rel) => new(
        "AxTableRelation",
        new XElement("Name", rel.Field),
        new XElement("Cardinality", "ZeroMore"),
        new XElement("RelatedTable", rel.RelatedTable),
        new XElement("RelatedTableCardinality", "ExactlyOne"),
        new XElement("RelationshipType", "Association"),
        new XElement("Constraints",
            new XElement("AxTableRelationConstraint",
                new XAttribute(Xsi + "type", "AxTableRelationConstraintField"),
                new XElement("Name", rel.Field),
                new XElement("Field", rel.Field),
                new XElement("RelatedField", rel.RelatedField))));

    /// <summary>
    /// Merge relations into an existing AxTable document. A relation whose name the table
    /// already declares is skipped, never duplicated. Members are re-canonicalized to
    /// serializer order afterwards — an out-of-order element is dropped SILENTLY on read.
    /// Returns the relation names actually added.
    /// </summary>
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
            if (existing.Contains(rel.Field)) continue;
            relationsEl.Add(RelationElement(rel));
            added.Add(rel.Field);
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

        if (keys.Count > 0)
        {
            var params_ = string.Join(", ", keys.Select(k => $"{k.Type} {ParamName(k.Field)}"));
            var guard = string.Join(" && ", keys.Select(k => ParamName(k.Field)));
            var whereClause = string.Join("", keys.Select((k, i) =>
                $"{(i == 0 ? "" : "\n           && ")}{buf}.{k.Field} == {ParamName(k.Field)}"));

            methods.Add(("find",
                "/// <summary>\n" +
                $"/// Finds the <c>{tableName}</c> record matching the supplied key.\n" +
                "/// </summary>\n" +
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
                    "/// <summary>\n" +
                    $"/// Determines whether a <c>{tableName}</c> record exists for the supplied key.\n" +
                    "/// </summary>\n" +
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
                "/// <summary>\n" +
                $"/// Finds the <c>{tableName}</c> record with the supplied <c>RecId</c>.\n" +
                "/// </summary>\n" +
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
