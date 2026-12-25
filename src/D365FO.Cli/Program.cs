using System.Globalization;
using D365FO.Cli;
using Spectre.Console.Cli;

// Globalization is not invariant (Microsoft.Data.SqlClient refuses to connect in that mode —
// see D365FO.Cli.csproj), so pin the culture instead: output, number formatting and parsing
// stay identical on a cs-CZ VM and an en-US laptop, as they were under invariant mode.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

// Global `--profile <name>` (issue #210). Spectre.Console.Cli has no real
// global options, so it is peeled off here before parsing. The name is also
// exported as D365FO_PROFILE so child processes (daemon, bridge, eval
// sub-runs) resolve against the same profile.
var (cliArgs, profileError) = ProfileArgs.Apply(args);
if (profileError is not null)
{
    WriteFailure(D365FO.Core.D365Json.Serialize(D365FO.Core.ToolResult<object>.Fail(
        profileError.Code, profileError.Message, profileError.Hint)));
    return 2;
}

// Global `--no-refresh`: a write re-indexes the model it touched before its result is
// rendered (see IndexAutoRefresh). Peeled off the same way, so every write command honours it.
var (refreshArgs, noRefresh) = AutoRefreshArgs.Strip(cliArgs);
// Exported like --profile, so `d365fo --no-refresh mcp serve` / `daemon start` (whose tool calls
// open their own scopes) and child processes honour it too.
if (noRefresh)
    Environment.SetEnvironmentVariable(D365FO.Core.Index.IndexAutoRefresh.EnvVar, "0");

// Bare `search <QUERY>` / `security <NAME>` run the scope-agnostic sub-command
// instead of failing with "Unknown command" (see ArgumentShapes).
refreshArgs = ArgumentShapes.Normalize(refreshArgs);

// Redirected output, NO_COLOR or TERM=dumb: help and tables render without ANSI escapes.
// Set globally too, since table renderers write through the AnsiConsole static.
var console = ConsoleSetup.ForThisProcess();
if (console is not null) Spectre.Console.AnsiConsole.Console = console;

var app = CliApp.Build(console);

using var autoRefresh = D365FO.Core.Index.IndexAutoRefresh.BeginScope(enabled: !noRefresh);
try
{
    // Opt-in read-through freshness (D365FO_READ_FRESHNESS_CLI=1): re-sync custom models edited
    // outside the CLI before a read queries the index. The outcome is shown with the result.
    RenderHelpers.PendingFreshness = ReadFreshnessArgs.Run(refreshArgs);
    return await app.RunAsync(refreshArgs);
}
catch (CommandParseException ex)
{
    // StrictParsing is on (see CliApp.Build), so an unknown/misspelled option
    // lands here instead of being silently swallowed. Render it as a normal
    // BAD_INPUT tool result rather than an UNHANDLED crash, so an agent reading
    // the JSON gets the same shape it gets for every other input mistake.
    WriteFailure(D365FO.Core.D365Json.Serialize(
        D365FO.Core.ToolResult<object>.Fail(
            "BAD_INPUT",
            ex.Message,
            ArgumentShapes.HintFor(refreshArgs, ex.Message))));
    return 2;
}
catch (D365FO.Core.ConfigUnreadableException ex)
{
    // `init` and `config` run past the entry-point check, and refuse to save over the file here.
    WriteFailure(D365FO.Core.D365Json.Serialize(
        D365FO.Core.ToolResult<object>.Fail(
            D365FO.Core.D365FoErrorCodes.ConfigUnreadable, ex.Message, D365FO.Core.ConfigUnreadableException.Hint)));
    return 2;
}
catch (Exception ex)
{
    WriteFailure(D365FO.Core.D365Json.Serialize(
        D365FO.Core.ToolResult<object>.Fail("UNHANDLED", ex.Message, ex.GetType().FullName)));
    return 2;
}

// A failure found before a command runs (a bad option, an unknown command, an unreadable config)
// goes to stdout like every command's own { ok: false } result. On stderr it was the only output
// a script did not get: PowerShell's `2>&1` turns a native stderr line into an error record
// ("d365fo.exe : {...}"), so `ConvertFrom-Json` failed. The exit code (2) still marks it.
static void WriteFailure(string json) => Console.Out.WriteLine(json);
