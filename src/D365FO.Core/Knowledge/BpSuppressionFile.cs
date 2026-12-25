using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Knowledge;

/// <summary>One <c>&lt;Diagnostic&gt;</c> of a model's <c>_BPSuppressions.xml</c>.</summary>
public sealed record BpSuppression(
    string DiagnosticType, string Severity, string Path, string Moniker, string Message, string Justification, int? Line);

/// <summary>A suppression that no longer suppresses anything, and why.</summary>
public sealed record StaleBpSuppression(BpSuppression Suppression, string Reason, string Detail);

/// <summary>
/// A model's <c>AxIgnoreDiagnosticList/&lt;Model&gt;_BPSuppressions.xml</c>: read, add a
/// <c>&lt;Diagnostic&gt;</c>, remove one, and find the stale ones.
/// </summary>
/// <remarks>
/// Edits are made on the text, so the rest of the file keeps its bytes: a reformatted file is a
/// diff a reviewer has to read. A new file takes the shape the shipped models use (UTF-8 with a
/// BOM, CRLF, tabs).
/// </remarks>
public static class BpSuppressionFile
{
    public const string Folder = "AxIgnoreDiagnosticList";
    public const string Kind = "ignorediagnosticlist";

    /// <summary>The object name of the file, <c>&lt;Model&gt;_BPSuppressions</c>.</summary>
    public static string ObjectName(string model) => $"{model}_BPSuppressions";

    /// <summary>The file's path in <paramref name="modelDir"/>.</summary>
    public static string PathIn(string modelDir, string model) => System.IO.Path.Combine(modelDir, Folder, ObjectName(model) + ".xml");

    /// <summary>The suppressions in <paramref name="text"/>, in file order, each with its line.</summary>
    public static IReadOnlyList<BpSuppression> Read(string text)
    {
        var root = XElement.Parse(text, LoadOptions.SetLineInfo);
        return root.Descendants().Where(e => e.Name.LocalName == "Diagnostic").Select(Of).ToList();
    }

    /// <summary>
    /// <paramref name="text"/> with <paramref name="entry"/> added at the end of its items, or a new
    /// file holding it when <paramref name="text"/> is null. Null with <paramref name="refusal"/> when
    /// the file already suppresses that moniker on that path.
    /// </summary>
    public static string? Add(string? text, string model, BpSuppression entry, out string? refusal)
    {
        refusal = null;
        if (text is null)
        {
            var nl = "\r\n";
            return string.Join(nl,
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
                "<IgnoreDiagnostics xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">",
                $"\t<Name>{Escape(ObjectName(model))}</Name>",
                "\t<Items>",
                Block(entry, "\t\t", "\t", nl),
                "\t</Items>",
                "</IgnoreDiagnostics>") + nl;
        }

        if (Read(text).FirstOrDefault(s => Same(s, entry.Moniker, entry.Path) && s.Message == entry.Message) is { } twin)
        {
            refusal = $"The file already suppresses {entry.Moniker} on {entry.Path} with that message (line {twin.Line}).";
            return null;
        }

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var close = Regex.Match(text, @"^(?<indent>[ \t]*)</Items>", RegexOptions.Multiline);
        if (close.Success)
        {
            var indent = close.Groups["indent"].Value;
            return text[..close.Index] + Block(entry, indent + Indent(text), Indent(text), newline) + newline + text[close.Index..];
        }

        // <Items /> or <Items></Items>, both on one line.
        var empty = Regex.Match(text, @"^(?<indent>[ \t]*)<Items\s*(/>|>\s*</Items>)", RegexOptions.Multiline);
        if (empty.Success)
        {
            var indent = empty.Groups["indent"].Value;
            var items = $"{indent}<Items>{newline}{Block(entry, indent + Indent(text), Indent(text), newline)}{newline}{indent}</Items>";
            return text[..empty.Index] + items + text[(empty.Index + empty.Length)..];
        }

        var end = text.LastIndexOf("</IgnoreDiagnostics>", StringComparison.Ordinal);
        if (end < 0) throw new XmlException("The file has no </IgnoreDiagnostics> end tag.");
        var unit = Indent(text);
        return text[..end] + $"{unit}<Items>{newline}{Block(entry, unit + unit, unit, newline)}{newline}{unit}</Items>{newline}" + text[end..];
    }

    /// <summary>
    /// <paramref name="text"/> without the suppressions of <paramref name="moniker"/> on
    /// <paramref name="path"/>, with how many went. Zero means nothing matched and the text is unchanged.
    /// </summary>
    public static (string Text, int Removed) Remove(string text, string moniker, string path)
    {
        var removed = 0;
        var result = Regex.Replace(text, @"(?<lead>\r?\n[ \t]*)?<Diagnostic>.*?</Diagnostic>", m =>
        {
            var block = m.Value[(m.Groups["lead"].Success ? m.Groups["lead"].Length : 0)..];
            XElement e;
            try { e = XElement.Parse(block); }
            catch (XmlException) { return m.Value; }
            if (!Same(Of(e), moniker, path)) return m.Value;
            removed++;
            return "";
        }, RegexOptions.Singleline);
        return (result, removed);
    }

    /// <summary>
    /// The suppressions that no longer apply: a second copy (same moniker, path and message), a
    /// best-practice moniker no rule set declares (only when the catalog is loaded), a path that
    /// is not a <c>dynamics://</c> URI, an object <paramref name="locate"/> finds in no model, and
    /// a method the object no longer has.
    /// </summary>
    /// <param name="suppressions">The suppressions of one file, in file order.</param>
    /// <param name="locate">
    /// The file of an object, by AOT folder and name, or null. A model's file also suppresses
    /// findings on objects of the models it references, so the object is looked for in all of them.
    /// </param>
    public static IReadOnlyList<StaleBpSuppression> Stale(IReadOnlyList<BpSuppression> suppressions, Func<string, string, string?> locate)
    {
        var stale = new List<StaleBpSuppression>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var objects = new Dictionary<string, XElement?>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in suppressions)
        {
            if (!seen.Add($"{s.Moniker}\n{s.Path}\n{s.Message}"))
            {
                stale.Add(new(s, "duplicate", $"{s.Moniker} on {s.Path} with this message is suppressed earlier in the file."));
                continue;
            }
            // Other diagnostic types (XppCodeCompatibility, MetadataCompatibility) have monikers of their own.
            if (string.Equals(s.DiagnosticType, "BestPractices", StringComparison.OrdinalIgnoreCase)
                && BpMonikerCatalog.IsPopulated && BpMonikerCatalog.Find(s.Moniker) is null)
            {
                stale.Add(new(s, "unknown-moniker", $"No rule set declares {s.Moniker}, so it suppresses nothing."));
                continue;
            }
            if (Target(s.Path) is not { } target)
            {
                stale.Add(new(s, "bad-path", $"'{s.Path}' is not a dynamics://<Type>/<Name> path."));
                continue;
            }
            var key = $"{target.Folder}/{target.Name}";
            if (!objects.TryGetValue(key, out var root))
            {
                root = locate(target.Folder, target.Name) is { } file ? Load(file) : null;
                objects[key] = root;
            }
            if (root is null)
            {
                stale.Add(new(s, "object-missing", $"No model has {key}.xml, so the finding cannot come back."));
                continue;
            }
            if (target.Method is { } method && !root.Descendants().Any(e => e.Name.LocalName == "Method"
                    && string.Equals(e.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value.Trim(), method, StringComparison.OrdinalIgnoreCase)))
            {
                stale.Add(new(s, "method-missing", $"{target.Name} has no method {method} any more."));
            }
        }
        return stale;
    }

    /// <summary>
    /// A <see cref="Stale"/> locator over model folders: <paramref name="first"/> first, then each
    /// of <paramref name="others"/>. Each AOT folder is listed once, on first use.
    /// </summary>
    public static Func<string, string, string?> Locator(string first, IEnumerable<string> others)
    {
        var dirs = new[] { first }.Concat(others.Where(d => !string.Equals(d, first, StringComparison.OrdinalIgnoreCase))).ToList();
        var byFolder = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        return (folder, name) =>
        {
            if (!byFolder.TryGetValue(folder, out var files))
            {
                files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in dirs)
                {
                    var path = System.IO.Path.Combine(dir, folder);
                    if (!Directory.Exists(path)) continue;
                    foreach (var f in Directory.EnumerateFiles(path, "*.xml"))
                        files.TryAdd(System.IO.Path.GetFileNameWithoutExtension(f), f);
                }
                byFolder[folder] = files;
            }
            return files.GetValueOrDefault(name);
        };
    }

    /// <summary>The object a <c>dynamics://</c> path names: its AOT folder, name and method, or null.</summary>
    public static (string Folder, string Name, string? Method)? Target(string path)
    {
        var m = Regex.Match(path.Trim(), @"^dynamics://(?<type>[A-Za-z0-9]+)/(?<name>[^/]+)(?<rest>/.*)?$");
        if (!m.Success) return null;
        var type = m.Groups["type"].Value;
        // The URI spells an EDT by its base type (EdtString, EdtInt, EdtEnum), all in AxEdt, and a
        // query by its type, QuerySimple, in AxQuery.
        var folder = type switch
        {
            "QuerySimple" => "AxQuery",
            _ when type.StartsWith("Edt", StringComparison.Ordinal) && !type.EndsWith("Extension", StringComparison.Ordinal) => "AxEdt",
            _ => "Ax" + type,
        };
        var method = Regex.Match(m.Groups["rest"].Value, @"/Method/(?<m>[^/]+)$");
        return (folder, m.Groups["name"].Value, method.Success ? method.Groups["m"].Value : null);
    }

    private static XElement? Load(string file)
    {
        try { return XElement.Load(file); }
        catch { return null; }
    }

    private static bool Same(BpSuppression s, string moniker, string path)
        => string.Equals(s.Moniker, moniker.Trim(), StringComparison.Ordinal)
            && string.Equals(s.Path, path.Trim(), StringComparison.OrdinalIgnoreCase);

    private static BpSuppression Of(XElement e)
    {
        string V(string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name)?.Value.Trim() ?? "";
        var line = e is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : (int?)null;
        return new BpSuppression(V("DiagnosticType"), V("Severity"), V("Path"), V("Moniker"), V("Message"), V("Justification"), line);
    }

    private static string Block(BpSuppression s, string indent, string unit, string newline)
    {
        var inner = indent + unit;
        var sb = new StringBuilder();
        sb.Append(indent).Append("<Diagnostic>").Append(newline);
        foreach (var (name, value) in new[]
        {
            ("DiagnosticType", s.DiagnosticType), ("Severity", s.Severity), ("Path", s.Path),
            ("Moniker", s.Moniker), ("Message", s.Message), ("Justification", s.Justification),
        })
        {
            sb.Append(inner).Append('<').Append(name).Append('>').Append(Escape(value)).Append("</").Append(name).Append('>').Append(newline);
        }
        sb.Append(indent).Append("</Diagnostic>");
        return sb.ToString();
    }

    // The indent unit the file uses: a tab, as the shipped files do, unless it indents with spaces.
    private static string Indent(string text)
        => Regex.Match(text, @"^( +)<Name>", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : "\t";

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
