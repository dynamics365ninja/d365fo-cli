using System.Text.Json;
using D365FO.Cli.Commands.Index;
using D365FO.Core.Index;

namespace D365FO.Cli.Tests;

[Collection("EnvIndexDb")]
public sealed class IndexCoverageCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-coverage-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _savedEnv = new();
    private readonly string _db;
    private readonly string _packages;
    private readonly string _custom;
    private readonly MetadataRepository _repo;

    public IndexCoverageCommandTests()
    {
        _packages = Path.Combine(_root, "primary");
        _custom = Path.Combine(_root, "custom");
        _db = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(_root);
        Set("D365FO_INDEX_DB", _db);
        Set("D365FO_PACKAGES_PATH", _packages);
        Set("D365FO_CUSTOM_PACKAGES_PATH", _custom);
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
    }

    [Fact]
    public void Status_distinguishes_an_unavailable_root_from_missing_models()
    {
        Directory.CreateDirectory(Path.Combine(_packages, "ExamplePackage", "ExampleModel", "AxClass"));
        _repo.ApplyExtract(ExtractBatch.Empty("ExampleModel"));

        var (exit, result) = Run(() => new IndexStatusCommand().Execute(null!, new() { Output = "json" }));

        Assert.Equal(0, exit);
        var coverage = result.GetProperty("data").GetProperty("coverage");
        Assert.False(coverage.GetProperty("complete").GetBoolean());
        Assert.Equal(0, coverage.GetProperty("missingCount").GetInt32());
        Assert.Equal(_custom, Assert.Single(coverage.GetProperty("missingRoots").EnumerateArray()).GetString());
        var warnings = result.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToArray();
        Assert.Contains(warnings, s => s.StartsWith("coverage-unchecked:"));
        Assert.DoesNotContain(warnings, s => s.StartsWith("partial-index:"));
    }

    [Fact]
    public void Cross_check_exits_with_a_gap_for_an_unindexed_custom_model_without_the_primary_root()
    {
        Directory.CreateDirectory(Path.Combine(_custom, "ExamplePackage", "ExampleModel", "AxClass"));

        var (exit, result) = Run(() => new IndexCrossCheckCommand().Execute(null!, new() { Output = "json" }));

        Assert.Equal(2, exit);
        var data = result.GetProperty("data");
        Assert.True(data.GetProperty("partial").GetBoolean());
        Assert.Contains(data.GetProperty("notInspected").EnumerateArray(), s => s.GetString()!.StartsWith("aot-folders:"));
        Assert.Equal("ExampleModel", Assert.Single(data.GetProperty("indexCoverage").GetProperty("missingModels").EnumerateArray()).GetString());
    }

    private void Set(string key, string value)
    {
        _savedEnv[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }

    private static (int Exit, JsonElement Result) Run(Func<int> command)
    {
        var output = Console.Out;
        using var buffer = new StringWriter();
        try
        {
            Console.SetOut(buffer);
            var exit = command();
            using var json = JsonDocument.Parse(buffer.ToString());
            return (exit, json.RootElement.Clone());
        }
        finally { Console.SetOut(output); }
    }

    public void Dispose()
    {
        foreach (var (key, value) in _savedEnv)
            Environment.SetEnvironmentVariable(key, value);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
