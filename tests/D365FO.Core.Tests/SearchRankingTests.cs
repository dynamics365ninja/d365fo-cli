using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Name searches sorted by custom-model-first and then by name, so a short exact name lost the
/// page to every longer name that contains it (<c>search class SalesLineType --limit 3</c>
/// answered three <c>…SalesLineType…</c> classes and not SalesLineType). And <c>*</c> and
/// <c>?</c> were literal characters, so a wildcard query matched nothing.
/// </summary>
public class SearchRankingTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-test-{Guid.NewGuid():N}.sqlite");

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) File.Delete(p);
        }
    }

    private static ExtractedClass Class(string name) =>
        new(name, null, false, false, "/" + name, Array.Empty<ExtractedMethod>());

    private MetadataRepository Seed()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        // Standard model: the exact name and a name that starts with it.
        repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
        {
            Classes = new[] { Class("SalesLineType"), Class("SalesLineTypeHelper"), Class("AdvSalesLineType") },
            Tables = new[]
            {
                new ExtractedTable("CustTable", null, "/t1", Array.Empty<ExtractedTableField>()),
                new ExtractedTable("ContosoCustTableLog", null, "/t2", Array.Empty<ExtractedTableField>()),
            },
        });
        // A custom model whose names contain the query: these used to sort first.
        repo.ApplyExtract(ExtractBatch.Empty("ContosoExt") with
        {
            IsCustom = true,
            Classes = new[] { Class("ContosoSalesLineType_Extension"), Class("ContosoSalesLineTypeBuilder"), Class("ContosoAdvSalesLineType") },
            Tables = new[] { new ExtractedTable("ContosoCustTableCache", null, "/t3", Array.Empty<ExtractedTableField>()) },
        });
        return repo;
    }

    [Fact]
    public void Exact_name_ranks_first_and_survives_a_small_limit()
    {
        var hits = Seed().SearchClasses("SalesLineType", limit: 3);
        Assert.Equal("SalesLineType", hits[0].Name);
        // After the exact name, custom models still come first, as before: an ISV searching a
        // common prefix wants its own objects. Within a model, prefix before contains.
        Assert.Equal("ContosoAdvSalesLineType", hits[1].Name);
    }

    [Fact]
    public void Exact_match_is_case_insensitive()
        => Assert.Equal("SalesLineType", Seed().SearchClasses("saleslinetype", limit: 1)[0].Name);

    [Fact]
    public void Prefix_matches_rank_before_contains_matches_within_a_model()
    {
        var names = Seed().SearchClasses("SalesLine").Where(c => c.Model == "ApplicationSuite").Select(c => c.Name).ToList();
        var lastPrefix = names.FindLastIndex(n => n.StartsWith("SalesLine", StringComparison.OrdinalIgnoreCase));
        var firstContains = names.FindIndex(n => !n.StartsWith("SalesLine", StringComparison.OrdinalIgnoreCase));
        Assert.True(lastPrefix < firstContains, string.Join(", ", names));
    }

    [Fact]
    public void Tables_rank_the_exact_name_first_too()
        => Assert.Equal("CustTable", Seed().SearchTables("CustTable", limit: 1)[0].Name);

    [Theory]
    [InlineData("Sales*Helper", "SalesLineTypeHelper")]
    [InlineData("SalesLin?Type", "SalesLineType")]
    [InlineData("Contoso*Builder", "ContosoSalesLineTypeBuilder")]
    public void Star_and_question_mark_are_wildcards(string query, string expected)
        => Assert.Contains(Seed().SearchClasses(query), c => c.Name == expected);

    [Fact]
    public void Wildcard_pattern_that_covers_the_whole_name_ranks_first()
        => Assert.Equal("SalesLineType", Seed().SearchClasses("Sales*Type", limit: 1)[0].Name);

    [Fact]
    public void Like_wildcards_typed_by_the_user_stay_literal()
    {
        // % and _ are LIKE syntax, not name characters a user means as wildcards.
        Assert.DoesNotContain(Seed().SearchClasses("Sales%Type"), c => c.Name == "SalesLineType");
        Assert.Contains(Seed().SearchClasses("LineType_Ext"), c => c.Name == "ContosoSalesLineType_Extension");
    }

    [Fact]
    public void Usage_search_ranks_the_exact_name_first()
    {
        var hits = Seed().FindUsages("SalesLineType", limit: 2);
        Assert.Equal("SalesLineType", hits[0].Name);

        var filtered = Seed().FindUsagesFiltered("CustTable", new[] { "Table" }, limit: 1);
        Assert.Equal("CustTable", Assert.Single(filtered).Name);
    }
}
