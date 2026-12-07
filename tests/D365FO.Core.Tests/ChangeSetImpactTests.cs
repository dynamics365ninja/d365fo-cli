using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="ChangeSetImpact"/> (<c>analyze impact --git</c>, MCP <c>analyze mode=impact gitBase</c>)
/// against a fixture repository with two commits and a seeded index.
/// </summary>
public sealed class ChangeSetImpactTests : IDisposable
{
    private const string Ext = "Metadata/ContosoExt/ContosoExt";
    private const string Tests = "Metadata/ContosoTests/ContosoTests";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-impact-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _db;

    public ChangeSetImpactTests()
    {
        _repo = Path.Combine(_root, "repo");
        _db = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(_repo);
    }

    // ---- fixture ----

    private static string Table(params string[] fields) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentTable</Name>
          <Fields>
        {string.Concat(fields.Select(f => $"    <AxTableFieldString><Name>{f}</Name><ExtendedDataType>Name</ExtendedDataType></AxTableFieldString>\n"))}  </Fields>
        </AxTable>
        """;

    private static string Class(string name, string extends, string body) => $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>{{name}}</Name>
          <SourceCode>
            <Declaration><![CDATA[
        public class {{name}}{{(extends.Length > 0 ? " extends " + extends : "")}}
        {
        }
        ]]></Declaration>
            <Methods>
              <Method>
                <Name>run</Name>
                <Source><![CDATA[
        {{body}}
        ]]></Source>
              </Method>
            </Methods>
          </SourceCode>
        </AxClass>
        """;

    private static string Suppressions(params string[] monikers) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <IgnoreDiagnostics xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoExt_BPSuppressions</Name>
          <Items>
        {string.Concat(monikers.Select(m => $"    <Diagnostic><DiagnosticType>BestPractices</DiagnosticType><Severity>Warning</Severity><Path>dynamics://Class/ContosoRentService</Path><Moniker>{m}</Moniker><Justification>Fixture.</Justification></Diagnostic>\n"))}  </Items>
        </IgnoreDiagnostics>
        """;

    private static string MenuItem(string name) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <AxMenuItemDisplay xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>{name}</Name>
          <Object>ContosoRentForm</Object>
        </AxMenuItemDisplay>
        """;

    private const string Privilege = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxSecurityPrivilege xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentEditMaintain</Name>
          <EntryPoints>
            <AxSecurityEntryPointReference>
              <Name>ContosoRentEdit</Name>
              <Grant><Delete>Allow</Delete><Read>Allow</Read><Update>Allow</Update><Create>Allow</Create></Grant>
              <ObjectName>ContosoRentEdit</ObjectName>
              <ObjectType>MenuItemDisplay</ObjectType>
            </AxSecurityEntryPointReference>
          </EntryPoints>
        </AxSecurityPrivilege>
        """;

    private const string Entity = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxDataEntityView xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentEntity</Name>
          <IsPublic>Yes</IsPublic>
          <PublicEntityName>RentEquipment</PublicEntityName>
        </AxDataEntityView>
        """;

    // A data entity is granted through DataEntityPermissions, which the index does not record.
    private const string EntityPrivilege = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxSecurityPrivilege xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>ContosoRentEntityView</Name>
          <DataEntityPermissions>
            <AxSecurityDataEntityPermission>
              <Grant><Read>Allow</Read></Grant>
              <Name>ContosoRentEntity</Name>
            </AxSecurityDataEntityPermission>
          </DataEntityPermissions>
          <EntryPoints />
        </AxSecurityPrivilege>
        """;

    private const string ServiceBody = """
            public void run()
            {
                ContosoRentTable t;
                select firstonly t;
            }
        """;

    private const string SuppressedServiceBody = """
            [SuppressBPWarning('BPParameterNotUsed', 'Fixture')]
            public void run()
            {
                ContosoRentTable t;
                select firstonly t;
            }
        """;

    private const string TestBody = """
            public void run()
            {
                ContosoRentService::construct().run();
            }
        """;

    /// <summary>
    /// Commit one: a table, a service class, a suppression list, a test class and a privilege that
    /// grants an entity not written yet. Commit two changes the table and the class, adds a
    /// suppression and an attribute suppression, adds two menu items (one granted by a privilege
    /// the commit also adds), the public entity, and a label file.
    /// </summary>
    private void BuildRepository()
    {
        Git(_repo, "init", "-q");
        Write($"{Ext}/AxTable/ContosoRentTable.xml", Table("EquipmentId"));
        Write($"{Ext}/AxClass/ContosoRentService.xml", Class("ContosoRentService", "", ServiceBody));
        Write($"{Ext}/AxIgnoreDiagnosticList/ContosoExt_BPSuppressions.xml", Suppressions("BPErrorOld"));
        Write($"{Tests}/AxClass/ContosoRentServiceTest.xml", Class("ContosoRentServiceTest", "SysTestCase", TestBody));
        Write($"{Ext}/AxSecurityPrivilege/ContosoRentEntityView.xml", EntityPrivilege);
        Commit("base");

        Write($"{Ext}/AxTable/ContosoRentTable.xml", Table("EquipmentId", "Note"));
        Write($"{Ext}/AxClass/ContosoRentService.xml", Class("ContosoRentService", "", SuppressedServiceBody));
        Write($"{Ext}/AxIgnoreDiagnosticList/ContosoExt_BPSuppressions.xml", Suppressions("BPErrorOld", "BPErrorNew"));
        Write($"{Ext}/AxMenuItemDisplay/ContosoRentOpen.xml", MenuItem("ContosoRentOpen"));
        Write($"{Ext}/AxMenuItemDisplay/ContosoRentEdit.xml", MenuItem("ContosoRentEdit"));
        Write($"{Ext}/AxSecurityPrivilege/ContosoRentEditMaintain.xml", Privilege);
        Write($"{Ext}/AxDataEntityView/ContosoRentEntity.xml", Entity);
        Write($"{Ext}/AxLabelFile/LabelResources/en-US/ContosoExt.en-US.label.txt", "Rent=Rent\n");
        Commit("change");
    }

    private MetadataRepository Seed()
    {
        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("ContosoExt") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("ContosoRentTable", null, null, Array.Empty<ExtractedTableField>()) },
            Classes = new[] { new ExtractedClass("ContosoRentService", null, false, false, null, Array.Empty<ExtractedMethod>()) },
            Forms = new[]
            {
                new ExtractedForm("ContosoRentForm", null, new[] { new ExtractedFormDataSource("ContosoRentTable", "ContosoRentTable") }),
            },
        });
        // The test model's method bodies are in the source index, as `index extract --index-source` leaves them.
        repo.ApplyExtract(ExtractBatch.Empty("ContosoTests") with
        {
            IsCustom = true,
            Classes = new[]
            {
                new ExtractedClass("ContosoRentServiceTest", "SysTestCase", false, false,
                    Path.Combine(_repo, Tests, "AxClass", "ContosoRentServiceTest.xml"),
                    new[] { new ExtractedMethod("run", "public void run()", "void", false) { Body = TestBody } }),
            },
        }, sourceFingerprint: null, indexMethodSource: true);
        return repo;
    }

    // ---- tests ----

    [GitFact]
    public void A_branch_is_classified_in_one_answer()
    {
        BuildRepository();

        var r = ChangeSetImpact.Run(Seed(), _repo, "HEAD~1", "HEAD");

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        var d = Data(r);
        Assert.Equal("HEAD", d.GetProperty("head").GetString());
        Assert.Equal(8, d.GetProperty("counts").GetProperty("changedFiles").GetInt32());
        Assert.Equal(7, d.GetProperty("counts").GetProperty("aotObjects").GetInt32());
        Assert.Equal(1, d.GetProperty("counts").GetProperty("otherFiles").GetInt32());
        Assert.Equal(2, d.GetProperty("byKind").GetProperty("AxMenuItemDisplay").GetInt32());
        Assert.Equal(7, d.GetProperty("byModel").GetProperty("ContosoExt").GetInt32());

        // Table, entity and privilege need a module sync. The class, menu items and suppression list do not.
        var sync = d.GetProperty("dbSync");
        Assert.Equal("Module", sync.GetProperty("level").GetString());
        var why = sync.GetProperty("why").EnumerateArray().Select(w => w.GetProperty("name").GetString()).ToList();
        Assert.Equal(new[] { "ContosoRentEditMaintain", "ContosoRentEntity", "ContosoRentTable" }, why.Order());

        // The form on the changed table, from the index.
        var deps = d.GetProperty("dependents");
        Assert.Equal(1, deps.GetProperty("count").GetInt32());
        var dep = deps.GetProperty("items")[0];
        Assert.Equal("ContosoRentTable", dep.GetProperty("of").GetString());
        Assert.Equal("ContosoRentForm", dep.GetProperty("name").GetString());

        // ContosoRentEdit is granted by the privilege the change adds, the entity by one already in the
        // repository and not in the index. ContosoRentOpen is granted by nothing.
        var ep = d.GetProperty("newEntryPoints");
        Assert.Equal(3, ep.GetProperty("checked").GetInt32());
        Assert.Equal("ContosoRentOpen", Assert.Single(ep.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());

        // One list entry and one attribute. The entry already in the base is not new.
        var supp = d.GetProperty("newSuppressions").GetProperty("items").EnumerateArray()
            .Select(s => (s.GetProperty("source").GetString(), s.GetProperty("moniker").GetString())).ToList();
        Assert.Equal(2, supp.Count);
        Assert.Contains(("suppression list", "BPErrorNew"), supp);
        Assert.Contains(("attribute", "BPParameterNotUsed"), supp);

        var test = Assert.Single(d.GetProperty("tests").GetProperty("items").EnumerateArray());
        Assert.Equal("ContosoRentServiceTest", test.GetProperty("class").GetString());
        Assert.Equal("ContosoRentService", Assert.Single(test.GetProperty("references").EnumerateArray()).GetString());
        Assert.Null(r.Warnings);
    }

    [GitFact]
    public void The_working_tree_counts_uncommitted_and_untracked_files()
    {
        BuildRepository();
        Write($"{Ext}/AxEnum/ContosoRentStatus.xml", "<AxEnum><Name>ContosoRentStatus</Name></AxEnum>");

        var r = ChangeSetImpact.Run(Seed(), _repo, "HEAD", null);

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        var d = Data(r);
        Assert.Equal("working tree", d.GetProperty("head").GetString());
        Assert.Equal(1, d.GetProperty("counts").GetProperty("untrackedFiles").GetInt32());
        var o = Assert.Single(d.GetProperty("objects").EnumerateArray());
        Assert.Equal("added", o.GetProperty("change").GetString());
        Assert.Equal("Module", d.GetProperty("dbSync").GetProperty("level").GetString());
    }

    [GitFact]
    public void A_new_model_descriptor_needs_a_full_sync()
    {
        BuildRepository();
        Write("Metadata/ContosoNew/Descriptor/ContosoNew.xml", "<AxModelInfo><Name>ContosoNew</Name></AxModelInfo>");
        Commit("model");

        var r = ChangeSetImpact.Run(null, _repo, "HEAD~1", "HEAD");

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        Assert.Equal("Full", Data(r).GetProperty("dbSync").GetProperty("level").GetString());
    }

    [GitFact]
    public void Without_an_index_the_answer_says_what_was_not_checked()
    {
        BuildRepository();

        var r = ChangeSetImpact.Run(null, _repo, "HEAD~1", "HEAD");

        Assert.True(r.Ok);
        var d = Data(r);
        Assert.Equal("Module", d.GetProperty("dbSync").GetProperty("level").GetString());
        Assert.True(Absent(d, "dependents"), "no dependents section without an index");
        Assert.True(Absent(d, "tests"), "no tests section without an index");
        Assert.Contains(r.Warnings!, w => w.StartsWith("No index", StringComparison.Ordinal));
    }

    [GitFact]
    public void An_unknown_revision_is_refused_rather_than_answered_empty()
    {
        BuildRepository();

        var r = ChangeSetImpact.Run(null, _repo, "no-such-branch", null);

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
    }

    [GitFact]
    public void A_revision_git_would_read_as_an_option_is_refused_and_writes_nothing()
    {
        BuildRepository();
        var target = Path.Combine(_repo, "written-by-git.txt");

        foreach (var r in new[]
                 {
                     ChangeSetImpact.Run(null, _repo, "--output=" + target, null),
                     ChangeSetImpact.Run(null, _repo, "HEAD", "--output=" + target),
                     D365FO.Core.Analysis.WorkspaceReview.Diff(_repo, "--output=" + target),
                     D365FO.Core.Analysis.WorkspaceReview.Diff(_repo, "HEAD", "--output=" + target),
                 })
        {
            Assert.False(r.Ok);
            Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
        }
        Assert.False(File.Exists(target));
    }

    [GitFact]
    public void An_added_attribute_suppression_is_found_with_diff_noprefix_set()
    {
        BuildRepository();
        Git(_repo, "config", "diff.noprefix", "true");

        var r = ChangeSetImpact.Run(null, _repo, "HEAD~1", "HEAD");

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        Assert.Contains(Data(r).GetProperty("newSuppressions").GetProperty("items").EnumerateArray(),
            s => s.GetProperty("moniker").GetString() == "BPParameterNotUsed");
    }

    [GitFact]
    public void Mcp_analyze_impact_with_gitBase_gives_the_same_answer()
    {
        BuildRepository();
        var handlers = new ToolHandlers(Seed());
        var analyze = ToolCatalog.All.Single(t => t.Name == "analyze");
        var args = JsonSerializer.Serialize(new { mode = "impact", gitBase = "HEAD~1..HEAD", repo = _repo });

        var r = Assert.IsType<ToolResult<object>>(analyze.Invoke(handlers, JsonDocument.Parse(args).RootElement));

        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        var d = Data(r);
        Assert.Equal("Module", d.GetProperty("dbSync").GetProperty("level").GetString());
        Assert.Equal(1, d.GetProperty("newEntryPoints").GetProperty("withoutPrivilege").GetInt32());

        var both = JsonSerializer.Serialize(new { mode = "impact", gitBase = "HEAD~1", @object = "CustTable", repo = _repo });
        var refused = Assert.IsType<ToolResult<object>>(analyze.Invoke(handlers, JsonDocument.Parse(both).RootElement));
        Assert.False(refused.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, refused.Error!.Code);
    }

    [Theory]
    [InlineData("origin/main", "origin/main", null)]
    [InlineData("HEAD~5..HEAD", "HEAD~5", "HEAD")]
    [InlineData("main...feature", "main", "feature")]
    [InlineData("main..", "main", null)]
    public void Ranges_parse(string spec, string expectedBase, string? expectedHead)
    {
        Assert.True(ChangeSetImpact.TryParseRange(spec, out var b, out var h));
        Assert.Equal(expectedBase, b);
        Assert.Equal(expectedHead, h);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..HEAD")]
    [InlineData("a..b..c")]
    public void Bad_ranges_are_refused(string spec) =>
        Assert.False(ChangeSetImpact.TryParseRange(spec, out _, out _));

    [Theory]
    [InlineData("Metadata/Pkg/Fleet/AxTable/FmVehicle.xml", "AxTable", "FmVehicle", "Fleet")]
    [InlineData("Pkg/Fleet/AxTableExtension/CustTable.Fleet.xml", "AxTableExtension", "CustTable.Fleet", "Fleet")]
    [InlineData("Metadata/Pkg/Descriptor/Fleet.xml", "Descriptor", "Fleet", "Fleet")]
    public void Aot_paths_parse(string path, string kind, string name, string model) =>
        Assert.Equal((kind, name, model), ChangeSetImpact.ParseAotPath(path));

    [Theory]
    [InlineData("Metadata/Pkg/Fleet/AxLabelFile/LabelResources/en-US/Fleet.en-US.label.txt")]
    [InlineData("Projects/Fleet/Fleet.rnrproj")]
    [InlineData("Scripts/Deploy.xml")]
    public void Other_paths_are_not_aot_objects(string path) =>
        Assert.Null(ChangeSetImpact.ParseAotPath(path));

    [Theory]
    [InlineData("AxTable", "modified", false, "Module")]
    [InlineData("AxEnumExtension", "added", false, "Module")]
    [InlineData("AxSecurityPrivilege", "modified", false, "Module")]
    [InlineData("AxClass", "modified", false, "None")]
    [InlineData("AxForm", "added", false, "None")]
    [InlineData("AxQuery", "modified", false, "None")]
    [InlineData("AxQuery", "modified", true, "Module")]
    [InlineData("Descriptor", "added", false, "Full")]
    [InlineData("Descriptor", "modified", false, "None")]
    public void Sync_level_by_kind(string kind, string change, bool queryFeedsAView, string level)
    {
        var o = new ChangeSetImpact.ChangedObject(kind, "X", "Fleet", change, null, "p");
        var (actual, why) = ChangeSetImpact.SyncFor(o, queryFeedsAView);
        Assert.Equal(level, actual);
        Assert.Equal(level == "None", why is null);
    }

    // ---- helpers ----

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

    private static bool Absent(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    private static JsonElement Data(ToolResult<object> r) =>
        JsonSerializer.SerializeToElement(r.Data);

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
}
