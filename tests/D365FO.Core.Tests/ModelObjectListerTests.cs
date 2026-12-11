using System.Text.Json;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary><c>models objects</c>: every indexed object of one model.</summary>
public class ModelObjectListerTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-modelobjects-{Guid.NewGuid():N}.sqlite");
    private readonly string _classPath = Path.Combine(Path.GetTempPath(), $"ConCalc-{Guid.NewGuid():N}.xml");
    private readonly MetadataRepository _repo;

    public ModelObjectListerTests()
    {
        File.WriteAllText(_classPath, """
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ConCalc</Name>
              <SourceCode>
                <Declaration><![CDATA[
            [ExtensionOf(classStr(Other))]
            internal final class ConCalc extends RunBase
            {
            }
            ]]></Declaration>
                <Methods>
                  <Method><Name>run</Name><Source><![CDATA[
                public void run()
                {
                    info("x");
                }
            ]]></Source></Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ConModel") with
        {
            Classes = new[]
            {
                new ExtractedClass("ConCalc", "RunBase", false, true, _classPath, Array.Empty<ExtractedMethod>()),
                new ExtractedClass("ConGone", null, true, false, Path.Combine(Path.GetTempPath(), "no-such-file.xml"), Array.Empty<ExtractedMethod>()),
            },
            MenuItems = new[] { new ExtractedMenuItem("ConCalcRun", "Action", "ConCalc", "Class", null) },
            Extensions = new[] { new ExtractedObjectExtension("Table", "CustTable", "CustTable.ConModel", null) },
        }, sourceFingerprint: "fp-con");
        _repo.ApplyExtract(ExtractBatch.Empty("OtherModel") with
        {
            Classes = new[] { new ExtractedClass("OtherClass", null, false, false, null, Array.Empty<ExtractedMethod>()) },
        }, sourceFingerprint: "fp-other");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _classPath })
            if (File.Exists(p)) File.Delete(p);
    }

    private static JsonElement Data(ToolResult<object> result)
    {
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    [Fact]
    public void Lists_the_objects_of_one_model_only_by_kind()
    {
        var data = Data(ModelObjectLister.List(_repo, "conmodel", null, false));

        Assert.Equal("ConModel", data.GetProperty("model").GetString());
        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new[] { "Class:ConCalc", "Class:ConGone", "MenuItem:ConCalcRun", "Extension:CustTable.ConModel" },
            items.Select(i => $"{i.GetProperty("kind").GetString()}:{i.GetProperty("name").GetString()}").ToArray());
        Assert.Equal("RunBase", items[0].GetProperty("extends").GetString());
        Assert.True(items[0].GetProperty("final").GetBoolean());
        Assert.Equal("Action", items[2].GetProperty("detail").GetString());
        Assert.Equal("Table CustTable", items[3].GetProperty("detail").GetString());
        Assert.False(items[0].TryGetProperty("methods", out var m) && m.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void With_methods_reads_access_and_method_line_counts_and_flags_unreadable_classes()
    {
        var data = Data(ModelObjectLister.List(_repo, "ConModel", "class", true));
        var items = data.GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(2, items.Count);
        Assert.Equal("internal", items[0].GetProperty("access").GetString());
        var run = Assert.Single(items[0].GetProperty("methods").EnumerateArray());
        Assert.Equal("run", run.GetProperty("name").GetString());
        Assert.Equal(4, run.GetProperty("lines").GetInt32());
        Assert.True(items[1].GetProperty("sourceUnavailable").GetBoolean());
    }

    [Fact]
    public void Refuses_an_unknown_model_or_kind()
    {
        Assert.Equal("MODEL_NOT_FOUND", ModelObjectLister.List(_repo, "NoSuch", null, false).Error!.Code);
        Assert.Equal(D365FoErrorCodes.BadInput, ModelObjectLister.List(_repo, "ConModel", "Widget", false).Error!.Code);
    }

    [Theory]
    [InlineData("class A {}", "public")]
    [InlineData("public class A extends B {}", "public")]
    [InlineData("internal final class A {}", "internal")]
    [InlineData("[SomeAttribute]\nfinal internal class A {}", "internal")]
    [InlineData("/// <summary>x</summary>\nabstract class A {}", "public")]
    public void Access_is_read_from_the_declaration_and_defaults_to_public(string declaration, string access)
        => Assert.Equal(access, ModelObjectLister.AccessOf(declaration));
}
