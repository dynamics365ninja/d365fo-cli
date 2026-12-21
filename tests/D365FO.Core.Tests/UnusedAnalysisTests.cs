using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>analyze unused</c>: the classes and methods of a model that nothing names. Each exclusion
/// is a way code is reached without its name being written, and each has a fixture here: the
/// real extractor reads AOT XML in three models (a base, the model under test, a dependent).
/// </summary>
public sealed class UnusedAnalysisTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_root, "index.sqlite");

    public UnusedAnalysisTests()
    {
        Class("ContosoCore", "SysTestCase", "public class SysTestCase\n{\n}", ("setUp", "public void setUp()\n{\n}"));
        Class("ContosoCore", "ContosoCorePlugin", "public abstract class ContosoCorePlugin\n{\n}", ("apply", "public abstract void apply()\n{\n}"));
        Class("ContosoCore", "ContosoCoreBase", "public class ContosoCoreBase\n{\n}", ("compute", "public real compute()\n{\n    return 0;\n}"));

        Class("ContosoExt", "ContosoUnusedHelper", "public class ContosoUnusedHelper\n{\n}",
            ("format", "public static str format(str _v)\n{\n    return _v;\n}"));
        Class("ContosoExt", "ContosoUsedHelper", "public class ContosoUsedHelper\n{\n}",
            ("format", "public static str format(str _v)\n{\n    return _v;\n}"));
        Class("ContosoExt", "ContosoService", "public class ContosoService\n{\n}",
            ("run", "public void run()\n{\n    ContosoUsedHelper::format('x');\n    ContosoChild child = new ContosoChild();\n    this.helperUsed();\n    // this.helperDead(); is a comment\n}"),
            ("helperUsed", "private void helperUsed()\n{\n}"),
            ("helperDead", "private void helperDead()\n{\n    this.helperDead();\n}"));
        Class("ContosoExt", "ContosoChild", "public class ContosoChild extends ContosoCoreBase\n{\n}",
            ("compute", "public real compute()\n{\n    return 1;\n}"));
        Class("ContosoExt", "ContosoPlugin", "public class ContosoPlugin extends ContosoCorePlugin\n{\n}",
            ("apply", "public void apply()\n{\n}"));
        Class("ContosoExt", "ContosoHandlers", "public final class ContosoHandlers\n{\n}",
            ("onPosted", "[PostHandlerFor(classStr(ContosoService), methodStr(ContosoService, run))]\npublic static void onPosted(XppPrePostArgs _args)\n{\n}"));
        Class("ContosoExt", "CustTable_ContosoExt_Extension",
            "[ExtensionOf(tableStr(CustTable))]\nfinal class CustTable_ContosoExt_Extension\n{\n}",
            ("contosoNewThing", "public void contosoNewThing()\n{\n}"));
        Class("ContosoExt", "ContosoServiceTest", "public class ContosoServiceTest extends SysTestCase\n{\n}",
            ("testRun", "public void testRun()\n{\n}"));
        Class("ContosoExt", "ContosoMenuTarget", "public class ContosoMenuTarget\n{\n}",
            ("main", "public static void main(Args _args)\n{\n}"));
        Class("ContosoExt", "ContosoExtApi", "public class ContosoExtApi\n{\n}",
            ("call", "public static void call()\n{\n}"));
        Class("ContosoExt", "ContosoExportAttribute", "public class ContosoExportAttribute extends SysAttribute\n{\n}");
        Class("ContosoExt", "ContosoExported", "[ContosoExport]\npublic class ContosoExported\n{\n}");
        Write("ContosoExt", "AxMenuItemAction", "ContosoMenuTarget",
            "<AxMenuItemAction xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns=\"Microsoft.Dynamics.AX.Metadata.V1\">"
            + "<Name>ContosoMenuTarget</Name><Object>ContosoMenuTarget</Object><ObjectType>Class</ObjectType></AxMenuItemAction>");

        Class("ContosoApp", "ContosoAppRunner", "public class ContosoAppRunner\n{\n}",
            ("go", "public void go()\n{\n    ContosoExtApi::call();\n}"));

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        Apply(repo, "ContosoCore", []);
        Apply(repo, "ContosoExt", ["ContosoCore"]);
        Apply(repo, "ContosoApp", ["ContosoExt"]);
    }

    private void Apply(MetadataRepository repo, string model, string[] dependsOn)
    {
        var dir = Path.Combine(_root, model, model);
        Directory.CreateDirectory(dir);
        var batch = new MetadataExtractor().ExtractModel(dir, model, [], isCustom: true) with { Dependencies = dependsOn };
        repo.ApplyExtract(batch, sourceFingerprint: "fp-" + model);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string model, string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, model, model, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    private void Class(string model, string name, string declaration, params (string Name, string Source)[] methods)
    {
        var body = string.Concat(methods.Select(m => $"<Method><Name>{m.Name}</Name><Source><![CDATA[\n{m.Source}\n]]></Source></Method>"));
        Write(model, "AxClass", name,
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[\n{declaration}\n]]></Declaration><Methods>{body}</Methods></SourceCode></AxClass>");
    }

    private JsonElement Run(bool includeLow = false)
    {
        var result = UnusedAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt", includeLow, limit: 0);
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    private static string[] Classes(JsonElement data) =>
        data.GetProperty("classes").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();

    private static string[] Methods(JsonElement data) =>
        data.GetProperty("methods").EnumerateArray()
            .Select(m => m.GetProperty("owner").GetString() + "." + m.GetProperty("method").GetString()).ToArray();

    [Fact]
    public void A_class_nothing_names_is_reported_with_high_confidence()
    {
        var c = Run().GetProperty("classes").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ContosoUnusedHelper");
        Assert.Equal("high", c.GetProperty("confidence").GetString());
    }

    [Fact]
    public void The_methods_of_an_unused_class_are_not_listed_again()
    {
        Assert.DoesNotContain("ContosoUnusedHelper.format", Methods(Run()));
    }

    [Fact]
    public void A_class_called_from_the_model_is_not_reported()
    {
        Assert.DoesNotContain("ContosoUsedHelper", Classes(Run()));
    }

    [Fact]
    public void A_class_called_only_from_a_dependent_model_is_not_reported()
    {
        var data = Run();
        Assert.DoesNotContain("ContosoExtApi", Classes(data));
        Assert.Contains("ContosoApp", data.GetProperty("searched").GetProperty("models").EnumerateArray().Select(m => m.GetString()));
    }

    [Fact]
    public void A_private_method_that_only_calls_itself_is_reported_and_a_called_one_is_not()
    {
        var methods = Methods(Run());
        Assert.Contains("ContosoService.helperDead", methods);
        Assert.DoesNotContain("ContosoService.helperUsed", methods);
        Assert.DoesNotContain("ContosoService.run", methods);
    }

    [Fact]
    public void An_override_of_a_base_method_is_not_reported()
    {
        Assert.DoesNotContain("ContosoChild.compute", Methods(Run()));
    }

    [Fact]
    public void Chain_of_command_handler_test_and_menu_item_classes_are_excluded()
    {
        var data = Run(includeLow: true);
        var classes = Classes(data);
        Assert.DoesNotContain("CustTable_ContosoExt_Extension", classes);
        Assert.DoesNotContain("ContosoHandlers", classes);
        Assert.DoesNotContain("ContosoServiceTest", classes);
        Assert.DoesNotContain("ContosoMenuTarget", classes);
        Assert.DoesNotContain("CustTable_ContosoExt_Extension.contosoNewThing", Methods(data));
        Assert.DoesNotContain("ContosoHandlers.onPosted", Methods(data));
    }

    [Fact]
    public void An_attribute_class_used_without_its_suffix_is_not_reported()
    {
        Assert.DoesNotContain("ContosoExportAttribute", Classes(Run(includeLow: true)));
    }

    [Fact]
    public void A_class_extending_another_models_class_is_low_confidence_and_hidden_by_default()
    {
        Assert.DoesNotContain("ContosoPlugin", Classes(Run()));
        var c = Run(includeLow: true).GetProperty("classes").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ContosoPlugin");
        Assert.Equal("low", c.GetProperty("confidence").GetString());
        Assert.Contains("ContosoCorePlugin", c.GetProperty("why")[0].GetString());
    }

    [Fact]
    public void A_class_with_a_discovery_attribute_is_low_confidence()
    {
        var c = Run(includeLow: true).GetProperty("classes").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ContosoExported");
        Assert.Equal("low", c.GetProperty("confidence").GetString());
    }

    [Fact]
    public void A_missing_model_is_refused_with_a_hint()
    {
        var result = UnusedAnalysis.Run(new MetadataRepository(DbPath), " ");
        Assert.False(result.Ok);
        Assert.Contains("--model", result.Error!.Hint);
    }

    [Fact]
    public void An_unreadable_corpus_says_so()
    {
        Directory.Delete(Path.Combine(_root, "ContosoExt"), recursive: true);
        Directory.Delete(Path.Combine(_root, "ContosoApp"), recursive: true);
        var result = UnusedAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt");
        Assert.True(result.Ok);
        Assert.Contains(result.Warnings!, w => w.Contains("evidence of absence", StringComparison.Ordinal));
        Assert.Empty(JsonSerializer.SerializeToElement(result.Data, D365Json.Options).GetProperty("classes").EnumerateArray());
    }

    [Fact]
    public void A_model_with_dependents_has_no_corpus_warning()
    {
        var result = UnusedAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt");
        Assert.True(result.Ok);
        Assert.Null(result.Warnings);
    }

    [Fact]
    public void A_model_nothing_depends_on_says_only_its_own_code_was_searched()
    {
        var result = UnusedAnalysis.Run(new MetadataRepository(DbPath), "ContosoApp");
        Assert.True(result.Ok);
        Assert.Contains(result.Warnings!, w => w.Contains("only its own X++ was searched", StringComparison.Ordinal));
    }
}
