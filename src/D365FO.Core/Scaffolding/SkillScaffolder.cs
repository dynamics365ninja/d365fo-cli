using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// Scaffolds an <c>AxSkill</c>: a built-in business skill the Dynamics 365 ERP MCP server serves
/// to agents (Microsoft Learn, "Create built-in business skills").
/// </summary>
/// <remarks>
/// <para>
/// A skill is two things on disk, both in the model's <c>AxSkill</c> folder:
/// <c>AxSkill\&lt;Name&gt;.xml</c> (the element: Name, Instructions, optional Resources and
/// FeatureClass) and <c>AxSkill\&lt;Name&gt;\SKILL.md</c> (YAML front matter and a Markdown
/// body), plus any resource files the element lists beside it.
/// </para>
/// <para>
/// Shapes are taken from the AxSkill files shipped with the platform and from the metadata
/// assembly's contract: the root is in <c>Metadata.V1</c>, children in the order Name,
/// Instructions, IsObsolete, Tags, Visibility, Resources, FeatureClass. <c>Instructions</c> is
/// the path of SKILL.md from the packages root (<c>&lt;Package&gt;\&lt;Model&gt;\AxSkill\&lt;Name&gt;\SKILL.md</c>).
/// <c>FeatureClass</c> names an <c>IFeature</c> class: the platform skips the skill while that
/// feature is off. SKILL.md is UTF-8 without a BOM, with CRLF line ends.
/// </para>
/// <para>
/// The SKILL.md checks mirror the platform's own (<c>McpBusinessSkillParser</c>,
/// <c>McpBusinessSkill.isValidName</c> / <c>isValidVersion</c> and the field sizes of
/// <c>McpBusinessSkill</c>), so a skill this writes is one the skill sync accepts rather than
/// one that is skipped on the environment after a deployment.
/// </para>
/// </remarks>
public static class SkillScaffolder
{
    /// <summary>AOT folder and root element.</summary>
    public const string Root = ObjectTypes.ObjectTypeRegistry.Folders.Skill;

    /// <summary>The instructions file inside the skill folder.</summary>
    public const string InstructionsFileName = "SKILL.md";

    /// <summary><c>McpBusinessSkill.Name</c>: StringSize 64.</summary>
    public const int NameMax = 64;

    /// <summary><c>McpBusinessSkill.Description</c>: StringSize 1000.</summary>
    public const int DescriptionMax = 1000;

    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>What the skill sync reads from the front matter.</summary>
    /// <param name="HasFrontMatter">False when the text does not open with <c>---</c> or the block is never closed.</param>
    /// <param name="Name">The skill's own name (front matter <c>name</c>).</param>
    /// <param name="Description">What agents pick the skill by.</param>
    /// <param name="Version"><c>metadata.version</c>, empty when absent.</param>
    /// <param name="Author"><c>metadata.author</c>, empty when absent.</param>
    /// <param name="Listed">The <c>fno-is-listed</c> value as written, empty when absent.</param>
    public sealed record FrontMatter(bool HasFrontMatter, string Name, string Description, string Version, string Author, string Listed);

    /// <summary>A resource file to write beside SKILL.md.</summary>
    /// <param name="RelativePath">Path inside the skill folder, forward slashes.</param>
    /// <param name="Content">The file's text, written with CRLF and no BOM.</param>
    public sealed record Resource(string RelativePath, string Content);

    /// <summary>A checked skill, ready to write. <see cref="Error"/> is set when nothing may be written.</summary>
    public sealed record Prepared(string? Error, string? Instructions, IReadOnlyList<Resource> Resources, FrontMatter? Front);

    private static readonly FrontMatter NoFrontMatter = new(false, "", "", "", "", "");

    /// <summary>
    /// Read the front matter the way the platform does: <c>---</c> on the first line, keys at the
    /// root indentation, <c>metadata:</c> children one level in, <c>|</c> block scalars, closed by
    /// a <c>---</c> line. Only what the skill sync reads is returned.
    /// </summary>
    public static FrontMatter ParseFrontMatter(string markdown)
    {
        var text = (markdown ?? "").TrimStart('\uFEFF');
        if (!text.StartsWith("---", StringComparison.Ordinal)) return NoFrontMatter;
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        if (lines[0] != "---") return NoFrontMatter;

        var root = new Dictionary<string, string>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        int rootIndent = -1, metadataIndent = -1;
        var inMetadata = false;
        var closed = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line == "---") { closed = true; break; }
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon < 1) continue;
            var indent = line.Length - trimmed.Length;
            if (rootIndent < 0) rootIndent = indent;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            var isMapping = value.Length == 0 || value.StartsWith('#');
            if (Regex.IsMatch(value, @"^\|[-+0-9]*\s*(#.*)?$"))
            {
                // Block scalar: the more-indented lines that follow, joined with \n.
                var block = new List<string>();
                var blockIndent = -1;
                while (i + 1 < lines.Length)
                {
                    var next = lines[i + 1];
                    if (next == "---") break;
                    var nextTrim = next.TrimStart();
                    var nextIndent = next.Length - nextTrim.Length;
                    if (nextTrim.Length > 0)
                    {
                        if (blockIndent < 0)
                        {
                            if (nextIndent <= indent) break;
                            blockIndent = nextIndent;
                        }
                        else if (nextIndent < blockIndent) break;
                    }
                    block.Add(nextTrim.Length > 0 ? next[blockIndent..] : "");
                    i++;
                }
                value = string.Join('\n', block).TrimEnd('\n');
            }
            else
            {
                value = Unquote(value);
            }

            if (indent == rootIndent)
            {
                root[key] = value;
                inMetadata = key == "metadata" && isMapping;
                metadataIndent = -1;
            }
            else if (inMetadata && indent > rootIndent)
            {
                if (metadataIndent < 0) metadataIndent = indent;
                if (indent == metadataIndent) metadata[key] = value;
            }
        }
        if (!closed) return NoFrontMatter;
        return new FrontMatter(true,
            root.GetValueOrDefault("name") ?? "",
            root.GetValueOrDefault("description") ?? "",
            metadata.GetValueOrDefault("version") ?? "",
            metadata.GetValueOrDefault("author") ?? "",
            root.GetValueOrDefault("fno-is-listed") ?? "");
    }

    /// <summary>Strip one pair of matching quotes, as <c>McpBusinessSkillParser.parseScalar</c> does.</summary>
    private static string Unquote(string value)
    {
        var v = value.Trim();
        if (v.Length >= 2 && (v[0] == '"' || v[0] == '\'') && v[^1] == v[0])
        {
            var inner = v[1..^1];
            return v[0] == '\''
                ? inner.Replace("''", "'")
                : inner.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        // An unquoted scalar ends at a comment.
        var hash = Regex.Match(v, @"\s#");
        return (hash.Success ? v[..hash.Index] : v).Trim();
    }

    /// <summary><c>McpBusinessSkill.isValidName</c>: lowercase letters, digits and hyphens, no hyphen at either end.</summary>
    public static bool IsValidSkillName(string name)
        => name.Length <= NameMax && Regex.IsMatch(name, "^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$");

    /// <summary><c>McpBusinessSkill.isValidVersion</c>: MAJOR.MINOR.PATCH without leading zeros.</summary>
    public static bool IsValidSkillVersion(string version)
        => Regex.IsMatch(version, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$");

    /// <summary>Every reason the skill sync would refuse or mangle this SKILL.md. Empty when it is fine.</summary>
    public static IReadOnlyList<string> InstructionProblems(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return ["SKILL.md is empty: pass the whole text, front matter first."];
        var fm = ParseFrontMatter(markdown);
        if (!fm.HasFrontMatter)
        {
            return ["SKILL.md has no front matter: it must open with a `---` line and close the block with another " +
                    "`---` line. Without it the platform reads the whole file as the body and the skill has no name."];
        }
        var problems = new List<string>();
        if (fm.Name.Length == 0) problems.Add("front matter has no `name`.");
        else if (!IsValidSkillName(fm.Name))
        {
            problems.Add($"front matter name \"{fm.Name}\" is invalid: lowercase letters, digits and hyphens only, " +
                         $"no hyphen at the start or end, at most {NameMax} characters (McpBusinessSkill.isValidName).");
        }
        if (string.IsNullOrWhiteSpace(fm.Description)) problems.Add("front matter has no `description`: agents pick a skill by it.");
        else if (fm.Description.Length > DescriptionMax)
        {
            problems.Add($"front matter description is {fm.Description.Length} characters, the limit is " +
                         $"{DescriptionMax} (McpBusinessSkill.Description).");
        }
        if (fm.Version.Length > 0 && !IsValidSkillVersion(fm.Version))
            problems.Add($"metadata.version \"{fm.Version}\" is not MAJOR.MINOR.PATCH (McpBusinessSkill.isValidVersion).");
        if (fm.Listed.Length > 0 && !Regex.IsMatch(fm.Listed, "^(true|false)$", RegexOptions.IgnoreCase))
            problems.Add($"fno-is-listed is \"{fm.Listed}\": write true or false.");
        return problems;
    }

    /// <summary>
    /// A resource path the element can list: relative, inside the skill folder, not SKILL.md
    /// itself. Returns the path with forward slashes, or the problem.
    /// </summary>
    public static (string? Path, string? Problem) NormalizeResourcePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return (null, "a resource has no relative path.");
        var p = relativePath.Trim().Replace('\\', '/');
        if (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        if (Regex.IsMatch(p, "^[A-Za-z]:") || p.StartsWith('/'))
            return (null, $"resource \"{relativePath}\" is absolute: give a path inside the skill folder.");
        if (p.Split('/').Any(seg => seg is ".." or ""))
            return (null, $"resource \"{relativePath}\" leaves the skill folder or has an empty segment.");
        if (string.Equals(p, InstructionsFileName, StringComparison.OrdinalIgnoreCase))
            return (null, "SKILL.md is the instructions, not a resource.");
        return (p, null);
    }

    /// <summary>CRLF line ends, no BOM, as every shipped SKILL.md.</summary>
    public static string ToSkillFileText(string text)
        => (text ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\n", "\r\n");

    /// <summary>The bytes a skill file is written as: UTF-8 without a BOM.</summary>
    public static byte[] FileBytes(string text) => new UTF8Encoding(false).GetBytes(ToSkillFileText(text));

    /// <summary>
    /// Check what the caller passed. Nothing may be written when <see cref="Prepared.Error"/> is set:
    /// a refused SKILL.md never leaves an element behind that the skill sync then skips.
    /// </summary>
    public static Prepared Prepare(string? instructions, IEnumerable<Resource>? resources)
    {
        var problems = InstructionProblems(instructions).ToList();
        var checkedResources = new List<Resource>();
        foreach (var r in resources ?? [])
        {
            var (path, problem) = NormalizeResourcePath(r.RelativePath);
            if (problem is not null) { problems.Add(problem); continue; }
            if (checkedResources.Any(x => string.Equals(x.RelativePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"resource \"{path}\" is listed twice.");
                continue;
            }
            checkedResources.Add(new Resource(path!, r.Content ?? ""));
        }
        if (problems.Count > 0)
        {
            return new Prepared(
                "SKILL.md or its resources would be refused by the platform's skill sync:\n- " + string.Join("\n- ", problems),
                null, [], null);
        }
        return new Prepared(null, ToSkillFileText(instructions!), checkedResources, ParseFrontMatter(instructions!));
    }

    /// <summary>
    /// <c>&lt;Package&gt;\&lt;Model&gt;\AxSkill\&lt;Name&gt;\SKILL.md</c>, the path the element's
    /// <c>Instructions</c> holds.
    /// </summary>
    public static string InstructionsPath(string package, string model, string name)
        => $"{package}\\{model}\\{Root}\\{name}\\{InstructionsFileName}";

    /// <summary>
    /// The package and model an element path sits in, when it has the layout
    /// <c>…\&lt;Package&gt;\&lt;Model&gt;\AxSkill\&lt;Name&gt;.xml</c>; nulls otherwise.
    /// </summary>
    /// <remarks>
    /// Split on both separators rather than through <see cref="System.IO.Path"/>: packages paths
    /// are Windows paths, and on a Linux host <c>Path</c> does not treat a backslash as a
    /// separator, so <c>C:\Packages\…</c> would read as one file name.
    /// </remarks>
    public static (string? Package, string? Model) PackageAndModelOf(string elementPath)
    {
        var parts = (elementPath ?? "").Split('\\', '/').Where(s => s.Length > 0).ToArray();
        if (parts.Length < 4 || !string.Equals(parts[^2], Root, StringComparison.OrdinalIgnoreCase)) return (null, null);
        return (parts[^4], parts[^3]);
    }

    /// <summary>The folder that holds SKILL.md and the resources: the element path without <c>.xml</c>.</summary>
    public static string ContentDirectory(string elementPath)
        => elementPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? elementPath[..^4] : elementPath;

    /// <summary>True when the file is an element of an <c>AxSkill</c> folder.</summary>
    public static bool IsElementPath(string filePath)
        => Regex.IsMatch(filePath ?? "", @"[\\/]AxSkill[\\/][^\\/]+\.xml$", RegexOptions.IgnoreCase);

    /// <summary>The <c>AxSkill</c> element.</summary>
    /// <param name="name">Element name (the AOT object name, not the front-matter name).</param>
    /// <param name="instructionsPath">SKILL.md from the packages root (<see cref="InstructionsPath"/>).</param>
    /// <param name="resourcePaths">Resource paths relative to the skill folder.</param>
    /// <param name="featureClass">An <c>IFeature</c> class gating the skill, or null.</param>
    public static XDocument Skill(string name, string instructionsPath, IEnumerable<string>? resourcePaths = null, string? featureClass = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Skill name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(instructionsPath))
            throw new ArgumentException("A skill needs the path of its SKILL.md.", nameof(instructionsPath));

        var root = new XElement(Root,
            new XAttribute(XNamespace.Xmlns + "i", Xsi.NamespaceName),
            new XElement("Name", name),
            new XElement("Instructions", instructionsPath));
        var resources = (resourcePaths ?? []).ToList();
        if (resources.Count > 0)
            root.Add(new XElement("Resources", resources.Select(r => new XElement("AxSkillResource", new XElement("RelativePath", r)))));
        if (!string.IsNullOrWhiteSpace(featureClass)) root.Add(new XElement("FeatureClass", featureClass.Trim()));
        return new XDocument(root);
    }

    /// <summary>The files to write beside the element: SKILL.md first, then the resources.</summary>
    public static IReadOnlyList<ScaffoldFileWriter.CompanionFile> Companions(Prepared prepared)
    {
        if (prepared.Instructions is null) return [];
        var files = new List<ScaffoldFileWriter.CompanionFile> { new(InstructionsFileName, FileBytes(prepared.Instructions)) };
        files.AddRange(prepared.Resources.Select(r => new ScaffoldFileWriter.CompanionFile(r.RelativePath, FileBytes(r.Content))));
        return files;
    }
}
