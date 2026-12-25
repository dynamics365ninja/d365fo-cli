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
/// <c>analyze obsolete</c>: the uses a model's code makes of classes and methods marked
/// <c>[SysObsolete]</c>. The fixtures are AOT XML read by the real extractor, in two models: one
/// that retires its API, one that still calls it.
/// </summary>
public sealed class ObsoleteAnalysisTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"obsolete-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_root, "index.sqlite");

    public ObsoleteAnalysisTests()
    {
        Class("ContosoCore", "ContosoLegacyHelper",
            "[SysObsolete('Use ContosoFleetHelper instead', true)]\npublic class ContosoLegacyHelper\n{\n}",
            ("convert", "public static str convert(str _value)\n{\n    return _value;\n}"));
        Class("ContosoCore", "ContosoFleetHelper",
            "public class ContosoFleetHelper\n{\n}",
            ("oldRate", "[SysObsolete('Use rate() instead', false)]\npublic static real oldRate()\n{\n    return 1;\n}"),
            ("rate", "public static real rate()\n{\n    return 1;\n}"),
            ("legacyTotal", "[SysObsolete(\"Use total()\")]\npublic real legacyTotal()\n{\n    return 1;\n}"),
            ("legacyWeight", "[SysObsolete('Use weight()')]\npublic real legacyWeight()\n{\n    return 1;\n}"),
            ("init", "[SysObsolete('Use initFleet()')]\npublic void init()\n{\n}"));
        // The attribute is on a constant of the declaration block, which the index records against the class.
        Class("ContosoCore", "ContosoSettings",
            "public class ContosoSettings\n{\n    [SysObsolete('Use RateV2')]\n    public const real Rate = 1;\n}");
        Class("ContosoCore", "ContosoOther",
            "public class ContosoOther\n{\n}",
            ("init", "public void init()\n{\n}"));

        Class("ContosoExt", "ContosoVehicleService",
            "public class ContosoVehicleService\n{\n    ContosoFleetHelper helper;\n}",
            ("run", "public void run()\n{\n"
                  + "    ContosoLegacyHelper contosoLegacyHelper;\n"
                  + "    if (contosoLegacyHelper) { }\n"
                  + "    real r = ContosoFleetHelper::oldRate();\n"
                  + "    r += ContosoFleetHelper::rate();\n"
                  + "    r += helper.legacyTotal();\n"
                  + "    // ContosoFleetHelper::oldRate() in a comment is no use\n"
                  + "    info(\"ContosoLegacyHelper in a string is no use\");\n"
                  + "    helper.init();\n"
                  + "    ContosoSettings settings;\n"
                  + "    var o = ContosoNs.ContosoLegacyHelper.Value;\n"
                  + "}"),
            ("chained", "public real chained()\n{\n    return this.helperOf().legacyTotal();\n}"),
            ("unknown", "public void unknown(Object _o)\n{\n    _o.init();\n}"),
            ("macro", "public void macro()\n{\n    #define.legacyTotal(1)\n}"));
        Class("ContosoExt", "ContosoRetired",
            "[SysObsolete('Gone', false)]\npublic class ContosoRetired\n{\n}",
            ("go", "public void go()\n{\n    ContosoFleetHelper::oldRate();\n}"));

        // Inheritance, extension classes, another case, a data entity's method.
        Class("ContosoCore", "ContosoTruckHelper", "public class ContosoTruckHelper extends ContosoFleetHelper\n{\n}");
        Class("ContosoCore", "ContosoVanHelper", "public class ContosoVanHelper extends ContosoFleetHelper\n{\n}",
            ("legacyWeight", "public real legacyWeight()\n{\n    return 2;\n}"));
        Class("ContosoCore", "ContosoCased", "[Sysobsolete('Use ContosoOther')]\npublic class ContosoCased\n{\n}");
        Class("ContosoExt", "ContosoInheritedCalls", "public class ContosoInheritedCalls\n{\n}",
            ("truck", "public void truck()\n{\n    ContosoTruckHelper truck;\n    truck.legacyWeight();\n    ContosoTruckHelper::oldRate();\n}"),
            ("van", "public void van()\n{\n    ContosoVanHelper van;\n    van.legacyWeight();\n}"),
            ("others", "public void others()\n{\n    ContosoCased cased;\n}"));
        Class("ContosoExt", "ContosoFleetHelper_Extension", "[ExtensionOf(classStr(ContosoFleetHelper))]\nfinal class ContosoFleetHelper_Extension\n{\n}",
            ("contosoSum", "public real contosoSum()\n{\n    return this.legacyTotal();\n}"));
        var entities = Directory.CreateDirectory(Path.Combine(_root, "ContosoExt", "ContosoExt", "AxDataEntityView")).FullName;
        File.WriteAllText(Path.Combine(entities, "ContosoEntity.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoEntity</Name>"
            + "<SourceCode><Declaration><![CDATA[\npublic class ContosoEntity extends common\n{\n}\n]]></Declaration><Methods><Method><Name>postLoad</Name>"
            + "<Source><![CDATA[\npublic void postLoad()\n{\n    ContosoFleetHelper::oldRate();\n}\n]]></Source></Method></Methods></SourceCode></AxDataEntityView>");

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        foreach (var model in new[] { "ContosoCore", "ContosoExt" })
            repo.ApplyExtract(new MetadataExtractor().ExtractModel(
                Path.Combine(_root, model, model), model, [], isCustom: true), sourceFingerprint: "fp-" + model);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Class(string model, string name, string declaration, params (string Name, string Source)[] methods)
    {
        var dir = Path.Combine(_root, model, model, "AxClass");
        Directory.CreateDirectory(dir);
        var body = string.Concat(methods.Select(m => $"<Method><Name>{m.Name}</Name><Source><![CDATA[\n{m.Source}\n]]></Source></Method>"));
        File.WriteAllText(Path.Combine(dir, name + ".xml"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[\n{declaration}\n]]></Declaration><Methods>{body}</Methods></SourceCode></AxClass>");
    }

    private JsonElement Run(string model, bool nameOnly = true)
    {
        var result = ObsoleteAnalysis.Run(new MetadataRepository(DbPath), model, limit: 0, sitesPerTarget: 0, includeNameOnly: nameOnly);
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    private static JsonElement Target(JsonElement data, string target) =>
        data.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("target").GetString() == target);

    private static bool HasTarget(JsonElement data, string target) =>
        data.GetProperty("targets").EnumerateArray().Any(t => t.GetProperty("target").GetString() == target);

    [Fact]
    public void A_static_call_to_an_obsolete_method_is_reported_with_its_message_and_line()
    {
        var t = Target(Run("ContosoExt"), "ContosoFleetHelper::oldRate");
        Assert.Equal("Use rate() instead", t.GetProperty("message").GetString());
        Assert.False(t.GetProperty("error").GetBoolean());
        var site = Assert.Single(t.GetProperty("sites").EnumerateArray(), s => s.GetProperty("owner").GetString() == "ContosoVehicleService");
        Assert.Equal("run", site.GetProperty("method").GetString());
        Assert.Equal("real r = ContosoFleetHelper::oldRate();", site.GetProperty("text").GetString());
        Assert.True(site.GetProperty("line").GetInt32() > 1);
        Assert.Equal("exact", site.GetProperty("match").GetString());
    }

    [Fact]
    public void A_reference_to_an_obsolete_class_is_an_error_when_the_attribute_says_so()
    {
        var t = Target(Run("ContosoExt"), "ContosoLegacyHelper");
        Assert.True(t.GetProperty("error").GetBoolean());
        Assert.Equal(1, t.GetProperty("uses").GetInt32());
    }

    private static string[] Callers(JsonElement data, string target) =>
        Target(data, target).GetProperty("sites").EnumerateArray()
            .Select(s => s.GetProperty("owner").GetString() + "." + s.GetProperty("method").GetString()).ToArray();

    [Fact]
    public void An_inherited_obsolete_method_is_reported_and_one_hidden_by_an_override_is_not()
    {
        var data = Run("ContosoExt", nameOnly: false);
        Assert.Contains("ContosoInheritedCalls.truck", Callers(data, "ContosoFleetHelper::legacyWeight"));
        Assert.Contains("ContosoInheritedCalls.truck", Callers(data, "ContosoFleetHelper::oldRate"));
        Assert.DoesNotContain("ContosoInheritedCalls.van", Callers(data, "ContosoFleetHelper::legacyWeight"));
    }

    [Fact]
    public void This_in_an_extension_class_is_the_extended_class()
    {
        Assert.Contains("ContosoFleetHelper_Extension.contosoSum",
            Callers(Run("ContosoExt", nameOnly: false), "ContosoFleetHelper::legacyTotal"));
    }

    [Fact]
    public void The_attribute_counts_in_any_case()
    {
        Assert.Equal("Use ContosoOther", Target(Run("ContosoExt"), "ContosoCased").GetProperty("message").GetString());
    }

    [Fact]
    public void A_data_entity_method_is_searched()
    {
        Assert.Contains("ContosoEntity.postLoad", Callers(Run("ContosoExt"), "ContosoFleetHelper::oldRate"));
    }

    [Fact]
    public void A_referenced_model_the_index_does_not_hold_is_named()
    {
        Assert.Contains(ObsoleteAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt").Warnings!,
            w => w.Contains("is not known", StringComparison.Ordinal));

        var folder = Directory.CreateDirectory(Path.Combine(_root, "ContosoExt", "Descriptor")).FullName;
        void Describe(params string[] modules) => File.WriteAllText(Path.Combine(folder, "ContosoExt.xml"),
            "<AxModelInfo><ModelModule>ContosoExt</ModelModule><ModuleReferences xmlns:d2p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\">"
            + string.Concat(modules.Select(m => $"<d2p1:string>{m}</d2p1:string>")) + "</ModuleReferences><Name>ContosoExt</Name></AxModelInfo>");
        Describe("ContosoCore", "ContosoElsewhere");
        Assert.Contains(ObsoleteAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt").Warnings!,
            w => w.Contains("references ContosoElsewhere,", StringComparison.Ordinal));

        Describe("ContosoCore");
        Assert.Null(ObsoleteAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt").Warnings);
    }

    [Fact]
    public void Comments_and_strings_are_not_uses()
    {
        var sites = Target(Run("ContosoExt"), "ContosoFleetHelper::oldRate").GetProperty("sites").EnumerateArray()
            .Select(s => s.GetProperty("text").GetString()).ToList();
        Assert.DoesNotContain(sites, s => s!.StartsWith("//", StringComparison.Ordinal));
    }

    [Fact]
    public void A_member_variable_types_an_instance_call_exactly()
    {
        var t = Target(Run("ContosoExt"), "ContosoFleetHelper::legacyTotal");
        Assert.Contains(t.GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("method").GetString() == "run" && s.GetProperty("match").GetString() == "exact");
    }

    [Fact]
    public void A_chained_call_is_pinned_by_name_only_when_every_declaration_is_obsolete()
    {
        var t = Target(Run("ContosoExt"), "ContosoFleetHelper::legacyTotal");
        Assert.Contains(t.GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("method").GetString() == "chained" && s.GetProperty("match").GetString() == "name-only");
    }

    [Fact]
    public void Name_only_matches_are_left_out_unless_asked_for()
    {
        Assert.DoesNotContain(Target(Run("ContosoExt", nameOnly: false), "ContosoFleetHelper::legacyTotal").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("match").GetString() == "name-only");
    }

    [Fact]
    public void A_common_method_name_retired_by_one_class_is_not_blamed_on_an_untyped_receiver()
    {
        var t = Target(Run("ContosoExt"), "ContosoFleetHelper::init");
        // helper.init() is typed by the member variable; _o.init() is an Object and stays unblamed.
        var site = Assert.Single(t.GetProperty("sites").EnumerateArray());
        Assert.Equal("run", site.GetProperty("method").GetString());
    }

    [Fact]
    public void An_attribute_on_a_constant_of_the_declaration_does_not_make_the_class_obsolete()
    {
        var data = Run("ContosoExt");
        Assert.False(HasTarget(data, "ContosoSettings"));
        Assert.Equal(3, data.GetProperty("obsoleteIndexed").GetProperty("classes").GetInt32());
    }

    [Fact]
    public void A_namespace_segment_and_a_macro_are_not_uses()
    {
        var data = Run("ContosoExt");
        // ContosoNs.ContosoLegacyHelper names a namespace member, and contosoLegacyHelper the variable,
        // not the class: only the declaration counts.
        Assert.Equal(1, Target(data, "ContosoLegacyHelper").GetProperty("uses").GetInt32());
        Assert.DoesNotContain(Target(data, "ContosoFleetHelper::legacyTotal").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("method").GetString() == "macro");
    }

    [Fact]
    public void Code_that_is_itself_obsolete_is_skipped()
    {
        var data = Run("ContosoExt");
        Assert.DoesNotContain(Target(data, "ContosoFleetHelper::oldRate").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("owner").GetString() == "ContosoRetired");
        // Its declaration block and its one method.
        Assert.Equal(2, data.GetProperty("summary").GetProperty("skippedObsoleteCode").GetInt32());
    }

    [Fact]
    public void What_the_model_retires_itself_is_listed_as_declared()
    {
        var declared = Run("ContosoExt").GetProperty("declared").EnumerateArray().ToList();
        var own = Assert.Single(declared);
        Assert.Equal("ContosoRetired", own.GetProperty("target").GetString());
        Assert.Equal("Gone", own.GetProperty("message").GetString());
    }

    [Fact]
    public void A_model_without_uses_answers_empty_with_its_coverage()
    {
        var data = Run("ContosoCore");
        Assert.False(HasTarget(data, "ContosoFleetHelper::oldRate"));
        Assert.True(data.GetProperty("coverage").GetProperty("filesRead").GetInt32() >= 3);
    }

    [Fact]
    public void A_missing_model_is_refused_with_a_hint()
    {
        var result = ObsoleteAnalysis.Run(new MetadataRepository(DbPath), null);
        Assert.False(result.Ok);
        Assert.Contains("--model", result.Error!.Hint);
    }

    [Fact]
    public void An_unreadable_corpus_says_so_instead_of_reporting_no_uses()
    {
        Directory.Delete(Path.Combine(_root, "ContosoExt"), recursive: true);
        var result = ObsoleteAnalysis.Run(new MetadataRepository(DbPath), "ContosoExt");
        Assert.True(result.Ok);
        Assert.Contains(result.Warnings!, w => w.Contains("evidence of absence", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("'Use rate() instead', true", "Use rate() instead", true)]
    [InlineData("\"Use total()\"", "Use total()", false)]
    [InlineData("'true story', false", "true story", false)]
    [InlineData("", null, false)]
    public void The_attribute_arguments_give_the_message_and_the_error_flag(string raw, string? message, bool error)
    {
        var note = ObsoleteAnalysis.Parse(raw);
        Assert.Equal(message, note.Message);
        Assert.Equal(error, note.Error);
    }
}
