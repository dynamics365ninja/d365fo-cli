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
        [System.ComponentModel.Description("Comma/semicolon-separated subset of: table-no-index, ext-named-not-attributed, string-without-edt, today-usage, do-insert-update, doc-comment-missing, nested-select, insert-in-loop, tts-try-catch, empty-table-method, batch-no-cango, force-literals, public-instance-field, cache-lookup-mismatch, missing-delete-action, no-alternate-key, interface-method-no-body, table-no-declaration, entity-no-declaration, entity-no-query-declaration, entity-relation-not-written, staging-index-shape, entity-action-not-granted, suppress-unknown-label.")]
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
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var run = LintRules.Resolve(settings.Category is null ? null : [settings.Category], out var unknown);
        var onlyCustom = !settings.AllModels;

        // An unknown category used to run nothing and report zero findings for it.
        if (unknown.Count > 0) return RenderHelpers.Render(kind, LintRules.Unknown(unknown));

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
        var hitsByCat = LintRules.Filter(LintRules.Run(repo, run, onlyCustom, warnings, model), null, objects);

        // SARIF 2.1.0 short-circuits the normal envelope: tooling (e.g. GitHub Code Scanning,
        // VS Code SARIF viewer) expects a raw SARIF document on stdout.
        if (string.Equals(settings.Format, "sarif", StringComparison.OrdinalIgnoreCase))
        {
            var sarif = BuildSarif(hitsByCat);
            Console.WriteLine(JsonSerializer.Serialize(sarif, new JsonSerializerOptions { WriteIndented = true }));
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
                settings.Limit));
        }

        var result = ToolResult<object>.Success(new
        {
            onlyCustomModels = onlyCustom,
            model,
            objects = objects.Count > 0 ? objects : null,
            categories = run,
            totalFindings = total,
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

    private static readonly Dictionary<string, (string Level, string Name, string Help)> RuleMeta = new()
    {
        ["table-no-index"] = ("warning", "TableWithoutIndex",
            "Tables should have at least one cluster/alternate index for predictable query plans."),
        ["ext-named-not-attributed"] = ("error", "ExtensionClassMissingAttribute",
            "Classes named '*_Extension' must carry [ExtensionOf(...)] or CoC / event-handler attributes."),
        ["string-without-edt"] = ("warning", "StringFieldWithoutEdt",
            "String fields should use an Extended Data Type so they inherit length/label/help centrally."),
        ["today-usage"] = ("warning", "BPUpgradeCodeToday",
            "today() ignores the user time-zone. Use DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone())."),
        ["do-insert-update"] = ("error", "DoInsertOrUpdateBypass",
            "doInsert()/doUpdate()/doDelete() bypass overridden table methods and framework validation. Reserved for data-fix/migration scripts."),
        ["doc-comment-missing"] = ("note", "BPXmlDocNoDocumentationComments",
            "Public/protected methods should carry a meaningful /// <summary> XML doc comment."),
        ["nested-select"] = ("warning", "NestedSelectStatement",
            "Methods containing two or more 'while select' loops may indicate a nested query that should be replaced with a joined query."),
        ["insert-in-loop"] = ("warning", "InsertInLoop",
            ".insert() called inside a loop can cause excessive database round-trips. Use RecordInsertList/set-based operations instead."),
        ["tts-try-catch"] = ("error", "TryCatchInsideTts",
            "try/catch inside a ttsbegin/ttscommit block can silently swallow transaction errors. Handle exceptions outside the transaction scope."),
        ["empty-table-method"] = ("note", "EmptyTableMethodOverride",
            "Table method override has an empty body. Either implement the override or remove it to avoid confusion."),
        ["batch-no-cango"] = ("warning", "RunBaseBatchMissingCanGoBatch",
            "Classes extending RunBaseBatch should override canGoBatch() to return true to enable batch scheduling."),
        ["force-literals"] = ("warning", "ForceLiteralsUsage",
            "forceLiterals bypasses query parameter safety and can cause SQL injection risks. Use forcePlaceholders instead."),
        ["public-instance-field"] = ("note", "PublicInstanceField",
            "Public instance fields violate encapsulation. Use private/protected fields with accessor methods."),
        ["cache-lookup-mismatch"] = ("note", "CacheLookupSet",
            "CacheLookup does not fit the table's TableGroup (EntireTable on a table that is written often). Use Found, or NotInTTS for transaction tables."),
        ["missing-delete-action"] = ("warning", "MissingDeleteAction",
            "Table relation without a delete action may leave orphaned records. Add a delete action (Cascade/Restricted/Cascade+Restricted)."),
        ["no-alternate-key"] = ("note", "UniqueIndexWithoutAlternateKey",
            "Table has a unique index but no AlternateKey index. AlternateKey enables the framework to use the index as a surrogate key."),
        ["interface-method-no-body"] = ("error", "InterfaceMethodWithoutBody",
            "An X++ interface method needs an empty body ({ }), not a semicolon. xppc stops with \"'{' expected\"."),
        ["entity-no-declaration"] = ("error", "DataEntityWithoutDeclaration",
            "A data entity without <Declaration> builds and reads, but never writes a row. DMF reports \"Error(s) occurred while writing entity record\"."),
        ["table-no-declaration"] = ("warning", "TableWithoutDeclaration",
            "A table (not a staging table) without <Declaration> builds and syncs, but its methods misbehave at run time: a form cannot save it, an entity over it cannot insert."),
        ["entity-no-query-declaration"] = ("warning", "DataEntityQueryWithoutDeclaration",
            "A data entity whose ViewMetadata has no classDeclaration ([Query] public class Metadata extends QueryRun). Visual Studio writes it on every entity."),
        ["entity-relation-not-written"] = ("warning", "DataEntityDynamicRelationNotWritten",
            "A joined data source with UseRelations=Yes and no <Relations> is left out of the generated persister, so imports silently skip it."),
        ["staging-index-shape"] = ("warning", "StagingIndexWithoutExecution",
            "A DMF staging table needs an index that starts with DefinitionGroup, ExecutionId, or imports collide on \"The record already exists\"."),
        ["entity-action-not-granted"] = ("warning", "DataEntityActionWithoutInvokeGrant",
            "An entity OData action needs an Invoke grant (AxSecurityDataEntityMethodPermission) in a privilege. The entity grant does not cover it, and the call fails at run time with a permission error."),
        ["suppress-unknown-label"] = ("warning", "MethodSuppressesUnknownLabels",
            "A method-level SuppressBPWarning('BPErrorUnknownLabel') or ('BPUnusedStrFmtArgument') hides every unknown label of the method. Reported when the method also uses a label that does not resolve or one of its own label file. Create the label, or suppress only the other package's label in the model's best practice suppressions."),
    };

    private static object BuildSarif(Dictionary<string, IReadOnlyList<LintHit>> hitsByCat)
    {
        var version = D365FO.Core.ProductVersion.Version;

        var rules = hitsByCat.Keys
            .Where(RuleMeta.ContainsKey)
            .Select(cat =>
            {
                var (level, name, help) = RuleMeta[cat];
                return new
                {
                    id = cat,
                    name,
                    shortDescription = new { text = name },
                    fullDescription = new { text = help },
                    defaultConfiguration = new { level },
                    helpUri = "https://github.com/dsg-tech/d365fo-cli/blob/main/docs/ROADMAP.md#7-code-quality--best-practices",
                };
            })
            .ToArray();

        var results = hitsByCat.SelectMany(kv => kv.Value.Select(h =>
        {
            var level = RuleMeta.TryGetValue(kv.Key, out var meta) ? meta.Level : "warning";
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
