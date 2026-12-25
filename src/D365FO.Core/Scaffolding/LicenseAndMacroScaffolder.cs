using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>What a license code is, as <see cref="LicenseAndMacroScaffolder.LicenseCode"/> takes it.</summary>
public sealed record LicenseCodeSpec(
    string Name,
    string? Label = null,
    string? Certificate = null,
    string? PublicKey = null,
    string? Group = null,
    string? Package = null,
    string? Type = null,
    IReadOnlyList<string>? Prerequisites = null);

/// <summary>
/// Scaffolds two small code-adjacent objects: an <c>AxLicenseCode</c> (what an ISV solution's
/// configuration keys hang under) and an <c>AxMacroDictionary</c> (a macro library).
/// </summary>
/// <remarks>
/// <para>
/// License codes: the 74 in the installation all carry <c>Name</c>, <c>Label</c> and a numeric
/// <c>PublicKey</c>, 58 a <c>Group</c>, 42 a <c>Package</c>, 11 <c>Type</c> Number, and up to
/// four prerequisites. The metadata assembly's defaults are <c>Group</c> System, <c>Type</c>
/// Boolean and <c>Package</c> AdditionalModules, so those are left out. An ISV solution sets
/// <c>Certificate</c> to the resource that holds its certificate's public key (Microsoft Learn,
/// ISV licensing), which is the route this scaffolder leads with.
/// </para>
/// <para>
/// Macro dictionaries: all 444 in the Microsoft application models hold their macros in
/// <c>Source</c> as <c>#define.Name(Value)</c> lines and leave <c>Macros</c> empty. The
    /// source is written as CDATA, like every other X++ payload this tool writes.
/// </para>
/// </remarks>
public static class LicenseAndMacroScaffolder
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary><c>LicenseCodeGroup</c>.</summary>
    public static readonly IReadOnlyList<string> Groups = ["System", "Module", "Access", "Language", "Partner", "Web"];

    /// <summary><c>SysLicensePackageType</c>.</summary>
    public static readonly IReadOnlyList<string> Packages = ["AdditionalModules", "AdvanceManagement", "BusinessEssential", "BusinessValue"];

    /// <summary><c>LicenseCodeType</c>.</summary>
    public static readonly IReadOnlyList<string> Types = ["Boolean", "Number"];

    /// <summary>The prerequisite members a license code has.</summary>
    public const int MaxPrerequisites = 5;

    /// <summary>The <c>AxLicenseCode</c> document for <paramref name="spec"/>.</summary>
    public static XDocument LicenseCode(LicenseCodeSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.Name)) throw new ArgumentException("License code name is required.");
        if (string.IsNullOrWhiteSpace(spec.Certificate) && string.IsNullOrWhiteSpace(spec.PublicKey))
            throw new ArgumentException(
                "A license code names the certificate its licenses are signed against: pass --certificate <Resource> "
                + "(the AxResource holding the certificate's public key .cer), or --public-key <number>.");
        if (!string.IsNullOrWhiteSpace(spec.PublicKey)
            && !int.TryParse(spec.PublicKey.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException($"Public key '{spec.PublicKey}' is not a whole number. The member is an integer.");

        var group = Canonical(spec.Group, Groups, "Group");
        var package = Canonical(spec.Package, Packages, "Package");
        var type = Canonical(spec.Type, Types, "Type");

        var prerequisites = (spec.Prerequisites ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (prerequisites.Count > MaxPrerequisites)
            throw new ArgumentException($"A license code has at most {MaxPrerequisites} prerequisites (Prerequisite1 to Prerequisite{MaxPrerequisites}).");
        if (prerequisites.Any(p => string.Equals(p, spec.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"License code '{spec.Name}' cannot be its own prerequisite.");
        if (prerequisites.Distinct(StringComparer.OrdinalIgnoreCase).Count() != prerequisites.Count)
            throw new ArgumentException("A prerequisite is named twice.");

        var root = new XElement("AxLicenseCode",
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", spec.Name.Trim()));
        AddIf(root, "Certificate", spec.Certificate);
        if (group is not null and not "System") root.Add(new XElement("Group", group));
        AddIf(root, "Label", spec.Label);
        if (package is not null and not "AdditionalModules") root.Add(new XElement("Package", package));
        for (var i = 0; i < prerequisites.Count; i++)
            root.Add(new XElement($"Prerequisite{i + 1}", prerequisites[i]));
        AddIf(root, "PublicKey", spec.PublicKey);
        if (type is "Number") root.Add(new XElement("Type", type));
        return new XDocument(root);
    }

    /// <summary>Parses <c>&lt;Name&gt;=&lt;Value&gt;</c>, the value an X++ expression written as given.</summary>
    public static (string Name, string Value) ParseDefine(string raw)
    {
        var text = raw ?? "";
        var eq = text.IndexOf('=');
        if (eq <= 0)
            throw new ArgumentException($"Invalid define '{raw}'. Expected <Name>=<Value>, for example FmMaxVehicles=100 or FmFlight='FmFlight'.");
        var name = text[..eq].Trim();
        var value = text[(eq + 1)..].Trim();
        if (!Identifier.IsMatch(name))
            throw new ArgumentException($"Macro name '{name}' is not an X++ identifier.");
        if (value.Length == 0)
            throw new ArgumentException($"Macro '{name}' has no value.");
        if (value.Contains('\n') || value.Contains('\r'))
            throw new ArgumentException($"Macro '{name}': a #define value is one line.");
        return (name, value);
    }

    /// <summary>
    /// An <c>AxMacroDictionary</c> whose <c>Source</c> holds one <c>#define.Name(Value)</c> line
    /// per macro, in the order given.
    /// </summary>
    public static XDocument MacroDictionary(string name, IReadOnlyList<(string Name, string Value)> defines)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Macro dictionary name is required.");
        if (!Identifier.IsMatch(name.Trim())) throw new ArgumentException($"Macro dictionary name '{name}' is not an X++ identifier.");
        if (defines.Count == 0) throw new ArgumentException("A macro dictionary needs at least one macro: pass --define <Name>=<Value>.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in defines)
            if (!seen.Add(d.Name)) throw new ArgumentException($"Macro '{d.Name}' is defined twice.");

        var source = new StringBuilder();
        foreach (var (macro, value) in defines)
            source.Append("#define.").Append(macro).Append('(').Append(value).Append(")\n");

        return new XDocument(new XElement("AxMacroDictionary",
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", name.Trim()),
            new XElement("Source", new XCData(source.ToString())),
            new XElement("Macros")));
    }

    private static string? Canonical(string? value, IReadOnlyList<string> allowed, string what)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException($"{what} '{value}' is not one of {string.Join(", ", allowed)}.");
    }

    private static void AddIf(XElement root, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) root.Add(new XElement(name, value.Trim()));
    }
}
