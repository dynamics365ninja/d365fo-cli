using D365FO.Core;
using D365FO.Core.Analysis;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;
using System.Text.Json;

namespace D365FO.Cli.Commands.Lint;

/// <summary>
/// In-process Best-Practice gate. Corresponds to ROADMAP §7.1.
/// The categories and the query behind each are in <see cref="LintRules"/>, shared with the
/// MCP <c>lint</c> tool.
/// </summary>
public sealed class LintCommand : Command<LintCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--category <NAMES>")]
        [System.ComponentModel.Description("Comma/semicolon-separated subset of: table-no-index, ext-named-not-attributed, string-without-edt, today-usage, do-insert-update, doc-comment-missing, nested-select, insert-in-loop, tts-try-catch, empty-table-method, batch-no-cango, force-literals, public-instance-field, cache-lookup-mismatch, missing-delete-action, no-alternate-key, interface-method-no-body, table-no-declaration, entity-no-declaration, entity-no-query-declaration, entity-relation-not-written, staging-index-shape, entity-action-not-granted, jobject-add-anytype, suppress-unknown-label, label-is-text, operational-domain-property, subscriber-access-level-property, and the rule ids of the team rule packs loaded (see --list-rules).")]
        public string? Category { get; init; }

        [CommandOption("--all-models")]
        [System.ComponentModel.Description("Include platform/ISV models. By default only IsCustom models are linted.")]
        public bool AllModels { get; init; }

        [CommandOption("-m|--model <NAME>")]
        [System.ComponentModel.Description("Lint one model, custom or not. --all-models then does not apply.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Findings listed per category (0 = all, the default). Each section still counts every finding. SARIF output is never cut.")]
        public int Limit { get; init; }

        [CommandOption("--object <NAME>")]
        [System.ComponentModel.Description("Repeatable. Only findings on these objects (a method finding Class::method belongs to Class).")]
        public string[] Objects { get; init; } = Array.Empty<string>();

        [CommandOption("--changed")]
        [System.ComponentModel.Description("Only findings on objects of --model changed against HEAD or untracked, per git.")]
        public bool Changed { get; init; }

        [CommandOption("--format <FMT>")]
        [System.ComponentModel.Description("Output shape: default envelope (json|table|raw) or 'sarif' for SARIF 2.1.0 (CI-friendly).")]
        public string? Format { get; init; }

        [CommandOption("--baseline <PATH>")]
        [System.ComponentModel.Description("Report only the findings that are not in this baseline file (written by --write-baseline). A finding is matched by category, target and text, line numbers aside. SARIF output is filtered the same way.")]
        public string? Baseline { get; init; }

        [CommandOption("--write-baseline <PATH>")]
        [System.ComponentModel.Description("Write every finding of this run to a baseline file, for a later --baseline. With --baseline as well, the file is refreshed from this run and the answer still lists only the new findings.")]
        public string? WriteBaseline { get; init; }

        [CommandOption("--list-rules")]
        [System.ComponentModel.Description("List the built-in rules and the team rule pack rules (.d365fo/rules/*.json, D365FO_LINT_RULES_PATH) with their origin, and run none.")]
        public bool ListRules { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        // A pack that cannot be read is refused: skipped, its rules would read as clean.
        if (LintRulePacks.TryLoad(out var packs) is { } badPack) return RenderHelpers.Render(kind, badPack);

        if (settings.ListRules)
        {
            var runOnly = new[]
            {
                (settings.Category is not null, "--category"), (settings.AllModels, "--all-models"),
                (settings.Model is not null, "--model"), (settings.Limit != 0, "--limit"),
                (settings.Objects.Length > 0, "--object"), (settings.Changed, "--changed"), (settings.Format is not null, "--format"),
                (settings.Baseline is not null, "--baseline"), (settings.WriteBaseline is not null, "--write-baseline"),
            }.Where(o => o.Item1).Select(o => o.Item2).ToList();
            if (runOnly.Count > 0)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--list-rules lists the rules and runs none, so {string.Join(", ", runOnly)} has no meaning with it.",
                    "Drop --list-rules to run the rules, or drop the other options to list them."));
            }
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new { packs = packs.Files, rules = LintRules.Catalog(packs) }));
        }

        var repo = RepoFactory.Create();
        var run = LintRules.Resolve(settings.Category is null ? null : [settings.Category], out var unknown, packs);
        var onlyCustom = !settings.AllModels;

        // An unknown category used to run nothing and report zero findings for it.
        if (unknown.Count > 0) return RenderHelpers.Render(kind, LintRules.Unknown(unknown, packs));

        string? model = null;
        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            model = LintRules.FindModel(repo, settings.Model);
            if (model is null) return RenderHelpers.Render(kind, LintRules.UnknownModel(settings.Model));
            onlyCustom = false;
        }

        if (settings.Changed && model is null)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--changed needs --model: it reads the changed files of that model's folder."));
        }

        // A baseline that cannot be read is refused: read as empty, it would report every finding as new.
        FindingBaseline? baseline = null;
        if (!string.IsNullOrWhiteSpace(settings.Baseline))
        {
            var (loaded, error) = FindingBaseline.Load(settings.Baseline, BaselineTool);
            if (loaded is null)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--baseline cannot be used: {error}.",
                    $"Write one with `d365fo lint --write-baseline {settings.Baseline}` on the code as it is now."));
            }
            baseline = loaded;
        }

        var objects = settings.Objects.ToList();
        if (settings.Changed)
        {
            var (changed, error) = LintRules.ChangedObjects(repo, model!);
            if (changed is null)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.GitFailed,
                    $"--changed could not list the changed objects: {error}."));
            }
            if (changed.Count == 0)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Success(new
                {
                    onlyCustomModels = onlyCustom, model, categories = run, totalFindings = 0, sections = Array.Empty<object>(),
                }, new[] { $"No changed objects in {model}; nothing to lint." }));
            }
            objects.AddRange(changed);
        }

        var warnings = new List<string>();
        var hitsByCat = LintRules.Filter(LintRules.Run(repo, run, onlyCustom, warnings, model, packs), null, objects);

        string? written = null;
        if (!string.IsNullOrWhiteSpace(settings.WriteBaseline))
        {
            var current = FindingBaseline.Of(BaselineTool, hitsByCat.SelectMany(kv => kv.Value.Select(h => Describe(kv.Key, h))));
            try { current.Save(settings.WriteBaseline); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--write-baseline could not write {settings.WriteBaseline}: {ex.Message}"));
            }
            written = Path.GetFullPath(settings.WriteBaseline);
        }

        object? baselineInfo = null;
        if (baseline is not null)
        {
            var all = hitsByCat.SelectMany(kv => kv.Value.Select(h => (Category: kv.Key, Hit: h))).ToList();
            var (fresh, known) = baseline.Split(all, x => Describe(x.Category, x.Hit));
            var gone = baseline.Unmatched(all, x => Describe(x.Category, x.Hit));
            hitsByCat = run.ToDictionary(cat => cat,
                cat => (IReadOnlyList<LintHit>)fresh.Where(x => x.Category == cat).Select(x => x.Hit).ToList());
            baselineInfo = new { path = Path.GetFullPath(settings.Baseline!), known, notFound = gone, written };
            if (baseline.Findings.Count > 0 && known == 0)
                warnings.Add("No finding of this run is in the baseline. Check that it was written for the same models and categories.");
        }
        else if (written is not null)
        {
            baselineInfo = new { path = (string?)null, known = 0, notFound = 0, written };
        }

        // SARIF 2.1.0 short-circuits the normal envelope: tooling (e.g. GitHub Code Scanning,
        // VS Code SARIF viewer) expects a raw SARIF document on stdout.
        if (string.Equals(settings.Format, "sarif", StringComparison.OrdinalIgnoreCase))
        {
            var sarif = BuildSarif(hitsByCat, packs);
            Console.WriteLine(JsonSerializer.Serialize(sarif, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            }));
            // Stdout is the SARIF document, so what was not checked goes to stderr.
            foreach (var warning in warnings) Console.Error.WriteLine($"warning: {warning}");
            return hitsByCat.Values.Sum(l => l.Count) == 0 ? 0 : 0; // BP findings are not a build failure by default
        }

        var sections = new List<object>();
        int total = 0;
        foreach (var cat in run)
        {
            var hits = hitsByCat[cat];
            total += hits.Count;
            sections.Add(LintRules.Section(cat,
                hits.Select(h => new { target = h.TargetName, model = h.Model, detail = h.Detail }).ToList(),
                settings.Limit, packs.Find(cat), packs.OverrideOf(cat)));
        }

        var result = ToolResult<object>.Success(new
        {
            onlyCustomModels = onlyCustom,
            model,
            objects = objects.Count > 0 ? objects : null,
            categories = run,
            totalFindings = total,
            baseline = baselineInfo,
            sections,
        }, warnings.Count > 0 ? warnings : null);

        return RenderHelpers.Render(kind, result, _ =>
        {
            foreach (var s in run)
            {
                var count = hitsByCat[s].Count;
                var colour = count == 0 ? "green" : "yellow";
                AnsiConsole.MarkupLine($"[{colour}]{count}[/] [bold]{s}[/]");
            }
            foreach (var warning in warnings)
                AnsiConsole.MarkupLine($"[yellow]warning:[/] {Markup.Escape(warning)}");
        });
    }

    /// <summary>The <c>tool</c> a lint baseline file names.</summary>
    public const string BaselineTool = "lint";

    private static BaselineFinding Describe(string category, LintHit hit) => new(category, hit.TargetName, hit.Detail);

    private static object BuildSarif(Dictionary<string, IReadOnlyList<LintHit>> hitsByCat, LintRulePackSet packs)
    {
        var version = D365FO.Core.ProductVersion.Version;

        // A pack rule's SARIF rule names its pack, so a CI viewer tells a team rule from a built-in one.
        var rules = hitsByCat.Keys
            .Select(cat => LintRules.Meta.TryGetValue(cat, out var meta)
                ? (object)new
                {
                    id = cat,
                    name = meta.Name,
                    shortDescription = new { text = meta.Name },
                    fullDescription = new { text = meta.Help },
                    defaultConfiguration = new { level = LintRules.Level(cat, packs) },
                    properties = packs.OverrideOf(cat) is { } set ? new { severitySetIn = set.Pack } : null,
                    helpUri = "https://github.com/dsg-tech/d365fo-cli/blob/main/docs/ROADMAP.md#7-code-quality--best-practices",
                }
                : packs.Find(cat) is { } rule
                    ? new
                    {
                        id = cat,
                        name = cat,
                        shortDescription = new { text = rule.Message },
                        fullDescription = new { text = $"{rule.Message} {rule.Fix}" },
                        defaultConfiguration = new { level = rule.Severity },
                        properties = new { pack = rule.Pack },
                    }
                    : null)
            .Where(r => r is not null)
            .ToArray();

        var results = hitsByCat.SelectMany(kv => kv.Value.Select(h =>
        {
            var pack = packs.Find(kv.Key);
            var level = LintRules.Level(kv.Key, packs);
            return new
            {
                ruleId = kv.Key,
                level,
                message = new { text = $"{h.TargetName}: {h.Detail} (model: {h.Model})" },
                locations = new[]
                {
                    new
                    {
                        logicalLocations = new[]
                        {
                            new { name = h.TargetName, kind = "module" }
                        }
                    }
                },
                properties = pack is null ? null : new { pack = pack.Pack },
            };
        })).ToArray();

        return new Dictionary<string, object?>
        {
            ["$schema"] = "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "d365fo-cli-lint",
                            version,
                            informationUri = "https://github.com/dsg-tech/d365fo-cli",
                            rules,
                        }
                    },
                    results,
                }
            }
        };
    }
}
