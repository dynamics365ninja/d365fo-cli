using D365FO.Cli.Commands;
using D365FO.Cli.Commands.Agent;
using D365FO.Cli.Commands.Analyze;
using D365FO.Cli.Commands.Daemon;
using D365FO.Cli.Commands.Eval;
using D365FO.Cli.Commands.Find;
using D365FO.Cli.Commands.Generate;
using D365FO.Cli.Commands.Get;
using D365FO.Cli.Commands.Index;
using D365FO.Cli.Commands.Knowledge;
using D365FO.Cli.Commands.Models;
using D365FO.Cli.Commands.Modify;
using D365FO.Cli.Commands.Ops;
using D365FO.Cli.Commands.Read;
using D365FO.Cli.Commands.Resolve;
using D365FO.Cli.Commands.Review;
using D365FO.Cli.Commands.Search;
using D365FO.Cli.Commands.Stats;
using D365FO.Cli.Commands.Suggest;
using D365FO.Cli.Commands.Validate;
using D365FO.Cli.Commands.Lint;
using Spectre.Console.Cli;

namespace D365FO.Cli;

/// <summary>
/// Builds the <see cref="CommandApp"/> that backs the <c>d365fo</c> CLI.
/// Extracted from <c>Program.cs</c> so the exact same command surface can be
/// re-entered in-process — e.g. by <c>d365fo eval run</c>, which replays a
/// case's <c>canonical_args</c> through this app rather than through a
/// separate dispatch table.
/// </summary>
public static class CliApp
{
    /// <param name="console">
    /// Optional scoped console to render through instead of the global
    /// <see cref="Spectre.Console.AnsiConsole.Console"/> singleton — lets tests
    /// capture output without mutating process-wide static state (which would
    /// race against other tests capturing console output in parallel).
    /// </param>
    public static CommandApp Build(Spectre.Console.IAnsiConsole? console = null)
    {
        var app = new CommandApp();
        app.Configure(cfg =>
        {
            cfg.SetApplicationName("d365fo");
            cfg.SetApplicationVersion(D365FO.Core.ProductVersion.Informational);
            cfg.CaseSensitivity(CaseSensitivity.None);
            cfg.PropagateExceptions();

            // Spectre's parser defaults to StrictParsing=false, which silently
            // collects any unrecognised option into IRemainingArguments — nothing
            // in this CLI reads those, so `generate table X --storage TempDB`
            // (the option is really --table-type) wrote a regular table and still
            // reported ok:true. A misspelled flag that the tool confidently
            // reports success for is the worst failure mode in this repo's triage
            // rubric (eval/README.md), so unknown options must fail loudly.
            cfg.Settings.StrictParsing = true;
            if (console is not null) cfg.ConfigureConsole(console);

            cfg.AddBranch("search", b =>
            {
                b.SetDescription("Search the D365FO metadata index.");
                b.AddCommand<SearchClassCommand>("class").WithDescription("Find X++ classes by substring.");
                b.AddCommand<SearchTableCommand>("table").WithDescription("Find tables by substring.");
                b.AddCommand<SearchEdtCommand>("edt").WithDescription("Find Extended Data Types.");
                b.AddCommand<SearchEnumCommand>("enum").WithDescription("Find base enums.");
                b.AddCommand<SearchLabelCommand>("label").WithDescription("Search label file entries.");
                b.AddCommand<SearchQueryCommand>("query").WithDescription("Find AOT queries.");
                b.AddCommand<SearchViewCommand>("view").WithDescription("Find AOT views.");
                b.AddCommand<SearchEntityCommand>("entity").WithDescription("Find data entities (by name or OData entity/collection).");
                b.AddCommand<SearchReportCommand>("report").WithDescription("Find SSRS / RDL reports.");
                b.AddCommand<SearchServiceCommand>("service").WithDescription("Find SOAP services.");
                b.AddCommand<SearchWorkflowCommand>("workflow").WithDescription("Find workflow types.");
                b.AddCommand<SearchAnyCommand>("any").WithDescription("Scope-agnostic search across every indexed kind. Bare `search <QUERY>` runs this.");
                b.AddCommand<SearchBatchCommand>("batch").WithDescription("Run several scope-agnostic searches in one CLI call.");
                b.AddCommand<SearchBusinessEventCommand>("business-event").WithDescription("Find business events (classes extending BusinessEventsBase).");
                b.AddCommand<SearchSecurityPolicyCommand>("security-policy").WithDescription("Find XDS security policies.");
                b.AddCommand<SearchConfigurationKeyCommand>("configuration-key").WithDescription("Find configuration keys.");
                b.AddCommand<SearchTileCommand>("tile").WithDescription("Find navigation tiles.");
                b.AddCommand<SearchWorkspaceCommand>("workspace").WithDescription("Find workspace descriptors.");
            });

            cfg.AddBranch("get", b =>
            {
                b.SetDescription("Fetch full metadata for a named object.");
                b.AddCommand<GetTableCommand>("table").WithDescription("Table shape: fields + relations.");
                b.AddCommand<GetEdtCommand>("edt").WithDescription("Extended Data Type definition.");
                b.AddCommand<GetMapCommand>("map").WithDescription("Table map (AxMap): fields with base types, mapped tables and methods.");
                b.AddCommand<GetClassCommand>("class").WithDescription("Class methods and signatures.");
                b.AddCommand<GetEnumCommand>("enum").WithDescription("Enum values.");
                b.AddCommand<GetMenuItemCommand>("menu-item").WithDescription("Menu item -> object mapping.");
                b.AddCommand<GetMenuCommand>("menu").WithDescription("Menu tree with optional merged extensions.");
                b.AddCommand<GetTileCommand>("tile").WithDescription("Tile metadata including query and display settings.");
                b.AddCommand<GetSecurityCommand>("security").WithDescription("Role/Duty/Privilege coverage.");
                b.AddCommand<GetLabelCommand>("label").WithDescription("Resolve a single label entry.");
                b.AddCommand<GetFormCommand>("form").WithDescription("Form metadata: datasources, or design control tree with --design.");
                b.AddCommand<GetRoleCommand>("role").WithDescription("Security role: duties + privileges.");
                b.AddCommand<GetDutyCommand>("duty").WithDescription("Security duty: privileges.");
                b.AddCommand<GetPrivilegeCommand>("privilege").WithDescription("Security privilege: entry points and entity permissions.");
                b.AddCommand<GetQueryCommand>("query").WithDescription("AOT query: data source tree with join modes, relations, ranges, grouping and sort fields.");
                b.AddCommand<GetViewCommand>("view").WithDescription("AOT view: fields, computed columns with their method, and the data source tree with joins and ranges.");
                b.AddCommand<GetEntityCommand>("entity").WithDescription("Data entity: fields, keys, permissions and staging metadata.");
                b.AddCommand<GetReportCommand>("report").WithDescription("Report: datasets + queries/RDP.");
                b.AddCommand<GetServiceCommand>("service").WithDescription("SOAP service: operations.");
                b.AddCommand<GetServiceGroupCommand>("service-group").WithDescription("Service group: members.");
                b.AddCommand<GetObjectCommand>("object").WithDescription("Generic get by kind/name for agent workflows.");
                b.AddCommand<GetBatchCommand>("batch").WithDescription("Fetch up to 10 objects (<kind>:<name> specs) in one call.");
                b.AddCommand<GetFormPatternCommand>("form-pattern").WithDescription("Form pattern spec catalog: structure tree, versions, when-to-use, reference forms. Omit NAME to list all.");
                b.AddCommand<GetBusinessEventCommand>("business-event").WithDescription("Business event: class, category, contract.");
                b.AddCommand<GetSecurityPolicyCommand>("security-policy").WithDescription("XDS security policy: constrained table, query, operation type.");
                // The MCP surface names this read `get_method`, so agents that know it type `get method`.
                b.AddCommand<GetMethodCommand>("method").WithDescription("One method's source: `get method <OWNER> <METHOD>` or `<OWNER>.<METHOD>`. Finds whether the owner is a class, table or form. Same answer as `read <kind> <OWNER> --method <METHOD>`.");
            });

            cfg.AddBranch("find", b =>
            {
                b.SetDescription("Discover cross-references.");
                b.AddCommand<FindObjectCommand>("object").WithDescription("What an object name is: kind, model and file of every indexed object with that exact name. A bare `find <NAME>` runs this.");
                b.AddCommand<FindCocCommand>("coc").WithDescription("Find Chain-of-Command extensions.");
                b.AddCommand<FindRelationsCommand>("relations").WithDescription("Find table relations.");
                b.AddCommand<FindUsagesCommand>("usages").WithDescription("Find index entities whose name contains a substring.");
                b.AddCommand<FindFieldsCommand>("fields").WithDescription("Find tables that declare a field name or EDT (exact match) — precise field-level lookup, not a relation/FK or source-code search.");
                b.AddCommand<FindExtensionsCommand>("extensions").WithDescription("Find the extensions targeting an object: table, form, EDT, enum, view, map, menu, query, data entity, menu item and workflow.");
                b.AddCommand<FindHandlersCommand>("handlers").WithDescription("Find event handlers subscribed to a form/table/delegate.");
                b.AddCommand<FindRefsCommand>("refs").WithDescription("Regex scan of indexed X++ source for reverse references to a symbol.");
                b.AddCommand<FindFormPatternsCommand>("form-patterns").WithDescription("Analyse indexed forms by Microsoft pattern / primary table / similarity to a reference form.");
                b.AddCommand<FindRelatedCommand>("related").WithDescription("Generic relation lookup by relation/name for agent workflows.");
                b.AddCommand<FindBatchJobsCommand>("batch-jobs").WithDescription("Find all RunBaseBatch / SysOperationServiceController subclasses.");
                b.AddCommand<FindWhereUsedCommand>("where-used").WithDescription("Where an object is referenced in metadata (data sources, relations, EDTs, menu items, security, extensions), from the index with no build. Same as `find refs --structural`.");
                b.AddCommand<FindMenuPlacementCommand>("menu-placement").WithDescription("Where a menu item, or the menu items of a form, class or report, sit in the navigation: menus merged with their extensions, routes from MainMenu.");
                b.AddCommand<FindMenuItemsCommand>("menu-items").WithDescription("Find the Display/Action/Output menu items that open a form, class or report (exact Object match).");
                // Parity aliases matching the unified MCP surface (extension_info mode=events / find_references).
                b.AddCommand<FindHandlersCommand>("event-handlers").WithDescription("Alias of `find handlers` — event handlers subscribed to a form/table/delegate.");
                b.AddCommand<FindRefsCommand>("references").WithDescription("Alias of `find refs` — reverse references to a symbol in indexed X++ source.");
                b.AddCommand<FindFieldsCommand>("tables-by-field").WithDescription("Alias of `find fields` (the MCP `find_tables_by_field` tool) — tables that declare a field name or EDT.");
            });

            // Unified `security` branch — mirrors the MCP `security_info` tool
            // (mode=artifact → role/duty/privilege; mode=coverage → coverage).
            cfg.AddBranch("security", b =>
            {
                b.SetDescription("Security hierarchy: named artifacts and reverse coverage. Mirrors the MCP `security_info` tool.");
                b.AddCommand<GetRoleCommand>("role").WithDescription("Security role: duties + privileges.");
                b.AddCommand<GetDutyCommand>("duty").WithDescription("Security duty: privileges.");
                b.AddCommand<GetPrivilegeCommand>("privilege").WithDescription("Security privilege: entry points.");
                b.AddCommand<SecurityCoverageCommand>("coverage").WithDescription("Role→Duty→Privilege routes that grant access to an object. With --model or --changed: the menu items, data entities and service operations no role reaches.");
                b.AddCommand<SecurityAnyCommand>("any").WithDescription("Any security name: a role, duty or privilege, else the coverage of the object it names. Bare `security <NAME>` runs this.");
            });

            // Unified `form-pattern` branch — mirrors the MCP `object_patterns` tool
            // (domain=form, action=analyze|spec|validate).
            cfg.AddBranch("form-pattern", b =>
            {
                b.SetDescription("Form-pattern advisor, spec catalog, and structural validator. Mirrors the MCP `object_patterns` tool (domain=form).");
                b.AddCommand<FindFormPatternsCommand>("analyze").WithDescription("Analyse indexed forms by Microsoft pattern / primary table / similarity to a reference form.");
                b.AddCommand<GetFormPatternCommand>("spec").WithDescription("Form pattern spec catalog: structure tree, versions, when-to-use, reference forms. Omit NAME to list all.");
                b.AddCommand<ValidateFormPatternCommand>("validate").WithDescription("Structural form-pattern validator (FP001-FP010) over AxForm XML.");
                b.AddCommand<RepairFormPatternCommand>("repair").WithDescription("Auto-repair the structural violations that have exactly one correct fix (missing controls, order, version, pattern defaults). Dry-run unless --apply/--out.");
            });

            // Unified `labels` branch — mirrors the MCP `labels` tool
            // (action=search|fts|info|resolve|create|rename|delete).
            cfg.AddBranch("labels", b =>
            {
                b.SetDescription("All label operations: search, resolve, and edit *.label.txt files. Mirrors the MCP `labels` tool.");
                b.AddCommand<SearchLabelCommand>("search").WithDescription("Search label file entries (FTS5-ranked; pass --fts for explicit FTS syntax).");
                b.AddCommand<ResolveLabelCommand>("resolve").WithDescription("Resolve a @SYS12345-style label token to its text across languages.");
                b.AddCommand<GetLabelCommand>("info").WithDescription("Fetch one label entry by (file, language, key).");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelCreateCommand>("create").WithDescription("Create or update a label entry.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelUpdateCommand>("update").WithDescription("Correct the text of a label that already exists — never creates, so a mistyped key is refused rather than added.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelRenameCommand>("rename").WithDescription("Rename a label key.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelDeleteCommand>("delete").WithDescription("Delete a label entry.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelAuditCommand>("audit").WithDescription("Audit a model's labels: used but defined nowhere, missing in some languages, used by nothing, the same text twice.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelPruneCommand>("prune").WithDescription("Remove the label keys no indexed model uses. Dry run unless --apply.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelExportCommand>("export").WithDescription("Write a model's label texts to a CSV (a column per language) or an XLIFF 1.2 file for translation.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelImportCommand>("import").WithDescription("Read translated texts from a CSV or XLIFF file into the model's existing label files. Conflicts are reported unless --overwrite.");
            });

            cfg.AddBranch("resolve", b =>
            {
                b.SetDescription("Resolve tokens (labels etc.) to their concrete values.");
                b.AddCommand<ResolveLabelCommand>("label").WithDescription("Resolve @SYS12345-style label token to its text.");
            });

            cfg.AddBranch("suggest", b =>
            {
                b.SetDescription("Heuristic suggestions over the index (no scaffolding).");
                b.AddCommand<SuggestEdtCommand>("edt").WithDescription("Suggest EDTs matching a field name.");
                b.AddCommand<SuggestExtensionCommand>("extension").WithDescription("Recommend CoC / event-handler / AOT-extension strategy for a Class, Table, or Form.");
            });

            cfg.AddBranch("prepare", b =>
            {
                b.SetDescription("Single-round context aggregators: gather everything needed for a change/new object in ONE call and get a grounding token.");
                b.AddCommand<D365FO.Cli.Commands.Prepare.PrepareChangeCommand>("change").WithDescription("Aggregate signature, CoC wrappers, eligibility, strategy, and naming for an extension change. Replaces 4–6 discovery calls.");
                b.AddCommand<D365FO.Cli.Commands.Prepare.PrepareCreateCommand>("create").WithDescription("Aggregate collision check, naming, similar objects, EDT suggestions, labels, and property defaults for a NEW object.");
                b.AddCommand<D365FO.Cli.Commands.Prepare.PrepareTestCommand>("test").WithDescription("Aggregate everything needed to WRITE a SysTest: methods worth covering, existing coverage, TestEssentials check, the scaffold call, and the red-first cycle.");
            });

            cfg.AddBranch("validate", b =>
            {
                b.SetDescription("Static checks without touching the filesystem.");
                b.AddCommand<ValidateNameCommand>("name").WithDescription("Check object name against naming conventions.");
                b.AddCommand<ValidateXppCommand>("xpp").WithDescription("Offline X++/XML best-practice validator over a file or stdin (no VM needed).");
                b.AddCommand<ValidateReferencesCommand>("references").WithDescription("Semantic anti-hallucination gate: verify every identifier in X++ code against the index.");
                b.AddCommand<ValidateMetadataCommand>("metadata").WithDescription("Round-trip AOT XML through Microsoft's IMetadataProvider serializer and report anything it drops. Nothing is written. Requires D365FO_BRIDGE_ENABLED=1.");
                b.AddCommand<ValidateFormPatternCommand>("form-pattern").WithDescription("Structural form-pattern validator (FP001-FP010) over AxForm XML — same gate `generate form` enforces.");
                b.AddCommand<RepairFormPatternCommand>("form-pattern-repair").WithDescription("Alias of `form-pattern repair` — auto-repair deterministic structural violations.");
            });

            cfg.AddBranch("label", b =>
            {
                b.SetDescription("Edit *.label.txt resource files in-place.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelCreateCommand>("create").WithDescription("Create or update a label entry.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelUpdateCommand>("update").WithDescription("Correct the text of a label that already exists.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelRenameCommand>("rename").WithDescription("Rename a label key.");
                b.AddCommand<D365FO.Cli.Commands.Label.LabelDeleteCommand>("delete").WithDescription("Delete a label entry.");
            });

            cfg.AddBranch("read", b =>
            {
                b.SetDescription("Read X++ source embedded in AOT XML.");
                b.AddCommand<ReadClassCommand>("class").WithDescription("Read source of an AxClass (optionally a single method).");
                b.AddCommand<ReadTableCommand>("table").WithDescription("Read source of an AxTable's methods.");
                b.AddCommand<ReadFormCommand>("form").WithDescription("Read source of an AxForm's methods.");
                b.AddCommand<ReadViewCommand>("view").WithDescription("Read source of an AxView's methods: the SQL of its computed columns.");
                b.AddCommand<ReadQueryCommand>("query").WithDescription("Read source of an AxQuery's methods.");
                b.AddCommand<ReadEntityCommand>("entity").WithDescription("Read source of a data entity's methods.");
            });

            cfg.AddBranch("index", b =>
            {
                b.SetDescription("Manage the local SQLite metadata index.");
                b.AddCommand<IndexBuildCommand>("build").WithDescription("Create/ensure index database.");
                b.AddCommand<IndexStatusCommand>("status").WithDescription("Report index health.");
                b.AddCommand<IndexExtractCommand>("extract").WithDescription("Walk PACKAGES_PATH and ingest AOT metadata.");
                b.AddCommand<IndexRefreshCommand>("refresh").WithDescription("Incremental extract — skip models whose XMLs haven't changed since last extract.");
                b.AddCommand<IndexSyncCommand>("sync").WithDescription("Re-index ONE model, named directly or by a file inside it — the answer to an edit made outside this tool.");
                b.AddCommand<IndexHistoryCommand>("history").WithDescription("Show recent ExtractionRuns (per-model timings persisted across runs).");
                b.AddCommand<IndexCrossCheckCommand>("cross-check").WithDescription("Report where this tool's catalogs are narrower than the installation.");
                b.AddCommand<IndexOptimizeCommand>("optimize").WithDescription("VACUUM + ANALYZE the index (reclaim space, refresh query-planner stats).");
                b.AddCommand<IndexExportCommand>("export").WithDescription("Export index as a GZip-compressed snapshot for sharing or CI caching.");
                b.AddCommand<IndexImportCommand>("import").WithDescription("Import a GZip-compressed index snapshot.");
            });

            cfg.AddBranch("models", b =>
            {
                b.SetDescription("Inspect indexed models and their descriptor-declared dependencies; create a model and change its descriptor.");
                b.AddCommand<ModelsListCommand>("list").WithDescription("List indexed models (name/publisher/layer/custom).");
                b.AddCommand<ModelsObjectsCommand>("objects").WithDescription("List every indexed object of a model, optionally of one kind, and with --with-methods each class's access and methods with line counts.");
                b.AddCommand<ModelsCreateCommand>("create").WithDescription("Create a model: package folder, model folder and descriptor; --link into PackagesLocalDirectory, --add-to-custom-models.");
                b.AddCommand<ModelsDescriptorCommand>("descriptor").WithDescription("Add or remove module references and InternalsVisibleTo entries in a custom model's descriptor.");
                b.AddCommand<ModelsDepsCommand>("deps").WithDescription("Show dependency graph for a model (depends-on / depended-by).");
                b.AddCommand<ModelsCouplingCommand>("coupling").WithDescription("Coupling metrics (fan-in, fan-out, instability, cycles) over ModelDependencies.");
            });

            cfg.AddBranch("generate", b =>
            {
                b.SetDescription("Scaffold AOT XML skeletons.");
                b.AddCommand<GenerateTableCommand>("table").WithDescription("Create a new AxTable.");
                b.AddCommand<GenerateTableRelationCommand>("table-relation").WithDescription("Derive the table relations a table's EDT references need (BPErrorEDTNotMigrated), marked as migrated EDT relations; --apply-to adds them to the table XML, --migrate also marks existing ones.");
                b.AddCommand<GenerateFindMethodsCommand>("find-methods").WithDescription("Generate the standard static find()/exist()/findRecId() for a table from its unique index; --apply-to merges them into the table XML.");
                b.AddCommand<GenerateClassCommand>("class").WithDescription("Create a new AxClass.");
                b.AddCommand<GenerateCocCommand>("coc").WithDescription("Create a Chain-of-Command extension class.");
                b.AddCommand<GenerateFormCommand>("form").WithDescription("Create an AxForm with a chosen pattern (SimpleList, DetailsMaster, DetailsTransaction, TaskParentChild, Dialog, Lookup, ListPage, Workspace, …).");
                b.AddCommand<GenerateDataSourceMethodCommand>("datasource-method").WithDescription("Add/override a method on a form datasource (form-level SourceCode). Omit --method to list overridable methods.");
                b.AddCommand<GenerateControlMethodCommand>("control-method").WithDescription("Add/override a method on a form control (form-level SourceCode). Omit --method to list overridable methods.");
                b.AddCommand<GenerateFormCloneCommand>("form-clone").WithDescription("Clone an existing AxForm under a new name, optionally re-binding its datasources.");
                b.AddCommand<GenerateSimpleListCommand>("simple-list").WithDescription("(Deprecated) Alias for `generate form --pattern SimpleList`.");
                b.AddCommand<GenerateEntityCommand>("entity").WithDescription("Create an AxDataEntityView over a table.");
                b.AddCommand<GenerateExtensionCommand>("extension").WithDescription("Create a Table/Form/Edt/Enum/View/Query/DataEntityView/Map/Menu/SecurityDuty/SecurityRole/MenuItemDisplay/MenuItemAction/MenuItemOutput extension.");
                b.AddCommand<GenerateEventHandlerCommand>("event-handler").WithDescription("Create an event subscriber class.");
                b.AddCommand<GeneratePrivilegeCommand>("privilege").WithDescription("Create a security privilege over an entry point.");
                b.AddCommand<GenerateDutyCommand>("duty").WithDescription("Create a security duty grouping privileges.");
                b.AddCommand<GenerateRoleCommand>("role").WithDescription("Create an AxSecurityRole or merge duties/privileges into an existing role.");
                b.AddCommand<GenerateReportCommand>("report").WithDescription("Create an AxReport + SrsReportDataProviderBase skeleton (DP class).");
                b.AddCommand<GenerateReportExtensionCommand>("report-extension").WithDescription("Extend a SHIPPED report: dataset (PostHandlerFor/DataEventHandler), custom-design (controller + PrintMgmt delegate), or menu-redirect (post-handler on construct()).");
                b.AddCommand<GenerateSysOperationCommand>("sysoperation").WithDescription("Create a SysOperation DataContract + Service + Controller triplet.");
                b.AddCommand<GenerateNumberSequenceCommand>("number-sequence").WithDescription("Create a NumberSeq module extension, EDT, and form handler.");
                b.AddCommand<GenerateWorkflowCommand>("workflow").WithDescription("Create an AxWorkflowTemplate (workflow type), its approval/task elements, a WorkflowDocument class, and a canSubmitToWorkflow stub.");
                b.AddCommand<GenerateMenuItemCommand>("menu-item").WithDescription("Create an AxMenuItemDisplay, AxMenuItemAction, or AxMenuItemOutput.");
                b.AddCommand<GenerateEdtCommand>("edt").WithDescription("Create an AxEdt Extended Data Type.");
                b.AddCommand<GenerateEnumCommand>("enum").WithDescription("Create an AxEnum base enumeration.");
                b.AddCommand<GenerateQueryCommand>("query").WithDescription("Create an AxQuery with data sources and joins.");
                b.AddCommand<GenerateViewCommand>("view").WithDescription("Create an AxView projecting an AxQuery (bound and computed fields).");
                b.AddCommand<GenerateMapCommand>("map").WithDescription("Create an AxMap: a shared field template mapped onto tables.");
                b.AddCommand<GenerateBusinessEventCommand>("business-event").WithDescription("Scaffold a business event class + contract.");
                b.AddCommand<GenerateCustomServiceCommand>("custom-service").WithDescription("Scaffold an AxService class, XML, and service group.");
                b.AddCommand<GenerateMigrationScriptCommand>("migration-script").WithDescription("Scaffold a SysRunnable data-migration class.");
                b.AddCommand<GenerateRunBaseCommand>("runbase").WithDescription("Scaffold a RunBase/RunBaseBatch class with dialog and pack/unpack.");
                b.AddCommand<GenerateSecurityPolicyCommand>("security-policy").WithDescription("Scaffold an AxSecurityPolicy (XDS) XML.");
                b.AddCommand<GenerateSysTestCommand>("systest").WithDescription("Scaffold an ATL-ready SysTestCase class (Arrange/Act/Assert skeleton).");
                b.AddCommand<GenerateConfigurationKeyCommand>("configuration-key").WithDescription("Create an AxConfigurationKey, optionally under a parent key.");
                b.AddCommand<GenerateFormPartCommand>("form-part").WithDescription("Create an AxFormPart registering a form as a hostable part (info part, fact box, preview pane).");
                b.AddCommand<GenerateLabelFileCommand>("label-file").WithDescription("Create an AxLabelFile manifest for one language and its .label.txt content file.");
                b.AddCommand<GenerateMenuCommand>("menu").WithDescription("Create an AxMenu with sub-menus, menu items, tiles and menu references.");
                b.AddCommand<GenerateResourceCommand>("resource").WithDescription("Create an AxResource manifest for a file shipped in the model (image, XmlDoc, data ...).");
                b.AddCommand<GenerateSkillCommand>("skill").WithDescription("Create an AxSkill built-in business skill: the element, its SKILL.md and resources.");
                b.AddCommand<GenerateTileCommand>("tile").WithDescription("Create an AxTile bound to a menu item (Standard, Count, KPI or Link).");
                b.AddCommand<GenerateWorkflowCategoryCommand>("workflow-category").WithDescription("Create an AxWorkflowCategory under a ModuleAxapta module.");
                b.AddCommand<GenerateCompositeEntityCommand>("composite-entity").WithDescription("Create an AxCompositeDataEntityView bundling root and embedded data entities.");
                b.AddCommand<GenerateLicenseCodeCommand>("license-code").WithDescription("Create an AxLicenseCode, tied to a certificate resource, that configuration keys hang under.");
                b.AddCommand<GenerateMacroDictionaryCommand>("macro-dictionary").WithDescription("Create an AxMacroDictionary whose Source holds #define lines.");
                b.AddCommand<GenerateAggregateMeasurementCommand>("aggregate-measurement").WithDescription("Create an AxAggregateMeasurement with measure groups, measures and the dimensions each group joins.");
                b.AddCommand<GenerateAggregateDimensionCommand>("aggregate-dimension").WithDescription("Create an AxAggregateDimension with a key attribute and regular attributes over a table or view.");
                b.AddCommand<GenerateKpiCommand>("kpi").WithDescription("Create an AxKPI scoring one measure of an aggregate measurement against a goal value or measure.");
                b.AddCommand<GenerateAggregateEntityCommand>("aggregate-entity").WithDescription("Create an AxAggregateDataEntity projecting an aggregate measurement's measures and dimensions.");
            });

            cfg.AddBranch("modify", b =>
            {
                b.SetDescription("Structured, live edits to existing AOT objects via D365FO.Bridge (Windows VM). No on-disk fallback. Writes outside D365FO_CUSTOM_MODELS are redirected to an extension. Every edit is journaled for `d365fo undo`.");
                b.AddCommand<ModifyMethodCommand>("method").WithDescription("Replace the body of an existing method on a class/table/edt/form/data entity.");
                b.AddCommand<ModifyAddMethodCommand>("add-method").WithDescription("Add a new instance or static method to a class/table/form/data entity in a custom model.");
                b.AddCommand<ModifyAddODataActionCommand>("add-odata-action").WithDescription("Add an OData action to a data entity in a custom model: writes the method with its SysODataAction and SysODataCollection attributes.");
                b.AddCommand<ModifyDeclarationCommand>("declaration").WithDescription("Replace the declaration (doc comment, attributes, header, member variables) of a class/table/form/entity, validated like a method edit. An entity also gets its ViewMetadata query declaration when it has none.");
                b.AddCommand<ModifyRemoveMethodCommand>("remove-method").WithDescription("Remove a method from a class/table/form in a custom model.");
                b.AddCommand<ModifyRenameCommand>("rename").WithDescription("Rename a class, table, EDT or base enum in a custom model (file, name and self-references); lists the objects that still use the old name.");
                b.AddCommand<ModifyPropertyCommand>("property").WithDescription("Set a property (Label, ConfigurationKey, TableGroup, …) on a live object.");
                b.AddCommand<ModifyAddFieldCommand>("add-field").WithDescription("Add a field to a live table — concrete AxTableField subtype resolved from the EDT — or a mapped or virtual field to a live data entity.");
                b.AddCommand<ModifyAddEnumValueCommand>("add-enum-value").WithDescription("Add a value to a live base enum; numbered after the highest value unless the enum is positional (UseEnumValue=No).");
                b.AddCommand<ModifyAddControlCommand>("add-control").WithDescription("Add a control to a live form's design, optionally bound to a datasource field or display method.");
                b.AddCommand<ModifyDataSourcePropertyCommand>("datasource-property").WithDescription("Set a property (AllowCreate, AllowDelete, AllowEdit, InsertIfEmpty, LinkType, …) on one data source of a live form, checked against the AxFormDataSource contract.");
                b.AddCommand<ModifyRenameControlCommand>("rename-control").WithDescription("Rename a control of a live form, with its override methods, quick filter and default action references, and formControlStr() in the form's X++; other X++ mentions are reported.");
                b.AddCommand<ModifyControlPropertyCommand>("control-property").WithDescription("Set a property (Caption, Style, Pattern, MenuItemName, …) on one control of a live form, checked against the control type's AOT contract; in a form extension, a control of the base form gets a control modification.");
                b.AddCommand<ModifyDataSourceFieldPropertyCommand>("data-source-field-property").WithDescription("Set a property (AllowEdit, Enabled, Mandatory, Visible, …) on one field of a form datasource, checked against the AOT contract.");
                b.AddCommand<ModifyAddDataSourceCommand>("add-data-source").WithDescription("Add a datasource to a live form, optionally joined to an existing one.");
                b.AddCommand<ModifyAddIndexCommand>("add-index").WithDescription("Add an index to a live table; unique unless --allow-duplicates.");
                b.AddCommand<ModifyAddRelationCommand>("add-relation").WithDescription("Add a relation to a live table over one or more field pairs (--constraint), with an optional name, OnDelete, foreign-key type, fixed-value constraints, cardinalities and Validate=No.");
                b.AddCommand<ModifyAddFieldGroupCommand>("add-field-group").WithDescription("Add a field group to a live table, or fields to one it has (a table extension extends a base group).");
                b.AddCommand<ModifyAddDeleteActionCommand>("add-delete-action").WithDescription("Add a delete action to a live table (Cascade | Restricted | CascadeRestricted | None).");
                b.AddCommand<ModifyIndexPropertyCommand>("index-property").WithDescription("Set or clear a property (AllowDuplicates, Enabled, ConfigurationKey, …) on one index of a live table.");
                b.AddCommand<ModifyEnumValuePropertyCommand>("enum-value-property").WithDescription("Set or clear a property (Label, ConfigurationKey, CountryRegionCodes, …) on one value of a live enum.");
                b.AddCommand<ModifyRelationPropertyCommand>("relation-property").WithDescription("Set or clear a property of an existing relation of a table (Validate, RelatedTableCardinality, OnDelete, …) or data entity (Role, RelatedDataEntityRole, …), checked against the AOT contract.");
                b.AddCommand<ModifyDeleteActionPropertyCommand>("delete-action-property").WithDescription("Set or clear a property (Relation, DeleteAction, …) of an existing delete action of a table, checked against the AOT contract.");
                b.AddCommand<ModifyFieldPropertyCommand>("field-property").WithDescription("Set a property (AllowEdit, AllowEditOnCreate, Mandatory, HelpText, …) on an existing table field, checked against the field's AOT contract.");
                b.AddCommand<ModifyRenameFieldCommand>("rename-field").WithDescription("Rename a table field, rewriting the indexes, field groups and relations that name it.");
                b.AddCommand<ModifyRemoveFieldCommand>("remove-field").WithDescription("Remove a field from a live table.");
                b.AddCommand<ModifyRemoveIndexCommand>("remove-index").WithDescription("Remove an index from a live table.");
                b.AddCommand<ModifyRemoveRelationCommand>("remove-relation").WithDescription("Remove a relation from a live table.");
                b.AddCommand<ModifyRemoveFieldGroupCommand>("remove-field-group").WithDescription("Remove a field group from a live table.");
                b.AddCommand<ModifyRemoveDeleteActionCommand>("remove-delete-action").WithDescription("Remove a delete action, named by its related table.");
                b.AddCommand<ModifyRemoveEnumValueCommand>("remove-enum-value").WithDescription("Remove a value from a live base enum.");
                b.AddCommand<ModifyMoveControlCommand>("move-control").WithDescription("Move a control of a live form after or before a sibling, or into another container.");
                b.AddCommand<ModifyRemoveControlCommand>("remove-control").WithDescription("Remove a control, and everything nested under it, from a live form.");
                b.AddCommand<ModifyAddQueryRangeCommand>("add-query-range").WithDescription("Add a range to an AOT query's datasource.");
                b.AddCommand<ModifyRemoveQueryRangeCommand>("remove-query-range").WithDescription("Remove a range from an AOT query's datasource.");
                b.AddCommand<ModifyAddQueryDataSourceCommand>("add-query-data-source").WithDescription("Add a data source to an AOT query, as its root or joined under another.");
                b.AddCommand<ModifyRemoveQueryDataSourceCommand>("remove-query-data-source").WithDescription("Remove a data source, and the data sources joined under it, from an AOT query.");
                b.AddCommand<ModifyAddQueryFieldCommand>("add-query-field").WithDescription("Add a field to the field list of a data source of an AOT query.");
                b.AddCommand<ModifyRemoveQueryFieldCommand>("remove-query-field").WithDescription("Remove a field from the field list of a data source of an AOT query.");
                b.AddCommand<ModifyAddEntryPointCommand>("add-entry-point").WithDescription("Grant an entry point on a security privilege.");
                b.AddCommand<ModifyAddMenuElementCommand>("add-menu-element").WithDescription("Add a submenu, menu item, tile or menu reference to a menu of a custom model, optionally inside a submenu and after an element.");
                b.AddCommand<ModifyAddEntityMethodGrantCommand>("add-entity-method-grant").WithDescription("Grant Invoke on a data entity method (OData action) in a security privilege.");
                b.AddCommand<ModifyAddEntityPermissionCommand>("add-entity-permission").WithDescription("Grant a data entity in a security privilege, or change its permissions (view, maintain, Read,Update, …).");
                b.AddCommand<ModifyRemoveEntityMethodGrantCommand>("remove-entity-method-grant").WithDescription("Remove a data entity method grant from a security privilege.");
                b.AddCommand<ModifyRemoveEntryPointCommand>("remove-entry-point").WithDescription("Revoke an entry point from a security privilege.");
                b.AddCommand<ModifyAddBpSuppressionCommand>("add-bp-suppression").WithDescription("Add a suppression to a custom model's _BPSuppressions.xml, creating the file when it has none. The moniker must be real and the justification is required.");
                b.AddCommand<ModifyRemoveBpSuppressionCommand>("remove-bp-suppression").WithDescription("Remove a suppression, named by moniker and path, from a custom model's _BPSuppressions.xml.");
                b.AddCommand<ModifyAddFullTextIndexCommand>("add-full-text-index").WithDescription("Add a full-text index to a live table, or to its extension.");
                b.AddCommand<ModifyRemoveFullTextIndexCommand>("remove-full-text-index").WithDescription("Remove a full-text index from a live table.");
                b.AddCommand<ModifyAddMappingCommand>("add-mapping").WithDescription("Map a live table to a map, field by field, or add connections to its mapping.");
                b.AddCommand<ModifyRemoveMappingCommand>("remove-mapping").WithDescription("Remove the mapping of a live table to a map.");
                b.AddCommand<ModifyAddServiceOperationCommand>("add-service-operation").WithDescription("Add an operation to a custom service, calling a method of its service class.");
                b.AddCommand<ModifyServiceOperationPropertyCommand>("service-operation-property").WithDescription("Set or clear a property (SubscriberAccessLevel, Method, EnableIdempotence, …) on one operation of a live custom service.");
                b.AddCommand<ModifyRemoveServiceOperationCommand>("remove-service-operation").WithDescription("Remove an operation from a custom service.");
                b.AddCommand<ModifyAddGroupServiceCommand>("add-group-service").WithDescription("Add a service to a service group.");
                b.AddCommand<ModifyRemoveGroupServiceCommand>("remove-group-service").WithDescription("Remove a service from a service group.");
                b.AddCommand<ModifyAddPrivilegeCommand>("add-privilege").WithDescription("Put a privilege in a security duty, or in a role with --role.");
                b.AddCommand<ModifyRemovePrivilegeCommand>("remove-privilege").WithDescription("Take a privilege out of a security duty, or out of a role with --role.");
                b.AddCommand<ModifyAddDutyCommand>("add-duty").WithDescription("Put a duty in a security role.");
                b.AddCommand<ModifyRemoveDutyCommand>("remove-duty").WithDescription("Take a duty out of a security role.");
                b.AddCommand<ModifyBatchCommand>("batch").WithDescription("Apply several changes to one object in one read-edit-write, or to many objects when each step names its object; --dry-run reports without writing.");
            });

            cfg.AddBranch("analyze", b =>
            {
                b.SetDescription("Cross-check workspace AOT XML against the index.");
                b.AddCommand<AnalyzeCompletenessCommand>("completeness").WithDescription("Report broken EDT, label, security-role references in a project folder.");
                b.AddCommand<AnalyzeIntegrationCommand>("integration").WithDescription("Cross-check data entities for OData / DMF integration readiness.");
                b.AddCommand<AnalyzeImpactCommand>("impact").WithDescription("Change-impact analysis: list all downstream consumers of an AOT object, or with --git <base> or <base>..<head> classify a change set (objects, DB sync level, dependents, tests).");
                b.AddCommand<AnalyzePatternsCommand>("patterns").WithDescription("How a scenario is usually done HERE: the APIs the code around it reaches for, ranked by how many objects use each.");
                b.AddCommand<AnalyzeImplementationsCommand>("implementations").WithDescription("Who else implements this method, with the signature each declared — read before writing an override or a CoC wrapper.");
                b.AddCommand<AnalyzeExtensionHealthCommand>("extension-health").WithDescription("After a platform or application update: which of a model's chain-of-command wrappers, event handlers and object extensions point at something gone or changed.");
                b.AddCommand<AnalyzeCallsCommand>("calls").WithDescription("A tree of one method's callees, read from its X++, and its callers, found by source search, a few levels deep.");
                b.AddCommand<AnalyzeUnusedCommand>("unused").WithDescription("Classes and methods of a model that nothing names: not called, constructed, extended, referenced by metadata or wired as an entry point. Report only, never deletes.");
                b.AddCommand<AnalyzeObsoleteCommand>("obsolete").WithDescription("Where a model's X++ still uses classes and methods marked with the SysObsolete attribute, grouped by member with its message, errors first.");
                b.AddCommand<AnalyzeApiUsageCommand>("api-usage").WithDescription("How an API is actually reached: constructed, called statically, or declared — with the lines that do it.");
            });

            cfg.AddCommand<ReportIntegrationsCommand>("report-integrations").WithDescription("Aggregated report of OData entities, services, business events, workflow types, and batch jobs.");

            cfg.AddBranch("test", b =>
            {
                b.SetDescription("Run D365FO developer tests (Windows VM).");
                b.AddCommand<TestRunCommand>("run").WithDescription("Invoke the platform SysTest console runner (SysTestConsole.exe).");
            });

            cfg.AddBranch("bp", b =>
            {
                b.SetDescription("Best-practice checks (Windows VM).");
                b.AddCommand<BpCheckCommand>("check").WithDescription("Invoke xppbp.");
            });

            cfg.AddBranch("review", b =>
            {
                b.SetDescription("Review utilities (Git-backed).");
                b.AddCommand<ReviewDiffCommand>("diff").WithDescription("Inspect AOT changes vs. a git revision.");
                b.AddCommand<ReviewBranchCommand>("branch").WithDescription("Is this branch complete? Impact, security, labels, projects and lint in one verdict.");
            });

            cfg.AddBranch("daemon", b =>
            {
                b.SetDescription("Long-running JSON-RPC IPC server (named pipe / unix socket).");
                b.AddCommand<DaemonStartCommand>("start").WithDescription("Start the daemon (foreground).");
                b.AddCommand<DaemonStopCommand>("stop").WithDescription("Stop the running daemon.");
                b.AddCommand<DaemonStatusCommand>("status").WithDescription("Report daemon status.");
                b.AddCommand<DaemonWarmupCommand>("warmup").WithDescription("Pre-warm the SQLite page cache for faster first queries.");
            });

            cfg.AddBranch("project", b =>
            {
                b.SetDescription("Visual Studio project (.rnrproj) items.");
                b.AddCommand<D365FO.Cli.Commands.Ops.ProjectAddCommand>("add").WithDescription("List an existing object in a project (Content + Link + Folder entries), once.");
                b.AddCommand<D365FO.Cli.Commands.Ops.ProjectRemoveCommand>("remove").WithDescription("Take an object out of a project; its file is not touched.");
            });

            cfg.AddCommand<D365FO.Cli.Commands.Journal.UndoCommand>("undo").WithDescription("Revert the last N modification-journal entries (create removed, update/delete restored to their exact pre-image).");
            cfg.AddCommand<D365FO.Cli.Commands.Journal.MoveObjectCommand>("move").WithDescription("Move an object's file to another custom model (tf rename / git mv keep its history); --rename gives a class a new name.");
            cfg.AddCommand<D365FO.Cli.Commands.Journal.DeleteObjectCommand>("delete").WithDescription("Delete an AOT object (bridge or on-disk), journaled for `d365fo undo`.");

            cfg.AddBranch("journal", b =>
            {
                b.SetDescription("Inspect the modification journal (issue #113).");
                b.AddCommand<D365FO.Cli.Commands.Journal.JournalListCommand>("list").WithDescription("List journal entries, most-recent-first.");
            });

            cfg.AddBranch("oracle", b =>
            {
                b.SetDescription("Measure the tool against the installation: the checks that judge the validator rather than what it produces.");
                b.AddCommand<OracleSweepCommand>("sweep").WithDescription("Run every rule over every shipped file. The bar is ZERO errors on Microsoft's own code — a rule that fires there is wrong, not strict.");
                b.AddCommand<OracleCensusCommand>("census").WithDescription("What the installation actually writes for one element — the measurement that has to precede a rule.");
                b.AddCommand<OracleMembersCommand>("members").WithDescription("The metadata contract's declared members against the ones shipped files carry: dead declarations one way, catalog drift the other.");
                b.AddCommand<OracleProbeCommand>("probe").WithDescription("Compile ONE artefact with the real xppc — the claim the offline validator cannot make. Windows + a D365FO installation.");
                b.AddCommand<OracleRuntimeCommand>("runtime").WithDescription("Is the SysTest runner wired to a database, and can it tell a pass from a fail? --configure derives the settings from the AOS; --negative-control emits the class that proves discrimination.");
            });

            cfg.AddBranch("eval", b =>
            {
                b.SetDescription("Self-improving agent eval loop: run/score catalog cases against golden metadata (docs/AGENT_EVAL_LOOP.md).");
                b.AddCommand<EvalListCommand>("list").WithDescription("List eval catalog cases.");
                b.AddCommand<EvalRunCommand>("run").WithDescription("Deterministic replay of a case's canonical_args: generate -> validate -> golden diff -> score.");
                b.AddCommand<EvalScoreCommand>("score").WithDescription("Score an already-produced artifact against a case's golden (for agent-driven runs).");
                b.AddCommand<EvalCaptureCommand>("capture").WithDescription("Capture/update a case's golden from a reviewed artifact.");
                b.AddCommand<EvalReportCommand>("report").WithDescription("Aggregate scoreboard over the corpus of run records.");
                b.AddCommand<EvalClustersCommand>("clusters").WithDescription("Rank failure clusters over the corpus of run records.");
                b.AddCommand<EvalCoverageCommand>("coverage").WithDescription("K/E/T coverage taxonomy per AOT family and generate capability; --check gates eval/COVERAGE.md.");
                b.AddCommand<EvalKnowledgeCommand>("knowledge").WithDescription("Turn KNOWLEDGE_GAP / MODEL_ERROR runs into skills/_source topic-edit proposals with corpus provenance.");
                b.AddCommand<EvalVerifyBuildCommand>("verify-build").WithDescription("L3 oracle (Windows + D365FO install): recompile every golden with xppc and persist the verdicts.");
            });

            // The CLI's `get_knowledge` equivalent: the verified skills/_source corpus,
            // embedded in the binary and served per-topic / per-section so an agent
            // without skill-file support can still ground itself.
            cfg.AddBranch("mobile-pattern", b =>
            {
                b.SetDescription("Warehouse scanner screens: which of the two frameworks owns the flow, then how to change it.");
                b.AddCommand<MobilePatternListCommand>("list").WithDescription("The framework decision, then the seven recipes.");
                b.AddCommand<MobilePatternSpecCommand>("spec").WithDescription("One recipe in full, with shipped reference classes to read.");
            });

            cfg.AddBranch("report-pattern", b =>
            {
                b.SetDescription("SSRS report shapes as implementation recipes: object roster, base classes, one scaffold call.");
                b.AddCommand<ReportPatternListCommand>("list").WithDescription("The seven shapes and when each applies.");
                b.AddCommand<ReportPatternSpecCommand>("spec").WithDescription("One shape in full, with shipped reference objects to read.");
            });

            cfg.AddBranch("table-pattern", b =>
            {
                b.SetDescription("Table shape patterns: what each one is for, and what it presets.");
                b.AddCommand<TablePatternListCommand>("list").WithDescription("Every pattern with its TableGroup, when to use it, and its default fields.");
                b.AddCommand<TablePatternSpecCommand>("spec").WithDescription("One pattern in full, with the scaffold call that produces it.");
            });

            cfg.AddBranch("bp-moniker", b =>
            {
                b.SetDescription("Best-Practice rule monikers, from names a real installation declares.");
                b.AddCommand<BpMonikerValidateCommand>("validate").WithDescription("Is this an exact, real moniker? Case-sensitive, as xppbp is.");
                b.AddCommand<BpMonikerSearchCommand>("search").WithDescription("Find the rule covering a scenario, by words in its name, message or description.");
                b.AddCommand<BpMonikerSuppressCommand>("suppress").WithDescription("Render a _BPSuppressions.xml <Diagnostic> block; refuses a moniker the catalog does not know.");
                b.AddCommand<BpMonikerSuppressionsCommand>("suppressions").WithDescription("List a model's BP suppressions, each stale one with why: unknown moniker, object or method gone, a second copy.");
                b.AddCommand<BpMonikerExtractCommand>("extract").WithDescription("Rebuild the catalog from this installation's rule sets and BP rule assemblies.");
            });

            cfg.AddBranch("knowledge", b =>
            {
                b.SetDescription("Verified X++/D365FO knowledge topics (the skills/_source corpus), served per topic or per section.");
                b.AddCommand<KnowledgeListCommand>("list").WithDescription("List knowledge topics with descriptions and token cost.");
                b.AddCommand<KnowledgeGetCommand>("get").WithDescription("Fetch a topic, one of its '##' sections, or just its outline.");
                b.AddCommand<KnowledgeSearchCommand>("search").WithDescription("Rank topic sections against a free-text question.");
                b.AddCommand<KnowledgeAuditCommand>("audit").WithDescription("Prove the corpus itself: every named API resolves against the index (live or snapshot) and every example passes the BP validator.");
            });

            cfg.AddCommand<ExplainErrorCommand>("explain-error").WithDescription("Score xppc/build errors (argument, --file, or stdin) against the fix-hint rules and point at the knowledge topic behind each.");

            cfg.AddCommand<BuildCommand>("build").WithDescription("Compile X++ projects/models with xppc, other projects with MSBuild (Windows VM).");
            cfg.AddCommand<SyncCommand>("sync").WithDescription("Run DB sync (Windows VM).");
            cfg.AddCommand<D365FO.Cli.Commands.Connect.ConnectCommand>("connect").WithDescription("Point an editor's MCP config at a deployed `d365fo-cli-mcp --http` server (probes /health, merges rather than clobbers).");
            cfg.AddCommand<VerifyCommand>("verify").WithDescription("Do the model on disk and its .rnrproj agree? An object the project does not list is never compiled, and nothing else reports it.");
            cfg.AddCommand<DoctorCommand>("doctor").WithDescription("Diagnose environment.");
            cfg.AddCommand<InitCommand>("init").WithDescription("Interactive quickstart: detects PackagesLocalDirectory and prepares the index.");
            cfg.AddCommand<UpdateCommand>("update").WithDescription("Update this installation: an npm installation updates itself, any other is told the step that does it.");
            cfg.AddBranch("skills", b =>
            {
                b.SetDescription("The agent skills this build carries, for Claude and GitHub Copilot.");
                b.AddCommand<SkillsInstallCommand>("install").WithDescription("Write the skills into an X++ repository (.claude/skills, .github/skills/d365fo-cli), or with --personal into your user profile.");
            });

            // Named configuration profiles (#210). Selection itself is the global
            // `--profile <name>` option, peeled off in Program.cs (ProfileArgs).
            cfg.AddBranch("config", b =>
            {
                b.SetDescription("Named configuration profiles: one per D365FO environment/UDE. Select with the global --profile <name>, D365FO_PROFILE, or 'config use'.");
                b.AddCommand<ConfigListCommand>("list").WithDescription("List profiles and which one is active (and why: flag, env var, or settings.json).");
                b.AddCommand<ConfigShowCommand>("show").WithDescription("Show every resolved setting with its source for the active (or named) profile.");
                b.AddCommand<ConfigUseCommand>("use").WithDescription("Persist the default profile in settings.json (--clear to unset).");
                b.AddCommand<ConfigSetCommand>("set").WithDescription("Change one setting in settings.json (or a profile): a value, --add/--remove for list settings, or --unset.");
                b.AddCommand<ConfigCurrentCommand>("current").WithDescription("Print the active profile, where it came from, and its index DB.");
            });
            // UDE platform binding: point the active profile at the platform an XPP config names.
            cfg.AddBranch("platform", b =>
            {
                b.SetDescription("Bind the active profile to the platform version of a unified developer environment (UDE), read from its XPP config.");
                b.AddCommand<PlatformStatusCommand>("status").WithDescription("The newest XPP config of the UDE against what the active profile points at, and the XRef database. Reads only.");
                b.AddCommand<PlatformBindCommand>("bind").WithDescription("Write the packages, bin, model store and XRef paths of an XPP config (the newest by default) into the active profile, plus a version stamp. --dry-run shows the diff.");
            });
            // Read-only SQL against the business database of a development machine.
            cfg.AddBranch("axdb", b =>
            {
                b.SetDescription("The business database (AxDB) of a development machine, read-only.");
                b.AddCommand<AxDbQueryCommand>("query").WithDescription("Run one SELECT with ApplicationIntent=ReadOnly, inside a transaction that is rolled back. Anything but SELECT is refused.");
            });
            // UDE environment: what pac deploys to, from this machine.
            cfg.AddBranch("ude", b =>
            {
                b.SetDescription("The unified developer environment (UDE) seen from this machine: which environment the Power Platform CLI (pac) is connected to, and whether it matches the XPP config.");
                b.AddCommand<UdeStatusCommand>("status").WithDescription("pac's connected environment, this machine's XPP config, whether they match, and whether the endpoint answers. Reads only.");
                b.AddCommand<UdeDeployCommand>("deploy").WithDescription("Deploy X++ packages with pac package deploy --package-type erp. Runs only with --confirm naming the target; --dry-run shows the plan.");
            });
            cfg.AddCommand<StatsCommand>("stats").WithDescription("Aggregate counters over the index (top tables / classes / CoC targets).");
            cfg.AddCommand<LintCommand>("lint").WithDescription("In-process Best-Practice gate over the index.");
            cfg.AddCommand<VersionCommand>("version").WithDescription("Print version information.");
            cfg.AddCommand<AgentPromptCommand>("agent-prompt").WithDescription("Emit LLM system prompt for this CLI.");
            cfg.AddCommand<SchemaCommand>("schema").WithDescription("Emit JSON command manifest.");
            cfg.AddCommand<CompletionCommand>("completion").WithDescription("Emit shell tab-completion script (bash, zsh, powershell).");
        });
        return app;
    }
}
