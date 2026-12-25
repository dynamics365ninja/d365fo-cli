using System.Xml.Linq;
using D365FO.Core.Eval;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Scaffolded X++ methods carried a summary at most, so xppbp reported
/// <c>BPXmlDocParameterNotDescribed</c> and <c>BPXmlDocNoReturns</c> on code the tool had just
/// written, and an agent that copied the scaffold copied the gap.
/// </summary>
public class ScaffoldedDocCommentTests
{
    private static readonly string RepoRoot =
        EvalPaths.FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root for tests.");

    private static readonly ReportSpec Report = new(
        "ConReport",
        Datasets: [new ReportDatasetSpec("Header", "ConHeaderDP"), new ReportDatasetSpec("Lines", "ConLinesDP")],
        Parameters: [new ReportParameterSpec("FromDate", "DateTime"), new ReportParameterSpec("Title")])
    {
        UiBuilder = true,
    };

    /// <summary>Every scaffolder that writes method source, each with the options that add methods.</summary>
    private static readonly Dictionary<string, Func<XDocument>> Scaffolds = new()
    {
        ["business event"] = () => BusinessEventScaffolder.EventClass("ConEvent", "ConEventContract", "Ledger", "ConTable"),
        ["business event without a table"] = () => BusinessEventScaffolder.EventClass("ConEvent", "ConEventContract", "Ledger"),
        ["business event contract"] = () => BusinessEventScaffolder.ContractClass("ConEventContract", [new PayloadSpec("NoteId", "Name")]),
        ["custom service"] = () => CustomServiceScaffolder.ServiceClass("ConService",
            [new OperationSpec("lookup", "str", "ConContract"), new OperationSpec("post", "void", "ConContract"), new OperationSpec("ping", "boolean")]),
        ["migration script"] = () => MigrationScriptScaffolder.MigrationClass("ConMigration", "ConSource", "ConTarget", MigrationMode.Upsert),
        ["number sequence module"] = () => NumberSequenceScaffolder.ModuleExtension("Customer", "ConNum"),
        ["number sequence form handler"] = () => NumberSequenceScaffolder.FormHandler("ConTable", "ConNum", "ConHandler", "Cust"),
        ["report dataset per row"] = () => ReportExtensionScaffolder.DatasetExtension("ConDP", "ConTmp", "ConHandler", null),
        ["report dataset bulk"] = () => ReportExtensionScaffolder.DatasetExtension("ConDP", "ConTmp", "ConHandler", "getConTmp"),
        ["report custom design controller"] = () => ReportExtensionScaffolder.CustomDesignController("ConReport", "Report", "SrsReportRunController"),
        ["report print management handler"] = () => ReportExtensionScaffolder.CustomDesignPrintMgmtHandler("ConReport", "Report", "SalesOrderInvoice"),
        ["report menu redirect"] = () => ReportExtensionScaffolder.MenuRedirect("ConController", "ConReport", "Report", "ConHandler"),
        ["report data provider"] = () => XppScaffolder.ReportDp(Report),
        ["report contract"] = () => XppScaffolder.ReportContract(Report)!,
        ["report UI builder"] = () => XppScaffolder.ReportUiBuilder(Report)!,
        ["report controller"] = () => XppScaffolder.ReportController(Report),
        ["print management controller"] = () => XppScaffolder.ReportController(Report with { PrintMgmtController = true }),
        ["RunBase"] = () => RunBaseScaffolder.RunBaseClass("ConRun", isBatch: false),
        ["RunBaseBatch"] = () => RunBaseScaffolder.RunBaseClass("ConRun", isBatch: true, [new DialogParamSpec("FromDate", "TransDate")]),
        ["SysOperation contract"] = () => SysOperationScaffolder.Contract("ConContract", [new SysOperationParamSpec("Note", "Name")]),
        ["SysOperation service"] = () => SysOperationScaffolder.Service("ConService", "ConContract", "process"),
        ["SysOperation controller"] = () => SysOperationScaffolder.Controller("ConController", "ConService", "process"),
        ["SysTest"] = () => SysTestScaffolder.TestClass("ConTest", atl: true, subjects: ["run"]),
        ["parameter table"] = () => XppScaffolder.Table("ConParameters", pattern: TablePattern.Parameter),
        ["view computed column"] = () => ViewScaffolder.View("ConView", "ConQuery", [new ViewFieldSpec("Age", ViewMethod: "age", ComputedType: "Int")]),
        ["workflow document"] = () => WorkflowScaffolder.WorkflowDocument("ConDocument"),
        ["workflow submit check"] = () => WorkflowScaffolder.CanSubmitExtension("ConTable"),
        ["event handler"] = () => XppScaffolder.EventHandler("ConHandler", "Table", "ConTable", "Inserted"),
        ["CoC wrapper without a read signature"] = () => XppScaffolder.CocExtension("ConClass", "class", "run"),
        ["CoC wrapper with parameters"] = () => XppScaffolder.CocExtension("ConClass", "class", "ConClass_Extension",
            [Wrap("protected static boolean check(ConTable _table, List _lines = null)", "check"), Wrap("void init(int _mode)", "init")]),
        ["find methods"] = () =>
        {
            var table = XDocument.Parse("<AxTable><Name>ConTable</Name></AxTable>");
            TableAugmentScaffolder.MergeMethods(table, "ConTable", TableAugmentScaffolder.BuildFindMethods(
                "ConTable", [new FindKeyField("OrderId", "Num"), new FindKeyField("LineNum", "LineNum")]));
            return table;
        },
        ["form data source methods"] = () => FormMethods(FormMethodCatalog.Target.DataSource),
        ["form control methods"] = () => FormMethods(FormMethodCatalog.Target.Control),
    };

    public static TheoryData<string> ScaffoldNames => new(Scaffolds.Keys);

    [Theory]
    [MemberData(nameof(ScaffoldNames))]
    public void A_scaffolded_method_leaves_no_parameter_or_return_value_undocumented(string scaffold)
    {
        var doc = Scaffolds[scaffold]();
        Assert.NotEmpty(Methods(doc));
        Assert.Equal([], Gaps(doc));
    }

    /// <summary>
    /// The goldens are what the CLI really writes, so this also covers a scaffolder nobody added
    /// to the list above, as long as it has an eval case.
    /// </summary>
    [Fact]
    public void No_golden_carries_an_undocumented_method()
    {
        var gaps = Directory.EnumerateFiles(Path.Combine(RepoRoot, "eval", "goldens"), "*.xml", SearchOption.AllDirectories)
            .SelectMany(f => Gaps(XDocument.Load(f)).Select(g => $"{Path.GetRelativePath(RepoRoot, f)}: {g}"));
        Assert.Equal([], gaps);
    }

    /// <summary>
    /// Classes only: Microsoft ships forms, tables, views, maps, queries and entities without a
    /// comment on their class declaration, so the scaffolds leave it out there too.
    /// </summary>
    [Theory]
    [MemberData(nameof(ScaffoldNames))]
    public void A_scaffolded_class_says_what_it_is_for(string scaffold)
        => Assert.Equal([], UndocumentedClasses(Scaffolds[scaffold]()));

    [Fact]
    public void No_golden_carries_an_undocumented_class()
    {
        // `generate class` without --summary: only the caller knows the purpose, so it warns instead.
        const string plainClass = "L1-class-basic";
        var gaps = Directory.EnumerateFiles(Path.Combine(RepoRoot, "eval", "goldens"), "*.xml", SearchOption.AllDirectories)
            .Where(f => !f.Contains(plainClass))
            .SelectMany(f => UndocumentedClasses(XDocument.Load(f)));
        Assert.Equal([], gaps);
    }

    [Fact]
    public void A_plain_class_without_a_summary_is_reported_not_given_a_made_up_one()
    {
        Assert.Contains("BPXmlDocNoDocumentationComments", ClassBaseRules.MissingSummary(" "));
        Assert.Null(ClassBaseRules.MissingSummary("Posts the journals."));
        Assert.Equal(["ConHelper"], UndocumentedClasses(XppScaffolder.Class("ConHelper")));
        Assert.Empty(UndocumentedClasses(XppScaffolder.Class("ConHelper", null, true, "Posts the journals.", null, null)));
    }

    [Fact]
    public void An_uncatalogued_form_method_is_documented_too()
    {
        var source = FormMethodScaffolder.BuildMethodSource(new FormMethodSignature("defaultAction", "boolean"), "return true;");
        Assert.Equal([], Gaps("defaultAction", source));
    }

    /// <summary>A doc comment above the declaration sits in the same column, or xppbp reports BPIndentationError.</summary>
    [Theory]
    [MemberData(nameof(ScaffoldNames))]
    public void The_doc_comment_lines_up_with_the_declaration_it_documents(string scaffold)
    {
        Assert.All(Methods(Scaffolds[scaffold]()), m =>
        {
            var lines = m.Source.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            var brace = lines.First(l => l.Trim() == "{");
            Assert.All(lines.Where(l => l.TrimStart().StartsWith("///")), l => Assert.Equal(Indent(brace), Indent(l)));
        });
    }

    /// <summary>The checker itself must not be blind to the three shapes the scaffolds used to have.</summary>
    [Theory]
    [InlineData("public int a(int _b)\n{\n}\n", 3)]
    [InlineData("/// <summary>\n/// Text.\n/// </summary>\npublic int a(int _b)\n{\n}\n", 2)]
    [InlineData("/// <summary>\n/// Text.\n/// </summary>\n/// <returns>Text.</returns>\npublic void a()\n{\n}\n", 1)]
    public void The_check_finds_a_missing_or_misplaced_tag(string source, int gaps)
        => Assert.Equal(gaps, Gaps("a", source).Count());

    private static CocPlanner.Wrapper Wrap(string declaration, string method)
        => CocPlanner.Render(XppDeclaration.Parse(declaration + "\n{\n}", method)!);

    private static XDocument FormMethods(FormMethodCatalog.Target target)
        => new(new XElement("Methods", FormMethodCatalog.List(target).Select(sig => new XElement("Method",
            new XElement("Name", sig.Name),
            new XElement("Source", new XCData(FormMethodScaffolder.BuildMethodSource(sig)))))));

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    /// <summary>The methods of a document; a <c>classDeclaration</c> is a class, not a method.</summary>
    private static List<(string Name, string Source)> Methods(XDocument doc) => doc.Descendants()
        .Where(e => e.Name.LocalName == "Method" && e.Elements().Any(c => c.Name.LocalName == "Source"))
        .Select(e => (
            Name: e.Elements().First(c => c.Name.LocalName == "Name").Value,
            Source: e.Elements().First(c => c.Name.LocalName == "Source").Value.Replace("\r\n", "\n")))
        .Where(m => m.Name != "classDeclaration")
        .ToList();

    private static IEnumerable<string> UndocumentedClasses(XDocument doc) => doc.Descendants("Declaration")
        .Where(_ => doc.Root!.Name.LocalName == "AxClass")
        .Where(d => string.IsNullOrWhiteSpace(DocComment(d.Value.Replace("\r\n", "\n")).Element("summary")?.Value))
        .Select(_ => doc.Root!.Element("Name")!.Value);

    /// <summary>The leading <c>///</c> block. Throws on a malformed one, which xppbp reports as BPXmlDocMalformed.</summary>
    private static XElement DocComment(string source) => XElement.Parse("<doc>" + string.Join("\n", source.Split('\n')
        .Select(l => l.Trim())
        .TakeWhile(l => l.Length == 0 || l.StartsWith("///"))
        .Where(l => l.Length > 0).Select(l => l[3..])) + "</doc>");

    private static IEnumerable<string> Gaps(XDocument doc) => Methods(doc).SelectMany(m => Gaps(m.Name, m.Source));

    private static IEnumerable<string> Gaps(string name, string source)
    {
        var decl = XppDeclaration.Parse(source, name);
        if (decl is null)
        {
            yield return $"{name}: declaration not readable";
            yield break;
        }

        var tags = DocComment(source);

        if (string.IsNullOrWhiteSpace(tags.Element("summary")?.Value)) yield return $"{name}: no summary";
        var described = tags.Elements("param").Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => (string?)p.Attribute("name")).ToList();
        foreach (var p in decl.Parameters.Where(p => !described.Contains(p.Name))) yield return $"{name}: no param {p.Name}";
        foreach (var p in described.Where(d => decl.Parameters.All(q => q.Name != d))) yield return $"{name}: stray param {p}";

        var isVoid = string.Equals(decl.ReturnType, "void", StringComparison.OrdinalIgnoreCase);
        var hasReturns = !string.IsNullOrWhiteSpace(tags.Element("returns")?.Value);
        if (!isVoid && !hasReturns) yield return $"{name}: no returns";
        if (isVoid && hasReturns) yield return $"{name}: returns on a void method";
    }
}
