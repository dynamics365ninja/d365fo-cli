using D365FO.Core.Xref;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The <c>doctor</c> checks <c>xref.reachable</c> and <c>xref.populated</c>, with the database
/// and <c>SqlLocalDB</c> passed in. They warn, never fail, and say what they did not check.
/// </summary>
public sealed class XrefDoctorTests
{
    private const string LocalDb = "Server=(LocalDB)\\MSSQLLocalDB;Database=XRef_dev;Integrated Security=true";
    private const string Sql = "Server=sql01;Database=DYNAMICSXREFDB;Integrated Security=true";

    private static readonly XrefDoctor.CustomModel[] Models =
    [
        new("ContosoExt", "ContosoExt"),
        new("Fleet", "FleetPackage"),
    ];

    private static ProcessRunner State(string state, List<string>? calls = null) =>
        (file, args, _) =>
        {
            calls?.Add(file + " " + string.Join(" ", args));
            return new ProcessOutcome(0, $"Name:  MSSQLLocalDB\r\nState:  {state}\r\n");
        };

    private static readonly ProcessRunner NoProcess = (_, _, _) => throw new InvalidOperationException("SqlLocalDB must not run.");

    private static XrefDoctor.Probe Rows(params (string Module, bool HasRows)[] rows) =>
        (_, _) => new XrefDoctor.ProbeResult(null, rows.ToDictionary(r => r.Module, r => r.HasRows, StringComparer.OrdinalIgnoreCase));

    private static readonly XrefDoctor.Probe NoProbe = (_, _) => throw new InvalidOperationException("The database must not be opened.");

    private static IReadOnlyList<XrefDoctor.Check> Run(string? cs, XrefDoctor.Probe probe, ProcessRunner runner,
        IReadOnlyList<XrefDoctor.CustomModel>? models = null, TimeSpan? timeout = null) =>
        XrefDoctor.Run(cs, models ?? Models, probe, runner, timeout ?? TimeSpan.FromSeconds(5));

    private static XrefDoctor.Check Get(IReadOnlyList<XrefDoctor.Check> checks, string name) => Assert.Single(checks, c => c.Name == name);

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Not_configured_is_reported_and_nothing_is_probed(string? configured)
    {
        var checks = Run(configured, NoProbe, NoProcess);

        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.False(reachable.Warn);
        Assert.StartsWith("not configured", reachable.Detail);
        Assert.StartsWith("not checked", Get(checks, XrefDoctor.Populated).Detail);
    }

    [Fact]
    public void A_stopped_LocalDB_instance_is_idle_reported_and_not_opened()
    {
        var calls = new List<string>();

        var checks = Run(LocalDb, NoProbe, State("Stopped", calls));

        Assert.Equal(["SqlLocalDB info MSSQLLocalDB"], calls);
        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.False(reachable.Warn);
        Assert.Contains("Stopped", reachable.Detail);
        Assert.Contains("Not opened", reachable.Detail);
        Assert.Contains("--repair-localdb", reachable.Detail);
        var populated = Get(checks, XrefDoctor.Populated);
        Assert.False(populated.Warn);
        Assert.StartsWith("not checked", populated.Detail);
    }

    [Fact]
    public void A_LocalDB_state_other_than_running_or_stopped_warns_and_is_not_opened()
    {
        var checks = Run(LocalDb, NoProbe, State("Starting"));

        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.True(reachable.Warn);
        Assert.Contains("Starting", reachable.Detail);
        Assert.Contains("Not opened", reachable.Detail);
        Assert.True(Get(checks, XrefDoctor.Populated).Warn);
    }

    [Fact]
    public void An_unreachable_server_warns_with_the_error_and_the_LocalDB_steps()
    {
        var checks = Run(LocalDb,
            (_, _) => new XrefDoctor.ProbeResult(XrefReferences.ServerUnreachable + "SqlException: The server was not found.", null),
            State("Running"));

        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.True(reachable.Warn);
        Assert.Contains("LocalDB instance 'MSSQLLocalDB': Running", reachable.Detail);
        Assert.Contains("The server was not found", reachable.Detail);
        Assert.Contains("SqlLocalDB stop MSSQLLocalDB", reachable.Detail);
        Assert.DoesNotContain(XrefReferences.ServerUnreachable, reachable.Detail);
        Assert.StartsWith("not checked", Get(checks, XrefDoctor.Populated).Detail);
    }

    [Fact]
    public void A_server_that_answered_with_an_error_gets_no_LocalDB_steps()
    {
        var checks = Run(LocalDb,
            (_, _) => new XrefDoctor.ProbeResult("SqlException: Cannot open database \"XRef_dev\" requested by the login.", null),
            State("Running"));

        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.True(reachable.Warn);
        Assert.Contains("Cannot open database", reachable.Detail);
        Assert.DoesNotContain("SqlLocalDB stop", reachable.Detail);
    }

    [Fact]
    public void A_probe_that_does_not_answer_in_time_is_cut_off()
    {
        var checks = Run(Sql, (_, _) => { Thread.Sleep(2000); return new XrefDoctor.ProbeResult(null, null); }, NoProcess,
            timeout: TimeSpan.FromMilliseconds(100));

        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.True(reachable.Warn);
        Assert.Contains("no answer within", reachable.Detail);
    }

    [Fact]
    public void A_custom_model_with_no_rows_warns_with_the_build_command()
    {
        var checks = Run(Sql, Rows(("ContosoExt", true), ("FleetPackage", false)), NoProcess);

        Assert.False(Get(checks, XrefDoctor.Reachable).Warn);
        var populated = Get(checks, XrefDoctor.Populated);
        Assert.True(populated.Warn);
        Assert.Contains("no rows for Fleet (module FleetPackage)", populated.Detail);
        Assert.Contains("`d365fo build --model Fleet --xref`", populated.Detail);
        Assert.Contains("rows for ContosoExt", populated.Detail);
        Assert.DoesNotContain("--model ContosoExt", populated.Detail);
    }

    [Fact]
    public void Every_custom_model_with_rows_is_ok()
    {
        var asked = new List<string>();
        var checks = Run(Sql, (_, modules) =>
        {
            asked.AddRange(modules);
            return new XrefDoctor.ProbeResult(null, new Dictionary<string, bool> { ["ContosoExt"] = true, ["FleetPackage"] = true });
        }, NoProcess);

        Assert.Equal(["ContosoExt", "FleetPackage"], asked);
        var reachable = Get(checks, XrefDoctor.Reachable);
        Assert.False(reachable.Warn);
        Assert.Contains("Opened and queried", reachable.Detail);
        var populated = Get(checks, XrefDoctor.Populated);
        Assert.False(populated.Warn);
        Assert.Equal("rows for ContosoExt, Fleet (module FleetPackage).", populated.Detail);
    }

    [Fact]
    public void A_running_LocalDB_instance_is_opened()
    {
        var calls = new List<string>();

        var checks = Run(LocalDb, Rows(("ContosoExt", true), ("FleetPackage", true)), State("Running", calls));

        Assert.Single(calls);
        Assert.False(Get(checks, XrefDoctor.Reachable).Warn);
        Assert.False(Get(checks, XrefDoctor.Populated).Warn);
    }

    [Fact]
    public void A_model_with_no_known_package_is_named_as_not_checked()
    {
        var checks = Run(Sql, Rows(("ContosoExt", true)), NoProcess,
            models: [new("ContosoExt", "ContosoExt"), new("LabelsOnly", null)]);

        var populated = Get(checks, XrefDoctor.Populated);
        Assert.True(populated.Warn);
        Assert.Contains("not checked for LabelsOnly", populated.Detail);
    }

    [Fact]
    public void No_custom_model_is_said_not_to_be_checked()
    {
        var checks = Run(Sql, Rows(), NoProcess, models: []);

        var populated = Get(checks, XrefDoctor.Populated);
        Assert.False(populated.Warn);
        Assert.StartsWith("not checked", populated.Detail);
    }

    [Fact]
    public void A_connection_string_that_does_not_parse_warns()
    {
        var checks = Run("this is=not;valid", NoProbe, NoProcess);

        Assert.True(Get(checks, XrefDoctor.Reachable).Warn);
        Assert.True(Get(checks, XrefDoctor.Populated).Warn);
    }

    [Fact]
    public void Credentials_never_reach_the_detail()
    {
        var checks = Run("Server=sql01;Database=XRef;User ID=reader;Password=s3cret", Rows(("ContosoExt", true), ("FleetPackage", true)), NoProcess);

        Assert.All(checks, c => Assert.DoesNotContain("s3cret", c.Detail));
    }
}
