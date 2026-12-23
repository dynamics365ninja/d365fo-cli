using System.Diagnostics;
using System.Text.RegularExpressions;
using D365FO.Core.Eval;
using D365FO.Core.Validation;

namespace D365FO.Core.Ops;

/// <summary>
/// The four Windows-only D365FO developer tools — MSBuild, SyncEngine, SysTestConsole and
/// xppbp — invoked and their output turned into structured results.
/// </summary>
/// <remarks>
/// This was four command bodies in the CLI, which is why the build was something only a
/// developer with a shell could run: an agent on the MCP surface could scaffold an object and
/// then had no way to find out whether it compiles, which is the one question that matters after
/// a write. The logic is here so both surfaces invoke the same tools with the same arguments and
/// read the same verdicts — the arguments in particular are not obvious (SysTestConsole takes
/// slash-prefixed, colon-joined options; xppbp needs a fallback for the legacy
/// <c>-packagesroot:</c> flag), and a second copy of them would be a second thing to get wrong.
/// </remarks>
public static class SdlcRunner
{
    /// <summary>Refuse cleanly off Windows, so a caller can branch without reading stderr.</summary>
    public static ToolResult<object>? WindowsGuard(string toolName)
    {
        if (OperatingSystem.IsWindows()) return null;
        return ToolResult<object>.Fail(
            "UNSUPPORTED_PLATFORM",
            $"{toolName} requires Windows with a D365FO developer VM.",
            "Run this command on the D365FO VM. The CLI is cross-platform for metadata and scaffolding, but build/sync/test/bp invoke Windows-only executables.");
    }

    // ----------------------------------------------------------------- build

    /// <param name="msbuildPath">
    /// MSBuild executable. Omitted, it is resolved by <see cref="BuildTooling.ResolveMsBuild"/>:
    /// the Visual Studio MSBuild before the one on PATH, because on a developer VM PATH resolves
    /// <c>msbuild.exe</c> to the .NET Framework build, which cannot host the Dynamics build tasks.
    /// </param>
    /// <param name="projectPath">Project or solution to build; omitted builds whatever is in the working directory.</param>
    /// <param name="configuration">MSBuild configuration, <c>Debug</c> by default.</param>
    /// <param name="xppcLogPath">
    /// Additional <c>Dynamics.AX.&lt;Model&gt;.xppc.log</c> to parse. The X++ compiler reports
    /// through its own format, which MSBuild's stdout only partly carries.
    /// </param>
    /// <param name="model">Model(s) to build with xppc, comma-separated, instead of a project.</param>
    /// <param name="engine">
    /// <c>auto</c> (default): X++ projects — an <c>.rnrproj</c>, a solution that lists one, or
    /// <paramref name="model"/> — go to <see cref="XppModelBuild"/>, anything else to MSBuild.
    /// <c>xppc</c> / <c>msbuild</c> force one route.
    /// </param>
    /// <param name="incremental">xppc only: compile what changed since the last full build.</param>
    /// <param name="packagesPath">Platform packages root; defaults to <c>D365FO_PACKAGES_PATH</c>.</param>
    /// <param name="xref">
    /// xppc only: also update the cross-reference database named by
    /// <c>D365FO_XREF_CONNECTIONSTRING</c> (<c>-xref</c>), which is what <c>find refs --xref</c>
    /// reads. Nothing else writes it for a custom model on a developer machine.
    /// </param>
    /// <param name="formPatternCheck">xppc only: validate the built forms' patterns, as the Visual Studio build does.</param>
    public static ToolResult<object> Build(
        string? msbuildPath, string? projectPath, string configuration = "Debug", string? xppcLogPath = null,
        string? model = null, string engine = "auto", bool incremental = false, string? packagesPath = null,
        bool xref = false, bool formPatternCheck = true)
    {
        engine = string.IsNullOrWhiteSpace(engine) ? "auto" : engine.Trim().ToLowerInvariant();
        if (engine is not ("auto" or "xppc" or "msbuild"))
        {
            return ToolResult<object>.Fail("BAD_INPUT", $"Unknown build engine '{engine}'.",
                "Use auto (default), xppc or msbuild.");
        }

        XppModelBuild.XrefTarget? xrefTarget = null;
        if (xref)
        {
            if (engine == "msbuild")
            {
                return ToolResult<object>.Fail("BAD_INPUT",
                    "--xref updates the cross-reference database through xppc, and --engine msbuild does not run xppc.",
                    "Drop --engine msbuild (X++ projects and --model build with xppc), or drop --xref.");
            }
            var (target, problem) = XppModelBuild.ReadXrefTarget(D365FoSettings.Resolve("D365FO_XREF_CONNECTIONSTRING"));
            if (target is null)
            {
                return ToolResult<object>.Fail("BAD_INPUT", problem!,
                    "Point D365FO_XREF_CONNECTIONSTRING at the cross-reference database with integrated security " +
                    "(Server=...;Database=...;Integrated Security=true), or unset it for the local DYNAMICSXREFDB.");
            }
            xrefTarget = target;
        }

        if (engine != "msbuild")
        {
            var (targets, failure, reason) = PlanXppBuild(projectPath, model, packagesPath);
            if (failure is not null) return failure;
            if (targets.Count > 0)
            {
                var settings = D365FoSettings.FromEnvironment();
                var root = packagesPath ?? settings.PackagesPath!;
                return XppModelBuild.Build(targets, root, incremental, reason, xrefTarget, settings.CustomPackagesPaths, formPatternCheck);
            }
            if (engine == "xppc" || xref)
            {
                return ToolResult<object>.Fail("NO_XPP_PROJECT",
                    $"No X++ project found in '{projectPath ?? Environment.CurrentDirectory}'.",
                    "Pass --project <Model.rnrproj | Solution.sln> or --model <Model>.");
            }
        }

        var tool = BuildTooling.ResolveMsBuild(msbuildPath);
        if (tool.Path is null)
        {
            return ToolResult<object>.Fail("MSBUILD_NOT_FOUND",
                tool.Problem ?? "msbuild.exe could not be resolved.",
                "Run `d365fo doctor` to see every build tool path, then set D365FO_MSBUILD_PATH or pass --msbuild.");
        }

        var msbuild = tool.Path;
        var args = new List<string>();
        if (!string.IsNullOrEmpty(projectPath)) args.Add(projectPath!);
        args.Add($"/p:Configuration={configuration}");
        args.Add("/nologo");

        var (exit, stdout, stderr, elapsed) = Run(msbuild, args);
        // stderr is scanned too: a toolchain failure (MSB1009, a missing targets import) is
        // often all MSBuild writes, and reading only stdout reported it as zero errors.
        var output = string.IsNullOrEmpty(stderr) ? stdout : stdout + "\n" + stderr;
        var errors = ParseMsBuildDiagnostics(output, "error");
        var warnings = ParseMsBuildDiagnostics(output, "warning");

        // Structured xppc diagnostics: the X++ compiler reports through its own
        // "Compile Error: … dynamics://Model/Object/member: [(l,c)]: msg" format,
        // both inside MSBuild stdout and in the -log file. Parsing them gives the
        // agent {object, member, line, column, message, hint} instead of raw text.
        var xppcSource = stdout;
        if (!string.IsNullOrEmpty(xppcLogPath) && File.Exists(xppcLogPath))
        {
            try { xppcSource += "\n" + File.ReadAllText(xppcLogPath); }
            catch { /* unreadable log — stdout still parsed */ }
        }
        var xppc = XppcDiagnostics.Parse(xppcSource);
        var staleSymbols = XppcDiagnostics.IndicatesStaleSymbols(xppcSource);

        var payload = new
        {
            buildSucceeded = exit == 0,
            exitCode = exit,
            elapsedMs = (long)elapsed.TotalMilliseconds,
            // Which MSBuild ran, and whether it is one that can build X++ at all. A build that
            // fails because PATH handed us the .NET Framework MSBuild reports MSB4062, which
            // reads like a compiler error; naming the executable here makes it one question.
            msbuild = new { path = tool.Path, source = tool.Source, problem = tool.Problem },
            errorCount = errors.Count,
            warningCount = warnings.Count,
            errors,
            warnings,
            xppcDiagnostics = xppc.Count == 0 ? null : xppc
                .Select(d => new
                {
                    severity = d.Severity,
                    kind = d.Kind,
                    model = d.Model,
                    @object = d.Object,
                    member = d.Member,
                    line = d.Line,
                    column = d.Column,
                    message = d.Message,
                    hint = d.Hint,
                })
                .ToList<object>(),
            staleSymbols = staleSymbols
                ? "xppc reports stale symbols from a previous incremental build — run a Full Build."
                : null,
            stderrTail = exit == 0 ? null : Tail(stderr, 5),
            tail = Tail(stdout, 20),
        };

        // A failed build keeps the full structured payload — the diagnostics are wanted exactly
        // when it fails — and says so in a warning rather than in an error envelope that would
        // throw the diagnostics away.
        var buildWarnings = new List<string>();
        if (exit != 0) buildWarnings.Add("build-failed");
        if (tool.Problem is not null) buildWarnings.Add($"msbuild-unfit: {tool.Problem}");

        return ToolResult<object>.Success(payload, buildWarnings.Count == 0 ? null : buildWarnings);
    }

    /// <summary>
    /// The models an xppc build compiles, or why it cannot. No targets and no failure means the
    /// input is not an X++ project, and MSBuild should have it.
    /// </summary>
    internal static (IReadOnlyList<XppModelBuild.Target> Targets, ToolResult<object>? Failure, string Reason) PlanXppBuild(
        string? projectPath, string? model, string? packagesPath)
    {
        var requests = new List<(string Model, string? Project)>();
        string reason;

        if (!string.IsNullOrWhiteSpace(model))
        {
            requests.AddRange(model!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(m => (m, (string?)null)));
            reason = "--model: compiled with LabelC.exe and xppc.exe.";
        }
        else
        {
            var path = string.IsNullOrWhiteSpace(projectPath) ? Environment.CurrentDirectory : projectPath!;
            foreach (var project in XppModelBuild.ProjectFiles(path))
            {
                var name = XppModelBuild.ReadModel(project);
                if (name is null)
                {
                    return ([], ToolResult<object>.Fail("PROJECT_HAS_NO_MODEL",
                        $"{project} names no <Model>, so there is nothing to compile.",
                        "Open the project in Visual Studio and set its Model property, or pass --model <Model>."), "");
                }
                requests.Add((name, project));
            }
            reason = "X++ projects are compiled with LabelC.exe and xppc.exe: the .rnrproj MSBuild tasks run only " +
                     "inside Visual Studio, which supplies the metadata services they need (issue #211). " +
                     "Pass --engine msbuild to use MSBuild anyway.";
        }

        if (requests.Count == 0) return ([], null, "");

        var settings = D365FoSettings.FromEnvironment();
        var packages = packagesPath ?? settings.PackagesPath;
        if (string.IsNullOrWhiteSpace(packages))
        {
            return ([], ToolResult<object>.Fail("PACKAGES_PATH_NOT_SET",
                "D365FO_PACKAGES_PATH is not set, so xppc.exe and the models cannot be found.",
                "Run `d365fo init`, or pass --packages <PackagesLocalDirectory>."), "");
        }

        // Custom roots first: on UDE the model lives there, and the platform root only supplies references.
        var roots = settings.CustomPackagesPaths.Append(packages!).ToList();
        var targets = new List<XppModelBuild.Target>();
        foreach (var (name, project) in requests)
        {
            var target = XppModelBuild.Locate(name, roots, project);
            if (target is null)
            {
                return ([], ToolResult<object>.Fail("MODEL_NOT_FOUND",
                    $"No descriptor for model '{name}' (<package>\\Descriptor\\{name}.xml) under {string.Join(", ", roots)}.",
                    "Check the model name, or add its metadata root to D365FO_CUSTOM_PACKAGES_PATH."), "");
            }
            if (!targets.Any(t => t.Module.Equals(target.Module, StringComparison.OrdinalIgnoreCase) &&
                                  t.MetadataRoot.Equals(target.MetadataRoot, StringComparison.OrdinalIgnoreCase)))
                targets.Add(target);
        }

        return (targets, null, reason);
    }

    // ------------------------------------------------------------------ sync

    /// <summary>Default SQL server of a OneBox business database.</summary>
    public const string DefaultSyncServer = "localhost";

    /// <summary>Default business database of a OneBox.</summary>
    public const string DefaultSyncDatabase = "AxDB";

    /// <summary>
    /// Database synchronisation through <c>SyncEngine.exe</c>, as Visual Studio's
    /// <i>Synchronize database</i> runs it.
    /// </summary>
    /// <remarks>
    /// This used to start a bare <c>SyncEngine.exe</c> with only <c>-syncmode</c>. That failed
    /// twice on a OneBox: the exe is not on PATH (it is in <c>PackagesLocalDirectory\bin</c>), and
    /// SyncEngine refuses to run without <c>-metadatabinaries</c> ("Metadata binary path is not
    /// specified") and <c>-connect</c>. A partial sync with no <c>-synclist</c> also had nothing
    /// to sync. The exe is now resolved by <see cref="BuildTooling.ResolveSyncEngine(string?, string?)"/>
    /// and the arguments are those Visual Studio passes.
    /// </remarks>
    /// <param name="syncToolPath">Explicit <c>SyncEngine.exe</c>; omitted, it is resolved.</param>
    /// <param name="full">Sync everything (<c>-syncmode=fullall</c>).</param>
    /// <param name="tables">Tables or views for a partial sync (<c>-synclist</c>).</param>
    /// <param name="packagesPath">Metadata binaries root; defaults to D365FO_PACKAGES_PATH, then the exe's own root.</param>
    /// <param name="server">SQL server; defaults to the AOS web.config, then <see cref="DefaultSyncServer"/>.</param>
    /// <param name="database">Business database; defaults to the AOS web.config, then <see cref="DefaultSyncDatabase"/>.</param>
    public static ToolResult<object> Sync(
        string? syncToolPath, bool full, IReadOnlyList<string>? tables = null,
        string? packagesPath = null, string? server = null, string? database = null)
    {
        var list = (tables ?? []).SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!full && list.Count == 0)
        {
            return ToolResult<object>.Fail("NOTHING_TO_SYNC",
                "A partial sync needs the tables or views to sync.",
                "Pass --table <Name> (repeatable, or comma separated) for a partial sync, or --full to sync everything.");
        }
        if (full && list.Count > 0)
        {
            return ToolResult<object>.Fail("BAD_INPUT",
                "--full syncs everything, so --table has no effect with it.",
                "Pass either --full or --table, not both.");
        }

        var configuredPackages = packagesPath ?? D365FoSettings.FromEnvironment().PackagesPath;
        var resolved = BuildTooling.ResolveSyncEngine(syncToolPath, configuredPackages);
        if (!resolved.Tool.Ok)
        {
            return ToolResult<object>.Fail("SYNC_ENGINE_NOT_FOUND",
                resolved.Tool.Problem ?? "SyncEngine.exe not found.",
                $"Tried: {string.Join("; ", resolved.Tried)}. Pass --tool <path to SyncEngine.exe>, set " +
                $"{BuildTooling.SyncEngineEnvVar} (env var or settings.json), or set D365FO_PACKAGES_PATH " +
                @"to the PackagesLocalDirectory (on a OneBox: C:\AosService\PackagesLocalDirectory).");
        }

        var metadata = !string.IsNullOrWhiteSpace(configuredPackages) ? configuredPackages! : resolved.PackagesRoot;
        if (string.IsNullOrWhiteSpace(metadata))
        {
            return ToolResult<object>.Fail("PACKAGES_PATH_NOT_SET",
                $"SyncEngine.exe was found at {resolved.Tool.Path}, but not inside a PackagesLocalDirectory, and D365FO_PACKAGES_PATH is not set.",
                "SyncEngine needs the metadata binaries root. Set D365FO_PACKAGES_PATH, or pass --packages <PackagesLocalDirectory>.");
        }

        var fromConfig = ReadAosDatabase(AosWebConfigPath(metadata!));
        var db = new SyncDatabase(
            !string.IsNullOrWhiteSpace(server) ? server! : fromConfig?.Server ?? DefaultSyncServer,
            !string.IsNullOrWhiteSpace(database) ? database! : fromConfig?.Database ?? DefaultSyncDatabase);

        var args = SyncArguments(full, list, metadata!, db);
        var (exit, stdout, stderr, elapsed) = Run(resolved.Tool.Path!, args);
        var tail = stdout.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(20).ToArray();

        if (exit != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? string.Join('\n', tail.TakeLast(10)) : string.Join('\n', stderr.Split('\n').TakeLast(5));
            return ToolResult<object>.Fail("SYNC_FAILED",
                $"SyncEngine exited with {exit} ({resolved.Tool.Path}, {db.Server}/{db.Database}).",
                detail);
        }

        return ToolResult<object>.Success(new
        {
            exitCode = exit,
            elapsedMs = (long)elapsed.TotalMilliseconds,
            tool = resolved.Tool.Path,
            toolSource = resolved.Tool.Source,
            syncMode = full ? "fullall" : "partiallist",
            syncList = list,
            metadataBinaries = metadata,
            server = db.Server,
            database = db.Database,
            tail,
        });
    }

    /// <summary>The business database a sync connects to.</summary>
    public sealed record SyncDatabase(string Server, string Database);

    /// <summary>
    /// The arguments Visual Studio passes to <c>SyncEngine.exe</c>. Windows authentication: a
    /// OneBox's developer account is a SQL sysadmin, and no password goes on a command line.
    /// </summary>
    public static IReadOnlyList<string> SyncArguments(bool full, IReadOnlyList<string> tables, string metadataBinaries, SyncDatabase db)
    {
        var args = new List<string> { "-syncmode=" + (full ? "fullall" : "partiallist") };
        if (!full && tables.Count > 0) args.Add("-synclist=" + string.Join(',', tables));
        args.Add("-metadatabinaries=" + metadataBinaries);
        args.Add("-connect=" + SyncConnectionString(db));
        return args;
    }

    /// <summary>The connection string Visual Studio builds for a OneBox sync.</summary>
    public static string SyncConnectionString(SyncDatabase db) =>
        $"Data Source={db.Server};Initial Catalog={db.Database};Integrated Security=True;Enlist=True;Application Name=SyncEngine";

    /// <summary><c>&lt;AosService&gt;\webroot\web.config</c>, next to <c>PackagesLocalDirectory</c>.</summary>
    public static string AosWebConfigPath(string packagesRoot) =>
        Path.Combine(Path.GetDirectoryName(packagesRoot.TrimEnd('\\', '/')) ?? packagesRoot, "webroot", "web.config");

    /// <summary>
    /// <c>DataAccess.DbServer</c> and <c>DataAccess.Database</c> from the AOS web.config, or
    /// <c>null</c> when the file is missing, unreadable, or names neither.
    /// </summary>
    public static SyncDatabase? ReadAosDatabase(string webConfigPath)
    {
        try
        {
            if (!File.Exists(webConfigPath)) return null;
            var doc = System.Xml.Linq.XDocument.Load(webConfigPath);
            string? Value(string key) => doc.Descendants("add")
                .FirstOrDefault(e => string.Equals((string?)e.Attribute("key"), key, StringComparison.OrdinalIgnoreCase))
                ?.Attribute("value")?.Value;
            var server = Value("DataAccess.DbServer");
            var database = Value("DataAccess.Database");
            if (string.IsNullOrWhiteSpace(server) && string.IsNullOrWhiteSpace(database)) return null;
            return new SyncDatabase(
                string.IsNullOrWhiteSpace(server) ? DefaultSyncServer : server!,
                string.IsNullOrWhiteSpace(database) ? DefaultSyncDatabase : database!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ SysTest run

    /// <summary>The verdict, and whether it was clean — callers map "not clean" to an exit code.</summary>
    public sealed record TestRunOutcome(ToolResult<object> Result, bool? Clean);

    public static TestRunOutcome RunTests(
        string? runnerPath, IReadOnlyList<string>? testClasses, string? granularity,
        string? resultsPath, bool parallel, string? packagesPath = null)
    {
        // On a OneBox the runner is PackagesLocalDirectory\bin\SysTestConsole.<VS version>.exe, not on PATH.
        var packages = packagesPath ?? D365FoSettings.Resolve("D365FO_PACKAGES_PATH");
        var resolved = SysTestRunner.Resolve(runnerPath, packages);
        if (!resolved.Tool.Ok)
            return new TestRunOutcome(ToolResult<object>.Fail("TOOL_NOT_FOUND", resolved.Tool.Problem!,
                "On a OneBox the runner is PackagesLocalDirectory\\bin\\SysTestConsole.<version>.exe."), Clean: null);
        var runner = resolved.Tool.Path!;

        // The shipped runner config does not work as it is; say what to change instead of a stack trace.
        var runnerPackages = Path.GetDirectoryName(Path.GetDirectoryName(runner));
        var webConfig = runnerPackages is null ? null : AosWebConfigPath(runnerPackages);
        var check = SysTestRunner.Check(runner, webConfig is not null && File.Exists(webConfig) ? webConfig : null);
        if (check.Problems.Count > 0)
            return new TestRunOutcome(ToolResult<object>.Fail("TEST_RUNNER_NOT_READY",
                $"{Path.GetFileName(runner)} cannot run as it is set up: {string.Join(" ", check.Problems)}",
                "The runner's files belong to the platform installation, so d365fo does not change them."), Clean: null);

        // Classes and single methods need a call each; SysTestSelection says why.
        var selection = SysTestSelection.Parse(testClasses);
        var requested = new List<string?>();
        if (selection.Classes.Count > 0) requested.Add("/test:" + string.Join(',', selection.Classes));
        if (selection.Methods.Count > 0) requested.Add("/tst:" + string.Join(',', selection.Methods));
        if (requested.Count == 0) requested.Add(null);

        // The runner starts in its own folder, so a relative path would be read there.
        var givenPath = string.IsNullOrWhiteSpace(resultsPath) ? null : Path.GetFullPath(resultsPath!);
        var temp = Path.Combine(Path.GetTempPath(), $"d365fo-systest-run-{Guid.NewGuid():N}");
        var runs = new List<RunnerCall>();
        try
        {
            Directory.CreateDirectory(temp);
            foreach (var option in requested)
            {
                // Without the document nothing can say which tests ran, so it is always asked for.
                var document = givenPath is not null && runs.Count == 0 ? givenPath : Path.Combine(temp, $"{runs.Count}.xml");
                runs.Add(CallTestRunner(runner, option, granularity, document, parallel));
            }

            return Outcome(runner, selection, granularity, givenPath, check.Warnings, runs);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* temp files */ }
        }
    }

    /// <summary>One call of the runner and what it left behind.</summary>
    private sealed record RunnerCall(
        int Exit, string StdOut, string StdErr, TimeSpan Elapsed, string Document,
        bool DocumentExists, bool DocumentWritten, SysTestRunResults? Results);

    private static RunnerCall CallTestRunner(string runner, string? testOption, string? granularity, string document, bool parallel)
    {
        var args = new List<string>();
        if (testOption is not null) args.Add(testOption);
        if (!string.IsNullOrWhiteSpace(granularity)) args.Add("/granularity:" + granularity);
        args.Add("/xml:" + document);
        if (parallel) args.Add("/parallel");
        // Without /unattended the runner prints "Press any key to continue" and calls
        // Console.ReadKey, which throws when its input is not a console: every run failed.
        args.Add("/unattended");

        var started = DateTime.UtcNow;
        var (exit, stdout, stderr, elapsed) = Run(runner, args, Path.GetDirectoryName(runner));
        if (Regex.IsMatch(stdout + stderr, @"Invalid option:\s*/?unattended", RegexOptions.IgnoreCase))
        {
            args.Remove("/unattended");
            (exit, stdout, stderr, elapsed) = Run(runner, args, Path.GetDirectoryName(runner));
        }

        // Only a document this run wrote: one left at the same path by an earlier run would
        // report that run's verdict as this one's.
        var exists = File.Exists(document);
        var written = exists && File.GetLastWriteTimeUtc(document) >= started.AddSeconds(-2);

        // The verdict comes from the runner's own result document, not from its exit code: it
        // exits non-zero when a test fails, and a run that dies half way still exits 0 with its
        // remaining cases marked pending.
        return new RunnerCall(exit, stdout, stderr, elapsed, document, exists, written,
            written ? SysTestResults.TryParseFile(document) : null);
    }

    private static TestRunOutcome Outcome(
        string runner, SysTestSelection selection, string? granularity, string? givenPath,
        IReadOnlyList<string> checkWarnings, IReadOnlyList<RunnerCall> runs)
    {
        static string? Hint(RunnerCall run) => SysTestRunner.HintFor(run.StdOut + "\n" + run.StdErr);

        if (runs.All(r => r.Results is null) && runs.FirstOrDefault(r => r.Exit != 0) is { } failed)
        {
            var hint = Hint(failed);
            return new TestRunOutcome(
                ToolResult<object>.Fail("TESTS_FAILED", $"Runner exited with {failed.Exit}." + (hint is null ? "" : " " + hint),
                    Tail(failed.StdErr.Length > 0 ? failed.StdErr : failed.StdOut, 5)),
                Clean: null);
        }

        var warnings = new List<string>(checkWarnings);
        SysTestRunResults? results = null;
        foreach (var run in runs)
        {
            if (run.Results is not null) results = results is null ? run.Results : results.Add(run.Results);
            else if (Hint(run) is { } hint) warnings.Add(hint);

            if (run.Exit != 0)
                warnings.Add(run.Results is null
                    ? $"The runner exited with {run.Exit} and wrote no results for {(ReferenceEquals(run, runs[0]) ? "the test classes" : "the test methods")}."
                    : $"The runner exited with {run.Exit}; the results are read from the document it wrote.");
            var name = run.Document == givenPath ? givenPath : "the temporary result path";
            if (!run.DocumentWritten && run.Exit == 0)
                warnings.Add(run.DocumentExists
                    ? $"The document at {name} is older than this run, so it was not read."
                    : $"The runner exited cleanly but wrote no result document at {name}, so nothing says which tests ran.");
            else if (run.DocumentWritten && run.Results is null)
                warnings.Add($"{name} is not a SysTest result document (expected a <test-results> root).");
        }

        // The runner drops a class it does not know without a message, and a test that did not run
        // looks like one that did not fail.
        var notRun = results is null ? [] : selection.NotIn(results);
        var filtered = !string.IsNullOrWhiteSpace(granularity);
        if (notRun.Count > 0)
            warnings.Add($"Requested but not in the results: {string.Join(", ", notRun)}. The runner skips a class it does not know without an error: "
                         + "check the name, that the class is built and extends SysTestCase, and that it has test methods"
                         + (filtered ? $" of granularity {granularity}." : "."));
        else if (results is { Cases.Count: 0 })
            warnings.Add("No test ran.");

        // The first call wrote to the caller's path. Give that document the second call's tests too.
        var documentReady = runs[0].DocumentWritten;
        if (givenPath is not null)
        {
            foreach (var run in runs.Skip(1).Where(r => r.Results is not null))
            {
                try
                {
                    if (!documentReady) File.Delete(givenPath);
                    SysTestResults.AppendFile(givenPath, run.Document);
                    documentReady = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
                {
                    warnings.Add($"The test methods' results could not be added to {givenPath} ({ex.Message}); the counts here include them.");
                }
            }
        }

        var exit = runs.FirstOrDefault(r => r.Exit != 0)?.Exit ?? 0;
        var payload = ToolResult<object>.Success(new
        {
            exitCode = exit,
            elapsedMs = (long)runs.Sum(r => r.Elapsed.TotalMilliseconds),
            runner,
            testClasses = selection.All,
            resultsPath = documentReady ? givenPath : null,
            results = results is null ? null : new
            {
                clean = results.Clean && (notRun.Count == 0 || filtered),
                passed = results.Passed,
                failed = results.Failed,
                skipped = results.Skipped,
                pending = results.Pending,
                failures = results.Failures.Select(f => new { name = f.Name, message = f.FailureMessage }).ToList(),
                notRun,
            },
            tail = runs.SelectMany(r => r.StdOut.Split('\n').TakeLast(40)).ToArray(),
        }, warnings.Count > 0 ? warnings : null);

        // With a granularity filter a class can have no matching test, so that alone is not a failure.
        var clean = exit != 0 || (notRun.Count > 0 && !filtered) ? false : results?.Clean;
        return new TestRunOutcome(payload, clean);
    }

    // -------------------------------------------------------------- BP check

    // xppbp help-text fragments that indicate the tool printed usage instead of results.
    private static readonly Regex HelpTextPattern = new(
        @"^usage:|BPCheck Tool|^xppbp\.exe|unrecognized|missing required|X\+\+ Best Practice Options",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    public static ToolResult<object> BpCheck(
        string? model, string? bpToolPath, string? packagesPath, string? metadataPath)
    {
        if (string.IsNullOrEmpty(model))
            return ToolResult<object>.Fail("MISSING_ARGUMENT", "A model name is required for bp check.",
                "Example: d365fo bp check --model MyCustomModel");

        // Resolve paths. In UDE environments:
        //   packagesRoot = FrameworkDirectory (where xppbp.exe lives, under Bin/)
        //   metadataPath = ModelStoreFolder   (where custom source XML lives)
        // In traditional environments both roles are served by packagesRoot.
        var packagesRoot = packagesPath
            ?? D365FoSettings.Resolve("D365FO_PACKAGES_PATH")
            ?? DefaultPackagesRoot();
        var metadata = metadataPath ?? packagesRoot;

        var bp = bpToolPath ?? Path.Combine(packagesRoot, "Bin", "xppbp.exe");

        if (!File.Exists(bp))
            return ToolResult<object>.Fail("XPPBP_NOT_FOUND", $"xppbp.exe not found at: {bp}",
                "Set D365FO_PACKAGES_PATH (or --packages) to the FrameworkDirectory that contains Bin\\xppbp.exe.");

        // Modern -metadata: flag, falling back to the legacy -packagesroot: when unrecognised.
        List<string> BuildArgs(string metadataFlag) =>
        [
            $"{metadataFlag}{metadata}",
            $"-module:{model}",
            $"-model:{model}",
            "-all",
        ];

        var (exit, stdout, stderr, elapsed) = Run(bp, BuildArgs("-metadata:"));
        var combined = string.Join("\n", stdout, stderr).Trim();

        if (HelpTextPattern.IsMatch(combined) || string.IsNullOrWhiteSpace(combined))
            (exit, stdout, stderr, elapsed) = Run(bp, BuildArgs("-packagesroot:"));

        var tail = stdout.Split('\n').TakeLast(40).ToArray();
        return exit == 0
            ? ToolResult<object>.Success(new
            {
                exitCode = exit,
                elapsedMs = (long)elapsed.TotalMilliseconds,
                packagesRoot,
                metadataPath = metadata,
                model,
                tail,
            })
            : ToolResult<object>.Fail("BP_FAILED", $"Best practice check exited with {exit}.",
                string.Join('\n', stderr.Split('\n').TakeLast(5)));
    }

    // Well-known D365FO PackagesLocalDirectory locations, used only as a last-resort fallback
    // when neither an explicit path nor D365FO_PACKAGES_PATH is set. K:\ is the cloud-hosted
    // layout; C:\ is the standard local VHD layout.
    private static readonly string[] DefaultPackageRoots =
    [
        @"K:\AosService\PackagesLocalDirectory",
        @"C:\AosService\PackagesLocalDirectory",
    ];

    private static string DefaultPackagesRoot()
    {
        foreach (var root in DefaultPackageRoots)
            if (Directory.Exists(root)) return root;
        return DefaultPackageRoots[0];
    }

    // --------------------------------------------------------------- process

    private static readonly Regex DiagRx = new(
        @"(?<file>[^:()]+)\((?<line>\d+),(?<col>\d+)\):\s+(?<kind>error|warning)\s+(?<code>\S+):\s+(?<msg>.+)",
        RegexOptions.Compiled);

    // MSBuild's other diagnostic shape, with no file position: "MSBUILD : error MSB1009: …",
    // "MSBUILD : error MSB4062: …". These are exactly the toolchain failures — a missing
    // project, an unloadable build task — and matching only the positional form above dropped
    // them, so a build that never reached the compiler reported zero errors.
    private static readonly Regex GlobalDiagRx = new(
        @"^\s*(?<src>[^\r\n:]*?)\s*:\s*(?<kind>error|warning)\s+(?<code>MSB\d+):\s+(?<msg>.+)$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    internal static List<object> ParseMsBuildDiagnostics(string output, string kind)
    {
        var list = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match m in DiagRx.Matches(output))
        {
            if (!string.Equals(m.Groups["kind"].Value, kind, StringComparison.OrdinalIgnoreCase)) continue;
            var code = m.Groups["code"].Value;
            var message = m.Groups["msg"].Value.Trim();
            seen.Add(code + "|" + message);
            list.Add(new
            {
                file = m.Groups["file"].Value.Trim(),
                line = int.Parse(m.Groups["line"].Value),
                column = int.Parse(m.Groups["col"].Value),
                code,
                message,
                hint = HintFor(m.Value.Trim()),
            });
        }

        foreach (Match m in GlobalDiagRx.Matches(output))
        {
            if (!string.Equals(m.Groups["kind"].Value, kind, StringComparison.OrdinalIgnoreCase)) continue;
            var code = m.Groups["code"].Value;
            var message = m.Groups["msg"].Value.Trim();
            // The same MSB error is often echoed both with and without a file position.
            if (!seen.Add(code + "|" + message)) continue;
            list.Add(new
            {
                file = m.Groups["src"].Value.Trim(),
                line = (int?)null,
                column = (int?)null,
                code,
                message,
                hint = HintFor(m.Value.Trim()),
            });
        }

        return list;
    }

    /// <summary>
    /// The scored fix-hint rules, applied to MSBuild's own messages. An MSB4062 is an
    /// environment failure that reads like a compiler error; without this the caller saw the
    /// raw text and had to guess what it meant.
    /// </summary>
    private static object? HintFor(string line)
    {
        var hint = XppcFixHints.Best(line);
        return hint is null ? null : new { rule = hint.RuleId, hint = hint.Hint, knowledge = hint.Knowledge };
    }

    private static string Tail(string text, int lines) =>
        string.Join('\n', text.Split('\n').TakeLast(lines));

    public static (int Exit, string StdOut, string StdErr, TimeSpan Elapsed) Run(
        string fileName, IEnumerable<string> args, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory)) psi.WorkingDirectory = workingDirectory;
        foreach (var a in args) psi.ArgumentList.Add(a);

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {fileName}");
        // Both streams at once: reading one to the end first deadlocks when the tool fills the other's pipe.
        var soTask = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEnd();
        var so = soTask.Result;
        p.WaitForExit();
        sw.Stop();
        return (p.ExitCode, so, se, sw.Elapsed);
    }
}
