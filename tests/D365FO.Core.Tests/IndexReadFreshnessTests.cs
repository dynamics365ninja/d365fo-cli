using System.Text.Json;
using D365FO.Core.Index;
using D365FO.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Read-through freshness: a read re-syncs a custom model that was changed on disk by someone
/// other than the CLI, at most once per TTL, and never scans a standard model.
/// </summary>
/// <remarks>
/// In the environment collection because the MCP path reads its packages roots and custom-model
/// list from <c>D365FO_CUSTOM_PACKAGES_PATH</c> / <c>D365FO_CUSTOM_MODELS</c>, which are process-wide.
/// </remarks>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class IndexReadFreshnessTests : IDisposable
{
    private static readonly string SamplesDir =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Samples", "MiniAot"));

    private static readonly string[] EnvKeys =
    {
        "D365FO_CUSTOM_MODELS", "D365FO_CUSTOM_PACKAGES_PATH", "D365FO_PACKAGES_PATH",
        IndexAutoRefresh.EnvVar, IndexReadFreshness.TtlEnvVar,
    };

    private readonly Dictionary<string, string?> _savedEnv = new();
    private readonly string _work = Path.Combine(Path.GetTempPath(), $"readfresh-{Guid.NewGuid():N}");
    private readonly string _custom;
    private readonly string _standard;
    private readonly string _db;
    private readonly string _classes;
    private DateTime _now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    public IndexReadFreshnessTests()
    {
        foreach (var k in EnvKeys) _savedEnv[k] = Environment.GetEnvironmentVariable(k);
        foreach (var k in EnvKeys) Environment.SetEnvironmentVariable(k, null);

        _custom = Path.Combine(_work, "Custom");
        _standard = Path.Combine(_work, "PackagesLocalDirectory");
        CopyDirectory(SamplesDir, _custom);
        Directory.CreateDirectory(Path.Combine(_standard, "StdModel", "StdModel", "AxClass"));
        File.WriteAllText(Path.Combine(_standard, "StdModel", "StdModel", "AxClass", "StdBase.xml"), ClassXml("StdBase"));
        _db = Path.Combine(_work, "index.sqlite");
        _classes = Path.Combine(_custom, "TestModel", "TestModel", "AxClass");

        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "TestModel");
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", _custom);
        Environment.SetEnvironmentVariable("D365FO_PACKAGES_PATH", _standard);

        Assert.True(IndexSync.Sync("TestModel", null, _custom, _db, indexSource: true).Ok);
        Assert.True(IndexSync.Sync("StdModel", null, _standard, _db).Ok);

        IndexReadFreshness.Reset();
        IndexReadFreshness.UtcNow = () => _now;
        CallDedup.Clear();
    }

    public void Dispose()
    {
        IndexReadFreshness.UtcNow = () => DateTime.UtcNow;
        IndexReadFreshness.Reset();
        CallDedup.Clear();
        foreach (var (k, v) in _savedEnv) Environment.SetEnvironmentVariable(k, v);
        SqlitePool.ReleaseFor(_db);
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    private IReadOnlyList<string> Roots => new[] { _custom, _standard };

    [Fact]
    public void Nothing_changed_checks_the_custom_model_and_syncs_nothing()
    {
        var outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        Assert.NotNull(outcome);
        Assert.Equal(new[] { "TestModel" }, outcome!.Checked);
        Assert.Empty(outcome.Synced);
        Assert.Empty(outcome.Warnings);
    }

    [Fact]
    public void A_file_written_outside_the_cli_is_seen_by_the_next_read()
    {
        var repo = new MetadataRepository(_db);
        WriteClass("ConFleetDispatcher");
        Assert.Null(repo.GetClassDetails("ConFleetDispatcher"));

        var outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        Assert.Equal(new[] { "TestModel" }, outcome!.Synced);
        Assert.NotNull(repo.GetClassDetails("ConFleetDispatcher"));
        // The method bodies the model had are kept, as a write's refresh keeps them.
        Assert.True(repo.CountMethodSource("TestModel") > 0);
    }

    [Fact]
    public void A_deleted_file_is_seen_too()
    {
        WriteClass("ConFleetDispatcher");
        IndexReadFreshness.EnsureFresh(_db, Roots);
        File.Delete(Path.Combine(_classes, "ConFleetDispatcher.xml"));
        _now += TimeSpan.FromSeconds(11);

        var outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        Assert.Equal(new[] { "TestModel" }, outcome!.Synced);
        Assert.Null(new MetadataRepository(_db).GetClassDetails("ConFleetDispatcher"));
    }

    [Fact]
    public void The_ttl_is_respected()
    {
        Assert.NotNull(IndexReadFreshness.EnsureFresh(_db, Roots));
        WriteClass("ConFleetDispatcher");

        _now += TimeSpan.FromSeconds(9);
        Assert.Null(IndexReadFreshness.EnsureFresh(_db, Roots));
        Assert.Null(new MetadataRepository(_db).GetClassDetails("ConFleetDispatcher"));

        _now += TimeSpan.FromSeconds(2);
        Assert.Equal(new[] { "TestModel" }, IndexReadFreshness.EnsureFresh(_db, Roots)!.Synced);
    }

    [Fact]
    public void The_ttl_setting_changes_the_interval()
    {
        Environment.SetEnvironmentVariable(IndexReadFreshness.TtlEnvVar, "60");
        Assert.NotNull(IndexReadFreshness.EnsureFresh(_db, Roots));

        _now += TimeSpan.FromSeconds(30);
        Assert.Null(IndexReadFreshness.EnsureFresh(_db, Roots));
        _now += TimeSpan.FromSeconds(31);
        Assert.NotNull(IndexReadFreshness.EnsureFresh(_db, Roots));
    }

    [Fact]
    public void A_ttl_that_is_not_a_number_falls_back_to_the_default_and_says_so()
    {
        Environment.SetEnvironmentVariable(IndexReadFreshness.TtlEnvVar, "soon");

        var outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        var warning = Assert.Single(outcome!.Warnings);
        Assert.Contains("D365FO_READ_FRESHNESS_TTL='soon'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Standard_models_are_never_scanned()
    {
        File.WriteAllText(Path.Combine(_standard, "StdModel", "StdModel", "AxClass", "StdAdded.xml"), ClassXml("StdAdded"));

        var outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        Assert.DoesNotContain("StdModel", outcome!.Checked);
        Assert.Empty(outcome.Synced);
        Assert.Null(new MetadataRepository(_db).GetClassDetails("StdAdded"));
    }

    [Theory]
    [InlineData("D365FO_AUTO_REFRESH", "0")]
    [InlineData("D365FO_AUTO_REFRESH", "off")]
    [InlineData("D365FO_READ_FRESHNESS_TTL", "0")]
    public void The_opt_outs_turn_the_check_off(string key, string value)
    {
        Environment.SetEnvironmentVariable(key, value);
        WriteClass("ConFleetDispatcher");

        Assert.Null(IndexReadFreshness.EnsureFresh(_db, Roots));
        Assert.Null(new MetadataRepository(_db).GetClassDetails("ConFleetDispatcher"));
    }

    [Fact]
    public void A_busy_index_answers_from_the_current_rows_with_a_warning()
    {
        WriteClass("ConFleetDispatcher");

        IndexReadFreshness.Outcome? outcome;
        using (HoldWriteLockElsewhere())
            outcome = IndexReadFreshness.EnsureFresh(_db, Roots);

        Assert.Empty(outcome!.Synced);
        var warning = Assert.Single(outcome.Warnings);
        Assert.StartsWith("index-busy: TestModel changed on disk", warning, StringComparison.Ordinal);
        Assert.Null(new MetadataRepository(_db).GetClassDetails("ConFleetDispatcher"));

        // The next check after the TTL catches up.
        _now += TimeSpan.FromSeconds(11);
        Assert.Equal(new[] { "TestModel" }, IndexReadFreshness.EnsureFresh(_db, Roots)!.Synced);
    }

    [Fact]
    public void Attach_leaves_an_answer_alone_when_nothing_was_synced()
    {
        var result = ToolResult<object>.Success(new { count = 0 });
        var outcome = new IndexReadFreshness.Outcome(new[] { "TestModel" }, Array.Empty<string>(), 3, Array.Empty<string>());

        var json = D365Json.Serialize(IndexReadFreshness.Attach(result, outcome));

        Assert.DoesNotContain("freshness", json, StringComparison.Ordinal);
        Assert.DoesNotContain("warnings", json, StringComparison.Ordinal);
    }

    // ---- MCP adapter ----

    [Fact]
    public async Task Mcp_stdio_read_syncs_the_changed_model_and_says_so()
    {
        WriteClass("ConFleetDispatcher");

        var resp = await Roundtrip(Call(1, "get_object_info", """{"objectType":"class","name":"ConFleetDispatcher"}"""));

        var body = Body(resp[0]);
        Assert.True(body.GetProperty("ok").GetBoolean());
        var freshness = body.GetProperty("freshness");
        Assert.Equal("TestModel", Assert.Single(freshness.GetProperty("synced").EnumerateArray()).GetString());
        Assert.True(freshness.GetProperty("ms").GetInt64() >= 0);
    }

    [Fact]
    public async Task Mcp_stdio_read_with_nothing_changed_adds_nothing_to_the_envelope()
    {
        var resp = await Roundtrip(Call(1, "search", """{"query":"FmVehicle"}"""));

        var body = Body(resp[0]);
        Assert.False(body.TryGetProperty("freshness", out _));
        Assert.False(body.TryGetProperty("warnings", out _));
    }

    [Fact]
    public async Task Mcp_stdio_a_sync_empties_the_duplicate_call_cache()
    {
        // The same search twice inside the dedup TTL, with a file written and the freshness TTL
        // passed in between: the second must be a new answer, not the cached one.
        var first = await Roundtrip(Call(1, "search", """{"query":"ConFleet"}"""));
        Assert.Equal(0, Body(first[0]).GetProperty("data").GetProperty("count").GetInt32());

        WriteClass("ConFleetDispatcher");
        _now += TimeSpan.FromSeconds(11);
        var second = await Roundtrip(Call(2, "search", """{"query":"ConFleet"}"""));

        var text = Text(second[0]);
        Assert.DoesNotContain("[dedup]", text, StringComparison.Ordinal);
        Assert.True(Body(second[0]).GetProperty("data").GetProperty("count").GetInt32() > 0);
    }

    [Fact]
    public async Task Mcp_stdio_a_busy_index_still_answers_with_a_warning()
    {
        WriteClass("ConFleetDispatcher");

        List<JsonDocument> resp;
        using (HoldWriteLockElsewhere())
            resp = await Roundtrip(Call(1, "search", """{"query":"FmVehicle"}"""));

        var body = Body(resp[0]);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.False(body.TryGetProperty("freshness", out _));
        var warning = Assert.Single(body.GetProperty("warnings").EnumerateArray()).GetString();
        Assert.StartsWith("index-busy:", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_index_status_is_exempt_so_it_still_reports_the_staleness()
    {
        WriteClass("ConFleetDispatcher");

        var resp = await Roundtrip(Call(1, "index_status", "{}"));

        Assert.False(Body(resp[0]).TryGetProperty("freshness", out _));
        Assert.Null(new MetadataRepository(_db).GetClassDetails("ConFleetDispatcher"));
    }

    [Fact]
    public void Mcp_sdk_transport_syncs_before_a_read_too()
    {
        WriteClass("ConFleetDispatcher");
        var repo = new MetadataRepository(_db);
        var args = new Dictionary<string, JsonElement>
        {
            ["objectType"] = JsonSerializer.SerializeToElement("class"),
            ["name"] = JsonSerializer.SerializeToElement("ConFleetDispatcher"),
        };

        var result = McpServerHost.Invoke(new ToolHandlers(repo),
            new CallToolRequestParams { Name = "get_object_info", Arguments = args });

        Assert.False(result.IsError);
        var text = ((TextContentBlock)result.Content[0]).Text;
        Assert.Contains("\"freshness\":{\"synced\":[\"TestModel\"]", text, StringComparison.Ordinal);
    }

    // ---- helpers ----

    private void WriteClass(string name) => File.WriteAllText(Path.Combine(_classes, name + ".xml"), ClassXml(name));

    private static string ClassXml(string name) =>
        $"<AxClass><Name>{name}</Name><SourceCode><Declaration><![CDATA[public class {name} {{ }}]]></Declaration>"
        + "<Methods><Method><Name>run</Name><Source><![CDATA[    public void run()\n    {\n    }\n]]></Source></Method></Methods>"
        + "</SourceCode></AxClass>";

    private static string Call(int id, string tool, string args) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool
        + "\",\"arguments\":" + args + "}}";

    private async Task<List<JsonDocument>> Roundtrip(params string[] requests)
    {
        var repo = new MetadataRepository(_db);
        var dispatcher = new StdioDispatcher(new ToolHandlers(repo));
        using var input = new StringReader(string.Join('\n', requests) + '\n');
        using var output = new StringWriter();
        await dispatcher.RunAsync(input, output);
        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => JsonDocument.Parse(s))
            .ToList();
    }

    private static string Text(JsonDocument resp) =>
        resp.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    private static JsonElement Body(JsonDocument resp) =>
        JsonDocument.Parse(Text(resp).Split("\n\n[dedup]")[0]).RootElement;

    /// <summary>Hold the index write lock on another thread, as another process's refresh would.</summary>
    private IDisposable HoldWriteLockElsewhere()
    {
        var taken = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            using var held = IndexWriteLock.TryAcquire(_db, TimeSpan.FromSeconds(5));
            if (held is null) return;  // the wait below then fails the test
            taken.Set();
            release.Wait();
        });
        thread.Start();
        Assert.True(taken.Wait(TimeSpan.FromSeconds(10)));
        return new Release(() => { release.Set(); thread.Join(); });
    }

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
