using D365FO.Core.Eval;
using D365FO.Core.Knowledge;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Regression guard for the failure-handling policy. The guidance used to say "if d365fo fails,
/// stop and report" in one place and "discover, then recover from a wrong guess" in another, so
/// an agent halted at the first <c>METHOD_NOT_FOUND</c>. The policy now has one source — the
/// <c>failure-handling</c> canon block — and these tests fail if a surface drifts from it or the
/// blanket-stop wording comes back.
/// </summary>
public class FailureHandlingGuidanceTests
{
    private static readonly string RepoRoot =
        EvalPaths.FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root for tests.");

    private static string Read(params string[] relative) =>
        File.ReadAllText(Path.Combine([RepoRoot, .. relative])).Replace("\r\n", "\n");

    private static string Canon => RuleCanon.Require("failure-handling");

    private static string Flat => System.Text.RegularExpressions.Regex.Replace(Canon, @"\s+", " ");

    /// <summary>Wordings that told an agent to halt on any failure, including a harmless read-only miss.</summary>
    private static readonly string[] BlanketStopPhrases =
    [
        "If `d365fo` fails, stop and report",
        "`*_NOT_FOUND`, **stop and ask**",
        "`*_NOT_FOUND` code means **stop and ask**",
        "report the error to the user and stop",
        "surface `error.message` to the user and stop the task",
    ];

    /// <summary>Every on-disk surface that carries failure-handling prose, plus the two runtime ones.</summary>
    public static IEnumerable<object[]> Surfaces()
    {
        yield return ["SKILL.md"];
        yield return ["README.md"];
        yield return ["docs/CAPABILITIES.md"];
        yield return ["x++-class-authoring source"];
        yield return ["x++-class-authoring copilot"];
        yield return ["x++-class-authoring anthropic"];
        yield return ["x++-class-authoring reference"];
        yield return ["MCP instructions"];
    }

    private static string Surface(string name) => name switch
    {
        "SKILL.md" => Read("skills", "d365fo-cli", "SKILL.md"),
        "README.md" => Read("README.md"),
        "docs/CAPABILITIES.md" => Read("docs", "CAPABILITIES.md"),
        "x++-class-authoring source" => Read("skills", "_source", "x++-class-authoring.md"),
        "x++-class-authoring copilot" => Read("skills", "copilot", "x++-class-authoring.instructions.md"),
        "x++-class-authoring anthropic" => Read("skills", "anthropic", "x++-class-authoring", "SKILL.md"),
        "x++-class-authoring reference" => Read("skills", "d365fo-cli", "references", "x++-class-authoring.md"),
        "MCP instructions" => D365FO.Mcp.ServerInstructions.Text,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    [Theory]
    [MemberData(nameof(Surfaces))]
    public void No_surface_tells_the_agent_to_stop_on_any_failure(string surface)
    {
        var text = Surface(surface);
        foreach (var phrase in BlanketStopPhrases)
            Assert.False(text.Contains(phrase, StringComparison.OrdinalIgnoreCase),
                $"{surface} still carries the blanket-stop wording \"{phrase}\" — " +
                "failure handling is defined once, in the `failure-handling` canon block.");
    }

    [Theory]
    [InlineData("SKILL.md")]
    [InlineData("MCP instructions")]
    public void Runtime_and_skill_surfaces_carry_the_policy_verbatim(string surface)
    {
        Assert.Contains(Canon, Surface(surface), StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_requires_discovery_before_use()
    {
        Assert.Contains("d365fo schema", Canon, StringComparison.Ordinal);
        Assert.Contains("--help", Canon, StringComparison.Ordinal);
        Assert.Contains("d365fo get class|table|form", Canon, StringComparison.Ordinal);
        Assert.Contains("d365fo read", Canon, StringComparison.Ordinal);
        Assert.Contains("Never invent a method name or signature", Canon, StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_recovers_from_read_only_discovery_failures()
    {
        Assert.Contains("probe, not a stop", Canon, StringComparison.Ordinal);
        Assert.Contains("never ask the user's", Flat, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never repeat an unchanged call", Flat, StringComparison.Ordinal);

        // METHOD_NOT_FOUND → methods + base classes.
        Assert.Contains("`METHOD_NOT_FOUND`", Canon, StringComparison.Ordinal);
        Assert.Contains("inheritedMethods", Canon, StringComparison.Ordinal);
        Assert.Contains("class.extends", Canon, StringComparison.Ordinal);

        // Object-not-found → kind, index freshness, kernel type — before concluding "missing".
        Assert.Contains("index refresh", Canon, StringComparison.Ordinal);
        Assert.Contains("kernel", Canon, StringComparison.Ordinal);

        // BAD_INPUT → schema / help.
        Assert.Contains("`BAD_INPUT`", Canon, StringComparison.Ordinal);

        // An unfamiliar code is investigated, not auto-classified as recoverable.
        Assert.Contains("unknown error code needs investigation", Flat, StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_keeps_the_safety_boundaries()
    {
        var flat = Flat;

        Assert.Contains("Never read, search or edit AOT XML directly", flat, StringComparison.Ordinal);
        Assert.Contains("never use generated `XppSource`", flat, StringComparison.Ordinal);
        Assert.Contains("Never bypass a validation or write gate", flat, StringComparison.Ordinal);
        Assert.Contains("never treat an error as success", flat, StringComparison.Ordinal);
        Assert.Contains("Never fall back to scripts", flat, StringComparison.Ordinal);

        // Genuine failures still block — the affected operation, not everything.
        Assert.Contains("Configuration, validation, bridge and write failures block the affected operation", flat, StringComparison.Ordinal);
        Assert.Contains("Independent supported read-only investigation may continue", flat, StringComparison.Ordinal);
    }

    [Fact]
    public void Skill_md_rule_one_recovers_from_probes_and_keeps_the_script_ban()
    {
        var skill = Surface("SKILL.md");
        Assert.Contains("Never create/edit AOT XML by hand or via scripts", skill, StringComparison.Ordinal);
        Assert.Contains("never fall back to them", skill, StringComparison.Ordinal);
        Assert.Contains("is a probe", skill, StringComparison.Ordinal);
    }

    [Fact]
    public void Topic_is_registered_and_indexed_in_every_emitted_form()
    {
        Assert.NotNull(KnowledgeBase.Get("discovery-and-failure-recovery"));
        Assert.True(File.Exists(Path.Combine(RepoRoot, "skills", "copilot", "discovery-and-failure-recovery.instructions.md")));
        Assert.True(File.Exists(Path.Combine(RepoRoot, "skills", "anthropic", "discovery-and-failure-recovery", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(RepoRoot, "skills", "d365fo-cli", "references", "discovery-and-failure-recovery.md")));
    }
}
