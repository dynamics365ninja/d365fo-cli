using D365FO.Core.Scaffolding;

namespace D365FO.Cli.Tests;

public class AotMetadataProjectionTests
{
    [Theory]
    [InlineData("IsMandatory", "Yes", "No", "No", true, true)]
    [InlineData("Mandatory", "Yes", "Yes", "No", true, false)]
    [InlineData("IsMandatory", "No", "Yes", "Yes", false, true)]
    [InlineData("Mandatory", "No", "Yes", "No", false, false)]
    public void Entity_field_flags_preserve_extractor_semantics(
        string mandatoryProperty, string mandatory, string allowEdit, string readOnly,
        bool expectedMandatory, bool expectedReadOnly)
    {
        var xml = $"""
            <AxDataEntityView><Fields><AxDataEntityViewField>
              <Name>Value</Name><{mandatoryProperty}>{mandatory}</{mandatoryProperty}>
              <AllowEdit>{allowEdit}</AllowEdit><IsReadOnly>{readOnly}</IsReadOnly>
            </AxDataEntityViewField></Fields></AxDataEntityView>
            """;
        var field = Assert.Single(AotMetadataProjection.Entity(xml).Fields);
        Assert.Equal(expectedMandatory, field.IsMandatory);
        Assert.Equal(expectedReadOnly, field.IsReadOnly);
        Assert.Equal(allowEdit == "Yes", field.AllowEdit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Menu_modification_resolves_within_the_immediate_parent_scope(bool scoped)
    {
        const string menu = """
            <AxMenu><Name>SampleMenu</Name><Elements><AxMenuElement>
              <Name>Parent</Name><Elements>
                <AxMenuElement><Name>Target</Name><Label>Direct</Label></AxMenuElement>
                <AxMenuElement><Name>Nested</Name><Elements>
                  <AxMenuElement><Name>Target</Name><Label>Nested</Label></AxMenuElement>
                </Elements></AxMenuElement>
              </Elements>
            </AxMenuElement></Elements></AxMenu>
            """;
        var extension = $"""
            <AxMenuExtension><MenuElementModifications><AxExtensionModification>
              <Name>Target</Name>{(scoped ? "<Parent>Parent</Parent>" : "")}
              <PropertyModifications><AxPropertyModification>
                <Name>Label</Name><Value>Updated</Value>
              </AxPropertyModification></PropertyModifications>
            </AxExtensionModification></MenuElementModifications></AxMenuExtension>
            """;
        if (!scoped)
        {
            Assert.Throws<InvalidDataException>(() => AotMetadataProjection.Menu(menu, [extension]));
            return;
        }
        var result = AotMetadataProjection.Menu(menu, [extension]);
        Assert.Equal("Updated", result.Elements[0].Children[0].Label);
        Assert.Equal("Nested", result.Elements[0].Children[1].Children[0].Label);
    }

    [Fact]
    public void Query_projection_includes_range_sort_and_dynamic_fields()
    {
        const string xml = """
            <AxQuery>
              <DataSources><AxQuerySimpleRootDataSource>
                <Name>Messages</Name><DynamicFields>Yes</DynamicFields>
                <Ranges><AxQuerySimpleDataSourceRange><Field>SampleDate</Field><Value>(dayRange(0,0))</Value><Status>Open</Status></AxQuerySimpleDataSourceRange></Ranges>
                <OrderBy><AxQuerySimpleDataSourceOrderByField><Field>CreatedDateTime</Field><Direction>Descending</Direction></AxQuerySimpleDataSourceOrderByField></OrderBy>
              </AxQuerySimpleRootDataSource></DataSources>
            </AxQuery>
            """;

        var source = Assert.Single(AotMetadataProjection.QuerySources(xml));
        Assert.True(source.DynamicFields);
        Assert.Equal("SampleDate", Assert.Single(source.Ranges).Field);
        Assert.Equal("(dayRange(0,0))", source.Ranges[0].Value);
        Assert.Equal("CreatedDateTime", Assert.Single(source.SortFields).Field);
        Assert.Equal("Descending", source.SortFields[0].Direction);
    }

    [Fact]
    public void Query_projection_gives_the_join_of_every_data_source()
    {
        const string xml = """
            <AxQuery>
              <QueryType>Union</QueryType>
              <DataSources><AxQuerySimpleRootDataSource>
                <Name>Header</Name><Table>ContosoHeader</Table><UnionType>UnionAll</UnionType>
                <DataSources>
                  <AxQuerySimpleEmbeddedDataSource><Name>Line</Name><Table>ContosoLine</Table>
                    <DataSources><AxQuerySimpleEmbeddedDataSource><Name>Item</Name><Table>ContosoItem</Table><JoinMode>NoExistsJoin</JoinMode><Enabled>No</Enabled>
                      <UseRelations>Yes</UseRelations>
                      <Relations><AxQuerySimpleDataSourceRelation><Name>R</Name><JoinDataSource>Line</JoinDataSource><JoinRelationName>ContosoItem</JoinRelationName></AxQuerySimpleDataSourceRelation></Relations>
                    </AxQuerySimpleEmbeddedDataSource></DataSources>
                    <Relations><AxQuerySimpleDataSourceRelation><Name>R</Name><Field>HeaderId</Field><JoinDataSource>Header</JoinDataSource><RelatedField>HeaderRef</RelatedField></AxQuerySimpleDataSourceRelation></Relations>
                  </AxQuerySimpleEmbeddedDataSource>
                </DataSources>
                <DerivedDataSources><AxQuerySimpleDerivedDataSource><Name>HeaderSub</Name><Table>ContosoHeaderSub</Table></AxQuerySimpleDerivedDataSource></DerivedDataSources>
                <GroupBy><AxQuerySimpleGroupByField><Name>G</Name><DataSource>Line</DataSource><Field>ItemId</Field></AxQuerySimpleGroupByField></GroupBy>
                <Having><AxQuerySimpleHavingPredicate><Name>H</Name><DataSource>Line</DataSource><Field>Qty</Field><Type>Sum</Type><Value>&gt;0</Value></AxQuerySimpleHavingPredicate></Having>
              </AxQuerySimpleRootDataSource></DataSources>
            </AxQuery>
            """;

        var sources = AotMetadataProjection.QuerySources(xml);

        Assert.Equal(["Header", "Line", "Item", "HeaderSub"], sources.Select(s => s.Name));
        Assert.Equal([null, "InnerJoin", "NoExistsJoin", null], sources.Select(s => s.JoinMode));
        Assert.Equal([null, "Header", "Line", "Header"], sources.Select(s => s.Parent));
        Assert.Equal(("ContosoHeader", "UnionAll", (bool?)null), (sources[0].Table, sources[0].UnionType, sources[0].Enabled));
        Assert.Equal(new QueryFieldMetadata("Line", "ItemId"), Assert.Single(sources[0].GroupBy!));
        Assert.Equal(new QueryHavingMetadata("Line", "Qty", "Sum", ">0"), Assert.Single(sources[0].Having!));
        // Header.HeaderId == Line.HeaderRef
        Assert.Equal(new QueryRelationMetadata("Header", "HeaderId", "HeaderRef", null), Assert.Single(sources[1].Relations!));
        Assert.Equal(new QueryRelationMetadata("Line", null, null, "ContosoItem"), Assert.Single(sources[2].Relations!));
        Assert.Equal((false, true), (sources[2].Enabled, sources[2].UseRelations));
        Assert.True(sources[3].Derived);
        Assert.Null(sources[3].Relations);
        Assert.Equal(new QueryShapeMetadata("Union", null, null), AotMetadataProjection.QueryShape(xml));
    }

    [Fact]
    public void Query_projection_gives_the_base_query_and_ranges_of_a_composite_query()
    {
        var shape = AotMetadataProjection.QueryShape("""
            <AxQuery><Name>Open</Name><Query>AllOrders</Query>
              <Ranges><AxQueryCompositeRange><Name>R</Name><DataSource>Header</DataSource><Field>Status</Field><Value>Open</Value></AxQueryCompositeRange></Ranges>
            </AxQuery>
            """);
        Assert.Equal("AllOrders", shape.BaseQuery);
        Assert.Equal(new QueryRangeMetadata("Header", "Status", "Open", null), Assert.Single(shape.Ranges!));
    }

    [Fact]
    public void View_projection_marks_computed_columns_with_their_method()
    {
        var view = AotMetadataProjection.View("""
            <AxView xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><Name>ContosoView</Name>
              <SourceCode><Methods><Method><Name>totalColumn</Name><Source>x</Source></Method></Methods></SourceCode>
              <Fields>
                <AxViewField xmlns="" i:type="AxViewFieldBound"><Name>Id</Name><DataField>HeaderId</DataField><DataSource>Header</DataSource></AxViewField>
                <AxViewField xmlns="" i:type="AxViewFieldBound"><Name>MaxDate</Name><Aggregation>Max</Aggregation><DataField>TransDate</DataField><DataSource>Header</DataSource></AxViewField>
                <AxViewField xmlns="" i:type="AxViewFieldComputedReal"><Name>Total</Name><ViewMethod>totalColumn</ViewMethod></AxViewField>
                <AxViewField xmlns="" i:type="AxViewFieldComputedEnum"><Name>Open</Name><EnumType>NoYes</EnumType><Method>openColumn</Method></AxViewField>
              </Fields>
              <ViewMetadata><Name>Metadata</Name><DataSources><AxQuerySimpleRootDataSource><Name>Header</Name><Table>ContosoHeader</Table></AxQuerySimpleRootDataSource></DataSources></ViewMetadata>
            </AxView>
            """);

        Assert.Equal(new ViewFieldMetadata("Id", "Header", "HeaderId", null, null, null, null), view.Fields[0]);
        Assert.Equal("Max", view.Fields[1].Aggregation);
        Assert.Equal(new ViewFieldMetadata("Total", null, null, null, true, "totalColumn", "Real"), view.Fields[2]);
        Assert.Equal(new ViewFieldMetadata("Open", null, null, null, true, "openColumn", "NoYes"), view.Fields[3]);
        Assert.Equal("totalColumn", Assert.Single(view.Methods!));
        Assert.Equal("ContosoHeader", Assert.Single(view.Sources).Table);
    }

    [Fact]
    public void Entity_projection_includes_keys_properties_methods_and_field_allow_edit()
    {
        const string xml = """
            <AxDataEntityView>
              <Name>MessageEntity</Name><IsPublic>Yes</IsPublic><DataManagementEnabled>Yes</DataManagementEnabled>
              <DataManagementStagingTable>MessageEntityStaging</DataManagementStagingTable>
              <SourceCode><Methods><Method><Name>validateWrite</Name></Method></Methods></SourceCode>
              <Fields><AxDataEntityViewField><Name>Message</Name><DataSource>Message</DataSource><DataField>Message</DataField><AllowEdit>No</AllowEdit></AxDataEntityViewField></Fields>
              <Keys><AxDataEntityViewKey><Name>EntityKey</Name><Fields><AxDataEntityViewKeyField><DataField>RecId</DataField></AxDataEntityViewKeyField></Fields></AxDataEntityViewKey></Keys>
            </AxDataEntityView>
            """;

        var entity = AotMetadataProjection.Entity(xml);
        Assert.True(entity.IsPublic);
        Assert.True(entity.DataManagementEnabled);
        Assert.Equal("MessageEntityStaging", entity.StagingTable);
        Assert.Equal("RecId", Assert.Single(Assert.Single(entity.Keys).Fields));
        Assert.Equal("validateWrite", Assert.Single(entity.Methods).Name);
        Assert.False(Assert.Single(entity.Fields).AllowEdit);
    }

    [Fact]
    public void Projection_reads_nil_scalars_as_null()
    {
        var tile = AotMetadataProjection.Tile("<AxTile xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>T</Name><Query i:nil=\"true\" /><Size></Size></AxTile>");
        Assert.Null(tile.Query);
        Assert.Equal("", tile.TileSize);
    }

    [Fact]
    public void Tile_privilege_and_menu_projections_return_requested_values()
    {
        var tile = AotMetadataProjection.Tile("<AxTile><Name>T</Name><Query>Q</Query><TileDisplay>Numeric</TileDisplay><Size>Wide</Size><Type>Count</Type></AxTile>");
        Assert.Equal(("Q", "Numeric", "Wide", "Count"),
            (tile.Query, tile.TileDisplay, tile.TileSize, tile.Type));

        var permissions = AotMetadataProjection.EntityPermissions("<AxSecurityPrivilege><DataEntityPermissions><AxSecurityDataEntityPermission><Name>E</Name><Grant><Read>Allow</Read><Create>Deny</Create></Grant></AxSecurityDataEntityPermission></DataEntityPermissions></AxSecurityPrivilege>");
        Assert.Equal("Allow", Assert.Single(permissions).Read);
        Assert.Equal("Deny", permissions[0].Create);

        var menu = AotMetadataProjection.Menu("<AxMenu><Name>M</Name><Elements><AxMenuElement i:type=\"AxMenuElementTile\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>Workspace</Name><Tile>T</Tile></AxMenuElement></Elements></AxMenu>");
        Assert.Equal("Tile", Assert.Single(menu.Elements).Type);
        Assert.Equal("T", menu.Elements[0].Tile);
    }

    [Fact]
    public void Menu_projection_exposes_menu_item_type_and_menu_reference_name()
    {
        var menu = AotMetadataProjection.Menu("""
            <AxMenu xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><Name>SampleMenu</Name><Elements>
              <AxMenuElement i:type="AxMenuElementMenuItem"><Name>Run</Name><MenuItemName>SampleRun</MenuItemName><MenuItemType>Action</MenuItemType></AxMenuElement>
              <AxMenuElement i:type="AxMenuElementMenuReference"><Name>Setup</Name><MenuName>SampleSetupMenu</MenuName></AxMenuElement>
            </Elements></AxMenu>
            """);
        Assert.Equal(("SampleRun", "Action", null), (menu.Elements[0].MenuItemName, menu.Elements[0].MenuItemType, menu.Elements[0].MenuName));
        Assert.Equal("MenuReference", menu.Elements[1].Type);
        Assert.Equal("SampleSetupMenu", menu.Elements[1].MenuName);
    }

    [Fact]
    public void Query_sort_field_reports_the_data_source_named_on_the_order_by_field()
    {
        const string xml = """
            <AxQuery><DataSources><AxQuerySimpleRootDataSource>
              <Name>Header</Name>
              <DataSources><AxQuerySimpleEmbeddedDataSource><Name>Lines</Name></AxQuerySimpleEmbeddedDataSource></DataSources>
              <OrderBy>
                <AxQuerySimpleOrderByField><Name>LineNum</Name><DataSource>Lines</DataSource><Field>LineNum</Field></AxQuerySimpleOrderByField>
                <AxQuerySimpleOrderByField><Name>Id</Name><Field>Id</Field></AxQuerySimpleOrderByField>
              </OrderBy>
            </AxQuerySimpleRootDataSource></DataSources></AxQuery>
            """;

        var header = AotMetadataProjection.QuerySources(xml)[0];
        Assert.Equal(("Lines", "LineNum"), (header.SortFields[0].DataSource, header.SortFields[0].Field));
        Assert.Equal("Header", header.SortFields[1].DataSource);
    }

    [Theory]
    [InlineData("Medium")]
    [InlineData("Wide")]
    [InlineData("ShortWide")]
    [InlineData("Large")]
    public void Tile_size_round_trips_the_navigation_scaffolder(string size)
    {
        var doc = NavigationScaffolder.Tile("T", "Messages", type: "Count", size: size);
        Assert.Equal(size, AotMetadataProjection.Tile(doc.ToString()).TileSize);
    }

    private const string MenuXml = """
        <AxMenu xmlns="Microsoft.Dynamics.AX.Metadata.V1" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>M</Name><Label>Original</Label>
          <Elements xmlns="">
            <AxMenuElement i:type="AxMenuElementSubMenu"><Name>Parent</Name><Elements>
              <AxMenuElement i:type="AxMenuElementSubMenu"><Name>Nested</Name><Elements /></AxMenuElement>
              <AxMenuElement i:type="AxMenuElementMenuItem"><Name>Old</Name><MenuItemName>OldTarget</MenuItemName></AxMenuElement>
            </Elements></AxMenuElement>
            <AxMenuElement i:type="AxMenuElementMenuItem"><Name>Last</Name><MenuItemName>LastTarget</MenuItemName></AxMenuElement>
          </Elements>
        </AxMenu>
        """;

    [Fact]
    public void Menu_extension_scaffolder_additions_land_under_the_named_parent()
    {
        var extension = NavigationScaffolder.MenuExtension("M", "Test",
            submenus: [new MenuSubmenuSpec("NewSub", "New submenu", "Nested")],
            entries: [new MenuEntrySpec("NewSub", MenuEntryKind.Tile, "Tile"),
                      new MenuEntrySpec("Parent", MenuEntryKind.MenuItem, "Added")]);
        var menu = AotMetadataProjection.Menu(MenuXml, [extension.ToString()]);
        Assert.Equal(["Parent", "Last"], menu.Elements.Select(n => n.Name));
        var parent = menu.Elements[0];
        Assert.Equal(["Nested", "Old", "Added"], parent.Children.Select(n => n.Name));
        var submenu = Assert.Single(parent.Children[0].Children);
        Assert.Equal("NewSub", submenu.Name);
        Assert.Equal("Tile", Assert.Single(submenu.Children).Tile);
    }

    [Theory]
    [InlineData("Begin", null, "Added,Parent,Last")]
    [InlineData("AfterItem", "Parent", "Parent,Added,Last")]
    [InlineData("End", null, "Parent,Last,Added")]
    public void Menu_extension_honors_root_placement(string position, string? after, string expected)
    {
        var extension = NavigationScaffolder.MenuExtension("M", "Test",
            entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "Added")],
            placement: new MenuExtensionPlacement(position, after));
        var menu = AotMetadataProjection.Menu(MenuXml, [extension.ToString()]);
        Assert.Equal(expected, string.Join(",", menu.Elements.Select(n => n.Name)));
    }

    [Fact]
    public void Menu_extension_applies_parent_scoped_and_root_property_modifications()
    {
        const string extension = """
            <AxMenuExtension><Name>M.Test</Name><Elements /><Customizations />
              <MenuElementModifications><AxExtensionModification>
                <Name>Old</Name><Parent>Parent</Parent><PropertyModifications>
                  <AxPropertyModification><Name>Label</Name><Value>Updated</Value></AxPropertyModification>
                  <AxPropertyModification><Name>MenuItemName</Name><Value>NewTarget</Value></AxPropertyModification>
                </PropertyModifications>
              </AxExtensionModification></MenuElementModifications>
              <PropertyModifications>
                <AxPropertyModification><Name>Label</Name><Value>New label</Value></AxPropertyModification>
              </PropertyModifications>
            </AxMenuExtension>
            """;
        var menu = AotMetadataProjection.Menu(MenuXml, [extension]);
        Assert.Equal("New label", menu.Label);
        Assert.Equal("Updated", menu.Elements[0].Children[1].Label);
        Assert.Equal("NewTarget", menu.Elements[0].Children[1].MenuItemName);
        Assert.Equal("LastTarget", menu.Elements[1].MenuItemName);
    }

    [Fact]
    public void Menu_extension_customizations_are_reported_as_unsupported()
    {
        const string extension = """
            <AxMenuExtension><Customizations><AxMenuCustomizationElement>
              <Name>Old</Name><Visible>No</Visible>
            </AxMenuCustomizationElement></Customizations></AxMenuExtension>
            """;

        var error = Assert.Throws<InvalidDataException>(() => AotMetadataProjection.Menu(MenuXml, [extension]));
        Assert.Contains("customizations", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Menu_extension_missing_parent_is_an_explicit_error()
    {
        var extension = NavigationScaffolder.MenuExtension("M", "Test",
            entries: [new MenuEntrySpec("Missing", MenuEntryKind.Tile, "Added")]);
        Assert.Throws<InvalidDataException>(() => AotMetadataProjection.Menu(MenuXml, [extension.ToString()]));
    }

    [Theory]
    [InlineData("Begin", null, "First,Second,Parent,Last")]
    [InlineData("AfterItem", "Parent", "Parent,First,Second,Last")]
    public void Menu_extension_preserves_the_order_of_additions(string position, string? after, string expected)
    {
        var extension = NavigationScaffolder.MenuExtension("M", "Test",
            entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "First"),
                      new MenuEntrySpec(null, MenuEntryKind.Tile, "Second")],
            placement: new MenuExtensionPlacement(position, after));
        Assert.Equal(expected, string.Join(",", AotMetadataProjection.Menu(MenuXml, [extension.ToString()])
            .Elements.Select(n => n.Name)));
    }

    [Fact]
    public void Menu_extension_can_target_a_parent_added_by_a_later_extension()
    {
        var child = NavigationScaffolder.MenuExtension("M", "Child",
            entries: [new MenuEntrySpec("NewParent", MenuEntryKind.Tile, "Added")]);
        var parent = NavigationScaffolder.MenuExtension("M", "Parent",
            submenus: [new MenuSubmenuSpec("NewParent")]);
        var menu = AotMetadataProjection.Menu(MenuXml, [child.ToString(), parent.ToString()]);
        Assert.Equal("Added", Assert.Single(menu.Elements[2].Children).Name);
    }

    [Fact]
    public void Menu_extension_missing_previous_sibling_is_an_explicit_error()
    {
        var extension = NavigationScaffolder.MenuExtension("M", "Test",
            entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, "Added")],
            placement: new MenuExtensionPlacement("AfterItem", "Missing"));
        Assert.Throws<InvalidDataException>(() => AotMetadataProjection.Menu(MenuXml, [extension.ToString()]));
    }

    [Fact]
    public void Menu_extension_missing_modification_target_is_an_explicit_error()
    {
        const string extension = """
            <AxMenuExtension><MenuElementModifications><AxExtensionModification>
              <Name>Missing</Name><PropertyModifications>
                <AxPropertyModification><Name>Label</Name><Value>Updated</Value></AxPropertyModification>
              </PropertyModifications>
            </AxExtensionModification></MenuElementModifications></AxMenuExtension>
            """;
        Assert.Throws<InvalidDataException>(() => AotMetadataProjection.Menu(MenuXml, [extension]));
    }
}
