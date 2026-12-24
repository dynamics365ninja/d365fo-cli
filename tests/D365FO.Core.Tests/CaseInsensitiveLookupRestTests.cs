using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The lookups that still matched names case-sensitively after the canonical-name pass: a
/// table's methods, indexes and delete actions, business events, security policies, and the
/// coverage side of the security lookup. X++ names are case-insensitive, so an agent that
/// types <c>contosofleettable</c> must get the same answer as <c>ContosoFleetTable</c>.
/// </summary>
public sealed class CaseInsensitiveLookupRestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-nocase-" + Guid.NewGuid().ToString("N"));
    private readonly MetadataRepository _repo;

    public CaseInsensitiveLookupRestTests()
    {
        Directory.CreateDirectory(_dir);
        _repo = new MetadataRepository(Path.Combine(_dir, "index.sqlite"));
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoFleet") with
        {
            Tables =
            [
                new ExtractedTable("ContosoFleetTable", null, null, [])
                {
                    Methods = [new ExtractedMethod("find", "public static ContosoFleetTable find(str _id)", "ContosoFleetTable", true)],
                    Indexes = [new ExtractedTableIndex("FleetIdx", false, true, ["FleetId"])],
                    DeleteActions = [new ExtractedTableDeleteAction("ContosoFleetLine", "ContosoFleetLine", "Cascade")],
                },
            ],
            MenuItems = [new ExtractedMenuItem("ContosoFleetTable", "Display", "ContosoFleetForm", "Form", null)],
            Roles = [new ExtractedSecurityRole("ContosoFleetClerk", null, [], ["ContosoFleetView"])],
            Privileges =
            [
                new ExtractedSecurityPrivilege("ContosoFleetView", null,
                    [new ExtractedSecurityEntryPoint("ContosoFleetTable", "MenuItemDisplay", null, "Read")]),
            ],
            CocExtensions = [new ExtractedCoc("ContosoFleetTable", "insert", "ContosoFleetTable_Extension")],
            Extensions = [new ExtractedObjectExtension("Table", "ContosoFleetTable", "ContosoFleetTable.Ext", null)],
            EventSubscribers = [new ExtractedEventSubscriber("ContosoFleetHandler", "onInserted", "Table", "ContosoFleetTable", null, "Inserted")],
            BusinessEvents = [new ExtractedBusinessEvent("ContosoFleetBusinessEvent", "Fleet", "ContosoFleetContract", null)],
            SecurityPolicies =
            [
                new ExtractedSecurityPolicy("ContosoFleetPolicy", "ContosoFleetTable", null, "ContosoFleetQuery",
                    null, "None", null, null, "Yes", null, null),
            ],
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Table_methods_ignore_case()
        => Assert.Equal("find", Assert.Single(_repo.GetTableMethods("contosofleettable")).Name);

    [Fact]
    public void Table_indexes_ignore_case()
        => Assert.Equal("FleetIdx", Assert.Single(_repo.GetTableIndexes("CONTOSOFLEETTABLE")).Name);

    [Fact]
    public void Table_delete_actions_ignore_case()
        => Assert.Equal("ContosoFleetLine", Assert.Single(_repo.GetTableDeleteActions("contosoFleetTable")).RelatedTable);

    [Fact]
    public void Business_event_ignores_case()
        => Assert.Equal("ContosoFleetBusinessEvent", _repo.GetBusinessEvent("contosofleetbusinessevent")?.Name);

    [Fact]
    public void Security_policy_ignores_case()
        => Assert.Equal("ContosoFleetPolicy", _repo.GetSecurityPolicy("contosofleetpolicy")?.Name);

    [Fact]
    public void Security_lookup_finds_coverage_in_any_case()
    {
        var found = _repo.ResolveSecurityName("contosofleettable");
        Assert.NotNull(found);
        Assert.Equal("coverage", found!.ResolvedAs);
        Assert.Contains(found.Coverage, c => c.ObjectType == "Table" && c.ObjectName == "ContosoFleetTable");
        Assert.Contains(found.Coverage, c => c.ObjectType == "MenuItemDisplay" && c.ObjectName == "ContosoFleetTable");
    }

    [Fact]
    public void Coc_extensions_and_handlers_ignore_case()
    {
        Assert.Equal("ContosoFleetTable_Extension", Assert.Single(_repo.FindCocExtensions("contosofleettable", "INSERT")).ExtensionClass);
        Assert.Equal("ContosoFleetTable.Ext", Assert.Single(_repo.FindExtensions("contosofleettable", "table")).ExtensionName);
        Assert.Equal("ContosoFleetHandler", Assert.Single(_repo.FindEventSubscribers("contosofleettable", "table")).SubscriberClass);
    }

    [Fact]
    public void Security_coverage_ignores_case()
    {
        // An empty route list reads as "nobody has access".
        static string?[] Privileges(SecurityCoverage c) => c.Routes.Select(r => r.Privilege).ToArray();
        var exact = Privileges(_repo.GetSecurityCoverage("ContosoFleetTable", "MenuItemDisplay"));

        Assert.NotEmpty(exact);
        Assert.Equal(exact, Privileges(_repo.GetSecurityCoverage("contosofleettable", "menuitemdisplay")));
    }

    [Fact]
    public void Exact_case_still_wins()
        => Assert.Equal("find", Assert.Single(_repo.GetTableMethods("ContosoFleetTable")).Name);
}
