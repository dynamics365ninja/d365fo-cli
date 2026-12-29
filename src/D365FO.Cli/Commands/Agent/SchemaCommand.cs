using D365FO.Core;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Agent;

public sealed class SchemaCommand : Command<SchemaCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--full")]
        [System.ComponentModel.Description("Emit every CLI command. Default emits the compact agent-first surface.")]
        public bool Full { get; init; }

        [CommandOption("-o|--output <FORMAT>")]
        [System.ComponentModel.Description("Accepted like on every other command; schema output is always JSON.")]
        public string? Output { get; init; }
    }

    /// <summary>
    /// One entry of the published manifest. Internal rather than private because
    /// <c>CliMcpParityTests</c> reads the table directly: the manifest is the only
    /// declared map between the two surfaces, and a map nothing checks is how the
    /// CLI came to register commands the manifest never mentioned and to claim MCP
    /// routes that no tool dispatched.
    /// </summary>
    internal sealed record CommandSpec(
        string Command,
        string Description,
        string[] Args,
        string[] Options,
        string[] McpTool,
        bool Preferred = false);

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var commands = Commands();
        var selected = settings.Full ? commands : commands.Where(c => c.Preferred).ToArray();

        var payload = new
        {
            name = "d365fo",
            version = ProductVersion.Version,
            defaultOutput = "json when stdout/stderr are redirected; table in an interactive TTY",
            envelope = new
            {
                ok = "bool",
                data = "T",
                error = new { code = "string", message = "string", hint = "string?" },
            },
            guidance = new[]
            {
                "Prefer CLI commands over MCP when a shell is available; command text is cheaper than MCP tool schemas over multi-turn work.",
                "Use compact commands first: search any, search batch, get object, find related, read class/table/form.",
                "Use dedicated commands when you need a narrower command or a bridge-backed live read.",
                "Generated AOT XML is written to files; stdout returns a JSON summary to avoid loading large XML into the prompt.",
            },
            workflows = Workflows(),
            commands = selected,
            fullManifestHint = settings.Full ? null : "Run `d365fo schema --full` only when you need the complete command catalog.",
        };

        Console.Out.WriteLine(D365Json.Serialize(ToolResult<object>.Success(payload), indented: true));
        return 0;
    }

    private static object[] Workflows() =>
    [
        new
        {
            name = "discover object",
            commands = new[]
            {
                "d365fo search any <name> --output json",
                "d365fo get object <kind> <name> --output json",
                "d365fo find related name-search <name> --output json",
            },
        },
        new
        {
            name = "author extension",
            commands = new[]
            {
                "d365fo suggest extension <target> --output json",
                "d365fo find related extensions <target> --output json",
                "d365fo generate extension <kind> <target> --suffix <suffix> --out <path> --output json",
            },
        },
        new
        {
            name = "safe table/form scaffolding",
            commands = new[]
            {
                "d365fo search batch <new-name> <primary-table> --output json",
                "d365fo get object table <primary-table> --output json",
                "d365fo find form-patterns --table <primary-table> --output json",
                "d365fo generate form <name> --pattern <pattern> --table <primary-table> --out <path> --output json",
            },
        },
        new
        {
            name = "security trace",
            commands = new[]
            {
                "d365fo security <name> --output json",
                "d365fo security coverage <menu-item> --type MenuItemDisplay --output json",
                "d365fo security role <role> --output json",
                "d365fo security duty <duty> --output json",
                "d365fo security privilege <privilege> --output json",
            },
        },
    ];

    // The `mcpTool` field names the unified MCP tool (and discriminator) the
    // CLI command maps to, so an agent reading the manifest can translate
    // between the shell surface and the MCP surface. CLI-only commands carry [].
    internal static CommandSpec[] Commands() =>
    [
        C("search any", "Scope-agnostic search across every indexed kind. Bare `search <QUERY>` runs this; methods are found with --kind method (`search method <QUERY>`).", ["<QUERY>"], ["--kind", "--limit", "--output"], ["search (type=any)"], true),
        C("search batch", "Run several scope-agnostic searches in one process.", ["<QUERY>..."], ["--limit", "--output"], ["search (queries[])"], true),
        C("get object", "Generic get by kind/name; --design for forms, --merged for menus.", ["<KIND>", "<NAME>"], ["--design", "--merged", "--output", "--resolve-labels"], ["get_object_info"], true),
        C("get batch", "Fetch up to 10 objects; --design enriches forms, --merged enriches menus.", ["<SPEC>..."], ["--design", "--merged", "--output"], ["batch_get_info"], true),
        C("prepare change", "Single-round change context + grounding token.", ["<OBJECT>"], ["--method", "--goal", "--output"], ["prepare (mode=change)"], true),
        C("prepare create", "Single-round new-object context + grounding token.", ["<NAME>"], ["--type", "--field", "--goal", "--output"], ["prepare (mode=create)"], true),
        C("prepare test", "Single-round SysTest context: methods worth covering, existing coverage, TestEssentials check, scaffold call, red-first cycle + grounding token.", ["<CLASS>"], ["--method", "--goal", "--model", "--output"], ["prepare (mode=test)"], true),
        C("validate xpp", "Offline X++/XML best-practice validator.", ["[FILE]"], ["--file", "--code-type", "--context", "--output"], ["validate (mode=xpp)"], true),
        C("validate references", "Verify every identifier in X++ code against the index.", ["[FILE]"], ["--file", "--context", "--output"], ["validate (mode=references)"], true),
        C("form-pattern validate", "Structural form-pattern validator (FP001-FP011) over AxForm XML.", ["[FILE]"], ["--output"], ["object_patterns (domain=form, action=validate)"], true),
        C("form-pattern spec", "Form pattern spec catalog (structure tree, versions, when-to-use).", ["[NAME]"], ["--output"], ["object_patterns (domain=form, action=spec)"], true),
        C("form-pattern analyze", "Analyse indexed forms by pattern / primary table / similarity.", [], ["--pattern", "--table", "--similar-to", "--output"], ["object_patterns (domain=form, action=analyze)"], true),
        C("find related", "Generic relation lookup by relation/name.", ["<RELATION>", "<NAME>"], ["--kind", "--method", "--limit", "--output"], ["search (type=any)"], true),
        C("read class", "Read X++ source embedded in an AxClass.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=class)"], true),
        C("read table", "Read X++ source embedded in an AxTable.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=table)"], true),
        C("read form", "Read X++ source embedded in an AxForm.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=form)"], true),
        C("read view", "Read X++ source embedded in an AxView: its computed-column methods.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=view)"], true),
        C("read query", "Read X++ source embedded in an AxQuery.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=query)"], true),
        C("read entity", "Read X++ source embedded in a data entity.", ["<NAME>"], ["--method", "--declaration", "--lines", "--around", "--output"], ["get_method (objectType=entity)"], true),
        C("get method", "One method's source, owner kind (class/table/form/view/query/entity) found from the index. `<OWNER>.<METHOD>` works as one token.", ["<OWNER>", "[METHOD]"], ["--kind", "--lines", "--around", "--output"], ["get_method"], true),
        C("suggest edt", "Suggest EDTs for a field name.", ["<FIELDNAME>"], ["--limit", "--output"], ["suggest_edt"], true),
        C("suggest extension", "Recommend CoC/event-handler/AOT-extension strategy.", ["<TARGET>"], ["--kind", "--output"], ["extension_info (mode=strategy)"], true),
        C("validate name", "Check object name against naming conventions.", ["<KIND>", "<NAME>"], ["--prefix", "--output"], ["validate_object_naming"], true),
        C("stats", "Aggregate counters over the index.", [], ["--top", "--output"], ["stats"], true),
        C("lint", "In-process best-practice gate over the index.", [], ["--category", "--all-models", "--model", "--limit", "--object", "--changed", "--format", "--list-rules", "--output"], ["lint"], true),
        C("schema", "Emit this JSON command manifest.", [], ["--full", "--output"], [], true),
        C("agent-prompt", "Emit the CLI-first LLM system prompt.", [], ["--out"], [], true),

        // Unified parity branches (mirror the consolidated MCP tools).
        C("security role", "Security role: duties + privileges.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=role)"], true),
        C("security duty", "Security duty: privileges.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=duty)"], true),
        C("security privilege", "Security privilege: entry points.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=privilege)"], true),
        C("security coverage", "Role→Duty→Privilege routes that grant access to an object. With --model or --changed: the menu items, data entities and service operations no role reaches, and the missing link.", ["[OBJECT]"], ["--type", "--model", "--changed", "--base", "--repo", "--limit", "--output"], ["security_info (mode=coverage)"], true),
        C("security any", "Any security name: a role, duty or privilege, else the coverage of the object it names. Bare `security <NAME>` runs this.", ["<NAME>"], ["--output"], ["security_info (mode=any)"], true),
        C("labels search", "Search label keys/values; FTS5 is preferred automatically.", ["<QUERY>"], ["--lang", "--limit", "--fts", "--raw-text", "--output"], ["labels (action=search/fts)"], true),
        C("labels resolve", "Resolve @SYS12345-style label tokens across languages; several tokens give one result each.", ["<TOKEN>..."], ["--lang", "--raw-text", "--output"], ["labels (action=resolve)"], true),
        C("labels info", "Fetch one label entry by (file, language, key).", ["<FILE_OR_KEY>", "[KEY]"], ["--lang", "--raw-text", "--output"], ["labels (action=info)"], true),
        C("labels audit", "Audit a model's labels: used but defined nowhere, missing in some of their file's languages, used by nothing, the same text under two keys.", [], ["--model", "--path", "--check", "--all-models", "--limit", "--base", "--output"], ["labels (action=audit)"]),
        C("labels prune", "Remove the keys of a model's label files that no indexed model uses. A dry run unless --apply; every removed entry is journaled for undo.", [], ["--model", "--path", "--unused", "--label-file", "--dry-run", "--apply", "--limit", "--output"], ["labels (action=prune)"]),
        C("labels export", "Write a model's label texts to a CSV (File,Key,Comment, a column per language) or an XLIFF 1.2 file (one source and one target language) for translation.", [], ["--model", "--path", "--out", "--format", "--label-file", "--lang", "--source-lang", "--target-lang", "--untranslated-only", "--force", "--output"], []),
        C("labels import", "Read translated texts from a CSV or XLIFF 1.2 file into the model's existing label files. A different current text is a conflict unless --overwrite; every write is journaled.", [], ["--model", "--path", "--in", "--format", "--label-file", "--lang", "--overwrite", "--dry-run", "--limit", "--output"], []),
        C("labels create", "Create or update a label entry.", ["<KEY>", "<VALUE>"], ["--file", "--overwrite", "--output"], ["labels (action=create)"], true),
        C("labels update", "Correct the text of a label that already exists — never creates, so a mistyped key is refused rather than added.", ["<KEY>", "<VALUE>"], ["--file", "--install-to", "--lang", "--label-file", "--output"], ["labels (action=update)"], true),
        C("labels rename", "Rename a label key.", ["<OLD>", "<NEW>"], ["--file", "--overwrite", "--output"], ["labels (action=rename)"], true),
        C("labels delete", "Delete a label key and its comment; refused while the model references it.", ["<KEY>"], ["--file", "--install-to", "--lang", "--label-file", "--dry-run", "--force", "--allow-extension-label-file", "--output"], ["labels (action=delete)"], true),
        C("undo", "Revert the last N modification-journal entries (create removed, update/delete restored to their exact pre-image).", [], ["--steps", "--dry-run", "--db", "--output"], ["undo_last_modification"], true),
        C("journal list", "Inspect the modification-journal stack, most-recent-first.", [], ["--limit", "--db", "--output"], ["journal_list"], true),

        // Typed search/get commands (kind-specific) — all fold into the unified
        // `search` / `get_object_info` MCP tools via a `type`/`objectType` field.
        C("search class", "Find X++ classes by substring.", ["<QUERY>"], ["--model", "--limit", "--relative-paths", "--output"], ["search (type=class)"]),
        C("search table", "Find tables by substring.", ["<QUERY>"], ["--model", "--limit", "--relative-paths", "--output"], ["search (type=table)"]),
        C("search edt", "Find Extended Data Types by substring.", ["<QUERY>"], ["--limit", "--output"], ["search (type=edt)"]),
        C("search enum", "Find base enums by substring.", ["<QUERY>"], ["--limit", "--output"], ["search (type=enum)"]),
        C("search label", "Search label keys/values; FTS5 is preferred automatically.", ["<QUERY>"], ["--lang", "--limit", "--fts", "--raw-text", "--output"], ["labels (action=search)"]),
        C("search query", "Find AOT queries.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=query)"]),
        C("search view", "Find AOT views.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=view)"]),
        C("search entity", "Find data entities by AOT/OData name.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=entity)"]),
        C("search report", "Find SSRS/RDL reports.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=report)"]),
        C("search service", "Find SOAP services.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=service)"]),
        C("search workflow", "Find workflow types.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=workflow)"]),

        C("get table", "Get table fields, relations, indexes, methods, and delete actions; --merged folds in every extension, --brief returns a summary (with --include methods: return types and their base types).", ["<NAME>"], ["--include", "--merged", "--brief", "--output", "--resolve-labels"], ["get_object_info (objectType=table)", "get_object_info (objectType=table, detail=brief)", "extension_info (mode=table-merge)"]),
        C("get edt", "Get an EDT definition with its base type; a kernel EDT (RecId, CreatedDateTime) answers kernel: true.", ["<NAME>"], ["--output"], ["get_object_info (objectType=edt)"]),
        C("get map", "Get a table map: fields with base types, mapped tables and methods.", ["<NAME>"], ["--output"], ["get_object_info (objectType=map)"]),
        C("get class", "Get class metadata and method signatures; --brief drops method bodies.", ["<NAME>"], ["--brief", "--output"], ["get_object_info (objectType=class)", "get_object_info (objectType=class, detail=brief)"]),
        C("get enum", "Get enum values.", ["<NAME>"], ["--output"], ["get_object_info (objectType=enum)"]),
        C("get menu-item", "Resolve menu item to launched object.", ["<NAME>"], ["--output"], ["get_object_info (objectType=menu-item)"]),
        C("get menu", "Get a menu's submenu, item and tile tree; --merged includes extensions.", ["<NAME>"], ["--merged", "--output"], ["get_object_info (objectType=menu)"]),
        C("get tile", "Get tile query, display, size and type metadata.", ["<NAME>"], ["--output"], ["get_object_info (objectType=tile)"]),
        C("get security", "Get role/duty/privilege coverage for an object.", ["<OBJECT>"], ["--type", "--output"], ["security_info (mode=coverage)"]),
        C("get label", "Resolve a label entry or token.", ["<FILE_OR_KEY>", "[KEY]"], ["--lang", "--raw-text", "--output"], ["labels (action=info)"]),
        C("get form", "Get form data sources and metadata; --brief returns a summary, --design the control tree.", ["<NAME>"], ["--brief", "--design", "--output"], ["get_object_info (objectType=form)", "get_object_info (objectType=form, detail=brief)", "get_object_info (objectType=form, design=true)"]),
        C("get role", "Get security role duties/privileges.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=role)"]),
        C("get duty", "Get security duty privileges.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=duty)"]),
        C("get privilege", "Get security privilege entry points and entity permissions.", ["<NAME>"], ["--output"], ["security_info (mode=artifact,type=privilege)"]),
        C("get query", "Get a query's data source tree: join modes, relations, ranges, grouping and sort fields.", ["<NAME>"], ["--output"], ["get_object_info (objectType=query)"]),
        C("get view", "Get a view's fields, computed columns with their method, and its data source tree (joins, relations, ranges).", ["<NAME>"], ["--output"], ["get_object_info (objectType=view)"]),
        C("get entity", "Get entity fields, keys, staging, methods and OData names. NAME is the AOT name, the PublicEntityName or the PublicCollectionName (OData entity set); `matchedOn` says which.", ["<NAME>"], ["--output"], ["get_object_info (objectType=entity)"]),
        C("get report", "Get report datasets.", ["<NAME>"], ["--output"], ["get_object_info (objectType=report)"]),
        C("get service", "Get service operations.", ["<NAME>"], ["--output"], ["get_object_info (objectType=service)"]),
        C("get service-group", "Get service group members.", ["<NAME>"], ["--output"], ["get_object_info (objectType=service-group)"]),

        C("find coc", "Find Chain-of-Command extensions.", ["<TARGET>"], ["--limit", "--output"], ["extension_info (mode=coc)"]),
        C("find relations", "Find table relations.", ["<TABLE>"], ["--output"], ["get_object_info (objectType=table,relations)"]),
        C("find usages", "Find indexed entities whose names contain a substring.", ["<SYMBOL>"], ["--limit", "--output"], ["search (type=any)"]),
        C("find fields", "Find tables that declare a field name or EDT (exact match) — precise field-level lookup, not relation/FK or source-code search.", ["<NAME>"], ["--model", "--limit", "--output"], ["find_tables_by_field"]),
        C("find extensions", "Find the extensions targeting an object: table, form, EDT, enum, view, map, menu, query, data entity, menu item and workflow.", ["<TARGET>"], ["--kind", "--relative-paths", "--output"], ["extension_info (mode=points)"]),
        C("find handlers", "Find event subscribers.", ["<OBJECT>"], ["--kind", "--limit", "--output"], ["extension_info (mode=events)"]),
        C("find event-handlers", "Alias of `find handlers`.", ["<OBJECT>"], ["--kind", "--limit", "--output"], ["extension_info (mode=events)"]),
        C("find tables-by-field", "Alias of `find fields`, named like the MCP tool.", ["<NAME>"], ["--model", "--limit", "--output"], ["find_tables_by_field"]),
        C("find refs", "Where a symbol is used: text scan of indexed X++ source, the compiler's xref with --xref, or metadata references from the index with --structural.", ["<NAME>"], ["--kind", "--model", "--limit", "--lines", "--all-models", "--structural", "--xref", "--repair-localdb", "--relative-paths", "--output"], ["find_references"]),
        C("find references", "Alias of `find refs`.", ["<NAME>"], ["--kind", "--model", "--limit", "--lines", "--all-models", "--structural", "--xref", "--repair-localdb", "--relative-paths", "--output"], ["find_references"]),
        C("find where-used", "Where an object is referenced in metadata: form/query data sources, relations, field EDTs, menu items, security, extensions, CoC, handlers. From the index, no build.", ["<NAME>"], ["--kind", "--model", "--limit", "--output"], ["find_references (structural=true)"]),
        C("find form-patterns", "Find forms by Microsoft form pattern, table, or peer form.", [], ["--pattern", "--table", "--similar-to", "--output"], ["object_patterns (domain=form, action=analyze)"]),

        C("index build", "Create or ensure the metadata index schema.", [], ["--db", "--output"], []),
        C("index status", "Report index table counts and config.", [], ["--output"], ["index_status"]),
        C("index extract", "Walk PackagesLocalDirectory and ingest AOT metadata.", [], ["--packages", "--db", "--model", "--since", "--output"], []),
        C("index refresh", "Incremental extract using model fingerprints.", [], ["--packages", "--db", "--model", "--since", "--force", "--prune", "--output"], []),
        C("index sync", "Re-index ONE model, named directly or by a file inside it — for an edit made outside this tool.", ["[TARGET]"], ["--model", "--packages", "--db", "--index-source", "--no-index-source", "--prune", "--output"], ["index_sync"]),
        C("index history", "Show recent extraction telemetry.", [], ["--db", "--model", "--limit", "--output"], ["index_history"]),
        C("models list", "List indexed models.", [], ["--output"], ["models (action=list)"]),
        C("models objects", "List every indexed object of a model, optionally of one kind; --with-methods adds each class's access and methods with line counts.", ["<MODEL>"], ["--kind", "--with-methods", "--output"], ["models (action=objects)"]),
        C("models create", "Create a model: package folder, model folder and descriptor; optionally linked into PackagesLocalDirectory and added to D365FO_CUSTOM_MODELS.", ["<NAME>"], ["--publisher", "--layer", "--reference", "--description", "--root", "--link", "--add-to-custom-models", "--output"], []),
        C("models descriptor", "Add or remove module references and InternalsVisibleTo entries in a custom model's descriptor.", ["<MODEL>"], ["--add-reference", "--remove-reference", "--add-internals-visible-to", "--remove-internals-visible-to", "--output"], []),
        C("models deps", "Show dependencies for a model.", ["<NAME>"], ["--output"], ["models (action=deps)"]),
        C("models coupling", "Show fan-in/fan-out/instability/cycles.", [], ["--top", "--only-cycles", "--output"], ["models (action=coupling)"]),

        C("generate table", "Scaffold AxTable XML.", ["<NAME>"], ["--out", "--overwrite", "--install-to", "--project", "--label", "--field", "--pattern", "--table-type", "--primary-key", "--output"], ["generate_object (objectType=table)"]),
        C("generate class", "Scaffold AxClass XML.", ["<NAME>"], ["--out", "--overwrite", "--install-to", "--project", "--extends", "--non-final", "--access", "--abstract", "--summary", "--attribute", "--member", "--output"], ["generate_object (objectType=class)"]),
        C("generate coc", "Scaffold a Chain-of-Command class.", ["<TARGET>"], ["--out", "--overwrite", "--install-to", "--project", "--method", "--name", "--suffix", "--allow-stub", "--kind", "--output"], ["generate_object (objectType=coc)"]),
        C("generate form", "Scaffold AxForm XML for the supported form patterns.", ["<FORM_NAME>"], ["--out", "--overwrite", "--install-to", "--project", "--pattern", "--table", "--caption", "--field", "--section", "--lines-table", "--lines-field", "--output"], ["generate_object (objectType=form)"]),
        C("generate datasource-method", "Add/override a method on a form datasource (mutates the AxForm). Omit --method to list overridable methods.", ["<FORM>"], ["--datasource", "--method", "--return-type", "--body", "--list", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=datasource-method)"]),
        C("generate control-method", "Add/override a method on a form control (mutates the AxForm). Omit --method to list overridable methods.", ["<FORM>"], ["--control", "--method", "--return-type", "--body", "--list", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=control-method)"]),
        C("generate simple-list", "Deprecated alias for generate form --pattern SimpleList.", ["<FORM_NAME>"], ["--out", "--table", "--overwrite", "--output"], ["generate_object (objectType=form)"]),
        C("generate edt", "Scaffold AxEdt XML.", ["<NAME>"], ["--extends", "--label", "--size", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=edt)"]),
        C("generate enum", "Scaffold AxEnum XML.", ["<NAME>"], ["--label", "--value", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=enum)"]),
        C("generate query", "Scaffold AxQuery XML.", ["<NAME>"], ["--root-table", "--label", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=query)"]),
        C("generate sysoperation", "Scaffold SysOperation contract/service/controller.", ["<NAME>"], ["--execution-mode", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=sysoperation)"]),
        C("generate business-event", "Scaffold a business event class + contract.", ["<NAME>"], ["--contract", "--category", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=business-event)"]),
        C("generate runbase", "Scaffold a RunBase/RunBaseBatch class.", ["<NAME>"], ["--batch", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=runbase)"]),
        C("generate security-policy", "Scaffold an AxSecurityPolicy (XDS) XML.", ["<NAME>"], ["--constrained-table", "--policy-query", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=security-policy)"]),
        C("generate entity", "Scaffold AxDataEntityView XML.", ["<ENTITY>"], ["--out", "--overwrite", "--install-to", "--project", "--table", "--public-entity", "--public-collection", "--field", "--all-fields", "--output"], ["generate_object (objectType=entity)"]),
        C("generate extension", "Scaffold Table/Form/Edt/Enum/View/Query/DataEntityView/Map/Menu/SecurityDuty/SecurityRole/MenuItemDisplay/MenuItemAction/MenuItemOutput extension XML.", ["<KIND>", "<TARGET>"], ["--suffix", "--field", "--privilege", "--duty", "--set-property", "--submenu", "--item", "--tile", "--menu-ref", "--in-content-area", "--position", "--after", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=extension)"]),
        C("generate event-handler", "Scaffold an event subscriber class.", ["<CLASS_NAME>"], ["--source-kind", "--source-object", "--event", "--method", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=event-handler)"]),
        C("generate privilege", "Scaffold a security privilege.", ["<NAME>"], ["--entry-point", "--entry-kind", "--entry-object", "--entry-method", "--access", "--label", "--data-entity", "--data-entity-access", "--data-entity-method", "--into-role", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=privilege)"]),
        C("generate duty", "Scaffold a security duty.", ["<NAME>"], ["--privilege", "--label", "--into-role", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=duty)"]),
        C("generate role", "Scaffold or merge a security role.", ["<NAME>"], ["--duty", "--privilege", "--label", "--description", "--add-to", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=role)"]),
        C("generate report", "Scaffold AxReport and RDP skeleton.", ["<NAME>"], ["--dp", "--tmp", "--dataset", "--caption", "--field", "--parameter", "--extra-dataset", "--out-dp", "--out-contract", "--out", "--overwrite", "--install-to", "--project", "--output"], ["generate_object (objectType=report)"]),

        C("move", "Move an object's file to another custom model, keeping its version-control history; --rename gives a class a new name.", ["<KIND>", "<NAME>"], ["--to-model", "--from-model", "--rename", "--vcs", "--dry-run", "--output"], []),
        C("delete", "Delete an AOT object (bridge or on-disk), journaled for `undo`.", ["[NAME]"], ["--kind", "--name", "--install-to", "--path", "--model", "--project", "--output"], ["delete_object"]),

        C("analyze completeness", "Cross-check a workspace folder's AOT XML against the index: broken EDT, label and security-role references.", ["<PATH>"], ["--skip-labels", "--skip-edts", "--skip-security", "--output"], ["analyze (mode=completeness)"]),
        C("analyze integration", "Cross-check data entities for OData/DMF readiness.", [], ["--model", "--output"], ["analyze (mode=integration)"]),
        C("analyze impact", "List downstream consumers of an AOT object, or with --git classify a change set: objects, DB sync level, dependents, new entry points without a privilege, new BP suppressions, tests.", ["[OBJECT]"], ["--git", "--repo", "--limit", "--output"], ["analyze (mode=impact)"]),
        C("analyze patterns", "How a scenario is usually done HERE: the APIs that code reaches for, ranked by how many objects use each.", ["<SCENARIO>"], ["--model", "--limit", "--output"], ["analyze (mode=patterns)"]),
        C("analyze implementations", "Who else implements this method, with the signature each declared.", ["<METHOD>"], ["--model", "--limit", "--output"], ["analyze (mode=implementations)"]),
        C("analyze extension-health", "Check a model's chain-of-command wrappers, event handlers and object extensions against the objects they extend: targets gone, methods gone, no longer wrappable or hookable, signatures changed, fields now in the base table.", [], ["--model", "--limit", "--output"], ["analyze (mode=extension-health)"]),
        C("analyze calls", "A tree of the callees and callers of one method, a few levels deep, each node resolved to the class that declares it.", ["<METHOD>"], ["--direction", "--depth", "--caller-depth", "--model", "--all-models", "--limit", "--output"], ["analyze (mode=calls)"]),
        C("analyze unused", "Classes and methods of a model that nothing names, searched in the model and the models that depend on it. Report only.", [], ["--model", "--include-low", "--limit", "--output"], ["analyze (mode=unused)"]),
        C("analyze obsolete", "Where a model's X++ still uses classes and methods marked [SysObsolete], grouped by member with its message, errors first.", [], ["--model", "--limit", "--sites", "--include-name-only", "--output"], ["analyze (mode=obsolete)"]),
        C("analyze api-usage", "How an API is really reached: constructed, called statically, or declared.", ["<API>"], ["--model", "--limit", "--output"], ["analyze (mode=api-usage)"]),
        C("report-integrations", "Aggregated integration surface report.", [], ["--model", "--output"], ["analyze (mode=report)"]),
        C("review diff", "Inspect AOT changes vs. a git revision.", [], ["--base", "--head", "--repo", "--metadata", "--output"], ["get_workspace_info (changes=true)"]),
        C("review branch", "Is this branch complete? Impact, security coverage, label parity, project membership and lint over what it changed since --base, with a ready verdict and the items that block it.", [], ["--base", "--model", "--projects", "--repo", "--limit", "--output"], ["get_workspace_info (review=branch)"]),
        C("build", "Compile a D365FO project or model: X++ projects with LabelC/xppc, anything else with MSBuild.", [], ["--project", "--model", "--engine", "--incremental", "--xref", "--no-pattern-check", "--packages", "--msbuild", "--config", "--xppc-log", "--output"], ["sdlc (action=build)"]),
        C("sync", "Run DB sync.", [], ["--tool", "--full", "--output"], ["sdlc (action=sync)"]),
        C("test run", "Invoke the platform SysTest console runner (SysTestConsole.exe).", [], ["--runner", "--test", "--suite", "--granularity", "--results", "--parallel", "--output"], ["sdlc (action=test)"]),
        C("bp check", "Invoke xppbp best-practice checks.", [], ["--tool", "--model", "--packages", "--metadata", "--project", "--moniker", "--severity", "--limit", "--object", "--changed", "--baseline", "--write-baseline", "--format", "--output"], ["sdlc (action=bp-check)"]),
        C("daemon start", "Start warm JSON-RPC daemon.", [], ["--db", "--packages", "--foreground", "--no-watch", "--watch-debounce"], []),
        C("daemon stop", "Stop daemon.", [], [], []),
        C("daemon status", "Report daemon status.", [], [], []),
        C("project add", "List an existing object in a Visual Studio project (Content + Link + Folder entries), once.", ["<RNRPROJ>", "<KIND>", "<NAME>"], ["--model", "--output"], []),
        C("project remove", "Take an object out of a Visual Studio project; its file is not touched.", ["<RNRPROJ>", "<KIND>", "<NAME>"], ["--output"], []),
        C("verify", "Do the model on disk and its .rnrproj agree? An unlisted object is never compiled.", ["[MODEL]"], ["--path", "--expect", "--projects", "--changed", "--fix", "--project", "--output"], ["verify_project"]),
        C("doctor", "Diagnose environment.", [], ["--output"], []),
        C("init", "Quickstart index/profile setup. With the global --profile <name>, writes that named profile instead of settings.json.", [], ["--packages", "--extra-packages", "--db", "--run-extract", "--dry-run", "--persist-profile", "--label-languages", "--no-wizard", "--output"], []),
        C("config list", "List named configuration profiles and which one is active (flag/env/settings). Select one per call with the global `d365fo --profile <name> <command>`.", [], ["--output"], []),
        C("config show", "Every resolved setting with its source (env, profile:<name>, settings, default).", ["[NAME]"], ["--output"], []),
        C("config set", "Change one setting in settings.json (or a profile with --profile): a value, --add/--remove for list settings, or --unset.", ["<KEY>", "[VALUE]"], ["--add", "--remove", "--unset", "--profile", "--output"], []),
        C("config use", "Persist the default profile in settings.json.", ["[NAME]"], ["--clear", "--create", "--output"], []),
        C("config current", "The active profile, where it came from, and its index DB.", [], ["--output"], []),
        C("axdb query", "Run one read-only SELECT (or WITH … SELECT) against the business database of a development machine: Windows authentication, ApplicationIntent=ReadOnly, inside a transaction that is rolled back. Writes, DDL, EXEC, SELECT INTO, SET and transaction control are refused before connecting. Server and database from the AOS web.config, else localhost/AxDB.", ["[SQL]"], ["--file", "--server", "--database", "--limit", "--timeout", "--output"], []),
        C("platform status", "UDE: the newest XPP config (<environment>___<version>.json) against the platform the active profile points at, and the XRef database name. Reads only.", [], ["--output"], []),
        C("ude status", "UDE: the environment pac is connected to (pac env who), this machine's newest XPP config, whether they are the same environment, and whether the environment's endpoint answers an unauthenticated request. Reads only.", [], ["--pac", "--environment", "--no-network", "--output"], []),
        C("ude deploy", "UDE: deploy X++ packages with `pac package deploy --package-type erp` (a package .zip or a solution root). Runs only with --confirm naming the target environment; --dry-run shows the target, the database sync (None by default) and the pac command line.", [], ["--package", "--solution-root", "--environment", "--db-sync", "--modules", "--confirm", "--dry-run", "--log-file", "--pac", "--output"], []),
        C("platform bind", "UDE: write D365FO_PACKAGES_PATH, D365FO_BIN_PATH, the model store (custom packages / workspace) and D365FO_XREF_CONNECTIONSTRING of an XPP config into the active profile, plus a version stamp. Keeps every other key. Then run `index refresh --force --prune`.", [], ["--xpp-config", "--dry-run", "--output"], []),
        C("version", "Print version information.", [], ["--output"], []),
        C("update", "Update this installation (npm), or report the step that updates it.", [], ["--check", "--to", "--output"], []),
        C("skills install", "Write this build's agent skills into an X++ repository, or with --personal into your user profile.", ["[REPOSITORY]"], ["--for", "--personal", "--dry-run", "--force", "--output"], []),

        // ── The rest of the registered surface ─────────────────────────────
        // Everything below was reachable from the shell and invisible here, which is the same
        // as not shipping it to an agent that reads this manifest: the whole `modify` write
        // surface, the knowledge corpus, the BP-moniker catalog, three pattern catalogs and
        // eleven `generate` sub-commands. `CliMcpParityTests` now fails the build when a
        // registered command appears in neither this table nor its declared exclusions.
        C("search business-event", "Find business events (classes extending BusinessEventsBase).", ["<QUERY>"], ["--category", "--limit", "--relative-paths", "--output"], ["search (type=business-event)"]),
        C("search configuration-key", "Find configuration keys.", ["<QUERY>"], ["--limit", "--output"], ["search (type=configuration-key)"]),
        C("search security-policy", "Find XDS security policies.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=security-policy)"]),
        C("search tile", "Find navigation tiles.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=tile)"]),
        C("search workspace", "Find workspace descriptors.", ["<QUERY>"], ["--limit", "--relative-paths", "--output"], ["search (type=workspace)"]),

        C("get business-event", "Business event: class, category, contract.", ["<NAME>"], ["--output"], ["get_object_info (objectType=business-event)"]),
        C("get form-pattern", "Form pattern spec catalog: structure tree, versions, when-to-use, reference forms. Omit NAME to list all.", ["[NAME]"], ["--output"], ["object_patterns (domain=form, action=spec)"]),
        C("get security-policy", "XDS security policy: constrained table, query, operation type.", ["<NAME>"], ["--output"], ["get_object_info (objectType=security-policy)"]),

        C("find batch-jobs", "Find all RunBaseBatch / SysOperationServiceController subclasses.", [], ["--model", "--relative-paths", "--output"], ["search (type=batch-jobs)"]),
        C("find object", "What an object name is: kind, model and file of every indexed object with that exact name. A bare `find <NAME>` runs this.", ["<NAME>"], ["--relative-paths", "--output"], ["search (type=object)"]),
        C("find menu-placement", "Where a menu item sits in the navigation: every menu that holds it after its extensions are merged, the sub-menu path, and the routes from MainMenu with labels. An object name places each menu item that opens it.", ["<NAME>"], ["--output"], ["search (type=menu-placement)"]),
        C("find menu-items", "Which menu items open a form, class or report: Display/Action/Output items whose Object is exactly <OBJECT>, with kind, object type, label and model.", ["<OBJECT>"], ["--output"], ["search (type=menu-items)"]),

        C("resolve label", "Resolve @SYS12345-style label tokens to their text; several tokens give one result each.", ["<TOKEN>..."], ["--lang", "--output"], ["labels (action=resolve)"]),

        C("label create", "Create or update a label entry.", ["[KEY]", "[VALUE]"], ["--entry", "--file", "--install-to", "--lang", "--label-file", "--overwrite", "--allow-extension-label-file", "--output"], ["labels (action=create)"]),
        C("label update", "Correct the text of a label that already exists.", ["<KEY>", "<VALUE>"], ["--file", "--install-to", "--lang", "--label-file", "--allow-extension-label-file", "--output"], ["labels (action=update)"]),
        C("label delete", "Delete a label entry.", ["<KEY>"], ["--file", "--install-to", "--lang", "--label-file", "--dry-run", "--force", "--allow-extension-label-file", "--output"], ["labels (action=delete)"]),
        C("label rename", "Rename a label key.", ["<OLD>", "<NEW>"], ["--file", "--overwrite", "--allow-extension-label-file", "--output"], ["labels (action=rename)"]),

        C("knowledge get", "Fetch a topic, one of its '##' sections, or just its outline.", ["<TOPIC>"], ["--section", "--outline", "--output"], ["get_knowledge (action=get)"]),
        C("knowledge list", "List knowledge topics with descriptions and token cost.", [], ["--output"], ["get_knowledge (action=list)"]),
        C("knowledge search", "Rank topic sections against a free-text question.", ["<QUERY>"], ["--topic", "--limit", "--output"], ["get_knowledge (action=search)"]),

        C("bp-moniker search", "Find the rule covering a scenario, by words in its name, message or description.", ["<QUERY>"], ["--limit", "--canonical-only", "--output"], ["get_knowledge (kind=bp-moniker, action=search)"]),
        C("bp-moniker suppressions", "List a model's BP suppressions, each stale one with why: unknown moniker, object or method gone, a second copy.", ["<MODEL>"], ["--stale", "--output"], ["get_knowledge (kind=bp-moniker, action=suppressions)"]),
        C("bp-moniker suppress", "Render a _BPSuppressions.xml <Diagnostic> block; refuses a moniker the catalog does not know.", ["<MONIKER>"], ["--path", "--justification", "--message", "--severity", "--output"], ["get_knowledge (kind=bp-moniker, action=suppress)"]),
        C("bp-moniker validate", "Is this an exact, real moniker? Case-sensitive, as xppbp is.", ["<MONIKER>"], ["--output"], ["get_knowledge (kind=bp-moniker, action=validate)"]),

        C("table-pattern list", "Every pattern with its TableGroup, when to use it, and its default fields.", [], ["--output"], ["object_patterns (domain=table, action=list)"]),
        C("table-pattern spec", "One pattern in full, with the scaffold call that produces it.", ["<PATTERN>"], ["--output"], ["object_patterns (domain=table, action=spec)"]),

        C("report-pattern list", "The seven shapes and when each applies.", [], ["--output"], ["object_patterns (domain=report, action=list)"]),
        C("report-pattern spec", "One shape in full, with shipped reference objects to read.", ["<PATTERN>"], ["--output"], ["object_patterns (domain=report, action=spec)"]),

        C("mobile-pattern list", "The framework decision, then the seven recipes.", [], ["--framework", "--output"], ["object_patterns (domain=mobile-app, action=list)"]),
        C("mobile-pattern spec", "One recipe in full, with shipped reference classes to read.", ["<RECIPE>"], ["--output"], ["object_patterns (domain=mobile-app, action=spec)"]),

        C("form-pattern repair", "Auto-repair the structural violations that have exactly one correct fix (missing controls, order, version, pattern defaults). Dry-run unless --apply/--out.", ["[FILE]"], ["--pattern", "--control", "--apply", "--out", "--output"], ["object_patterns (domain=form, action=repair)"]),

        C("validate form-pattern", "Structural form-pattern validator (FP001-FP011) over AxForm XML — same gate `generate form` enforces.", ["[FILE]"], ["--output"], ["validate (mode=form-pattern)"]),
        C("validate metadata", "Round-trip AOT XML through Microsoft's IMetadataProvider serializer and report anything it drops. Nothing is written. Requires D365FO_BRIDGE_ENABLED=1.", ["[PATH]"], ["--kind", "--recursive", "--output"], ["validate (mode=metadata)"]),

        C("generate custom-service", "Scaffold an AxService class, XML, and service group.", ["<NAME>"], ["--class-name", "--external-name", "--group-name", "--operation", "--contract-param", "--subscriber-access", "--out-class", "--out-service", "--out-group", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=custom-service)"]),
        C("generate find-methods", "Generate the standard static find()/exist()/findRecId() for a table from its unique index; --apply-to merges them into the table XML.", ["<TABLE>"], ["--key", "--no-exists", "--exist-name", "--var", "--no-find-recid", "--apply-to", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=find-methods)"]),
        C("generate form-clone", "Clone an existing AxForm under a new name, optionally re-binding its datasources.", ["<NAME>"], ["--from", "--rebind", "--caption", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=form-clone)"]),
        C("generate map", "Create an AxMap: a shared field template mapped onto tables.", ["<NAME>"], ["--field", "--map-to", "--label", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=map)"]),
        C("generate menu-item", "Create an AxMenuItemDisplay, AxMenuItemAction, or AxMenuItemOutput.", ["<NAME>"], ["--kind", "--object", "--object-type", "--label", "--enum-type", "--enum-value", "--parameters", "--config-key", "--query", "--needed-permission", "--linked-permission-object", "--linked-permission-type", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=menu-item)"]),
        C("generate migration-script", "Scaffold a SysRunnable data-migration class.", ["<NAME>"], ["--source-table", "--target-table", "--batch-size", "--mode", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=migration-script)"]),
        C("generate number-sequence", "Create a NumberSeq module extension, EDT, and form handler.", ["<MODULE_NAME>"], ["--edt", "--edt-label", "--scope", "--table", "--out-edt", "--out-handler", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=number-sequence)"]),
        C("generate report-extension", "Extend a SHIPPED report: dataset (PostHandlerFor/DataEventHandler), custom-design (controller + PrintMgmt delegate), or menu-redirect (post-handler on construct()).", ["<PATTERN>"], ["--dp", "--tmp-table", "--dataset-accessor", "--report", "--design", "--document-type", "--base-controller", "--controller", "--suffix", "--out-second", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=report-extension)"]),
        C("generate systest", "Scaffold an ATL-ready SysTestCase class (Arrange/Act/Assert skeleton).", ["<NAME>"], ["--data-area-id", "--atl", "--class", "--table", "--method", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=systest)"]),
        C("generate table-relation", "Derive explicit AxTableRelation fragments from a table's EDT references (BPErrorEDTNotMigrated); --apply-to merges them into the table XML.", ["<TABLE>"], ["--field", "--apply-to", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=table-relation)"]),
        C("generate view", "Create an AxView projecting an AxQuery (bound and computed fields).", ["<NAME>"], ["--query", "--field", "--computed", "--label", "--configuration-key", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=view)"]),
        C("generate workflow", "Create an AxWorkflowTemplate (workflow type), its approval/task elements, a WorkflowDocument class, and a canSubmitToWorkflow stub.", ["<NAME>"], ["--table", "--approval-name", "--task-name", "--category", "--document-menu-item", "--submit-menu-item", "--document-class", "--query", "--no-query", "--out-query", "--out-document", "--out-approval", "--out-task", "--out-submit", "--no-submit-stub", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=workflow)"]),
        C("generate configuration-key", "Create an AxConfigurationKey, optionally under a parent key.", ["<NAME>"], ["--label", "--parent-key", "--license-code", "--description", "--disabled-by-default", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=configuration-key)"]),
        C("generate form-part", "Create an AxFormPart registering a form as a hostable part (info part, fact box, preview pane).", ["<NAME>"], ["--form", "--caption", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=form-part)"]),
        C("generate label-file", "Create an AxLabelFile manifest for one language and its .label.txt content file.", ["<LABEL_FILE_ID>"], ["--language", "--model", "--entry", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=label-file)"]),
        C("generate menu", "Create an AxMenu with sub-menus, menu items, tiles and menu references.", ["<NAME>"], ["--label", "--submenu", "--item", "--tile", "--menu-ref", "--in-content-area", "--set-company", "--configuration-key", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=menu)"]),
        C("generate resource", "Create an AxResource manifest for a file shipped in the model; --source copies the file into ResourceContent/<Type>/.", ["<NAME>"], ["--file-name", "--source", "--type", "--model", "--label", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=resource)"]),
        C("generate skill", "Create an AxSkill built-in business skill: the element, its SKILL.md (checked as the platform's skill sync reads it) and resources, journaled as one write.", ["<NAME>"], ["--instructions-file", "--resource", "--feature-class", "--model", "--package", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=skill)"]),
        C("generate tile", "Create an AxTile bound to a menu item (Standard, Count, KPI or Link).", ["<NAME>"], ["--menu-item", "--menu-item-type", "--type", "--label", "--help-text", "--size", "--image", "--display", "--query", "--kpi", "--configuration-key", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=tile)"]),
        C("generate workflow-category", "Create an AxWorkflowCategory under a ModuleAxapta module.", ["<NAME>"], ["--module", "--label", "--help-text", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=workflow-category)"]),
        C("generate composite-entity", "Create an AxCompositeDataEntityView bundling root and embedded data entities.", ["<NAME>"], ["--root", "--embedded", "--label", "--tags", "--modules", "--entity-category", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=composite-entity)"]),
        C("generate license-code", "Create an AxLicenseCode, tied to a certificate resource, that configuration keys hang under.", ["<NAME>"], ["--label", "--certificate", "--public-key", "--group", "--package", "--type", "--prerequisite", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=license-code)"]),
        C("generate macro-dictionary", "Create an AxMacroDictionary whose Source holds #define lines.", ["<NAME>"], ["--define", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=macro-dictionary)"]),
        C("generate aggregate-measurement", "Create an AxAggregateMeasurement with measure groups, measures and the dimensions each group joins.", ["<NAME>"], ["--measure-group", "--measure", "--dimension", "--label", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=aggregate-measurement)"]),
        C("generate aggregate-dimension", "Create an AxAggregateDimension with a key attribute and regular attributes over a table or view.", ["<NAME>"], ["--table", "--attribute", "--label", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=aggregate-dimension)"]),
        C("generate kpi", "Create an AxKPI scoring one measure of an aggregate measurement against a goal value or measure.", ["<NAME>"], ["--measurement", "--measure-group", "--measure", "--goal", "--goal-measure", "--goal-measure-group", "--label", "--help-text", "--scoring-pattern", "--threshold-type", "--good-threshold", "--bad-threshold", "--refresh-frequency", "--range", "--goal-range", "--trend", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=kpi)"]),
        C("generate aggregate-entity", "Create an AxAggregateDataEntity projecting an aggregate measurement's measures and dimensions.", ["<NAME>"], ["--measurement", "--measure", "--dimension", "--label", "--out", "--overwrite", "--install-to", "--project", "--verify", "--output"], ["generate_object (objectType=aggregate-entity)"]),

        C("modify add-control", "Add a control to a live form's design, optionally bound to a datasource field or display method.", ["<FORM>", "<CONTROL>"], ["--type", "--parent", "--datasource", "--datafield", "--data-method", "--caption", "--text", "--style", "--pattern", "--pattern-version", "--command", "--data-group", "--property", "--after", "--before", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-control)"]),
        C("modify datasource-property", "Set a property (AllowCreate, AllowDelete, AllowEdit, InsertIfEmpty, LinkType, …) on one data source of a live form, checked against the AxFormDataSource contract.", ["<FORM>", "<DATASOURCE>", "<PROPERTY>"], ["--value", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=datasource-property)"]),
        C("modify rename-control", "Rename a control of a live form, with its override methods, quick filter and default action references, and formControlStr() in the form's X++; other X++ mentions are reported.", ["<FORM>", "<CONTROL>"], ["--new-name", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=rename-control)"]),
        C("modify control-property", "Set a property (Caption, Style, Pattern, MenuItemName, …) on one control of a live form, checked against the control type's AOT contract; in a form extension, a control of the base form gets a control modification.", ["<FORM>", "<CONTROL>", "<PROPERTY>"], ["--value", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=control-property)"]),
        C("modify data-source-field-property", "Set a property (AllowEdit, Enabled, Mandatory, Visible, Skip, AllowAdd) on one field of a form datasource, checked against the AOT contract. In a form extension: only for a datasource the extension adds.", ["<FORM>", "<DATASOURCE>", "<FIELD>", "<PROPERTY>"], ["--value", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=data-source-field-property)"]),
        C("modify add-data-source", "Add a datasource to a live form, optionally joined to an existing one.", ["<FORM>", "<DATASOURCE>"], ["--table", "--join-source", "--link-type", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-data-source)"]),
        C("modify add-delete-action", "Add a delete action to a live table (Cascade | Restricted | CascadeRestricted | None).", ["<TABLE>"], ["--related-table", "--action", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-delete-action)"]),
        C("modify add-entry-point", "Grant an entry point on a security privilege.", ["<PRIVILEGE>", "<OBJECT>"], ["--type", "--entry-method", "--access", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-entry-point)"]),
        C("modify add-enum-value", "Add a value to a live base enum; numbered after the highest value unless the enum is positional (UseEnumValue=No).", ["<ENUM>", "<VALUE>"], ["--label", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-enum-value)"]),
        C("modify add-field", "Add a field to a live table — concrete AxTableField subtype resolved from the EDT — or a mapped (--data-source) or virtual (--virtual --edt) field to a live data entity.", ["<TABLE>", "<FIELD>"], ["--edt", "--kind", "--data-source", "--data-field", "--virtual", "--label", "--mandatory", "--no-edit", "--no-edit-on-create", "--after", "--before", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-field)"]),
        C("modify add-field-group", "Add a field group to a live table, or fields to one it has (a table extension extends a base group).", ["<TABLE>", "<GROUP>"], ["--field", "--label", "--after", "--before", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-field-group)"]),
        C("modify add-index", "Add an index to a live table; unique unless --allow-duplicates.", ["<TABLE>", "<INDEX>"], ["--field", "--allow-duplicates", "--alternate-key", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-index)"]),
        C("modify add-query-range", "Add a range to an AOT query's datasource.", ["<QUERY>", "<FIELD>"], ["--data-source", "--value", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-query-range)"]),
        C("modify add-relation", "Add a relation to a live table over one or more field pairs (--constraint), with an optional name, OnDelete, foreign-key type, fixed-value constraints, cardinalities and Validate=No.", ["<TABLE>", "<FIELD>"], ["--related-table", "--related-field", "--constraint", "--name", "--on-delete", "--foreign-key", "--fixed", "--related-fixed", "--cardinality", "--related-cardinality", "--relationship-type", "--no-validate", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-relation)"]),
        C("modify batch", "Apply several changes to one object in a single read-edit-write, or, when the steps name their objects, to many objects in one process; --dry-run reports without writing.", ["[KIND]", "[OBJECT]"], ["--operations", "--operations-file", "--dry-run", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (operations[])"]),
        C("modify add-method", "Add a new method to a class/table/form/data entity in a custom model; the source is the whole method, and `static` in it makes a class method.", ["<KIND>", "<OBJECT>", "<METHOD>"], ["--source", "--source-file", "--model", "--grounding-token", "--project", "--output"], ["modify_method (add=true)"]),
        C("modify add-odata-action", "Add an OData action to a data entity in a custom model: writes the method with its SysODataAction and SysODataCollection attributes. An instance method is bound to a record, a static one to the collection.", ["<ENTITY>", "<ACTION>"], ["--source", "--source-file", "--collection", "--model", "--grounding-token", "--project", "--output"], ["modify_method (action=odata-action)"]),
        C("modify declaration", "Replace the declaration (doc comment, attributes, header, member variables) of a class/table/form/entity; validated like a method edit and journaled.", ["<KIND>", "<OBJECT>"], ["--source", "--source-file", "--model", "--grounding-token", "--project", "--output"], ["modify_method (action=declaration)"]),
        C("modify remove-method", "Remove a method from a class/table/form in a custom model; journaled for undo.", ["<KIND>", "<OBJECT>", "<METHOD>"], ["--model", "--project", "--output"], ["modify_method (action=remove)"]),
        C("modify rename", "Rename a class, table, EDT or base enum in a custom model: file, name and its own self-references; lists the objects that still use the old name.", ["<KIND>", "<OLD>", "<NEW>"], ["--model", "--project", "--output"], ["modify_method (action=rename)"]),
        C("modify method", "Replace the body (statements between the braces, signature kept) or, with --source, the whole source of an existing method on a class/table/edt/form/data entity; --source-file reads the whole method from a file.", ["<KIND>", "<OBJECT>", "<METHOD>"], ["--body", "--source", "--source-file", "--model", "--grounding-token", "--project", "--output"], ["modify_method"]),
        C("modify property", "Set a property (Label, ConfigurationKey, TableGroup, …) on a live object, or remove it with --clear.", ["<KIND>", "<OBJECT>", "<PROPERTY>"], ["--value", "--clear", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=property)"]),
        C("modify move-control", "Move a control of a live form after or before a sibling, or into another container.", ["<FORM>", "<CONTROL>"], ["--after", "--before", "--parent", "--model", "--project", "--output"], ["modify_object (action=move-control)"]),
        C("modify remove-control", "Remove a control, and everything nested under it, from a live form.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-control)"]),
        C("modify remove-delete-action", "Remove a delete action, named by its related table.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-delete-action)"]),
        C("modify add-entity-method-grant", "Grant Invoke on a data entity method (OData action) in a security privilege.", ["<PRIVILEGE>", "<ENTITY>", "<METHOD>"], ["--entity-access", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-entity-method-grant)"]),
        C("modify add-entity-permission", "Grant a data entity in a security privilege, or change the permissions of its grant.", ["<PRIVILEGE>", "<ENTITY>"], ["--access", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-entity-permission)"]),
        C("modify remove-entity-method-grant", "Remove a data entity method grant from a security privilege.", ["<PRIVILEGE>", "<ENTITY>", "<METHOD>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-entity-method-grant)"]),
        C("modify add-bp-suppression", "Add a suppression to a custom model's _BPSuppressions.xml, creating the file when it has none. The moniker must be real and the justification is required.", ["<MODEL>", "<MONIKER>"], ["--path", "--justification", "--message", "--severity", "--output"], []),
        C("modify remove-bp-suppression", "Remove a suppression, named by moniker and path, from a custom model's _BPSuppressions.xml.", ["<MODEL>", "<MONIKER>"], ["--path", "--output"], []),
        C("modify index-property", "Set or clear a property (AllowDuplicates, Enabled, ConfigurationKey, …) on one index of a live table.", ["<TABLE>", "<INDEX>", "<PROPERTY>"], ["--value", "--clear", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=index-property)"]),
        C("modify enum-value-property", "Set or clear a property (Label, ConfigurationKey, CountryRegionCodes, …) on one value of a live enum.", ["<ENUM>", "<VALUE>", "<PROPERTY>"], ["--value", "--clear", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=enum-value-property)"]),
        C("modify add-full-text-index", "Add a full-text index to a live table, or to its extension.", ["<TABLE>", "<NAME>"], ["--field", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-full-text-index)"]),
        C("modify remove-full-text-index", "Remove a full-text index from a live table.", ["<TABLE>", "<NAME>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-full-text-index)"]),
        C("modify add-mapping", "Map a live table to a map, field by field, or add connections to its mapping.", ["<TABLE>", "<MAP>"], ["--connect", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-mapping)"]),
        C("modify remove-mapping", "Remove the mapping of a live table to a map.", ["<TABLE>", "<MAP>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-mapping)"]),
        C("modify add-query-data-source", "Add a data source to an AOT query, as its root or joined under another.", ["<QUERY>", "<NAME>"], ["--table", "--parent", "--join-mode", "--link", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-query-data-source)"]),
        C("modify remove-query-data-source", "Remove a data source, and the data sources joined under it, from an AOT query.", ["<QUERY>", "<NAME>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-query-data-source)"]),
        C("modify add-query-field", "Add a field to the field list of a data source of an AOT query.", ["<QUERY>", "<FIELD>"], ["--data-source", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-query-field)"]),
        C("modify remove-query-field", "Remove a field from the field list of a data source of an AOT query.", ["<QUERY>", "<FIELD>"], ["--data-source", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-query-field)"]),
        C("modify add-service-operation", "Add an operation to a custom service, calling a method of its service class.", ["<SERVICE>", "<OPERATION>"], ["--method", "--subscriber-access", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-service-operation)"]),
        C("modify service-operation-property", "Set or clear a property (SubscriberAccessLevel, Method, EnableIdempotence, …) on one operation of a live custom service.", ["<SERVICE>", "<OPERATION>", "<PROPERTY>"], ["--value", "--clear", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=service-operation-property)"]),
        C("modify remove-service-operation", "Remove an operation from a custom service.", ["<SERVICE>", "<OPERATION>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-service-operation)"]),
        C("modify add-group-service", "Add a service to a service group.", ["<GROUP>", "<SERVICE>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-group-service)"]),
        C("modify remove-group-service", "Remove a service from a service group.", ["<GROUP>", "<SERVICE>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-group-service)"]),
        C("modify add-privilege", "Put a privilege in a security duty, or in a role with --role.", ["<DUTY_OR_ROLE>", "<PRIVILEGE>"], ["--role", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-privilege)"]),
        C("modify remove-privilege", "Take a privilege out of a security duty, or out of a role with --role.", ["<DUTY_OR_ROLE>", "<PRIVILEGE>"], ["--role", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-privilege)"]),
        C("modify add-duty", "Put a duty in a security role.", ["<ROLE>", "<DUTY>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=add-duty)"]),
        C("modify remove-duty", "Take a duty out of a security role.", ["<ROLE>", "<DUTY>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-duty)"]),
        C("modify remove-entry-point", "Revoke an entry point from a security privilege.", ["<PRIVILEGE>", "<OBJECT>"], ["--entry-method", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-entry-point)"]),
        C("modify remove-enum-value", "Remove a value from a live base enum.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-enum-value)"]),
        C("modify remove-field", "Remove a field from a live table.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-field)"]),
        C("modify remove-field-group", "Remove a field group from a live table.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-field-group)"]),
        C("modify remove-index", "Remove an index from a live table.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-index)"]),
        C("modify remove-query-range", "Remove a range from an AOT query's datasource.", ["<QUERY>", "<FIELD>"], ["--data-source", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-query-range)"]),
        C("modify remove-relation", "Remove a relation from a live table.", ["<OBJECT>", "<MEMBER>"], ["--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=remove-relation)"]),
        C("modify add-menu-element", "Add a submenu, menu item, tile or menu reference to a menu of a custom model, optionally inside a submenu and after an element.", ["<MENU>", "<NAME>"], ["--type", "--target", "--menu-item-type", "--parent", "--after", "--label", "--model", "--project", "--output"], ["modify_object (action=add-menu-element)"]),
        C("modify relation-property", "Set or clear a property of an existing relation of a table (Validate, RelatedTableCardinality, OnDelete, …) or data entity (Role, RelatedDataEntityRole, …), checked against the AOT contract.", ["<TABLE>", "<RELATION>", "<PROPERTY>"], ["--value", "--clear", "--kind", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=relation-property)"]),
        C("modify delete-action-property", "Set or clear a property (Relation, DeleteAction, …) of an existing delete action of a table, checked against the AOT contract.", ["<TABLE>", "<DELETE-ACTION>", "<PROPERTY>"], ["--value", "--clear", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=delete-action-property)"]),
        C("modify field-property", "Set or clear a property (AllowEdit, AllowEditOnCreate, Mandatory, HelpText, Label, …) on an existing field of a table or data entity, checked against the field's AOT contract.", ["<TABLE>", "<FIELD>", "<PROPERTY>"], ["--value", "--clear", "--kind", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=field-property)"]),
        C("modify rename-field", "Rename a table field, rewriting the indexes, field groups and relations that name it.", ["<TABLE>", "<FIELD>"], ["--new-name", "--model", "--extension", "--extension-model", "--require-extension", "--project", "--output"], ["modify_object (action=rename-field)"]),

        C("explain-error", "Score xppc/build errors (argument, --file, or stdin) against the fix-hint rules and point at the knowledge topic behind each.", ["[MESSAGE]"], ["--file", "--all", "--output"], ["explain_build_error"]),
    ];

    private static CommandSpec C(
        string command,
        string description,
        string[] args,
        string[] options,
        string[] replacesMcp,
        bool preferred = false)
        => new(command, description, args, options, replacesMcp, preferred);
}
