using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate table-relation</c> derives relations the way Visual Studio migrates an EDT
/// relation: the reference from the EDT or an EDT it extends, the related field from the table
/// reference (else RecId, else the related table's key), and nothing for a field that needs none.
/// </summary>
public class TableRelationDerivationTests
{
    private static TableDetails Table(string name, IReadOnlyList<TableFieldInfo> fields, IReadOnlyList<TableIndexInfo>? indexes = null)
        => new(new TableInfo(1, name, "ConFleet", null, null), fields, [], [], indexes ?? [], []);

    private static TableFieldInfo Field(string name, string edt) => new(name, "ExtendedDataType", edt, null, false);

    private static readonly Dictionary<string, EdtInfo> Edts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RefRecId"] = new("RefRecId", "Foundation", null, "Int64", null, null),
        ["HcmWorkerRecId"] = new("HcmWorkerRecId", "Foundation", "RefRecId", "Int64", null, null, ReferenceTable: "HcmWorker"),
        ["HcmApprover"] = new("HcmApprover", "Foundation", "HcmWorkerRecId", "Int64", null, null, ReferenceTable: "HcmWorker"),
        ["VendAccount"] = new("VendAccount", "Foundation", "CustVendAC", "String", null, 20, ReferenceTable: "VendTable", ReferenceField: "AccountNum"),
        ["ConVendAccount"] = new("ConVendAccount", "ConFleet", "VendAccount", "String", null, null),
        ["ConGroup"] = new("ConGroup", "ConFleet", null, "String", null, 10, ReferenceTable: "ConGroupTable"),
        ["ConNoRef"] = new("ConNoRef", "ConFleet", "SysGroup", "String", null, 10),
        ["ConBadRef"] = new("ConBadRef", "ConFleet", null, "String", null, 10, ReferenceTable: "ConGroupTable", ReferenceField: "Missing"),
    };

    private static readonly Dictionary<string, TableDetails> Tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VendTable"] = Table("VendTable", [new TableFieldInfo("AccountNum", "String", "VendAccount", null, true)],
            [new TableIndexInfo("AccountIdx", false, true, "AccountNum")]),
        ["HcmWorker"] = Table("HcmWorker", [new TableFieldInfo("PersonnelNumber", "String", null, null, true)]),
        ["ConGroupTable"] = Table("ConGroupTable", [new TableFieldInfo("GroupId", "String", "ConGroup", null, true)],
            [new TableIndexInfo("GroupIdx", false, true, "GroupId")]),
    };

    private static IReadOnlyList<TableRelationInfo> Derive(
        TableDetails table, out List<string> skipped, out List<TableRelationInfo> existing,
        IReadOnlyList<string>? fields = null, IReadOnlyList<ExistingRelation>? current = null, IReadOnlySet<string>? ignored = null)
        => TableAugmentScaffolder.DeriveRelations(table, n => Edts.GetValueOrDefault(n), fields, out skipped, out existing,
            n => Tables.GetValueOrDefault(n), current, ignored);

    [Fact]
    public void A_reference_inherited_from_a_parent_edt_is_derived_with_the_field_edt_as_SourceEDT()
    {
        var rel = Assert.Single(Derive(Table("ConParams", [Field("Vendor", "ConVendAccount")]), out _, out _));

        Assert.Equal("VendTable", rel.RelatedTable);
        Assert.Equal("AccountNum", rel.RelatedField);
        Assert.Equal("ConVendAccount", rel.Edt);
        Assert.Equal("VendTable", rel.RelationName);
        Assert.Equal("AccountIdx", rel.Index);
    }

    [Fact]
    public void A_RecId_based_edt_relates_on_RecId_with_the_RecId_index()
    {
        var rel = Assert.Single(Derive(Table("ConParams", [Field("Approver", "HcmApprover")]), out _, out _));

        Assert.Equal("HcmWorker", rel.RelatedTable);
        Assert.Equal("RecId", rel.RelatedField);
        Assert.Equal("RecId", rel.Index);
    }

    [Fact]
    public void An_edt_naming_only_a_table_relates_on_that_table_s_one_field_key()
    {
        var rel = Assert.Single(Derive(Table("ConParams", [Field("Group", "ConGroup")]), out _, out _));

        Assert.Equal("GroupId", rel.RelatedField);
        Assert.Equal("GroupIdx", rel.Index);
    }

    [Fact]
    public void A_second_relation_to_the_same_table_is_numbered()
    {
        var relations = Derive(Table("ConParams", [Field("Vendor", "ConVendAccount"), Field("Broker", "VendAccount")]), out _, out _,
            current: [new ExistingRelation("VendTable", "VendTable", ["Other"])]);

        Assert.Equal(["VendTable1", "VendTable2"], relations.Select(r => r.RelationName));
    }

    [Fact]
    public void A_related_field_the_related_table_lacks_is_reported_not_written()
    {
        var relations = Derive(Table("ConParams", [Field("Group", "ConBadRef")]), out var skipped, out _);

        Assert.Empty(relations);
        Assert.Contains(skipped, s => s.Contains("'ConGroupTable' has no field 'Missing'") && s.Contains("add-relation"));
    }

    [Fact]
    public void Fields_that_need_no_relation_are_skipped_with_the_reason_when_asked_for()
    {
        var table = Table("ConGroupTable", [Field("GroupId", "ConGroup"), Field("Code", "ConNoRef"), Field("Vendor", "VendAccount")]);

        var relations = Derive(table, out var skipped, out _, fields: ["GroupId", "Code", "Vendor"],
            ignored: new HashSet<string>(["Vendor"], StringComparer.OrdinalIgnoreCase));

        Assert.Empty(relations);
        Assert.Contains(skipped, s => s.StartsWith("GroupId") && s.Contains("own GroupId"));
        Assert.Contains(skipped, s => s.StartsWith("Code") && s.Contains("no reference table") && s.Contains("add-relation"));
        Assert.Contains(skipped, s => s.StartsWith("Vendor") && s.Contains("IgnoreEDTRelation=Yes"));
    }

    [Fact]
    public void A_field_with_a_relation_to_the_table_already_is_reported_as_existing_preferring_a_marked_one()
    {
        var relations = Derive(Table("ConParams", [Field("Vendor", "ConVendAccount")]), out _, out var existing,
            current:
            [
                new ExistingRelation("VendorOld", "VendTable", ["Vendor"]),
                new ExistingRelation("VendorMarked", "VendTable", ["Vendor"], EdtRelation: true),
            ]);

        Assert.Empty(relations);
        var found = Assert.Single(existing);
        Assert.Equal("VendorMarked", found.RelationName);
        Assert.Equal("ConVendAccount", found.Edt);
    }
}
