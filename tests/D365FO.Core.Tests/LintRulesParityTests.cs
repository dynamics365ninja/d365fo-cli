using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The MCP <c>lint</c> tool kept its own list of three categories and answered an empty section
/// for the other thirteen, and both it and <c>d365fo lint</c> answered zero findings for a
/// category that does not exist. Both now share <see cref="LintRules"/>.
/// </summary>
public sealed class LintRulesParityTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-lint-parity-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public LintRulesParityTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
            if (File.Exists(_dbPath + ext)) File.Delete(_dbPath + ext);
    }

    [Fact]
    public void Mcp_lint_runs_every_category_by_default()
    {
        var result = new ToolHandlers(_repo).Lint();

        Assert.True(result.Ok);
        var data = JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
        var categories = data.GetProperty("categories").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(LintRules.All, categories);
    }

    [Fact]
    public void An_unknown_category_is_refused_not_answered_with_zero_findings()
    {
        var result = new ToolHandlers(_repo).Lint(["tts-try-catch", "no-such-rule"]);

        Assert.False(result.Ok);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
        Assert.Contains("no-such-rule", result.Error.Message);
    }

    [Fact]
    public void Categories_are_split_and_matched_without_case()
    {
        var run = LintRules.Resolve(["Today-Usage; nested-select"], out var unknown);

        Assert.Empty(unknown);
        Assert.Equal(["today-usage", "nested-select"], run);
    }

    [Fact]
    public void A_category_named_twice_runs_once()
        => Assert.Equal(["today-usage"], LintRules.Resolve(["today-usage", "Today-Usage"], out _));

    [Fact]
    public void A_model_whose_files_cannot_be_found_is_named_not_reported_clean()
    {
        // Indexed, but under no configured packages root.
        _repo.ApplyExtract(ExtractBatch.Empty("ConLintGhostModel") with { IsCustom = true });

        var result = new ToolHandlers(_repo).Lint(["interface-method-no-body"]);

        Assert.True(result.Ok);
        var warning = Assert.Single(result.Warnings!);
        Assert.Contains("ConLintGhostModel", warning);
        Assert.Contains("not checked", warning);
    }

    [Fact]
    public void An_index_rule_alone_needs_no_files_and_warns_about_none()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ConLintGhostModel") with { IsCustom = true });

        Assert.Null(new ToolHandlers(_repo).Lint(["today-usage"]).Warnings);
    }

    [Fact]
    public void Every_category_has_a_query()
    {
        // Run throws for a name in All that the switch does not handle.
        var hits = LintRules.Run(_repo, LintRules.All, onlyCustom: true);

        Assert.Equal(LintRules.All.Count, hits.Count);
    }
}
