using D365FO.Core.FormPatterns;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Coverage for the form-pattern catalog and structural validator (FP001-FP010)
/// ported from the upstream MCP form pattern engine: catalog integrity,
/// rule-by-rule detection, and a golden gate proving every form the CLI's own
/// scaffolder emits passes its declared pattern without structural errors.
/// </summary>
public class FormPatternValidatorTests
{
    // ── Catalog integrity ────────────────────────────────────────────────────

    [Fact]
    public void Catalog_ids_and_xml_names_are_unique()
    {
        var patternKeys = FormPatternCatalog.Patterns
            .SelectMany(p => new[] { p.Id, p.XmlName }.Concat(p.XmlAliases ?? Array.Empty<string>()))
            .Select(k => k.ToLowerInvariant())
            .ToList();
        Assert.Equal(patternKeys.Distinct().Count(), patternKeys.Distinct().Count());
        Assert.Equal(FormPatternCatalog.Patterns.Select(p => p.Id).Distinct().Count(), FormPatternCatalog.Patterns.Count);
        Assert.Equal(FormPatternCatalog.SubPatterns.Select(p => p.Id).Distinct().Count(), FormPatternCatalog.SubPatterns.Count);
    }

    [Fact]
    public void Catalog_variants_reference_existing_parents()
    {
        foreach (var p in FormPatternCatalog.Patterns.Where(p => p.VariantOf is not null))
            Assert.NotNull(FormPatternCatalog.ResolveExact(p.VariantOf));
    }

    [Fact]
    public void Allowed_sub_patterns_in_node_specs_exist_in_catalog()
    {
        static IEnumerable<NodeSpec> Flatten(IEnumerable<NodeSpec> specs)
            => specs.SelectMany(s => new[] { s }.Concat(Flatten(s.Children ?? Array.Empty<NodeSpec>())));

        var all = FormPatternCatalog.Patterns.SelectMany(p => Flatten(p.Root))
            .Concat(FormPatternCatalog.SubPatterns.SelectMany(sp => Flatten(sp.Root)));
        foreach (var node in all)
            foreach (var name in node.AllowedSubPatterns ?? Array.Empty<string>())
                Assert.NotNull(FormPatternCatalog.ResolveSubPattern(name));
    }

    [Fact]
    public void Resolve_accepts_free_text_aliases()
    {
        Assert.Equal("DetailsMaster", FormPatternCatalog.Resolve("master")!.Id);
        Assert.Equal("DetailsTransaction", FormPatternCatalog.Resolve("details transaction")!.Id);
        Assert.Equal("TableOfContents", FormPatternCatalog.Resolve("toc")!.Id);
        Assert.Equal("SimpleListDetails", FormPatternCatalog.Resolve("simple list details")!.Id);
        Assert.Null(FormPatternCatalog.Resolve("nonsense-xyz"));
    }

    [Fact]
    public void Resolve_maps_bare_factbox_to_grid_variant()
    {
        // Bare "FactBox" must not silently degrade; grid is the common variant.
        Assert.Equal("FormPartFactboxGrid", FormPatternCatalog.Resolve("FactBox")!.Id);
        Assert.Equal("FormPartFactboxGrid", FormPatternCatalog.Resolve("fact box")!.Id);
        // The card variant stays an explicit ask via its exact alias.
        Assert.Equal("FormPartFactboxCard", FormPatternCatalog.Resolve("FactBoxCard")!.Id);
    }

    [Fact]
    public void ResolveExact_rejects_fuzzy_names_the_validator_must_not_accept()
    {
        Assert.NotNull(FormPatternCatalog.ResolveExact("SimpleList"));
        Assert.NotNull(FormPatternCatalog.ResolveExact("simplelist")); // case-insensitive
        Assert.Null(FormPatternCatalog.ResolveExact("Simple List"));   // free text is not a serialized name
    }

    [Fact]
    public void A_custom_sub_pattern_is_a_warning_as_in_visual_studio()
    {
        var xml = XppScaffolder.Form("FmToc", "FmVehicle", FormPattern.TableOfContents, "@X",
            gridFields: new[] { "VIN" }, sections: new[] { new FormSectionSpec("TabPageGeneral", "General") });
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        var group = doc.Descendants().First(e => (string?)e.Element("Name") == "TabPageGeneralFieldsGroup");
        group.Add(new System.Xml.Linq.XElement("Pattern", "Custom"));

        var violations = FormPatternValidator.ValidateXml(doc.ToString()).Violations;

        var custom = Assert.Single(violations, v => v.Rule == "FP001");
        Assert.Equal("warning", custom.Severity);
        Assert.Contains("BPWarningFormDesignOrControlsWithCustomPattern", custom.Excerpt);
    }

    [Fact]
    public void ToolbarList_1_2_is_a_catalog_version()
        => Assert.Contains("1.2", FormPatternCatalog.ResolveSubPattern("ToolbarList")!.Versions);

    // ── Validator rules ──────────────────────────────────────────────────────

    private static string Form(string design, int dataSources = 1, string name = "TestForm")
    {
        var ds = string.Join("\n", Enumerable.Range(1, dataSources).Select(i =>
            $"<AxFormDataSource xmlns=\"\"><Name>Ds{i}</Name><Table>CustTable</Table></AxFormDataSource>"));
        return $"""
<?xml version="1.0" encoding="utf-8"?>
<AxForm xmlns:i="http://www.w3.org/2001/XMLSchema-instance" xmlns="">
  <Name>{name}</Name>
  <Design>
{design}
  </Design>
  <DataSources>
{ds}
  </DataSources>
</AxForm>
""";
    }

    // SimpleList's spec is derived from the AOT pattern registry, which makes the
    // custom-filter group a required part (Count="1") where the hand-written catalog
    // had it optional. A fixture without one is not a valid SimpleList form.
    private const string SimpleListDesign = """
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Style>SimpleList</Style>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>CustomFilterGroup</Name><Style>CustomFilter</Style></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
    </Controls>
""";

    [Fact]
    public void Valid_simple_list_form_has_no_errors()
    {
        var report = FormPatternValidator.ValidateXml(Form(SimpleListDesign));
        Assert.False(report.HasErrors, string.Join("; ", report.Violations.Select(v => $"{v.Rule}:{v.Excerpt}")));
        Assert.Equal("SimpleList", report.Pattern);
        Assert.Equal("TestForm", report.FormName);
    }

    [Fact]
    public void FP000_invalid_xml_and_non_axform()
    {
        Assert.Contains(FormPatternValidator.ValidateXml("not xml").Violations, v => v.Rule == "FP000");
        Assert.Contains(FormPatternValidator.ValidateXml("<AxTable/>").Violations, v => v.Rule == "FP000");
    }

    [Fact]
    public void FP001_unknown_pattern_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleListX</Pattern>
    <Controls />
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP001" && v.Severity == "error");
    }

    // ── Shapes Visual Studio builds cleanly (VM: FAB model build) ───────────

    private static IReadOnlyList<FormPatternViolation> Errors(string design)
        => FormPatternValidator.ValidateXml(Form(design)).Violations.Where(v => v.Severity == "error").ToList();

    // VM, xppc / VS build of fresh TOC forms with one control added to the page each: every one
    // failed with "Control '…/TabPageA' has child 'X' which is not allowed at its current location
    // by pattern 'Table of Contents'", and the FieldsFieldGroups group also with "Property
    // 'ColumnsMode' … must have value 'Fill' per pattern 'Fields and Field Groups'".
    private static (System.Xml.Linq.XDocument Doc, System.Xml.Linq.XElement Page) TocPage()
    {
        var doc = System.Xml.Linq.XDocument.Parse(XppScaffolder.Form("ZZTCheckToc", "CustTable", FormPattern.TableOfContents, "@X",
            gridFields: new[] { "AccountNum" }, sections: new[] { new FormSectionSpec("TabPageA", "@SYS1") }));
        return (doc, doc.Descendants("AxFormControl").First(e => (string?)e.Element("Name") == "TabPageA").Element("Controls")!);
    }

    private static System.Xml.Linq.XElement Control(string type, string name, params (string Name, string Value)[] props) => new("AxFormControl",
        new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "type", type),
        new System.Xml.Linq.XElement("Name", name),
        props.Select(p => new System.Xml.Linq.XElement(p.Name, p.Value)));

    [Fact]
    public void A_scaffolded_toc_page_is_clean()
        => Assert.DoesNotContain(FormPatternValidator.ValidateXml(TocPage().Doc.ToString()).Violations, v => v.Severity == "error");

    [Theory]
    [InlineData("AxFormGridControl", "ZZTOnlyGrid")]
    [InlineData("AxFormGroupControl", "ZZTOnlyGroup")]
    public void A_toc_page_takes_its_title_group_and_one_body_and_nothing_else(string type, string name)
    {
        var (doc, page) = TocPage();
        page.Add(Control(type, name));

        var error = Assert.Single(FormPatternValidator.ValidateXml(doc.ToString()).Violations, v => v.Severity == "error");
        Assert.Equal("FP004", error.Rule);
        Assert.EndsWith($"[{name}]", error.Path);
    }

    [Fact]
    public void A_fields_and_field_groups_container_needs_columns_mode_fill()
    {
        var (doc, page) = TocPage();
        var body = page.Elements("AxFormControl").Single(e => (string?)e.Element("Name") == "TabPageAFieldsGroup");
        body.Element("Name")!.AddAfterSelf(new System.Xml.Linq.XElement("Pattern", "FieldsFieldGroups"), new System.Xml.Linq.XElement("PatternVersion", "1.1"));

        var fp011 = Assert.Single(FormPatternValidator.ValidateXml(doc.ToString()).Violations, v => v.Rule == "FP011");
        Assert.Equal("error", fp011.Severity);
        Assert.Contains("ColumnsMode", fp011.Excerpt);

        var repaired = FormPatternRepairer.Repair(doc.ToString(), null);
        Assert.DoesNotContain(repaired.After.Violations, v => v.Rule == "FP011");
    }

    [Fact]
    public void A_toc_page_without_its_title_group_reports_the_title_missing_not_the_body_malformed()
    {
        var (doc, page) = TocPage();
        page.Elements("AxFormControl").Single(e => (string?)e.Element("Name") == "TabPageATitleGroup").Remove();

        var error = Assert.Single(FormPatternValidator.ValidateXml(doc.ToString()).Violations, v => v.Severity == "error");
        Assert.Equal("FP003", error.Rule);
        Assert.Contains("TOCPageTitleGroup", error.Excerpt);
    }

    [Fact]
    public void A_pattern_in_the_registry_but_not_the_catalog_is_a_warning()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleDetails-FastTabsContainer</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls />
"""));
        var fp001 = Assert.Single(report.Violations, v => v.Rule == "FP001");
        Assert.Equal("warning", fp001.Severity);
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void A_guid_field_is_allowed_in_fields_and_field_groups()
        => Assert.Empty(Errors("""
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>Body</Name><Pattern>FieldsFieldGroups</Pattern><PatternVersion>1.1</PatternVersion><ColumnsMode>Fill</ColumnsMode>
        <Controls>
          <AxFormControl xmlns="" i:type="AxFormGuidControl"><Name>RecGuid</Name></AxFormControl>
        </Controls>
      </AxFormControl>
    </Controls>
"""));

    [Fact]
    public void A_field_group_is_allowed_beside_a_dimension_entry_control()
        => Assert.Empty(Errors("""
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>Dims</Name><Pattern>DimensionEntryControl</Pattern><PatternVersion>1.0</PatternVersion>
        <Controls>
          <AxFormControl xmlns="" i:type="AxFormControl"><Name>DimensionEntryControl</Name></AxFormControl>
          <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>Below</Name></AxFormControl>
        </Controls>
      </AxFormControl>
    </Controls>
"""));

    [Fact]
    public void A_dialog_may_have_an_action_pane_and_a_custom_body()
        => Assert.Empty(Errors("""
    <Pattern>Dialog</Pattern>
    <PatternVersion>1.2</PatternVersion>
    <Style>Dialog</Style>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>DialogBody</Name><Pattern>Custom</Pattern></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormButtonGroupControl"><Name>ButtonGroup</Name>
        <Controls>
          <AxFormControl xmlns="" i:type="AxFormCommandButtonControl"><Name>OkButton</Name><Command>OK</Command></AxFormControl>
          <AxFormControl xmlns="" i:type="AxFormCommandButtonControl"><Name>CancelButton</Name><Command>Cancel</Command></AxFormControl>
        </Controls>
      </AxFormControl>
    </Controls>
"""));

    [Fact]
    public void Task_parent_child_in_registry_order_is_not_out_of_order()
        => Assert.DoesNotContain(Errors("""
    <Pattern>TaskParentChild</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>CustomFilters</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormTabControl"><Name>ParentTab</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>Splitter</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormTabControl"><Name>ChildTab</Name></AxFormControl>
    </Controls>
"""), v => v.Rule == "FP005");

    private const string TaskParentChildParts = """
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name><Style>Standard</Style></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormTabControl"><Name>ParentTab</Name>
        <Controls><AxFormControl xmlns="" i:type="AxFormTabPageControl"><Name>ParentPage</Name></AxFormControl></Controls>
      </AxFormControl>
      [BEFORE]
      <AxFormControl xmlns="" i:type="AxFormGroupControl"><Name>Splitter</Name><Style>SplitterHorizontalContainer</Style></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>LinesToolbar</Name><Style>Strip</Style></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormTabControl"><Name>ChildTab</Name>
        <Controls><AxFormControl xmlns="" i:type="AxFormTabPageControl"><Name>ChildPage</Name></AxFormControl></Controls>
      </AxFormControl>
      [AFTER]
""";

    private static string TaskParentChildForm(string before, string after) => Form(
        "<Pattern>TaskParentChild</Pattern><PatternVersion>1.2</PatternVersion><Controls>"
        + TaskParentChildParts.Replace("[BEFORE]", before).Replace("[AFTER]", after) + "</Controls>");

    private static string FooterGroup(string subPattern) =>
        $"<AxFormControl xmlns=\"\" i:type=\"AxFormGroupControl\"><Name>Footer</Name><ColumnsMode>Fill</ColumnsMode><Pattern>{subPattern}</Pattern><PatternVersion>1.1</PatternVersion></AxFormControl>";

    /// <summary>
    /// The optional groups of a shipped TaskParentChild form are told apart by position and by the
    /// splitter's Style: a footer is not the absent filter group, nor the splitter the absent footer.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Task_parent_child_footers_take_their_own_slots(bool parentFooter, bool childFooter)
    {
        var footer = FooterGroup("FieldsFieldGroups");
        var report = FormPatternValidator.ValidateXml(TaskParentChildForm(
            parentFooter ? footer : "", childFooter ? footer.Replace("Footer", "ChildFooter") : ""));

        Assert.False(report.HasErrors, string.Join("; ", report.Violations.Select(v => $"{v.Rule} {v.Path}: {v.Excerpt}")));
        // The version every shipped form declares, and a lines toolbar that is not an application bar.
        Assert.DoesNotContain(report.Violations, v => v.Rule == "FP002" && v.Path == "Design");
        Assert.DoesNotContain(report.Violations, v => v.Rule == "FP009");
    }

    [Fact]
    public void Task_parent_child_without_a_splitter_or_a_lines_tab_is_an_error()
    {
        var full = TaskParentChildForm("", "");
        var doc = System.Xml.Linq.XDocument.Parse(full);
        System.Xml.Linq.XElement Control(System.Xml.Linq.XDocument d, string name) =>
            d.Descendants().First(e => e.Name.LocalName == "Name" && e.Value == name).Parent!;

        Control(doc, "Splitter").Remove();
        Assert.Contains(FormPatternValidator.ValidateXml(doc.ToString()).Violations, v => v.Rule == "FP003" && v.Severity == "error");

        doc = System.Xml.Linq.XDocument.Parse(full);
        Control(doc, "ChildTab").Remove();
        Assert.Contains(FormPatternValidator.ValidateXml(doc.ToString()).Violations, v => v.Rule == "FP003" && v.Severity == "error");
    }

    /// <summary>The registry allows it on this page; the catalog only has no model of it, which FP001 says.</summary>
    [Fact]
    public void A_registry_sub_pattern_the_catalog_does_not_model_is_no_FP007()
    {
        var page = "<Name>ParentPage</Name>";
        var second = "</AxFormControl><AxFormControl xmlns=\"\" i:type=\"AxFormTabPageControl\"><Name>Postings</Name>"
                     + "<Pattern>TabPageTabularFields</Pattern><PatternVersion>1.1</PatternVersion>";
        var report = FormPatternValidator.ValidateXml(TaskParentChildForm("", "").Replace(page, page + second));

        Assert.DoesNotContain(report.Violations, v => v.Rule == "FP007");
        Assert.Contains(report.Violations, v => v.Rule == "FP001" && v.Severity == "warning");
    }

    [Fact]
    public void FP002_unknown_version_is_error_newer_version_is_warning()
    {
        var unknown = FormPatternValidator.ValidateXml(Form(SimpleListDesign.Replace("1.1", "0.9")));
        Assert.Contains(unknown.Violations, v => v.Rule == "FP002" && v.Severity == "error");

        var newer = FormPatternValidator.ValidateXml(Form(SimpleListDesign.Replace("1.1", "9.9")));
        Assert.Contains(newer.Violations, v => v.Rule == "FP002" && v.Severity == "warning");
        Assert.False(newer.HasErrors);
    }

    [Fact]
    public void FP003_missing_required_grid_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP003" && v.Excerpt.Contains("Grid"));
    }

    [Fact]
    public void FP004_disallowed_extra_root_child_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormStaticTextControl"><Name>Rogue</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP004" && v.Excerpt.Contains("StaticText"));
    }

    [Fact]
    public void FP005_grid_before_action_pane_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP005");
    }

    [Fact]
    public void FP006_design_container_requiring_sub_pattern_warns_when_unspecified()
    {
        // A conforming SimpleList whose custom-filter group declares no sub-pattern.
        // The registry marks that part CustomAndQuickFilters, so its absence is the
        // "unspecified container" FP006 is about — and nothing else here is wrong,
        // which is what makes the warning the only finding.
        var report = FormPatternValidator.ValidateXml(Form(SimpleListDesign));

        Assert.Contains(report.Violations, v => v.Rule == "FP006" && v.Severity == "warning");
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void FP001_unknown_sub_pattern_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl">
        <Name>Filters</Name><Style>CustomFilter</Style>
        <Pattern>QuickFiltersAndCustom</Pattern>
      </AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP001" && v.Excerpt.Contains("QuickFiltersAndCustom"));
    }

    [Fact]
    public void FP003_custom_and_quick_filters_without_quick_filter_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl">
        <Name>Filters</Name><Style>CustomFilter</Style>
        <Pattern>CustomAndQuickFilters</Pattern>
        <PatternVersion>1.1</PatternVersion>
      </AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP003" && v.Excerpt.Contains("QuickFilterControl"));
    }

    [Fact]
    public void Quick_filter_extension_control_satisfies_custom_and_quick_filters()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl">
        <Name>Filters</Name><Style>CustomFilter</Style>
        <Pattern>CustomAndQuickFilters</Pattern>
        <PatternVersion>1.1</PatternVersion>
        <Controls>
          <AxFormControl xmlns="">
            <Name>QuickFilterControl</Name>
            <FormControlExtension><Name>QuickFilterControl</Name></FormControlExtension>
          </AxFormControl>
        </Controls>
      </AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
    </Controls>
"""));
        Assert.False(report.HasErrors, string.Join("; ", report.Violations.Select(v => $"{v.Rule}:{v.Excerpt}")));
    }

    [Fact]
    public void FP007_sub_pattern_on_wrong_control_type_is_error()
    {
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl">
        <Name>Grid</Name>
        <Pattern>SidePanel</Pattern>
      </AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations, v => v.Rule == "FP007" && v.Excerpt.Contains("SidePanel"));
    }

    [Fact]
    public void FP007_parent_restricted_sub_pattern_outside_parent_is_error()
    {
        // SidePanel is only valid inside SimpleListDetails
        var report = FormPatternValidator.ValidateXml(Form("""
    <Pattern>SimpleList</Pattern>
    <PatternVersion>1.1</PatternVersion>
    <Controls>
      <AxFormControl xmlns="" i:type="AxFormActionPaneControl"><Name>ActionPane</Name></AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGroupControl">
        <Name>Filters</Name><Style>CustomFilter</Style>
        <Pattern>SidePanel</Pattern>
      </AxFormControl>
      <AxFormControl xmlns="" i:type="AxFormGridControl"><Name>Grid</Name></AxFormControl>
    </Controls>
"""));
        Assert.Contains(report.Violations,
            v => v.Rule == "FP007" && v.Excerpt.Contains("only valid inside"));
    }

    [Fact]
    public void FP008_missing_datasource_warns()
    {
        var report = FormPatternValidator.ValidateXml(Form(SimpleListDesign, dataSources: 0));
        Assert.Contains(report.Violations, v => v.Rule == "FP008" && v.Severity == "warning");
    }

    [Fact]
    public void FP009_design_style_mismatch_warns()
    {
        var report = FormPatternValidator.ValidateXml(Form(SimpleListDesign.Replace(
            "<Style>SimpleList</Style>", "<Style>DetailsFormMaster</Style>")));
        Assert.Contains(report.Violations, v => v.Rule == "FP009" && v.Severity == "warning");
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void FP010_no_pattern_declared_warns()
    {
        var report = FormPatternValidator.ValidateXml(Form("<Controls />"));
        Assert.Contains(report.Violations, v => v.Rule == "FP010" && v.Severity == "warning");
        Assert.False(report.HasErrors);
    }

    // ── Golden gate: the CLI's own templates must pass the validator ─────────

    [Theory]
    [InlineData(FormPattern.SimpleList)]
    [InlineData(FormPattern.SimpleListDetails)]
    [InlineData(FormPattern.DetailsMaster)]
    [InlineData(FormPattern.DetailsTransaction)]
    [InlineData(FormPattern.TaskParentChild)]
    [InlineData(FormPattern.Dialog)]
    [InlineData(FormPattern.TableOfContents)]
    [InlineData(FormPattern.Lookup)]
    [InlineData(FormPattern.ListPage)]
    [InlineData(FormPattern.Workspace)]
    public void Scaffolded_forms_pass_their_declared_pattern(FormPattern pattern)
    {
        var xml = XppScaffolder.Form(
            formName: "FpGateTestForm",
            dataSourceTable: pattern is FormPattern.Dialog or FormPattern.Workspace ? null : "CustTable",
            pattern: pattern,
            caption: null,
            gridFields: new[] { "AccountNum", "CustGroup" },
            sections: Array.Empty<FormSectionSpec>(),
            linesTable: FormLines.Has(pattern) ? "CustTrans" : null);

        var report = FormPatternValidator.ValidateXml(xml);
        Assert.False(report.HasErrors,
            $"{pattern}: " + string.Join("; ", report.Violations
                .Where(v => v.Severity == "error")
                .Select(v => $"{v.Rule} {v.Path}: {v.Excerpt}")));
        // The template must actually declare a known pattern — without it the
        // gate degenerates to FP010 and the structural rules never run.
        Assert.NotNull(report.Pattern);
        Assert.NotNull(FormPatternCatalog.ResolveExact(report.Pattern));
    }

    /// <summary>
    /// The same gate with <c>--section</c> supplied. This used to fail for two patterns
    /// — Dialog wrapped its sections in a Tab (FP004 under the FieldsFieldGroups
    /// sub-pattern) and Workspace declared CustomAndQuickFilters over an empty
    /// &lt;Controls /&gt; (FP003, missing QuickFilterControl) — so
    /// `generate form --pattern Dialog|Workspace --section X` could never be written
    /// while the write gate was enforced.
    /// </summary>
    [Theory]
    [InlineData(FormPattern.SimpleList)]
    [InlineData(FormPattern.SimpleListDetails)]
    [InlineData(FormPattern.DetailsMaster)]
    [InlineData(FormPattern.DetailsTransaction)]
    [InlineData(FormPattern.TaskParentChild)]
    [InlineData(FormPattern.Dialog)]
    [InlineData(FormPattern.TableOfContents)]
    [InlineData(FormPattern.Lookup)]
    [InlineData(FormPattern.ListPage)]
    [InlineData(FormPattern.Workspace)]
    public void Scaffolded_forms_with_sections_pass_their_declared_pattern(FormPattern pattern)
    {
        var xml = XppScaffolder.Form(
            formName: "FpGateSectionForm",
            dataSourceTable: pattern is FormPattern.Dialog ? null : "CustTable",
            pattern: pattern,
            caption: "@SYS1234",
            gridFields: new[] { "AccountNum", "CustGroup" },
            sections: new[]
            {
                new FormSectionSpec("SectionGeneral", "General"),
                new FormSectionSpec("SectionSetup", "Setup"),
            },
            linesTable: FormLines.Has(pattern) ? "CustTrans" : null);

        var report = FormPatternValidator.ValidateXml(xml);
        Assert.False(report.HasErrors,
            $"{pattern}: " + string.Join("; ", report.Violations
                .Where(v => v.Severity == "error")
                .Select(v => $"{v.Rule} {v.Path}: {v.Excerpt}")));
    }

    /// <summary>
    /// A ledger account control is an <c>AxFormSegmentedEntryControl</c> that also carries the
    /// <c>SegmentedEntryControl</c> extension (1,182 in the shipped forms). The patterns know it as
    /// SegmentedEntry, so the extension name must not replace its type.
    /// </summary>
    [Fact]
    public void A_segmented_entry_keeps_its_kernel_type_and_a_tile_takes_its_extension_name()
    {
        static FormControlNode Node(string axType, string type, string extension) =>
            FormDesignWalker.Walk(System.Xml.Linq.XElement.Parse($"""
                <Design xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><Controls>
                  <AxFormControl i:type="{axType}"><Name>C</Name><Type>{type}</Type>
                    <FormControlExtension><Name>{extension}</Name><ExtensionComponents /><ExtensionProperties /></FormControlExtension>
                  </AxFormControl>
                </Controls></Design>
                """)).Controls.Single();

        Assert.Equal("SegmentedEntry", Node("AxFormSegmentedEntryControl", "SegmentedEntry", "SegmentedEntryControl").Type);
        Assert.Equal("String", Node("AxFormStringControl", "String", "PowerFxEditorControl").Type);
        Assert.Equal("TileButtonControl", Node("AxFormMenuFunctionButtonControl", "MenuFunctionButton", "TileButtonControl").Type);
        Assert.Equal("FormPartControl", Node("AxFormContainerControl", "Container", "FormPartControl").Type);
    }
}
