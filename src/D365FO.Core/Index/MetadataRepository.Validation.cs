using D365FO.Core.Bridge;
using D365FO.Core.Validation;
using Dapper;
using Microsoft.Data.Sqlite;
using System.Xml.Linq;

namespace D365FO.Core.Index;

/// <summary>
/// <see cref="IReferenceIndex"/> + <see cref="IPropertyStatsProvider"/> over the
/// SQLite index — the lookup surface used by <see cref="ReferenceResolver"/> and
/// <see cref="XppValidator"/> to prove generated code against real metadata.
/// </summary>
public sealed partial class MetadataRepository : IReferenceIndex, IPropertyStatsProvider
{
    private const int InheritanceWalkLimit = 10;

    /// <summary>Deeper than <see cref="InheritanceWalkLimit"/>: a "missing" verdict needs the whole chain.</summary>
    private const int MemberWalkLimit = 20;

    /// <inheritdoc />
    public string? StandardModelOf(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string>(@"
            SELECT m.Name FROM Classes o JOIN Models m ON m.ModelId = o.ModelId
            WHERE o.Name = @typeName COLLATE NOCASE AND m.IsCustom = 0
            UNION ALL
            SELECT m.Name FROM Tables o JOIN Models m ON m.ModelId = o.ModelId
            WHERE o.Name = @typeName COLLATE NOCASE AND m.IsCustom = 0
            LIMIT 1", new { typeName });
    }

    /// <inheritdoc />
    /// <remarks>
    /// Extensions are symbols too. An extension row does not live in any of the object tables —
    /// it records the object it EXTENDS — so <c>NumberSeqModule.Kitting</c>, an enum extension the
    /// installation ships, used to come back empty here, and <c>prepare create</c> answered
    /// "no collision" for a name that is taken, immediately before a write (upstream 0b363e5).
    /// An extension reports as <c>&lt;kind&gt;-extension</c> (<c>enum-extension</c>,
    /// <c>table-extension</c>), so callers that look for a base kind by name are unaffected.
    /// Menu items report as <c>menu-item</c>: a tile or menu entry that opens a menu item the
    /// index has never heard of is exactly what the grounding gate exists to catch, and the gate
    /// asks this method.
    /// </remarks>
    public IReadOnlyList<string> SymbolKinds(string name)
    {
        using var conn = OpenReadOnly();
        return conn.Query<string>(@"
            SELECT 'table'       AS Kind FROM Tables       WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'class'        FROM Classes      WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'edt'          FROM Edts         WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'enum'         FROM Enums        WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'form'         FROM Forms        WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'query'        FROM Queries      WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'view'         FROM Views        WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'data-entity'  FROM DataEntities WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'map'          FROM Maps         WHERE Name = @name COLLATE NOCASE
            UNION SELECT 'menu-item'    FROM MenuItems    WHERE Name = @name COLLATE NOCASE
            UNION SELECT lower(Kind) || '-extension'
                                        FROM ObjectExtensions WHERE ExtensionName = @name COLLATE NOCASE",
            new { name }).ToList();
    }

    /// <inheritdoc />
    public bool MenuItemExists(string name)
    {
        using var conn = OpenReadOnly();
        return conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM MenuItems WHERE Name = @name COLLATE NOCASE LIMIT 1",
            new { name }) > 0;
    }

    /// <summary>
    /// Test seam for the provider catalog: when set, it supplies the bridge client the enum
    /// catalog reads through instead of spawning <c>D365FO.Bridge.exe</c>; the caller owns the
    /// client. Returning null stands for an unavailable bridge.
    /// </summary>
    internal Func<BridgeClient?>? EnumCatalogClientFactory { get; set; }

    private readonly AsyncLocal<EnumMemberCatalog?> _enumCatalog = new();

    /// <inheritdoc />
    public IDisposable? BeginEnumMemberScope()
    {
        if (_enumCatalog.Value is not null) return null;
        var catalog = NewEnumCatalog();
        _enumCatalog.Value = catalog;
        return new EnumCatalogScope(this, catalog);
    }

    private EnumMemberCatalog NewEnumCatalog()
        => EnumCatalogClientFactory is { } factory
            ? new EnumMemberCatalog(factory, ownsClient: false)
            : EnumMemberCatalog.ForConfiguredBridge();

    private sealed class EnumCatalogScope(MetadataRepository owner, EnumMemberCatalog catalog) : IDisposable
    {
        public void Dispose()
        {
            if (ReferenceEquals(owner._enumCatalog.Value, catalog)) owner._enumCatalog.Value = null;
            catalog.Dispose();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Kernel enums have no AOT row to index. When the index has no enum, ask the
    /// metadata-provider enum reader, which also resolves CLR enums from the X++ support
    /// assemblies. Inside <see cref="BeginEnumMemberScope"/> every name shares one bridge client
    /// and one time budget; outside it each call opens and closes its own.
    /// A null result means neither source could authoritatively identify the enum: it is not
    /// there (NOT_FOUND), it could not be read (READ_FAILED), or the bridge is off, missing,
    /// cannot start, loses its transport, times out or reports its metadata provider unavailable.
    /// <see cref="ReferenceResolver"/>
    /// turns null into an <c>unverified-enum-member</c> warning for a kernel enum and keeps
    /// <c>unknown-type</c> as an error for any other name; a member missing from a list that was
    /// read is an <c>unknown-enum-member</c> error.
    /// </remarks>
    public bool EnumMembersAreClrNames(string enumName)
        => GetEnum(enumName) is null && _enumCatalog.Value?.IsClrSourced(enumName) == true;

    /// <inheritdoc />
    public IReadOnlyList<string>? EnumMemberNames(string enumName)
    {
        var indexed = GetEnum(enumName);
        if (indexed is not null)
            return indexed.Values.Select(value => value.Name).ToArray();

        if (_enumCatalog.Value is { } scoped) return scoped.MemberNames(enumName);
        using var oneShot = NewEnumCatalog();
        return oneShot.MemberNames(enumName);
    }

    /// <summary>
    /// Every object in the index that DECLARES a method of this name, with the signature it
    /// declared — classes and tables alike.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="FindMethod"/>, which asks whether one owner has one method.
    /// "Who else has implemented <c>validateWrite</c>, and with what signature" is the question
    /// asked before writing an override, and it was not answerable from the index at all.
    /// </remarks>
    public IReadOnlyList<MethodDeclaration> FindMethodDeclarations(string methodName, string? model = null, int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(methodName)) return Array.Empty<MethodDeclaration>();
        limit = ClampLimit(limit, 20);

        using var conn = OpenReadOnly();

        // Read through a raw reader rather than Dapper's record materialiser: SQLite columns are
        // typeless, and for a literal kind on an EMPTY result set Dapper infers byte[] and
        // refuses to bind the record. It fails only when there are no rows — the case a test on
        // an empty index hits first and a caller with data never sees. SearchMethodSource
        // documents the same trap for the FTS columns.
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.Name AS Owner, 'class' AS OwnerKind, mo.Name AS Model, m.Signature
            FROM Methods m
              JOIN Classes c ON m.ClassId = c.ClassId
              JOIN Models  mo ON mo.ModelId = c.ModelId
            WHERE m.Name = $method COLLATE NOCASE
              AND ($model IS NULL OR mo.Name = $model COLLATE NOCASE)
            UNION ALL
            SELECT t.Name AS Owner, 'table' AS OwnerKind, mo.Name AS Model, tm.Signature
            FROM TableMethods tm
              JOIN Tables t  ON tm.TableId = t.TableId
              JOIN Models mo ON mo.ModelId = t.ModelId
            WHERE tm.Name = $method COLLATE NOCASE
              AND ($model IS NULL OR mo.Name = $model COLLATE NOCASE)
            ORDER BY Owner
            LIMIT $limit";
        cmd.Parameters.AddWithValue("$method", methodName);
        cmd.Parameters.AddWithValue("$model", (object?)model ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        using var reader = cmd.ExecuteReader();
        var rows = new List<MethodDeclaration>();
        while (reader.Read())
        {
            rows.Add(new MethodDeclaration(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return rows;
    }

    /// <summary>
    /// SQL condition on a CocExtensions row: its target is not a form or something inside one.
    /// A row without a kind (inferred from the class name, or extracted before v29) passes.
    /// </summary>
    private const string NotFormCoc =
        "(TargetKind IS NULL OR TargetKind NOT IN ('form', 'formdatasource', 'formdatafield', 'formcontrol'))";

    /// <inheritdoc />
    public MethodLookup? FindMethod(string ownerName, string methodName)
    {
        using var conn = OpenReadOnly();
        var owner = ownerName;
        for (int depth = 0; depth < InheritanceWalkLimit && !string.IsNullOrEmpty(owner); depth++)
        {
            // Class methods
            var sig = conn.QueryFirstOrDefault<(long Found, string? Signature)?>(@"
                SELECT 1 AS Found, m.Signature
                FROM Methods m JOIN Classes c ON m.ClassId = c.ClassId
                WHERE c.Name = @owner COLLATE NOCASE AND m.Name = @method COLLATE NOCASE
                LIMIT 1", new { owner, method = methodName });
            if (sig is not null) return new MethodLookup(sig.Value.Signature);

            // Table methods
            sig = conn.QueryFirstOrDefault<(long Found, string? Signature)?>(@"
                SELECT 1 AS Found, tm.Signature
                FROM TableMethods tm JOIN Tables t ON tm.TableId = t.TableId
                WHERE t.Name = @owner COLLATE NOCASE AND tm.Name = @method COLLATE NOCASE
                LIMIT 1", new { owner, method = methodName });
            if (sig is not null) return new MethodLookup(sig.Value.Signature);

            // CoC wrappers / extension-added methods targeting this object. Not a form's: a
            // formDataSourceStr(VendTrans, VendTrans) wrapper names the form VendTrans, and its
            // methods are not on a VendTrans table buffer.
            var contributed = conn.Query<string?>(@"
                SELECT DISTINCT (SELECT m.Signature FROM Classes c JOIN Methods m ON m.ClassId = c.ClassId
                                 WHERE c.Name = x.ExtensionClass COLLATE NOCASE AND m.Name = x.TargetMethod COLLATE NOCASE LIMIT 1)
                FROM CocExtensions x
                WHERE x.TargetClass = @owner COLLATE NOCASE AND x.TargetMethod = @method COLLATE NOCASE
                  AND " + NotFormCoc,
                new { owner, method = methodName }).ToList();
            // Two extensions can each add a method of this name; then the signature is not known.
            if (contributed.Count > 0) return new MethodLookup(contributed.Count == 1 ? contributed[0] : null);

            // Walk the inheritance chain (classes extend classes, tables extend tables)
            var parent = conn.QueryFirstOrDefault<string?>(@"
                SELECT ExtendsName FROM Classes WHERE Name = @owner COLLATE NOCASE AND ExtendsName IS NOT NULL
                UNION SELECT TableExtends FROM Tables WHERE Name = @owner COLLATE NOCASE AND TableExtends IS NOT NULL
                LIMIT 1", new { owner });
            if (parent is null || parent.Equals(owner, StringComparison.OrdinalIgnoreCase)) return null;
            owner = parent;
        }
        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The index keeps only a signature's first line, so the declaration — modifiers, parameters,
    /// attributes — is read from the AOT file the type was extracted from.
    /// </remarks>
    public MemberResolution LookupMember(string ownerName, string memberName, DeclaringKind kind, string? ignoreExtensionClass = null)
        => LookupMember(ownerName, memberName, kind, ignoreExtensionClass, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    // seen: types whose interfaces were already followed. Source being edited can name itself, or two interfaces each other.
    private MemberResolution LookupMember(
        string ownerName, string memberName, DeclaringKind kind, string? ignoreExtensionClass, HashSet<string> seen)
    {
        var (types, methods, key, parent) = kind == DeclaringKind.Class
            ? ("Classes", "Methods", "ClassId", "ExtendsName")
            : ("Tables", "TableMethods", "TableId", "TableExtends");

        using var conn = OpenReadOnly();
        var chain = new List<string>();
        var current = ownerName;
        for (int depth = 0; depth < MemberWalkLimit; depth++)
        {
            var type = conn.QueryFirstOrDefault<(string? Name, string? Parent)>(
                $"SELECT Name, {parent} AS Parent FROM {types} WHERE Name = @current COLLATE NOCASE LIMIT 1",
                new { current });
            if (type.Name is null) break;
            chain.Add(type.Name);

            var declared = conn.QueryFirstOrDefault<(string? Name, string? SourcePath)>($@"
                SELECT m.Name, t.SourcePath
                FROM {methods} m JOIN {types} t ON m.{key} = t.{key}
                WHERE t.Name = @owner COLLATE NOCASE AND m.Name = @method COLLATE NOCASE
                LIMIT 1", new { owner = type.Name, method = memberName });
            if (declared.Name is not null)
            {
                return new MemberResolution(MemberState.Found, type.Name,
                    ReadMethodSource(declared.SourcePath, declared.Name), chain);
            }

            // Only an extension of this kind of type: a class wrapper for a class, a table
            // wrapper for a table. A row extracted before v29 has no kind and still counts.
            var contributed = conn.ExecuteScalar<long>(@"
                SELECT COUNT(1) FROM CocExtensions
                WHERE TargetClass = @owner COLLATE NOCASE AND TargetMethod = @method COLLATE NOCASE
                  AND (TargetKind IS NULL OR TargetKind = @targetKind)
                  AND (@ignore IS NULL OR ExtensionClass <> @ignore COLLATE NOCASE)",
                new { owner = type.Name, method = memberName, ignore = ignoreExtensionClass,
                      targetKind = kind == DeclaringKind.Class ? "class" : "table" });
            if (contributed > 0) return new MemberResolution(MemberState.Contributed, type.Name, null, chain);

            if (string.IsNullOrWhiteSpace(type.Parent) || type.Parent.Equals(type.Name, StringComparison.OrdinalIgnoreCase))
                return new MemberResolution(MemberState.Missing, null, null, chain)
                    { MayComeFromElsewhere = MemberMayComeFromElsewhere(conn, chain, memberName, kind, seen) };
            current = type.Parent;
        }

        // The named type, or a base of it, is not in the index. What was walked still says
        // whether the named type itself has the member.
        return chain.Count == 0 ? MemberResolution.Unknown : new MemberResolution(MemberState.Unknown, null, null, chain);
    }

    /// <summary>
    /// Whether something the member walk does not read can give a type of <paramref name="chain"/>
    /// the method: an extension method (a static method of an <c>_Extension</c> class, called on its
    /// first argument), the navigation method of a table relation, or an interface the type
    /// extends or implements. True also when that cannot be read.
    /// </summary>
    private bool MemberMayComeFromElsewhere(
        SqliteConnection conn, IReadOnlyList<string> chain, string member, DeclaringKind kind, HashSet<string> seen)
    {
        // Not matched on the first argument's type: a base type or an interface of the type serves too.
        // CROSS JOIN keeps the classes first, so the (ClassId, Name) index answers; the other order scans.
        if (conn.ExecuteScalar<long>(@"
            SELECT EXISTS (SELECT 1 FROM Classes c CROSS JOIN Methods m ON m.ClassId = c.ClassId
            WHERE c.Name LIKE '%\_Extension' ESCAPE '\'
              AND m.Name = @member COLLATE NOCASE AND m.IsStatic = 1)", new { member }) > 0) return true;

        foreach (var type in chain)
        {
            if (kind == DeclaringKind.Table)
            {
                if (conn.ExecuteScalar<long>(@"
                    SELECT COUNT(1) FROM ExtensionRelations WHERE TargetTable = @type COLLATE NOCASE
                      AND (RelationName = @member COLLATE NOCASE OR ToTable = @member COLLATE NOCASE)", new { type, member }) > 0) return true;
                var path = conn.QueryFirstOrDefault<string?>("SELECT SourcePath FROM Tables WHERE Name = @type COLLATE NOCASE LIMIT 1", new { type });
                if (HasNavigationMethod(path, member)) return true;
                continue;
            }

            if (!seen.Add(type)) continue;
            var source = conn.QueryFirstOrDefault<string?>("SELECT SourcePath FROM Classes WHERE Name = @type COLLATE NOCASE LIMIT 1", new { type });
            if (ReadSourceFile(source)?.Declaration is not { } declaration) return true;
            foreach (var contract in InterfacesOf(XppLexer.Mask(declaration)))
            {
                var found = LookupMember(contract, member, DeclaringKind.Class, null, seen);
                if (found.State != MemberState.Missing || found.MayComeFromElsewhere) return true;
            }
        }

        return false;
    }

    /// <summary>The interfaces a masked class or interface declaration names.</summary>
    private static IEnumerable<string> InterfacesOf(string declaration)
    {
        var header = System.Text.RegularExpressions.Regex.Match(declaration,
            @"\binterface\s+\w+\s+extends\s+(?<list>[^{]+)|\bimplements\s+(?<list>[^{]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return header.Success
            ? header.Groups["list"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    /// <summary>
    /// Whether a relation of the table can give it a method <paramref name="member"/>: the name comes
    /// from the relation's override, its role or its related table.
    /// </summary>
    private static bool HasNavigationMethod(string? path, string member)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return true;
        try
        {
            return System.Xml.Linq.XDocument.Load(path).Root!.Elements().Where(e => e.Name.LocalName == "Relations")
                .Elements()
                .Any(r => r.Elements().Any(e => !e.HasElements && e.Value.Equals(member, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public bool? DeclaresStaticField(string ownerName, string fieldName, DeclaringKind kind)
    {
        var (types, parent) = kind == DeclaringKind.Class ? ("Classes", "ExtendsName") : ("Tables", "TableExtends");
        using var conn = OpenReadOnly();
        var current = ownerName;
        var allRead = true;
        for (int depth = 0; depth < MemberWalkLimit; depth++)
        {
            var type = conn.QueryFirstOrDefault<(string? Name, string? Parent, string? SourcePath)>(
                $"SELECT Name, {parent} AS Parent, SourcePath FROM {types} WHERE Name = @current COLLATE NOCASE LIMIT 1",
                new { current });
            if (type.Name is null) return null;

            var declaration = ReadSourceFile(type.SourcePath)?.Declaration;
            if (declaration is null) allRead = false;
            else if (XppDeclaration.DeclaresStaticField(declaration, fieldName)) return true;

            // An extension class can add a static field, reached through the type it extends.
            foreach (var path in conn.Query<string?>(@"
                SELECT SourcePath FROM Classes WHERE Name IN
                    (SELECT ExtensionClass FROM CocExtensions WHERE TargetClass = @owner COLLATE NOCASE)", new { owner = type.Name }))
            {
                declaration = ReadSourceFile(path)?.Declaration;
                if (declaration is null) allRead = false;
                else if (XppDeclaration.DeclaresStaticField(declaration, fieldName)) return true;
            }

            if (string.IsNullOrWhiteSpace(type.Parent) || type.Parent.Equals(type.Name, StringComparison.OrdinalIgnoreCase))
                return allRead ? false : null;
            current = type.Parent;
        }
        return null;
    }

    /// <summary>The <c>[ExtensionOf]</c> classes of <paramref name="ownerName"/> that declare the method.</summary>
    public IReadOnlyList<string> GetExtensionClassesDeclaring(string ownerName, string methodName)
    {
        using var conn = OpenReadOnly();
        return conn.Query<string>(@"
            SELECT DISTINCT ExtensionClass FROM CocExtensions
            WHERE TargetClass = @ownerName COLLATE NOCASE AND TargetMethod = @methodName COLLATE NOCASE
            ORDER BY ExtensionClass", new { ownerName, methodName }).ToList();
    }

    /// <summary>Files <see cref="ReadMethodSource"/> keeps parsed; past it the cache starts over.</summary>
    private const int MethodSourceCacheLimit = 256;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, Dictionary<string, string> Methods, string? Declaration)>
        _methodSources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One method's source from its AOT file. A caller asks for many methods of one type, and
    /// the large platform files take tens of milliseconds to parse, so a file is read once
    /// until it changes.
    /// </summary>
    private string? ReadMethodSource(string? path, string methodName)
        => ReadSourceFile(path)?.Methods.GetValueOrDefault(methodName);

    private (Dictionary<string, string> Methods, string? Declaration)? ReadSourceFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            if (!_methodSources.TryGetValue(path, out var file) || file.Written != written)
            {
                var methods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var root = System.Xml.Linq.XDocument.Load(path).Root!;
                foreach (var method in root.Descendants().Where(e => e.Name.LocalName == "Method"))
                {
                    var name = method.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value;
                    var source = method.Elements().FirstOrDefault(c => c.Name.LocalName == "Source")?.Value;
                    if (name is not null && source is not null) methods.TryAdd(name, source);
                }

                if (_methodSources.Count >= MethodSourceCacheLimit) _methodSources.Clear();
                var declaration = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                    ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration")?.Value;
                _methodSources[path] = file = (written, methods, declaration);
            }

            return (file.Methods, file.Declaration);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public string? EdtOfFieldNamed(string fieldName)
    {
        using var conn = OpenReadOnly();
        return conn.ExecuteScalar<string?>(@"
            SELECT EdtName FROM TableFields
            WHERE Name = @field COLLATE NOCASE AND EdtName IS NOT NULL AND EdtName <> ''
            GROUP BY EdtName COLLATE NOCASE
            ORDER BY COUNT(*) DESC, EdtName
            LIMIT 1", new { field = fieldName });
    }

    /// <inheritdoc />
    public bool FieldExists(string tableName, string fieldName)
    {
        using var conn = OpenReadOnly();
        var owner = tableName;
        for (int depth = 0; depth < InheritanceWalkLimit && !string.IsNullOrEmpty(owner); depth++)
        {
            var found = conn.ExecuteScalar<long>(@"
                SELECT COUNT(1) FROM (
                    SELECT 1 FROM TableFields tf JOIN Tables t ON tf.TableId = t.TableId
                    WHERE t.Name = @owner COLLATE NOCASE AND tf.Name = @field COLLATE NOCASE
                    UNION ALL
                    SELECT 1 FROM ExtensionFields ef
                    WHERE ef.TargetTable = @owner COLLATE NOCASE AND ef.Name = @field COLLATE NOCASE
                    UNION ALL
                    SELECT 1 FROM ViewFields vf JOIN Views v ON vf.ViewId = v.ViewId
                    WHERE v.Name = @owner COLLATE NOCASE AND vf.Name = @field COLLATE NOCASE
                    UNION ALL
                    SELECT 1 FROM DataEntityFields def JOIN DataEntities de ON def.EntityId = de.EntityId
                    WHERE de.Name = @owner COLLATE NOCASE AND def.Name = @field COLLATE NOCASE
                    UNION ALL
                    SELECT 1 FROM MapFields mf JOIN Maps mp ON mf.MapId = mp.MapId
                    WHERE mp.Name = @owner COLLATE NOCASE AND mf.Name = @field COLLATE NOCASE
                )", new { owner, field = fieldName });
            if (found > 0) return true;

            var parent = conn.QueryFirstOrDefault<string?>(
                "SELECT TableExtends FROM Tables WHERE Name = @owner COLLATE NOCASE AND TableExtends IS NOT NULL LIMIT 1",
                new { owner });
            if (parent is null || parent.Equals(owner, StringComparison.OrdinalIgnoreCase)) return false;
            owner = parent;
        }
        return false;
    }

    /// <inheritdoc />
    public bool LabelExists(string key, string? labelFile)
    {
        if (labelFile is null)
        {
            // Legacy token (@SYS12345) — reuse the multi-format resolver.
            return ResolveLabel(key).Count > 0;
        }
        using var conn = OpenReadOnly();
        var keyWithAt = "@" + key.TrimStart('@');
        var fullToken = "@" + labelFile + ":" + key.TrimStart('@');
        var fullTokenWithoutAt = fullToken.TrimStart('@');
        return conn.ExecuteScalar<long>(@"
            SELECT COUNT(1) FROM Labels
            WHERE LabelFile = @labelFile COLLATE NOCASE
              AND Key COLLATE NOCASE IN (@key, @keyWithAt, @fullToken, @fullTokenWithoutAt)",
            new { key, keyWithAt, fullToken, fullTokenWithoutAt, labelFile }) > 0;
    }

    /// <inheritdoc />
    public bool LabelFileExists(string fileId)
    {
        using var conn = OpenReadOnly();
        return conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Labels WHERE LabelFile = @fileId COLLATE NOCASE LIMIT 1",
            new { fileId }) > 0;
    }

    // ── IPropertyStatsProvider ───────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Presence counts every observation that is not the special '(absent)'
    /// marker — this covers both the '(present)' encoding (boolean properties)
    /// and properties recorded with their actual value (e.g. TableGroup=Main).
    /// </remarks>
    public (long Present, long Total, double Ratio) GetPropertyPresenceRatio(string nodeType, string property)
    {
        using var conn = OpenReadOnly();
        var row = conn.QueryFirstOrDefault<(long Present, long Total)>(@"
            SELECT COALESCE(SUM(CASE WHEN Value != '(absent)' THEN Count ELSE 0 END), 0) AS Present,
                   COALESCE(SUM(Count), 0) AS Total
            FROM PropertyStats
            WHERE NodeType = @nodeType AND Property = @property",
            new { nodeType, property });
        return (row.Present, row.Total, row.Total > 0 ? (double)row.Present / row.Total : 0);
    }

    /// <inheritdoc />
    public IReadOnlyList<(string Value, long Count)> GetPropertyValueDistribution(string nodeType, string property, int limit = 5)
    {
        limit = ClampLimit(limit, 5);
        using var conn = OpenReadOnly();
        return conn.Query<(string Value, long Count)>(@"
            SELECT Value, SUM(Count) AS Count FROM PropertyStats
            WHERE NodeType = @nodeType AND Property = @property
              AND Value NOT IN ('(present)', '(absent)')
            GROUP BY Value ORDER BY Count DESC LIMIT @limit",
            new { nodeType, property, limit }).ToList();
    }

    /// <summary>
    /// Newest <c>Models.LastExtractedUtc</c> across all models — the staleness
    /// detector's view of "when did the index last see the workspace".
    /// </summary>
    public DateTime? GetNewestExtractTimestampUtc()
    {
        using var conn = OpenReadOnly();
        var raw = conn.ExecuteScalar<string?>("SELECT MAX(LastExtractedUtc) FROM Models");
        return DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }

    /// <summary>One model's extract bookkeeping, as the staleness check reads it.</summary>
    /// <param name="Name">Model name.</param>
    /// <param name="IsCustom">Whether the last extract classified it as custom.</param>
    /// <param name="LastExtractedUtc">When the model was last extracted, or null for a row no extract has written.</param>
    public sealed record ModelExtractState(string Name, bool IsCustom, DateTime? LastExtractedUtc);

    /// <summary>
    /// Every model's own <c>LastExtractedUtc</c>, so staleness can be judged per model rather than
    /// against the newest extract of any model.
    /// </summary>
    public IReadOnlyList<ModelExtractState> GetModelExtractStates()
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string Name, long IsCustom, string? LastExtractedUtc)>(
                "SELECT Name, IsCustom, LastExtractedUtc FROM Models ORDER BY Name")
            .Select(r => new ModelExtractState(
                r.Name,
                r.IsCustom != 0,
                DateTime.TryParse(r.LastExtractedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
                    ? dt.ToUniversalTime()
                    : null))
            .ToList();
    }

    /// <summary>True when the PropertyStats table holds at least one mined observation.</summary>
    public bool HasPropertyStats()
    {
        using var conn = OpenReadOnly();
        return conn.ExecuteScalar<long>("SELECT COUNT(1) FROM PropertyStats LIMIT 1") > 0;
    }

    /// <summary>
    /// Attributes on a class method (e.g. Hookable/Wrappable) — used by
    /// <c>prepare change</c> to determine CoC eligibility.
    /// </summary>
    public IReadOnlyList<(string AttributeName, string? RawArgs)> GetMethodAttributes(string className, string methodName)
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string AttributeName, string? RawArgs)>(@"
            SELECT a.AttributeName, a.RawArgs
            FROM ClassAttributes a JOIN Classes c ON a.ClassId = c.ClassId
            WHERE c.Name = @className COLLATE NOCASE
              AND a.MethodName = @methodName COLLATE NOCASE",
            new { className, methodName }).ToList();
    }

    /// <summary>
    /// Similar existing objects of one kind (LIKE on a name fragment) — used by
    /// <c>prepare create</c> to point the agent at patterns worth copying.
    /// </summary>
    public IReadOnlyList<(string Name, string Model)> FindSimilarObjects(string kind, string needle, int limit = 5)
    {
        limit = ClampLimit(limit, 5);
        var table = kind.ToLowerInvariant() switch
        {
            "table" => "Tables",
            "class" => "Classes",
            "edt" => "Edts",
            "enum" => "Enums",
            "form" => "Forms",
            "query" => "Queries",
            "view" => "Views",
            "data-entity" or "entity" => "DataEntities",
            "report" => "Reports",
            _ => "Classes",
        };
        using var conn = OpenReadOnly();
        return conn.Query<(string Name, string Model)>($@"
            SELECT t.Name, m.Name AS Model
            FROM {table} t JOIN Models m ON m.ModelId = t.ModelId
            WHERE t.Name LIKE @pattern ESCAPE '\'
            ORDER BY LENGTH(t.Name) LIMIT @limit",
            new { pattern = "%" + EscapeLike(needle) + "%", limit }).ToList();
    }

    // ── Property-stats mining ────────────────────────────────────────────────

    /// <summary>
    /// Mine property statistics from one extract batch. Only STANDARD
    /// (non-custom) models are mined — the stats answer "what does the standard
    /// platform do", not "what did our customizations do". Observations are
    /// buffered in memory and written in one batch per model (the upstream
    /// build-database perf optimization).
    /// </summary>
    private static void MinePropertyStats(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, ExtractBatch batch)
    {
        // Clear stale stats in both directions: a model that flipped from
        // standard to custom must not keep contributing observations.
        conn.Execute("DELETE FROM PropertyStats WHERE Model=@m", new { m = batch.Model }, tx);
        if (batch.IsCustom) return;

        var buffer = new Dictionary<(string NodeType, string Property, string Value), long>();
        void Record(string nodeType, string property, string value)
        {
            var key = (nodeType, property, value);
            buffer[key] = buffer.TryGetValue(key, out var c) ? c + 1 : 1;
        }
        static string Presence(bool present) => present ? "(present)" : "(absent)";

        foreach (var t in batch.Tables)
        {
            // Extractors default the label to the table name — same value means no real label.
            var hasLabel = !string.IsNullOrEmpty(t.Label) && !string.Equals(t.Label, t.Name, StringComparison.OrdinalIgnoreCase);
            Record("AxTable", "Label", Presence(hasLabel));
            Record("AxTable", "TableGroup", string.IsNullOrEmpty(t.TableGroup) ? "(absent)" : t.TableGroup!);
            Record("AxTable", "ClusteredIndex", Presence(!string.IsNullOrEmpty(t.ClusteredIndex)));
            Record("AxTable", "AlternateKeyIndex", Presence(t.Indexes.Any(i => i.AlternateKey)));
            Record("AxTable", "CacheLookup", string.IsNullOrEmpty(t.CacheLookup) ? "(absent)" : t.CacheLookup!);
            foreach (var f in t.Fields)
            {
                var typed = !string.IsNullOrEmpty(f.EdtName)
                    || (f.Type?.Contains("Enum", StringComparison.OrdinalIgnoreCase) ?? false);
                Record("AxTableField", "ExtendedDataType", Presence(typed));
            }
        }

        if (buffer.Count == 0) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO PropertyStats(NodeType, Property, Value, Model, Count)
                            VALUES(@nt, @p, @v, @m, @c)
                            ON CONFLICT(NodeType, Property, Value, Model) DO UPDATE SET Count = Count + excluded.Count";
        var pNt = cmd.CreateParameter(); pNt.ParameterName = "@nt"; cmd.Parameters.Add(pNt);
        var pP = cmd.CreateParameter(); pP.ParameterName = "@p"; cmd.Parameters.Add(pP);
        var pV = cmd.CreateParameter(); pV.ParameterName = "@v"; cmd.Parameters.Add(pV);
        var pM = cmd.CreateParameter(); pM.ParameterName = "@m"; pM.Value = batch.Model; cmd.Parameters.Add(pM);
        var pC = cmd.CreateParameter(); pC.ParameterName = "@c"; cmd.Parameters.Add(pC);
        cmd.Prepare();
        foreach (var ((nodeType, property, value), count) in buffer)
        {
            pNt.Value = nodeType;
            pP.Value = property;
            pV.Value = value;
            pC.Value = count;
            cmd.ExecuteNonQuery();
        }
    }
}
