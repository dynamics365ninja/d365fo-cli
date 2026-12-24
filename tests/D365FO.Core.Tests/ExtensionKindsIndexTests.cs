using System;
using System.IO;
using System.Linq;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The extractor read table, form, EDT, enum, view, map and menu extensions only, so
/// <c>find extensions</c> answered "none" for every data entity, query, menu item and workflow
/// extension a model ships. Each fixture is AOT XML read by the real extractor.
/// </summary>
public sealed class ExtensionKindsIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"extkinds-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_root, "index.sqlite");

    private const string Ns = "xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"";
    private const string NsV1 = "xmlns=\"Microsoft.Dynamics.AX.Metadata.V1\"";

    public ExtensionKindsIndexTests()
    {
        Write("AxDataEntityViewExtension", "CustCustomerV3Entity.ContosoExt",
            $"<AxDataEntityViewExtension {Ns}><Name>CustCustomerV3Entity.ContosoExt</Name><DataSources /></AxDataEntityViewExtension>");
        Write("AxQuerySimpleExtension", "CustTableListPage.ContosoExt",
            $"<AxQuerySimpleExtension {Ns}><Name>CustTableListPage.ContosoExt</Name><DataSources /></AxQuerySimpleExtension>");
        Write("AxMenuItemDisplayExtension", "CustTable.ContosoExt",
            $"<AxMenuItemDisplayExtension {Ns} {NsV1}><Name>CustTable.ContosoExt</Name><PropertyModifications /></AxMenuItemDisplayExtension>");
        Write("AxMenuItemActionExtension", "ReqCalcExplode.ContosoExt",
            $"<AxMenuItemActionExtension {Ns} {NsV1}><Name>ReqCalcExplode.ContosoExt</Name><PropertyModifications /></AxMenuItemActionExtension>");
        Write("AxMenuItemOutputExtension", "CustAccountStatement.ContosoExt",
            $"<AxMenuItemOutputExtension {Ns} {NsV1}><Name>CustAccountStatement.ContosoExt</Name></AxMenuItemOutputExtension>");
        Write("AxWorkflowTemplateExtension", "PurchReqReview.ContosoExt",
            $"<AxWorkflowTemplateExtension {Ns}><Name>PurchReqReview.ContosoExt</Name></AxWorkflowTemplateExtension>");
        Write("AxWorkflowApprovalExtension", "PurchReqApproval.ContosoExt",
            $"<AxWorkflowApprovalExtension {Ns}><Name>PurchReqApproval.ContosoExt</Name></AxWorkflowApprovalExtension>");
        Write("AxWorkflowTaskExtension", "PurchReqTask.ContosoExt",
            $"<AxWorkflowTaskExtension {Ns}><Name>PurchReqTask.ContosoExt</Name></AxWorkflowTaskExtension>");
        Write("AxTableExtension", "CustTable.ContosoExt",
            $"<AxTableExtension {Ns}><Name>CustTable.ContosoExt</Name><Fields /></AxTableExtension>");

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(new MetadataExtractor().ExtractModel(
            Path.Combine(_root, "ContosoExt", "ContosoExt"), "ContosoExt", [], isCustom: true), sourceFingerprint: "fp-ContosoExt");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, "ContosoExt", "ContosoExt", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    [Theory]
    [InlineData("CustCustomerV3Entity", "DataEntityView")]
    [InlineData("CustTableListPage", "Query")]
    [InlineData("ReqCalcExplode", "MenuItemAction")]
    [InlineData("CustAccountStatement", "MenuItemOutput")]
    [InlineData("PurchReqReview", "WorkflowTemplate")]
    [InlineData("PurchReqApproval", "WorkflowApproval")]
    [InlineData("PurchReqTask", "WorkflowTask")]
    public void An_extension_of_each_newly_read_kind_is_found_by_its_target(string target, string kind)
    {
        var found = new MetadataRepository(DbPath).FindExtensions(target);
        var ext = Assert.Single(found);
        Assert.Equal(kind, ext.Kind);
        Assert.Equal($"{target}.ContosoExt", ext.ExtensionName);
        Assert.Equal("ContosoExt", ext.Model);
    }

    [Fact]
    public void A_menu_item_extension_and_a_table_extension_of_the_same_name_stay_apart()
    {
        var repo = new MetadataRepository(DbPath);
        Assert.Equal(["MenuItemDisplay", "Table"], repo.FindExtensions("CustTable").Select(e => e.Kind).ToArray());
        Assert.Equal("MenuItemDisplay", Assert.Single(repo.FindExtensions("CustTable", "menuitemdisplay")).Kind);
    }

    [Fact]
    public void Find_object_reports_the_extension_under_its_registry_kind()
    {
        var kinds = new MetadataRepository(DbPath).FindObjectsByName("CustCustomerV3Entity.ContosoExt").Select(r => r.Kind).ToArray();
        Assert.Equal(["dataentityviewextension"], kinds);
    }
}
