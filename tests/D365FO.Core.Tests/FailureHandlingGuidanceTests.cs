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

    /// <summary>
    /// Wordings that let an agent edit AOT XML as text. Method bodies are edited with
    /// <c>d365fo modify method</c>, structure with <c>d365fo modify ...</c> / <c>generate ... --overwrite</c>.
    /// </summary>
    private static readonly string[] AotTextEditPermissions =
    [
        "allowed for method bodies only",
        "Hand-editing the raw XML is fine",
        "hand-edit the XML to add",
        "NEVER hand-edit AOT XML when `index refresh`",
        "targeted method body edit (inside CDATA) | \u26a0",
    ];

    private static readonly string[] AotGuidanceFiles =
    [
        "skills/d365fo-cli/SKILL.md",
        "README.md",
        "docs/CAPABILITIES.md",
        "docs/MIGRATION_FROM_MCP.md",
        "skills/_source/testing-and-quality.md",
        "skills/_source/object-extension-authoring.md",
        "skills/_source/review-and-checkpoint-workflow.md",
        "skills/copilot/testing-and-quality.instructions.md",
        "skills/copilot/object-extension-authoring.instructions.md",
        "skills/copilot/review-and-checkpoint-workflow.instructions.md",
        "skills/anthropic/testing-and-quality/SKILL.md",
        "skills/anthropic/object-extension-authoring/SKILL.md",
        "skills/anthropic/review-and-checkpoint-workflow/SKILL.md",
        "skills/d365fo-cli/references/testing-and-quality.md",
        "skills/d365fo-cli/references/object-extension-authoring.md",
        "skills/d365fo-cli/references/review-and-checkpoint-workflow.md",
    ];

    public static IEnumerable<object[]> AotFiles() => AotGuidanceFiles.Select(f => new object[] { f });

    [Theory]
    [MemberData(nameof(AotFiles))]
    public void No_guidance_permits_editing_aot_xml_as_text(string file)
    {
        var text = Read(file.Split('/'));
        foreach (var phrase in AotTextEditPermissions)
            Assert.False(text.Contains(phrase, StringComparison.OrdinalIgnoreCase),
                $"{file} still permits text-editing AOT XML (\"{phrase}\") - use `d365fo modify ...` or `d365fo generate ... --overwrite`.");

        // A text-editing tool may be named next to AOT XML only to forbid it.
        var offenders = text.Split('\n')
            .Select(l => l.Replace("non-AOT", "", StringComparison.OrdinalIgnoreCase))
            .Where(l => l.Contains("replace_string_in_file") && (l.Contains("AOT") || l.Contains(".xml", StringComparison.OrdinalIgnoreCase)))
            .Where(l => !l.Contains("never", StringComparison.OrdinalIgnoreCase) && !l.Contains("\u274c"))
            .ToList();
        Assert.True(offenders.Count == 0,
            $"{file} names a text-editing tool for AOT XML without forbidding it: " + string.Join(" | ", offenders));
    }

    [Fact]
    public void Skill_md_rule_three_forbids_text_editing_and_names_the_supported_route()
    {
        var skill = Surface("SKILL.md");
        Assert.Contains("**Write X++ in standalone source files, not inside AOT XML.**", skill, StringComparison.Ordinal);
        Assert.Contains("refreshing never authorizes direct XML edits", skill, StringComparison.Ordinal);
        Assert.Contains("d365fo modify method", skill, StringComparison.Ordinal);
    }

    /// <summary>Every on-disk surface that carries failure-handling prose, plus the two runtime ones.</summary>
    public static IEnumerable<object[]> Surfaces()
    {
        yield return ["SKILL.md"];
        yield return ["Anthropic router"];
        yield return ["Copilot router"];
        yield return ["README.md"];
        yield return ["docs/CAPABILITIES.md"];
        yield return ["xpp-class-authoring source"];
        yield return ["xpp-class-authoring copilot"];
        yield return ["xpp-class-authoring anthropic"];
        yield return ["xpp-class-authoring reference"];
        yield return ["MCP instructions"];
        yield return ["MCP routing instructions"];
    }

    private static string Surface(string name) => name switch
    {
        "SKILL.md" => Read("skills", "d365fo-cli", "SKILL.md"),
        "Anthropic router" => Read("skills", "anthropic", "d365fo-cli", "SKILL.md"),
        "Copilot router" => Read("skills", "copilot", "d365fo-cli.instructions.md"),
        "README.md" => Read("README.md"),
        "docs/CAPABILITIES.md" => Read("docs", "CAPABILITIES.md"),
        "xpp-class-authoring source" => Read("skills", "_source", "xpp-class-authoring.md"),
        "xpp-class-authoring copilot" => Read("skills", "copilot", "xpp-class-authoring.instructions.md"),
        "xpp-class-authoring anthropic" => Read("skills", "anthropic", "xpp-class-authoring", "SKILL.md"),
        "xpp-class-authoring reference" => Read("skills", "d365fo-cli", "references", "xpp-class-authoring.md"),
        "MCP instructions" => D365FO.Mcp.ServerInstructions.Text,
        "MCP routing instructions" => D365FO.Mcp.McpServerHost.BuildOptions(
            new D365FO.Mcp.ToolHandlers(new D365FO.Core.Index.MetadataRepository(":memory:"))).ServerInstructions!,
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
    public void Mcp_routing_instructions_recover_from_read_only_lookup_failures()
    {
        var routing = Surface("MCP routing instructions");

        Assert.Contains("failed read-only lookup is a probe, not a stop", routing, StringComparison.Ordinal);
        Assert.Contains("continue with grounded discovery", routing, StringComparison.Ordinal);
        Assert.DoesNotContain("A *_NOT_FOUND result means stop and ask", routing, StringComparison.Ordinal);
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
