using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate coc</c> on a name that is a table and a form: the kind that declares the method is
/// extended, and a form-only method is not reported unknown by the grounding gate, which can
/// prove methods only for classes and tables (VM round 2: CustTable.shouldCreateRecordBasedOnDirParty).
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateCocKindTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-cockind-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateCocKindTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");

        var table = Aot("AxTable", "ZzLine", "public class ZzLine extends common\n{\n}",
            ("validateWrite", "public boolean validateWrite()\n{\n    return true;\n}"));
        var form = Aot("AxForm", "ZzLineForm", "[Form]\npublic class ZzLine extends FormRun\n{\n}",
            ("formOnly", "public void formOnly()\n{\n}"));

        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("Contoso") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("ZzLine", null, table, []) { Methods = [new ExtractedMethod("validateWrite", null, null, false)] } },
            Forms = new[] { new ExtractedForm("ZzLine", form, []) },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Aot(string root, string file, string declaration, params (string Name, string Source)[] methods)
    {
        var path = Path.Combine(_root, file + ".xml");
        new XDocument(new XElement(root,
            new XElement("Name", file),
            new XElement("SourceCode",
                new XElement("Declaration", new XCData(declaration)),
                new XElement("Methods", methods.Select(m => new XElement("Method",
                    new XElement("Name", m.Name), new XElement("Source", new XCData(m.Source)))))))).Save(path);
        return path;
    }

    private static (int Exit, string Json) Run(params string[] args)
    {
        var originalOut = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(new StringWriter()),
            }));
            return (app.Run([.. args, "--output", "json"]), writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void A_form_only_method_extends_the_form_without_an_unknown_method_finding()
    {
        var output = Path.Combine(_root, "ZzLine_Extension.xml");

        var (exit, json) = Run("generate", "coc", "ZzLine", "--method", "formOnly", "--out", output);

        Assert.True(exit == 0, json);
        Assert.Contains("formStr(ZzLine)", File.ReadAllText(output));
        Assert.DoesNotContain("unknown-method", json);
    }

    [Fact]
    public void A_table_method_extends_the_table_and_warns_about_the_form()
    {
        var output = Path.Combine(_root, "ZzLine_Table.xml");

        var (exit, json) = Run("generate", "coc", "ZzLine", "--method", "validateWrite", "--out", output);

        Assert.True(exit == 0, json);
        Assert.Contains("tableStr(ZzLine)", File.ReadAllText(output));
        Assert.Contains("also a form", JsonDocument.Parse(json).RootElement.ToString());
    }
}
