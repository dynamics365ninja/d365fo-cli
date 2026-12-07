using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="SecurityCoverageCheck"/>: each menu item, data entity and service operation of a
/// model, or of a git diff, must be reachable from a role. Also the two index additions it
/// needs: role and duty extensions, and data entity grants.
/// </summary>
public sealed class SecurityCoverageCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-seccov-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public SecurityCoverageCheckTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "index.sqlite");
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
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

    private static ExtractedSecurityPrivilege Priv(string name, string type, string obj, string? child = null) =>
        new(name, null, new[] { new ExtractedSecurityEntryPoint(obj, type, child, "Read") });

    /// <summary>
    /// A standard-like model with one role and one duty, and a custom model whose objects reach
    /// a role in each way there is, or break at each link.
    /// </summary>
    private void SeedFleet()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("Foundation") with
        {
            Roles = new[] { new ExtractedSecurityRole("SystemUser", null, new[] { "BaseDuty" }, Array.Empty<string>()) },
            Duties = new[] { new ExtractedSecurityDuty("BaseDuty", null, Array.Empty<string>()) },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            MenuItems = new[]
            {
                new ExtractedMenuItem("FleetViaDuty", "Display", "FleetForm", "Form", null),
                new ExtractedMenuItem("FleetViaRolePrivilege", "Display", "FleetForm", "Form", null),
                new ExtractedMenuItem("FleetViaDutyExtension", "Action", "FleetClass", "Class", null),
                new ExtractedMenuItem("FleetViaRoleExtension", "Output", "FleetReport", "Report", null),
                new ExtractedMenuItem("FleetNoPrivilege", "Display", "FleetForm", "Form", null),
                new ExtractedMenuItem("FleetNoDuty", "Display", "FleetForm", "Form", null),
                new ExtractedMenuItem("FleetNoRole", "Display", "FleetForm", "Form", null),
            },
            DataEntities = new[] { new ExtractedDataEntity("FleetVehicleEntity", "FleetVehicle", "FleetVehicles", null, null, null, null, Array.Empty<ExtractedDataEntityField>()) },
            Services = new[] { new ExtractedService("FleetService", "FleetServiceClass", null, new[] { new ExtractedServiceOperation("getVehicle", "getVehicle"), new ExtractedServiceOperation("setVehicle", "setVehicle") }) },
            Roles = new[] { new ExtractedSecurityRole("FleetManager", null, new[] { "FleetMaintain" }, new[] { "FleetViaRolePrivilegeView" }) },
            Duties = new[]
            {
                new ExtractedSecurityDuty("FleetMaintain", null, new[] { "FleetViaDutyView", "FleetVehicleEntityMaintain", "FleetServiceGet" }),
                new ExtractedSecurityDuty("FleetOrphanDuty", null, new[] { "FleetNoRoleView" }),
            },
            Privileges = new[]
            {
                Priv("FleetViaDutyView", "MenuItemDisplay", "FleetViaDuty"),
                Priv("FleetViaRolePrivilegeView", "MenuItemDisplay", "FleetViaRolePrivilege"),
                Priv("FleetViaDutyExtensionView", "MenuItemAction", "FleetViaDutyExtension"),
                Priv("FleetViaRoleExtensionView", "MenuItemOutput", "FleetViaRoleExtension"),
                Priv("FleetNoDutyView", "MenuItemDisplay", "FleetNoDuty"),
                Priv("FleetNoRoleView", "MenuItemDisplay", "FleetNoRole"),
                Priv("FleetVehicleEntityMaintain", "DataEntity", "FleetVehicleEntity"),
                Priv("FleetServiceGet", "ServiceOperation", "FleetService", "getVehicle"),
            },
            SecurityExtensions = new[]
            {
                new ExtractedSecurityExtension("Duty", "BaseDuty.Fleet", "BaseDuty", Array.Empty<string>(), new[] { "FleetViaDutyExtensionView" }),
                new ExtractedSecurityExtension("Role", "SystemUser.Fleet", "SystemUser", Array.Empty<string>(), new[] { "FleetViaRoleExtensionView" }),
            },
        });
    }

    private static JsonElement Data(ToolResult<object> r)
    {
        Assert.True(r.Ok, r.Error?.Code + " " + r.Error?.Message);
        return JsonDocument.Parse(D365Json.Serialize(r)).RootElement.GetProperty("data").Clone();
    }

    private static Dictionary<string, string> GapsByName(JsonElement data) =>
        data.GetProperty("gaps").EnumerateArray().ToDictionary(
            g => g.GetProperty("name").GetString() + (g.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String ? "." + op.GetString() : ""),
            g => g.GetProperty("missingLink").GetString()!);

    [Fact]
    public void A_model_check_names_the_first_missing_link_and_counts_extensions_as_grants()
    {
        SeedFleet();

        var data = Data(SecurityCoverageCheck.Run(_repo, "Fleet", changed: false));
        var gaps = GapsByName(data);

        Assert.Equal(10, data.GetProperty("checked").GetInt32());
        Assert.Equal(6, data.GetProperty("covered").GetInt32());
        Assert.Equal("privilege", gaps["FleetNoPrivilege"]);
        Assert.Equal("duty", gaps["FleetNoDuty"]);
        Assert.Equal("role", gaps["FleetNoRole"]);
        Assert.Equal("privilege", gaps["FleetService.setVehicle"]);
        Assert.Equal(4, gaps.Count);
        Assert.DoesNotContain("FleetViaDutyExtension", gaps.Keys);
        Assert.DoesNotContain("FleetViaRoleExtension", gaps.Keys);
        Assert.DoesNotContain("FleetVehicleEntity", gaps.Keys);
        Assert.DoesNotContain("FleetService.getVehicle", gaps.Keys);

        var noRole = data.GetProperty("gaps").EnumerateArray().Single(g => g.GetProperty("name").GetString() == "FleetNoRole");
        Assert.Equal("FleetOrphanDuty", Assert.Single(noRole.GetProperty("duties").EnumerateArray()).GetString());
        Assert.Equal(2, data.GetProperty("gapsByMissingLink").GetProperty("privilege").GetInt32());
    }

    [Fact]
    public void The_limit_cuts_the_list_but_not_the_counts()
    {
        SeedFleet();

        var data = Data(SecurityCoverageCheck.Run(_repo, "Fleet", changed: false, limit: 1));

        Assert.Single(data.GetProperty("gaps").EnumerateArray());
        Assert.Equal(4, data.GetProperty("gapCount").GetInt32());
        Assert.True(data.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void An_unknown_model_is_refused_rather_than_answered_with_nothing()
    {
        SeedFleet();

        var r = SecurityCoverageCheck.Run(_repo, "Fleeet", changed: false);

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.ModelNotFound, r.Error!.Code);
    }

    [Fact]
    public void No_scope_is_refused()
    {
        var r = SecurityCoverageCheck.Run(_repo, null, changed: false);

        Assert.False(r.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, r.Error!.Code);
    }

    [Fact]
    public void An_index_without_entity_grants_leaves_entities_out_and_says_so()
    {
        // What a v24 index holds: no SecurityExtensionGrants rows, no DataEntity entry points.
        _repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            DataEntities = new[] { new ExtractedDataEntity("FleetVehicleEntity", "FleetVehicle", "FleetVehicles", null, null, null, null, Array.Empty<ExtractedDataEntityField>()) },
            MenuItems = new[] { new ExtractedMenuItem("FleetNoPrivilege", "Display", "FleetForm", "Form", null) },
        });

        var r = SecurityCoverageCheck.Run(_repo, "Fleet", changed: false);
        var data = Data(r);

        Assert.Equal(1, data.GetProperty("checked").GetInt32());
        Assert.Equal(1, data.GetProperty("dataEntitiesNotChecked").GetInt32());
        Assert.Contains(r.Warnings!, w => w.Contains("data entities were not checked", StringComparison.Ordinal));
        Assert.Contains(r.Warnings!, w => w.Contains("index refresh", StringComparison.Ordinal));
    }

    [Fact]
    public void A_model_with_no_entry_points_says_nothing_was_checked()
    {
        SeedFleet();

        var r = SecurityCoverageCheck.Run(_repo, "Foundation", changed: false);

        Assert.Equal(0, Data(r).GetProperty("checked").GetInt32());
        Assert.Contains(r.Warnings!, w => w.Contains("nothing was checked", StringComparison.Ordinal));
    }

    // ---- extraction ----

    [Fact]
    public void The_extractor_reads_entity_grants_role_and_duty_extensions_and_service_operations()
    {
        var model = Path.Combine(_root, "Packages", "Fleet", "Fleet");
        Write(model, "AxSecurityPrivilege", "FleetVehicleEntityMaintain", """
            <AxSecurityPrivilege xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FleetVehicleEntityMaintain</Name>
              <DataEntityPermissions>
                <AxSecurityDataEntityPermission>
                  <Grant><Read>Allow</Read><Update>Allow</Update></Grant>
                  <Name>FleetVehicleEntity</Name>
                  <Fields /><Methods />
                </AxSecurityDataEntityPermission>
              </DataEntityPermissions>
              <EntryPoints />
            </AxSecurityPrivilege>
            """);
        Write(model, "AxSecurityRoleExtension", "SystemUser.Fleet", """
            <AxSecurityRoleExtension xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>SystemUser.Fleet</Name>
              <Duties><AxSecurityDutyReference><Name>FleetMaintain</Name></AxSecurityDutyReference></Duties>
              <Privileges><AxSecurityPrivilegeReference><Name>FleetDirect</Name></AxSecurityPrivilegeReference></Privileges>
            </AxSecurityRoleExtension>
            """);
        Write(model, "AxSecurityDutyExtension", "BaseDuty.Fleet", """
            <AxSecurityDutyExtension xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>BaseDuty.Fleet</Name>
              <Privileges><AxSecurityPrivilegeReference><Name>FleetVehicleEntityMaintain</Name></AxSecurityPrivilegeReference></Privileges>
            </AxSecurityDutyExtension>
            """);
        Write(model, "AxService", "FleetService", """
            <AxService xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FleetService</Name><Class>FleetServiceClass</Class>
              <ServiceOperations>
                <AxServiceOperation><Name>getVehicle</Name><Method>getVehicle</Method></AxServiceOperation>
              </ServiceOperations>
            </AxService>
            """);

        var batch = new MetadataExtractor().ExtractModel(model, "Fleet", [], isCustom: true);

        // The operations are in <ServiceOperations>. They were never read before.
        var op = Assert.Single(Assert.Single(batch.Services).Operations);
        Assert.Equal(("getVehicle", "getVehicle"), (op.OperationName, op.MethodName));

        var ep = Assert.Single(Assert.Single(batch.Privileges).EntryPoints);
        Assert.Equal(("FleetVehicleEntity", "DataEntity", "Update"), (ep.ObjectName, ep.ObjectType, ep.AccessLevel));
        var role = Assert.Single(batch.SecurityExtensions, x => x.Kind == "Role");
        Assert.Equal("SystemUser", role.Target);
        Assert.Equal(new[] { "FleetMaintain" }, role.Duties);
        Assert.Equal(new[] { "FleetDirect" }, role.Privileges);
        var duty = Assert.Single(batch.SecurityExtensions, x => x.Kind == "Duty");
        Assert.Equal("BaseDuty", duty.Target);
        Assert.Equal(new[] { "FleetVehicleEntityMaintain" }, duty.Privileges);

        _repo.ApplyExtract(batch);
        var graph = _repo.LoadSecurityGrantGraph();
        Assert.Contains("FleetMaintain", graph.DutiesInRole);
        Assert.Contains("FleetDirect", graph.PrivilegesInRole);
        Assert.Equal(new[] { "BaseDuty" }, graph.PrivilegeDuties["FleetVehicleEntityMaintain"]);

        // Re-extracting the model without the extensions removes their grants.
        _repo.ApplyExtract(ExtractBatch.Empty("Fleet"));
        Assert.Equal(0, _repo.LoadSecurityGrantGraph().ExtensionGrantRows);
    }

    private static void Write(string model, string folder, string name, string xml)
    {
        var dir = Path.Combine(model, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    [Fact]
    public void Upgrading_a_v24_index_clears_the_fingerprint_of_models_with_security_objects_only()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("Secured") with
        {
            Duties = new[] { new ExtractedSecurityDuty("SomeDuty", null, Array.Empty<string>()) },
        }, sourceFingerprint: "fp-Secured");
        _repo.ApplyExtract(ExtractBatch.Empty("Plain"), sourceFingerprint: "fp-Plain");
        using (var conn = new SqliteConnection(_repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE SecurityExtensionGrants; PRAGMA user_version = 24;";
            cmd.ExecuteNonQuery();
        }

        var upgraded = new MetadataRepository(_db);
        Assert.True(upgraded.EnsureSchema());

        var fingerprints = upgraded.GetModelFingerprints();
        Assert.Null(fingerprints["Secured"]);
        Assert.Equal("fp-Plain", fingerprints["Plain"]);
        Assert.Equal(0, upgraded.LoadSecurityGrantGraph().ExtensionGrantRows);
    }

    // ---- routes of one object ----

    [Fact]
    public void The_routes_of_an_object_exist_exactly_when_the_model_check_calls_it_covered()
    {
        SeedFleet();
        var gaps = GapsByName(Data(SecurityCoverageCheck.Run(_repo, "Fleet", changed: false, limit: 0)));

        foreach (var ep in _repo.ListSecurityEntryPoints("Fleet").Where(e => e.Operation is null))
        {
            var routes = _repo.GetSecurityCoverage(ep.Name, ep.EntryPointType).Routes;
            Assert.True(gaps.ContainsKey(ep.Name) == (routes.Count == 0), $"{ep.Name}: {routes.Count} routes");
        }
        Assert.NotEmpty(_repo.GetSecurityCoverage("FleetViaRoleExtension", "MenuItemOutput").Routes);
        Assert.NotEmpty(_repo.GetSecurityCoverage("FleetViaDutyExtension", "MenuItemAction").Routes);
    }

    [Fact]
    public void A_route_through_a_duty_of_a_model_indexed_after_the_role_is_listed()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("RoleModel") with
        {
            Roles = new[] { new ExtractedSecurityRole("EarlyRole", null, new[] { "LateDuty" }, Array.Empty<string>()) },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("DutyModel") with
        {
            Duties = new[] { new ExtractedSecurityDuty("LateDuty", null, new[] { "LatePrivilege" }) },
            Privileges = new[] { Priv("LatePrivilege", "MenuItemDisplay", "LateItem") },
        });

        var route = Assert.Single(_repo.GetSecurityCoverage("LateItem", "MenuItemDisplay").Routes);

        Assert.Equal(new SecurityRoute("EarlyRole", "LateDuty", "LatePrivilege", "LateItem"), route);
    }

    // ---- --changed ----

    [GitFact]
    public void A_changed_check_against_a_branch_starts_at_the_merge_base()
    {
        SeedFleet();
        var repo = Path.Combine(_root, "forked");
        var model = Path.Combine(repo, "Metadata", "Fleet", "Fleet");
        Directory.CreateDirectory(repo);
        void Commit(string message)
        {
            Git(repo, "add", "-A");
            Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                "commit", "-q", "-m", message);
        }
        Git(repo, "init", "-q");
        Write(model, "AxClass", "FleetClass", "<AxClass><Name>FleetClass</Name></AxClass>");
        Commit("init");
        Git(repo, "checkout", "-q", "-b", "trunk");
        Git(repo, "checkout", "-q", "-b", "feature");
        Write(model, "AxMenuItemDisplay", "FleetNoRole", "<AxMenuItemDisplay><Name>FleetNoRole</Name></AxMenuItemDisplay>");
        Commit("on the feature branch");
        Git(repo, "checkout", "-q", "trunk");
        Write(model, "AxMenuItemDisplay", "FleetNoDuty", "<AxMenuItemDisplay><Name>FleetNoDuty</Name></AxMenuItemDisplay>");
        Commit("on the base branch, after the fork");
        Git(repo, "checkout", "-q", "feature");

        var data = Data(SecurityCoverageCheck.Run(_repo, null, changed: true, baseRev: "trunk", repoPath: repo));

        Assert.Equal(new[] { "FleetNoRole" }, GapsByName(data).Keys);
        Assert.Equal(1, data.GetProperty("checked").GetInt32());
        Assert.Equal(40, data.GetProperty("changes").GetProperty("mergeBase").GetString()!.Length);

        var unknown = SecurityCoverageCheck.Run(_repo, null, changed: true, baseRev: "no-such-branch", repoPath: repo);
        Assert.Equal(D365FoErrorCodes.BadInput, unknown.Error!.Code);
    }

    [GitFact]
    public void A_changed_check_reads_the_changed_and_untracked_entry_points_only()
    {
        SeedFleet();
        var repo = Path.Combine(_root, "repo");
        var model = Path.Combine(repo, "Metadata", "Fleet", "Fleet");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q");
        Write(model, "AxMenuItemDisplay", "FleetViaDuty", "<AxMenuItemDisplay><Name>FleetViaDuty</Name></AxMenuItemDisplay>");
        Write(model, "AxMenuItemDisplay", "FleetNoRole", "<AxMenuItemDisplay><Name>FleetNoRole</Name></AxMenuItemDisplay>");
        Git(repo, "add", "-A");
        Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "init");

        // One tracked change, one file never added, one class (not an entry point).
        Write(model, "AxMenuItemDisplay", "FleetNoRole", "<AxMenuItemDisplay><Name>FleetNoRole</Name><Label>x</Label></AxMenuItemDisplay>");
        Write(model, "AxMenuItemDisplay", "FleetBrandNew", "<AxMenuItemDisplay><Name>FleetBrandNew</Name></AxMenuItemDisplay>");
        Write(model, "AxService", "FleetService", """
            <AxService><Name>FleetService</Name><ServiceOperations>
              <AxServiceOperation><Name>getVehicle</Name></AxServiceOperation>
              <AxServiceOperation><Name>newOperation</Name></AxServiceOperation>
            </ServiceOperations></AxService>
            """);
        Write(model, "AxClass", "FleetClass", "<AxClass><Name>FleetClass</Name></AxClass>");
        // A model the index does not hold: its own grants cannot be seen, and the answer says so.
        Write(Path.Combine(repo, "Metadata", "Rental", "Rental"), "AxMenuItemDisplay", "RentalItem",
            "<AxMenuItemDisplay><Name>RentalItem</Name></AxMenuItemDisplay>");

        var r = SecurityCoverageCheck.Run(_repo, null, changed: true, repoPath: repo);
        var data = Data(r);
        var gaps = GapsByName(data);

        Assert.Equal("changed", data.GetProperty("mode").GetString());
        Assert.Equal(5, data.GetProperty("checked").GetInt32());
        Assert.Contains(r.Warnings!, w => w.Contains("not in the index: Rental.", StringComparison.Ordinal));
        Assert.Equal("role", gaps["FleetNoRole"]);
        Assert.Equal("privilege", gaps["FleetBrandNew"]);
        Assert.Equal("privilege", gaps["FleetService.newOperation"]);
        Assert.DoesNotContain("FleetService.getVehicle", gaps.Keys);
        Assert.DoesNotContain("FleetViaDuty", gaps.Keys);

        // --model narrows the changed objects; another model leaves nothing to check.
        var other = SecurityCoverageCheck.Run(_repo, "Foundation", changed: true, repoPath: repo);
        Assert.Equal(0, Data(other).GetProperty("checked").GetInt32());
        Assert.Contains(other.Warnings!, w => w.Contains("nothing was checked", StringComparison.Ordinal));
    }

    [Fact]
    public void A_changed_check_outside_a_repository_is_refused()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        var r = SecurityCoverageCheck.Run(_repo, null, changed: true, repoPath: plain);

        Assert.False(r.Ok);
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
