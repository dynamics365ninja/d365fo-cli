<sub>[README](../README.md) › [Docs](README.md) › Setup guide</sub>

# 🛠️ Setup

From nothing installed to a working index that any AI agent can query.

> **TL;DR** — `npm install -g d365fo-cli` · `d365fo init` · `d365fo index extract` · `d365fo skills install <repository> --for copilot|claude|all`. Done.
> In a hurry: [QUICK_START.md](QUICK_START.md) · env vars: [CONFIGURATION.md](CONFIGURATION.md) · architecture: [ARCHITECTURE.md](ARCHITECTURE.md).

## Install with npm

```powershell
npm install -g d365fo-cli
d365fo init
```

Needs [Node.js](https://nodejs.org) 18 or later and nothing else: the package for your system
(`win32-x64` or `linux-x64`) carries self-contained `d365fo` and
`d365fo-cli-mcp` binaries, and on Windows the metadata bridge. Configuration and the index live in
`%LOCALAPPDATA%\d365fo-cli` (`~/.local/share/d365fo-cli`), outside the package.

| To | Run |
|---|---|
| Update to the latest release | `d365fo update` |
| Only see whether there is one | `d365fo update --check` |
| Move to a particular version | `d365fo update --to 0.3.0` |
| Remove it | `npm uninstall -g d365fo-cli` (configuration and index stay) |

An update succeeds while an editor or the daemon still runs the previous version; restart them
(`d365fo daemon stop`). With the bridge: set `D365FO_BRIDGE_ENABLED="1"` (see
[Step 3](#step-3--configure-one-command)). Then continue with [Step 3](#step-3--configure-one-command).

## One-line install

The alternative that builds from source:

```powershell
irm https://raw.githubusercontent.com/dynamics365ninja/d365fo-cli/main/install.ps1 | iex
```

```sh
# Linux
curl -fsSL https://raw.githubusercontent.com/dynamics365ninja/d365fo-cli/main/install.sh | bash
```

Checks for the .NET SDK (installs it if missing, no elevation needed), clones or updates the repo, publishes a self-contained `d365fo` binary onto `PATH`, on Windows builds the metadata bridge (`D365FO.Bridge.exe`, into `%LOCALAPPDATA%\d365fo-cli\D365FO.Bridge\`, where `d365fo` finds it without `D365FO_BRIDGE_PATH`), and hands off to the `d365fo init` wizard, then `d365fo doctor`. Safe to re-run. Env vars instead of flags, since the script is piped through `iex`/`bash`:

| Variable | Effect |
|---|---|
| `D365FO_CLI_DIR` | Where to clone / look for an existing checkout (default `K:\d365fo-cli` or `~/d365fo-cli`) |
| `D365FO_CLI_YES=1` | Non-interactive: pass `--no-wizard` to `d365fo init` instead of prompting |
| `D365FO_CLI_NO_WIZARD=1` | Install only, skip `d365fo init` entirely |
| `D365FO_CLI_RUN_EXTRACT=1` | Also run `index build` + `index extract` during install (can take minutes for `ApplicationSuite`) |
| `D365FO_CLI_NO_BRIDGE=1` | Windows: skip building `D365FO.Bridge.exe`. The bridge is still off until `D365FO_BRIDGE_ENABLED="1"` is set either way |
| `D365FO_CLI_VERSION=v0.2.0` | Install that release tag instead of the latest `main` — see [RELEASING.md](RELEASING.md) |

What's left after either installer: **Step 4** below to populate the index (unless `D365FO_CLI_RUN_EXTRACT` was set), then **Step 5** to connect your AI agent. The steps below are what the installer automates — read them if you want to run each one yourself, understand what happened, or install on a machine you don't want to pipe a remote script into.

---

## Choosing your install path

```mermaid
flowchart TD
    Q1{Working on a<br/>Windows D365FO VM?}
    Q1 -->|yes — VS 2022 or UDE| A[<b>A · Windows VM</b><br/>all commands incl. build/sync/test/bp]
    Q1 -->|no — Linux / container / CI| B[<b>B · Off-platform</b><br/>read · search · scaffold only]
    A --> Q2{UDE / dual<br/>PackagesLocalDirectory?}
    Q2 -->|yes| AU[set <b>D365FO_CUSTOM_PACKAGES_PATH</b><br/>too]
    Q2 -->|no| Anow[single <b>D365FO_PACKAGES_PATH</b>]
```

| Scenario | Index | Read / search / scaffold | `build` / `sync` / `test` / `bp` | Bridge writes |
|---|:---:|:---:|:---:|:---:|
| **A** · Windows D365FO VM | ✅ local SQLite | ✅ | ✅ | ✅ |
| **A-UDE** · UDE dual roots | ✅ local SQLite | ✅ | ✅ | ✅ |
| **B** · Off-platform (Linux/container/CI) | ✅ local SQLite (extracted from a network share or imported) | ✅ | ❌ `UNSUPPORTED_PLATFORM` | ❌ |

---

## Step 1 — Prerequisites

| Component | Version | Needed for |
|---|---|---|
| Node.js | 18 or later | installing with npm |
| .NET SDK | **10** (pinned in `global.json`) | only for building from source |
| `git` | any | `d365fo review diff` |
| Visual Studio 2022 / 2026 + Dynamics 365 F&O workload | latest | scenario A — MSBuild from the Visual Studio install; `SyncEngine.exe`, `SysTestConsole.exe`, `xppbp.exe` from `<PackagesLocalDirectory>\bin` (need not be on `PATH`) |
| GitHub Copilot extension | latest | VS agent mode (optional) — Agent Skills are read by **VS 2022 17.14+** and VS 2026; the `.instructions.md` layout is the fallback when a Copilot build does not discover skills |
| .NET Framework 4.8 Developer Pack | 4.8 | bridge (`D365FO_BRIDGE_ENABLED=1`) — pre-installed on D365FO VMs |

> Off-platform setups (B) only need npm (or .NET 10 + git to build from source). Everything else is gated by `UNSUPPORTED_PLATFORM` and never invoked.

---

## Step 2 — Install

Installed with [npm](#install-with-npm) or the [installer](#one-line-install)? Go to Step 3. The
options below build from a checkout by hand.

### Option 1 — Dev mode (alias, fastest)

```sh
git clone https://github.com/dynamics365ninja/d365fo-cli.git
cd d365fo-cli
dotnet build d365fo-cli.slnx -c Release
```

Alias once, never rebuild manually again:

```sh
# bash / zsh — ~/.zshrc or ~/.bashrc
alias d365fo='dotnet run --project /path/to/d365fo-cli/src/D365FO.Cli --'
```

```powershell
# PowerShell — $PROFILE
function d365fo { dotnet run --project C:\path\to\d365fo-cli\src\D365FO.Cli -- @args }
```

### Option 2 — Self-contained binary (CI, shared VMs)

```sh
# Windows
dotnet publish src/D365FO.Cli -c Release -r win-x64 --self-contained `
  -p:PublishSingleFile=true -p:PublishTrimmed=true

# Linux
dotnet publish src/D365FO.Cli -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:PublishTrimmed=true
```

Supported RIDs: `win-x64`, `linux-x64` (macOS has no build after 0.3.1). Output lands in `src/D365FO.Cli/bin/Release/net10.0/<rid>/publish/`. Rename to `d365fo` (`d365fo.exe` on Windows) and put it on `PATH`. Drop `--self-contained` if .NET 10 is already installed — output shrinks from ~70 MB to a few MB.

---

## Step 3 — Configure (one command)

Run it bare in a terminal and it's a wizard — confirms the detected packages path (or asks for one), an optional UDE extra root, label languages, and whether to build the index now, then writes everything:

```powershell
d365fo init
```

Or skip the prompts with explicit flags (what the wizard itself ends up writing) — this is also what runs unattended in CI/scripts, since piped/non-TTY output never shows prompts regardless of flags:

```powershell
d365fo init --packages K:\AosService\PackagesLocalDirectory --persist-profile
```

Either way, `init` writes both the JSON config (`%LOCALAPPDATA%\d365fo-cli\settings.json`) **and** every `$PROFILE` it finds (Windows PowerShell 5.1, PowerShell 7, VS Developer PowerShell). Subsequent shells inherit the settings automatically; you never have to remember which `$PROFILE` you edited. Add `--no-wizard` to force the flag-driven path even in a terminal.

**UDE / dual packages roots:**

```powershell
d365fo init `
  --packages       K:\AosService\PackagesLocalDirectory `
  --extra-packages C:\LocalMetadata\PackagesLocalDirectory `
  --persist-profile
```

`--extra-packages` is repeatable. Missing extra roots are silently skipped (the primary root still errors if absent). Multiple extra roots can also be supplied as one semicolon-separated `D365FO_CUSTOM_PACKAGES_PATH` value.

> **Manual override** — bypass `init` and set env vars yourself if you prefer. The minimum is `D365FO_PACKAGES_PATH`; see [CONFIGURATION.md](CONFIGURATION.md) for the full list. Env vars always win over the JSON config.

### Visual Studio Developer PowerShell pitfall

VS Developer PowerShell is **Windows PowerShell 5.1** (`powershell.exe`), which reads a different `$PROFILE` than PowerShell 7 (`pwsh.exe`):

| Shell host | Profile path |
|---|---|
| Windows PowerShell 5.1 / VS Developer PowerShell | `%USERPROFILE%\Documents\WindowsPowerShell\Microsoft.PowerShell_profile.ps1` |
| PowerShell 7+ (`pwsh`) | `%USERPROFILE%\Documents\PowerShell\Microsoft.PowerShell_profile.ps1` |

`d365fo init --persist-profile` writes to **both** profile files plus the JSON config, so the same settings apply everywhere. If you still see disagreements between hosts, the JSON config is authoritative.

---

## Step 4 — Build the index

```sh
d365fo index build      # create / migrate the SQLite schema
d365fo index extract    # ingest metadata from PACKAGES_PATH (idempotent)
d365fo doctor           # confirm everything is green
```

`index extract` is idempotent (re-runs replace rows per model). Scope it to save time:

```sh
d365fo index extract --model MyCustomModel       # seconds
d365fo index extract --model ApplicationSuite    # minutes — parallelised per file
```

`--model` is also how you benchmark extraction: with `--output json` it reports `parseMs` and
`writeMs` per model, which is enough to tell a slow model from a slow database. See
[Extraction is slow](TROUBLESHOOTING.md#extraction-is-slow).

| When to refresh | Command |
|---|---|
| You edited XML in a custom model | `d365fo index refresh --model <Model>` |
| New PU / hotfix metadata landed | `d365fo index extract` (re-runs only changed models) |
| `git pull` brought a new schema | `d365fo index build` (in-place migration) |
| Results look stale or wrong | `d365fo doctor` → `d365fo index status` |

Or run the daemon and forget about it — `d365fo daemon start` keeps the SQLite handle hot and auto-refreshes on `*.xml` changes (3 s debounce, disable with `--no-watch`).

---

## Step 5 — Connect your AI agent

```mermaid
flowchart LR
    Cop["GitHub Copilot<br/>VS 2022 17.14+ · VS 2026 · VS Code"] -->|.github/skills/d365fo-cli/| Bin
    Cla["Claude Code<br/>CLI · VS Code ext."]     -->|skills/anthropic/| Bin
    Other["Codex · Gemini · Cursor"]              -->|AGENTS.md| Bin
    Mcp["Claude Desktop · Continue<br/>(MCP host)"] -->|JSON-RPC stdio| Mbin["d365fo-cli-mcp"]
    Bin["<b>d365fo</b> (shell tool)"] --> Idx[("SQLite<br/>+ optional bridge")]
    Mbin --> Idx
```

### GitHub Copilot — Visual Studio (2022 17.14+ / 2026) / VS Code (agent mode)

1. Have `d365fo` on `PATH` (npm, the installer, or a published binary).
2. Deploy the `d365fo-cli` Copilot skill into the folder that contains the `.sln` you open in Visual Studio:

   ```powershell
   d365fo skills install K:\D365FO\MyProject --for copilot     # the folder holding MyProject.sln
   ```

   It writes `SKILL.md` and the `references/*.md` this build carries to `<repository>\.github\skills\d365fo-cli\`. Copilot auto-discovers skills in `.github/skills/` with no extra configuration. From a checkout, `scripts\Install-D365FoCopilotSkills.ps1 -XppRepo <repository>` does the same with the checkout's skills.

   **Where Visual Studio looks.** Microsoft documents workspace skills as `.github/skills/` (or `.claude/skills/`, `.agents/skills/`) "at the root of your repository", without saying how VS picks that root. In practice a copy **next to the solution** is found, and a copy in a parent folder is not: `C:\D365\Projects\.github\skills\` is invisible to a solution opened from `C:\D365\Projects\MyProject\MyProject.sln`.

   A D365FO solution is an unusual case for that rule: the `.rnrproj` items live under `PackagesLocalDirectory`, not beside the `.sln`, and Copilot can end up treating another folder (for example `K:\AosService\PackagesLocalDirectory`, or the git repository that holds your models) as its workspace. Then a skill next to the `.sln` is not loaded, and Copilot's own file tools cannot read it either ([#345](https://github.com/dynamics365ninja/d365fo-cli/issues/345)).

   **The location that always works is the personal skills folder**, which VS reads for every solution, wherever it takes the repository root to be:

   ```powershell
   d365fo skills install --personal --for copilot     # -> %USERPROFILE%\.copilot\skills\d365fo-cli\
   ```

   Use it when several solutions share a parent folder, when your models are in a git repository separate from the solution folder, or whenever the solution-folder copy is not picked up. The cost: it is not in source control, so teammates each run the command once. A repository copy and a personal copy can coexist.

   Restart Visual Studio after installing — skills are discovered on solution load.
3. **Agent mode (recommended).** Open Copilot Chat → mode dropdown (top-right) → **Agent**. Copilot now calls `d365fo` directly via its terminal tool — no copy-paste.
4. **Chat mode (fallback).** Without agent tools, Copilot asks you to run `d365fo` commands in Developer PowerShell and paste the JSON back. The skill teaches Copilot to ask first — if it skips that step the `.github/skills/d365fo-cli/SKILL.md` file is not next to the `.sln` (or in `%USERPROFILE%\.copilot\skills\`).
5. **Verify the skill is discovered.** In VS 2026 18.12+ open **AI Customization → Skills**, which lists the repository, workspace, user and built-in skills VS discovered; in 18.6–18.11 select the **Tools** icon in the bottom-right corner of Copilot Chat — the skills panel lists every skill VS found, with diagnostics for frontmatter errors. `d365fo-cli` must appear there; if it does not, VS is not seeing the folder (almost always the wrong location — see the requirements note below). VS 2022 has no skills panel, so verify it there the other way: restart VS, open Copilot Chat in **Agent** mode and ask for something D365FO-shaped ("add a CoC extension for `SalesTable.insert`"). Copilot names the skill it used in the reply. If it doesn't fire on its own, say *"use the d365fo-cli skill"* — if it then answers that it doesn't know that skill, the folder is still in the wrong place. In VS Code, type `/skills` in the chat input to list discovered skills, and check that `chat.useAgentSkills` is enabled in Settings.

> **Requirements.** Microsoft's [Agent Skills page](https://learn.microsoft.com/en-us/visualstudio/ide/copilot-agent-skills?view=visualstudio) lists **Visual Studio 2026 version 18.5 or later**, and that page is not published for the VS 2022 moniker at all — but the [agent mode page](https://learn.microsoft.com/en-us/visualstudio/ide/copilot-agent-mode?view=visualstudio) requires only **17.14** and lists agent skills as an agent-mode tool with no version gate. In practice `.github/skills/` is read on **VS 2022 17.14+ with a current GitHub Copilot extension** (verified on a VS 2022 UDE box), so a VS 2022 machine does not need to upgrade — only the folder has to sit next to the `.sln`. What genuinely is VS 2026-only is the **skills panel** (the Tools icon UI); on VS 2022 you verify by whether Copilot names the skill in its reply. If your Copilot build turns out not to discover skills, fall back to the deterministic `.github/instructions/` layout below — it needs no skill support at all.

> **Skill, instructions, or both?** The **skill** is all you need — install it and stop there. The other two layouts exist for specific reasons:
>
> | Layout | What it is | When you want it |
> |---|---|---|
> | `.github/skills/d365fo-cli/` | SKILL.md + 44 topic references, loaded on demand | **the default** — cheapest by far (see [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md)), the agent decides when it is relevant |
> | `.github/instructions/*.instructions.md` | the same 44 topics as per-file rules with `applyTo` globs | when you want rules to fire deterministically by file pattern, or your Copilot build doesn't discover skills |
> | `.github/copilot-instructions.md` | always-on project policies, or legacy bundled guidance | Retain project-specific policies; remove only reviewed, duplicated tooling guidance |
>
> The first two coexist — they do not clobber each other — but running both means paying for the instruction files in every request. Start with the skill alone.

> **How the skill decides to activate — and what to do when it doesn't.**
>
> The skill replaces what used to be 19 separate `.github/instructions/*.instructions.md` files, each scoped by an `applyTo` glob. Those applied deterministically: edit a file matching the glob, get the instructions. A skill works differently — the agent sees only its `name` and `description` and decides for itself whether the task is relevant. That's what makes it cheap (see [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md)), but it also means activation is a judgement call, not a rule.
>
> In practice it fires reliably on D365FO work, because the `description` enumerates the artifact types. If it doesn't, name it in your prompt — *"use the d365fo-cli skill"* — or reference the topic file directly, e.g. *"follow references/coc-extension-authoring"*. Visual Studio shows which skills were applied in the chat reply; VS Code lists them under **References**.
>
> If you need the old deterministic behaviour, `skills/copilot/*.instructions.md` is still emitted — copy the whole folder to `.github/instructions/`. `d365fo-cli.instructions.md` (`applyTo: '**'`) is always on and carries the first steps, tool mapping and rule canon that the retired `.github/copilot-instructions.md` used to; each topic file attaches by its glob. Deploy **one** layout, not both: the two coexist without clobbering each other, but with both the canon reaches Copilot twice on every request.

> ⚠️ **Never** use `@workspace` or built-in code search on AOT XML. It always fails. Copilot must use `d365fo` exclusively for codebase queries; the Skills enforce this.

> ⚠️ **"Workspace" means two unrelated things here — don't conflate them.**
>
> | Term | What it controls | Set via |
> |---|---|---|
> | `D365FO_WORKSPACE_PATH` (CLI env var) | Where `d365fo generate` writes scaffolded X++ files | `d365fo init` / `settings.json` / env var |
> | Editor "workspace" (VS solution root / VS Code opened folder) | Where Copilot looks for `.github/skills/d365fo-cli/SKILL.md` | Which folder/`.sln` you open in the IDE |
>
> Setting `D365FO_WORKSPACE_PATH` (or any `D365FO_*` env var) has **zero effect** on Copilot's skill discovery. If Copilot isn't finding your skill, the fix is always about **which folder is open in the editor**, never about CLI configuration — re-run `Install-D365FoCopilotSkills.ps1` against the folder that holds the `.sln` you open (or use the personal-skill folder), not against `D365FO_WORKSPACE_PATH`.

### Claude Code (CLI or VS Code extension)

```powershell
d365fo skills install K:\D365FO\MyProject --for claude
```

(From a checkout: `scripts\Install-D365FoClaudeSkills.ps1`.) It installs the
`d365fo-cli` router skill (`.claude/skills/d365fo-cli/SKILL.md`, which carries the mandatory
first steps, the `d365fo` tool mapping and the X++ rule canon, and points at the topic skills)
plus one `.claude/skills/<topic>/SKILL.md` per knowledge topic, and removes the topics it
wrote earlier that this version no longer has. Both layouts are generated from the same
`skills/_source`, so the two ecosystems cannot disagree about a rule.

Manual equivalent, if you would rather not run the script:

```sh
python3 scripts/emit-skills.py                            # emits skills/anthropic/*/SKILL.md (router included)
cp -r skills/anthropic/. /your-repo/.claude/skills/
```

Anthropic SKILL.md files load on demand — Claude reads the YAML frontmatter first and only pulls the full instruction when relevant.

### Codex · Gemini · Cursor · any agent with a shell

Reference the `skills/anthropic/*/SKILL.md` files from your session prompt or `AGENTS.md`. The body of each skill teaches the agent which `d365fo` commands to run for that task.

### MCP hosts (Claude Desktop, Continue, VS Code MCP)

```json
{
  "mcpServers": {
    "d365fo": {
      "command": "d365fo-cli-mcp",
      "args": [],
      "env": { "D365FO_PACKAGES_PATH": "K:\\AosService\\PackagesLocalDirectory" }
    }
  }
}
```

`d365fo-cli-mcp` is the bundled JSON-RPC 2.0 adapter that exposes 32 consolidated, discriminator-based tools backed by the same SQLite index and bridge. Useful for hosts without a shell tool — see [ARCHITECTURE.md#mcp-coexistence](ARCHITECTURE.md#mcp-coexistence).

CLI and MCP knowledge is embedded at build time; copied agent skills are separate
snapshots. After a tooling update, publish both executables, rerun
`scripts\Install-D365FoCopilotSkills.ps1` or `scripts\Install-D365FoClaudeSkills.ps1`
for each project, and refresh any personal skill copy. Both `d365fo skills install` and the
Claude installer script keep the same record (`.claude/skills/.d365fo-cli-skills.json`) and
remove the topics they wrote that a later version no longer has. Other skills are never
touched. An install from before that record has none, so remove the renamed
`x++-class-authoring` folder by hand if it is still there. Restart the MCP server and
start a new chat so old processes/context do not retain old guidance. Legacy MCP
initialization publishes the shared rule canon; the default SDK initialization
publishes compact routing guidance and serves detailed rules through knowledge tools.
Use supported writers for AOT changes, including method CDATA;
validate standalone X++ before writing and verify the resulting metadata afterward.

### Verify

Open the AI chat and ask:

```
What tables contain "CustAccount" field?
```

A `d365fo search` call returning results from your codebase = you are connected.

---

## Step 6 — Scaffold your first object

```sh
# New table
d365fo generate table FmVehicle \
  --label "@Fleet:Vehicle" \
  --field VIN:VinEdt:mandatory \
  --field Make:Name \
  --field Year:YearEdt \
  --out src/MyModel/AxTable/FmVehicle.xml

# Chain-of-Command extension
d365fo generate coc SalesTable --method insert --out src/MyModel/AxClass/SalesTable_MyExt.xml

# Form — consult the pattern spec, scaffold, and the write is pattern-gated
d365fo form-pattern spec SimpleList --output json
d365fo generate form FmVehicles \
  --pattern SimpleList \
  --table FmVehicle \
  --field VIN --field Make --field Year \
  --out src/MyModel/AxForm/FmVehicles.xml

# Form datasource / control override methods (mutates the existing AxForm)
d365fo generate datasource-method FmVehicles --datasource FmVehicle --list      # show overridable methods
d365fo generate datasource-method FmVehicles --datasource FmVehicle --method active
d365fo generate control-method    FmVehicles --control VIN --method modified

# Replace an existing method's body on a live class/table/edt/form (Windows VM, D365FO_BRIDGE_ENABLED=1)
# --body is the statements between the braces: the doc comment, attributes and signature are kept
d365fo modify method class CustBalance calc --body "return 2;"
# --source replaces the whole method, signature included
d365fo modify method class CustBalance calc --source "public real calc(real _factor) { return 2 * _factor; }"
# Add a new method to a class/table/form of your own model; `static` makes it a class method
d365fo modify add-method class FmVehicleLogHelper construct --source "public static FmVehicleLogHelper construct() { return new FmVehicleLogHelper(); }"
d365fo modify add-method table FmVehicle describe --source-file describe.xpp
```

One example per `generate` sub-command (25 more object types, security, reports, workflows, …): **[EXAMPLES.md § Scaffold](EXAMPLES.md#scaffold)**.

---

## Quickstart scripts

The [one-line install](#one-line-install) near the top of this page **is** the quickstart script — `install.ps1` / `install.sh` in the repo root do exactly steps 1–3 (build, publish onto `PATH`, `d365fo init`) and then run `doctor`. Set `D365FO_CLI_RUN_EXTRACT=1` first if you also want step 4 done for you. Reading the steps above is only needed if you want to run them by hand instead.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| `PACKAGES_PATH_NOT_FOUND` | `d365fo init --packages <PATH> --persist-profile`, or set `D365FO_PACKAGES_PATH` manually |
| `UNSUPPORTED_PLATFORM` | `build` / `sync` / `test` / `bp` require Windows + a D365FO dev VM. Everything else still works |
| `NO_INDEX` | `d365fo index build && d365fo index extract` |
| `INDEX_BUSY` | Another `index refresh` / `extract` / `sync` or an MCP `index_sync` is writing the same index file and did not finish within 30 s. Nothing was written. Retry once it finishes |
| `stale-index` warning from `doctor` | `d365fo index refresh --model <Model>` (or just start the daemon) |
| `index departed models` warning from `doctor`, or `search` returns objects whose `sourcePath` leads nowhere | The model's folder left every configured root (repo move). Add the new root to `D365FO_CUSTOM_PACKAGES_PATH` and refresh, or remove the old rows with `d365fo index refresh --prune` |
| Copilot Chat says "There was an error executing code search" then writes generic X++ | VS Copilot Chat cannot search AOT XML — the `d365fo-cli` skill is not being picked up. Open the skills panel (Tools icon, bottom-right of Copilot Chat) and confirm `d365fo-cli` is listed; `.github/skills/d365fo-cli/` must sit next to the `.sln` (or installed with `d365fo skills install --personal --for copilot`). Restart VS. For full automation switch Copilot Chat to **Agent** mode |
| Copilot never mentions the `d365fo-cli` skill | The folder is not where VS looks — not next to the `.sln`, or VS takes another folder as the repository root. Run `d365fo skills install --personal --for copilot` (personal skill, read for every solution), then restart VS and ask in **Agent** mode. Say *"use the d365fo-cli skill"* to force it. Still nothing on an older Copilot build: deploy all of `skills/copilot/*.instructions.md` (including the always-on `d365fo-cli.instructions.md`) to `.github/instructions/`, which needs no skill support |
| Copilot tries to open `.github\skills\d365fo-cli\SKILL.md` with its file tools, reports "Couldn't find file" or that the folder is outside what its tools can access, and asks you for the file name | The skill was not loaded: a discovered skill is put in Copilot's context by VS, Copilot never has to read it with `get_file`. Copilot's workspace is a different folder from the solution folder (typically `PackagesLocalDirectory`), so neither discovery nor its file tools reach the copy next to the `.sln`. Install the personal skill — `d365fo skills install --personal --for copilot` — and restart VS ([#345](https://github.com/dynamics365ninja/d365fo-cli/issues/345)). Not listed after that either? Then the cause is probably not the folder but the VS or Copilot build: Microsoft documents skills only for **VS 2026 18.5+**, and on VS 2022 17.14 they were verified on one machine only. Update VS and the Copilot extension, or use the `.instructions.md` layout (see the skill-versus-instructions note in the Copilot section) |
| The skills panel (Tools icon in Copilot Chat) is missing | The panel is VS 2026 18.6+ only. On VS 2022 the skill still works — verify it by whether Copilot names `d365fo-cli` in its reply |
| Index file appears locked | Stop any running `d365fo daemon` or `d365fo-cli-mcp` process; `-wal` / `-shm` sidecar files are normal |
| Settings differ between Developer PowerShell and PowerShell 7 | Re-run `d365fo init --persist-profile` — it writes both profiles and the JSON config |
| Self-contained binary won't start on Linux | `chmod +x d365fo` after copying out of the publish folder |
| Label values contain control characters | `search label` / `get label` strip them by default — pass `--raw-text` for the unfiltered value |

Full failure-mode catalogue: [TROUBLESHOOTING.md](TROUBLESHOOTING.md).

---

## What's next

| Topic | Documentation |
|---|---|
| One worked example per command | [EXAMPLES.md](EXAMPLES.md) |
| Every env var and config option | [CONFIGURATION.md](CONFIGURATION.md) |
| Index schema, guardrails, bridge, daemon | [ARCHITECTURE.md](ARCHITECTURE.md) |
| Why CLI + Skills beats MCP on token cost | [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md) |
| Moving off `d365fo-mcp-server` | [MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md) |
| Tool decision matrix (when to use `d365fo` vs built-in editor tools) | [CAPABILITIES.md](CAPABILITIES.md) |
