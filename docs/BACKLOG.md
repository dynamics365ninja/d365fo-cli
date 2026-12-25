<sub>[README](../README.md) › [Docs](README.md) › Backlog</sub>

# 🗒️ Backlog

What is known to be missing, written down so it is a decision rather than a surprise. Anything
here is either measured by a gate in this repository or was found by running the tool against a
live installation.

Last reviewed: 2026-12-12.

---

## Every AOT family has a generator

`d365fo eval coverage` scores every family and every `generate` subcommand on **K ∧ E ∧ T** —
taught by the knowledge corpus, proven by an eval case, built by a command. **84 of 84** leaves
are complete (42 families, 42 capabilities). The ten families this section used to list as
having no generator now each have one, an eval case and a compiled golden:

| Family | Built by |
|---|---|
| `AxConfigurationKey` | `generate configuration-key` |
| `AxWorkflowCategory` | `generate workflow-category` |
| `AxMenu` | `generate menu` (and `generate extension Menu` for a menu another model owns) |
| `AxTile` | `generate tile` |
| `AxSkill` | `generate skill` (writes `SKILL.md` and resources beside the element) |
| `AxFormPart` | `generate form-part` |
| `AxResource` | `generate resource` (`--source` copies the payload file into the model) |
| `AxLabelFile` | `generate label-file` |
| `AxMapExtension` | `generate extension Map` |
| `AxAggregateDataEntity` | `generate aggregate-entity` |
| `AxCompositeDataEntityView` | `generate composite-entity` |

Each is reachable over MCP through `generate_object` with the same `objectType` (the parity table
is in [MCP_TOOLS.md](MCP_TOOLS.md)). Nothing on the surface side of the coverage report is open.
A family that joins the table later without a generator shows up here again.

---

## L4: no runtime dimension in the eval loop

The eval corpus scores four dimensions and can prove three: the artefact validates, its references
resolve, and it **compiles** (`eval verify-build`: the committed record has 71 of 71 goldens clean
against the real `xppc`). The corpus now holds 72 goldens. `L1-privilege-data-entity-method` was
added after that record was captured and has not been through the compiler yet. Nothing runs any
of them.

`oracle runtime` is the groundwork — it says whether `SysTestConsole` is configured and whether it
can tell a passing test from a failing one — and `test run` now finds and drives the runner on a
OneBox. But the eval loop does not call either, so a case's golden is still never executed. Until it
is, "correct" in this repository means "compiles and matches a reviewed golden", which is not the
same as "does what it should at runtime". `EvalScoreCard.RuntimeFailures` exists and is always
zero for the honest reason: nothing has run.

---

## Known limits worth stating

**The index is a mirror.** Everything read out of it is as current as the last `index extract` /
`index refresh` / `index sync`. `get method` and the `analyze` modes read X++ from the
`SourcePath` the index remembers; an external edit that was not synced is answered confidently
with yesterday's file. The MCP server narrows this for custom models: a read re-syncs a custom
model whose folder changed (read-through freshness, at most once per 10 s). Standard models, and
one-shot CLI reads without `D365FO_READ_FRESHNESS_CLI=1`, still answer from the last sync.

**The bridge needs Windows and the metadata assemblies.** `modify`, `generate --install-to` and
`find refs --xref` are the commands that cannot be offline, and they say so rather than degrading.

**`prepare change` resolves one object.** Where a name is a table *and* a form — `CustTable` is —
it picks one and reports which in `objectType`. Pass `--type` when you know.

**Warnings are not the bar.** The last full `oracle sweep` recorded in the changelog reported zero
errors and 41 473 warnings across an installation. Rules added since (BP007, XML015) have not been
through a full sweep yet, so treat the count as that run's, not today's. The warnings are style rules that shipped code legitimately breaks; nobody should
read that number as 41 473 problems, and nothing gates on it.

---

## Not planned

| | Why |
|---|---|
| Entra ID / OAuth for the HTTP transport | An API key matches the deployment this is for — one shared team instance — and an app registration is real operational cost for a shared secret. See [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md#http-transport--shared-deployment-azure-app-service). |
| A general member-order lint rule | The reader is forward-only, so a late member is dropped, in shipped files too: 38 shipped tables and 38 shipped forms lose a value this way. A rule for every member would flag Microsoft's own files. XML015 covers the one member proven dropped that no shipped file writes late (`AxTable` `OperationalDomain`). The rest is left to `validate metadata`. The reasoning is recorded on `ContractShapeRules` and `ContractOrderCanonicalizer`. |
| A generics rule in the C#-ism validator | ApplicationSuite ships `private List<str> …;`. A rule here would flag compiling platform code. |
| Session/SSE MCP transport | `POST /mcp` is one JSON-RPC request per call, which is what the clients this targets use. |

---

## Where the numbers come from

```sh
d365fo eval coverage             # the 84 leaves and their K/E/T status
d365fo eval verify-build         # do the goldens compile
d365fo oracle sweep              # errors and warnings on a whole installation
python scripts/measure-context-cost.py
```

Nothing in this document is an estimate. If a line here cannot be reproduced by one of those, it
does not belong.
