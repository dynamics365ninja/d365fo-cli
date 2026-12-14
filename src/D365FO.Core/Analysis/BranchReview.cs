using System.Text.Json;
using D365FO.Core.Index;
using D365FO.Core.Journal;

namespace D365FO.Core.Analysis;

/// <summary>
/// <c>d365fo review branch --base &lt;rev&gt;</c> (MCP <c>get_workspace_info</c> with
/// <c>review=branch</c>): is this branch complete? One answer composed from the checks that already
/// exist, each run on what the branch changed since its merge base with <c>base</c>, working tree
/// and untracked files included.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here decides anything a check does not already decide. The sections are
/// <see cref="ChangeSetImpact"/> (impact), <see cref="SecurityCoverageCheck"/> (security),
/// <see cref="LabelAudit"/> with its <see cref="LabelParity"/> base (labels),
/// <see cref="ProjectVerifier"/> (projects) and <see cref="LintRules"/> (lint). This class picks
/// which of their findings make the branch not ready, and says why for each.
/// </para>
/// <para>
/// Blocking: a menu item or public entity the branch adds that no privilege grants (impact), a
/// changed menu item, entity or service operation no role reaches (security), a label key the
/// branch added or removed in some languages and not in others (labels), a label token a changed
/// object uses that no label file defines (labels, only with an index), and a project entry whose
/// file is gone or a changed object no project of its model lists (projects). Everything else is
/// reported and does not block: the sync level, dependents, tests, new BP suppressions, a label
/// text changed in one language, old label debt, lint findings, and project findings on objects
/// the branch did not touch.
/// </para>
/// <para>
/// A check that cannot run (no index, no project found) is listed in <c>skipped</c> with the
/// reason, and <c>ready</c> covers only the checks that ran.
/// </para>
/// </remarks>
public static class BranchReview
{
    /// <summary>One finding that makes the branch not ready.</summary>
    /// <param name="Check">The section that found it: impact, security, labels or projects.</param>
    /// <param name="Kind">What it is: an AOT kind, <c>Label</c>, or a project finding's AOT folder.</param>
    /// <param name="Name">The object, label or project entry.</param>
    /// <param name="Model">The model, when known.</param>
    /// <param name="Reason">Why it blocks, in one sentence.</param>
    public sealed record Blocker(string Check, string Kind, string Name, string? Model, string Reason);

    /// <summary>A check that did not run, and why.</summary>
    public sealed record Skipped(string Check, string Reason);

    /// <summary>The checks in the order they are reported.</summary>
    public static readonly IReadOnlyList<string> Checks = ["impact", "security", "labels", "projects", "lint"];

    /// <summary>Run every check over the branch.</summary>
    /// <param name="repo">The index, or null. Security and lint need it, and labels use it to find labels of other models.</param>
    /// <param name="repoPath">A path in the git work tree, or null for the current folder.</param>
    /// <param name="baseRev">The base revision. The branch is compared from its merge base with HEAD.</param>
    /// <param name="model">Only this model's objects, or null for every model the branch changed.</param>
    /// <param name="projects">A folder or <c>.sln</c> holding the models' <c>.rnrproj</c> files, or null to look beside each model folder.</param>
    /// <param name="limit">Most items listed per section. The counts are always complete.</param>
    public static ToolResult<object> Run(MetadataRepository? repo, string? repoPath, string baseRev,
        string? model = null, string? projects = null, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(baseRev))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A base revision is required.",
                "Pass --base <rev>, for example --base origin/main (MCP: baseRev).");
        if (baseRev.Contains("..", StringComparison.Ordinal))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{baseRev}' is a range. The branch is compared from the merge base of the base and HEAD.",
                "Pass one revision, for example --base origin/main. Check out the head you want reviewed.");
        if (limit <= 0) limit = 50;
        baseRev = baseRev.Trim();
        model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        projects = string.IsNullOrWhiteSpace(projects) ? null : projects.Trim();
        var started = System.Diagnostics.Stopwatch.StartNew();

        bool indexed;
        try { indexed = repo is not null && repo.GetModelSourceStates().Count > 0; }
        catch (Exception) { indexed = false; }
        var index = indexed ? repo : null;

        // ---- impact: also the one place the diff is taken and the base is validated ----
        var impactResult = ChangeSetImpact.Run(index, repoPath, baseRev, headRev: null, limit);
        if (!impactResult.Ok) return impactResult;
        var impact = ToJson(impactResult.Data);
        var root = Str(impact, "repo")!;
        var mergeBase = Str(impact, "mergeBase");

        var changed = Array(impact, "objects")
            .Select(o => (Kind: Str(o, "kind")!, Name: Str(o, "name")!, Model: Str(o, "model")!, Change: Str(o, "change")!, Path: Str(o, "path")!))
            .Where(o => model is null || string.Equals(o.Model, model, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var changedNames = changed.Where(o => o.Change != "deleted").Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Model folders: of the changed AOT objects, and of changed label resources, which are not AOT XML.
        var failure = WorkspaceReview.TryListChangedFiles(root, baseRev, headRev: null, includeUntracked: true,
            fromMergeBase: true, out _, out var files, out _);
        if (failure is not null) return failure;
        var models = ModelFolders(root, files)
            .Where(m => model is null || string.Equals(m.Key, model, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var blockers = new List<Blocker>();
        var skipped = new List<Skipped>();

        // ---- impact ----
        var newEntryPoints = Array(Prop(impact, "newEntryPoints"), "items")
            .Where(e => model is null || string.Equals(Str(e, "model"), model, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var e in newEntryPoints)
            blockers.Add(new Blocker("impact", Str(e, "kind")!, Str(e, "name")!, Str(e, "model"),
                "The branch adds this entry point and no privilege in the repository or the index grants it."));
        var suppressions = Array(Prop(impact, "newSuppressions"), "items").ToList();
        var impactSection = new
        {
            ok = newEntryPoints.Count == 0,
            blocks = "added menu items and public entities without a privilege",
            counts = new
            {
                aotObjects = changed.Count,
                otherFiles = Int(Prop(impact, "counts"), "otherFiles"),
                newEntryPointsWithoutPrivilege = newEntryPoints.Count,
                newSuppressions = suppressions.Count,
                dependents = Int(Prop(impact, "dependents"), "count"),
                tests = Int(Prop(impact, "tests"), "count"),
            },
            dbSync = Str(Prop(impact, "dbSync"), "level"),
            byKind = Maybe(Prop(impact, "byKind")),
            newEntryPoints = newEntryPoints.Take(limit).ToList(),
            newSuppressions = suppressions.Take(limit).ToList(),
            tests = Array(Prop(impact, "tests"), "items").Take(limit).ToList(),
            warnings = impactResult.Warnings,
        };

        // ---- security ----
        object? securitySection = null;
        if (index is null)
        {
            skipped.Add(new Skipped("security", "No index: which role reaches an entry point is answered from the index. Run `d365fo index build`."));
        }
        else
        {
            var sec = SecurityCoverageCheck.Run(index, model, changed: true, baseRev, root, limit: 0);
            if (!sec.Ok)
            {
                skipped.Add(new Skipped("security", sec.Error!.Message + (sec.Error.Hint is null ? "" : " " + sec.Error.Hint)));
            }
            else
            {
                var d = ToJson(sec.Data);
                var gaps = Array(d, "gaps").ToList();
                foreach (var g in gaps)
                {
                    var op = Str(g, "operation");
                    blockers.Add(new Blocker("security", Str(g, "kind")!, Str(g, "name") + (op is null ? "" : "." + op), Str(g, "model"),
                        $"No role reaches it: the missing link is the {Str(g, "missingLink")}. {Str(g, "reason")}"));
                }
                var warnings = (sec.Warnings ?? []).ToList();
                if (gaps.Count > 0)
                    warnings.Add("Security is read from the index. If the branch adds the privilege, duty or role, run `d365fo index refresh` and review again.");
                securitySection = new
                {
                    ok = gaps.Count == 0,
                    blocks = "changed menu items, data entities and service operations no role reaches",
                    counts = new
                    {
                        @checked = Int(d, "checked"),
                        covered = Int(d, "covered"),
                        gaps = gaps.Count,
                    },
                    gapsByMissingLink = Maybe(Prop(d, "gapsByMissingLink")),
                    gaps = gaps.Take(limit).ToList(),
                    warnings,
                };
            }
        }

        // ---- labels ----
        object? labelsSection = null;
        {
            var perModel = new List<object>();
            var warnings = new List<string>();
            int added = 0, removed = 0, textChanged = 0, undefinedInChange = 0, undefinedElsewhere = 0, untranslated = 0;
            if (index is null)
                warnings.Add("No index: a label of another model reads as undefined, so undefined labels do not block.");
            foreach (var (name, folder) in models)
            {
                var r = LabelAudit.Run(index, name, folder, LabelAudit.Checks.Undefined | LabelAudit.Checks.Untranslated,
                    allModels: false, limit: 1000, baseRef: baseRev);
                if (!r.Ok)
                {
                    warnings.Add($"{name}: {r.Error!.Message}");
                    continue;
                }
                if (r.Warnings is { Count: > 0 }) warnings.AddRange(r.Warnings.Select(w => $"{name}: {w}"));
                var d = ToJson(r.Data);
                var parity = Prop(d, "parity");
                var pAdded = Array(parity, "added").ToList();
                var pRemoved = Array(parity, "removed").ToList();
                var pChanged = Array(parity, "changed").ToList();
                foreach (var a in pAdded)
                    blockers.Add(new Blocker("labels", "Label", Str(a, "label")!, name,
                        $"The branch added it in {Join(a, "addedIn")} and it is missing in {Join(a, "missingIn")}."));
                foreach (var a in pRemoved)
                    blockers.Add(new Blocker("labels", "Label", Str(a, "label")!, name,
                        $"The branch removed it from {Join(a, "removedIn")} and it is still in {Join(a, "stillIn")}."));

                // An undefined label blocks when an object the branch changed uses it. One the
                // branch did not touch is old debt, reported and not blocking.
                var undefinedHere = new List<JsonElement>();
                foreach (var u in Array(d, "undefined"))
                {
                    var users = Array(u, "usedIn").Select(x => Str(x, "object") ?? "")
                        .Where(changedNames.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (index is not null && users.Count > 0)
                    {
                        undefinedHere.Add(u);
                        blockers.Add(new Blocker("labels", "Label", Str(u, "label")!, name,
                            $"No label file defines it, and the changed object(s) {string.Join(", ", users)} use it."));
                    }
                }
                var undefinedCount = Int(Prop(d, "counts"), "undefined") ?? 0;
                var untranslatedCount = Int(Prop(d, "counts"), "untranslated") ?? 0;
                added += pAdded.Count;
                removed += pRemoved.Count;
                textChanged += pChanged.Count;
                undefinedInChange += undefinedHere.Count;
                undefinedElsewhere += undefinedCount - undefinedHere.Count;
                untranslated += untranslatedCount;
                perModel.Add(new
                {
                    model = name,
                    addedInSomeLanguages = pAdded.Take(limit).ToList(),
                    removedFromSomeLanguages = pRemoved.Take(limit).ToList(),
                    textChangedInSomeLanguages = pChanged.Take(limit).ToList(),
                    undefinedInChange = undefinedHere.Take(limit).ToList(),
                    undefinedElsewhere = undefinedCount - undefinedHere.Count,
                    untranslatedInModel = untranslatedCount,
                });
            }
            if (models.Count == 0)
                warnings.Add("The branch changed no model folder, so no label was checked.");
            labelsSection = new
            {
                ok = added + removed + undefinedInChange == 0,
                blocks = "keys the branch added or removed in some languages and not in others, and labels a changed object uses that no file defines",
                counts = new
                {
                    models = perModel.Count,
                    addedInSomeLanguages = added,
                    removedFromSomeLanguages = removed,
                    textChangedInSomeLanguages = textChanged,
                    undefinedInChange,
                    undefinedElsewhere,
                    untranslatedInModel = untranslated,
                },
                models = perModel,
                warnings,
            };
        }

        // ---- projects ----
        object? projectsSection = null;
        {
            var perModel = new List<object>();
            var warnings = new List<string>();
            int missingFile = 0, unregistered = 0, advisory = 0, judged = 0;
            var changedKeys = changed.Where(o => o.Change != "deleted")
                .Select(o => o.Model + "|" + o.Kind + "|" + o.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, folder) in models)
            {
                var r = ProjectVerifier.Verify(folder, expected: null, projects: projects);
                if (!r.Ok)
                {
                    warnings.Add($"{name}: {r.Error!.Message}" + (r.Error.Hint is null ? "" : " " + r.Error.Hint));
                    continue;
                }
                var d = ToJson(r.Data);
                var found = Str(d, "projectFile") is not null || Array(d, "projectFiles").Any();
                if (!found)
                {
                    warnings.AddRange((r.Warnings ?? []).Select(w => $"{name}: {w}"));
                    continue;
                }
                judged++;
                var blocking = new List<JsonElement>();
                var other = new List<JsonElement>();
                foreach (var issue in Array(d, "issues"))
                {
                    var finding = Str(issue, "finding");
                    var obj = Str(issue, "object")!;
                    var folderKind = Str(issue, "axFolder") ?? "";
                    if (finding == "MISSING_FILE")
                    {
                        missingFile++;
                        blocking.Add(issue);
                        blockers.Add(new Blocker("projects", folderKind, obj, name,
                            "A project lists it and its file is not in the model, so the build fails on the path."));
                    }
                    else if (finding == "UNREGISTERED" && changedKeys.Contains(name + "|" + folderKind + "|" + obj))
                    {
                        unregistered++;
                        blocking.Add(issue);
                        blockers.Add(new Blocker("projects", folderKind, obj, name,
                            "The branch changed it and no project of the model lists it, so it is not compiled."));
                    }
                    else
                    {
                        advisory++;
                        other.Add(issue);
                    }
                }
                if (r.Warnings is { Count: > 0 })
                    warnings.AddRange(r.Warnings.Where(w => !w.Contains("disagree about", StringComparison.Ordinal)).Select(w => $"{name}: {w}"));
                perModel.Add(new
                {
                    model = name,
                    projects = Str(d, "projectFile") is { } single ? new List<string?> { single } : Array(d, "projectFiles").Select(p => Str(p, "path")).ToList(),
                    blocking = blocking.Take(limit).ToList(),
                    other = other.Take(limit).ToList(),
                    otherCount = other.Count,
                });
            }
            if (judged == 0)
            {
                skipped.Add(new Skipped("projects", models.Count == 0
                    ? "The branch changed no model folder."
                    : "No project was judged for the changed models. Pass --projects <dir|sln> (MCP: projects). "
                      + string.Join(" ", warnings)));
            }
            else
            {
                projectsSection = new
                {
                    ok = missingFile + unregistered == 0,
                    blocks = "project entries whose file is gone, and changed objects no project lists",
                    counts = new { models = judged, missingFile, unregisteredChanged = unregistered, other = advisory },
                    models = perModel,
                    warnings,
                };
            }

        }

        // ---- lint: advisory, from the index ----
        object? lintSection = null;
        if (index is null)
        {
            skipped.Add(new Skipped("lint", "No index: lint reads the index."));
        }
        else
        {
            var warnings = new List<string>();
            var items = new List<object>();
            var total = 0;
            var byCategory = new Dictionary<string, int>(StringComparer.Ordinal);
            var names = changedNames.ToList();
            foreach (var (name, _) in models)
            {
                var indexedName = LintRules.FindModel(index, name);
                if (indexedName is null)
                {
                    warnings.Add($"{name} is not in the index, so it was not linted. `d365fo index sync {name}` adds it.");
                    continue;
                }
                var mine = changed.Where(o => string.Equals(o.Model, name, StringComparison.OrdinalIgnoreCase) && o.Change != "deleted")
                    .Select(o => o.Name).ToList();
                if (mine.Count == 0) continue;
                var hits = LintRules.Filter(LintRules.Run(index, LintRules.All, onlyCustom: false, warnings, indexedName), null, mine);
                foreach (var (cat, list) in hits)
                {
                    if (list.Count == 0) continue;
                    byCategory[cat] = byCategory.GetValueOrDefault(cat) + list.Count;
                    total += list.Count;
                    items.AddRange(list.Select(h => (object)new { category = cat, target = h.TargetName, model = h.Model, detail = h.Detail }));
                }
            }
            warnings.Add("Lint reads the index, so it sees the branch as last indexed. Lint findings do not block.");
            lintSection = new
            {
                ok = total == 0,
                blocks = "nothing: best-practice findings are advisory",
                counts = new { findings = total },
                byCategory,
                findings = items.Take(limit).ToList(),
                warnings,
            };
        }

        var orderedBlockers = blockers
            .OrderBy(b => Checks.ToList().IndexOf(b.Check))
            .ThenBy(b => b.Kind, StringComparer.Ordinal)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return ToolResult<object>.Success(new
        {
            ready = orderedBlockers.Count == 0,
            repo = root,
            @base = baseRev,
            mergeBase,
            head = "working tree",
            model,
            models = models.Select(m => m.Key).ToList(),
            blockingCount = orderedBlockers.Count,
            blocking = orderedBlockers.Take(limit).ToList(),
            skipped = skipped.Count > 0 ? skipped : null,
            sections = new
            {
                impact = impactSection,
                security = securitySection,
                labels = labelsSection,
                projects = projectsSection,
                lint = lintSection,
            },
            rule = "ready is true when no check that ran found a blocking item. Each section's `blocks` says what in it blocks. "
                 + "A check in `skipped` did not run, so ready says nothing about it.",
            elapsedMs = started.ElapsedMilliseconds,
        }, skipped.Count > 0
            ? [$"{skipped.Count} check(s) did not run ({string.Join(", ", skipped.Select(s => s.Check))}), so `ready` does not cover them."]
            : null);
    }

    /// <summary>
    /// Model name to model folder, for every changed file that sits in one: AOT XML
    /// (<c>…/&lt;Model&gt;/Ax&lt;Kind&gt;/&lt;Name&gt;.xml</c>), a model descriptor
    /// (<c>…/&lt;Package&gt;/Descriptor/&lt;Model&gt;.xml</c>) and label resources
    /// (<c>…/&lt;Model&gt;/AxLabelFile/…</c>). A folder that is gone (a deleted model) is left out.
    /// </summary>
    internal static Dictionary<string, string> ModelFolders(string root, IEnumerable<string> files)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var seg = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            string[]? folder = null;
            var label = System.Array.FindIndex(seg, s => string.Equals(s, "AxLabelFile", StringComparison.OrdinalIgnoreCase));
            if (label >= 1)
                folder = seg[..label];
            else if (ChangeSetImpact.ParseAotPath(file) is { } aot)
                folder = aot.Kind == "Descriptor" ? [.. seg[..^2], aot.Model] : seg[..^2];
            if (folder is null || folder.Length == 0) continue;
            var path = Path.Combine([root, .. folder]);
            if (!Directory.Exists(path)) continue;
            found.TryAdd(folder[^1], path);
        }
        return found;
    }

    // ---- reading the sections' own answers ----

    private static JsonElement ToJson(object? data) => JsonSerializer.SerializeToElement(data, D365Json.Options);

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static JsonElement? Maybe(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? null : e;

    private static string? Str(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : null;

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray().Select(x => x.Clone()) : [];

    private static string Join(JsonElement e, string name) =>
        string.Join(", ", Array(e, name).Select(x => x.GetString()));
}
