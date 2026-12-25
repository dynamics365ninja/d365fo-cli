using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate aggregate-measurement</c> and <c>generate aggregate-dimension</c>: the shapes are
/// the ones FleetManagement ships (<c>FMAggregateMeasurements</c>, <c>FMChargeType</c>).
/// </summary>
public class AggregateScaffolderTests
{
    private static readonly XNamespace V2 = "Microsoft.Dynamics.AX.Metadata.V2";

    private static XElement Written(XDocument doc)
    {
        ContractNamespaceApplier.Apply(doc);
        ContractOrderCanonicalizer.Apply(doc);
        return XDocument.Parse(doc.ToString()).Root!;
    }

    [Fact]
    public void An_aggregate_dimension_has_the_shipped_shape()
    {
        var root = Written(AggregateScaffolder.AggregateDimension("ConFmChargeType", "FMChargeType",
            [AggregateScaffolder.ParseAttribute("ChargeType"), AggregateScaffolder.ParseAttribute("ChargeDescription:Description")],
            "@FLM162"));

        Assert.Equal(V2 + "AxAggregateDimension", root.Name);
        Assert.Equal(["Name", "Label", "Table", "Attributes", "Hierarchies"], root.Elements().Select(e => e.Name.LocalName));
        var attributes = root.Element(V2 + "Attributes")!.Elements().ToList();
        Assert.All(attributes, a => Assert.Equal("", a.Name.NamespaceName));
        Assert.Equal("Key", attributes[0].Element("Usage")!.Value);
        Assert.Null(attributes[1].Element("Usage"));
        Assert.Equal("Description", attributes[1].Element("NameField")!.Value);
        Assert.Equal("Description", attributes[1].Element("ValueField")!.Value);
        Assert.Equal("Description", attributes[1].Element("KeyFields")!.Element("AxDimensionFieldReference")!.Element("DimensionField")!.Value);
        Assert.Equal(["Name", "NameField", "Usage", "ValueField", "KeyFields"], attributes[0].Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void The_marked_attribute_is_the_key_and_only_one_may_be()
    {
        var root = Written(AggregateScaffolder.AggregateDimension("ConFmCustomer", "FMCustomerExtendedView",
            [AggregateScaffolder.ParseAttribute("CustomerCity:City"), AggregateScaffolder.ParseAttribute("CustomerID:CustomerAccountNo:key")]));
        var attributes = root.Element(V2 + "Attributes")!.Elements().ToList();
        Assert.Null(attributes[0].Element("Usage"));
        Assert.Equal("Key", attributes[1].Element("Usage")!.Value);

        Assert.Throws<ArgumentException>(() => AggregateScaffolder.AggregateDimension("ConFmCustomer", "FMCustomerExtendedView",
            [AggregateScaffolder.ParseAttribute("A:City:key"), AggregateScaffolder.ParseAttribute("B:State:key")]));
    }

    [Fact]
    public void An_aggregate_measurement_has_the_shipped_shape()
    {
        var root = Written(AggregateScaffolder.AggregateMeasurement("ConFmMeasurements",
            [AggregateScaffolder.ParseMeasureGroup("FmCharges:FMRentalChargeExtendedView")],
            [AggregateScaffolder.ParseMeasure("FmCharges:NoRentals:RentalId"), AggregateScaffolder.ParseMeasure("FmCharges:TotalRevenue:ExtendedAmount:sum")],
            [AggregateScaffolder.ParseDimension("FmCharges:TransationDate:Date_:DateKey:Date=TranDate")]));

        Assert.Equal(V2 + "AxAggregateMeasurement", root.Name);
        var group = root.Element(V2 + "MeasureGroups")!.Element("AxMeasureGroup")!;
        Assert.Equal(["Name", "Table", "Attributes", "CalculatedMeasures", "Dimensions", "Measures"], group.Elements().Select(e => e.Name.LocalName));

        var measures = group.Element("Measures")!.Elements("AxMeasure").ToList();
        Assert.Null(measures[0].Element("DefaultAggregate"));
        Assert.Equal("Sum", measures[1].Element("DefaultAggregate")!.Value);

        var dimension = group.Element("Dimensions")!.Element("AxDimension")!;
        Assert.Equal("Date_", dimension.Element("DimensionName")!.Value);
        Assert.Equal("No", dimension.Element("UseTableRelations")!.Value);
        var relation = dimension.Element("DimensionRelations")!.Element("AxDimensionRelation")!;
        Assert.Equal("DateKey", relation.Element("DimensionAttribute")!.Value);
        var constraint = relation.Element("Constraints")!.Element("AxDimensionRelationConstraint")!;
        Assert.Equal("Date", constraint.Element("Field")!.Value);
        Assert.Equal("TranDate", constraint.Element("RelatedField")!.Value);
    }

    [Fact]
    public void Every_measure_and_dimension_belongs_to_a_group_that_has_a_measure()
    {
        var group = AggregateScaffolder.ParseMeasureGroup("FmCharges:FMRentalChargeExtendedView");
        Assert.Throws<ArgumentException>(() => AggregateScaffolder.AggregateMeasurement("ConFm", [group], [], []));
        Assert.Throws<ArgumentException>(() => AggregateScaffolder.AggregateMeasurement("ConFm", [group],
            [AggregateScaffolder.ParseMeasure("Other:NoRentals:RentalId")], []));
        Assert.Throws<ArgumentException>(() => AggregateScaffolder.AggregateMeasurement("ConFm", [group],
            [AggregateScaffolder.ParseMeasure("FmCharges:NoRentals:RentalId")],
            [AggregateScaffolder.ParseDimension("Other:ChargeType:FMChargeType:ChargeType:ChargeType=ChargeType")]));
    }

    [Theory]
    [InlineData("FmCharges:NoRentals")]
    [InlineData("FmCharges:NoRentals:RentalId:Total")]
    public void Malformed_measures_are_refused(string raw)
    {
        Assert.Throws<ArgumentException>(() => AggregateScaffolder.ParseMeasure(raw));
    }

    [Theory]
    [InlineData("FmCharges:ChargeType:FMChargeType:ChargeType")]
    [InlineData("FmCharges:ChargeType:FMChargeType:ChargeType:ChargeType")]
    public void Malformed_dimensions_are_refused(string raw)
    {
        Assert.Throws<ArgumentException>(() => AggregateScaffolder.ParseDimension(raw));
    }
}
