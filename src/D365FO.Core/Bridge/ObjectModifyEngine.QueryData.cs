// <copyright file="ObjectModifyEngine.QueryData.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Extract;
using D365FO.Core.Index;

namespace D365FO.Core.Bridge;

/// <summary>
/// The data sources of an AOT query and the fields they select
/// (<c>modify add-query-data-source</c>, <c>remove-query-data-source</c>,
/// <c>add-query-field</c>, <c>remove-query-field</c>).
/// </summary>
/// <remarks>
/// Shapes as the standard application ships them (<c>AccountingSourceExplorerQuery</c>,
/// <c>ActivityListOpenTasks</c>): a joined data source is an
/// <c>AxQuerySimpleEmbeddedDataSource</c> inside the <c>DataSources</c> of its parent. An
/// explicit link is an <c>AxQuerySimpleDataSourceRelation</c> on the joined data source whose
/// <c>Field</c> is the field of the parent (<c>JoinDataSource</c>) and whose
/// <c>RelatedField</c> is the field of the joined data source. A field is an
/// <c>AxQuerySimpleDataSourceField</c>. Both carry a <c>Name</c>, usually their <c>Field</c>:
/// the metadata model keys the two collections by it, so a second entry without one is refused
/// (<c>Element named: '' … already exists</c>). All 40,420 shipped fields and 9,904 shipped
/// relations have one.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private static readonly IReadOnlySet<Operation> QueryDataOperations = new HashSet<Operation>
    {
        Operation.AddQueryDataSource, Operation.RemoveQueryDataSource,
        Operation.AddQueryField, Operation.RemoveQueryField,
    };

    /// <summary>The join modes of <c>AxQuerySimpleEmbeddedDataSource.JoinMode</c>.</summary>
    private static readonly IReadOnlyList<string> QueryJoinModes = ["InnerJoin", "OuterJoin", "ExistsJoin", "NoExistsJoin"];

    /// <summary>The refusal for a query data request that cannot be applied, or null.</summary>
    private static ToolResult<object>? ValidateQueryDataRequest(ModifyRequest request, string kind)
    {
        if (!QueryDataOperations.Contains(request.Operation)) return null;
        var command = CommandNameFor(request.Operation);
        if (kind != "query")
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify {command}` applies to AOT queries, not {kind}.");
        if (string.IsNullOrWhiteSpace(request.Member))
        {
            var what = request.Operation is Operation.AddQueryField or Operation.RemoveQueryField ? "field" : "data source";
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The {what} name is required for `modify {command}`.");
        }
        if (request.Operation == Operation.AddQueryDataSource)
        {
            if (string.IsNullOrWhiteSpace(request.Table))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--table is required for `modify add-query-data-source`.");
            if (request.LinkType is { } mode && !QueryJoinModes.Contains(mode, StringComparer.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--join-mode '{mode}' is not a query join mode.", $"Use one of: {string.Join(", ", QueryJoinModes)}.");
            }
            foreach (var link in request.Fields ?? [])
            {
                var parts = link.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                {
                    return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"--link '{link}' is not <ParentField>=<Field>.",
                        "The left side is the field of the parent data source, the right side the field of the new one.");
                }
            }
        }
        return null;
    }

    /// <summary>Every data source of the query, at any depth, with its parent (null for a root).</summary>
    private static IEnumerable<(XElement DataSource, XElement? Parent)> QueryDataSources(XElement owner, XElement? parent = null)
    {
        var container = owner.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSources");
        if (container is null) yield break;
        foreach (var ds in container.Elements().Where(e => MetadataExtractor.IsQueryDataSourceElement(e.Name.LocalName)))
        {
            yield return (ds, parent);
            foreach (var nested in QueryDataSources(ds, ds)) yield return nested;
        }
    }

    private static ToolResult<object>? RefuseQueryExtension(ModifyRequest request, WriteTarget target) =>
        target.IsExtension
            ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Query '{request.ObjectName}' belongs to another model, and `modify {CommandNameFor(request.Operation)}` " +
                "changes only a query of your own model.",
                $"Extend it with `d365fo generate extension Query {request.ObjectName}` and add the data source there.")
            : null;

    private static (object?, ToolResult<object>?) AddQueryDataSource(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        if (RefuseQueryExtension(request, target) is { } refused) return (null, refused);

        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var name = request.Member.Trim();
        var table = request.Table!.Trim();
        var all = QueryDataSources(root).ToList();

        if (all.Any(d => string.Equals(LocalValue(d.DataSource, "Name"), name, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Query '{request.ObjectName}' already has a data source named '{name}'.",
                "Data source names are unique in a query. Pick another name."));
        }

        XElement? parent = null;
        if (!string.IsNullOrWhiteSpace(request.JoinSource))
        {
            parent = all.Select(d => d.DataSource).FirstOrDefault(d =>
                string.Equals(LocalValue(d, "Name"), request.JoinSource!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (parent is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"Query '{request.ObjectName}' has no data source named '{request.JoinSource}'.",
                    all.Count == 0 ? "It has no data sources yet: leave out --parent to add the root."
                                   : $"It has: {string.Join(", ", all.Select(d => LocalValue(d.DataSource, "Name")))}."));
            }
        }
        else
        {
            var roots = all.Where(d => d.Parent is null).Select(d => d.DataSource).ToList();
            if (roots.Count > 1)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Query '{request.ObjectName}' has {roots.Count} root data sources: name the parent with --parent.",
                    $"It has: {string.Join(", ", all.Select(d => LocalValue(d.DataSource, "Name")))}."));
            }
            parent = roots.FirstOrDefault();
        }

        CheckQueryTable(table, repo, warnings);

        if (parent is null)
        {
            if (request.LinkType is not null || request.Fields is { Count: > 0 })
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Query '{request.ObjectName}' has no data sources, so '{name}' is its root and joins nothing.",
                    "Leave out --join-mode and --link for the root data source."));
            }
            EnsureCollection(root, "DataSources").Add(new XElement(ns + "AxQuerySimpleRootDataSource",
                new XElement(ns + "Name", name),
                new XElement(ns + "DynamicFields", "Yes"),
                new XElement(ns + "Table", table)));
            return (new { dataSource = name, table, root = true }, null);
        }

        var parentName = LocalValue(parent, "Name")!;
        var links = (request.Fields ?? []).Select(l => l.Split('=', 2, StringSplitOptions.TrimEntries)).ToList();
        var joinMode = QueryJoinModes.First(m => string.Equals(m, request.LinkType ?? "InnerJoin", StringComparison.OrdinalIgnoreCase));

        var joined = new XElement(ns + "AxQuerySimpleEmbeddedDataSource",
            new XElement(ns + "Name", name),
            new XElement(ns + "DynamicFields", "Yes"),
            new XElement(ns + "Table", table),
            new XElement(ns + "JoinMode", joinMode));
        if (links.Count == 0)
        {
            // No explicit link: the join follows the relations between the two tables, as
            // `generate query` writes it.
            joined.Add(new XElement(ns + "UseRelations", "Yes"));
        }
        else
        {
            var relations = new XElement(ns + "Relations");
            foreach (var link in links)
            {
                relations.Add(new XElement(ns + "AxQuerySimpleDataSourceRelation",
                    new XElement(ns + "Name", FreeName(relations, link[0])),
                    new XElement(ns + "Field", link[0]),
                    new XElement(ns + "JoinDataSource", parentName),
                    new XElement(ns + "RelatedField", link[1])));
            }
            joined.Add(relations);
        }

        // A parent's own DataSources is the one directly under it, never a nested one.
        var parentContainer = parent.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSources");
        if (parentContainer is null)
        {
            parentContainer = new XElement(ns + "DataSources");
            parent.Add(parentContainer);
        }
        parentContainer.Add(joined);

        return (new
        {
            dataSource = name,
            table,
            parent = parentName,
            joinMode,
            links = links.Select(l => $"{parentName}.{l[0]} = {name}.{l[1]}").ToArray(),
            useRelations = links.Count == 0,
        }, null);
    }

    /// <summary><paramref name="name"/>, numbered when an entry of <paramref name="collection"/> has it.</summary>
    private static string FreeName(XElement collection, string name)
    {
        var free = name;
        for (var n = 1; HasNamed(collection, "Name", free); n++) free = $"{name}_{n}";
        return free;
    }

    private static (object?, ToolResult<object>?) RemoveQueryDataSource(
        XDocument doc, ModifyRequest request, WriteTarget target, List<string> warnings)
    {
        if (RefuseQueryExtension(request, target) is { } refused) return (null, refused);

        var all = QueryDataSources(doc.Root!).ToList();
        var found = all.FirstOrDefault(d =>
            string.Equals(LocalValue(d.DataSource, "Name"), request.Member.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found.DataSource is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Query '{request.ObjectName}' has no data source named '{request.Member}'.",
                all.Count == 0 ? "It has no data sources." : $"It has: {string.Join(", ", all.Select(d => LocalValue(d.DataSource, "Name")))}."));
        }

        var name = LocalValue(found.DataSource, "Name");
        var nested = QueryDataSources(found.DataSource).Select(d => LocalValue(d.DataSource, "Name")).ToArray();
        var container = found.DataSource.Parent!;
        found.DataSource.Remove();
        if (!container.HasElements) container.Remove();

        // GroupBy, OrderBy and Having sit on the root and name the data source they read, and a
        // relation can join a data source other than its parent. What they should say instead is
        // the caller's to decide, so they stay and are named.
        var gone = new HashSet<string?>(nested.Append(name), StringComparer.OrdinalIgnoreCase);
        var still = doc.Root!.Descendants()
            .Where(e => e.Name.LocalName is "DataSource" or "JoinDataSource" && !e.HasElements && gone.Contains(e.Value.Trim()))
            .Select(e => $"{e.Parent!.Parent?.Name.LocalName} '{LocalValue(e.Parent, "Name")}' ({e.Value.Trim()})")
            .Distinct()
            .ToList();
        if (still.Count > 0)
        {
            warnings.Add($"DATA_SOURCE_STILL_USED: the query still names a removed data source in {string.Join(", ", still)}. " +
                         "Change or remove each before building.");
        }

        return (new { removedDataSource = name, alsoRemoved = nested, parent = found.Parent is null ? null : LocalValue(found.Parent, "Name") }, null);
    }

    /// <summary>The data source a field request addresses: named, or the query's only one.</summary>
    private static (XElement? DataSource, ToolResult<object>? Failure) QueryFieldDataSource(XElement root, ModifyRequest request)
    {
        var all = QueryDataSources(root).Select(d => d.DataSource).ToList();
        if (all.Count == 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Query '{request.ObjectName}' declares no data sources.",
                $"Add one first with `d365fo modify add-query-data-source {request.ObjectName} <NAME> --table <TABLE>`."));
        }
        if (string.IsNullOrWhiteSpace(request.DataSourceName))
        {
            if (all.Count == 1) return (all[0], null);
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Query '{request.ObjectName}' has {all.Count} data sources: name the one you mean with --data-source.",
                $"It has: {string.Join(", ", all.Select(d => LocalValue(d, "Name")))}."));
        }
        var named = all.FirstOrDefault(d =>
            string.Equals(LocalValue(d, "Name"), request.DataSourceName!.Trim(), StringComparison.OrdinalIgnoreCase));
        return named is null
            ? (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Query '{request.ObjectName}' has no data source named '{request.DataSourceName}'.",
                $"It has: {string.Join(", ", all.Select(d => LocalValue(d, "Name")))}."))
            : (named, null);
    }

    private static (object?, ToolResult<object>?) AddQueryField(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        if (RefuseQueryExtension(request, target) is { } refused) return (null, refused);

        var (dataSource, failure) = QueryFieldDataSource(doc.Root!, request);
        if (failure is not null) return (null, failure);

        var ns = doc.Root!.Name.Namespace;
        var field = request.Member.Trim();
        var dsName = LocalValue(dataSource!, "Name");
        var fields = dataSource!.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        if (fields is not null && HasNamed(fields, "Field", field))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Data source '{dsName}' already selects '{field}'.", "Nothing was changed."));
        }

        CheckQueryField(LocalValue(dataSource, "Table"), field, repo, warnings);

        if (fields is null)
        {
            fields = new XElement(ns + "Fields");
            dataSource.Add(fields);
        }
        fields.Add(new XElement(ns + "AxQuerySimpleDataSourceField",
            new XElement(ns + "Name", FreeName(fields, field)),
            new XElement(ns + "Field", field)));

        // With DynamicFields on, the data source takes every field and a field list means
        // nothing. A listed field means the author wants that list, so it is turned off.
        var dynamic = dataSource.Elements().FirstOrDefault(e => e.Name.LocalName == "DynamicFields");
        var turnedOff = string.Equals(dynamic?.Value, "Yes", StringComparison.OrdinalIgnoreCase);
        if (turnedOff)
        {
            dynamic!.Value = "No";
            warnings.Add($"DYNAMIC_FIELDS_OFF: data source '{dsName}' selected every field (DynamicFields=Yes). " +
                         "It now selects only its listed fields. Add the others it needs with add-query-field.");
        }

        return (new { field, dataSource = dsName, dynamicFieldsTurnedOff = turnedOff }, null);
    }

    private static (object?, ToolResult<object>?) RemoveQueryField(XDocument doc, ModifyRequest request, WriteTarget target, List<string> warnings)
    {
        if (RefuseQueryExtension(request, target) is { } refused) return (null, refused);

        var (dataSource, failure) = QueryFieldDataSource(doc.Root!, request);
        if (failure is not null) return (null, failure);

        var dsName = LocalValue(dataSource!, "Name");
        var fields = dataSource!.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        var entry = fields?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Field"), request.Member.Trim(), StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Data source '{dsName}' does not list field '{request.Member}'.",
                $"See its fields with `d365fo get query {request.ObjectName}`."));
        }

        var removed = LocalValue(entry, "Field");
        entry.Remove();
        var turnedOn = false;
        if (!fields!.HasElements)
        {
            fields.Remove();
            // An empty field list with DynamicFields off does not compile ("The field list of the
            // data source cannot be empty if the dynamic field is set to false").
            var dynamic = dataSource.Elements().FirstOrDefault(e => e.Name.LocalName == "DynamicFields");
            if (dynamic is null) dataSource.Add(new XElement(doc.Root!.Name.Namespace + "DynamicFields", "Yes"));
            else dynamic.Value = "Yes";
            turnedOn = true;
            warnings.Add($"DYNAMIC_FIELDS_ON: '{removed}' was the last listed field of data source '{dsName}', " +
                         "so it selects every field again (DynamicFields=Yes).");
        }

        return (new { removedField = removed, dataSource = dsName, dynamicFieldsTurnedOn = turnedOn }, null);
    }

    private static void CheckQueryTable(string table, MetadataRepository? repo, List<string> warnings)
    {
        if (repo is null) return;
        try
        {
            if (repo.GetTableDetails(table) is null && repo.GetView(table) is null)
                warnings.Add($"TABLE_NOT_INDEXED: '{table}' is not an indexed table or view. The data source was written as given.");
        }
        catch { /* an index without those tables checks nothing */ }
    }

    private static void CheckQueryField(string? table, string field, MetadataRepository? repo, List<string> warnings)
    {
        if (repo is null || string.IsNullOrWhiteSpace(table)) return;
        // Inherited fields and those of the table's extensions are fields of the data source too.
        var known = FieldsThroughInheritance(table!, repo);
        if (known is not null && !known.Contains(field) && !SystemFields.Contains(field))
            warnings.Add($"FIELD_NOT_INDEXED: table {table} has no field '{field}' in the index. The field was written as given.");
    }

    /// <summary>The kernel fields every table has, which the index does not list.</summary>
    private static readonly IReadOnlySet<string> SystemFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RecId", "RecVersion", "DataAreaId", "Partition", "CreatedDateTime", "CreatedBy", "ModifiedDateTime", "ModifiedBy",
        "TableId",
    };
}
