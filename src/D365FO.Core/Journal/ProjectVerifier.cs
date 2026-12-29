using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365FO.Core.Journal;

/// <summary>
/// Does the model on disk and its Visual Studio projects agree about what exists?
/// </summary>
/// <remarks>
/// <para>
/// A generated object reaches the AOT only if the XML is in the model folder AND a
/// <c>.rnrproj</c> references it. The two can disagree in both directions and neither one
/// complains: an XML no project lists builds nowhere, and a project entry whose file is
/// gone fails the build with a path, not a reason. The write path registers objects as it
/// creates them, so the usual cause of a disagreement is a hand edit, a merge, or a file copied
/// in from elsewhere — exactly the cases nobody is watching.
/// </para>
/// <para>
/// By default the project is looked for beside the model folder, as in a classic
/// <c>PackagesLocalDirectory</c> layout. A repository that keeps its projects apart
/// (<c>Projects\X\*.rnrproj</c> against <c>Metadata\X\X</c>) names them with <c>projects</c>: a
/// folder searched recursively, or a <c>.sln</c>. Every project there whose <c>&lt;Model&gt;</c>
/// is this model counts, so an object can also be found in several of them, and a project the
/// solution does not list can be found too.
/// </para>
/// <para>
/// A project with no explicit item list is not judged: some project shapes glob their content,
/// and calling every file "unregistered" there would be a wall of false findings.
/// </para>
/// </remarks>
public static class ProjectVerifier
{
    /// <param name="Object">Object name, without the .xml. For NOT_IN_SOLUTION, the project name.</param>
    /// <param name="AxFolder">AOT subfolder it lives in, e.g. AxTable. Empty for NOT_IN_SOLUTION.</param>
    /// <param name="Finding">MISSING_FILE | UNREGISTERED | INCOMPLETE_ENTRY | IN_SEVERAL_PROJECTS | NOT_IN_SOLUTION.</param>
    /// <param name="Detail">What is wrong, and what it means for a build.</param>
    /// <param name="Projects">The project files concerned, when projects were searched for.</param>
    public sealed record Issue(string Object, string AxFolder, string Finding, string Detail,
        IReadOnlyList<string>? Projects = null);

    /// <summary>
    /// An object entry in a project: as written, and as compared. <paramref name="LacksContent"/> marks
    /// a label file or resource whose content file (<c>.label.txt</c>, <c>.xlsx</c>) has no entry in the project.
    /// </summary>
    private sealed record Entry(string Include, string Key, bool LacksContent);

    /// <summary>
    /// One project file that was read. <paramref name="References"/> are the assemblies it
    /// references: each is an <c>AxReference</c> object in the model, listed as a
    /// <c>&lt;Reference&gt;</c> rather than as content, and several projects may reference the same one.
    /// </summary>
    private sealed record Project(string Path, List<Entry> Entries, List<string> References);

    /// <summary>
    /// <c>Ax&lt;Kind&gt;\&lt;Name&gt;</c>, with or without <c>.xml</c>: the entries that name an
    /// object. Folders, references and deeper paths (label resources) are something else.
    /// </summary>
    private static readonly Regex ObjectInclude = new(@"^(Ax[A-Za-z]+)[\\/]([^\\/]+)$", RegexOptions.Compiled);

    /// <summary>A <c>.sln</c> line that lists a D365FO project.</summary>
    private static readonly Regex SolutionProject = new(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.rnrproj)""",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>Cross-check a model folder against its <c>.rnrproj</c> files.</summary>
    /// <param name="modelFolder">
    /// The inner model folder — the one holding the <c>Ax*</c> subdirectories. Its name is the
    /// model name projects are matched on.
    /// </param>
    /// <param name="expected">
    /// Optional names the caller believes it created (<c>AxTable/ConFleetVehicle</c> or plain
    /// <c>ConFleetVehicle</c>). Each is checked explicitly, so "I just generated these five" gets
    /// an answer about those five rather than about the whole model.
    /// </param>
    /// <param name="projects">
    /// A folder (searched recursively) or a <c>.sln</c> holding the model's projects. Null looks
    /// for one project beside the model folder.
    /// </param>
    /// <param name="fixProject">
    /// When set, every UNREGISTERED object, and every content file entry its label files and
    /// resources lack, is added to this <c>.rnrproj</c> and the check runs again. Nothing else is changed: entries pointing at missing files and objects listed twice
    /// are left for a person to decide.
    /// </param>
    /// <param name="changedOnly">
    /// Judge only the model's objects changed against HEAD or untracked, per git: a repository that
    /// keeps one project per ticket asks whether the ticket's projects list what the ticket changed,
    /// not the whole model. Entries whose file is gone are still reported.
    /// </param>
    public static ToolResult<object> Verify(string modelFolder, IReadOnlyList<string>? expected = null,
        string? projects = null, string? fixProject = null, bool changedOnly = false)
    {
        if (string.IsNullOrWhiteSpace(modelFolder) || !Directory.Exists(modelFolder))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"No such model folder: {modelFolder}",
                "Point this at the inner <Model>/<Model> folder — the one holding the Ax* subdirectories.");

        var model = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelFolder)));

        if (fixProject is not null)
        {
            if (!RnrProjRegistry.IsProjectFile(fixProject))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{fixProject}' is not an existing .rnrproj file.",
                    "Name the project the unregistered objects should be added to.");
            if (projects is null)
            {
                var beside = RnrProjRegistry.FindRnrProj(modelFolder);
                if (beside is null)
                    return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        "No project beside the model folder, so which objects are unregistered cannot be told.",
                        "Add --projects <dir|sln> so every project of the model is read first.");
                // Writing to another file would add objects that may already be listed there, and
                // the check that follows would not read it.
                if (!SamePath(beside, fixProject))
                    return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"{fixProject} is not the project beside the model folder ({beside}), which is the one checked.",
                        "Name that project, or add --projects <dir|sln> so every project of the model is read first.");
            }
        }

        HashSet<string>? changed = null;
        if (changedOnly)
        {
            var (files, error) = D365FO.Core.Analysis.WorkspaceReview.ChangedFiles(modelFolder);
            if (files is null)
                return ToolResult<object>.Fail(D365FoErrorCodes.GitFailed,
                    $"--changed could not list the model's changed files: {error}.",
                    "The model folder must be inside a git work tree.");
            // AxTable\ConTable.xml → AxTable\ConTable, the key the check uses.
            changed = files
                .Where(f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                            && Path.GetFileName(Path.GetDirectoryName(f))?.StartsWith("Ax", StringComparison.Ordinal) == true)
                .Select(f => Path.GetFileName(Path.GetDirectoryName(f)) + "\\" + Path.GetFileNameWithoutExtension(f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var first = Check(modelFolder, model, expected, projects, fixProject, changed: changed);
        if (fixProject is null || !first.Ok || first.ToFix.Count == 0)
            return first.Result;

        // Every project that builds this model was read, so the unregistered ones are in none of
        // them; the rest are label files and resources this project lists without their content file.
        var added = new List<string>();
        var fixWarnings = new List<string>();
        try
        {
            foreach (var issue in first.ToFix)
            {
                var reg = RnrProjRegistry.RegisterInProject(fixProject, issue.AxFolder, issue.Object, model,
                    RnrProjRegistry.ResourceFileName(issue.AxFolder, Path.Combine(modelFolder, issue.AxFolder, issue.Object + ".xml")));
                if (reg.Delta is { } delta) added.Add(delta.Include);
                if (reg.Warning is { } warning) fixWarnings.Add(warning);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
                                   or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                $"Could not register objects in {fixProject}: {ex.Message}",
                added.Count > 0 ? $"{added.Count} entries were added before the failure: {string.Join(", ", added)}." : null);
        }

        return Check(modelFolder, model, expected, projects, fixProject, added, changed, fixWarnings).Result;
    }

    private sealed record Outcome(bool Ok, ToolResult<object> Result, IReadOnlyList<Issue> ToFix);

    private static Outcome Check(string modelFolder, string model, IReadOnlyList<string>? expected,
        string? projectsPath, string? fixProject, IReadOnlyList<string>? added = null, HashSet<string>? changed = null,
        IReadOnlyList<string>? fixWarnings = null)
    {
        // Key: AxFolder\Name (no .xml). Value: the file as the model holds it.
        var onDisk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var axDir in Directory.EnumerateDirectories(modelFolder, "Ax*"))
        {
            var axName = Path.GetFileName(axDir);
            foreach (var file in Directory.EnumerateFiles(axDir, "*.xml", SearchOption.TopDirectoryOnly))
                onDisk[axName + "\\" + Path.GetFileNameWithoutExtension(file)] = axName + "\\" + Path.GetFileName(file);
        }

        var warnings = new List<string>(fixWarnings ?? []);
        var issues = new List<Issue>();
        var projectList = new List<Project>();
        string? solution = null;
        var otherModelProjects = 0;
        string? singleProject = null;

        if (projectsPath is null)
        {
            singleProject = RnrProjRegistry.FindRnrProj(modelFolder);
            if (singleProject is not null)
            {
                var read = ReadProject(singleProject);
                if (read.Error is not null)
                    return new Outcome(false, ToolResult<object>.Fail(D365FoErrorCodes.SourceUnreadable,
                        $"Could not read {singleProject}: {read.Error}"), []);
                projectList.Add(new Project(singleProject, read.Entries, read.References));
            }
        }
        else
        {
            var found = Discover(projectsPath);
            if (found.Error is not null)
                return new Outcome(false, found.Error, []);
            solution = found.Solution;

            var otherModels = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in found.Projects)
            {
                var read = ReadProject(path);
                if (read.Error is not null)
                {
                    warnings.Add($"{path} could not be read ({read.Error}), so what it lists was not checked.");
                    continue;
                }
                if (read.Model is null)
                {
                    warnings.Add($"{path} names no <Model>, so it was not counted for any model.");
                    continue;
                }
                if (!string.Equals(read.Model, model, StringComparison.OrdinalIgnoreCase))
                {
                    otherModelProjects++;
                    otherModels.Add(read.Model);
                    continue;
                }
                projectList.Add(new Project(path, read.Entries, read.References));
            }

            if (projectList.Count == 0)
                return new Outcome(false, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"No .rnrproj under {projectsPath} builds model '{model}'.",
                    otherModels.Count > 0
                        ? $"The projects found build: {string.Join(", ", otherModels)}. Check the model name or the folder."
                        : "Point --projects at the folder or .sln that holds the model's projects."), []);

            if (fixProject is not null && !projectList.Any(p => SamePath(p.Path, fixProject)))
                return new Outcome(false, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{fixProject} is not one of the projects under {projectsPath} that build model '{model}'.",
                    "Name one of them, so the object lands in a project the check reads."), []);

            // A project the solution does not list is not built with it.
            if (solution is not null)
            {
                foreach (var p in projectList.Where(p => !found.InSolution.Contains(p.Path)))
                    issues.Add(new Issue(Path.GetFileNameWithoutExtension(p.Path), "", "NOT_IN_SOLUTION",
                        $"{Path.GetFileName(p.Path)} builds model '{model}' but {Path.GetFileName(solution)} does not list it, "
                        + "so a build of the solution skips every object only this project lists.",
                        [p.Path]));
                foreach (var missing in found.SolutionEntriesMissing)
                    warnings.Add($"{Path.GetFileName(solution)} lists {missing}, and no such file exists.");
            }
        }

        // Which projects list each object.
        var listedBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projectList)
        foreach (var e in p.Entries)
        {
            if (!listedBy.TryGetValue(e.Key, out var list)) listedBy[e.Key] = list = [];
            if (!list.Contains(p.Path, StringComparer.OrdinalIgnoreCase)) list.Add(p.Path);
        }
        var referenced = new HashSet<string>(projectList.SelectMany(p => p.References), StringComparer.OrdinalIgnoreCase);
        var hasItemList = projectList.Any(p => p.Entries.Count > 0);
        var several = projectsPath is not null;

        // Project entries whose file is gone.
        foreach (var p in projectList)
        foreach (var e in p.Entries.DistinctBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (onDisk.ContainsKey(e.Key)) continue;
            var parts = e.Key.Split('\\');
            issues.Add(new Issue(parts[1], parts[0], "MISSING_FILE",
                $"{(several ? Path.GetFileName(p.Path) : "The project")} references {e.Include}, and no such file is in the model. "
                + "The build fails on the path, which does not say that the object was deleted or never arrived.",
                several ? [p.Path] : null));
        }

        // A label file or resource listed without its content file. Judged per project: a label file
        // may be in several, and one that lists both entries says nothing about the others.
        var toFix = new List<Issue>();
        foreach (var p in projectList)
        foreach (var e in p.Entries.Where(e => e.LacksContent && onDisk.ContainsKey(e.Key)).DistinctBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            var parts = e.Key.Split('\\');
            var resource = string.Equals(parts[0], "AxResource", StringComparison.OrdinalIgnoreCase);
            var file = resource
                ? RnrProjRegistry.ResourceFileName(parts[0], Path.Combine(modelFolder, onDisk[e.Key].Replace('\\', Path.DirectorySeparatorChar)))
                : RnrProjRegistry.LabelTextFileName(parts[1]);
            var issue = new Issue(parts[1], parts[0], "INCOMPLETE_ENTRY",
                $"{(several ? Path.GetFileName(p.Path) : "The project")} lists {e.Include} without the entry for its {(resource ? "content" : "text")} file"
                + (file is null ? "" : $" ({file})")
                + ", which Visual Studio writes beside it. "
                + (resource && file is null
                    ? "Its XML names no file, so nothing can add it: correct <FileName> first."
                    : $"`d365fo project add <rnrproj> {(resource ? "resource" : "labelfile")} {parts[1]}` or `verify --fix` adds it."),
                several ? [p.Path] : null);
            issues.Add(issue);
            if (fixProject is not null && SamePath(p.Path, fixProject)) toFix.Add(issue);
        }

        if (hasItemList)
        {
            foreach (var (key, file) in onDisk)
            {
                if (changed is not null && !changed.Contains(key)) continue;
                var parts = key.Split('\\');
                if (!listedBy.TryGetValue(key, out var by))
                {
                    if (referenced.Contains(key)) continue;
                    var issue = new Issue(parts[1], parts[0], "UNREGISTERED",
                        several
                            ? $"{file} is in the model folder but in none of the {projectList.Count} project(s) that build '{model}', "
                              + "so it is not compiled and the AOT never sees it."
                            : $"{file} is in the model folder but not in the project, so it is not compiled and the AOT "
                              + "never sees it. Nothing reports this — the object simply does not exist as far as a build is concerned.");
                    toFix.Add(issue);
                    issues.Add(issue);
                }
                // Visual Studio adds the model's label file to every project that edits labels.
                else if (by.Count > 1 && !string.Equals(parts[0], "AxLabelFile", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new Issue(parts[1], parts[0], "IN_SEVERAL_PROJECTS",
                        $"{file} is listed by {by.Count} projects. Each object belongs to one project. Removing it from one "
                        + "leaves it built by the others, and each project's owner believes it is theirs.",
                        by.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()));
                }
            }
        }

        // Explicitly expected objects, answered by name.
        var expectedReport = new List<object>();
        foreach (var name in expected ?? [])
        {
            var wanted = name.Replace('/', '\\');
            if (wanted.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) wanted = wanted[..^4];
            var match = wanted.Contains('\\')
                ? (onDisk.ContainsKey(wanted) ? wanted : null)
                : onDisk.Keys.FirstOrDefault(k => k.EndsWith("\\" + wanted, StringComparison.OrdinalIgnoreCase));

            List<string>? by = null;
            if (match is not null) listedBy.TryGetValue(match, out by);
            expectedReport.Add(new
            {
                name,
                onDisk = match is not null,
                registered = by is not null || (match is not null && referenced.Contains(match)),
                include = match is null ? null : onDisk[match],
                projects = several ? by : null,
            });
        }

        if (projectsPath is null)
        {
            if (singleProject is null)
                warnings.Add("No .rnrproj found beside this model, so only the on-disk side could be checked. "
                           + "An object outside the project is not compiled, and nothing here can tell you which ones. "
                           + "If the projects live elsewhere, pass --projects <dir|sln>.");
            else if (!hasItemList)
                warnings.Add($"{Path.GetFileName(singleProject)} declares no explicit item list; unregistered files are "
                           + "therefore not reported, because a globbing project legitimately lists nothing.");
        }
        else
        {
            if (!hasItemList)
                warnings.Add($"None of the {projectList.Count} project(s) that build '{model}' lists any object, so unregistered "
                           + "and doubly listed objects are not reported.");
            if (solution is null)
                warnings.Add("No .sln was given, so whether each project is in the solution was not checked.");
        }
        if (fixProject is not null && !hasItemList)
            warnings.Add("Nothing was added: with no item list there is no way to tell which objects are unregistered.");
        if (issues.Count > 0)
            warnings.Add($"{issues.Count} object(s) the model and the project disagree about.");

        issues = issues
            .OrderBy(i => i.Finding, StringComparer.Ordinal)
            .ThenBy(i => i.AxFolder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Object, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // The folder walk follows the file system's order (by name on NTFS, not on ext4), so --fix
        // adds the objects in this fixed order and every OS answers the same.
        toFix = toFix
            .OrderBy(i => i.AxFolder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Object, StringComparer.OrdinalIgnoreCase)
            .ToList();

        object data = projectsPath is null
            ? new
            {
                modelFolder,
                projectFile = singleProject,
                projectHasItemList = hasItemList,
                filesOnDisk = onDisk.Count,
                changedObjects = changed?.Count,
                registeredItems = listedBy.Count,
                issueCount = issues.Count,
                issues,
                expected = expectedReport.Count > 0 ? expectedReport : null,
                @fixed = Fixed(fixProject, added),
            }
            : new
            {
                modelFolder,
                model,
                projects = projectsPath,
                solution,
                projectFiles = projectList.Select(p => new
                {
                    path = p.Path,
                    items = p.Entries.Count,
                    inSolution = solution is null
                        ? (bool?)null
                        : !issues.Any(i => i.Finding == "NOT_IN_SOLUTION" && SamePath(i.Projects![0], p.Path)),
                }).ToList(),
                otherModelProjects,
                filesOnDisk = onDisk.Count,
                changedObjects = changed?.Count,
                registeredItems = listedBy.Count,
                counts = new
                {
                    unregistered = issues.Count(i => i.Finding == "UNREGISTERED"),
                    inSeveralProjects = issues.Count(i => i.Finding == "IN_SEVERAL_PROJECTS"),
                    incompleteEntry = issues.Count(i => i.Finding == "INCOMPLETE_ENTRY"),
                    missingFile = issues.Count(i => i.Finding == "MISSING_FILE"),
                    notInSolution = issues.Count(i => i.Finding == "NOT_IN_SOLUTION"),
                },
                issueCount = issues.Count,
                issues,
                expected = expectedReport.Count > 0 ? expectedReport : null,
                @fixed = Fixed(fixProject, added),
            };

        return new Outcome(true, ToolResult<object>.Success(data, warnings.Count > 0 ? warnings : null), toFix);
    }

    private static object? Fixed(string? fixProject, IReadOnlyList<string>? added)
        => fixProject is null ? null : new { project = fixProject, added = added ?? [] };

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private sealed record ReadResult(string? Model, List<Entry> Entries, List<string> References, string? Error);

    /// <summary>The model a project builds, and the objects it lists.</summary>
    private static ReadResult ReadProject(string path)
    {
        try
        {
            var root = XDocument.Load(path).Root;
            if (root is null) return new ReadResult(null, [], [], "no root element");
            var ns = root.Name.Namespace;
            var model = root.Elements(ns + "PropertyGroup").Elements(ns + "Model").FirstOrDefault()?.Value.Trim();
            var entries = new List<Entry>();
            var references = new List<string>();
            var itemGroups = root.Elements(ns + "ItemGroup").ToList();
            foreach (var item in itemGroups.Elements())
            {
                var include = item.Attribute("Include")?.Value.Trim();
                if (string.IsNullOrEmpty(include)) continue;
                if (item.Name.LocalName == "Reference")
                {
                    // "System.Security, Version=…" is the model's AxReference\System.Security.
                    references.Add("AxReference\\" + include.Split(',')[0].Trim());
                    continue;
                }
                if (item.Name.LocalName is "Folder" or "ProjectReference") continue;
                var m = ObjectInclude.Match(include);
                if (!m.Success) continue;
                var name = m.Groups[2].Value;
                if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                entries.Add(new Entry(include, m.Groups[1].Value + "\\" + name,
                    RnrProjRegistry.LacksContentEntry(item, itemGroups)));
            }
            return new ReadResult(string.IsNullOrEmpty(model) ? null : model, entries, references, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return new ReadResult(null, [], [], ex.Message);
        }
    }

    private sealed record Discovery(
        IReadOnlyList<string> Projects, string? Solution, HashSet<string> InSolution,
        IReadOnlyList<string> SolutionEntriesMissing, ToolResult<object>? Error);

    /// <summary>
    /// Every <c>.rnrproj</c> under a folder, or under the folder of a <c>.sln</c> plus whatever
    /// the solution lists elsewhere. Build output and source-control folders are skipped.
    /// </summary>
    private static Discovery Discover(string projectsPath)
    {
        var inSolution = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        string root;
        string? solution = null;

        if (File.Exists(projectsPath) && projectsPath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            solution = Path.GetFullPath(projectsPath);
            root = Path.GetDirectoryName(solution)!;
            foreach (Match m in SolutionProject.Matches(File.ReadAllText(solution)))
            {
                var rel = m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var full = Path.GetFullPath(Path.Combine(root, rel));
                inSolution.Add(full);
                if (!File.Exists(full)) missing.Add(m.Groups[1].Value);
            }
        }
        else if (Directory.Exists(projectsPath))
        {
            root = Path.GetFullPath(projectsPath);
        }
        else
        {
            return new Discovery([], null, inSolution, missing, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{projectsPath}' is neither a folder nor a .sln file.",
                "Pass the folder that holds the .rnrproj files, or the solution that lists them."));
        }

        string[] skip = [".git", ".vs", "bin", "obj", "node_modules"];
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(root, "*.rnrproj", options))
        {
            var rel = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (rel.Take(rel.Length - 1).Any(d => skip.Contains(d, StringComparer.OrdinalIgnoreCase))) continue;
            found.Add(Path.GetFullPath(file));
        }
        foreach (var listed in inSolution.Where(File.Exists)) found.Add(listed);

        return new Discovery(found.ToList(), solution, inSolution, missing, null);
    }
}
