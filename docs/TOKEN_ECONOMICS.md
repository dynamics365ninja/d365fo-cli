<sub>[README](../README.md) › [Docs](README.md) › Token economics</sub>

# 📊 Token Economics

> **TL;DR** — measured on this repository, not estimated: the bundled MCP adapter puts
> **57 900 characters** of tool schemas into the agent's context **every turn** (32 tools). The CLI's
> one-skill layout puts **600**. Everything else — the command manifest, a knowledge topic — is
> pulled only when the agent asks for it.

Re-measure any time with:

```sh
python scripts/measure-context-cost.py          # table
python scripts/measure-context-cost.py --json   # the same numbers as JSON
```

Every figure below comes from that script, which reads the adapter's own `tools/list` and the
repository's skill files. **Characters are measured; tokens are not.** The exact token count
depends on the model's tokenizer, which this repository has no honest way to measure — where a
token figure appears it is `chars ÷ 3.6` (a reasonable rate for schema-shaped JSON) and is marked
approximate. The ratios, which are what the decision turns on, do not depend on the divisor.

---

## What each integration costs

| | Chars | ≈ tokens | Paid |
|---|---:|---:|---|
| **MCP tool schemas** (32 tools) | 57 900 | ~16 100 | **every turn** |
| MCP server instructions (`--legacy` and `--http`: full rule canon) | 10 883 | ~3 000 | once per session |
| MCP server instructions (default SDK stdio: routing only, rules via `get_knowledge`) | 1 260 | ~350 | once per session |
| **CLI skill, one-skill layout** | 600 | ~170 | **every turn** |
| CLI skills, per-topic layout (45 skills) | 16 482 | ~4 600 | **every turn** |
| `d365fo schema` (41 agent-first commands) | 11 334 | ~3 100 | when the agent asks |
| `d365fo schema --full` (282 commands) | 83 892 | ~23 300 | when the agent asks |
| One knowledge topic (median of 44) | 8 779 | ~2 400 | when the topic comes up |

The shell tool itself is the host's, not this repository's: its description is whatever the agent
platform ships, and it is there whether or not `d365fo` is installed. What the CLI adds on top of
it is the skill row above.

Two layouts, two very different standing costs. `skills/d365fo-cli/` is **one** skill whose
`SKILL.md` names 44 reference topics and pages each in on demand — 600 characters standing.
`skills/anthropic/` is **45** skills (44 topics and the router), each with its own trigger description, all of them listed to
the model every turn — 16 482 characters standing. Both are emitted from the same
`skills/_source/` topics; pick by whether the host supports lazy references.

---

## Where the tokens go

```mermaid
flowchart LR
    subgraph MCP["MCP adapter — 57 900 chars / turn"]
        direction TB
        M1["32 tool schemas<br/>injected every turn<br/>largest: generate_object, 7 088"]
        M2["+ 10 883 chars of<br/>server instructions,<br/>once per session"]
    end
    subgraph CLI["d365fo + one skill — 600 chars / turn"]
        direction TB
        C1["1 skill: name + description<br/>600 chars"]
        C2["44 topics, paged in<br/>only when relevant<br/>~8 779 chars each"]
        C3["schema pulled on demand<br/>11 334 chars"]
    end
    MCP -.->|same SQLite index, same handlers| CLI
```

There is no "load on demand" for MCP tool definitions: a host injects the full `tools/list` schema
set into the model's context on every request, which is why the per-turn figure is the whole
57 900 characters and not an average of what the turn used. The CLI's cost is the skill's trigger
line; the agent runs `d365fo schema` (or `--help`) when it needs the surface, and reads a topic
when the topic is actually on the table.

---

## Over a session

Ten turns, one schema pull and two knowledge topics — a realistic shape for "add a field to a
standard table and wire it into a form":

| | Chars in context | ≈ tokens |
|---|---:|---:|
| MCP adapter | 579 000 + 10 883 | ~163 900 |
| CLI, one-skill layout | 6 000 + 11 334 + 17 558 | ~9 700 |
| CLI, per-topic layout | 164 820 + 11 334 | ~48 900 |

| Turns | MCP | CLI (one skill) | Saving |
|---:|---:|---:|---:|
| 5 | 300 383 | 31 892 | **89 %** |
| 10 | 589 883 | 34 892 | **94 %** |
| 15 | 879 383 | 37 892 | **96 %** |
| 20 | 1 168 883 | 40 892 | **97 %** |

The saving grows with session length because the MCP cost is per turn and the CLI's on-demand
pulls are per session. It is a floor, not a ceiling: it counts only what is injected, and not the
discovery round-trips that one-call aggregators (`prepare change`, `get batch`, `search batch`)
remove from the transcript entirely.

---

## What this replaced

The previous version of this document estimated **~1 800 tokens/turn** for the MCP surface and
described the adapter as exposing **20 tools**. Measured, the adapter exposes **32** and its
schemas are **~16 100 tokens/turn** — almost nine times the estimate. The estimate was not unreasonable
when it was written (it was reasoning about upstream's consolidation ratio rather than about this
adapter), which is precisely the argument for measuring: a number nobody can re-derive drifts
without anybody noticing, and the direction of the drift is not predictable.

The correction does not change the recommendation. It makes the gap larger.

---

## Narrowing the MCP tool list

`MCP_TOOLSETS` (or `d365fo-cli-mcp --toolsets`) advertises only some tool groups. The per-turn schema
shrinks with it:

| `MCP_TOOLSETS` | Tools | Schema chars | ≈ tokens |
|---|---:|---:|---:|
| `all` (default) | 32 | 57 900 | ~16 100 |
| `read,knowledge,check` | 19 | 31 216 | ~8 700 |
| `read,knowledge` | 15 | 21 718 | ~6 000 |
| `author` | 8 | 19 975 | ~5 500 |
| `read` | 10 | 15 468 | ~4 300 |

`MCP_TOOLSETS=read python scripts/measure-context-cost.py` reproduces a row. A selection that
includes `generate_object` or `modify_object` also gets `get_knowledge` (hence 8 tools for
`author`), because that is where their per-kind parameters are.

## Per-kind detail on demand

`generate_object` serves 47 object types and `modify_object` 51 actions through one flat schema
each. Their descriptions used to carry every type's and every action's options, value formats and
caveats, 12 427 characters paid on every turn. They now name every objectType and action and say
where the rest is: `get_knowledge(kind=tool, topic=generate_object, section=<objectType>)` returns
that type's parameters plus the rules every write shares, at a few hundred characters per call.
Measured on the same build, that took the full `tools/list` from 58 727 to 48 721 characters. Types, actions and options added since
brought it to 57 900. The groups are
listed in [MCP_CONFIG.md](MCP_CONFIG.md#toolsets).

---

## When the CLI does **not** save

| Situation | Recommended |
|---|---|
| AI host without a shell tool (Claude.ai web, ChatGPT web) | MCP — the bundled `d365fo-cli-mcp` adapter speaks JSON-RPC over the same index |
| A single lookup per session | Either — a warm MCP connection has no per-turn startup cost, and one turn pays the schema once |
| The agent needs generated XML back in context | Neither helps: `d365fo generate` always writes to `--out` and returns a JSON summary |

> **Running both side by side?** Registering the MCP server pays the full per-turn schema cost on
> *every* turn, including the ones that only run the CLI — per-call savings cannot offset a
> per-turn cost. Worth it only for mixed shell-tool environments or a migration grace period. See
> [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md#when-to-run-both-side-by-side).

---

## Reproducing the measurement

```sh
dotnet build src/D365FO.Cli src/D365FO.Mcp -c Release
python scripts/measure-context-cost.py
```

The script asks the adapter for its tool list over the `--legacy` stdio dispatcher (the same
`ToolCatalog` the SDK transport serves), minifies it, and counts. It reads the skill frontmatter
for the standing cost and calls `d365fo schema` for the on-demand figures. Numbers here were taken
on 2026-12-25 (0.7.0); they move whenever a tool or a command is added, which is the point.

---

## Sources

- Anthropic — [Equipping agents for the real world with Agent Skills](https://www.anthropic.com/engineering/equipping-agents-for-the-real-world-with-agent-skills), October 2025.
- Simon Willison — [Claude Skills are awesome, maybe a bigger deal than MCP](https://simonwillison.net/2025/Oct/16/claude-skills/), October 2025.
- seangalliher — [D365-erp-cli, "Why CLI over MCP?"](https://github.com/seangalliher/D365-erp-cli#why-cli-over-mcp).

---

## See also

- [MCP_TOOLS.md](MCP_TOOLS.md) — the 32 tools, and the commands behind each.
- [EXAMPLES.md](EXAMPLES.md#agent-integration) — wiring Skills and the CLI into each AI agent.
- [ARCHITECTURE.md](ARCHITECTURE.md) — the Metadata Bridge and where `d365fo-cli-mcp` plugs in.
- [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md) — decision tree for MCP users.
