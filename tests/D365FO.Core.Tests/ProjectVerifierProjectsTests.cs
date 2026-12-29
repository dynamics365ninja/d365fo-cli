using System.Text;
using System.Xml.Linq;
using D365FO.Core.Journal;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>verify --projects</c>: a repository that keeps its projects apart from the metadata
/// (<c>Projects\ConFleet\*\*.rnrproj</c> against <c>Metadata\ConFleet\ConFleet</c>), and
/// <c>--fix</c> writing only the lines it adds.
/// </summary>
public sealed class ProjectVerifierProjectsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-vp-{Guid.NewGuid():N}");
    private readonly string _model;
    private readonly string _projects;

    public ProjectVerifierProjectsTests()
    {
        _model = Path.Combine(_root, "Metadata", "ConFleet", "ConFleet");
        _projects = Path.Combine(_root, "Projects", "ConFleet");
        Directory.CreateDirectory(_model);
        Directory.CreateDirectory(_projects);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------- fixtures

    private void Objects(params string[] includes)
    {
        foreach (var include in includes)
        {
            var parts = include.Split('\\');
            var dir = Path.Combine(_model, parts[0]);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, parts[1] + ".xml"), $"<{parts[0]}><Name>{parts[1]}</Name></{parts[0]}>");
        }
    }

    /// <summary>A project in the shape Visual Studio writes: CRLF, BOM, sorted, no trailing folder slash.</summary>
    private static string VsProject(string model, string[] includes, string[]? references = null)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
        sb.Append("<Project ToolsVersion=\"14.0\" DefaultTargets=\"Build\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n");
        sb.Append("  <PropertyGroup>\r\n");
        sb.Append($"    <Model>{model}</Model>\r\n");
        sb.Append("    <TargetFrameworkProfile/>\r\n");
        sb.Append("  </PropertyGroup>\r\n");
        sb.Append("  <ItemGroup>\r\n    <Folder Include=\"Classes\"/>\r\n    <Folder Include=\"Tables\"/>\r\n  </ItemGroup>\r\n");
        sb.Append("  <ItemGroup>\r\n");
        foreach (var include in includes.OrderBy(i => i, StringComparer.OrdinalIgnoreCase))
        {
            var name = include.Split('\\')[1];
            var folder = include.StartsWith("AxClass", StringComparison.Ordinal) ? "Classes" : "Tables";
            sb.Append($"    <Content Include=\"{include}\">\r\n      <SubType>Content</SubType>\r\n");
            sb.Append($"      <Name>{name}</Name>\r\n      <Link>{folder}\\{name}</Link>\r\n    </Content>\r\n");
        }
        // A label file's text file has an entry of its own, sorted after the objects.
        foreach (var label in includes.Where(i => i.StartsWith("AxLabelFile\\", StringComparison.Ordinal)))
            sb.Append(TextItem(label.Split('\\')[1]));
        sb.Append("  </ItemGroup>\r\n");
        if (references is { Length: > 0 })
        {
            sb.Append("  <ItemGroup>\r\n");
            foreach (var r in references)
                sb.Append($"    <Reference Include=\"{r}, Version=4.0.0.0, Culture=neutral\">\r\n      <Name>{r}</Name>\r\n    </Reference>\r\n");
            sb.Append("  </ItemGroup>\r\n");
        }
        sb.Append("  <Import Project=\"$(BuildTasksDirectory)\\Microsoft.Dynamics.Framework.Tools.BuildTasks.targets\" />\r\n");
        sb.Append("</Project>\r\n");
        return sb.ToString();
    }

    private string Project(string name, string text)
    {
        var dir = Path.Combine(_projects, name);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".rnrproj");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]);
        return path;
    }

    private string Solution(params string[] projectNames)
    {
        var sb = new StringBuilder("\r\nMicrosoft Visual Studio Solution File, Format Version 12.00\r\n");
        foreach (var p in projectNames)
            sb.Append($"Project(\"{{FC65038C-1B2F-41E1-A629-BED71D161FFF}}\") = \"{p} (ISV) [ConFleet]\", \"{p}\\{p}.rnrproj\", \"{{{Guid.NewGuid()}}}\"\r\nEndProject\r\n");
        var path = Path.Combine(_projects, "ConFleet.sln");
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    private static T Prop<T>(object data, string name) => (T)data.GetType().GetProperty(name)!.GetValue(data)!;

    private static List<ProjectVerifier.Issue> Issues(ToolResult<object> result)
    {
        Assert.True(result.Ok, result.Error?.Message);
        return Prop<List<ProjectVerifier.Issue>>(result.Data!, "issues");
    }

    // ------------------------------------------------------------- findings

    [Fact]
    public void A_split_layout_reports_every_kind_of_disagreement()
    {
        Objects(@"AxClass\ConFleetPosting", @"AxTable\ConFleetVehicle", @"AxClass\ConFleetOrphan", @"AxTable\ConFleetShared");
        Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetPosting", @"AxTable\ConFleetShared", @"AxClass\ConFleetGone"]));
        Project("ConFleetUi", VsProject("ConFleet", [@"AxTable\ConFleetVehicle", @"AxTable\ConFleetShared"]));
        Project("Other", VsProject("ContosoExt", [@"AxClass\ConFleetOrphan"])); // another model does not count
        var sln = Solution("ConFleetCore", "Other");

        var result = ProjectVerifier.Verify(_model, projects: sln);
        var issues = Issues(result);

        Assert.Equal(
            ["IN_SEVERAL_PROJECTS:ConFleetShared", "MISSING_FILE:ConFleetGone", "NOT_IN_SOLUTION:ConFleetUi", "UNREGISTERED:ConFleetOrphan"],
            issues.Select(i => i.Finding + ":" + i.Object).ToArray());
        Assert.Equal(2, issues[0].Projects!.Count);
        Assert.Equal(1, Prop<int>(result.Data!, "otherModelProjects"));
        Assert.Equal("ConFleet", Prop<string>(result.Data!, "model"));
        Assert.DoesNotContain(result.Warnings ?? [], w => w.Contains("No .sln", StringComparison.Ordinal));
    }

    private static string TextItem(string label)
    {
        var file = label.Replace('_', '.') + ".label.txt";
        return $"    <Content Include=\"{file}\">\r\n      <SubType>Content</SubType>\r\n"
            + $"      <Name>{file}</Name>\r\n      <DependentUpon>AxLabelFile\\{label}</DependentUpon>\r\n    </Content>\r\n";
    }

    [Fact]
    public void A_label_file_without_its_text_file_is_judged_per_project_and_fixed_in_the_named_one()
    {
        Objects(@"AxLabelFile\ConFleet_nl");
        var complete = VsProject("ConFleet", [@"AxLabelFile\ConFleet_nl"]);
        var half = complete.Replace(TextItem("ConFleet_nl"), "");
        Project("Complete", complete); // says nothing about the other two
        var a = Project("HalfA", half);
        var b = Project("HalfB", half);
        var bBefore = File.ReadAllBytes(b);

        var issues = Issues(ProjectVerifier.Verify(_model, projects: _projects));
        Assert.Equal(["INCOMPLETE_ENTRY", "INCOMPLETE_ENTRY"], issues.Select(i => i.Finding));
        Assert.Equal([a, b], issues.Select(i => i.Projects!.Single()).Order(StringComparer.Ordinal));

        var left = Issues(ProjectVerifier.Verify(_model, projects: _projects, fixProject: a));
        Assert.Equal(b, Assert.Single(left).Projects!.Single());
        Assert.Contains(TextItem("ConFleet_nl"), File.ReadAllText(a));
        Assert.Equal(bBefore, File.ReadAllBytes(b));
    }

    [Fact]
    public void Fixing_an_unregistered_label_file_leaves_no_incomplete_entry()
    {
        Objects(@"AxLabelFile\ConFleet_nl", @"AxClass\ConFleetPosting");
        var project = Project("Core", VsProject("ConFleet", [@"AxClass\ConFleetPosting"]));

        Assert.Empty(Issues(ProjectVerifier.Verify(_model, projects: _projects, fixProject: project)));
    }

    private const string TemplateFileItem =
        "    <Content Include=\"Template_V1.xlsx\">\r\n      <SubType>Content</SubType>\r\n"
        + "      <Name>Template_V1.xlsx</Name>\r\n      <DependentUpon>AxResource\\ConFleetTemplate</DependentUpon>\r\n    </Content>\r\n";

    private void Template(string? fileName)
    {
        Objects(@"AxResource\ConFleetTemplate");
        File.WriteAllText(Path.Combine(_model, "AxResource", "ConFleetTemplate.xml"),
            $"<AxResource><Name>ConFleetTemplate</Name>{(fileName is null ? "" : $"<FileName>{fileName}</FileName>")}</AxResource>");
    }

    [Fact]
    public void A_resource_without_its_file_is_reported_by_the_name_its_xml_gives_and_fixed()
    {
        Template("Template_V1.xlsx");
        var project = Project("Core", VsProject("ConFleet", [@"AxResource\ConFleetTemplate"]));

        var issue = Assert.Single(Issues(ProjectVerifier.Verify(_model, projects: _projects)));
        Assert.Equal("INCOMPLETE_ENTRY", issue.Finding);
        Assert.Contains("Template_V1.xlsx", issue.Detail);
        Assert.Contains("resource ConFleetTemplate", issue.Detail);

        Assert.Empty(Issues(ProjectVerifier.Verify(_model, projects: _projects, fixProject: project)));
        Assert.Contains(TemplateFileItem, File.ReadAllText(project));
    }

    [Fact]
    public void Fixing_an_unregistered_resource_lists_both_entries()
    {
        Template("Template_V1.xlsx");
        Objects(@"AxClass\ConFleetPosting");
        var project = Project("Core", VsProject("ConFleet", [@"AxClass\ConFleetPosting"]));

        Assert.Empty(Issues(ProjectVerifier.Verify(_model, projects: _projects, fixProject: project)));
        Assert.Contains(TemplateFileItem, File.ReadAllText(project));
    }

    [Fact]
    public void A_fix_that_cannot_name_a_resources_file_says_so()
    {
        Template(null);
        Objects(@"AxClass\ConFleetPosting");
        var project = Project("Core", VsProject("ConFleet", [@"AxClass\ConFleetPosting"]));

        var result = ProjectVerifier.Verify(_model, projects: _projects, fixProject: project);

        Assert.Equal("INCOMPLETE_ENTRY", Assert.Single(Issues(result)).Finding);
        Assert.Contains(result.Warnings!, w => w.Contains("'ConFleetTemplate' ships is not known", StringComparison.Ordinal));
        Assert.DoesNotContain("DependentUpon", File.ReadAllText(project));
    }

    [Fact]
    public void A_folder_is_searched_recursively_and_says_the_solution_was_not_checked()
    {
        Objects(@"AxClass\ConFleetPosting");
        Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetPosting"]));
        Directory.CreateDirectory(Path.Combine(_projects, "ConFleetCore", "bin"));
        File.WriteAllText(Path.Combine(_projects, "ConFleetCore", "bin", "Stale.rnrproj"), VsProject("ConFleet", [@"AxClass\ConFleetGone"]));

        var result = ProjectVerifier.Verify(_model, projects: Path.Combine(_root, "Projects"));

        Assert.Empty(Issues(result));
        Assert.Contains(result.Warnings!, w => w.Contains("No .sln was given", StringComparison.Ordinal));
    }

    [Fact]
    public void Folders_references_and_label_resources_are_not_objects()
    {
        Objects(@"AxClass\ConFleetPosting", @"AxReference\System.Security", @"AxLabelFile\ConFleet_en-US");
        var text = VsProject("ConFleet", [@"AxClass\ConFleetPosting", @"AxLabelFile\ConFleet_en-US"], references: ["System.Security"])
            .Replace("  </ItemGroup>\r\n  <ItemGroup>\r\n    <Reference",
                "    <Content Include=\"AxLabelFile\\LabelResources\\en-US\\ConFleet.en-US.label.txt\" />\r\n  </ItemGroup>\r\n  <ItemGroup>\r\n    <Reference");
        Project("ConFleetCore", text);
        Project("ConFleetUi", VsProject("ConFleet", [], references: ["System.Security"]));

        var result = ProjectVerifier.Verify(_model, projects: _projects);

        Assert.Empty(Issues(result));
        Assert.Equal(2, Prop<int>(result.Data!, "registeredItems"));
    }

    /// <summary>
    /// Visual Studio adds the model's label file to every project that edits labels; a repository
    /// with one project per ticket listed FAB_en-US in ~250 projects (VM, after the merge of main).
    /// </summary>
    [Fact]
    public void A_label_file_in_several_projects_is_not_reported_but_a_shared_object_is()
    {
        Objects(@"AxLabelFile\ConFleet_en-US", @"AxTable\ConFleetShared");
        Project("Ticket1", VsProject("ConFleet", [@"AxLabelFile\ConFleet_en-US", @"AxTable\ConFleetShared"]));
        Project("Ticket2", VsProject("ConFleet", [@"AxLabelFile\ConFleet_en-US", @"AxTable\ConFleetShared"]));

        var issue = Assert.Single(Issues(ProjectVerifier.Verify(_model, projects: _projects)));

        Assert.Equal(("ConFleetShared", "IN_SEVERAL_PROJECTS"), (issue.Object, issue.Finding));
    }

    [Fact]
    public void No_project_of_the_model_is_refused_with_the_models_that_were_found()
    {
        Objects(@"AxClass\ConFleetPosting");
        Project("Other", VsProject("ContosoExt", [@"AxClass\ConFleetPosting"]));

        var result = ProjectVerifier.Verify(_model, projects: _projects);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ContosoExt", result.Error.Hint);
    }

    [Fact]
    public void A_projects_path_that_is_neither_a_folder_nor_a_solution_is_refused()
    {
        var result = ProjectVerifier.Verify(_model, projects: Path.Combine(_root, "nope.txt"));
        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    /// <summary>
    /// Visual Studio lists an object without <c>.xml</c>. Beside the model (the classic layout)
    /// that entry used to count as a missing file plus an unregistered one.
    /// </summary>
    [Fact]
    public void The_visual_studio_item_shape_beside_the_model_is_matched()
    {
        Objects(@"AxClass\ConFleetPosting");
        File.WriteAllText(Path.Combine(_model, "ConFleet.rnrproj"), VsProject("ConFleet", [@"AxClass\ConFleetPosting"]));

        var result = ProjectVerifier.Verify(_model);

        Assert.Empty(Issues(result));
        Assert.Equal(1, Prop<int>(result.Data!, "registeredItems"));
    }

    // ------------------------------------------------------------- --fix

    [Fact]
    public void Fix_adds_only_the_unregistered_objects_and_only_their_lines()
    {
        Objects(@"AxClass\ConFleetA", @"AxClass\ConFleetC", @"AxClass\ConFleetB", @"AxTable\ConFleetVehicle", @"AxTable\ConFleetGhost");
        var core = Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetA", @"AxClass\ConFleetC", @"AxTable\ConFleetVehicle"]));
        Project("ConFleetUi", VsProject("ConFleet", [@"AxTable\ConFleetVehicle"]));
        var before = File.ReadAllBytes(core);

        var result = ProjectVerifier.Verify(_model, projects: _projects, fixProject: core);

        Assert.True(result.Ok, result.Error?.Message);
        var issues = Issues(result);
        Assert.DoesNotContain(issues, i => i.Finding == "UNREGISTERED");
        Assert.Contains(issues, i => i.Finding == "IN_SEVERAL_PROJECTS" && i.Object == "ConFleetVehicle"); // left for a person

        var added = Prop<IReadOnlyList<string>>(Prop<object>(result.Data!, "fixed"), "added");
        Assert.Equal([@"AxClass\ConFleetB", @"AxTable\ConFleetGhost"], added.ToArray());

        var after = File.ReadAllBytes(core);
        Assert.Equal(before.Take(3), after.Take(3)); // BOM kept
        var beforeLines = Encoding.UTF8.GetString(before).Split("\r\n");
        var afterLines = Encoding.UTF8.GetString(after).Split("\r\n");
        Assert.DoesNotContain(afterLines, l => l.Contains('\n')); // no bare LF slipped in

        // The new lines, exactly as Visual Studio writes them, in sorted position.
        var b = Array.IndexOf(afterLines, "    <Content Include=\"AxClass\\ConFleetB\">");
        Assert.True(b > 0);
        Assert.Equal("    <Content Include=\"AxClass\\ConFleetA\">", afterLines[b - 5]);
        Assert.Equal(["      <SubType>Content</SubType>", "      <Name>ConFleetB</Name>", "      <Link>Classes\\ConFleetB</Link>", "    </Content>",
                      "    <Content Include=\"AxClass\\ConFleetC\">"], afterLines[(b + 1)..(b + 6)]);

        // Taking the added lines out gives the original file back, line for line.
        Assert.Equal(beforeLines.Length + 10, afterLines.Length);
        var g = Array.IndexOf(afterLines, "    <Content Include=\"AxTable\\ConFleetGhost\">");
        var remaining = afterLines.Where((_, i) => !(i >= b && i < b + 5) && !(i >= g && i < g + 5)).ToArray();
        Assert.Equal(beforeLines, remaining);
    }

    [Fact]
    public void Verify_and_a_fix_with_nothing_to_add_leave_the_project_byte_identical()
    {
        Objects(@"AxClass\ConFleetA");
        var core = Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetA"]));
        var before = File.ReadAllBytes(core);

        Assert.True(ProjectVerifier.Verify(_model, projects: _projects).Ok);
        var result = ProjectVerifier.Verify(_model, projects: _projects, fixProject: core);

        Assert.True(result.Ok);
        Assert.Equal(before, File.ReadAllBytes(core));
    }

    [Fact]
    public void Fix_copies_the_layout_of_a_tab_indented_lf_project()
    {
        Objects(@"AxClass\ConFleetA", @"AxClass\ConFleetB", @"AxClass\ConFleetC");
        var text = VsProject("ConFleet", [@"AxClass\ConFleetA", @"AxClass\ConFleetC"])
            .Replace("\r\n", "\n").Replace("      ", "\t\t").Replace("    ", "\t").Replace("  ", "\t");
        var core = Project("ConFleetCore", text);
        var before = File.ReadAllText(core);

        var result = ProjectVerifier.Verify(_model, projects: _projects, fixProject: core);

        Assert.True(result.Ok, result.Error?.Message);
        var after = File.ReadAllText(core);
        Assert.DoesNotContain("\r", after);
        const string added = "\t<Content Include=\"AxClass\\ConFleetB\">\n\t\t<SubType>Content</SubType>\n"
                           + "\t\t<Name>ConFleetB</Name>\n\t\t<Link>Classes\\ConFleetB</Link>\n\t</Content>\n";
        Assert.Contains(added, after);
        Assert.Equal(before, after.Replace(added, ""));
    }

    [Fact]
    public void Fix_adds_a_missing_folder_in_the_files_own_folder_style()
    {
        Objects(@"AxClass\ConFleetA", @"AxClass\ConFleetB", @"AxEnum\ConFleetStatus");
        var core = Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetA", @"AxClass\ConFleetB"]));

        Assert.True(ProjectVerifier.Verify(_model, projects: _projects, fixProject: core).Ok);

        var lines = File.ReadAllText(core).Split("\r\n");
        // Sorted between Classes and Tables, closed like its neighbours, no trailing backslash.
        var at = Array.IndexOf(lines, "    <Folder Include=\"Base Enums\"/>");
        Assert.True(at > 0);
        Assert.Equal("    <Folder Include=\"Classes\"/>", lines[at + 1]);
        Assert.Equal("    <Folder Include=\"Tables\"/>", lines[at + 2]);
        XDocument.Load(core); // still well-formed
    }

    [Fact]
    public void Fix_refuses_a_project_that_is_not_one_of_the_models_projects()
    {
        Objects(@"AxClass\ConFleetA", @"AxClass\ConFleetB");
        Project("ConFleetCore", VsProject("ConFleet", [@"AxClass\ConFleetA"]));
        var other = Project("Other", VsProject("ContosoExt", []));
        var before = File.ReadAllBytes(other);

        var result = ProjectVerifier.Verify(_model, projects: _projects, fixProject: other);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Equal(before, File.ReadAllBytes(other));
    }

    [Fact]
    public void Fix_without_projects_refuses_a_project_other_than_the_one_beside_the_model()
    {
        Objects("AxClass\\ConOrphan");
        var beside = Path.Combine(_root, "Metadata", "ConFleet", "ConFleet.rnrproj");
        File.WriteAllText(beside, VsProject("ConFleet", ["AxClass\\ConListed"]));
        var elsewhere = Path.Combine(_projects, "Core.rnrproj");
        File.WriteAllText(elsewhere, VsProject("ConFleet", ["AxClass\\ConListed"]));
        var before = File.ReadAllBytes(elsewhere);

        var result = ProjectVerifier.Verify(_model, fixProject: elsewhere);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Equal(before, File.ReadAllBytes(elsewhere));
    }

    [Fact]
    public void Fix_without_projects_and_without_a_project_beside_the_model_is_refused()
    {
        Objects(@"AxClass\ConFleetA");
        var core = Project("ConFleetCore", VsProject("ConFleet", []));

        var result = ProjectVerifier.Verify(_model, fixProject: core);

        Assert.False(result.Ok);
        Assert.Contains("--projects", result.Error!.Hint);
    }
}
