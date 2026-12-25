using D365FO.Core;
using D365FO.Core.Ops;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

// Thin wrappers around the Windows-only D365FO developer tools. All of them refuse to run on
// non-Windows hosts and emit a structured UNSUPPORTED_PLATFORM error so that agents can branch
// cleanly without inspecting stderr text.
//
// The invocations themselves are D365FO.Core.Ops.SdlcRunner, shared with the MCP `sdlc` tool:
// while they lived here, "does it compile?" was a question only a caller with a shell could ask,
// which is the wrong half of the audience to leave it with.

/// <summary>
/// <c>d365fo build</c> — compile X++ projects with LabelC/xppc (an <c>.rnrproj</c> cannot be built
/// by MSBuild outside Visual Studio, issue #211), anything else with MSBuild; structured
/// diagnostics either way.
/// </summary>
public sealed class BuildCommand : Command<BuildCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--msbuild <PATH>")]
        [System.ComponentModel.Description("MSBuild executable. Defaults to the Visual Studio MSBuild (via vswhere) ahead of the one on PATH, because the .NET Framework MSBuild cannot load the X++ build tasks. `d365fo doctor` reports the resolved path.")]
        public string? MsBuildPath { get; init; }

        [CommandOption("--project <PATH>")]
        [System.ComponentModel.Description("An .rnrproj, a solution, or a folder holding one. X++ projects are compiled with LabelC.exe + xppc.exe (see --engine). Defaults to the working directory.")]
        public string? ProjectPath { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Build these models (comma-separated) with LabelC.exe + xppc.exe instead of a project.")]
        public string? Model { get; init; }

        [CommandOption("--engine <ENGINE>")]
        [System.ComponentModel.Description("auto (default): X++ projects and --model go to xppc, anything else to MSBuild. xppc | msbuild force one. The .rnrproj MSBuild tasks run only inside Visual Studio, so msbuild fails with MSB4062 on an X++ project.")]
        public string Engine { get; init; } = "auto";

        [CommandOption("--incremental")]
        [System.ComponentModel.Description("xppc: compile only what changed since the last full build. Rebuild without it when xppc reports stale symbols.")]
        public bool Incremental { get; init; }

        [CommandOption("--xref")]
        [System.ComponentModel.Description("xppc: also update the cross-reference database (xppc -xref) named by D365FO_XREF_CONNECTIONSTRING, or the local DYNAMICSXREFDB when it is unset. This is what `find refs --xref` reads, and nothing else fills it for a custom model. Adds build time.")]
        public bool Xref { get; init; }

        [CommandOption("--no-pattern-check")]
        [System.ComponentModel.Description("xppc: skip validating the built forms against their patterns. By default form-pattern findings are reported as warnings (build errors with D365FO_FORM_PATTERN_ENFORCE=true), because the Visual Studio build fails on them and xppc does not check them.")]
        public bool NoPatternCheck { get; init; }

        [CommandOption("--packages <PATH>")]
        [System.ComponentModel.Description("PackagesLocalDirectory (FrameworkDirectory on UDE) holding bin\\xppc.exe. Defaults to D365FO_PACKAGES_PATH; models are also looked for under D365FO_CUSTOM_PACKAGES_PATH.")]
        public string? PackagesPath { get; init; }

        [CommandOption("--config <NAME>")]
        public string Configuration { get; init; } = "Debug";

        [CommandOption("--xppc-log <PATH>")]
        [System.ComponentModel.Description("Additional xppc.exe log file to parse for structured X++ compiler diagnostics (Dynamics.AX.<Model>.xppc.log).")]
        public string? XppcLogPath { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var guard = SdlcRunner.WindowsGuard("d365fo build");
        if (guard is not null) return RenderHelpers.Render(kind, guard);

        var result = SdlcRunner.Build(
            settings.MsBuildPath, settings.ProjectPath, settings.Configuration, settings.XppcLogPath,
            settings.Model, settings.Engine, settings.Incremental, settings.PackagesPath, settings.Xref, !settings.NoPatternCheck);

        // The build's own verdict rides in a warning so the diagnostics survive; the exit code
        // is what CI reads.
        var failed = result.Warnings?.Contains("build-failed") == true;
        var rc = RenderHelpers.Render(kind, result);
        return failed ? 1 : rc;
    }
}

/// <summary><c>d365fo sync</c> — database synchronisation through SyncEngine.</summary>
public sealed class SyncCommand : Command<SyncCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--tool <PATH>")]
        [System.ComponentModel.Description("Path to SyncEngine.exe. Defaults to D365FO_SYNCENGINE_PATH, then the bin folder of D365FO_PACKAGES_PATH, then the OneBox PackagesLocalDirectory on C:, K: or J:, then PATH.")]
        public string? SyncToolPath { get; init; }

        [CommandOption("--full")]
        [System.ComponentModel.Description("Sync every table, view and security object (-syncmode=fullall).")]
        public bool Full { get; init; }

        [CommandOption("--table <NAME>")]
        [System.ComponentModel.Description("Repeatable or comma separated: table or view for a partial sync (-synclist). Required unless --full.")]
        public string[] Tables { get; init; } = Array.Empty<string>();

        [CommandOption("--packages <PATH>")]
        [System.ComponentModel.Description("Metadata binaries root (-metadatabinaries). Defaults to D365FO_PACKAGES_PATH.")]
        public string? PackagesPath { get; init; }

        [CommandOption("--server <NAME>")]
        [System.ComponentModel.Description("SQL server. Defaults to DataAccess.DbServer in the AOS web.config, then localhost.")]
        public string? Server { get; init; }

        [CommandOption("--database <NAME>")]
        [System.ComponentModel.Description("Business database. Defaults to DataAccess.Database in the AOS web.config, then AxDB.")]
        public string? Database { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var guard = SdlcRunner.WindowsGuard("d365fo sync");
        if (guard is not null) return RenderHelpers.Render(kind, guard);

        return RenderHelpers.Render(kind, SdlcRunner.Sync(
            settings.SyncToolPath, settings.Full, settings.Tables, settings.PackagesPath, settings.Server, settings.Database));
    }
}

/// <summary>
/// Runs SysTest tests through the platform's own console runner.
/// </summary>
/// <remarks>
/// <para>
/// Issue #160. This command used to default to <c>SysTestRunner.exe</c> and pass
/// <c>--suite &lt;name&gt;</c>. Neither exists. The binary shipped in
/// <c>PackagesLocalDirectory\bin</c> is <b>SysTestConsole.exe</b>, and its options are
/// slash-prefixed and colon-joined — <c>/test:Class1,Class2</c>, <c>/xml:&lt;file&gt;</c>,
/// <c>/granularity:</c>, <c>/parallel</c>. Ground-truthed by running the real binary's usage
/// text on a D365FO host. The old defaults could never have worked, which is why nothing
/// noticed: the command was never run against a real installation.
/// </para>
/// <para>
/// The verdict always comes from the runner's XML result document, which is the input an L4
/// oracle needs; <c>--results</c> says where to keep it.
/// </para>
/// </remarks>
public sealed class TestRunCommand : Command<TestRunCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--runner <PATH>")]
        [System.ComponentModel.Description("Path to the runner. Defaults to D365FO_SYSTESTCONSOLE_PATH, then SysTestConsole.exe or SysTestConsole.<version>.exe in <packages>\\bin (OneBox roots too), then PATH.")]
        public string? RunnerPath { get; init; }

        [CommandOption("--test <NAME>")]
        [System.ComponentModel.Description("Repeatable: a test class, or one test as Class.method. A requested test that did not run makes the result not clean (exit code 2).")]
        public string[] TestClasses { get; init; } = Array.Empty<string>();

        [CommandOption("--suite <NAME>")]
        [System.ComponentModel.Description("Deprecated alias for --test; the runner has no notion of a suite.")]
        public string? Suite { get; init; }

        [CommandOption("--granularity <LEVEL>")]
        [System.ComponentModel.Description("Default | UnitTest | ScenarioTest.")]
        public string? Granularity { get; init; }

        [CommandOption("--results <PATH>")]
        [System.ComponentModel.Description("Keep the runner's XML result document here (/xml:). Without it a temporary document gives the verdict.")]
        public string? ResultsPath { get; init; }

        [CommandOption("--parallel")]
        [System.ComponentModel.Description("Run the tests through the batch framework in parallel.")]
        public bool Parallel { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var guard = SdlcRunner.WindowsGuard("d365fo test run");
        if (guard is not null) return RenderHelpers.Render(kind, guard);

        var classes = settings.TestClasses
            .Concat(string.IsNullOrWhiteSpace(settings.Suite) ? [] : new[] { settings.Suite! })
            .ToList();

        var outcome = SdlcRunner.RunTests(
            settings.RunnerPath, classes, settings.Granularity, settings.ResultsPath, settings.Parallel);

        var rc = RenderHelpers.Render(kind, outcome.Result);
        // A parsed run that is not clean is a failed run, whatever the exit code said.
        return rc != 0 ? rc : outcome.Clean == false ? 2 : 0;
    }
}

/// <summary><c>d365fo bp check</c> — Microsoft Best Practices via xppbp.exe.</summary>
public sealed class BpCheckCommand : Command<BpCheckCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--tool <PATH>")]
        public string? BpToolPath { get; init; }

        [CommandOption("--model <NAME>")]
        public string? Model { get; init; }

        [CommandOption("--packages <PATH>")]
        [System.ComponentModel.Description("PackagesLocalDirectory (or FrameworkDirectory on UDE). Defaults to D365FO_PACKAGES_PATH.")]
        public string? PackagesPath { get; init; }

        [CommandOption("--metadata <PATH>")]
        [System.ComponentModel.Description("Custom model metadata root (ModelStoreFolder on UDE). Defaults to --packages when not set.")]
        public string? MetadataPath { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("Count and list only the findings on the objects of this Visual Studio project.")]
        public string? Project { get; init; }

        [CommandOption("--moniker <MONIKER>")]
        [System.ComponentModel.Description("Repeatable: list only findings with this moniker, e.g. BPErrorLabelIsText. Counts are not filtered.")]
        public string[] Moniker { get; init; } = Array.Empty<string>();

        [CommandOption("--severity <LEVEL>")]
        [System.ComponentModel.Description("List only Error, Warning or Informational findings. Counts are not filtered.")]
        public string? Severity { get; init; }

        [CommandOption("--limit <N>")]
        [System.ComponentModel.Description("Most findings to list (default 100). The counts cover all of them; the full log is at xmlLog.")]
        public int Limit { get; init; } = 100;

        [CommandOption("--object <NAME>")]
        [System.ComponentModel.Description("Repeatable: count and list only the findings on this object (any kind). xppbp still checks the whole model.")]
        public string[] Objects { get; init; } = Array.Empty<string>();

        [CommandOption("--changed <REF>")]
        [System.ComponentModel.Description("Count and list only the findings on the model's objects changed against this git ref (HEAD, main, a commit), untracked ones included. Nothing changed: xppbp is not run.")]
        public string? Changed { get; init; }

        [CommandOption("--baseline <PATH>")]
        [System.ComponentModel.Description("Report only the findings this baseline file (from --write-baseline) does not hold: the new ones. Matched on moniker, path and message, not on line.")]
        public string? Baseline { get; init; }

        [CommandOption("--write-baseline <PATH>")]
        [System.ComponentModel.Description("Write every finding in scope to this file, to pass as --baseline on later runs.")]
        public string? WriteBaseline { get; init; }

        [CommandOption("--format <FMT>")]
        [System.ComponentModel.Description("'sarif' for SARIF 2.1.0 on stdout (CI code scanning), else the default envelope.")]
        public string? Format { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var guard = SdlcRunner.WindowsGuard("d365fo bp check");
        if (guard is not null) return RenderHelpers.Render(kind, guard);

        var sarif = string.Equals(settings.Format, "sarif", StringComparison.OrdinalIgnoreCase);
        if (settings.Format is not null && !sarif)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--format '{settings.Format}' is not known.", "Use --format sarif, or --output for the envelope."));

        var result = SdlcRunner.BpCheck(
            settings.Model, settings.BpToolPath, settings.PackagesPath, settings.MetadataPath,
            settings.Project, settings.Moniker, settings.Severity, settings.Limit,
            new BpCheckScope(settings.Objects, settings.Changed, settings.Baseline, settings.WriteBaseline, sarif));

        // SARIF replaces the envelope, as `lint --format sarif` does: stdout is the document.
        if (sarif && result.Ok)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result.Data, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            }));
            foreach (var warning in result.Warnings ?? []) Console.Error.WriteLine($"warning: {warning}");
            return 0;
        }
        return RenderHelpers.Render(kind, result);
    }
}
