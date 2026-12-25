using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// A model's descriptor (<c>&lt;package&gt;\Descriptor\&lt;Model&gt;.xml</c>): create a new model with
/// one, and add or remove module references and <c>InternalsVisibleTo</c> entries in one that exists.
/// </summary>
/// <remarks>
/// The shape is the one Visual Studio writes and the metadata provider reads: members in
/// contract (alphabetical) order, string lists in the DataContract arrays namespace, the layer
/// as its ordinal, tabs and CRLF. A four-element descriptor is enough for the extractor but
/// not for the compiler, which needs <c>ModelModule</c> (see <see cref="Eval.L3ModelProvisioner"/>).
/// </remarks>
public static class ModelDescriptor
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace Arrays = "http://schemas.microsoft.com/2003/10/Serialization/Arrays";

    /// <summary>The layers by name, in ordinal order (<c>sys</c> is 0, <c>usr</c> is 14).</summary>
    public static readonly IReadOnlyList<string> Layers =
        ["sys", "syp", "gls", "glp", "fpk", "fpp", "sln", "slp", "isv", "isp", "var", "vap", "cus", "cup", "usr", "usp"];

    /// <summary>What <see cref="Create"/> wrote.</summary>
    /// <param name="PackageFolder">The package folder, <c>&lt;root&gt;\&lt;Model&gt;</c>.</param>
    /// <param name="ModelFolder">The folder the model's objects go in, <c>&lt;root&gt;\&lt;Model&gt;\&lt;Model&gt;</c>.</param>
    /// <param name="DescriptorPath">The descriptor file.</param>
    /// <param name="Id">The model id written.</param>
    public sealed record Created(string PackageFolder, string ModelFolder, string DescriptorPath, int Id);

    /// <summary>
    /// Write a new model: its package folder under <paramref name="root"/>, the empty model folder
    /// and the descriptor. Refuses (throws <see cref="InvalidOperationException"/>) when the package
    /// folder exists already.
    /// </summary>
    public static Created Create(
        string root, string name, string publisher, string layer, IReadOnlyList<string> references,
        string? description = null, string? displayName = null, IReadOnlyCollection<int>? usedIds = null)
    {
        var layerOrdinal = LayerOrdinal(layer)
            ?? throw new ArgumentException($"Unknown layer '{layer}'. Layers: {string.Join(", ", Layers)}.", nameof(layer));
        var package = Path.Combine(root, name);
        if (Directory.Exists(package))
            throw new InvalidOperationException($"The folder {package} exists already.");

        var id = NewId(name, usedIds ?? []);
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("AxModelInfo",
                new XAttribute(XNamespace.Xmlns + "i", Xsi),
                StringList("AppliedUpdates", []),
                new XElement("Customization", "Allow"),
                new XElement("Description", description ?? ""),
                new XElement("DisplayName", displayName ?? name),
                new XElement("Id", id),
                StringList("InternalsVisibleTo", []),
                new XElement("Layer", layerOrdinal),
                new XElement("Locked", "false"),
                new XElement("ModelModule", name),
                new XElement("ModelReferences", new XAttribute(XNamespace.Xmlns + "d2p1", Arrays), new XAttribute(Xsi + "nil", "true")),
                StringList("ModuleReferences", references.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(r => r, StringComparer.OrdinalIgnoreCase)),
                new XElement("Name", name),
                new XElement("Publisher", publisher),
                new XElement("SolutionId", Guid.Empty.ToString()),
                new XElement("VersionBuild", 0),
                new XElement("VersionMajor", 1),
                new XElement("VersionMinor", 0),
                new XElement("VersionRevision", 0)));

        var modelFolder = Path.Combine(package, name);
        var descriptorPath = Path.Combine(package, "Descriptor", name + ".xml");
        Directory.CreateDirectory(modelFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(descriptorPath)!);
        Save(doc, descriptorPath);
        return new Created(package, modelFolder, descriptorPath, id);
    }

    /// <summary>What <see cref="Edit"/> changed.</summary>
    public sealed record Edited(
        IReadOnlyList<string> AddedReferences, IReadOnlyList<string> RemovedReferences,
        IReadOnlyList<string> AddedInternalsVisibleTo, IReadOnlyList<string> RemovedInternalsVisibleTo,
        IReadOnlyList<string> Unchanged)
    {
        /// <summary>True when the file was written.</summary>
        public bool Changed => AddedReferences.Count + RemovedReferences.Count + AddedInternalsVisibleTo.Count + RemovedInternalsVisibleTo.Count > 0;
    }

    /// <summary>
    /// Add and remove <c>ModuleReferences</c> and <c>InternalsVisibleTo</c> entries. A name already
    /// there (or, for a removal, not there) is reported in <see cref="Edited.Unchanged"/>. The file
    /// is written only when something changed, in the layout it had.
    /// </summary>
    public static Edited Edit(
        string descriptorPath,
        IEnumerable<string>? addReferences = null, IEnumerable<string>? removeReferences = null,
        IEnumerable<string>? addInternalsVisibleTo = null, IEnumerable<string>? removeInternalsVisibleTo = null)
    {
        var doc = XDocument.Load(descriptorPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new InvalidDataException($"{descriptorPath} is empty.");
        if (root.Name.LocalName != "AxModelInfo")
            throw new InvalidDataException($"{descriptorPath} is not a model descriptor (root <{root.Name.LocalName}>).");

        var unchanged = new List<string>();
        var addedRefs = Change(root, "ModuleReferences", addReferences, add: true, unchanged, "reference");
        var removedRefs = Change(root, "ModuleReferences", removeReferences, add: false, unchanged, "reference");
        var addedIvt = Change(root, "InternalsVisibleTo", addInternalsVisibleTo, add: true, unchanged, "InternalsVisibleTo");
        var removedIvt = Change(root, "InternalsVisibleTo", removeInternalsVisibleTo, add: false, unchanged, "InternalsVisibleTo");
        var result = new Edited(addedRefs, removedRefs, addedIvt, removedIvt, unchanged);
        if (result.Changed)
        {
            Guardrails.PathGuard.EnsureNotReadOnly(descriptorPath);
            // Re-indent from scratch: the whitespace nodes kept on load do not fit new entries.
            var clean = XDocument.Parse(doc.ToString(SaveOptions.DisableFormatting), LoadOptions.None);
            foreach (var text in clean.DescendantNodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).ToList())
                text.Remove();
            Save(clean, descriptorPath);
        }
        return result;
    }

    /// <summary>The descriptor of <paramref name="model"/> under <paramref name="roots"/>, or null.</summary>
    public static string? Find(IEnumerable<string?> roots, string model)
    {
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            IEnumerable<string> packages;
            try { packages = Directory.EnumerateDirectories(root!); }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var package in packages)
            {
                var folder = Path.Combine(package, "Descriptor");
                if (!Directory.Exists(folder)) continue;
                // The file's own spelling, not the caller's: the name ignores case, a path used later may not.
                var path = Directory.EnumerateFiles(folder, "*.xml")
                    .FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), model, StringComparison.OrdinalIgnoreCase));
                if (path is not null) return path;
            }
        }
        return null;
    }

    /// <summary>Every model id the descriptors under <paramref name="roots"/> use.</summary>
    public static HashSet<int> UsedIds(IEnumerable<string?> roots)
    {
        var ids = new HashSet<int>();
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateDirectories(root!).SelectMany(p => Directory.Exists(Path.Combine(p, "Descriptor")) ? Directory.EnumerateFiles(Path.Combine(p, "Descriptor"), "*.xml") : []).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                try
                {
                    var id = XDocument.Load(file).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Id")?.Value;
                    if (int.TryParse(id, out var n)) ids.Add(n);
                }
                catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException) { }
            }
        }
        return ids;
    }

    /// <summary>The ordinal of a layer name, or null for an unknown one.</summary>
    public static int? LayerOrdinal(string layer)
    {
        var i = Layers.ToList().FindIndex(l => string.Equals(l, layer?.Trim(), StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : i;
    }

    private static List<string> Change(XElement root, string collection, IEnumerable<string>? names, bool add, List<string> unchanged, string what)
    {
        var changed = new List<string>();
        foreach (var raw in names ?? [])
        {
            var name = raw.Trim();
            if (name.Length == 0) continue;
            var list = root.Elements().FirstOrDefault(e => e.Name.LocalName == collection);
            var entries = list?.Elements().Where(e => e.Name.LocalName == "string").ToList() ?? [];
            var existing = entries.FirstOrDefault(e => string.Equals(e.Value.Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (add)
            {
                if (existing is not null) { unchanged.Add($"{what} {name}: already there"); continue; }
                if (list is null)
                {
                    list = StringList(collection, []);
                    InsertInOrder(root, list);
                }
                list.Attribute(Xsi + "nil")?.Remove();
                if (list.Attribute(XNamespace.Xmlns + "d2p1") is null) list.SetAttributeValue(XNamespace.Xmlns + "d2p1", Arrays);
                var entry = new XElement(Arrays + "string", name);
                var next = entries.FirstOrDefault(e => string.Compare(e.Value.Trim(), name, StringComparison.OrdinalIgnoreCase) > 0);
                if (next is not null) next.AddBeforeSelf(entry); else list.Add(entry);
                changed.Add(name);
            }
            else
            {
                if (existing is null) { unchanged.Add($"{what} {name}: not there"); continue; }
                existing.Remove();
                changed.Add(name);
            }
        }
        return changed;
    }

    /// <summary>Put a member the file lacks where the contract's alphabetical order has it.</summary>
    private static void InsertInOrder(XElement root, XElement member)
    {
        var after = root.Elements().LastOrDefault(e => string.CompareOrdinal(e.Name.LocalName, member.Name.LocalName) < 0);
        if (after is null) root.AddFirst(member); else after.AddAfterSelf(member);
    }

    private static XElement StringList(string name, IEnumerable<string> values)
        => new(name, new XAttribute(XNamespace.Xmlns + "d2p1", Arrays), values.Select(v => new XElement(Arrays + "string", v)));

    private static void Save(XDocument doc, string path)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            IndentChars = "\t",
            NewLineChars = "\r\n",
            NewLineHandling = NewLineHandling.Replace,
        };
        using (var writer = XmlWriter.Create(path, settings)) doc.Save(writer);
    }

    /// <summary>
    /// A model id no descriptor under the roots uses: derived from the name, so the same name gets
    /// the same id on every machine, and moved on when it is taken. In the range Visual Studio's
    /// own new models use, well apart from the ids of shipped models.
    /// </summary>
    private static int NewId(string name, IReadOnlyCollection<int> used)
    {
        var hash = 17;
        foreach (var c in name.ToLowerInvariant()) hash = unchecked(hash * 31 + c);
        var id = 896_000_000 + Math.Abs(hash % 1_000_000);
        while (used.Contains(id)) id++;
        return id;
    }
}
