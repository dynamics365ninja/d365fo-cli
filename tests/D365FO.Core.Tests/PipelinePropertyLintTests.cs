using System.Xml.Linq;
using D365FO.Core.Analysis;
using D365FO.Core.Knowledge;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --category operational-domain-property,subscriber-access-level-property</c>: the
/// OperationalDomain and SubscriberAccessLevel rules a build pipeline's newer BP extensions report
/// on tables and menu items, and an older local xppbp does not.
/// </summary>
public sealed class PipelinePropertyLintTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-pipeline-lint-{Guid.NewGuid():N}", "Fleet", "Fleet");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_model))!, recursive: true); } catch { }
    }

    private const string NoAccess = "<SubscriberAccessLevel><Correct xmlns=\"\">Deny</Correct><Create xmlns=\"\">Deny</Create><Delete xmlns=\"\">Deny</Delete><Invoke xmlns=\"\">Deny</Invoke><Read xmlns=\"\">Deny</Read><Update xmlns=\"\">Deny</Update></SubscriberAccessLevel>";
    private const string ReadAccess = "<SubscriberAccessLevel><Read xmlns=\"\">Allow</Read></SubscriberAccessLevel>";

    private static XElement Table(string props) => XElement.Parse(
        $"<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name>{props}<Fields /></AxTable>");

    private static XElement MenuItem(string root, string props) => XElement.Parse(
        $"<{root} xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicleItem</Name>{props}</{root}>");

    private static List<string> Monikers(XElement root, Func<string, bool?>? formAllLocal = null)
        => AotFileLint.PropertyFindings(root, "file", formAllLocal).Select(f => f.Moniker).ToList();

    [Fact]
    public void A_regular_table_with_both_properties_set_as_expected_is_clean()
    {
        Assert.Empty(Monikers(Table($"<OperationalDomain>Company</OperationalDomain>{ReadAccess}")));
        Assert.Empty(Monikers(Table($"<OperationalDomain>Shared</OperationalDomain><SaveDataPerCompany>No</SaveDataPerCompany>{ReadAccess}")));
    }

    [Fact]
    public void A_table_without_either_property_gets_the_pipeline_findings()
    {
        Assert.Equal(
        [
            "BPCheckTableOperationalDomainPropertyNotSpecified",
            "BPCheckTableOperationalDomainPropertyUnexpected",
            "BPCheckTableSubscriberAccessLevelPropertyNotSpecified",
            "BPCheckTableSubscriberAccessLevelPropertyUnexpected",
        ], Monikers(Table("")));
    }

    [Theory]
    [InlineData("<TableType>TempDB</TableType>", "TableType is TempDB")]
    [InlineData("<TableType>InMemory</TableType>", "TableType is InMemory")]
    [InlineData("<TableGroup>Staging</TableGroup><SaveDataPerCompany>No</SaveDataPerCompany>", "TableGroup is Staging")]
    public void A_local_table_must_be_Local_with_no_access(string props, string why)
    {
        var findings = AotFileLint.PropertyFindings(Table($"{props}<OperationalDomain>Company</OperationalDomain>{ReadAccess}"), "file");

        Assert.Equal(["BPCheckTableOperationalDomainPropertyUnexpected", "BPCheckTableSubscriberAccessLevelPropertyUnexpected"],
            findings.Select(f => f.Moniker));
        Assert.Equal($"The Expected value for OperationalDomain property is Local, because the value for property {why}.", findings[0].Message);
        Assert.Contains("No Access", findings[1].Message);
        Assert.Empty(Monikers(Table($"{props}<OperationalDomain>Local</OperationalDomain>{NoAccess}")));
    }

    [Fact]
    public void A_regular_table_that_states_another_domain_is_not_judged()
    {
        // Shipped framework and DMF tables state Local on purpose.
        Assert.Empty(Monikers(Table($"<OperationalDomain>Local</OperationalDomain>{ReadAccess}")));
        Assert.Empty(Monikers(Table($"<OperationalDomain>Shared</OperationalDomain>{ReadAccess}")));
        Assert.Equal(["BPCheckTableOperationalDomainPropertyUnexpected"],
            Monikers(Table($"<OperationalDomain>Tenant</OperationalDomain>{ReadAccess}")));
    }

    [Fact]
    public void A_table_that_extends_another_takes_both_from_its_base()
        => Assert.Empty(Monikers(Table("<Extends>FmVehicleBase</Extends>")));

    [Fact]
    public void An_action_item_on_a_class_must_be_no_access()
    {
        Assert.Equal(["BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected"],
            Monikers(MenuItem("AxMenuItemAction", $"<Object>FmVehicleRun</Object><ObjectType>Class</ObjectType><OperationalDomain>Local</OperationalDomain>{ReadAccess}")));
        Assert.Empty(Monikers(MenuItem("AxMenuItemAction", $"<Object>FmVehicleRun</Object><ObjectType>Class</ObjectType><OperationalDomain>Local</OperationalDomain>{NoAccess}")));
    }

    [Fact]
    public void A_display_item_needs_both_elements_and_a_right_when_it_opens_a_class()
    {
        Assert.Equal(
        [
            "BPCheckMenuItemOperationalDomainPropertyNotSpecified",
            "BPCheckMenuItemSubscriberAccessLevelPropertyNotSpecified",
            "BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected",
        ], Monikers(MenuItem("AxMenuItemDisplay", "<Object>FmVehicleDialog</Object><ObjectType>Class</ObjectType>")));
        Assert.Empty(Monikers(MenuItem("AxMenuItemDisplay", $"<Object>FmVehicleDialog</Object><ObjectType>Class</ObjectType><OperationalDomain>Shared</OperationalDomain>{ReadAccess}")));
    }

    [Fact]
    public void A_display_item_on_a_form_over_local_tables_must_be_local_with_no_access()
    {
        var item = MenuItem("AxMenuItemDisplay", $"<Object>FmVehicleTmpForm</Object><OperationalDomain>Shared</OperationalDomain>{ReadAccess}");

        Assert.Equal(["BPCheckMenuItemOperationalDomainPropertyUnexpected", "BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected"],
            Monikers(item, form => form == "FmVehicleTmpForm"));
        // Not all Local, cannot be read, or no resolver: the rule does not apply.
        Assert.Empty(Monikers(item, _ => false));
        Assert.Empty(Monikers(item, _ => null));
        Assert.Empty(Monikers(item));
        // With no OperationalDomain the pipeline reports NotSpecified and nothing else.
        Assert.Equal(["BPCheckMenuItemOperationalDomainPropertyNotSpecified"],
            Monikers(MenuItem("AxMenuItemDisplay", $"<Object>FmVehicleTmpForm</Object>{ReadAccess}"), _ => true));
    }

    [Fact]
    public void Findings_are_split_into_the_two_categories_with_a_fix()
    {
        Directory.CreateDirectory(Path.Combine(_model, "AxTable"));
        Directory.CreateDirectory(Path.Combine(_model, "AxMenuItemAction"));
        File.WriteAllText(Path.Combine(_model, "AxTable", "FmVehicle.xml"), Table("").ToString());
        File.WriteAllText(Path.Combine(_model, "AxMenuItemAction", "FmVehicleItem.xml"),
            MenuItem("AxMenuItemAction", $"<Object>FmVehicleRun</Object>{NoAccess}").ToString());

        var hits = AotFileLint.PipelineProperties([("Fleet", _model)], null);

        Assert.Equal(3, hits[AotFileLint.OperationalDomainProperty].Count);
        Assert.Equal(2, hits[AotFileLint.SubscriberAccessLevelProperty].Count);
        var menu = Assert.Single(hits[AotFileLint.OperationalDomainProperty], h => h.TargetName == "FmVehicleItem");
        Assert.StartsWith("BPCheckMenuItemOperationalDomainPropertyNotSpecified: ", menu.Detail);
        Assert.Contains("d365fo modify property menuitemaction FmVehicleItem OperationalDomain", menu.Detail);
    }

    [Fact]
    public void The_catalog_knows_the_eight_pipeline_monikers()
    {
        Assert.Equal(8, AotFileLint.PipelinePropertyMonikers.Count);
        foreach (var moniker in AotFileLint.PipelinePropertyMonikers)
        {
            var entry = BpMonikerCatalog.Find(moniker);
            Assert.NotNull(entry);
            Assert.True(entry!.Canonical);
        }
        Assert.Equal(AotFileLint.PipelinePropertyMonikers.Order(), BpMonikerCatalog.PipelineSupplement.Select(m => m.Name).Order());
    }

    [Fact]
    public void Both_categories_are_registered()
    {
        Assert.Contains(AotFileLint.OperationalDomainProperty, LintRules.All);
        Assert.Contains(AotFileLint.SubscriberAccessLevelProperty, LintRules.All);
    }

    // AxMenuItem.ObjectType defaults to Form, so an action item that opens a form leaves it out.
    [Fact]
    public void An_action_item_without_an_object_type_opens_a_form()
        => Assert.Empty(Monikers(MenuItem("AxMenuItemAction", $"<Object>FmVehicleDialog</Object><OperationalDomain>Shared</OperationalDomain>{ReadAccess}")));

    [Fact]
    public void A_domain_written_out_as_NotSpecified_is_not_set()
        => Assert.Contains("BPCheckTableOperationalDomainPropertyNotSpecified",
            Monikers(Table($"<OperationalDomain>NotSpecified</OperationalDomain>{ReadAccess}")));
}
