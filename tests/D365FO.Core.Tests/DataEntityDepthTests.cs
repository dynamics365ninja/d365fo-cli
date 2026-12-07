using System.Xml.Linq;
using D365FO.Core.Metadata;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Issue #162, data-entity half: relations, computed columns, and the DMF staging table that
/// <c>DataManagementEnabled=Yes</c> promises and nothing used to generate.
/// </summary>
public class DataEntityDepthTests
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static IReadOnlyList<XppViolation> Shape(XDocument doc)
    {
        var v = new List<XppViolation>();
        var xml = doc.ToString(SaveOptions.DisableFormatting);
        ObjectShapeRules.Check(xml, v);
        ContractShapeRules.Check(xml, v);
        return v;
    }

    private static XDocument Entity(
        IEnumerable<EntityRelationSpec>? relations = null,
        IEnumerable<EntityComputedFieldSpec>? computed = null)
        => XppScaffolder.DataEntity(
            "ConVehicleEntity", "FmVehicle",
            fields: [new EntityFieldSpec("VehicleId", "VehicleId", true)],
            keyFields: ["VehicleId"],
            relations: relations,
            computedFields: computed);

    [Fact]
    public void An_entity_carries_its_class_declaration_right_after_Name()
    {
        var root = Entity().Root!;

        Assert.Equal("SourceCode", root.Elements().ElementAt(1).Name.LocalName);
        Assert.Equal("public class ConVehicleEntity extends common\n{\n}\n",
            root.Element("SourceCode")!.Element("Declaration")!.Value);
    }

    // ── relations ────────────────────────────────────────────────────────────

    [Fact]
    public void A_relation_joins_two_entities_on_a_field_pair()
    {
        var doc = Entity(relations: [
            new EntityRelationSpec(
                "Customer", "CustCustomerV3Entity",
                [new EntityRelationConstraintSpec("CustomerAccount", "CustomerAccount")],
                Cardinality: "ZeroOne",
                RelationshipType: "Association"),
        ]);

        var relation = Assert.Single(doc.Root!.Element("Relations")!.Elements());
        Assert.Equal("AxDataEntityViewRelation", relation.Name.LocalName);
        Assert.Equal("Customer", relation.Element("Name")!.Value);
        Assert.Equal("CustCustomerV3Entity", relation.Element("RelatedDataEntity")!.Value);
        Assert.Equal("ZeroOne", relation.Element("Cardinality")!.Value);
        Assert.Equal("Association", relation.Element("RelationshipType")!.Value);

        var constraint = Assert.Single(relation.Element("Constraints")!.Elements());
        Assert.Equal("AxDataEntityViewRelationConstraint", constraint.Name.LocalName);
        Assert.Equal("AxDataEntityViewRelationConstraintField", constraint.Attribute(Xsi + "type")!.Value);
        Assert.Equal("CustomerAccount", constraint.Element("Field")!.Value);
        Assert.Equal("CustomerAccount", constraint.Element("RelatedField")!.Value);

        Assert.Empty(Shape(doc));
    }

    [Fact]
    public void A_constraint_without_its_discriminator_would_lose_both_fields()
    {
        // The reason the i:type above is not decoration: the base constraint declares Name and
        // Tags only, so an unpinned constraint reads back joining on nothing.
        var baseContract = MetadataContracts.Find("AxDataEntityViewRelationConstraint")!;
        Assert.False(MetadataContracts.AcceptsMember(baseContract, "Field"));
        Assert.False(MetadataContracts.AcceptsMember(baseContract, "RelatedField"));

        var fieldContract = MetadataContracts.Find("AxDataEntityViewRelationConstraintField")!;
        Assert.True(MetadataContracts.AcceptsMember(fieldContract, "Field"));
        Assert.True(MetadataContracts.AcceptsMember(fieldContract, "RelatedField"));
    }

    [Fact]
    public void An_entity_with_no_relations_emits_no_collection()
    {
        Assert.Null(Entity().Root!.Element("Relations"));
    }

    // ── computed columns ─────────────────────────────────────────────────────

    [Fact]
    public void A_computed_field_is_an_unmapped_field_bound_to_a_method()
    {
        var doc = Entity(computed: [
            new EntityComputedFieldSpec("VehicleDisplayName", "computeVehicleDisplayName", "Name"),
        ]);

        var computed = doc.Root!.Element("Fields")!.Elements()
            .Single(f => f.Element("Name")!.Value == "VehicleDisplayName");

        Assert.Equal("AxDataEntityViewUnmappedField", computed.Attribute(Xsi + "type")!.Value);
        Assert.Equal("computeVehicleDisplayName", computed.Element("ComputedFieldMethod")!.Value);
        Assert.Equal("Name", computed.Element("ExtendedDataType")!.Value);
        Assert.Equal("Yes", computed.Element("IsComputedField")!.Value);

        // And the mapped field beside it is untouched.
        var mapped = doc.Root.Element("Fields")!.Elements()
            .Single(f => f.Element("Name")!.Value == "VehicleId");
        Assert.Equal("AxDataEntityViewMappedField", mapped.Attribute(Xsi + "type")!.Value);

        Assert.Empty(Shape(doc));
    }

    [Fact]
    public void The_mapped_field_type_has_no_computed_members_at_all()
    {
        // Which is why the computed field has to be the unmapped subtype rather than a mapped
        // field with extra elements: on AxDataEntityViewMappedField those members do not exist.
        var mapped = MetadataContracts.Find("AxDataEntityViewMappedField")!;
        Assert.False(MetadataContracts.AcceptsMember(mapped, "ComputedFieldMethod"));
        Assert.False(MetadataContracts.AcceptsMember(mapped, "IsComputedField"));
    }

    // ── staging table ────────────────────────────────────────────────────────

    [Fact]
    public void The_staging_table_carries_the_entity_fields_and_the_DMF_bookkeeping_columns()
    {
        var doc = XppScaffolder.EntityStagingTable(
            "ConVehicleEntityStaging",
            [new EntityFieldSpec("VehicleId", "VehicleId", true), new EntityFieldSpec("Plate", null, false)]);

        Assert.Equal("AxTable", doc.Root!.Name.LocalName);

        var names = doc.Root.Element("Fields")!.Elements()
            .Select(f => f.Element("Name")!.Value).ToArray();

        Assert.Contains("VehicleId", names);
        Assert.Contains("Plate", names);
        foreach (var required in new[] { "DefinitionGroup", "ExecutionId", "IsSelected", "TransferStatus" })
            Assert.Contains(required, names);

        Assert.Empty(Shape(doc));
    }

    [Fact]
    public void The_staging_table_types_its_framework_columns_the_way_the_DMF_expects()
    {
        // Ground-truthed against 398 of 400 shipped *Staging tables sampled from
        // PackagesLocalDirectory on a real AOS.
        var doc = XppScaffolder.EntityStagingTable("ConVehicleEntityStaging", []);
        var fields = doc.Root!.Element("Fields")!.Elements()
            .ToDictionary(f => f.Element("Name")!.Value);

        Assert.Equal("DMFDefinitionGroupName", fields["DefinitionGroup"].Element("ExtendedDataType")!.Value);
        Assert.Equal("AxTableFieldString", fields["DefinitionGroup"].Attribute(Xsi + "type")!.Value);
        Assert.Equal("DMFExecutionId", fields["ExecutionId"].Element("ExtendedDataType")!.Value);

        // DMFIsSelected is an EDT over NoYes; DMFTransferStatus is a base enum. There is no enum
        // called DMFIsSelected, so naming it as one does not compile.
        Assert.Equal("AxTableFieldEnum", fields["IsSelected"].Attribute(Xsi + "type")!.Value);
        Assert.Equal("DMFIsSelected", fields["IsSelected"].Element("ExtendedDataType")!.Value);
        Assert.Equal("NoYes", fields["IsSelected"].Element("EnumType")!.Value);
        Assert.Equal("AxTableFieldEnum", fields["TransferStatus"].Attribute(Xsi + "type")!.Value);
        Assert.Equal("DMFTransferStatus", fields["TransferStatus"].Element("EnumType")!.Value);
        Assert.Null(fields["TransferStatus"].Element("ExtendedDataType"));
    }

    /// <summary>
    /// VS reported BPErrorTablePrimaryKeyNotMandatory and BPErrorTablePrimaryKeyEditable on the
    /// generated staging table (VM round 5): the wizard's run key is mandatory and read-only.
    /// </summary>
    [Fact]
    public void The_staging_run_key_is_mandatory_and_read_only()
    {
        var root = XppScaffolder.EntityStagingTable("ConVehicleEntityStaging", []).Root!;
        var fields = root.Element("Fields")!.Elements().ToDictionary(f => f.Element("Name")!.Value);

        foreach (var key in new[] { "DefinitionGroup", "ExecutionId" })
        {
            Assert.Equal("Yes", fields[key].Element("Mandatory")?.Value);
            Assert.Equal("No", fields[key].Element("AllowEdit")?.Value);
        }
        Assert.Empty(Shape(root.Document!));
    }

    /// <summary>
    /// The wizard titles the staging table with the entity fields that map the root table's own
    /// TitleField1/2 (VM survey: 89% of FAB, 68% of ApplicationSuite entities), and leaves it
    /// untitled when they are not mapped (BPErrorTableTitleField1NotDeclared otherwise).
    /// </summary>
    [Theory]
    [InlineData("VehicleId", "Registered", "VehicleId", "RegisteredOn")]   // RegisteredOn maps the root's Registered
    [InlineData("VehicleId", "NotMapped", "VehicleId", null)]
    [InlineData("NotMapped", "VehicleId", null, null)]                    // no TitleField2 without a TitleField1
    [InlineData(null, null, null, null)]
    public void The_staging_table_is_titled_by_the_root_table_s_title_fields(string? root1, string? root2, string? title1, string? title2)
    {
        var root = XppScaffolder.EntityStagingTable("ConVehicleEntityStaging",
            [new EntityFieldSpec("VehicleId", "VehicleId", true), new EntityFieldSpec("RegisteredOn", "Registered", false)],
            rootTitleFields: [root1, root2]).Root!;

        Assert.Equal(title1, root.Element("TitleField1")?.Value);
        Assert.Equal(title2, root.Element("TitleField2")?.Value);
    }

    private static readonly Dictionary<string, StagingColumnType> VehicleColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VehicleId"] = new("String", "ConVehicleId", null),
        ["Mileage"] = new("Real", "Qty", null),
        ["Kind"] = new("Enum", null, "ConVehicleKind"),
        ["Registered"] = new("Date", null, null),
    };

    private static XDocument TypedStagingTable()
        => XppScaffolder.EntityStagingTable(
            "ConVehicleEntityStaging",
            [
                new EntityFieldSpec("Mileage", "Mileage", false), new EntityFieldSpec("VehicleId", "VehicleId", true),
                new EntityFieldSpec("Kind", null, false), new EntityFieldSpec("RegisteredOn", "Registered", false),
                new EntityFieldSpec("Unknown", "NoSuchColumn", false),
            ],
            entityName: "ConVehicleEntity", keyFields: ["VehicleId"],
            columnType: f => VehicleColumns.GetValueOrDefault(f.DataField ?? f.Name));

    [Fact]
    public void A_staging_column_is_typed_like_the_column_it_stages()
    {
        var fields = TypedStagingTable().Root!.Element("Fields")!.Elements()
            .ToDictionary(f => f.Element("Name")!.Value);

        Assert.Equal("AxTableFieldReal", fields["Mileage"].Attribute(Xsi + "type")!.Value);
        Assert.Equal("Qty", fields["Mileage"].Element("ExtendedDataType")!.Value);
        Assert.Equal("AxTableFieldEnum", fields["Kind"].Attribute(Xsi + "type")!.Value);
        Assert.Equal("ConVehicleKind", fields["Kind"].Element("EnumType")!.Value);
        Assert.Equal("AxTableFieldDate", fields["RegisteredOn"].Attribute(Xsi + "type")!.Value);
        // A column whose type is not known is left out, never guessed.
        Assert.DoesNotContain("Unknown", fields.Keys);
        Assert.Equal("Yes", fields["VehicleId"].Element("Mandatory")!.Value);
    }

    [Fact]
    public void The_staging_index_and_the_relation_follow_the_entity_key()
    {
        var doc = TypedStagingTable();
        var root = doc.Root!;

        Assert.Equal(
            ["DefinitionGroup", "ExecutionId", "VehicleId"],
            root.Element("Indexes")!.Descendants("DataField").Select(d => d.Value).ToArray());
        var relation = Assert.Single(root.Element("Relations")!.Elements());
        Assert.Equal("DataEntity", relation.Element("Name")!.Value);
        Assert.Equal("ConVehicleEntity", relation.Element("RelatedTable")!.Value);
        Assert.Equal("VehicleId", relation.Descendants("RelatedField").Single().Value);
        Assert.Empty(Shape(doc));
    }

    [Fact]
    public void The_staging_table_carries_the_shape_the_DMF_looks_for()
    {
        var doc = XppScaffolder.EntityStagingTable(
            "ConVehicleEntityStaging", [new EntityFieldSpec("VehicleId", "VehicleId", true)]);
        var root = doc.Root!;

        Assert.Equal("Staging", root.Element("TableGroup")!.Value);
        Assert.Equal("No", root.Element("SaveDataPerCompany")!.Value);
        Assert.Equal("StagingIdx", root.Element("PrimaryIndex")!.Value);
        Assert.Equal("StagingIdx", root.Element("ReplacementKey")!.Value);

        var index = Assert.Single(root.Element("Indexes")!.Elements());
        Assert.Equal("StagingIdx", index.Element("Name")!.Value);
        Assert.Equal("Yes", index.Element("AlternateKey")!.Value);

        // The run comes before the entity's own key: a staging row is unique within a run.
        Assert.Equal(
            new[] { "DefinitionGroup", "ExecutionId", "VehicleId" },
            index.Element("Fields")!.Elements().Select(f => f.Element("DataField")!.Value).ToArray());

        Assert.Empty(Shape(doc));
    }

    [Fact]
    public void The_staging_table_refuses_an_empty_name()
    {
        Assert.Throws<ArgumentException>(() => XppScaffolder.EntityStagingTable("  "));
    }

    [Fact]
    public void The_entity_and_its_staging_table_agree_on_the_name()
    {
        var entity = XppScaffolder.DataEntity(
            "ConVehicleEntity", "FmVehicle",
            fields: [new EntityFieldSpec("VehicleId", "VehicleId", true)],
            keyFields: ["VehicleId"],
            dataManagementEnabled: true);

        var declared = entity.Root!.Element("DataManagementStagingTable")!.Value;
        Assert.Equal("ConVehicleEntityStaging", declared);

        var staging = XppScaffolder.EntityStagingTable(declared);
        Assert.Equal(declared, staging.Root!.Element("Name")!.Value);
    }
}
