using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Where a method-body search stops, and whether it says so. <c>StdModel</c> holds more callers
/// than the repository returns in one query (<see cref="MetadataRepository.MaxRowLimit"/>), all
/// source-indexed. <c>ContosoExt</c> is a custom model with one caller.
/// </summary>
/// <remarks>
/// The search asked the index for at most 1,000 rows and answered <c>truncated: false</c> because the
/// hits never reached the limit. Standard methods filled the 1,000 rows first, so the custom
/// callers that mattered were missing from an answer that looked complete. <c>--limit 0</c> fell back
/// to the default of 200.
/// </remarks>
public sealed class FindReferencesTruncationTests : IDisposable
{
    private const int StdCallers = MetadataRepository.MaxRowLimit + 50;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-reftrunc-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public FindReferencesTruncationTests()
    {
        _db = Path.Combine(_root, "index.sqlite");
        var packages = Path.Combine(_root, "packages");

        var std = Path.Combine(packages, "StdModel", "StdModel", "AxClass");
        Directory.CreateDirectory(std);
        for (var i = 0; i < StdCallers; i++)
            WriteClass(std, $"StdCaller{i:D4}", "run", "ContosoVehicleService::construct().run();");

        var custom = Path.Combine(packages, "ContosoExt", "ContosoExt", "AxClass");
        Directory.CreateDirectory(custom);
        WriteClass(custom, "ContosoVehicleCaller", "callService", "ContosoVehicleService::construct().run();");

        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
        Assert.True(IndexSync.Sync("StdModel", null, packages, _db, indexSource: true).Ok);
        Assert.True(IndexSync.Sync("ContosoExt", null, packages, _db, indexSource: true).Ok);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_db);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SourceRefResult Find(int limit) =>
        MethodSourceSearch.Find(_repo, "ContosoVehicleService", kind: null, model: null, limit: limit,
            sampleLinesPerHit: 0, customModelPatterns: ["Contoso*"]);

    [Fact]
    public void A_limit_above_the_row_cap_reads_every_hit_instead_of_stopping_at_the_cap()
    {
        var result = Find(5000);

        Assert.Equal(StdCallers + 1, result.Hits.Count);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void An_answer_cut_by_the_limit_says_truncated()
    {
        var result = Find(10);

        Assert.Equal(10, result.Hits.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void A_limit_of_exactly_the_hit_count_is_not_reported_as_cut()
    {
        Assert.False(Find(StdCallers + 1).Truncated);
    }

    [Fact]
    public void Custom_models_come_first_so_a_cut_answer_keeps_them()
    {
        var result = Find(10);

        Assert.Equal("ContosoExt", result.Hits[0].Model);
        Assert.Equal("ContosoVehicleCaller", result.Hits[0].Name);
    }

    [Fact]
    public void Find_references_with_limit_zero_returns_every_object()
    {
        var result = new ToolHandlers(_repo).FindReferences("ContosoVehicleService", null, null, limit: 0);

        Assert.True(result.Ok);
        var json = D365Json.Serialize(result);
        Assert.Contains($"\"count\":{StdCallers + 1},", json, StringComparison.Ordinal);
        Assert.Contains("\"truncated\":false", json, StringComparison.Ordinal);
        Assert.Null(result.Warnings);
    }

    [Fact]
    public void Find_references_cut_at_the_default_says_so_in_a_warning()
    {
        var result = new ToolHandlers(_repo).FindReferences("ContosoVehicleService", null, null);

        var json = D365Json.Serialize(result);
        Assert.Contains("\"count\":200,", json, StringComparison.Ordinal);
        Assert.Contains("\"truncated\":true", json, StringComparison.Ordinal);
        Assert.Contains(result.Warnings!, w => w.Contains("--limit 0", StringComparison.Ordinal));
    }

    private static void WriteClass(string dir, string name, string method, string statement) =>
        File.WriteAllText(Path.Combine(dir, name + ".xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>{{name}}</Name>
              <SourceCode>
                <Declaration><![CDATA[
            class {{name}}
            {
            }
            ]]></Declaration>
                <Methods>
                  <Method>
                    <Name>{{method}}</Name>
                    <Source><![CDATA[
            public void {{method}}()
            {
                {{statement}}
            }
            ]]></Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);
}
