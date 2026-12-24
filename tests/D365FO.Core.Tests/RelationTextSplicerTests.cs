using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="RelationTextSplicer"/> changes a table's relations as text: only the new lines
/// differ, in the file's own indentation and line endings.
/// </summary>
public class RelationTextSplicerTests
{
    private const string Nl = "\r\n";

    private static string Table(string relations) => string.Join(Nl,
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
        "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">",
        "\t<Name>ConParams</Name>",
        "\t<SourceCode>",
        "\t\t<Declaration><![CDATA[",
        "public class ConParams extends common",
        "{",
        "}",
        "]]></Declaration>",
        "\t</SourceCode>",
        "\t<Fields>",
        "\t\t<AxTableField xmlns=\"\"",
        "\t\t\ti:type=\"AxTableFieldString\">",
        "\t\t\t<Name>Vendor</Name>",
        "\t\t\t<ExtendedDataType>ConVendAccount</ExtendedDataType>",
        "\t\t\t<IgnoreEDTRelation>Yes</IgnoreEDTRelation>",
        "\t\t</AxTableField>",
        "\t</Fields>",
        relations,
        "\t<StateMachines />",
        "</AxTable>") + Nl;

    private static readonly string OldRelation = string.Join(Nl,
        "\t<Relations>",
        "\t\t<AxTableRelation>",
        "\t\t\t<Name>Vendor</Name>",
        "\t\t\t<Cardinality>ZeroMore</Cardinality>",
        "\t\t\t<RelatedTable>VendTable</RelatedTable>",
        "\t\t\t<Constraints>",
        "\t\t\t\t<AxTableRelationConstraint xmlns=\"\"",
        "\t\t\t\t\ti:type=\"AxTableRelationConstraintField\">",
        "\t\t\t\t\t<Name>Vendor</Name>",
        "\t\t\t\t\t<Field>Vendor</Field>",
        "\t\t\t\t\t<RelatedField>AccountNum</RelatedField>",
        "\t\t\t\t</AxTableRelationConstraint>",
        "\t\t\t</Constraints>",
        "\t\t</AxTableRelation>",
        "\t</Relations>");

    private static readonly TableRelationInfo Approver = new("Approver", "HcmApprover", "HcmWorker", "RecId", "HcmWorker", "RecId");

    /// <summary>The lines of <paramref name="after"/> that <paramref name="before"/> does not have, in order.</summary>
    private static List<string> Added(string before, string after)
    {
        var a = before.Split(Nl).ToList();
        var b = after.Split(Nl).ToList();
        // Every original line is still there, in order: only insertions.
        var i = 0;
        var added = new List<string>();
        foreach (var line in b)
        {
            if (i < a.Count && line == a[i]) i++;
            else added.Add(line);
        }
        Assert.Equal(a.Count, i);
        return added;
    }

    [Fact]
    public void Add_inserts_the_relation_before_the_closing_tag_and_changes_nothing_else()
    {
        var before = Table(OldRelation);

        var after = RelationTextSplicer.Add(before, [Approver]);

        var added = Added(before, after);
        Assert.Equal("\t\t<AxTableRelation xmlns=\"\"", added[0]);
        Assert.Equal("\t\t\ti:type=\"AxTableRelationForeignKey\">", added[1]);
        Assert.Contains("\t\t\t<EDTRelation>Yes</EDTRelation>", added);
        Assert.Contains("\t\t\t\t\t<SourceEDT>HcmApprover</SourceEDT>", added);
        Assert.Contains("\t\t\t<Index>RecId</Index>", added);
        Assert.Equal("\t\t</AxTableRelation>", added[^1]);
        Assert.DoesNotContain("\n", after.Replace(Nl, ""));   // CRLF throughout
        Assert.Equal(2, XDocument.Parse(after).Root!.Element("Relations")!.Elements().Count());
    }

    [Fact]
    public void Add_opens_an_empty_Relations_element()
    {
        var before = Table("\t<Relations />");

        var after = RelationTextSplicer.Add(before, [Approver]);

        Assert.Contains($"\t<Relations>{Nl}\t\t<AxTableRelation xmlns=\"\"", after);
        Assert.Contains($"\t\t</AxTableRelation>{Nl}\t</Relations>{Nl}\t<StateMachines />", after);
        Assert.Single(XDocument.Parse(after).Root!.Element("Relations")!.Elements());
    }

    [Fact]
    public void Migrate_marks_the_relation_and_its_constraint_and_is_idempotent()
    {
        var before = Table(OldRelation);
        var rel = new TableRelationInfo("Vendor", "ConVendAccount", "VendTable", "AccountNum", "Vendor");

        var after = RelationTextSplicer.Migrate(before, [rel], out var migrated);

        Assert.Equal(["Vendor"], migrated);
        Assert.Equal(["\t\t\t<EDTRelation>Yes</EDTRelation>", "\t\t\t\t\t<SourceEDT>ConVendAccount</SourceEDT>"], Added(before, after));
        // Contract order: EDTRelation before RelatedTable, SourceEDT before Field.
        Assert.True(after.IndexOf("<EDTRelation>", StringComparison.Ordinal) < after.IndexOf("<RelatedTable>", StringComparison.Ordinal));
        Assert.True(after.IndexOf("<SourceEDT>", StringComparison.Ordinal) < after.IndexOf("<Field>Vendor", StringComparison.Ordinal));

        Assert.Equal(after, RelationTextSplicer.Migrate(after, [rel], out var again));
        Assert.Empty(again);
    }

    // A shipped relation often has OnDelete or IsSystemGenerated before RelatedTable, and 159 migrated
    // ones carry more than one field. Out of contract order the writer re-serialises the whole file.
    [Fact]
    public void Migrate_marks_a_relation_on_two_fields_once_and_in_contract_order()
    {
        var before = Table(OldRelation
            .Replace("\t\t\t<RelatedTable>", "\t\t\t<OnDelete>Restricted</OnDelete>" + Nl + "\t\t\t<RelatedTable>", StringComparison.Ordinal)
            .Replace("\t\t\t</Constraints>", string.Join(Nl,
                "\t\t\t\t<AxTableRelationConstraint xmlns=\"\"",
                "\t\t\t\t\ti:type=\"AxTableRelationConstraintField\">",
                "\t\t\t\t\t<Name>Company</Name>",
                "\t\t\t\t\t<Field>Company</Field>",
                "\t\t\t\t\t<RelatedField>Company</RelatedField>",
                "\t\t\t\t</AxTableRelationConstraint>",
                "\t\t\t</Constraints>"), StringComparison.Ordinal));

        var after = RelationTextSplicer.Migrate(before,
        [
            new TableRelationInfo("Vendor", "ConVendAccount", "VendTable", "AccountNum", "Vendor"),
            new TableRelationInfo("Company", "ConCompany", "VendTable", "Company", "Vendor"),
        ], out var migrated);

        Assert.Equal(["Vendor"], migrated);
        Assert.Equal(
            ["\t\t\t<EDTRelation>Yes</EDTRelation>", "\t\t\t\t\t<SourceEDT>ConVendAccount</SourceEDT>", "\t\t\t\t\t<SourceEDT>ConCompany</SourceEDT>"],
            Added(before, after));
        Assert.Equal(after, ScaffoldFileWriter.CanonicalizeIfNeeded(after));
    }

    [Fact]
    public void Migrate_turns_an_explicit_No_into_Yes()
    {
        var before = Table(OldRelation.Replace("\t\t\t<RelatedTable>",
            "\t\t\t<EDTRelation>No</EDTRelation>" + Nl + "\t\t\t<RelatedTable>", StringComparison.Ordinal));

        var after = RelationTextSplicer.Migrate(before,
            [new TableRelationInfo("Vendor", "ConVendAccount", "VendTable", "AccountNum", "Vendor")], out _);

        Assert.Equal("Yes", Assert.Single(XDocument.Parse(after).Descendants("EDTRelation")).Value);
    }

    [Fact]
    public void A_file_with_mixed_line_endings_is_refused()
        => Assert.Throws<InvalidOperationException>(() => RelationTextSplicer.Add(
            Table(OldRelation).Replace("{" + Nl, "{\n", StringComparison.Ordinal), [Approver]));

    [Fact]
    public void Read_returns_relations_with_their_fields_and_FieldsIgnoringEdtRelation_reads_the_flag()
    {
        var xml = Table(OldRelation);

        var rel = Assert.Single(RelationTextSplicer.Read(xml));
        Assert.Equal(("Vendor", "VendTable", false), (rel.Name, rel.RelatedTable, rel.EdtRelation));
        Assert.Equal(["Vendor"], rel.Fields);
        Assert.Equal(["Vendor"], RelationTextSplicer.FieldsIgnoringEdtRelation(xml));
    }

    [Fact]
    public void A_document_that_is_not_a_table_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => RelationTextSplicer.Add("<AxClass><Name>X</Name></AxClass>", [Approver]));
    }
}
