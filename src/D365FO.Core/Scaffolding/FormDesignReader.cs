using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

public sealed record FormDesignControl(
    string Name,
    string? Type,
    string? Pattern,
    string? DataSource,
    string? DataField,
    string? DataMethod,
    string? MenuItemName,
    string? MenuItemType,
    string? Visible,
    string? Enabled,
    string? AutoDeclaration,
    string? Caption,
    IReadOnlyList<string> Methods,
    IReadOnlyList<FormDesignControl> Children)
{
    public string? Tile { get; init; }
    public string? Part { get; init; }
    public string? ReferenceField { get; init; }
    public IReadOnlyList<FormDesignProperty> Properties { get; init; } = [];
}

public sealed record FormDesignProperty(
    string Name,
    string? Value,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<FormDesignProperty> Children);

public sealed record FormDesignInfo(
    string Form,
    string? Caption,
    string? Pattern,
    string? PatternVersion,
    string? Style,
    string? DataSource,
    int ControlCount,
    IReadOnlyList<FormDesignControl> Controls)
{
    public IReadOnlyList<FormDesignProperty> Properties { get; init; } = [];
}

/// <summary>Parses the Design section of AxForm XML into a control tree.</summary>
public static class FormDesignReader
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    public static FormDesignInfo? Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = doc.Root;
        if (root is null) return null;
        var design = Child(root, "Design");
        if (design is null) return null;

        var sourceCode = Child(root, "SourceCode");
        var controlMethods = sourceCode is null ? null : Child(sourceCode, "DataControls");
        var methodsByControl = controlMethods?.Elements()
            .Where(e => e.Name.LocalName == "Control")
            .ToDictionary(e => Text(e, "Name") ?? "", ReadMethods, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var controls = ReadControls(design, methodsByControl);
        return new FormDesignInfo(
            Text(root, "Name") ?? "",
            Text(design, "Caption"),
            Text(design, "Pattern"),
            Text(design, "PatternVersion"),
            Text(design, "Style"),
            Text(design, "DataSource"),
            Count(controls),
            controls)
        {
            Properties = ReadProperties(design),
        };
    }

    private static IReadOnlyList<FormDesignControl> ReadControls(
        XElement parent, IReadOnlyDictionary<string, IReadOnlyList<string>> methodsByControl)
    {
        var container = Child(parent, "Controls");
        if (container is null) return [];
        return container.Elements().Select(e => ReadControl(e, methodsByControl)).ToList();
    }

    private static FormDesignControl ReadControl(
        XElement e, IReadOnlyDictionary<string, IReadOnlyList<string>> methodsByControl)
    {
        var type = Text(e, "Type") ?? e.Attribute(Xsi + "type")?.Value;
        if (type is not null && type.StartsWith("AxForm", StringComparison.Ordinal)) type = type[6..];
        if (type is not null && type.EndsWith("Control", StringComparison.Ordinal)) type = type[..^7];

        var name = Text(e, "Name") ?? "";
        var methods = methodsByControl.TryGetValue(name, out var sourceMethods)
            ? sourceMethods.Concat(ReadMethods(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : ReadMethods(e);

        return new FormDesignControl(
            name,
            type,
            Text(e, "Pattern"),
            Text(e, "DataSource"),
            Text(e, "DataField"),
            Text(e, "DataMethod"),
            Text(e, "MenuItemName"),
            Text(e, "MenuItemType"),
            Text(e, "Visible"),
            Text(e, "Enabled"),
            Text(e, "AutoDeclaration"),
            Text(e, "Caption") ?? Text(e, "Label"),
            methods,
            ReadControls(e, methodsByControl))
        {
            Tile = ExtensionProperty(e, "TileButtonControl", "tile") ?? Text(e, "Tile"),
            Part = ExtensionProperty(e, "FormPartControl", "targetName") ?? Text(e, "Part"),
            ReferenceField = Text(e, "ReferenceField"),
            Properties = ReadProperties(e),
        };
    }

    private static IReadOnlyList<FormDesignProperty> ReadProperties(XElement parent) =>
        parent.Elements()
            .Where(e => e.Name.LocalName is not ("Controls" or "Methods"))
            .Select(ReadProperty).ToList();

    private static FormDesignProperty ReadProperty(XElement e) => new(
        e.Name.LocalName,
        e.HasElements ? null : e.Value,
        e.Attributes().Where(a => !a.IsNamespaceDeclaration)
            .ToDictionary(a => a.Name.ToString(), a => a.Value, StringComparer.Ordinal),
        e.Elements().Select(ReadProperty).ToList());

    private static IReadOnlyList<string> ReadMethods(XElement e) =>
        Child(e, "Methods")?.Elements()
            .Select(m => Text(m, "Name")).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList() ?? [];

    private static string? ExtensionProperty(XElement control, string extensionName, string propertyName) =>
        control.Elements()
            .Where(e => e.Name.LocalName == "FormControlExtension" &&
                string.Equals(Text(e, "Name"), extensionName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => Child(e, "ExtensionProperties")?.Elements() ?? [])
            .Where(e => string.Equals(Text(e, "Name"), propertyName, StringComparison.OrdinalIgnoreCase))
            .Select(e => Text(e, "Value"))
            .FirstOrDefault(value => value is not null);

    private static int Count(IReadOnlyList<FormDesignControl> nodes) =>
        nodes.Sum(n => 1 + Count(n.Children));

    private static XElement? Child(XElement p, string name) =>
        p.Elements().FirstOrDefault(x => x.Name.LocalName == name);

    private static string? Text(XElement p, string name) => AotXml.Scalar(Child(p, name));
}
