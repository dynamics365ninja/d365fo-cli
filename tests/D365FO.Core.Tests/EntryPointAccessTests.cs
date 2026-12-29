using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The access level of an entry point grant. Every level the scaffolder did not know was written
/// as Read, so <c>NoAccess</c> and any typo granted access nobody asked for.
/// </summary>
public sealed class EntryPointAccessTests : IDisposable
{
    private static readonly string[] AllPermissions = ["Correct", "Create", "Delete", "Invoke", "Read", "Update"];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-epaccess-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public EntryPointAccessTests()
    {
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_db);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void AssertDeniesEverything(XElement grant)
    {
        Assert.Equal(AllPermissions, grant.Elements().Select(e => e.Name.LocalName));
        Assert.All(grant.Elements(), e => Assert.Equal("Deny", e.Value));
    }

    private static void AssertNamesTheLevels(string code, string? hint)
    {
        Assert.Equal(D365FoErrorCodes.BadInput, code);
        Assert.All(EntryPointAccess.Levels, level => Assert.Contains(level, hint));
    }

    [Theory]
    [InlineData("NoAccess")]
    [InlineData("noaccess")]
    [InlineData("No Access")]
    public void No_access_denies_every_permission_instead_of_granting_read(string access)
    {
        var doc = XppScaffolder.Privilege("FmVehicleNone", "FmVehicleListPage", "MenuItemDisplay", access: access);

        AssertDeniesEverything(doc.Descendants("Grant").Single());
    }

    [Theory]
    [InlineData("Raed")]
    [InlineData("Read,Update")]
    [InlineData("")]
    public void An_unknown_level_is_refused_instead_of_granting_read(string access)
    {
        var refusal = EntryPointAccess.Validate(access, "--access");

        Assert.NotNull(refusal);
        AssertNamesTheLevels(refusal.Error!.Code, refusal.Error.Hint);
        // A caller that forgets to check must not get a grant either.
        Assert.Throws<ArgumentException>(() => XppScaffolder.SecurityGrant(access));
    }

    [Fact]
    public void A_level_that_is_not_given_is_still_read()
    {
        Assert.Null(EntryPointAccess.Validate(null, "--access"));
        Assert.Equal(["Read"], XppScaffolder.SecurityGrant(null).Elements().Select(e => e.Name.LocalName));
    }

    [Theory]
    [InlineData("NoAccess")]
    [InlineData("view")]
    [InlineData("edit")]
    [InlineData("full")]
    [InlineData("maintain")]
    public void A_level_written_as_permissions_is_not_reported_as_dropped(string access)
    {
        var xml = XppScaffolder.Privilege("P", "X", "MenuItemDisplay", access: access).ToString();

        Assert.Empty(PropertyHonesty.Reconcile([("--access", access)], xml));
        // The check still fires when the grant does not carry the level.
        var other = XppScaffolder.Privilege("P", "X", "MenuItemDisplay", access: "Invoke").ToString();
        Assert.Single(PropertyHonesty.Reconcile([("--access", access)], other));
    }

    // ---- modify and batch -------------------------------------------------------------

    private (ToolResult<object> Result, string? Written) AddEntryPoint(string access, bool batch)
    {
        string? written = null;
        using var harness = ObjectModifyEngineTests.FakeBridge.Create(call =>
        {
            var result = new JsonObject { ["ok"] = true };
            if ((string?)call["method"] == "readObjectXml")
                result["xml"] = "<AxSecurityPrivilege><Name>FmVehicleView</Name></AxSecurityPrivilege>";
            else if ((string?)call["method"] is "updateObject" or "createObject")
                written = (string?)call["params"]?["xml"];
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["result"] = result };
        });
        var request = new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntryPoint,
            Kind = "securityprivilege",
            ObjectName = "FmVehicleView",
            Member = "FmVehicleListPage",
            EntryPointType = "MenuItemDisplay",
            Access = access,
            Model = "FleetCustom",
        };
        if (batch)
        {
            request = request with
            {
                Batch = BatchStepParser.Parse(
                    $$"""
                    [{"operation":"add-entry-point","member":"FmVehicleDetails","entryPointType":"MenuItemDisplay","access":"Read"},
                     {"operation":"add-entry-point","member":"FmVehicleListPage","entryPointType":"MenuItemDisplay","access":"{{access}}"}]
                    """, "securityprivilege", "FmVehicleView", "FleetCustom"),
            };
        }
        return (ObjectModifyEngine.ModifyCore(request, _repo, harness.Client, _db), written);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_entry_point_with_an_unknown_level_writes_nothing(bool batch)
    {
        var (result, written) = AddEntryPoint("Raed", batch);

        Assert.False(result.Ok);
        AssertNamesTheLevels(result.Error!.Code, result.Error.Hint);
        Assert.Null(written);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_entry_point_with_no_access_denies_every_permission(bool batch)
    {
        var (result, written) = AddEntryPoint("NoAccess", batch);

        Assert.True(result.Ok, result.Error?.Message);
        AssertDeniesEverything(XDocument.Parse(written!).Descendants("Grant").Last());
    }

    // ---- MCP --------------------------------------------------------------------------

    private JsonElement Mcp(string arguments)
    {
        using var args = JsonDocument.Parse(arguments);
        var result = ToolCatalog.All.Single(d => d.Name == "generate_object").Invoke(new ToolHandlers(_repo), args.RootElement);
        return JsonDocument.Parse(D365Json.Serialize(result)).RootElement.Clone();
    }

    // modify_object needs a bridge before it looks at the request; its check is the engine's, above.
    [Fact]
    public void An_unknown_level_over_mcp_is_refused()
    {
        var envelope = Mcp("""{"objectType":"privilege","name":"P","entryPoint":"X","entryKind":"MenuItemDisplay","access":"Raed"}""");

        Assert.False(envelope.GetProperty("ok").GetBoolean());
        var error = envelope.GetProperty("error");
        AssertNamesTheLevels(error.GetProperty("code").GetString()!, error.GetProperty("hint").GetString());
    }

    [Fact]
    public void No_access_over_mcp_denies_every_permission()
    {
        var envelope = Mcp(
            """{"objectType":"privilege","name":"P","entryPoint":"X","entryKind":"MenuItemDisplay","access":"NoAccess"}""");

        Assert.True(envelope.GetProperty("ok").GetBoolean());
        AssertDeniesEverything(XDocument.Parse(envelope.GetProperty("data").GetProperty("xml").GetString()!).Descendants("Grant").Single());
    }
}
