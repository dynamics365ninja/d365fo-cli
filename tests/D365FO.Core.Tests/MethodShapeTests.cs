using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A method's declaration read from its source: the whole signature when it spans several lines,
/// access, static, parameters with defaults, and the flights and features the body checks.
/// </summary>
public sealed class MethodShapeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"methodshape-{Guid.NewGuid():N}");

    public MethodShapeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // One parameter on each line, aligned with runs of spaces, defaults with quotes and enum
    // values, a comma that starts a line, and the doc comment and attribute in front: the
    // layout most framework methods use.
    private const string MultiLine = """
            /// <summary>Calculates tax.</summary>
            /// <param name = "_taxGroup">The tax group.</param>
            [Hookable(false)]
            TaxAmountCur calcWithoutSource(TaxGroup              _taxGroup,
                                           TransDate             _taxDate,
                                           TaxBase               _baseQty          = 0,   // in base unit
                                           UnitOfMeasureSymbol   _baseUnit         = '',
                                           TaxDirection          _taxDirection     = TaxDirection::OutgoingTax
                                           ,TransDate            _calculationDate = _taxDate
                                           )
            {
                return 0;
            }
        """;

    [Fact]
    public void A_signature_over_several_lines_is_read_whole_on_one_line()
    {
        var shape = MethodShape.FromSource("calcWithoutSource", MultiLine)!;

        Assert.Equal(
            "TaxAmountCur calcWithoutSource(TaxGroup _taxGroup, TransDate _taxDate, TaxBase _baseQty = 0, " +
            "UnitOfMeasureSymbol _baseUnit = '', TaxDirection _taxDirection = TaxDirection::OutgoingTax, " +
            "TransDate _calculationDate = _taxDate)",
            shape.Signature);
        Assert.Equal("TaxAmountCur", shape.ReturnType);
        Assert.Equal("public", shape.Access);          // no modifier: X++ treats it as public
        Assert.False(shape.Static);
        Assert.Equal(
            [("TaxGroup", "_taxGroup", null), ("TransDate", "_taxDate", null), ("TaxBase", "_baseQty", "0"),
             ("UnitOfMeasureSymbol", "_baseUnit", "''"), ("TaxDirection", "_taxDirection", "TaxDirection::OutgoingTax"),
             ("TransDate", "_calculationDate", "_taxDate")],
            shape.Parameters.Select(p => (p.Type, p.Name, p.Default)).ToArray());
    }

    [Theory]
    [InlineData("internal static FmFlight instance()\n{\n}", "instance", "internal", true)]
    [InlineData("protected void run()\n{\n}", "run", "protected", false)]
    [InlineData("private final str label()\n{\n}", "label", "private", false)]
    [InlineData("public display Amount total()\n{\n}", "total", "public", false)]
    [InlineData("static void main(Args _args)\n{\n}", "main", "public", true)]
    public void Access_and_static_come_from_the_modifiers(string source, string name, string access, bool isStatic)
    {
        var shape = MethodShape.FromSource(name, source)!;

        Assert.Equal(access, shape.Access);
        Assert.Equal(isStatic, shape.Static);
    }

    /// <summary>Shipped methods declare .NET types by their namespace, with generic arguments and arrays.</summary>
    [Theory]
    [InlineData("internal static System.DateTime toDateTime(real _seconds)\n{\n}", "toDateTime", "System.DateTime", "real")]
    [InlineData("internal static void waitFor(System.Threading.Tasks.Task[] _tasks)\n{\n}", "waitFor", "void", "System.Threading.Tasks.Task[]")]
    [InlineData("internal static System.Collections.Generic.Dictionary<System.String, System.Int32> count(\n    System.Collections.Generic.Dictionary<System.String, System.Int32> _map)\n{\n}",
        "count", "System.Collections.Generic.Dictionary<System.String, System.Int32>", "System.Collections.Generic.Dictionary<System.String, System.Int32>")]
    public void A_dotnet_return_or_parameter_type_is_read(string source, string name, string returnType, string parameterType)
    {
        var shape = MethodShape.FromSource(name, source)!;

        Assert.NotNull(shape);
        Assert.Equal("internal", shape.Access);
        Assert.True(shape.Static);
        Assert.Equal(returnType, shape.ReturnType);
        Assert.Equal(parameterType, Assert.Single(shape.Parameters).Type);
    }

    [Theory]
    [InlineData("','")]
    [InlineData("' , '")]
    [InlineData("\"a  (b) // c\"")]
    public void The_text_of_a_default_value_is_kept_as_written(string literal)
    {
        var shape = MethodShape.FromSource("join", $"public str join(List _items,  str _separator =  {literal})\n{{\n}}")!;

        Assert.Equal(literal, shape.Parameters[1].Default);
        Assert.Equal($"public str join(List _items, str _separator = {literal})", shape.Signature);
    }

    [Fact]
    public void Flights_and_features_the_body_checks_are_listed_once_each()
    {
        var shape = MethodShape.FromSource("calcWeightKg", """
            public static Weight calcWeightKg(Weight _weight)
            {
                if (FmItemWeightFlight::instance().isEnabled() && FmItemWeightFlight::instance().isEnabled())
                {
                    // FmCommentedFlight::instance().isEnabled() is a comment, not a check
                }
                if (FeatureStateProvider::isFeatureEnabled(FmWeightFeature::instance()))
                {
                }
                return _weight;
            }
            """)!;

        Assert.Equal(["FmItemWeightFlight"], shape.Flights);
        Assert.Equal(["FmWeightFeature"], shape.Features);
    }

    [Fact]
    public void A_call_with_the_same_name_is_not_taken_for_the_declaration()
        => Assert.Equal("public void run()", MethodShape.FromSource("run", "public void run()\n{\n    next run();\n}")!.Signature);

    [Theory]
    [InlineData("internal static void run()", "internal")]
    [InlineData("void run()", "public")]
    [InlineData(null, "public")]
    public void Access_of_an_indexed_signature(string? signature, string access)
    {
        Assert.Equal(access, MethodShape.AccessOf(signature));
        Assert.Equal(access, new MethodInfo("run", signature, "void", false).Access);
    }

    [Fact]
    public void Class_brief_reads_each_method_from_the_aot_file()
    {
        var file = Path.Combine(_dir, "FmTax.xml");
        new XDocument(new XElement("AxClass",
            new XElement("Name", "FmTax"),
            new XElement("SourceCode",
                new XElement("Declaration", new XCData("internal final class FmTax\n{\n}")),
                new XElement("Methods",
                    new XElement("Method", new XElement("Name", "calcWithoutSource"), new XElement("Source", new XCData(MultiLine))))))).Save(file);
        var details = new ClassDetails(
            new ClassInfo(1, "FmTax", "FmModel", null, false, true, file),
            [new MethodInfo("calcWithoutSource", "TaxAmountCur calcWithoutSource(TaxGroup              _taxGroup,", "TaxAmountCur", false)],
            []);

        var brief = JsonSerializer.SerializeToNode(ClassBrief.FromIndex(details))!;

        var method = brief["methods"]![0]!;
        Assert.EndsWith("TransDate _calculationDate = _taxDate)", (string?)method["signature"]);
        Assert.Equal("public", (string?)method["access"]);
        Assert.Equal(6, method["parameters"]!.AsArray().Count);
        Assert.Equal("TaxDirection::OutgoingTax", (string?)method["parameters"]![4]!["default"]);
        Assert.Equal("internal", (string?)brief["visibility"]!["visibility"]);
    }

    [Fact]
    public void Class_brief_without_a_readable_source_keeps_the_indexed_signature()
    {
        var details = new ClassDetails(
            new ClassInfo(1, "FmTax", "FmModel", null, false, false, Path.Combine(_dir, "missing.xml")),
            [new MethodInfo("instance", "internal static FmTax instance()", "FmTax", true)],
            []);

        var method = JsonSerializer.SerializeToNode(ClassBrief.FromIndex(details))!["methods"]![0]!;

        Assert.Equal("internal static FmTax instance()", (string?)method["signature"]);
        Assert.Equal("internal", (string?)method["access"]);
        Assert.Null(method["parameters"]);
    }

    [Fact]
    public void The_extractor_indexes_the_whole_declaration()
    {
        var model = Path.Combine(_dir, "FmPkg", "FmPkg", "AxClass");
        Directory.CreateDirectory(model);
        new XDocument(new XElement("AxClass",
            new XElement("Name", "FmTax"),
            new XElement("SourceCode",
                new XElement("Declaration", new XCData("class FmTax\n{\n}")),
                new XElement("Methods",
                    new XElement("Method", new XElement("Name", "calcWithoutSource"), new XElement("Source", new XCData(MultiLine)))))))
            .Save(Path.Combine(model, "FmTax.xml"));

        var method = new MetadataExtractor().ExtractAll(_dir).Single().Classes.Single().Methods.Single();

        Assert.StartsWith("TaxAmountCur calcWithoutSource(TaxGroup _taxGroup, TransDate _taxDate,", method.Signature);
        Assert.EndsWith("TransDate _calculationDate = _taxDate)", method.Signature);
        Assert.Equal("TaxAmountCur", method.ReturnType);
    }

    [Fact]
    public void Mcp_get_method_gives_access_parameters_and_flights()
    {
        var file = Path.Combine(_dir, "FmUtil.xml");
        new XDocument(new XElement("AxClass",
            new XElement("Name", "FmUtil"),
            new XElement("SourceCode",
                new XElement("Declaration", new XCData("class FmUtil\n{\n}")),
                new XElement("Methods",
                    new XElement("Method", new XElement("Name", "calcWeightKg"), new XElement("Source", new XCData(
                        "/// <summary>Weight.</summary>\ninternal static Weight calcWeightKg(Weight _weight,\n    boolean _round = true)\n" +
                        "{\n    if (FmItemWeightFlight::instance().isEnabled()) { }\n    return _weight;\n}")))))))
            .Save(file);
        var db = Path.Combine(_dir, "index.sqlite");
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("FmModel") with
        {
            Classes = [new ExtractedClass("FmUtil", null, false, false, file, [new ExtractedMethod("calcWeightKg", null, null, true)])],
        });
        try
        {
            var descriptor = D365FO.Mcp.ToolCatalog.All.Single(d => d.Name == "get_method");
            var result = descriptor.Invoke(new D365FO.Mcp.ToolHandlers(repo),
                JsonDocument.Parse("""{"name":"FmUtil","method":"calcWeightKg","include":"signature"}""").RootElement);

            var data = JsonDocument.Parse(D365Json.Serialize(result)).RootElement.GetProperty("data");
            Assert.Equal("internal static Weight calcWeightKg(Weight _weight, boolean _round = true)", data.GetProperty("signature").GetString());
            Assert.Equal("internal", data.GetProperty("access").GetString());
            Assert.True(data.GetProperty("static").GetBoolean());
            Assert.Equal("true", data.GetProperty("parameters")[1].GetProperty("default").GetString());
            Assert.Equal("FmItemWeightFlight", data.GetProperty("flights")[0].GetString());
            Assert.False(data.TryGetProperty("source", out _));
        }
        finally
        {
            SqlitePool.ReleaseFor(db);
        }
    }
}
