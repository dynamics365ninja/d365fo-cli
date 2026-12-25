using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using D365FO.Core.Analysis;

namespace D365FO.Core.Validation;

/// <summary>
/// The team rule packs applied to one <c>validate xpp</c> document: the severities a pack sets
/// for the validator's own rules, then the pack rules that fit the document.
/// </summary>
/// <remarks>
/// An AOT document is checked by the element and source rules of its root kind (an
/// <c>AxTable</c> file by the rules whose kind is <c>AxTable</c>), each method on its own as
/// lint does. Plain X++ has no kind of its own, so it is checked by the source rules of kind
/// <c>AxClass</c>, the code as one method.
/// </remarks>
public static class XppPackRules
{
    /// <summary>Kind whose source rules check plain X++.</summary>
    public const string PlainXppKind = "AxClass";

    public static IReadOnlyList<XppViolation> Apply(
        IReadOnlyList<XppViolation> violations, string code, LintRulePackSet packs, ICollection<string>? warnings = null)
    {
        if (packs.Overrides.Count == 0 && packs.Rules.Count == 0) return violations;

        var result = violations
            .Select(v => packs.OverrideOf(v.Rule) is { } o ? v with { Severity = o.Severity } : v)
            .ToList();
        if (packs.Rules.Count == 0) return result;

        var root = Document(code);
        var kind = root?.Name.LocalName;
        var timedOut = new List<string>();
        foreach (var rule in packs.Rules)
        {
            var ruleKind = rule.Element?.Folder ?? rule.Source!.Folder;
            if (root is null)
            {
                // A document that is XML but does not read is not plain X++.
                if (rule.Source is null || ruleKind != PlainXppKind || code.TrimStart().StartsWith('<')) continue;
                try
                {
                    if (LintRulePacks.SourceMatches(rule.Source, code))
                        result.Add(Violation(rule, null, LintRulePacks.Detail(rule, null)));
                }
                catch (RegexMatchTimeoutException) { timedOut.Add(rule.Id); }
                continue;
            }

            if (!string.Equals(ruleKind, kind, StringComparison.Ordinal)) continue;
            var name = LintRulePacks.Child(root, "Name")?.Value.Trim() ?? kind;
            if (rule.Element is { } element)
            {
                if (LintRulePacks.ElementFact(root, element) is { } fact)
                    result.Add(Violation(rule, null, $"{name}: {LintRulePacks.Detail(rule, fact)}"));
                continue;
            }
            foreach (var method in root.Descendants().Where(e => e.Name.LocalName == "Method"))
            {
                if (LintRulePacks.Child(method, "Source") is not { } source) continue;
                var target = $"{name}::{LintRulePacks.Child(method, "Name")?.Value.Trim() ?? "?"}";
                try
                {
                    if (LintRulePacks.SourceMatches(rule.Source!, source.Value))
                        result.Add(Violation(rule, LineOf(source), $"{target}: {LintRulePacks.Detail(rule, null)}"));
                }
                catch (RegexMatchTimeoutException) { timedOut.Add($"{rule.Id} on {target}"); }
            }
        }
        if (timedOut.Count > 0)
        {
            warnings?.Add($"A pack rule's pattern ran longer than {LintRulePacks.RegexTimeout.TotalSeconds:0.#} s and was not checked: "
                + $"{string.Join(", ", timedOut.Take(5))}{(timedOut.Count > 5 ? ", …" : "")}. Make the pattern cheaper (anchor it, avoid nested quantifiers).");
        }
        return result;
    }

    private static XppViolation Violation(LintPackRule rule, int? line, string excerpt)
        => new(rule.Id, rule.Severity, line, excerpt, rule.Fix);

    private static XElement? Document(string code)
    {
        if (!code.TrimStart().StartsWith('<')) return null;
        try { return XElement.Parse(code, LoadOptions.SetLineInfo); }
        catch (XmlException) { return null; }
    }

    private static int? LineOf(XElement e) => e is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : null;
}
