using D365FO.Core.Scaffolding;

namespace D365FO.Core.Index;

/// <summary>
/// Kind-dispatched object lookup shared by the CLI (<c>get object</c>,
/// <c>get batch</c>) and the MCP adapter (<c>get_object_info</c>,
/// <c>batch_get_info</c>). Returns the object payload, or an error code +
/// message when the kind is unsupported or the object is missing.
/// </summary>
public static class ObjectLookup
{
    public const string SupportedKindsHint =
        "Use class, table, map, edt, enum, form, menu-item, menu, tile, query, view, entity, report, service, service-group, role, duty, or privilege.";

    /// <summary>
    /// Lower-case the kind and strip separators: "menu-item" → "menuitem". Shares
    /// <see cref="D365FO.Core.ObjectTypes.ObjectTypeRegistry.NormalizeKind"/> so a kind
    /// string means the same thing to the reader, the writer and the bridge.
    /// </summary>
    public static string NormalizeKind(string value)
        => D365FO.Core.ObjectTypes.ObjectTypeRegistry.NormalizeKind(value);

    public static ToolResult<object> FetchResult(MetadataRepository repo, string kind, string name, bool design = false, bool merged = false)
    {
        var normalized = NormalizeKind(kind);
        if (design && normalized != "form")
            return ToolResult<object>.Fail("BAD_INPUT", "--design is only supported for forms.");
        if (merged && normalized != "menu")
            return ToolResult<object>.Fail("BAD_INPUT", "--merged is only supported for menus.");
        if (design) return FetchFormDesign(repo, name);
        if (normalized == "query") return FetchQuery(repo, name);
        if (normalized == "view") return FetchView(repo, name);
        if (normalized is "entity" or "dataentity") return FetchEntity(repo, name);
        if (normalized == "privilege") return FetchPrivilege(repo, name);
        if (normalized == "map") return FetchMap(repo, name);
        var (data, code, message) = merged ? FetchMenu(repo, name, true) : Fetch(repo, kind, name);
        if (data is null && code is not null && code.EndsWith("_NOT_FOUND", StringComparison.Ordinal)
            && KernelTypeLookup.Result(normalized, name) is { } kernel)
            return kernel;
        return data is null
            ? ToolResult<object>.Fail(code!, message!, code == "BAD_INPUT" ? SupportedKindsHint : null)
            : ToolResult<object>.Success(data);
    }

    /// <summary>
    /// A map: its fields (each with its base type), the tables it is mapped onto and, read from the
    /// map's XML, its methods. The index keeps no map methods, so without a readable source the
    /// answer has the indexed parts and a warning.
    /// </summary>
    public static ToolResult<object> FetchMap(MetadataRepository repo, string name)
    {
        var map = repo.GetMap(name);
        if (map is null) return ToolResult<object>.Fail("MAP_NOT_FOUND", $"Map '{name}' not found.",
            NameSuggester.HintFor(repo, NameSuggester.Kind.Map, name));
        var types = new FieldBaseTypes(repo.GetEdtBaseType);
        var fields = map.Fields.Select(f => new
        {
            f.Name,
            edtName = f.EdtName,
            baseType = types.Of(f.Type, f.EdtName),
            f.Label,
        }).ToList();
        var indexed = new { map = map.Map, fields, mappedTables = map.MappedTables };
        return Enrich("map", map.Map.Name, map.Map.SourcePath, indexed, xml =>
        {
            // An index built before the map extract read i:type records every field as
            // AxMapBaseField; the XML in hand has the concrete type.
            var concrete = MapFieldTypes(xml);
            return new
            {
                map = map.Map,
                fields = map.Fields.Select(f => new
                {
                    f.Name,
                    edtName = f.EdtName,
                    baseType = types.Of(f.Type, f.EdtName)
                        ?? (concrete.TryGetValue(f.Name, out var type) ? types.Of(type, null) : null),
                    f.Label,
                }).ToList(),
                mappedTables = map.MappedTables,
                methods = D365FO.Core.Extract.MetadataExtractor.MethodSummaries(xml)
                    .Select(m => new { name = m.Name, signature = m.Signature, returnType = m.ReturnType, isStatic = m.IsStatic })
                    .ToList(),
            };
        });
    }

    /// <summary>Field name → the concrete <c>i:type</c> (<c>AxMapFieldEnum</c>, …) in a map's XML.</summary>
    private static Dictionary<string, string> MapFieldTypes(string xml)
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fields = System.Xml.Linq.XDocument.Parse(xml).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        foreach (var field in fields?.Elements() ?? [])
        {
            var name = field.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            var type = field.Attributes().FirstOrDefault(a => a.Name.LocalName == "type")?.Value;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(type)) types[name] = type;
        }
        return types;
    }

    public static ToolResult<object> FetchFormDesign(MetadataRepository repo, string name)
    {
        var form = repo.GetForm(name);
        var (xml, error, code) = AotMetadataReader.Read("form", form?.Form.Name ?? name, form?.Form.SourcePath);
        if (xml is null)
            return ToolResult<object>.Fail(code == "SOURCE_UNAVAILABLE" ? "FORM_NOT_FOUND" : code!, error!,
                "Configure the metadata roots or enable a working metadata bridge.");
        try
        {
            var design = FormDesignReader.Parse(xml);
            return design is null
                ? ToolResult<object>.Fail("NO_DESIGN", $"Form '{name}' has no Design section.")
                : ToolResult<object>.Success(design);
        }
        catch (System.Xml.XmlException ex) { return ToolResult<object>.Fail("PARSE_ERROR", $"Could not parse form XML: {ex.Message}"); }
    }

    public static ToolResult<object> FetchQuery(MetadataRepository repo, string name)
    {
        var query = repo.GetQuery(name);
        if (query is null) return ToolResult<object>.Fail("QUERY_NOT_FOUND", $"Query '{name}' not found.");
        return Enrich("query", query.Query.Name, query.Query.SourcePath, query, xml =>
        {
            var shape = AotMetadataProjection.QueryShape(xml);
            return new
            {
                query = query.Query,
                queryType = shape.QueryType,
                baseQuery = shape.BaseQuery,
                addedRanges = shape.Ranges,
                dataSources = query.DataSources,
                sources = AotMetadataProjection.QuerySources(xml),
            };
        });
    }

    /// <summary>
    /// A view: its fields (a computed column with the method that returns its SQL), its methods, and
    /// the data sources behind it. A view on a query has no data sources of its own, so they are
    /// read from the query; <c>sourcesFrom</c> names it.
    /// </summary>
    public static ToolResult<object> FetchView(MetadataRepository repo, string name)
    {
        var view = repo.GetView(name);
        if (view is null) return ToolResult<object>.Fail(D365FoErrorCodes.ViewNotFound, $"View '{name}' not found.");

        List<string> warnings = [];
        var result = Enrich("view", view.View.Name, view.View.SourcePath, view, xml =>
        {
            var metadata = AotMetadataProjection.View(xml);
            var sources = metadata.Sources;
            var queryType = metadata.QueryType;
            string? from = null, baseQuery = null;
            IReadOnlyList<QueryRangeMetadata>? addedRanges = null;
            if (sources.Count == 0 && metadata.Query is { } queryName)
            {
                var (query, error, _) = AotMetadataReader.Read("query", queryName, repo.GetQuery(queryName)?.Query.SourcePath);
                if (query is null)
                {
                    warnings.Add($"QUERY_SOURCE_UNAVAILABLE: the data sources of view '{view.View.Name}' are in query '{queryName}', which could not be read. {error}");
                }
                else
                {
                    var shape = AotMetadataProjection.QueryShape(query);
                    (from, queryType, baseQuery, addedRanges) = (queryName, shape.QueryType, shape.BaseQuery, shape.Ranges);
                    sources = AotMetadataProjection.QuerySources(query);
                }
            }

            return new
            {
                view = view.View,
                fields = metadata.Fields,
                methods = metadata.Methods,
                sourcesFrom = from,
                queryType,
                baseQuery,
                addedRanges,
                sources,
            };
        });
        return result.Ok && warnings.Count > 0 ? ToolResult<object>.Success(result.Data!, warnings) : result;
    }

    public static ToolResult<object> FetchEntity(MetadataRepository repo, string name)
    {
        var entity = repo.GetDataEntity(name);
        return entity is null
            ? ToolResult<object>.Fail("ENTITY_NOT_FOUND", $"Data entity '{name}' not found.")
            : FetchEntity(entity);
    }

    /// <summary>
    /// Enriches an entity the index already resolved. The source is read by the canonical AOT
    /// name, never the alias the caller typed (PublicEntityName / PublicCollectionName).
    /// </summary>
    public static ToolResult<object> FetchEntity(DataEntityDetails entity)
    {
        return Enrich("dataentityview", entity.Entity.Name, entity.Entity.SourcePath, entity, xml =>
        {
            var metadata = AotMetadataProjection.Entity(xml);
            return new
            {
                entity = entity.Entity,
                matchedOn = entity.MatchedOn,
                fields = metadata.Fields,
                keys = metadata.Keys,
                isPublic = metadata.IsPublic,
                dataManagementEnabled = metadata.DataManagementEnabled,
                stagingTable = metadata.StagingTable,
                methods = metadata.Methods,
            };
        });
    }

    public static ToolResult<object> FetchPrivilege(MetadataRepository repo, string name)
    {
        var privilege = repo.GetSecurityPrivilege(name);
        if (privilege is null) return ToolResult<object>.Fail("PRIVILEGE_NOT_FOUND", $"Privilege '{name}' not found.");
        return Enrich("securityprivilege", privilege.Name, null, privilege, xml => new
        {
            privilege.Name,
            privilege.Label,
            privilege.Model,
            privilege.EntryPoints,
            dataEntityPermissions = AotMetadataProjection.EntityPermissions(xml),
        });
    }

    private static ToolResult<object> Enrich(
        string kind, string name, string? sourcePath, object indexed, Func<string, object> project)
    {
        var (xml, error, code) = AotMetadataReader.Read(kind, name, sourcePath);
        if (xml is null)
            return code == "SOURCE_UNAVAILABLE"
                ? ToolResult<object>.Success(indexed,
                    [$"METADATA_SOURCE_UNAVAILABLE: returning indexed metadata only; rich properties were not read. {error}"])
                : ToolResult<object>.Fail(code!, error!, "Check metadata source access and bridge configuration.");
        try { return ToolResult<object>.Success(project(xml)); }
        catch (System.Xml.XmlException ex) { return ToolResult<object>.Fail("PARSE_ERROR", $"Could not parse {kind} XML: {ex.Message}"); }
        catch (InvalidDataException ex) { return ToolResult<object>.Fail("METADATA_READ_FAILED", ex.Message); }
    }

    public static (object? Data, string? Code, string? Message) Fetch(MetadataRepository repo, string kind, string name)
    {
        return NormalizeKind(kind) switch
        {
            "class" => Wrap(repo.GetClassDetails(name), "CLASS_NOT_FOUND", $"Class '{name}' not found."),
            "table" => WrapTable(repo, repo.GetTableDetails(name), name),
            "edt" => Wrap(repo.GetEdt(name), "EDT_NOT_FOUND", $"EDT '{name}' not found."),
            "enum" => Wrap(repo.GetEnum(name), "ENUM_NOT_FOUND", $"Enum '{name}' not found."),
            "form" => Wrap(repo.GetForm(name), "FORM_NOT_FOUND", $"Form '{name}' not found."),
            "menuitem" => Wrap(repo.GetMenuItem(name), "MENU_ITEM_NOT_FOUND", $"Menu item '{name}' not found."),
            "menu" => FetchMenu(repo, name, false),
            "tile" => FetchTile(repo, name),
            "query" => Wrap(repo.GetQuery(name), "QUERY_NOT_FOUND", $"Query '{name}' not found."),
            "view" => Wrap(repo.GetView(name), "VIEW_NOT_FOUND", $"View '{name}' not found."),
            "entity" or "dataentity" => Wrap(repo.GetDataEntity(name), "ENTITY_NOT_FOUND", $"Data entity '{name}' not found."),
            "report" => Wrap(repo.GetReport(name), "REPORT_NOT_FOUND", $"Report '{name}' not found."),
            "service" => Wrap(repo.GetService(name), "SERVICE_NOT_FOUND", $"Service '{name}' not found."),
            "servicegroup" => Wrap(repo.GetServiceGroup(name), "SERVICE_GROUP_NOT_FOUND", $"Service group '{name}' not found."),
            "role" => Wrap(repo.GetSecurityRole(name), "ROLE_NOT_FOUND", $"Role '{name}' not found."),
            "duty" => Wrap(repo.GetSecurityDuty(name), "DUTY_NOT_FOUND", $"Duty '{name}' not found."),
            "privilege" => Wrap(repo.GetSecurityPrivilege(name), "PRIVILEGE_NOT_FOUND", $"Privilege '{name}' not found."),
            _ => (null, "BAD_INPUT", $"Unsupported object kind '{kind}'."),
        };
    }

    public static (object? Data, string? Code, string? Message) FetchTile(MetadataRepository repo, string name)
    {
        var tile = repo.GetTile(name);
        if (tile is null) return (null, "TILE_NOT_FOUND", $"Tile '{name}' not found.");
        var (xml, error, code) = AotMetadataReader.Read("tile", tile.Name, tile.SourcePath);
        if (xml is null) return (null, code, error);
        try
        {
            return (new { tile, details = D365FO.Core.Scaffolding.AotMetadataProjection.Tile(xml) }, null, null);
        }
        catch (System.Xml.XmlException ex) { return (null, "PARSE_ERROR", $"Could not parse tile XML: {ex.Message}"); }
    }

    public static (object? Data, string? Code, string? Message) FetchMenu(MetadataRepository repo, string name, bool merged)
    {
        using var reader = new AotMetadataReader.Session();
        var (xml, error, code) = reader.Read("menu", name);
        if (xml is null) return (null, code == "SOURCE_UNAVAILABLE" ? "MENU_NOT_FOUND" : code, error);
        try
        {
            List<string>? extensionXml = null;
            if (merged)
            {
                extensionXml = [];
                foreach (var path in D365FO.Core.Scaffolding.AotMetadataReader.ReadMenuExtensions(name))
                {
                    var (extension, extensionError, extensionCode) = reader.Read(
                        "menuextension", Path.GetFileNameWithoutExtension(path), path);
                    if (extension is null) return (null, extensionCode, extensionError);
                    extensionXml.Add(extension);
                }
            }
            var details = D365FO.Core.Scaffolding.AotMetadataProjection.Menu(xml, extensionXml);
            return (new { menu = details, merged }, null, null);
        }
        catch (System.Xml.XmlException ex) { return (null, "PARSE_ERROR", $"Could not parse menu XML: {ex.Message}"); }
        catch (InvalidDataException ex) { return (null, "METADATA_READ_FAILED", ex.Message); }
        catch (IOException ex) { return (null, "METADATA_READ_FAILED", ex.Message); }
    }

    private static (object?, string?, string?) Wrap<T>(T? data, string code, string message) where T : class
        => data is null ? (null, code, message) : (data, null, null);

    /// <summary>
    /// A table from the index. Each field carries its <c>baseType</c>: the index records an EDT
    /// field as <c>ExtendedDataType</c>, which is not the type a caller maps or selects against.
    /// </summary>
    private static (object?, string?, string?) WrapTable(MetadataRepository repo, TableDetails? details, string name)
    {
        if (details is null) return (null, "TABLE_NOT_FOUND", $"Table '{name}' not found in index.");
        var types = new FieldBaseTypes(repo.GetEdtBaseType);
        return (new
            {
                table = details.Table,
                fields = details.Fields.Select(f => new
                {
                    f.Name,
                    f.Type,
                    f.EdtName,
                    baseType = types.Of(f.Type, f.EdtName, f.EnumType),
                    f.Label,
                    f.Mandatory,
                    f.EnumType,
                }).ToList(),
                relations = details.Relations,
                methods = details.Methods,
                indexes = details.Indexes,
                deleteActions = details.DeleteActions,
            }, null, null);
    }
}
