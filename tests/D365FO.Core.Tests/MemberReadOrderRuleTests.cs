using D365FO.Core.Metadata;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// XML015 — a member written after one the reader reads later. The reader walks the contract
/// forward and never goes back, so the late value is dropped while the file parses, builds and
/// passes best-practice checks.
/// </summary>
/// <remarks>
/// Each "dropped" fixture here was checked against the metadata provider itself
/// (<c>d365fo validate metadata</c>, or a DataContract read of the same assembly where that
/// command cannot see the member). The rule is deliberately narrower than the reader: it names
/// only members no shipped Microsoft file writes late.
/// </remarks>
public class MemberReadOrderRuleTests
{
    private static IReadOnlyList<XppViolation> Check(string xml)
        => XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny);

    private static IEnumerable<XppViolation> Late(string xml)
        => Check(xml).Where(v => v.Rule == ContractShapeRules.RuleMemberReadTooLate);

    // Proven: validate metadata answers valid=false with
    // "OperationalDomain = Company (object has NotSpecified)".
    private const string OperationalDomainAfterCacheLookup = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>FmVehicle</Name>
        	<Label>@Fleet:Vehicle</Label>
        	<TableGroup>Main</TableGroup>
        	<CacheLookup>Found</CacheLookup>
        	<OperationalDomain>Company</OperationalDomain>
        	<DeleteActions />
        	<FieldGroups />
        	<Fields />
        	<FullTextIndexes />
        	<Indexes />
        	<Mappings />
        	<Relations />
        	<StateMachines />
        </AxTable>
        """;

    // The same table in contract order: validate metadata answers valid=true.
    private const string OperationalDomainInOrder = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>FmVehicle</Name>
        	<Label>@Fleet:Vehicle</Label>
        	<OperationalDomain>Company</OperationalDomain>
        	<TableGroup>Main</TableGroup>
        	<CacheLookup>Found</CacheLookup>
        	<DeleteActions />
        	<FieldGroups />
        	<Fields />
        	<FullTextIndexes />
        	<Indexes />
        	<Mappings />
        	<Relations />
        	<StateMachines />
        </AxTable>
        """;

    [Fact]
    public void OperationalDomain_after_CacheLookup_is_reported()
    {
        var v = Assert.Single(Late(OperationalDomainAfterCacheLookup));
        Assert.Equal("error", v.Severity);
        Assert.Equal("AxTable/OperationalDomain", v.Excerpt);
        Assert.Equal(7, v.Line);
        Assert.Contains("after <CacheLookup>", v.Fix);
        Assert.Contains("dropped on read", v.Fix);
        // The fix names the first member written ahead of it that the reader reads later.
        Assert.Contains("Move <OperationalDomain> above <TableGroup>", v.Fix);
    }

    [Fact]
    public void OperationalDomain_in_contract_order_is_silent()
        => Assert.Empty(Late(OperationalDomainInOrder));

    /// <summary>
    /// Also proven dropped: OperationalDomain after TitleField2, a member of the same class
    /// level. The reader's order is the contract's, not "properties, then the second block".
    /// </summary>
    [Fact]
    public void OperationalDomain_after_a_member_of_its_own_level_is_reported()
    {
        var xml = OperationalDomainInOrder
            .Replace("<OperationalDomain>Company</OperationalDomain>", "")
            .Replace("<TableGroup>Main</TableGroup>", "<TableGroup>Main</TableGroup><OperationalDomain>Company</OperationalDomain>");

        var v = Assert.Single(Late(xml));
        Assert.Contains("after <TableGroup>", v.Fix);
    }

    /// <summary>
    /// An empty or nil element carries no value. The provider round-trip loses nothing
    /// (validate metadata answers valid=true), so there is nothing to report.
    /// </summary>
    [Theory]
    [InlineData("<OperationalDomain />")]
    [InlineData("<OperationalDomain i:nil=\"true\" />")]
    public void A_late_member_without_a_value_is_silent(string late)
        => Assert.Empty(Late(OperationalDomainAfterCacheLookup
            .Replace("<OperationalDomain>Company</OperationalDomain>", late)));

    /// <summary>
    /// An unknown element does not move the reader (XML007 reports it). A member after it is
    /// therefore still in order.
    /// </summary>
    [Fact]
    public void An_unknown_member_does_not_move_the_reader()
    {
        var xml = """
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicle</Name>
              <Kolekce>oops</Kolekce>
              <OperationalDomain>Company</OperationalDomain>
            </AxTable>
            """;

        var found = Check(xml);
        Assert.Contains(found, v => v.Rule == ContractShapeRules.RuleUnknownMember);
        Assert.DoesNotContain(found, v => v.Rule == ContractShapeRules.RuleMemberReadTooLate);
    }

    /// <summary>
    /// Shipped tables write <c>Label</c> after <c>CacheLookup</c> (a family of pricing tables
    /// does). The provider drops it there too, but the rule names only members no shipped file
    /// writes late, so Microsoft's files stay silent.
    /// </summary>
    [Fact]
    public void A_late_member_outside_the_reported_set_is_silent()
    {
        var xml = OperationalDomainInOrder
            .Replace("<Label>@Fleet:Vehicle</Label>", "")
            .Replace("<CacheLookup>Found</CacheLookup>", "<CacheLookup>Found</CacheLookup><Label>@Fleet:Vehicle</Label>");

        Assert.Empty(Late(xml));
    }

    /// <summary>
    /// Privilege grant flags out of contract order are read in full by the provider round-trip,
    /// and a shipped privilege uses that order. Not a finding.
    /// </summary>
    [Fact]
    public void Grant_flags_out_of_order_are_silent()
    {
        var xml = """
            <AxSecurityPrivilege xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleMaintain</Name>
              <EntryPoints>
                <AxSecurityEntryPointReference>
                  <Name>FmVehicle</Name>
                  <Grant>
                    <Read>Allow</Read>
                    <Update>Allow</Update>
                    <Delete>Allow</Delete>
                  </Grant>
                  <ObjectName>FmVehicle</ObjectName>
                  <ObjectType>MenuItemDisplay</ObjectType>
                </AxSecurityEntryPointReference>
              </EntryPoints>
            </AxSecurityPrivilege>
            """;

        Assert.Empty(Late(xml));
    }

    /// <summary>
    /// The rule reads its order from the catalog. These are the positions the proven cases
    /// depend on: OperationalDomain is read before every member it was found written after.
    /// </summary>
    [Fact]
    public void Catalog_orders_the_reported_members_before_the_members_they_were_found_after()
    {
        var table = MetadataContracts.Find("AxTable")!;
        var operationalDomain = table.IndexOf("OperationalDomain");
        Assert.True(operationalDomain >= 0);

        foreach (var later in new[] { "TableGroup", "TitleField2", "CacheLookup", "TableType", "DeleteActions" })
            Assert.True(table.IndexOf(later) > operationalDomain, $"{later} should be read after OperationalDomain");

        // Every member the rule names is a member the catalog knows, on a type it knows.
        foreach (var (type, members) in ContractShapeRules.LateMembersReported)
        {
            var contract = MetadataContracts.Find(type);
            Assert.NotNull(contract);
            foreach (var member in members)
                Assert.True(contract!.IndexOf(member) >= 0, $"{type}.{member} is not in the catalog");
        }
    }
}
