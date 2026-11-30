using System.Text.Json;
using D365FO.Cli.Commands.Index;
using D365FO.Core.Index;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>index refresh</c> says why it read each model. Without it, an index upgrade that clears
/// fingerprints on purpose (a refresh that then reads a hundred models for minutes) looks the
/// same as a refresh that has stopped recognising unchanged models.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class IndexRefreshReasonTests : IDisposable
{
    private static readonly DateTime Stamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-refresh-reason-{Guid.NewGuid():N}");
    private readonly string _packages;
    private readonly string _db;

    public IndexRefreshReasonTests()
    {
        _packages = Path.Combine(_root, "PackagesLocalDirectory");
        _db = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(_packages);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void A_model_whose_fingerprint_an_upgrade_cleared_is_reported_as_such_with_a_note()
    {
        WriteClass("ConFleet", "ConFleetKeep");
        Refresh();
        ClearFingerprints();

        var data = Refresh();

        Assert.Equal(RefreshReason.NoFingerprint, ReasonOf(data, "ConFleet"));
        // At least this model: a developer machine's configured custom roots are scanned too.
        Assert.True(data.GetProperty("reasons").GetProperty(RefreshReason.NoFingerprint).GetInt32() >= 1);
        Assert.Contains("no stored fingerprint", data.GetProperty("note").GetString());
    }

    [Fact]
    public void A_model_that_changed_and_one_that_is_new_get_their_own_reasons()
    {
        WriteClass("ConFleet", "ConFleetKeep");
        Refresh();

        WriteClass("ConFleet", "ConFleetAdded");
        WriteClass("ConRental", "ConRentalNew");
        var data = Refresh();

        Assert.Equal(RefreshReason.Changed, ReasonOf(data, "ConFleet"));
        Assert.Equal(RefreshReason.NewModel, ReasonOf(data, "ConRental"));
        Assert.False(data.TryGetProperty("note", out _));
    }

    [Fact]
    public void A_forced_refresh_says_it_was_forced()
    {
        WriteClass("ConFleet", "ConFleetKeep");
        Refresh();

        var data = Refresh(force: true);

        Assert.Equal(RefreshReason.Forced, ReasonOf(data, "ConFleet"));
    }

    [Fact]
    public void A_refresh_with_nothing_to_do_reports_no_reasons()
    {
        WriteClass("ConFleet", "ConFleetKeep");
        Refresh();

        var data = Refresh();

        Assert.Equal(0, data.GetProperty("modelsProcessed").GetInt32());
        Assert.False(data.TryGetProperty("reasons", out _));
    }

    [Theory]
    [InlineData(null, false, false, RefreshReason.Extract)]
    [InlineData(null, false, true, RefreshReason.NewerThanSince)]
    [InlineData("", false, false, RefreshReason.NoFingerprint)]
    [InlineData("fp", false, false, RefreshReason.Changed)]
    [InlineData("fp", true, false, RefreshReason.Forced)]
    public void Reasons_follow_what_the_run_compared(string? stored, bool forced, bool hasSince, string expected)
    {
        IReadOnlyDictionary<string, string?>? fingerprints = stored is null
            ? null
            : new Dictionary<string, string?> { ["M"] = stored.Length == 0 ? null : stored };
        Assert.Equal(expected, RefreshReason.For("M", fingerprints, forced, hasSince));
    }

    [Fact]
    public void A_model_missing_from_the_stored_fingerprints_is_new()
        => Assert.Equal(RefreshReason.NewModel,
            RefreshReason.For("M", new Dictionary<string, string?>(), forced: false, hasSince: false));

    private void WriteClass(string model, string name)
    {
        var dir = Path.Combine(_packages, model, model, "AxClass");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".xml");
        File.WriteAllText(path,
            $"<AxClass><Name>{name}</Name><SourceCode><Declaration><![CDATA[public class {name} {{ }}]]></Declaration><Methods /></SourceCode></AxClass>");
        File.SetLastWriteTimeUtc(path, Stamp);
    }

    private void ClearFingerprints()
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(new MetadataRepository(_db).ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Models SET SourceFingerprint = NULL";
        cmd.ExecuteNonQuery();
    }

    private static string? ReasonOf(JsonElement data, string model)
        => data.GetProperty("perModel").EnumerateArray()
            .Single(m => m.GetProperty("model").GetString() == model)
            .GetProperty("reason").GetString();

    private JsonElement Refresh(bool force = false)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(writer);
            exit = IndexRefreshCommand.RefreshCore(OutputMode.Kind.Json, new IndexRefreshCommand.Settings
            {
                PackagesPath = _packages,
                DatabasePath = _db,
                Force = force,
            });
        }
        finally
        {
            Console.SetOut(original);
        }
        Assert.Equal(0, exit);
        return JsonDocument.Parse(writer.ToString()).RootElement.GetProperty("data").Clone();
    }
}
