---
id: model-dependency-and-coupling
description: Inspect indexed D365FO models, their declared dependencies, and architectural coupling metrics (fan-in, fan-out, instability, cycles). Use when the user asks "what models depend on X", "is there a cycle", "what's the layer of model Y", or "show coupling".
covers: Model reference chains, ISV/customer boundary rules
applyTo:
  - "**/Descriptor/*.xml"
  - "**/AxModel/**"
appliesWhen: User intent mentions model dependencies, layer (sys/syp/isv/var/cus/usr, incl. patch layers), coupling, fan-in / fan-out / instability metrics, or "which model contains object X".
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Models, dependencies, coupling

> The CLI's `models` group reads the `Descriptor/*.xml` files indexed during
> `d365fo index extract` — no live AOT round-trip needed. All commands return
> JSON envelopes; pair with `jq` for narrow projections.

## Inspect models

```sh
# List indexed models with publisher / layer / customisation flag
d365fo models list --output json

# Direct + transitive dependencies
d365fo models deps FleetManagement --output json
```

`models list` output shape: `{count, items: [{modelId, name, publisher,
layer, isCustom}]}` (`publisher`/`layer` are frequently absent — omitted
when the Descriptor XML didn't populate them). `models deps` output shape:
`{model: {modelId, name, publisher, layer, isCustom}, dependsOn: string[],
dependedBy: string[]}`.

## Coupling metrics

```sh
d365fo models coupling --output json
d365fo models coupling --output json | jq '.data.cycles'
```

Output highlights:

| Metric | Meaning | Action threshold |
|---|---|---|
| `fanIn`         | How many models depend on **this** one | Stable foundations should have high fan-in. |
| `fanOut`        | How many models **this** one depends on | High fan-out → refactor candidate. |
| `instability`   | `fanOut / (fanIn + fanOut)` ∈ [0, 1] | Stable=0; volatile=1. Domain models near 0; edge integrations near 1. |
| `cycles[]`      | Strongly-connected component groups | Any non-empty entry is a hard error. |

## Unused classes and methods

```sh
d365fo analyze unused --model ContosoExt --output json
```

Lists the classes and methods of a model that nothing names in the model or in the indexed models
that depend on it, `high` confidence first (`--include-low` adds the ones reflection may reach).
Report only: check each candidate, and read the warnings, which say when the searched code is short
(a standard model, a model nothing depends on, more than 25 dependents).

## When to invoke

- Before introducing a new dependency: check `models list`/`models deps` for
  the target's layer — a model can only *depend on* strictly lower-or-equal
  layers (e.g. an `isv`-layer model must not depend on a `var`-, `cus`- or
  `usr`-layer one).
- During architectural review: `cycles[]` must be empty; fan-out outliers
  flag candidates for splitting.
- When CoC / extensions don't take effect: `models deps` reveals if your
  model actually references the host model.

## Hard rules

- Layer ordering (lowest → highest): `sys → syp → gls → glp → fpk → fpp →
  sln → slp → isv → isp → var → vap → cus → cup → usr → usp` (each
  `Descriptor/*.xml` stores the numeric layer id 0-15 in that same order,
  e.g. `<Layer>8</Layer>` = `isv`, `<Layer>12</Layer>` = `cus`). Each layer
  can only consume (depend on) *lower or equal* layers — an `isv`-layer
  model cannot depend on a `var`-, `cus`- or `usr`-layer model, but a
  `cus`-layer model *can* depend on an `isv`-layer one (that's the normal
  "customize on top of an installed ISV solution" pattern). In practice
  most customer extension work happens in `usr` (the highest layer)
  precisely so it can reference everything below it.
- Never introduce a cycle — even a 2-node cycle blocks compilation.
- After modifying any `Descriptor/*.xml`, run `d365fo index refresh` so
  subsequent `models deps` / `models coupling` reflects reality.
