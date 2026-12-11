using D365FO.Core.Analysis;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Data entity mistakes that build clean and fail when data is written: ENT001 (no
/// <c>&lt;Declaration&gt;</c>), ENT002 (a written data source joined by <c>UseRelations=Yes</c>
/// with no relation, which the generated persister leaves out) and the lint category
/// <c>staging-index-shape</c> (a staging table with no index led by DefinitionGroup, ExecutionId).
/// </summary>
public sealed class EntityShapeRulesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-entity-lint-{Guid.NewGuid():N}");
    private readonly string _model;
    private readonly string _dbPath;

    public EntityShapeRulesTests()
    {
        _model = Path.Combine(_root, "Fleet", "Fleet");
        Directory.CreateDirectory(Path.Combine(_model, "AxDataEntityView"));
        _dbPath = Path.Combine(_root, "index.sqlite");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── ENT001 ───────────────────────────────────────────────────────────────

    [Fact]
    public void An_entity_without_a_declaration_is_an_error_with_the_fix()
    {
        var violation = Assert.Single(Validate(Entity("FleetVehicleEntity", declaration: null)), v => v.Rule == "ENT001");

        Assert.Equal("error", violation.Severity);
        Assert.Contains("public class FleetVehicleEntity extends common", violation.Fix);
        Assert.Contains("writing entity record", violation.Fix);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_declaration_counts_as_missing(string declaration)
        => Assert.Contains(Validate(Entity("FleetVehicleEntity", declaration)), v => v.Rule == "ENT001");

    [Fact]
    public void An_entity_with_a_declaration_and_other_families_are_silent()
    {
        Assert.DoesNotContain(Validate(Entity("FleetVehicleEntity")), v => v.Rule.StartsWith("ENT"));
        // A class or a table has its own declaration rules. ENT001 speaks only for entities.
        Assert.DoesNotContain(Validate("<AxClass><Name>FleetHelper</Name><SourceCode><Methods /></SourceCode></AxClass>"),
            v => v.Rule.StartsWith("ENT"));
    }

    [Fact]
    public void The_entity_generator_writes_a_declaration()
    {
        // `generate entity` wrote no <SourceCode> at all, which is the ENT001 shape.
        var xml = D365FO.Core.Scaffolding.XppScaffolder.DataEntity("FleetVehicleEntity", "FleetVehicle",
            fields: [new D365FO.Core.Scaffolding.EntityFieldSpec("VehicleId", null, false)], keyFields: ["VehicleId"]).ToString();

        Assert.DoesNotContain(Validate(xml), v => v.Rule.StartsWith("ENT"));
        Assert.Contains("public class FleetVehicleEntity extends common", xml);
        // ENT003: the embedded query carries its own declaration, as Visual Studio writes it.
        Assert.Contains("public class Metadata extends QueryRun", xml);
    }

    // ── ENT003 ───────────────────────────────────────────────────────────────

    [Fact]
    public void An_entity_query_without_a_class_declaration_is_a_warning_with_the_fix()
    {
        var violation = Assert.Single(Validate(Entity("FleetVehicleEntity", queryDeclaration: false)), v => v.Rule == "ENT003");

        Assert.Equal("warning", violation.Severity);
        Assert.Contains("extends QueryRun", violation.Fix);
        Assert.Contains("modify declaration entity FleetVehicleEntity", violation.Fix);
    }

    [Theory]
    [InlineData("<SourceCode><Methods /></SourceCode>")]
    [InlineData("<SourceCode><Methods><Method><Name>classDeclaration</Name><Source><![CDATA[ ]]></Source></Method></Methods></SourceCode>")]
    public void An_empty_query_source_code_counts_as_missing(string sourceCode)
    {
        var xml = Entity("FleetVehicleEntity", queryDeclaration: false)
            .Replace("<ViewMetadata><Name>Metadata</Name>", "<ViewMetadata><Name>Metadata</Name>" + sourceCode);

        Assert.Contains(Validate(xml), v => v.Rule == "ENT003");
    }

    // ── ENT002 ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_written_child_joined_by_a_runtime_relation_is_reported()
    {
        var violation = Assert.Single(Validate(Entity("FleetVehicleEntity", child: Child())), v => v.Rule == "ENT002");

        Assert.Equal("warning", violation.Severity);
        Assert.Contains("FleetVehicleModel", violation.Excerpt);
        Assert.Contains("never saves it", violation.Fix);
        Assert.Contains("JoinDataSource", violation.Fix);
    }

    [Theory]
    [InlineData("relation")]          // an explicit field-pair relation
    [InlineData("ds-read-only")]      // the data source is read-only
    [InlineData("entity-read-only")]  // the entity is read-only
    [InlineData("fields-read-only")]  // every mapped field is AllowEdit=No and AllowEditOnCreate=No
    [InlineData("no-use-relations")]  // UseRelations is not set
    public void A_child_the_entity_does_not_write_or_writes_explicitly_is_silent(string variant)
    {
        var xml = variant switch
        {
            "relation" => Entity("FleetVehicleEntity", child: Child(relations:
                "<AxQuerySimpleDataSourceRelation><Name>R1</Name><Field>Model</Field><JoinDataSource>FleetVehicle</JoinDataSource>"
                + "<RelatedField>ModelId</RelatedField></AxQuerySimpleDataSourceRelation>")),
            "ds-read-only" => Entity("FleetVehicleEntity", child: Child(readOnly: true)),
            "entity-read-only" => Entity("FleetVehicleEntity", child: Child(), entityReadOnly: true),
            "fields-read-only" => Entity("FleetVehicleEntity", child: Child(), childFieldsReadOnly: true),
            _ => Entity("FleetVehicleEntity", child: Child(useRelations: false)),
        };

        Assert.DoesNotContain(Validate(xml), v => v.Rule == "ENT002");
    }

    [Fact]
    public void A_grandchild_is_checked_too()
    {
        var grandchild = Child(name: "FleetVehicleMake", table: "FleetMake");
        var xml = Entity("FleetVehicleEntity", child: Child(nested: grandchild), extraFieldDataSource: "FleetVehicleMake");

        Assert.Contains(Validate(xml), v => v.Rule == "ENT002" && v.Excerpt.EndsWith("FleetVehicleMake"));
    }

    // ── Lint over model folders ─────────────────────────────────────────────

    [Fact]
    public void Lint_reports_each_entity_category_once_per_finding()
    {
        Write("FleetVehicleEntity", Entity("FleetVehicleEntity", declaration: null, child: Child(), staging: "FleetVehicleStaging"));
        Write("FleetDriverEntity", Entity("FleetDriverEntity", staging: "FleetDriverStaging"));
        Write("FleetTripEntity", Entity("FleetTripEntity", staging: "FleetTripStaging", queryDeclaration: false));
        var repo = Seed(
            Staging("FleetVehicleStaging", "ExecutionId"),                                // the trap: one row per execution
            Staging("FleetDriverStaging", "DefinitionGroup,ExecutionId,DriverId"));       // the shape DMF needs
        // FleetTripStaging is not indexed: it cannot be judged.

        var result = AotFileLint.DataEntities([("Fleet", _model)], repo.GetIndexFieldLists);

        Assert.Equal("FleetVehicleEntity", Assert.Single(result.Hits[AotFileLint.EntityNoDeclaration]).TargetName);
        Assert.Equal("FleetTripEntity", Assert.Single(result.Hits[AotFileLint.EntityNoQueryDeclaration]).TargetName);
        Assert.Equal("FleetVehicleEntity", Assert.Single(result.Hits[AotFileLint.EntityRelationNotWritten]).TargetName);
        var staging = Assert.Single(result.Hits[AotFileLint.StagingIndexShape]);
        Assert.Equal("FleetVehicleEntity", staging.TargetName);
        Assert.Equal("Fleet", staging.Model);
        Assert.Contains("FleetVehicleStaging", staging.Detail);
        Assert.Contains("DefinitionGroup, ExecutionId", staging.Detail);
        Assert.Equal("FleetTripEntity → FleetTripStaging", Assert.Single(result.StagingNotChecked));
    }

    [Fact]
    public void A_staging_table_without_any_index_is_reported_and_dmf_disabled_entities_are_skipped()
    {
        Write("FleetVehicleEntity", Entity("FleetVehicleEntity", staging: "FleetVehicleStaging"));
        Write("FleetOldEntity", Entity("FleetOldEntity", staging: "FleetOldStaging", dataManagementEnabled: false));
        var repo = Seed(Staging("FleetVehicleStaging", null), Staging("FleetOldStaging", null));

        var result = AotFileLint.DataEntities([("Fleet", _model)], repo.GetIndexFieldLists);

        Assert.Equal("FleetVehicleEntity", Assert.Single(result.Hits[AotFileLint.StagingIndexShape]).TargetName);
        Assert.Empty(result.StagingNotChecked);
    }

    [Theory]
    [InlineData(new[] { "DefinitionGroup", "ExecutionId" }, true)]
    [InlineData(new[] { "definitiongroup", "executionid", "VehicleId" }, true)]
    [InlineData(new[] { "ExecutionId", "DefinitionGroup" }, false)]
    [InlineData(new[] { "ExecutionId" }, false)]
    public void Only_an_index_led_by_definition_group_then_execution_qualifies(string[] fields, bool expected)
        => Assert.Equal(expected, AotFileLint.LedByExecution(fields));

    [Fact]
    public void The_index_answers_field_lists_for_known_tables_only()
    {
        var repo = Seed(Staging("FleetVehicleStaging", "DefinitionGroup,ExecutionId,VehicleId"), Staging("FleetBareStaging", null));

        var lists = repo.GetIndexFieldLists(["fleetvehiclestaging", "FleetBareStaging", "FleetGhostStaging"]);

        Assert.Equal(["DefinitionGroup", "ExecutionId", "VehicleId"], Assert.Single(lists["FleetVehicleStaging"]));
        Assert.Empty(lists["FleetBareStaging"]);
        Assert.False(lists.ContainsKey("FleetGhostStaging"));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static IReadOnlyList<XppViolation> Validate(string xml) => XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny);

    private void Write(string name, string xml) => File.WriteAllText(Path.Combine(_model, "AxDataEntityView", name + ".xml"), xml);

    private MetadataRepository Seed(params ExtractedTable[] tables)
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("Fleet") with { IsCustom = true, Tables = tables });
        return repo;
    }

    private static ExtractedTable Staging(string name, string? indexFields) => new(name, null, null, [])
    {
        Indexes = indexFields is null ? [] : [new ExtractedTableIndex("StagingIdx", false, true, indexFields.Split(','))],
    };

    private static string Child(string name = "FleetVehicleModel", string table = "FleetModel", bool useRelations = true,
        bool readOnly = false, string relations = "", string nested = "")
        => $"<AxQuerySimpleEmbeddedDataSource><Name>{name}</Name><DynamicFields>Yes</DynamicFields>"
           + (readOnly ? "<IsReadOnly>Yes</IsReadOnly>" : "")
           + $"<Table>{table}</Table><DataSources>{nested}</DataSources><DerivedDataSources /><Fields /><Ranges />"
           + "<JoinMode>OuterJoin</JoinMode>"
           + (useRelations ? "<UseRelations>Yes</UseRelations>" : "")
           + (relations.Length == 0 ? "<Relations />" : $"<Relations>{relations}</Relations>")
           + "</AxQuerySimpleEmbeddedDataSource>";

    private static string Entity(string name, string? declaration = "public class {0} extends common\n{\n}", string child = "",
        bool entityReadOnly = false, bool childFieldsReadOnly = false, string? staging = null, bool dataManagementEnabled = true,
        string? extraFieldDataSource = null, bool queryDeclaration = true)
    {
        var decl = declaration is null ? "" : $"<Declaration><![CDATA[{declaration.Replace("{0}", name)}]]></Declaration>";
        var childEdit = childFieldsReadOnly ? "<AllowEdit>No</AllowEdit><AllowEditOnCreate>No</AllowEditOnCreate>" : "";
        var extra = extraFieldDataSource is null ? "" :
            $"<AxDataEntityViewField xmlns=\"\" i:type=\"AxDataEntityViewMappedField\"><Name>MakeName</Name>"
            + $"<DataField>Name</DataField><DataSource>{extraFieldDataSource}</DataSource></AxDataEntityViewField>";
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + $"<Name>{name}</Name><SourceCode>{decl}<Methods /></SourceCode>"
            + (dataManagementEnabled && staging is not null ? "<DataManagementEnabled>Yes</DataManagementEnabled>" : "")
            + (staging is null ? "" : $"<DataManagementStagingTable>{staging}</DataManagementStagingTable>")
            + (entityReadOnly ? "<IsReadOnly>Yes</IsReadOnly>" : "")
            + "<Fields>"
            + "<AxDataEntityViewField xmlns=\"\" i:type=\"AxDataEntityViewMappedField\"><Name>VehicleId</Name>"
            + "<DataField>VehicleId</DataField><DataSource>FleetVehicle</DataSource></AxDataEntityViewField>"
            + $"<AxDataEntityViewField xmlns=\"\" i:type=\"AxDataEntityViewMappedField\"><Name>ModelName</Name>{childEdit}"
            + "<DataField>Name</DataField><DataSource>FleetVehicleModel</DataSource></AxDataEntityViewField>"
            + extra
            + "</Fields>"
            + "<ViewMetadata><Name>Metadata</Name>"
            + (queryDeclaration
                ? "<SourceCode><Methods><Method><Name>classDeclaration</Name><Source><![CDATA[\n[Query]\npublic class Metadata extends QueryRun\n{\n}\n]]></Source></Method></Methods></SourceCode>"
                : "")
            + "<DataSources><AxQuerySimpleRootDataSource><Name>FleetVehicle</Name>"
            + $"<DynamicFields>Yes</DynamicFields><Table>FleetVehicle</Table><DataSources>{child}</DataSources>"
            + "<DerivedDataSources /><Fields /><Ranges /><GroupBy /><Having /><OrderBy /></AxQuerySimpleRootDataSource>"
            + "</DataSources></ViewMetadata></AxDataEntityView>";
    }
}
