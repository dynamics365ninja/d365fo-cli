using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>search any</c> covers security roles, duties and privileges and object extensions, and an
/// empty answer names the commands that look elsewhere.
/// </summary>
/// <remarks>
/// The exact name of a security duty, a table extension or a form extension answered 0 with no
/// hint, although <c>security</c> and <c>find extensions</c> knew them.
/// </remarks>
public sealed class SearchAnySecurityExtensionTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"d365fo-searchany-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public SearchAnySecurityExtensionTests()
    {
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoExt") with
        {
            Roles = [new ExtractedSecurityRole("ContosoFleetManager", null, [], [])],
            Duties = [new ExtractedSecurityDuty("ContosoFleetMaintain", null, [])],
            Privileges = [new ExtractedSecurityPrivilege("ContosoFleetVehicleView", null, [])],
            Extensions =
            [
                new ExtractedObjectExtension("Table", "SalesTable", "SalesTable.ContosoFleet", null),
                new ExtractedObjectExtension("Form", "SalesTable", "SalesTable.ContosoFleetForm", null),
            ],
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_db);
        foreach (var ext in new[] { "", "-wal", "-shm" })
            try { File.Delete(_db + ext); } catch { }
    }

    [Theory]
    [InlineData("ContosoFleetManager", "SecurityRole")]
    [InlineData("ContosoFleetMaintain", "SecurityDuty")]
    [InlineData("ContosoFleetVehicleView", "SecurityPrivilege")]
    [InlineData("SalesTable.ContosoFleet", "TableExtension")]
    [InlineData("SalesTable.ContosoFleetForm", "FormExtension")]
    public void An_exact_name_of_a_security_object_or_extension_is_found(string name, string kind)
    {
        var hits = _repo.FindUsages(name);

        Assert.Contains(hits, h => h.Kind == kind && h.Name == name && h.Model == "ContosoExt");
    }

    [Theory]
    [InlineData("duty", "ContosoFleetMaintain", "SecurityDuty")]
    [InlineData("privilege", "ContosoFleetVehicleView", "SecurityPrivilege")]
    [InlineData("role", "ContosoFleetManager", "SecurityRole")]
    [InlineData("extension", "SalesTable.ContosoFleet", "TableExtension")]
    public void The_kind_filter_knows_the_new_kinds(string kindFilter, string name, string kind)
    {
        // The exact name ranks first (SalesTable.ContosoFleetForm also contains the query).
        var hit = _repo.FindUsagesFiltered(name, [kindFilter])[0];

        Assert.Equal((kind, name), (hit.Kind, hit.Name));
    }

    [Fact]
    public void An_empty_answer_names_the_commands_that_look_elsewhere()
    {
        var result = new ToolHandlers(_repo).SearchAny("ContosoNoSuchThing");

        Assert.True(result.Ok);
        var hint = Assert.Single(result.Warnings!);
        Assert.Contains("security", hint, StringComparison.Ordinal);
        Assert.Contains("find extensions", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_answer_of_a_filtered_search_does_not_deny_the_other_kinds()
    {
        Assert.Contains("No indexed object name contains 'X'", ToolHandlers.SearchAnyEmptyHint("X"), StringComparison.Ordinal);

        var filtered = ToolHandlers.SearchAnyEmptyHint("X", "role,duty");
        Assert.DoesNotContain("No indexed object name contains", filtered, StringComparison.Ordinal);
        Assert.Contains("role,duty", filtered, StringComparison.Ordinal);
        Assert.Contains("--kind", filtered, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_names_of_one_kind_do_not_list_an_object_twice()
        => Assert.Single(_repo.FindUsagesFiltered("ContosoFleetMaintain", ["duty", "securityduty"]));

    [Fact]
    public void An_answer_with_hits_carries_no_hint()
    {
        Assert.Null(new ToolHandlers(_repo).SearchAny("ContosoFleetMaintain").Warnings);
    }
}
