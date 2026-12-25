using System.Text.Json;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>find menu-placement</c>: menus read from disk with their extensions merged, and the routes
/// from MainMenu through menu references. Contoso fixtures, read by the real extractor.
/// </summary>
public sealed class MenuPlacementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-menuplacement-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_root, "index.sqlite");
    private string Model => Path.Combine(_root, "ContosoCore", "ContosoCore");

    public MenuPlacementTests()
    {
        Directory.CreateDirectory(Model);
        Item("AxMenuItemDisplay", "ContosoTableListPage", "ContosoTableListPage", "All Contoso records");
        Item("AxMenuItemDisplay", "ContosoTableDetails", "ContosoTable", "Contoso record");
        Item("AxMenuItemDisplay", "ContosoTableNew", "ContosoTable", "New Contoso record");
        Item("AxMenuItemAction", "ContosoHiddenAction", "ContosoHiddenController", "Hidden");

        // One name, two items: the Display one opens a form, the Output one a report.
        Item("AxMenuItemDisplay", "ContosoStatement", "ContosoStatementForm", "Statement");
        Item("AxMenuItemOutput", "ContosoStatement", "ContosoStatementReport", "Print statement");

        Menu("MainMenu", "Main menu", Reference("Common", "ContosoCommon"));
        Menu("ContosoCommon", "Common", SubMenu("Shared", "Shared", MenuItem("ContosoTableNew")));
        Menu("ContosoModule", "Contoso module",
            SubMenu("Records", "Records", MenuItem("ContosoTableListPage")));
        Menu("ContosoMobile", "Contoso mobile", MenuItem("ContosoTableListPage"));
        Menu("ContosoForms", "Contoso forms", MenuItem("ContosoStatement"));
        Menu("ContosoReports", "Contoso reports",
            Element("MenuItem", "<Name>ContosoStatement</Name><MenuItemName>ContosoStatement</MenuItemName><MenuItemType>Output</MenuItemType>"));
        Extension("MainMenu.ContosoCore", Added(Reference("ContosoModule", "ContosoModule")));
        Extension("ContosoModule.ContosoCore", Added(MenuItem("ContosoTableDetails", "Record details"), parent: "Records"));

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(new MetadataExtractor().ExtractModel(Model, "ContosoCore", [], isCustom: true), sourceFingerprint: "fp");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string folder, string name, string xml)
    {
        var dir = Path.Combine(Model, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    private const string Ns = "xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns=\"Microsoft.Dynamics.AX.Metadata.V1\"";

    private void Item(string kind, string name, string obj, string label) =>
        Write(kind, name, $"<?xml version=\"1.0\" encoding=\"utf-8\"?><{kind} {Ns}><Name>{name}</Name><Label>{label}</Label><Object>{obj}</Object></{kind}>");

    private void Menu(string name, string label, params string[] elements) =>
        Write("AxMenu", name, $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenu {Ns}><Name>{name}</Name><Label>{label}</Label><Elements>{string.Concat(elements)}</Elements></AxMenu>");

    private void Extension(string name, params string[] elements) =>
        Write("AxMenuExtension", name, $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenuExtension {Ns}><Name>{name}</Name><Customizations /><Elements>{string.Concat(elements)}</Elements></AxMenuExtension>");

    private static string Element(string type, string inner, string tag = "AxMenuElement") =>
        $"<{tag} xmlns=\"\" i:type=\"AxMenuElement{type}\">{inner}</{tag}>";

    private static string Reference(string name, string menu) => Element("MenuReference", $"<Name>{name}</Name><MenuName>{menu}</MenuName>");

    private static string SubMenu(string name, string label, params string[] children) =>
        Element("SubMenu", $"<Name>{name}</Name><Label>{label}</Label><Elements>{string.Concat(children)}</Elements>");

    private static string MenuItem(string item, string? label = null) =>
        Element("MenuItem", $"<Name>{item}</Name><MenuItemName>{item}</MenuItemName>" + (label is null ? "" : $"<Label>{label}</Label>"));

    private static string Added(string element, string? parent = null) =>
        "<AxMenuExtensionElement xmlns=\"\">" + (parent is null ? "" : $"<Parent>{parent}</Parent>")
        + element.Replace("<AxMenuElement ", "<MenuElement ").Replace("</AxMenuElement>", "</MenuElement>")
        + "</AxMenuExtensionElement>";

    private string[] Files(string folder) =>
        Directory.Exists(Path.Combine(Model, folder)) ? Directory.GetFiles(Path.Combine(Model, folder), "*.xml").Order().ToArray() : [];

    private (ToolResult<object> Result, JsonElement Data) Find(string name)
    {
        var result = MenuPlacement.Find(new MetadataRepository(DbPath), name, Files("AxMenu"), Files("AxMenuExtension"));
        Assert.True(result.Ok, result.Error?.Message);
        return (result, JsonSerializer.SerializeToElement(result.Data, D365Json.Options));
    }

    private static JsonElement[] Placements(JsonElement data) => data.GetProperty("placements").EnumerateArray().ToArray();

    private static string[] Navigation(JsonElement placement) =>
        placement.GetProperty("navigation").EnumerateArray().Select(n => n.GetString()!).ToArray();

    [Fact]
    public void A_module_menu_item_is_reached_through_the_reference_a_main_menu_extension_adds()
    {
        var (_, data) = Find("ContosoTableListPage");
        Assert.Equal("menuItem", data.GetProperty("matchedBy").GetString());
        var module = Placements(data).Single(p => p.GetProperty("menu").GetString() == "ContosoModule");
        Assert.True(module.GetProperty("reachableFromMainMenu").GetBoolean());
        Assert.Equal(["Records", "ContosoTableListPage"], module.GetProperty("elementPath").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(["Contoso module > Records > All Contoso records"], Navigation(module));
    }

    [Fact]
    public void A_menu_no_reference_reaches_is_reported_as_unreachable()
    {
        var (_, data) = Find("ContosoTableListPage");
        var mobile = Placements(data).Single(p => p.GetProperty("menu").GetString() == "ContosoMobile");
        Assert.False(mobile.GetProperty("reachableFromMainMenu").GetBoolean());
        Assert.Equal(["Contoso mobile > All Contoso records"], Navigation(mobile));
    }

    [Fact]
    public void An_item_added_by_a_menu_extension_is_found_with_its_own_label()
    {
        var (_, data) = Find("ContosoTableDetails");
        var placement = Assert.Single(Placements(data));
        Assert.Equal(["Contoso module > Records > Record details"], Navigation(placement));
        Assert.Equal(2, data.GetProperty("extensionsMerged").GetInt32());
    }

    [Fact]
    public void An_object_name_places_every_menu_item_that_opens_it()
    {
        var (_, data) = Find("ContosoTable");
        Assert.Equal("object", data.GetProperty("matchedBy").GetString());
        Assert.Equal(2, data.GetProperty("menuItems").GetArrayLength());
        Assert.Equal(["ContosoTableDetails", "ContosoTableNew"],
            Placements(data).Select(p => p.GetProperty("menuItem").GetString()!).Order());
        var common = Placements(data).Single(p => p.GetProperty("menuItem").GetString() == "ContosoTableNew");
        Assert.Equal(["Common > Shared > New Contoso record"], Navigation(common));
    }

    [Fact]
    public void Items_of_different_types_that_share_a_name_are_told_apart()
    {
        var (_, byName) = Find("contosostatement");
        Assert.Equal("menuItem", byName.GetProperty("matchedBy").GetString());
        Assert.Equal(["Contoso forms > Statement", "Contoso reports > Print statement"],
            Placements(byName).SelectMany(Navigation).Order());

        var (_, report) = Find("ContosoStatementReport");
        Assert.Equal("ContosoReports", Assert.Single(Placements(report)).GetProperty("menu").GetString());
    }

    [Fact]
    public void Other_items_that_open_an_object_of_the_same_name_are_listed()
    {
        Item("AxMenuItemDisplay", "ContosoTable", "ContosoTable", "Contoso table");
        new MetadataRepository(DbPath).ApplyExtract(new MetadataExtractor().ExtractModel(Model, "ContosoCore", [], isCustom: true), sourceFingerprint: "fp2");
        var (_, data) = Find("ContosoTable");
        Assert.Equal(0, data.GetProperty("count").GetInt32());
        Assert.Equal(["ContosoTableDetails", "ContosoTableNew"],
            data.GetProperty("alsoOpenedBy").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order());
        Assert.Contains("alsoOpenedBy", data.GetProperty("hint").GetString());
    }

    [Fact]
    public void More_routes_than_are_listed_is_said()
    {
        Extension("MainMenu.ContosoMany", Enumerable.Range(1, 12)
            .Select(i => Added(Reference($"ContosoMobile{i}", "ContosoMobile"))).ToArray());
        var (_, data) = Find("ContosoTableListPage");
        var mobile = Placements(data).Single(p => p.GetProperty("menu").GetString() == "ContosoMobile");
        Assert.Equal(10, Navigation(mobile).Length);
        Assert.True(mobile.GetProperty("routesTruncated").GetBoolean());
    }

    [Fact]
    public void A_menu_item_no_menu_holds_says_where_else_to_look()
    {
        var (_, data) = Find("ContosoHiddenAction");
        Assert.Equal(0, data.GetProperty("count").GetInt32());
        Assert.Contains("find references ContosoHiddenAction", data.GetProperty("hint").GetString());
    }

    [Fact]
    public void An_extension_that_will_not_merge_is_left_out_and_named()
    {
        Write("AxMenuExtension", "ContosoModule.Broken",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenuExtension {Ns}><Name>ContosoModule.Broken</Name><Customizations /><Elements>"
            + Added(MenuItem("ContosoTableNew"), parent: "NoSuchSubMenu") + "</Elements></AxMenuExtension>");
        var (result, data) = Find("ContosoTableDetails");
        Assert.Single(Placements(data));
        Assert.Contains(result.Warnings!, w => w.Contains("ContosoModule.Broken", StringComparison.Ordinal));
    }

    [Fact]
    public void A_blank_name_is_refused_with_a_hint()
    {
        var result = MenuPlacement.Find(new MetadataRepository(DbPath), " ", Files("AxMenu"), Files("AxMenuExtension"));
        Assert.False(result.Ok);
        Assert.Contains("CustTableListPage", result.Error!.Hint);
    }

    [Fact]
    public void No_menu_files_is_a_clear_failure()
    {
        var result = MenuPlacement.Find(new MetadataRepository(DbPath), "ContosoTableListPage", [], []);
        Assert.False(result.Ok);
        Assert.Equal("SOURCE_UNAVAILABLE", result.Error!.Code);
    }

    [Fact]
    public void An_extension_placed_after_a_sibling_extensions_element_survives_a_broken_one()
    {
        Write("AxMenuExtension", "ContosoModule.ABroken",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenuExtension {Ns}><Name>ContosoModule.ABroken</Name><Customizations /><Elements>"
            + Added(MenuItem("ContosoHiddenAction"), parent: "NoSuchSubMenu") + "</Elements></AxMenuExtension>");
        Write("AxMenuExtension", "ContosoModule.BAfter",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenuExtension {Ns}><Name>ContosoModule.BAfter</Name><Customizations /><Elements>"
            + "<AxMenuExtensionElement xmlns=\"\"><Parent>Records</Parent><PositionType>AfterItem</PositionType><PreviousSibling>ContosoTableNew</PreviousSibling>"
            + MenuItem("ContosoTableListPage", "Listed again").Replace("<AxMenuElement ", "<MenuElement ").Replace("</AxMenuElement>", "</MenuElement>").Replace("<Name>ContosoTableListPage</Name>", "<Name>ContosoListedAgain</Name>")
            + "</AxMenuExtensionElement></Elements></AxMenuExtension>");
        Write("AxMenuExtension", "ContosoModule.CAdds",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxMenuExtension {Ns}><Name>ContosoModule.CAdds</Name><Customizations /><Elements>"
            + Added(MenuItem("ContosoTableNew"), parent: "Records") + "</Elements></AxMenuExtension>");
        var (result, data) = Find("ContosoTableListPage");
        Assert.Contains(Placements(data), p => Navigation(p).Contains("Contoso module > Records > Listed again"));
        Assert.Contains(result.Warnings!, w => w.Contains("ContosoModule.ABroken", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings!, w => w.Contains("ContosoModule.BAfter", StringComparison.Ordinal));
    }
}
