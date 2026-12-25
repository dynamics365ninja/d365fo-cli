using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The custom flag follows <c>D365FO_CUSTOM_MODELS</c> without a re-extract (field gap 7).
/// </summary>
public sealed class CustomModelFlagsTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-customflags-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public CustomModelFlagsTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        // Indexed before FmFleet was added to the setting, and while FmOld was still in it.
        _repo.ApplyExtract(ExtractBatch.Empty("FmFleet"));
        _repo.ApplyExtract(ExtractBatch.Empty("FmOld") with { IsCustom = true });
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite"));
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + ext); } catch { }
        }
    }

    private bool IsCustom(string model) => _repo.ModelCustomFlags().Single(m => m.Name == model).IsCustom;

    [Fact]
    public void Flags_that_differ_from_the_setting_are_corrected()
    {
        var changes = CustomModelFlags.Apply(_repo, ["Fm*", "!FmOld"]);

        Assert.Equal(
            [new CustomModelFlags.Change("FmFleet", true), new CustomModelFlags.Change("FmOld", false)],
            changes.OrderBy(c => c.Model).ToArray());
        Assert.True(IsCustom("FmFleet"));
        Assert.False(IsCustom("FmOld"));
        Assert.False(IsCustom("ApplicationSuite"));
        Assert.Empty(CustomModelFlags.Find(_repo, ["Fm*", "!FmOld"]));
    }

    [Fact]
    public void Flags_that_match_the_setting_are_left_alone()
        => Assert.Empty(CustomModelFlags.Apply(_repo, ["FmOld"]));

    [Fact]
    public void An_empty_setting_changes_nothing()
    {
        Assert.Empty(CustomModelFlags.Apply(_repo, []));
        Assert.True(IsCustom("FmOld"));
    }

    [Fact]
    public void Nothing_is_written_while_another_writer_holds_the_index()
    {
        using var held = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        // A mutex belongs to the thread that took it (and is re-entrant there), so the other
        // writer needs its own thread.
        var holder = new Thread(() =>
        {
            using var writeLock = IndexWriteLock.TryAcquire(_dbPath, TimeSpan.FromSeconds(5));
            held.Set();
            done.Wait();
        });
        holder.Start();
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
            Assert.Empty(CustomModelFlags.Apply(_repo, ["FmFleet"]));
            Assert.False(IsCustom("FmFleet"));
        }
        finally
        {
            done.Set();
            holder.Join();
        }
    }

    [Fact]
    public void The_status_warning_names_each_corrected_model()
    {
        var warning = CustomModelFlags.Warning(
            [new CustomModelFlags.Change("FmFleet", true), new CustomModelFlags.Change("FmOld", false)]);

        Assert.StartsWith("custom-flags-updated:", warning);
        Assert.Contains("now custom: FmFleet", warning);
        Assert.Contains("now standard: FmOld", warning);
        Assert.Null(CustomModelFlags.Warning([]));
    }
}
