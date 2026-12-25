<sub>[README](../README.md) › [Docs](README.md) › Architecture</sub>

# 🏛️ Architecture

> For day-to-day usage see [SETUP.md](SETUP.md) and [EXAMPLES.md](EXAMPLES.md).

---

## High-level layout

Three projects, one shared core:

```mermaid
flowchart TB
    Core["<b>D365FO.Core</b><br/>Index · Extract · Metadata<br/>Scaffolding · Guardrails<br/>ToolResult · Settings"]

    Cli["<b>D365FO.Cli</b><br/>Spectre.Console.Cli<br/><i>d365fo</i> binary"]
    Mcp["<b>D365FO.Mcp</b><br/>StdioDispatcher<br/>JSON-RPC / stdio"]

    Cli  -- "in-process API" --> Core
    Mcp  -- "in-process API" --> Core

    classDef core fill:#1f6feb,stroke:#0b3d91,color:#fff,stroke-width:1px;
    classDef adapter fill:#f6f8fa,stroke:#57606a,color:#24292f,stroke-width:1px;
    class Core core;
    class Cli,Mcp adapter;
```

**Key invariant:** only `D365FO.Core` knows about D365FO. Both adapters are thin — each command is "parse args → call Core → render envelope".

---

## Output contract

Every command returns the same shape:

```json
{ "ok": true,  "data": { /* ... */ }, "warnings": [] }
{ "ok": true,  "data": { /* ... */ }, "freshness": { "synced": ["ContosoExt"], "ms": 1400 } }
{ "ok": false, "error": { "code": "UPPER_SNAKE", "message": "...", "hint": "..." } }
```

JSON on non-TTY stdout, rich tables on a terminal. Override with `--output json|table|raw`. Help and tables carry no ANSI escapes when stdout is redirected or `NO_COLOR` / `TERM=dumb` is set, so captured output is plain text. Exit codes: `0` success · `1` controlled failure · `2` unhandled exception.

## Local index (SQLite)

Single file at `$D365FO_INDEX_DB` (default `%LOCALAPPDATA%\d365fo-cli\d365fo-index.sqlite`). Schema defined in [`src/D365FO.Core/Index/Schema.sql`](../src/D365FO.Core/Index/Schema.sql), auto-migrated on first connection.

### AOT object type coverage

Type facts live in one table — [`src/D365FO.Core/ObjectTypes/ObjectTypeRegistry.cs`](../src/D365FO.Core/ObjectTypes/ObjectTypeRegistry.cs):
root element, AOT folder, MetaModel type, `IMetadataProvider` collection, `i:type`/abstract-root
policy, and which `generate` subcommand and MCP objectType expose it. The extractor, the index
model-detection heuristic, the scaffold writer's write guards, the generate commands' install
paths and the net48 bridge's kind tables all read it (the bridge shared-compiles the same file,
since it cannot reference the net10 Core). Folder names are ground-truthed against a full
`PackagesLocalDirectory` census, and `ObjectTypeRegistryAotTests` re-checks them whenever
`D365FO_PACKAGES_PATH` points at a real AOS — the check that would have caught the
`AxWorkflowType` folder that never existed.

| AOT Type | Directory | Notes |
|----------|-----------|-------|
| Table | `AxTable` | Fields, indexes, relations, delete actions, CacheLookup, OCC, ValidTimeState |
| Class | `AxClass` | Methods, CoC extensions, event handlers, lint flags |
| EDT | `AxEdt` | BaseType, extends, ReferenceTable, FormHelp, AnalysisUsage |
| Enum | `AxEnum` | Values, IsExtensible |
| Form | `AxForm` | Pattern, datasources, controls, extensions, Style, TitleDataSource |
| MenuItem | `AxMenuItemDisplay`, `AxMenuItemAction`, `AxMenuItemOutput` | Kind, object reference |
| Query | `AxQuery` | Root datasource, joins |
| View | `AxView` | Datasources, fields |
| DataEntity | `AxDataEntityView` | PublicEntityName, OData surface |
| Report | `AxReport` | Datasets, design |
| Service | `AxService` | Operations |
| ServiceGroup | `AxServiceGroup` | Service references |
| WorkflowType | `AxWorkflowTemplate` | Category, document class, supported elements (`AxWorkflowApproval` / `AxWorkflowTask`) |
| Map | `AxMap` | Fields, mapped tables |
| SecurityRole | `AxSecurityRole` | Duties, privileges |
| SecurityDuty | `AxSecurityDuty` | Privileges |
| SecurityPrivilege | `AxSecurityPrivilege` | Entry points, and data entity grants as entry points of type `DataEntity` |
| SecurityRoleExtension, SecurityDutyExtension | `AxSecurityRoleExtension`, `AxSecurityDutyExtension` | Duties and privileges added to the target (`SecurityExtensionGrants`, owned by the extending model) |
| SecurityPolicy | `AxSecurityPolicy` | PrimaryTable, ConstrainedTable flag, PolicyQuery, Operation, ContextType, constrained-table tree |
| ConfigurationKey | `AxConfigurationKey` | ParentKey, LicenseCode, IsEnabled |
| BusinessEvent | detected in `AxClass` | Category, ContractClass, `[BusinessEvents(...)]` attribute |
| Tile | `AxTile` | MenuItemName, TileType |
| Workspace | `AxWorkspace` | Layout descriptor (not AxForm) |

**Extraction:** walks `<root>/<Package>/<Model>/`, parallelises per-file XML parsing inside each model. `*FormAdaptor` packages skipped. Idempotent per model — re-extract replaces that model's rows only.

**Guardrails:** `StringSanitizer` strips control characters from free-form metadata (labels, descriptions) to defend against prompt-injection embedded in customer data. Pass `--raw-text` to opt out. Write operations use atomic swap (`.tmp` + move) with the previous file journaled on overwrite (`d365fo undo`); a `.bak` stays only when the journal cannot be written.

---

## Business Events indexing

Business events in D365FO are implemented as X++ classes extending `BusinessEventsBase` — there is no separate `AxBusinessEvent` directory in the AOT. The extractor detects them during the `AxClass` walk by:

1. Scanning class declaration source for `extends BusinessEventsBase`.
2. Extracting the `[BusinessEvents(classStr(EventClass), classStr(ContractClass), "Category", "Description")]` attribute arguments.
3. Storing `Name`, `Category`, `ContractClass`, `ModelId`, `SourcePath` in the `BusinessEvents` schema table.

Commands:
- `d365fo search business-event <query>` — search by name or category
- `d365fo get business-event <name>` — show contract class and attributes

---

## Security Policy (XDS) indexing

Extensible Data Security (XDS) policies restrict which rows a user can read or write based on the user's security context. They live in `AxSecurityPolicy` directories and are indexed with:

- `Name`, `PrimaryTable` (the table name), `ConstrainedTable` (a `Yes`/`No` flag), `PolicyQuery`, `Operation` (`Select` / `AllOperations`)
- `ContextType` (`RoleName` / `ContextString`) with `RoleName` or `ContextString`
- `Enabled`, `UseNotExistJoin`, `ModelId`, and the recursive constrained-table tree (`SecurityPolicyConstrainedTables`: name, `Constrained` flag, table relation, kind)

Members the provider omits (default-valued) are stored as NULL and reported as undetermined, not defaulted. `get security-policy` reads the bridge first (effective values) and falls back to the index; `security coverage` returns `Unknown` rather than `NotConstrained` when evidence is incomplete.

Policy details list omitted `Constrained` flags with tree paths such as `ConstrainedTables[0].Constrained` and report `Partial` evidence. Coverage labels a table `Primary` when applicable; otherwise repeated appearances are ranked `Constrained`, `Referenced`, then `Traversed`.

Commands:
- `d365fo search security-policy <query>` — find policies by name or constrained table
- `d365fo get security-policy <name>` — inspect full policy metadata
- `d365fo generate security-policy <name>` — scaffold a new XDS policy

---

## Lint rule categories

`d365fo lint` runs in-process heuristics against the SQLite index, without touching the VM. Several rules read the model's AOT files as well, and the answer warns when it cannot find a model's folder.

| Category | What it finds | Severity |
|----------|--------------|---------|
| `table-no-index` | Tables without any index. InMemory tables are skipped, `TableType` is read from the table's file | warning |
| `ext-named-not-attributed` | `*_Extension` classes missing `[ExtensionOf]` | warning |
| `string-without-edt` | String fields without an EDT | warning |
| `today-usage` | Calls of the global `today()` function, not names ending in `Today()` (`BPUpgradeCodeToday`) | warning |
| `do-insert-update` | `doInsert()` / `doUpdate()` / `doDelete()` calls in non-migration code | warning |
| `doc-comment-missing` | Public/protected methods without `/// <summary>` (a method without a modifier is public, `private` and `internal` ones are skipped) | note |
| `nested-select` | `while select` nested inside another loop (`BPCheckNestedLoopInCode`) | warning |
| `insert-in-loop` | A record `insert()` (no arguments, so not `Map.insert`) inside a loop body — suggest `RecordInsertList` (`BPCheckInsertMethodInLoop`) | warning |
| `tts-try-catch` | `try` opened inside `ttsbegin`/`ttscommit` with a `catch` other than `Exception::UpdateConflict` or `Exception::DuplicateKeyException`, which never runs there (`BPCheckNoTTSTryBlock`) | error |
| `empty-table-method` | Table method override with empty body — forces row-by-row DB ops (`BPCheckEmptyTableMethod`). Delegates and static methods are skipped | note |
| `batch-no-cango` | `RunBaseBatch` subclass whose `canGoBatch()` override returns `false` (the inherited one returns `true`) (`BPCheckBatchJobsEnabled`) | warning |
| `force-literals` | `forceLiterals` in a select — SQL injection risk | error |
| `public-instance-field` | Public instance fields on a class — violates encapsulation | warning |
| `cache-lookup-mismatch` | `CacheLookup` value inconsistent with `TableGroup` (`BPCheckTablePropertyMismatch`) | warning |
| `missing-delete-action` | A relation from a child table that sets no `OnDelete`, while the parent table declares no delete action for the child. Relations to a data entity or view are skipped (`BPCheckMissingDeleteActions`) | warning |
| `no-alternate-key` | Tables with unique indexes but no `AlternateKey = Yes` index (`BPCheckAlternateKeyAbsent`) | warning |
| `interface-method-no-body` | Interface method declared with `;` instead of an empty `{ }` body. Read from the model's `AxClass` files, not the index | error |
| `table-no-declaration` | `AxTable`, not a staging table, without a `<Declaration>` (TBL001). Read from the model's `AxTable` files | warning |
| `entity-no-declaration` | `AxDataEntityView` without a `<Declaration>`: builds and reads, never writes a row (ENT001). Read from the model's `AxDataEntityView` files | error |
| `entity-no-query-declaration` | `AxDataEntityView` whose `ViewMetadata` has no `classDeclaration` (ENT003). Read from the files | warning |
| `entity-relation-not-written` | Joined data source with `UseRelations=Yes` and no `<Relations>` on a writable entity: the generated persister never saves it (ENT002). Read from the files | warning |
| `staging-index-shape` | DMF staging table with no index that starts with `DefinitionGroup, ExecutionId`. Entity read from the files, staging indexes from the index. A staging table the index lacks is named in `warnings` | warning |
| `entity-action-not-granted` | Data entity OData action with no Invoke grant in any privilege that grants the entity. Read from the entity and privilege files | warning |
| `suppress-unknown-label` | Method-level `[SuppressBPWarning('BPErrorUnknownLabel', …)]` or `('BPUnusedStrFmtArgument', …)` on a method that uses a label that does not resolve in the index, or a label of the model's own label file. It hides every unknown label of the method. A method whose labels all come from another package and resolve is the intended use and is not reported. Read from the model's method sources | warning |
| `label-is-text` | `Label`, `HelpText` or `Caption` (or a form control's `Text`) that holds plain text instead of a label id (BPErrorLabelIsText, BPErrorHelpIsText). Read from the model's AOT files, AxReport left out | error |
| `operational-domain-property`, `subscriber-access-level-property` | Table or menu item whose `OperationalDomain` or `SubscriberAccessLevel` is missing or not what the build pipeline's newer BP extensions expect (`BPCheckTable…Property…`, `BPCheckMenuItem…Property…`). Read from the `AxTable` and menu item files | warning |
| `jobject-add-anytype` | An anytype value (`conPeek(…)`, an enumerator's `current()`, an iterator's `value()`, an `anytype` local) passed straight to `JObject.Add(name, value)` or `set_Item` on a variable declared `JObject` or `JArray`. Compiles, fails at run time with "Unable to cast object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'". Read from the model's method sources | warning |

Use `--category <name>[,<name>…]` to run specific rules. `--format sarif` emits SARIF 2.1.0 for CI.

Team rule packs (`.d365fo/rules/*.json`, `D365FO_LINT_RULES_PATH`) add declarative rules, loaded and
evaluated by `D365FO.Core.Analysis.LintRulePacks` over the AOT files: an element path with a
condition, or a regular expression over method source with a timeout. `--list-rules` shows every
rule with its origin. A pack's `overrides` set the severity of built-in categories and validator rule
ids, and `validate xpp` runs the pack rules of the document's kind through
`D365FO.Core.Validation.XppPackRules`. See [CAPABILITIES.md — Team rule packs](CAPABILITIES.md#team-rule-packs).

---

## Form pattern engine

`D365FO.Core.FormPatterns` ports the MCP server's form pattern engine: a
data-driven catalog of Microsoft form patterns plus a pure structural validator.

**Catalog** (`FormPatternCatalog`): 20 top-level patterns (SimpleList,
SimpleListDetails, DetailsMaster ±Tabs, DetailsTransaction, Dialog, DropDialog,
TableOfContents, Lookup, ListPage, Workspace ±Operational, Form Part / FactBox
variants, Simple Details, legacy Task patterns, Wizard) and 16 container
sub-patterns (FieldsFieldGroups, CustomAndQuickFilters, SidePanel,
ToolbarAndList, workspace sections, …). Each spec encodes what the Visual
Studio pattern engine enforces — required containers, ordering, allowed child
control types, applicable sub-patterns, expected properties, known
`PatternVersion`s — as data, sourced from Microsoft Learn guideline docs and
reference forms.

**Validator** (`FormPatternValidator`, rules FP001–FP011):

| Rule | Severity | What it finds |
|---|---|---|
| `FP001` | error | Unknown `<Pattern>` on Design / unknown sub-pattern on a container |
| `FP002` | error / warning | Unknown `PatternVersion` (error); older or newer-than-catalog version (warning) |
| `FP003` | error | Required node missing (e.g. SimpleList without a Grid) |
| `FP004` | error | Child control type not allowed in a patterned container |
| `FP005` | error | Required children out of order (e.g. Grid before ActionPane) |
| `FP006` | warning | Container that requires a sub-pattern has none ("unspecified") |
| `FP007` | error | Sub-pattern applied to an unsupported control type / parent pattern |
| `FP008` | warning | Datasource expectation unmet (count / header+lines) |
| `FP009` | warning | Design/control property differs from the pattern default |
| `FP010` | warning | No `<Pattern>` declared on Design at all |
| `FP011` | error | A property the sub-pattern requires is unset or different (FieldsFieldGroups: `ColumnsMode=Fill`) |

Only structural rules (FP001–FP005, FP007, FP011) are errors and may block writes;
the rest are recommendations. The `Design` walker is namespace-agnostic
(AxForm XML mixes the `Microsoft.Dynamics.AX.Metadata.V6` default namespace
with `xmlns=""` resets) and resolves extension controls (QuickFilter) via
`FormControlExtension/Name`.

**Write gate:** `generate form` (CLI and MCP adapter) self-tests the generated
XML and fails with `FORM_PATTERN_VIOLATION` on structural errors while
`D365FO_FORM_PATTERN_ENFORCE=true` (default). A golden-gate test asserts every
template the scaffolder emits passes its declared pattern. Surface commands:
`get form-pattern` (spec catalog), `validate form-pattern` (file/stdin,
exit 2 on errors).

---

## Metadata Bridge

`D365FO.Bridge` is a .NET Framework 4.8 child process that loads D365FO's own `IMetadataProvider`. The CLI spawns it on demand over stdio JSON-RPC. Activate with `D365FO_BRIDGE_ENABLED=1`.

| Variable | Purpose |
|---|---|
| `D365FO_PACKAGES_PATH` | Primary `PackagesLocalDirectory` root |
| `D365FO_CUSTOM_PACKAGES_PATH` | Additional roots (semicolon/comma-separated). Used for UDE dual-folder setups — see [CUSTOM_EXTENSIONS.md](CUSTOM_EXTENSIONS.md#two-package-trees-ude-and-split-setups). |
| `D365FO_BIN_PATH` | D365FO binaries directory (resolves metadata assemblies) |
| `D365FO_BRIDGE_ENABLED` | `1`/`true` enables bridge-primary reads |
| `D365FO_BRIDGE_PATH` | Override bridge exe location |

Provides: authoritative per-object reads (`get` commands), file create/update/delete (`generate --install-to`), cross-reference queries against `DYNAMICSXREFDB` (the fallback for `find refs --xref`, which queries the database directly first — both run the same `D365FO.Core/Xref/XrefQuery.cs`, compiled into the bridge as shared source), model folder resolution. Non-Windows environments fall back to the SQLite index automatically. `get` responses carry `_source: "bridge"` / `"index"` so callers can audit which store answered.

## MCP coexistence

`D365FO.Mcp` forwards to the same `D365FO.Core` primitives as the CLI. It speaks the `ModelContextProtocol` C# SDK over stdio and exposes **27 consolidated, discriminator-based tools** (a single tool dispatches on a `type` / `objectType` / `mode` / `action` / `domain` / `include` field — mirroring the upstream `d365fo-mcp-server`). Index, bridge, and guardrails are shared — both adapters see identical data.

Adding or consolidating a tool: edit `ToolCatalog` (the discriminator binder) + the backing methods on `ToolHandlers`. The CLI picks it up once a command wraps the same `MetadataRepository` call; keep each command's `mcpTool` label in `SchemaCommand` pointing at the unified tool.

**Daemon mode** (`d365fo daemon start`) keeps the SQLite handle and read caches hot. Also starts one `FileSystemWatcher` per packages root (`D365FO_PACKAGES_PATH` and every `D365FO_CUSTOM_PACKAGES_PATH` root) that re-syncs the changed model when `*.xml` or `*.label.txt` files change, keeping its method-source index (debounce 3 s; disable with `--no-watch`).

**Refresh after writes.** Every journaled write (`generate`, `modify`, `delete`, `undo`, label writes) tells `IndexAutoRefresh` which model it touched. The CLI process and each MCP tool call open a scope around the command, and the touched models are re-synced before the result is rendered, which then carries `data.indexRefreshed`. Opt out with `--no-refresh` or `D365FO_AUTO_REFRESH=0`.

**Read-through freshness.** Before a read tool runs, both MCP transports call `IndexReadFreshness.EnsureFresh` (at most once per `D365FO_READ_FRESHNESS_TTL` seconds per index, default 10). It compares each custom model's on-disk fingerprint (`IndexSync.ScanModel`, the same one `index refresh` uses to skip a model) with the stored one and re-syncs the models that differ through `IndexAutoRefresh.RefreshModel`. Standard models are not scanned. It takes the index write lock with no wait: when another writer holds it, the read answers from the current rows with an `index-busy` warning. A sync empties the duplicate-call cache. The envelope gains `freshness: { synced, ms }` only when something was synced. One-shot CLI reads run the same check only with `D365FO_READ_FRESHNESS_CLI=1`.

## HTTP transport

`D365FO.Mcp` can run `--http --port <p>` instead of stdio (`POST /mcp`, `GET /health`). Auth is an `X-Api-Key` header, checked against the `API_KEY` environment variable; if unset the endpoint runs unauthenticated and logs a startup warning. `MCP_SERVER_MODE` (`full` / `read-only` / `write-only`) gates the tool surface on both transports. See [docs/CAPABILITIES.md](CAPABILITIES.md) for the full env-var table.

## Modification journal & undo

Every metadata write appends an entry to a FIFO-pruned journal at `<index-dir>/journal/`. `d365fo undo [--steps N] [--dry-run]` replays entries in reverse through the same write path that produced them. `d365fo modify method` (structured method-body replace via the Bridge) belongs to this same write-tracking system — its writes are journaled and undoable like any other.

## Editor connect

`d365fo connect <url>` points a local MCP client config (`.mcp.json` for Claude, `.vscode/mcp.json` for VS Code) at a deployed HTTP `D365FO.Mcp` instance — writes the server entry, optional `X-Api-Key`, and probes `GET /health` before saving.

---

## See also

- [SETUP.md](SETUP.md) / [EXAMPLES.md](EXAMPLES.md) — day-to-day usage.
- [TROUBLESHOOTING.md](TROUBLESHOOTING.md) — common failure modes and fixes.
- [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md) — why CLI + Skills is cheaper per turn than MCP.
- [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md) — coming from `d365fo-mcp-server`.
