using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --category label-is-text</c>: a Label, HelpText or Caption property (or a form
/// control's Text) that holds plain text. xppbp reports BPErrorLabelIsText or BPErrorHelpIsText.
/// </summary>
public sealed class LabelIsTextLintTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-labeltext-lint-{Guid.NewGuid():N}", "Fleet", "Fleet");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_model))!, recursive: true); } catch { }
    }

    private void Write(string folder, string name, string xml)
    {
        Directory.CreateDirectory(Path.Combine(_model, folder));
        File.WriteAllText(Path.Combine(_model, folder, name + ".xml"), xml);
    }

    private IReadOnlyList<D365FO.Core.Index.LintHit> Run() => AotFileLint.LabelPropertiesWithText([("Fleet", _model)]);

    [Fact]
    public void Text_in_a_table_label_and_a_field_help_text_is_reported_with_its_moniker()
    {
        Write("AxTable", "FmVehicle", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicle</Name>
              <Label>Vehicles</Label>
              <Fields>
                <AxTableField xmlns="" i:type="AxTableFieldString">
                  <Name>VIN</Name>
                  <HelpText>The vehicle identification number</HelpText>
                  <Label>@Fleet:VIN</Label>
                </AxTableField>
                <AxTableField xmlns="" i:type="AxTableFieldString">
                  <Name>Make</Name>
                  <Label>@SYS10307</Label>
                </AxTableField>
              </Fields>
            </AxTable>
            """);

        var hits = Run().OrderBy(h => h.TargetName).ToList();

        Assert.Equal(2, hits.Count);
        Assert.Equal("FmVehicle", hits[0].TargetName);
        Assert.Contains("Label is the text 'Vehicles'", hits[0].Detail);
        Assert.Contains("BPErrorLabelIsText", hits[0].Detail);
        Assert.Equal("FmVehicle.VIN", hits[1].TargetName);
        Assert.Contains("BPErrorHelpIsText", hits[1].Detail);
        Assert.Equal("FmVehicle", LintRules.ObjectOf(hits[1].TargetName));
    }

    [Fact]
    public void A_form_control_text_and_design_caption_are_read()
    {
        Write("AxForm", "FmVehicleForm", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance" xmlns="Microsoft.Dynamics.AX.Metadata.V6">
              <Name>FmVehicleForm</Name>
              <Design>
                <Caption>Vehicle list</Caption>
                <Controls>
                  <AxFormControl xmlns="" i:type="AxFormButtonControl">
                    <Name>RefreshButton</Name>
                    <Text>Refresh</Text>
                  </AxFormControl>
                  <AxFormControl xmlns="" i:type="AxFormStringControl">
                    <Name>VinFilter</Name>
                    <Label>@Fleet:VIN</Label>
                  </AxFormControl>
                </Controls>
              </Design>
            </AxForm>
            """);

        var targets = Run().Select(h => h.TargetName).Order().ToList();

        // The design has no Name of its own, so its caption belongs to the form.
        Assert.Equal(["FmVehicleForm", "FmVehicleForm.RefreshButton"], targets);
    }

    [Fact]
    public void Reports_label_ids_and_empty_values_are_left_alone()
    {
        // Report values are RDL expressions, not label ids.
        Write("AxReport", "FmVehicleReport", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxReport xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleReport</Name>
              <Caption>=Labels!@SYS12345</Caption>
            </AxReport>
            """);
        Write("AxEnum", "FmVehicleType", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxEnum xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleType</Name>
              <Label>@Fleet:VehicleType</Label>
              <EnumValues>
                <AxEnumValue>
                  <Name>Car</Name>
                  <Label></Label>
                </AxEnumValue>
              </EnumValues>
            </AxEnum>
            """);
        // Text outside a form control is not a label property.
        Write("AxMenuItemDisplay", "FmVehicleForm", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxMenuItemDisplay xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleForm</Name>
              <Label>@Fleet:Vehicles</Label>
              <Text>not a label property here</Text>
            </AxMenuItemDisplay>
            """);

        Assert.Empty(Run());
    }

    [Fact]
    public void The_category_is_registered_as_an_error()
    {
        Assert.Contains(AotFileLint.LabelIsText, LintRules.All);
        Assert.Equal("error", LintRules.Meta[AotFileLint.LabelIsText].Level);
    }

    // xppbp passes a label with no letter in it (shipped fields use "-" and "20"), but not such a HelpText.
    [Fact]
    public void A_label_without_a_letter_is_left_alone_but_a_help_text_is_not()
    {
        Write("AxTable", "FmVehicle", """
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicle</Name>
              <Fields>
                <AxTableField xmlns="" i:type="AxTableFieldString">
                  <Name>Separator</Name>
                  <HelpText>-</HelpText>
                  <Label>-</Label>
                </AxTableField>
                <AxTableField xmlns="" i:type="AxTableFieldInt">
                  <Name>Age</Name>
                  <Label>20</Label>
                </AxTableField>
              </Fields>
            </AxTable>
            """);

        Assert.Contains("BPErrorHelpIsText", Assert.Single(Run()).Detail);
    }

    [Fact]
    public void A_finding_xppbp_does_not_report_names_no_moniker()
    {
        Write("AxEnum", "FmVehicleType", """
            <AxEnum>
              <Name>FmVehicleType</Name>
              <Label>Vehicle type</Label>
              <EnumValues><AxEnumValue><Name>Car</Name><Label>Car</Label></AxEnumValue></EnumValues>
            </AxEnum>
            """);
        Write("AxMenuItemDisplay", "FmVehicleForm", "<AxMenuItemDisplay><Name>FmVehicleForm</Name><Label>Vehicles</Label></AxMenuItemDisplay>");

        var hits = Run();

        Assert.Equal(3, hits.Count);
        Assert.Contains("BPErrorLabelIsText", hits.Single(h => h.TargetName == "FmVehicleType").Detail);
        Assert.DoesNotContain("BPError", hits.Single(h => h.TargetName == "FmVehicleType.Car").Detail);
        Assert.DoesNotContain("BPError", hits.Single(h => h.TargetName == "FmVehicleForm").Detail);
    }

    [Fact]
    public void A_control_a_form_extension_adds_is_read_and_stays_with_its_extension_object()
    {
        Write("AxFormExtension", "FmVehicleForm.Fleet", """
            <AxFormExtension xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleForm.Fleet</Name>
              <Controls>
                <AxFormExtensionControl xmlns="">
                  <Name>FormExtensionControlqwd1</Name>
                  <FormControl xmlns="" i:type="AxFormButtonControl">
                    <Name>RefreshButton</Name>
                    <Text>Refresh</Text>
                  </FormControl>
                  <Parent>ActionPane</Parent>
                </AxFormExtensionControl>
              </Controls>
            </AxFormExtension>
            """);

        var hits = new Dictionary<string, IReadOnlyList<D365FO.Core.Index.LintHit>> { [AotFileLint.LabelIsText] = Run() };

        Assert.Equal("FmVehicleForm.Fleet.RefreshButton", Assert.Single(hits[AotFileLint.LabelIsText]).TargetName);
        // --object and --changed name the extension as its file is named.
        Assert.Single(LintRules.Filter(hits, null, ["FmVehicleForm.Fleet"])[AotFileLint.LabelIsText]);
        Assert.Single(LintRules.Filter(hits, null, ["FmVehicleForm"])[AotFileLint.LabelIsText]);
        Assert.Empty(LintRules.Filter(hits, null, ["FmVehicleForm.Flee"])[AotFileLint.LabelIsText]);
    }
}
