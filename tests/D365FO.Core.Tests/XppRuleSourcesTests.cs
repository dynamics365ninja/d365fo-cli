using System.Text.RegularExpressions;
using D365FO.Core.Eval;
using D365FO.Core.Knowledge;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Every validator rule names its evidence, or is on the pending list. A rule id is found the
/// way a reader would find it: as a string literal in the validation sources.
/// </summary>
public class XppRuleSourcesTests
{
    private static readonly Regex RuleId = new("\"((?:SEL|SET|COC|BP|FN|TTS|CS|MAC|ATTR|EXT|KW|RPT|XML|ENT|TBL|INT|DOC|OP|EXC|TYP|COL|EVT|VAR|TST|STM)\\d{3})\"");

    private static HashSet<string> RulesInSource()
    {
        var root = EvalPaths.FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root for tests.");
        var dir = Path.Combine(root, "src", "D365FO.Core", "Validation");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
        {
            if (Path.GetFileName(file) == "XppRuleSources.cs") continue;
            foreach (Match m in RuleId.Matches(File.ReadAllText(file))) ids.Add(m.Groups[1].Value);
        }
        return ids;
    }

    [Fact]
    public void Every_rule_has_a_source_or_is_pending()
    {
        var rules = RulesInSource();
        Assert.True(rules.Count > 40, $"found only {rules.Count} rule ids: the scan of the validation sources is broken");
        var missing = rules.Where(r => XppRuleSources.For(r).Count == 0 && !XppRuleSources.Pending.Contains(r)).ToList();
        Assert.True(missing.Count == 0,
            "Rules with no source and not on XppRuleSources.Pending: " + string.Join(", ", missing) +
            ". Add the Learn page, BP moniker or probe the rule rests on.");
    }

    [Fact]
    public void No_rule_is_both_sourced_and_pending()
    {
        Assert.DoesNotContain(XppRuleSources.Rules, XppRuleSources.Pending.Contains);
    }

    [Fact]
    public void Every_listed_rule_exists_in_the_validator()
    {
        var rules = RulesInSource();
        Assert.DoesNotContain(XppRuleSources.Rules.Concat(XppRuleSources.Pending), r => !rules.Contains(r));
    }

    [Fact]
    public void Every_source_is_well_formed()
    {
        foreach (var rule in XppRuleSources.Rules)
        {
            foreach (var s in XppRuleSources.For(rule))
            {
                Assert.False(string.IsNullOrWhiteSpace(s.Reference), $"{rule}: empty reference");
                Assert.True(DateOnly.TryParseExact(s.Checked, "yyyy-MM-dd", out _), $"{rule}: '{s.Checked}' is not a date");
                switch (s.Kind)
                {
                    case XppRuleSourceKind.Learn:
                        Assert.StartsWith("https://learn.microsoft.com/", s.Reference);
                        break;
                    case XppRuleSourceKind.BpMoniker:
                        var moniker = BpMonikerCatalog.Find(s.Reference);
                        Assert.True(moniker is not null, $"{rule}: {s.Reference} is not in bp-monikers.json");
                        break;
                    case XppRuleSourceKind.CompilerFacts:
                        Assert.StartsWith("compiler-facts.json", s.Reference);
                        break;
                }
            }
        }
    }
}
