using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --model</c> and the per-category cap. The MCP <c>lint</c> tool runs every category by
/// default, so an answer over a large model could list thousands of findings. Each section now
/// counts every finding and lists the first <c>limit</c>, and <c>model</c> lints one model, custom or not.
/// </summary>
public sealed class LintModelAndLimitTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-lint-model-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public LintModelAndLimitTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        Seed("ConFleet", isCustom: true, "ConFleetA", "ConFleetB", "ConFleetC");
        Seed("ConPlan", isCustom: true, "ConPlanA");
        Seed("StdApp", isCustom: false, "StdTable");
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
            if (File.Exists(_dbPath + ext)) File.Delete(_dbPath + ext);
    }

    [Fact]
    public void A_custom_model_keeps_only_its_own_findings()
    {
        var hits = LintRules.Run(_repo, ["table-no-index"], onlyCustom: true, model: "ConFleet")["table-no-index"];

        Assert.Equal(["ConFleetA", "ConFleetB", "ConFleetC"], hits.Select(h => h.TargetName).Order());
        Assert.All(hits, h => Assert.Equal("ConFleet", h.Model));
    }

    [Fact]
    public void A_standard_model_is_linted_although_custom_only_is_the_default()
    {
        var hits = LintRules.Run(_repo, ["table-no-index"], onlyCustom: true, model: "StdApp")["table-no-index"];

        Assert.Equal("StdTable", Assert.Single(hits).TargetName);
    }

    [Fact]
    public void The_model_name_is_matched_without_case()
        => Assert.Equal("ConFleet", LintRules.FindModel(_repo, " confleet "));

    [Fact]
    public void An_unknown_model_is_refused_not_answered_with_zero_findings()
    {
        var result = new ToolHandlers(_repo).Lint(["table-no-index"], model: "NoSuchModel");

        Assert.False(result.Ok);
        Assert.Equal("MODEL_NOT_FOUND", result.Error!.Code);
        Assert.Contains("NoSuchModel", result.Error.Message);
    }

    [Fact]
    public void A_section_over_the_limit_counts_every_finding_and_lists_the_first()
    {
        var data = Data(new ToolHandlers(_repo).Lint(["table-no-index"], limit: 2));

        var section = data.GetProperty("sections")[0];
        Assert.Equal(4, section.GetProperty("count").GetInt32());
        Assert.Equal(2, section.GetProperty("shown").GetInt32());
        Assert.True(section.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, section.GetProperty("items").GetArrayLength());
        Assert.Equal(4, data.GetProperty("totalFindings").GetInt32());
        Assert.Contains("limit: 0", data.GetProperty("hint").GetString());
    }

    [Fact]
    public void Limit_zero_lists_every_finding_and_adds_no_hint()
    {
        var data = Data(new ToolHandlers(_repo).Lint(["table-no-index"], limit: 0));

        var section = data.GetProperty("sections")[0];
        Assert.Equal(4, section.GetProperty("items").GetArrayLength());
        Assert.False(section.TryGetProperty("truncated", out _));
        Assert.False(data.TryGetProperty("hint", out var hint) && hint.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void The_mcp_default_lists_twenty_per_category()
        => Assert.Equal(20, ToolHandlers.DefaultLintLimit);

    private static JsonElement Data(ToolResult<object> result)
    {
        Assert.True(result.Ok);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    private void Seed(string model, bool isCustom, params string[] tables) =>
        _repo.ApplyExtract(new ExtractBatch(
            Model: model, Publisher: "Contoso", Layer: isCustom ? "isv" : "sys", IsCustom: isCustom,
            Tables: tables.Select(t => new ExtractedTable(t, null, null, [])).ToArray(),
            Classes: [], Edts: [], Enums: [], MenuItems: [], CocExtensions: [], Labels: []));
}
