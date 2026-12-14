using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Bridge;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="WorkspaceReview.Diff"/> against real git repositories. The review used to look
/// for a <c>.git</c> directory at the path it was given, so it refused a linked worktree (where
/// <c>.git</c> is a file) and any subfolder of a repository with NOT_A_GIT_REPO (issue #255).
/// In the environment collection because the no-bridge test sets D365FO_BRIDGE_ENABLED.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class WorkspaceReviewGitTests : IDisposable
{
    private const string TablePath = "Metadata/ContosoExt/ContosoExt/AxTable/ContosoRentEquipmentTable.xml";

    private const string TypedTable = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentEquipmentTable</Name>
          <Fields>
            <AxTableFieldString>
              <Name>EquipmentId</Name>
              <ExtendedDataType>Name</ExtendedDataType>
            </AxTableFieldString>
          </Fields>
        </AxTable>
        """;

    private const string UntypedTable = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentEquipmentTable</Name>
          <Fields>
            <AxTableFieldString>
              <Name>EquipmentId</Name>
              <ExtendedDataType>Name</ExtendedDataType>
            </AxTableFieldString>
            <AxTableFieldString>
              <Name>Note</Name>
            </AxTableFieldString>
          </Fields>
        </AxTable>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-review-git-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;

    public WorkspaceReviewGitTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
    }

    [GitFact]
    public void Review_in_a_linked_worktree_is_not_refused_as_not_a_git_repo()
    {
        CommitTable();
        var worktree = Path.Combine(_root, "wt");
        Git(_repo, "worktree", "add", "-q", "-b", "side", worktree);
        Assert.True(File.Exists(Path.Combine(worktree, ".git")), "a linked worktree has a .git file");
        File.WriteAllText(Path.Combine(worktree, TablePath), UntypedTable);

        var r = WorkspaceReview.Diff(worktree);

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        var data = Data(r);
        Assert.Equal(1, data.GetProperty("changedFiles").GetInt32());
        Assert.Contains(Rules(data), rule => rule == "FIELD_WITHOUT_EDT");
        // The reported root is what git resolved, symlinks included (/var is /private/var on
        // macOS), so identify the directory by a marker file rather than by its spelling.
        var marker = "worktree-marker-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(worktree, marker), "");
        Assert.True(File.Exists(Path.Combine(data.GetProperty("repo").GetString()!, marker)),
            "repo should name the linked worktree, not the main repository");
    }

    [GitFact]
    public void Review_from_a_subfolder_reads_changed_files_from_the_repository_root()
    {
        CommitTable();
        File.WriteAllText(Path.Combine(_repo, TablePath), UntypedTable);

        var r = WorkspaceReview.Diff(Path.Combine(_repo, "Metadata", "ContosoExt"));

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        var data = Data(r);
        Assert.Equal(1, data.GetProperty("changedFiles").GetInt32());
        // The rule pass only runs when the git-relative path resolves against the top level.
        Assert.Contains(Rules(data), rule => rule == "FIELD_WITHOUT_EDT");
    }

    [GitFact]
    public void Review_of_a_folder_outside_any_repository_is_still_refused()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        var r = WorkspaceReview.Diff(plain);

        Assert.False(r.Ok);
        Assert.Equal("NOT_A_GIT_REPO", r.Error!.Code);
        Assert.False(string.IsNullOrWhiteSpace(r.Error.Hint));
    }

    [Fact]
    public void Review_of_a_missing_folder_is_refused_as_not_a_git_repo()
    {
        var r = WorkspaceReview.Diff(Path.Combine(_root, "does-not-exist"));

        Assert.False(r.Ok);
        Assert.Equal("NOT_A_GIT_REPO", r.Error!.Code);
    }

    [GitFact]
    public void Review_includes_untracked_objects_and_names_what_it_did_not_inspect()
    {
        CommitTable();
        var newTable = TablePath.Replace("ContosoRentEquipmentTable", "ContosoNewTable");
        File.WriteAllText(Path.Combine(_repo, newTable), UntypedTable.Replace("ContosoRentEquipmentTable", "ContosoNewTable"));
        var newForm = "Metadata/ContosoExt/ContosoExt/AxForm/ContosoNewForm.xml";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, newForm))!);
        File.WriteAllText(Path.Combine(_repo, newForm), "<AxForm><Name>ContosoNewForm</Name></AxForm>");

        var data = Data(WorkspaceReview.Diff(_repo));

        Assert.Equal(2, data.GetProperty("untrackedFiles").GetInt32());
        Assert.Contains(Rules(data), rule => rule == "FIELD_WITHOUT_EDT");
        Assert.Contains(data.GetProperty("notInspected").EnumerateArray(), f => f.GetString() == newForm);
    }

    [GitFact]
    public void Verify_reads_a_visual_studio_shaped_project_kept_apart_from_the_model()
    {
        CommitTable();
        var model = Path.GetDirectoryName(Path.GetDirectoryName(Path.Combine(_repo, TablePath)))!;
        var classDir = Path.Combine(model, "AxClass");
        Directory.CreateDirectory(classDir);
        File.WriteAllText(Path.Combine(classDir, "ContosoNewClass.xml"), "<AxClass><Name>ContosoNewClass</Name></AxClass>");
        File.WriteAllText(Path.Combine(classDir, "ContosoListed.xml"), "<AxClass><Name>ContosoListed</Name></AxClass>");
        var project = Path.Combine(_root, "Projects", "Contoso.rnrproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project,
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><PropertyGroup><Model>ContosoExt</Model></PropertyGroup>" +
            "<ItemGroup><Folder Include=\"Classes\\\" /></ItemGroup>" +
            "<ItemGroup><Content Include=\"AxClass\\ContosoListed\"><Link>Classes\\ContosoListed</Link></Content>" +
            "<Content Include=\"AxClass\\ContosoGone\"><Link>Classes\\ContosoGone</Link></Content></ItemGroup></Project>");

        var r = D365FO.Core.Journal.ProjectVerifier.Verify(model, null, Path.GetDirectoryName(project));

        Assert.True(r.Ok, r.Error?.Message);
        var issues = Data(r).GetProperty("issues").EnumerateArray()
            .Select(i => (i.GetProperty("Object").GetString()!, i.GetProperty("Finding").GetString()!)).ToList();
        // `Content Include="AxClass\X"` (no .xml, with its Link) lists X; the folder entry is not an object.
        Assert.DoesNotContain(issues, i => i.Item1 == "ContosoListed");
        Assert.Contains(("ContosoGone", "MISSING_FILE"), issues);
        Assert.Contains(("ContosoNewClass", "UNREGISTERED"), issues);
    }

    /// <summary>
    /// One project per ticket: <c>--changed</c> asks whether the ticket's project lists what the
    /// ticket changed, so the committed table no project of this ticket lists is not reported.
    /// </summary>
    [GitFact]
    public void Verify_changed_judges_only_the_objects_changed_in_git()
    {
        CommitTable();
        var model = Path.GetDirectoryName(Path.GetDirectoryName(Path.Combine(_repo, TablePath)))!;
        var classDir = Path.Combine(model, "AxClass");
        Directory.CreateDirectory(classDir);
        File.WriteAllText(Path.Combine(classDir, "ContosoNewClass.xml"), "<AxClass><Name>ContosoNewClass</Name></AxClass>");
        File.WriteAllText(Path.Combine(classDir, "ContosoListed.xml"), "<AxClass><Name>ContosoListed</Name></AxClass>");
        var project = Path.Combine(_root, "Projects", "Ticket", "Ticket.rnrproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project,
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><PropertyGroup><Model>ContosoExt</Model></PropertyGroup>" +
            "<ItemGroup><Content Include=\"AxClass\\ContosoListed\"><Link>Classes\\ContosoListed</Link></Content></ItemGroup></Project>");

        var all = D365FO.Core.Journal.ProjectVerifier.Verify(model, null, Path.GetDirectoryName(project));
        var changedOnly = D365FO.Core.Journal.ProjectVerifier.Verify(model, null, Path.GetDirectoryName(project), changedOnly: true);

        Assert.True(changedOnly.Ok, changedOnly.Error?.Message);
        static string[] Unregistered(ToolResult<object> r) => Data(r).GetProperty("issues").EnumerateArray()
            .Where(i => i.GetProperty("Finding").GetString() == "UNREGISTERED")
            .Select(i => i.GetProperty("Object").GetString()!).OrderBy(n => n).ToArray();
        Assert.Contains("ContosoRentEquipmentTable", Unregistered(all));
        Assert.Equal(["ContosoNewClass"], Unregistered(changedOnly));
        Assert.Equal(2, Data(changedOnly).GetProperty("changedObjects").GetInt32());
    }

    /// <summary>
    /// The forward-only reader drops a table's Label written after the Fields it reads later.
    /// XML015 covers only OperationalDomain, so without the round-trip the review passes it.
    /// </summary>
    [GitFact]
    public void Review_with_metadata_reports_per_file_the_members_the_provider_dropped()
    {
        CommitTable();
        File.WriteAllText(Path.Combine(_repo, TablePath), TypedTable.Replace("</AxTable>", "  <Label>Late</Label>\n</AxTable>"));
        var seen = new List<string>();

        var r = WorkspaceReview.Diff(_repo, "HEAD", null, xml =>
        {
            seen.Add(xml);
            return new BridgeGate.MetadataVerdict(true, false, "AxTable", "AxTable", null, null, ["AxTable/Label = Late"]);
        }, WorkspaceReview.BridgeDidNotAnswer);

        Assert.True(r.Ok, r.Error?.Message);
        var data = Data(r);
        Assert.Single(seen);
        Assert.Contains("<Label>Late</Label>", seen[0]);
        var v = data.GetProperty("violations").EnumerateArray().Single(x => x.GetProperty("rule").GetString() == "METADATA_ROUNDTRIP");
        Assert.Equal(TablePath, v.GetProperty("file").GetString());
        Assert.Equal("AxTable/Label = Late", v.GetProperty("dropped")[0].GetString());
        var m = data.GetProperty("metadata");
        Assert.Equal(1, m.GetProperty("checked").GetInt32());
        Assert.Equal(1, m.GetProperty("invalid").GetInt32());
        Assert.False(m.GetProperty("skipped").GetBoolean());
    }

    [GitFact]
    public void Review_with_metadata_counts_a_form_it_round_tripped_as_inspected()
    {
        CommitTable();
        var form = "Metadata/ContosoExt/ContosoExt/AxForm/ContosoNewForm.xml";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, form))!);
        File.WriteAllText(Path.Combine(_repo, form), "<AxForm><Name>ContosoNewForm</Name></AxForm>");
        var readme = "README.md";
        File.WriteAllText(Path.Combine(_repo, readme), "notes");

        var data = Data(WorkspaceReview.Diff(_repo, "HEAD", null,
            _ => new BridgeGate.MetadataVerdict(true, true, "AxForm", "AxForm", null, null, []), null));

        Assert.Equal(1, data.GetProperty("metadata").GetProperty("checked").GetInt32());
        Assert.Equal(0, data.GetProperty("violationCount").GetInt32());
        var notInspected = data.GetProperty("notInspected").EnumerateArray().Select(f => f.GetString()).ToList();
        Assert.DoesNotContain(form, notInspected);
        Assert.Contains(readme, notInspected);
    }

    [GitFact]
    public void Review_with_metadata_and_no_bridge_says_it_skipped_rather_than_passing()
    {
        CommitTable();
        File.WriteAllText(Path.Combine(_repo, TablePath), TypedTable.Replace("</AxTable>", "  <Label>Late</Label>\n</AxTable>"));
        var old = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        try
        {
            var data = Data(WorkspaceReview.Diff(_repo, metadata: true));

            var m = data.GetProperty("metadata");
            Assert.True(m.GetProperty("skipped").GetBoolean());
            Assert.Equal(0, m.GetProperty("checked").GetInt32());
            Assert.Equal(WorkspaceReview.BridgeNotEnabled, m.GetProperty("reason").GetString());
            Assert.Contains("D365FO_BRIDGE_ENABLED=1", m.GetProperty("hint").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", old);
        }
    }

    [GitFact]
    public void Review_with_metadata_stops_and_says_so_when_the_bridge_stops_answering()
    {
        CommitTable();
        File.WriteAllText(Path.Combine(_repo, TablePath), UntypedTable);

        var data = Data(WorkspaceReview.Diff(_repo, "HEAD", null, _ => null, WorkspaceReview.BridgeDidNotAnswer));

        var m = data.GetProperty("metadata");
        Assert.True(m.GetProperty("skipped").GetBoolean());
        Assert.Equal(WorkspaceReview.BridgeDidNotAnswer, m.GetProperty("reason").GetString());
        // The offline rules still ran.
        Assert.Contains(Rules(data), rule => rule == "FIELD_WITHOUT_EDT");
    }

    [GitFact]
    public void Review_without_metadata_has_no_metadata_block()
    {
        CommitTable();
        File.WriteAllText(Path.Combine(_repo, TablePath), UntypedTable);

        var data = Data(WorkspaceReview.Diff(_repo));

        Assert.True(data.GetProperty("metadata").ValueKind == JsonValueKind.Null);
    }

    [Theory]
    [InlineData("Metadata/M/M/AxTable/T.xml", true)]
    [InlineData("Metadata/M/M/AxFormExtension/F.Ext.xml", true)]
    [InlineData("Metadata/M/Descriptor/M.xml", false)]
    [InlineData("Metadata/M/M/AxLabelFile/LabelResources/en-US/L.en-US.label.txt", false)]
    [InlineData("Projects/Axe/build.xml", false)]
    [InlineData("T.xml", false)]
    public void Only_files_in_an_Ax_folder_are_round_tripped(string rel, bool expected) =>
        Assert.Equal(expected, WorkspaceReview.IsAotXml(rel));

    private void CommitTable()
    {
        Git(_repo, "init", "-q");
        var file = Path.Combine(_repo, TablePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, TypedTable);
        Git(_repo, "add", "-A");
        Git(_repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "init");
    }

    private static JsonElement Data(ToolResult<object> r) =>
        JsonSerializer.SerializeToElement(r.Data);

    private static IEnumerable<string?> Rules(JsonElement data) =>
        data.GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("rule").GetString()).ToList();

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

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        try
        {
            // git writes its object files read-only, which Directory.Delete refuses on Windows.
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A fact that runs only when <c>git</c> can be started, and reports as skipped otherwise.
/// </summary>
internal sealed class GitFactAttribute : FactAttribute
{
    private static readonly bool Available = Probe();

    public GitFactAttribute()
    {
        if (!Available) Skip = "git is not on PATH.";
    }

    private static bool Probe()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
