using System.Text.Json;
using System.Text.Json.Nodes;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Knowledge;

namespace D365FO.Mcp;

/// <summary>
/// Catalog of MCP-exposed tools. Each entry holds:
/// <list type="bullet">
///   <item><description>the MCP tool name agents see (<c>tools/list</c>),</description></item>
///   <item><description>a human description,</description></item>
///   <item><description>a JSON Schema <c>inputSchema</c> so MCP clients render strong UIs,</description></item>
///   <item><description>a thin binder that turns a <c>tools/call</c> params object into
///   a <see cref="ToolHandlers"/> invocation.</description></item>
/// </list>
/// Kept as a hand-written table so the server can publish <c>inputSchema</c>
/// without reflection — important once this ships as a trimmed/AOT binary.
/// </summary>
public static class ToolCatalog
{
    /// <summary>
    /// What a tool does to the world outside the server. Every <see cref="Descriptor"/>
    /// states it, positionally, so a new tool cannot be added without deciding —
    /// the hand-kept write list this replaced missed <c>delete_object</c>,
    /// <c>index_sync</c> and <c>sdlc</c>, and <c>delete_object</c> shipped advertised as
    /// read-only, was dedup-cached, and stayed reachable on a read-only server.
    /// </summary>
    public enum ToolEffect
    {
        /// <summary>Reads only. Safe to dedup-cache and to expose on a shared read-only server.</summary>
        Read,

        /// <summary>
        /// Changes state, but only state the server derives and can rebuild (the index).
        /// Repeating the call is harmless, so it is advertised idempotent and not destructive.
        /// </summary>
        Write,

        /// <summary>
        /// Changes, replaces or removes source the caller owns: AOT XML, label files, live
        /// metadata, the database schema. Advertised destructive so clients confirm first.
        /// A tool whose actions are mixed (<c>labels</c> search vs delete) is classified by its
        /// most dangerous action: clients gate on the tool, not on the call.
        /// </summary>
        Destructive,
    }

    public readonly record struct Descriptor(
        string Name,
        ToolEffect Effect,
        string Description,
        JsonObject InputSchema,
        Func<ToolHandlers, JsonElement, object> Invoke);

    /// <summary>
    /// Run a tool and, when it journaled a write, re-index the model(s) it touched before the
    /// result goes back — so a <c>get_object_info</c> right after <c>generate_object</c> finds the new
    /// object. The result carries <c>data.indexRefreshed</c>. Both transports call this, so stdio and
    /// HTTP behave the same. Turned off by <c>D365FO_AUTO_REFRESH=0</c>.
    /// </summary>
    /// <param name="descriptor">The tool to run.</param>
    /// <param name="handlers">Handlers bound to the index.</param>
    /// <param name="args">The call's arguments.</param>
    /// <param name="freshness">
    /// What <see cref="EnsureFreshBeforeRead"/> did before this call, folded into the result as
    /// <c>freshness</c> and warnings. Null when it did nothing.
    /// </param>
    public static object InvokeWithIndexRefresh(in Descriptor descriptor, ToolHandlers handlers, JsonElement args,
        D365FO.Core.Index.IndexReadFreshness.Outcome? freshness = null)
    {
        using var scope = D365FO.Core.Index.IndexAutoRefresh.BeginScope();
        object raw;
        try
        {
            raw = descriptor.Invoke(handlers, args);
        }
        catch
        {
            // The write may have landed before the throw; the index still has to follow the disk.
            scope.Flush();
            throw;
        }
        if (raw is ToolResult<object> read)
            raw = D365FO.Core.Index.IndexReadFreshness.Attach(read, freshness);
        if (raw is ToolResult<object> listed && WantsRelativePaths(descriptor, args))
            raw = D365FO.Core.Index.RelativeSourcePaths.Apply(listed);
        if (scope.Flush() is { } refreshed && raw is ToolResult<object> result)
            raw = D365FO.Core.Index.IndexAutoRefresh.Attach(result, refreshed);
        // Which profile answered, the same field the CLI envelope carries.
        return raw is ToolResult<object> { Profile: null } answered && ProfileStamp.Current() is { } stamp
            ? answered with { Profile = stamp }
            : raw;
    }

    /// <summary>
    /// Tools that take <c>relativePaths</c>: their list answers repeat an absolute
    /// <c>sourcePath</c> per hit (see <see cref="D365FO.Core.Index.RelativeSourcePaths"/>).
    /// </summary>
    public static readonly IReadOnlySet<string> RelativePathTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "search", "find_references", "extension_info",
    };

    /// <summary>
    /// <c>relativePaths</c> when the call passes it, otherwise <c>D365FO_RELATIVE_PATHS</c>, so a host
    /// turns it on once in the server's environment and a single call can still ask for absolute paths.
    /// </summary>
    internal static bool WantsRelativePaths(in Descriptor descriptor, JsonElement args) =>
        RelativePathTools.Contains(descriptor.Name)
        && Bool(args, RelativePathsArgument, D365FO.Core.Index.RelativeSourcePaths.EnabledBySetting);

    private const string RelativePathsArgument = "relativePaths";

    private const string RelativePathsHelp =
        " `relativePaths: true` makes each hit's file path relative to its packages root and lists the root(s) " +
        "once in `data.sourceRoots` (`sourceRoot` indexes it when there are several); D365FO_RELATIVE_PATHS=1 makes " +
        "it the default, `relativePaths: false` turns it off for one call.";

    /// <summary>
    /// Read tools that answer about the index, the configuration or bundled knowledge rather than
    /// about AOT objects. They skip the read-through check: <c>index_status</c> must report the
    /// staleness it finds, not hide it behind a sync it triggered itself.
    /// </summary>
    public static readonly IReadOnlySet<string> ReadFreshnessExempt = new HashSet<string>(StringComparer.Ordinal)
    {
        "index_status", "index_history", "get_workspace_info", "get_knowledge",
        "explain_build_error", "journal_list",
    };

    /// <summary>
    /// Before a read tool runs, re-sync the custom models that changed on disk since their last
    /// sync (at most once per <c>D365FO_READ_FRESHNESS_TTL</c>, see
    /// <see cref="D365FO.Core.Index.IndexReadFreshness"/>). When a model was synced, the
    /// duplicate-call cache is emptied, since its answers were read from the old rows.
    /// </summary>
    /// <returns>What the check did, for <see cref="InvokeWithIndexRefresh"/> to report, or null for a write tool, an exempt tool, or a check that did not run.</returns>
    public static D365FO.Core.Index.IndexReadFreshness.Outcome? EnsureFreshBeforeRead(in Descriptor descriptor, ToolHandlers handlers)
    {
        if (descriptor.Effect != ToolEffect.Read || ReadFreshnessExempt.Contains(descriptor.Name)) return null;
        D365FO.Core.Index.IndexReadFreshness.Outcome? outcome;
        try
        {
            outcome = D365FO.Core.Index.IndexReadFreshness.EnsureFresh(handlers.DatabasePath);
        }
        catch (Exception ex)
        {
            return D365FO.Core.Index.IndexReadFreshness.Failed(ex);
        }
        if (outcome is { Synced.Count: > 0 }) CallDedup.InvalidateAll();
        return outcome;
    }

    /// <summary>
    /// Tools whose <see cref="Descriptor.Effect"/> is not <see cref="ToolEffect.Read"/>,
    /// derived from the catalog rather than kept by hand. Drives the duplicate-call dedup
    /// exclusion and the cache flush after a write (<see cref="CallDedup"/>), and
    /// <see cref="ServerModeConfig.WriteToolsAreLocal"/>.
    /// </summary>
    public static IReadOnlySet<string> WriteTools => s_writeTools.Value;

    /// <summary>
    /// MCP tool annotations (2025-03-26 spec): a human title plus behaviour
    /// hints, so clients can label runs ("Ran Search Classes") and skip write
    /// confirmations for read-only tools.
    /// </summary>
    public static JsonObject AnnotationsFor(in Descriptor d)
    {
        return new JsonObject
        {
            ["title"] = TitleFor(d.Name),
            ["readOnlyHint"] = d.Effect == ToolEffect.Read,
            ["destructiveHint"] = d.Effect == ToolEffect.Destructive,
            ["idempotentHint"] = d.Effect != ToolEffect.Destructive,
            ["openWorldHint"] = false,
        };
    }

    private static string TitleFor(string name) =>
        string.Join(' ', name.Split('_').Select(w =>
            w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));

    public static IReadOnlyList<Descriptor> All { get; } = new[]
    {
        // ──────────────────────────────────────────────────────────────────
        // Unified tool surface. Each tool dispatches to the underlying
        // ToolHandlers methods via a discriminator (type / objectType / mode /
        // action / include). This mirrors the upstream d365fo-mcp-server
        // consolidation: fewer tools for the agent to choose from, identical
        // coverage. No handler logic changed.
        // ──────────────────────────────────────────────────────────────────

        // ---- Search & discovery ----

        new Descriptor("search", ToolEffect.Read,
            "Unified metadata search across the index. `type` selects the kind: " +
            "class | table | edt | enum | query | view | entity | report | service | workflow | " +
            "business-event | security-policy | configuration-key | tile | workspace | batch-jobs | menu-items | menu-placement | method | object | any. " +
            "`method` finds class and table methods by name and answers `Owner.method`; `any` does not search methods. " +
            "`object` answers \"what is X\": kind, model and file of every object named exactly `query` (an extension by its own name). " +
            "`menu-items` answers \"which menu items open form X\": the Display/Action/Output menu items whose Object is " +
            "exactly `query`, with kind, objectType, label and model. " +
            "`menu-placement` answers \"where is menu item X in the navigation\": each menu holding it after extensions are merged, " +
            "the sub-menu path, and the labelled routes from MainMenu (an object name places each menu item that opens it). " +
            "Pass `queries` (array) to run several searches in one call (batch). Omit `type` (or use `any`) " +
            "for a scope-agnostic search across every kind. `model` filters class/table searches; " +
            "`category` filters business-event searches." + RelativePathsHelp,
            Schema(("type", "string", false), ("query", "string", false), ("queries", "array", false),
                   ("model", "string", false), ("category", "string", false), ("limit", "integer", false),
                   (RelativePathsArgument, "boolean", false)),
            (h, p) =>
            {
                var queries = StrArray(p, "queries");
                if (queries is { Length: > 0 }) return h.BatchSearch(queries, Int(p, "limit", 50));
                var query = Str(p, "query");
                var limit = Int(p, "limit", 50);
                var model = StrOrNull(p, "model");
                return StrOr(p, "type", "any").ToLowerInvariant() switch
                {
                    "class"             => h.SearchClasses(query, model, limit),
                    "table"             => h.SearchTables(query, model, limit),
                    "edt"               => h.SearchEdts(query, limit),
                    "enum"              => h.SearchEnums(query, limit),
                    "query"             => h.SearchQueries(query, limit),
                    "view"              => h.SearchViews(query, limit),
                    "entity" or "data-entity" => h.SearchDataEntities(query, limit),
                    "report"            => h.SearchReports(query, limit),
                    "service"           => h.SearchServices(query, limit),
                    "workflow"          => h.SearchWorkflowTypes(query, limit),
                    "business-event"    => h.SearchBusinessEvents(query, StrOrNull(p, "category"), limit),
                    "security-policy"   => h.SearchSecurityPolicies(query, limit),
                    "configuration-key" => h.SearchConfigurationKeys(query, limit),
                    "tile"              => h.SearchTiles(query, limit),
                    "workspace"         => h.SearchWorkspaces(query, limit),
                    "batch-jobs"        => h.FindBatchJobs(model),
                    "menu-items"        => h.FindMenuItems(query),
                    "menu-placement"    => h.FindMenuPlacement(query),
                    "method"            => h.SearchMethods(query, limit),
                    "object"            => h.FindObject(query),
                    _                   => h.SearchAny(query, limit),
                };
            }),

        new Descriptor("batch_get_info", ToolEffect.Read,
            "Fetch up to 10 objects in one call. Each spec is \"<kind>:<name>\" (kinds: class, table, edt, enum, form, menu, tile, menu-item, query, view, entity, report, service, service-group, role, duty, privilege). `design` includes form control trees; `merged` includes menu extensions. Other kinds are unchanged. One failed lookup never fails the batch.",
            Schema(("objects", "array", true), ("design", "boolean", false), ("merged", "boolean", false)),
            (h, p) => h.BatchGetInfo(StrArray(p, "objects"), Bool(p, "design"), Bool(p, "merged"))),

        // ---- Object info ----

        new Descriptor("get_object_info", ToolEffect.Read,
            "Read one object's full metadata by `objectType`: table | class | map | edt | enum | form | query | view | " +
            "entity | report | service | service-group | menu | tile | privilege | menu-item | business-event | security-policy. " +
            "Names are case-insensitive; the answer has the AOT casing. A kernel type (RecId, CreatedDateTime, NoYes, Common, " +
            "xSession) has no AOT element: the answer is `kernel: true` with its base type where known, not NOT_FOUND. " +
            "A map gives its fields with `baseType`, its mapped tables and its methods. " +
            "`design=true` returns a form's design control tree and is only valid for forms; `merged=true` is only valid for menus. For tables, set exactly one of " +
            "`relations` | `methods` | `indexes` | `deleteActions` to return just that slice instead of the full table, or " +
            "`detail=brief` for a summary (properties, field name/type/EDT, index names and fields, relation names and " +
            "related table) at a fraction of the size — read it first when you only need to know what the table holds. " +
            "`detail=brief` with `methods=true` adds each method's name, static flag, return type and the return type's kind and base type. " +
            "`detail=brief` also works for class (method signatures, inherited methods counted) and form (data sources and their tables). " +
            "An entity's `name` may be its AOT name, PublicEntityName or PublicCollectionName (the OData entity set in a " +
            "URL or an integration error); `matchedOn` says which matched.",
            Schema(("objectType", "string", true), ("name", "string", true),
                   ("relations", "boolean", false), ("methods", "boolean", false),
                   ("indexes", "boolean", false), ("deleteActions", "boolean", false),
                   ("detail", "string", false), ("design", "boolean", false), ("merged", "boolean", false)),
            (h, p) =>
            {
                var name = Str(p, "name");
                var detail = StrOr(p, "detail", "full").ToLowerInvariant();
                if (detail != "full")
                {
                    if (detail != "brief")
                        return D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                            $"Unknown detail '{Str(p, "detail")}'.", "Use detail=brief or detail=full (the default).");
                    var briefType = StrOr(p, "objectType", "").ToLowerInvariant();
                    if (briefType is not ("table" or "class" or "form"))
                        return D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                            $"detail=brief is available for objectType=table, class and form only, not '{Str(p, "objectType")}'.",
                            "Drop detail for this objectType.");
                    var briefMethods = briefType == "table" && Bool(p, "methods");
                    if (Bool(p, "relations") || (Bool(p, "methods") && !briefMethods) || Bool(p, "indexes") || Bool(p, "deleteActions")
                        || Bool(p, "design") || Bool(p, "merged"))
                        return D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                            "detail=brief is a fixed summary shape and combines only with methods=true (tables), not with another slice, design or merged flag.",
                            "Drop detail=brief to read one slice, or drop the other flag to read the summary.");
                    return briefType switch
                    {
                        "class" => h.GetClassBrief(name),
                        "form" => h.GetFormBrief(name),
                        _ => h.GetTableBrief(name, briefMethods),
                    };
                }
                if (Bool(p, "design") || Bool(p, "merged"))
                    return h.GetObjectMetadata(StrOr(p, "objectType", ""), name, Bool(p, "design"), Bool(p, "merged"));
                return StrOr(p, "objectType", "").ToLowerInvariant() switch
                {
                    "table" => Bool(p, "relations")     ? h.GetTableRelations(name)
                             : Bool(p, "methods")       ? h.GetTableMethods(name)
                             : Bool(p, "indexes")       ? h.GetTableIndexes(name)
                             : Bool(p, "deleteActions") ? h.GetTableDeleteActions(name)
                             : h.GetTable(name),
                    "class"                   => h.GetClass(name),
                    "map"                     => h.GetObjectMetadata("map", name),
                    "edt"                     => h.GetEdt(name),
                    "enum"                    => h.GetEnum(name),
                    "form"                    => h.GetForm(name),
                    "menu" or "tile"          => h.GetObjectMetadata(Str(p, "objectType"), name),
                    "privilege"               => h.GetSecurityPrivilege(name),
                    "query"                   => h.GetQuery(name),
                    "view"                    => h.GetView(name),
                    "entity" or "data-entity" => h.GetDataEntity(name),
                    "report"                  => h.GetReport(name),
                    "service"                 => h.GetService(name),
                    "service-group"           => h.GetServiceGroup(name),
                    "menu-item"               => h.GetMenuItem(name),
                    "business-event"          => h.GetBusinessEvent(name),
                    "security-policy"         => h.GetSecurityPolicy(name),
                    _ => D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                            $"Unknown objectType '{Str(p, "objectType")}'.",
                            "Use one of: table, class, map, edt, enum, form, query, view, entity, report, service, service-group, menu, tile, privilege, menu-item, business-event, security-policy."),
                };
            }),

        new Descriptor("get_method", ToolEffect.Read,
            "Read X++ source from the index. `objectType` (class | table | form | view | query | entity, default class), `name`, optional `method`. " +
            "`include` = signature | source | both (default both — signature is the cheap header for CoC planning). " +
            "Omit `method` to list every method's signature. On a form, `method` also takes the owner-qualified " +
            "member name `find_references` reports (`CustTable.init`, `CustTable.AccountNum.modified`, `OkButton.clicked`).",
            Schema(("objectType", "string", false), ("name", "string", true),
                   ("method", "string", false), ("include", "string", false)),
            (h, p) => h.ReadMethod(StrOr(p, "objectType", "class"), Str(p, "name"),
                StrOrNull(p, "method"), StrOr(p, "include", "both"))),

        // ---- Labels ----

        new Descriptor("labels", ToolEffect.Destructive,
            "Unified label operations via `action`: " +
            "search (substring across label files) · fts (ranked FTS5; supports phrases, NEAR, Value: filters) · " +
            "info (all translations of a token like @SYS12345, or one entry by file+language+key) · " +
            "resolve (alias of info) · create (write a key=value; needs file or installTo; " +
            "pass `labels:[{key,value}, …]` for a bulk create with shared top-level fields) · " +
            "update (correct the text of a key that MUST already exist — unlike create, which writes a new entry "
            + "when the key is absent, so a mistyped key in a correction becomes a second label and reports "
            + "success) · rename (rename a key in place) · delete (remove a key and its comment; `installTo` removes it from every language; refused while the model references it unless `force`; `dryRun` previews) · audit (`model`: labels the model uses in "
            + "metadata or X++ that no label file defines, keys missing in some of their file's languages, keys nothing "
            + "uses; `checks` narrows to undefined,untranslated,unused,duplicates, `allModels` counts uses anywhere in the index, "
            + "`limit` caps each list; counts come first; `base` (a git ref) adds `parity`: keys this branch added, changed "
            + "or removed in some languages and not in the others, since the merge base; `checks=duplicates` lists keys with the same text in one "
            + "file and language, and keys defined twice) · prune (`model`: the keys no indexed model uses; a dry run unless dryRun=false, "
            + "`labelFile` narrows to one file, each removed entry is journaled for undo). Values are sanitised unless raw=true.",
            Schema(("action", "string", true), ("query", "string", false), ("token", "string", false),
                   ("languages", "array", false), ("limit", "integer", false), ("raw", "boolean", false),
                   ("file", "string", false), ("language", "string", false), ("key", "string", false),
                   ("value", "string", false), ("overwrite", "boolean", false), ("labels", "array", false),
                   ("installTo", "string", false), ("lang", "string", false), ("labelFile", "string", false),
                   ("oldKey", "string", false), ("newKey", "string", false),
                   // create-input aliases tolerated for clients that guess the schema
                   ("labelId", "string", false), ("text", "string", false), ("label", "string", false),
                   ("model", "string", false), ("labelFileId", "string", false),
                   ("checks", "string", false), ("allModels", "boolean", false), ("path", "string", false),
                   ("dryRun", "boolean", false), ("force", "boolean", false), ("base", "string", false)),
            (h, p) => StrOr(p, "action", "search").ToLowerInvariant() switch
            {
                "audit"  => h.AuditLabels(StrOrNull(p, "model"), StrOrNull(p, "path"), StrOrNull(p, "checks"),
                            Bool(p, "allModels"), Int(p, "limit", 50), StrOrNull(p, "base")),
                "prune"  => h.PruneLabels(StrOrNull(p, "model"), StrOrNull(p, "path"),
                            StrAliasOrNull(p, "labelFile", "labelFileId"), !Bool(p, "dryRun", true), Int(p, "limit", 50)),
                "fts"    => h.SearchLabelsFts(Str(p, "query"), StrArray(p, "languages"), Int(p, "limit", 100), Bool(p, "raw")),
                "info" or "resolve" => StrOrNull(p, "file") is not null
                            ? h.GetLabel(Str(p, "file"), Str(p, "language"), Str(p, "key"), Bool(p, "raw"))
                            : h.ResolveLabel(Str(p, "token"), StrArray(p, "languages"), Bool(p, "raw")),
                // Tolerate the param names MCP clients commonly guess: a scalar
                // text/label for value, model for installTo, language for lang,
                // labelFileId for labelFile. Canonical names still win when both
                // are present.
                // A `labels:[…]` array fans out as a bulk create (shared top-level
                // file/installTo/lang/labelFile/overwrite); otherwise a single create.
                "create" => LabelEntries(p) is { Count: > 0 } entries
                            ? h.CreateLabels(entries, StrOrNull(p, "file"), Bool(p, "overwrite"),
                                StrAliasOrNull(p, "installTo", "model"), StrAliasOrNull(p, "lang", "language"),
                                StrAliasOrNull(p, "labelFile", "labelFileId"))
                            : h.CreateLabel(StrOrNull(p, "file"),
                                StrAlias(p, "key", "labelId"), StrAlias(p, "value", "text", "label"),
                                Bool(p, "overwrite"),
                                StrAliasOrNull(p, "installTo", "model"), StrAliasOrNull(p, "lang", "language"),
                                StrAliasOrNull(p, "labelFile", "labelFileId")),
                "update" => h.UpdateLabel(StrOrNull(p, "file"), StrAlias(p, "key", "labelId"),
                            StrAlias(p, "value", "text", "label"),
                            StrAliasOrNull(p, "installTo", "model"), StrAliasOrNull(p, "lang", "language"),
                            StrAliasOrNull(p, "labelFile", "labelFileId")),
                "rename" => h.RenameLabel(Str(p, "file"), Str(p, "oldKey"), Str(p, "newKey"), Bool(p, "overwrite")),
                "delete" => h.DeleteLabel(StrOrNull(p, "file"), StrAlias(p, "key", "labelId"),
                            StrAliasOrNull(p, "installTo", "model"), StrAliasOrNull(p, "lang", "language"),
                            StrAliasOrNull(p, "labelFile", "labelFileId"), Bool(p, "dryRun"), Bool(p, "force")),
                _        => h.SearchLabels(Str(p, "query"), StrArray(p, "languages"), Int(p, "limit", 100), Bool(p, "raw")),
            }),

        // ---- Security ----

        new Descriptor("security_info", ToolEffect.Read,
            "Security lookup. `mode=artifact` returns a named role/duty/privilege (set `type` = role | duty | privilege, and `name`). " +
            "`mode=coverage` returns which roles → duties → privileges grant access to `object`, extensions included (set `objectKind`, default Menuitem). " +
            "`mode=coverage` with no `object` and a `model` (or `changed=true`, with `repo` and `base`, compared from its merge base with HEAD) checks that every menu item, " +
            "data entity and service operation in scope is reachable from a role (role and duty extensions count), and lists " +
            "each one that is not with `missingLink`: privilege, duty or role. `limit` caps the gaps listed (default 100, 0 = all). " +
            "`mode=any` takes just `name` when you do not know its kind: a role, duty or privilege (in that order), else the coverage " +
            "of the object it names under every entry-point type, menu item and table that secures it.",
            Schema(("mode", "string", true), ("type", "string", false), ("name", "string", false),
                   ("object", "string", false), ("objectKind", "string", false),
                   ("model", "string", false), ("changed", "boolean", false), ("base", "string", false),
                   ("repo", "string", false), ("limit", "integer", false)),
            (h, p) => StrOr(p, "mode", "artifact").ToLowerInvariant() switch
            {
                "coverage" when string.IsNullOrWhiteSpace(StrOrNull(p, "object"))
                    => h.CheckSecurityCoverage(StrOrNull(p, "model"), Bool(p, "changed"), StrOrNull(p, "base"),
                                               StrOrNull(p, "repo"), Int(p, "limit", 100)),
                "coverage" => h.GetSecurity(Str(p, "object"), StrOr(p, "objectKind", "Menuitem")),
                "any"      => h.ResolveSecurityName(StrOr(p, "name", StrOr(p, "object", ""))),
                _ => StrOr(p, "type", "role").ToLowerInvariant() switch
                {
                    "duty"      => h.GetSecurityDuty(Str(p, "name")),
                    "privilege" => h.GetSecurityPrivilege(Str(p, "name")),
                    _           => h.GetSecurityRole(Str(p, "name")),
                },
            }),

        // ---- Extensions & handlers ----

        new Descriptor("extension_info", ToolEffect.Read,
            "D365FO extensibility analyzer. Pick a `mode`: " +
            "coc (Chain-of-Command extensions for `target` class, optionally scoped to `method`) · " +
            "events (handlers bound to `target`: SubscribesTo, DataEventHandler, Form/FormDataSource/FormDataField/FormControlEventHandler, " +
            "PreHandlerFor and PostHandlerFor, any casing; set `objectType` to the kind: Delegate, Table, Form, FormDataSource, " +
            "FormDataField, FormControl or Method) · " +
            "table-merge (all TableExtensions targeting `target` table + the effective merged schema: base fields, " +
            "indexes, relations and field groups with every extension folded in, each member labelled with the " +
            "object that contributes it; reports any extension whose file could not be read rather than dropping it) · " +
            "points (the extensions targeting `target`: Table, Form, Edt, Enum, View, Map, Menu, Query, DataEntityView, MenuItemDisplay/Action/Output, WorkflowTemplate/Approval/Task; filter with `kind`) · " +
            "strategy (enumerate existing extensions/handlers/CoC on `target` and recommend the least-invasive change). " +
            "Use before writing any extension to check for conflicts and pick the right mechanism. " +
            "`target` may be the base object (CustTable) or the full extension name (CustTable.Extension) — both resolve to the base. " +
            "coc and events return at most `limit` rows (default 100, 0 = all), with `total` when cut." + RelativePathsHelp,
            Schema(("mode", "string", true), ("target", "string", true),
                   ("method", "string", false), ("objectType", "string", false), ("kind", "string", false),
                   ("limit", "integer", false), (RelativePathsArgument, "boolean", false)),
            (h, p) => StrOr(p, "mode", "").ToLowerInvariant() switch
            {
                "coc"         => h.FindCoc(Str(p, "target"), StrOrNull(p, "method"), Int(p, "limit", ToolHandlers.DefaultListLimit)),
                "events"      => h.FindEventSubscribers(Str(p, "target"), StrOrNull(p, "objectType"), Int(p, "limit", ToolHandlers.DefaultListLimit)),
                "table-merge" => h.GetTableExtensionInfo(Str(p, "target")),
                "points"      => h.FindExtensions(Str(p, "target"), StrOrNull(p, "kind")),
                "strategy"    => h.AnalyzeExtensionPoints(Str(p, "target")),
                _ => D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                        $"Unknown mode '{Str(p, "mode")}' for extension_info.",
                        "Use one of: coc, events, table-merge, points, strategy."),
            }),

        new Descriptor("find_references", ToolEffect.Read,
            "Where a symbol is used. Default: text scan of indexed X++ source — `kind` (class/table/form/dataentity/view/map) and " +
            "`model` narrow it. Without `model` the scope is the models with source indexed plus the custom " +
            "models; `allModels: true` also scans every other model from disk (minutes on a full installation). " +
            "`coverage` names what was answered from the index, from disk, and not searched. `Owner.member` " +
            "searches the member and keeps methods that also mention Owner (text-based, flagged in `match`). " +
            "A label (`@SYS12345`, `@File:Key`) also returns `properties`: the metadata properties that hold it " +
            "(Label, HelpText, a control's Text …) with object, element and model. " +
            "`structural: true`: where the object is referenced in metadata, from the index with no build — form/query " +
            "data sources, relations, field EDTs, EDT/class extends, menu item objects, privilege entry points and grants, " +
            "extensions, CoC, event handlers, services, reports; `kind` filters the referencing kind (Form, Query, " +
            "MenuItem, Security…), `model` the referencing model; complete `byVia`/`byKind` counts come first. " +
            "`xref: true`: the compiler's cross-reference (DYNAMICSXREFDB) — complete and compiler-resolved, " +
            "`kind` is a reference kind (Call/Type/Extends/Implements/Property/Attribute/…), no `model`/`allModels`; `Owner.member` " +
            "(also `Enum::Value`, `Form.DataSource.method`) scopes to one member, and `resolved: false` means the database " +
            "has no such name. Returns one row per " +
            "referencing object (`limit` caps objects, default 200; in the text scan 0 = all and custom models come " +
            "first, while xref and structural read 0 as 200; a cut answer says `truncated: true`); `lines: N` returns one row per method with " +
            "up to N sample lines (xref: one row per reference with line/column)." + RelativePathsHelp,
            Schema(("name", "string", true), ("kind", "string", false), ("model", "string", false), ("limit", "integer", false),
                   ("lines", "integer", false), ("allModels", "boolean", false), ("xref", "boolean", false),
                   ("structural", "boolean", false), (RelativePathsArgument, "boolean", false)),
            (h, p) => h.FindReferences(Str(p, "name"), StrOrNull(p, "kind"), StrOrNull(p, "model"), Int(p, "limit", 200),
                                       Int(p, "lines", 0), Bool(p, "xref"), Bool(p, "allModels"), Bool(p, "structural"))),

        new Descriptor("find_tables_by_field", ToolEffect.Read,
            "Which tables declare a field named `name` (or whose field uses an EDT named `name`) — exact match. " +
            "Use this for 'which tables contain field X' questions. Do NOT use find_references or relation lookups for " +
            "this — those answer source-code usage / FK-relation targets, not a table's own field list, and will " +
            "return an inflated, semantically-wrong result set.",
            Schema(("name", "string", true), ("model", "string", false), ("limit", "integer", false)),
            (h, p) => h.FindTablesByField(Str(p, "name"), StrOrNull(p, "model"), Int(p, "limit", 200))),

        new Descriptor("validate", ToolEffect.Read,
            "Check an artifact before it is written. `mode`:\n" +
            "• xpp — the offline X++/XML best-practice validator (SEL/COC/BP/FN/TTS/CS/ATTR/EXT/KW/RPT + " +
            "XML001-XML015), 40+ compiler-grounded rules. `codeType` " +
            "xpp | xml-table | xml-report | xml-any, auto-detected when omitted. The team rule packs (`.d365fo/rules/*.json`, " +
            "D365FO_LINT_RULES_PATH) load as for `lint`: their overrides set rule severities and their rules of the document's kind run too.\n" +
            "• references — every identifier in the code must exist in the index; the anti-hallucination gate. " +
            "Requires an index.\n" +
            "• form-pattern — structural AxForm pattern rules FP001-FP011, the same gate generate_object(form) enforces.\n" +
            "• metadata-shape — judges AOT XML against the serialization contract the AOT reader is generated from. " +
            "Inside the document: XML007 (a member the type does not declare, silently dropped on read), XML008 " +
            "(a value outside its enum, which stops the read outright) and XML015 (an AxTable OperationalDomain " +
            "written after a member the reader reads later, also dropped on read). The root itself: XML009 (names no AOT type), " +
            "XML010 (abstract root with no concrete i:type), XML011 (missing xmlns:i), XML012 (wrong contract " +
            "namespace). Every AOT family, not just tables. Needs no bridge and no VM.\n" +
            "\u2022 metadata \u2014 the provider's own verdict: round-trips `code` through Microsoft's " +
            "IMetadataProvider serializer and reports every member it drops on the way in. Nothing is written. " +
            "Requires D365FO_BRIDGE_ENABLED=1 on a machine with the metadata assemblies; without them it " +
            "returns skipped rather than a verdict it cannot support. `kind` hints the type when the root " +
            "element alone cannot resolve it.",
            Schema(("mode", "string", true), ("code", "string", true),
                   ("context", "string", false), ("codeType", "string", false), ("kind", "string", false)),
            (h, p) => StrOr(p, "mode", "").ToLowerInvariant() is "metadata" or "metadata-provider"
                      ? h.ValidateMetadata(StrOrNull(p, "kind"), Str(p, "code"))
                      : h.Validate(Str(p, "mode"), Str(p, "code"), StrOrNull(p, "context"), StrOrNull(p, "codeType"))),

        new Descriptor("validate_object_naming", ToolEffect.Read,
            "Static naming-rule check (PascalCase, length, character set, extension suffix, optional publisher prefix). No index access required.",
            Schema(("kind", "string", true), ("name", "string", true), ("prefix", "string", false)),
            (h, p) => h.ValidateObjectNaming(Str(p, "kind"), Str(p, "name"), StrOrNull(p, "prefix"))),

        new Descriptor("get_workspace_info", ToolEffect.Read,
            "Return the effective configuration in use (paths, custom-model patterns, label languages). Each "
            + "D365FO_* key resolves via CLI flag → environment variable → settings.json → default. "
            + "`changes=true` answers a different question with the same tool: what has changed in the working "
            + "tree (`git diff` over `repo`, default the current directory, which may be the repository root, a "
            + "subfolder or a linked worktree, from `baseRev` to `headRev`) plus a "
            + "cheap rule pass over the changed AOT XML — fields with no EDT or label, hard-coded strings, "
            + "dynamic query construction. Shallow on purpose: it tells you whether a build or a BP check is "
            + "worth its minutes, and says plainly when the directory is not a git work tree. "
            + "`metadata=true` also round-trips every changed AOT file through Microsoft's metadata provider "
            + "(the `validate` mode=metadata check) and reports, per file, the members it dropped on read "
            + "(METADATA_ROUNDTRIP), such as a member written after one the reader reads later. Needs the "
            + "bridge. Without it `metadata.skipped` is true with the reason and the fix. "
            + "`review=branch` asks whether the branch is complete: from the merge base of `baseRev` (required) "
            + "and HEAD to the working tree, it runs the change-set impact, security coverage of the changed "
            + "entry points, label parity across languages, project membership (`projects`: a folder or .sln "
            + "of .rnrproj files, else beside each model folder) and lint on the changed objects, and answers "
            + "`ready` with the `blocking` items and one section per check, each with its own ok, counts and "
            + "warnings. `model` narrows it to one model, `limit` caps the lists.",
            Schema(("changes", "boolean", false), ("repo", "string", false),
                   ("baseRev", "string", false), ("headRev", "string", false), ("metadata", "boolean", false),
                   ("review", "string", false), ("model", "string", false),
                   ("projects", "string", false), ("limit", "integer", false)),
            (h, p) => StrOrNull(p, "review") is { } review
                      ? h.ReviewBranch(review, StrOrNull(p, "headRev"), StrOrNull(p, "repo"), StrOrNull(p, "baseRev"),
                            StrOrNull(p, "model"), StrOrNull(p, "projects"), Int(p, "limit", 50))
                      : Bool(p, "changes")
                      ? D365FO.Core.Analysis.WorkspaceReview.Diff(
                            StrOrNull(p, "repo"), StrOr(p, "baseRev", "HEAD"), StrOrNull(p, "headRev"),
                            Bool(p, "metadata"))
                      : h.GetWorkspaceInfo()),

        // ---- Knowledge ----

        new Descriptor("get_knowledge", ToolEffect.Read,
            "Verified X++/D365FO knowledge topics (the same corpus the d365fo skill files ship, checked against a " +
            "live D365FO dev VM). `action=list` returns the catalog with each topic's section count and token cost; " +
            "`action=get` returns one topic by `topic` id (`section` narrows to one '##' section, `outline=true` " +
            "returns only headings); `action=search` ranks sections across the corpus against a free-text `query`. " +
            "Prefer search → get(section) over fetching whole topics — a full topic can run to 2.5k tokens.\n" +
            "`kind=bp-moniker` switches to the Best-Practice rule catalog, whose names come from the AxRuleSet " +
            "files and BP rule assemblies of a real installation and are NEVER inferred: `action=validate` " +
            "(is `moniker` an exact, real rule? matched case-sensitively, as xppbp is — a case-only miss is " +
            "answered with the right casing) · `action=search` (which rule covers `query`; every word must appear " +
            "in the name, message or description, so a scenario can be described in words the rule name does not " +
            "contain; `canonicalOnly` drops the rule-assembly strings no rule set declares) · `action=suppress` " +
            "(render the `_BPSuppressions.xml` <Diagnostic> block for `moniker` at dynamics:// `path`, with " +
            "`justification`, `message` and `severity`; refused for a moniker the catalog does not know, because " +
            "a suppression naming a rule that does not exist suppresses nothing while looking deliberate) · " +
            "`action=suppressions` (the suppressions in `model`'s _BPSuppressions.xml, each stale one with its reason: " +
            "unknown moniker, object or method gone, a second copy; `stale=true` lists only those).\n" +
            "`kind=tool` returns the per-objectType / per-action parameter reference of generate_object and " +
            "modify_object: `topic` the tool, `section` the objectType or action (omit both for the section list).",
            Schema(("kind", "string", false), ("action", "string", false), ("topic", "string", false),
                   ("section", "string", false), ("query", "string", false), ("limit", "integer", false),
                   ("outline", "boolean", false), ("moniker", "string", false), ("path", "string", false),
                   ("justification", "string", false), ("message", "string", false),
                   ("severity", "string", false), ("canonicalOnly", "boolean", false),
                   ("model", "string", false), ("stale", "boolean", false)),
            (h, p) => StrOr(p, "kind", "knowledge").ToLowerInvariant() switch
            {
                "bp-moniker" or "bp" => StrOr(p, "action", "validate").ToLowerInvariant() switch
                {
                    "search"   => BpMonikerAnswers.Search(Str(p, "query"), Int(p, "limit", 20), Bool(p, "canonicalOnly")),
                    "suppressions" => h.BpSuppressions(Str(p, "model"), Bool(p, "stale")),
                    "suppress" => BpMonikerAnswers.Suppress(Str(p, "moniker"), StrOrNull(p, "path"),
                                    StrOrNull(p, "message"), StrOrNull(p, "justification"),
                                    StrOr(p, "severity", "Warning")),
                    _          => BpMonikerAnswers.Validate(Str(p, "moniker")),
                },
                "tool" => ToolReference.Answer(StrOrNull(p, "topic"), StrOrNull(p, "section")),
                _ => h.GetKnowledge(StrOr(p, "action", "list"), StrOrNull(p, "topic"), StrOrNull(p, "section"),
                                    StrOrNull(p, "query"), Int(p, "limit", 10), Bool(p, "outline")),
            }),

        new Descriptor("explain_build_error", ToolEffect.Read,
            "Score xppc / MSBuild output against the fix-hint rules and return ranked, machine-identified causes " +
            "(rule id + fix + the `get_knowledge` topic behind it). Offline — needs no VM or index, so it works on " +
            "a log pasted by the user. Pass the whole log; structured `dynamics://` lines are parsed per-diagnostic, " +
            "a bare message is scored as-is. Messages matching no rule are returned verbatim rather than guessed at.",
            Schema(("log", "string", true), ("all", "boolean", false)),
            (h, p) => h.ExplainBuildError(Str(p, "log"), Bool(p, "all"))),

        // ---- Object patterns ----

        new Descriptor("object_patterns", ToolEffect.Read,
            "Pattern catalog + structural validator, selected by `domain` (default form). " +
            "`domain=form`: spec (catalog spec for a pattern/sub-pattern — versions, when-to-use, reference forms, " +
            "lifecycle; omit `name` to list all) · validate (structural validator FP001-FP011 over complete AxForm " +
            "`xml` — the same gate `generate_object(objectType=form)` enforces before writing) · " +
            "repair (apply the deterministic fixes for those violations — missing required controls, control order, " +
            "PatternVersion, pattern-default properties, unambiguous sub-patterns — and return the repaired `xml` " +
            "plus what it refused to change; pass `name` to adopt an unpatterned form into a pattern, `control` to " +
            "repair only that control's subtree and leave the rest of the form untouched) · " +
            "analyze (mine the INDEXED forms rather than the catalog: no filter returns the pattern histogram, " +
            "`pattern`/`table` filter it, `similarTo` returns the peers of one form — the reference forms worth " +
            "cloning). " +
            "`domain=table`: list (every pattern with its TableGroup, when to use it, its default fields, and the " +
            "storage choices) · spec (one pattern by `name`, including the scaffold call that produces it). " +
            "`domain=report`: list · spec — the seven SSRS shapes as recipes; there is no pattern XML to validate " +
            "a report against, so each is an object roster, base classes, one scaffold call and the checks to run. " +
            "`domain=mobile-app`: list (leads with the framework decision — ProcessGuide vs the legacy " +
            "WHSWorkExecuteDisplay hierarchy, which is a rewrite to get wrong; `framework` filters) · spec — " +
            "warehouse scanner screens.",
            Schema(("domain", "string", false), ("action", "string", true), ("name", "string", false),
                   ("xml", "string", false), ("pattern", "string", false), ("table", "string", false),
                   ("similarTo", "string", false), ("model", "string", false), ("framework", "string", false),
                   ("limit", "integer", false), ("control", "string", false)),
            (h, p) => StrOr(p, "domain", "form").ToLowerInvariant() switch
            {
                "form" => StrOr(p, "action", "spec").ToLowerInvariant() switch
                {
                    "validate" => h.ValidateFormPattern(Str(p, "xml")),
                    "repair"   => h.RepairFormPattern(Str(p, "xml"), StrOrNull(p, "name"), StrOrNull(p, "control")),
                    "analyze"  => h.AnalyzeFormPatterns(StrOrNull(p, "pattern"), StrOrNull(p, "table"),
                                    StrOrNull(p, "similarTo"), StrOrNull(p, "model"), Int(p, "limit", 50)),
                    _          => h.GetFormPatternSpec(StrOrNull(p, "name")),
                },
                "table" => StrOr(p, "action", "list").ToLowerInvariant() switch
                {
                    "spec" => PatternCatalogAnswers.TableSpec(StrOr(p, "name", Str(p, "pattern"))),
                    _      => PatternCatalogAnswers.TableList(),
                },
                "report" => StrOr(p, "action", "list").ToLowerInvariant() switch
                {
                    "spec" => PatternCatalogAnswers.ReportSpec(StrOr(p, "name", Str(p, "pattern"))),
                    _      => PatternCatalogAnswers.ReportList(),
                },
                "mobile-app" or "mobile" => StrOr(p, "action", "list").ToLowerInvariant() switch
                {
                    "spec" => PatternCatalogAnswers.MobileSpec(StrOr(p, "name", Str(p, "pattern"))),
                    _      => PatternCatalogAnswers.MobileList(StrOrNull(p, "framework")),
                },
                _ => D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                        $"Unsupported domain '{Str(p, "domain")}' for object_patterns.",
                        "Use one of: form, table, report, mobile-app."),
            }),

        // ---- Generation ----

        new Descriptor("generate_object", ToolEffect.Destructive,
            "Scaffold an AOT object from `objectType`. WRITE to disk (needs `installTo` model or `out` path): "
            + "table · class · coc · form · skill (AxSkill with its SKILL.md). XML-only, no file written: edt · enum · query · sysoperation · "
            + "business-event · runbase · security-policy · menu-item · privilege · duty · role · entity · extension · "
            + "event-handler · view · map · systest · migration-script · custom-service · number-sequence · workflow · "
            + "report · report-extension · find-methods · table-relation · form-clone · datasource-method · "
            + "control-method · configuration-key · form-part · label-file · menu · resource · tile · "
            + "workflow-category · composite-entity · aggregate-entity · kpi · aggregate-measurement · aggregate-dimension · license-code · macro-dictionary. Writes run the grounding gate (findings in "
            + "`grounding`; under D365FO_GROUNDING_ENFORCE=true pass a `groundingToken` from `prepare`). Each "
            + "objectType reads different parameters, several with a value format of their own (`fields` "
            + "\"<name>:<edt>[:mandatory]\" for a table): fetch them before the call with "
            + "get_knowledge(kind=tool, topic=generate_object, section=<objectType>).",
            Schema(("objectType", "string", true), ("name", "string", false), ("label", "string", false),
                   ("fields", "array", false), ("pattern", "string", false),
                   ("extends", "string", false), ("nonFinal", "boolean", false), ("access", "string", false), ("abstract", "boolean", false), ("summary", "string", false),
                   ("attributes", "array", false), ("members", "array", false),
                   ("target", "string", false), ("methods", "array", false), ("allowStub", "boolean", false), ("targetKind", "string", false),
                   ("table", "string", false), ("caption", "string", false), ("linesTable", "string", false), ("linesFields", "array", false),
                   ("size", "integer", false), ("values", "array", false),
                   ("rootTable", "string", false), ("executionMode", "string", false),
                   ("contractName", "string", false), ("category", "string", false), ("batch", "boolean", false),
                   ("constrainedTable", "string", false), ("policyQuery", "string", false),
                   ("objectName", "string", false), ("menuKind", "string", false), ("objectTypeTarget", "string", false),
                   ("neededPermission", "string", false), ("entryPoint", "string", false), ("entryKind", "string", false), ("entryMethod", "string", false),
                   ("access", "string", false), ("dataEntity", "string", false),
                   ("dataEntityAccess", "string", false), ("dataEntityMethods", "array", false), ("privileges", "array", false),
                   ("duties", "array", false), ("entityCategory", "string", false),
                   ("extensionKind", "string", false), ("suffix", "string", false), ("propertyModifications", "array", false),
                   ("sourceKind", "string", false), ("sourceObject", "string", false), ("event", "string", false),
                   ("method", "string", false), ("computed", "array", false), ("configurationKey", "string", false),
                   ("mapTo", "array", false), ("dataAreaId", "string", false), ("atl", "boolean", false),
                   ("targetClass", "string", false), ("targetTable", "string", false), ("methods", "array", false),
                   ("sourceTable", "string", false), ("mode", "string", false), ("batchSize", "integer", false),
                   ("className", "string", false), ("externalName", "string", false), ("groupName", "string", false),
                   ("operationSpecs", "array", false), ("contractParam", "string", false), ("subscriberAccess", "string", false),
                   ("edt", "string", false), ("edtLabel", "string", false), ("scope", "string", false),
                   ("approvalName", "string", false), ("taskName", "string", false),
                   ("documentMenuItem", "string", false), ("submitMenuItem", "string", false),
                   ("documentClass", "string", false), ("query", "string", false),
                   ("dpClass", "string", false), ("tmpTable", "string", false), ("datasetName", "string", false),
                   ("parameters", "array", false), ("preProcess", "boolean", false),
                   ("controllerType", "string", false), ("uiBuilder", "boolean", false),
                   ("datasetAccessor", "string", false), ("report", "string", false), ("design", "string", false),
                   ("documentType", "string", false), ("baseController", "string", false),
                   ("controller", "string", false), ("keys", "array", false),
                   ("noExists", "boolean", false), ("noFindRecId", "boolean", false),
                   ("existName", "string", false), ("var", "string", false),
                   ("from", "string", false), ("rebind", "array", false), ("removeStaleControls", "boolean", false), ("form", "string", false),
                   ("dataSource", "string", false), ("control", "string", false), ("returnType", "string", false),
                   ("body", "string", false),
                   ("parentKey", "string", false), ("licenseCode", "string", false), ("description", "string", false),
                   ("disabledByDefault", "boolean", false), ("language", "string", false), ("model", "string", false),
                   ("entries", "array", false), ("submenus", "array", false), ("items", "array", false),
                   ("tiles", "array", false), ("menuRefs", "array", false), ("inContentArea", "boolean", false),
                   ("setCompany", "boolean", false), ("fileName", "string", false), ("resourceType", "string", false),
                   ("menuItem", "string", false), ("menuItemType", "string", false), ("tileType", "string", false),
                   ("tileSize", "string", false), ("url", "string", false),
                   ("helpText", "string", false), ("image", "string", false), ("display", "string", false),
                   ("kpi", "string", false), ("module", "string", false), ("roots", "array", false),
                   ("position", "string", false), ("after", "string", false),
                   ("embedded", "array", false), ("tags", "string", false), ("modules", "string", false),
                   ("measurement", "string", false), ("measures", "array", false), ("dimensions", "array", false),
                   ("measureGroup", "string", false), ("measure", "string", false), ("goal", "string", false),
                   ("goalMeasure", "string", false), ("goalMeasureGroup", "string", false), ("scoringPattern", "string", false),
                   ("thresholdType", "string", false), ("goodThreshold", "string", false), ("badThreshold", "string", false),
                   ("refreshFrequency", "string", false), ("ranges", "array", false), ("goalRanges", "array", false),
                   ("trends", "array", false),
                   ("instructions", "string", false), ("instructionsFile", "string", false),
                   ("resources", "object-array", false), ("featureClass", "string", false), ("package", "string", false),
                   ("measureGroups", "array", false),
                   ("certificate", "string", false), ("publicKey", "string", false), ("licenseGroup", "string", false),
                   ("licenseType", "string", false), ("prerequisites", "array", false),
                   ("defines", "array", false),
                   ("installTo", "string", false), ("out", "string", false), ("overwrite", "boolean", false),
                   ("groundingToken", "string", false)),
            (h, p) => StrOr(p, "objectType", "").ToLowerInvariant() switch
            {
                // Write-to-disk objectTypes.
                "class" => h.GenerateClass(Str(p, "name"), StrOrNull(p, "extends"), Bool(p, "nonFinal"),
                            StrOrNull(p, "installTo"), StrOrNull(p, "out"), Bool(p, "overwrite"),
                            StrOrNull(p, "groundingToken"), StrOrNull(p, "summary"),
                            StrArray(p, "attributes"), StrArray(p, "members"),
                            StrOrNull(p, "access"), Bool(p, "abstract")),
                "coc"   => h.GenerateCoc(Str(p, "target"), StrArray(p, "methods") ?? Array.Empty<string>(),
                            StrOrNull(p, "installTo"), StrOrNull(p, "out"), Bool(p, "overwrite"),
                            StrOrNull(p, "groundingToken"), StrOrNull(p, "name"), StrOrNull(p, "suffix"),
                            Bool(p, "allowStub"), StrOrNull(p, "targetKind")),
                "form"  => h.GenerateForm(Str(p, "name"), StrOrNull(p, "table"), StrOrNull(p, "pattern"),
                            StrOrNull(p, "caption"), StrArray(p, "fields"), StrOrNull(p, "linesTable"),
                            StrOrNull(p, "installTo"), StrOrNull(p, "out"), Bool(p, "overwrite"),
                            StrOrNull(p, "groundingToken"), StrArray(p, "linesFields")),
                "table" => h.GenerateTable(Str(p, "name"), StrOrNull(p, "label"), StrArray(p, "fields"),
                            StrOrNull(p, "pattern"), StrOrNull(p, "installTo"), StrOrNull(p, "out"), Bool(p, "overwrite"),
                            StrOrNull(p, "groundingToken")),
                // XML-only objectTypes.
                "edt"             => h.GenerateEdt(Str(p, "name"), StrOrNull(p, "extends"), StrOrNull(p, "label"), Int(p, "size", 0)),
                "enum"            => h.GenerateEnum(Str(p, "name"), StrOrNull(p, "label"), StrArray(p, "values")),
                "query"           => h.GenerateQuery(Str(p, "name"), Str(p, "rootTable"), StrOrNull(p, "label")),
                "sysoperation"    => h.GenerateSysOperation(Str(p, "name"), StrOr(p, "executionMode", "Synchronous")),
                "business-event"  => h.GenerateBusinessEvent(Str(p, "name"), StrOrNull(p, "contractName"), StrOr(p, "category", "Custom")),
                "runbase"         => h.GenerateRunBase(Str(p, "name"), Bool(p, "batch")),
                "security-policy" => h.GenerateSecurityPolicy(Str(p, "name"), Str(p, "constrainedTable"), StrOrNull(p, "policyQuery")),
                "menu-item"       => h.GenerateMenuItem(Str(p, "name"), Str(p, "objectName"), StrOr(p, "menuKind", "Display"),
                                        StrOr(p, "objectTypeTarget", "Form"), StrOrNull(p, "label"), StrOrNull(p, "neededPermission")),
                "privilege"       => h.GeneratePrivilege(Str(p, "name"), StrOrNull(p, "entryPoint"), StrOrNull(p, "entryKind"),
                                        StrOrNull(p, "access"), StrOrNull(p, "label"), StrOrNull(p, "dataEntity"),
                                        StrOrNull(p, "dataEntityAccess"), StrArray(p, "dataEntityMethods"), StrOrNull(p, "entryMethod")),
                "duty"            => h.GenerateDuty(Str(p, "name"), StrArray(p, "privileges"), StrOrNull(p, "label")),
                "role"            => h.GenerateRole(Str(p, "name"), StrArray(p, "duties"), StrArray(p, "privileges"), StrOrNull(p, "label")),
                "entity"          => h.GenerateEntity(Str(p, "name"), Str(p, "table"), StrArray(p, "fields"), StrOrNull(p, "entityCategory")),
                "extension"       => h.GenerateExtension(Str(p, "extensionKind"), Str(p, "target"), StrOrNull(p, "suffix"),
                                        StrArray(p, "submenus"), StrArray(p, "items"), StrArray(p, "tiles"), StrArray(p, "menuRefs"),
                                        Bool(p, "inContentArea"), StrOrNull(p, "position"), StrOrNull(p, "after"),
                                        StrArray(p, "propertyModifications")),
                "event-handler"   => h.GenerateEventHandler(Str(p, "name"), StrOrNull(p, "sourceKind"),
                                        StrOrNull(p, "sourceObject"), StrOrNull(p, "event"), StrOrNull(p, "method")),
                "view"            => h.GenerateView(Str(p, "name"), StrOrNull(p, "query"), StrArray(p, "fields"),
                                        StrArray(p, "computed"), StrOrNull(p, "label"), StrOrNull(p, "configurationKey")),
                "map"             => h.GenerateMap(Str(p, "name"), StrArray(p, "fields"), StrArray(p, "mapTo"), StrOrNull(p, "label")),
                "systest"         => h.GenerateSysTest(Str(p, "name"), StrOrNull(p, "dataAreaId"), Bool(p, "atl"),
                                        StrOrNull(p, "targetClass"), StrOrNull(p, "targetTable"), StrArray(p, "methods")),
                "migration-script" => h.GenerateMigrationScript(Str(p, "name"), StrOrNull(p, "sourceTable"),
                                        StrOrNull(p, "targetTable"), StrOrNull(p, "mode"), Int(p, "batchSize", 0)),
                "custom-service"  => h.GenerateCustomService(Str(p, "name"), StrOrNull(p, "className"),
                                        StrOrNull(p, "externalName"), StrOrNull(p, "groupName"),
                                        StrArray(p, "operationSpecs"), StrOrNull(p, "contractParam"), StrOrNull(p, "subscriberAccess")),
                "number-sequence" => h.GenerateNumberSequence(Str(p, "name"), StrOrNull(p, "edt"), StrOrNull(p, "edtLabel"),
                                        StrOrNull(p, "scope"), StrOrNull(p, "table")),
                "workflow"        => h.GenerateWorkflow(Str(p, "name"), StrOrNull(p, "table"), StrOrNull(p, "approvalName"),
                                        StrOrNull(p, "taskName"), StrOrNull(p, "category"), StrOrNull(p, "documentMenuItem"),
                                        StrOrNull(p, "submitMenuItem"), StrOrNull(p, "documentClass"), StrOrNull(p, "query")),
                "skill" => h.GenerateSkill(Str(p, "name"), StrOrNull(p, "instructions"), StrOrNull(p, "instructionsFile"),
                            SkillResources(p), StrOrNull(p, "featureClass"), StrOrNull(p, "model"), StrOrNull(p, "package"),
                            StrOrNull(p, "installTo"), StrOrNull(p, "out"), Bool(p, "overwrite"), StrOrNull(p, "groundingToken")),
                "report"          => h.GenerateReport(Str(p, "name"), StrOrNull(p, "dpClass"), StrOrNull(p, "tmpTable"),
                                        StrOrNull(p, "datasetName"), StrOrNull(p, "caption"), StrArray(p, "fields"),
                                        StrArray(p, "parameters"), Bool(p, "preProcess"), StrOrNull(p, "controllerType"),
                                        Bool(p, "uiBuilder")),
                "report-extension" => h.GenerateReportExtension(StrOr(p, "pattern", ""), StrOrNull(p, "dpClass"),
                                        StrOrNull(p, "tmpTable"), StrOrNull(p, "datasetAccessor"), StrOrNull(p, "report"),
                                        StrOrNull(p, "design"), StrOrNull(p, "documentType"), StrOrNull(p, "baseController"),
                                        StrOrNull(p, "controller"), StrOrNull(p, "suffix")),
                "find-methods"    => h.GenerateFindMethods(StrOr(p, "table", Str(p, "name")), StrArray(p, "keys"),
                                        !Bool(p, "noExists"), !Bool(p, "noFindRecId"),
                                        StrOrNull(p, "existName"), StrOrNull(p, "var")),
                "table-relation"  => h.GenerateTableRelation(StrOr(p, "table", Str(p, "name")), StrArray(p, "fields")),
                "form-clone"      => h.GenerateFormClone(Str(p, "name"), StrOrNull(p, "from"), StrArray(p, "rebind"), StrOrNull(p, "caption"), Bool(p, "removeStaleControls")),
                "datasource-method" => h.GenerateFormMethod(StrOr(p, "form", Str(p, "name")), StrOrNull(p, "dataSource"),
                                        null, StrOrNull(p, "method"), StrOrNull(p, "returnType"), StrOrNull(p, "body")),
                "control-method"  => h.GenerateFormMethod(StrOr(p, "form", Str(p, "name")), null, StrOrNull(p, "control"),
                                        StrOrNull(p, "method"), StrOrNull(p, "returnType"), StrOrNull(p, "body")),
                "configuration-key" => h.GenerateConfigurationKey(Str(p, "name"), StrOrNull(p, "label"), StrOrNull(p, "parentKey"),
                                        StrOrNull(p, "licenseCode"), StrOrNull(p, "description"), Bool(p, "disabledByDefault")),
                "form-part"       => h.GenerateFormPart(Str(p, "name"), StrOrNull(p, "form"), StrOrNull(p, "caption")),
                "label-file"      => h.GenerateLabelFile(Str(p, "name"), StrOrNull(p, "language"), StrOrNull(p, "model"), StrArray(p, "entries")),
                "menu"            => h.GenerateMenu(Str(p, "name"), StrOrNull(p, "label"), StrArray(p, "submenus"), StrArray(p, "items"),
                                        StrArray(p, "tiles"), StrArray(p, "menuRefs"), Bool(p, "inContentArea"), Bool(p, "setCompany"),
                                        StrOrNull(p, "configurationKey")),
                "resource"        => h.GenerateResource(Str(p, "name"), StrOrNull(p, "fileName"), StrOrNull(p, "model"),
                                        StrOrNull(p, "resourceType"), StrOrNull(p, "label")),
                // tileSize, not size: `size` is declared integer for `edt`, and one flat schema
                // with additionalProperties:false means a client that obeys it cannot send
                // "Wide" under that name at all.
                "tile"            => h.GenerateTile(Str(p, "name"), StrOrNull(p, "menuItem"), StrOrNull(p, "tileType"), StrOrNull(p, "label"),
                                        StrAliasOrNull(p, "tileSize", "size"), StrOrNull(p, "image"), StrOrNull(p, "display"), StrOrNull(p, "query"),
                                        StrOrNull(p, "kpi"), StrOrNull(p, "configurationKey"), StrOrNull(p, "menuItemType"), StrOrNull(p, "helpText"),
                                        StrOrNull(p, "url")),
                "workflow-category" => h.GenerateWorkflowCategory(Str(p, "name"), StrOrNull(p, "module"), StrOrNull(p, "label"), StrOrNull(p, "helpText")),
                "composite-entity" => h.GenerateCompositeEntity(Str(p, "name"), StrArray(p, "roots"), StrArray(p, "embedded"),
                                        StrOrNull(p, "label"), StrOrNull(p, "tags"), StrOrNull(p, "modules"), StrOrNull(p, "entityCategory")),
                "aggregate-entity" => h.GenerateAggregateEntity(Str(p, "name"), StrOrNull(p, "measurement"), StrArray(p, "measures"),
                                        StrArray(p, "dimensions"), StrOrNull(p, "label")),
                "kpi"             => h.GenerateKpi(Str(p, "name"), StrOrNull(p, "measurement"), StrOrNull(p, "measureGroup"),
                                        StrOrNull(p, "measure"), StrOrNull(p, "goal"), StrOrNull(p, "goalMeasure"),
                                        StrOrNull(p, "goalMeasureGroup"), StrOrNull(p, "label"), StrOrNull(p, "helpText"),
                                        StrOrNull(p, "scoringPattern"), StrOrNull(p, "thresholdType"), StrOrNull(p, "goodThreshold"),
                                        StrOrNull(p, "badThreshold"), StrOrNull(p, "refreshFrequency"), StrArray(p, "ranges"),
                                        StrArray(p, "goalRanges"), StrArray(p, "trends")),
                "aggregate-measurement" => h.GenerateAggregateMeasurement(Str(p, "name"), StrArray(p, "measureGroups"),
                                        StrArray(p, "measures"), StrArray(p, "dimensions"), StrOrNull(p, "label")),
                "aggregate-dimension" => h.GenerateAggregateDimension(Str(p, "name"), StrOrNull(p, "table"),
                                        StrArray(p, "attributes"), StrOrNull(p, "label")),
                "license-code"    => h.GenerateLicenseCode(Str(p, "name"), StrOrNull(p, "label"), StrOrNull(p, "certificate"),
                                        StrOrNull(p, "publicKey"), StrOrNull(p, "licenseGroup"), StrOrNull(p, "package"),
                                        StrOrNull(p, "licenseType"), StrArray(p, "prerequisites")),
                "macro-dictionary" => h.GenerateMacroDictionary(Str(p, "name"), StrArray(p, "defines")),
                _ => D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                        $"Unknown objectType '{Str(p, "objectType")}' for generate_object.",
                        "Write: table, class, coc, form, skill. XML-only: edt, enum, query, sysoperation, business-event, runbase, "
                        + "security-policy, menu-item, privilege, duty, role, entity, extension, event-handler, view, map, "
                        + "systest, migration-script, custom-service, number-sequence, workflow, report, report-extension, "
                        + "find-methods, table-relation, form-clone, datasource-method, control-method, configuration-key, "
                        + "form-part, label-file, menu, resource, tile, workflow-category, composite-entity, aggregate-entity, kpi, "
                        + "aggregate-measurement, aggregate-dimension, "
                        + "license-code, macro-dictionary. "
                        + "Parameters per objectType: get_knowledge(kind=tool, topic=generate_object, section=<objectType>)."),
            }),

        new Descriptor("modify_method", ToolEffect.Destructive,
            "Replace the body of an EXISTING method on a live class/table/edt/form, or add a new one, via D365FO.Bridge " +
            "(Windows VM, requires D365FO_BRIDGE_ENABLED=1). Reads the object through IMetadataProvider, " +
            "structurally replaces one <Method>'s source (never raw XML/CDATA string surgery), runs the same " +
            "reference/BP validation gate as generate_object and blocks the write on any error-severity finding " +
            "(unconditionally — not gated by D365FO_GROUNDING_ENFORCE), then writes back through the provider. " +
            "No on-disk fallback: fails BRIDGE_REQUIRED when the bridge is unavailable. Pass exactly one of: " +
            "`body` — statements only, they replace what sits between the method's outer braces and the doc comment, " +
            "attributes and signature are kept (a full declaration is refused); `source` — the whole method, " +
            "signature included, which must declare exactly one method named `method`. " +
            "`add=true` instead ADDS a new method (`d365fo modify add-method`) to a class/table/form in a configured " +
            "custom model: `source` is the whole method, `static` in its signature makes a class method, and a name " +
            "the object already has is refused (ALREADY_EXISTS). Use generate_object to create new objects. " +
            "`action` reaches the class-level edits: `declaration` replaces the declaration of a class/table/form/entity " +
            "with `source` (doc comment, attributes, header, member variables; `d365fo modify declaration`), " +
            "`odata-action` adds an OData action to the data entity `name`: `odataAction` is its OData name, `source` the whole " +
            "public method without OData attributes (instance = bound to a record, static = to the collection), `collections` " +
            "the element type of each List/Set/Array, e.g. `return=String` (`modify add-odata-action`), " +
            "`remove` removes `method` from a class/table/form in a custom model (`modify remove-method`), and " +
            "`rename` renames the class, table, EDT or base enum `name` to `newName` in a custom model (`modify rename`): " +
            "its own self-references (a table's own methods and self-relations too) are rewritten, other objects that use " +
            "the old name are listed in `references` and `codeReferences`, not changed; extensions are refused. `method` is " +
            "required except for declaration, odata-action and rename.",
            Schema(("kind", "string", true), ("name", "string", true), ("method", "string", false),
                   ("body", "string", false), ("source", "string", false), ("model", "string", false),
                   ("groundingToken", "string", false), ("add", "boolean", false),
                   ("action", "string", false), ("newName", "string", false),
                   ("odataAction", "string", false), ("collections", "array", false)),
            (h, p) => StrOr(p, "action", "").ToLowerInvariant() switch
            {
                "" or "method" => h.ModifyMethod(Str(p, "kind"), Str(p, "name"), Str(p, "method"), StrOrNull(p, "body"),
                        StrOrNull(p, "model"), StrOrNull(p, "groundingToken"), StrOrNull(p, "source"), Bool(p, "add")),
                "declaration" => h.ModifyDeclaration(Str(p, "kind"), Str(p, "name"), StrOrNull(p, "source"),
                        StrOrNull(p, "model"), StrOrNull(p, "groundingToken")),
                "odata-action" => h.AddODataAction(Str(p, "name"), Str(p, "odataAction"), StrOrNull(p, "source"),
                        StrArray(p, "collections"), StrOrNull(p, "model"), StrOrNull(p, "groundingToken")),
                "remove" => h.RemoveMethod(Str(p, "kind"), Str(p, "name"), Str(p, "method"), StrOrNull(p, "model")),
                "rename" => h.RenameObject(Str(p, "kind"), Str(p, "name"), Str(p, "newName"), StrOrNull(p, "model")),
                _ => ToolResult<object>.Fail("BAD_INPUT", $"Unknown action '{Str(p, "action")}' for modify_method.",
                        "Use declaration, odata-action, remove or rename, or omit action to replace/add a method."),
            }),

        new Descriptor("modify_object", ToolEffect.Destructive,
            "Structured edits to an EXISTING object, several methods in one call included, via D365FO.Bridge (Windows VM, "
            + "D365FO_BRIDGE_ENABLED=1, else BRIDGE_REQUIRED). `kind` + `name` address the object, `member` the "
            + "element. `action` is one of the CLI's `d365fo modify` sub-commands: property · add-field / "
            + "remove-field / rename-field · field-property · add-index / remove-index · add-relation / "
            + "remove-relation · relation-property · add-field-group / remove-field-group · add-delete-action / "
            + "remove-delete-action · delete-action-property · add-enum-value / remove-enum-value · add-control / remove-control · "
            + "control-property · datasource-property · rename-control · add-data-source · data-source-field-property · add-query-range / remove-query-range · add-entry-point / "
            + "remove-entry-point · add-entity-method-grant / remove-entity-method-grant · add-entity-permission · "
            + "add-privilege / remove-privilege · add-duty / remove-duty · "
            + "add-service-operation / remove-service-operation · service-operation-property · add-group-service / remove-group-service · "
            + "add-query-data-source / remove-query-data-source · add-query-field / remove-query-field · "
            + "add-full-text-index / remove-full-text-index · add-mapping / remove-mapping · index-property · "
            + "enum-value-property · add-menu-element · move-control · add-method / method / remove-method. `operations: [{operation, member, …}]` batches edits, all-or-nothing per object, "
            + "`dryRun: true` reports without writing. An object outside D365FO_CUSTOM_MODELS is changed in its "
            + "extension. Every write is journaled — undo_last_modification "
            + "reverts it. Each action reads different parameters with its own rules: fetch them before the call "
            + "with get_knowledge(kind=tool, topic=modify_object, section=<action>) (section=batching, "
            + "section=extension-fallback for the rules above).",
            Schema(("action", "string", false), ("kind", "string", false), ("name", "string", false),
                   ("member", "string", false), ("value", "string", false), ("clear", "boolean", false), ("type", "string", false),
                   ("label", "string", false), ("mandatory", "boolean", false), ("noEdit", "boolean", false),
                   ("noEditOnCreate", "boolean", false), ("property", "string", false), ("parent", "string", false),
                   ("dataSource", "string", false), ("dataField", "string", false), ("virtual", "boolean", false),
                   ("model", "string", false),
                   ("dataMethod", "string", false), ("table", "string", false), ("joinSource", "string", false),
                   ("linkType", "string", false),
                   ("fields", "array", false), ("relatedTable", "string", false), ("relatedField", "string", false),
                   ("fixed", "array", false), ("relatedFixed", "array", false), ("cardinality", "string", false),
                   ("relatedCardinality", "string", false), ("relationshipType", "string", false), ("noValidate", "boolean", false),
                   ("constraints", "array", false), ("relationName", "string", false), ("onDelete", "string", false),
                   ("foreignKey", "boolean", false),
                   ("deleteAction", "string", false), ("allowDuplicates", "boolean", false),
                   ("alternateKey", "boolean", false), ("newName", "string", false),
                   ("dataSourceName", "string", false), ("rangeValue", "string", false),
                   ("entryPointType", "string", false), ("entryMethod", "string", false), ("access", "string", false),
                   ("target", "string", false), ("menuItemType", "string", false), ("after", "string", false), ("before", "string", false),
                   ("dataEntity", "string", false), ("entityAccess", "string", false),
                   ("method", "string", false), ("subscriberAccess", "string", false), ("source", "string", false), ("body", "string", false),
                   ("groundingToken", "string", false),
                   ("properties", "object", false),
                   ("operations", "object-array", false),
                   ("extensionSuffix", "string", false), ("extensionModel", "string", false),
                   ("requireExtension", "boolean", false), ("dryRun", "boolean", false)),
            ModifyObjectCall),

        new Descriptor("suggest_edt", ToolEffect.Read,
            "Suggest indexed EDTs for a field name using similarity heuristics. Returns confidence-ranked candidates.",
            Schema(("fieldName", "string", true), ("limit", "integer", false)),
            (h, p) => h.SuggestEdt(Str(p, "fieldName"), Int(p, "limit", 5))),

        // ---- Analysis ----

        new Descriptor("analyze", ToolEffect.Read,
            "Cross-index analysis via `mode`: integration (OData/DMF readiness of data entities — duplicate PublicEntityName, " +
            "missing staging table, zero-field entities) · impact (downstream consumers of `object`: CoC wrappers, event " +
            "handlers, extensions, form datasources, data entities, queries. With `gitBase` instead of `object`: classify a " +
            "change set from the merge base of `gitBase` and `gitHead` (no `gitHead`: the working tree, untracked files " +
            "included; `gitBase` may also be `base..head`) in the git work tree `repo` — changed AOT objects by kind and " +
            "model, the database sync level (None, Module, Full) with the reason per object, structural dependents from " +
            "the index, added menu items and public entities without a privilege, added BP suppressions, and the SysTest " +
            "classes that name a changed object; `limit` caps the lists) · report (aggregated integration surface: OData " +
            "entities, custom services, business events, workflow types, batch jobs) · completeness (walk `path` — a model " +
            "folder, a PackagesLocalDirectory or one AOT XML file — and report references that resolve to nothing: " +
            "MISSING_DUTY, MISSING_PRIVILEGE, MISSING_EDT, MISSING_LABEL; narrow with `skipLabels`/`skipEdts`/" +
            "`skipSecurity`. This is the only mode that reads the working tree, so it needs a local path). " +
            "`model` scopes integration/report.\n"
            + "Three modes read the X++ corpus rather than the object graph, and each reports what it could "
            + "actually see in `coverage` — an empty answer from an unread corpus is not the same answer as an "
            + "empty one from a read corpus, and only one of them means no:\n"
            + "• patterns (`scenario` in the words the code would use — \"number sequence\", \"posting\") — the "
            + "APIs that code reaches for, ranked by how many DISTINCT objects use each\n"
            + "• implementations (`method`) — who else declares it, with the signature each declared; read this "
            + "before writing an override or a CoC wrapper\n"
            + "• api-usage (`api`) — how it is really reached: constructed, called statically, declared as a "
            + "type; says so when an API is never constructed, which means a `new` is the wrong shape\n"
            + "• obsolete (`model`) — where the model's X++ still uses classes and methods marked [SysObsolete]: "
            + "each member with its message, `error` when the attribute makes the use a compile error, and the "
            + "sites (`sites` per member, default 5); `includeNameOnly` adds calls pinned by method name alone; `declared` "
            + "lists what the model retires itself\n"
            + "• unused (`model`) — classes and methods of the model that nothing names in the model or the models "
            + "that depend on it: not called, constructed, extended, referenced by metadata or wired as an entry "
            + "point. Report only; `includeLow` adds candidates reflection may reach\n"
            + "• calls (`method` as Owner::method or Owner.method) — a tree of its callees, read from the X++ and "
            + "resolved to the declaring class, and its callers, found by source search: `direction` both | callees | "
            + "callers, `depth` 1-5 (default 2), `callerDepth` 1-3 (default 1), `allModels` to search standard callers, "
            + "`limit` caps the nodes (default 200)\n"
            + "• extension-health (`model`) — after a platform or application update, the model's chain-of-command "
            + "wrappers, event handlers and object extensions checked against what they extend: target or method gone, "
            + "now Hookable(false), Wrappable(false), final or obsolete, signature changed, table extension field now in "
            + "the base table. Errors first",
            Schema(("mode", "string", true), ("object", "string", false), ("model", "string", false),
                   ("path", "string", false), ("skipLabels", "boolean", false),
                   ("skipEdts", "boolean", false), ("skipSecurity", "boolean", false),
                   ("scenario", "string", false), ("method", "string", false), ("api", "string", false),
                   ("limit", "integer", false), ("gitBase", "string", false), ("gitHead", "string", false),
                   ("repo", "string", false), ("sites", "integer", false), ("includeNameOnly", "boolean", false), ("includeLow", "boolean", false), ("direction", "string", false),
                   ("depth", "integer", false), ("callerDepth", "integer", false), ("allModels", "boolean", false)),
            (h, p) => StrOr(p, "mode", "integration").ToLowerInvariant() switch
            {
                "impact" => StrOrNull(p, "gitBase") is { } gitBase
                    ? h.AnalyzeChangeSet(StrOrNull(p, "object"), gitBase, StrOrNull(p, "gitHead"),
                                         StrOrNull(p, "repo"), Int(p, "limit", 50))
                    : h.AnalyzeImpact(Str(p, "object")),
                "report" => h.ReportIntegrations(StrOrNull(p, "model")),
                "completeness" => h.AnalyzeCompleteness(Str(p, "path"), Bool(p, "skipLabels"),
                                    Bool(p, "skipEdts"), Bool(p, "skipSecurity")),
                "patterns" => h.AnalyzePatterns(Str(p, "scenario"), StrOrNull(p, "model"), Int(p, "limit", 20)),
                "implementations" => h.AnalyzeImplementations(StrOr(p, "method", Str(p, "object")),
                                        StrOrNull(p, "model"), Int(p, "limit", 20)),
                "api-usage" or "api" => h.AnalyzeApiUsage(StrOr(p, "api", Str(p, "object")),
                                        StrOrNull(p, "model"), Int(p, "limit", 25)),
                "obsolete" => h.AnalyzeObsolete(StrOrNull(p, "model"), Int(p, "limit", 50), Int(p, "sites", 5), Bool(p, "includeNameOnly")),
                "unused" => h.AnalyzeUnused(StrOrNull(p, "model"), Bool(p, "includeLow"), Int(p, "limit", 100)),
                "calls" => h.AnalyzeCalls(StrOrNull(p, "method") ?? StrOrNull(p, "object"), StrOr(p, "direction", "both"),
                                          Int(p, "depth", 2), Int(p, "callerDepth", 1), StrOrNull(p, "model"),
                                          Bool(p, "allModels"), Int(p, "limit", 200)),
                "extension-health" => h.AnalyzeExtensionHealth(StrOrNull(p, "model"), Int(p, "limit", 200)),
                _        => h.AnalyzeIntegration(StrOrNull(p, "model")),
            }),

        new Descriptor("prepare", ToolEffect.Read,
            "Single-round context aggregator that issues a 30-min grounding token. " +
            "`mode=change` (extend/modify an existing `object`): signature + CoC eligibility, existing wrappers, " +
            "strategy, naming check (`proposedName`/`prefix`), similar objects — set `method` for a specific method. " +
            "`mode=create` (new object `name` of `type`): collision check, naming, similar objects, EDT suggestions " +
            "for `fields[]`, reusable labels, mined property defaults. " +
            "`mode=test` (SysTest for class `object`): methods worth covering with real signatures, test classes " +
            "already covering the target, TestEssentials reference check (`modelName`), the scaffold call and the " +
            "red-first cycle.",
            Schema(("mode", "string", true), ("object", "string", false), ("name", "string", false),
                   ("type", "string", false), ("goal", "string", false), ("method", "string", false),
                   ("proposedName", "string", false), ("prefix", "string", false), ("fields", "array", false),
                   ("modelName", "string", false)),
            (h, p) => StrOr(p, "mode", "change").ToLowerInvariant() switch
            {
                "create" => h.PrepareCreate(StrOr(p, "name", Str(p, "object")), StrOr(p, "type", "class"),
                                StrOrNull(p, "goal"), StrArray(p, "fields"), StrOrNull(p, "prefix")),
                "test"   => h.PrepareTest(StrOr(p, "object", Str(p, "name")), StrOrNull(p, "goal"),
                                StrOrNull(p, "method"), StrOrNull(p, "modelName")),
                _        => h.PrepareChange(StrOr(p, "object", Str(p, "name")), StrOrNull(p, "goal"),
                                StrOrNull(p, "method"), StrOrNull(p, "type"), StrOrNull(p, "proposedName"), StrOrNull(p, "prefix")),
            }),

        new Descriptor("lint", ToolEffect.Read,
            "In-process Best-Practice gate, the same as `d365fo lint`. `categories` (default: all): table-no-index, " +
            "ext-named-not-attributed, string-without-edt, today-usage, do-insert-update, doc-comment-missing, nested-select, " +
            "insert-in-loop, tts-try-catch, empty-table-method, batch-no-cango, force-literals, public-instance-field, " +
            "cache-lookup-mismatch, missing-delete-action, no-alternate-key, interface-method-no-body, table-no-declaration, " +
            "entity-no-declaration, entity-no-query-declaration, entity-relation-not-written, staging-index-shape, entity-action-not-granted, " +
            "jobject-add-anytype, suppress-unknown-label, label-is-text, operational-domain-property, subscriber-access-level-property, plus the rule ids (`team/name`) of the team rule packs in `.d365fo/rules/*.json` and D365FO_LINT_RULES_PATH. An unknown category is refused. " +
            "`model` lints one model, custom or not; `objects` keeps only the findings on those objects. " +
            "Each section counts every finding and lists the first `limit` (default 20, 0 = all). " +
            "`listRules: true` lists every rule with its origin (built-in or the pack file) and runs none.",
            Schema(("categories", "array", false), ("onlyCustomModels", "boolean", false), ("model", "string", false),
                   ("limit", "integer", false), ("objects", "array", false), ("listRules", "boolean", false)),
            (h, p) => h.Lint(StrArray(p, "categories"), Bool(p, "onlyCustomModels", true), StrOrNull(p, "model"),
                Int(p, "limit", ToolHandlers.DefaultLintLimit), StrArray(p, "objects"), Bool(p, "listRules", false))),

        new Descriptor("stats", ToolEffect.Read,
            "Aggregate counters over the index: totals + top-N tables (by fields), top-N classes (by methods), top-N CoC targets, and per-model counts.",
            Schema(("topN", "integer", false)),
            (h, p) => h.Stats(Int(p, "topN", 10))),

        // ---- Models & index ----

        new Descriptor("models", ToolEffect.Read,
            "Model inspection via `action`: list (every indexed model — name/publisher/layer/custom) · " +
            "deps (dependsOn / dependedBy for `name`) · objects (every indexed object of model `name`; `kind` for one kind, " +
            "`withMethods` adds each class's access modifier and methods with line counts) · coupling (fan-in / fan-out / instability + dependency cycles; `topN`, `onlyCycles`).",
            Schema(("action", "string", true), ("name", "string", false), ("kind", "string", false), ("withMethods", "boolean", false),
                ("topN", "integer", false), ("onlyCycles", "boolean", false)),
            (h, p) => StrOr(p, "action", "list").ToLowerInvariant() switch
            {
                "deps"     => h.GetModelDependencies(Str(p, "name")),
                "objects"  => h.ListModelObjects(Str(p, "name"), StrOrNull(p, "kind"), Bool(p, "withMethods")),
                "coupling" => h.ModelsCoupling(Int(p, "topN", 20), Bool(p, "onlyCycles")),
                _          => h.ListModels(),
            }),

        new Descriptor("index_status", ToolEffect.Read,
            "Current row counts of every entity table.",
            Schema(),
            (h, _) => h.IndexStatus()),

        new Descriptor("verify_project", ToolEffect.Read,
            "Do the model on disk and its Visual Studio project agree? Every object XML present, every "
            + "`.rnrproj` entry pointing at a file that exists. An object the project does not list is NOT "
            + "compiled — the AOT never sees it and nothing anywhere reports that; a project entry whose file is "
            + "gone fails the build with a path rather than a reason. Name the `model` or pass a `path` to the "
            + "inner <Model>/<Model> folder; `expect` (array) answers by name for the objects you believe you "
            + "just created. A project with no explicit item list is not judged — some project shapes glob, and "
            + "calling every file unregistered there would be a wall of false findings. Projects kept apart from the "
            + "model folder (`Projects/X/*.rnrproj` beside `Metadata/X/X`): pass `projects` (a folder or a `.sln`). "
            + "Every project whose <Model> is this model is read, and objects in several projects and projects missing "
            + "from the solution are reported too. `changed=true` judges only the model's objects changed in git (diff vs HEAD + "
            + "untracked): with one project per ticket, point `projects` at the ticket's folder. A label file listed by several "
            + "projects is not reported (VS adds it to every project that edits labels). Read-only: adding the unregistered "
            + "objects is the CLI's `verify --fix --project`.",
            Schema(("model", "string", false), ("path", "string", false), ("expect", "array", false), ("projects", "string", false),
                   ("changed", "boolean", false)),
            (h, p) => h.VerifyProject(StrOrNull(p, "model"), StrOrNull(p, "path"), StrArray(p, "expect"), StrOrNull(p, "projects"),
                Bool(p, "changed"))),

        new Descriptor("index_sync", ToolEffect.Write,
            "Re-index ONE model after an edit made outside this server — in Visual Studio, by a git pull, by "
            + "a colleague. Name the `model`, or pass a `path` to any file inside it and the model is read off "
            + "the packages layout. Writes through `generate_object` / `modify_object` / `labels` / "
            + "`delete_object` / `undo_last_modification` already re-index the model they touched "
            + "(`indexRefreshed` in their result), so this is for changes this process did not make.\n"
            + "A model is the unit, not a file: the index writer replaces a model's rows atomically, which is "
            + "what keeps re-extraction idempotent — handing it one object would delete the rest of that model. "
            + "A custom model takes seconds; naming a large standard model is a minutes-long call, and the "
            + "result reports how long it took. Re-indexing EVERYTHING is `d365fo index refresh` on a shell: "
            + "it walks every package, which is not something to wait on in a tool call.\n"
            + "Method-body full-text indexing (what makes `find_references` fast) is remembered per model: "
            + "omit both flags to keep it as it was, `indexSource=true` to add it, `noIndexSource=true` to drop it.\n"
            + "`prune=true` also deletes the rows of models whose folder is no longer under any configured "
            + "packages root (the `departedModels` of `index status`); it needs no `model`, and models under a "
            + "root that is missing right now are kept.",
            Schema(("model", "string", false), ("path", "string", false),
                   ("packagesPath", "string", false), ("indexSource", "boolean", false),
                   ("noIndexSource", "boolean", false), ("prune", "boolean", false)),
            (h, p) => D365FO.Core.Index.IndexSync.ConflictingSourceFlags(Bool(p, "indexSource"), Bool(p, "noIndexSource"))
                ?? D365FO.Core.Index.IndexPrune.SyncThenPrune(
                    StrOrNull(p, "model"), StrOrNull(p, "path"), StrOrNull(p, "packagesPath"),
                    databasePath: null,
                    indexSource: D365FO.Core.Index.IndexSync.SourceChoice(Bool(p, "indexSource"), Bool(p, "noIndexSource")),
                    prune: Bool(p, "prune"))),

        new Descriptor("index_history", ToolEffect.Read,
            "Recent ExtractionRuns telemetry (per-model timings). Returns newest first.",
            Schema(("limit", "integer", false), ("model", "string", false)),
            (h, p) => h.IndexHistory(Int(p, "limit", 50), Str(p, "model"))),

        // ---- Modification journal / undo (issue #113) ----

        new Descriptor("undo_last_modification", ToolEffect.Destructive,
            "Revert the last `steps` writes (default 1) made by `generate_object` / `labels` (create/rename/delete) / " +
            "`delete` — CLI parity for upstream `undo_last_modification`. Replays each entry in reverse through the " +
            "SAME write path that produced it (on-disk file, or the live metadata provider when the bridge was used), " +
            "restoring the exact pre-image: a create is removed, an update/delete is restored byte-for-byte. Stops at " +
            "the first failure so older entries are never skipped. Pass `dryRun=true` to preview without changing " +
            "anything — always do this first when unsure what will be reverted.",
            Schema(("steps", "integer", false), ("dryRun", "boolean", false)),
            (h, p) => h.UndoLastModification(Int(p, "steps", 1), Bool(p, "dryRun"))),

        // ---- SDLC (Windows D365FO VM only) ----

        new Descriptor("sdlc", ToolEffect.Destructive,
            "Run the Windows-only D365FO developer tools and read their output as structured "
            + "results. `action`:\n"
            + "• build — compiles `project` (an .rnrproj, a solution, or a folder) or `model` "
            + "(comma-separated). X++ projects and models go to LabelC.exe + xppc.exe — the .rnrproj "
            + "MSBuild tasks only run inside Visual Studio — with `incremental` for a changed-only "
            + "compile, `packagesPath` for the platform root and `xref` to also update the "
            + "cross-reference database (D365FO_XREF_CONNECTIONSTRING) that `find refs --xref` reads; "
            + "anything else goes to MSBuild "
            + "(`configuration`, default Debug; `msbuild` to override the executable). `engine` "
            + "(auto|xppc|msbuild) forces a route. Returns per-diagnostic X++ compiler findings — object, "
            + "member, line, column, message and a fix hint — not a log tail, and says when xppc "
            + "reports stale symbols from a previous incremental build (which needs a full build, "
            + "not a retry). Pass `xppcLog` to also parse Dynamics.AX.<Model>.xppc.log. A failed "
            + "build still returns its diagnostics; the failure is reported as a `build-failed` "
            + "warning rather than an error envelope that would throw them away.\n"
            + "• sync — database synchronisation (SyncEngine.exe): `full` for a full sync, or "
            + "`tables` for a partial sync of those tables and views (one of the two is required). "
            + "SyncEngine.exe is found from `tool`, D365FO_SYNCENGINE_PATH, the bin folder of the "
            + "packages root, the OneBox PackagesLocalDirectory on C:, K: or J:, and PATH; a miss "
            + "lists every path tried. `server` / `database` default to the AOS web.config, then "
            + "localhost / AxDB (Windows authentication).\n"
            + "• test — SysTestConsole.exe over `testClasses` (a class, or one test as Class.method), "
            + "with `granularity` (Default|UnitTest|ScenarioTest), `parallel`, and `resultsPath` to "
            + "keep the runner's XML result document. The verdict comes from that document, not from "
            + "the exit code — a run that dies half way still exits 0 with its remaining cases "
            + "marked pending. `results.notRun` lists each requested test that is not in it, and "
            + "`clean` is then false. The runner (SysTestConsole.<version>.exe on a OneBox) is found from "
            + "`tool`, D365FO_SYSTESTCONSOLE_PATH, the packages bin folder and PATH, and runs with "
            + "/unattended. Its .config is checked first: a missing System.ValueTuple.dll or the "
            + "shipped placeholder SQL credentials fail with TEST_RUNNER_NOT_READY and the fix.\n"
            + "• bp-check — Microsoft Best Practices (xppbp.exe) over `model`; `packagesPath` / "
            + "`metadataPath` for a UDE layout where the framework and the model store are "
            + "different directories. Returns counts per severity and moniker and the findings as JSON; "
            + "`project` (an .rnrproj) scopes them to its objects, `monikers` / `severity` / `limit` "
            + "(default 100) narrow the list. `objects` (names) and `changed` (a git ref: the model's objects "
            + "changed against it) scope them too, `baseline` (a file `writeBaseline` wrote) leaves the new findings only.\n"
            + "Every action needs a Windows D365FO VM and refuses elsewhere with "
            + "UNSUPPORTED_PLATFORM. This is the answer to \"does what I just wrote compile?\", "
            + "which is the question that follows every write.",
            Schema(("action", "string", true), ("project", "string", false), ("configuration", "string", false),
                   ("msbuild", "string", false), ("xppcLog", "string", false),
                   ("engine", "string", false), ("incremental", "boolean", false),
                   ("xref", "boolean", false),
                   ("full", "boolean", false), ("tool", "string", false),
                   ("testClasses", "array", false), ("granularity", "string", false),
                   ("resultsPath", "string", false), ("parallel", "boolean", false),
                   ("model", "string", false), ("packagesPath", "string", false),
                   ("metadataPath", "string", false), ("tables", "array", false),
                   ("server", "string", false), ("database", "string", false),
                   ("monikers", "array", false), ("severity", "string", false), ("limit", "integer", false),
                   ("objects", "array", false), ("changed", "string", false),
                   ("baseline", "string", false), ("writeBaseline", "string", false)),
            (h, p) =>
            {
                var action = StrOr(p, "action", "").ToLowerInvariant();
                var guard = D365FO.Core.Ops.SdlcRunner.WindowsGuard($"sdlc(action={action})");
                if (guard is not null) return guard;

                return action switch
                {
                    "build" => D365FO.Core.Ops.SdlcRunner.Build(
                        StrOrNull(p, "msbuild"), StrOrNull(p, "project"),
                        StrOr(p, "configuration", "Debug"), StrOrNull(p, "xppcLog"),
                        StrOrNull(p, "model"), StrOr(p, "engine", "auto"), Bool(p, "incremental"),
                        StrOrNull(p, "packagesPath"), Bool(p, "xref")),
                    "sync" or "db-sync" => D365FO.Core.Ops.SdlcRunner.Sync(
                        StrOrNull(p, "tool"), Bool(p, "full"), StrArray(p, "tables"),
                        StrOrNull(p, "packagesPath"), StrOrNull(p, "server"), StrOrNull(p, "database")),
                    "test" or "systest" => D365FO.Core.Ops.SdlcRunner.RunTests(
                        StrOrNull(p, "tool"), StrArray(p, "testClasses"), StrOrNull(p, "granularity"),
                        StrOrNull(p, "resultsPath"), Bool(p, "parallel"), StrOrNull(p, "packagesPath")).Result,
                    "bp-check" or "bp" => D365FO.Core.Ops.SdlcRunner.BpCheck(
                        StrOrNull(p, "model"), StrOrNull(p, "tool"),
                        StrOrNull(p, "packagesPath"), StrOrNull(p, "metadataPath"),
                        StrOrNull(p, "project"), StrArray(p, "monikers"), StrOrNull(p, "severity"),
                        Int(p, "limit", 100),
                        new D365FO.Core.Ops.BpCheckScope(StrArray(p, "objects"), StrOrNull(p, "changed"),
                            StrOrNull(p, "baseline"), StrOrNull(p, "writeBaseline"))),
                    _ => D365FO.Core.ToolResult<object>.Fail("BAD_INPUT",
                            $"Unknown action '{Str(p, "action")}' for sdlc.",
                            "Use one of: build, sync, test, bp-check."),
                };
            }),

        new Descriptor("delete_object", ToolEffect.Destructive,
            "Remove an AOT object and journal the removal so `undo_last_modification` can put it back. "
            + "Name `kind` and `name`, then exactly one of: `installTo` (the model — deletes through the live "
            + "metadata provider, requires D365FO_BRIDGE_ENABLED=1) or `path` (deletes that XML file, `model` "
            + "optional for the journal entry). The pre-image is captured BEFORE the delete and a delete that "
            + "cannot capture one is refused — a deletion nothing can undo is not one to make by accident. "
            + "The model is re-indexed after the delete (`indexRefreshed` in the result) unless "
            + "D365FO_AUTO_REFRESH=0. A data entity takes its own staging table along (`stagingTable` in the "
            + "result; it would fail the build left behind) unless `keepStaging` is true.",
            Schema(("kind", "string", true), ("name", "string", true), ("installTo", "string", false),
                   ("path", "string", false), ("model", "string", false), ("keepStaging", "boolean", false)),
            (h, p) => D365FO.Core.Journal.AotObjectDeleter.Delete(
                Str(p, "kind"), Str(p, "name"), StrOrNull(p, "installTo"),
                StrOrNull(p, "path"), StrOrNull(p, "model"), Bool(p, "keepStaging"))),

        new Descriptor("journal_list", ToolEffect.Read,
            "Inspect the modification-journal stack (most-recent-first) without reverting anything — " +
            "see what `undo_last_modification` would act on.",
            Schema(("limit", "integer", false)),
            (h, p) => h.JournalList(Int(p, "limit", 50))),
    };

    // Declared after the catalog: static initialisers run in text order.
    private static readonly Lazy<IReadOnlySet<string>> s_writeTools = new(() =>
        All.Where(d => d.Effect != ToolEffect.Read).Select(d => d.Name).ToHashSet(StringComparer.Ordinal));

    /// <summary>
    /// Enforces the <c>additionalProperties: false</c> every tool's schema already
    /// declares. Neither transport checked it, so a client that misspelled a key
    /// ("tabel" for "table") had it silently dropped and the handler ran as though
    /// the argument were simply absent — answering confidently from an input the
    /// caller never gave. Mirrors the CLI's <c>StrictParsing</c> (see
    /// <c>D365FO.Cli.CliApp</c>): unknown input fails loudly on both surfaces.
    /// </summary>
    /// <returns>An error message naming the offending key, or null when the arguments are clean.</returns>
    public static string? FindUnknownArgument(in Descriptor descriptor, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        if (descriptor.InputSchema["properties"] is not JsonObject properties) return null;

        foreach (var prop in args.EnumerateObject())
        {
            // JSON Schema property names are case-sensitive, and so is the binder
            // that reads them (JsonElement.TryGetProperty) — match the same way.
            if (properties.ContainsKey(prop.Name)) continue;

            var known = string.Join(", ", properties.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));
            return $"Unknown argument '{prop.Name}' for tool '{descriptor.Name}'. Accepted arguments: {known}.";
        }
        return null;
    }

    // ---- JSON helpers ----

    /// <summary>
    /// Bind and dispatch <c>modify_object</c>: every operation the engine defines, plus the
    /// batched form.
    /// </summary>
    /// <remarks>
    /// The action is resolved through <see cref="ObjectModifyEngine.TryParseOperation"/> and an
    /// unresolved one is refused. It used to fall back to <c>SetProperty</c>, so the sixteen
    /// operations this tool did not know were not merely unreachable: <c>action="add-index"</c>
    /// set a property named after the index and reported success.
    /// </remarks>
    private static object ModifyObjectCall(ToolHandlers h, JsonElement p)
    {
        var kind = Str(p, "kind");
        var name = Str(p, "name");
        var model = StrOrNull(p, "model");

        if (p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("operations", out var operations)
            && operations.ValueKind == JsonValueKind.Array)
        {
            List<ObjectModifyEngine.ModifyRequest> steps;
            try
            {
                steps = BatchStepParser.Parse(operations, kind, name, model);
            }
            catch (Exception ex)
            {
                return D365FO.Core.ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`operations` is not a usable step array: {ex.Message}",
                    "Each step is {\"operation\":\"<name>\", \"member\":\"<name>\", …}. Operation names are the "
                    + $"same as `action`: {string.Join(", ", ObjectModifyEngine.OperationNames)}.");
            }

            if (steps.Count == 0)
                return D365FO.Core.ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "`operations` is empty.");

            var header = Request(p, ObjectModifyEngine.Operation.SetProperty, kind, name, model) with
            {
                Member = "batch",
                Batch = steps,
            };

            // Steps that name their own object: a batch over many objects (#268).
            if (BatchStepParser.NamesObjects(operations)
                || string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(name))
                return h.ModifyMany(steps, header);

            return h.ModifyObject(header);
        }

        if (!ObjectModifyEngine.TryParseOperation(Str(p, "action"), out var operation))
            return D365FO.Core.ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                string.IsNullOrWhiteSpace(Str(p, "action"))
                    ? "`action` is required (or pass `operations` for a batch)."
                    : $"Unknown action '{Str(p, "action")}' for modify_object.",
                $"Use one of: {string.Join(", ", ObjectModifyEngine.OperationNames)}. Parameters per action: "
                + "get_knowledge(kind=tool, topic=modify_object, section=<action>).");

        return h.ModifyObject(Request(p, operation, kind, name, model));
    }

    private static ObjectModifyEngine.ModifyRequest Request(
        JsonElement p, ObjectModifyEngine.Operation operation, string kind, string name, string? model)
        => new()
        {
            Operation = operation,
            Kind = kind,
            ObjectName = name,
            Member = Str(p, "member"),
            // An emptied control property is a change of its own; an absent value is a missing parameter.
            Value = operation == ObjectModifyEngine.Operation.SetControlProperty
                    && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("value", out var given)
                    && given.ValueKind == JsonValueKind.String
                ? given.GetString()
                : StrOrNull(p, "value"),
            Clear = Bool(p, "clear"),
            Type = StrOrNull(p, "type"),
            Label = StrOrNull(p, "label"),
            Mandatory = Bool(p, "mandatory"),
            NoEdit = Bool(p, "noEdit"),
            NoEditOnCreate = Bool(p, "noEditOnCreate"),
            Property = StrOrNull(p, "property"),
            Parent = StrOrNull(p, "parent"),
            DataSource = StrOrNull(p, "dataSource"),
            DataField = StrOrNull(p, "dataField"),
            Virtual = Bool(p, "virtual"),
            DataMethod = StrOrNull(p, "dataMethod"),
            Table = StrOrNull(p, "table"),
            JoinSource = StrOrNull(p, "joinSource"),
            LinkType = StrOrNull(p, "linkType"),
            Model = model,
            Fields = StrArray(p, "fields"),
            RelatedTable = StrOrNull(p, "relatedTable"),
            RelatedField = StrOrNull(p, "relatedField"),
            FixedConstraints = StrArray(p, "fixed"),
            RelatedFixedConstraints = StrArray(p, "relatedFixed"),
            Cardinality = StrOrNull(p, "cardinality"),
            RelatedCardinality = StrOrNull(p, "relatedCardinality"),
            RelationshipType = StrOrNull(p, "relationshipType"),
            NoValidate = Bool(p, "noValidate"),
            RelationConstraints = StrArray(p, "constraints"),
            RelationName = StrOrNull(p, "relationName"),
            OnDelete = StrOrNull(p, "onDelete"),
            ForeignKey = Bool(p, "foreignKey"),
            DeleteAction = StrOrNull(p, "deleteAction"),
            AllowDuplicates = Bool(p, "allowDuplicates"),
            AlternateKey = Bool(p, "alternateKey"),
            NewName = StrOrNull(p, "newName"),
            DataSourceName = StrOrNull(p, "dataSourceName") ?? StrOrNull(p, "dataSource"),
            RangeValue = StrOrNull(p, "rangeValue"),
            EntryPointType = StrOrNull(p, "entryPointType") ?? StrOrNull(p, "type"),
            EntryMethod = StrOrNull(p, "entryMethod"),
            MenuElementType = StrOrNull(p, "menuElementType") ?? StrOrNull(p, "type"),
            MenuTarget = StrOrNull(p, "target"),
            MenuItemType = StrOrNull(p, "menuItemType"),
            After = StrOrNull(p, "after"),
            Before = StrOrNull(p, "before"),
            Access = StrOrNull(p, "access") ?? StrOrNull(p, "entityAccess"),
            DataEntity = StrOrNull(p, "dataEntity"),
            ServiceMethod = StrOrNull(p, "method"),
            SubscriberAccess = StrOrNull(p, "subscriberAccess"),
            Source = StrOrNull(p, "source"),
            Body = StrOrNull(p, "body"),
            GroundingToken = StrOrNull(p, "groundingToken"),
            Properties = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("properties", out var props)
                         && props.ValueKind == JsonValueKind.Object
                ? props.EnumerateObject().ToDictionary(
                    x => x.Name,
                    x => x.Value.ValueKind switch
                    {
                        JsonValueKind.String => x.Value.GetString()!,
                        JsonValueKind.True => "Yes",
                        JsonValueKind.False => "No",
                        _ => x.Value.GetRawText(),
                    },
                    StringComparer.OrdinalIgnoreCase)
                : null,
            ExtensionSuffix = StrOrNull(p, "extensionSuffix"),
            ExtensionModel = StrOrNull(p, "extensionModel"),
            RequireExtension = Bool(p, "requireExtension"),
            DryRun = Bool(p, "dryRun"),
        };

    private static JsonObject Schema(params (string name, string type, bool required)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (n, t, r) in props)
        {
            // "object-array" is an array of objects (modify_object's `operations` steps);
            // a plain "array" is an array of strings, which is every other array here.
            var node = new JsonObject { ["type"] = t == "object-array" ? "array" : t };
            if (t == "array") node["items"] = new JsonObject { ["type"] = "string" };
            if (t == "object-array") node["items"] = new JsonObject { ["type"] = "object" };
            properties[n] = node;
            if (r) required.Add(n);
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false,
        };
    }

    /// <summary>
    /// A parameter as text. Numbers and booleans are rendered rather than rejected: one flat
    /// schema is shared by every objectType, so a property another type declares as an integer
    /// arrives here as a JSON number, and <c>GetString()</c> throws
    /// <c>InvalidOperationException</c> on anything but a string — a handler crash where the
    /// honest answer is the value the client sent.
    /// </summary>
    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                JsonValueKind.Object or JsonValueKind.Array => "",
                _ => v.ToString(),
            }
            : "";

    private static string StrOr(JsonElement p, string name, string dflt)
    {
        var s = Str(p, name);
        return string.IsNullOrEmpty(s) ? dflt : s;
    }

    private static string? StrOrNull(JsonElement p, string name)
    {
        var s = Str(p, name);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>
    /// Read the first non-empty value among <paramref name="names"/>. Lets MCP
    /// clients that guess alias param names (e.g. <c>text</c> for <c>value</c>)
    /// still reach the handler; the canonical name (listed first) wins.
    /// </summary>
    private static string StrAlias(JsonElement p, params string[] names)
    {
        foreach (var n in names)
        {
            var s = Str(p, n);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return "";
    }

    private static string? StrAliasOrNull(JsonElement p, params string[] names)
    {
        var s = StrAlias(p, names);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static int Int(JsonElement p, string name, int dflt) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : dflt;

    private static bool Bool(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.True;

    private static bool Bool(JsonElement p, string name, bool dflt)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(name, out var v)) return dflt;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => dflt,
        };
    }

    /// <summary>
    /// Read generate_object's <c>resources:[{relativePath, content}, …]</c> for a skill. An entry
    /// without a string relativePath is kept with an empty one so the skill check names it rather
    /// than the resource vanishing.
    /// </summary>
    private static List<(string, string)>? SkillResources(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("resources", out var v) || v.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<(string, string)>();
        foreach (var r in v.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) { list.Add(("", "")); continue; }
            var rel = r.TryGetProperty("relativePath", out var rp) && rp.ValueKind == JsonValueKind.String ? rp.GetString()! : "";
            var content = r.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            list.Add((rel, content));
        }
        return list;
    }

    private static string[]? StrArray(JsonElement p, string name)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.Array) return null;
        return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                 .Select(x => x.GetString()!).ToArray();
    }

    /// <summary>
    /// Read a bulk-create <c>labels:[{key,value}, …]</c> array. Each entry tolerates the
    /// same key/value aliases as a single create (key|labelId, value|text|label). Entries
    /// missing a key are skipped here; an empty result falls back to single-create.
    /// </summary>
    private static List<(string key, string value)> LabelEntries(JsonElement p)
    {
        var list = new List<(string, string)>();
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("labels", out var arr)
            || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var key = StrAlias(e, "key", "labelId");
            if (string.IsNullOrEmpty(key)) continue;
            list.Add((key, StrAlias(e, "value", "text", "label")));
        }
        return list;
    }
}
