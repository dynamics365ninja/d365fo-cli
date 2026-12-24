using System;
using System.Collections.Generic;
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
/// <c>analyze calls</c>: the callee and caller tree of one method, read from AOT XML by the real
/// extractor. Each call shape the reader resolves has a line in the fixture, and so do the two it
/// must not guess at: an untyped receiver and a kernel method.
/// </summary>
public sealed class CallsAnalysisTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"calls-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_root, "index.sqlite");

    public CallsAnalysisTests()
    {
        Class("ContosoBase", "public class ContosoBase\n{\n}",
            ("run", "public void run()\n{\n}"),
            ("process", "public void process()\n{\n    this.validate();\n}"),
            ("validate", "public boolean validate()\n{\n    return true;\n}"));
        Class("ContosoService", "public class ContosoService extends ContosoBase\n{\n    ContosoHelper helper;\n}",
            ("run", "public void run()\n{\n"
                  + "    ContosoHelper::format('x');\n"
                  + "    ContosoHelper h = new ContosoHelper();\n"
                  + "    h.log();\n"
                  + "    helper.log();\n"
                  + "    this.process();\n"
                  + "    unknownThing.go();\n"
                  + "    ContosoVehicle vehicle;\n"
                  + "    vehicle.insert();\n"
                  + "    vehicle.validateWrite();\n"
                  + "    // ContosoHelper::trim(); in a comment is no call\n"
                  + "    super();\n"
                  + "}"));
        Class("ContosoHelper", "public class ContosoHelper\n{\n}",
            ("new", "public void new()\n{\n}"),
            ("format", "public static str format(str _v)\n{\n    return ContosoHelper::trim(_v);\n}"),
            ("trim", "public static str trim(str _v)\n{\n    return ContosoHelper::format(_v);\n}"),
            ("log", "public void log()\n{\n}"));
        Class("ContosoJob", "public class ContosoJob\n{\n}",
            ("main", "public static void main(Args _args)\n{\n    ContosoService service = new ContosoService();\n    service.run();\n}"));
        Write("AxTable", "ContosoVehicle",
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoVehicle</Name><SourceCode><Methods>"
            + "<Method><Name>validateWrite</Name><Source><![CDATA[\npublic boolean validateWrite()\n{\n    return true;\n}\n]]></Source></Method>"
            + "</Methods></SourceCode><Fields /></AxTable>");

        Class("ContosoCasing", "public class ContosoCasing\n{\n}",
            ("go", "public void go()\n{\n    contosoHelper::format('x');\n    contosovehicle vehicle;\n    vehicle.validateWrite();\n}"));

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        repo.ApplyExtract(new MetadataExtractor().ExtractModel(
            Path.Combine(_root, "ContosoExt", "ContosoExt"), "ContosoExt", [], isCustom: true), sourceFingerprint: "fp-ContosoExt");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, "ContosoExt", "ContosoExt", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    private void Class(string name, string declaration, params (string Name, string Source)[] methods)
    {
        var body = string.Concat(methods.Select(m => $"<Method><Name>{m.Name}</Name><Source><![CDATA[\n{m.Source}\n]]></Source></Method>"));
        Write("AxClass", name,
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[\n{declaration}\n]]></Declaration><Methods>{body}</Methods></SourceCode></AxClass>");
    }

    private JsonElement Run(string target, string direction = "callees", int depth = 1)
    {
        var result = CallsAnalysis.Run(new MetadataRepository(DbPath), target, direction, depth);
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    private static Dictionary<string, JsonElement> ByCall(JsonElement nodes) =>
        nodes.EnumerateArray().ToDictionary(n => n.GetProperty("call").GetString()!);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Fact]
    public void Each_call_shape_resolves_to_the_method_that_answers_it()
    {
        var calls = ByCall(Run("ContosoService::run").GetProperty("callees"));
        Assert.Equal("ContosoHelper::format", Str(calls["ContosoHelper::format"], "target"));
        Assert.Equal("ContosoHelper::new", Str(calls["new ContosoHelper"], "target"));
        Assert.Equal("ContosoHelper::log", Str(calls["h.log"], "target"));
        // A member variable types the receiver as well as a local does.
        Assert.Equal("ContosoHelper::log", Str(calls["helper.log"], "target"));
        // this.process() is declared on the base class, not on ContosoService.
        Assert.Equal("ContosoBase::process", Str(calls["this.process"], "target"));
        Assert.Equal("ContosoBase::run", Str(calls["super"], "target"));
        Assert.Equal("ContosoVehicle::validateWrite", Str(calls["vehicle.validateWrite"], "target"));
    }

    [Fact]
    public void Names_resolve_without_case_as_in_xpp()
    {
        var data = Run("contosocasing::GO");
        Assert.Equal("ContosoCasing::go", data.GetProperty("root").GetProperty("target").GetString());
        var calls = ByCall(data.GetProperty("callees"));
        Assert.Equal("ContosoHelper::format", Str(calls["contosoHelper::format"], "target"));
        Assert.Equal("ContosoVehicle::validateWrite", Str(calls["vehicle.validateWrite"], "target"));
    }

    [Fact]
    public void An_untyped_receiver_is_unresolved_and_a_kernel_method_is_not_declared()
    {
        var calls = ByCall(Run("ContosoService::run").GetProperty("callees"));
        Assert.False(calls["unknownThing.go"].GetProperty("resolved").GetBoolean());
        Assert.Equal("ContosoVehicle::insert", Str(calls["vehicle.insert"], "target"));
        Assert.False(calls["vehicle.insert"].GetProperty("declared").GetBoolean());
    }

    [Fact]
    public void A_call_in_a_comment_is_not_a_callee()
    {
        Assert.DoesNotContain("ContosoHelper::trim", ByCall(Run("ContosoService::run").GetProperty("callees")).Keys);
    }

    [Fact]
    public void Depth_follows_callees_into_their_bodies_and_stops_at_recursion()
    {
        var format = ByCall(Run("ContosoService::run", depth: 3).GetProperty("callees"))["ContosoHelper::format"];
        var trim = ByCall(format.GetProperty("callees"))["ContosoHelper::trim"];
        var back = ByCall(trim.GetProperty("callees"))["ContosoHelper::format"];
        Assert.True(back.GetProperty("recursive").GetBoolean());
        Assert.False(back.TryGetProperty("callees", out _));

        var shallow = ByCall(Run("ContosoService::run", depth: 1).GetProperty("callees"))["ContosoHelper::format"];
        Assert.False(shallow.TryGetProperty("callees", out _));
    }

    [Fact]
    public void Callers_are_found_in_the_corpus()
    {
        var data = Run("ContosoService.run", direction: "callers");
        var callers = data.GetProperty("callers").EnumerateArray().Select(c => c.GetProperty("caller").GetString()).ToList();
        Assert.Contains("ContosoJob::main", callers);
        Assert.DoesNotContain("ContosoService::run", callers);
        Assert.Equal(JsonValueKind.Undefined, data.TryGetProperty("callees", out var c2) ? c2.ValueKind : JsonValueKind.Undefined);
    }

    [Theory]
    [InlineData("ContosoService")]
    [InlineData("ContosoService::")]
    [InlineData("")]
    public void A_target_that_is_not_a_method_is_refused(string target)
    {
        var result = CallsAnalysis.Run(new MetadataRepository(DbPath), target);
        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void A_method_nobody_declares_is_refused()
    {
        var result = CallsAnalysis.Run(new MetadataRepository(DbPath), "ContosoService::nothing");
        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.MethodNotFound, result.Error!.Code);
    }

    [Fact]
    public void An_unknown_direction_is_refused()
    {
        var result = CallsAnalysis.Run(new MetadataRepository(DbPath), "ContosoService::run", direction: "up");
        Assert.False(result.Ok);
    }
}
