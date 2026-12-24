using System.Text.Json.Nodes;
using D365FO.Bridge;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// XDS policy inspection: the primary-table name is kept apart from the ConstrainedTable NoYes
/// flag, the effective operation/context and the constrained-table tree are captured, and
/// coverage separates "confirmed not constrained" from "the index cannot tell".
/// </summary>
public class SecurityPolicyInspectionTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-xds-{Guid.NewGuid():N}.sqlite");
    private readonly string _modelRoot = Path.Combine(Path.GetTempPath(), $"d365fo-xds-model-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) File.Delete(p);
        }
        if (Directory.Exists(_modelRoot)) Directory.Delete(_modelRoot, recursive: true);
    }

    private MetadataRepository NewRepo()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        return repo;
    }

    private static ExtractedSecurityPolicy Policy(
        string name = "FmVehicleAccessPolicy",
        string? primary = "FmVehicle",
        string? constrained = "Yes",
        string? operation = "Select",
        string? contextType = "RoleName",
        string? contextString = null,
        string? roleName = "FmFleetManager",
        string? enabled = "Yes",
        params ExtractedPolicyConstrainedTable[] tree)
        => new(name, primary, constrained, "FmVehicleAccessQuery", operation, contextType,
            contextString, roleName, enabled, null, "/p.xml")
        { ConstrainedTables = tree };

    private static void Apply(MetadataRepository repo, params ExtractedSecurityPolicy[] policies)
        => repo.ApplyExtract(ExtractBatch.Empty("Fleet") with { SecurityPolicies = policies });

    // ---- the reported defect: flag vs table name ----

    [Fact]
    public void Primary_table_is_the_table_name_and_ConstrainedTable_is_the_flag()
    {
        var repo = NewRepo();
        Apply(repo, Policy());

        var details = repo.GetSecurityPolicyDetails("FmVehicleAccessPolicy")!;
        Assert.Equal("FmVehicle", details.PrimaryTable);
        Assert.Equal("Yes", details.ConstrainedTable);
        Assert.Equal("Select", details.Operation);
        Assert.Equal("Yes", details.Enabled);
        Assert.Equal("RoleName", details.ContextType);
        Assert.Equal("FmFleetManager", details.RoleName);
        Assert.Equal("index", details.Source);
        Assert.Equal("Complete", details.Evidence);
        Assert.Empty(details.Unspecified);
    }

    [Theory]
    [InlineData("Select")]
    [InlineData("AllOperations")]
    public void Operation_is_preserved(string operation)
    {
        var repo = NewRepo();
        Apply(repo, Policy(operation: operation));
        Assert.Equal(operation, repo.GetSecurityPolicyDetails("FmVehicleAccessPolicy")!.Operation);
    }

    [Fact]
    public void ContextString_policy_keeps_its_context_semantics()
    {
        var repo = NewRepo();
        Apply(repo, Policy(contextType: "ContextString", contextString: "FmFleetContext", roleName: null));

        var details = repo.GetSecurityPolicyDetails("FmVehicleAccessPolicy")!;
        Assert.Equal("ContextString", details.ContextType);
        Assert.Equal("FmFleetContext", details.ContextString);
        Assert.Null(details.RoleName);
    }

    [Fact]
    public void SearchSecurityPolicies_finds_by_primary_table()
    {
        var repo = NewRepo();
        Apply(repo, Policy());
        Assert.Single(repo.SearchSecurityPolicies("FmVehicle"), p => p.PrimaryTable == "FmVehicle");
    }

    // ---- coverage ----

    [Fact]
    public void Coverage_primary_flag_Yes_is_constrained_and_in_force()
    {
        var repo = NewRepo();
        Apply(repo, Policy());

        var cov = repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel;
        Assert.Equal("Constrained", cov.State);
        Assert.Equal("Complete", cov.Evidence);
        var p = Assert.Single(cov.Policies);
        Assert.Equal("Primary", p.AppliesAs);
        Assert.True(p.InForce);
        Assert.Equal("Select", p.OperationType);
    }

    [Fact]
    public void Coverage_primary_flag_No_is_confirmed_not_constrained()
    {
        var repo = NewRepo();
        Apply(repo, Policy(constrained: "No"));

        var cov = repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel;
        Assert.Equal("NotConstrained", cov.State);
        Assert.Equal("Complete", cov.Evidence);
        var p = Assert.Single(cov.Policies);
        Assert.False(p.InForce);
    }

    [Fact]
    public void Coverage_disabled_policy_is_not_in_force()
    {
        var repo = NewRepo();
        Apply(repo, Policy(enabled: "No"));

        var cov = repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel;
        Assert.Equal("NotConstrained", cov.State);
        Assert.False(Assert.Single(cov.Policies).InForce);
    }

    [Theory]
    [InlineData(null, "Yes")]
    [InlineData("Yes", null)]
    public void Coverage_with_omitted_provider_default_flag_is_Unknown_not_NotConstrained(
        string? constrained, string? enabled)
    {
        var repo = NewRepo();
        Apply(repo, Policy(constrained: constrained, enabled: enabled));

        var cov = repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel;
        Assert.Equal("Unknown", cov.State);
        Assert.Equal("Incomplete", cov.Evidence);
        Assert.NotNull(cov.Note);
        var p = Assert.Single(cov.Policies);
        Assert.Null(p.InForce);
        Assert.NotEmpty(p.Unspecified);
    }

    [Fact]
    public void Omitted_Operation_and_ContextType_are_reported_as_unspecified_not_as_not_enforced()
    {
        var repo = NewRepo();
        Apply(repo, Policy(operation: null, contextType: null));

        var details = repo.GetSecurityPolicyDetails("FmVehicleAccessPolicy")!;
        Assert.Equal("Partial", details.Evidence);
        Assert.Contains("Operation", details.Unspecified);
        Assert.Contains("ContextType", details.Unspecified);
        Assert.NotNull(details.Note);

        // Flags are present, so coverage is still decidable: the policy constrains the table.
        Assert.Equal("Constrained", repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel.State);
    }

    [Fact]
    public void Coverage_finds_child_constrained_table()
    {
        var repo = NewRepo();
        Apply(repo, Policy(tree: new[]
        {
            new ExtractedPolicyConstrainedTable("FmVehicleService", "Yes", "FmVehicle", "AxSecurityPolicyConstrainedTable",
                new[]
                {
                    new ExtractedPolicyConstrainedTable("FmServiceLine", "Yes", "FmVehicleService", "AxSecurityPolicyConstrainedTable",
                        Array.Empty<ExtractedPolicyConstrainedTable>()),
                }),
        }));

        var service = repo.GetSecurityCoverage("FmVehicleService", "Table").RowLevel;
        Assert.Equal("Constrained", service.State);
        Assert.Equal("Constrained", Assert.Single(service.Policies).AppliesAs);

        var line = repo.GetSecurityCoverage("FmServiceLine", "Table").RowLevel;
        Assert.Equal("Constrained", line.State);
        Assert.True(Assert.Single(line.Policies).InForce);

        var tree = Assert.Single(Assert.Single(service.Policies).ConstrainedTables);
        Assert.Equal("FmVehicleService", tree.Name);
        Assert.Equal("FmServiceLine", Assert.Single(tree.Children).Name);
    }

    [Fact]
    public void Coverage_traversed_only_table_is_not_constrained()
    {
        var repo = NewRepo();
        Apply(repo, Policy(tree: new[]
        {
            new ExtractedPolicyConstrainedTable("FmDriver", "No", "FmVehicle", "AxSecurityPolicyConstrainedTable",
                Array.Empty<ExtractedPolicyConstrainedTable>()),
        }));

        var cov = repo.GetSecurityCoverage("FmDriver", "Table").RowLevel;
        Assert.Equal("NotConstrained", cov.State);
        var p = Assert.Single(cov.Policies);
        Assert.Equal("Traversed", p.AppliesAs);
        Assert.False(p.InForce);
    }

    [Fact]
    public void Coverage_child_node_with_omitted_Constrained_flag_is_Referenced_and_undetermined()
    {
        var repo = NewRepo();
        Apply(repo, Policy(tree: new[]
        {
            new ExtractedPolicyConstrainedTable("FmDriver", null, "FmVehicle", "AxSecurityPolicyConstrainedTable",
                Array.Empty<ExtractedPolicyConstrainedTable>()),
        }));

        var cov = repo.GetSecurityCoverage("FmDriver", "Table").RowLevel;
        Assert.Equal("Unknown", cov.State);
        Assert.Equal("Incomplete", cov.Evidence);
        var p = Assert.Single(cov.Policies);
        Assert.Equal("Referenced", p.AppliesAs);
        Assert.Null(p.InForce);
    }

    [Theory]
    [InlineData("No", "Yes", false, "Constrained", true)]
    [InlineData("Yes", "No", false, "Constrained", true)]
    [InlineData("No", null, false, "Referenced", null)]
    [InlineData(null, "No", false, "Referenced", null)]
    [InlineData(null, "Yes", false, "Constrained", true)]
    [InlineData("No", "Yes", true, "Primary", true)]
    public void Coverage_uses_strongest_matching_occurrence(
        string? first, string? second, bool isPrimary, string appliesAs, bool? inForce)
    {
        var repo = NewRepo();
        Apply(repo, Policy(primary: isPrimary ? "FmDriver" : "FmVehicle", constrained: "No", tree:
        [
            new("FmDriver", first, null, null, []),
            new("FmGarage", "No", null, null, [new("FmDriver", second, null, null, [])]),
        ]));

        var policy = Assert.Single(repo.GetSecurityCoverage("FmDriver", "Table").RowLevel.Policies);
        Assert.Equal(appliesAs, policy.AppliesAs);
        Assert.Equal(inForce, policy.InForce);
    }

    [Fact]
    public void Indexed_details_report_missing_flags_at_each_tree_level()
    {
        var repo = NewRepo();
        Apply(repo, Policy(tree:
        [
            new("FmDriver", null, null, null, []),
            new("FmGarage", "No", null, null, [new("FmServiceLine", null, null, null, [])]),
        ]));

        var details = repo.GetSecurityPolicyDetails("FmVehicleAccessPolicy")!;

        Assert.Equal("Partial", details.Evidence);
        Assert.Equal(new[]
        {
            "ConstrainedTables[0].Constrained",
            "ConstrainedTables[1].ConstrainedTables[0].Constrained",
        }, details.Unspecified);
    }

    [Fact]
    public void Coverage_for_a_table_no_policy_mentions_is_confirmed_when_the_index_is_complete()
    {
        var repo = NewRepo();
        Apply(repo, Policy());

        var cov = repo.GetSecurityCoverage("FmGarage", "Table").RowLevel;
        Assert.Equal("NotConstrained", cov.State);
        Assert.Equal("Complete", cov.Evidence);
        Assert.Empty(cov.Policies);
    }

    [Fact]
    public void Coverage_with_no_indexed_policies_is_Unknown()
    {
        var repo = NewRepo();
        var cov = repo.GetSecurityCoverage("FmVehicle", "Table").RowLevel;
        Assert.Equal("Unknown", cov.State);
        Assert.Equal("Incomplete", cov.Evidence);
    }

    // ---- legacy rows (indexed before the shape was captured) ----

    private void InsertLegacyPolicy()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO Models(Name,IsCustom) VALUES('FleetLegacy',1);
            INSERT INTO SecurityPolicies(Name, ConstrainedTable, ModelId, SourcePath)
                SELECT 'FmLegacyPolicy', 'Yes', ModelId, '/old.xml' FROM Models WHERE Name = 'FleetLegacy';";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Legacy_rows_prevent_a_NotConstrained_claim()
    {
        var repo = NewRepo();
        Apply(repo, Policy());
        InsertLegacyPolicy();

        var cov = repo.GetSecurityCoverage("FmGarage", "Table").RowLevel;
        Assert.Equal("Unknown", cov.State);
        Assert.Equal("Incomplete", cov.Evidence);
        Assert.Equal(1, cov.LegacyPolicies);
        Assert.Contains("index refresh", cov.Note);
    }

    [Fact]
    public void Legacy_row_details_say_the_shape_is_unknown()
    {
        var repo = NewRepo();
        InsertLegacyPolicy();

        var details = repo.GetSecurityPolicyDetails("FmLegacyPolicy")!;
        Assert.Equal("Legacy", details.Evidence);
        Assert.Null(details.PrimaryTable);
        Assert.Null(details.Operation);
        Assert.Contains("index refresh", details.Note);
    }

    [Fact]
    public void Missing_policy_returns_null()
    {
        var repo = NewRepo();
        Assert.Null(repo.GetSecurityPolicyDetails("NoSuchPolicy"));
    }

    // ---- schema migration ----

    [Theory]
    [InlineData(24)]
    [InlineData(26)]
    public void Legacy_database_migrates_and_forces_policy_models_to_re_extract(int schemaVersion)
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE Models (
                    ModelId INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE, Publisher TEXT,
                    Layer TEXT, IsCustom INTEGER NOT NULL DEFAULT 0, LastExtractedUtc TEXT, SourceFingerprint TEXT,
                    SourceIndexed INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE SecurityPolicies (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, ConstrainedTable TEXT,
                    PolicyQuery TEXT, OperationType TEXT, ContextType TEXT,
                    IsEnabled INTEGER NOT NULL DEFAULT 1, IsMandatory INTEGER NOT NULL DEFAULT 0,
                    ModelId INTEGER NOT NULL, SourcePath TEXT, FOREIGN KEY (ModelId) REFERENCES Models(ModelId));
                INSERT INTO Models(Name,IsCustom,SourceFingerprint) VALUES('FleetWithPolicy',1,'fp-1');
                INSERT INTO Models(Name,IsCustom,SourceFingerprint) VALUES('FleetWithoutPolicy',1,'fp-2');
                INSERT INTO SecurityPolicies(Name, ConstrainedTable, ModelId) VALUES('FmOldPolicy','Yes',1);
                PRAGMA user_version = {schemaVersion};";
            cmd.ExecuteNonQuery();
        }

        var repo = new MetadataRepository(_dbPath);
        Assert.True(repo.EnsureSchema());
        Assert.False(repo.EnsureSchema());

        var fps = repo.GetModelFingerprints();
        Assert.Null(fps["FleetWithPolicy"]);
        Assert.Null(fps["FleetWithoutPolicy"]); // v32 reads every model again

        // The pre-existing row is kept but flagged legacy; it never claims a table name.
        var details = repo.GetSecurityPolicyDetails("FmOldPolicy")!;
        Assert.Equal("Legacy", details.Evidence);
        Assert.Null(details.PrimaryTable);

        // Re-extraction writes the full shape back.
        repo.ApplyExtract(ExtractBatch.Empty("FleetWithPolicy") with { SecurityPolicies = new[] { Policy("FmOldPolicy") } });
        Assert.Equal("Complete", repo.GetSecurityPolicyDetails("FmOldPolicy")!.Evidence);
    }

    // ---- extractor ----

    private ExtractedSecurityPolicy ExtractSinglePolicy(string xml)
    {
        var dir = Path.Combine(_modelRoot, "AxSecurityPolicy");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "FmVehicleAccessPolicy.xml"), xml);
        var batch = new MetadataExtractor().ExtractModel(_modelRoot, "Fleet");
        return Assert.Single(batch.SecurityPolicies);
    }

    [Fact]
    public void Extractor_reads_flag_table_context_and_tree_with_i_type()
    {
        var p = ExtractSinglePolicy("""
            <AxSecurityPolicy xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleAccessPolicy</Name>
              <ConstrainedTable>Yes</ConstrainedTable>
              <ContextType>ContextString</ContextType>
              <ContextString>FmFleetContext</ContextString>
              <Enabled>Yes</Enabled>
              <Operation>AllOperations</Operation>
              <PrimaryTable>FmVehicle</PrimaryTable>
              <Query>FmVehicleAccessQuery</Query>
              <UseNotExistJoin>No</UseNotExistJoin>
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedTable i:type="AxSecurityPolicyConstrainedTable">
                  <Name>FmVehicleService</Name>
                  <Constrained>Yes</Constrained>
                  <TableRelation>FmVehicle</TableRelation>
                  <ConstrainedTables>
                    <AxSecurityPolicyConstrainedTable i:type="AxSecurityPolicyConstrainedExpression">
                      <Name>FmServiceLine</Name>
                      <Constrained>No</Constrained>
                    </AxSecurityPolicyConstrainedTable>
                  </ConstrainedTables>
                </AxSecurityPolicyConstrainedTable>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """);

        Assert.Equal("FmVehicle", p.PrimaryTable);
        Assert.Equal("Yes", p.ConstrainedTable);
        Assert.Equal("AllOperations", p.OperationType);
        Assert.Equal("ContextString", p.ContextType);
        Assert.Equal("FmFleetContext", p.ContextString);
        Assert.Equal("Yes", p.Enabled);
        Assert.Equal("No", p.UseNotExistJoin);
        Assert.Equal("FmVehicleAccessQuery", p.PolicyQuery);

        var service = Assert.Single(p.ConstrainedTables);
        Assert.Equal("FmVehicleService", service.Name);
        Assert.Equal("Yes", service.Constrained);
        Assert.Equal("FmVehicle", service.TableRelation);
        Assert.Equal("AxSecurityPolicyConstrainedTable", service.Kind);
        var line = Assert.Single(service.Children);
        Assert.Equal("FmServiceLine", line.Name);
        Assert.Equal("No", line.Constrained);
        Assert.Equal("AxSecurityPolicyConstrainedExpression", line.Kind);
    }

    [Fact]
    public void Extractor_leaves_omitted_provider_default_members_null()
    {
        var p = ExtractSinglePolicy("""
            <AxSecurityPolicy xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleAccessPolicy</Name>
              <PrimaryTable>FmVehicle</PrimaryTable>
              <Query>FmVehicleAccessQuery</Query>
              <RoleName>FmFleetManager</RoleName>
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedTable>
                  <Name>FmDriver</Name>
                </AxSecurityPolicyConstrainedTable>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """);

        Assert.Equal("FmVehicle", p.PrimaryTable);
        Assert.Equal("FmFleetManager", p.RoleName);
        Assert.Null(p.ConstrainedTable);
        Assert.Null(p.Enabled);
        Assert.Null(p.OperationType);
        Assert.Null(p.ContextType);

        // Without i:type the element name identifies the node kind.
        var node = Assert.Single(p.ConstrainedTables);
        Assert.Equal("AxSecurityPolicyConstrainedTable", node.Kind);
        Assert.Null(node.Constrained);
    }

    // ---- bridge normalizer ----

    [Fact]
    public void Bridge_projection_preserves_three_child_levels_and_their_relations()
    {
        var policy = new
        {
            PrimaryTable = "FmVehicle",
            ConstrainedTable = "No",
            Enabled = "Yes",
            Operation = "Select",
            ContextType = "RoleName",
            ConstrainedTables = new[]
            {
                new BridgePolicyTable("FmGarage", "No", "Vehicle",
                    new BridgePolicyTable("FmVehicleService", "Yes", "Garage",
                        new BridgePolicyTable("FmServiceLine", "No", "Service",
                            new BridgePolicyTable("FmServiceDetail", "Yes", "Line")))),
            },
        };
        var payload = JsonNode.Parse(AxSerializer.ToSecurityPolicyJson(policy).ToJsonString())!.AsObject();
        var details = SecurityPolicyReader.FromBridge(payload, "FmVehicleAccessPolicy");

        Assert.Equal("Complete", details.Evidence);
        var tables = details.ConstrainedTables;
        foreach (var expected in new[]
        {
            ("FmGarage", "No", "Vehicle"), ("FmVehicleService", "Yes", "Garage"),
            ("FmServiceLine", "No", "Service"), ("FmServiceDetail", "Yes", "Line"),
        })
        {
            var table = Assert.Single(tables);
            Assert.Equal(expected, (table.Name, table.Constrained, table.TableRelation));
            tables = table.Children;
        }
        Assert.Empty(tables);
    }

    private sealed class BridgePolicyTable(string name, string constrained, string relation, params BridgePolicyTable[] children)
    {
        public string Name { get; } = name;
        public string Constrained { get; } = constrained;
        public string TableRelation { get; } = relation;
        public BridgePolicyTable[] ConstrainedTables { get; } = children;
    }

    [Fact]
    public void FromBridge_complete_policy_carries_effective_values_and_tree()
    {
        var node = JsonNode.Parse("""
            {
              "Name": "FmVehicleAccessPolicy",
              "PrimaryTable": "FmVehicle",
              "ConstrainedTable": "Yes",
              "Enabled": "Yes",
              "Operation": "Select",
              "ContextType": "RoleName",
              "RoleName": "FmFleetManager",
              "Query": "FmVehicleAccessQuery",
              "Label": "Vehicle access",
              "ConstrainedTables": [
                { "Name": "FmVehicleService", "Constrained": "Yes", "TableRelation": "FmVehicle",
                  "ConstrainedTables": [ { "Name": "FmServiceLine", "Constrained": "No" } ] }
              ]
            }
            """)!.AsObject();

        var d = SecurityPolicyReader.FromBridge(node, "FmVehicleAccessPolicy");

        Assert.Equal("bridge", d.Source);
        Assert.Equal("Complete", d.Evidence);
        Assert.Empty(d.Unspecified);
        Assert.Null(d.Note);
        Assert.Equal("FmVehicle", d.PrimaryTable);
        Assert.Equal("Yes", d.ConstrainedTable);
        Assert.Equal("Select", d.Operation);
        Assert.Equal("RoleName", d.ContextType);
        Assert.Equal("FmFleetManager", d.RoleName);
        Assert.Equal("Vehicle access", d.Label);
        var service = Assert.Single(d.ConstrainedTables);
        Assert.Equal("FmVehicleService", service.Name);
        Assert.Equal("FmServiceLine", Assert.Single(service.Children).Name);
        Assert.Equal("No", service.Children[0].Constrained);
    }

    [Fact]
    public void FromBridge_missing_properties_are_unspecified_not_defaulted()
    {
        var node = JsonNode.Parse("""{ "Name": "FmVehicleAccessPolicy", "PrimaryTable": "FmVehicle", "ConstrainedTable": "Yes" }""")!.AsObject();

        var d = SecurityPolicyReader.FromBridge(node, "FmVehicleAccessPolicy");

        Assert.Equal("Partial", d.Evidence);
        Assert.Equal(new[] { "Enabled", "Operation", "ContextType" }, d.Unspecified);
        Assert.Null(d.Enabled);
        Assert.Null(d.Operation);
        Assert.NotNull(d.Note);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FromBridge_reports_missing_tree_flags_with_or_without_a_missing_policy_flag(bool omitEnabled)
    {
        var node = JsonNode.Parse("""
            { "ConstrainedTable": "Yes", "Enabled": "Yes", "Operation": "Select", "ContextType": "RoleName",
              "ConstrainedTables": [
                { "Name": "FmGarage" },
                { "Name": "FmVehicleService", "Constrained": "No",
                  "ConstrainedTables": [ { "Name": "FmServiceLine" } ] }
              ] }
            """)!.AsObject();
        if (omitEnabled) node.Remove("Enabled");

        var d = SecurityPolicyReader.FromBridge(node, "FmVehicleAccessPolicy");

        List<string> expected = omitEnabled ? ["Enabled"] : [];
        expected.Add("ConstrainedTables[0].Constrained");
        expected.Add("ConstrainedTables[1].ConstrainedTables[0].Constrained");
        Assert.Equal("Partial", d.Evidence);
        Assert.Equal(expected, d.Unspecified);
        Assert.Contains(expected[^1], d.Note);
    }

    [Fact]
    public void FromBridge_accepts_case_insensitive_keys_and_bool_flags()
    {
        var node = JsonNode.Parse("""
            { "name": "FmVehicleAccessPolicy", "primarytable": "FmVehicle", "constrainedtable": true,
              "enabled": false, "operation": "AllOperations", "contexttype": "ContextString",
              "contextstring": "FmFleetContext" }
            """)!.AsObject();

        var d = SecurityPolicyReader.FromBridge(node, "ignored");

        Assert.Equal("FmVehicleAccessPolicy", d.Name);
        Assert.Equal("FmVehicle", d.PrimaryTable);
        Assert.Equal("Yes", d.ConstrainedTable);
        Assert.Equal("No", d.Enabled);
        Assert.Equal("FmFleetContext", d.ContextString);
        Assert.Equal("Complete", d.Evidence);
    }
}
