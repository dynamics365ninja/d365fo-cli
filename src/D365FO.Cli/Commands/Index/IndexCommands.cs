using D365FO.Core;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Index;

public sealed class IndexBuildCommand : Command<IndexBuildCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var cfg = D365FoSettings.FromEnvironment(settings.DatabasePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(cfg.DatabasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var repo = new MetadataRepository(cfg.DatabasePath);
        var applied = repo.EnsureSchema();

        var extraNote = cfg.CustomPackagesPaths.Count > 0
            ? $" Extra roots ({cfg.CustomPackagesPaths.Count}): {string.Join("; ", cfg.CustomPackagesPaths)}."
            : string.Empty;
        var result = ToolResult<object>.Success(new
        {
            databasePath = cfg.DatabasePath,
            packagesPath = cfg.PackagesPath,
            extraPackagesPaths = cfg.CustomPackagesPaths.Count > 0 ? cfg.CustomPackagesPaths : null,
            schemaVersion = MetadataRepository.CurrentSchemaVersion,
            schemaApplied = applied,
            note = applied
                ? $"Schema v{MetadataRepository.CurrentSchemaVersion} applied. Run 'd365fo index extract' to ingest metadata from PACKAGES_PATH.{extraNote}"
                : $"Schema already at v{MetadataRepository.CurrentSchemaVersion}. Run 'd365fo index extract' to ingest metadata from PACKAGES_PATH.{extraNote}",
        });

        return RenderHelpers.Render(kind, result, _ =>
        {
            if (applied)
                AnsiConsole.MarkupLine($"[green]OK[/] schema v{MetadataRepository.CurrentSchemaVersion} applied at [bold]{cfg.DatabasePath}[/]");
            else
                AnsiConsole.MarkupLine($"[green]OK[/] index ready at [bold]{cfg.DatabasePath}[/] (schema v{MetadataRepository.CurrentSchemaVersion})");
            if (cfg.PackagesPath is null)
                AnsiConsole.MarkupLine("[yellow]warn[/] D365FO_PACKAGES_PATH not set; extraction will require --packages.");
        });
    }
}

public sealed class IndexStatusCommand : Command<IndexStatusCommand.Settings>
{
    public sealed class Settings : D365OutputSettings { }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var cfg = D365FoSettings.FromEnvironment();
        var exists = File.Exists(cfg.DatabasePath);
        long sizeBytes = exists ? new FileInfo(cfg.DatabasePath).Length : 0;
        ExtractCounts? counts = null;
        string? statusWarning = null;
        IndexStaleness.StalenessResult? staleness = null;
        IndexPrune.Report? departed = null;
        if (exists)
        {
            try
            {
                var repo = RepoFactory.Create();
                counts = repo.CountAll();

                // Staleness check: newest metadata mtime vs. index bookkeeping.
                var roots = new List<string>();
                if (!string.IsNullOrEmpty(cfg.PackagesPath)) roots.Add(cfg.PackagesPath!);
                roots.AddRange(cfg.CustomPackagesPaths);
                if (roots.Count > 0)
                {
                    staleness = IndexStaleness.Check(repo, roots, cfg.CustomModels);
                    departed = IndexPrune.Find(repo, roots);
                }
            }
            catch (Exception ex)
            {
                statusWarning = $"Could not read index: {ex.Message}";
            }
        }

        var warnings = new List<string>();
        if (CustomModelFlags.Warning(CustomModelFlags.LastApplied) is { } flagsWarning)
            warnings.Add(flagsWarning);
        if (staleness is { IsStale: true })
            warnings.Add("stale-index");
        if (departed is { Departed.Count: > 0 })
            warnings.Add($"departed-models: {departed.Departed.Count} indexed model(s) no longer under any configured root "
                + $"({string.Join(", ", departed.Departed.Select(d => d.Model))}). {IndexPrune.PruneHint}");

        IndexCoverageResult? coverage = null;
        if (exists && statusWarning is null)
        {
            try
            {
                var coverageRoots = new List<string>();
                if (!string.IsNullOrEmpty(cfg.PackagesPath)) coverageRoots.Add(cfg.PackagesPath!);
                coverageRoots.AddRange(cfg.CustomPackagesPaths);
                coverage = IndexCoverage.Compute(RepoFactory.Create(), coverageRoots);
            }
            catch (Exception ex)
            {
                warnings.Add($"coverage-unchecked: {ex.Message}");
            }
        }
        if (coverage is { MissingRoots.Count: > 0 })
            warnings.Add($"coverage-unchecked: could not inspect configured packages root(s): {string.Join(", ", coverage.MissingRoots)}");
        if (coverage is { MissingCount: > 0 })
            warnings.Add($"partial-index: {coverage.MissingCount} of {coverage.ModelsOnDisk} model(s) on disk are not indexed " +
                         $"(e.g. {string.Join(", ", coverage.MissingModels.Take(5))}). Run `d365fo index refresh` or " +
                         "`d365fo index extract --model <MODEL>` (a model or package name).");

        var result = ToolResult<object>.Success(new
        {
            databasePath = cfg.DatabasePath,
            exists,
            sizeBytes,
            packagesPath = cfg.PackagesPath,
            extraPackagesPaths = cfg.CustomPackagesPaths.Count > 0 ? cfg.CustomPackagesPaths : null,
            workspacePath = cfg.WorkspacePath,
            customModels = cfg.CustomModels,
            labelLanguages = cfg.LabelLanguages,
            counts,
            coverage = coverage is null ? null : new
            {
                modelsOnDisk = coverage.ModelsOnDisk,
                modelsIndexed = coverage.ModelsIndexed,
                missingCount = coverage.MissingCount,
                missingModels = coverage.MissingModels,
                missingRoots = coverage.MissingRoots,
                complete = coverage.IsComplete,
            },
            staleness = staleness is null ? null : new
            {
                isStale = staleness.IsStale,
                detail = staleness.Detail,
                newestFile = staleness.NewestFile,
                newestFileMtimeUtc = staleness.NewestFileMtimeUtc,
                lastExtractedUtc = staleness.LastExtractedUtc,
                scannedFiles = staleness.ScannedFiles,
                truncated = staleness.Truncated,
                staleModels = staleness.StaleModels is { Count: > 0 } ? staleness.StaleModels : null,
                truncatedMeaning = staleness.Truncated
                    ? $"The modification-time scan stopped at {IndexStaleness.MaxScannedFiles} files. It says nothing about whether the index is complete — see `coverage`."
                    : null,
            },
            departedModels = departed is { Departed.Count: > 0 }
                ? departed.Departed.Select(d => new { model = d.Model, isCustom = d.IsCustom, indexedFolder = d.IndexedFolder, reason = d.Reason })
                : null,
            relocatedModels = departed is { Relocated.Count: > 0 }
                ? departed.Relocated.Select(r => new { model = r.Model, indexedFolder = r.IndexedFolder, currentFolder = r.CurrentFolder })
                : null,
            missingRoots = departed is { MissingRoots.Count: > 0 } ? departed.MissingRoots : null,
            warning = statusWarning,
        }, warnings: warnings.Count > 0 ? warnings : null);
        return RenderHelpers.Render(kind, result);
    }
}

public sealed class IndexExtractCommand : Command<IndexExtractCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--packages <PATH>")]
        public string? PackagesPath { get; init; }

        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Limit extraction to one model folder, or to every model of one package (e.g. `Foundation`, or the package `ApplicationSuite`). Optional.")]
        public string? OnlyModel { get; init; }

        [CommandOption("--since <ISO8601>")]
        [System.ComponentModel.Description("Skip models whose newest XML mtime is older than this timestamp. Enables mtime-based incremental refresh.")]
        public string? Since { get; init; }

        [CommandOption("--parallelism <N>")]
        [System.ComponentModel.Description("Number of models to parse in parallel. Defaults to half the CPU core count. SQLite writes are always serialized.")]
        public int? Parallelism { get; init; }

        [CommandOption("--extra-packages <PATH>")]
        [System.ComponentModel.Description("Additional PackagesLocalDirectory root(s) to include alongside --packages. Repeatable. Also reads D365FO_CUSTOM_PACKAGES_PATH (semicolon/comma-separated). Supports UDE setups with two separate metadata folders.")]
        public string[]? ExtraPackagesPaths { get; init; }

        [CommandOption("--index-source")]
        [System.ComponentModel.Description("Also full-text index X++ method bodies into MethodSourceFts (opt-in; enlarges the DB). Speeds up `find refs` and enables source search. Remembered per model: a later extract that passes neither this nor --no-index-source keeps it.")]
        public bool IndexSource { get; init; }

        [CommandOption("--no-index-source")]
        [System.ComponentModel.Description("Drop the extracted models' method bodies from MethodSourceFts and stop re-indexing them on later extracts.")]
        public bool NoIndexSource { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        if (IndexSync.ConflictingSourceFlags(settings.IndexSource, settings.NoIndexSource) is { } conflict)
            return RenderHelpers.Render(OutputMode.Resolve(settings.Output), conflict);
        var cfg = D365FoSettings.FromEnvironment(settings.DatabasePath);
        var extraPaths = MergeExtraPaths(settings.ExtraPackagesPaths, cfg.CustomPackagesPaths);
        return ExtractCore(
            OutputMode.Resolve(settings.Output),
            settings.PackagesPath,
            settings.DatabasePath,
            settings.OnlyModel,
            settings.Since,
            extraPackagesPaths: extraPaths,
            parallelism: settings.Parallelism,
            indexSource: IndexSync.SourceChoice(settings.IndexSource, settings.NoIndexSource));
    }

    /// <param name="indexSource">
    /// <c>true</c> / <c>false</c> to capture method bodies for every extracted model or none;
    /// <c>null</c> to keep, per model, what that model's last extract did.
    /// </param>
    internal static int ExtractCore(
        OutputMode.Kind kind,
        string? packagesOverride,
        string? databaseOverride,
        string? onlyModel,
        string? sinceIso,
        IReadOnlyDictionary<string, string?>? fingerprintsByModel = null,
        int? parallelism = null,
        IReadOnlyList<string>? extraPackagesPaths = null,
        bool? indexSource = null,
        bool prune = false,
        bool forced = false,
        IReadOnlyList<string>? warnings = null)
    {
        var cfg = D365FoSettings.FromEnvironment(databaseOverride);
        var root = packagesOverride ?? cfg.PackagesPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "MISSING_PACKAGES_PATH",
                "No packages path provided.",
                "Pass --packages <PATH> or set D365FO_PACKAGES_PATH."));
        }
        if (!Directory.Exists(root))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "PACKAGES_PATH_NOT_FOUND", $"Path does not exist: {root}"));
        }

        var repo = RepoFactory.Create(databaseOverride);

        // One writer per index file across processes: a second refresh, or an MCP index_sync,
        // waits here or is refused with INDEX_BUSY, instead of meeting this run's model
        // transactions in SQLite and failing half way with "database is locked". Held for the
        // whole run (released when this method returns, on this thread) because every model
        // write and the closing checkpoint belong to it.
        using var writeLock = IndexWriteLock.TryAcquire(repo.DatabasePath);
        if (writeLock is null) return RenderHelpers.Render(kind, IndexWriteLock.Busy(repo.DatabasePath));

        // Two extractors rather than one flag, because with no explicit choice the decision is
        // per model: a model whose bodies were indexed stays indexed, the rest stay lean.
        var sourceIndexedModels = indexSource is null ? repo.GetSourceIndexedModels() : null;
        bool CaptureSourceFor(string model) => indexSource ?? sourceIndexedModels!.Contains(model);
        var extractor = new MetadataExtractor { CaptureMethodSource = false };
        var sourceExtractor = new MetadataExtractor { CaptureMethodSource = true };
        var matcher = new ModelMatcher(cfg.CustomModels);
        int modelCount = 0;
        int customCount = 0;
        int skippedCount = 0;
        DateTime? since = null;
        if (!string.IsNullOrWhiteSpace(sinceIso))
        {
            if (!DateTime.TryParse(sinceIso, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var sinceParsed))
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                    "BAD_INPUT", $"Invalid --since timestamp: '{sinceIso}'."));
            }
            since = sinceParsed;
        }
        var per = new List<object>();
        var reasonCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var runSw = System.Diagnostics.Stopwatch.StartNew();

        // Effective model-level parallelism: default = half the CPU core count.
        // SQLite writes (ApplyExtract) are always serialized by the consumer
        // thread — only XML parsing runs in parallel.
        int effectiveParallelism = parallelism is > 0
            ? parallelism.Value
            : Math.Max(1, Environment.ProcessorCount / 2);

        // Pre-enumerate candidate model folders so we can report progress
        // *before* each model is parsed (useful when a single model like
        // ApplicationSuite takes many minutes).
        // For UDE setups (two separate PackagesLocalDirectory folders), callers
        // can pass extra roots via --extra-packages / D365FO_CUSTOM_PACKAGES_PATH.
        var modelDirs = EnumerateModelDirs(root, onlyModel).ToList();
        var validExtraRoots = new List<string>();
        foreach (var extra in extraPackagesPaths ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            if (!Directory.Exists(extra)) continue; // silently skip missing extra roots
            validExtraRoots.Add(extra);
            modelDirs.AddRange(EnumerateModelDirs(extra, onlyModel));
        }
        // Deduplicate: the same model folder reached from two roots is extracted once. Compared
        // by resolved path, because the packages root often links to a custom root's folders.
        modelDirs = IndexSync.DistinctModelDirs(modelDirs);

        // A filter that matches nothing used to "succeed" with zero models — indistinguishable
        // from a healthy extract, and the reason a package name passed to --model looked like a no-op.
        if (modelDirs.Count == 0 && !string.IsNullOrWhiteSpace(onlyModel))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "MODEL_NOT_FOUND",
                $"--model '{onlyModel}' matched no model or package under the packages root(s).",
                "Pass a model folder name (e.g. Foundation) or a package name (e.g. ApplicationSuite); " +
                "`d365fo index status` lists missing models under coverage.missingModels."));
        }

        // Largest models first: with bounded parallelism, starting the big
        // models (ApplicationSuite & co.) early shortens the overall makespan —
        // small models fill the tail instead of a giant model running alone.
        modelDirs = modelDirs
            .OrderByDescending(ApproximateModelSize)
            .ToList();
        var showProgress = kind != OutputMode.Kind.Json && !System.Console.IsOutputRedirected;

        // Per-model fingerprint-based skip list for refresh (§1.1). Callers
        // pass the current DB fingerprints; we skip any model whose freshly
        // computed fingerprint already matches. `--force` is modelled as an
        // empty dictionary so every model runs.
        var dbFingerprints = fingerprintsByModel ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        void ProcessAll(Action<string>? onStart, Action<string, ExtractBatch, long>? onDone)
        {
            // Producer-consumer pipeline: one or more producer threads parse model XML
            // while the single consumer (this thread) writes to SQLite. This overlaps
            // CPU-intensive XML parsing with I/O-intensive ApplyExtract calls.
            // Bounded capacity = effectiveParallelism + 1 limits peak RAM to roughly
            // (parallelism + 1) parsed batches at a time, capping memory usage while
            // keeping the consumer fed.
            var queue = new System.Collections.Concurrent.BlockingCollection<(
                ExtractBatch Batch, string Fp, DateTime StartedUtc, long ParseMs, string Reason)>(
                boundedCapacity: effectiveParallelism + 1);
            var cts = new System.Threading.CancellationTokenSource();

            var producer = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    // Parallel.ForEach over model directories: each iteration parses one
                    // model's XML fully before handing the ExtractBatch to the write queue.
                    // ExtractModel is itself parallel-internally (Parallel.Invoke over
                    // artifact kinds), so we avoid unbounded thread proliferation by using
                    // a degree capped to effectiveParallelism at the model level.
                    System.Threading.Tasks.Parallel.ForEach(
                        modelDirs,
                        new System.Threading.Tasks.ParallelOptions
                        {
                            MaxDegreeOfParallelism = effectiveParallelism,
                            CancellationToken = cts.Token,
                        },
                        modelDir =>
                        {
                            var model = Path.GetFileName(modelDir)!;
                            // One walk answers both questions below: the fingerprint and the
                            // newest mtime for --since come from the same scan.
                            var scan = IndexSync.ScanModel(modelDir);
                            var fp = IndexSync.FormatFingerprint(scan, cfg.LabelLanguages);
                            if (since.HasValue && scan.FileCount > 0 && scan.NewestUtc < since.Value)
                            {
                                System.Threading.Interlocked.Increment(ref skippedCount);
                                return;
                            }
                            if (dbFingerprints.TryGetValue(model, out var stored)
                                && !string.IsNullOrEmpty(stored)
                                && string.Equals(stored, fp, StringComparison.Ordinal))
                            {
                                System.Threading.Interlocked.Increment(ref skippedCount);
                                return;
                            }
                            var reason = RefreshReason.For(model, fingerprintsByModel, forced, since.HasValue);
                            var startedUtc = DateTime.UtcNow;
                            var parseSw = System.Diagnostics.Stopwatch.StartNew();
                            ExtractBatch batch;
                            try
                            {
                                batch = (CaptureSourceFor(model) ? sourceExtractor : extractor)
                                    .ExtractModel(modelDir, model, cfg.LabelLanguages, matcher.IsMatch(model));
                            }
                            catch { return; }
                            parseSw.Stop();
                            try { queue.Add((batch, fp, startedUtc, parseSw.ElapsedMilliseconds, reason), cts.Token); }
                            catch (OperationCanceledException) { /* consumer cancelled; stop */ }
                        });
                }
                catch (OperationCanceledException) { /* consumer cancelled; normal exit */ }
                finally { queue.CompleteAdding(); }
            });

            try
            {
                foreach (var (batch, fp, startedUtc, parseMs, reason) in queue.GetConsumingEnumerable())
                {
                    onStart?.Invoke(batch.Model);
                    var writeSw = System.Diagnostics.Stopwatch.StartNew();
                    var sourceIndexed = CaptureSourceFor(batch.Model);
                    repo.ApplyExtract(batch, fp, sourceIndexed);
                    writeSw.Stop();
                    var elapsedMs = parseMs + writeSw.ElapsedMilliseconds;
                    repo.RecordExtractionRun(batch.Model, startedUtc, elapsedMs,
                        batch.Tables.Count, batch.Classes.Count, batch.Edts.Count,
                        batch.Enums.Count, batch.Labels.Count, batch.IsCustom);
                    modelCount++;
                    if (batch.IsCustom) customCount++;
                    reasonCounts[reason] = reasonCounts.GetValueOrDefault(reason) + 1;
                    per.Add(new
                    {
                        model = batch.Model,
                        // Why this model was read rather than skipped (RefreshReason).
                        reason,
                        isCustom = batch.IsCustom,
                        tables = batch.Tables.Count,
                        classes = batch.Classes.Count,
                        edts = batch.Edts.Count,
                        enums = batch.Enums.Count,
                        menuItems = batch.MenuItems.Count,
                        coc = batch.CocExtensions.Count,
                        labels = batch.Labels.Count,
                        sourceIndexed,
                        elapsedMs,
                        // Split out so a slow extract can be attributed without a profiler:
                        // parse is XML off the packages folder, write is ApplyExtract's
                        // delete-and-reinsert against SQLite.
                        parseMs,
                        writeMs = writeSw.ElapsedMilliseconds,
                    });
                    onDone?.Invoke(batch.Model, batch, elapsedMs);
                }
            }
            finally
            {
                cts.Cancel(); // unblock producer if consumer exits early (exception or normal)
            }
            producer.GetAwaiter().GetResult(); // re-throw any unexpected producer exception
        }

        if (showProgress)
        {
            AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .Start("Extracting metadata…", sctx =>
                {
                    ProcessAll(
                        onStart: model =>
                        {
                            var pos = modelCount + 1;
                            sctx.Status($"[[{pos}/{modelDirs.Count}]] {Markup.Escape(model)}");
                        },
                        onDone: (model, batch, elapsedMs) =>
                        {
                            AnsiConsole.MarkupLine(
                                $"[green]✓[/] [[{modelCount}/{modelDirs.Count}]] {Markup.Escape(model)} " +
                                $"[grey](tables={batch.Tables.Count} classes={batch.Classes.Count} " +
                                $"edts={batch.Edts.Count} enums={batch.Enums.Count} " +
                                $"labels={batch.Labels.Count}{(batch.IsCustom ? " custom" : "")} " +
                                $"{elapsedMs}ms)[/]");
                        });
                });
        }
        else
        {
            ProcessAll(null, null);
        }

        // Models whose folder left every root are never visited above, so their rows would stay
        // forever. Only on request: a root that is missing right now protects its models, but a
        // caller who never asked for deletion should not get one from a refresh.
        IndexPrune.Report? pruneReport = null;
        IReadOnlyList<string>? pruned = null;
        if (prune)
        {
            var pruneRoots = new List<string?> { root, cfg.PackagesPath };
            pruneRoots.AddRange(extraPackagesPaths ?? Array.Empty<string>());
            pruneRoots.AddRange(cfg.CustomPackagesPaths);
            pruneReport = IndexPrune.Find(repo, pruneRoots);
            pruned = IndexPrune.Prune(repo, pruneReport);
        }

        // ApplyExtract only checkpoints once the WAL crosses its threshold, so flush what the
        // last models left behind rather than leaving it for whichever process opens next.
        repo.CheckpointWal();

        runSw.Stop();
        var totals = repo.CountAll();
        var result = ToolResult<object>.Success(new
        {
            packagesRoot = root,
            extraPackagesRoots = validExtraRoots.Count > 0 ? validExtraRoots : null,
            modelsProcessed = modelCount,
            modelsSkipped = skippedCount,
            since = since?.ToString("O"),
            customModelsMatched = customCount,
            customModelPatterns = cfg.CustomModels,
            elapsedMs = runSw.ElapsedMilliseconds,
            // How many models were read for each reason, and a sentence when the reason is one
            // that makes a refresh unexpectedly long (fingerprints cleared by an index upgrade).
            reasons = reasonCounts.Count > 0 ? reasonCounts : null,
            note = RefreshReason.Note(reasonCounts),
            perModel = per,
            pruned = prune ? pruned : null,
            relocatedModels = pruneReport is { Relocated.Count: > 0 }
                ? pruneReport.Relocated.Select(r => new { model = r.Model, indexedFolder = r.IndexedFolder, currentFolder = r.CurrentFolder })
                : null,
            missingRoots = pruneReport is { MissingRoots.Count: > 0 } ? pruneReport.MissingRoots : null,
            totals,
        }, warnings is { Count: > 0 } ? warnings : null);

        return RenderHelpers.Render(kind, result, _ =>
        {
            AnsiConsole.MarkupLine("[green]OK[/] index extract completed");
            AnsiConsole.MarkupLine($"models processed: [bold]{modelCount}[/], skipped: [bold]{skippedCount}[/], custom: [bold]{customCount}[/]");
            AnsiConsole.MarkupLine($"elapsed: [bold]{runSw.ElapsedMilliseconds}[/] ms");
            if (reasonCounts.Count > 0)
                AnsiConsole.MarkupLine("read because: " + Markup.Escape(string.Join(", ",
                    reasonCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))));
            if (RefreshReason.Note(reasonCounts) is { } reasonNote)
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(reasonNote)}[/]");
            foreach (var w in warnings ?? Array.Empty<string>())
                AnsiConsole.MarkupLine($"[yellow]! {Markup.Escape(w)}[/]");
            if (pruned is not null)
                AnsiConsole.MarkupLine(pruned.Count == 0
                    ? "pruned: [bold]0[/] (no indexed model has left the configured roots)"
                    : $"pruned: [bold]{pruned.Count}[/] ({Markup.Escape(string.Join(", ", pruned))})");

            var table = new Table().Border(TableBorder.Rounded).Title("[bold]Index Totals[/]");
            table.AddColumn("Artifact");
            table.AddColumn(new TableColumn("Count").RightAligned());
            table.AddRow("Tables", totals.Tables.ToString());
            table.AddRow("Classes", totals.Classes.ToString());
            table.AddRow("EDTs", totals.Edts.ToString());
            table.AddRow("Enums", totals.Enums.ToString());
            table.AddRow("Menu Items", totals.MenuItems.ToString());
            table.AddRow("CoC Extensions", totals.Coc.ToString());
            table.AddRow("Labels", totals.Labels.ToString());
            AnsiConsole.Write(table);
        });
    }

    /// <summary>
    /// Cheap per-model content fingerprint. Delegates to <see cref="IndexSync.ComputeFingerprint"/>
    /// so `index refresh` and `index sync` cannot disagree about whether a model has changed.
    /// </summary>
    internal static string ComputeFingerprint(string dir, IReadOnlyList<string>? labelLanguages = null)
        => IndexSync.ComputeFingerprint(dir, labelLanguages);

    /// <summary>
    /// Merges CLI-specified extra packages paths with those from the environment.
    /// Returns null if the combined list is empty (to avoid allocations in the common case).
    /// </summary>
    internal static IReadOnlyList<string>? MergeExtraPaths(string[]? cliPaths, IReadOnlyList<string> envPaths)
    {
        var all = (cliPaths ?? Array.Empty<string>())
            .Concat(envPaths)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return all.Count > 0 ? all : null;
    }

    /// <summary>
    /// Model directories under a packages root. Delegates to <see cref="IndexSync.EnumerateModelDirs"/>,
    /// which is also what the single-model sync walks — one definition of "this is a model".
    /// </summary>
    private static IEnumerable<string> EnumerateModelDirs(string packagesRoot, string? onlyModel)
        => IndexSync.EnumerateModelDirs(packagesRoot, onlyModel, matchPackageName: true);

    /// <summary>
    /// Cheap model-size proxy for extract scheduling: XML count in the
    /// dominant artifact folders. Avoids a full recursive walk per model.
    /// </summary>
    private static int ApproximateModelSize(string modelDir)
    {
        int count = 0;
        foreach (var sub in new[] { "AxClass", "AxTable", "AxForm", "AxEdt" })
        {
            var dir = Path.Combine(modelDir, sub);
            if (!Directory.Exists(dir)) continue;
            try { count += Directory.EnumerateFiles(dir, "*.xml", SearchOption.TopDirectoryOnly).Count(); }
            catch { /* unreadable — treat as empty */ }
        }
        return count;
    }
}

/// <summary>
/// Incremental refresh: runs <see cref="IndexExtractCommand"/> but skips every
/// model whose stored fingerprint (file count, newest mtime, hash of the file
/// names) still matches the disk — turning a full multi-minute rescan into a
/// couple of seconds on a warm workspace. When the index holds no fingerprints
/// it falls back to seeding <c>--since</c> from the index DB file's last-write
/// timestamp (with a 5-minute safety lookback).
/// </summary>
public sealed class IndexRefreshCommand : Command<IndexRefreshCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--packages <PATH>")]
        public string? PackagesPath { get; init; }

        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }

        [CommandOption("--model <NAME>")]
        public string? OnlyModel { get; init; }

        [CommandOption("--since <ISO8601>")]
        public string? Since { get; init; }

        [CommandOption("--force")]
        [System.ComponentModel.Description("Ignore any computed threshold and re-extract every model.")]
        public bool Force { get; init; }

        [CommandOption("--parallelism <N>")]
        [System.ComponentModel.Description("Number of models to parse in parallel. Defaults to half the CPU core count.")]
        public int? Parallelism { get; init; }

        [CommandOption("--extra-packages <PATH>")]
        [System.ComponentModel.Description("Additional PackagesLocalDirectory root(s). Repeatable. Also reads D365FO_CUSTOM_PACKAGES_PATH.")]
        public string[]? ExtraPackagesPaths { get; init; }

        [CommandOption("--index-source")]
        [System.ComponentModel.Description("Also full-text index X++ method bodies into MethodSourceFts (opt-in; enlarges the DB). Speeds up `find refs` and enables source search. Remembered per model: a later extract that passes neither this nor --no-index-source keeps it.")]
        public bool IndexSource { get; init; }

        [CommandOption("--no-index-source")]
        [System.ComponentModel.Description("Drop the extracted models' method bodies from MethodSourceFts and stop re-indexing them on later extracts.")]
        public bool NoIndexSource { get; init; }

        [CommandOption("--prune")]
        [System.ComponentModel.Description("Also delete the rows of models whose folder is no longer under any configured packages root (see `index status` departedModels). Models under a root that is missing right now are kept.")]
        public bool Prune { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
        => RefreshCore(OutputMode.Resolve(settings.Output), settings);

    internal static int RefreshCore(OutputMode.Kind kind, Settings settings)
    {
        if (IndexSync.ConflictingSourceFlags(settings.IndexSource, settings.NoIndexSource) is { } conflict)
            return RenderHelpers.Render(OutputMode.Resolve(settings.Output), conflict);
        var since = settings.Since;
        IReadOnlyDictionary<string, string?>? fingerprints = null;
        if (!settings.Force)
        {
            // Per-model fingerprint skip (§1.1). Cheap even for tens of models
            // because the fingerprint comes from one directory walk per model.
            try
            {
                var repo = RepoFactory.Create(settings.DatabasePath);
                fingerprints = repo.GetModelFingerprints();
            }
            catch
            {
                // Pre-v7 DB or opening failed — fall back to the --since path.
            }

            // The DB-mtime threshold is only a fallback for when there are no fingerprints to
            // compare. Applied on top of them it overrode the fingerprint: a rename or a delete
            // leaves every remaining file's mtime where it was, so the model looked older than the
            // threshold and was skipped even though its fingerprint had changed. A --since the
            // caller passed is still honoured as given.
            if (string.IsNullOrWhiteSpace(since) && fingerprints is null)
            {
                var cfg = D365FoSettings.FromEnvironment(settings.DatabasePath);
                if (File.Exists(cfg.DatabasePath))
                {
                    var dbMtime = File.GetLastWriteTimeUtc(cfg.DatabasePath);
                    since = (dbMtime - TimeSpan.FromMinutes(5)).ToString("O");
                }
            }
        }
        var cfg2 = D365FoSettings.FromEnvironment(settings.DatabasePath);
        var extraPaths = IndexExtractCommand.MergeExtraPaths(settings.ExtraPackagesPaths, cfg2.CustomPackagesPaths);
        var platformWarning = PlatformChangeWarning(settings, settings.PackagesPath ?? cfg2.PackagesPath);
        return IndexExtractCommand.ExtractCore(
            kind,
            settings.PackagesPath,
            settings.DatabasePath,
            settings.OnlyModel,
            since,
            fingerprints,
            parallelism: settings.Parallelism,
            extraPackagesPaths: extraPaths,
            indexSource: IndexSync.SourceChoice(settings.IndexSource, settings.NoIndexSource),
            prune: settings.Prune,
            forced: settings.Force,
            warnings: platformWarning is null ? null : new[] { platformWarning });
    }

    /// <summary>
    /// The refresh reads another platform than the standard models in the index came from, after a
    /// <c>platform bind</c> or a hand edit of the packages path. Reported, not acted on: reading every
    /// standard model again takes many minutes, so the caller chooses when.
    /// </summary>
    internal static string? PlatformChangeWarning(Settings settings, string? packagesRoot)
    {
        if (settings.Force && settings.Prune) return null;     // already the full run the warning would ask for
        try
        {
            var repo = RepoFactory.Create(settings.DatabasePath);
            var bound = D365FO.Core.Platform.UdePlatform.VersionFromPath(packagesRoot)
                        ?? D365FO.Core.Platform.UdePlatform.StampVersion();
            if (bound is null) return null;
            return D365FO.Core.Platform.UdePlatform.RefreshWarning(
                D365FO.Core.Platform.UdePlatform.IndexPlatform(repo), bound, settings.Force, settings.Prune);
        }
        catch
        {
            return null;    // no index yet, or a pre-v7 one: nothing to compare
        }
    }
}

/// <summary>
/// Persisted extraction telemetry (ROADMAP §1.3). Reads from
/// <c>ExtractionRuns</c>, which <see cref="IndexExtractCommand"/> appends to
/// after every per-model extract.
/// </summary>
public sealed class IndexHistoryCommand : Command<IndexHistoryCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Filter to a single model name.")]
        public string? Model { get; init; }

        [CommandOption("-n|--limit <N>")]
        [System.ComponentModel.Description("Row cap (default 50).")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create(settings.DatabasePath);
        var rows = repo.GetExtractionRuns(settings.Limit, settings.Model);
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            count = rows.Count,
            model = settings.Model,
            runs = rows.Select(r => new
            {
                runId = r.RunId,
                startedUtc = r.StartedUtc,
                model = r.Model,
                elapsedMs = r.ElapsedMs,
                tables = r.Tables,
                classes = r.Classes,
                edts = r.Edts,
                enums = r.Enums,
                labels = r.Labels,
                isCustom = r.IsCustom,
            }),
        }));
    }
}

/// <summary>
/// Runs VACUUM + ANALYZE on the SQLite index to reclaim space and refresh
/// query-planner statistics. Useful after large-scale re-extractions that
/// delete and re-insert many rows.
/// </summary>
public sealed class IndexOptimizeCommand : Command<IndexOptimizeCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create(settings.DatabasePath);
        var r = repo.Optimize();
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            sizeBeforeBytes = r.SizeBeforeBytes,
            sizeAfterBytes  = r.SizeAfterBytes,
            savedBytes      = r.SizeBeforeBytes - r.SizeAfterBytes,
            elapsedMs       = r.ElapsedMs,
        }), _ =>
        {
            long saved = r.SizeBeforeBytes - r.SizeAfterBytes;
            AnsiConsole.MarkupLine(
                $"[green]OK[/] VACUUM+ANALYZE complete in {r.ElapsedMs}ms " +
                $"(saved {saved / 1024.0:F1} KB)");
        });
    }
}

/// <summary>
/// Exports the index database as a GZip-compressed SQLite snapshot for
/// team sharing or CI artifact caching.
/// Usage: <c>d365fo index export --out index.gz</c>
/// </summary>
public sealed class IndexExportCommand : Command<IndexExportCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }

        [CommandOption("--out <PATH>")]
        [System.ComponentModel.Description("Destination .gz file path.")]
        public string? OutPath { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var cfg = D365FoSettings.FromEnvironment(settings.DatabasePath);
        if (!File.Exists(cfg.DatabasePath))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "INDEX_NOT_FOUND",
                $"Index not found at: {cfg.DatabasePath}",
                "Run 'd365fo index extract' first."));
        }

        var outPath = settings.OutPath
            ?? Path.ChangeExtension(cfg.DatabasePath, ".gz");
        outPath = Path.GetFullPath(outPath);
        var outDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // VACUUM INTO writes a clean, wal-checkpointed copy to a temp file so
        // the source DB stays open and consistent during the export.
        var tmpPath = outPath + ".tmp.sqlite";
        try
        {
            // Checkpoint + clean copy via VACUUM INTO (SQLite 3.27+), via Core.
            var repo = new D365FO.Core.Index.MetadataRepository(cfg.DatabasePath);
            repo.VacuumInto(tmpPath);

            // GZip compress the clean copy.
            using (var inStream  = File.OpenRead(tmpPath))
            using (var outStream = File.Create(outPath))
            using (var gz = new System.IO.Compression.GZipStream(
                outStream, System.IO.Compression.CompressionLevel.Optimal))
            {
                inStream.CopyTo(gz);
            }
        }
        finally
        {
            if (File.Exists(tmpPath)) try { File.Delete(tmpPath); } catch { }
        }

        sw.Stop();
        var sizeBytes = new FileInfo(outPath).Length;
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            source      = cfg.DatabasePath,
            output      = outPath,
            sizeBytes,
            elapsedMs   = sw.ElapsedMilliseconds,
        }), _ => AnsiConsole.MarkupLine(
            $"[green]OK[/] exported {sizeBytes / 1024.0:F1} KB → {Markup.Escape(outPath)} ({sw.ElapsedMilliseconds}ms)"));
    }
}

/// <summary>
/// Imports a previously exported GZip-compressed index snapshot.
/// Usage: <c>d365fo index import --from index.gz</c>
/// </summary>
public sealed class IndexImportCommand : Command<IndexImportCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--db <PATH>")]
        public string? DatabasePath { get; init; }

        [CommandOption("--from <PATH>")]
        [System.ComponentModel.Description("Source .gz file exported by 'd365fo index export'.")]
        public string? FromPath { get; init; }
    }

    // SQLite magic header: "SQLite format 3\0" (16 bytes).
    private static readonly byte[] SqliteMagic =
        System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0");

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrEmpty(settings.FromPath))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "MISSING_ARGUMENT",
                "Required option --from <PATH> was not provided."));
        }
        if (!File.Exists(settings.FromPath))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                "FILE_NOT_FOUND",
                $"Import file not found: {settings.FromPath}"));
        }

        var cfg = D365FoSettings.FromEnvironment(settings.DatabasePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(cfg.DatabasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tmpPath = cfg.DatabasePath + ".import.tmp";
        try
        {
            using (var inStream  = File.OpenRead(settings.FromPath!))
            using (var gz        = new System.IO.Compression.GZipStream(inStream, System.IO.Compression.CompressionMode.Decompress))
            using (var outStream = File.Create(tmpPath))
            {
                gz.CopyTo(outStream);
            }

            // Validate the decompressed file is a real SQLite DB via magic bytes.
            var header = new byte[16];
            using (var fs = File.OpenRead(tmpPath))
            {
                if (fs.Read(header, 0, 16) < 16 || !header.SequenceEqual(SqliteMagic))
                    throw new InvalidDataException("Imported file does not appear to be a valid SQLite database.");
            }

            // Atomic replace: move existing to .bak, move import to final path.
            if (File.Exists(cfg.DatabasePath))
                File.Move(cfg.DatabasePath, cfg.DatabasePath + ".bak", overwrite: true);
            File.Move(tmpPath, cfg.DatabasePath, overwrite: false);
        }
        catch
        {
            if (File.Exists(tmpPath)) try { File.Delete(tmpPath); } catch { }
            throw;
        }

        sw.Stop();
        var sizeBytes = new FileInfo(cfg.DatabasePath).Length;
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            source    = settings.FromPath,
            target    = cfg.DatabasePath,
            sizeBytes,
            elapsedMs = sw.ElapsedMilliseconds,
        }), _ => AnsiConsole.MarkupLine(
            $"[green]OK[/] imported {sizeBytes / 1024.0:F1} KB → {Markup.Escape(cfg.DatabasePath)} ({sw.ElapsedMilliseconds}ms)"));
    }
}
