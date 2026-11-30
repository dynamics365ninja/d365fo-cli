using System.Text.Json;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The CoC and event-handler lists had no row cap. A heavily extended standard class answers
/// with hundreds of rows (SalesLine: 151 CoC rows, 22 KB) when the caller wanted the first few.
/// </summary>
public class ExtensionListCapTests : IDisposable
{
    private const int Wrappers = 5;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-listcap-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public ExtensionListCapTests()
    {
        _dbPath = Path.Combine(_root, "index.sqlite");
        var classes = Path.Combine(_root, "Packages", "CocCap", "CocCap", "AxClass");
        Directory.CreateDirectory(classes);
        for (var i = 0; i < Wrappers; i++)
        {
            File.WriteAllText(Path.Combine(classes, $"CustTableCap{i}_Extension.xml"), $$"""
                <AxClass>
                  <Name>CustTableCap{{i}}_Extension</Name>
                  <SourceCode>
                    <Declaration>[ExtensionOf(tableStr(CustTable))]
                final class CustTableCap{{i}}_Extension
                {
                }</Declaration>
                    <Methods>
                      <Method><Name>insert</Name><Source>public void insert() { next insert(); }</Source></Method>
                    </Methods>
                  </SourceCode>
                </AxClass>
                """);
        }
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")))
            _repo.ApplyExtract(batch);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Coc_list_is_cut_at_the_limit_and_says_how_many_it_left_out()
    {
        var data = Data(new ToolHandlers(_repo).FindCoc("CustTable", limit: 3));

        Assert.Equal(3, data.GetProperty("count").GetInt32());
        Assert.Equal(3, data.GetProperty("items").GetArrayLength());
        Assert.Equal(Wrappers, data.GetProperty("total").GetInt32());
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Contains("2 more row(s)", data.GetProperty("hint").GetString());
    }

    [Fact]
    public void A_list_within_the_limit_keeps_its_old_shape()
    {
        var data = Data(new ToolHandlers(_repo).FindCoc("CustTable"));

        Assert.Equal(Wrappers, data.GetProperty("count").GetInt32());
        Assert.False(data.TryGetProperty("total", out _));
        Assert.False(data.TryGetProperty("truncated", out _));
    }

    [Fact]
    public void A_limit_of_zero_returns_every_row()
    {
        var data = Data(new ToolHandlers(_repo).FindCoc("CustTable", limit: 0));

        Assert.Equal(Wrappers, data.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void Mcp_extension_info_honours_limit()
    {
        var args = JsonDocument.Parse("""{ "mode": "coc", "target": "CustTable", "limit": 2 }""").RootElement;
        var tool = ToolCatalog.All.Single(t => t.Name == "extension_info");

        var data = Data((D365FO.Core.ToolResult<object>)tool.Invoke(new ToolHandlers(_repo), args));

        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.Equal(Wrappers, data.GetProperty("total").GetInt32());
    }

    [Fact]
    public void Capped_list_leaves_a_short_list_alone()
    {
        var data = JsonSerializer.SerializeToElement(ToolHandlers.CappedList(new[] { "a", "b" }, 5, "narrow it"));

        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.False(data.TryGetProperty("hint", out _));
    }

    private static JsonElement Data(D365FO.Core.ToolResult<object> result)
    {
        Assert.True(result.Ok);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }
}
