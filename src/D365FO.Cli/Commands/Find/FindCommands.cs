using D365FO.Core;
using D365FO.Core.Analysis;
using Spectre.Console.Cli;
using D365FO.Cli.Commands.Get;
using D365FO.Core.Bridge;
using D365FO.Core.Index;

namespace D365FO.Cli.Commands.Find;

public sealed class FindCocCommand : Command<FindCocCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<TARGET>")]
        [System.ComponentModel.Description("ClassName or ClassName::methodName")]
        public string Target { get; init; } = "";

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Row cap (default 100, 0 = all). A cut answer carries total and truncated.")]
        public int Limit { get; init; } = D365FO.Mcp.ToolHandlers.DefaultListLimit;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Target))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "BAD_INPUT", "Target is required.", "Pass ClassName or ClassName::method."));
        }
        var parts = settings.Target.Split("::", 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0]))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "BAD_INPUT", "Target must contain a class name.", "Example: CustTable::validateWrite"));
        }
        var cls = parts[0];
        var method = parts.Length > 1 ? parts[1] : null;

        // Shared with MCP extension_info mode=coc, so both cap the list alike.
        return RenderHelpers.Render(kind, new D365FO.Mcp.ToolHandlers(RepoFactory.Create()).FindCoc(cls, method, settings.Limit));
    }
}

public sealed class FindRelationsCommand : Command<FindRelationsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<TABLE>")]
        public string Table { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var items = repo.GetTableRelations(settings.Table);
        return RenderHelpers.Render(kind,
            ToolResult<object>.Success(new { count = items.Count, items }));
    }
}

public sealed class FindUsagesCommand : Command<FindUsagesCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<SYMBOL>")]
        public string Symbol { get; init; } = "";

        [CommandOption("-l|--limit <N>")]
        public int Limit { get; init; } = 100;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Symbol))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT", "Symbol required."));
        var repo = RepoFactory.Create();
        var items = repo.FindUsages(settings.Symbol, settings.Limit)
            .Select(t => new { kind = t.Kind, name = t.Name, model = t.Model })
            .ToList();
        return RenderHelpers.Render(kind,
            ToolResult<object>.Success(new { count = items.Count, items }));
    }
}

/// <summary>
/// "Which menu items open form X": Display, Action and Output menu items whose Object is
/// exactly the given name, with kind, object type, label and model. The inverse of
/// <c>get menu-item</c>.
/// </summary>
public sealed class FindMenuItemsCommand : Command<FindMenuItemsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<OBJECT>")]
        [System.ComponentModel.Description("The form, class or report the menu items open (exact name, case-insensitive), e.g. CustTable.")]
        public string Object { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind, MenuItemLookup.ForObject(RepoFactory.Create(), settings.Object));
    }
}

/// <summary>
/// Field-level lookup: "which tables contain field/EDT X". Exact match against
/// TableFields.Name / TableFields.EdtName — NOT a relation or FK lookup, and
/// NOT a source-code grep. Use this instead of `find refs --kind table` or
/// `find relations` when the question is about a table's own field list.
/// </summary>
public sealed class FindFieldsCommand : Command<FindFieldsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Field name or EDT name to match exactly (e.g. CustAccount).")]
        public string Name { get; init; } = "";

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Restrict to a single model.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        public int Limit { get; init; } = 200;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT", "Name required."));
        var repo = RepoFactory.Create();
        if (!ModelFilter.TryResolve(repo, settings.Model, out var model, out var badModel))
            return RenderHelpers.Render(kind, badModel!);
        var items = repo.FindTablesByField(settings.Name, model, settings.Limit);
        return RenderHelpers.Render(kind,
            ToolResult<object>.Success(new { count = items.Count, items }));
    }
}

public sealed class FindExtensionsCommand : Command<FindExtensionsCommand.Settings>
{
    public sealed class Settings : D365PathOutputSettings
    {
        [CommandArgument(0, "<TARGET>")]
        [System.ComponentModel.Description("Target artifact name (e.g. CustTable, SalesTable).")]
        public string Target { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Filter (case ignored): Table/Form/Edt/Enum/View/Map/Menu/Query/DataEntityView/MenuItemDisplay/MenuItemAction/MenuItemOutput/WorkflowTemplate/WorkflowApproval/WorkflowTask")]
        public string? Kind { get; init; }

    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Target))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT", "Target required."));
        var repo = RepoFactory.Create();

        var items = repo.FindExtensions(settings.Target, settings.Kind);
        return RenderHelpers.Render(kind,
            ToolResult<object>.Success(new { count = items.Count, items }));
    }
}

public sealed class FindHandlersCommand : Command<FindHandlersCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<OBJECT>")]
        [System.ComponentModel.Description("Source object (form/table/class) whose events you want to list handlers for.")]
        public string Object { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Filter: Form/FormDataSource/FormDataField/FormControl/Table/Delegate/Method (Method: PreHandlerFor and PostHandlerFor, event type Pre or Post)")]
        public string? Kind { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Row cap (default 100, 0 = all). A cut answer carries total and truncated.")]
        public int Limit { get; init; } = D365FO.Mcp.ToolHandlers.DefaultListLimit;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Object))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT", "Object required."));
        return RenderHelpers.Render(kind, new D365FO.Mcp.ToolHandlers(RepoFactory.Create())
            .FindEventSubscribers(settings.Object, settings.Kind, settings.Limit));
    }
}

/// <summary>
/// Regex-based reverse-reference scanner. Walks every indexed X++ source
/// (Classes / Tables / Forms) and greps each method body for the given
/// symbol. Intended as a stopgap until the bridge-backed findReferences
/// is wired up against Microsoft's compiler API.
/// </summary>
public sealed class FindRefsCommand : Command<FindRefsCommand.Settings>
{
    public sealed class Settings : D365PathOutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Symbol to search for (class / table / EDT / enum / label). With --xref, qualify a method, field, enum value, index or field group as \"Owner.member\" (e.g. SalesTable.initFromSalesQuotationTable, NoYes::Yes), a form data source method as \"Form.DataSource.method\", or pass an AOT path to scope the where-used to its declaring type; a bare member name matches that name on every type. A label reference (\"@WAX2194\" or \"@LabelFile:LabelId\") returns that label's where-used: X++ code in `items`, and the metadata properties that hold it (Label, HelpText, a control's Text, …) in `properties`.")]
        public string Name { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Text scan: restrict to one artifact kind — class | table | form | dataentity | view | map. With --xref: restrict to one reference kind — Call | Type | Implements | Extends | TestCall | Property | Attribute | TestHelperCall | Tag | Override (the CrossReferenceKind names MethodCall, TypeReference, … also work).")]
        public string? Kind { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Restrict the text scan to a single model (not the package folder: Foundation, not ApplicationSuite). Not supported with --xref.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most objects returned (default 200); with --lines, most methods (xref: references). In the text scan 0 = all and custom models come first; --xref and --structural read 0 as 200. A cut answer says truncated: true.")]
        public int Limit { get; init; } = 200;

        [CommandOption("--lines <N>")]
        [System.ComponentModel.Description("Default 0: one row per referencing object, with its matching methods (xref: members and reference kinds). N > 0: one row per method with up to N sample lines and the source path (xref: one row per reference with line/column) — several times the tokens.")]
        public int Lines { get; init; }

        [CommandOption("--all-models")]
        [System.ComponentModel.Description("Text scan without --model: also scan every model that has no source index and is not custom, from disk (minutes on a full installation). By default those are left out and counted in `coverage.notSearched`.")]
        public bool AllModels { get; init; }

        [CommandOption("--structural")]
        [System.ComponentModel.Description("Where the object is referenced in metadata, from the index with no build: form, query and data entity data sources, table relations (table extensions too), field EDTs and enums, EDT and class extends, menu item objects, privilege entry points and grants, extensions, CoC, event handlers, services, reports. --kind filters the referencing kind (Form, Query, MenuItem, Security…), --model the referencing model. Not with --xref, --lines or --all-models. `find where-used` is the same.")]
        public bool Structural { get; init; }

        [CommandOption("--xref")]
        [System.ComponentModel.Description("Answer from DYNAMICSXREFDB — compiler-resolved and complete, unlike the text scan. Queried directly (D365FO_XREF_CONNECTIONSTRING, default local SQL with integrated auth); the metadata bridge is the fallback when D365FO_BRIDGE_ENABLED=1. Fails XREF_UNAVAILABLE rather than falling back to the text scan, and says so when the database has no rows for the symbol's module (`d365fo build --model <Model> --xref` fills it).")]
        public bool Xref { get; init; }

        [CommandOption("--repair-localdb")]
        [System.ComponentModel.Description("With --xref: when the LocalDB instance fails to start (\"SQL Server process failed to start\"), run `SqlLocalDB stop` and `SqlLocalDB start` on it and ask once more. The answer then carries recovered: true and recoveryMs. Off by default because it stops the instance for every other tool that uses it. D365FO_XREF_LOCALDB_RECOVER=1 turns it on for every xref query, MCP included.")]
        public bool RepairLocalDb { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT", "Name required."));

        if (settings.Lines < 0)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--lines must be 0 or more."));

        if (settings.RepairLocalDb && (!settings.Xref || settings.Structural))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--repair-localdb only applies to --xref: the text scan and --structural do not connect to a database.",
                "Add --xref, or drop --repair-localdb."));

        if (settings.Structural)
            return RenderHelpers.Render(kind, new D365FO.Mcp.ToolHandlers(RepoFactory.Create()).FindReferences(
                settings.Name, settings.Kind, settings.Model, settings.Limit, settings.Lines,
                xref: settings.Xref, allModels: settings.AllModels, structural: true));

        // The compiler's xref — fast, precise, and complete. Asked for by name, so
        // it answers or fails: the text scan is a different, less complete answer
        // and must not stand in for it unannounced.
        if (settings.Xref)
        {
            if (settings.AllModels)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--all-models cannot be combined with --xref: the xref query is not scoped by model.",
                    "Drop --all-models (the xref answer already covers every module), or drop --xref for the text scan."));
            return RenderHelpers.Render(kind, D365FO.Core.Xref.XrefReferences.Find(
                settings.Name, settings.Kind, settings.Model, settings.Limit, settings.Lines,
                ownerOf: symbol => XrefCoverage.OwnerOf(symbol, RepoFactory.Create()),
                repairLocalDb: settings.RepairLocalDb));
        }

        // Regex scan over indexed X++ source — shared with the unified
        // `find_references` MCP tool (D365FO.Mcp.ToolHandlers.FindReferences).
        // Wrapped so an unexpected disk/index error surfaces as a clear
        // ToolResult.Fail instead of an unhandled exception (issue #101).
        try
        {
            var repo = RepoFactory.Create();
            var result = new D365FO.Mcp.ToolHandlers(repo)
                .FindReferences(settings.Name, settings.Kind, settings.Model, settings.Limit, settings.Lines,
                    allModels: settings.AllModels);
            return RenderHelpers.Render(kind, result);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "SCAN_FAILED",
                $"find refs failed: {ex.Message}",
                "Try narrowing --kind/--model, or run `d365fo doctor --output json` to confirm the index is healthy."));
        }
    }
}

/// <summary>
/// <c>find where-used &lt;NAME&gt;</c>: the structural where-used of #249 item 8 under the name an agent
/// guesses first. Same answer as <c>find refs --structural</c> and MCP <c>find_references</c> with
/// <c>structural=true</c>.
/// </summary>
public sealed class FindWhereUsedCommand : Command<FindWhereUsedCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("The referenced object: table, EDT, enum, class, form, query, menu item, privilege, duty, service.")]
        public string Name { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Keep only referencing objects of this kind, or whose kind starts with it: Form, Query, Table, Edt, MenuItem, Security, Class, TableExtension, …")]
        public string? Kind { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Keep only referencing objects declared in this model.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Most references listed (default 200). The byVia/byKind counts are always complete.")]
        public int Limit { get; init; } = 200;
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        RenderHelpers.Render(OutputMode.Resolve(settings.Output),
            D365FO.Core.Index.StructuralWhereUsed.Run(RepoFactory.Create(), settings.Name, settings.Kind, settings.Model, settings.Limit));
}

/// <summary>
/// Pattern analyser for indexed AOT forms. Surfaces real reference forms so
/// the agent can ground "what pattern fits this table?" without guessing.
/// Three modes:
///   --pattern &lt;P&gt;        list all forms whose Microsoft pattern starts with P
///   --table &lt;T&gt;          list all forms whose primary datasource is T
///   --similar-to &lt;Form&gt;  resolve the reference form's pattern/table and list peers
///   (no flags)            histogram of patterns across the index
/// </summary>
public sealed class FindFormPatternsCommand : Command<FindFormPatternsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--pattern <PATTERN>")]
        [System.ComponentModel.Description("Filter by Microsoft form pattern (SimpleList, DetailsMaster, ListPage, ...). Prefix match.")]
        public string? Pattern { get; init; }

        [CommandOption("--table <TABLE>")]
        [System.ComponentModel.Description("Filter forms whose datasources include this table.")]
        public string? Table { get; init; }

        [CommandOption("--similar-to <FORM>")]
        [System.ComponentModel.Description("Find forms similar to a reference form (same pattern + same primary table).")]
        public string? SimilarTo { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Restrict to a single model.")]
        public string? Model { get; init; }

        [CommandOption("-l|--limit <N>")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        try
        {
            var repo = RepoFactory.Create();
            if (!ModelFilter.TryResolve(repo, settings.Model, out var model, out var badModel))
                return RenderHelpers.Render(kind, badModel!);
            var result = FormPatternMiner.Analyze(
                repo, settings.Pattern, settings.Table,
                settings.SimilarTo, model, settings.Limit);
            return RenderHelpers.Render(kind, ToolResult<object>.Success(result));
        }
        catch (FormPatternMiner.ReferenceNotFoundException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "FORM_NOT_FOUND", ex.Message,
                "Run `d365fo index extract` (or refresh) and retry, or check the spelling with `d365fo search form`."));
        }
    }
}

public sealed class FindRelatedCommand : Command<FindRelatedCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<RELATION>")]
        [System.ComponentModel.Description("name-search|refs|table-relations|coc|security|extensions|handlers|table-methods|table-indexes|table-delete-actions")]
        public string Relation { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Optional kind filter or security object type.")]
        public string? Kind { get; init; }

        [CommandOption("--method <NAME>")]
        [System.ComponentModel.Description("Method filter for relation=coc.")]
        public string? Method { get; init; }

        [CommandOption("-l|--limit <N>")]
        public int Limit { get; init; } = 100;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var output = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Relation) || string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(output, ToolResult<object>.Fail("BAD_INPUT", "Relation and name are required."));

        var repo = RepoFactory.Create();
        return RenderHelpers.NormalizeKind(settings.Relation) switch
        {
            "namesearch" or "name-search" => RenderUsages(output, repo, settings.Name, settings.Limit),
            "refs" or "references" => RenderRefs(output, repo, settings.Name, settings.Kind, settings.Limit),
            "tablerelations" or "relations" => RenderItems(output, repo.GetTableRelations(settings.Name), settings.Limit),
            "coc" => RenderItems(output, repo.FindCocExtensions(settings.Name, settings.Method), settings.Limit),
            "security" => RenderHelpers.Render(output, ToolResult<object>.Success(repo.GetSecurityCoverage(
                settings.Name,
                string.IsNullOrWhiteSpace(settings.Kind) ? "Menuitem" : settings.Kind))),
            "extensions" => RenderItems(output, repo.FindExtensions(settings.Name, settings.Kind), settings.Limit),
            "handlers" or "eventhandlers" => RenderItems(output, repo.FindEventSubscribers(settings.Name, settings.Kind), settings.Limit),
            "tablemethods" => RenderItems(output, repo.GetTableMethods(settings.Name), settings.Limit),
            "tableindexes" => RenderItems(output, repo.GetTableIndexes(settings.Name), settings.Limit),
            "tabledeleteactions" => RenderItems(output, repo.GetTableDeleteActions(settings.Name), settings.Limit),
            _ => RenderHelpers.Render(output, ToolResult<object>.Fail(
                "BAD_INPUT",
                $"Unsupported relation '{settings.Relation}'.",
                "Use name-search, refs, table-relations, coc, security, extensions, handlers, table-methods, table-indexes, or table-delete-actions.")),
        };
    }

    private static int RenderUsages(OutputMode.Kind output, D365FO.Core.Index.MetadataRepository repo, string name, int limit)
    {
        var items = repo.FindUsages(name, limit)
            .Select(t => new { kind = t.Kind, name = t.Name, model = t.Model })
            .ToList();
        return RenderHelpers.Render(output, ToolResult<object>.Success(new { count = items.Count, items }));
    }

    private static int RenderRefs(OutputMode.Kind output, D365FO.Core.Index.MetadataRepository repo, string name, string? kind, int limit) =>
        // Shared with `find refs` and the MCP find_references tool, so all three answer alike
        // (names-only rows, plus the scope/coverage/hint of the text scan).
        RenderHelpers.Render(output, new D365FO.Mcp.ToolHandlers(repo).FindReferences(name, kind, model: null, limit));

    // --limit was accepted and then dropped for every relation but name-search and refs.
    private static int RenderItems<T>(OutputMode.Kind output, IReadOnlyList<T> items, int limit)
        => RenderHelpers.Render(output, ToolResult<object>.Success(
            D365FO.Mcp.ToolHandlers.CappedList(items, limit, "Raise --limit (0 = all) to see them.")));
}

/// <summary>Find all RunBaseBatch / SysOperationServiceController subclasses in the index.</summary>
public sealed class FindBatchJobsCommand : Command<FindBatchJobsCommand.Settings>
{
    public sealed class Settings : D365PathOutputSettings
    {
        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Restrict to a single model.")]
        public string? Model { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        if (!ModelFilter.TryResolve(repo, settings.Model, out var model, out var badModel))
            return RenderHelpers.Render(kind, badModel!);
        var jobs = repo.FindBatchJobs(model);
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new { count = jobs.Count, items = jobs }));
    }
}

/// <summary>
/// <c>d365fo find object &lt;NAME&gt;</c>, also run by a bare <c>d365fo find &lt;NAME&gt;</c>: the kind,
/// model and file of every indexed object with that exact name.
/// </summary>
public sealed class FindObjectCommand : Command<FindObjectCommand.Settings>
{
    public sealed class Settings : D365PathOutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Exact object name (case ignored). An extension matches by its own name, such as CustTable.MyModel.")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind,
            ObjectLocator.Find(RepoFactory.Create(), settings.Name, D365FoSettings.FromEnvironment().ModelRoots));
    }
}
