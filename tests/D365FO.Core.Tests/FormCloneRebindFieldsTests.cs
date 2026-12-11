using System.Xml.Linq;
using D365FO.Core.FormPatterns;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate form-clone --rebind</c> drops the datasource fields the new table does not have and
/// reports the controls still bound to them; <c>--caption</c> sets the design caption.
/// </summary>
public class FormCloneRebindFieldsTests
{
    // LF whatever the checkout's line endings, so the tests that edit the text match it.
    private static readonly string Source = SourceText.ReplaceLineEndings("\n");

    private const string SourceText = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>OldImportForm</Name>
        	<DataSources>
        		<AxFormDataSource xmlns="">
        			<Name>OldHeader</Name>
        			<Table>OldHeader</Table>
        			<Fields>
        				<AxFormDataSourceField>
        					<DataField>ImportId</DataField>
        				</AxFormDataSourceField>
        				<AxFormDataSourceField>
        					<DataField>OldOnly</DataField>
        				</AxFormDataSourceField>
        				<AxFormDataSourceField>
        					<DataField>RecId</DataField>
        				</AxFormDataSourceField>
        				<AxFormDataSourceField>
        					<DataField>TableId</DataField>
        				</AxFormDataSourceField>
        			</Fields>
        			<ReferencedDataSources>
        				<AxFormReferencedDataSource>
        					<Name>CustTable</Name>
        					<Fields>
        						<AxFormDataSourceField>
        							<DataField>OldOnly</DataField>
        						</AxFormDataSourceField>
        					</Fields>
        				</AxFormReferencedDataSource>
        			</ReferencedDataSources>
        			<AllowCreate>No</AllowCreate>
        		</AxFormDataSource>
        		<AxFormDataSource xmlns="">
        			<Name>Other</Name>
        			<Table>Other</Table>
        			<Fields>
        				<AxFormDataSourceField>
        					<DataField>OldOnly</DataField>
        				</AxFormDataSourceField>
        			</Fields>
        		</AxFormDataSource>
        	</DataSources>
        	<Design>
        		<Caption xmlns="">@Old:Caption</Caption>
        		<DataSource xmlns="">OldHeader</DataSource>
        		<Controls xmlns="">
        			<AxFormControl xmlns="" i:type="AxFormGridControl">
        				<Name>HeaderGrid</Name>
        				<DataSource>OldHeader</DataSource>
        				<Controls>
        					<AxFormControl xmlns="" i:type="AxFormStringControl">
        						<Name>HeaderGrid_ImportId</Name>
        						<DataField>ImportId</DataField>
        					</AxFormControl>
        					<AxFormControl xmlns="" i:type="AxFormStringControl">
        						<Name>HeaderGrid_OldOnly</Name>
        						<DataField>OldOnly</DataField>
        					</AxFormControl>
        				</Controls>
        			</AxFormControl>
        			<AxFormControl xmlns="" i:type="AxFormStringControl">
        				<Name>Other_OldOnly</Name>
        				<DataField>OldOnly</DataField>
        				<DataSource>Other</DataSource>
        			</AxFormControl>
        		</Controls>
        	</Design>
        </AxForm>
        """;

    private static readonly Dictionary<string, string> Rebind = new() { ["OldHeader"] = "NewHeader" };

    private static IReadOnlySet<string>? Fields(string table) => table switch
    {
        "NewHeader" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ImportId", "RecId" },
        _ => null,
    };

    private static XElement DataSource(string xml, string name) =>
        XDocument.Parse(xml).Descendants("AxFormDataSource").Single(d => d.Element("Name")!.Value == name);

    [Fact]
    public void A_rebound_datasource_loses_the_fields_its_new_table_does_not_have()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", Rebind, Fields);

        var fields = DataSource(result.Xml, "NewHeader").Element("Fields")!.Elements()
            .Select(f => f.Element("DataField")!.Value).ToArray();
        // TableId is a kernel field the table does not declare: it stays, as on every shipped datasource.
        Assert.Equal(new[] { "ImportId", "RecId", "TableId" }, fields);
        Assert.Equal(new[] { "NewHeader.OldOnly" }, result.DroppedFields);
        Assert.Contains(result.Warnings, w => w.Contains("Removed 1 datasource field"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("were not checked"));
    }

    [Fact]
    public void Referenced_datasources_other_datasources_and_the_rest_of_the_datasource_are_left_alone()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", Rebind, Fields);

        var header = DataSource(result.Xml, "NewHeader");
        Assert.Equal("OldOnly", header.Descendants("AxFormReferencedDataSource").Single().Descendants("DataField").Single().Value);
        Assert.Equal("No", header.Element("AllowCreate")!.Value);
        Assert.Equal("OldOnly", DataSource(result.Xml, "Other").Descendants("DataField").Single().Value);
    }

    [Fact]
    public void Controls_bound_to_a_missing_field_are_reported_through_their_containers_datasource()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", Rebind, Fields);

        // HeaderGrid_OldOnly has no DataSource of its own: it takes its grid's. Other_OldOnly is
        // bound to a datasource that was not rebound.
        Assert.Equal(new[] { "HeaderGrid_OldOnly (NewHeader.OldOnly)" }, result.StaleControls);
        Assert.Contains(result.Warnings, w => w.Contains("remove-control") && w.Contains("HeaderGrid_OldOnly"));
        Assert.Contains("<Name>HeaderGrid_OldOnly</Name>", result.Xml);
    }

    [Fact]
    public void A_table_that_is_not_in_the_index_is_reported_and_its_fields_are_kept()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", new Dictionary<string, string> { ["OldHeader"] = "Unknown" }, Fields);

        Assert.Equal(4, DataSource(result.Xml, "Unknown").Element("Fields")!.Elements().Count());
        Assert.Empty(result.DroppedFields!);
        Assert.Contains(result.Warnings, w => w.Contains("'Unknown' is not in the index"));
    }

    [Fact]
    public void Without_a_field_lookup_nothing_is_dropped_and_the_old_warning_stays()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", Rebind);

        Assert.Equal(4, DataSource(result.Xml, "NewHeader").Element("Fields")!.Elements().Count());
        Assert.Contains(result.Warnings, w => w.Contains("were not checked"));
    }

    [Fact]
    public void Caption_replaces_the_design_caption_and_keeps_its_namespace()
    {
        var result = FormCloner.Clone(Source, "NewImportForm", caption: "@New:Caption & more");

        Assert.Contains("<Caption xmlns=\"\">@New:Caption &amp; more</Caption>", result.Xml);
        Assert.DoesNotContain("@Old:Caption", result.Xml);
        Assert.Equal("@New:Caption & more",
            XDocument.Parse(result.Xml).Root!.Element("Design")!.Element("Caption")!.Value);
    }

    [Fact]
    public void Caption_is_inserted_in_contract_order_when_the_design_has_none()
    {
        var noCaption = Source.Replace("\t\t<Caption xmlns=\"\">@Old:Caption</Caption>\n", "")
                              .Replace("<Design>\n", "<Design>\n\t\t<AlignChild xmlns=\"\">No</AlignChild>\n");
        Assert.DoesNotContain("<Caption", noCaption);

        var result = FormCloner.Clone(noCaption, "NewImportForm", caption: "@New:Caption");

        var design = XDocument.Parse(result.Xml).Root!.Element("Design")!;
        Assert.Equal(new[] { "AlignChild", "Caption", "DataSource", "Controls" },
            design.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Contains("\t\t<Caption xmlns=\"\">@New:Caption</Caption>", result.Xml);
    }

    [Fact]
    public void A_CRLF_form_keeps_CRLF_where_fields_are_dropped_and_the_caption_is_inserted()
    {
        var crlf = Source.Replace("\t\t<Caption xmlns=\"\">@Old:Caption</Caption>\n", "").ReplaceLineEndings("\r\n");

        var result = FormCloner.Clone(crlf, "NewImportForm", Rebind, Fields, caption: "@New:Caption");

        Assert.DoesNotMatch("[^\r]\n", result.Xml);
        Assert.Contains("<Design>\r\n\t\t<Caption xmlns=\"\">@New:Caption</Caption>\r\n\t\t<DataSource", result.Xml);
        Assert.Equal(new[] { "NewHeader.OldOnly" }, result.DroppedFields);
    }
}
