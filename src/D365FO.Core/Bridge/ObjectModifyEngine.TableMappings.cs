// <copyright file="ObjectModifyEngine.TableMappings.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Bridge;

/// <summary>
/// Full-text indexes of a table and the maps a table is mapped to
/// (<c>modify add-full-text-index</c>, <c>remove-full-text-index</c>, <c>add-mapping</c>,
/// <c>remove-mapping</c>).
/// </summary>
/// <remarks>
/// Shapes as the standard application ships them. <c>CatDisplayCategoryTable</c> has an
/// <c>AxTableFullTextIndex</c> under <c>FullTextIndexes</c>: <c>Name</c> and <c>Fields</c> of
/// <c>AxTableIndexField</c>/<c>DataField</c>, like a normal index. <c>CustTrans</c> maps to
/// <c>CustVendTrans</c> through an <c>AxTableMapping</c> under <c>Mappings</c>:
/// <c>MappingTable</c> is the map, and each <c>AxTableMappingConnection</c> pairs a
/// <c>MapField</c> of the map with the <c>MapFieldTo</c> field of the table
/// (<c>BankLCLine</c> ← <c>BankLCExportLine</c>). A table extension has both collections, so
/// a table of another model gets them in its extension.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private static readonly IReadOnlySet<Operation> TableMappingOperations = new HashSet<Operation>
    {
        Operation.AddFullTextIndex, Operation.RemoveFullTextIndex, Operation.AddMapping, Operation.RemoveMapping,
    };

    /// <summary>The refusal for a full-text index or mapping request that cannot be applied, or null.</summary>
    private static ToolResult<object>? ValidateTableMappingRequest(ModifyRequest request, string kind)
    {
        if (!TableMappingOperations.Contains(request.Operation)) return null;
        var command = CommandNameFor(request.Operation);
        if (kind != "table")
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify {command}` applies to tables, not {kind}.");
        if (string.IsNullOrWhiteSpace(request.Member))
        {
            var what = request.Operation is Operation.AddMapping or Operation.RemoveMapping ? "map" : "full-text index";
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The {what} name is required for `modify {command}`.");
        }
        if (request.Operation == Operation.AddFullTextIndex && (request.Fields?.Count ?? 0) == 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--field is required for `modify add-full-text-index` (repeatable).");
        if (request.Operation == Operation.AddMapping)
        {
            if ((request.Fields?.Count ?? 0) == 0)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--connect <MapField>=<TableField> is required for `modify add-mapping` (repeatable).");
            }
            foreach (var connection in request.Fields!)
            {
                var parts = connection.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                {
                    return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"--connect '{connection}' is not <MapField>=<TableField>.",
                        "The left side is the field of the map, the right side the field of the table.");
                }
            }
        }
        return null;
    }

    private static (object?, ToolResult<object>?) AddFullTextIndex(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, BridgeClient client)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var name = request.Member.Trim();
        var indexes = EnsureCollection(root, "FullTextIndexes");

        if (HasNamed(indexes, "Name", name))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Full-text index '{name}' already exists on {target.Name}.",
                $"Drop it first with `d365fo modify remove-full-text-index {request.ObjectName} {name}`."));
        }

        // SQL Server allows one full-text index per table.
        var existing = indexes.Elements().Select(e => LocalValue(e, "Name")).FirstOrDefault();
        var owner = target.Name;
        if (existing is null && target.IsExtension)
        {
            // The one the base table has counts too. A base table that cannot be read checks nothing.
            var (baseTable, _, _) = ReadObjectDocument(client, "table", request.ObjectName);
            existing = baseTable?.Root!.Elements().Where(e => e.Name.LocalName == "FullTextIndexes").Elements()
                .Select(e => LocalValue(e, "Name")).FirstOrDefault();
            owner = request.ObjectName;
        }
        if (existing is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{owner} already has full-text index '{existing}', and a table can have only one.",
                $"Add the fields to '{existing}', or remove it first, in the model that owns it."));
        }

        var fields = request.Fields!.Select(f => f.Trim()).ToList();
        var missing = MissingTableFields(doc, request, target, repo, fields);
        if (missing.Count > 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                $"{request.ObjectName} has no field named {string.Join(", ", missing.Select(m => $"'{m}'"))}.",
                $"See the real field list with `d365fo get table {request.ObjectName}`."));
        }

        indexes.Add(new XElement(ns + "AxTableFullTextIndex",
            new XElement(ns + "Name", name),
            new XElement(ns + "Fields", fields.Select(f =>
                new XElement(ns + "AxTableIndexField", new XElement(ns + "DataField", f))))));

        return (new { fullTextIndex = name, fields }, null);
    }

    private static (object?, ToolResult<object>?) AddMapping(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var map = request.Member.Trim();
        var connections = request.Fields!
            .Select(c => c.Split('=', 2, StringSplitOptions.TrimEntries))
            .Select(p => (MapField: p[0], TableField: p[1]))
            .ToList();

        var missing = MissingTableFields(doc, request, target, repo, connections.Select(c => c.TableField).ToList());
        if (missing.Count > 0)
        {
            // Unlike an index, a mapping can name a field the table inherits.
            var parent = target.IsExtension ? request.ObjectName : LocalValue(root, "Extends");
            if (!string.IsNullOrWhiteSpace(parent))
            {
                var inherited = FieldsThroughInheritance(parent!, repo);
                missing = inherited is null ? [] : missing.Where(f => !inherited.Contains(f)).ToList();
            }
        }
        if (missing.Count > 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                $"{request.ObjectName} has no field named {string.Join(", ", missing.Select(m => $"'{m}'"))}.",
                $"See the real field list with `d365fo get table {request.ObjectName}`."));
        }

        MapDetails? mapDetails = null;
        if (repo is not null)
        {
            try { mapDetails = repo.GetMap(map); } catch { /* checked below as unknown */ }
            if (mapDetails is null)
            {
                warnings.Add($"MAP_NOT_INDEXED: map '{map}' is not in the index. The mapping was written as given.");
            }
            else
            {
                map = mapDetails.Map.Name;
                var unknown = connections.Where(c => !mapDetails.Fields.Any(f =>
                    string.Equals(f.Name, c.MapField, StringComparison.OrdinalIgnoreCase))).Select(c => c.MapField).ToList();
                if (unknown.Count > 0)
                {
                    return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                        $"Map {map} has no field named {string.Join(", ", unknown.Select(m => $"'{m}'"))}.",
                        $"Its fields: {string.Join(", ", mapDetails.Fields.Select(f => f.Name))}."));
                }
            }
        }

        var mappings = EnsureCollection(root, "Mappings");
        var mapping = mappings.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "MappingTable"), map, StringComparison.OrdinalIgnoreCase));
        var created = mapping is null;
        if (mapping is null)
        {
            mapping = new XElement(ns + "AxTableMapping", new XElement(ns + "MappingTable", map));
            mappings.Add(mapping);
        }

        var container = mapping.Elements().FirstOrDefault(e => e.Name.LocalName == "Connections");
        if (container is null)
        {
            container = new XElement(ns + "Connections");
            mapping.Add(container);
        }

        var changed = new List<string>();
        foreach (var (mapField, tableField) in connections)
        {
            var connection = container.Elements().FirstOrDefault(e =>
                string.Equals(LocalValue(e, "MapField"), mapField, StringComparison.OrdinalIgnoreCase));
            if (connection is null)
            {
                container.Add(new XElement(ns + "AxTableMappingConnection",
                    new XElement(ns + "MapField", mapField),
                    new XElement(ns + "MapFieldTo", tableField)));
            }
            else
            {
                // A map field connects to one table field. Connecting it again repoints it.
                var to = connection.Elements().FirstOrDefault(e => e.Name.LocalName == "MapFieldTo");
                if (to is null) connection.Add(new XElement(ns + "MapFieldTo", tableField));
                else to.Value = tableField;
                changed.Add(mapField);
            }
        }

        return (new
        {
            map,
            connections = connections.Select(c => $"{map}.{c.MapField} = {request.ObjectName}.{c.TableField}").ToArray(),
            mappingCreated = created,
            repointed = changed,
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveTableMember(
        XDocument doc, ModifyRequest request, WriteTarget target, string collectionName, string key, string noun)
    {
        var collection = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == collectionName);
        var member = collection?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, key), request.Member.Trim(), StringComparison.OrdinalIgnoreCase));
        if (member is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"{target.Name} has no {noun} '{request.Member}'.",
                target.IsExtension
                    ? "An extension can remove only what it added itself."
                    : $"See the table with `d365fo get table {request.ObjectName}`."));
        }

        var removed = LocalValue(member, key);
        member.Remove();
        if (collection is not null && !collection.HasElements) collection.Remove();
        return (new { removed, of = noun }, null);
    }

    /// <summary>The fields of <paramref name="fields"/> the table does not have, when its fields are known.</summary>
    private static List<string> MissingTableFields(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, IReadOnlyList<string> fields)
    {
        var known = KnownIndexableFields(doc.Root!, request, target, repo);
        return known is null
            ? []
            : fields.Where(f => !known.Contains(f) && !SystemFieldNames.Contains(f)).ToList();
    }
}
