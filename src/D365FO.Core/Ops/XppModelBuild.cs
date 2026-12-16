// <copyright file="XppModelBuild.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Validation;

namespace D365FO.Core.Ops;

/// <summary>
/// Builds X++ models the way Visual Studio's "Build models" does — <c>LabelC.exe</c>, then
/// <c>xppc.exe</c> — which is how <c>d365fo build</c> builds an <c>.rnrproj</c>.
/// </summary>
/// <remarks>
/// <para>
/// Issue #211. An <c>.rnrproj</c> cannot be built by a standalone MSBuild, whichever one is
/// picked. Its targets declare <c>CopyReferencesTask</c> and <c>BuildTask</c> by strong name,
/// and the assembly and its dependencies (<c>Microsoft.VisualStudio.Shell.15.0</c>,
/// <c>Microsoft.VisualStudio.Interop</c>, …) are only resolvable inside <c>devenv</c> — hence
/// <c>MSB4062</c> from every command-line MSBuild, Visual Studio's own included. Supplying that
/// probing context gets the task loaded, and then <c>BuildTask.ValidateAndGetModel</c> throws
/// a <c>NullReferenceException</c>: it takes its metadata services from
/// <c>AxServiceProvider</c>, which only the Visual Studio package populates. Checked on a
/// D365FO VM against VS 2022 and VS 2026 (x86 and amd64 MSBuild); the task assembly has no
/// code path that initialises those services outside the IDE.
/// </para>
/// <para>
/// The compilers underneath are standalone. The argument lists here are the ones Visual Studio
/// logs for its own builds (<c>CompileLabels.xml</c>, <c>BuildModelResult.*</c> in the package
/// folder), and write to the same places, so a CLI build leaves the package exactly as an IDE
/// build of the model would.
/// </para>
/// </remarks>
public static class XppModelBuild
{
    /// <summary>One model to build, located on disk.</summary>
    /// <param name="Model">Model name (the <c>&lt;Model&gt;</c> of an <c>.rnrproj</c>).</param>
    /// <param name="Module">Package (module) that holds the model — what the compilers take.</param>
    /// <param name="MetadataRoot">Root the package folder sits under.</param>
    /// <param name="Project">The <c>.rnrproj</c> it came from, when it came from one.</param>
    public sealed record Target(string Model, string Module, string MetadataRoot, string? Project);

    /// <summary>Where xppc writes cross-references (<c>build --xref</c>).</summary>
    /// <param name="Server">SQL Server instance, or null for xppc's default (the local server).</param>
    /// <param name="Database">Database name, or null for xppc's default (<c>DYNAMICSXREFDB</c>).</param>
    /// <param name="Source">Where the two came from, for the payload.</param>
    public sealed record XrefTarget(string? Server, string? Database, string Source);

    /// <summary>
    /// Read the server and database xppc should write cross-references to out of
    /// <c>D365FO_XREF_CONNECTIONSTRING</c>, the connection string the <c>find refs --xref</c>
    /// reader uses, so the build writes where the reader looks.
    /// </summary>
    /// <remarks>
    /// xppc takes the target as two switches, <c>-xrefSqlServer=</c> and <c>-xrefDbName=</c>
    /// (from <c>xppc.exe -?</c>, section CROSSREFERENCE), and connects with Windows
    /// authentication. A connection string that carries a SQL login cannot be honoured, so it is
    /// refused rather than quietly ignored. No connection string means xppc's own defaults:
    /// the local server and <c>DYNAMICSXREFDB</c>, which is also the reader's default.
    /// </remarks>
    public static (XrefTarget? Target, string? Problem) ReadXrefTarget(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (new XrefTarget(null, null, "xppc default (local server, DYNAMICSXREFDB)"), null);

        var builder = new System.Data.Common.DbConnectionStringBuilder();
        try { builder.ConnectionString = connectionString; }
        catch (ArgumentException ex)
        {
            return (null, "D365FO_XREF_CONNECTIONSTRING is not a valid connection string: " + ex.Message);
        }

        static string? Value(System.Data.Common.DbConnectionStringBuilder b, params string[] keys)
        {
            foreach (var key in keys)
                if (b.TryGetValue(key, out var v) && v?.ToString() is { Length: > 0 } s) return s.Trim();
            return null;
        }

        if (Value(builder, "User ID", "UID", "User") is not null)
        {
            return (null,
                "D365FO_XREF_CONNECTIONSTRING carries a SQL login, and xppc writes cross-references with " +
                "Windows authentication only (it takes a server and a database name, no credentials).");
        }

        var server = Value(builder, "Server", "Data Source", "Address", "Addr", "Network Address");
        var database = Value(builder, "Database", "Initial Catalog");
        return (new XrefTarget(server, database, "D365FO_XREF_CONNECTIONSTRING"), null);
    }

    private static readonly Regex SolutionProjectRx = new(
        @"""(?<path>[^""]+\.rnrproj)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The <c>.rnrproj</c> files behind <paramref name="path"/>: the file itself, the X++
    /// projects a <c>.sln</c>/<c>.slnx</c> lists, or those in a directory. Empty means the path
    /// holds no X++ project — MSBuild's business, not this class's.
    /// </summary>
    public static IReadOnlyList<string> ProjectFiles(string path)
    {
        if (Directory.Exists(path))
        {
            var solutions = Directory.GetFiles(path, "*.sln").Concat(Directory.GetFiles(path, "*.slnx")).ToList();
            // MSBuild's own rule: a folder builds its one project or solution file.
            if (solutions.Count == 1) return ProjectFiles(solutions[0]);
            if (solutions.Count > 1) return [];
            return Directory.GetFiles(path, "*.rnrproj");
        }

        if (!File.Exists(path)) return [];

        var ext = Path.GetExtension(path);
        if (ext.Equals(".rnrproj", StringComparison.OrdinalIgnoreCase)) return [Path.GetFullPath(path)];
        if (!ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) return [];

        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return SolutionProjectRx.Matches(File.ReadAllText(path))
            .Select(m => Path.GetFullPath(Path.Combine(dir, m.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The <c>&lt;Model&gt;</c> an <c>.rnrproj</c> builds, or <c>null</c> when it names none.</summary>
    public static string? ReadModel(string rnrproj)
    {
        try
        {
            var model = XDocument.Load(rnrproj).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Model")?.Value.Trim();
            return string.IsNullOrEmpty(model) ? null : model;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// Find <paramref name="model"/>'s descriptor, <c>&lt;root&gt;\&lt;Module&gt;\Descriptor\&lt;Model&gt;.xml</c>,
    /// under the first root that has it. The package folder a descriptor sits in is the module.
    /// </summary>
    public static Target? Locate(string model, IEnumerable<string> roots, string? project = null)
    {
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            IEnumerable<string> packages;
            try { packages = Directory.EnumerateDirectories(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var package in packages)
            {
                if (File.Exists(Path.Combine(package, "Descriptor", model + ".xml")))
                    return new Target(model, Path.GetFileName(package), Path.GetFullPath(root), project);
            }
        }
        return null;
    }

    /// <summary>
    /// Modules <paramref name="target"/> references that a custom root holds only as source.
    /// xppc reads a reference from its compiled assembly, never from its source, and its errors
    /// name the missing types rather than the package that was not built.
    /// </summary>
    public static IReadOnlyList<(string Module, string Folder)> UncompiledReferences(Target target, string packagesRoot, IEnumerable<string> roots)
    {
        var found = new List<(string, string)>();
        try
        {
            var all = roots.Append(target.MetadataRoot).Append(packagesRoot).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            var descriptor = XDocument.Load(Path.Combine(target.MetadataRoot, target.Module, "Descriptor", target.Model + ".xml"));
            foreach (var module in descriptor.Descendants().Where(e => e.Name.LocalName == "ModuleReferences")
                         .Elements().Select(e => e.Value.Trim()).Where(m => m.Length > 0))
            {
                var folders = all.Select(r => Path.Combine(r, module)).Where(Directory.Exists).ToList();
                if (folders.Count > 0 && !folders.Any(f => File.Exists(Path.Combine(f, "bin", $"Dynamics.AX.{module}.dll"))))
                    found.Add((module, folders[0]));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        return found;
    }

    /// <summary>
    /// <c>xppc.exe</c>'s arguments for <paramref name="target"/>. <paramref name="packagesRoot"/>
    /// is the platform (FrameworkDirectory on UDE); when the model lives elsewhere, both roots are
    /// reference folders.
    /// </summary>
    /// <remarks>
    /// <c>-compilermetadata</c> is where xppc writes the package's compiled metadata
    /// (<c>&lt;Package&gt;\XppMetadata</c>), so it is the model's own root, as in Visual Studio:
    /// on a UDE, "Build models" writes it next to the source in the ModelStoreFolder and leaves the
    /// FrameworkDirectory alone. Pointing it at the platform wrote a copy of every custom package
    /// built into the FrameworkDirectory. That copy can shadow the source, and an object it lacks
    /// then fails with <c>CompilerMetadataWriteBackFailure</c>. On a VM both are usually the same
    /// folder.
    /// </remarks>
    /// <param name="target">The model to compile.</param>
    /// <param name="packagesRoot">The platform packages root.</param>
    /// <param name="incremental">Compile only what changed since the last full build.</param>
    /// <param name="xref">Also update the cross-reference database, or null to leave it alone.</param>
    /// <param name="lastXrefModel">
    /// False for every model of a multi-model build but the last: xppc then skips rebuilding the
    /// cross-reference indexes (<c>-norecreatecrossrefindexes</c>), which its own help asks for
    /// when a build system compiles several models, and the last model rebuilds them once.
    /// </param>
    /// <param name="extraReferenceFolders">
    /// Further roots to resolve references against, normally <c>D365FO_CUSTOM_PACKAGES_PATH</c>:
    /// a module that exists only as compiled binaries there (restored from a feed) is otherwise
    /// "not found". Roots that do not exist or repeat another reference folder are skipped.
    /// </param>
    public static IReadOnlyList<string> XppcArgs(
        Target target, string packagesRoot, bool incremental, XrefTarget? xref = null, bool lastXrefModel = true,
        IReadOnlyList<string>? extraReferenceFolders = null)
    {
        var package = Path.Combine(target.MetadataRoot, target.Module);
        var output = Path.Combine(package, "bin");
        var args = new List<string>
        {
            $"-metadata={target.MetadataRoot}",
            $"-compilermetadata={target.MetadataRoot}",
            $"-modelmodule={target.Module}",
            $"-output={output}",
            $"-referencefolder={packagesRoot}",
        };
        if (!SamePath(packagesRoot, target.MetadataRoot))
            args.Add($"-referencefolder={target.MetadataRoot}");
        var seen = new List<string> { packagesRoot, target.MetadataRoot };
        foreach (var extra in extraReferenceFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(extra) || !Directory.Exists(extra)) continue;
            if (seen.Any(s => SamePath(s, extra))) continue;
            seen.Add(extra);
            args.Add($"-referencefolder={extra}");
        }
        args.Add($"-refPath={output}");
        args.Add($"-log={Path.Combine(package, "BuildModelResult.log")}");
        args.Add($"-xmlLog={Path.Combine(package, "BuildModelResult.xml")}");
        if (incremental) args.Add("-incremental");
        if (xref is not null)
        {
            args.Add("-xref");
            if (!string.IsNullOrWhiteSpace(xref.Server)) args.Add($"-xrefSqlServer={xref.Server}");
            if (!string.IsNullOrWhiteSpace(xref.Database)) args.Add($"-xrefDbName={xref.Database}");
            if (!lastXrefModel) args.Add("-norecreatecrossrefindexes");
        }
        return args;
    }

    /// <summary>
    /// The model whose <c>-xrefonly</c> run recreates the cross-reference indexes when an
    /// <c>--xref</c> build stopped before its last model, or null when nothing was deferred.
    /// </summary>
    /// <remarks>
    /// Every model but the last runs with <c>-norecreatecrossrefindexes</c>, and xppc's help says
    /// the last one must run without it so the indexes are recreated. A failure earlier stops the
    /// build, so that run never happens. The last model that compiled is the one to repeat, as
    /// <c>-xrefonly</c>; when none did, the one that failed is the only candidate.
    /// </remarks>
    /// <param name="targetCount">Models in the build.</param>
    /// <param name="lastXppcRun">Index of the last model xppc ran for, or -1.</param>
    /// <param name="lastSucceeded">Index of the last model xppc compiled, or -1.</param>
    public static int? XrefIndexRecreateTarget(int targetCount, int lastXppcRun, int lastSucceeded)
    {
        if (lastXppcRun < 0 || lastXppcRun >= targetCount - 1) return null;
        return lastSucceeded >= 0 ? lastSucceeded : lastXppcRun;
    }

    /// <summary>
    /// xppc's arguments for the <c>-xrefonly</c> run that recreates the cross-reference indexes
    /// (<see cref="XrefIndexRecreateTarget"/>). It writes its own logs so the build's logs stay.
    /// </summary>
    public static IReadOnlyList<string> XrefIndexRecreateArgs(
        Target target, string packagesRoot, XrefTarget xref, IReadOnlyList<string>? extraReferenceFolders = null)
    {
        var package = Path.Combine(target.MetadataRoot, target.Module);
        var args = XppcArgs(target, packagesRoot, incremental: false, xref, lastXrefModel: true, extraReferenceFolders)
            .Where(a => !a.StartsWith("-log=", StringComparison.OrdinalIgnoreCase)
                        && !a.StartsWith("-xmlLog=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        args.Add($"-log={Path.Combine(package, "BuildModelResult.xrefindexes.log")}");
        args.Add($"-xmlLog={Path.Combine(package, "BuildModelResult.xrefindexes.xml")}");
        args.Add("-xrefonly");
        return args;
    }

    /// <summary><c>LabelC.exe</c>'s arguments, as Visual Studio logs them in <c>CompileLabels.xml</c>.</summary>
    public static IReadOnlyList<string> LabelcArgs(Target target)
    {
        var package = Path.Combine(target.MetadataRoot, target.Module);
        return
        [
            $"-metadata={target.MetadataRoot}",
            $"-output={Path.Combine(package, "Resources")}",
            $"-modelmodule={target.Module}",
            $"-OutLog={Path.Combine(package, "CompileLabels.log")}",
            $"-ErrLog={Path.Combine(package, "CompileLabels.err.log")}",
        ];
    }

    /// <summary>
    /// Why a LabelC run did not compile the labels, or null when it did.
    /// </summary>
    /// <remarks>
    /// The exit code alone is not enough: given arguments it does not take, LabelC prints its
    /// usage, compiles nothing and exits 0. A run that compiled says so in its <c>-OutLog</c>.
    /// Platform versions word that report differently: older LabelC writes
    /// <c>Completed label compilation in 2 seconds with exit code 0.</c>, LabelC of 10.0.2919
    /// writes <c>Completed with 0 error(s) and 0 warning(s).</c> followed by
    /// <c>Total time: 00:00:01.26. Exit code: 0.</c> Either report counts.
    /// </remarks>
    /// <param name="exitCode">LabelC's exit code.</param>
    /// <param name="log">What this run wrote: standard output and the <c>-OutLog</c> file.</param>
    public static string? LabelcFailure(int exitCode, string log)
    {
        if (exitCode != 0) return $"LabelC exited with code {exitCode}.";
        const System.Text.RegularExpressions.RegexOptions ic = System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        var reported = System.Text.RegularExpressions.Regex.Match(
            log, @"Completed label compilation in .* with exit code (-?\d+)", ic);
        if (reported.Success)
        {
            return reported.Groups[1].Value == "0"
                ? null
                : $"LabelC reported exit code {reported.Groups[1].Value} for the label compilation.";
        }

        var summary = System.Text.RegularExpressions.Regex.Match(
            log, @"Completed with (\d+) error\(s\) and \d+ warning\(s\)", ic);
        if (summary.Success)
        {
            if (summary.Groups[1].Value != "0")
                return $"LabelC reported {summary.Groups[1].Value} error(s) for the label compilation.";
            var code = System.Text.RegularExpressions.Regex.Match(
                log[summary.Index..], @"Exit code:\s*(-?\d+)", ic);
            return !code.Success || code.Groups[1].Value == "0"
                ? null
                : $"LabelC reported exit code {code.Groups[1].Value} for the label compilation.";
        }

        return "LabelC exited with code 0 without reporting that it completed label compilation, so no label assembly was built.";
    }

    /// <summary>
    /// Build <paramref name="targets"/> in order, stopping at the first that fails — a model
    /// later in a solution usually references the one before it.
    /// </summary>
    /// <param name="targets">Models to build, in order.</param>
    /// <param name="packagesRoot">The platform packages root.</param>
    /// <param name="incremental">Compile only what changed since the last full build.</param>
    /// <param name="reason">Why the xppc route was chosen, for the payload.</param>
    /// <param name="xref">Also update the cross-reference database (<c>build --xref</c>), or null.</param>
    /// <param name="extraReferenceFolders">Further reference roots for xppc, see <see cref="XppcArgs"/>.</param>
    /// <param name="formPatternCheck">Validate the built forms' patterns, as the Visual Studio build does and xppc does not.</param>
    public static ToolResult<object> Build(
        IReadOnlyList<Target> targets, string packagesRoot, bool incremental, string reason, XrefTarget? xref = null,
        IReadOnlyList<string>? extraReferenceFolders = null, bool formPatternCheck = true)
    {
        var xppc = BuildTooling.ResolvePackageBinTool("xppc.exe", packagesRoot);
        if (!xppc.Ok)
        {
            return ToolResult<object>.Fail("XPPC_NOT_FOUND",
                xppc.Problem ?? "xppc.exe could not be resolved.",
                "X++ projects are compiled with <packages>\\bin\\xppc.exe. Set D365FO_PACKAGES_PATH (or --packages) to the PackagesLocalDirectory / FrameworkDirectory that holds it.");
        }
        var labelc = BuildTooling.ResolvePackageBinTool("LabelC.exe", packagesRoot);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var models = new List<object>();
        var diagnostics = new List<XppcDiagnostic>();
        string? lockedLog = null;
        var stale = false;
        var exit = 0;
        var tail = string.Empty;
        var lastXppcRun = -1;
        var lastSucceeded = -1;
        var promoted = new List<string>();

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var package = Path.Combine(target.MetadataRoot, target.Module);

            object? labels = null;
            if (labelc.Ok && HasLabelFiles(package))
            {
                Directory.CreateDirectory(Path.Combine(package, "Resources"));
                var labelArgs = LabelcArgs(target);
                var labelStarted = DateTime.UtcNow;
                var (lExit, lOut, lErr, lElapsed) = SdlcRunner.Run(labelc.Path!, labelArgs);
                var failure = LabelcFailure(lExit,
                    lOut + "\n" + ReadIfWrittenSince(Path.Combine(package, "CompileLabels.log"), labelStarted));
                labels = new { exitCode = lExit, elapsedMs = (long)lElapsed.TotalMilliseconds, args = labelArgs, failure };
                if (failure is not null)
                {
                    exit = lExit != 0 ? lExit : 1;
                    tail = Tail(failure + "\n" + lOut + "\n" + lErr + "\n"
                                + ReadIfWrittenSince(Path.Combine(package, "CompileLabels.err.log"), labelStarted), 20);
                    models.Add(new { target.Model, target.Module, target.MetadataRoot, target.Project, labels, xppc = (object?)null });
                    break;
                }
            }

            // Asked for an incremental build that would miss an error or lose an OData action:
            // this model gets a full one, and the reply says why.
            var fullBuildReason = incremental
                ? IncrementalBuildGuard.FullBuildReason(target, IncrementalBuildGuard.ReadLastBuild(target))
                : null;
            if (fullBuildReason is not null)
                promoted.Add($"{target.Model} was built in full instead of incrementally: {fullBuildReason}");

            var args = XppcArgs(target, packagesRoot, incremental && fullBuildReason is null, xref,
                lastXrefModel: i == targets.Count - 1, extraReferenceFolders);
            var started = DateTime.UtcNow;
            var (xExit, xOut, xErr, xElapsed) = SdlcRunner.Run(xppc.Path!, args);
            lastXppcRun = i;
            if (xExit == 0)
            {
                lastSucceeded = i;
                IncrementalBuildGuard.RecordBuild(target, started);
            }
            // Only this run's log: a compiler that rejected its arguments writes none, and the
            // previous build's log would then be reported as this build's result.
            var logPath = Path.Combine(package, "BuildModelResult.log");
            var log = xOut + "\n" + xErr + "\n" + ReadIfWrittenSince(logPath, started);
            lockedLog ??= LockedBy(log, logPath);
            var found = XppcDiagnostics.Parse(log).Distinct().ToList();
            diagnostics.AddRange(found);
            stale |= XppcDiagnostics.IndicatesStaleSymbols(log);
            tail = Tail(log, 20);

            models.Add(new
            {
                target.Model,
                target.Module,
                target.MetadataRoot,
                target.Project,
                labels,
                fullBuildReason,
                xppc = new
                {
                    exitCode = xExit,
                    elapsedMs = (long)xElapsed.TotalMilliseconds,
                    errorCount = found.Count(d => d.Severity == "error"),
                    warningCount = found.Count(d => d.Severity == "warning"),
                    log = Path.Combine(package, "BuildModelResult.log"),
                    args,
                },
            });

            if (xExit != 0)
            {
                exit = xExit;
                promoted.AddRange(UncompiledReferences(target, packagesRoot, extraReferenceFolders ?? [])
                    .Select(r => $"{target.Model} references {r.Module}, which is not compiled: {r.Folder} has no " +
                                 $"bin\\Dynamics.AX.{r.Module}.dll. xppc reads a reference from its compiled assembly, so build {r.Module} in its own workspace first."));
                break;
            }
        }

        object? xrefIndexes = null;
        if (xref is not null && XrefIndexRecreateTarget(targets.Count, lastXppcRun, lastSucceeded) is { } r)
        {
            var recreateArgs = XrefIndexRecreateArgs(targets[r], packagesRoot, xref, extraReferenceFolders);
            var (rExit, _, _, rElapsed) = SdlcRunner.Run(xppc.Path!, recreateArgs);
            xrefIndexes = new
            {
                recreatedBy = targets[r].Model,
                reason = "the build stopped before its last model, which recreates the cross-reference indexes",
                exitCode = rExit,
                elapsedMs = (long)rElapsed.TotalMilliseconds,
                args = recreateArgs,
            };
        }
        sw.Stop();

        var errors = diagnostics.Where(d => d.Severity == "error").Select(Project).ToList();
        var warnings = diagnostics.Where(d => d.Severity == "warning").Select(Project).ToList();

        // A failed build with no compiler error and a log another process holds did not compile and
        // fail — it could not run. "0 errors" would read as a clean compile that failed for no reason.
        // Checked before the form-pattern check, whose errors would otherwise hide it.
        if (lockedLog is not null && exit != 0 && errors.Count == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BuildLogLocked,
                $"The build could not write its log ({lockedLog}): another build — usually Visual Studio — is running on this package.",
                "Wait for the other build to finish (or close the Visual Studio build), then run `d365fo build` again.");
        }

        // xppc does not run the Visual Studio build's form-pattern task, so a form VS rejects
        // compiles here. Run the validator over what was built and report its errors. They are
        // warnings unless D365FO_FORM_PATTERN_ENFORCE=true: the catalog only approximates
        // Visual Studio's registry, and a model Visual Studio builds cleanly must not fail here.
        var patternEnforced = PatternEnforced();
        var patternErrors = formPatternCheck
            ? targets.Take(models.Count).SelectMany(t => FormPatternErrors(t, patternEnforced ? "error" : "warning")).ToList()
            : new List<object>();
        if (patternErrors.Count > 0 && patternEnforced)
        {
            errors.AddRange(patternErrors);
            if (exit == 0) exit = 1;
            promoted.Add($"{patternErrors.Count} form-pattern error(s) ({D365FO.Core.Bridge.ObjectModifyEngine.FormPatternEnforceKey}=true): Visual Studio may fail this build although xppc compiled it.");
        }
        else if (patternErrors.Count > 0)
        {
            warnings.AddRange(patternErrors);
            promoted.Add($"{patternErrors.Count} form-pattern finding(s) Visual Studio may reject (listed under warnings with rule FP…); " +
                         $"set {D365FO.Core.Bridge.ObjectModifyEngine.FormPatternEnforceKey}=true to count them as build errors.");
        }

        var payload = new
        {
            buildSucceeded = exit == 0,
            exitCode = exit,
            elapsedMs = sw.ElapsedMilliseconds,
            engine = "xppc",
            engineReason = reason,
            compiler = xppc.Path,
            incremental,
            xref = xref is null ? null : new
            {
                server = xref.Server ?? "(local)",
                database = xref.Database ?? "DYNAMICSXREFDB",
                source = xref.Source,
            },
            xrefIndexes,
            models,
            errorCount = errors.Count,
            warningCount = warnings.Count,
            errors,
            warnings,
            xppcDiagnostics = diagnostics.Count == 0 ? null : diagnostics.Select(Project).ToList(),
            formPatternCheck = !formPatternCheck ? "skipped (--no-pattern-check)"
                : patternEnforced ? "validated the built forms against their patterns; FP errors count as build errors (D365FO_FORM_PATTERN_ENFORCE=true)"
                : "validated the built forms against their patterns; FP errors are reported as warnings",
            // Said plainly, so a green xppc build is not read as a green Visual Studio build.
            checksNotRun = new[]
            {
                "best practices (xppbp): `d365fo bp check`",
                "database synchronization",
                "Visual Studio build tasks other than the form-pattern check",
            },
            staleSymbols = stale
                ? "xppc reports stale symbols from a previous incremental build — build again without --incremental."
                : null,
            tail,
        };

        if (exit != 0) promoted.Insert(0, "build-failed");
        return ToolResult<object>.Success(payload, promoted.Count > 0 ? promoted : null);
    }

    /// <summary>
    /// Form-pattern errors of the forms a build covers: those its project lists, else every form
    /// of the model, reported with <paramref name="severity"/> (error when enforced, else warning).
    /// </summary>
    /// <param name="target">The built model.</param>
    /// <param name="severity">"error" or "warning".</param>
    internal static IEnumerable<object> FormPatternErrors(Target target, string severity = "error")
    {
        var formsDir = Path.Combine(target.MetadataRoot, target.Module, target.Model, "AxForm");
        if (!Directory.Exists(formsDir)) yield break;

        IEnumerable<string> files = Directory.EnumerateFiles(formsDir, "*.xml");
        if (target.Project is { } project && D365FO.Core.Journal.RnrProjRegistry.IsProjectFile(project))
        {
            var listed = ProjectForms(project);
            if (listed is not null)
                files = files.Where(f => listed.Contains(Path.GetFileNameWithoutExtension(f)));
        }

        foreach (var file in files)
        {
            string xml;
            try { xml = File.ReadAllText(file); }
            catch (IOException) { continue; }
            foreach (var v in D365FO.Core.FormPatterns.FormPatternValidator.ValidateXml(xml).Violations.Where(v => v.Severity == "error"))
            {
                yield return new
                {
                    severity,
                    kind = "FormPattern",
                    model = target.Model,
                    @object = Path.GetFileNameWithoutExtension(file),
                    member = v.Path,
                    line = (int?)null,
                    column = (int?)null,
                    message = $"{v.Rule}: {v.Excerpt}",
                    hint = v.Fix,
                };
            }
        }
    }

    private static HashSet<string>? ProjectForms(string project)
    {
        try
        {
            var root = System.Xml.Linq.XDocument.Load(project).Root;
            return root?.Descendants()
                .Select(e => (string?)e.Attribute("Include"))
                .Where(i => i is not null && i.Replace('/', '\\').StartsWith("AxForm\\", StringComparison.OrdinalIgnoreCase))
                .Select(i => Path.GetFileNameWithoutExtension(i!.Replace('/', '\\').Split('\\')[^1]))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static object Project(XppcDiagnostic d) => new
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
    };

    private static bool HasLabelFiles(string package)
    {
        try
        {
            // <package>\<model>\AxLabelFile\*.xml, for any model the package holds.
            return Directory.EnumerateDirectories(package)
                .Select(d => Path.Combine(d, "AxLabelFile"))
                .Any(d => Directory.Exists(d) && Directory.EnumerateFiles(d, "*.xml").Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static string ReadOrEmpty(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            // Read beside a writer: Visual Studio keeps the log open while it builds.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException ex)
        {
            return LockMarker + ex.Message;
        }
    }

    private const string LockMarker = "d365fo: build log unreadable: ";

    private static bool PatternEnforced()
    {
        try { return string.Equals(D365FoSettings.Resolve(D365FO.Core.Bridge.ObjectModifyEngine.FormPatternEnforceKey)?.Trim(), "true", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>
    /// The log file another process holds, when the compiler's output or the attempt to read the
    /// log says so (a sharing violation: "being used by another process"); else null.
    /// </summary>
    internal static string? LockedBy(string log, string logPath)
        => log.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
           || log.Contains(LockMarker, StringComparison.Ordinal)
            ? logPath
            : null;

    private static string ReadIfWrittenSince(string path, DateTime utc) =>
        File.Exists(path) && File.GetLastWriteTimeUtc(path) >= utc.AddSeconds(-2) ? ReadOrEmpty(path) : string.Empty;

    private static string Tail(string text, int lines) =>
        string.Join('\n', text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(lines));
}
