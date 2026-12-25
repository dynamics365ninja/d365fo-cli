using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate license-code</c> and <c>generate macro-dictionary</c>: the shapes are the shipped
/// ones (<c>LogisticsBasic</c>, <c>LimitedDevices</c>, <c>ApplicationFoundationFlights</c>).
/// </summary>
public class LicenseAndMacroScaffolderTests
{
    private static XElement Written(XDocument doc)
    {
        ContractNamespaceApplier.Apply(doc);
        ContractOrderCanonicalizer.Apply(doc);
        return XDocument.Parse(doc.ToString()).Root!;
    }

    [Fact]
    public void A_license_code_writes_only_what_differs_from_the_defaults()
    {
        var root = Written(LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec(
            "ConFmLicense", "@SYS344998", PublicKey: "105", Group: "access", Package: "businessvalue", Type: "number")));

        Assert.Equal("AxLicenseCode", root.Name.LocalName);
        Assert.Equal(["Name", "Group", "Label", "Package", "PublicKey", "Type"], root.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("Access", root.Element("Group")!.Value);
        Assert.Equal("BusinessValue", root.Element("Package")!.Value);
        Assert.Equal("Number", root.Element("Type")!.Value);

        var defaults = Written(LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec(
            "ConFmLicense", Certificate: "ConFmCert", Group: "System", Package: "AdditionalModules", Type: "Boolean")));
        Assert.Equal(["Name", "Certificate"], defaults.Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void Prerequisites_fill_the_numbered_members_in_order()
    {
        var root = Written(LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec(
            "ConFmLicense", Certificate: "ConFmCert", Prerequisites: ["LogisticsBasic", "TradeBasic"])));
        Assert.Equal("LogisticsBasic", root.Element("Prerequisite1")!.Value);
        Assert.Equal("TradeBasic", root.Element("Prerequisite2")!.Value);
        Assert.Null(root.Element("Prerequisite3"));
    }

    [Fact]
    public void A_license_code_without_a_key_or_with_a_wrong_value_is_refused()
    {
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec("ConFmLicense")));
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec("ConFmLicense", PublicKey: "abc")));
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec("ConFmLicense", PublicKey: "1", Group: "Enterprise")));
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec("ConFmLicense", PublicKey: "1",
            Prerequisites: ["A", "B", "C", "D", "E", "F"])));
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec("ConFmLicense", PublicKey: "1",
            Prerequisites: ["confmlicense"])));
    }

    [Fact]
    public void A_macro_dictionary_holds_its_defines_in_source()
    {
        var root = Written(LicenseAndMacroScaffolder.MacroDictionary("ConFmFlights",
            [LicenseAndMacroScaffolder.ParseDefine("ConFmFleetFlight='ConFmFleetFlight'"), LicenseAndMacroScaffolder.ParseDefine("ConFmMaxVehicles = 100")]));

        Assert.Equal(["Name", "Source", "Macros"], root.Elements().Select(e => e.Name.LocalName));
        var lines = root.Element("Source")!.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["#define.ConFmFleetFlight('ConFmFleetFlight')", "#define.ConFmMaxVehicles(100)"], lines);
        Assert.Empty(root.Element("Macros")!.Elements());
        Assert.IsType<XCData>(root.Element("Source")!.FirstNode);
    }

    [Theory]
    [InlineData("NoValue")]
    [InlineData("Bad Name=1")]
    [InlineData("Empty=")]
    public void Malformed_defines_are_refused(string raw)
    {
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.ParseDefine(raw));
    }

    [Fact]
    public void A_macro_defined_twice_is_refused()
    {
        Assert.Throws<ArgumentException>(() => LicenseAndMacroScaffolder.MacroDictionary("ConFmFlights",
            [("A", "1"), ("a", "2")]));
    }
}
