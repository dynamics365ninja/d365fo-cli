using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Cli.Tests;

public class FormDesignReaderTests
{
    private const string Xml = """
        <AxForm xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns="Microsoft.Dynamics.AX.Metadata.V6">
          <Name>MyForm</Name>
          <Design>
            <Caption>My caption</Caption>
            <Pattern>SimpleList</Pattern>
            <PatternVersion>1.1</PatternVersion>
            <Style>SimpleList</Style>
            <DataSource>Msg</DataSource>
            <Controls>
              <AxFormControl xsi:type="AxFormActionPaneControl">
                <Name>ActionPane</Name>
                <Controls>
                  <AxFormControl xsi:type="AxFormButtonControl">
                    <Name>OpenBtn</Name>
                    <MenuItemName>SampleOpen</MenuItemName>
                    <MenuItemType>Action</MenuItemType>
                    <Visible>No</Visible>
                  </AxFormControl>
                </Controls>
              </AxFormControl>
              <AxFormControl xsi:type="AxFormStringControl">
                <Name>Msg_Text</Name>
                <DataField>Text</DataField>
                <DataSource>Msg</DataSource>
                <AutoDeclaration>Yes</AutoDeclaration>
              </AxFormControl>
            </Controls>
          </Design>
        </AxForm>
        """;

    [Fact]
    public void Parses_design_and_nested_controls()
    {
        var info = FormDesignReader.Parse(Xml)!;
        Assert.Equal("MyForm", info.Form);
        Assert.Equal("SimpleList", info.Pattern);
        Assert.Equal("1.1", info.PatternVersion);
        Assert.Equal(3, info.ControlCount);
        var pane = info.Controls[0];
        Assert.Equal("ActionPane", pane.Type);
        var btn = Assert.Single(pane.Children);
        Assert.Equal("Button", btn.Type);
        Assert.Equal("SampleOpen", btn.MenuItemName);
        Assert.Equal("No", btn.Visible);
        Assert.Equal("Text", info.Controls[1].DataField);
    }

    [Fact]
    public void Nil_scalars_read_as_null_so_fallbacks_apply_and_empty_values_stay_empty()
    {
        var info = FormDesignReader.Parse("""
            <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>MyForm</Name>
              <Design>
                <Controls>
                  <AxFormControl i:type="AxFormStringControl">
                    <Name>Labelled</Name>
                    <Caption i:nil="true" />
                    <Label>Field label</Label>
                    <DataField i:nil="1" />
                    <DataSource></DataSource>
                  </AxFormControl>
                </Controls>
              </Design>
            </AxForm>
            """)!;
        var control = Assert.Single(info.Controls);
        Assert.Equal("Field label", control.Caption);
        Assert.Null(control.DataField);
        Assert.Equal("", control.DataSource);
    }

    [Fact]
    public void Returns_null_without_design()
        => Assert.Null(FormDesignReader.Parse("<AxForm><Name>X</Name></AxForm>"));

    [Fact]
    public void Exposes_navigation_reference_and_unlisted_properties_without_flattening_collections()
    {
        var info = FormDesignReader.Parse("""
            <AxForm xmlns="Microsoft.Dynamics.AX.Metadata.V6" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>SampleWorkspace</Name><Design><Pattern>Workspace</Pattern><TitleDataSource>Records</TitleDataSource>
                <Controls><AxFormControl i:type="AxFormGroupControl"><Name>Container</Name><Controls>
                  <AxFormControl i:type="AxFormMenuFunctionButtonControl"><Name>Today</Name>
                    <MenuItemName>SamplePartOpen</MenuItemName><MenuItemType>Display</MenuItemType>
                    <Visible>Yes</Visible><Enabled></Enabled><Type>MenuFunctionButton</Type>
                    <FormControlExtension><Name>TileButtonControl</Name><ExtensionComponents />
                      <ExtensionProperties><AxFormControlExtensionProperty>
                        <Name>tile</Name><Type>String</Type><Value>SampleTodayTile</Value>
                      </AxFormControlExtensionProperty></ExtensionProperties>
                    </FormControlExtension>
                  </AxFormControl>
                  <AxFormControl><Name>RecordsPart</Name>
                    <FormControlExtension><Name>FormPartControl</Name><ExtensionComponents />
                      <ExtensionProperties><AxFormControlExtensionProperty>
                        <Name>targetName</Name><Type>String</Type><Value>SamplePart</Value>
                      </AxFormControlExtensionProperty></ExtensionProperties>
                    </FormControlExtension>
                  </AxFormControl>
                  <AxFormControl i:type="AxFormReferenceGroupControl"><Name>Owner</Name>
                    <DataSource>Records</DataSource><ReferenceField>Owner</ReferenceField></AxFormControl>
                </Controls></AxFormControl></Controls>
              </Design>
            </AxForm>
            """)!;

        Assert.Equal(4, info.ControlCount);
        Assert.Equal("Records", Assert.Single(info.Properties, p => p.Name == "TitleDataSource").Value);
        var controls = Assert.Single(info.Controls).Children;
        Assert.Equal("SampleTodayTile", controls[0].Tile);
        Assert.Null(controls[0].Part);
        Assert.Equal("Yes", Assert.Single(controls[0].Properties, p => p.Name == "Visible").Value);
        Assert.Equal("", Assert.Single(controls[0].Properties, p => p.Name == "Enabled").Value);
        Assert.Equal("SamplePart", controls[1].Part);
        Assert.Equal("SamplePartOpen", controls[0].MenuItemName);
        Assert.Equal("Display", controls[0].MenuItemType);
        var extension = Assert.Single(controls[1].Properties, p => p.Name == "FormControlExtension");
        var properties = Assert.Single(extension.Children, p => p.Name == "ExtensionProperties");
        var binding = Assert.Single(properties.Children);
        Assert.Equal("targetName", Assert.Single(binding.Children, p => p.Name == "Name").Value);
        Assert.Equal("SamplePart", Assert.Single(binding.Children, p => p.Name == "Value").Value);
        Assert.Equal("Owner", controls[2].ReferenceField);
        Assert.Equal("Records", controls[2].DataSource);
        Assert.DoesNotContain(info.Properties, p => p.Name is "Controls" or "Methods");
        Assert.DoesNotContain(info.Controls[0].Properties, p => p.Name is "Controls" or "Methods");
    }

    [Fact]
    public void Navigation_bindings_ignore_other_extensions_and_keep_direct_property_fallback()
    {
        var info = FormDesignReader.Parse("""
            <AxForm><Design><Controls>
              <AxFormControl><Name>Other</Name><FormControlExtension><Name>OtherControl</Name>
                <ExtensionProperties><AxFormControlExtensionProperty>
                  <Name>tile</Name><Value>NotATile</Value>
                </AxFormControlExtensionProperty></ExtensionProperties>
              </FormControlExtension></AxFormControl>
              <AxFormControl><Name>Direct</Name><Tile>LegacyTile</Tile><Part>LegacyPart</Part></AxFormControl>
            </Controls></Design></AxForm>
            """)!;

        Assert.Null(info.Controls[0].Tile);
        Assert.Null(info.Controls[0].Part);
        Assert.Equal("LegacyTile", info.Controls[1].Tile);
        Assert.Equal("LegacyPart", info.Controls[1].Part);
    }

    [Fact]
    public void Reads_control_overrides_from_source_code_not_form_or_datasource_methods()
    {
        var doc = System.Xml.Linq.XDocument.Parse(Xml);
        doc.Root!.Add(new System.Xml.Linq.XElement("SourceCode",
            System.Xml.Linq.XElement.Parse("""
                <Methods><Method><Name>run</Name></Method></Methods>
                """),
            System.Xml.Linq.XElement.Parse("""
                <DataSources><DataSource><Name>Msg</Name><Methods><Method><Name>active</Name></Method></Methods></DataSource></DataSources>
                """)));
        var sig = new FormMethodSignature("clicked", "void");
        FormMethodScaffolder.InjectControlMethod(doc, "OpenBtn", sig, "        super();", false);
        FormMethodScaffolder.InjectControlMethod(doc, "Msg_Text",
            new FormMethodSignature("modified", "boolean"), null, false);

        var info = FormDesignReader.Parse(doc.ToString())!;
        Assert.Empty(info.Controls[0].Methods);
        Assert.Equal("clicked", Assert.Single(Assert.Single(info.Controls[0].Children).Methods));
        Assert.Equal("modified", Assert.Single(info.Controls[1].Methods));
        Assert.Equal(3, info.ControlCount);
    }
}
