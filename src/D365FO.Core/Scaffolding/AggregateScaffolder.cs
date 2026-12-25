using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>One attribute of an aggregate dimension: a field of its table, the key or a regular one.</summary>
public sealed record AggregateDimensionAttributeSpec(string Name, string Field, bool IsKey);

/// <summary>A measure group of an aggregate measurement: the table or view its measures are read from.</summary>
public sealed record MeasureGroupSpec(string Name, string Table);

/// <summary>A measure: a field of its group's table and how it aggregates (Count when left out).</summary>
public sealed record MeasureSpec(string Group, string Name, string Field, string? Aggregate);

/// <summary>
/// A dimension of a measure group: an aggregate dimension joined on one of its attributes, by a
/// field of the dimension's table equal to a field of the group's table.
/// </summary>
public sealed record MeasureDimensionSpec(
    string Group, string Name, string DimensionName, string Attribute, string DimensionField, string GroupField);

/// <summary>
/// Scaffolds the two objects the analytics surface is built on: an <c>AxAggregateDimension</c>
/// (the attributes a measure can be sliced by) and an <c>AxAggregateMeasurement</c> (measure
/// groups, their measures and the dimensions each group joins).
/// </summary>
/// <remarks>
/// The shapes are the ones FleetManagement ships (<c>FMAggregateMeasurements</c>,
/// <c>FMChargeType</c>, <c>FMCustomerProfile</c>), checked against a census of the 68
/// measurements and 269 dimensions in the installation. Of 734 measures, none writes
/// <c>DefaultAggregate</c> Count, because Count is what the reader assumes, so it is left
/// out. Of the dimensions that spell out their relations, 1 138 write
/// <c>UseTableRelations</c> No, so the explicit relation is the one used. Both types contract
/// into <c>Microsoft.Dynamics.AX.Metadata.V2</c> and their members into the empty namespace;
/// the writer applies that.
/// </remarks>
public static class AggregateScaffolder
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary><c>AggregateDefaultAggregate</c>.</summary>
    public static readonly IReadOnlyList<string> Aggregates =
    [
        "Count", "Sum", "Min", "Max", "DistinctCount", "AverageOfChildren", "ByAccount", "FirstChild",
        "FirstNonEmpty", "LastChild", "LastNonEmpty", "None",
    ];

    /// <summary>Parses <c>&lt;Field&gt;</c> or <c>&lt;Name&gt;:&lt;Field&gt;</c>, optionally followed by <c>:key</c>.</summary>
    public static AggregateDimensionAttributeSpec ParseAttribute(string raw)
    {
        var parts = Parts(raw, 1, 3, "attribute", "<Name>:<Field>[:key]");
        var isKey = parts.Length > 1 && string.Equals(parts[^1], "key", StringComparison.OrdinalIgnoreCase);
        var fields = isKey ? parts[..^1] : parts;
        return fields.Length switch
        {
            1 => new AggregateDimensionAttributeSpec(fields[0], fields[0], isKey),
            2 => new AggregateDimensionAttributeSpec(fields[0], fields[1], isKey),
            _ => throw new ArgumentException($"Invalid attribute '{raw}'. Expected <Name>:<Field>[:key]."),
        };
    }

    /// <summary>Parses <c>&lt;Group&gt;:&lt;Table&gt;</c>.</summary>
    public static MeasureGroupSpec ParseMeasureGroup(string raw)
    {
        var p = Parts(raw, 2, 2, "measure group", "<Group>:<Table>");
        return new MeasureGroupSpec(p[0], p[1]);
    }

    /// <summary>Parses <c>&lt;Group&gt;:&lt;Measure&gt;:&lt;Field&gt;</c>, optionally followed by <c>:&lt;Aggregate&gt;</c>.</summary>
    public static MeasureSpec ParseMeasure(string raw)
    {
        var p = Parts(raw, 3, 4, "measure", "<Group>:<Measure>:<Field>[:<Aggregate>]");
        var aggregate = p.Length == 4
            ? Aggregates.FirstOrDefault(a => string.Equals(a, p[3], StringComparison.OrdinalIgnoreCase))
              ?? throw new ArgumentException($"Measure '{raw}': aggregate '{p[3]}' is not one of {string.Join(", ", Aggregates)}.")
            : null;
        return new MeasureSpec(p[0], p[1], p[2], aggregate);
    }

    /// <summary>Parses <c>&lt;Group&gt;:&lt;Dimension&gt;:&lt;AggregateDimension&gt;:&lt;Attribute&gt;:&lt;DimensionField&gt;=&lt;GroupField&gt;</c>.</summary>
    public static MeasureDimensionSpec ParseDimension(string raw)
    {
        const string format = "<Group>:<Dimension>:<AggregateDimension>:<Attribute>:<DimensionField>=<GroupField>";
        var p = Parts(raw, 5, 5, "dimension", format);
        var join = p[4].Split('=', StringSplitOptions.TrimEntries);
        if (join.Length != 2 || join.Any(j => j.Length == 0))
            throw new ArgumentException($"Invalid dimension '{raw}'. Expected {format}.");
        return new MeasureDimensionSpec(p[0], p[1], p[2], p[3], join[0], join[1]);
    }

    /// <summary>An <c>AxAggregateDimension</c> over <paramref name="table"/>.</summary>
    public static XDocument AggregateDimension(
        string name, string table, IReadOnlyList<AggregateDimensionAttributeSpec> attributes, string? label = null)
    {
        Require(name, "Aggregate dimension name");
        Require(table, "Table (the table or view the dimension reads)");
        if (attributes.Count == 0) throw new ArgumentException("An aggregate dimension needs at least one attribute.");
        Unique(attributes.Select(a => a.Name), "attribute");

        var keys = attributes.Count(a => a.IsKey);
        if (keys > 1) throw new ArgumentException("An aggregate dimension has one key attribute. Mark only one with :key.");
        // The first attribute is the key when none is marked, as the shipped dimensions lead with it.
        var key = keys == 1 ? attributes.First(a => a.IsKey) : attributes[0];

        var root = new XElement("AxAggregateDimension",
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", name.Trim()));
        if (!string.IsNullOrWhiteSpace(label)) root.Add(new XElement("Label", label.Trim()));
        root.Add(new XElement("Table", table.Trim()));

        var list = new XElement("Attributes");
        foreach (var a in attributes)
        {
            var attribute = new XElement("AxDimensionAttribute",
                new XElement("Name", a.Name),
                new XElement("NameField", a.Field));
            if (ReferenceEquals(a, key)) attribute.Add(new XElement("Usage", "Key"));
            attribute.Add(new XElement("ValueField", a.Field),
                new XElement("KeyFields",
                    new XElement("AxDimensionFieldReference", new XElement("DimensionField", a.Field))));
            list.Add(attribute);
        }
        root.Add(list, new XElement("Hierarchies"));
        return new XDocument(root);
    }

    /// <summary>An <c>AxAggregateMeasurement</c> with the measure groups, measures and dimensions given.</summary>
    public static XDocument AggregateMeasurement(
        string name,
        IReadOnlyList<MeasureGroupSpec> groups,
        IReadOnlyList<MeasureSpec> measures,
        IReadOnlyList<MeasureDimensionSpec> dimensions,
        string? label = null)
    {
        Require(name, "Aggregate measurement name");
        if (groups.Count == 0) throw new ArgumentException("An aggregate measurement needs at least one measure group.");
        Unique(groups.Select(g => g.Name), "measure group");

        var byGroup = groups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var m in measures)
            if (!byGroup.ContainsKey(m.Group))
                throw new ArgumentException($"Measure '{m.Name}' names measure group '{m.Group}', which is not one of the groups given.");
        foreach (var d in dimensions)
            if (!byGroup.ContainsKey(d.Group))
                throw new ArgumentException($"Dimension '{d.Name}' names measure group '{d.Group}', which is not one of the groups given.");

        var root = new XElement("AxAggregateMeasurement",
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", name.Trim()));
        if (!string.IsNullOrWhiteSpace(label)) root.Add(new XElement("Label", label.Trim()));

        var list = new XElement("MeasureGroups");
        foreach (var g in groups)
        {
            var groupMeasures = measures.Where(m => Same(m.Group, g.Name)).ToList();
            if (groupMeasures.Count == 0)
                throw new ArgumentException($"Measure group '{g.Name}' has no measure. Give it at least one.");
            Unique(groupMeasures.Select(m => m.Name), $"measure in group '{g.Name}'");
            var groupDimensions = dimensions.Where(d => Same(d.Group, g.Name)).ToList();
            Unique(groupDimensions.Select(d => d.Name), $"dimension in group '{g.Name}'");

            var dimensionList = new XElement("Dimensions");
            foreach (var d in groupDimensions)
            {
                dimensionList.Add(new XElement("AxDimension",
                    new XElement("Name", d.Name),
                    new XElement("DimensionName", d.DimensionName),
                    new XElement("UseTableRelations", "No"),
                    new XElement("DimensionRelations",
                        new XElement("AxDimensionRelation",
                            new XElement("Name", "DimensionRelation1"),
                            new XElement("DimensionAttribute", d.Attribute),
                            new XElement("Constraints",
                                new XElement("AxDimensionRelationConstraint",
                                    new XElement("Name", d.GroupField),
                                    new XElement("Field", d.DimensionField),
                                    new XElement("RelatedField", d.GroupField)))))));
            }

            var measureList = new XElement("Measures");
            foreach (var m in groupMeasures)
            {
                var measure = new XElement("AxMeasure", new XElement("Name", m.Name));
                if (m.Aggregate is not null and not "Count") measure.Add(new XElement("DefaultAggregate", m.Aggregate));
                measure.Add(new XElement("Field", m.Field));
                measureList.Add(measure);
            }

            list.Add(new XElement("AxMeasureGroup",
                new XElement("Name", g.Name),
                new XElement("Table", g.Table),
                new XElement("Attributes"),
                new XElement("CalculatedMeasures"),
                dimensionList,
                measureList));
        }
        root.Add(list);
        return new XDocument(root);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string[] Parts(string? raw, int min, int max, string what, string format)
    {
        var parts = (raw ?? "").Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length < min || parts.Length > max || parts.Any(p => p.Length == 0))
            throw new ArgumentException($"Invalid {what} '{raw}'. Expected {format}.");
        return parts;
    }

    private static void Unique(IEnumerable<string> names, string what)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names)
            if (!seen.Add(n)) throw new ArgumentException($"Two of the {what}s are named '{n}'.");
    }

    private static void Require(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{what} is required.");
    }
}
