using System.Xml.Linq;

namespace D365FO.Core.FormPatterns;

/// <summary>One validator finding.</summary>
public sealed record FormPatternViolation(
    string Rule,
    string Severity, // "error" | "warning"
    string Path,     // tree path, e.g. 'Design/Tab[TabHeader]/TabPage[General]'
    string Excerpt,
    string Fix);

/// <summary>Validator output for one AxForm document.</summary>
public sealed class FormPatternReport
{
    public string? FormName { get; init; }
    public string? Pattern { get; init; }
    public string? PatternVersion { get; init; }
    public required IReadOnlyList<FormPatternViolation> Violations { get; init; }
    public int ContainersTotal { get; init; }
    public int ContainersPatterned { get; init; }

    public bool HasErrors => Violations.Any(v => v.Severity == "error");
    public int ErrorCount => Violations.Count(v => v.Severity == "error");
    public int WarningCount => Violations.Count(v => v.Severity == "warning");
}

/// <summary>
/// Form Pattern Validator — pure structural validator for AxForm XML against
/// the curated <see cref="FormPatternCatalog"/>. Port of the upstream MCP
/// <c>src/validation/formPatternValidator.ts</c>.
///
/// Rules:
///   FP001 (error)   unknown &lt;Pattern&gt; on Design / unknown sub-pattern on a container
///   FP002 (error)   unknown PatternVersion for a known pattern
///         (warning) known-but-older version, or version newer than catalog (PU drift)
///   FP003 (error)   required node missing (e.g. SimpleList without a Grid)
///   FP004 (error)   child control type not allowed in a patterned container
///   FP005 (error)   required children out of order (e.g. Grid before ActionPane)
///   FP006 (warning) container that requires a sub-pattern has none ("unspecified")
///   FP007 (error)   sub-pattern applied to an unsupported control type / parent pattern,
///                   or not allowed at this slot of the parent pattern
///   FP008 (warning) datasource expectation unmet (count / TitleDataSource)
///   FP009 (warning) Design/control property differs from the pattern default
///   FP010 (warning) no &lt;Pattern&gt; declared on Design at all
///   FP011 (error)   a property the sub-pattern requires is unset or different (FieldsFieldGroups: ColumnsMode=Fill)
///
/// Severity policy: only structural rules (FP001-FP005, FP007, FP011) are errors and
/// may block writes; the rest are recommendations.
/// </summary>
public static class FormPatternValidator
{
    /// <summary>
    /// Whether pattern errors block <c>generate form</c>: on unless <c>D365FO_FORM_PATTERN_ENFORCE</c>
    /// resolves to <c>false</c> through the settings chain (environment, profile or config file).
    /// </summary>
    public static bool EnforcementEnabled =>
        !string.Equals(D365FoSettings.Resolve("D365FO_FORM_PATTERN_ENFORCE")?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ContainerTypes = new() { "Group", "TabPage", "Tab" };

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string NodePath(string parentPath, FormControlNode node)
        => $"{parentPath}/{node.Type}[{node.Name}]";

    private static bool TypeMatches(FormControlNode node, IReadOnlyList<string> allowed)
        => allowed.Contains("*") || allowed.Contains(node.Type);

    private static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var da = i < pa.Length && int.TryParse(pa[i], out var na) ? na : 0;
            var db = i < pb.Length && int.TryParse(pb[i], out var nb) ? nb : 0;
            if (da != db) return da - db;
        }
        return 0;
    }

    /// <summary>
    /// "Custom" is the platform's escape hatch, not a misspelling: Visual Studio builds it and
    /// reports only a best-practice warning, so the validator must not make it an error.
    /// </summary>
    private static bool IsCustom(string? pattern) => string.Equals(pattern?.Trim(), "Custom", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A pattern Visual Studio's registry has and this catalog does not model
    /// (SimpleDetails-FastTabsContainer): Visual Studio accepts it, so it is no error here.
    /// </summary>
    private static bool InRegistryOnly(string? pattern)
        => !string.IsNullOrWhiteSpace(pattern) && FormPatternRegistry.VersionsOf(pattern.Trim()).Count > 0;

    private static void CheckVersion(
        string? declared,
        IReadOnlyList<string> knownVersions,
        string patternLabel,
        string path,
        List<FormPatternViolation> violations,
        string? registryPatternName = null)
    {
        if (string.IsNullOrEmpty(declared))
        {
            violations.Add(new("FP002", "warning", path,
                $"{patternLabel}: no PatternVersion declared",
                $"Add <PatternVersion>{knownVersions[0]}</PatternVersion>."));
            return;
        }
        if (knownVersions.Contains(declared))
        {
            if (declared != knownVersions[0])
                violations.Add(new("FP002", "warning", path,
                    $"{patternLabel}: version {declared} is older than current {knownVersions[0]}",
                    $"Consider upgrading to PatternVersion {knownVersions[0]}."));
            return;
        }
        var newest = knownVersions[0];

        // A version the AOT registry declares ACTIVE for this pattern is not unknown, whatever
        // the catalog lists — the AOS is the authority on which versions exist, and it is the
        // AOS that rejects the form at build time. FormPartFactboxCard is the live example:
        // the only version the platform accepts is "UX7 1.0", which the catalog does not list,
        // so blocking on it would refuse the one spelling that compiles.
        if (registryPatternName is not null &&
            FormPatternRegistry.Exists(registryPatternName, declared))
        {
            violations.Add(new("FP002", "warning", path,
                $"{patternLabel}: version {declared} is not in the catalog but IS an active AOT pattern version",
                $"Catalog drift — add {declared} to the catalog's versions list after verifying."));
            return;
        }

        if (CompareVersions(declared, newest) > 0)
        {
            // Likely platform-update drift — the catalog lags behind, don't block
            violations.Add(new("FP002", "warning", path,
                $"{patternLabel}: version {declared} is newer than the catalog's {newest}",
                "Probably a newer platform pattern version — update the catalog (versions list) after verifying."));
        }
        else
        {
            violations.Add(new("FP002", "error", path,
                $"{patternLabel}: unknown version \"{declared}\" (known: {string.Join(", ", knownVersions)})",
                $"Use a known PatternVersion, typically {newest}."));
        }
    }

    // ── Child matching ───────────────────────────────────────────────────────

    private sealed record MatchedPair(NodeSpec Spec, FormControlNode Node, int ActualIndex);

    /// <summary>
    /// Match a container's actual children against the spec'd children.
    /// Emits FP003 (missing), FP004 (extra not allowed), FP005 (order) and
    /// returns matched pairs for recursion.
    /// </summary>
    private static List<MatchedPair> MatchChildren(
        IReadOnlyList<FormControlNode> actual,
        IReadOnlyList<NodeSpec> specs,
        ExtraChildren extra,
        bool ordered,
        string parentPath,
        string patternLabel,
        List<FormPatternViolation> violations)
    {
        var consumed = new bool[actual.Count];
        var matched = new List<MatchedPair>();
        // first actual index matched by each spec, in spec order (for FP005)
        var orderProbe = new List<(string SpecId, int FirstIndex)>();

        for (var s = 0; s < specs.Count; s++)
        {
            var spec = specs[s];
            var indices = new List<int>();
            if (spec.Occurrence is Occurrence.Required or Occurrence.Optional)
            {
                if (PickSingle(actual, i => consumed[i], specs, s, TypeMatches, n => n.Properties.GetValueOrDefault("Style")) is { } pick)
                    indices.Add(pick);
            }
            else
            {
                for (var i = 0; i < actual.Count; i++)
                    if (!consumed[i] && TypeMatches(actual[i], spec.ControlTypes)
                        && !BelongsToLaterSlot(actual[i], specs, s, TypeMatches, n => n.Properties.GetValueOrDefault("Style")))
                        indices.Add(i);
            }

            if (indices.Count == 0)
            {
                if (spec.Occurrence is Occurrence.Required or Occurrence.OneOrMore)
                {
                    var hint = spec.NameHint is not null ? $" (conventionally named {spec.NameHint})" : "";
                    violations.Add(new("FP003", "error", parentPath,
                        $"{patternLabel}: required {string.Join("/", spec.ControlTypes)} (\"{spec.Id}\") is missing",
                        $"Add a {spec.ControlTypes[0]} control{hint} under {parentPath}."));
                }
                continue;
            }

            foreach (var i in indices)
            {
                consumed[i] = true;
                matched.Add(new MatchedPair(spec, actual[i], i));
            }
            orderProbe.Add((spec.Id, indices.Min()));
        }

        if (ordered)
        {
            for (var i = 1; i < orderProbe.Count; i++)
            {
                if (orderProbe[i].FirstIndex < orderProbe[i - 1].FirstIndex)
                    violations.Add(new("FP005", "error", parentPath,
                        $"{patternLabel}: \"{orderProbe[i].SpecId}\" appears before \"{orderProbe[i - 1].SpecId}\" — pattern requires the opposite order",
                        $"Reorder the controls under {parentPath}: {string.Join(" → ", specs.Select(s => s.Id))}."));
            }
        }

        for (var i = 0; i < actual.Count; i++)
        {
            if (consumed[i]) continue;
            var child = actual[i];
            // The filled slot nearest before the child names it best (a TOC page's body, not its title group).
            var full = matched
                .Where(m => m.Spec.Bounded && !m.Spec.ControlTypes.Contains("*") && TypeMatches(child, m.Spec.ControlTypes))
                .OrderBy(m => m.ActualIndex < i ? 0 : 1).ThenByDescending(m => m.ActualIndex)
                .FirstOrDefault();
            if (full is not null)
            {
                violations.Add(new("FP004", "error", NodePath(parentPath, child),
                    $"{patternLabel}: \"{full.Spec.Id}\" takes one {string.Join("/", full.Spec.ControlTypes)} here (\"{full.Node.Name}\"); \"{child.Name}\" is a second",
                    $"Put \"{child.Name}\" inside \"{full.Node.Name}\" or remove it."));
                continue;
            }
            if (!extra.Allows(child.Type))
            {
                var fix = extra.IsNone
                    ? $"Remove or relocate \"{child.Name}\" — only [{string.Join(", ", specs.Select(s => string.Join("/", s.ControlTypes)))}] are allowed under {parentPath}."
                    : $"Move \"{child.Name}\" elsewhere — allowed extra types here: {string.Join(", ", extra.Types!)}.";
                violations.Add(new("FP004", "error", NodePath(parentPath, child),
                    $"{patternLabel}: control type \"{child.Type}\" is not allowed here", fix));
            }
        }

        return matched;
    }

    /// <summary>
    /// The child a single slot takes: one carrying the slot's required Style (a TOC page's title
    /// group is the TOCTitleContainer one) when there is such a child, else the first of its type,
    /// unless that is the only child a later required slot could take — a page whose title group
    /// is missing has its body group reported as the body, not as a malformed title group.
    /// </summary>
    internal static int? PickSingle<T>(
        IReadOnlyList<T> actual, Func<int, bool> consumed, IReadOnlyList<NodeSpec> specs, int at,
        Func<T, IReadOnlyList<string>, bool> typeMatches, Func<T, string?> styleOf)
    {
        var spec = specs[at];
        var candidates = Enumerable.Range(0, actual.Count)
            .Where(i => !consumed(i) && typeMatches(actual[i], spec.ControlTypes)
                        && !BelongsToLaterSlot(actual[i], specs, at, typeMatches, styleOf)).ToList();
        if (spec.Occurrence == Occurrence.Optional)
            candidates.RemoveAll(i => IsPastSlot(actual, i, consumed, specs, at, typeMatches, styleOf));
        if (candidates.Count == 0) return null;
        if (spec.Properties?.GetValueOrDefault("Style") is { } style
            && candidates.FirstOrDefault(i => styleOf(actual[i]) == style, -1) is var styled and >= 0)
            return styled;

        var first = candidates[0];
        var starves = specs.Skip(at + 1).Any(later =>
            later.Occurrence is Occurrence.Required or Occurrence.OneOrMore
            && !later.ControlTypes.Contains("*")
            && typeMatches(actual[first], later.ControlTypes)
            && !Enumerable.Range(0, actual.Count).Any(i => i != first && !consumed(i) && typeMatches(actual[i], later.ControlTypes)));
        return starves ? null : first;
    }

    /// <summary>
    /// Whether a child carries the Style of a later slot of its type, and not this slot's: the
    /// splitter of a TaskParentChild form is not the optional footer group listed before it, and
    /// its lines toolbar (Strip) is not one more application bar (Standard).
    /// </summary>
    internal static bool BelongsToLaterSlot<T>(
        T child, IReadOnlyList<NodeSpec> specs, int at,
        Func<T, IReadOnlyList<string>, bool> typeMatches, Func<T, string?> styleOf)
        => styleOf(child) is { } style
           && specs[at].Properties?.GetValueOrDefault("Style") != style
           && specs.Skip(at + 1).Any(later =>
               later.Properties?.GetValueOrDefault("Style") == style
               && !later.ControlTypes.Contains("*")
               && typeMatches(child, later.ControlTypes));

    /// <summary>
    /// Whether a child sits after the control of the next required slot while a slot further on
    /// takes its type: then the optional slot is empty, and the child is the later one (a footer
    /// below the header tab is not the filter group that belongs above it).
    /// </summary>
    private static bool IsPastSlot<T>(
        IReadOnlyList<T> actual, int child, Func<int, bool> consumed, IReadOnlyList<NodeSpec> specs, int at,
        Func<T, IReadOnlyList<string>, bool> typeMatches, Func<T, string?> styleOf)
    {
        var next = Enumerable.Range(at + 1, specs.Count - at - 1)
            .FirstOrDefault(s => specs[s].Occurrence == Occurrence.Required, -1);
        if (next < 0 || !specs.Skip(next + 1).Any(later =>
                !later.ControlTypes.Contains("*") && typeMatches(actual[child], later.ControlTypes))) return false;

        var holders = Enumerable.Range(0, actual.Count)
            .Where(i => i != child && !consumed(i) && typeMatches(actual[i], specs[next].ControlTypes)).ToList();
        if (holders.Count == 0) return false;
        var style = specs[next].Properties?.GetValueOrDefault("Style");
        var holder = style is null ? holders[0] : holders.FirstOrDefault(i => styleOf(actual[i]) == style, holders[0]);
        return child > holder;
    }

    /// <summary>Recursively apply a matched spec node to its actual control.</summary>
    private static void ApplySpecToNode(
        MatchedPair pair,
        string parentPath,
        string patternLabel,
        string? topPatternId,
        List<FormPatternViolation> violations)
    {
        var (spec, node, _) = pair;
        var path = NodePath(parentPath, node);

        // FP009 — property defaults set by the pattern
        if (spec.Properties is not null)
        {
            foreach (var (prop, expected) in spec.Properties)
            {
                if (node.Properties.TryGetValue(prop, out var actualValue) && actualValue != expected)
                    violations.Add(new("FP009", "warning", path,
                        $"{patternLabel}: {prop}=\"{actualValue}\" differs from pattern default \"{expected}\"",
                        $"Set {prop} to \"{expected}\" unless the deviation is intentional."));
            }
        }

        // FP006 / FP007 — sub-pattern expectations on this slot
        if (node.Pattern is not null)
        {
            if (spec.AllowedSubPatterns is { Count: > 0 })
            {
                var declared = FormPatternCatalog.ResolveSubPattern(node.Pattern);
                // The registry lists Custom on nearly every slot; it is reported as FP001 (warning) instead.
                // A registry name the catalog does not model was dropped from the allowed list
                // (RegistrySpecFactory.KnownSubPatterns), so its absence there proves nothing; FP001 warns.
                var allowed = IsCustom(node.Pattern) || (declared is null && InRegistryOnly(node.Pattern)) || spec.AllowedSubPatterns.Any(name =>
                    string.Equals(name, node.Pattern, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(declared?.Id, name, StringComparison.OrdinalIgnoreCase));
                if (!allowed)
                    violations.Add(new("FP007", "error", path,
                        $"{patternLabel}: sub-pattern \"{node.Pattern}\" is not allowed on \"{spec.Id}\" (allowed: {string.Join(", ", spec.AllowedSubPatterns)})",
                        $"Apply one of: {string.Join(", ", spec.AllowedSubPatterns)}."));
            }
        }
        else if (spec.RequiresSubPattern)
        {
            violations.Add(new("FP006", "warning", path,
                $"{patternLabel}: container \"{node.Name}\" has no sub-pattern (unspecified)",
                spec.AllowedSubPatterns is { Count: > 0 }
                    ? $"Apply a sub-pattern: {string.Join(", ", spec.AllowedSubPatterns)}."
                    : "Apply an appropriate container sub-pattern (e.g. FieldsFieldGroups, ToolbarAndList)."));
        }

        // Recurse into spec'd children. Also runs when the spec has no explicit
        // children but restricts extras (e.g. one-level group nesting in
        // FieldsFieldGroups) — the extra-children policy must still be enforced.
        var hasChildSpecs = spec.Children is { Count: > 0 };
        var restrictsExtras = !spec.Extra.IsAny;
        if (hasChildSpecs || restrictsExtras)
        {
            var matched = MatchChildren(
                node.Children,
                spec.Children ?? Array.Empty<NodeSpec>(),
                spec.Extra,
                spec.ChildrenOrdered,
                path,
                patternLabel,
                violations);
            foreach (var childPair in matched)
                ApplySpecToNode(childPair, path, patternLabel, topPatternId, violations);
        }
    }

    /// <summary>
    /// Walk the whole tree validating every declared sub-pattern, independent
    /// of whether the top-level spec covers that container.
    /// </summary>
    private static void ValidateSubPatternsDeep(
        IReadOnlyList<FormControlNode> nodes,
        string parentPath,
        string? topPatternId,
        List<FormPatternViolation> violations)
    {
        foreach (var node in nodes)
        {
            var path = NodePath(parentPath, node);

            if (node.Pattern is not null)
            {
                var sp = FormPatternCatalog.ResolveSubPattern(node.Pattern);
                if (sp is null && IsCustom(node.Pattern))
                {
                    violations.Add(new("FP001", "warning", path,
                        $"Custom sub-pattern on {node.Type} \"{node.Name}\" (Visual Studio: BPWarningFormDesignOrControlsWithCustomPattern)",
                        "Apply a container sub-pattern when one fits; Custom builds, but nothing checks the container's structure."));
                }
                else if (sp is null && InRegistryOnly(node.Pattern))
                {
                    violations.Add(new("FP001", "warning", path,
                        $"Sub-pattern \"{node.Pattern}\" on {node.Type} \"{node.Name}\" is in Visual Studio's pattern registry but not modelled here; its structure was not checked",
                        "Visual Studio's build checks it."));
                }
                else if (sp is null)
                {
                    violations.Add(new("FP001", "error", path,
                        $"Unknown sub-pattern \"{node.Pattern}\" on {node.Type} \"{node.Name}\"",
                        "Use a known container sub-pattern (e.g. FieldsFieldGroups, CustomAndQuickFilters, ToolbarAndList) or fix the spelling."));
                }
                else
                {
                    if (!sp.AppliesToControlTypes.Contains(node.Type) && !sp.AppliesToControlTypes.Contains("*"))
                        violations.Add(new("FP007", "error", path,
                            $"Sub-pattern \"{sp.XmlName}\" cannot be applied to control type \"{node.Type}\" (applies to: {string.Join(", ", sp.AppliesToControlTypes)})",
                            $"Move the sub-pattern to a {sp.AppliesToControlTypes[0]} container or choose a different sub-pattern."));

                    if (sp.ParentPatterns is not null && topPatternId is not null && !sp.ParentPatterns.Contains(topPatternId))
                        violations.Add(new("FP007", "error", path,
                            $"Sub-pattern \"{sp.XmlName}\" is only valid inside {string.Join("/", sp.ParentPatterns)} forms (this form: {topPatternId})",
                            "Choose a sub-pattern supported by this form pattern."));

                    CheckVersion(node.PatternVersion, sp.Versions, $"sub-pattern {sp.XmlName}", path, violations, sp.XmlName);

                    foreach (var (prop, expected) in sp.RequiredProperties ?? new Dictionary<string, string>())
                    {
                        if (!string.Equals(node.Properties.GetValueOrDefault(prop), expected, StringComparison.OrdinalIgnoreCase))
                            violations.Add(new("FP011", "error", path,
                                $"Property '{prop}' on {node.Type} \"{node.Name}\" must have value '{expected}' per sub-pattern {sp.XmlName} " +
                                $"(it is {(node.Properties.TryGetValue(prop, out var actual) ? $"'{actual}'" : "unset")})",
                                $"Set {prop} to {expected} (`d365fo modify control-property <Form> {node.Name} {prop} --value {expected}`)."));
                    }

                    var matched = MatchChildren(
                        node.Children, sp.Root, sp.ExtraRoot, ordered: true, path,
                        $"sub-pattern {sp.XmlName}", violations);
                    foreach (var pair in matched)
                        ApplySpecToNode(pair, path, $"sub-pattern {sp.XmlName}", topPatternId, violations);
                }
            }

            ValidateSubPatternsDeep(node.Children, path, topPatternId, violations);
        }
    }

    private static (int Total, int Patterned) CountContainers(IReadOnlyList<FormControlNode> nodes)
    {
        int total = 0, patterned = 0;
        void Visit(FormControlNode node)
        {
            if (ContainerTypes.Contains(node.Type))
            {
                total++;
                if (node.Pattern is not null) patterned++;
            }
            foreach (var child in node.Children) Visit(child);
        }
        foreach (var node in nodes) Visit(node);
        return (total, patterned);
    }

    // ── Public API ───────────────────────────────────────────────────────────

    /// <summary>Validate an already-walked design tree (used by tests and the gate).</summary>
    public static FormPatternReport ValidateTree(FormDesignInfo design, int dataSourceCount, string? formName = null)
    {
        var violations = new List<FormPatternViolation>();
        var (total, patterned) = CountContainers(design.Controls);

        FormPatternSpec? spec = null;

        if (design.Pattern is null)
        {
            violations.Add(new("FP010", "warning", "Design",
                "Form declares no <Pattern> on Design",
                $"Apply a form pattern (known: {string.Join(", ", FormPatternCatalog.KnownPatternNames())})."));
        }
        else
        {
            spec = FormPatternCatalog.ResolveExact(design.Pattern);
            if (spec is null && IsCustom(design.Pattern))
                violations.Add(new("FP001", "warning", "Design",
                    "Custom pattern on Design (Visual Studio: BPWarningFormDesignOrControlsWithCustomPattern)",
                    $"Apply a form pattern when one fits: {string.Join(", ", FormPatternCatalog.KnownPatternNames())}."));
            else if (spec is null && InRegistryOnly(design.Pattern))
                violations.Add(new("FP001", "warning", "Design",
                    $"Form pattern \"{design.Pattern}\" is in Visual Studio's pattern registry but not modelled here; the form's structure was not checked",
                    "Visual Studio's build checks it."));
            else if (spec is null)
                violations.Add(new("FP001", "error", "Design",
                    $"Unknown form pattern \"{design.Pattern}\"",
                    $"Use one of the known patterns: {string.Join(", ", FormPatternCatalog.KnownPatternNames())}."));
        }

        if (spec is not null)
        {
            var label = $"pattern {spec.XmlName}";
            CheckVersion(design.PatternVersion, spec.Versions, label, "Design", violations, spec.XmlName);

            // FP009 — Design-level property defaults
            if (spec.DesignProperties is not null)
            {
                foreach (var (prop, expected) in spec.DesignProperties)
                {
                    var actualValue = prop == "Style" ? design.Style : design.Properties.GetValueOrDefault(prop);
                    if (actualValue is not null && actualValue != expected)
                        violations.Add(new("FP009", "warning", "Design",
                            $"{label}: {prop}=\"{actualValue}\" differs from pattern default \"{expected}\"",
                            $"Set Design.{prop} to \"{expected}\"."));
                }
            }

            // FP008 — datasource expectations
            if (spec.RequiresDataSource == "one" && dataSourceCount < 1)
                violations.Add(new("FP008", "warning", "DataSources",
                    $"{label}: expects at least one datasource (found {dataSourceCount})",
                    "Add a primary AxFormDataSource bound to the entity table."));
            if (spec.RequiresDataSource == "headerLines" && dataSourceCount < 2)
                violations.Add(new("FP008", "warning", "DataSources",
                    $"{label}: expects header + lines datasources (found {dataSourceCount})",
                    "Add both a header datasource and a lines datasource (linked via JoinSource)."));

            // Structural matching of Design children
            var matched = MatchChildren(
                design.Controls, spec.Root, spec.ExtraRoot, ordered: true, "Design", label, violations);
            foreach (var pair in matched)
                ApplySpecToNode(pair, "Design", label, spec.Id, violations);
        }

        // Deep sub-pattern validation across the entire tree
        ValidateSubPatternsDeep(design.Controls, "Design", spec?.Id, violations);

        return new FormPatternReport
        {
            FormName = formName,
            Pattern = design.Pattern,
            PatternVersion = design.PatternVersion,
            Violations = violations,
            ContainersTotal = total,
            ContainersPatterned = patterned,
        };
    }

    /// <summary>Parse AxForm XML and validate it against the catalog.</summary>
    public static FormPatternReport ValidateXml(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            return ParseFailure($"XML parse error: {ex.Message.Split('\n')[0]}",
                "Fix the XML syntax before validating the pattern.");
        }

        var axForm = doc.Root;
        if (axForm is null || axForm.Name.LocalName != "AxForm")
            return ParseFailure("Not an AxForm document (missing <AxForm> root)", "Pass complete AxForm XML.");

        var design = FormDesignWalker.Walk(FormDesignWalker.Child(axForm, "Design"));

        var dataSourceCount = 0;
        var dataSourcesNode = FormDesignWalker.Child(axForm, "DataSources");
        if (dataSourcesNode is not null)
            dataSourceCount = dataSourcesNode.Elements()
                .Count(e => e.Name.LocalName is "AxFormDataSource" or "AxFormDataSourceRoot");

        var formName = FormDesignWalker.Child(axForm, "Name")?.Value.Trim();
        return ValidateTree(design, dataSourceCount, string.IsNullOrEmpty(formName) ? null : formName);
    }

    private static FormPatternReport ParseFailure(string excerpt, string fix) => new()
    {
        Violations = new[] { new FormPatternViolation("FP000", "error", "(document)", excerpt, fix) },
    };
}
