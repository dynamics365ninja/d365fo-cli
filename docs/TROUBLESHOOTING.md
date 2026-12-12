<sub>[README](../README.md) › [Docs](README.md) › Troubleshooting</sub>

# 🩺 Troubleshooting

Common failure modes and their fixes. For installation details see [SETUP.md](SETUP.md).

---

## npm installation

| Symptom | Cause and fix |
|---|---|
| `d365fo` not recognized after `npm install -g` | npm's global folder is not on `PATH`. `npm config get prefix` names it (on Linux its `bin`); add it and open a new shell |
| PowerShell: `d365fo.ps1 cannot be loaded because running scripts is disabled` | The execution policy blocks npm's PowerShell shim. `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`, or call `d365fo.cmd` |
| An argument arrives cut off, or `%NAME%` is replaced | `d365fo.cmd` goes through `cmd.exe`. Call it from PowerShell or Git Bash, or pass the text through a file (`--source-file`, `--file`) |
| `The package @dynamics365ninja/d365fo-cli-<platform> … is not installed` | Installed with `--omit=optional`, or the platform download failed. `npm install -g d365fo-cli` again |
| `UPDATE_FAILED` / `UPDATE_INCOMPLETE` | Stop `d365fo daemon` and the editors running `d365fo-cli-mcp`, then `d365fo update` again |
| `NOT_GLOBAL_INSTALL` | The CLI sits in a project's `node_modules`; update it there with `npm install d365fo-cli@<version>` |
| After an update, a warning names a `.d365fo-cli-…` folder | A process still runs the old version. Restart it, then delete the folder |
| `doctor` warns on `install.path` | Two installations; a shell runs the first on `PATH`. Remove the one you do not want, for example the folder an earlier `install.ps1` added |

## Installer (`install.ps1` / `install.sh`)

### `d365fo` not recognized after the installer finishes

The installer adds its publish directory to the **User** `PATH` via the registry / shell profile, but the *current* shell process doesn't reread that until you open a new one. Open a new PowerShell/terminal window, or `Refresh-Path`-equivalent: `$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')` (bash: `source ~/.bashrc` / `~/.zshrc` / `~/.profile`, whichever the script appended to).

### `.NET SDK still not on PATH` / winget unavailable

D365FO VMs are Windows Server, where `winget` is often missing. The installer falls back to the official `dotnet-install.ps1`/`.sh` script (no admin rights needed, installs under `%LOCALAPPDATA%\Microsoft\dotnet` / `~/.dotnet`). If it still isn't found afterward, open a new shell first (see above) before assuming the install failed.

### Picked up the wrong existing checkout

The installer probes `$env:D365FO_CLI_DIR` / `$D365FO_CLI_DIR`, then `K:\d365fo-cli` (Windows) or `~/d365fo-cli`, and updates in place (`git pull --ff-only`) whichever it finds first. If you have a checkout elsewhere, set that env var before running the installer so it targets the right directory instead of cloning a second copy.

### `The type initializer for 'Microsoft.Data.Sqlite.SqliteConnection' threw an exception`

Also seen as `A parameterless default constructor ... is required for ... materialization`,
`Must add values for the following parameters: @v, @t`, or a `journal list` that reports zero
entries on a journal that plainly has some. All four are the same thing: a binary published
before the fix for [#182](https://github.com/dynamics365ninja/d365fo-cli/issues/182), where
trimming removed the reflection the SQLite provider, Dapper and `System.Text.Json` need, and
`PublishSingleFile` left the native `e_sqlite3` library outside the executable.

**Fix:** re-run the installer, or re-publish from a checkout that includes the fix. Nothing
about the publish command changes — the settings live in `src/D365FO.Cli/D365FO.Cli.csproj`
and `src/D365FO.Cli/TrimmerRootDescriptor.xml`, and CI now diffs a published build against an
ordinary one on every push (`scripts/smoke-published-cli.ps1`).

To confirm which one you are running, `d365fo models list --output json` on the fixed build
returns models rather than an error.

### `git pull --ff-only` failed

Local commits or a detached `HEAD` in the install directory diverge from `origin/main`. The installer won't merge or discard anything for you — resolve it yourself (`git status` in that directory), then re-run the installer.

---

## Package path patterns

The `D365FO_PACKAGES_PATH` environment variable (or `--packages <PATH>`) must point to the root of `PackagesLocalDirectory`. Common locations:

| Environment | Typical path |
|---|---|
| Cloud-hosted dev VM (Azure) | `K:\AosService\PackagesLocalDirectory` |
| Local Hyper-V devbox | `C:\AOSService\PackagesLocalDirectory` |
| Azure Files share (mounted) | `Z:\PackagesLocalDirectory` (drive letter varies) |
| Docker container | `/mnt/packages` (depends on volume mount) |
| UDE (primary — shared drive) | `K:\AosService\PackagesLocalDirectory` |
| UDE (extra — local laptop) | `C:\LocalMetadata\PackagesLocalDirectory` — set in `D365FO_CUSTOM_PACKAGES_PATH` |
| Custom override | Set `D365FO_PACKAGES_PATH` to any absolute path |

### UDE — two separate `PackagesLocalDirectory` folders

UDE setups split standard Microsoft metadata (on a shared drive) from your custom model XML (on the local laptop). The CLI supports this via `D365FO_CUSTOM_PACKAGES_PATH` or `--extra-packages`:

```powershell
# Environment variables (persist in $PROFILE)
$env:D365FO_PACKAGES_PATH         = 'K:\AosService\PackagesLocalDirectory'
$env:D365FO_CUSTOM_PACKAGES_PATH   = 'C:\LocalMetadata\PackagesLocalDirectory'
d365fo index extract

# — or — one-shot CLI flags
d365fo index extract `
    --packages       K:\AosService\PackagesLocalDirectory `
    --extra-packages C:\LocalMetadata\PackagesLocalDirectory
```

`D365FO_CUSTOM_PACKAGES_PATH` accepts semicolon- or comma-separated paths. Extra roots that don't exist are silently skipped. See [CUSTOM_EXTENSIONS.md — two package trees](CUSTOM_EXTENSIONS.md#two-package-trees-ude-and-split-setups) for the full walkthrough.

```sh
# PowerShell — set for the current session
$env:D365FO_PACKAGES_PATH = "K:\AosService\PackagesLocalDirectory"

# Persist across sessions (append to $PROFILE)
d365fo init --persist-profile
```

The CLI also accepts `--packages <PATH>` on every command as a one-shot override without touching the environment.

---

## Common extraction failures

### `PACKAGES_PATH_NOT_FOUND`

```
error: { "code": "PACKAGES_PATH_NOT_FOUND", "hint": "Set D365FO_PACKAGES_PATH or pass --packages <PATH>" }
```

Fix: set `D365FO_PACKAGES_PATH` or pass `--packages`. Verify the path exists: `Test-Path $env:D365FO_PACKAGES_PATH`.

### `PROFILE_NOT_FOUND` / `INVALID_PROFILE_NAME`

A [named profile](CONFIGURATION.md#named-profiles) is selected (by `--profile`, `$env:D365FO_PROFILE`, or `d365fo config use`), but its file does not exist or the name is invalid. Every command except `init`, `config`, `doctor` and `version` refuses to run, so it cannot fall back to another environment's settings. The message says which of the three selected it. Fix: `d365fo init --profile <name>` to create it, `d365fo config list` to see what exists, or `d365fo config use --clear` / `Remove-Item Env:D365FO_PROFILE` to go back to the plain `settings.json`.

### A profile is selected but paths still point at another environment

Process env vars outrank profiles. An older `d365fo init --persist-profile` wrote `$env:D365FO_PACKAGES_PATH = …` into your PowerShell `$PROFILE`. `d365fo config show` lists `env` as the source of those keys, and `d365fo doctor` warns with `config.profile (env overrides)`. Fix: delete the `# >>> d365fo-cli init` block from `$PROFILE` and open a new shell.

### Unicode characters in the path

Paths containing non-ASCII characters (accented letters, CJK, etc.) can cause the .NET file-system walker to throw `DirectoryNotFoundException` on certain Windows builds. Fix: move the packages directory to an ASCII-only path, or set a junction point:

```powershell
New-Item -ItemType Junction -Path "C:\D365Packages" -Target "K:\AosService\PackagesLocalDirectory"
$env:D365FO_PACKAGES_PATH = "C:\D365Packages"
```

### Locked AOT files during build

If Visual Studio is actively compiling when `index extract` runs, certain `.xml` files may be locked by `MSBuild`. The extractor skips locked files and records a warning in the extraction log. Run `index extract` again after the build completes:

```sh
d365fo index extract --model MyModel
d365fo index history --model MyModel   # confirm no extraction errors
```

### `d365fo build` fails with `MSB4062` / `MSB4019` before compiling anything

An `MSB…` code means MSBuild failed before the X++ compiler ran, so nothing in the log says
anything about your code:

```
error MSB4062: The "…BuildTasks.BuildTask" task could not be loaded from the assembly …
error MSB4019: The imported project "…BuildTasks.17.0.targets" was not found.
```

An `.rnrproj` imports `$(BuildTasksDirectory)\Microsoft.Dynamics.Framework.Tools.BuildTasks[.17.0].targets`
— defaulting to `%ProgramFiles(x86)%\MSBuild\Microsoft\Dynamics\AX` — and that file declares its
tasks by `AssemblyName`, so only an MSBuild that can resolve the Dynamics dev-tools assembly can
run them. The `msbuild.exe` first on `PATH` is normally
`C:\Windows\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe`, which cannot; `dotnet build` never can.

```sh
d365fo doctor --output json    # build.msbuild / build.dynamicsTools / build.xppProject / build.tooling
d365fo explain-error --file build.log --output json
```

**No MSBuild fixes this for an X++ project** (issue #211). Even the Visual Studio MSBuild
fails with `MSB4062`: the task assembly's dependencies (`Microsoft.VisualStudio.Shell.15.0`,
`Microsoft.VisualStudio.Interop`, …) resolve only inside `devenv`. Supplying them gets the task
loaded, and it then fails with a `NullReferenceException` in `BuildTask.ValidateAndGetModel`,
because it reads the model store through services only the Visual Studio package registers.
Copying assemblies into `%ProgramFiles(x86)%\MSBuild\Microsoft\Dynamics\AX` does not help either.

So `d365fo build` does not use MSBuild for X++. An `.rnrproj`, a solution that lists one, or
`--model <Name>` is compiled the way Visual Studio's *Build models* does it — `LabelC.exe`, then
`xppc.exe` from `<PackagesLocalDirectory>\bin`, writing to the package's `bin`/`Resources` folders
and `BuildModelResult.log` — and `data.engine` says `xppc`:

```sh
d365fo build --project MyModel.rnrproj --output json   # or --model MyModel
d365fo build --model MyModel --incremental             # changed elements only
```

An `MSB4062` now only appears with `--engine msbuild`. `d365fo doctor` separates the three
things that can be wrong:

| Check | Tells you |
|---|---|
| `build.msbuild` | which MSBuild would run for non-X++ projects, and why it is unfit (the .NET Framework one, SQL Server Management Studio's, or a Visual Studio without the dev tools) |
| `build.dynamicsTools` | whether any Visual Studio install carries the Dynamics 365 dev tools extension (`Microsoft.Dynamics.Framework.Tools.BuildTasks.17.0.dll`) |
| `build.xppProject` | whether an `.rnrproj` can be built from the CLI here — it can whenever `xppc.exe` is found |

The Visual Studio MSBuild is chosen by `vswhere`, preferring an install with the dev tools and
never SQL Server Management Studio's. Override it with `--msbuild <path>` or
`D365FO_MSBUILD_PATH`.

### `d365fo sync` fails with `SYNC_ENGINE_NOT_FOUND`

`SyncEngine.exe` is in `<PackagesLocalDirectory>\bin`. A OneBox does not put that folder on
`PATH`, and you do not need to add it. `sync` looks in this order:

1. `--tool <path>`
2. `D365FO_SYNCENGINE_PATH`
3. `<D365FO_PACKAGES_PATH>\bin`
4. `C:\AosService\PackagesLocalDirectory\bin`, then the same folder on `K:` and `J:` (older images)
5. `PATH`

The error lists every path it tried. Set `D365FO_PACKAGES_PATH` (`d365fo init`), or point
`D365FO_SYNCENGINE_PATH` at the exe. `sync` passes `-metadatabinaries` (the packages root) and a
Windows-authentication `-connect` for the server and database in the AOS `web.config`
(`DataAccess.DbServer`, `DataAccess.Database`), else `localhost` / `AxDB`. Override them with
`--packages`, `--server` and `--database`. A partial sync needs `--table <Name>`; `--full` syncs
everything.

### `.NET 4.8 bridge not found` on non-Windows systems

The `D365FO.Bridge` child process requires the .NET Framework 4.8 runtime, which is Windows-only. On Linux the bridge is unavailable and the CLI falls back to the SQLite index automatically:

```
warning: bridge unavailable on this platform; falling back to index
```

This is expected behaviour — the index still serves `search`, `get`, `find`, and `generate` commands. `find refs --xref` does not need the bridge: it queries `DYNAMICSXREFDB` directly (see [find refs --xref fails](#find-refs---xref-fails-with-xref_unavailable)).

---

## Extraction is slow

`index extract` spends far more time writing than parsing, so "slow" almost always means the
database rather than the AOT XML. Measure before changing anything — and measure against a
**copy** of the index, so a benchmark run cannot disturb the one your agent is using.

### Benchmark a single model

`--model` limits the run to one model folder and `--output json` reports where its time went:

```powershell
Copy-Item "$env:LOCALAPPDATA\d365fo-cli\d365fo-index.sqlite" "$env:TEMP\bench.sqlite"
d365fo index extract --model RentalManagement --db "$env:TEMP\bench.sqlite" --output json
```

```json
"perModel": [
  { "model": "RentalManagement", "classes": 906, "elapsedMs": 13283, "parseMs": 1326, "writeMs": 11957 }
]
```

| Field | What it covers | What it scales with |
|---|---|---|
| `parseMs` | Walking and parsing the model's AOT XML | The model. A 906-class model parses in ~1.3 s |
| `writeMs` | `ApplyExtract` — clearing the model's rows and re-inserting them | The **database**, not the model |

Run the same model two or three times: the first run pays for a cold page cache. A model that is
cheap on its own but expensive inside a full run is the signature of a cost that grows with
database size — that is `writeMs`, and it is where every extraction slowdown found so far has
lived.

### Benchmark a handful of models

A single model will not show costs that only appear across models (WAL growth, checkpointing).
For that, build a packages root of junctions to the few packages you want and point `--packages`
at it — the extractor treats it as a normal `PackagesLocalDirectory`:

```powershell
$root = "$env:TEMP\bench-packages"
New-Item -ItemType Directory -Force $root | Out-Null
'RentalManagement','TaxEngine','GeneralLedger' | ForEach-Object {
    cmd /c mklink /J "$root\$_" "$env:D365FO_PACKAGES_PATH\$_"
}
d365fo index extract --packages $root --db "$env:TEMP\bench.sqlite" --output json
```

Junctions need no admin rights, and removing one must be done with `cmd /c rmdir` (or
`Remove-Item` without `-Recurse`) so the delete does not follow the link into the real
`PackagesLocalDirectory`.

### Reference numbers

Measured on a 751 MB index (203 models, 60k classes, 525k methods, 1.4M labels) on the schema
these numbers were taken at:

| Sample | Time |
|---|---|
| 76-class model, write phase | ~1.4 s |
| 906-class model, write phase | ~12 s |
| Ten mid-size models, end to end | ~60 s |

If your `writeMs` is several times these for a comparable model, something is scanning.

### When `writeMs` is out of proportion to the model

Almost always a missing index — the per-model re-extract filters by `ModelId` and by parent keys,
and foreign keys are enforced, so an unindexed column turns a delete into a full table scan (for
foreign keys, one scan *per deleted parent row*). Check the plan for the delete you suspect:

```sql
EXPLAIN QUERY PLAN DELETE FROM Forms WHERE ModelId = 161;
```

`SEARCH ... USING INDEX` is fine. `SCAN <table>` is the bug — including a `SCAN` of a *child*
table, which is the foreign-key check rather than anything in the statement itself.

`SchemaIndexCoverageTests` guards this: it derives from the live schema, via `pragma_table_info`
and `pragma_foreign_key_list`, that every `ModelId`, every parent key the re-extract deletes by,
and every foreign-key child column is indexed. A new table or foreign key that misses one fails
the test suite rather than quietly slowing extraction down.

---

## SQLite WAL-mode locking

The index uses WAL (Write-Ahead Logging) mode for concurrent reads. You may see these files alongside the main database:

```
d365fo-index.sqlite
d365fo-index.sqlite-wal      ← in-progress transactions
d365fo-index.sqlite-shm      ← shared memory for WAL
```

**Symptom:** `d365fo index extract` hangs or returns `DATABASE_LOCKED`.

**Cause:** Two writers accessing the database simultaneously — typically a `daemon` process and a manual `index extract` running at the same time.

**Fix:**

1. Stop any running daemon: `d365fo daemon stop`
2. Stop any running `d365fo-cli-mcp` process.
3. Delete stale WAL sidecars **only when no process is using the database**:
   ```sh
   # PowerShell
   Remove-Item "$env:LOCALAPPDATA\d365fo-cli\d365fo-index.sqlite-wal" -ErrorAction SilentlyContinue
   Remove-Item "$env:LOCALAPPDATA\d365fo-cli\d365fo-index.sqlite-shm" -ErrorAction SilentlyContinue
   ```
4. Re-run extraction, then optimise: `d365fo index optimize`

`index optimize` runs `PRAGMA wal_checkpoint(TRUNCATE)` + `VACUUM` + `ANALYZE`: it compacts the WAL, reclaims the space that the delete-and-reinsert extract cycle frees, and refreshes the query planner's statistics. Schedule it periodically in CI.

---

## Bridge child process issues

**Symptom:** Commands that normally use the bridge (`get table`) return stale or incomplete data, or `_source: "index"` when you expect `"bridge"`.

**Checklist:**

| Check | Command |
|---|---|
| Is the bridge enabled? | `echo $env:D365FO_BRIDGE_ENABLED` — must be `1` or `true` |
| Is `D365FO_BIN_PATH` set? | Must point to the D365FO binaries folder (contains `Microsoft.Dynamics.Ax.Xpp.Support.dll`) |
| Is the bridge executable present? | `d365fo doctor` → `bridge.executable`. Without `D365FO_BRIDGE_PATH` it is looked for next to `d365fo.exe` and in `..\D365FO.Bridge\` — where `install.ps1` puts it (`%LOCALAPPDATA%\d365fo-cli\D365FO.Bridge\`). Missing after an older install: re-run `install.ps1`, or `dotnet publish src\D365FO.Bridge -c Release -o "$env:LOCALAPPDATA\d365fo-cli\D365FO.Bridge"` |
| `bridge.version` warns that the bridge and the CLI are different builds | The CLI and the bridge must come from the same revision. If `D365FO_BRIDGE_PATH` is set (in `settings.json` or the environment), it points at a bridge built earlier, typically `src\D365FO.Bridge\bin\Release\net48\` of a checkout that has since been updated. Either remove `D365FO_BRIDGE_PATH` so the bridge installed beside the CLI is used, or rebuild the one it names: `dotnet build src\D365FO.Bridge -c Release` in that checkout ([#371](https://github.com/dynamics365ninja/d365fo-cli/issues/371)). Without `D365FO_BRIDGE_PATH`, re-run `install.ps1` |
| Is the target platform Windows? | Bridge is Windows-only; non-Windows always falls back |

Bridge startup errors are written to stderr. Capture them:

```powershell
d365fo get table CustTable --output json 2>bridge-stderr.txt
```

Common message: `Assembly not found: Microsoft.Dynamics.Ax.Xpp.Support`. Fix: ensure `D365FO_BIN_PATH` points to the correct version of the D365FO binaries.

**`XREF_UNAVAILABLE … 0 rows for module X`.** The cross-reference database has never seen the module that
declares the symbol. The compiler writes it only when a build asks (`xppc -xref`), and neither a UDE nor a
`pac` deployment does, so a custom model is missing until you run `d365fo build --model <Model> --xref`
(MCP: `sdlc action=build xref=true`). The build takes longer with it, so it is opt-in.

**A reference query timed out.** A bare name is matched as a substring of every path in the database, which
on a database holding the whole standard application takes tens of seconds. The direct query allows it the
database's own 30 s command timeout; the bridge fallback allows 60 s, above the bridge's connect and command
timeouts, so a slow query ends with the database's error rather than an anonymous timeout. A qualified `Owner.member` is an exact match and much faster.

---

## `find refs --xref` fails with `XREF_UNAVAILABLE`

`--xref` queries `DYNAMICSXREFDB` directly, then — when `D365FO_BRIDGE_ENABLED=1` — through the
bridge; the error carries the reason from each. It never falls back to the text scan, which is a
different and less complete answer: drop `--xref` to ask for that on purpose.

| Reason in the message | Fix |
|---|---|
| `A network-related or instance-specific error` / `server was not found` | Not on the VM that hosts the database, or SQL Server is not running. Set `D365FO_XREF_CONNECTIONSTRING` to reach it. The bridge fallback is skipped for this one: it reads the same server. For LocalDB see below. |
| `Login failed` | The default uses integrated auth (the signed-in Windows user). Grant that user read access, or put credentials in the connection string. |
| `Cannot open database "DYNAMICSXREFDB"` | The database has not been created: build once in Visual Studio with *Build cross reference data* enabled. |
| `TypeLoadException` with no message | A published CLI up to 0.3.1 on Windows, or one built from source before this fix. Update `d365fo`. |
| `certificate chain was issued by an authority that is not trusted` | The connection string sets `Encrypt=True`/`Strict`; use `Encrypt=Optional` or add `TrustServerCertificate=True` for a local self-signed certificate. |

The answer is only as fresh as the last build with cross-references enabled. Code written since
is not in it: `index sync <model>` and the text scan see it.

### LocalDB (`Server=(LocalDB)\MSSQLLocalDB`, the UDE default)

LocalDB stops when it has been idle and starts again on the next connection, which can take tens of
seconds. Two states make `--xref` fail with `server was not found`:

- **Starting.** The first connection after an idle stop timed out. Ask again.
- **Wedged.** `SqlLocalDB info MSSQLLocalDB` says `Stopped` and `SqlLocalDB start MSSQLLocalDB`
  fails with *SQL Server process failed to start*, because a process of the previous run still
  holds the instance. `SqlLocalDB stop MSSQLLocalDB` clears it, and the next connection starts it.
  `find refs --xref --repair-localdb` does that itself: on this error it runs `SqlLocalDB stop` and
  `SqlLocalDB start`, asks once more and reports `recovered: true` with the time it took.
  `D365FO_XREF_LOCALDB_RECOVER=1` turns it on for every query, MCP included. It is off by default
  because stopping the instance affects every other tool that uses it.

`d365fo doctor` shows the state ahead of a query: `xref.reachable` reads `SqlLocalDB info` and
does not open a stopped instance, and `xref.populated` names each custom model the database has no
rows for.

A UDE platform update attaches a new, empty cross-reference database (`XRef_<env><version>`). Point
`D365FO_XREF_CONNECTIONSTRING` at it and rebuild the custom models with `build --model <Model> --xref`.

---

## Label language detection

### Expected language code format

Label files follow the pattern `<File>.<lang-tag>.label.txt` (e.g. `ApplicationCommon.en-US.label.txt`, `ApplicationCommon.cs-CZ.label.txt`). Language codes use IETF BCP 47 format (`en-US`, `cs-CZ`, `de-DE`, not `en`, `cs`, `de`).

### Limiting which languages get indexed

There is no `--languages` flag on `index extract` — the language list comes from `D365FO_LABEL_LANGUAGES` (default `en-us`), read the same way as every other setting: env var → `settings.json` → default. Extraction indexes only the languages named there (faster, smaller index than indexing every `.label.txt` file found):

```sh
d365fo init --label-languages en-us,cs-CZ --persist-profile   # writes D365FO_LABEL_LANGUAGES + reruns nothing
d365fo index extract                                          # picks it up; extract always re-populates, no --force
```

Or set it directly for one session: `$env:D365FO_LABEL_LANGUAGES = "en-us,cs-CZ"` before running `index extract`.

### Label not found after extraction

If `d365fo labels resolve @SYS12345 --lang cs-CZ` returns `LABEL_NOT_FOUND`:

1. Check the language code is correct: `d365fo index status --output json` lists indexed languages under `data.languages`.
2. Add it to `D365FO_LABEL_LANGUAGES` (see above) and re-run `d365fo index extract` — extraction is idempotent and always reprocesses every model, so no `--force` is needed (that flag exists only on `index refresh`).
3. Verify the label file exists on disk: `Get-ChildItem $env:D365FO_PACKAGES_PATH -Recurse -Filter "*.cs-CZ.label.txt"`.

---

## Schema migration

### When the index was built with an older schema version

The CLI auto-migrates the schema on first connection via `EnsureSchema()`. This is safe and additive — it never drops existing data.

The migration is applied automatically on first connection and is always additive:

- New columns are added via `ALTER TABLE … ADD COLUMN` with safe defaults (`NULL` or `0`).
- New tables (e.g. `BusinessEvents`, `SecurityPolicies`, `ConfigurationKeys`, `Tiles`) are created empty.
- New virtual tables (e.g. the `MethodSourceFts` method-body index) are created empty.
- Lint flag columns (`HasInsertInLoop`, `HasNestedSelect`, etc.) default to `0` in existing rows.

After migration, newly added columns are empty until you re-extract — `index extract` has no `--force` flag (that's `index refresh` only), but it doesn't need one: every run reprocesses every model and replaces its rows:

```sh
d365fo index extract    # re-populate all models with new columns
```

The opt-in method-body index stays empty until you re-extract *with the flag*:

```sh
d365fo index extract --index-source   # backfill MethodSourceFts too
```

From schema v20 the index remembers which models were extracted with `--index-source`
(`Models.SourceIndexed`). Upgrading an older index marks every model that already has rows in
`MethodSourceFts`, so the first refresh after the upgrade keeps them. A refresh without the flag
used to clear them; if `find refs` lost a model's hits that way, re-run
`d365fo index refresh --model <Model> --force --index-source` once.

### When to use `index build` vs `index extract`

| Command | What it does | When to use |
|---|---|---|
| `index build` | Creates the SQLite schema (no data) | First time only, or after `index drop` |
| `index extract` | Walks AOT XML and populates the database | After build, after `--force`, or to pick up new objects |
| `index refresh` | Incremental: re-extracts only changed models | Routine use — after editing XML files |
| `index optimize` | WAL checkpoint + ANALYZE | Periodically, or after a large extraction |

If you see `NO_INDEX` errors, run `index build` then `index extract`. If data is stale but the schema is intact, run `index refresh` or `index refresh --force`.

---

## Form pattern gate

### `FORM_PATTERN_VIOLATION` on `generate form`

The generated form failed the structural pattern self-test (rules FP001–FP005,
FP007). The error message lists each violation with its tree path and a fix.

1. `d365fo form-pattern spec <Pattern> --output json` — see the required
   structure (control types, order, allowed sub-patterns).
2. Adjust the `generate form` flags (`--pattern`, `--table`, `--lines-table`,
   `--section`) and retry.
3. After hand edits, re-check with
   `d365fo form-pattern validate <file> --output json` (exit 2 = errors).

To bypass the gate deliberately (e.g. replicating a legacy form), set
`D365FO_FORM_PATTERN_ENFORCE=false` for that invocation. Warnings
(FP006, FP008–FP010, version drift) never block — they surface in the
`warnings` array of the JSON envelope.

### `FP002: version X is newer than the catalog's Y`

A platform update introduced a newer `PatternVersion` than the built-in catalog
knows. This is a warning, not an error — verify the form opens in Visual Studio
and report it so the catalog's version list can be updated.

---

## Copilot isn't finding the instruction files

### "I set `D365FO_WORKSPACE_PATH` / `D365FO_CUSTOM_PACKAGES_PATH` but Copilot still doesn't use the Skills"

These are two completely unrelated concepts that happen to share the word "workspace":

| Term | What it controls |
|---|---|
| `D365FO_WORKSPACE_PATH`, `D365FO_PACKAGES_PATH`, `D365FO_CUSTOM_PACKAGES_PATH` (CLI env vars) | Where the `d365fo` CLI indexes metadata from / writes scaffolded output to |
| The folder/`.sln` open in Visual Studio or VS Code ("workspace" in the IDE sense) | Where Copilot looks for `.github/skills/d365fo-cli/SKILL.md` |

No `D365FO_*` environment variable or `settings.json` entry has any effect on Copilot's skill discovery — it never reads CLI configuration. Visual Studio looks for `.github/skills/` at what it takes to be the repository root — in practice the solution folder; it does not walk up to parent folders, so a copy one level above the `.sln` is invisible. With a D365FO solution, whose project items live under `PackagesLocalDirectory`, Copilot can take another folder as its workspace and miss the solution-folder copy altogether ([#345](https://github.com/dynamics365ninja/d365fo-cli/issues/345)): when it tries to open `SKILL.md` with its own file tools and cannot, that is the likely case, not a proven one. If the personal skill (`d365fo skills install --personal --for copilot`) is not picked up either, suspect the Visual Studio or Copilot build instead: Microsoft documents skills only for VS 2026 18.5+, and VS 2022 17.14 support was verified on a single machine. Update both, or use the `.instructions.md` layout.

The personal skills folder sidesteps the question — VS reads it for every solution:

```powershell
d365fo skills install --personal --for copilot
```

Fix, in order:

1. Confirm which folder is actually open in the editor (Visual Studio: the folder holding the `.sln`; VS Code: File → Open Folder).
2. Re-run `Install-D365FoCopilotSkills.ps1` targeting that exact folder as `-XppRepo` — not the `D365FO_WORKSPACE_PATH` / `D365FO_CUSTOM_PACKAGES_PATH` value, and not a parent folder.
3. Restart Visual Studio: skills are discovered on solution load. Then ask in Copilot Chat **Agent** mode — chat mode without agent tools does not load skills.
4. Several solutions under one parent, or the solution-folder copy is still not picked up? Install it as a personal skill, which applies to every solution but stays on your machine:

   ```powershell
   d365fo skills install --personal --for copilot
   ```

   For teammates, the repository copy (installed once per solution folder, `.github/` committed) still travels with the code.

5. Verify. VS 2026 18.12+: **AI Customization → Skills** lists every discovered skill; 18.6–18.11: the skills panel (Tools icon in Copilot Chat). VS 2022 has no such panel — ask something D365FO-shaped and check that Copilot names `d365fo-cli` in its reply; force it with *"use the d365fo-cli skill"*. VS Code: type `/skills`, and check `chat.useAgentSkills` is enabled.
6. Still nothing on an older Copilot build? Use the glob-scoped layout, which needs no skill support: copy all of `skills/copilot/*.instructions.md` into `<SolutionFolder>\.github\instructions\` — `d365fo-cli.instructions.md` is the always-on rule canon, the rest attach by glob — and remove `.github\skills\d365fo-cli\` so the canon is not loaded twice, and enable **Tools → Options → GitHub → Copilot → Copilot Chat → Enable custom instructions**. The two layouts coexist; `.github/copilot-instructions.md` is retired and can be deleted if an older install left one behind.

---

## MCP tool count and token budget

### How many tools are exposed

The MCP adapter (`d365fo-cli-mcp`) exposes **32 consolidated, discriminator-based tools** covering the CLI search, get, find, generate, and analyze surface (a single tool dispatches on a `type` / `objectType` / `mode` / `action` / `domain` / `include` field). Each tool definition is included in the model context on every turn.

### Reducing token usage

The primary way to reduce token cost is to use the CLI directly instead of the MCP adapter:

| Approach | Cost per turn |
|---|---|
| MCP adapter (32 consolidated tools) | ~13 600 tokens injected into every turn |
| CLI + lazy-loaded Skills | ~170 tokens — one shell tool definition |

See [TOKEN_ECONOMICS.md](TOKEN_ECONOMICS.md) for the full analysis.

### Using targeted search instead of `search any`

`search any` UNIONs every indexed kind, which returns many results and uses more tokens. Prefer targeted commands when you know the object type:

```sh
# Broad — returns hits across all kinds
d365fo search any CustCustom --output json

# Targeted — only tables; fewer results, cheaper
d365fo search table CustCustom --output json

# Batch — multiple targeted lookups in one process call
d365fo search batch CustTable SalesTable CustAccount --output json
```

`--limit N` (default 25) caps result set size on every search command.

---

## See also

- [SETUP.md](SETUP.md) — install, configure, connect an AI agent.
- [EXAMPLES.md](EXAMPLES.md) — one worked example per command.
- [ARCHITECTURE.md](ARCHITECTURE.md) — index schema, lint rules, the daemon.
- [CONFIGURATION.md](CONFIGURATION.md) — every env var and the JSON config file.
