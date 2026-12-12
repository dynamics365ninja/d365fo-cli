using System.Diagnostics;
using System.Text;
using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="BranchReview"/> (<c>review branch --base</c>, MCP <c>get_workspace_info review=branch</c>)
/// against a fixture repository with two commits, a seeded index and a project kept apart from
/// the metadata.
/// </summary>
public sealed class BranchReviewTests : IDisposable
{
    private const string Model = "Metadata/Fleet/Fleet";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-review-branch-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _projects;
    private readonly string _db;

    public BranchReviewTests()
    {
        _repo = Path.Combine(_root, "repo");
        _projects = Path.Combine(_repo, "Projects");
        _db = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(_repo);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_db);
        if (!Directory.Exists(_root)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---- fixture ----

    private static string MenuItem(string name, string label) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <AxMenuItemDisplay xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>{name}</Name>
          <Label>{label}</Label>
          <Object>FleetVehicleForm</Object>
        </AxMenuItemDisplay>
        """;

    private const string Table = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>FleetVehicle</Name>
          <Label>@Fleet:Vehicle</Label>
        </AxTable>
        """;

    private const string RetiredClass = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>FleetRetired</Name>
          <SourceCode><Declaration><![CDATA[
        public class FleetRetired
        {
        }
        ]]></Declaration><Methods /></SourceCode>
        </AxClass>
        """;

    private static string Project(params string[] includes)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
        sb.Append("<Project ToolsVersion=\"14.0\" DefaultTargets=\"Build\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n");
        sb.Append("  <PropertyGroup>\r\n    <Model>Fleet</Model>\r\n  </PropertyGroup>\r\n  <ItemGroup>\r\n");
        foreach (var include in includes)
            sb.Append($"    <Content Include=\"{include}\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n");
        sb.Append("  </ItemGroup>\r\n</Project>\r\n");
        return sb.ToString();
    }

    private void Labels(string language, params string[] lines) =>
        Write($"{Model}/AxLabelFile/LabelResources/{language}/Fleet.{language}.label.txt", string.Join("\r\n", lines) + "\r\n");

    /// <summary>
    /// The base: a table, a granted menu item and a class, all in the project, and a label file in
    /// two languages with one old key missing in da (debt the branch did not cause).
    /// </summary>
    private void BuildBase()
    {
        Git(_repo, "init", "-q");
        Git(_repo, "config", "core.autocrlf", "false");
        Write($"{Model}/AxTable/FleetVehicle.xml", Table);
        Write($"{Model}/AxMenuItemDisplay/FleetVehicle.xml", MenuItem("FleetVehicle", "@Fleet:Vehicle"));
        Write($"{Model}/AxClass/FleetRetired.xml", RetiredClass);
        Labels("en-US", "Vehicle=Vehicle", "Debt=Old debt");
        Labels("da", "Vehicle=Køretøj");
        Write("Projects/Fleet/Fleet.rnrproj", Project(
            @"AxTable\FleetVehicle.xml", @"AxMenuItemDisplay\FleetVehicle.xml", @"AxClass\FleetRetired.xml"));
        Commit("base");
        Git(_repo, "branch", "base");
    }

    /// <summary>A complete branch: a menu item a role reaches, its label in both languages, and the project lists it.</summary>
    private void CleanBranch()
    {
        Write($"{Model}/AxMenuItemDisplay/FleetVehicleOpen.xml", MenuItem("FleetVehicleOpen", "@Fleet:VehicleOpen"));
        Labels("en-US", "Vehicle=Vehicle", "Debt=Old debt", "VehicleOpen=Open vehicle");
        Labels("da", "Vehicle=Køretøj", "VehicleOpen=Åbn køretøj");
        Write("Projects/Fleet/Fleet.rnrproj", Project(
            @"AxTable\FleetVehicle.xml", @"AxMenuItemDisplay\FleetVehicle.xml", @"AxClass\FleetRetired.xml",
            @"AxMenuItemDisplay\FleetVehicleOpen.xml"));
        Commit("clean");
    }

    /// <summary>
    /// An incomplete branch: a menu item nothing grants and no project lists, its label in en-US
    /// only, and a deleted class the project still lists.
    /// </summary>
    private void IncompleteBranch()
    {
        Write($"{Model}/AxMenuItemDisplay/FleetVehicleAudit.xml", MenuItem("FleetVehicleAudit", "@Fleet:VehicleAudit"));
        Labels("en-US", "Vehicle=Vehicle", "Debt=Old debt", "VehicleAudit=Audit vehicle");
        File.Delete(Path.Combine(_repo, Model, "AxClass", "FleetRetired.xml"));
        Commit("incomplete");
    }

    /// <summary>The index after a refresh: FleetVehicle and FleetVehicleOpen reach a role through a duty.</summary>
    private MetadataRepository Seed()
    {
        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FleetVehicle", "@Fleet:Vehicle", null, Array.Empty<ExtractedTableField>()) },
            MenuItems = new[]
            {
                new ExtractedMenuItem("FleetVehicle", "Display", "FleetVehicleForm", "Form", null),
                new ExtractedMenuItem("FleetVehicleOpen", "Display", "FleetVehicleForm", "Form", null),
            },
            Roles = new[] { new ExtractedSecurityRole("FleetManager", null, new[] { "FleetVehicleMaintain" }, Array.Empty<string>()) },
            Duties = new[] { new ExtractedSecurityDuty("FleetVehicleMaintain", null, new[] { "FleetVehicleView", "FleetVehicleOpenView" }) },
            Privileges = new[]
            {
                new ExtractedSecurityPrivilege("FleetVehicleView", null, new[] { new ExtractedSecurityEntryPoint("FleetVehicle", "MenuItemDisplay", null, "Read") }),
                new ExtractedSecurityPrivilege("FleetVehicleOpenView", null, new[] { new ExtractedSecurityEntryPoint("FleetVehicleOpen", "MenuItemDisplay", null, "Read") }),
            },
        });
        return repo;
    }

    // ---- tests ----

    [GitFact]
    public void A_complete_branch_is_ready()
    {
        BuildBase();
        CleanBranch();

        var r = BranchReview.Run(Seed(), _repo, "base", projects: _projects);

        var d = Data(r);
        Assert.True(d.GetProperty("ready").GetBoolean(), d.GetProperty("blocking").ToString());
        Assert.Equal(0, d.GetProperty("blockingCount").GetInt32());
        Assert.Equal(["Fleet"], d.GetProperty("models").EnumerateArray().Select(m => m.GetString()));
        Assert.False(d.TryGetProperty("skipped", out _));

        var s = d.GetProperty("sections");
        foreach (var check in new[] { "impact", "security", "labels", "projects" })
            Assert.True(s.GetProperty(check).GetProperty("ok").GetBoolean(), check);
        Assert.Equal(1, s.GetProperty("security").GetProperty("counts").GetProperty("checked").GetInt32());

        // The key missing in da since the base is old debt: counted, not blocking.
        Assert.Equal(1, s.GetProperty("labels").GetProperty("counts").GetProperty("untranslatedInModel").GetInt32());
    }

    [GitFact]
    public void An_incomplete_branch_is_not_ready_and_names_each_blocking_item()
    {
        BuildBase();
        IncompleteBranch();

        var r = BranchReview.Run(Seed(), _repo, "base", projects: _projects);

        var d = Data(r);
        Assert.False(d.GetProperty("ready").GetBoolean());
        var blocking = d.GetProperty("blocking").EnumerateArray()
            .Select(b => (b.GetProperty("check").GetString(), b.GetProperty("name").GetString()))
            .ToList();

        // The unsecured menu item: no privilege in the repository (impact), no role (security).
        Assert.Contains(("impact", "FleetVehicleAudit"), blocking);
        Assert.Contains(("security", "FleetVehicleAudit"), blocking);
        // The label added in en-US and missing in da.
        Assert.Contains(("labels", "@Fleet:VehicleAudit"), blocking);
        // The project entry whose file the branch deleted, and the new object no project lists.
        Assert.Contains(("projects", "FleetRetired"), blocking);
        Assert.Contains(("projects", "FleetVehicleAudit"), blocking);
        Assert.Equal(5, d.GetProperty("blockingCount").GetInt32());

        var s = d.GetProperty("sections");
        Assert.False(s.GetProperty("security").GetProperty("ok").GetBoolean());
        Assert.Equal("privilege", s.GetProperty("security").GetProperty("gaps")[0].GetProperty("missingLink").GetString());
        var projects = s.GetProperty("projects").GetProperty("counts");
        Assert.Equal(1, projects.GetProperty("missingFile").GetInt32());
        Assert.Equal(1, projects.GetProperty("unregisteredChanged").GetInt32());
        // Lint ran and never blocks.
        Assert.True(s.TryGetProperty("lint", out var lint) && lint.ValueKind == JsonValueKind.Object);
    }

    [GitFact]
    public void Without_an_index_the_checks_that_need_one_are_skipped_and_said_to_be()
    {
        BuildBase();
        CleanBranch();

        var r = BranchReview.Run(null, _repo, "base", projects: _projects);

        var d = Data(r);
        var skipped = d.GetProperty("skipped").EnumerateArray().Select(x => x.GetProperty("check").GetString()).ToList();
        Assert.Equal(["security", "lint"], skipped);
        Assert.Contains(r.Warnings!, w => w.Contains("does not cover them", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, d.GetProperty("sections").TryGetProperty("security", out var sec) ? sec.ValueKind : JsonValueKind.Null);
    }

    [GitFact]
    public void Without_a_project_the_projects_check_is_skipped_rather_than_passed()
    {
        BuildBase();
        CleanBranch();

        var d = Data(BranchReview.Run(Seed(), _repo, "base"));

        var skipped = Assert.Single(d.GetProperty("skipped").EnumerateArray());
        Assert.Equal("projects", skipped.GetProperty("check").GetString());
        Assert.Contains("--projects", skipped.GetProperty("reason").GetString());
    }

    [GitFact]
    public void A_range_is_refused_because_the_head_is_the_working_tree()
    {
        BuildBase();

        var r = BranchReview.Run(Seed(), _repo, "base..HEAD");

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
    }

    [GitFact]
    public void An_unknown_base_is_refused_rather_than_reviewed_as_empty()
    {
        BuildBase();

        var r = BranchReview.Run(Seed(), _repo, "no-such-branch");

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
    }

    [GitFact]
    public void The_mcp_route_answers_the_same_and_refuses_a_head_it_would_ignore()
    {
        BuildBase();
        IncompleteBranch();
        var handlers = new ToolHandlers(Seed());
        var tool = ToolCatalog.All.Single(t => t.Name == "get_workspace_info");

        ToolResult<object> Call(object args) =>
            Assert.IsType<ToolResult<object>>(tool.Invoke(handlers, JsonDocument.Parse(JsonSerializer.Serialize(args)).RootElement));

        var r = Call(new { review = "branch", baseRev = "base", repo = _repo, projects = _projects });
        Assert.False(Data(r).GetProperty("ready").GetBoolean());
        Assert.Equal(5, Data(r).GetProperty("blockingCount").GetInt32());

        var head = Call(new { review = "branch", baseRev = "base", headRev = "HEAD", repo = _repo });
        Assert.False(head.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, head.Error!.Code);

        var unknown = Call(new { review = "tree", baseRev = "base", repo = _repo });
        Assert.False(unknown.Ok);
    }

    // ---- helpers ----

    private static JsonElement Data(ToolResult<object> r)
    {
        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        return JsonDocument.Parse(D365Json.Serialize(r)).RootElement.GetProperty("data").Clone();
    }

    private void Write(string rel, string text)
    {
        var full = Path.Combine(_repo, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void Commit(string message)
    {
        Git(_repo, "add", "-A");
        Git(_repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", message);
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {se}{so.Result}");
    }
}
