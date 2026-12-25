using System.Xml.Linq;

namespace D365FO.Core.Ops;

/// <summary>
/// The findings of an xppbp run, read from its <c>-xmlLog</c> file, so <c>bp check</c> can return
/// them as JSON instead of the last lines of its console output.
/// </summary>
/// <remarks>
/// Each <c>&lt;Diagnostic&gt;</c> carries a severity, a moniker, a message and a
/// <c>dynamics://&lt;Type&gt;/&lt;Name&gt;/…</c> path; about half carry a line and column. The type
/// in the path is the AOT folder without its <c>Ax</c> prefix, sometimes narrowed
/// (<c>EdtString</c> for an <c>AxEdt</c>), which is how <see cref="InProject"/> matches it.
/// </remarks>
public static class BpDiagnostics
{
    /// <summary>One finding.</summary>
    public sealed record Diagnostic(
        string Severity, string Moniker, string Message, string Path, string ElementType,
        string ObjectType, string ObjectName, int? Line, int? Column);

    /// <summary>The findings in an xppbp XML log. Empty when the file is missing or not a log.</summary>
    public static IReadOnlyList<Diagnostic> Read(string xmlLogPath) => Read(xmlLogPath, out _);

    /// <summary>
    /// The findings in an xppbp XML log. <paramref name="readable"/> is false when the file is
    /// missing or not a log: a run without findings still writes one, so that is not a clean model.
    /// </summary>
    public static IReadOnlyList<Diagnostic> Read(string xmlLogPath, out bool readable)
    {
        readable = false;
        if (!File.Exists(xmlLogPath)) return [];
        XDocument doc;
        try { doc = XDocument.Load(xmlLogPath); }
        catch (System.Xml.XmlException) { return []; }
        readable = true;

        var list = new List<Diagnostic>();
        foreach (var d in doc.Descendants("Diagnostic"))
        {
            var path = (string?)d.Element("Path") ?? "";
            var (type, name) = ObjectOf(path);
            list.Add(new Diagnostic(
                (string?)d.Element("Severity") ?? "",
                (string?)d.Element("Moniker") ?? "",
                ((string?)d.Element("Message") ?? "").Trim(),
                path,
                (string?)d.Element("ElementType") ?? "",
                type, name,
                (int?)d.Element("Line"), (int?)d.Element("Column")));
        }
        return list;
    }

    /// <summary>The object a <c>dynamics://Type/Name/…</c> path names.</summary>
    internal static (string Type, string Name) ObjectOf(string path)
    {
        const string scheme = "dynamics://";
        if (!path.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return ("", "");
        var parts = path[scheme.Length..].Split('/');
        return (parts.Length > 0 ? parts[0] : "", parts.Length > 1 ? parts[1] : "");
    }

    /// <summary>
    /// The objects of a Visual Studio project, as (AOT folder without <c>Ax</c>, name):
    /// <c>&lt;Content Include="AxClass\MyClass" /&gt;</c> gives ("Class", "MyClass").
    /// </summary>
    public static IReadOnlyList<(string Type, string Name)> ProjectObjects(string rnrprojPath)
    {
        var doc = XDocument.Load(rnrprojPath);
        var items = new List<(string, string)>();
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "Content"))
        {
            var include = ((string?)e.Attribute("Include") ?? "").Replace('/', '\\');
            var slash = include.IndexOf('\\');
            if (slash <= 0) continue;
            var folder = include[..slash];
            var name = Path.GetFileNameWithoutExtension(include[(slash + 1)..]);
            if (folder.StartsWith("Ax", StringComparison.Ordinal)) folder = folder[2..];
            items.Add((folder, name));
        }
        return items;
    }

    /// <summary>Whether a finding is on one of <paramref name="objects"/>.</summary>
    public static bool InProject(Diagnostic d, IReadOnlyList<(string Type, string Name)> objects)
        => objects.Any(o => string.Equals(o.Name, d.ObjectName, StringComparison.OrdinalIgnoreCase)
                            && d.ObjectType.StartsWith(o.Type, StringComparison.OrdinalIgnoreCase));
}
