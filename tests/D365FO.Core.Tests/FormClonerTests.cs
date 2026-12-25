using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.FormPatterns;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Issue #164 / R5 — cloning a reference form under a new name.
/// </summary>
/// <remarks>
/// The fixture mirrors the shape of a real shipped form: the root name, the X++ class
/// declaration, a datasource entry under <c>&lt;SourceCode&gt;</c> (where override methods live),
/// the design datasource, the design's own <c>DataSource</c>/<c>TitleDataSource</c> properties
/// (first-level children of <c>&lt;Design&gt;</c>, so they carry an explicit <c>xmlns=""</c> where
/// the control-level ones inherit it), and a control pointing at the datasource by name. Verified
/// against
/// <c>ApplicationSuite\Foundation\AxForm\CustGroup.xml</c> on a live installation — a 16 KB form
/// where the clone differs from the source on exactly the intended lines and is byte-identical
/// everywhere else.
/// </remarks>
public class FormClonerTests
{
    private const string Source = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>CustGroup</Name>
        	<SourceCode>
        		<Methods>
        			<Method>
        				<Name>classDeclaration</Name>
        				<Source>[Form] public class CustGroup extends FormRun { void go() { formStr(CustGroup); } }</Source>
        			</Method>
        		</Methods>
        		<DataSources xmlns="">
        			<DataSource>
        				<Name>CustGroup</Name>
        				<Methods />
        			</DataSource>
        		</DataSources>
        	</SourceCode>
        	<DataSources>
        		<AxFormDataSource>
        			<Name>CustGroup</Name>
        			<Table>CustGroup</Table>
        		</AxFormDataSource>
        		<AxFormDataSource>
        			<Name>CustTrans</Name>
        			<Table>CustTrans</Table>
        			<JoinSource>CustGroup</JoinSource>
        		</AxFormDataSource>
        	</DataSources>
        	<Design>
        		<DataSource xmlns="">CustGroup</DataSource>
        		<TitleDataSource xmlns="">CustGroup</TitleDataSource>
        		<AxFormControl xmlns="" i:type="AxFormStringControl">
        			<Name>Grid_CustGroupId</Name>
        			<DataField>CustGroupId</DataField>
        			<DataSource>CustGroup</DataSource>
        		</AxFormControl>
        	</Design>
        </AxForm>
        """;

    private static Dictionary<string, string> Rebind(string from, string to) => new() { [from] = to };

    [Fact]
    public void The_clone_takes_the_new_name_everywhere_the_form_names_itself()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup");

        Assert.Contains("<Name>ConVehicleGroup</Name>", result.Xml);
        Assert.Contains("public class ConVehicleGroup extends FormRun", result.Xml);
        Assert.Contains("formStr(ConVehicleGroup)", result.Xml);
        Assert.DoesNotContain("public class CustGroup", result.Xml);
    }

    [Fact]
    public void Without_a_rebind_the_datasource_still_points_at_the_original_table()
    {
        // Cloning is not rebinding. A clone of a CustGroup form is still bound to CustGroup
        // unless the caller says otherwise.
        var result = FormCloner.Clone(Source, "ConVehicleGroup");

        Assert.Contains("<Table>CustGroup</Table>", result.Xml);
        Assert.Empty(result.Rebound);
    }

    [Fact]
    public void A_rebind_moves_the_table_the_datasource_and_every_control_that_names_it()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Contains("<Table>ConVehicleGroupTable</Table>", result.Xml);
        Assert.Contains("<DataSource>ConVehicleGroupTable</DataSource>", result.Xml);
        // Both datasource entries: the design one, and the SourceCode one holding overrides.
        Assert.Equal(2, Regex.Matches(result.Xml, "<Name>ConVehicleGroupTable</Name>").Count);
        Assert.Single(result.Rebound);
        Assert.Single(result.RenamedDataSources);
    }

    [Fact]
    public void A_rebind_follows_the_datasource_into_the_design_properties_that_name_it()
    {
        // The design's own DataSource/TitleDataSource are first-level children of <Design>, so
        // they are written as <DataSource xmlns="">. A pattern anchored on the bare "<DataSource>"
        // misses them, and the clone then names a datasource it no longer has — a form that
        // compiles and breaks at runtime. Grounded on a live installation: of 300 shipped
        // ApplicationSuite forms, 128 <DataSource> and 78 <TitleDataSource> nodes carry attributes.
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Contains("<DataSource xmlns=\"\">ConVehicleGroupTable</DataSource>", result.Xml);
        Assert.Contains("<TitleDataSource xmlns=\"\">ConVehicleGroupTable</TitleDataSource>", result.Xml);
        Assert.DoesNotContain("CustGroup</DataSource>", result.Xml);
        Assert.DoesNotContain("CustGroup</TitleDataSource>", result.Xml);
    }

    [Fact]
    public void A_rebind_follows_the_datasource_into_the_join_that_names_it()
    {
        // A joined datasource names its parent by datasource name, so renaming the parent has to
        // reach the join too — otherwise the child joins to something that no longer exists.
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Contains("<JoinSource>ConVehicleGroupTable</JoinSource>", result.Xml);
    }

    [Fact]
    public void A_tag_that_merely_starts_with_a_matched_element_name_is_not_rewritten()
    {
        // The alternation must not let "DataSource" bleed into "DataSourceLinks" and friends.
        var withLinks = Source.Replace(
            "<JoinSource>CustGroup</JoinSource>",
            "<JoinSource>CustGroup</JoinSource><DataSourceLinks>CustGroup</DataSourceLinks>");

        var result = FormCloner.Clone(withLinks, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Contains("<DataSourceLinks>CustGroup</DataSourceLinks>", result.Xml);
    }

    [Fact]
    public void A_rebind_leaves_no_control_or_design_node_naming_the_old_datasource()
    {
        // The whole-document guarantee behind the case above: after a rebind that renamed the
        // datasource, nothing anywhere still refers to the old name.
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        var stillNamingOld = XDocument.Parse(result.Xml)
            .Descendants()
            .Where(e => e.Value.Trim() == "CustGroup" && !e.HasElements)
            .Select(e => e.Name.LocalName)
            .ToList();

        Assert.Empty(stillNamingOld);
    }

    [Fact]
    public void The_form_is_renamed_before_the_rebind_so_the_root_never_takes_the_table_name()
    {
        // Load-bearing ordering. The form, its datasource and its table are all called
        // "CustGroup" here — which is the normal case — so a rebind that ran first would rename
        // the form itself to the new table's name.
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        var root = XDocument.Parse(result.Xml).Root!;
        Assert.Equal("ConVehicleGroup", root.Elements().First(e => e.Name.LocalName == "Name").Value);
    }

    [Fact]
    public void Everything_else_is_left_alone()
    {
        // The reason this is string surgery and not a round-trip: an AxForm's Design subtree is
        // written in the empty namespace with i:type on every control, and loading it into an
        // XDocument and writing it back rewrites namespace declarations nobody asked to change.
        var result = FormCloner.Clone(Source, "ConVehicleGroup");

        Assert.Contains("<AxFormControl xmlns=\"\" i:type=\"AxFormStringControl\">", result.Xml);
        Assert.Contains("<DataField>CustGroupId</DataField>", result.Xml);

        // Three self-references changed and nothing else, so the length moves by exactly that.
        var delta = ("ConVehicleGroup".Length - "CustGroup".Length) * 3;
        Assert.Equal(Source.Length + delta, result.Xml.Length);
    }

    [Fact]
    public void A_control_name_that_merely_contains_the_form_name_is_not_touched()
    {
        // Form names are short and appear inside unrelated identifiers. A blind replace would
        // rename Grid_CustGroupId and the DataField with it.
        var result = FormCloner.Clone(Source, "ConVehicleGroup");

        Assert.Contains("<Name>Grid_CustGroupId</Name>", result.Xml);
        Assert.Contains("<DataField>CustGroupId</DataField>", result.Xml);
    }

    [Fact]
    public void A_rebind_of_a_table_no_datasource_uses_is_reported_rather_than_silently_ignored()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("VendTable", "ConVendorTable"));

        Assert.Empty(result.Rebound);
        Assert.Contains(result.Warnings, w => w.Contains("No datasource is bound to 'VendTable'"));
    }

    [Fact]
    public void A_rebind_warns_that_the_bound_fields_were_not_checked()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Contains(result.Warnings, w => w.Contains("validate references"));
    }

    [Fact]
    public void Every_clone_warns_about_the_references_it_cannot_reach()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup");

        Assert.Contains(result.Warnings, w => w.Contains("menu items"));
    }

    [Fact]
    public void Cloning_onto_the_same_name_is_refused()
        => Assert.Throws<FormCloneException>(() => FormCloner.Clone(Source, "CustGroup"));

    [Fact]
    public void A_document_that_is_not_a_form_is_refused()
    {
        Assert.Throws<FormCloneException>(() =>
            FormCloner.Clone("<AxTable><Name>CustTable</Name></AxTable>", "ConVehicle"));
        Assert.Throws<FormCloneException>(() =>
            FormCloner.Clone("<AxForm></AxForm>", "ConVehicle"));
    }

    [Fact]
    public void The_clone_is_still_well_formed_and_still_a_form()
    {
        var result = FormCloner.Clone(Source, "ConVehicleGroup", Rebind("CustGroup", "ConVehicleGroupTable"));

        Assert.Equal("AxForm", XDocument.Parse(result.Xml).Root!.Name.LocalName);
    }

    // ---- stale controls and quick filters (gaps 18, 51) ----

    private const string GridForm = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>FmCustomer</Name>
        	<SourceCode>
        		<Methods />
        		<DataControls xmlns="">
        			<Control>
        				<Name>Grid_Name</Name>
        				<Methods />
        			</Control>
        		</DataControls>
        	</SourceCode>
        	<DataSources>
        		<AxFormDataSource>
        			<Name>FmCustomer</Name>
        			<Table>FmCustomer</Table>
        		</AxFormDataSource>
        	</DataSources>
        	<Design>
        		<Controls xmlns="">
        			<AxFormControl i:type="AxFormGroupControl">
        				<Name>Filter</Name>
        				<Controls>
        					<AxFormControl>
        						<Name>QuickFilterControl</Name>
        						<FormControlExtension>
        							<Name>QuickFilterControl</Name>
        							<ExtensionProperties>
        								<AxFormControlExtensionProperty>
        									<Name>targetControlName</Name>
        									<Type>String</Type>
        									<Value>Grid</Value>
        								</AxFormControlExtensionProperty>
        								<AxFormControlExtensionProperty>
        									<Name>defaultColumnName</Name>
        									<Type>String</Type>
        									<Value>Grid_Name</Value>
        								</AxFormControlExtensionProperty>
        							</ExtensionProperties>
        						</FormControlExtension>
        					</AxFormControl>
        				</Controls>
        			</AxFormControl>
        			<AxFormControl i:type="AxFormGridControl">
        				<Name>Grid</Name>
        				<Controls>
        					<AxFormControl i:type="AxFormStringControl">
        						<Name>Grid_Name</Name>
        						<FormControlExtension i:nil="true" />
        						<DataField>Name</DataField>
        						<DataSource>FmCustomer</DataSource>
        					</AxFormControl>
        					<AxFormControl i:type="AxFormStringControl">
        						<Name>Grid_Code</Name>
        						<DataField>Code</DataField>
        						<DataSource>FmCustomer</DataSource>
        					</AxFormControl>
        				</Controls>
        			</AxFormControl>
        		</Controls>
        	</Design>
        </AxForm>
        """;

    private static IReadOnlySet<string>? SizeFields(string table) =>
        string.Equals(table, "FmSize", StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Code" }
            : null;

    [Fact]
    public void Stale_controls_are_reported_and_kept_unless_asked_to_remove_them()
    {
        var kept = FormCloner.Clone(GridForm, "FmSize", Rebind("FmCustomer", "FmSize"), SizeFields);
        Assert.Equal(["Grid_Name (FmSize.Name)"], kept.StaleControls);
        Assert.Empty(kept.RemovedControls!);
        Assert.Contains("<Name>Grid_Name</Name>", kept.Xml);

        var removed = FormCloner.Clone(GridForm, "FmSize", Rebind("FmCustomer", "FmSize"), SizeFields, removeStaleControls: true);
        Assert.Equal(["Grid_Name (FmSize.Name)"], removed.RemovedControls);
        Assert.Empty(removed.StaleControls!);
        Assert.DoesNotContain("<Name>Grid_Name</Name>", removed.Xml);
        Assert.Contains("<Name>Grid_Code</Name>", removed.Xml);
        Assert.DoesNotContain("<Control>", removed.Xml);
        Assert.Contains(removed.Warnings, w => w.Contains("override methods of Grid_Name", StringComparison.Ordinal));

        var doc = System.Xml.Linq.XDocument.Parse(removed.Xml);
        Assert.Single(doc.Descendants("AxFormControl"), e => (string?)e.Element("Name") == "Grid_Code");
    }

    [Fact]
    public void A_removed_default_column_moves_to_the_first_field_column_of_the_grid()
    {
        var result = FormCloner.Clone(GridForm, "FmSize", Rebind("FmCustomer", "FmSize"), SizeFields, removeStaleControls: true);

        Assert.Equal(["QuickFilterControl.defaultColumnName: Grid_Name -> Grid_Code"], result.QuickFilters);
        Assert.Contains("<Value>Grid_Code</Value>", result.Xml);
        Assert.Contains("<Value>Grid</Value>", result.Xml);
    }

    [Fact]
    public void A_quick_filter_target_the_form_lacks_is_reported_and_left_alone()
    {
        var source = GridForm.Replace("<Value>Grid</Value>", "<Value>OldGrid</Value>");

        var result = FormCloner.Clone(source, "FmCopy");

        Assert.Equal(["QuickFilterControl.targetControlName: OldGrid"], result.QuickFilters);
        Assert.Contains("<Value>OldGrid</Value>", result.Xml);
        Assert.Contains(result.Warnings, w => w.Contains("OldGrid", StringComparison.Ordinal));
    }
}
