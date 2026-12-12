// <copyright file="ObjectModifyEngine.EntityData.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Metadata;

namespace D365FO.Core.Bridge;

/// <summary>
/// <c>modify add-data-source</c> on a data entity: a table joined into the entity's embedded query.
/// </summary>
/// <remarks>
/// <c>generate entity</c> takes one root table, and <c>add-data-source</c> took forms only, so an
/// entity over a table and its outer-joined lookup could not be written without a hand edit.
/// </remarks>
public static partial class ObjectModifyEngine
{
    private const string JoinModeEnum = "JoinMode_ITxt";

    private static (object?, ToolResult<object>?) AddEntityDataSource(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var name = request.Member.Trim();
        if (!Identifier.IsMatch(name))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{request.Member}' is not a valid data source name.",
                "Use letters, digits and underscores, starting with a letter or underscore."));
        }

        var viewMetadata = root.Elements().FirstOrDefault(e => e.Name.LocalName == "ViewMetadata");
        var declared = (viewMetadata?.Descendants() ?? [])
            .Where(e => e.Name.LocalName.StartsWith("AxQuerySimple", StringComparison.Ordinal)
                        && e.Name.LocalName.EndsWith("DataSource", StringComparison.Ordinal))
            .ToList();
        if (declared.Count == 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.DataSourceNotFound,
                $"{request.ObjectName} has no root data source in its ViewMetadata to join to.",
                $"See its data sources with `d365fo get entity {request.ObjectName}`."));
        }

        var clash = declared.FirstOrDefault(d => string.Equals(LocalValue(d, "Name"), name, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Data source '{LocalValue(clash, "Name")}' already exists on {request.ObjectName}.",
                "Pick another name. This operation only adds; it never replaces a data source."));
        }

        // The join source defaults to the root: the usual shape is a lookup on the main table.
        var parent = string.IsNullOrWhiteSpace(request.JoinSource)
            ? declared[0]
            : declared.FirstOrDefault(d => string.Equals(LocalValue(d, "Name"), request.JoinSource.Trim(), StringComparison.OrdinalIgnoreCase));
        if (parent is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.DataSourceNotFound,
                $"{request.ObjectName} has no data source named '{request.JoinSource}'.",
                $"Its data sources: {string.Join(", ", declared.Select(d => LocalValue(d, "Name")))}."));
        }
        var parentName = LocalValue(parent, "Name")!;

        var joinMode = "InnerJoin";
        if (!string.IsNullOrWhiteSpace(request.LinkType))
        {
            var allowed = MetadataContracts.EnumValues(JoinModeEnum);
            var match = allowed.FirstOrDefault(v => string.Equals(v, request.LinkType.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{request.LinkType}' is not a join mode of an entity data source.",
                    $"Use one of: {string.Join(", ", allowed)}."));
            }
            joinMode = match;
        }

        // Links: <join source field>=<new data source field>, written as Field / RelatedField.
        var links = new List<(string Field, string RelatedField)>();
        foreach (var spec in request.Fields ?? [])
        {
            var parts = spec.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Link '{spec}' is not <field>=<relatedField>.",
                    $"<field> is a field of {parentName}, <relatedField> a field of {request.Table}: --link ReasonCode=ReasonCode."));
            }
            links.Add((parts[0], parts[1]));
        }
        if (links.Count == 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "An entity data source needs the fields it joins on: --link <field>=<relatedField> (repeatable).",
                $"<field> is a field of {parentName}, <relatedField> a field of {request.Table}."));
        }

        var table = request.Table!.Trim();
        if (repo is null)
        {
            warnings.Add($"No index available — '{table}' and the link fields were not checked.");
        }
        else
        {
            var indexed = IndexedDataSourceObject(repo, table);
            if (indexed is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.TableNotFound,
                    $"No table, view, data entity or map named '{table}' is in the index.",
                    "Check the name with `d365fo search table <NAME>`; if the object is new, run `d365fo index refresh`."));
            }
            table = indexed;

            foreach (var (owner, field) in links.Select(l => (LocalValue(parent, "Table"), l.Field))
                                                .Concat(links.Select(l => ((string?)table, l.RelatedField))))
            {
                if (string.IsNullOrWhiteSpace(owner)) continue;
                var known = FieldsThroughInheritance(owner!, repo);
                if (known is null)
                    warnings.Add($"DATA_FIELD_UNCHECKED: {owner} is not an indexed table, so '{field}' could not be checked.");
                else if (!known.Contains(field))
                    return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                        $"{owner} has no field named '{field}'.",
                        $"See its fields with `d365fo get table {owner}`."));
            }
        }

        var ns = parent.Name.Namespace;
        var children = parent.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSources");
        if (children is null)
        {
            children = new XElement(ns + "DataSources");
            // DataSources follows Table in the contract order.
            var anchor = parent.Elements().LastOrDefault(e => e.Name.LocalName is "Table" or "Name");
            if (anchor is not null) anchor.AddAfterSelf(children); else parent.Add(children);
        }

        children.Add(new XElement(ns + "AxQuerySimpleEmbeddedDataSource",
            new XElement(ns + "Name", name),
            new XElement(ns + "DynamicFields", "Yes"),
            request.NoEdit ? new XElement(ns + "IsReadOnly", "Yes") : null,
            new XElement(ns + "Table", table),
            new XElement(ns + "DataSources"),
            new XElement(ns + "DerivedDataSources"),
            new XElement(ns + "Fields"),
            new XElement(ns + "Ranges"),
            joinMode == "InnerJoin" ? null : new XElement(ns + "JoinMode", joinMode),
            new XElement(ns + "Relations",
                links.Select((l, i) => new XElement(ns + "AxQuerySimpleDataSourceRelation",
                    new XElement(ns + "Name", $"QueryDataSourceRelation{i + 1}"),
                    new XElement(ns + "Field", l.Field),
                    new XElement(ns + "JoinDataSource", parentName),
                    new XElement(ns + "RelatedField", l.RelatedField))))));

        warnings.Add($"ENTITY_DATA_SOURCE_FIELDS: map its fields with `d365fo modify add-field {request.ObjectName} <NAME> " +
                     $"--data-source {name} --data-field <FIELD>`.");
        return (new
        {
            dataSource = name, table, joinSource = parentName, joinMode, readOnly = request.NoEdit,
            links = links.Select(l => $"{parentName}.{l.Field} = {name}.{l.RelatedField}").ToList(),
        }, null);
    }
}
