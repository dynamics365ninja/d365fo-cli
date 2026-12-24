using System.Xml.Linq;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate coc</c>: the wrapper copies the target's declaration, a target that cannot be
/// extended is refused, and the class name follows --name / --suffix.
/// </summary>
public sealed class CocPlannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cocplan-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public CocPlannerTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();

        var service = Aot("ForecastImportService", "internal final class ForecastImportService\n{\n}",
            ("initFromTemplate",
             "protected ForecastSales initFromTemplate(ForecastSales _template, ForecastModelId _modelId, Qty _qty = 0)\n{\n    return _template;\n}"));
        var planner = Aot("ForecastPlanner", "public class ForecastPlanner\n{\n}",
            ("run", "public void run()\n{\n}"),
            ("calc", "public static Qty calc(Qty _a, Qty _b = 1)\n{\n    return _a;\n}"),
            ("secret", "private void secret()\n{\n}"),
            ("noHook", "[Hookable(false)]\npublic void noHook()\n{\n}"),
            ("sealedRun", "public final void sealedRun()\n{\n}"),
            ("hidden", "[InternalUseOnly]\npublic void hidden()\n{\n}"));

        // SalesLine-shaped: a table and a form of one name; the table declares validateWrite, the form init.
        var line = Aot("ForecastLine", "public class ForecastLine\n{\n}",
            ("validateWrite", "public boolean validateWrite(boolean _skipCheck = false)\n{\n    return true;\n}"));
        var lineForm = Aot("ForecastLineForm", "[Form]\npublic class ForecastLine extends FormRun\n{\n}",
            ("init", "public void init()\n{\n    super();\n}"));

        _repo.ApplyExtract(ExtractBatch.Empty("Foundation") with
        {
            Classes = new[]
            {
                new ExtractedClass("ForecastImportService", null, false, true, service.File, service.Methods),
                new ExtractedClass("ForecastPlanner", null, false, false, planner.File, planner.Methods),
            },
            Tables = new[] { new ExtractedTable("ForecastLine", null, line.File, []) { Methods = line.Methods } },
            Forms = new[] { new ExtractedForm("ForecastLine", lineForm.File, []) },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (string File, ExtractedMethod[] Methods) Aot(string type, string declaration, params (string Name, string Source)[] methods)
    {
        var file = Path.Combine(_dir, type + ".xml");
        new XDocument(new XElement("AxClass",
            new XElement("Name", type),
            new XElement("SourceCode",
                new XElement("Declaration", new XCData(declaration)),
                new XElement("Methods", methods.Select(m => new XElement("Method",
                    new XElement("Name", m.Name),
                    new XElement("Source", new XCData(m.Source))))))))
            .Save(file);
        return (file, methods.Select(m => new ExtractedMethod(m.Name, null, null, false)).ToArray());
    }

    private CocPlanner.Plan Plan(string target, params string[] methods)
        => CocPlanner.Build(_repo, target, "class", methods, installTo: "FAB", allowStub: false);

    [Fact]
    public void The_wrapper_copies_access_return_type_and_parameters_without_defaults()
    {
        var plan = Plan("ForecastPlanner", "calc", "run");

        Assert.Null(plan.ErrorCode);
        var calc = plan.Wrappers.Single(w => w.Method == "calc");
        Assert.Equal("public static Qty calc(Qty _a, Qty _b)", calc.Declaration);
        Assert.Contains("Qty ret = next calc(_a, _b);", calc.Source);
        Assert.Contains("return ret;", calc.Source);
        var run = plan.Wrappers.Single(w => w.Method == "run");
        Assert.Contains("next run();", run.Source);
        Assert.DoesNotContain("return", run.Source);
    }

    [Fact]
    public void A_wrapper_built_from_the_plan_passes_the_reference_gate()
    {
        var plan = Plan("ForecastPlanner", "calc");
        var doc = XppScaffolder.CocExtension("ForecastPlanner", "class", "ForecastPlanner_FAB_Class_Extension", plan.Wrappers);

        var resolved = ReferenceResolver.Resolve(doc.ToString(), _repo);

        Assert.DoesNotContain(resolved.Violations, v => v.Kind == "coc-target");
    }

    [Fact]
    public void The_extension_is_laid_out_as_visual_studio_writes_it()
    {
        var plan = Plan("ForecastPlanner", "calc");
        var doc = XppScaffolder.CocExtension("ForecastPlanner", "class", "ForecastPlanner_Extension", plan.Wrappers);

        // BPXmlDocNoDocumentationComments: the class has a summary.
        Assert.StartsWith("/// <summary>", (string)doc.Descendants("Declaration").Single());
        // BPIndentationError: declaration and braces in column 5, body in column 9.
        var lines = ((string)doc.Descendants("Source").Single()).TrimEnd('\n').Split('\n')
            .SkipWhile(l => l.StartsWith("    /// ")).ToArray();
        Assert.Equal("    public static Qty calc(Qty _a, Qty _b)", lines[0]);
        Assert.Equal("    {", lines[1]);
        Assert.Equal("        Qty ret = next calc(_a, _b);", lines[2]);
        Assert.Equal("    }", lines[^1]);
    }

    [Fact]
    public void A_table_wins_over_a_same_named_form_that_sorts_first()
    {
        var kind = CocPlanner.DetectKind(_repo, "ForecastLine", ["validateWrite"], out var others);

        Assert.Equal("table", kind);
        Assert.Equal(["form"], others);
        Assert.Equal("public boolean validateWrite(boolean _skipCheck)",
            CocPlanner.Build(_repo, "ForecastLine", kind, ["validateWrite"], "FAB", false).Wrappers.Single().Declaration);
    }

    [Theory]
    [InlineData("validateField", "public boolean validateField(FieldId _fieldIdToCheck)")]
    [InlineData("insert", "public void insert()")]
    public void A_table_method_nothing_overrides_is_wrapped_with_the_kernel_signature(string method, string declaration)
    {
        var plan = CocPlanner.Build(_repo, "ForecastLine", "table", [method], "FAB", allowStub: false);

        Assert.Null(plan.ErrorCode);
        Assert.Equal(declaration, plan.Wrappers.Single().Declaration);
    }

    [Fact]
    public void A_reserved_kernel_method_is_refused()
        => Assert.Equal(CocPlanner.NotExtensible,
            CocPlanner.Build(_repo, "ForecastLine", "table", ["aosValidateInsert"], "FAB", allowStub: false).ErrorCode);

    [Theory]
    [InlineData("data-entity")]
    [InlineData("view")]
    [InlineData("map")]
    public void A_method_of_an_entity_view_or_map_is_read_from_its_file(string kind)
    {
        var file = Aot("ForecastThing", "public class ForecastThing extends common\n{\n}",
            ("validateWrite", "public boolean validateWrite()\n{\n    return true;\n}")).File;
        _repo.ApplyExtract(ExtractBatch.Empty("Forecasting") with
        {
            DataEntities = [new ExtractedDataEntity("ForecastThing", null, null, null, null, null, file, [])],
            Views = [new ExtractedView("ForecastThing", null, null, file, [])],
            Maps = [new ExtractedMap("ForecastThing", null, file, [])],
        });

        var plan = CocPlanner.Build(_repo, "ForecastThing", kind, ["validateWrite"], "FAB", allowStub: false);

        Assert.Null(plan.ErrorCode);
        Assert.Equal("public boolean validateWrite()", plan.Wrappers.Single().Declaration);
    }

    /// <summary>An entity, a view and a map named ForecastThing that declare <paramref name="methods"/> only.</summary>
    private void IndexEntityViewAndMap(params (string Name, string Source)[] methods)
    {
        var file = Aot("ForecastThing", "public class ForecastThing extends common\n{\n}", methods).File;
        _repo.ApplyExtract(ExtractBatch.Empty("Forecasting") with
        {
            DataEntities = [new ExtractedDataEntity("ForecastThing", null, null, null, null, null, file, [])],
            Views = [new ExtractedView("ForecastThing", null, null, file, [])],
            Maps = [new ExtractedMap("ForecastThing", null, file, [])],
        });
    }

    [Theory]
    [InlineData("validateWrite", "public boolean validateWrite()")]
    [InlineData("modifiedField", "public void modifiedField(FieldId _fieldId)")]
    public void An_entity_method_nothing_overrides_is_wrapped_with_the_kernel_signature(string method, string declaration)
    {
        IndexEntityViewAndMap(("postLoad", "public void postLoad()\n{\n    super();\n}"));

        var plan = CocPlanner.Build(_repo, "ForecastThing", "data-entity", [method], "FAB", allowStub: false);

        Assert.Null(plan.ErrorCode);
        Assert.Equal(declaration, plan.Wrappers.Single().Declaration);
    }

    [Fact]
    public void A_reserved_kernel_method_is_refused_on_an_entity()
        => Assert.Equal(CocPlanner.NotExtensible,
            CocPlanner.Build(_repo, "ForecastThing", "data-entity", ["aosValidateInsert"], "FAB", allowStub: false).ErrorCode);

    [Theory]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("delete")]
    public void A_write_method_of_a_view_is_refused_even_with_a_stub(string method)
    {
        IndexEntityViewAndMap();

        var plan = CocPlanner.Build(_repo, "ForecastThing", "view", [method], "FAB", allowStub: true);

        Assert.Equal(CocPlanner.NotExtensible, plan.ErrorCode);
        Assert.Contains("read-only", plan.Error);
    }

    [Theory]
    [InlineData("view")]
    [InlineData("map")]
    public void An_inherited_method_of_a_view_or_map_says_it_is_kernel_and_not_documented(string kind)
    {
        IndexEntityViewAndMap();

        var plan = CocPlanner.Build(_repo, "ForecastThing", kind, ["validateWrite"], "FAB", allowStub: false);

        Assert.Equal(CocPlanner.SignatureUnresolved, plan.ErrorCode);
        Assert.Contains("public boolean validateWrite()", plan.Error);
        Assert.Contains("tables and data entities only", plan.Error);
    }

    [Fact]
    public void The_kind_that_declares_the_method_wins()
        => Assert.Equal("form", CocPlanner.DetectKind(_repo, "ForecastLine", ["init"], out _));

    [Fact]
    public void An_unindexed_target_is_taken_as_a_class()
        => Assert.Equal("class", CocPlanner.DetectKind(_repo, "NoSuchThing", ["run"], out _));

    [Fact]
    public void An_internal_class_of_another_model_is_refused()
    {
        var plan = Plan("ForecastImportService", "initFromTemplate");

        Assert.Equal(CocPlanner.NotExtensible, plan.ErrorCode);
        Assert.Contains("internal", plan.Error);
        Assert.Empty(plan.Wrappers);
    }

    [Fact]
    public void An_internal_class_may_be_extended_inside_its_own_model()
    {
        var plan = CocPlanner.Build(_repo, "ForecastImportService", "class", new[] { "initFromTemplate" }, "Foundation", false);

        Assert.Null(plan.ErrorCode);
        Assert.Equal("protected ForecastSales initFromTemplate(ForecastSales _template, ForecastModelId _modelId, Qty _qty)",
            plan.Wrappers.Single().Declaration);
    }

    [Theory]
    [InlineData("secret", "private")]
    [InlineData("noHook", "Hookable(false)")]
    [InlineData("sealedRun", "final")]
    [InlineData("hidden", "InternalUseOnly")]
    public void A_method_that_cannot_be_wrapped_is_refused(string method, string reason)
    {
        var plan = Plan("ForecastPlanner", method);

        Assert.Equal(CocPlanner.NotExtensible, plan.ErrorCode);
        Assert.Contains(reason, plan.Error);
    }

    [Fact]
    public void An_unreadable_declaration_is_refused_unless_a_stub_is_allowed()
    {
        var refused = Plan("ForecastPlanner", "notThere");
        var stub = CocPlanner.Build(_repo, "ForecastPlanner", "class", new[] { "notThere" }, "FAB", allowStub: true);

        Assert.Equal(CocPlanner.SignatureUnresolved, refused.ErrorCode);
        Assert.Null(stub.ErrorCode);
        Assert.Equal("public void notThere()", stub.Wrappers.Single().Declaration);
        Assert.Contains("is a guess", Assert.Single(stub.Warnings));
    }

    [Theory]
    [InlineData("public Amount total(Qty _qty, NoYes _round = NoYes::No)", "public Amount total(Qty _qty, NoYes _round)", "Amount ret = next total(_qty, _round);", "signature line")]
    [InlineData("public Amount total(Qty _qty,", "public Amount total()", "Amount ret = next total();", "parameters are a guess")]
    public void A_stub_returns_what_the_index_says_the_method_returns(string line, string declaration, string call, string warning)
    {
        // The index row survives; the AOT file it was read from does not (an index built on another machine).
        _repo.ApplyExtract(ExtractBatch.Empty("Forecasting") with
        {
            Classes = [new ExtractedClass("ForecastTotals", null, false, false, Path.Combine(_dir, "gone.xml"),
                [new ExtractedMethod("total", line, "Amount", false)])],
        });

        var plan = CocPlanner.Build(_repo, "ForecastTotals", "class", ["total"], "FAB", allowStub: true);

        Assert.Null(plan.ErrorCode);
        var stub = plan.Wrappers.Single();
        Assert.Equal(declaration, stub.Declaration);
        Assert.Contains(call, stub.Source);
        Assert.Contains("return ret;", stub.Source);
        Assert.Contains(warning, Assert.Single(plan.Warnings));
    }

    [Fact]
    public void A_stub_for_an_inherited_method_of_a_view_uses_the_kernel_signature()
    {
        IndexEntityViewAndMap();

        var plan = CocPlanner.Build(_repo, "ForecastThing", "view", ["validateWrite"], "FAB", allowStub: true);

        Assert.Null(plan.ErrorCode);
        var stub = plan.Wrappers.Single();
        Assert.Equal("public boolean validateWrite()", stub.Declaration);
        Assert.Contains("boolean ret = next validateWrite();", stub.Source);
        Assert.Contains("not documented", Assert.Single(plan.Warnings));
    }

    [Theory]
    [InlineData(null, null, "class", "ForecastPlanner_Extension")]
    [InlineData(null, "FAB", "class", "ForecastPlanner_FAB_Class_Extension")]
    [InlineData(null, "FAB", "table", "ForecastPlanner_FAB_Table_Extension")]
    [InlineData("MyName_Extension", "FAB", "class", "MyName_Extension")]
    public void The_class_name_follows_name_then_suffix(string? name, string? suffix, string kind, string expected)
        => Assert.Equal(expected, CocPlanner.ExtensionName("ForecastPlanner", kind, name, suffix));

    [Fact]
    public void The_model_convention_is_read_from_its_extension_classes()
    {
        var names = new[] { "A_FAB_Class_Extension", "B_FAB_Table_Extension", "C_FAB_Form_Extension", "D_Extension" };

        Assert.Equal("FAB", CocPlanner.ConventionalSuffix(names));
        Assert.Null(CocPlanner.ConventionalSuffix(new[] { "A_Extension", "B_Extension", "C_FAB_Class_Extension" }));
    }

    [Fact]
    public void Get_class_brief_says_the_class_is_internal()
    {
        var details = _repo.GetClassDetails("ForecastImportService")!;
        var json = System.Text.Json.JsonSerializer.SerializeToElement(D365FO.Core.Analysis.ClassBrief.FromIndex(details));

        var visibility = json.GetProperty("visibility");
        Assert.Equal("internal", visibility.GetProperty("visibility").GetString());
        Assert.True(visibility.GetProperty("isInternal").GetBoolean());
    }

    [Theory]
    [InlineData("internal final class X\n{\n}", true, true, false)]
    [InlineData("[InternalUseOnly]\npublic class X\n{\n}", false, false, true)]
    [InlineData("/// internal note\npublic class X extends Y\n{\n}", false, false, false)]
    public void Class_facts_are_read_from_the_declaration(string declaration, bool isInternal, bool isFinal, bool internalUseOnly)
        => Assert.Equal(new CocPlanner.ClassFacts(isInternal, isFinal, internalUseOnly), CocPlanner.ReadClassFacts(declaration));
}
