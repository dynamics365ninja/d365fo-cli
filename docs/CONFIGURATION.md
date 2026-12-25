<sub>[README](../README.md) › [Docs](README.md) › Configuration</sub>

# ⚙️ Configuration

Run `d365fo init` — in a terminal it's a wizard that asks for what you need and writes `settings.json` (`--persist-profile`); nothing below has to be edited by hand. The tables in this page document what it can write and what every setting does.

`d365fo` resolves settings in the following priority order — first match wins:

1. **Explicit CLI flags** (`--packages`, `--db`, …) — highest priority
2. **Process environment variables** (`D365FO_PACKAGES_PATH`, …)
3. **Active named profile** (`%LOCALAPPDATA%\d365fo-cli\profiles\<name>.json`) — only when a profile is selected; see [Named profiles](#named-profiles)
4. **JSON config file** (`%LOCALAPPDATA%\d365fo-cli\settings.json` on Windows, `~/.local/share/d365fo-cli/settings.json` on Linux/macOS)
5. **Built-in defaults** (e.g. `en-us` language, default SQLite path)

With no profile selected, step 3 does not exist and resolution is exactly what it was before profiles were added.

---

## Environment variables

| Variable | Purpose | Default |
|---|---|---|
| `D365FO_PACKAGES_PATH` | Primary `PackagesLocalDirectory` root | *(required for indexing)* |
| `D365FO_CUSTOM_PACKAGES_PATH` | Additional `PackagesLocalDirectory` roots (semicolon/comma separated). Indexed for reads, searched on disk first when `generate --install-to <Model>` resolves the model folder (so a custom model outside the primary packages path installs without the bridge, as in UDE dual-folder setups), allowed as a write root, and passed to xppc as an extra `-referencefolder=` by `d365fo build --model/--project` so modules that exist only as compiled binaries there resolve. Formerly named `D365FO_EXTRA_PACKAGES_PATH` — the old name is still honored as a fallback when the new one is unset, but is deprecated; `d365fo doctor` warns when it is in use. | — |
| `D365FO_ADDITIONAL_METADATA_PATHS` | Metadata roots to read and never write (semicolon/comma separated): other teams' repos yours builds on. They are indexed, read by the bridge and passed to xppc like the custom roots, after them. Every write or build aimed at one is refused. A root in both lists is read-only. The d365fo MCP server reads the same variable. See [CUSTOM_EXTENSIONS.md](CUSTOM_EXTENSIONS.md#several-repos-one-you-may-change) | — |
| `D365FO_LABEL_LANGUAGES` | Label languages to extract, e.g. `en-us,cs,de` | `en-us` |
| `D365FO_INDEX_DB` | Path to the SQLite index file | `%LOCALAPPDATA%\d365fo-cli\d365fo-index.sqlite`; with a profile active, `%LOCALAPPDATA%\d365fo-cli\profiles\<name>\d365fo-index.sqlite` |
| `D365FO_PROFILE` | Selects a [named profile](#named-profiles). Read from the process env or `settings.json` (where `d365fo config use` writes it), never from a profile file | — |
| `D365FO_CONFIG_DIR` | Relocates the whole config root (`settings.json`, `profiles\`, default index DB). Process env only. Useful for throw-away or portable configs — Windows ignores a changed `LOCALAPPDATA` env var | `%LOCALAPPDATA%\d365fo-cli` |
| `D365FO_WORKSPACE_PATH` | Root of your X++ solution (enables scaffold output) | — |
| `D365FO_CUSTOM_MODELS` | Comma-separated list of custom model names. A change applies to the index the next time a command opens it, without a re-extract; `index status` reports the models it corrected (`custom-flags-updated`). An empty value changes no flag. | — |
| `D365FO_EXTENSION_SUFFIX` | Suffix of a new extension when the call names none, e.g. `CNT` for `CustTable.CNT` (a leading dot is dropped; anything but letters, digits, underscores and inner dots is refused). Used by `generate extension`, `generate report-extension` and `modify` (CLI and MCP). `--suffix` / `--extension <SUFFIX>` wins, and `modify` first reuses the suffix of the target model's own extension of the same object. Set it with `d365fo config set D365FO_EXTENSION_SUFFIX CNT`, per profile with `--profile` | — (the model name or `Extension`) |
| `D365FO_AUTO_REFRESH` | `0` / `false` / `off` stops writes (CLI and MCP) from re-indexing the model they touched. The CLI also takes a global `--no-refresh` for one call (it sets this variable for the process, so `d365fo --no-refresh mcp serve` / `daemon start` honour it too) | on |
| `D365FO_READ_FRESHNESS_TTL` | Seconds between two read-through checks of one index: before a read, custom models changed on disk since their last sync are re-synced. `0` turns the check off. `D365FO_AUTO_REFRESH=0` turns it off too | `10` |
| `D365FO_RELATIVE_PATHS` | `1` / `true` makes the list answers that take `--relative-paths` (CLI) or `relativePaths` (MCP `search`, `find_references`, `extension_info`) give each hit's file relative to its packages root, with the roots once in `data.sourceRoots`. Set it in an MCP host's `env` to save the repeated root on every search. `relativePaths: false` on a call still gets absolute paths | off |
| `D365FO_READ_FRESHNESS_CLI` | `1` / `true` makes one-shot CLI reads run the read-through check as well. The MCP server always runs it | off |
| `D365FO_BRIDGE_ENABLED` | `1`/`true` enables the metadata bridge (required for `generate --install-to`; the fallback for `find refs --xref` when the direct query fails) | `false` |
| `D365FO_BRIDGE_PATH` | Path to `D365FO.Bridge.exe` (auto-detected next to `d365fo.exe` when unset) | *(auto)* |
| `D365FO_BIN_PATH` | Folder containing `Microsoft.Dynamics.AX.Metadata.*.dll` (usually `<PackagesLocalDirectory>\bin`) | — |
| `D365FO_MSBUILD_PATH` | MSBuild executable for `d365fo build` on non-X++ projects (an `.rnrproj` is compiled with `LabelC.exe` + `xppc.exe`, because its MSBuild tasks run only inside Visual Studio). Unset, the Visual Studio MSBuild is resolved through `vswhere` (then the known install roots) and only then `PATH` — the `msbuild.exe` first on `PATH` is usually the .NET Framework one, which cannot load the X++ build tasks and fails with `MSB4062`. `d365fo doctor` reports which one is resolved. | *(auto)* |
| `D365FO_SYNCENGINE_PATH` | `SyncEngine.exe` for `d365fo sync` (`--tool` wins). Unset, `sync` looks in `<D365FO_PACKAGES_PATH>\bin`, then in `C:`, `K:` and `J:\AosService\PackagesLocalDirectory\bin` (the OneBox locations), then on `PATH`. A miss lists every path it tried. `d365fo doctor` reports which one is resolved. | *(auto)* |
| `D365FO_XREF_CONNECTIONSTRING` | `DYNAMICSXREFDB` connection string for `find refs --xref` / `find_references(xref)`, queried directly (no bridge needed). When the string does not set `Encrypt`, it defaults to `Optional` — what the bridge's `System.Data.SqlClient` always did, and what a dev VM's self-signed local SQL certificate needs. Also read by `build --xref`, which passes its server and database to xppc (`-xrefSqlServer`, `-xrefDbName`) so the build writes where the reader looks; xppc uses Windows authentication, so a connection string with a SQL login is refused there, and unset means xppc's own default (local server, `DYNAMICSXREFDB`) | `Server=.;Database=DYNAMICSXREFDB;Integrated Security=true;Connection Timeout=5` |
| `D365FO_XPP_CONFIG_DIR` | Folder `platform status` / `platform bind` / `doctor` read the UDE's XPP configs (`<environment>___<version>.json`) from | `%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig` |
| `D365FO_PLATFORM_VERSION` / `D365FO_PLATFORM_XPP_CONFIG` | Stamp `platform bind` writes into the profile: the platform version and the XPP config it bound to. Read by `doctor` and `index refresh` when the packages path carries no version folder. Not meant to be set by hand | — |
| `D365FO_XREF_LOCALDB_RECOVER` | `1`/`true`: when an xref query (`find refs --xref`, `find_references(xref)`) fails because the LocalDB instance did not start ("SQL Server process failed to start"), run `SqlLocalDB stop` and `SqlLocalDB start` on it and ask once more. The same as `--repair-localdb` on every call. It stops the instance for every other tool that uses it | `false` |
| `D365FO_FORCE_JSON` | `1` forces machine-readable JSON output even on a TTY | — |
| `D365FO_HOME` | Root for the provenance/grounding token store | `%USERPROFILE%\.d365fo` |
| `D365FO_GROUNDING_ENFORCE` | `true` = `generate` rejects writes without a valid grounding token or with unresolved references / BP errors | `false` (warn only) |
| `D365FO_FORM_PATTERN_ENFORCE` | `false` = disable the form-pattern write gate; by default `generate form` rejects structural pattern violations (FP001–FP005, FP007). `modify` form writes always report the violations they introduce as warnings, and refuse them (`FORM_PATTERN_VIOLATION`) only when this is set to `true` explicitly, because a pattern is often completed over several calls. `build` (xppc) reports the built forms' pattern findings as warnings, and as build errors only when this is `true` explicitly | `true` |
| `D365FO_LINT_RULES_PATH` | Team rule packs for `lint` and `validate xpp` (CLI and MCP), semicolon-separated: `.json` files, or folders whose `*.json` files are packs. Loaded on top of the nearest `.d365fo/rules` folder above the current folder and above `D365FO_WORKSPACE_PATH`. A path that does not exist is refused. See [CAPABILITIES.md — Team rule packs](CAPABILITIES.md#team-rule-packs) | — |
| `D365FO_INDEX_FORM_ADAPTORS` | `1`/`true` puts the `*FormAdaptor` packages (`ApplicationSuiteFormAdaptor`, …) in the index, so `search` and `get` find the form adaptor classes UI tests use (`SalesTableFormAdaptor`). Run `d365fo index refresh` after you change it. Off by default: production code does not use them, and `ApplicationSuiteFormAdaptor` alone adds about 5,700 classes | `false` |
| `D365FO_KERNEL_TYPES` | Extra kernel (binary) types and enums, comma/semicolon separated, e.g. `MyKernelEnum;OtherKernelClass`. They live in the AOS binaries, not in the metadata XML, so the index cannot prove them; listed names count as verified in `validate references` (MCP `validate_code` references), `modify method` and the `generate` grounding gate, on top of the built-in allow-list. For a kernel type the built-in list misses — please also report it | — |

> ⚠️ **`D365FO_WORKSPACE_PATH` is not the same thing as your editor's "workspace".** This variable only tells the `d365fo` CLI where scaffolded X++ output should be written. It has **no effect** on where Visual Studio or VS Code loads GitHub Copilot instruction files from — that is determined purely by the folder/`.sln` you have open in the editor (see [SETUP.md — Connect your AI agent](SETUP.md#step-5--connect-your-ai-agent)). Setting `D365FO_WORKSPACE_PATH` does **not** make Copilot pick up `.github/copilot-instructions.md` from that path.

### `d365fo-cli-mcp`-only variables

Read the same way (env var → `settings.json` → default) but only consulted by
the `d365fo-cli-mcp` server, not the `d365fo` CLI. See
[MIGRATION_FROM_MCP.md](MIGRATION_FROM_MCP.md#http-transport--shared-deployment-azure-app-service)
for the shared-deployment story these enable.

| Variable | Purpose | Default |
|---|---|---|
| `MCP_SERVER_MODE` | `full` \| `read-only` \| `write-only` — gates which MCP tools are exposed/callable (both transports) | `full` |
| `MCP_TOOLSETS` | Comma-separated toolsets (`read`, `knowledge`, `author`, `check`, `index`, `sdlc`) and tool names the MCP server advertises; intersected with `MCP_SERVER_MODE`. See [MCP_CONFIG.md](MCP_CONFIG.md#toolsets) | `all` |
| `API_KEY` | Shared secret required in the `X-Api-Key` header on `POST /mcp` (`--http` transport only). Unset = unauthenticated, with a startup warning | — |
| `MCP_HTTP_PORT` | Listen port for `d365fo-cli-mcp --http` when `--port` isn't passed | `3000` |

---

## JSON config file

The JSON config file is the **recommended** way to persist settings when running `d365fo` from multiple shell hosts (Windows PowerShell 5.1, PowerShell 7, Visual Studio Developer PowerShell, CI, etc.) because it is not tied to any shell profile.

### Location

| OS | Default path |
|---|---|
| Windows | `%LOCALAPPDATA%\d365fo-cli\settings.json` |
| Linux | `~/.local/share/d365fo-cli/settings.json` |
| macOS | `~/Library/Application Support/d365fo-cli/settings.json` |

### Format

A flat JSON object mapping variable names to string values:

```json
{
  "D365FO_PACKAGES_PATH": "K:\\AosService\\PackagesLocalDirectory",
  "D365FO_INDEX_DB": "C:\\Users\\you\\AppData\\Local\\d365fo-cli\\d365fo-index.sqlite",
  "D365FO_LABEL_LANGUAGES": "en-us,cs"
}
```

### Creating / updating the file

Run `d365fo init --persist-profile` — this writes (or updates) both the JSON config file and the shell profiles for all PowerShell versions found on the machine.

To write the file manually, create it at the path above. Only the keys you need to override have to be present; missing keys fall back to environment variables and then built-in defaults.

> **Every variable in the table above can be set in the JSON config file** — it is a complete alternative to environment variables. Each key is resolved with the same precedence (CLI flag → environment variable → JSON config → default), so a value set only in `settings.json` is honored everywhere, including the bridge stack (`D365FO_BRIDGE_ENABLED`, `D365FO_BRIDGE_PATH`, `D365FO_BIN_PATH`).

---

## Named profiles

One machine, several customers: each with its own UDE, `PackagesLocalDirectory`, custom-packages root and index. A **profile** is a file `%LOCALAPPDATA%\d365fo-cli\profiles\<name>.json` with exactly the same flat format as `settings.json`. Names match `^[A-Za-z0-9][A-Za-z0-9._-]*$`.

```powershell
d365fo --profile contoso init --packages K:\AosService\PackagesLocalDirectory --extra-packages C:\git\contoso\Metadata
d365fo --profile fabrikam init --packages J:\AosService\PackagesLocalDirectory

d365fo --profile contoso index extract        # one call
$env:D365FO_PROFILE = 'contoso'               # this shell only
d365fo config use contoso                     # persisted default (settings.json)
d365fo config use --clear                     # back to plain settings.json
```

### Which profile is active

First match wins:

1. the global `--profile <name>` option (anywhere on the command line, also `--profile=<name>`; everything after a literal `--` is left alone),
2. the `D365FO_PROFILE` environment variable,
3. `D365FO_PROFILE` in a `.d365fo/settings.json` found from the working folder upwards (see below),
4. `D365FO_PROFILE` in the global `settings.json` (written by `d365fo config use <name>`).

`d365fo config current` and `d365fo config list` say which one is active and which of these selected it; `d365fo doctor` reports it as the first check.

### What a profile changes

- **Values:** a key in the profile file overrides the same key in `settings.json`; keys the profile does not set still fall through to `settings.json`. **Process environment variables still win over the profile** — if an older `d365fo init --persist-profile` left a `$env:D365FO_PACKAGES_PATH = …` block in your PowerShell `$PROFILE`, that value pins every profile. `d365fo doctor` warns about it (`config.profile (env overrides)`) and `d365fo config show` prints `env` as the source; remove the block to let profiles apply.
- **Index DB:** each profile gets its own default index, `profiles\<name>\d365fo-index.sqlite`. A `D365FO_INDEX_DB` in the global `settings.json` is deliberately **not** inherited by a profile (every non-profile `init --persist-profile` writes one, and inheriting it would make all environments share one index). Set `D365FO_INDEX_DB` in the profile file or the environment to choose another path.
- **Guardrail:** selecting a profile that does not exist (or has an invalid name) is a hard error — `PROFILE_NOT_FOUND` / `INVALID_PROFILE_NAME` — never a silent fallback to the global settings. Only `init`, `config`, `doctor`, `version` and `--help` still run, so you can create or inspect it.

### Commands

| Command | What it does |
|---|---|
| `d365fo --profile <name> init …` | Writes the profile file instead of `settings.json` (persisting is implied) and leaves your shell profile alone. `D365FO_PROFILE=<name>` + `init --persist-profile` does the same. |
| `d365fo config list` | All profiles, the active one, and why it is active. |
| `d365fo config show [name]` | Every setting with its resolved value and source (`env`, `profile:<name>`, `settings`, `default`). Secret-looking keys (`API_KEY`, connection strings) are masked. |
| `d365fo config use <name>` | Persists the default profile in `settings.json`; prints the `$env:D365FO_PROFILE='<name>'` alternative for a per-shell choice. `--create` makes an empty profile file first; `--clear` unsets the default. |
| `d365fo config current` | The active profile, its source, and the index DB it resolves to. |

All of them accept `--output json`.

### MCP server

`d365fo-cli-mcp` resolves settings through the same chain, so a profile can be pinned per MCP client — either `"env": { "D365FO_PROFILE": "contoso" }` in the client's server config or `"args": ["--profile", "contoso"]`. A missing profile makes the server exit at start-up with the same `PROFILE_NOT_FOUND` error instead of serving another environment's index.

### A profile per working folder

Put a `.d365fo/settings.json` in a repository (or any folder above where you work) to pick its profile:

```json
{ "D365FO_PROFILE": "contoso" }
```

The CLI and the MCP server look for it from the working folder upwards, the way git finds `.git`, and take the first one that sets `D365FO_PROFILE`. The walk stops below your home folder, so `~/.d365fo` (the global configuration folder on some systems) is never read as a working-folder file. Only `D365FO_PROFILE` is read from this file. Every other setting still comes from the profile itself. The flag and the environment variable win over it, and it wins over `d365fo config use`. A missing profile named there is the same hard `PROFILE_NOT_FOUND` error, and the message names the file. A file that cannot be read is `CONFIG_UNREADABLE`, unless the flag or the variable chooses the profile. The files are read once per process, so a running MCP server keeps the profile it started with.

Every JSON answer carries `"profile": { "name": "contoso", "from": "folder" }` (`from` is `flag`, `env`, `folder` or `settings`), so an agent can see which environment answered.

---

## Developer PowerShell in Visual Studio

VS Developer PowerShell is **Windows PowerShell 5.1** (`powershell.exe`), which reads a **different** `$PROFILE` than PowerShell 7 (`pwsh.exe`):

| Shell | Profile |
|---|---|
| Windows PowerShell 5.1 (VS Developer PowerShell) | `%USERPROFILE%\Documents\WindowsPowerShell\Microsoft.PowerShell_profile.ps1` |
| PowerShell 7+ (`pwsh`) | `%USERPROFILE%\Documents\PowerShell\Microsoft.PowerShell_profile.ps1` |

If you only set env vars in one profile, `d365fo doctor` will report different results from the other shell. **Use the JSON config file** (via `d365fo init --persist-profile`) to avoid this.

Alternatively, set variables at **machine scope** so they are inherited by every process:

```powershell
[System.Environment]::SetEnvironmentVariable(
    "D365FO_PACKAGES_PATH",
    "K:\AosService\PackagesLocalDirectory",
    [System.EnvironmentVariableTarget]::Machine)
```

---

## See also

- [SETUP.md](SETUP.md) — install and the `d365fo init` wizard.
- [TROUBLESHOOTING.md](TROUBLESHOOTING.md) — env var / profile disagreements and other failure modes.
- [ARCHITECTURE.md](ARCHITECTURE.md) — where the bridge and MCP variables plug in.
