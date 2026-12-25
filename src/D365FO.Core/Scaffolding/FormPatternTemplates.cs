using System.Text;
using D365FO.Core.FormPatterns;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// Options shared by every <see cref="FormPatternTemplates"/> builder.
/// Property names match the upstream MCP <c>FormTemplateOptions</c> contract
/// so the same call-sites can be ported with minimal noise.
/// </summary>
public sealed record FormTemplateOptions
{
    /// <summary>Form name (also used for <c>classDeclaration</c>).</summary>
    public required string FormName { get; init; }

    /// <summary>Primary datasource name. Defaults to <see cref="FormName"/>.</summary>
    public string? DsName { get; init; }

    /// <summary>Primary datasource table. Defaults to <see cref="DsName"/>.</summary>
    public string? DsTable { get; init; }

    /// <summary>Optional caption / title (label string or label reference).</summary>
    public string? Caption { get; init; }

    /// <summary>Field names rendered as grid columns (or detail/header fields, per pattern).</summary>
    public IReadOnlyList<string> GridFields { get; init; } = Array.Empty<string>();

    /// <summary>Section definitions for <c>TableOfContents</c> / <c>Dialog</c> / <c>Workspace</c>.</summary>
    public IReadOnlyList<FormSectionSpec> Sections { get; init; } = Array.Empty<FormSectionSpec>();

    /// <summary>
    /// Lines datasource name for <see cref="FormPattern.DetailsTransaction"/> and
    /// <see cref="FormPattern.TaskParentChild"/>. Defaults to <c>{DsName}Lines</c>.
    /// </summary>
    public string? LinesDsName { get; init; }

    /// <summary>Lines datasource table. Defaults to <see cref="LinesDsName"/>.</summary>
    public string? LinesDsTable { get; init; }

    /// <summary>Field names rendered as columns of the lines grid.</summary>
    public IReadOnlyList<string> LinesFields { get; init; } = Array.Empty<string>();

    /// <summary>
    /// <see cref="ControlTypeResolver"/> for the lines table. Separate because a header and its
    /// lines can both have a field of one name with different types.
    /// </summary>
    public Func<string, (string AxType, string TypeElement)>? LinesControlTypeResolver { get; init; }

    /// <summary>
    /// Field name → the form control it should be rendered as (issue #164 / R5).
    /// </summary>
    /// <remarks>
    /// Supplied by the caller because resolving it needs the index, which this assembly's
    /// rendering layer has no business opening. Absent, every field falls back to a string
    /// control — which is what these templates always emitted, whatever the field really was.
    /// </remarks>
    public Func<string, (string AxType, string TypeElement)>? ControlTypeResolver { get; init; }
}

/// <summary>A named TabPage / section used by Dialog, TableOfContents, Workspace.</summary>
public sealed record FormSectionSpec(string Name, string Caption);

/// <summary>
/// Generates pattern-correct <c>AxForm</c> XML for the ten D365FO patterns
/// supported by <c>d365fo-mcp-server</c>. Templates are stored as embedded
/// resources under <c>FormTemplates/</c>; placeholders use the
/// <c>{Name}</c> convention and are substituted at render time.
/// </summary>
/// <remarks>
/// References (real AOT forms used for validation):
/// <list type="table">
///   <item><term>SimpleList</term><description>CustGroup</description></item>
///   <item><term>SimpleListDetails</term><description>PaymTerm</description></item>
///   <item><term>DetailsMaster</term><description>CustTable</description></item>
///   <item><term>DetailsTransaction</term><description>SalesTable</description></item>
///   <item><term>TaskParentChild</term><description>CustCollectionAgencyFeeSetup_W</description></item>
///   <item><term>Dialog</term><description>ProjTableCreate</description></item>
///   <item><term>TableOfContents</term><description>CustParameters</description></item>
///   <item><term>Lookup</term><description>SysLanguageLookup</description></item>
///   <item><term>ListPage</term><description>CustTableListPage</description></item>
///   <item><term>Workspace</term><description>VendPaymentWorkspace</description></item>
/// </list>
/// </remarks>
public static class FormPatternTemplates
{
    private const string ResourcePrefix = "D365FO.Core.Scaffolding.FormTemplates.";

    /// <summary>Render the given pattern with the supplied options.</summary>
    public static string Build(FormPattern pattern, FormTemplateOptions opt) => pattern switch
    {
        FormPattern.SimpleList         => BuildSimpleList(opt),
        FormPattern.SimpleListDetails  => BuildSimpleListDetails(opt),
        FormPattern.DetailsMaster      => BuildDetailsMaster(opt),
        FormPattern.DetailsTransaction => BuildDetailsTransaction(opt),
        FormPattern.TaskParentChild    => BuildTaskParentChild(opt),
        FormPattern.Dialog             => BuildDialog(opt),
        FormPattern.TableOfContents    => BuildTableOfContents(opt),
        FormPattern.Lookup             => BuildLookup(opt),
        FormPattern.ListPage           => BuildListPage(opt),
        FormPattern.Workspace          => BuildWorkspace(opt),
        _                              => BuildSimpleList(opt),
    };

    // --- public per-pattern helpers (exposed for tests + targeted callers) ---

    public static string BuildSimpleList(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var grid = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Grid", f, dsName, 10, opt.ControlTypeResolver)));
        return Fill("SimpleList.template.xml", new()
        {
            ["FormName"]          = opt.FormName,
            ["DsName"]            = dsName,
            ["DsTable"]           = dsTable,
            ["Caption"]           = RenderCaption(opt.Caption),
            ["DefaultCol"]        = DefaultColumn(opt, dsName),
            ["DsFields"]          = RenderDsFields(opt.GridFields, indent: 6),
            ["GridFieldControls"] = grid,
        });
    }

    public static string BuildSimpleListDetails(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var listFields = string.Concat(opt.GridFields.Take(3).Select(f => RenderGridFieldControl("Grid", f, dsName, 14, opt.ControlTypeResolver)));
        var detail = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Overview", f, dsName, 20, opt.ControlTypeResolver)));
        return Fill("SimpleListDetails.template.xml", new()
        {
            ["FormName"]            = opt.FormName,
            ["DsName"]              = dsName,
            ["DsTable"]             = dsTable,
            ["Caption"]             = RenderCaption(opt.Caption),
            ["DefaultCol"]          = DefaultColumn(opt, dsName),
            ["ListFieldControls"]   = listFields,
            ["DetailFieldControls"] = detail,
        });
    }

    public static string BuildDetailsMaster(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var overview = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Overview", f, dsName, 24, opt.ControlTypeResolver)));

        // The pattern's title group requires a HeaderTitle control — the field shown as
        // the record's title on the details panel. The first requested field is the
        // best guess a scaffold can make; with none, it stays unbound for the author.
        var titleField = opt.GridFields.FirstOrDefault();
        var headerTitle = RenderHeaderTitle(titleField, dsName, indent: 16);

        return Fill("DetailsMaster.template.xml", new()
        {
            ["FormName"]              = opt.FormName,
            ["DsName"]                = dsName,
            ["DsTable"]               = dsTable,
            ["Caption"]               = RenderCaption(opt.Caption),
            ["HeaderTitleControl"]    = headerTitle,
            ["OverviewFieldControls"] = overview,
        });
    }

    public static string BuildDetailsTransaction(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var (linesDs, linesTable) = ResolveLinesDs(opt, dsName);
        var header = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Header", f, dsName, 34, opt.ControlTypeResolver)));
        var headerTitle = RenderHeaderTitle(opt.GridFields.FirstOrDefault(), dsName, indent: 16);

        return Fill("DetailsTransaction.template.xml", new()
        {
            ["FormName"]            = opt.FormName,
            ["DsName"]              = dsName,
            ["DsTable"]             = dsTable,
            ["LinesDsName"]         = linesDs,
            ["LinesDsTable"]        = linesTable,
            ["Caption"]             = RenderCaption(opt.Caption),
            ["HeaderTitleControl"]  = headerTitle,
            ["HeaderFieldControls"] = header,
            ["LinesGridControls"]   = RenderGridControls("LineViewLinesGrid", opt.LinesFields, linesDs, 32, opt.LinesControlTypeResolver),
        });
    }

    public static string BuildTaskParentChild(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var (linesDs, linesTable) = ResolveLinesDs(opt, dsName);

        return Fill("TaskParentChild.template.xml", new()
        {
            ["FormName"]             = opt.FormName,
            ["DsName"]               = dsName,
            ["DsTable"]              = dsTable,
            ["LinesDsName"]          = linesDs,
            ["LinesDsTable"]         = linesTable,
            ["Caption"]              = RenderCaption(opt.Caption),
            ["DefaultColumnProperty"] = RenderDefaultColumnProperty(opt.GridFields, "HeaderGrid", indent: 16),
            ["HeaderGridControls"]   = RenderGridControls("HeaderGrid", opt.GridFields, dsName, 16, opt.ControlTypeResolver),
            ["LinesGridControls"]    = RenderGridControls("LinesGrid", opt.LinesFields, linesDs, 16, opt.LinesControlTypeResolver),
        });
    }

    public static string BuildDialog(FormTemplateOptions opt)
    {
        var dsName = opt.DsName;
        var dsTable = opt.DsTable;
        var dsXml = (dsName, dsTable) switch
        {
            (string n, string t) when !string.IsNullOrEmpty(n) && !string.IsNullOrEmpty(t) =>
                $"  <DataSources>\n    <AxFormDataSource xmlns=\"\">\n      <Name>{n}</Name>\n      <Table>{t}</Table>\n      <Fields />\n      <ReferencedDataSources />\n      <DataSourceLinks />\n      <DerivedDataSources />\n    </AxFormDataSource>\n  </DataSources>\n",
            _ => "  <DataSources />\n",
        };

        // The dialog body carries the FieldsFieldGroups sub-pattern, which allows only
        // input controls and ONE level of Group — a Tab there is an FP004 error, so
        // sections become field groups, not tab pages. (Wrapping them in a Tab made
        // `generate form --pattern Dialog --section …` fail its own write gate.)
        string body;
        if (opt.Sections.Count > 0)
        {
            body = string.Concat(opt.Sections.Select(s =>
                RenderDialogFieldGroup(s, opt.GridFields, dsName, 10, opt.ControlTypeResolver)));
        }
        else
        {
            body = string.Concat(opt.GridFields.Select(f => RenderDialogField(f, dsName, 10, opt.ControlTypeResolver)));
        }

        return Fill("Dialog.template.xml", new()
        {
            ["FormName"]        = opt.FormName,
            ["Caption"]         = RenderCaption(opt.Caption),
            ["DataSourcesXml"]  = dsXml,
            ["BodyContent"]     = body,
        });
    }

    public static string BuildTableOfContents(FormTemplateOptions opt)
    {
        var sections = opt.Sections.Count > 0
            ? opt.Sections
            : new[]
              {
                  new FormSectionSpec("TabPageGeneral", "General"),
                  new FormSectionSpec("TabPageSetup",   "Setup"),
              };
        // Requested fields land on the FIRST tab page — its FieldsFieldGroups
        // sub-pattern allows input controls directly. Rendering them on every
        // page would bind the same field twice. Dropping them (what this did
        // before) silently discarded --field while the command still reported
        // fieldCount = N.
        var pages = string.Concat(sections.Select((s, i) =>
            RenderTocTabPage(s, i == 0 ? opt.GridFields : Array.Empty<string>(), opt.DsName, 8, opt.ControlTypeResolver)));

        var (dsName, dsTable) = (opt.DsName, opt.DsTable);
        var dsXml = !string.IsNullOrEmpty(dsName) && !string.IsNullOrEmpty(dsTable)
            ? $"  <DataSources>\n    <AxFormDataSource xmlns=\"\">\n      <Name>{dsName}</Name>\n      <Table>{dsTable}</Table>\n      <Fields />\n      <ReferencedDataSources />\n      <InsertIfEmpty>No</InsertIfEmpty>\n      <DataSourceLinks />\n      <DerivedDataSources />\n    </AxFormDataSource>\n  </DataSources>\n"
            : "  <DataSources />\n";
        var dsOnDesign = !string.IsNullOrEmpty(dsName) ? $"    <DataSource xmlns=\"\">{dsName}</DataSource>\n" : string.Empty;

        return Fill("TableOfContents.template.xml", new()
        {
            ["FormName"]            = opt.FormName,
            ["Caption"]             = RenderCaption(opt.Caption),
            ["DataSourcesXml"]      = dsXml,
            ["DataSourceOnDesign"]  = dsOnDesign,
            ["TabPageControls"]     = pages,
        });
    }

    public static string BuildLookup(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var grid = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Grid", f, dsName, 10, opt.ControlTypeResolver)));
        return Fill("Lookup.template.xml", new()
        {
            ["FormName"]          = opt.FormName,
            ["DsName"]            = dsName,
            ["DsTable"]           = dsTable,
            ["Caption"]           = RenderCaption(opt.Caption),
            ["DefaultCol"]        = DefaultColumn(opt, dsName),
            ["GridFieldControls"] = grid,
        });
    }

    public static string BuildListPage(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);
        var grid = string.Concat(opt.GridFields.Select(f => RenderGridFieldControl("Grid", f, dsName, 10, opt.ControlTypeResolver)));
        return Fill("ListPage.template.xml", new()
        {
            ["FormName"]          = opt.FormName,
            ["DsName"]            = dsName,
            ["DsTable"]           = dsTable,
            ["Caption"]           = RenderCaption(opt.Caption),
            ["DefaultCol"]        = DefaultColumn(opt, dsName),
            ["GridFieldControls"] = grid,
        });
    }

    public static string BuildWorkspace(FormTemplateOptions opt)
    {
        var (dsName, dsTable) = ResolveDs(opt);

        // No inline list sections. A WorkspaceOperational tabbed-list page must contain
        // a FormPartControl pointing at a *separate* form whose own design pattern is
        // FormPartSectionList — the AOS rejects anything else there, and a FormPart
        // naming a menu item that does not exist is the dangling reference this repo
        // refuses to emit. The tab is generated empty (its pages are Count="*"), and
        // GenerateFormCommand refuses --field/--section for this pattern rather than
        // dropping them silently or writing a form no AOS would load.
        var sections = string.Empty;
        return Fill("Workspace.template.xml", new()
        {
            ["FormName"]      = opt.FormName,
            ["DsName"]        = dsName,
            ["DsTable"]       = dsTable,
            ["Caption"]       = RenderCaption(opt.Caption),
            ["ListSections"]  = sections,
        });
    }

    // --- internals -------------------------------------------------------

    private static (string Ds, string Table) ResolveDs(FormTemplateOptions opt)
    {
        var ds = string.IsNullOrEmpty(opt.DsName) ? opt.FormName : opt.DsName!;
        var t  = string.IsNullOrEmpty(opt.DsTable) ? ds : opt.DsTable!;
        return (ds, t);
    }

    private static (string Ds, string Table) ResolveLinesDs(FormTemplateOptions opt, string headerDs)
    {
        var ds = string.IsNullOrEmpty(opt.LinesDsName) ? $"{headerDs}Lines" : opt.LinesDsName!;
        var t  = string.IsNullOrEmpty(opt.LinesDsTable) ? ds : opt.LinesDsTable!;
        // Header and lines over one table (a self relation): two datasources of one name would bind
        // the lines grid to the header and join the header to itself.
        if (string.Equals(ds, headerDs, StringComparison.OrdinalIgnoreCase)) ds = $"{headerDs}Lines";
        return (ds, t);
    }

    /// <summary>A grid's whole <c>Controls</c> element: its bound columns, or empty.</summary>
    private static string RenderGridControls(
        string gridName, IReadOnlyList<string> fields, string ds, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve)
    {
        var pad = new string(' ', indent);
        return fields.Count == 0
            ? $"{pad}<Controls />\n"
            : $"{pad}<Controls>\n"
              + string.Concat(fields.Select(f => RenderGridFieldControl(gridName, f, ds, indent + 2, resolve)))
              + $"{pad}</Controls>\n";
    }

    /// <summary>
    /// The quick filter's default column, left out when the grid has none: naming a control
    /// that does not exist is worse than letting the user pick the column.
    /// </summary>
    private static string RenderDefaultColumnProperty(IReadOnlyList<string> fields, string gridName, int indent)
    {
        if (fields.Count == 0) return string.Empty;
        var pad = new string(' ', indent);
        return $"{pad}<AxFormControlExtensionProperty>\n{pad}  <Name>defaultColumnName</Name>\n{pad}  <Type>String</Type>\n"
             + $"{pad}  <Value>{gridName}_{fields[0]}</Value>\n{pad}</AxFormControlExtensionProperty>\n";
    }

    private static string DefaultColumn(FormTemplateOptions opt, string dsName) =>
        opt.GridFields.Count > 0 ? $"Grid_{opt.GridFields[0]}" : $"Grid_{dsName}";

    private static string RenderCaption(string? caption) =>
        string.IsNullOrEmpty(caption) ? string.Empty : $"    <Caption xmlns=\"\">{caption}</Caption>\n";

    /// <summary>
    /// The control a bound field gets, or a string control when nothing can say otherwise.
    /// </summary>
    /// <remarks>
    /// A resolver that throws must not take the generation down with it: the index is a cache,
    /// and a form scaffolded against a stale one should still be a form. Falling back leaves the
    /// caller exactly where they were before <see cref="FieldControlTypes"/> existed.
    /// </remarks>
    private static (string AxType, string TypeElement) Resolve(
        Func<string, (string AxType, string TypeElement)>? resolve, string field)
    {
        if (resolve is null) return (FieldControlTypes.DefaultControl, "String");
        try
        {
            var (axType, typeElement) = resolve(SplitTypedName(field));
            return string.IsNullOrWhiteSpace(axType)
                ? (FieldControlTypes.DefaultControl, "String")
                : (axType, typeElement);
        }
        catch
        {
            return (FieldControlTypes.DefaultControl, "String");
        }
    }

    private static string RenderDsFields(IReadOnlyList<string> fields, int indent)
    {
        if (fields.Count == 0) return new string(' ', indent) + "<Fields />\n";
        var pad = new string(' ', indent);
        var inner = string.Concat(fields.Select(f =>
            $"{pad}  <AxFormDataSourceField>\n{pad}    <DataField>{f}</DataField>\n{pad}  </AxFormDataSourceField>\n"));
        return $"{pad}<Fields>\n{inner}{pad}</Fields>\n";
    }

    private static string RenderGridFieldControl(
        string namePrefix, string field, string ds, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve = null)
    {
        var pad = new string(' ', indent);
        var (axType, typeElement) = Resolve(resolve, field);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"").Append(axType).Append("\">\n");
        sb.Append(pad).Append("  <Name>").Append(namePrefix).Append('_').Append(field).Append("</Name>\n");
        sb.Append(pad).Append("  <Type>").Append(typeElement).Append("</Type>\n");
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");
        sb.Append(pad).Append("  <DataField>").Append(field).Append("</DataField>\n");
        sb.Append(pad).Append("  <DataSource>").Append(ds).Append("</DataSource>\n");
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    private static string RenderDialogField(
        string field, string? ds, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve = null)
    {
        var pad = new string(' ', indent);
        var (axType, typeElement) = Resolve(resolve, field);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"").Append(axType).Append("\">\n");
        sb.Append(pad).Append("  <Name>").Append(field).Append("</Name>\n");
        sb.Append(pad).Append("  <Type>").Append(typeElement).Append("</Type>\n");
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");
        if (!string.IsNullOrEmpty(ds))
        {
            sb.Append(pad).Append("  <DataField>").Append(field).Append("</DataField>\n");
            sb.Append(pad).Append("  <DataSource>").Append(ds).Append("</DataSource>\n");
        }
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    /// <summary>
    /// One section of a Dialog body: a single-level <c>Group</c> holding the dialog's
    /// fields — the deepest nesting the FieldsFieldGroups sub-pattern permits.
    /// </summary>
    private static string RenderDialogFieldGroup(
        FormSectionSpec s, IReadOnlyList<string> fields, string? ds, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve = null)
    {
        var pad = new string(' ', indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"AxFormGroupControl\">\n");
        sb.Append(pad).Append("  <Name>").Append(s.Name).Append("</Name>\n");
        sb.Append(pad).Append("  <Type>Group</Type>\n");
        sb.Append(pad).Append("  <Caption>").Append(s.Caption).Append("</Caption>\n");
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");
        if (fields.Count == 0)
        {
            sb.Append(pad).Append("  <Controls />\n");
        }
        else
        {
            sb.Append(pad).Append("  <Controls>\n");
            foreach (var f in fields) sb.Append(RenderDialogField(f, ds, indent + 4, resolve));
            sb.Append(pad).Append("  </Controls>\n");
        }
        sb.Append(pad).Append("  <FrameType>None</FrameType>\n");
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    /// <summary>
    /// The <c>HeaderTitle</c> control a Details Master title group requires — bound to
    /// the first requested field when there is one.
    /// </summary>
    private static string RenderHeaderTitle(string? field, string? ds, int indent)
    {
        var pad = new string(' ', indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"AxFormStringControl\">\n");
        sb.Append(pad).Append("  <Name>HeaderTitle</Name>\n");
        sb.Append(pad).Append("  <Skip>Yes</Skip>\n");
        sb.Append(pad).Append("  <Type>String</Type>\n");
        sb.Append(pad).Append("  <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");
        if (!string.IsNullOrEmpty(field) && !string.IsNullOrEmpty(ds))
        {
            sb.Append(pad).Append("  <DataField>").Append(SplitTypedName(field)).Append("</DataField>\n");
            sb.Append(pad).Append("  <DataSource>").Append(ds).Append("</DataSource>\n");
        }
        sb.Append(pad).Append("  <ShowLabel>No</ShowLabel>\n");
        sb.Append(pad).Append("  <Style>TitleField</Style>\n");
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    /// <summary>Field specs may carry a type suffix ("VIN:str"); the control wants the name.</summary>
    private static string SplitTypedName(string field) =>
        field.Split(':', 2)[0].Trim();

    private static string RenderTocTabPage(
        FormSectionSpec s, IReadOnlyList<string> fields, string? ds, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve = null)
    {
        var pad = new string(' ', indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"AxFormTabPageControl\">\n");
        sb.Append(pad).Append("  <Name>").Append(s.Name).Append("</Name>\n");
        // No sub-pattern on a TOC page: the Table of Contents pattern already defines
        // what a page contains (a title group, then whatever the page is for). Stamping
        // FieldsFieldGroups here made the AOS apply that sub-pattern's rules instead —
        // "ColumnsMode must have value 'Fill' per pattern 'Fields and Field Groups'" —
        // and it forbids the title text the TOC pattern requires.
        sb.Append(pad).Append("  <Type>TabPage</Type>\n");
        sb.Append(pad).Append("  <Caption>").Append(s.Caption).Append("</Caption>\n");
        // No FrameType: it belongs to Group / ButtonGroup / RadioButton / ReferenceGroup, not
        // to a tab page, and on one it is discarded on read.
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");

        // Every TOC page carries a title group (registry part 'TOCPageTitleGroup')
        // holding the page's main title. It is a title container, not the field host —
        // Style=TOCTitleContainer, Skip=Yes — so the fields go in a sibling group.
        sb.Append(pad).Append("  <Controls>\n");
        sb.Append(pad).Append("    <AxFormControl xmlns=\"\" i:type=\"AxFormGroupControl\">\n");
        sb.Append(pad).Append("      <Name>").Append(s.Name).Append("TitleGroup</Name>\n");
        sb.Append(pad).Append("      <Height>-1</Height>\n");
        sb.Append(pad).Append("      <HeightMode>SizeToContent</HeightMode>\n");
        sb.Append(pad).Append("      <Skip>Yes</Skip>\n");
        sb.Append(pad).Append("      <Type>Group</Type>\n");
        sb.Append(pad).Append("      <Visible>Yes</Visible>\n");
        sb.Append(pad).Append("      <Width>-1</Width>\n");
        sb.Append(pad).Append("      <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("      <FormControlExtension i:nil=\"true\" />\n");
        sb.Append(pad).Append("      <Controls>\n");
        sb.Append(pad).Append("        <AxFormControl xmlns=\"\" i:type=\"AxFormStaticTextControl\">\n");
        sb.Append(pad).Append("          <Name>").Append(s.Name).Append("MainTitle</Name>\n");
        sb.Append(pad).Append("          <Skip>Yes</Skip>\n");
        sb.Append(pad).Append("          <Type>StaticText</Type>\n");
        sb.Append(pad).Append("          <Width>-1</Width>\n");
        sb.Append(pad).Append("          <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("          <FormControlExtension i:nil=\"true\" />\n");
        sb.Append(pad).Append("          <Text>").Append(s.Caption).Append("</Text>\n");
        sb.Append(pad).Append("          <Style>MainInstruction</Style>\n");
        sb.Append(pad).Append("        </AxFormControl>\n");
        sb.Append(pad).Append("      </Controls>\n");
        sb.Append(pad).Append("      <AllowUserSetup>No</AllowUserSetup>\n");
        sb.Append(pad).Append("      <ArrangeMethod>Vertical</ArrangeMethod>\n");
        sb.Append(pad).Append("      <Columns>1</Columns>\n");
        sb.Append(pad).Append("      <ColumnsMode>Fixed</ColumnsMode>\n");
        sb.Append(pad).Append("      <FrameType>None</FrameType>\n");
        sb.Append(pad).Append("      <Style>TOCTitleContainer</Style>\n");
        sb.Append(pad).Append("    </AxFormControl>\n");

        // Always emitted, empty or not: a TOC page carrying only its title group is
        // rejected ("is missing a child required by pattern 'Table of Contents'"), and
        // an empty content group is what a freshly-added page looks like in the designer.
        sb.Append(pad).Append("    <AxFormControl xmlns=\"\" i:type=\"AxFormGroupControl\">\n");
        sb.Append(pad).Append("      <Name>").Append(s.Name).Append("FieldsGroup</Name>\n");
        sb.Append(pad).Append("      <Height>-1</Height>\n");
        sb.Append(pad).Append("      <HeightMode>SizeToAvailable</HeightMode>\n");
        sb.Append(pad).Append("      <Type>Group</Type>\n");
        sb.Append(pad).Append("      <Width>-1</Width>\n");
        sb.Append(pad).Append("      <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("      <FormControlExtension i:nil=\"true\" />\n");
        if (fields.Count == 0)
        {
            sb.Append(pad).Append("      <Controls />\n");
        }
        else
        {
            sb.Append(pad).Append("      <Controls>\n");
            foreach (var f in fields) sb.Append(RenderDialogField(f, ds, indent + 8, resolve));
            sb.Append(pad).Append("      </Controls>\n");
        }
        sb.Append(pad).Append("      <FrameType>None</FrameType>\n");
        sb.Append(pad).Append("    </AxFormControl>\n");

        sb.Append(pad).Append("  </Controls>\n");

        // Contract order after <Controls>: AllowUserSetup, ArrangeMethod, Columns,
        // ColumnsMode, … PanelStyle.
        sb.Append(pad).Append("  <AllowUserSetup>Yes</AllowUserSetup>\n");
        sb.Append(pad).Append("  <ArrangeMethod>Vertical</ArrangeMethod>\n");
        sb.Append(pad).Append("  <Columns>1</Columns>\n");
        sb.Append(pad).Append("  <ColumnsMode>Fixed</ColumnsMode>\n");
        sb.Append(pad).Append("  <PanelStyle>Auto</PanelStyle>\n");
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    private static string RenderWorkspaceListSection(
        FormSectionSpec s, int idx, string dsName, IReadOnlyList<string> fields, int indent,
        Func<string, (string AxType, string TypeElement)>? resolve = null)
    {
        // ElementPosition follows MCP's heuristic: 536870912 * (idx + 2)
        var pos = 536870912L * (idx + 2);
        var pad = new string(' ', indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("<AxFormControl xmlns=\"\" i:type=\"AxFormTabPageControl\">\n");
        sb.Append(pad).Append("  <Name>").Append(s.Name).Append("Section</Name>\n");
        sb.Append(pad).Append("  <Caption>").Append(s.Caption).Append("</Caption>\n");
        sb.Append(pad).Append("  <ElementPosition>").Append(pos).Append("</ElementPosition>\n");
        sb.Append(pad).Append("  <Type>TabPage</Type>\n");
        sb.Append(pad).Append("  <FormControlExtension i:nil=\"true\" />\n");
        sb.Append(pad).Append("  <Controls>\n");
        sb.Append(pad).Append("    <AxFormControl xmlns=\"\" i:type=\"AxFormGroupControl\">\n");
        sb.Append(pad).Append("      <Name>").Append(s.Name).Append("CustomFilterGroup</Name>\n");
        sb.Append(pad).Append("      <Pattern>CustomAndQuickFilters</Pattern>\n");
        sb.Append(pad).Append("      <PatternVersion>1.1</PatternVersion>\n");
        sb.Append(pad).Append("      <Type>Group</Type>\n");
        sb.Append(pad).Append("      <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("      <FormControlExtension i:nil=\"true\" />\n");
        // The CustomAndQuickFilters sub-pattern *requires* a QuickFilterControl child.
        // Declaring the pattern over an empty <Controls /> made every
        // `generate form --pattern Workspace --section …` fail its own FP003 write gate.
        sb.Append(pad).Append("      <Controls>\n");
        sb.Append(pad).Append("        <AxFormControl xmlns=\"\">\n");
        sb.Append(pad).Append("          <Name>").Append(s.Name).Append("QuickFilter</Name>\n");
        sb.Append(pad).Append("          <FormControlExtension>\n");
        sb.Append(pad).Append("            <Name>QuickFilterControl</Name>\n");
        sb.Append(pad).Append("            <ExtensionComponents />\n");
        sb.Append(pad).Append("            <ExtensionProperties>\n");
        sb.Append(pad).Append("              <AxFormControlExtensionProperty>\n");
        sb.Append(pad).Append("                <Name>targetControlName</Name>\n");
        sb.Append(pad).Append("                <Type>String</Type>\n");
        sb.Append(pad).Append("                <Value>").Append(s.Name).Append("Grid</Value>\n");
        sb.Append(pad).Append("              </AxFormControlExtensionProperty>\n");
        sb.Append(pad).Append("            </ExtensionProperties>\n");
        sb.Append(pad).Append("          </FormControlExtension>\n");
        sb.Append(pad).Append("        </AxFormControl>\n");
        sb.Append(pad).Append("      </Controls>\n");
        sb.Append(pad).Append("      <ArrangeMethod>HorizontalLeft</ArrangeMethod>\n");
        sb.Append(pad).Append("      <FrameType>None</FrameType>\n");
        sb.Append(pad).Append("      <Style>CustomFilter</Style>\n");
        sb.Append(pad).Append("    </AxFormControl>\n");
        sb.Append(pad).Append("    <AxFormControl xmlns=\"\" i:type=\"AxFormGridControl\">\n");
        sb.Append(pad).Append("      <Name>").Append(s.Name).Append("Grid</Name>\n");
        sb.Append(pad).Append("      <Type>Grid</Type>\n");
        sb.Append(pad).Append("      <WidthMode>SizeToAvailable</WidthMode>\n");
        sb.Append(pad).Append("      <FormControlExtension i:nil=\"true\" />\n");
        // The section's grid is where --field belongs; leaving it empty dropped
        // the caller's fields while the command still reported fieldCount = N.
        if (fields.Count == 0)
        {
            sb.Append(pad).Append("      <Controls />\n");
        }
        else
        {
            sb.Append(pad).Append("      <Controls>\n");
            foreach (var f in fields)
                sb.Append(RenderGridFieldControl($"{s.Name}Grid", f, dsName, indent + 8, resolve));
            sb.Append(pad).Append("      </Controls>\n");
        }
        sb.Append(pad).Append("      <DataSource>").Append(dsName).Append("</DataSource>\n");
        sb.Append(pad).Append("      <ShowRowLabels>No</ShowRowLabels>\n");
        sb.Append(pad).Append("      <Style>Tabular</Style>\n");
        sb.Append(pad).Append("    </AxFormControl>\n");
        sb.Append(pad).Append("  </Controls>\n");
        // The enclosing control is a tab page, which has no FrameType (see RenderTocTabPage).
        sb.Append(pad).Append("</AxFormControl>\n");
        return sb.ToString();
    }

    private static string Fill(string resourceName, Dictionary<string, string> placeholders)
    {
        var template = LoadTemplate(resourceName);
        var sb = new StringBuilder(template);
        foreach (var kv in placeholders)
            sb.Replace("{" + kv.Key + "}", kv.Value ?? string.Empty);
        return sb.ToString();
    }

    private static string LoadTemplate(string fileName)
    {
        var asm = typeof(FormPatternTemplates).Assembly;
        var resource = ResourcePrefix + fileName;
        using var stream = asm.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException(
                $"Embedded form template '{resource}' not found. Ensure the .template.xml file is included as <EmbeddedResource>.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
