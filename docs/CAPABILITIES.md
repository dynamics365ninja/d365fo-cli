<sub>[README](../README.md) › [Docs](README.md) › Capabilities</sub>

# ✨ d365fo-cli — Capabilities & Feature Overview

Full reference of what the tool provides. For setup see [SETUP.md](SETUP.md), for worked examples see [EXAMPLES.md](EXAMPLES.md), for internals see [ARCHITECTURE.md](ARCHITECTURE.md).

---

## Index

Reference validation checks kernel enum member names against the metadata-provider
catalog when available, through one bridge connection and one time budget per
validation run. A member the catalog does not list is an error. When the catalog cannot
answer (bridge off or missing, startup or transport failure, timeout, provider
unavailable, `READ_FAILED`, enum not found) kernel members are reported as unverified
warnings, not as proven references.
AOT enum handling remains compatible with extension-added values. Label validation
accepts indexed keys stored as full label tokens as well as bare keys.

The SQLite index (`$D365FO_INDEX_DB`) stores AOT metadata extracted from `PackagesLocalDirectory`. It covers 22 AOT object types and is populated by `d365fo index extract`.

By default the index stores object/method *metadata* only — method bodies (the X++ source) are parsed for lint flags and then discarded; the canonical source stays in the AOT XML on disk. Pass `--index-source` to additionally full-text index method bodies into `MethodSourceFts` (see below). The choice is remembered per model: a later `index extract`, `index refresh` or `index sync` that passes neither `--index-source` nor `--no-index-source` keeps each model as its last extract left it, so the post-write `index refresh --model <Model>` no longer drops the model from `find refs`.

### Index maintenance commands

| Command | What it does |
|---------|-------------|
| `index build` | Create or migrate the schema in-place |
| `index extract` | Full extraction of all packages |
| `index extract --model <M>` | Scoped extraction of one model (seconds) |
| `index extract --index-source` | Also full-text index X++ method bodies (opt-in; enlarges the DB, accelerates `find refs`). Remembered per model. Also available on `index refresh` and `index sync`. |
| `index extract --no-index-source` | Drop the extracted models' method bodies from `MethodSourceFts` and stop re-indexing them. Also on `index refresh` and `index sync` (MCP `index_sync(noIndexSource=true)`). |
| `index refresh` | Re-extract only models whose content fingerprint changed |
| `index refresh --force` | Re-extract all models regardless of fingerprint |
| `index refresh --prune` | Also delete the rows of models whose folder is no longer under any configured packages root |
| `index status` | Show per-model row counts and last-extracted timestamps, and `departedModels`: models indexed from a folder no configured root holds any more |
| `index history` | Show per-model extraction run history |
| `index export` | Dump the index to a portable archive |
| `index import` | Restore from an archive |
| `index cross-check` | Report where this tool's catalogs are narrower than the installation |
| `index optimize` | Checkpoint the WAL, then `VACUUM` + `ANALYZE` to compact and re-plan |
| `doctor` | End-to-end health check: active profile, paths, schema version, object counts, and the cross-reference database (`xref.reachable` with the LocalDB state, `xref.populated` per custom model) |
| `platform status` | UDE only: the newest XPP config (`XPPConfig\<environment>___<version>.json`) against the platform the active profile points at, and the XRef database name. Reads only |
| `platform bind [--xpp-config <name>] [--dry-run]` | UDE only: write the packages, bin, model store and XRef paths of an XPP config into the active profile, plus a version stamp (see below) |
| `config list` / `show` / `use` / `current` | Named configuration profiles, one per environment/UDE; select per call with the global `--profile <name>` (see [CONFIGURATION.md](CONFIGURATION.md#named-profiles)) |

`index sync <TARGET>` re-reads a single model — pass the model name, or a path to any file
inside it and the model is read off the packages layout. It is the repair for an edit this tool
did not make (Visual Studio, a git pull, a colleague); writes through `generate` / `modify` /
`delete` / `undo` / the label writers already refresh the index themselves.

**Every journaled write re-indexes the model it touched** before its result is returned, so
`generate table` followed by `generate entity --table` in the same session finds the table. The
result carries `data.indexRefreshed: { model, elapsedMs }` (plus `models` when one write touched
several). The refresh keeps the model's method bodies in the full-text index when it had them, and
only runs for writes that land under a configured packages root: a scaffold written with `--out`
to a scratch folder is not part of the index. Turn it off per call with the global `--no-refresh`,
or for a process with `D365FO_AUTO_REFRESH=0`. The MCP server does the same for every tool call
that writes (`generate_object`, `modify_object`, `modify_method`, `labels`, `delete_object`,
`undo_last_modification`). A model is the unit because the writer replaces a model's
rows atomically: a single-object write would delete the rest of that model.

**Reads in the MCP server re-sync a custom model that changed on disk first** (read-through
freshness). Before a read tool answers, the server compares each custom model's folder with the
fingerprint its last sync stored (file count, newest file time, file names), and re-syncs the
models that differ. An object saved in Visual Studio, written by another MCP server or brought in
by `git checkout` is then found by the next read, without an `index sync`. The answer carries
`freshness: { synced: [..], ms }` only when a model was synced, and nothing extra otherwise.

- The check runs at most once every `D365FO_READ_FRESHNESS_TTL` seconds (default 10) per index.
  A read inside that window answers from the index as it is. On a UDE with three custom models
  (1,938 files) one check takes 50 to 120 ms, and re-syncing a model of 1,800 files 1.4 to 3.2 s.
- Only models the index marks custom are compared. Standard models are never scanned.
- A deleted or renamed file is noticed. A file copied in with an older timestamp, that replaced a
  file of the same name, is not.
- When another process is writing the index (`INDEX_BUSY`), or a sync fails, the read still
  answers from the current index and says so in `warnings`. The next check after the TTL tries again.
- `index_status`, `index_history`, `get_workspace_info`, `get_knowledge`, `explain_build_error`
  and `journal_list` skip the check. `index_status` still reports the staleness it finds.
- Turn it off with `D365FO_READ_FRESHNESS_TTL=0` or `D365FO_AUTO_REFRESH=0`.
- One-shot CLI reads (`search`, `get`, `find`, `security`, `read`, `validate`, `analyze`, `lint`
  and the other read commands) do the same check only with `D365FO_READ_FRESHNESS_CLI=1`. A CLI
  process cannot share a TTL with the call before it, so each read would pay for the walk. The
  answer then carries `freshness` the same way.

A model whose folder leaves every configured root (a repository moved to a new clone, a model
deleted, a root dropped from `D365FO_CUSTOM_PACKAGES_PATH`) is never visited by a refresh again, so
its rows would stay forever. `index status` and `doctor` report it under `departedModels`, and
`index refresh --prune` (or `index sync --prune`, MCP `index_sync` with `prune: true`) deletes its
rows. Pruning is never automatic, and a model whose root is missing right now (an unmounted drive)
is kept. While any configured root is missing (perhaps mistyped), no model is judged to be outside
the roots. A model found under a root but indexed from another folder is reported as relocated:
`index sync <Model>` is the fix for that, not a delete.

### `index cross-check`

Every catalog this tool answers from — the form-pattern registry, the object-type registry, the
DataContract catalog — is generated from one platform version and then committed. That makes it
right when it was made and silent about drift afterwards. This asks the installation instead.

```sh
d365fo index cross-check                       # gaps only
d365fo index cross-check --show-uncovered      # plus families the tool does not cover
```

Two findings, deliberately kept apart:

- **Gaps** are where the tool will be *wrong* — something the installation uses that a catalog
  claims to cover and does not. A form pattern in the wild that the registry has never heard of
  means `generate form`, `form-pattern validate` and `form-pattern repair` cannot judge those
  forms, and will say so in the confident voice of a tool that has a catalog. Exit code 2.
- **Uncovered** families are where the tool is merely *narrow* — an AOT folder it was never built
  to handle. On a real installation that is dozens of entries (40 of 83 on the box this was
  written against), so it is off by default and never fails the command.
- **Index coverage** is the third finding: models present under the packages roots that the index
  never extracted are reported as an `index-coverage` gap, so a partial index no longer reads as
  clean. Coverage still checks reachable custom roots when the primary root is absent. The result
  lists `inspected` and `notInspected`; a configured root that is unavailable makes the report
  `partial` rather than confirming full coverage. Object-level contents are never compared with disk.
- `index status` shows the same `coverage`, warns `partial-index` for known missing models and
  `coverage-unchecked` for unavailable configured roots, and explains
  that `staleness.truncated` only means the modification-time scan stopped at 5000 files — it says
  nothing about index completeness. Staleness now watches the configured custom models, including
  those inside a package folder, instead of a capped scan of the whole packages root.
- `index extract --model <NAME>` matches a model folder **or a package name** (`ApplicationSuite`
  expands to its models); a filter matching nothing fails with `MODEL_NOT_FOUND` instead of
  succeeding with zero models.

The fix for a gap is to regenerate the named catalog on the installation that produced it
(`scripts/emit-form-patterns.ps1`, `scripts/emit-metadata-contracts.ps1`), not to hand-add an entry.

---

### `platform` — follow a UDE to its next platform version

A unified developer environment (UDE) moves to a new platform version about every two weeks. Each
version brings a new `PackagesLocalDirectory` under `%LOCALAPPDATA%\Microsoft\Dynamics365\<version>`,
a new cross-reference database and a new XPP config that names both. A profile written for the old
version keeps pointing at it.

```sh
d365fo platform status                 # newest config against the profile, and the XRef database
d365fo platform bind --dry-run         # the diff, nothing written
d365fo platform bind                   # write it into the active profile
d365fo index refresh --force --prune   # read every model of the new platform, drop the old rows
```

`platform bind` writes `D365FO_PACKAGES_PATH` and `D365FO_BIN_PATH` (the config's `FrameworkDirectory`),
`D365FO_XREF_CONNECTIONSTRING` (from `CrossReferencesDbServerName` and `CrossReferencesDatabaseName`,
integrated security), and the stamp `D365FO_PLATFORM_VERSION` / `D365FO_PLATFORM_XPP_CONFIG`. The
config's `ModelStoreFolder` is added in front of `D365FO_CUSTOM_PACKAGES_PATH` when it is not there
yet (other roots stay), and becomes `D365FO_WORKSPACE_PATH` only when that is unset. Every other key
of the profile is kept. It writes only into a named profile, never into the global `settings.json`,
and refuses (writing nothing) when the config cannot be read or names a folder that does not exist.
By default it takes the newest config of the profile's environment: the stamp names it, or the
packages path, or there is only one. With configs of several environments and nothing to tell them
apart, it asks for `--xpp-config <name>`.

`doctor` warns `profile on 10.0.x, newer config 10.0.y exists` (no row on a machine without XPP
configs). `index refresh` warns `platform-changed` when the standard models in the index were read
from another version folder than the one it reads now, and names `index refresh --force --prune`.
It does not rebuild by itself: reading every standard model again takes many minutes.

Not done by this tool: downloading a platform (`pac tool xpp install`, or Visual Studio) and
creating or restoring its cross-reference database. `platform bind` only points the profile at what
is already on disk. An empty cross-reference database for a custom model is filled by
`d365fo build --model <Model> --xref`.

### `ude status` — which environment a deploy would reach

```sh
d365fo ude status                        # pac env who, the XPP config, and a probe of the endpoint
d365fo ude status --no-network           # without the probe
d365fo ude status --environment https://contoso-dev.crm.dynamics.com
```

Visual Studio deploys to the environment it is connected to, and `pac package deploy` to the one the
Power Platform CLI is connected to. Neither is necessarily the environment the XPP config, and so the
compiled code, was made for. `ude status` puts the three side by side:

- `pac`: the result of `pac env who` (user, environment name, unique name, URL, environment id). `pac`
  is `--pac`, then `D365FO_PAC_PATH`, then `pac` on PATH. Not installed or not signed in is a
  warning with the command that fixes it.
- `xppConfig`: this machine's newest XPP config, as `platform status` reads it.
- `sameEnvironment`: whether the config's environment name is the first label of pac's host, its
  unique name or its display name. A mismatch is the warning `environment-mismatch`.
- `endpoint`: one unauthenticated `GET <url>/api/data/v9.2/`. It sends no token and reads no data. A
  reachable environment answers 401 with the sign-in it expects, whose tenant id is reported. 5xx or
  no answer is the warning `endpoint-unreachable`. Only https URLs are probed.

It reads only. It does not say which models are deployed or when the last deployment ran: that needs
a signed-in call to the environment. CLI-only, like `platform status`. Run it before `ude deploy`.

### `ude deploy` — deploy to a UDE, only when the target is named

```sh
d365fo ude deploy --package out/FleetManagement.zip --dry-run                    # the plan, nothing deployed
d365fo ude deploy --package out/FleetManagement.zip --confirm contoso-dev        # deploy, no database sync
d365fo ude deploy --solution-root . --db-sync Module --modules FleetManagement --confirm contoso-dev
```

Runs `pac package deploy --package-type erp` (Power Platform CLI, .NET Framework build, so Windows)
with a deployable package `.zip` (`pac package compile --package-type erp` writes one per model) or a
solution root with `.erp/xpp.json`.

- **Confirmation.** Nothing is deployed unless `--confirm` names the target: its host
  (`contoso-dev.crm.dynamics.com`), the first label of the host (`contoso-dev`), its URL or its
  environment id. Without it the answer is `CONFIRMATION_REQUIRED` with the name to pass. `yes` or
  another environment's name refuses too.
- **Dry run.** `--dry-run` runs only `pac env who` and returns the plan: the target, the environment
  pac is connected to, the package, the database sync and the exact pac command line.
- **Target.** `--environment`, else the environment pac is connected to. It is always passed to pac as
  `--environment`, so a `pac auth select` elsewhere between the plan and the deploy cannot redirect
  it. A target other than pac's connection, or other than this machine's newest XPP config, is a
  warning in the plan.
- **Database sync.** `None` unless `--db-sync Full` or `--db-sync Module --modules …`. Incremental
  sync needs an argument file and is left to pac itself, and Release packages (which force a full
  sync) are not offered.
- **Failure.** A non-zero exit is `DEPLOY_FAILED` with pac's last lines and where the operation logs
  are (Operation History in the Finance and Operations Package Manager app). pac is stopped after two
  hours (`DEPLOY_TIMED_OUT`): the deployment may still be running in the environment.

CLI-only: it changes a live environment, and the confirmation is a person typing its name.

## Search & Discovery

### `search`

Fuzzy substring search across every indexed type.

A name equal to the query (case-insensitive) comes first, so `search class SalesLineType --limit 3`
starts with `SalesLineType`. Then custom models before Microsoft's, as before, and within each a
name that starts with the query before one that merely contains it. In the per-kind searches (`search class`, `search table` and the others above
`search any`) `*` matches any run of characters and `?` one character (`search class Sales*Type`).

```
search table|class|edt|enum|query|view|entity|report|service|workflow|label
search business-event|security-policy|configuration-key|tile|workspace
search any <query> [--kind k,k,…]   — UNIONs all types, returns byKind counts and a hint when empty
                                      (security roles, duties, privileges and extensions, KPIs,
                                      aggregate measurements and dimensions, license codes, macro
                                      dictionaries and resources included)
search <query>                      — the same: a first word that is not a sub-command runs `search any`
search form|menu-item|map|method <query> — runs `search any <query> --kind form|menuitem|map|method`
```

`form`, `menu-item` and `map` have no sub-command of their own, but agents type them anyway.

A name that equals the whole query, in any casing, comes first, so `search any CustTable --limit 5`
returns the exact match before the names that only contain it. `get map <NAME>` reads one map.
`search form CustTable` used to become `search any form CustTable` and fail on the stray second
word. It now runs `search any CustTable --kind form`, with every other option passed on. Adding
`--kind` as well is not rewritten, so two filters fail rather than one being dropped.

`search method <query>` finds class and table methods by name and answers `Owner.method`. Methods are
not part of the search over every kind: when that finds nothing and a method has the name, a warning
says so.

**Relative paths.** `--relative-paths` (MCP `relativePaths: true`, or `D365FO_RELATIVE_PATHS=1` for
every call) shortens the file of each hit to `<Package>\<Model>\<AxFolder>\<Name>.xml` and lists the
packages root(s) once in `data.sourceRoots`. `Path.Combine(sourceRoots[sourceRoot ?? 0], sourcePath)`
is the file. It is taken by the `search` kinds whose hits carry a file (class, table, query, view,
entity, report, service, workflow, business-event, security-policy, tile, workspace) and by
`find extensions`, `find refs`, `find batch-jobs` and `find object`. The hits of `search any`, `edt`,
`enum`, `configuration-key`, `label` and `models objects` carry no file, and `get` stays absolute,
since one path repeated once saves nothing.

### `get`

Full metadata for one named object. Returns a structured JSON envelope.

```
get table|class|edt|enum|form|menu-item|query|view|entity|report
get service|service-group|map|role|duty|privilege|label
get business-event|security-policy|menu|tile
get method <Owner> <method>   — one method's source; also `get method <Owner>.<method>`
```

`get method` is the CLI name of the MCP `get_method` read. Next to the source it gives the method's whole `signature`, its `access`, `static`, `returnType` and `parameters`, and the `flights` (`XFlight::instance().isEnabled()`) and `features` (`isFeatureEnabled(...)`) its body checks. So you can see that a method is `internal`, or that a flight picks its code path, without reading the body. The full `get class` answer gives each method's `access` too. It finds whether the owner is a class, a table or a form, then answers exactly what `read <kind> <Owner> --method <method>` answers (`--lines` and `--around` too). When a table and a form share the name, the kind that declares the method wins. When both declare it, the call is refused with the `--kind table|form` choices in the hint, rather than one being picked.

`get class|table|form|view|query|entity <Name> --source` runs `read` on the same kind: `get` returns metadata and `read` the X++, so the flag names the other command. Every other option is passed on to `read`, so one it does not accept fails rather than being dropped.

`get query` and `get view` show the data source tree in `sources`: each data source has its `table`, its `parent`, the `joinMode` (`InnerJoin` when the XML leaves it out), the `relations` (`field` of the data source itself equals `joinField` of `joinDataSource`, or `relationName` for a relation of a table), the `ranges`, and `groupBy`, `having` and `sortFields` on the root. A composite query has `baseQuery` and `addedRanges`. In `get view` a computed column has `computed: true` and its `viewMethod`; read that method with `read view <Name> --method <M>`. A view on a query has the data sources of that query, and `sourcesFrom` names it.

An unknown sub-command (`get metod`, `find field`) answers with the sub-commands that do exist, inline in `error.hint`, and the closest one by edit distance when one is close. An unknown top-level command lists the commands the same way.

`get table <T> --brief` returns a summary: the table's properties, each field's name, type and EDT, index names with their fields, and the relations the table declares with their related table. It is a fraction of the full answer (no field labels or property bags, no field groups, relation constraints or method signatures, just `methodCount`), so read it first and ask for parts with `--include` when you need them. `--brief --include methods` adds each method's name, `static`, return type, the return type's kind (`primitive`, `edt`, `enum`, `table`, `class`, …) and its base type, so one call types both the fields and the methods. It does not combine with other parts or `--merged`. MCP: `get_object_info(objectType=table, detail=brief)`, with `methods=true` for the methods.

`get class <C> --brief` returns the class's properties and each method's name and signature, without bodies. Each method is read from its source: `signature` is the whole declaration on one line (also when the parameters are on many lines), with `access` (`public`, `protected`, `private` or `internal`; `public` when none is declared), `static`, `returnType` and `parameters` (`type`, `name`, `default`). Through the bridge the full answer carries every method's source, so the brief is a small fraction of it. Read one body with `get method`. From the index, inherited methods are counted (`inheritedMethodCount`), not listed. MCP: `get_object_info(objectType=class, detail=brief)`.

`get form <F> --brief` returns the form's properties, the design's pattern, style and caption, each data source with its table, join source, link type, field count and method names, the top-level controls with how many controls each holds, and the form's method names. The full answer carries every data source field's and every control's property bag and every method body. Without the bridge the index has the data sources and their tables only. MCP: `get_object_info(objectType=form, detail=brief)` (index shape).

`get table <T> --odata-metadata` emits an OData `<EntityType>` + `<EntitySet>` XML fragment for the table.

`get form <F> --design` returns design properties and the nested control tree,
including `tile`, `part`, menu-item bindings and `referenceField`. Each design
and control also has a `properties` array preserving all other XML properties as
`name`, `value`, `attributes`, and recursive `children` (including part links).
`Controls` and `Methods` are exposed separately rather than duplicated there,
including control overrides in `SourceCode/DataControls`. `--design` does not
combine with `--brief`. `get tile` adds query, display, size and type metadata. `get menu <M> --merged` applies menu
extension additions with parent-scoped placement and property modifications; non-empty
`Customizations` are not supported and return an error.

Query reads add ranges, sort fields (with the data source each field belongs to)
and dynamic-field flags. Menu elements carry `menuItemName` and `menuItemType` for
menu items and `menuName` for menu references. Entity reads keep `matchedOn` and
add keys, public/data-management flags, staging table, methods and field edit flags.
Privilege reads retain their flat entry-point payload and add data-entity grants.
These reads use the enabled metadata bridge or local source XML. Query, entity
and privilege reads still work on an index-only installation, with an explicit
`METADATA_SOURCE_UNAVAILABLE` warning instead of fabricated rich values. Bridge,
access and XML parse failures remain errors.

`get object` supports `--design` for forms and `--merged` for menus; `get batch`
accepts both flags and applies each only to its matching kind. The MCP
`get_object_info` and `batch_get_info` routes expose the same options and rich
payloads. Batch warnings and errors belong to individual items.

Names are matched case-insensitively (`class:dirparty` finds `DirParty`); the answer has
the AOT casing. Each table field in a `get batch` / `get object` answer carries `baseType`
(`String`, `Real`, `Enum`, …) next to its EDT, and `get edt` gives `BaseType` from the bridge
too. `get map <NAME>` (kind `map` in `get object` / `get batch`, MCP `objectType=map`) returns a
table map's fields with their base types, the tables it is mapped onto, and its methods, read
from the map's XML.

A kernel type, defined by the X++ runtime with no AOT element (`RecId`, `CreatedDateTime`,
`DataAreaId`, `NoYes`, `DialogButton`, `Common`, `xSession`, `DateTimeUtil`), is answered with
`kernel: true` and its base type where known, not with `*_NOT_FOUND`. So a name that does not
exist and a kernel name are told apart. The kernel lists are the ones `validate` uses.

### `security`

Security hierarchy, mirroring the MCP `security_info` tool. (`get role|duty|privilege` and `get security` remain as aliases.)

```
security role <Name>           — Role: duties + privileges
security duty <Name>           — Duty: privileges
security privilege <Name>      — Privilege: entry points
security coverage <Object>     — Role → Duty → Privilege routes that reach an object, extensions included
security coverage --model <M>  — menu items, data entities and service operations of a model that no role reaches
security coverage --changed [--base <REV>] [--repo <PATH>]
                               — the same check over the objects changed in git (untracked files included)
security any <Name>            — role, duty or privilege by that name, else the coverage of the object
security <Name>                — the same as `security any`
```

`security coverage --model` and `--changed` check that each menu item, data entity and service operation in scope sits in a privilege, the privilege in a duty or directly in a role, and the duty in a role. Role and duty extensions count. Each gap names `missingLink`, the first link the index cannot prove: `privilege` (no privilege grants it), `duty` (its privileges are in no duty and no role) or `role` (their duties are in no role), with the privileges and duties it did find. `--changed` reads the menu items, data entities and services that changed since the merge base of `<base>` and `HEAD` (committed or not) or that are untracked, and checks every operation of a changed service. `--model` with `--changed` keeps the changed objects of that model. `--limit` caps the gaps listed (default 100, `0` lists all). The counts always cover every gap. The MCP form is `security_info(mode=coverage)` with `model`, or `changed` with `base` and `repo`, and no `object`.

What it does not see is in `warnings`: roles and assignments made in the database, licence and configuration keys, and whether anyone holds the role. An index built before schema v26 has no role or duty extensions and no data entity grants. On such an index the data entities are left out and counted in `dataEntitiesNotChecked`, and `warnings` asks for `d365fo index refresh`.

`security any` checks role, duty and privilege in that order, and otherwise gathers coverage from every place the index knows the object is secured: the entry-point types it is granted under, the menu items that open it, and the table itself (record-level XDS). `alsoMatched` names the other kinds the name matched, for the strict sub-command. A name none of those know is `SECURITY_NOT_FOUND`, never an empty coverage.

### `form-pattern`

Form-pattern advisor, spec catalog, and structural validator (mirrors the MCP `object_patterns` tool, `domain=form`).

```
form-pattern analyze [--pattern P|--table T|--similar-to Form]  — pattern histogram / advisor
form-pattern spec [Name]        — required structure tree, versions, reference forms
form-pattern validate [File]    — FP001–FP011 structural validation of AxForm XML
form-pattern repair [File]      — auto-fix the deterministic violations; dry-run unless --apply/--out
                                  --control <Name> repairs one subtree (a TabPage) and nothing else
```

A `Custom` pattern or sub-pattern is reported as FP001 **warning**, as Visual Studio does
(`BPWarningFormDesignOrControlsWithCustomPattern`): it builds, but nothing checks the
container's structure.

`repair` applies the fixes the validator already describes, and only those with a
single correct outcome: insert a missing required control (FP003), reorder the
Design root into spec order (FP005), pin `PatternVersion` (FP002), reset a drifted
pattern-default property (FP009), apply an unambiguous container sub-pattern (FP006),
and adopt an unpatterned form into `--pattern X` (FP010). It never deletes a control:
a disallowed child (FP004), a sub-pattern on the wrong control type (FP007), a
datasource gap (FP008), or a container with several candidate sub-patterns are
reported under `skipped` with the reason, for a human to resolve. Exit code 2 when
violations remain.

On a large existing form a whole-form repair proposes changes to controls nobody touched;
`--control <Name>` (MCP: `control`) repairs that control's subtree only and leaves everything
outside it — Design properties included — as it was.

### `find`

Cross-reference queries.

```
find coc <Class>[::<method>] [--limit N] — Chain-of-Command wrappers (first 100 by default, `total` when cut). Each row has `targetKind` (`class`, `table`, `form`, `formdatasource`, `formdatafield`, `formcontrol`, …) and `targetElement` (the data source or control), so a form wrapper and a table wrapper of the same name are told apart. `wraps` is true for a method that calls `next` and false for one the extension adds, and an extension class with no method has one row with `targetMethod: null`
find usages <needle> [--kind k,k,…]  — All references by kind
find extensions <target> [--kind K]   — All object extensions: table, form, EDT, enum, view, map, menu, query, data entity, menu item (display, action, output) and workflow (type, approval, task). `--kind` takes the base object's kind, case ignored
find handlers <object> [--limit N]    — Event subscribers: SubscribesTo, DataEventHandler, Form*EventHandler, Pre/PostHandlerFor (first 100 by default, `total` when cut)
find relations <table>                — FK relations
find fields <name|EDT>                — Tables that declare a field name or EDT (exact). `find tables-by-field` is the same command, named like the MCP tool
find refs <needle>                    — Who uses it: one row per object + matching methods (FTS5 when `--index-source` was used, else on-demand source scan); --lines N for sample lines. A form hit names its member: `init`, `CustTable.init`, `CustTable.AccountNum.modified`, `OkButton.clicked`. Each model is answered from the index when it has source indexed, else from disk. Without `--model` the scope is the source-indexed models plus the custom models (`D365FO_CUSTOM_MODELS`); `--all-models` scans every other model from disk too. The answer carries `scope` and a `coverage` block (models from the index, from disk, not searched). `Owner.member` (or `Owner::member`) without `--xref` searches the member and keeps methods that also mention Owner, flagged `match.kind: member-text`. A method's own declaration is not a reference to it. A needle the index does not know gets a `hint`, and so does a table, whose metadata uses a code scan cannot see
find refs --xref                      — The compiler's where-used from DYNAMICSXREFDB, queried directly: one row per object + members + reference kinds; --lines 1 for path/line/kind. `Owner.member` covers fields, methods and enum values (also `Enum::Value`) in the code and the metadata shape, what a table or enum extension adds, methods an `[ExtensionOf]` class adds, and `Form.DataSource.method`; a name that is only an index or field group is answered as one (`matched`). An empty answer for a name the database does not hold carries `resolved: false` and a warning, not an authoritative zero. Refuses an empty answer when the symbol's module has no rows there, and names the build that fills it (`build --model <Model> --xref`). A bare name the index knows (table, class, form, EDT, enum) — or, failing that, one the cross-reference database has as a table, class, form, EDT, enum, view, map, data entity or query — is matched as that object and its children by index seeks (`match: "object"`, `objectKinds`); a namesake of another kind (menu item, data source, …) is asked for by its AOT path (`/MenuItemDisplays/CustTable`). Any other name is matched anywhere in a path, which scans the whole database. `--repair-localdb` (or `D365FO_XREF_LOCALDB_RECOVER=1`) stops and starts a LocalDB instance that failed to start and asks once more (`recovered: true`, `recoveryMs`)
find where-used <object>             — Where it is referenced in metadata, from the index with no build: form, query and data entity data sources, table relations (tables and table extensions), field EDTs (tables, table extensions, maps), field enums (tables, table extensions), table extends/FormRef, EDT extends/enum/reference table, view/entity queries, menu item objects, tiles, privilege entry points, duty/role grants, security policies, services, report data sets, class extends, object extensions, CoC, event handlers. `byVia` and `byKind` counts are complete; `items` stop at `--limit`. `--kind Form|Query|MenuItem|Security|…` and `--model` filter the referencing side. Not in the index, so not here: X++ code (`find refs`), form control data fields, report RDP classes. Same as `find refs --structural`; MCP: `find_references(structural=true)`
find form-patterns [--pattern P]      — Form pattern histogram / filter
find batch-jobs [--model M]           — RunBaseBatch subclasses
find <NAME> | find object <NAME>    — What a name is: kind, model and file of every indexed object with that exact name (case-insensitive; an extension by its own name). A bare `find <NAME>` runs `find object`; a second positional (`find field DealId`) keeps the sub-command hint. MCP: `search(type=object, query=<NAME>)`
find menu-items <object>              — Display/Action/Output menu items whose Object is exactly <object> (case-insensitive), custom models first, each with kind, objectType, label and model. The answer's `objectIndexedAs` names what the index holds under that name, and an empty answer for a name it does not know carries a `hint`. MCP: `search(type=menu-items, query=<object>)`
find menu-placement <name>            — Where a menu item sits in the navigation. Every menu under the metadata roots is read with its extensions merged (an extension that will not merge is left out and named in a warning). Each placement has the menu, the sub-menu `elementPath`, `reachableFromMainMenu` and `navigation`: the labelled routes from MainMenu through menu references, such as `Accounts receivable > Customers > All customers`. A Display, an Action and an Output item that share a name are placed separately. At most 10 routes are listed per placement, with `routesTruncated: true` when there are more. An object name places every menu item that opens it. An empty answer carries a `hint`: the item may be reached from a tile, a button or code. Needs the packages path. MCP: `search(type=menu-placement, query=<name>)`
```

`get menu-item` and `find menu-items` report `objectType: Form` with `objectTypeIsDefault: true` for a menu item whose XML has no `<ObjectType>`: the platform omits it when it is the default, which is most display menu items.

`get entity <Name>` takes the AOT name, the `PublicEntityName` or the `PublicCollectionName` (the OData entity set an integration error or a `/data/<Set>` URL names), in that order of preference. `matchedOn` (`name`, `publicEntityName`, `publicCollectionName`) says which one matched. `search entity` matches all three as substrings.

### `models`

```
models list                   — All indexed models with publisher/layer/custom flag
models deps <Model>           — Dependency tree
models objects <Model> [--kind K] [--with-methods]
                              — Every indexed object of the model; --with-methods adds
                                each class's access modifier and methods with line counts
models create <Name> --publisher P [--layer usr] [--reference M]... [--root PATH] [--link] [--add-to-custom-models]
                              — Package folder, model folder and descriptor in the platform layout
                                (ApplicationPlatform/Foundation/Suite always referenced); --link adds a
                                junction in D365FO_PACKAGES_PATH, --add-to-custom-models updates settings.json
models descriptor <Model> [--add-reference M] [--remove-reference M] [--add-internals-visible-to M] [--remove-internals-visible-to M]
                              — Change a custom model's descriptor (repeatable options; no-ops reported)
config set <KEY> <VALUE> | --add ITEM | --remove ITEM | --unset [--profile NAME]
                              — Change one setting in settings.json or a profile; says which value is in effect
models coupling [--top N]     — Fan-in / fan-out / instability (Martin metric)
models coupling --only-cycles — Tarjan SCC: circular dependencies only
```

### `stats`

Per-model object counts + top-N tables by field count and classes by method count.

```
stats [--top N]
stats --perf     — Command timing percentiles from local telemetry
```

### `read`

Pull X++ source snippets directly from AOT XML — no compiler or VM needed.

```
read class <C> --method <M>
read table <T> [--declaration]
read form <F> [--lines 10-40]
read view <V> [--method <M>]  — the computed-column methods of a view
read query <Q> | read entity <E>
```

`get method <Owner> <M>` reads one method without naming the owner's kind (see `get`).

---

## Lint

`d365fo lint` runs in-process heuristics against the index without touching the VM.

```sh
d365fo lint                                         # all rules, custom models only
d365fo lint --all-models                            # include MS/ISV content
d365fo lint --model ContosoExt                      # one model, custom or not
d365fo lint --limit 20                              # list 20 findings per rule, count them all
d365fo lint --category insert-in-loop,force-literals  # specific rules
d365fo lint --format sarif > lint.sarif             # SARIF 2.1.0 for CI
d365fo lint --model FAB --object ForecastParameters   # findings on one object (repeat --object)
d365fo lint --model FAB --changed                   # objects changed against HEAD or untracked
d365fo lint --write-baseline .d365fo/lint-baseline.json  # record today's findings
d365fo lint --baseline .d365fo/lint-baseline.json    # report only findings not in the baseline
```

Each section counts every finding. With `--limit`, it lists the first N and adds `shown` and
`truncated: true`. The CLI lists everything by default. The MCP `lint` tool lists 20 per category
(`limit: 0` for all), because it runs every category when none is named. `--model` (MCP `model`)
takes a model name in any case and refuses an unknown one with `MODEL_NOT_FOUND`. SARIF output is
never cut. `--object` (MCP `objects[]`) keeps the findings on those objects (a method finding
`Class::method` belongs to `Class`); `--changed` takes the objects from git — the `--model` folder's
files changed against HEAD plus the untracked ones.

`--write-baseline <PATH>` writes every finding of the run to a baseline file
(`"kind": "d365fo-findings-baseline"`, `"tool": "lint"`, sorted, so it diffs well in git).
`--baseline <PATH>` then lists only the findings the file does not hold, in the sections and in
SARIF output. A finding is matched by its category, its target and its text with line numbers
left out, so code that moves down a file stays known. Matching counts: two identical findings
against one in the baseline report one as new. The answer's `baseline` block gives `known` (hidden
by the baseline) and `notFound` (baseline findings this run did not meet, fixed or moved). Write
the baseline with the same scope (`--model`, `--category`) as the runs that use it, or its
findings never match, which the answer warns about. A missing or foreign file is refused with
`BAD_INPUT`, never read as empty. Both options are CLI-only, like `--changed`.

### Rule catalogue

| Rule | Finds | Severity |
|------|-------|---------|
| `table-no-index` | Tables without any index. InMemory tables are skipped, `TableType` is read from the table's file | warning |
| `ext-named-not-attributed` | `*_Extension` classes missing `[ExtensionOf]` | warning |
| `string-without-edt` | String fields without an EDT | warning |
| `today-usage` | Calls of the global `today()` function, not names ending in `Today()` (`BPUpgradeCodeToday`) | warning |
| `do-insert-update` | `doInsert()` / `doUpdate()` / `doDelete()` in non-migration code | warning |
| `doc-comment-missing` | Public/protected methods without `/// <summary>` (a method without a modifier is public, `private` and `internal` ones are skipped) | note |
| `nested-select` | `while select` inside the body of another loop | warning |
| `insert-in-loop` | A record `insert()` (no arguments, so not `Map.insert`) inside a loop body — suggest `RecordInsertList` | warning |
| `tts-try-catch` | `try` opened inside `ttsbegin`/`ttscommit` with a `catch` other than `Exception::UpdateConflict` or `Exception::DuplicateKeyException`, which never runs there | error |
| `empty-table-method` | Table method override with empty body. Delegates and static methods are skipped | note |
| `batch-no-cango` | `RunBaseBatch` subclass whose `canGoBatch()` override returns `false` (the inherited one returns `true`) | warning |
| `force-literals` | `forceLiterals` in a select — SQL injection risk | error |
| `public-instance-field` | Public instance fields on a class — violates encapsulation | warning |
| `cache-lookup-mismatch` | `CacheLookup` inconsistent with `TableGroup`: `EntireTable` on a table that is not a parameter, group, reference or framework table. `TableGroup` is read from the table's file | note |
| `missing-delete-action` | A relation from a child table that sets no `OnDelete`, while the parent table declares no delete action for the child. Relations to a data entity or view are skipped | warning |
| `no-alternate-key` | Tables with unique indexes but no `AlternateKey` | warning |
| `interface-method-no-body` | Interface method declared with `;` instead of `{ }` | error |
| `table-no-declaration` | Table (not a staging table) without `<Declaration>`: it builds and syncs, but its methods misbehave at run time | warning |
| `entity-no-declaration` | Data entity without `<Declaration>`: it builds and reads but never writes a row | error |
| `entity-no-query-declaration` | Data entity whose `ViewMetadata` has no `classDeclaration` (`[Query] public class Metadata extends QueryRun`) | warning |
| `entity-relation-not-written` | Written joined data source with `UseRelations=Yes` and no `<Relations>`: imports skip it | warning |
| `staging-index-shape` | DMF staging table with no index led by `DefinitionGroup, ExecutionId` | warning |
| `entity-action-not-granted` | Data entity OData action (`[SysODataActionAttribute]` method) with no Invoke grant in any privilege that grants the entity. Reads the entity and privilege files of the models in scope; an entity that none of those privileges grants is not judged, and actions that a class extension adds are not seen | warning |
| `suppress-unknown-label` | Method-level `SuppressBPWarning('BPErrorUnknownLabel')` or `('BPUnusedStrFmtArgument')` on a method that uses a label that does not resolve, or one of its own model's label file. The suppression is right for labels of another package, which xppbp cannot read, so a method whose labels all come from another package and resolve is not reported. Fix: create the label, or suppress only the other package's label in the model's best practice suppressions | warning |
| `jobject-add-anytype` | Anytype value (`conPeek`, an enumerator's `current()`) passed straight to `JObject.Add(name, value)` or `set_Item` on a `JObject` or `JArray`: it compiles and fails at run time with a cast to `JToken`. Assign it to a typed local first. `JArray.Add(value)` takes `object` and is not reported | warning |
| `label-is-text` | `Label`, `HelpText` or `Caption` property, or a form control's `Text`, whose value is plain text and not a label id (`@SYS123`, `@Fleet:Key`): the text is never translated, and xppbp reports `BPErrorLabelIsText` or `BPErrorHelpIsText` (not on the labels of enum values, submenus and menu items). A label without a letter (`-`, `20`) is left alone. Reads every AOT file of the models in scope except reports (RDL expressions), label files and resources. Extension property modifications are not read | error |
| `operational-domain-property`, `subscriber-access-level-property` | The eight `BPCheckTable…`/`BPCheckMenuItem…` `OperationalDomainProperty` and `SubscriberAccessLevelProperty` rules that the BP extensions of the newer build packages report in an Azure DevOps build pipeline, and the xppbp of an older development platform does not. Table: both set, OperationalDomain Local for TempDB, InMemory and Staging tables (with No Access, all six rights Deny), and some right set on the others. A missing domain names the expected one (Company or Shared from `SaveDataPerCompany`). A regular table that states another domain is not judged, because shipped tables do that on purpose. A table that extends another is skipped. Menu item: both set, an Action item on a class No Access, a Display item on a class some right, a Display item on a form whose data source tables are all Local (read through the index) Local with No Access. Each finding names the moniker and the pipeline's message | warning |

### Team rule packs

A team adds its own rules, for traps that are real in its code base and too specific to ship
here, as JSON files in `.d365fo/rules/` in the repository. Format:
[lint-rule-pack.schema.json](lint-rule-pack.schema.json).

```json
{
  "rules": [
    {
      "id": "fleet/table-needs-label",
      "severity": "warning",
      "message": "Every table of the fleet models carries a label.",
      "fix": "Set the table's Label property to a label id.",
      "element": { "kind": "AxTable", "path": "Label", "condition": "required" }
    },
    {
      "id": "fleet/vehicle-delete-from",
      "severity": "error",
      "message": "Vehicles are retired, never deleted with delete_from.",
      "fix": "Call FmVehicleRetire::run() instead.",
      "source": { "kind": "AxClass", "pattern": "\\bdelete_from\\b", "requires": "\\bFmVehicle\\b" }
    }
  ]
}
```

```sh
d365fo lint --list-rules                       # built-in and pack rules, each with its origin
d365fo lint --category fleet/table-needs-label # one pack rule
```

- **Where packs come from.** The nearest `.d365fo/rules` folder above the current folder, the
  nearest above `D365FO_WORKSPACE_PATH`, and every file or folder in `D365FO_LINT_RULES_PATH`
  (semicolon-separated). The MCP `lint` tool loads them the same way (`listRules: true` lists them).
- **Two shapes, nothing that runs code.** `element`: a path of element names under the root of
  each file of the AOT kind (`*` for any one element), which is `required` (has content),
  `forbidden`, `equals` a value or `notEquals` it. An element the AOT left out counts as not equal,
  because the AOT leaves default values out. `source`: a .NET regular expression over each method
  of the kind, comments removed, with an optional `requires` expression that must match the same
  method. Each match has a 1 second timeout, and a method it times out on is named in `warnings`.
- **Ids.** `<team-prefix>/<name>`, lower case. A prefix that is `d365fo` or a built-in category,
  and an id two packs share, are refused.
- **Where they run.** Where lint runs: custom models by default, `--model`, `--object`,
  `--changed` and `--limit` apply. A pack rule is a category: it runs by default after the built-in
  ones, and its section names its `pack` file, `severity` and `fix`. SARIF output carries the rule,
  its level and `properties.pack`.
- **A bad pack is refused.** Invalid JSON, an unknown property, a regular expression that does not
  compile, an unknown kind or a missing field fails the run with `BAD_INPUT` naming the file. A
  skipped pack would read as a clean result.
- **Severities of built-in rules.** A pack's `overrides` set the severity of a built-in lint
  category or a `validate xpp` rule id to `note`, `warning` or `error`. Lint sections and
  `--list-rules` then show the new `severity` with `severitySetIn` (the pack file), and SARIF
  carries it as the rule's level. A rule set in two packs, an unknown rule and a pack rule id are
  refused.

  ```json
  { "overrides": [ { "rule": "today-usage", "severity": "error" }, { "rule": "SEL001", "severity": "error" } ] }
  ```
- **`validate xpp` reads packs too** (CLI and MCP `validate`, mode `xpp`), from the same places.
  The overrides set the severity of its violations, so an override to `error` makes it exit 2. An
  AOT document is checked by the pack rules of its root kind (an `AxTable` file by the `AxTable`
  rules, each method on its own with its line). Plain X++ has no kind, so it is checked by the
  `source` rules of kind `AxClass`, the code as one method. A bad pack is refused as in lint, and
  `data.packs` names the files that loaded.

---

## Scaffolding (`generate`)

All scaffolders write atomically (`.tmp` + move). An overwrite journals the previous file for `d365fo undo` and leaves no `.bak` in the model folder; only when the journal cannot be written is the `.bak` kept, and the result names it. Pass `--install-to <Model>` to drop straight into a model folder. The model folder is looked up under `D365FO_CUSTOM_PACKAGES_PATH` on disk first, then through the Bridge, then under `D365FO_PACKAGES_PATH`, so a custom model in a separate model store (a UDE, a repo's `Metadata` folder) installs without repointing the standard packages path.

Commands that write more than one object (`workflow`, `custom-service`, `number-sequence`, `report`, `entity` with its staging table, `business-event`, `sysoperation`, `report-extension`) put each object in its own `Ax*` folder, both under `--install-to` and when `--out` points inside a model's `Ax*` folder. An `--out` anywhere else (a staging directory) keeps every object next to the first one.

Pass `--project <path>.rnrproj` to any `generate` command to list every object it writes in that Visual Studio project, in the item shape Visual Studio writes (`<Content Include="AxClass\Name">` with `SubType`, `Name` and a `Link` display folder). It is for repos that keep projects apart from the model folder, where the automatic registration next to the model folder finds nothing. The automatic registration (a `.rnrproj` in the model folder or its parent) writes the same shape, or the `<Compile Include="AxClass\Name.xml" />` shape when the project already lists objects that way, and changes only the lines of the item it adds or removes. The project is checked before anything is written, an object outside its model's `Ax*` folder is reported rather than listed, a project that builds a different model is refused, and `d365fo undo` removes the entry with the object. The payload's `project` field lists what was added.

### AOT object types

| Command | Emits |
|---------|-------|
| `generate table` | `AxTable` XML with fields, indexes, relations (9 patterns). A regular table also gets static `find()` and `exist()` keyed on its alternate key, in the shape `generate find-methods` writes (`--no-find-methods` skips; a parameter table keeps its own `find()`, a TempDB/InMemory table gets none). MCP `generate_object objectType=table` writes them too. |
| `generate class` | `AxClass` skeleton; `--access public|internal` and `--abstract` set the class header (warning when the `--extends` base is final, internal or `[InternalUseOnly]`); `--summary` writes a `/// <summary>` doc comment, `--attribute` and `--member` (repeatable) attributes and member variables into the declaration |
| `generate coc` | Chain-of-Command extension class. Each `--method` wrapper repeats the target's access modifier, `static`, return type and parameters (defaults dropped) read from the indexed AOT file, and a non-void wrapper returns what `next` returns. Refused with `COC_TARGET_NOT_EXTENSIBLE`: an `internal` class of another model, a private/internal method, a final one without `[Wrappable(true)]`, `[Hookable(false)]`, `[Wrappable(false)]`, `[InternalUseOnly]`. A table's or data entity's inherited data method it does not declare (`validateWrite`, `insert`, …) gets the platform's signature; `aosValidate*` is refused, and so are `insert`/`update`/`delete` on a view (read-only). On a view or map an undeclared inherited method is not guessed (wrapping one is documented for tables and data entities only). A declaration the index cannot read fails `COC_SIGNATURE_UNRESOLVED` (`--allow-stub` writes an unchecked stub instead: the signature from the index's signature line or the kernel's when known, else only the return type the index has, and `public void m()` only when nothing is known; its warning says which, and calls a guess a guess). `--name <Class>` or `--suffix <S>` (→ `<Target>_<S>_Class_Extension`, `_Table_`/`_Form_` for those targets) name the class; with `--install-to` and neither, a warning names the suffix most extension classes in that model use |
| `generate form` | `AxForm` XML (10 patterns: SimpleList, DetailsMaster, TaskParentChild, Workspace …) |
| `generate datasource-method` | Add/override a method on a form datasource (form-level `SourceCode`); `--list` shows overridable methods |
| `generate control-method` | Add/override a method on a form control (form-level `SourceCode`); `--list` shows overridable methods |
| `generate entity` | `AxDataEntityView` — fields (`--field` adds to `--all-fields`), keys (`--key` repeatable or comma-separated, each checked against the entity's fields; `--key-recid` keys on RecId), `--relation` (constraint-joined; `…:<Cardinality>:<RelationshipType>:<RelatedCardinality>`, this entity's side then the related entity's), `--computed-field` (unmapped, method-backed). `--label` (a `@File:Key` token also labels the privileges `@File:KeyView` / `@File:KeyMaintain` when those labels exist, else `PRIVILEGE_LABEL_MISSING`), `PrimaryCompanyContext=DataAreaId` when the root table saves data per company (`--primary-company-context <FIELD>\|none`), `--set-based`. The default staging name follows the `--install-to` model's entities when they clearly drop `Entity` (`<X>Entity` → `<X>Staging`). `--overwrite` warns `OVERWRITE_DROPS` with the properties and methods of the old file the new one does not have. `--data-management` also emits the DMF staging table. A public entity (one with a key) also gets `<Entity>View` / `<Entity>Maintain` privileges, as VS's wizard writes them (`--no-privileges` skips) |
| `generate extension` | `AxTableExtension` / `AxFormExtension` / `AxEdtExtension` / `AxEnumExtension` / `AxViewExtension` / `AxQuerySimpleExtension` / `AxDataEntityViewExtension` / `AxMapExtension` / `AxMenuExtension` (`--submenu`, `--item <Parent>/<MenuItem>`, `--after`) / `AxSecurityDutyExtension` / `AxSecurityRoleExtension` / `AxMenuItemDisplayExtension` / `AxMenuItemActionExtension` / `AxMenuItemOutputExtension` (`--set-property <Member>=<Value>`, checked against the base menu item type). Without `--suffix` the name takes `D365FO_EXTENSION_SUFFIX`, else the `--install-to` model name (with a warning when most extensions of that model use another suffix), else `Extension` |
| `generate event-handler` | X++ event subscriber class with correct attribute |
| `generate privilege` | `AxSecurityPrivilege` (entry point and/or `--data-entity` OData/DMF grant). `--data-entity-access` is `view` (Read, default), `maintain` (Correct, Create, Delete, Read, Update), one level (cumulative: `Update` = Read, Update) or a list of permissions (`Read,Update`, the smallest grant an action that changes data needs). `--data-entity-method <NAME>` (repeatable) grants Invoke on an entity method (OData action) in an `AxSecurityDataEntityMethodPermission`; `*` grants every `[SysODataActionAttribute]` method the entity file has. The name is the X++ method, not the action name in the attribute (shipped grants name the method). The entity grant does not cover an action, so the result warns `ENTITY_ACTION_NOT_GRANTED` with each action of the entity that the privilege leaves out, and `ENTITY_METHOD_NOT_ACTION` for a name that is not an action. Actions are not granted by default: a view privilege that can invoke every action is wider than it looks. Only `Invoke` is written; most shipped method grants carry all six permissions, and both work. For a custom service, `--entry-kind ServiceOperation --entry-point <SERVICE> --entry-method <OPERATION>` writes the operation as `ObjectChildName` (Method Name in Visual Studio). `--entry-method` is required there, because all shipped service operation entry points have it and without it the privilege names no operation, and it is refused for other kinds. `--access` then defaults to `Invoke`, all six permissions, as Visual Studio writes that level; `Read` to `Delete` are written as given with a `SERVICE_INVOKE_NOT_GRANTED` warning. An operation the indexed service lacks warns `SERVICE_OPERATION_NOT_FOUND`. MCP: `generate_object` `entryMethod`, `dataEntityMethods`, `dataEntityAccess` |
| `modify add-entry-point` | `<PRIVILEGE> <OBJECT> --type <TYPE> [--access <LEVEL>]`: grant an entry point in a privilege. `--type ServiceOperation` takes the service as `<OBJECT>` and needs `--entry-method <OPERATION>`, with the same access rules as `generate privilege`. The entry point is named after the operation, or service plus operation when that name is taken, so one privilege can grant several operations of a service. `remove-entry-point` takes `--entry-method` to pick one of them, and refuses an object name that matches more than one. Batch step and MCP key `entryMethod`. |
| `generate duty` | `AxSecurityDuty` — privileges plus `--description`, `--context-string`, `--disabled` |
| `generate role` | `AxSecurityRole` (new or merge into existing) — duties, privileges, `--sub-role` composition, `--context-string`, `--disabled`, `--no-delete-from-ui` |
| `generate menu-item` | `AxMenuItemDisplay` / `AxMenuItemAction` / `AxMenuItemOutput` |
| `generate report` | `AxReport` + DP class + optional DataContract class |
| `generate edt` | `AxEdt` |
| `generate enum` | `AxEnum` |
| `generate query` | `AxQuery` with root datasource and optional nested joins |
| `generate view` | `AxView` projecting a query: bound and computed fields |
| `generate map` | `AxMap` field template plus table mappings |
| `generate configuration-key` | `AxConfigurationKey` — label, parent key, license code, `--disabled-by-default` |
| `generate form-part` | `AxFormPart` registering a form as a hostable part (info part, fact box, preview pane) |
| `generate label-file` | `AxLabelFile` manifest for one language plus the `.label.txt` it points at (`--entry Key=Text`) |
| `generate menu` | `AxMenu` — sub-menus, menu items (`[<submenu>/]<item>[:Action|Output]`), tiles, menu references |
| `generate resource` | `AxResource` manifest; `--source` copies the file into `ResourceContent/<Type>/` |
| `generate skill` | `AxSkill` built-in business skill: the element, its `SKILL.md` (checked as the platform's skill sync reads it) and resources, journaled as one write |
| `generate tile` | `AxTile` bound to a menu item — Standard / Count (`--query`) / KPI (`--kpi`) / Link |
| `generate workflow-category` | `AxWorkflowCategory` under a `ModuleAxapta` module (validated against the enum) |
| `generate composite-entity` | `AxCompositeDataEntityView` — root entities with embedded entities bound by relation |
| `generate license-code` | `AxLicenseCode` for an ISV solution: `--certificate <Resource>` (the resource holding the certificate's public key, as Microsoft Learn's ISV licensing steps set it) or `--public-key <number>`, `--label`, `--group`, `--package`, `--type` (contract enums, defaults System, AdditionalModules and Boolean left out) and up to five `--prerequisite` license codes. MCP: `generate_object` `objectType=license-code` (`licenseGroup`, `licenseType`). |
| `generate macro-dictionary` | `AxMacroDictionary` whose `Source` holds one `#define.<Name>(<Value>)` line per `--define <Name>=<Value>`, with `Macros` empty, as every shipped dictionary has it. MCP: `generate_object` `objectType=macro-dictionary` (`defines`). |
| `generate aggregate-measurement` | `AxAggregateMeasurement` (V2) with `--measure-group <Group>:<Table>`, `--measure <Group>:<Measure>:<Field>[:<Aggregate>]` (Count, the default, left out) and `--dimension <Group>:<Dimension>:<AggregateDimension>:<Attribute>:<DimensionField>=<GroupField>` (`UseTableRelations=No` plus one explicit relation), the shape `FMAggregateMeasurements` ships. Each group needs a measure, and every measure and dimension a group that was given. Group tables are checked by the grounding gate, aggregate dimensions are not indexed. MCP: `generate_object` `objectType=aggregate-measurement`. |
| `generate aggregate-dimension` | `AxAggregateDimension` (V2) over `--table` with `--attribute <Field>` or `<Name>:<Field>[:key]` (`NameField`, `ValueField` and `KeyFields` on that field, one `Usage=Key`, the first when none is marked), the shape `FMChargeType` ships. MCP: `generate_object` `objectType=aggregate-dimension`. |
| `generate kpi` | `AxKPI` scoring one measure of an aggregate measurement (`--measurement`, `--measure-group`, `--measure`) against `--goal <number>` or `--goal-measure` (`GoalType=BasedOnMeasure`), as `FMRevenue` and `FMRevenueExecutiveCurrentPrevious` ship. `--scoring-pattern`, `--threshold-type` with `--good-threshold`/`--bad-threshold`, `--refresh-frequency` are checked against the contract enums. `--range` / `--goal-range` `<Dimension>:<Attribute>=<value>` (value filter) or `<Dimension>:<Attribute>:<offset>` (period), `--trend <Dimension>:<Attribute>[:TopTrend\|BottomTrend]`. The measurement is not indexed and is not checked. MCP: `generate_object` `objectType=kpi`. |
| `generate aggregate-entity` | `AxAggregateDataEntity` — read-only projection of an aggregate measurement's measures and dimension attributes |
| `generate sysoperation` | Contract + Service + Controller class triple |
| `generate number-sequence` | Module extension + EDT + form handler class |
| `generate workflow` | `AxWorkflowTemplate` + document class + submit stub, plus `AxWorkflowApproval` / `AxWorkflowTask` elements when named |
| `generate business-event` | Event class + contract class |
| `generate custom-service` | `AxService` + service class + `AxServiceGroup`. `--subscriber-access Unset\|NoAccess\|Invoke` sets `SubscriberAccessLevel` on every operation (unset by default) |
| `generate runbase` | `RunBase` / `RunBaseBatch` skeleton with dialog parameters |
| `generate security-policy` | `AxSecurityPolicy` (XDS row-level security), including the nested `--constrained` table tree |
| `generate systest` | `SysTestCase` skeleton — `[SysTestMethod]` Arrange/Act/Assert stub, optional `[SysTestCaseDataDependency]` and `--atl` `AtlDataRootNode` wiring (ATL-ready MVP, no test-logic generation) |
| `generate migration-script` | Data-fix `Runnable` class with `ttsbegin`/`ttscommit` batching |
| `generate form-clone` | Copy of an existing `AxForm` under a new name, datasources optionally re-bound. `--rebind` also removes the datasource `<Fields>` entries the new table does not have (checked through the index, inherited fields included) and lists the controls still bound to such a field (`staleControls`). `--caption` sets the design caption |
| `generate simple-list` | Alias for `generate form --pattern SimpleList` |
| `modify method` | Replace an existing method's body on a live class/table/edt/form/data entity via D365FO.Bridge (`IMetadataProvider`, structured `XDocument` replace — no CDATA string surgery, no on-disk fallback). `--body` is statements only: they replace what sits between the method's outer braces, and the doc comment, attributes and signature are kept. A full declaration passed as `--body` is refused, and so is a method with no body (abstract, delegate, interface). `--source` replaces the whole method instead and must declare exactly that one method. Reference/BP validation always blocks on error-severity findings. Only an object of a configured custom model is changed; an object of a Microsoft or ISV model fails `BAD_INPUT` with a pointer to a CoC extension class. `--source-file` reads the same from a file, which keeps the double quotes Windows PowerShell 5.1 strips from an inline argument. |
| `modify add-method` | Add a new method to a live class/table/form/data entity of a configured custom model via D365FO.Bridge (#256). On an entity the method goes into the entity's own `SourceCode`, never the embedded query's under `ViewMetadata`. `--source` (or `--source-file`) is the whole method and is stored as given, so `static` in its signature makes a class method; the result reports `isStatic`. The source must declare exactly the named method with balanced braces; a name the object already has fails `ALREADY_EXISTS`, and an object of a model outside `D365FO_CUSTOM_MODELS` is refused (add the method to your extension class). Same validation gate, journal (`undo`) and index refresh as `modify method`. MCP: `modify_method` with `add=true`. |
| `modify add-odata-action <Entity> <Action>` | Add an OData action to a data entity of a configured custom model. `--source` / `--source-file` is the whole public method without OData attributes; the command writes `SysODataActionAttribute` (`true` for an instance method, bound to a record; `false` for a `static` one, bound to the collection) and, from `--collection <PARAMETER\|return>=<TYPE>[:<NAME>]`, `SysODataCollectionAttribute`. Each `List`, `Set` and `Array` in the signature needs one. Refused: an entity extension (not supported by the platform), a method that is not public, an action name the entity already has. Warns `ENTITY_NOT_PUBLIC` and names the grant the action needs. Same gate and journal as `modify add-method`. MCP: `modify_method` `action=odata-action`. |
| `modify declaration` | Replace the declaration of a live class/table/form/entity — doc comment, attributes, header, member variables — with `--source` / `--source-file`. Same reference/BP gate and journal as `modify method`; a source that declares another class or contains methods is refused. A table or entity without a declaration gets this one, and an entity also gets the `classDeclaration` of its `ViewMetadata` query when it has none (method edits of such a table or entity add the default declarations and warn). MCP: `modify_method` `action=declaration`. |
| `modify remove-method` | Remove one method from a class/table/form of a custom model; journaled. Callers are not checked (`find refs`). MCP: `modify_method` `action=remove`. |
| `modify rename <class\|table\|edt\|enum> <Old> <New>` | Rename a class, table, EDT or base enum of a custom model: creates it under the new name with its own self-references rewritten (its X++ outside strings and comments, and for a table the relations and delete actions that point at itself), deletes the old one, journals both (`undo --steps 2`, `--project` entry included), and lists what still names the old object: metadata references in `references`, methods in `codeReferences`. An object of a model outside `D365FO_CUSTOM_MODELS`, a name already taken, an extension and every other kind are refused. MCP: `modify_method` `action=rename` + `newName`. |
| `modify datasource-property` | Set a property of one form data source (`AllowCreate`, `AllowDelete`, `AllowEdit`, `InsertIfEmpty`, `LinkType`, `JoinSource`, `DelayActive`, …), checked against the `AxFormDataSource` contract and its enum values. `Fields` and `Table` are refused. A batch operation too; MCP: `modify_object` `action=datasource-property`. |
| `modify rename-control` | `<FORM> <CONTROL> --new-name <NAME>`: rename a control. Its override methods (`SourceCode/DataControls`), `DefaultAction` / `NewRecordAction` / `LabelAction`, the quick filter `targetControlName` / `defaultColumnName` and `formControlStr(<Form>, <Control>)` in the form's X++ follow. Other mentions in X++ (an AutoDeclaration name, `element.control()`) are listed in `xppMentions`, not rewritten. |
| `modify control-property` | Set a property of one form control (`Caption`, `Text`, `Style`, `Pattern`, `PatternVersion`, `Command`, `NormalImage`, `ButtonDisplay`, `MultiSelect`, `NeedsRecord`, `Skip`, `WidthMode`, `FrameType`, `AllowUserSetup`, `ColumnsMode`, `DataGroup`, `MenuItemName`/`MenuItemType`, …), checked against the control type's AOT contract and its enum values. `tile` (on a TileButtonControl) and `targetName` (on a FormPartControl) are written as entries of the control's `FormControlExtension`; a control without that extension is refused. In a form extension (`--extension`, or a form outside `D365FO_CUSTOM_MODELS`) a control of the base form is changed through `ControlModifications`: the control must be on the base form, a modification the extension already holds is updated, and an empty `--value` empties the property. The platform merges only `AllowEdit`, `Caption`, `CountryRegionCodes`, `EnableFormRef`, `Enabled`, `HelpText`, `Label`, `NeededPermission`, `Pattern`, `PatternVersion`, `Style` (not on a menu item button), `Text` and `Visible`, plus `DataGroup` of a grid and `NeedsRecord`/`SaveRecord` of a plain button; any other property is refused, because the platform ignores it without an error. A batch operation too; MCP: `modify_object` `action=control-property`. |
| `modify add-field` | Add a field to a live table; the concrete `AxTableField*` subtype is resolved from the EDT's indexed base type, and a base enum becomes `AxTableFieldEnum` with `EnumType`. A type the index cannot resolve is guessed from its name and reported as `EDT_BASETYPE_UNRESOLVED`. On a data entity (`--kind entity`, implied by `--data-source` or `--virtual`) it adds an `AxDataEntityViewMappedField` mapped to `--data-source` and `--data-field` (default: the field's name), or with `--virtual` an `AxDataEntityViewUnmappedField*` typed by `--edt`. A data source the entity's query lacks fails `DATA_SOURCE_NOT_FOUND` and a field its indexed table lacks fails `FIELD_NOT_FOUND`; `--edt` on a mapped field, or entity options on a table, are refused. An entity with a DMF staging table warns `STAGING_FIELD_MISSING`. |
| `modify add-enum-value` | Add a value to a live base enum. It is numbered one past the highest value; an enum with `UseEnumValue=No` and an enum extension get no number, because the platform assigns it. |
| `modify add-field-group` | Add a field group to a live table, or the missing fields to a group it already has. In a table extension a group of the base table (the `Auto*` groups, `Overview`, your own) is extended through `FieldGroupExtensions`; `--label` is not written there. `remove-field-group` removes either form. With `--label` and no `--field`, it sets or replaces the label of a group the table has (`BPErrorLabelNotDefined` on `Overview` or `General`). |
| `modify add-relation` | Add a foreign-key relation `<TABLE> <FIELD> --related-table <T> [--related-field <F>]` to a live table. A field the table does not have, in `<FIELD>`, `--constraint` or `--fixed`, fails `FIELD_NOT_FOUND` and writes nothing; inherited fields, `TableId` and an element of an array field (`Dim[1]`) are accepted. `--fixed <Field>=<Value>` and `--related-fixed <RelatedField>=<Value>` (repeatable) add fixed-value constraints; the value is an integer (`Value`) or `<Enum>::<Value>` (`ValueStr`). `--cardinality`, `--related-cardinality`, `--relationship-type` are checked against their enums. `RelatedTableCardinality` defaults to `ZeroOne` for an optional field and `ExactlyOne` for a mandatory one. `--no-validate` writes `Validate=No` (a lookup that does not reject unknown values). `--constraint <Field>=<RelatedField>` (repeatable; `<Field>` alone when the names match) adds more field pairs after the first, for a multi-field key. `--name` names the relation (default `<FIELD>`; the convention is the related table's name), `--on-delete` writes `OnDelete`, and `--foreign-key` writes an `AxTableRelationForeignKey`. |
| `modify relation-property` | Set or clear (`--clear`) one property of an existing relation, checked against the relation's own contract (`AxTableRelationForeignKey` has `EDTRelation`, `SourceEDT`, … that the base `AxTableRelation` lacks): on a table `Validate`, `RelatedTableCardinality`, `Cardinality`, `RelationshipType`, `OnDelete`, …; on a data entity (`--kind entity`) `Role`, `RelatedDataEntityRole`, …. NoYes properties take Yes/No. `Name` and `Constraints` are refused: remove the relation and add it again. |
| `modify delete-action-property` | Set or clear one property (`Relation`, `DeleteAction`, `Table`) of an existing delete action of a table, checked against the `AxTableDeleteAction` contract. `Relation` names the relation of the related table the action follows, which `BPUpgradeMetadataDeleteAction` asks for. |
| `modify field-property … --clear` | Remove a field property instead of setting it, so the field takes the default again (for example a `Label` that only repeats the EDT's). `--clear` and `--value` together are refused. |
| `modify index-property` | `<TABLE> <INDEX> <PROPERTY> --value <V>` or `--clear`: set or clear one property of a table index (`AllowDuplicates`, `AlternateKey`, `Enabled`, `ConfigurationKey`, `IndexType`, `ValidTimeStateKey`, …), checked against the `AxTableIndex` contract (name in its canonical spelling, enum values against their enum). `Name` and `Fields` are refused. `modify enum-value-property <ENUM> <VALUE> <PROPERTY>` does the same for one enum value against `AxEnumValue` (`Label`, `ConfigurationKey`, `CountryRegionCodes`, `FeatureClass`), and refuses `Name` and `Value`, because stored rows keep their number. In an extension only the indexes and values the extension adds can be changed. MCP: `modify_object` `action=index-property` or `enum-value-property` + `property`, `value` or `clear`. |
| `modify add-control` | Add a control to a live form's Design (or its extension), optionally inside `--parent` and bound to `--datasource` with `--datafield` or `--data-method`; `--datasource` alone binds a container such as a Grid. The datasource must exist on the form (base form, the extension written, or another indexed extension of it). `--data-method` takes a `display`/`edit` method declared on the form datasource or its table, or `<Class>.<method>` / `<Class>::<method>` for one an extension class adds; the control type must have a `DataMethod` property. Unknown names fail `DATA_SOURCE_NOT_FOUND` / `METHOD_NOT_FOUND`; what the index cannot see (methods of a view or data entity) is accepted with a warning. A control its direct parent cannot take (a RadioButton under a Grid, a TabPage at the Design root, anything under a field control) fails `CONTROL_NOT_ALLOWED` and writes nothing; the pairings are the compiler's own table. `--caption`, `--text`, `--style`, `--pattern`/`--pattern-version`, `--command`, `--data-group` and `--property NAME=VALUE` (repeatable) are written on the new control, each checked like `control-property`. Without `--type`, a control bound with `--datasource` and `--datafield` takes the type `generate form` writes for that field, from its EDT or enum in the index (CheckBox for NoYes, ComboBox for another enum, Date, Real, …; `typeFrom` in the result names the field). A field the index does not have is refused. |
| `modify add-data-source` | Add a datasource to a live form, or to its extension, without touching anything already there: `--table` (a table, view, data entity or map in the index), optionally `--join-source` with `--link-type`. A name the form or any indexed extension of it already uses fails `ALREADY_EXISTS`; the parent must be a datasource the written object can see. On a data entity (`--kind entity`, or found from the index) it adds an `AxQuerySimpleEmbeddedDataSource` to the entity's query under `--join-source` (default: the root): `--link <field>=<relatedField>` (repeatable, required; each field checked against its table), `--join-mode InnerJoin\|OuterJoin\|ExistsJoin\|NoExistsJoin`, `--read-only`. Map its fields after with `modify add-field <Entity> <F> --data-source <DS>`. |
| `modify add-entity-permission` | `<PRIVILEGE> <ENTITY> --access <ACCESS>`: grant the entity in the privilege, or replace the permissions of the grant it has (its field and method grants are kept). `--access` as `generate privilege --data-entity-access`. The same grant again is refused (`ALREADY_EXISTS`), and Invoke is refused: it is granted per method. |
| `modify add-entity-method-grant` | `<PRIVILEGE> <ENTITY> <METHOD>`: grant Invoke on an entity method (OData action) in the privilege's grant of the entity, for an action added after the privilege was written (for example to the View/Maintain privileges `generate entity` writes). A privilege that does not grant the entity is refused unless `--entity-access view\|maintain` says which entity grant to add with it. A grant that is listed with Invoke unset or Deny is set to Allow; one already allowed fails `ALREADY_EXISTS`. Warns `ENTITY_METHOD_NOT_ACTION` when the indexed entity file has no such action, and names the method when the name given is its OData action name. `remove-entity-method-grant` removes one. Batch step keys `dataEntity`, `member`, `entityAccess`. MCP: `modify_object` `action=add-entity-method-grant` + `dataEntity`. |
| `modify add-full-text-index` | `<TABLE> <NAME> --field <F>` (repeatable): add an `AxTableFullTextIndex` to a live table, or to its extension for a table of another model. A table can have only one, and the fields must be the table's (`FIELD_NOT_FOUND` otherwise). `remove-full-text-index` removes it. `modify add-mapping <TABLE> <MAP> --connect <MapField>=<TableField>` (repeatable) maps the table to a map with an `AxTableMapping` (`MappingTable`, and `AxTableMappingConnection` entries of `MapField` and `MapFieldTo`, as `CustTrans` maps to `CustVendTrans`). A mapping the table already has gets the connections added, and a map field connected again is repointed. A field the indexed map or table lacks is refused, and a map the index does not have warns `MAP_NOT_INDEXED`. `remove-mapping` removes the mapping. MCP: `modify_object` `action=add-full-text-index` or `add-mapping` + `fields`. |
| `modify add-query-data-source` | `<QUERY> <NAME> --table <T>`: add a data source to an AOT query of your own model. With no data sources it is the root. Otherwise it joins under `--parent` (any depth, optional when the query has one root) with `--join-mode InnerJoin\|OuterJoin\|ExistsJoin\|NoExistsJoin` (InnerJoin by default). `--link <ParentField>=<Field>` (repeatable) writes `AxQuerySimpleDataSourceRelation` entries, `Field` the parent's and `RelatedField` the new data source's as shipped queries have them. Without a link the join uses the table relations (`UseRelations=Yes`). `remove-query-data-source` removes one at any depth, with the data sources joined under it. `modify add-query-field <QUERY> <FIELD> [--data-source <DS>]` lists a field, and turns `DynamicFields` off with a `DYNAMIC_FIELDS_OFF` warning. `remove-query-field` removes one, and turns `DynamicFields` back on when the list is left empty, because an empty list does not compile. A query of another model is refused: extend it with `generate extension Query`. MCP: `modify_object` `action=add-query-data-source` + `table`, `joinSource`, `linkType`, `fields`, and `add-query-field` + `dataSourceName`. |
| `modify service-operation-property` | `<SERVICE> <OPERATION> <PROPERTY> --value <V>` or `--clear`: set or clear one property of an operation (`SubscriberAccessLevel`, `Method`, `EnableIdempotence`, `OperationalDomain`), checked against the `AxServiceOperation` contract. `SubscriberAccessLevel` takes the levels Visual Studio offers: `Unset` (no element), `NoAccess` (six Deny) or `Invoke` (six Allow). `Name` is refused, and `Method` cannot be cleared. MCP: `modify_object` `action=service-operation-property`. |
| `modify add-service-operation` | `<SERVICE> <OPERATION> [--method <METHOD>] [--subscriber-access <Unset\|NoAccess\|Invoke>]`: add an `AxServiceOperation` to a custom service, calling `--method` of the service class (the operation name when omitted). Warns `SERVICE_METHOD_NOT_FOUND` when the indexed class has no such method. `remove-service-operation` removes one. `modify add-group-service <GROUP> <SERVICE>` adds an `AxServiceGroupService` (`Name` and `Service` both the service), warning `SERVICE_NOT_INDEXED` for a service the index does not have, and `remove-group-service` removes one by its name or its service. Services and groups have no extension type, so another model's service is changed in place with a warning. Batch step keys `method`, `subscriberAccess`. MCP: `modify_object` `action=add-service-operation` + `method`, `subscriberAccess`, `add-group-service`. |
| `modify add-privilege` | `<DUTY_OR_ROLE> <PRIVILEGE>`: put a privilege in a security duty, or in a role with `--role`, as an `AxSecurityPrivilegeReference`. `modify add-duty <ROLE> <DUTY>` puts a duty in a role as an `AxSecurityDutyReference`. `remove-privilege` and `remove-duty` take one out, and drop the collection when it is left empty. A duty or role of another model gets the reference in its extension (`AxSecurityDutyExtension`, `AxSecurityRoleExtension`). An extension cannot remove what the object it extends grants, and adding what it already grants fails `ALREADY_EXISTS`. A name the index does not have is written as given, with a `PRIVILEGE_NOT_INDEXED` or `DUTY_NOT_INDEXED` warning. MCP: `modify_object` `action=add-privilege` (`kind` duty or role), `add-duty`, `remove-privilege`, `remove-duty`. |
| `modify add-menu-element` | `<MENU> <NAME>`: add a submenu, menu item, tile or menu reference to a menu of a custom model (`--type SubMenu|MenuItem|Tile|MenuReference`, `--target`, `--menu-item-type Display|Action|Output`, `--label` for a submenu). `--parent` names a submenu anywhere in the menu, `--after` the sibling it follows; without them it is added at the end of the menu. Menus are not indexed: the model is found from `AxMenu\<MENU>.xml` under the model roots, or given with `--model`. Another model's menu is refused with the `generate extension Menu` command to use. |
| `modify move-control` | `<FORM> <CONTROL>`: move a control (and what it holds) `--after`/`--before` a sibling, or into another container with `--parent` (`Design` for the root). Forms of a custom model only. |
| `modify add-bp-suppression` | `<MODEL> <MONIKER> --path <dynamics://…> --justification <TEXT>`: add a `<Diagnostic>` to the custom model's `AxIgnoreDiagnosticList/<Model>_BPSuppressions.xml`, creating the file in the shipped shape (UTF-8 with BOM, CRLF, tabs) when there is none. The rest of an existing file keeps its bytes. A moniker the BP catalog does not know, a missing justification, a path that is not a `dynamics://` URI, a standard model and the same moniker, path and message twice are refused. `--message` defaults to the catalog's message, `--severity` to `Warning`. Journaled for `undo`. `remove-bp-suppression <MODEL> <MONIKER> --path <URI>` removes the matching entries. CLI only: the MCP renders the block (`get_knowledge` `kind=bp-moniker` `action=suppress`) and lists the stale ones (`action=suppressions`). |
| `--after` / `--before` | `add-control`, `add-field` and `add-field-group` place the new element after or before a sibling instead of at the end. For an existing field group the anchor is a field of the group; for a new group it is another group. In a form extension, a control under a container of the base form gets `PositionType`/`PreviousSibling` (`--before` the first control is `Begin`). A missing anchor is refused with the sibling names. |
| `modify batch` | Several steps in one read-edit-write: `modify batch <KIND> <OBJECT> --operations <JSON>` (or `--operations-file <PATH>`, `-` for stdin) applies them to one object, and a refused step discards the batch. When the steps name their own objects (`{"kind":"table","object":"MyTable","op":"property",…}`) the kind and object arguments become optional defaults, and one process with one bridge applies every object (#268): steps are grouped by object, each object is all-or-nothing, the others still run, and `data.results` reports each object. `BATCH_PARTIAL` when some were written and some refused; `data.undo` is the `d365fo undo --steps N` that reverts the batch. `--dry-run` applies the steps in memory and reports them without journaling or writing. A step key nothing reads is refused, not dropped; an `add-control` step takes a `properties` object. The steps `add-method` (`source` or `sourceFile`, the whole method), `method` (also `body` / `bodyFile`) and `remove-method` change methods, so a test class with twenty methods is one write. Their reference check knows every method the batch adds, in any order and also on the other objects of the batch; an object that calls a method of a refused object is refused too. MCP: `modify_object` `operations` (+ `dryRun`), with the X++ inline. |

#### Extension fallback

Every `modify` sub-command decides where the write lands. If the object's model is
**not** in `D365FO_CUSTOM_MODELS`, the change is redirected to the
`<Target>.<Suffix>` extension object in a custom model — created if it does not
exist — rather than editing a Microsoft or ISV object in place, and the redirect is
reported in `warnings`. `--extension [SUFFIX]` forces that path for any object;
`--extension-model` picks the owning model; `--require-extension` refuses the
in-place path entirely. The suffix defaults to the one the target model's own
extension of the same object already uses, so a model does not accumulate `CustTable.Fleet`
next to `CustTable.Extension`; then to `D365FO_EXTENSION_SUFFIX`; then to `Extension`.

Every `modify` write (including `modify method`) records its exact pre-image in the
modification journal — revert with `d365fo undo`.

#### Cloning a reference form

A Microsoft form that already has the pattern, the control tree and the wiring right is a better
starting point than any template, and cloning one is what a developer does by hand anyway.

```sh
d365fo generate form-clone ConVehicleGroup --from CustGroup     --rebind CustGroup=ConVehicleGroupTable --out ConVehicleGroup.xml
```

`--from` takes a form name (resolved through the index) or a path to the AxForm XML. `--rebind`
moves a datasource onto another table, renames the datasource when it was named after the old
table, and follows that rename into every control that referenced it — including the datasource
entry under `<SourceCode>`, where override methods live.

The edits are string-level and narrow. An `AxForm` is a V6 contract whose Design subtree is
written in the empty namespace with `i:type` on every control, so loading it into an `XDocument`
and writing it back rewrites namespace declarations nobody asked to change — which is also why
`FormPatternTemplates` renders forms as strings. Verified against a shipped 16 KB `CustGroup`
form: the clone differs on exactly the intended lines and is byte-identical everywhere else.

What it deliberately does *not* do is a blind replace of the old form name. Form names are short
and appear inside unrelated identifiers (`CustGroup` inside `Grid_CustGroupId`), so only the root
`<Name>`, the class declaration and `formStr()` self-references move. Everything it cannot reach —
menu items, privileges, extensions, callers elsewhere in the AOT — comes back as a warning, as
does the fact that a rebind does not check the new table actually has the bound fields.

#### The grounding gate

Every `generate` subcommand runs the same gate before it writes anything — not just the
extension-shaped ones. The gate does three things:

- **Token.** `--grounding-token` from `d365fo prepare change` / `prepare create` proves the
  index was consulted first. Tokens are object-bound and expire after 30 minutes. Under
  `D365FO_GROUNDING_ENFORCE=true` a missing or mismatched token fails the write; otherwise it
  is a warning.
- **Self-check.** Every identifier in the generated X++ must resolve in the index, and the
  code must be free of error-severity BP findings. Each command also names the AOT objects it
  is claiming exist — a form's datasource, an EDT's `Extends`, a workflow's driving table, a
  CoC target's methods. Under enforcement, unresolved references fail the write.
- **Property honesty.** After the write, everything the caller asked for is looked for in the
  document that actually reached disk. Anything missing comes back as a `property-honesty`
  warning naming the option and the value:

  ```
  property-honesty: --primary-key NotAField — "NotAField" is not in the generated object.
  The scaffolder either does not carry that option onto this AOT type, or the value was
  dropped on the way to disk.
  ```

  This is the only check that can see an option being accepted and quietly discarded; every
  other validator judges the document on its own terms, and a document missing a property
  nobody asked it for is perfectly valid.

The gate is not something a subcommand can opt out of: `GenerateInstaller.Write` takes the
gate's result as an argument, so there is no way to reach the writer without having gated, and
`GenerateGateSurfaceTests` fails the build if a command reaches around the shared path.

### Scaffolding validation helpers

```sh
d365fo find form-patterns --similar-to CustGroup   # pick the right form pattern
d365fo suggest extension CustTable                  # rank extension strategies
d365fo validate name Table FmVehicle --prefix Fm    # naming-rule check
```

`validate xpp` carries the offline half of the same question as rule **XML007**: a member the
AOT type does not declare is silently discarded on read, so `<Datasets>` (it is `DataSets`) or
`<Image>` on a menu item leaves a file that looks deliberate and is missing data. The member
catalog is generated from the metadata assembly by `scripts/emit-metadata-contracts.ps1` and
committed, so this works with no D365FO install. Generated files are also written in contract
order, which is what keeps a table's field groups from being dropped.

#### The XML rule canon, and which families each rule speaks for

| Rule | Finds | Families |
|------|-------|----------|
| `XML001` | Table with no `<AlternateKey>Yes</AlternateKey>` index | `AxTable` only |
| `XML002` | Table missing `<Label>` (mined) | `AxTable` only |
| `XML003` | Table missing `<TableGroup>` (mined) | `AxTable` only |
| `XML004` | Field with neither `<ExtendedDataType>` nor `<EnumType>` (mined) | `AxTable` only |
| `XML005` | Table missing `<ClusteredIndex>` (mined) | `AxTable` only |
| `XML007` | Member the type does not declare — silently dropped on read | every family |
| `XML008` | Value outside the enum its member is typed as — the read throws | every family |
| `XML009` | Root element names no AOT type, or one no shipped AOS has | every family |
| `XML010` | Abstract root with no concrete `i:type`, or one that resolves to nothing | every family |
| `XML011` | `xmlns:i` missing where the reader needs it | every family |
| `XML012` | Document not in the XML namespace its contract declares | every family |
| `XML013` | File sitting in an AOT folder another family owns | every family (path-aware) |
| `XML014` | `<Method>` whose source does not declare exactly one method named like its `<Name>` | `AxClass` only |
| `XML015` | `<OperationalDomain>` written after a member the reader reads later — silently dropped on read | `AxTable` only |
| `ENT001` | Data entity without `<Declaration>`: builds, reads, never writes a row | `AxDataEntityView` only |
| `ENT002` | Written joined data source with `UseRelations=Yes` and empty `<Relations/>`: the persister skips it | `AxDataEntityView` only |
| `ENT003` (warning) | `ViewMetadata` without the `classDeclaration` of its query | `AxDataEntityView` only |
| `TBL001` (warning) | Table without `<Declaration>`; staging tables are not reported | `AxTable` only |
| `TBL002` (warning) | `<ClusteredIndex>` names an index whose first field is a GUID (37 shipped tables do, about 0.2%) | `AxTable` only |

XML001–XML005 are AxTable-only by nature: they are property-presence rules mined from standard
tables, and there is no equivalent evidence for other families. Everything from XML007 down is
driven by the `MetadataContracts` catalog (565 types, generated from
`Microsoft.Dynamics.AX.Metadata.dll`) and by `ObjectTypeRegistry`, so it applies uniformly —
form, EDT, enum, entity, report, query, view, map and every security type included. XML009–XML012
are the offline approximation of what the bridge's `Handlers.WriteArtifact` rejects before the
provider ever sees the document (`TYPE_NOT_FOUND`, `ABSTRACT_TYPE`, and the two
`XML_DESERIALIZE_FAILED` shapes), which is what lets non-Windows CI catch those failures.

XML014 (#213) is the offline form of the metadata provider's "The method name in the source code,
'x', does not match the name in the XML file, 'y'" error, which xppc reports both for a renamed
method and for a second method pasted into the same `<Method>` node. Only method headers are read,
names compare case-insensitively (as xppc does), and a method written as a macro invocation
(`#ParmMethod(JobId)`) is skipped. It flags none of the 67,403 shipped `AxClass` files.

XML015 is a narrow member-order rule. The reader walks a type's members forward and does not go
back, so an `AxTable` property written after one the contract reads later is skipped. The file
parses, builds and passes best-practice checks, and the value is gone. `<OperationalDomain>` after
`</CacheLookup>` is the case that started it: `validate metadata` answers
`OperationalDomain = Company (object has NotSpecified)`. The rule names only members that are
proven dropped and that no shipped file writes late, which today is `OperationalDomain`. It flags
none of the 18,858 `AxTable` files on platform 10.0.2919.

What it does not cover, and why. Other `AxTable` members and `AxFormControl` members are dropped
the same way when written late. But 38 shipped tables and 38 shipped forms already write some of
them late, and the provider drops those values too. A rule for them would flag Microsoft's own
files, so they are left to `validate metadata`. Empty and `i:nil` elements carry no value and are
never reported. Privilege `<Grant>` flags out of order are read in full and are not a finding.
`validate metadata` does not see a late `<SubscriberAccessLevel>` either: its comparison cannot
look inside that member, although the value is dropped.

ENT001 and ENT002 are data entity mistakes that build clean and show only when data is written.
An entity without `<Declaration>` compiles an insert, update and delete that never persist, so
every DMF row fails with "Error(s) occurred while writing entity record". A joined data source
with `UseRelations=Yes` and no relation of its own is left out of the generated persister's
`saveDataSources()`, so an import reports success and writes only the other tables. ENT002 fires
only when the entity and the data source are writable and some field mapped to it can be edited.
Over the 6,064 shipped `AxDataEntityView` files ENT001 finds none. ENT002 finds six data sources,
and the shipped generated persister of each one maps the data source but never saves it. The lint
categories `entity-no-declaration` and `entity-relation-not-written` run the same checks over
model folders. `staging-index-shape` adds the staging side, which needs the index.

ENT003 and TBL001 are the other declarations Visual Studio writes. An entity over two generated
tables, with no declaration on the tables, on the entity or on its `ViewMetadata` query, built
clean and failed every OData insert with "Write returned RecId 0"; no `INSERT` reached SQL. All
three were added at once, so which one the insert needs is not known, and both rules are warnings.
Over the 5,870 shipped `AxDataEntityView` files ENT003 finds one (`MainAccountLegalEntityOverrideEntity`).
Over the 18,530 shipped `AxTable` files, 3,063 have no declaration: 3,058 are staging tables, which
DMF uses without one, so TBL001 skips `TableGroup=Staging`, and the other 5 have no methods. The
lint categories `entity-no-query-declaration` and `table-no-declaration` run the same checks over
model folders. `modify declaration table|entity` adds what is missing to an existing object.

### `validate metadata` — the provider's own verdict

Every other validator checks the XML against *our* expectations. This one hands the file to
Microsoft's metadata serializer and reports what it cannot keep:

```sh
d365fo validate metadata MyTable.xml                       # one file
d365fo validate metadata src/MyModel --recursive           # a whole model
```

Two ways to be invalid, and the second is the dangerous one:

- **Cannot be read at all** — wrong contract namespace, an abstract root without `i:type`, an
  enum value the platform does not define. Visual Studio refuses to open the file.
- **Reads, but loses data** — `DataContractSerializer` ignores elements a type does not declare
  and stops matching once elements fall out of contract order, so a misspelled, invented, or
  misplaced property is *silently dropped*. The file looks right, offline validators pass, and
  the object is quietly missing the property.

Nothing is written and no model is touched. Requires `D365FO_BRIDGE_ENABLED=1` and
`D365FO_BIN_PATH`; off a D365FO machine it reports itself skipped rather than guessing.

---

## Analysis

### `analyze completeness`

Cross-checks a model folder (or single XML file) against the index. Reports missing duties, privileges, EDTs, labels, and parse errors.

```sh
d365fo analyze completeness src/MyModel --output json
d365fo analyze completeness src/MyModel --skip-labels
```

### `analyze integration`

Runs integration-health checks against the index for a model: OData entities without staging tables, services without security entry points, business events without contracts, and batch jobs without `canGoBatch`.

```sh
d365fo analyze integration [--model M] --output json
```

### `analyze patterns` · `analyze implementations` · `analyze api-usage`

Three readings of the X++ corpus, for grounding a change in what this installation actually does:

| Command | Answers |
|---|---|
| `analyze patterns <SCENARIO>` | Which APIs the code around a scenario reaches for, ranked by how many distinct objects use each. Reads whole method bodies, not just the matching line. |
| `analyze implementations <METHOD>` | Who else declares this method, with the signature each declared — before writing an override or a CoC wrapper. |
| `analyze api-usage <API>` | Construction vs. static calls vs. declarations, with the lines that do it. Says so when an API is never constructed. |

Each result carries a `coverage` block. A search over method bodies returns nothing when nothing
matches — and also when the corpus could not be read at all, which is a different answer.
`coverage.searched: false` means the second, and the result says so rather than letting an empty
list read as "unused".

### `analyze extension-health`

After a platform or application update, which of a model's extensions point at something gone or
changed:

```sh
d365fo analyze extension-health --model ContosoExt [--limit 200] --output json
```

- Chain of command: a wrapper is a method of an `[ExtensionOf]` class that calls `next` on its own
  name, so new methods are not checked. Findings are `target-missing`, `datasource-missing`
  (`formDataSourceStr`), `method-missing` (neither the class nor a base class declares it, checked
  only when the whole extends chain is indexed), `not-wrappable` (now `[Hookable(false)]`,
  `[Wrappable(false)]`, private, or final without `[Wrappable(true)]`), `target-obsolete`
  (`[SysObsolete]`, an error when its second argument is true) and `signature-mismatch`
  (parameter types or `static` differ, default values ignored).
- Event handlers: `[SubscribesTo]`, `[PreHandlerFor]`, `[PostHandlerFor]`, form and data event
  handlers whose class, table, form, data source, delegate or method is gone, and pre- or
  post-handlers on a method now `[Hookable(false)]`.
- Object extensions whose target is gone, and table extension fields the base table now declares
  itself (`field-now-in-base`).

Names match without case. Kernel types (`Common`, `UserInfo`, `Form` and the others the validator
knows, plus `D365FO_KERNEL_TYPES`) are never reported missing. When the model depends on a model
the index does not hold (read from the package's descriptor), missing-target findings are warnings
and a warning names the model. `unverified` lists wrappers and handlers that could not be judged,
such as one whose method may be declared by a base class that is not indexed.
`notChecked` lists what the index cannot answer: menu and workflow extensions, form control names,
kernel methods of tables and forms, and attributes on table and form methods.

### `analyze calls`

A tree of one method's callees and callers, a few levels deep:

```sh
d365fo analyze calls SalesFormLetter::run [--direction both|callees|callers] [--depth 2] [--caller-depth 1] [--model M | --all-models] [--limit 200] --output json
```

Callees are read from the method's X++, comments and strings blanked, and each is resolved to the
class that declares it: `Class::method(` (`static`), `new Class(` (`new`), `super(` (`super`, the
base class's method), `this.method(` (`this`, up the extends chain) and `x.method(` when `x` is a
local, parameter or member whose declared type the code names, or an X++ global (`instance`).
`resolved: false` marks a call on a receiver whose type the code does not name, and
`declared: false` a method the index does not declare on that type (a kernel method, or one of a
base class that is not indexed). Neither is followed. A node at the last level is not expanded.
Calls written without an owner (`info()`, `next`) are not listed. A method already on the path is marked `recursive` and not followed again. Callers come
from the same source search as `find references Owner.member`: the custom models by default, one
model with `--model`, every indexed model with `--all-models`. Each caller lists the matching lines.
It is a text search, so check the line. `--limit` caps the nodes in the whole tree.

### `analyze unused`

Classes and methods of a model that nothing names, a report for clean-up work. It never deletes:

```sh
d365fo analyze unused --model ContosoExt [--include-low] [--limit N] --output json
```

The searched code is the model and the indexed models that depend on it (the first 25), the only
code that can call it. Method bodies are read with comments and strings blanked, and a name counts
as used when it appears as a word anywhere but in its own declaration. A class is also kept when
metadata references it (a menu item, a form, a data entity), when it is a chain-of-command,
event-handler or test class, or when an attribute class is named without its `Attribute` suffix.
A method is kept when it is a framework entry point (`main`, `run`, `classDeclaration`, `new`,
`construct` and the like), carries an attribute, or overrides or implements a method of an ancestor
or interface. A dead class's methods are not listed again. Candidates are `high` confidence unless
something may reach them by name: a class that extends a class or implements an interface of
another model (a workflow template names its handler classes), carries an attribute or declares a
static `main` (`SysClassRunner` runs it from the URL), or a method of a class with an ancestor or
interface the index does not know. Those are `low` and appear only with
`--include-low`. `summary.excluded` counts each reason a name was kept. A warning says when the
searched code is short: a standard model, a model nothing depends on, or more than 25 dependents.
Dynamic calls (a method name built in a string, `DictClass.callObject`) are not seen.

### `analyze obsolete`

Where a model's X++ still uses classes and methods marked `[SysObsolete]`, from any model:

```sh
d365fo analyze obsolete --model ContosoExt [--limit N] [--sites N] [--include-name-only] --output json
```

Each obsolete member comes with the attribute's message, `error: true` when its second argument
makes every use a compile error, the number of uses and up to `--sites` lines (default 5). Errors
sort first. `declared` lists what the model retires itself, with its own uses. Three shapes are
matched in method bodies with comments and strings blanked: a reference to an obsolete class
(in its declared case, so a variable named after its type is not counted again),
`Class::method(`, and `x.method(` when `x` is `this`, an X++ global (`infolog`) or a variable or
member whose declared type the code names, looked up its extends chain. A warning names the
referenced models the index does not hold, whose obsolete members are not reported.
`--include-name-only` also pins calls on an unknown
receiver when every indexed method of that name is obsolete. Kernel classes are not indexed, so a
form control's `setFocus()` would be blamed on `WinAPI`: these are off by default. Code that is
itself obsolete is skipped. The obsolete set covers classes and class methods: the index records
attributes for classes only, and not when `SysObsolete` shares its brackets with another attribute
(`[DataMember, SysObsolete(...)]`).

### `analyze impact`

Change-impact graph for a named object: CoC wrappers, event handlers, object extensions, form datasources, data entities, and queries that reference it.

```sh
d365fo analyze impact CustTable --output json
```

With `--git` it classifies a change set instead of one object. The diff starts at the merge base of
the base and the head, as a pull request's does. Without a head it is the working tree, with
uncommitted and untracked files.

```sh
d365fo analyze impact --git origin/main --output json            # this branch, working tree included
d365fo analyze impact --git HEAD~5..HEAD --repo ../Fleet --output json
```

| Section | Answers |
|---|---|
| `objects`, `byKind`, `byModel`, `byChange` | The AOT XML files the diff touches (`<Model>/Ax<Kind>/<Name>.xml`, and model descriptors), with added, modified, deleted or renamed. Other files are counted in `counts.otherFiles`. |
| `dbSync` | `None`, `Module` or `Full`, and the reason per object. Module: tables, table extensions, table collections, views, data entities, EDTs, enums, configuration keys, security objects, and queries a view or entity in the index is built on. Full: a model descriptor added or removed. None: everything else. |
| `dependents` | The structural where-used of every modified, deleted or renamed object, from the index (`find where-used`). References from objects the change also touches are counted in `inChangeSet`, not listed. X++ code references are not in it (`notCovered`). |
| `newEntryPoints` | Added menu items and added data entities with `IsPublic` Yes that no privilege grants, in the repository or in the index. A privilege grants an entity through `DataEntityPermissions`, and the index may lag the branch, so privilege XML in the repository is read too. Service operations and the duty and role chain are not checked. |
| `newSuppressions` | `<Diagnostic>` entries added to an `AxIgnoreDiagnosticList` file, and `SuppressBPWarning` attributes on added lines. |
| `tests` | Classes that extend `SysTestCase` and name a changed object in a method body (source index, or the class XML of a custom model without one), plus test classes the change touches. |

`--limit` (default 50) caps `dependents.items` and `tests.items`. The counts stay complete. Without
an index only the diff and the sync level are answered, and `warnings` says so. MCP: `analyze`
with `mode=impact` and `gitBase` (and `gitHead`, `repo`, `limit`).

### `report-integrations`

Aggregated integration surface for a model: OData entities, custom services, business events, workflow types, and batch jobs — all in one call.

```sh
d365fo report-integrations [--model M] --output json
```

---

## Labels

All label operations live under the unified `labels` branch (mirrors the MCP
`labels` tool). The older `search label` / `resolve label` / `label *` forms
still work as aliases.

```sh
# Read
d365fo labels search "Customer invoice"
d365fo labels search "..." --fts                        # FTS5 ranked search
d365fo labels info @SYS12345 --language en-us
d365fo labels resolve @SYS12345 --lang en-US,cs
d365fo labels resolve @SYS12345 @SYS4724 @File:Key      # several tokens: one result each

# Write (atomic, preserves BOM + comments)
d365fo labels create Key "Value" --file path/Foo.en-us.label.txt
d365fo labels create Key "New"   --file path/Foo.en-us.label.txt --overwrite
d365fo labels rename OldKey NewKey --file path/Foo.en-us.label.txt
d365fo labels delete Key           --file path/Foo.en-us.label.txt
d365fo labels delete Key           --install-to Foo --dry-run   # every language; refused while Foo uses it
```

`labels resolve` with one token answers as it always has (`count`, `items`). With several it
answers `results`, one entry per token in the order given, each with `found` and its `items`, and
names the tokens that did not resolve in `notResolved` and a warning. It fails with
`LABEL_NOT_FOUND` only when none of them resolves.

---

### `verify` — does the model on disk match its projects?

```sh
d365fo verify ConFleet --output json
d365fo verify --path /repo/PackagesLocalDirectory/ConFleet/ConFleet --expect ConFleetVehicle
d365fo verify ConFleet --projects Projects/ConFleet/ConFleet.sln
d365fo verify ConFleet --projects Projects/ConFleet --fix --project Projects/ConFleet/ConFleetCore/ConFleetCore.rnrproj
d365fo verify ConFleet --projects Projects/TICKET-123 --changed   # one project per ticket: does it list what the ticket changed?
```

| Finding | What it means |
|---|---|
| `UNREGISTERED` | The XML is in the model folder and no project lists it, so it is **not compiled** — the AOT never sees the object and nothing anywhere reports that. |
| `MISSING_FILE` | A project references a file that is gone. The build fails on a path rather than a reason. |
| `IN_SEVERAL_PROJECTS` | With `--projects`: more than one project lists the object. Each issue names them. Not reported for a label file (`AxLabelFile`): Visual Studio adds it to every project that edits labels. |
| `NOT_IN_SOLUTION` | With `--projects <sln>`: a project builds the model, and the solution does not list it. |

Without `--projects` the project is looked for beside the model folder (the classic
`PackagesLocalDirectory` layout). A repository that keeps projects apart (`Projects\X\*.rnrproj`
against `Metadata\X\X`) passes `--projects` with a folder (searched recursively, skipping `bin`,
`obj`, `.git`, `.vs`, `node_modules`) or a `.sln`. Every project whose `<Model>` is the model counts.
Projects of other models are counted in `otherModelProjects`. A folder with no project of the model
is refused, and so is a path that is neither a folder nor a `.sln`. Without a `.sln`, the answer
says the solution was not checked.

`--changed` (MCP `changed`) judges only the model's objects changed against HEAD or untracked, per git.
A repository that keeps one project per ticket points `--projects` at the ticket's folder: an object the
ticket changed that its project does not list is `UNREGISTERED`, the rest of the model is not judged.
Entries whose file is gone are still reported, and `--fix --project` then adds only changed objects.

Visual Studio lists objects as `<Content Include="AxClass\Name">` and older tools as
`<Compile Include="AxClass\Name.xml" />`. Both match. A `<Reference>` counts as listing the model's
`AxReference` object.

`--fix --project <rnrproj>` adds every `UNREGISTERED` object to that project and checks again. It
changes nothing else. The project must be one of those `--projects` found (or, without
`--projects`, the one beside the model). The new lines copy the file's indentation, tag style and
line endings, and go in sorted position when the group is sorted, so the diff is only the added
lines. `undo` does not revert this. Use source control.

`--expect <NAME>` answers by name (`ConFleetVehicle` or `AxTable/ConFleetVehicle`) for the objects
you believe you just created. A project with **no explicit item list** is not judged: some project
shapes glob their content, and calling every file unregistered there would be a wall of findings
that are all wrong — the result says so instead. The exit code is 2 when there is any finding.

MCP parity: `verify_project` (`model` / `path`, `expect[]`, `projects`). The MCP tool is read-only, so
`--fix` is CLI only.

### `project add` / `project remove` — the project side of a change

```sh
d365fo project add C:\repo\Projects\FAB\FAB.rnrproj tableextension ForecastSales.FAB --model FAB
d365fo project remove C:\repo\Projects\FAB\FAB.rnrproj class FABOldHelper
```

`add` lists an existing object as Visual Studio does (`Content` + `Link` + the display `Folder`
entries), once; `remove` takes it out and leaves the rest of the file byte-for-byte as it was.
Every `modify` command takes `--project <rnrproj>` to list the object it wrote (the extension it
created, for a redirected edit), and `delete --project` takes a deleted object out. CLI-only: no
MCP write takes a project.

### `labels update` — correct a label that already exists

```sh
# One language: the corrected text is positional
d365fo labels update ConVehicle "Vehicle" --install-to ConFleet --lang en-us

# Several languages: one --text per language, because a translation is not the same string twice
d365fo labels update ConVehicle --install-to ConFleet --lang en-us,cs \
  --text en-us=Vehicle --text cs=Vozidlo
```

Deliberately **not** `labels create --overwrite`: create writes a *new* entry when the key is
absent, so a mistyped key in a correction produces a second label and reports success. `update`
refuses a key that is not there and leaves the file untouched.

`--lang` takes a comma-separated list or the option repeated (`--lang en-US --lang nl`) on
`create`, `update` and `delete` alike. Label writes leave no `*.label.txt.bak` beside the file:
the modification journal holds what `undo` needs.

Targeting several languages with a single text is refused rather than applied — writing one
language's string into every file silently replaces the other translations. The refusal names the
`--text` arguments to pass instead.

MCP parity: `labels (action=update)`.

### `labels export` / `labels import` — translation files

```sh
d365fo labels export --model ContosoExt --out labels.csv                                   # every language, a column each
d365fo labels export --model ContosoExt --out ContosoExt.de.xlf --target-lang de --untranslated-only
d365fo labels import --model ContosoExt --in ContosoExt.de.xlf --dry-run
d365fo labels import --model ContosoExt --in labels.csv --overwrite
```

Two formats, picked by `--format` or the file extension:

- **CSV** (`.csv`): `File,Key,Comment` and then a column per language, one row per key. UTF-8 with a
  byte order mark, so a spreadsheet opens it as Unicode. Fields with a comma, a quote or a line break
  are quoted (RFC 4180). `--lang` picks the columns.
- **XLIFF 1.2** (`.xlf`, `.xliff`): what translation tools read. One `<file>` per label file, one
  `trans-unit` per key with the id `File:Key`, the source text, the target text (`state="needs-translation"`
  when the target language has none) and the comment under the key as a `note`. `--source-lang`
  defaults to en-US when the model has it, `--target-lang` is required.

`--untranslated-only` exports the keys a translator still has to do: with no target text (XLIFF), or
missing in one of the file's languages (CSV). An existing `--out` file is replaced only with `--force`.

Import writes into the label files the model already has, through the same writer as `labels create`,
and journals every entry (`d365fo undo --steps N`). It never invents a language: a text for a language
without its `<File>.<lang>.label.txt` is skipped with a warning naming `generate label-file`, which
also writes the language's descriptor. A key whose current text differs is a **conflict** and left
alone unless `--overwrite`, so a stale export never undoes a newer edit. An empty cell or target is
skipped, an unchanged text is counted, comments are not imported. `--dry-run` reports `created`,
`updated` and `conflicts` and writes nothing. XLIFF 2.0 is refused with its version named.

Both are CLI-only: they move a file on the local disk between the model and a translator. A remote
MCP caller reads and writes single texts with `labels` (`info`, `create`, `update`).

### `labels audit` — undefined, untranslated, unused and duplicate labels of a model

```sh
d365fo labels audit --model ContosoExt --output json
d365fo labels audit --model ContosoExt --check unused --all-models
d365fo labels audit --model ContosoExt --check untranslated --base origin/main   # what this branch left behind
```

Four checks, counts first, then up to `--limit` findings per check (default 50):

- **Undefined** — a label token the model uses that no label file defines: in any metadata property
  (`Label`, `HelpText`, a control's `Text`, `Caption`, …) or in an X++ string literal (a token in a
  comment does not count). Each finding names the object, the element path or method, and the
  property. This is the mistake that ships a raw `@ContosoExt:OrderNotFound` to the screen.
- **Untranslated** — a key of the model's label files that exists in some of the file's languages and
  not in others, with the languages it is missing in.
- **Unused** — a key of the model's label files that nothing in the model refers to. `--all-models`
  also counts the `Label` columns of every indexed model and the X++ of every model in the source
  index; `unusedScope` says how many models' code was not seen.
- **Duplicates** — keys of one label file that carry the same text in the same language
  (`duplicates`: file, language, text, labels), so a translator translates the text twice and the
  copies drift apart. Texts that differ only in case are two labels. `duplicateKeys` lists a key
  defined twice in one file, with both line numbers and texts: only one of the two is ever shown.

Every property and every language counts. The model's `*.label.txt` files are read from disk. Its uses
come from the index when the model is source-indexed (`index sync <Model> --index-source`, the default
for custom models): the last extract recorded each XML file's label tokens with the file's size and
write time, and a file that still matches is not opened. A file changed or added since, or every file
of a model the index has not recorded, is read from disk, so the answer is the same either way.
`scanned.usesFrom` says how many files came from each (`index`, `disk`) and, when any was read, why.
Every other model's labels come from the index. Not checked: whether the package that defines a label is
referenced by the model — the build reports that one. MCP parity: `labels (action=audit)`.

**`--base <ref>`** (MCP `base`) adds `parity`: the label changes since the merge base of the ref and
`HEAD` that were made in some languages and not in the others. The untranslated check also reports
old debt. `parity` answers the pull-request question, what did this change leave behind:

- `added`: a key the branch added in some languages and that is missing in others (`addedIn`, `missingIn`).
- `changed`: a key whose text the branch changed in some languages while the others kept the old
  text (`changedIn`, `unchangedIn`), so their translation may no longer match. A comment change is
  not a text change.
- `removed`: a key the branch removed from some languages and kept in others (`removedIn`, `stillIn`).

The base side is read with `git show` from the merge base, the branch side from the working tree, so
uncommitted edits count. A folder outside git or a ref that does not resolve is refused with
`GIT_FAILED`.

## Modification journal & undo

Every metadata write — `generate *`, `labels create\|rename\|delete`, and `delete` — appends
an entry to a size-capped, FIFO-pruned journal at `<index-dir>/journal/`, whether the write
went to disk or through the metadata bridge. `d365fo undo` replays entries in reverse through
the SAME write path that produced them, restoring the exact pre-image.

```sh
d365fo journal list --output json                  # inspect the stack, most-recent-first
d365fo undo --dry-run --output json                # preview what would be reverted
d365fo undo --output json                           # revert the last write
d365fo undo --steps 3 --output json                 # revert the last 3 writes

# Delete an AOT object (journaled, so it can be undone)
d365fo delete --kind table --name OldTable --path C:\pkg\MyModel\MyModel\AxTable\OldTable.xml
d365fo delete OldClass --kind class --install-to MyModel   # via the metadata bridge
d365fo delete --kind data-entity --name OldEntity --install-to MyModel   # + its own staging table (--keep-staging keeps it)
```

- **create → undo** removes the file (and its `.rnrproj` entry, when the model has one with an explicit item list).
- **update → undo** restores the exact pre-image bytes.
- **delete → undo** recreates the file from its pre-image.
- The whole `modify` family journals too — including `modify method`, which previously
  read its pre-image and discarded it, leaving method edits un-undoable.
- Works identically with `D365FO_BRIDGE_ENABLED=1` or unset — bridge-mediated writes undo through `deleteObject`/`updateObject`/`createObject`.

MCP parity: `undo_last_modification` (`steps`, `dryRun`) and `journal_list` (`limit`).


### `labels prune --unused` — remove the label keys nothing uses

```sh
d365fo labels prune --model ContosoExt --unused                 # dry run: what would go
d365fo labels prune --model ContosoExt --unused --apply         # delete, journaled
d365fo labels prune --model ContosoExt --unused --label-file ContosoExt --limit 200
```

A dry run unless `--apply` is passed. "Unused" is the `labels audit --check unused --all-models`
answer: no use in the model's metadata or X++ string literals, and none in any other indexed
model. The index is required, because a label file is shared by every model that references its
package: without it, "unused" would mean "unused by this model", and deleting on that breaks
another model's build.

Safeguards:

- The files of the model, and of every model on disk whose package references this one, are read
  for the token: XML, X++ and text resources. A key mentioned anywhere (an X++ comment, inside a
  longer property value, a `HelpText` or `Caption` of another model, which the index does not hold)
  is kept and listed under `kept`. So is a key that an id built at run time could name
  (`"@ContosoExt:Status" + …`, `strFmt("@ContosoExt:Status%1", …)`). An id built from a label file
  name in a variable is not seen, so read the dry run.
- A label file extension (`…_Extension…`) is left alone, with a warning. It extends a label file
  another model owns.
- A model Microsoft publishes, or one outside `D365FO_CUSTOM_MODELS` when that is set, is refused.
- When some models' X++ is not in the source index, a warning says so: a use in their code is
  not seen if their source is not on this disk either.
- `--apply` refuses when it would remove more entries than the undo journal keeps
  (`D365FO_JOURNAL_MAX_ENTRIES`, 500 by default).

`--apply` removes each key, with its comment lines, from every language of its file. Every
removed entry is one journal entry, and the answer carries `d365fo undo --steps N` to put them
all back. Build the model afterwards so the compiled labels follow. MCP parity:
`labels (action=prune)`, a dry run unless `dryRun=false`.
### Move an object to another model

```sh
d365fo move class ConHelper --to-model ConTests --dry-run      # where it is, where it goes, what refers to it
d365fo move class ConHelper --to-model ConTests --rename ConHelperTest
d365fo move table ConStaging --to-model ConCore --vcs tf
```

- Both models must be custom models. The source model is found from the files (`--from-model` when the name is in several).
- `--vcs auto` (default) uses `git mv` when git tracks the file, else `tf rename` when the folder is mapped in TFVC, else a plain move. The history of the file follows a `git mv` or `tf rename`.
- The file is changed as text, so its layout stays. `--rename` (classes only) changes `<Name>`, the declaration and self-references in the source, not strings or comments; other objects are not changed, and their metadata references are listed.
- Not journaled: move back with `move … --to-model <old model>`. Refresh the index for both models afterwards, and make sure the new model references the modules the object uses.

---

## Knowledge & build-error triage

The verified X++/D365FO corpus in `skills/_source/*.md` is embedded in the binary and
served per topic or per section, so an agent with no skill-file support can still
ground itself. This is the CLI's equivalent of the upstream MCP `get_knowledge` tool,
and it reads the *same* documents the Copilot / Anthropic / `d365fo-cli` skill variants
are generated from — a fact is corrected in exactly one place.

```sh
d365fo knowledge list --output json                       # catalog + per-topic token cost
d365fo knowledge search "add a field to a standard table" # rank sections across the corpus
d365fo knowledge get table-scaffolding --outline          # cheap table of contents
d365fo knowledge get table-scaffolding --section "Pre-flight"
d365fo knowledge audit --output json                      # prove the corpus itself
```

Prefer `search` → `get --section` over fetching a whole topic; a full topic runs to
~2.5k tokens.

`explain-error` scores compiler output against a rule table and returns the ranked
cause plus the knowledge topic behind it. It needs no VM and no index, so it works on
a log the user pasted:

```sh
d365fo build --output json | d365fo explain-error --output json
d365fo explain-error --file build.log --all --output json
d365fo explain-error "The label @SYS12345 does not exist."
```

Matching is scored, not first-match-wins: each rule declares the tokens it requires
and the tokens that disqualify it, every rule is evaluated, and the best-scoring one
wins. A message that matches nothing gets **no** hint rather than the nearest-looking
one. (The previous ordered `Contains` chain answered *"the label @SYS12345 does not
exist"* with generic identifier advice, and answered any message containing the word
"label" with label-creation advice.)

MCP parity: `get_knowledge` (`action=list|get|search`) and `explain_build_error`.

---

## Review

```sh
d365fo review diff --base HEAD
d365fo review diff --base main --head feature/my-branch
```

Rules: `FIELD_WITHOUT_EDT`, `FIELD_WITHOUT_LABEL`, `HARDCODED_STRING`, `DYNAMIC_QUERY`.

Against the working tree (no `--head`) untracked files are reviewed too — new objects an agent
created are usually not `git add`ed yet — and `untrackedFiles` counts them. `notInspected` lists
the changed files the rules do not read (only `AxTable` and `AxClass` XML are inspected).

```sh
d365fo review diff --base main --metadata
```

`--metadata` also round-trips every changed AOT file (`…/Ax<Type>/<Name>.xml`) through the
metadata provider, the same check as `validate metadata`, and reports each file that does not
survive the read as a `METADATA_ROUNDTRIP` error with the `dropped` members. The reader is
forward-only, so a member written after one it reads later (a table `Label` after `Fields`) is
lost on read while the build stays clean. The offline XML015 covers only a late `OperationalDomain`.
The `metadata` block reports `checked`, `invalid` and `skipped`. Without the bridge
(`D365FO_BRIDGE_ENABLED=1`, `D365FO_BRIDGE_PATH`, `D365FO_BIN_PATH`) the check is skipped with the
reason and the fix, never reported as a pass. A file the provider read back is not listed in
`notInspected`. MCP: `get_workspace_info` with `changes=true, metadata=true`.

### Is the branch complete? `review branch`

```sh
d365fo review branch --base origin/main
d365fo review branch --base origin/main --model Fleet --projects Projects/Fleet --limit 20
```

One read-only answer composed from the checks that already exist, run on what the branch changed
since its merge base with `--base` (the head is the working tree, untracked files included):

| Section | Runs | Blocks |
|---|---|---|
| `impact` | `analyze impact --git <base>` | added menu items and public entities no privilege grants |
| `security` | `security coverage --changed --base <base>` | changed menu items, entities and service operations no role reaches |
| `labels` | `labels audit --base <base>` per changed model | keys added or removed in some languages only, and undefined labels a changed object uses (with an index) |
| `projects` | `verify --projects` per changed model | project entries whose file is gone, and changed objects no project lists |
| `lint` | `lint` on the changed objects | nothing: advisory |

`ready` is true when no section that ran found a blocking item, and `blocking` names each one with
its check and reason. A check that cannot run (no index for `security` and `lint`, no project for
`projects`) is listed in `skipped`, so `ready` is not read as covering it. Exit code 2 when not
ready. MCP: `get_workspace_info` with `review=branch`, `baseRev`, `model`, `projects`, `limit`.

---

## Developer Experience

### Shell completion

```sh
d365fo completion bash       # bash tab-completion script
d365fo completion zsh        # zsh tab-completion script
d365fo completion powershell # PowerShell tab-completion script
```

Source the output in your shell profile to get `<Tab>` completion for all subcommands and flags.

### Daemon

Keeps the SQLite handle and read caches hot. Watches every packages root (`D365FO_PACKAGES_PATH` and the `D365FO_CUSTOM_PACKAGES_PATH` roots) and re-syncs the changed model on `*.xml` / `*.label.txt` changes, keeping its method-source index (debounce 3 s).

```sh
d365fo daemon start [--no-watch] [--watch-debounce 5000]
d365fo daemon status
d365fo daemon stop
```

---

## Installation: `update` · `skills install`

| Command | What it does |
|---|---|
| `update [--check] [--to <version>]` | In an [npm installation](RELEASING.md#npm-packages): `npm install -g` of the latest or the named version into the same prefix, then a check that the platform binaries are that version. Any other installation (installer, release archive, source checkout) is only told the step that updates it. |
| `skills install <repository> --for claude\|copilot\|all` | Writes the skills this build carries to `.claude/skills/` and `.github/skills/d365fo-cli/`. `--personal` (no repository) writes them to your user profile instead — `~/.claude/skills/`, `~/.copilot/skills/d365fo-cli/` — which the agent reads in every workspace. `--dry-run` reports; `--force` overwrites a same-named file d365fo did not write (otherwise `SKILL_CONFLICT`, and nothing is written). |

`skills install` records what it wrote in `.d365fo-cli-skills.json` and removes only recorded
files when a topic is retired; skills left by the `Install-D365Fo*Skills.ps1` scripts that the
version no longer has are listed, not deleted.

An update on Windows succeeds while an MCP server or the daemon runs: those processes keep the
previous version until restarted, and the files npm could not delete are named in a warning.

---

## Windows-only (D365FO VM)

Wraps the Microsoft tools Visual Studio uses.

```powershell
d365fo build --project path/to/MyModel.rnrproj   # LabelC + xppc; or --model MyModel [--incremental]
d365fo build --model MyModel --xref              # also write DYNAMICSXREFDB (xppc -xref), what find refs --xref reads
d365fo sync --table MyTable,MyView               # partial sync; --full for everything
d365fo test run --test MyModelTest --results C:\Temp\tests.xml
d365fo bp check --model MyModel
d365fo bp check --model MyModel --project path/to/MyProject.rnrproj --severity Error
d365fo bp check --model MyModel --changed main --baseline bp-baseline.json   # new findings on what the branch changed
d365fo bp check --model MyModel --write-baseline bp-baseline.json            # accept today's findings
d365fo bp check --model MyModel --object FmVehicle --format sarif > bp.sarif
```

`bp check` passes `-packagesRoot` with `-metadata`, so a model that references a module shipped as
binaries only (no source in the packages folder) is checked. It reads xppbp's XML log and returns
counts per severity and per moniker, and the findings with their object, path, line and message.
`--project` keeps only the findings on that project's objects; `--moniker`, `--severity` and
`--limit` (default 100) narrow the list, not the counts. `xmlLog` is the full log.

xppbp checks the whole model whatever is asked. `--object <NAME>` (repeatable) and `--changed <REF>`
(the model's objects that differ from a git ref, untracked ones included) cut the report to those
objects, as `--project` does. When nothing changed, xppbp is not run. `--write-baseline <PATH>`
saves every finding in scope, and `--baseline <PATH>` then reports only the findings the file does
not hold, matched on moniker, path and message (not on line, so an edit above a finding does not
make it new). `baseline` in the answer says how many were `known` and how many of the file's
`notFound` (fixed since). A bad ref or an unreadable baseline is refused before xppbp runs.
`--format sarif` writes SARIF 2.1.0 to stdout: a rule per moniker, Error, Warning and Informational
as `error`, `warning` and `note`, the dynamics:// path as the logical location and the object's file
when it is in the model folder. xppbp's line counts the object's X++ source, not its XML file, so it
is in `properties` (`sourceLine`, `sourceColumn`). MCP `sdlc` (`action: bp-check`) takes `objects`,
`changed`, `baseline` and `writeBaseline`. The file names the tool that wrote it, so a baseline of
another command is refused.

Returns `UNSUPPORTED_PLATFORM` on non-Windows.

`sync` finds `SyncEngine.exe` from `--tool`, `D365FO_SYNCENGINE_PATH`, `<packages>\bin`, the OneBox
roots (`C:`, `K:`, `J:\AosService\PackagesLocalDirectory\bin`) and then `PATH`, and passes
`-metadatabinaries` and a Windows-authentication `-connect` (server and database from the AOS
`web.config`, else `localhost` / `AxDB`; `--server` / `--database` override). When the exe is not
found, `SYNC_ENGINE_NOT_FOUND` lists every path it tried.

`test run` finds the runner from `--runner`, `D365FO_SYSTESTCONSOLE_PATH`, `<packages>\bin` and the
OneBox roots (`SysTestConsole.exe`, else the highest `SysTestConsole.<version>.exe`, as on a current
OneBox) and then `PATH`. It passes `/unattended`, without which the runner waits for a key press
and fails when it has no console. Before it starts, it reads the runner's `.config`: a
`System.ValueTuple` redirect with no DLL next to the runner, or the shipped placeholder SQL
credentials (`AOSUser` / `$CREDENTIAL_PLACEHOLDER$`), fail with `TEST_RUNNER_NOT_READY` and the
change to make; a database that differs from the AOS `web.config` is a warning. d365fo does not
change the runner's files.

`--test` takes a class or one test as `Class.method`, and can be repeated. Classes and methods need
separate calls of the runner, so a mix of the two starts it twice (about one minute more) and gives
one result. The runner skips a class it does not know without an error. `test run` therefore compares
the request with the result document: a requested test that did not run is in `results.notRun`,
`clean` is `false` and the exit code is 2. With `--granularity` it is only a warning, because a class
can have no test of that granularity. `--results` keeps the document; without it the verdict comes
from a temporary one.

`build` on the xppc route validates the forms it built — those the project lists, else every form
of the model — against their patterns, because Visual Studio fails such a build and xppc never
checks it. The findings are warnings, since the catalog only approximates Visual Studio's pattern
registry; `D365FO_FORM_PATTERN_ENFORCE=true` makes them build errors, and `--no-pattern-check`
skips the check. The payload's
`checksNotRun` says what still differs from a Visual Studio build (BP, DB sync, other build
tasks). When xppc cannot write `BuildModelResult.log` because another build holds it, the answer
is `BUILD_LOG_LOCKED`, not `buildSucceeded:false` with 0 errors.

### `axdb query` — read-only SQL on the development database

```powershell
d365fo axdb query "SELECT TOP 10 ACCOUNTNUM, DATAAREAID FROM CUSTTABLE WHERE DATAAREAID = 'usmf'"
d365fo axdb query --file checks\open-orders.sql --limit 500
d365fo axdb query "SELECT NAME FROM SQLDICTIONARY WHERE TABLEID = 77 AND FIELDID = 0" --server localhost --database AxDB
```

One `SELECT` (or `WITH … SELECT`) against the business database of a development machine, with the
caller's Windows identity. Server and database come from `--server` / `--database`, else the AOS
`web.config` next to `D365FO_PACKAGES_PATH`, else `localhost` / `AxDB` (`targetFrom` says which).

Read-only three ways:

- **The statement**, checked before connecting: one statement (a trailing `;` is fine), starting with
  `SELECT` or `WITH`, and none of the words that write, change the schema or the session, run code
  or end a transaction (`INSERT`, `UPDATE`, `DELETE`, `MERGE`, `INTO`, `CREATE`, `ALTER`, `DROP`,
  `EXEC`, `OPENROWSET`, `SET`, `DECLARE`, `BEGIN`, `COMMIT`, `WAITFOR`, `NEXT VALUE FOR`, `xp_…`,
  and the rest). Statements need no `;` between them, so a word that could start a second one
  (`PRINT`, `WHILE`, `RAISERROR`, `TRIGGER`) is refused as well. String literals, comments (nested ones too) and quoted names are not checked, so
  `'DELETE'` in a literal is fine. A column with a refused name is written in brackets: `[KEY]`.
  A refusal is `NOT_READ_ONLY`, and no connection is opened.
- **The connection**: `ApplicationIntent=ReadOnly`, no pooling, application name `d365fo-cli axdb`.
- **The transaction**: the statement runs in a transaction that is always rolled back.

The answer is `columns` (name, SQL type) and `rows` (arrays, binary as base64 up to 256 bytes, times
in ISO 8601), at most `--limit` rows (default 100, cap 10 000): the reader stops there and says
`truncated`. CLI-only: an MCP server, possibly reached over HTTP, would hand business data to whoever
connects.

---

## Oracles (`oracle`) — measuring the tool against the platform

A green test suite proves the code does what its author expected. These five commands ask a
different question: does what this tool believes match what the installation actually contains,
compiles and runs? They are maintainer tools — a measurement of `d365fo-cli`, not an operation
on your X++ — and none of them is published over MCP.

```powershell
d365fo oracle sweep                       # every rule over every AOT file in the installation
d365fo oracle sweep --model ApplicationFoundation --warnings
d365fo oracle sweep --dry                 # the checked-in fixtures, for CI with no installation
d365fo oracle census AxTable              # what shipped XML actually carries, member by member
d365fo oracle members AxTable             # declared-but-never-seen and seen-but-not-declared
d365fo oracle probe MyClass.xml           # compile one artefact with the real xppc.exe
d365fo oracle runtime                     # is SysTestConsole wired to a database, and does it discriminate?
d365fo oracle runtime --negative-control  # a test class that passes, fails and throws on purpose
```

**The bar for `sweep` is zero errors on Microsoft's own X++.** Not "few": a rule that fires on
shipped code teaches a caller to ignore findings, which costs more than the rule ever earned.
Warnings are counted separately and do not fail the bar — several are style rules that shipped
code legitimately breaks. The first full run (242 858 files, 107 241 X++ blocks) reported 4 674
errors, every one of them the validator being wrong; `SweepFalsePositiveTests` pins each with the
count it accounted for. The bar holds as of that work: the same sweep now reports **zero errors**
in 48 minutes.

`probe` compiles into a throwaway model built around the artefact, so a clean result means the
compiler ran and said nothing — an xppc that rejects its own argument list prints usage, which
parses as "no diagnostics", and that case is reported as a failure of the probe rather than a
pass. `runtime` answers the question nobody asks about a green suite: "all tests passed" is also
what a runner prints when it ran nothing, so the negative control has to fail before any pass
means anything.

---

## MCP server

Exposes the same index and scaffolding surface as the CLI over the `ModelContextProtocol` C# SDK via stdio (default) or HTTP (`--http`, for a shared team deployment). The tool surface is **consolidated** into **32 discriminator-based tools** (`search`, `get_object_info`, `get_method`, `labels`, `security_info`, `extension_info`, `object_patterns`, `generate_object`, `modify_method`, `modify_object`, `get_knowledge`, `explain_build_error`, `analyze`, `models`, …) instead of one tool per object type — mirroring the upstream `d365fo-mcp-server` (which sits at 26). A single tool dispatches on a `type` / `objectType` / `mode` / `action` / `domain` / `include` field. See [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md) for the full old→new mapping.

### Keeping the two surfaces the same

"The same surface as the CLI" is a claim, and for a while it was not true in either direction:
`modify_object` dispatched four of the engine's twenty operations (and silently treated every
other `action` as `property`), `object_patterns` served only the form domain, the BP-moniker
catalog was unreachable, and the merged table schema was reachable *only* over MCP. Meanwhile
the JSON manifest `d365fo schema` publishes — the map an agent reads to translate between the
two — listed 130 commands out of 200 registered and named routes that did not exist.

`CliMcpParityTests` now holds the claim up:

| Check | What fails the build |
|---|---|
| Published surface | A registered command that is neither in the manifest nor in the test's declared out-of-scope list (with a reason). |
| No phantoms | A manifest entry naming a command the app does not register. |
| Route truth | A manifest claim like `analyze (mode=completeness)` whose tool, or whose discriminator value, the catalog does not dispatch. |
| No orphan tools | An MCP tool no CLI command reaches, unless declared MCP-only with a reason. |
| Write surface | Any `ObjectModifyEngine.Operation` not reachable as both `d365fo modify <op>` and `modify_object(action=<op>)`. |
| Scaffold surface | A `d365fo generate <x>` sub-command with no `generate_object` objectType behind it. |
| Stated intent | A published command with no MCP route and no reason recorded for it. |

One consequence is worth stating on its own: **`D365FO_GROUNDING_ENFORCE=true` now means the
same thing on both surfaces.** The gate — index-proved identifiers, the offline BP validator, and
an object-bound token from `prepare` — used to live beside the CLI's generate commands, so it ran
on every CLI write and on no MCP write. `generate_object` takes a `groundingToken`, reports what
the gate saw in `grounding`, and refuses an ungated write under enforcement.

The full `index extract` / `index refresh` stay shell-only — they walk every package for
minutes, which is not the shape of a call anyone waits on. What an agent actually needs after an
edit made elsewhere is the narrow form, and that is exposed: `index sync` / `index_sync`
re-reads ONE model, named directly or by a path to a file inside it.

The shared implementations behind that live in Core — `CompletenessAnalyzer`, `FormPatternMiner`,
`ExtensionAnswers`, `BpMonikerAnswers`, `PatternCatalogAnswers`, `BatchStepParser` — so the two
surfaces return the same answer rather than two answers that agree by inspection.

```jsonc
{
  "mcpServers": {
    "d365fo": {
      "command": "dotnet",
      "args": ["run", "--project", "/abs/path/to/src/D365FO.Mcp", "--no-build"],
      "env": { "D365FO_INDEX_DB": "/abs/path/d365fo-index.sqlite" }
    }
  }
}
```

### HTTP transport (shared team deployment)

```sh
d365fo-cli-mcp --http --port 8080
```

| Env var | Purpose |
|---|---|
| `API_KEY` | Shared secret required in the `X-Api-Key` header on `POST /mcp`. Unset = unauthenticated (logs a startup warning); `GET /health` never requires it. |
| `MCP_SERVER_MODE` | `full` (default) \| `read-only` \| `write-only` — gates the tool surface. `read-only` drops the tools that need the local package tree — `generate_object`, `labels`, `get_workspace_info`, `get_method`, the bridge-backed `modify_method`/`modify_object`/`undo_last_modification`, `delete_object`, `index_sync`, `sdlc`, and `journal_list`; `write-only` exposes only those. No tool that writes is reachable in `read-only`: every tool declares its effect (read, write, destructive) in the catalog, and a test fails when a declared writer is not local. The same declaration drives the `readOnlyHint` / `destructiveHint` annotations in `tools/list` and excludes writers from the 60 s duplicate-call cache, which every write call also flushes. A disallowed `tools/call` fails with `MODE_NOT_ALLOWED`. |
| `MCP_HTTP_PORT` | Listen port when `--port` is omitted (default `3000`). |

`POST /mcp` is one JSON-RPC request per call (no SSE/session state) — reuses the same dispatch, routing, and mode gate as stdio. `GET /health` reports `{status, mode, indexReachable}` and needs no auth. A simple in-memory rate limiter (429 + `RATE_LIMITED`) protects `/mcp` per API key / IP. See [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md#http-transport--shared-deployment-azure-app-service) for the read-only-shared / write-only-local deployment pattern this mirrors from upstream.

---

## Copilot Skills

The `d365fo-cli` agent skill (`skills/d365fo-cli/`) covers the full X++ authoring and review canon: `SKILL.md` holds the rule canon and tool mapping, and 44 topic files in `references/` are loaded on demand. `d365fo skills install <repository> --for copilot` deploys it to `.github/skills/d365fo-cli/` (see [SETUP.md](SETUP.md)).

The same 44 topics are also emitted as `skills/copilot/*.instructions.md` (legacy `applyTo` format) and `skills/anthropic/<id>/SKILL.md` (Claude Code / Claude Desktop). For Claude, `skills/anthropic/d365fo-cli/SKILL.md` plays the role of the Copilot `SKILL.md`: the same rule canon and tool mapping, with a table linking the sibling topic skills.

| Skill | Covers |
|-------|--------|
| `coc-extension-authoring` | Chain-of-Command patterns, wrapping rules, extension naming |
| `data-entity-scaffolding` | OData entities, staging tables, field mapping |
| `discovery-and-failure-recovery` | Discover before use; recover from `*_NOT_FOUND` / `BAD_INPUT`; which failures block |
| `event-handler-authoring` | Pre/post event subscribers, delegate pattern |
| `form-pattern-scaffolding` | 10 form patterns, datasource setup, controls |
| `label-translation` | Label file format, BOM, multi-language workflow |
| `model-dependency-and-coupling` | Layering, reference scanning, circular deps |
| `object-extension-authoring` | Table/form/EDT/enum extension conventions |
| `review-and-checkpoint-workflow` | PR review rules, BP check integration |
| `security-hierarchy-trace` | Role → duty → privilege → entry-point chain |
| `table-scaffolding` | TableGroup, indexes, relation, delete actions |
| `xpp-class-authoring` | Class hierarchy, CoC, access modifiers |
| `xpp-best-practice-rules` | CAR rule set cross-reference |
| `xpp-class-and-method-rules` | Method-level BP rules |
| `xpp-database-queries` | `select`/`while select`, `forUpdate`, TTS scope |
| `xpp-statement-and-type-rules` | Type system, container, enum usage |
| `business-events-authoring` | `BusinessEventsBase`, contract class, payload |
| `integration-patterns` | OData, custom services, Dual-write surface |
| `custom-service-authoring` | JSON/SOAP services |
| `sysoperation-batch-patterns` | SysOperation triplet, RunBase, migration scripts, retryable/async batch |
| `analytics-and-er` | Tiles/cues, KPIs, aggregate measurements, Electronic Reporting |
| `build-error-triage` | Compiler/BP/runtime message → the specific fix, via `explain-error` |
| `forms-and-navigation` | Form lifecycle extension points, menus and submenu nesting |
| `integration-dmf-dualwrite` | DMF, dual-write, virtual entities, uploaded-file readers |
| `inventory-and-warehouse` | InventTrans/InventDim/InventSum, on-hand, WHS work and waves |
| `number-sequence-patterns` | `NumberSeqApplicationModule`, form handler, runtime fetch |
| `performance-and-caching` | Set-based work, `CacheLookup`, explicit caches, parallel batch |
| `posting-and-financials` | Financial dimensions, voucher posting, currency, pricing |
| `runtime-frameworks` | Feature Management, SysExtension, telemetry, Global Address Book |
| `security-modeling` | Privilege/duty/role chain, XDS policies, configuration keys |
| `ssrs-report-authoring` | TmpTable → Contract → DP → Controller → AxReport, Print management |
| `testing-and-quality` | SysTestCase, ATL, and the offline validate/lint gates |
| `transactions-and-concurrency` | tts scoping, OCC retry, `UnitOfWork`, error handling |
| `workflow-authoring` | `AxWorkflowTemplate`, document class, approvals and tasks |
| `xpp-data-access-apis` | `Query`/`QueryRun`, SysDa, direct SQL |
| `xpp-runtime-types` | Collections, date/time zones, .NET interop, `Dict*`, macros |

---

## When to use built-in editor tools vs. `d365fo`

> Quick reference for developers and AI agents working in VS 2022 / VS Code.

| Scenario | Built-in editor / terminal tools | `d365fo` CLI |
|---|---|---|
| Read class structure (methods, signatures) | ❌ `get_file` on XML — unreliable schema | ✅ `d365fo get class <Name> --output json` |
| Read a method body (X++ source) | ❌ | ✅ `d365fo get method <Owner> <M>` (or `read class <Name> --method <M>`) |
| Inspect table fields / indexes / relations | ❌ `get_file` on AxTable XML — unreliable | ✅ `d365fo get table <Name> --output json` |
| Inspect several objects at once | ❌ | ✅ `d365fo get batch table:CustTable class:CustTableType --output json` |
| Search for a class / table / method | ❌ `code_search` / `file_search` — can't parse AOT XML schema, returns misleading snippets | ✅ `d365fo search class <query> --output json` |
| Check for existing CoC wrappers | ❌ | ✅ `d365fo find coc <Class>::<method> --output json` |
| Form pattern structure / requirements | ❌ | ✅ `d365fo form-pattern spec <Pattern> --output json` |
| Validate a form against its pattern | ❌ | ✅ `d365fo form-pattern validate <file> --output json` |
| Create a new AOT object (class, table, form…) | ❌ `create_file` — wrong location, wrong XML schema | ✅ `d365fo generate class/table/form … --install-to <Model>` |
| Modify existing AOT XML — method body edit | ❌ `replace_string_in_file` / `multi_replace_string_in_file` — text-editing AOT XML is never allowed, method bodies included | ✅ `d365fo modify method <kind> <Object> <Method> --body …` |
| Modify existing AOT XML — structural change (add field, enum value, property…) | ❌ `replace_string_in_file` — corrupts XML structure | ✅ `d365fo modify add-field\|add-enum-value\|property …`, `d365fo generate … --overwrite`, or VS AOT |
| Search for a label | ❌ | ✅ `d365fo labels search "<text>" --output json` |
| Resolve a label key | ❌ | ✅ `d365fo labels resolve @SYS12345 --lang en-us,cs` |
| Trace security (Role → Duty → Privilege) | ❌ | ✅ `d365fo security coverage <Role> --type Role --output json` |
| Run best-practice check | ❌ | ✅ `d365fo validate xpp <file>` (offline) or `d365fo bp check` (Windows VM, on user request) |
| Inspect model dependencies | ❌ | ✅ `d365fo models deps <Name> --output json` |
| Build / compile — check errors across workspace | ⚠️ `run_build` — on explicit user request only | ✅ `d365fo build` — **on explicit user request only** |
| Get compilation errors for a specific file (fast) | ✅ `get_errors` — per-file, no full build needed | ➖ not available |
| Navigate workspace structure (projects, file lists) | ✅ `get_projects_in_solution`, `get_files_in_project` | ➖ not needed |
| Read / edit non-AOT files (PS scripts, docs, JSON config) | ✅ `get_file`, `replace_string_in_file`, `multi_replace_string_in_file` | ➖ not needed |
| Git operations (commit, diff, branch) | ✅ `run_command_in_terminal` — `git …` | ➖ not needed |
| Refresh index after editing XML | ❌ | ✅ `d365fo index refresh --model <Model>` |
| Verify index health | ❌ | ✅ `d365fo doctor --output json` + `d365fo index status --output json` |

**One-line rule:** if the file ends in `.xml` and is an AOT object → always `d365fo`. Everything else (config, scripts, docs) → standard editor tools.

> ⛔ **When `d365fo` returns `ok: false`** — a failed read-only lookup (`METHOD_NOT_FOUND`, `*_NOT_FOUND`, `BAD_INPUT`) is a probe: read the method list / `schema` / `--help`, correct the call and continue. A configuration, validation, bridge or write failure blocks the affected operation: report `error.message` and `error.hint` to the user. Metadata read from open XML files does **not** substitute for the CLI. Never fall back to PowerShell / Python scripts to write AOT XML (spawned processes hang forever in VS 2022 — no interactive terminal), and never bypass a validation or write gate.

---

## Relevant source files

| Path | Purpose |
|------|---------|
| `src/D365FO.Core/Index/Schema.sql` | SQLite schema definition |
| `src/D365FO.Core/Index/MetadataRepository.cs` | All query and lint methods |
| `src/D365FO.Core/Extract/MetadataExtractor.cs` | AOT walkers + extraction-time flags |
| `src/D365FO.Core/Index/Models.cs` | DTOs for query results |
| `src/D365FO.Core/Scaffolding/` | Scaffolder classes |
| `src/D365FO.Cli/Program.cs` | Command registration |
| `src/D365FO.Cli/Commands/` | All CLI command implementations |
| `src/D365FO.Mcp/ToolCatalog.cs` | MCP tool descriptors |
| `src/D365FO.Mcp/ToolHandlers.cs` | MCP handler methods |
| `skills/_source/` | Skill source files (emitted to `skills/d365fo-cli/references/`, `skills/copilot/`, `skills/anthropic/`) |

---

## See also

- [SETUP.md](SETUP.md) — install, configure, connect an AI agent.
- [EXAMPLES.md](EXAMPLES.md) — one worked example per command.
- [ARCHITECTURE.md](ARCHITECTURE.md) — internals behind every feature above.
