<sub>[README](../README.md) › [Docs](README.md) › Migration from MCP</sub>

# 🔀 MCP Server vs CLI

Both tools share an **identical purpose** — give GitHub Copilot access to real D365FO metadata so it generates X++ code that compiles on the first attempt. They differ in protocol and deployment, but share the same data layer.

| | `d365fo-mcp-server` | `d365fo` CLI |
|---|---|---|
| Protocol | MCP tools (JSON-RPC over stdio / HTTP) | Shell commands |
| Implementation | TypeScript + Node.js | C# / .NET 10 |
| Data layer | SQLite index + C# Bridge | **Shared** — same index, schema v5 is a superset |
| Deployment | Local or Azure App Service (shared team instance) | Local, or `d365fo-cli-mcp --http` on Azure App Service (shared team instance) |
| Copilot integration | MCP tool calls | Shell tool |
| Token economy | Larger JSON envelopes | Smaller output — see [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md) |
| CLI-only commands | — | `review diff`, `build/sync/test/bp`, `schema`, batch operations, `read`, `models` |

---

## Which solution to use?

| Situation | Recommendation |
|---|---|
| GitHub Copilot Chat (VS / VS Code) — primary target | **CLI** (shell tool) — or both side by side |
| Team shares one instance without a local install | MCP on Azure App Service |
| Agent without a shell tool (Claude.ai web, ChatGPT web) | MCP |
| Want both — Copilot picks the cheaper one per task | Side by side (Path A below) |

### When to run both side by side

Run them side by side only when a single index must serve agents with **mixed shell-tool support** (e.g. Copilot in VS Code alongside Claude.ai web), or during a **migration grace period** before you confirm the CLI path covers everything.

Be aware of the cost: keeping MCP registered injects its full schema overhead (~13 600 tokens per turn — see [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md)) on **every** turn, including turns where only the CLI is called. The "Copilot picks the cheaper one" benefit applies per *call*, not per *turn*, so for a single agent with a working shell tool, prefer **CLI only (Path B)** — it is both cheaper and simpler.

---

## Migration

### Path A — side-by-side operation (mixed environments / migration)

The existing `.mcp.json` stays unchanged. The CLI is added alongside:

1. Install the CLI: `npm install -g d365fo-cli` — see [SETUP.md](SETUP.md).
2. Run `d365fo skills install <your-xpp-repo> --for copilot` to deploy the `d365fo-cli` Copilot skill.
3. Copilot automatically uses the shell tool for CLI commands and MCP for tool calls — both from the same index.

> **Heads-up — conflict with old MCP instruction files.** If you previously deployed `.github/copilot-instructions.md` from `d365fo-mcp-server`, remove it — the new `d365fo-cli` Copilot skill supersedes it. The skill format avoids the file collision: `.github/skills/d365fo-cli/` coexists with any other skills without clobbering.

### Path B — CLI only

1. Steps 1–2 from Path A.
2. Remove the `d365fo-*` entries from `.mcp.json`.

### Path C — MCP only

Leave `d365fo-mcp-server` unchanged. The `D365FO.Mcp` adapter in this repository reads from the same SQLite index via JSON-RPC 2.0 stdio.

---

## Index compatibility

The CLI schema (`src/D365FO.Core/Index/Schema.sql`, `PRAGMA user_version = 5`) is a superset of the MCP server. Point an existing database at it:

```sh
export D365FO_INDEX_DB=/path/to/existing/d365fo.sqlite
d365fo index status
```

`EnsureSchema` migrates the schema forward automatically on first connection. Re-extract is idempotent per model.

---

## HTTP transport & shared deployment (Azure App Service)

`d365fo-cli-mcp` defaults to stdio (one process per developer, spawned by the MCP
client). For a team that wants to share one hosted instance instead — the
scenario upstream `d365fo-mcp-server` addresses with its Azure App Service
deployment — pass `--http` to serve the same tool surface over HTTP instead:

```sh
d365fo-cli-mcp --http --port 8080
# or: MCP_HTTP_PORT=8080 d365fo-cli-mcp --http
```

This mirrors upstream's actual shipped auth/deployment model for shared
instances — a single `X-Api-Key` header checked against an `API_KEY`
environment variable, plus a server-mode split — **not** Entra ID / OAuth.
(GitHub issue #114 originally proposed Entra ID; API-key auth was chosen
instead for parity with the proven upstream design and to avoid the added
operational cost of an app registration for what is, in practice, a
single-team shared secret.)

| Endpoint | Auth | Purpose |
|---|---|---|
| `POST /mcp` | `X-Api-Key` header (if `API_KEY` is set) | One JSON-RPC request per call — same semantics as stdio, same tool routing, same `MCP_SERVER_MODE` gate. Not a session/SSE transport: no `Mcp-Session-Id`, no reconnect stream. |
| `GET /health` | None | Liveness probe: `{"status":"ok","mode":"<resolved mode>","indexReachable":true\|false}`. |

Environment variables:

| Variable | Values | Effect |
|---|---|---|
| `API_KEY` | any string | Required value of the `X-Api-Key` header on `/mcp`. **Unset = no auth** — a startup warning is logged; don't run unset outside localhost. |
| `MCP_SERVER_MODE` | `full` (default) \| `read-only` \| `write-only` | Gates which tools are advertised in `tools/list` and callable via `tools/call`. A disallowed call fails with error code `MODE_NOT_ALLOWED`, both on `tools/list` (the tool is omitted) and `tools/call` (the gate re-checks at call time, so a stale client-side tool list can never bypass it). |
| `MCP_HTTP_PORT` | port number | Listen port when `--port` isn't passed (default `3000`). |

### The read-only / write-only split (upstream's `LOCAL_TOOLS` pattern)

`read-only` excludes, and `write-only` exposes *only*, the tools that need the
local D365FO package tree on disk:

- `generate_object`, `labels` — write AOT XML / label files to local disk.
- `get_workspace_info`, `get_method` — report this process's path configuration,
  and read raw X++ off disk at the indexed `SourcePath`.
- `modify_method`, `modify_object`, `undo_last_modification` — round-trip through
  the local `D365FO.Bridge` process, which loads `IMetadataProvider` over the
  on-disk package tree.
- `journal_list` — reads `<index-dir>/journal/`, which is only populated on the
  instance that did the writing.

Every other tool (search, `get_object_info`, `analyze`, `models`, …) is
read-only-safe because it only touches the SQLite index.

The invariant is that **no tool that writes is reachable in `read-only` mode** —
a test asserts it over the catalog's own write-tool set, so adding a write tool
without classifying it fails the build rather than shipping in a shared
deployment.

This lets a team run the deployment upstream documents:

- **Shared read-only instance** (`MCP_SERVER_MODE=read-only`) — hosted on Azure
  App Service, no D365FO packages on the box, just the SQLite index (e.g. from
  Blob Storage). Safe for the whole team to point their MCP client at for
  search/read/analysis.
- **Local write-only companion** (`MCP_SERVER_MODE=write-only`) — each
  developer runs this locally (stdio or `--http` on localhost) where the real
  package tree lives. It carries the whole write→inspect→undo loop: scaffolding,
  label edits, live object modification, `journal_list`, and
  `undo_last_modification`.

`full` (the default) is a single process exposing every tool — the right
choice for local single-machine use, same as before this existed.

### Pointing an editor at a deployed server

Once a server is reachable, `d365fo connect` writes the MCP client entry for
you instead of leaving you to hand-edit JSON:

```sh
d365fo connect https://d365fo-cli-mcp.example.com                  # → .mcp.json (Claude Code)
d365fo connect https://d365fo-cli-mcp.example.com --editor vscode  # → .vscode/mcp.json
d365fo connect http://localhost:3000 --name d365fo-local --api-key "$API_KEY"
```

It probes `GET /health` first, so a typo in the URL is reported as
`SERVER_UNREACHABLE` rather than silently producing a config that yields no
tools; `--force` writes anyway (useful against a cold-starting instance) and
`--no-probe` skips the check. The server's resolved `MCP_SERVER_MODE` comes
back in the result, with a warning when it is not `full` — so connecting to a
read-only instance and then wondering where `generate_object` went is a
one-line answer instead of a debugging session.

The named entry is **merged** into the file: every other MCP server and
top-level key is preserved, JSONC comments and trailing commas are tolerated,
and a config that cannot be parsed is refused rather than overwritten. An
entry of the same name is only replaced with `--force`; use `--name` to keep a
prod and a local entry side by side. `--api-key` is written in plain text, so
the command warns when the file may be committed.

---

## The CLI's own MCP tool surface (unified)

This repository also ships `d365fo-cli-mcp`, a JSON-RPC 2.0 adapter over the same
index. Its tool surface was **consolidated to mirror the upstream server**:
~70 per-type tools collapsed into **20 discriminator-based** tools (a single
tool dispatches on a `type` / `objectType` / `mode` / `action` / `domain` /
`include` field). Fewer tools for the agent to choose from, identical coverage.
This tracks the upstream `d365fo-mcp-server`, which itself consolidated 34 → 26
tools — folding the per-mechanism extension/handler readers into one
`extension_info`, merging the generate scaffolders into `generate_object`, and
renaming `form_pattern` → `object_patterns`.

| Unified tool | Discriminator | Replaces |
|---|---|---|
| `search` | `type`, `queries[]` (batch) | all per-type `search_*`, `search_any`, `batch_search`, `find_usages` |
| `get_object_info` | `objectType` (+ `relations`/`methods`/`indexes`/`deleteActions` for tables) | all `get_*_details`, `get_form/query/view/...`, `get_table_*` |
| `get_method` | `include` (signature/source/both) | reads X++ source (was CLI `read` only) |
| `labels` | `action` (search/fts/info/resolve/create/rename/delete); `create` also accepts a bulk `labels:[{key,value}, …]` array with shared top-level fields | `search_labels(_fts)`, `get_label`, `resolve_label`, `create/rename/delete_label` |
| `security_info` | `mode` (artifact/coverage/any) | `get_security_role/duty/privilege`, `get_security_coverage_for_object` |
| `object_patterns` | `domain` (form) + `action` (spec/validate) | `get_form_pattern_spec`, `validate_form_pattern`, `form_pattern` |
| `generate_object` | `objectType` — table/class/coc/form (writes to disk) **and** edt/enum/query/sysoperation/business-event/runbase/security-policy (XML only) | `generate_table/class/coc/form` + the XML-only scaffolders (was two tools `generate` + `generate_xml`) |
| `extension_info` | `mode` (coc/events/table-merge/points/strategy) | `find_coc_extensions`, `find_event_handlers`, `find_extensions`, `get_table_extension_info`, `analyze_extension_points` (5 tools → 1) |
| `analyze` | `mode` (integration/impact/report) | `analyze_integration`, `analyze_impact`, `report_integrations` |
| `models` | `action` (list/deps/coupling) | `list_models`, `get_model_dependencies`, `models_coupling` |
| `prepare` | `mode` (change/create/test) | single-round context aggregator + grounding token (was CLI-only) |
| `find_references` | — | reverse references via regex scan of indexed X++ source (was CLI-only) |
| `validate_object_naming`, `get_workspace_info`, `suggest_edt`, `batch_get_info`, `lint`, `stats`, `index_status`, `index_history` | — | kept (parity names) |

This adapter exposes **23 unified MCP tools**, including `modify_method` (structured
method-body replace via D365FO.Bridge — the `d365fo_file(action=modify)` counterpart) and
`undo_last_modification` / `journal_list` (issue #113 — full parity with upstream's undo,
backed by the modification journal described below). The upstream `d365fo-mcp-server`
sits at 26 — it additionally ships `get_knowledge`, `analyze_code`, `d365fo_file`
(`action=create`, covered here by `generate_object`), `validate_code`,
`verify_d365fo_project` and the SDLC/build tools, which here are CLI-only or covered by
Skills.

Run `d365fo schema --full` for the machine-readable command/tool manifest; every
CLI command's `mcpTool` field names the unified MCP tool it maps to.

---

## Command mapping

Map of the upstream `d365fo-mcp-server`'s **consolidated** tool surface onto CLI
commands. Both surfaces use the same discriminator-based naming.

### Discovery & read

| MCP tool | CLI command |
|---|---|
| `search` (default) | `d365fo search any <q>` (or just `d365fo search <q>`) |
| `search` (`queries[]`) | `d365fo search batch <q1> <q2> …` |
| `batch_get_info` | `d365fo get batch table:CustTable class:X …` (max 10) |
| `extension_info` (`mode=points`) | `d365fo find extensions <Target>` |
| `labels` (`action=search`) | `d365fo labels search <q> --lang en-us,cs` |
| `get_object_info` (`objectType=class\|table\|edt\|enum\|form\|query\|view\|report\|entity\|menu-item`) | `d365fo get <kind> <name>` or `d365fo get object <kind> <name>` |
| `extension_info` (`mode=table-merge`) | `d365fo find extensions <Table> --kind Table` |
| `get_method` (`include=signature`) | `d365fo get class <Name>` (signatures included) |
| `get_method` (`include=source`) | `d365fo read class <Name> --method <M>` |
| `labels` (`action=info\|resolve`) | `d365fo labels info` / `d365fo labels resolve @SYS12345` |
| `security_info` (`mode=artifact`) | `d365fo security role\|duty\|privilege <Name>` |
| `security_info` (`mode=coverage`) | `d365fo security coverage <obj> --type <kind>` |
| `security_info` (`mode=any`) | `d365fo security <name>` (same as `security any <name>`) |
| `extension_info` (`mode=coc`) | `d365fo find coc <Class>[::<method>]` |
| `extension_info` (`mode=events`) | `d365fo find event-handlers <Target>` |
| `find_references` / `resolve_references` | `d365fo find references <Name>` / `d365fo validate references --file <F>` |
| `get_workspace_info` | `d365fo doctor` + `d365fo index status` (incl. stale-index detection) |

### Grounded generation & gates

| MCP tool | CLI command |
|---|---|
| `prepare` (`mode=change`) | `d365fo prepare change <Object> --method <M> --goal "…"` → grounding token |
| `prepare` (`mode=create`) | `d365fo prepare create <Name> --type <T> --goal "…"` → grounding token |
| `prepare` (`mode=test`) | `d365fo prepare test <Class> --goal "…"` → SysTest context + grounding token |
| `validate_xpp` | `d365fo validate xpp [FILE]` (offline BP rules, data-driven property stats) |
| `validate_object_naming` | `d365fo validate name <KIND> <NAME>` |
| `object_patterns` (`domain=form, action=validate`) | `d365fo form-pattern validate [FILE]` (FP001–FP011) |
| `object_patterns` (`domain=form, action=analyze`) | `d365fo form-pattern analyze [--pattern\|--table\|--similar-to]` |
| `object_patterns` (`domain=form, action=spec`) | `d365fo form-pattern spec [NAME]` |
| `generate_object` (`objectType=table`, patterns) | `d365fo generate table --pattern <P>` (P1 patterns built in) |
| `extension_info` (`mode=strategy`) / `recommend_extension_strategy` | `d365fo suggest extension <Target>` |
| `suggest_edt` | `d365fo suggest edt <FieldName>` |
| `analyze` (`mode=…`) | `d365fo analyze completeness\|integration\|impact` |

### Writes

| MCP tool | CLI command |
|---|---|
| `d365fo_file` (`action=create`) / `generate_object` | `d365fo generate <kind> … --install-to <Model>` |
| `generate_object` (`objectType=table`) | `d365fo generate table <Name> --pattern <P> --field …` |
| `generate_object` (`objectType=form`) | `d365fo generate form <Name> --pattern <P>` (pattern-gated write) |
| `generate_object` (XML-only `objectType=…`) | `d365fo generate edt\|enum\|query\|sysoperation\|business-event\|runbase\|security-policy` (XML only) |
| `d365fo_file` (`action=modify`) / `modify_method` | `d365fo modify method <kind> <Object> <Method> --body "…"` (statements between the outer braces, signature kept) or `--source "…"` (the whole method) (structured `XDocument` replace via D365FO.Bridge/`IMetadataProvider` — never CDATA string surgery; reference/BP validation always blocks on error-severity findings) |
| `undo_last_modification` | `d365fo undo [--steps N] [--dry-run]` — reverts the last N modification-journal entries (see below) |
| `labels` (`action=create\|rename\|delete`) | `d365fo labels create\|rename\|delete` (multi-language via `--lang`) |
| `review_workspace_changes` | `d365fo review diff` |
| `update_symbol_index` | `d365fo index refresh [--model <M>]` |

#### Modification journal (issue #113)

Every write path — `generate <kind> [--out\|--install-to]`, `labels create\|rename\|delete`,
and `delete` — appends an entry to a journal stored at `<index-dir>/journal/` (next to the
SQLite index; `d365fo journal list --output json` inspects it, size-capped with FIFO
pruning). Each entry records the timestamp, command, object identity, operation
(create/update/delete), and either the exact pre-image (update/delete) or a tombstone
(create) — plus a `.rnrproj` project-file delta when the model has one with an explicit item
list (most headless/VM installs don't; D365FO's build/sync tooling discovers objects by
directory convention regardless).

`d365fo undo [--steps N] [--dry-run]` replays the last N entries **in reverse, through the
same write path that produced them** — on-disk file I/O, or the bridge's live
`IMetadataProvider` when `D365FO_BRIDGE_ENABLED=1` was used for the original write — so undo
behaves identically whether or not the bridge is enabled:
- **create → undo** removes the file (and its `.rnrproj` entry, if one was added).
- **update → undo** restores the exact pre-image bytes.
- **delete → undo** (via `d365fo delete`) recreates the file from its pre-image.

`--dry-run` previews what would be reverted without changing anything — use this before an
agent commits to an undo. `undo` stops at the first failure so older entries are never
skipped silently. The MCP adapter exposes the same engine as `undo_last_modification`
(`steps`, `dryRun`) and `journal_list` (`limit`).

### Ops (Windows VM)

| MCP tool | CLI command |
|---|---|
| `build_d365fo_project` / `verify_d365fo_project` | `d365fo build` (structured `xppcDiagnostics`) |
| `trigger_db_sync` | `d365fo sync` |
| `run_bp_check` | `d365fo bp check` (offline subset: `d365fo validate xpp`) |
| `run_systest_class` | `d365fo test run --test <CLASS or CLASS.method>` |

### Knowledge tools → Skills

| MCP tool | CLI equivalent |
|---|---|
| `get_knowledge` (`kind=knowledge`) | 19 lazy-loaded Skills (`skills/anthropic/`, `skills/copilot/`) — X++ rule canon loaded only when relevant |
| `get_knowledge` (`kind=error`) | `xpp-best-practice-rules` skill + `d365fo validate xpp` diagnostics with `fix` hints |
| `analyze_code` (`mode=api-usage\|patterns`) | `xpp-database-queries`, `xpp-class-authoring`, … skills + `d365fo find references` |
| `analyze_code` (`mode=implementations`) / `code_completion` | covered by the host agent grounded via `prepare change` + `read class` |

### CLI-only commands (no MCP equivalent)

> "No MCP equivalent" here means **upstream** `d365fo-mcp-server` has no such tool. This
> repository's own `d365fo-cli-mcp` adapter reaches most of them — `analyze`, `models`, `lint`,
> `stats` and `search(type=batch-jobs)` are all published — and which commands it does *not*
> reach is no longer a matter of reading two tables and hoping: `CliMcpParityTests` derives the
> mapping from the registration tree and the tool catalog and fails the build when the published
> manifest disagrees with either. See [CAPABILITIES.md](CAPABILITIES.md#keeping-the-two-surfaces-the-same).

| Command | Purpose |
|---|---|
| `d365fo schema [--full]` / `d365fo agent-prompt` | Agent manifest / system prompt for any harness |
| `d365fo analyze integration\|impact`, `report-integrations` | OData/DMF readiness, change-impact, integration surface report |
| `d365fo models coupling` | Fan-in/fan-out/instability/cycles over model dependencies |
| `d365fo index export\|import\|optimize\|history` | Index snapshots for CI caching, VACUUM, extraction telemetry |
| `d365fo daemon start\|status\|stop\|warmup` | Warm-cache IPC server with AOT file watcher |
| `d365fo lint`, `d365fo stats`, `d365fo find batch-jobs` | Index-wide BP gate, aggregate counters, batch-job inventory |
| `d365fo completion` | Shell tab-completion (bash, zsh, powershell) |

---

## See also

- [SETUP.md](SETUP.md) — CLI installation and configuration.
- [EXAMPLES.md](EXAMPLES.md) — one example per command.
- [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md) — why the CLI saves tokens compared to MCP.
- [ARCHITECTURE.md](ARCHITECTURE.md) — relationship between the CLI, MCP adapter, and Core layer.
