---
id: review-and-checkpoint-workflow
description: Use Git as the review layer for AI-driven D365FO edits, `d365fo review diff` for a shallow BP-style probe over changed AxTable/AxClass XML, and `d365fo review branch --base <rev>` for one ready / not-ready verdict on a whole branch (privileges, role coverage, label translations, project membership, lint). Invoke whenever the user is about to start a non-trivial change, before "accepting" AI edits, before a PR, or asks whether a branch is complete.
covers: Git checkpoint, `d365fo review diff`, `d365fo review branch`, accept/reject workflow
applyTo:
  - "**/AxClass/**"
  - "**/AxTable/**"
  - "**/AxForm/**"
  - "**/*.xpp"
  - "**/*.xml"
appliesWhen: User intent mentions reviewing changes, accepting / rejecting AI edits, "what changed", "is the branch done / ready for a PR", AOT diff, structural diff, or VS 2022's missing accept/undo UI.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Git-checkpoint review workflow

> Visual Studio 2022 has no inline accept/reject UI for AI edits. Use Git as
> the review layer; pair with `d365fo review diff` for a quick heuristic
> probe on top of the raw byte diff.

## 1. Before starting any non-trivial task

```sh
# Either: clean tree + a fresh branch
git switch -c d365fo/<short-task>

# Or: at minimum, a checkpoint commit on the current branch
git commit -am "checkpoint before <task>"
```

Do NOT create branches autonomously without telling the user — propose,
wait, then execute.

## 2. During the task

Every `d365fo generate … --overwrite` journals the previous version, so
`d365fo undo` restores it if Git history isn't enough. No `.bak` is left in
the model folder (only when the journal cannot be written, and then the
result names it).

After each scaffold or edit, run a quick `git diff` to confirm the change is
contained.

For AOT XML, the diff must be additive or narrowly targeted. If unrelated XML
nodes disappear, the edit is wrong and must be reverted before continuing.
Treat removals of `<DataSourceModifications>`, `<DataSourceReferences>`,
`<DataSources>`, `<Controls>`, methods, pattern metadata, or extension
properties as high-risk unless the user explicitly requested that removal.

**Hand-written X++ never reaches a file unvalidated:**

```sh
d365fo validate references --file <f> --output json   # every identifier proven against the index; exit 2 = hallucinated symbols
d365fo validate xpp --file <f> --output json          # offline BP rules (today(), CoC defaults, labels, …); exit 2 = errors
```

Fix all errors, re-run, only then write. Both gates run in <200 ms with no VM.

**Changed AOT XML has its own gate:**

```sh
# Parse with an XML validator first. Then:
d365fo validate xpp --file <f> --code-type xml-any --output json
d365fo index refresh --model <Model>
d365fo get form <Form> --output json      # for AxForm/AxFormExtension changes
d365fo get table <Table> --output json    # for AxTable/AxTableExtension changes
```

For new forms based on an example, compare the pattern metadata and required
controls/datasources from the example. Missing ActionPane/Body/Tab/FastTab/grid
or QuickFilter elements are not acceptable just because the XML parses.

## 3. After the task — review the diff

```sh
# Raw byte diff (as usual)
git diff --stat
git diff <ref> -- AxClass/ AxTable/ AxForm/

# Shallow BP-style probe over changed AxTable/AxClass XML in the working tree
# vs --base (git diff --name-only under the hood; not a full structural diff)
d365fo review diff --base <ref> --output json
d365fo review diff --base HEAD~1 --output json | jq '.data.violations'
# Plus the metadata provider's verdict on every changed AOT file (needs the bridge)
d365fo review diff --base main --metadata --output json
```

`review diff` is **complementary** to `git diff`, not a replacement — and it
is a shallow regex/XML probe, not a compiler-grade structural diff. It does
NOT report added classes, modified fields, or new CoC wrappers. It only
scans changed `.xml`/`.xpp` files and flags a small fixed set of issues:
fields with no `<ExtendedDataType>` or no `<Label>` in changed
`AxTable/…` XML, and hard-coded string literals / dynamic-`Query`
construction in changed `AxClass/…` XML. Against the working tree (no
`--head`) untracked files count as changed too, so new objects nobody has
`git add`ed are reviewed. Output shape: `{repo, baseRev, headRev,
changedFiles, untrackedFiles, violationCount, violations: [{file, rule,
severity, message, …}], notInspected, metadata}` — `notInspected` names the changed
files the probes do not read (forms, EDTs, …). `--metadata` adds the
provider's own verdict: every changed AOT file is round-tripped through
Microsoft's metadata reader (as `validate metadata` does) and each member it
drops on read is reported as `METADATA_ROUNDTRIP`. The reader is forward-only,
so a member written after one it reads later (a table `Label` after `Fields`)
is lost while the build stays clean, and no offline rule catches most of
these. It needs the bridge. Without it `metadata.skipped` is true with the
fix, which is not a pass. `--repo` (default the current directory) may be the
repository root, any folder inside it, or a linked `git worktree`. `repo` in
the output is the work-tree root git resolved, and the diff always covers the
whole work tree.

| Tool | Shows | Best for |
|---|---|---|
| `git diff` | Raw bytes per file | Spotting whitespace / unintended edits |
| `d365fo verify <Model> --project <rnrproj>` | Changed objects (git diff + untracked) missing from the Visual Studio project, and project items whose file is gone | Before a build: an object outside the project is never compiled. Fix with `d365fo project add <rnrproj> <kind> <name>` |
| `d365fo lint --model <M> --changed` | The lint rules over just the objects you changed | A BP pass scoped to this change |
| `d365fo lint --model <M> --baseline <file>` | Only the findings that are not in the baseline (`--write-baseline <file>` records one) | A gate on a model with old findings |
| `d365fo review diff` | A handful of BP-style probes (missing EDT/Label, hard-coded strings, dynamic query) over changed AxTable/AxClass XML | A fast heuristic pass before `bp check` — not a substitute for reading the diff |
| `d365fo review branch --base <rev>` | `ready` plus the blocking items from impact, security coverage, label parity, project membership, with lint as advice | The last check before a PR: one verdict instead of five commands |
| `d365fo analyze impact --git <base>` | The changed AOT objects by kind and model, the database sync level (None, Module, Full) with the reason per object, index dependents, added menu items and public entities without a privilege, added BP suppressions, and the test classes that name a changed object | Classifying a branch before the PR: which sync to deploy with, what else to retest |

## 4. Is the branch complete? One verdict

Before a PR, or when the user asks whether the work is done, run the composed check instead of the
five commands it is made of:

```sh
d365fo review branch --base origin/main --output json
d365fo review branch --base origin/main --model <Model> --projects <dir|sln> --output json
```

It runs `analyze impact --git`, `security coverage --changed`, `labels audit --base`,
`verify --projects` and `lint` on the changed objects, over what the branch changed since its merge
base with `--base` (working tree and untracked files included). Read `data.ready` and
`data.blocking` first: each blocking item names its `check`, `kind`, `name` and `reason`. What
blocks: an added menu item or public entity no privilege grants, a changed entry point no role
reaches, a label key added or removed in some languages only, a label a changed object uses that no
file defines, a project entry whose file is gone, and a changed object no project lists. Lint, the
sync level, dependents, tests and new suppressions are reported per section and do not block.

`data.skipped` lists checks that did not run (no index: `security`, `lint`. No project found:
`projects`, pass `--projects`). Tell the user `ready` does not cover them. Security is read from
the index, so after adding a privilege, duty or role run `d365fo index refresh` before reviewing
again. Exit code 2 means not ready. MCP: `get_workspace_info` with `review=branch` and `baseRev`.

## 5. Accept / reject

- **Accept** — `git add -A && git commit && git switch main && git merge <branch>`.
- **Reject** — `git restore` (working-tree changes) or `git branch -D` (whole branch).
  `d365fo undo` restores individual files from the journal.

## Hard rules

- Never bypass safety checks — no `git push --force`, no `--no-verify`, no
  `git reset --hard` on shared branches. Discard with `git restore` or branch deletion.
- Never run `d365fo build` / `bp check` automatically as part of the review
  flow — they block the user. Say *"Diff summarised. Run `d365fo build`
  when you're ready."*
- Before a commit or shelveset, check that no `*.bak` file is in the change
  (an older CLI, or a write whose journal failed, leaves one).
- Always show `d365fo review diff` output BEFORE asking the user to accept
  — they need the heuristic-probe summary to make a decision.


## Rule canon — never-auto

<!-- canon:never-auto -->
- NEVER auto-run `d365fo build`, `sync`, `bp check`, `test run`. Slow + Windows-only.
  Say *"Changes scaffolded. Run `d365fo build` when you're ready."*
- NEVER hand-edit AOT XML, including method CDATA. Write standalone X++ source, validate it, and use supported CLI/MCP writers. Refresh the index after writes when needed; refreshing does not authorize direct XML edits.
- NEVER infer the target model from search results — ask.
<!-- /canon -->
