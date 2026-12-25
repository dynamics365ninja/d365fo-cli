using System.Xml.Linq;
using D365FO.Core.Bridge;

namespace D365FO.Core.Scaffolding;

/// <summary>Reads AOT XML through the metadata bridge when enabled, otherwise from the local metadata roots.</summary>
public static class AotMetadataReader
{
    private static readonly IReadOnlyDictionary<string, string> Folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["form"] = "AxForm",
        ["tile"] = "AxTile",
        ["menu"] = "AxMenu",
        ["map"] = "AxMap",
        ["menuextension"] = "AxMenuExtension",
        ["query"] = "AxQuery",
        ["view"] = "AxView",
        ["entity"] = "AxDataEntityView",
        ["dataentityview"] = "AxDataEntityView",
        ["privilege"] = "AxSecurityPrivilege",
        ["securityprivilege"] = "AxSecurityPrivilege",
    };

    /// <summary>Test seam: answers <c>readObjectXml</c> (kind, name) in place of the bridge process.</summary>
    internal static Func<string, string, System.Text.Json.Nodes.JsonObject?>? BridgeReadOverride { get; set; }

    /// <summary>Test seam: creates the bridge client a <see cref="Session"/> sends its reads through.</summary>
    internal static Func<BridgeClient>? BridgeClientFactory { get; set; }

    /// <summary>
    /// Reads several objects through one bridge process, so a read that needs more than one
    /// source (a menu and its extensions) initializes the metadata provider once.
    /// </summary>
    public sealed class Session : IDisposable
    {
        private BridgeClient? client;

        public (string? Xml, string? Error, string? Code) Read(string kind, string name, string? sourcePath = null) =>
            ReadCore(kind, name, sourcePath, this);

        internal System.Text.Json.Nodes.JsonObject? Send(string kind, string name)
        {
            if (BridgeReadOverride is { } read) return read(kind, name);
            client ??= BridgeClientFactory?.Invoke() ?? new BridgeClient(BridgeGate.DefaultOptions());
            return client.SendAsync("readObjectXml", new System.Text.Json.Nodes.JsonObject
            {
                ["kind"] = kind,
                ["name"] = name,
            }).GetAwaiter().GetResult();
        }

        public void Dispose() => client?.Dispose();
    }

    public static (string? Xml, string? Error, string? Code) Read(string kind, string name, string? sourcePath = null)
    {
        using var session = new Session();
        return session.Read(kind, name, sourcePath);
    }

    private static (string? Xml, string? Error, string? Code) ReadCore(string kind, string name, string? sourcePath, Session session)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, "An object name is required.", "BAD_INPUT");

        if (BridgeGate.ShouldTry())
        {
            if (BridgeReadOverride is null && BridgeClientFactory is null && !BridgeClient.IsAvailable())
                return (null, "The enabled metadata bridge is unavailable. Check D365FO_BRIDGE_PATH.", "METADATA_READ_FAILED");
            try
            {
                var result = session.Send(kind, name);
                if (result is null || (bool?)result["ok"] != true || (string?)result["xml"] is not { } xml)
                    return (null, $"The enabled metadata bridge could not read {kind} '{name}': " +
                        ((string?)result?["message"] ?? (string?)result?["error"] ?? "No XML returned."), "METADATA_READ_FAILED");
                return (xml, null, null);
            }
            catch (BridgeException ex) { return (null, $"Metadata bridge error: {ex.Message}", "METADATA_READ_FAILED"); }
            catch (System.ComponentModel.Win32Exception ex) { return (null, $"Could not start metadata bridge: {ex.Message}", "METADATA_READ_FAILED"); }
            catch (IOException ex) { return (null, $"Metadata bridge I/O error: {ex.Message}", "METADATA_READ_FAILED"); }
            catch (UnauthorizedAccessException ex) { return (null, $"Metadata bridge access denied: {ex.Message}", "METADATA_READ_FAILED"); }
        }

        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
        {
            return ReadFile(sourcePath);
        }

        if (!Folders.TryGetValue(kind, out var folder))
            return (null, $"Unsupported AOT metadata kind '{kind}'.", "BAD_INPUT");

        foreach (var root in MetadataRoots())
        {
            try
            {
                foreach (var directory in ModelDirectories(root))
                {
                    var candidate = Path.Combine(directory, folder, name + ".xml");
                    if (File.Exists(candidate)) return ReadFile(candidate);
                }
            }
            catch (IOException ex) { return (null, $"Could not search metadata root '{root}': {ex.Message}", "METADATA_READ_FAILED"); }
            catch (UnauthorizedAccessException ex) { return (null, $"Could not search metadata root '{root}': {ex.Message}", "METADATA_READ_FAILED"); }
        }

        return (null, $"No source XML was found for {kind} '{name}'. Run `d365fo index refresh` or configure the metadata roots.", "SOURCE_UNAVAILABLE");
    }

    /// <summary>
    /// Source files of the menu's extensions, one per extension name: when several metadata roots
    /// hold a copy of the same extension, the first root in priority order wins.
    /// </summary>
    public static IReadOnlyList<string> ReadMenuExtensions(string menuName)
    {
        var files = new List<string>();
        foreach (var root in MetadataRoots())
        {
            try
            {
                foreach (var directory in ModelDirectories(root))
                {
                    var folder = Path.Combine(directory, "AxMenuExtension");
                    if (Directory.Exists(folder))
                        files.AddRange(Directory.EnumerateFiles(folder, menuName + ".*.xml", SearchOption.TopDirectoryOnly));
                }
            }
            catch (UnauthorizedAccessException ex) { throw new IOException($"Could not enumerate menu extensions in '{root}': {ex.Message}", ex); }
        }
        return files
            .DistinctBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Every XML file in the <paramref name="axFolder"/> folder (such as <c>AxMenu</c>) of every model
    /// under the metadata roots, one per file name: the first root in priority order wins.
    /// </summary>
    public static IReadOnlyList<string> ListMetadataFiles(string axFolder) => ListMetadataFiles(axFolder, MetadataRoots());

    internal static IReadOnlyList<string> ListMetadataFiles(string axFolder, IEnumerable<string> roots)
    {
        var files = new List<string>();
        foreach (var root in roots)
        {
            try
            {
                foreach (var directory in ModelDirectories(root))
                {
                    var folder = Path.Combine(directory, axFolder);
                    if (Directory.Exists(folder))
                        files.AddRange(Directory.EnumerateFiles(folder, "*.xml", SearchOption.TopDirectoryOnly));
                }
            }
            catch (UnauthorizedAccessException ex) { throw new IOException($"Could not enumerate {axFolder} in '{root}': {ex.Message}", ex); }
        }
        return files
            .DistinctBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<string> MetadataRoots()
    {
        var settings = D365FoSettings.FromEnvironment();
        return settings.CustomPackagesPaths.Append(settings.PackagesPath)
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The root itself (a model folder), every package below it, and every model folder inside
    /// each package. A package's models need not share its name (<c>&lt;Package&gt;/&lt;Model&gt;/Ax*</c>),
    /// so every model is visited — the layout <see cref="D365FO.Core.Extract.MetadataExtractor"/> indexes.
    /// </summary>
    private static IEnumerable<string> ModelDirectories(string root)
    {
        yield return root;
        foreach (var package in Directory.EnumerateDirectories(root))
        {
            if (D365FO.Core.Extract.MetadataExtractor.SkipFormAdaptorPackage(Path.GetFileName(package))) continue;
            yield return package;
            foreach (var model in Directory.EnumerateDirectories(package))
                if (!D365FO.Core.Extract.MetadataExtractor.SkipFormAdaptorPackage(Path.GetFileName(model)))
                    yield return model;
        }
    }

    private static (string? Xml, string? Error, string? Code) ReadFile(string path)
    {
        try { return (File.ReadAllText(path), null, null); }
        catch (IOException ex) { return (null, $"Could not read '{path}': {ex.Message}", "METADATA_READ_FAILED"); }
        catch (UnauthorizedAccessException ex) { return (null, $"Could not read '{path}': {ex.Message}", "METADATA_READ_FAILED"); }
    }
}

public sealed record QueryRangeMetadata(string DataSource, string Field, string? Value, string? Status);
public sealed record QuerySortMetadata(string DataSource, string Field, string? Direction);
/// <summary>
/// One data source, in tree order: <see cref="Parent"/> is the data source it hangs under.
/// Lists that are empty for most data sources are null when they are empty.
/// </summary>
public sealed record QuerySourceMetadata(string Name, bool? DynamicFields, IReadOnlyList<QueryRangeMetadata> Ranges, IReadOnlyList<QuerySortMetadata> SortFields)
{
    public string? Table { get; init; }
    public string? Parent { get; init; }

    /// <summary>How it joins its parent; <c>InnerJoin</c> when the XML leaves the default out. Null on a root.</summary>
    public string? JoinMode { get; init; }

    /// <summary>Only when false: the data source is switched off.</summary>
    public bool? Enabled { get; init; }

    /// <summary>Only when true: a derived table of the parent (table inheritance), not a join.</summary>
    public bool? Derived { get; init; }

    /// <summary>How a union query adds this root: <c>Union</c> or <c>UnionAll</c>.</summary>
    public string? UnionType { get; init; }
    public bool? FirstOnly { get; init; }

    /// <summary>Only when true: the XML's <c>UseRelations</c>, a join that takes its condition from table relations.</summary>
    public bool? UseRelations { get; init; }
    public IReadOnlyList<QueryRelationMetadata>? Relations { get; init; }
    public IReadOnlyList<QueryFieldMetadata>? GroupBy { get; init; }
    public IReadOnlyList<QueryHavingMetadata>? Having { get; init; }
}

/// <summary>
/// A join condition: <paramref name="Field"/> of the data source itself equals
/// <paramref name="JoinField"/> of <paramref name="JoinDataSource"/>; or
/// <paramref name="RelationName"/>, a relation declared on a table.
/// </summary>
public sealed record QueryRelationMetadata(string? JoinDataSource, string? JoinField, string? Field, string? RelationName);
public sealed record QueryFieldMetadata(string DataSource, string Field);
public sealed record QueryHavingMetadata(string DataSource, string Field, string? Aggregation, string? Value);

/// <summary>What a query says outside its data sources.</summary>
/// <param name="QueryType"><c>Union</c>, or null for a join.</param>
/// <param name="BaseQuery">The query a composite query is built on.</param>
/// <param name="Ranges">The ranges a composite query adds.</param>
public sealed record QueryShapeMetadata(string? QueryType, string? BaseQuery, IReadOnlyList<QueryRangeMetadata>? Ranges);

/// <summary>A view field. <paramref name="ViewMethod"/> is the method that returns a computed column's SQL.</summary>
public sealed record ViewFieldMetadata(string Name, string? DataSource, string? DataField, string? Aggregation, bool? Computed, string? ViewMethod, string? Type);
public sealed record ViewMetadata(string? Query, IReadOnlyList<ViewFieldMetadata> Fields, IReadOnlyList<QuerySourceMetadata> Sources, string? QueryType, IReadOnlyList<string>? Methods);

public sealed record EntityKeyMetadata(string Name, IReadOnlyList<string> Fields);
public sealed record EntityMethodMetadata(string Name);
public sealed record EntityFieldMetadata(string Name, string? DataSource, string? DataField, bool IsMandatory, bool IsReadOnly, bool? AllowEdit);
public sealed record EntityMetadata(string Name, bool? IsPublic, bool? DataManagementEnabled, string? StagingTable, IReadOnlyList<EntityKeyMetadata> Keys, IReadOnlyList<EntityMethodMetadata> Methods, IReadOnlyList<EntityFieldMetadata> Fields);
public sealed record EntityPermissionMetadata(string Entity, string? Read, string? Create, string? Update, string? Delete, string? Correct);

public sealed record MenuNodeMetadata(string Name, string? Type, string? Label, string? MenuItemName, string? MenuItemType, string? MenuName, string? Tile, IReadOnlyList<MenuNodeMetadata> Children);
public sealed record TileMetadata(string Name, string? Query, string? TileDisplay, string? TileSize, string? Type);
public sealed record MenuMetadata(string Name, string? Label, string? ConfigurationKey, IReadOnlyList<MenuNodeMetadata> Elements);

internal static class AotXml
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>
    /// The element's text, or null when it is absent or serialized as a null scalar
    /// (<c>xsi:nil="true"</c>, as the bridge writes it); an empty element stays an empty string.
    /// </summary>
    public static string? Scalar(XElement? element) =>
        element is null || (element.Attribute(Xsi + "nil")?.Value is "true" or "1") ? null : element.Value;
}

/// <summary>Small local-name-based readers for metadata properties needed by get commands.</summary>
public static class AotMetadataProjection
{
    private static string? Value(XElement? element, string name) => AotXml.Scalar(element?.Elements().FirstOrDefault(e => e.Name.LocalName == name));
    private static XElement? Child(XElement element, string name) => element.Elements().FirstOrDefault(e => e.Name.LocalName == name);
    private static bool? YesNo(XElement? parent, string name) => Value(parent, name) is { } v
        ? v.Equals("Yes", StringComparison.OrdinalIgnoreCase) ? true
        : v.Equals("No", StringComparison.OrdinalIgnoreCase) ? false : null
        : null;

    public static IReadOnlyList<QuerySourceMetadata> QuerySources(string xml) => QuerySources(XDocument.Parse(xml).Root);

    private static IReadOnlyList<QuerySourceMetadata> QuerySources(XElement? query)
        => query is null || Child(query, "DataSources") is not { } dataSources
            ? []
            : dataSources.Elements().SelectMany(s => ReadQuerySource(s, null)).ToList();

    public static QueryShapeMetadata QueryShape(string xml)
    {
        var root = XDocument.Parse(xml).Root;
        return new QueryShapeMetadata(
            NonEmpty(Value(root, "QueryType")),
            NonEmpty(Value(root, "Query")),
            // Only a composite query has ranges outside its data sources.
            root is null ? null : List(root, "Ranges", r => new QueryRangeMetadata(
                Value(r, "DataSource") ?? "", Value(r, "Field") ?? Value(r, "Name") ?? "", Value(r, "Value"), Value(r, "Status"))));
    }

    public static ViewMetadata View(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("View XML has no root element.");
        var fields = Child(root, "Fields")?.Elements().Select(f =>
        {
            // A few old views name the method in <Method>.
            var method = NonEmpty(Value(f, "ViewMethod")) ?? NonEmpty(Value(f, "Method"));
            var type = f.Attributes().FirstOrDefault(a => a.Name.LocalName == "type")?.Value;
            var at = type?.IndexOf("Computed", StringComparison.Ordinal) ?? -1;
            var computed = method is not null || at >= 0;
            return new ViewFieldMetadata(
                Value(f, "Name") ?? "", NonEmpty(Value(f, "DataSource")), NonEmpty(Value(f, "DataField")),
                Value(f, "Aggregation") is { Length: > 0 } a && a != "None" ? a : null,
                computed ? true : null, method,
                computed ? NonEmpty(Value(f, "ExtendedDataType")) ?? NonEmpty(Value(f, "EnumType")) ?? (at >= 0 ? type![(at + 8)..] : null) : null);
        }).ToList() ?? [];
        var metadata = Child(root, "ViewMetadata");
        return new ViewMetadata(
            NonEmpty(Value(root, "Query")), fields, QuerySources(metadata), NonEmpty(Value(metadata, "QueryType")),
            Child(root, "SourceCode") is { } code ? List(code, "Methods", m => Value(m, "Name") ?? "") : null);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The children of a collection element; null when there are none.</summary>
    private static IReadOnlyList<T>? List<T>(XElement parent, string collection, Func<XElement, T> read)
        => Child(parent, collection)?.Elements().Select(read).ToList() is { Count: > 0 } items ? items : null;

    private static IEnumerable<QuerySourceMetadata> ReadQuerySource(XElement source, string? parent)
    {
        var name = Value(source, "Name") ?? "";
        var ranges = Child(source, "Ranges")?.Elements().Select(r =>
            new QueryRangeMetadata(name, Value(r, "Field") ?? Value(r, "Name") ?? "", Value(r, "Value"), Value(r, "Status"))).ToList() ?? [];
        var sorts = Child(source, "OrderBy")?.Elements().Select(o =>
            new QuerySortMetadata(Value(o, "DataSource") ?? name, Value(o, "Field") ?? Value(o, "Name") ?? "", Value(o, "Direction"))).ToList() ?? [];
        var derived = source.Parent?.Name.LocalName == "DerivedDataSources";
        yield return new QuerySourceMetadata(name, YesNo(source, "DynamicFields"), ranges, sorts)
        {
            Table = NonEmpty(Value(source, "Table")),
            Parent = parent,
            Derived = derived ? true : null,
            JoinMode = parent is null || derived ? null : NonEmpty(Value(source, "JoinMode")) ?? "InnerJoin",
            Enabled = YesNo(source, "Enabled") == false ? false : null,
            UnionType = NonEmpty(Value(source, "UnionType")),
            FirstOnly = YesNo(source, "FirstOnly") == true ? true : null,
            UseRelations = YesNo(source, "UseRelations") == true ? true : null,
            // The XML's Field is the join side and RelatedField this data source: so in every shipped
            // query and view where the two names say which table they belong to.
            Relations = List(source, "Relations", r => new QueryRelationMetadata(
                NonEmpty(Value(r, "JoinDataSource")), NonEmpty(Value(r, "Field")), NonEmpty(Value(r, "RelatedField")), NonEmpty(Value(r, "JoinRelationName")))),
            GroupBy = List(source, "GroupBy", g => new QueryFieldMetadata(Value(g, "DataSource") ?? name, Value(g, "Field") ?? Value(g, "Name") ?? "")),
            Having = List(source, "Having", h => new QueryHavingMetadata(
                Value(h, "DataSource") ?? name, Value(h, "Field") ?? Value(h, "Name") ?? "", NonEmpty(Value(h, "Type")), Value(h, "Value"))),
        };
        foreach (var nested in source.Elements().Where(e => e.Name.LocalName is "DataSources" or "DerivedDataSources"))
            foreach (var child in nested.Elements())
                foreach (var result in ReadQuerySource(child, name))
                    yield return result;
    }

    public static EntityMetadata Entity(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("Entity XML has no root element.");
        var keys = Child(root, "Keys")?.Elements().Select(k => new EntityKeyMetadata(
            Value(k, "Name") ?? "",
            Child(k, "Fields")?.Elements().Select(f => Value(f, "DataField") ?? Value(f, "Field") ?? "").Where(s => s.Length > 0).ToList() ?? [])).ToList() ?? [];
        var methods = Child(Child(root, "SourceCode") ?? root, "Methods")?.Elements()
            .SelectMany(m => m.Elements().Where(n => n.Name.LocalName == "Name").Select(n => n.Value))
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => new EntityMethodMetadata(n)).ToList() ?? [];
        var fields = Child(root, "Fields")?.Elements().Select(f => new EntityFieldMetadata(
            Value(f, "Name") ?? "",
            Value(f, "DataSource"),
            Value(f, "DataField"),
            YesNo(f, "IsMandatory") == true || YesNo(f, "Mandatory") == true,
            YesNo(f, "AllowEdit") == false || YesNo(f, "IsReadOnly") == true,
            YesNo(f, "AllowEdit"))).ToList() ?? [];
        return new EntityMetadata(
            Value(root, "Name") ?? "",
            YesNo(root, "IsPublic"),
            YesNo(root, "DataManagementEnabled"),
            Value(root, "DataManagementStagingTable") ?? Value(root, "StagingTable"),
            keys, methods, fields);
    }

    public static IReadOnlyList<EntityPermissionMetadata> EntityPermissions(string xml)
    {
        var root = XDocument.Parse(xml).Root;
        return Child(root!, "DataEntityPermissions")?.Elements().Select(p =>
        {
            var grant = Child(p, "Grant");
            return new EntityPermissionMetadata(
                Value(p, "Name") ?? "",
                Value(grant!, "Read"),
                Value(grant!, "Create"),
                Value(grant!, "Update"),
                Value(grant!, "Delete"),
                Value(grant!, "Correct"));
        }).ToList() ?? [];
    }

    public static TileMetadata Tile(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("Tile XML has no root element.");
        return new TileMetadata(
            Value(root, "Name") ?? "",
            Value(root, "Query"),
            Value(root, "TileDisplay"),
            Value(root, "Size") ?? Value(root, "TileSize"),
            Value(root, "Type"));
    }

    public static MenuMetadata Menu(string xml, IEnumerable<string>? extensionXml = null)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("Menu XML has no root element.");
        if (extensionXml is not null)
        {
            var extensions = extensionXml.Select(x => XDocument.Parse(x).Root
                ?? throw new InvalidDataException("Menu extension XML has no root element.")).ToList();
            foreach (var extension in extensions)
            {
                var customizations = Child(extension, "Customizations");
                if (customizations is not null &&
                    (customizations.HasElements || !string.IsNullOrWhiteSpace(customizations.Value)))
                    throw new InvalidDataException(
                        $"Menu extension '{Value(extension, "Name")}' contains customizations, which are not supported when merging menus.");
            }
            var elements = Child(root, "Elements");
            if (elements is null)
            {
                elements = new XElement(root.Name.Namespace + "Elements");
                root.Add(elements);
            }
            var pending = extensions.SelectMany(e => Child(e, "Elements")?.Elements() ?? [])
                .ToList();
            var anchors = new Dictionary<(XElement Container, string Position, string Sibling), XElement>();
            while (pending.Count > 0)
            {
                var progressed = false;
                foreach (var wrapper in pending.ToList())
                {
                    var parent = Value(wrapper, "Parent");
                    var container = string.IsNullOrEmpty(parent) ? elements : FindMenuElement(elements, parent);
                    if (container is null) continue;
                    if (!string.IsNullOrEmpty(parent))
                    {
                        var children = Child(container, "Elements");
                        if (children is null)
                        {
                            children = new XElement(container.Name.Namespace + "Elements");
                            container.Add(children);
                        }
                        container = children;
                    }
                    var node = Child(wrapper, "MenuElement")
                        ?? throw new InvalidDataException("Menu extension element has no MenuElement.");
                    var name = Value(node, "Name");
                    if (string.IsNullOrEmpty(name))
                        throw new InvalidDataException("Menu extension element has no name.");
                    if (container.Elements().Any(e => string.Equals(Value(e, "Name"), name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException($"Menu extension adds duplicate element '{name}'.");

                    var position = Value(wrapper, "PositionType") ?? "End";
                    var sibling = Value(wrapper, "PreviousSibling") ?? "";
                    var key = (container, position, sibling);
                    XElement? anchor = null;
                    if (position == "AfterItem")
                    {
                        if (string.IsNullOrEmpty(sibling))
                            throw new InvalidDataException($"Menu element '{name}' uses AfterItem without PreviousSibling.");
                        anchor = container.Elements().FirstOrDefault(e =>
                            string.Equals(Value(e, "Name"), sibling, StringComparison.OrdinalIgnoreCase));
                        if (anchor is null) continue;
                    }
                    var added = new XElement(node) { Name = node.Name.Namespace + "AxMenuElement" };
                    if (position is "Begin" or "AfterItem")
                    {
                        if (anchors.TryGetValue(key, out var last)) last.AddAfterSelf(added);
                        else if (anchor is not null) anchor.AddAfterSelf(added);
                        else container.AddFirst(added);
                        anchors[key] = added;
                    }
                    else if (position == "End") container.Add(added);
                    else throw new InvalidDataException($"Unsupported menu extension position '{position}'.");
                    pending.Remove(wrapper);
                    progressed = true;
                }
                if (!progressed)
                    throw new InvalidDataException(
                        $"Could not place menu extension element '{Value(Child(pending[0], "MenuElement"), "Name")}': " +
                        $"parent '{Value(pending[0], "Parent")}' or previous sibling '{Value(pending[0], "PreviousSibling")}' was not found.");
            }
            foreach (var extension in extensions)
            {
                foreach (var modification in Child(extension, "MenuElementModifications")?.Elements() ?? [])
                {
                    var parent = Value(modification, "Parent");
                    var scope = string.IsNullOrEmpty(parent) ? elements
                        : FindMenuElement(elements, parent)
                          ?? throw new InvalidDataException($"Menu modification parent '{parent}' was not found.");
                    var name = Value(modification, "Name")
                        ?? throw new InvalidDataException("Menu element modification has no name.");
                    var target = FindMenuElement(scope, name, directChildrenOnly: !string.IsNullOrEmpty(parent))
                        ?? throw new InvalidDataException($"Menu modification target '{name}' was not found.");
                    ApplyProperties(target, modification);
                }
                ApplyProperties(root, extension);
            }
        }
        var nodes = Child(root, "Elements")?.Elements().Select(ReadMenuNode).ToList() ?? [];
        return new MenuMetadata(Value(root, "Name") ?? "", Value(root, "Label"), Value(root, "ConfigurationKey"), nodes);
    }

    private static XElement? FindMenuElement(XElement container, string name, bool directChildrenOnly = false)
    {
        var candidates = directChildrenOnly ? Child(container, "Elements")?.Elements() ?? [] : container.Descendants();
        var matches = candidates.Where(e =>
            e.Name.LocalName is "AxMenuElement" or "MenuElement" &&
            string.Equals(Value(e, "Name"), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1)
            throw new InvalidDataException($"Menu element '{name}' is ambiguous; specify its parent.");
        return matches.SingleOrDefault();
    }

    private static void ApplyProperties(XElement target, XElement modification)
    {
        foreach (var property in Child(modification, "PropertyModifications")?.Elements() ?? [])
        {
            var name = Value(property, "Name")
                ?? throw new InvalidDataException("Menu property modification has no name.");
            var value = Value(property, "Value")
                ?? throw new InvalidDataException($"Menu property modification '{name}' has no value.");
            var existing = Child(target, name);
            if (existing is not null) existing.Value = value;
            else target.Add(new XElement(target.Name.Namespace + name, value));
        }
    }

    private static MenuNodeMetadata ReadMenuNode(XElement e)
    {
        var type = e.Attributes().FirstOrDefault(a => a.Name.LocalName == "type")?.Value;
        type = type?.Replace("AxMenuElement", "", StringComparison.Ordinal);
        return new MenuNodeMetadata(
            Value(e, "Name") ?? "",
            type,
            Value(e, "Label"),
            Value(e, "MenuItemName"),
            Value(e, "MenuItemType"),
            Value(e, "MenuName"),
            Value(e, "Tile"),
            Child(e, "Elements")?.Elements().Select(ReadMenuNode).ToList() ?? []);
    }

}
