using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The method flags HasEmptyLoop and HasForUpdateWithoutUpdate were computed for every method
/// and stored, but no lint rule or command read them. They are gone from new indexes, and an
/// index that still has the columns keeps accepting extracts.
/// </summary>
public class UnusedLintFlagTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-flags-{Guid.NewGuid():N}.sqlite");

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(_dbPath + ext)) File.Delete(_dbPath + ext); } catch (IOException) { }
        }
    }

    private static ExtractBatch Batch() => new("Contoso", "Contoso", "usr", IsCustom: true,
        Tables: Array.Empty<ExtractedTable>(),
        Classes: new[] { new ExtractedClass("ContosoHelper", null, false, false, null,
            new[] { new ExtractedMethod("run", "public void run()", "void", false) }) },
        Edts: Array.Empty<ExtractedEdt>(),
        Enums: Array.Empty<ExtractedEnum>(),
        MenuItems: Array.Empty<ExtractedMenuItem>(),
        CocExtensions: Array.Empty<ExtractedCoc>(),
        Labels: Array.Empty<ExtractedLabel>());

    private List<string> MethodColumns(MetadataRepository repo)
    {
        using var conn = new SqliteConnection(repo.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('Methods')";
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read()) names.Add(r.GetString(0));
        return names;
    }

    [Fact]
    public void A_new_index_has_no_unused_method_flag_columns()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();

        var columns = MethodColumns(repo);

        Assert.DoesNotContain("HasEmptyLoop", columns);
        Assert.DoesNotContain("HasForUpdateWithoutUpdate", columns);
        Assert.Contains("HasTryCatchInTts", columns);
    }

    [Fact]
    public void An_index_that_still_has_the_columns_accepts_an_extract()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        using (var conn = new SqliteConnection(repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE Methods ADD COLUMN HasForUpdateWithoutUpdate INTEGER NOT NULL DEFAULT 0; " +
                              "ALTER TABLE Methods ADD COLUMN HasEmptyLoop INTEGER NOT NULL DEFAULT 0;";
            cmd.ExecuteNonQuery();
        }

        repo.ApplyExtract(Batch());

        Assert.Contains(repo.FindMissingDocCommentMethods(), h => h.TargetName == "ContosoHelper::run");
    }
}
