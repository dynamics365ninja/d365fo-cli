namespace D365FO.Core.Validation;

/// <summary>What kind of evidence a validator rule rests on.</summary>
public enum XppRuleSourceKind
{
    /// <summary>A page of Microsoft Learn: <see cref="XppRuleSource.Reference"/> is its URL.</summary>
    Learn,

    /// <summary>
    /// A best-practice moniker xppbp reports: <see cref="XppRuleSource.Reference"/> is the moniker,
    /// which must exist in the shipped <c>bp-monikers.json</c> (extracted from a real installation).
    /// </summary>
    BpMoniker,

    /// <summary>
    /// The compiler's own catalog in <c>compiler-facts.json</c> (keywords, intrinsics, predefined
    /// functions and their arity), captured from xppc.
    /// </summary>
    CompilerFacts,

    /// <summary>
    /// A compile or run-time probe: <see cref="XppRuleSource.Reference"/> names the probe (compiler
    /// version and what was compiled), <see cref="XppRuleSource.Checked"/> the date it ran.
    /// </summary>
    Probe,
}

/// <summary>Where one validator rule's claim comes from.</summary>
/// <param name="Kind">The kind of evidence.</param>
/// <param name="Reference">A Learn URL, a BP moniker, or a probe's description.</param>
/// <param name="Checked">The date the evidence was read or the probe ran (ISO 8601).</param>
public sealed record XppRuleSource(XppRuleSourceKind Kind, string Reference, string Checked);

/// <summary>
/// The evidence behind each rule of <see cref="XppValidator"/> and the rule classes it runs.
/// </summary>
/// <remarks>
/// <para>
/// A rule tells a caller that code is wrong, so the caller should be able to see why the rule
/// believes it: the Learn page, the xppbp moniker, or the compiler probe. Keeping the source next
/// to the rule id also means a rule whose evidence changes (a new platform, a corrected Learn page)
/// can be found and re-checked.
/// </para>
/// <para>
/// <see cref="Pending"/> lists the rules that have no recorded source yet. The test
/// <c>XppRuleSourcesTests</c> fails when a rule id appears in the validator with neither a
/// source nor a place on that list, so a new rule has to say where it comes from. The list is
/// meant to shrink, one rule family at a time.
/// </para>
/// </remarks>
public static class XppRuleSources
{
    private static readonly Dictionary<string, XppRuleSource[]> Sources = new(StringComparer.Ordinal)
    {
        // xppbp monikers, each confirmed in bp-monikers.json (captured 2026-09-01).
        ["SEL001"] = [new(XppRuleSourceKind.BpMoniker, "BPUpgradeCodeToday", "2026-09-01")],
        ["SEL004"] = [new(XppRuleSourceKind.BpMoniker, "BPCheckNestedLoopinCode", "2026-09-01")],
        ["BP001"] = [new(XppRuleSourceKind.BpMoniker, "BPErrorLabelIsText", "2026-09-01")],
        ["BP003"] = [new(XppRuleSourceKind.BpMoniker, "BPXmlDocNoDocumentationComments", "2026-09-01")],
        ["ATTR002"] = [new(XppRuleSourceKind.BpMoniker, "BPCheckSysObsoleteAttributeParametersMismatch", "2026-09-01")],
        ["XML001"] = [new(XppRuleSourceKind.BpMoniker, "BPCheckAlternateKeyAbsent", "2026-09-01")],

        // The compiler's own catalogs (compiler-facts.json, xppc 7.0.7996.33, captured 2026-08-30).
        ["FN001"] = [new(XppRuleSourceKind.CompilerFacts, "compiler-facts.json: intrinsics and runtimeFunctions arity", "2026-08-30")],
        ["FN002"] = [new(XppRuleSourceKind.CompilerFacts, "compiler-facts.json: runtimeFunctions and unknownFunctions", "2026-08-30")],
        ["KW001"] = [new(XppRuleSourceKind.CompilerFacts, "compiler-facts.json: keywords and exemptedKeywords", "2026-08-30")],

        // Compile probes.
        ["STM001"] = [new(XppRuleSourceKind.Probe,
            "xppc 7.0.8199.32: a.b.c(); as a statement on .NET properties, class fields and after a call; the same calls in expressions",
            "2026-12-24")],
    };

    /// <summary>
    /// Rules with no recorded source yet. Each one still needs its Learn page, BP moniker or
    /// probe. Remove a rule from here in the same change that adds its source.
    /// </summary>
    public static readonly IReadOnlySet<string> Pending = new HashSet<string>(StringComparer.Ordinal)
    {
        "SEL002", "SEL003", "SEL005", "SEL006", "SEL007", "SEL008", "SEL009", "SEL010",
        "COC001", "COC002", "COC003", "COC004", "COC005", "COC006",
        "BP002", "BP004", "BP005", "BP006", "BP007",
        "TTS001", "TTS002", "TTS003",
        "CS001", "MAC001", "ATTR001", "ATTR003", "EXT001",
        "RPT001", "RPT002", "RPT101", "RPT102", "RPT103",
        "TST001", "TST002", "TST003",
        "XML002", "XML003", "XML004", "XML005", "XML007", "XML008", "XML009", "XML010",
        "XML011", "XML012", "XML013", "XML014", "XML015",
        "ENT001", "ENT002", "ENT003", "TBL001",
        "INT001", "DOC001", "SET001", "OP001", "OP002", "VAR001", "EVT003", "TBL002",
        "SEL011", "SEL012", "SEL013", "SEL014", "SEL015", "SEL016", "SEL017", "SEL018", "SEL019",
        "EXC001", "EXC002", "TYP001", "TYP002", "TYP003", "COL001", "COL002",
    };

    /// <summary>Every rule id of the validator: those with a source and those pending one.</summary>
    public static IReadOnlyCollection<string> All => [.. Sources.Keys, .. Pending];

    /// <summary>The rules that have a recorded source.</summary>
    public static IReadOnlyCollection<string> Rules => Sources.Keys;

    /// <summary>The sources of <paramref name="rule"/>; empty when none is recorded.</summary>
    public static IReadOnlyList<XppRuleSource> For(string rule)
        => Sources.TryGetValue(rule, out var s) ? s : [];
}
