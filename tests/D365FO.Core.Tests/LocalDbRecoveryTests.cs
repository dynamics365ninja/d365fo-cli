using System.Text.Json.Nodes;
using D365FO.Core.Xref;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The opt-in LocalDB stop and start behind <c>find refs --xref --repair-localdb</c>. Every
/// <c>SqlLocalDB</c> call goes to a recording runner: no test touches a real instance.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class LocalDbRecoveryTests : IDisposable
{
    private const string LocalDb = "Server=(LocalDB)\\MSSQLLocalDB;Database=XRef_dev;Integrated Security=true";

    private const string StartupFailure =
        "SqlException: A network-related or instance-specific error occurred while establishing a connection to SQL Server. "
        + "(provider: SQL Network Interfaces, error: 50 - Local Database Runtime error occurred. Error occurred during "
        + "LocalDB instance startup: SQL Server process failed to start.)";

    private readonly string? _saved = Environment.GetEnvironmentVariable(LocalDbControl.RecoverSetting);

    public LocalDbRecoveryTests() => Environment.SetEnvironmentVariable(LocalDbControl.RecoverSetting, null);

    public void Dispose() => Environment.SetEnvironmentVariable(LocalDbControl.RecoverSetting, _saved);

    private static readonly JsonObject Answer = new()
    {
        ["ok"] = true, ["symbol"] = "FleetVehicle", ["count"] = 1,
        ["items"] = new JsonArray(new JsonObject { ["source"] = "/Classes/FleetService/Methods/run", ["module"] = "Fleet", ["kind"] = "Type" }),
    };

    /// <summary>A runner that records each call and answers with <paramref name="exitCode"/>.</summary>
    private static ProcessRunner Recording(List<string> calls, int exitCode = 0, string output = "") =>
        (file, args, _) =>
        {
            calls.Add(file + " " + string.Join(" ", args));
            return new ProcessOutcome(exitCode, output);
        };

    /// <summary>A direct query that fails with <paramref name="firstError"/> until it has been asked <paramref name="failures"/> times.</summary>
    private static XrefSource FailingThen(string firstError, int failures)
    {
        var asked = 0;
        return (_, _, _, _, _, _) => ++asked <= failures ? (null, XrefReferences.ServerUnreachable + firstError) : ((JsonObject)Answer.DeepClone(), null);
    }

    [Theory]
    [InlineData(StartupFailure, true)]
    [InlineData("Error occurred during LocalDB instance startup: unable to get the LocalDB instance pipe name.", true)]
    [InlineData("SqlException: The specified LocalDB instance does not exist.", false)]
    [InlineData("SqlException: Connection Timeout Expired. The timeout period elapsed while attempting to consume the pre-login handshake.", false)]
    [InlineData("SqlException: Login failed for user 'CONTOSO\\dev'.", false)]
    [InlineData(null, false)]
    public void Only_a_failed_instance_startup_counts_as_recoverable(string? error, bool recoverable) =>
        Assert.Equal(recoverable, LocalDbControl.IsInstanceStartupFailure(error));

    [Theory]
    [InlineData(LocalDb, "MSSQLLocalDB")]
    [InlineData("Data Source=(localdb)\\ProjectsV13;Initial Catalog=X", "ProjectsV13")]
    [InlineData("Server=.;Database=DYNAMICSXREFDB;Integrated Security=true", null)]
    [InlineData("not a connection string", null)]
    [InlineData(null, null)]
    public void The_instance_is_read_from_a_LocalDB_data_source_only(string? connectionString, string? instance) =>
        Assert.Equal(instance, LocalDbControl.InstanceOf(connectionString));

    [Fact]
    public void Recovery_is_off_by_default_and_on_with_the_switch_or_the_setting()
    {
        Assert.False(LocalDbControl.RecoverEnabled(requested: false));
        Assert.True(LocalDbControl.RecoverEnabled(requested: true));

        Environment.SetEnvironmentVariable(LocalDbControl.RecoverSetting, "1");
        Assert.True(LocalDbControl.RecoverEnabled(requested: false));

        Environment.SetEnvironmentVariable(LocalDbControl.RecoverSetting, "0");
        Assert.False(LocalDbControl.RecoverEnabled(requested: false));
    }

    [Fact]
    public void Off_by_default_a_startup_failure_runs_nothing_and_the_hint_names_the_switch()
    {
        var calls = new List<string>();

        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: FailingThen(StartupFailure, failures: 1), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(false, LocalDb, Recording(calls)));

        Assert.False(r.Ok);
        Assert.Empty(calls);
        Assert.Contains("--repair-localdb", r.Error!.Hint);
        Assert.Contains(LocalDbControl.RecoverSetting, r.Error.Hint);
    }

    [Fact]
    public void Opted_in_a_startup_failure_stops_and_starts_the_instance_and_asks_once_more()
    {
        var calls = new List<string>();

        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: FailingThen(StartupFailure, failures: 1), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, LocalDb, Recording(calls)));

        Assert.True(r.Ok);
        Assert.Equal(["SqlLocalDB stop MSSQLLocalDB", "SqlLocalDB start MSSQLLocalDB"], calls);
        var data = Assert.IsType<JsonObject>(r.Data);
        Assert.True((bool?)data["recovered"]);
        Assert.NotNull(data["recoveryMs"]);
        Assert.Contains(r.Warnings!, w => w.Contains("up to a minute", StringComparison.Ordinal));
    }

    [Fact]
    public void The_recovery_is_reported_in_the_per_reference_shape_too()
    {
        var r = XrefReferences.Find("FleetVehicle", null, null, 200, lines: 1,
            direct: FailingThen(StartupFailure, failures: 1), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, LocalDb, Recording([])));

        Assert.True((bool?)Assert.IsType<JsonObject>(r.Data)["recovered"]);
    }

    [Fact]
    public void A_retry_that_fails_too_is_tried_once_and_says_so()
    {
        var calls = new List<string>();

        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: FailingThen(StartupFailure, failures: 5), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, LocalDb, Recording(calls)));

        Assert.False(r.Ok);
        Assert.Equal(2, calls.Count);
        Assert.Contains("LocalDB recovery", r.Error!.Message);
        Assert.Contains("retried query failed too", r.Error.Message);
        Assert.DoesNotContain("--repair-localdb", r.Error.Hint);
    }

    [Fact]
    public void A_failed_stop_is_reported_and_the_query_is_not_asked_again()
    {
        var asked = 0;
        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: (_, _, _, _, _, _) => { asked++; return (null, XrefReferences.ServerUnreachable + StartupFailure); },
            bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, LocalDb, Recording([], exitCode: 1, output: "Stop of LocalDB instance failed.")));

        Assert.False(r.Ok);
        Assert.Equal(1, asked);
        Assert.Contains("SqlLocalDB stop MSSQLLocalDB` failed: Stop of LocalDB instance failed.", r.Error!.Message);
    }

    [Theory]
    [InlineData("SqlException: The specified LocalDB instance does not exist.", LocalDb)]
    [InlineData(StartupFailure, "Server=sql01;Database=XRef;Integrated Security=true")]
    public void Nothing_is_restarted_for_another_error_or_another_server(string error, string connectionString)
    {
        var calls = new List<string>();

        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: FailingThen(error, failures: 1), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, connectionString, Recording(calls)));

        Assert.False(r.Ok);
        Assert.Empty(calls);
    }

    [Fact]
    public void An_answer_that_needed_no_recovery_carries_no_recovery_fields()
    {
        var calls = new List<string>();

        var r = XrefReferences.Find("FleetVehicle", null, null, 200, 0,
            direct: FailingThen(StartupFailure, failures: 0), bridge: null,
            localDb: new XrefReferences.LocalDbRecoveryOptions(true, LocalDb, Recording(calls)));

        Assert.True(r.Ok);
        Assert.Empty(calls);
        Assert.Null(Assert.IsType<JsonObject>(r.Data)["recovered"]);
        Assert.Null(r.Warnings);
    }

    [Theory]
    [InlineData("Name:               MSSQLLocalDB\r\nVersion:            15.0.4382.1\r\nState:              Running\r\n", "Running")]
    [InlineData("Name: MSSQLLocalDB\nState: Stopped\nLast start time: 04-Dec-26 09:42:05\n", "Stopped")]
    public void The_state_is_read_from_SqlLocalDB_info(string output, string state)
    {
        var calls = new List<string>();

        var (read, problem) = LocalDbControl.State("MSSQLLocalDB", Recording(calls, output: output));

        Assert.Equal(state, read);
        Assert.Null(problem);
        Assert.Equal(["SqlLocalDB info MSSQLLocalDB"], calls);
    }

    [Fact]
    public void An_unreadable_state_is_unknown_with_the_reason()
    {
        var (failed, why) = LocalDbControl.State("Nope", Recording([], exitCode: 1, output: "LocalDB instance \"Nope\" doesn't exist!"));
        Assert.Null(failed);
        Assert.Contains("doesn't exist", why);

        var (slow, timeout) = LocalDbControl.State("MSSQLLocalDB", (_, _, _) => new ProcessOutcome(-1, "", TimedOut: true));
        Assert.Null(slow);
        Assert.Contains("did not answer", timeout);
    }
}
