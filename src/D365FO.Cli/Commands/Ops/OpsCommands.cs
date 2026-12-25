using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Ops;
using Spectre.Console;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

internal enum DoctorSeverity { Ok, Warn, Fail }

internal sealed record DoctorCheck(string Name, bool Ok, string? Detail, string Severity);

public sealed class DoctorCommand : Command<DoctorCommand.Settings>
{
    public sealed class Settings : D365OutputSettings { }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var cfg = D365FoSettings.FromEnvironment();
        var checks = new List<DoctorCheck>();

        void Add(string name, DoctorSeverity severity, string? detail = null)
        {
            // `Ok` stays true for Ok + Warn to preserve back-compat with
            // callers that only key off the boolean. Hard failures (Fail)
            // are the only ones that flip the overall doctor result.
            var ok = severity != DoctorSeverity.Fail;
            checks.Add(new DoctorCheck(name, ok, detail, severity.ToString().ToLowerInvariant()));
        }

        // Which named profile (issue #210) the rest of these checks resolved
        // against — the first thing to look at when a command hits the wrong
        // environment. A selected-but-missing profile fails here instead of at
        // the entry point, so doctor stays usable for diagnosing exactly that.
        var profile = D365FoProfiles.GetActive();
        if (D365FoSettings.CheckConfigFiles() is { } configError)
            Add("config.file", DoctorSeverity.Fail, $"{configError.Message} {configError.Hint}");

        var profileError = D365FoProfiles.CheckActive();
        if (profile is null)
        {
            Add("config.profile", DoctorSeverity.Ok,
                $"none (global settings: {D365FoSettings.GetDefaultConfigPath()})");
        }
        else
        {
            Add("config.profile",
                profileError is null ? DoctorSeverity.Ok : DoctorSeverity.Fail,
                profileError is null
                    ? $"{profile.Name} (from {profile.SourceLabel}) — {profile.FilePath}"
                    : $"{profileError.Message} {profileError.Hint}");

            // Env vars outrank the profile by design, so a leftover
            // `init --persist-profile` block in $PROFILE silently pins those keys.
            if (profileError is null)
            {
                var shadowed = ConfigCommandSupport.KnownKeys
                    .Where(k => D365FoProfiles.Load(profile.Name).ContainsKey(k)
                                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k)))
                    .ToArray();
                if (shadowed.Length > 0)
                    Add("config.profile (env overrides)", DoctorSeverity.Warn,
                        $"Process env vars override profile '{profile.Name}' for: {string.Join(", ", shadowed)}. Remove them (e.g. the d365fo-cli block in your shell profile) to let the profile apply.");
            }
        }

        Add("config.databasePath resolvable",
            string.IsNullOrEmpty(cfg.DatabasePath) ? DoctorSeverity.Fail : DoctorSeverity.Ok,
            cfg.DatabasePath);

        Add("config.packagesPath set",
            string.IsNullOrEmpty(cfg.PackagesPath) ? DoctorSeverity.Fail : DoctorSeverity.Ok,
            cfg.PackagesPath ?? "Set D365FO_PACKAGES_PATH or use --packages.");

        Add("config.customPackagesPaths",
            cfg.WritablePackagesPaths.Count == 0 ? DoctorSeverity.Warn : DoctorSeverity.Ok,
            cfg.WritablePackagesPaths.Count == 0
                ? "not set (optional — set D365FO_CUSTOM_PACKAGES_PATH to your git repo for `generate --install-to`)."
                : string.Join(", ", cfg.WritablePackagesPaths));

        if (cfg.ReadOnlyPackagesPaths.Count > 0)
        {
            var gone = cfg.ReadOnlyPackagesPaths.Where(p => !Directory.Exists(p)).ToList();
            Add("config.readOnlyPackagesPaths", gone.Count > 0 ? DoctorSeverity.Warn : DoctorSeverity.Ok,
                string.Join(", ", cfg.ReadOnlyPackagesPaths) + " (read, never written)"
                + (gone.Count > 0 ? $". Not found: {string.Join(", ", gone)}." : ""));
        }

        // Surface usage of the deprecated pre-rename env var so users migrate.
        var legacyCustom = D365FoSettings.Resolve("D365FO_EXTRA_PACKAGES_PATH");
        var newCustom = D365FoSettings.Resolve("D365FO_CUSTOM_PACKAGES_PATH");
        if (!string.IsNullOrWhiteSpace(legacyCustom))
        {
            Add("config.customPackagesPaths (deprecated env var)",
                DoctorSeverity.Warn,
                string.IsNullOrWhiteSpace(newCustom)
                    ? "D365FO_EXTRA_PACKAGES_PATH is deprecated; rename it to D365FO_CUSTOM_PACKAGES_PATH (still honored as a fallback for now)."
                    : "D365FO_EXTRA_PACKAGES_PATH is set but ignored because D365FO_CUSTOM_PACKAGES_PATH takes precedence; remove the old variable.");
        }

        Add("config.workspacePath",
            DoctorSeverity.Ok,
            cfg.WorkspacePath ?? "not set (optional — only needed for `generate --out <PATH>` outside Packages).");

        // A UDE moves to a new platform about every two weeks, and a profile still pointing at the old
        // one reads packages that are gone or soon will be. No row on a machine without XPP configs.
        if (PlatformCommandSupport.CurrentStatus().DoctorLine() is { } platformLine)
            Add("platform.xppConfig (UDE platform version)",
                platformLine.Warn ? DoctorSeverity.Warn : DoctorSeverity.Ok,
                platformLine.Detail);

        Add("index db exists",
            File.Exists(cfg.DatabasePath) ? DoctorSeverity.Ok : DoctorSeverity.Fail,
            File.Exists(cfg.DatabasePath) ? null : "Run 'd365fo index build'.");

        Add("runtime", DoctorSeverity.Ok, $".NET {Environment.Version} on {Environment.OSVersion.Platform}");

        Add("platform.windows (build/sync/bp require it)",
            OperatingSystem.IsWindows() ? DoctorSeverity.Ok : DoctorSeverity.Warn,
            OperatingSystem.IsWindows() ? null : "Non-Windows host: write-ops (build, sync, bp, test) are unavailable.");

        var install = Installation.Detect(AppContext.BaseDirectory);
        Add("install", DoctorSeverity.Ok,
            $"{install.ToString().ToLowerInvariant()}: {AppContext.BaseDirectory}"
            + (install == InstallKind.Npm && OperatingSystem.IsWindows()
                ? " — `d365fo.cmd` expands %VAR% and cuts an argument at a line break; pass such text from PowerShell or Git Bash, or through a file."
                : ""));

        // Two installations leave a shell running whichever comes first on PATH, and an update
        // that only touches the other one looks like it did nothing.
        var onPath = Installation.FindOnPath(Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows());
        var shadowing = onPath.Count > 1
                        || (onPath.Count == 1 && !Installation.Starts(onPath[0], AppContext.BaseDirectory));
        Add("install.path",
            shadowing ? DoctorSeverity.Warn : DoctorSeverity.Ok,
            onPath.Count == 0
                ? "d365fo is not on PATH"
                : !shadowing
                    ? onPath[0].Command
                    : "PATH finds, in order: "
                      + string.Join(", ", onPath.Select(c => c.Command
                          + (Installation.Starts(c, AppContext.BaseDirectory) ? " (this one)" : "")))
                      + ". A shell runs the first. Keep one installation, or remove the others from PATH.");

        // Being on Windows is not the same as having a working X++ toolchain, and answering
        // "is build tooling functional here?" with an OS check is how a broken MSBuild reached
        // the user as an unexplained MSB4062 (issue #207). Probe the tools themselves.
        if (OperatingSystem.IsWindows())
        {
            var msbuild = BuildTooling.ResolveMsBuild(null);
            Add("build.msbuild (d365fo build)",
                msbuild.Ok ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                msbuild.Ok
                    ? $"{msbuild.Path} (from {msbuild.Source})"
                    : msbuild.Path is null
                        ? msbuild.Problem
                        : $"{msbuild.Path} (from {msbuild.Source}) — {msbuild.Problem}");

            var targets = BuildTooling.ResolveDynamicsTargets();
            Add("build.dynamicsTargets (X++ MSBuild tasks)",
                targets.Ok ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                targets.Ok ? targets.Path : targets.Problem);

            // Issue #211 asks doctor to tell three things apart: an unsuitable MSBuild host
            // (build.msbuild above), a missing build-task dependency chain (this line), and
            // whether an X++ project can be built at all (build.xppProject below).
            var vs = BuildTooling.InstallFor(msbuild.Path);
            Add("build.dynamicsTools (Dynamics 365 dev tools extension)",
                vs?.DynamicsTools is not null ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                vs?.DynamicsTools is not null
                    ? $"{vs.DynamicsTools} (in {vs.InstallPath})"
                    : $"No Visual Studio install carries {BuildTooling.DynamicsBuildTasksAssembly}, so the X++ MSBuild tasks cannot load anywhere (MSB4062). Install the Dynamics 365 dev tools extension to work on projects in Visual Studio.");

            var xppc = BuildTooling.ResolvePackageBinTool("xppc.exe", cfg.PackagesPath);
            Add("build.xppProject (d365fo build on an .rnrproj)",
                xppc.Ok ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                xppc.Ok
                    ? $"compiled with LabelC.exe + {xppc.Path}. MSBuild cannot build an .rnrproj outside Visual Studio (its tasks need the IDE's metadata services), so `d365fo build` does not use it for X++ projects."
                    : $"xppc.exe is not available ({xppc.Problem}), and MSBuild cannot build an .rnrproj outside Visual Studio: X++ projects cannot be built from the CLI here.");

            foreach (var exe in BuildTooling.PackageBinTools)
            {
                // SyncEngine has its own lookup (override, OneBox roots, PATH) — report what `sync` would run.
                var t = exe.Equals("SyncEngine.exe", StringComparison.OrdinalIgnoreCase)
                    ? BuildTooling.ResolveSyncEngine(null, cfg.PackagesPath).Tool
                    : BuildTooling.ResolvePackageBinTool(exe, cfg.PackagesPath);
                Add($"build.tooling ({exe})",
                    t.Ok ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                    t.Ok ? t.Path : t.Problem);
            }
        }

        // Bridge — required for `generate --install-to <Model>` and `find refs --xref`.
        // Reports Warn (not Fail) when missing because read-only operations work
        // without it via the SQLite index. Resolved via the unified config chain
        // (env var → settings.json) so a value set in settings.json is honored.
        var bridgeEnabled = D365FoSettings.ResolveFlag("D365FO_BRIDGE_ENABLED");
        Add("bridge.enabled (required for `generate --install-to`)",
            bridgeEnabled ? DoctorSeverity.Ok : DoctorSeverity.Warn,
            bridgeEnabled
                ? "D365FO_BRIDGE_ENABLED=1"
                : "Set D365FO_BRIDGE_ENABLED=\"1\" (quoted in settings.json) to enable model installs.");

        if (bridgeEnabled)
        {
            var bridgeExe = BridgeOptions.ResolveExecutable(
                D365FoSettings.Resolve("D365FO_BRIDGE_PATH"));
            Add("bridge.executable",
                bridgeExe is null
                    ? (OperatingSystem.IsWindows() ? DoctorSeverity.Fail : DoctorSeverity.Warn)
                    : DoctorSeverity.Ok,
                bridgeExe ?? "D365FO.Bridge.exe not found next to d365fo.exe or in ..\\D365FO.Bridge\\. " +
                    "Re-run install.ps1 (it builds the bridge), or run `dotnet publish src\\D365FO.Bridge -c Release` " +
                    "and set D365FO_BRIDGE_PATH to the D365FO.Bridge.exe it produces.");

            // The CLI and the bridge ship from one source revision; the JSON protocol
            // between them is not versioned, so a stale bridge shows up as odd failures.
            if (bridgeExe is not null)
            {
                string? bridgeVersion = null;
                try { bridgeVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(bridgeExe).ProductVersion; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* reported as unknown */ }
                var sameBuild = bridgeVersion is not null
                    && ProductVersion.SameBuild(ProductVersion.Informational, bridgeVersion);
                var overridden = string.Equals(
                    bridgeExe, D365FoSettings.Resolve("D365FO_BRIDGE_PATH"), StringComparison.OrdinalIgnoreCase);
                Add("bridge.version",
                    sameBuild ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                    sameBuild
                        ? bridgeVersion
                        : $"The bridge is {bridgeVersion ?? "of an unknown version"} and the CLI is " +
                          $"{ProductVersion.Informational}. " +
                          (overridden
                              ? "D365FO_BRIDGE_PATH points the CLI at it. Remove that setting to use the bridge installed with the CLI, " +
                                "or rebuild this one from the same checkout as the CLI: `dotnet build src\\D365FO.Bridge -c Release`."
                              : "Rebuild both from the same revision (update the installation)."));
            }

            // Mirror the bridge's own resolution (MetadataBootstrap.ResolveBinPath):
            // D365FO_BIN_PATH when set, otherwise <D365FO_PACKAGES_PATH>\bin.
            var binPath = D365FoSettings.Resolve("D365FO_BIN_PATH");
            var binSource = "D365FO_BIN_PATH";
            if (string.IsNullOrWhiteSpace(binPath) && !string.IsNullOrEmpty(cfg.PackagesPath))
            {
                binPath = Path.Combine(cfg.PackagesPath, "bin");
                binSource = "D365FO_PACKAGES_PATH\\bin";
            }
            var binOk = !string.IsNullOrWhiteSpace(binPath) && Directory.Exists(binPath);
            Add("bridge.binPath",
                binOk ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                binOk
                    ? $"{binPath} (from {binSource})"
                    : "Set D365FO_BIN_PATH to the folder containing Microsoft.Dynamics.AX.Metadata.*.dll (e.g. <PackagesLocalDirectory>\\bin).");
        }

        // Index freshness — the index is the single source of truth for
        // grounding, but only while it reflects the current workspace.
        if (File.Exists(cfg.DatabasePath) && !string.IsNullOrEmpty(cfg.PackagesPath))
        {
            try
            {
                var repo = RepoFactory.Create();
                var roots = new List<string> { cfg.PackagesPath! };
                roots.AddRange(cfg.CustomPackagesPaths);
                var staleness = D365FO.Core.Index.IndexStaleness.Check(repo, roots, cfg.CustomModels);
                Add("index freshness (stale-index)",
                    staleness.IsStale ? DoctorSeverity.Fail : DoctorSeverity.Ok,
                    staleness.IsStale ? staleness.Detail : $"index extracted {staleness.LastExtractedUtc:O}");

                // Models whose folder left every root: refresh never visits them again, so their
                // rows answer searches with paths that lead nowhere. A warning, not a failure —
                // the rest of the index is sound, and deleting rows is the caller's decision.
                var departed = D365FO.Core.Index.IndexPrune.Find(repo, roots);
                Add("index departed models",
                    departed.Departed.Count == 0 ? DoctorSeverity.Ok : DoctorSeverity.Warn,
                    departed.Departed.Count == 0
                        ? "every indexed model is under a configured root"
                        : $"{departed.Departed.Count} model(s) indexed from a folder no configured root holds: "
                          + string.Join(", ", departed.Departed.Select(d => $"{d.Model} ({d.IndexedFolder})"))
                          + ". " + D365FO.Core.Index.IndexPrune.PruneHint);
            }
            catch (Exception ex)
            {
                Add("index freshness (stale-index)", DoctorSeverity.Ok, $"check skipped: {ex.Message}");
            }
        }

        // The cross-reference database behind `find refs --xref`: whether the configured
        // connection opens, and whether it holds rows for the custom models. Warnings only, since
        // the xref is optional. A stopped LocalDB instance is reported, not started.
        var customModels = new List<D365FO.Core.Xref.XrefDoctor.CustomModel>();
        if (File.Exists(cfg.DatabasePath))
        {
            try
            {
                customModels.AddRange(RepoFactory.Create().GetModelLocations()
                    .Where(m => m.IsCustom)
                    .Select(m => new D365FO.Core.Xref.XrefDoctor.CustomModel(m.Model, XrefCoverage.PackageOf(m.SamplePath))));
            }
            catch { /* no custom model known: xref.populated says so */ }
        }
        foreach (var c in D365FO.Core.Xref.XrefDoctor.Run(
                     D365FoSettings.Resolve("D365FO_XREF_CONNECTIONSTRING"), customModels,
                     D365FO.Core.Xref.XrefDoctor.SqlProbe, D365FO.Core.Xref.LocalDbControl.RunProcess,
                     D365FO.Core.Xref.XrefDoctor.DefaultTimeout))
            Add(c.Name, c.Warn ? DoctorSeverity.Warn : DoctorSeverity.Ok, c.Detail);

        var allOk = checks.All(c => c.Ok);
        var hasWarnings = checks.Any(c => c.Severity == "warn");
        var payload = allOk
            ? ToolResult<object>.Success(new { allOk, hasWarnings, checks })
            : ToolResult<object>.Fail("DOCTOR_FAILED", "One or more checks failed.",
                "Re-run with --output json and inspect 'error.hint' or 'data.checks'.");

        return RenderHelpers.Render(kind,
            allOk ? payload : ToolResult<object>.Success(new { allOk, hasWarnings, checks }), _ =>
        {
            foreach (var c in checks)
            {
                var tick = c.Severity switch
                {
                    "fail" => "[red]✗[/]",
                    "warn" => "[yellow]![/]",
                    _      => "[green]✓[/]",
                };
                var detail = c.Detail is null ? "" : $" [grey]— {RenderHelpers.Escape(c.Detail)}[/]";
                AnsiConsole.MarkupLine($"{tick} {RenderHelpers.Escape(c.Name)}{detail}");
            }
            if (!allOk)
            {
                AnsiConsole.MarkupLine("[red]Some checks failed.[/]");
            }
            else if (hasWarnings)
            {
                AnsiConsole.MarkupLine("[yellow]All required checks passed (with warnings).[/]");
            }
            else
            {
                AnsiConsole.MarkupLine("[green]All checks passed.[/]");
            }
        });
    }
}

public sealed class VersionCommand : Command<VersionCommand.Settings>
{
    public sealed class Settings : D365OutputSettings { }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var payload = ToolResult<object>.Success(new
        {
            name = "d365fo",
            version = ProductVersion.Version,
            commit = ProductVersion.Commit,
            informationalVersion = ProductVersion.Informational,
            runtime = $".NET {Environment.Version}",
            os = Environment.OSVersion.ToString(),
        });
        return RenderHelpers.Render(kind, payload);
    }
}
