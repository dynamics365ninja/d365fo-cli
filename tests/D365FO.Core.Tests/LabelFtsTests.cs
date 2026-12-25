using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

public class LabelFtsTests
{
    [Fact]
    public void Fts_ranks_phrase_match_above_partial()
    {
        var db = Path.Combine(Path.GetTempPath(), $"d365fo-fts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var repo = new MetadataRepository(db);
            repo.EnsureSchema();
            var modelId = repo.UpsertModel("Fleet", "Contoso", "usr", true);

            Insert(db, 1, "Vehicle fleet operations", "en-us", "VehicleFleet", "Vehicles.en-us");
            Insert(db, 2, "Fleet management console", "en-us", "FleetMgmt", "Vehicles.en-us");
            Insert(db, 3, "Customer invoice register", "en-us", "CustInv", "Sales.en-us");
            Insert(db, 4, "Vehicle is mandatory", "en-us", "VehMandatory", "Vehicles.en-us");

            var hits = repo.SearchLabelsFts("Vehicle fleet", new[] { "en-us" }, 10);
            Assert.NotEmpty(hits);
            Assert.Contains(hits, h => h.Key == "VehicleFleet");
            Assert.DoesNotContain(hits, h => h.Key == "CustInv");
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    [Fact]
    public void Fts_search_is_language_filtered()
    {
        var db = Path.Combine(Path.GetTempPath(), $"d365fo-fts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var repo = new MetadataRepository(db);
            repo.EnsureSchema();
            repo.UpsertModel("Fleet", "Contoso", "usr", true);
            Insert(db, 1, "vehicle register", "en-us", "VehEn", "Vehicles.en-us");
            Insert(db, 2, "register vozidel", "cs", "VehCs", "Vehicles.cs");

            var en = repo.SearchLabelsFts("vehicle", new[] { "en-us" }, 10);
            Assert.Single(en);
            Assert.Equal("VehEn", en[0].Key);

            var cs = repo.SearchLabelsFts("vozidel", new[] { "cs" }, 10);
            Assert.Single(cs);
            Assert.Equal("VehCs", cs[0].Key);
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    [Fact]
    public void Fts_search_with_zero_results_returns_empty_list()
    {
        var db = Path.Combine(Path.GetTempPath(), $"d365fo-fts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var repo = new MetadataRepository(db);
            repo.EnsureSchema();
            repo.UpsertModel("Fleet", "Contoso", "usr", true);
            // Only index an English label; searching for a term that only
            // exists in a non-indexed language (or nowhere) must yield zero
            // matches from the FTS5 MATCH query, not throw during
            // materialization (see issue #115).
            Insert(db, 1, "Vehicle fleet operations", "en-us", "VehicleFleet", "Vehicles.en-us");

            var hits = repo.SearchLabelsFts("zzzznonexistentterm", new[] { "en-us" }, 10);
            Assert.Empty(hits);

            var likeHits = repo.SearchLabels("zzzznonexistentterm", new[] { "en-us" }, 10);
            Assert.Empty(likeHits);
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    // Free label text handed to MATCH raw is FTS5 syntax: "price-list" reads as a column
    // filter, "50%" and "No." are syntax errors. Each one fell back to LIKE and came back as
    // a lone __warning__ row with no labels in it.
    [Theory]
    [InlineData("price-list")]
    [InlineData("Price list")]
    [InlineData("price")]
    [InlineData("pri*")]
    public void Free_text_with_fts5_punctuation_matches_without_fallback(string query)
        => WithLabels(repo =>
        {
            var hits = repo.SearchLabelsFts(query, null, 10, out var warning);
            Assert.Null(warning);
            Assert.Contains(hits, h => h.Key == "ContosoPriceList");
            Assert.DoesNotContain(hits, h => h.File == "__warning__");
        });

    [Theory]
    [InlineData("50%")]
    [InlineData("No.")]
    [InlineData("discount, 50%")]
    public void Punctuation_that_is_an_fts5_syntax_error_is_matched_as_text(string query)
        => WithLabels(repo =>
        {
            var hits = repo.SearchLabelsFts(query, null, 10, out var warning);
            Assert.Null(warning);
            Assert.NotEmpty(hits);
        });

    [Fact]
    public void Deliberate_fts5_syntax_is_passed_through()
        => WithLabels(repo =>
        {
            var byKey = repo.SearchLabelsFts("Key:ContosoPriceList", null, 10, out var w1);
            Assert.Null(w1);
            Assert.Equal("ContosoPriceList", Assert.Single(byKey).Key);

            var phrase = repo.SearchLabelsFts("\"price list\" OR invoice", null, 10, out var w2);
            Assert.Null(w2);
            Assert.Contains(phrase, h => h.Key == "ContosoPriceList");
        });

    [Fact]
    public void Fallback_is_a_warning_not_a_result_row()
        => WithLabels(repo =>
        {
            // An unbalanced quote is FTS5 syntax that cannot parse: it falls back to LIKE.
            var hits = repo.SearchLabelsFts("\"price list", null, 10, out var warning);
            Assert.NotNull(warning);
            Assert.DoesNotContain(hits, h => h.File == "__warning__" || h.Key == "FTS_FALLBACK");

            var legacy = repo.SearchLabelsFts("\"price list", null, 10);
            Assert.DoesNotContain(legacy, h => h.File == "__warning__");
        });

    [Theory]
    [InlineData("price-list", "\"price-list\"")]
    [InlineData("50% off", "\"50%\" \"off\"")]
    [InlineData("cust*", "\"cust\"*")]
    [InlineData("Key:Foo", "Key:Foo")]
    [InlineData("a NEAR b", "a NEAR b")]
    [InlineData("\"exact phrase\"", "\"exact phrase\"")]
    [InlineData("Note: read me", "\"Note:\" \"read\" \"me\"")]
    public void ToFtsQuery_quotes_free_text_and_keeps_fts5_syntax(string given, string expected)
        => Assert.Equal(expected, MetadataRepository.ToFtsQuery(given));

    private static void WithLabels(Action<MetadataRepository> body)
    {
        var db = Path.Combine(Path.GetTempPath(), $"d365fo-fts-{Guid.NewGuid():N}.sqlite");
        try
        {
            var repo = new MetadataRepository(db);
            repo.EnsureSchema();
            repo.UpsertModel("Fleet", "Contoso", "usr", true);
            Insert(db, 1, "Price list", "en-us", "ContosoPriceList", "Contoso.en-us");
            Insert(db, 2, "Customer invoice register", "en-us", "ContosoCustInv", "Contoso.en-us");
            Insert(db, 3, "Line discount, 50% of the price", "en-us", "ContosoDisc50", "Contoso.en-us");
            Insert(db, 4, "Voucher No.", "en-us", "ContosoVoucherNo", "Contoso.en-us");
            body(repo);
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    private static void Insert(string db, long labelId, string value, string lang, string key, string file)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO Labels(LabelId, LabelFile, Language, Key, Value) VALUES(@id,@f,@lg,@k,@v)";
        cmd.Parameters.AddWithValue("@id", labelId);
        cmd.Parameters.AddWithValue("@f", file);
        cmd.Parameters.AddWithValue("@lg", lang);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.ExecuteNonQuery();
    }
}
