using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Platform;
using Xunit;
using static D365FO.Core.Tests.UdeStatusTests;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>ude deploy</c> with pac replaced: the deploy runs only when <c>--confirm</c> names the
/// target, a dry run never runs it, and pac is always told the target explicitly.
/// </summary>
public sealed class UdeDeployTests : IDisposable
{
    private const string Who = """
        Connected as admin@contoso.onmicrosoft.com
        Organization Information
          Friendly Name:          Contoso Dev
          Unique Name:            unq5f0e1c1a7b5e4c55
          Org URL:                https://contoso-dev.crm.dynamics.com/
          Environment ID:         2c8a0c1e-5d1f-4b5e-8d0a-7c1b9e6d4f22
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"udedeploy-{Guid.NewGuid():N}");
    private readonly string _package;

    public UdeDeployTests()
    {
        Directory.CreateDirectory(_root);
        _package = Path.Combine(_root, "FleetManagement.zip");
        File.WriteAllBytes(_package, new byte[] { 0x50, 0x4B, 0x05, 0x06 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>pac that knows <c>env who</c> and answers a deploy with <paramref name="deployExit"/>.</summary>
    private static FakeRunner Pac(int deployExit = 0, bool connected = true) => new(args =>
        args[0] == "env"
            ? (connected ? new ProcessOutcome(0, Who, "") : new ProcessOutcome(1, "", "No profiles were found on this computer."))
            : new ProcessOutcome(deployExit, "Deploying FleetManagement...\nDone.", deployExit == 0 ? "" : "Package deployment failed."));

    private UdeDeployRequest Request(string? confirm = null, bool dryRun = false, string? dbSync = null,
        string[]? modules = null, string? environment = null) =>
        new(_package, null, environment, dbSync, modules ?? Array.Empty<string>(), confirm, dryRun, null);

    private static bool Deployed(FakeRunner runner) => runner.Calls.Any(c => c.Args[0] == "package");

    [Fact]
    public void Without_confirm_nothing_is_deployed_and_the_refusal_names_the_target()
    {
        var pac = Pac();

        var result = UdeDeploy.Run(pac, "pac", Request(), null, canRun: true);

        Assert.Equal("CONFIRMATION_REQUIRED", result.Error?.Code);
        Assert.Contains("--confirm contoso-dev.crm.dynamics.com", result.Error!.Hint);
        Assert.False(Deployed(pac));
    }

    [Theory]
    [InlineData("fabrikam-dev.crm.dynamics.com")]
    [InlineData("contoso")]
    [InlineData("yes")]
    public void A_confirm_that_names_another_environment_refuses(string confirm)
    {
        var pac = Pac();

        var result = UdeDeploy.Run(pac, "pac", Request(confirm), null, canRun: true);

        Assert.Equal("CONFIRMATION_REQUIRED", result.Error?.Code);
        Assert.False(Deployed(pac));
    }

    [Fact]
    public void A_dry_run_shows_the_plan_and_runs_only_env_who_even_when_confirmed()
    {
        var pac = Pac();

        var result = UdeDeploy.Run(pac, "pac", Request("contoso-dev", dryRun: true), null, canRun: true);

        Assert.True(result.Ok, result.Error?.Message);
        var data = JsonSerializer.SerializeToElement(result.Data);
        Assert.False(data.GetProperty("deployed").GetBoolean());
        var command = data.GetProperty("plan").GetProperty("command").GetString()!;
        Assert.Contains("package deploy --package-type erp", command);
        Assert.Contains("--environment https://contoso-dev.crm.dynamics.com/", command);
        Assert.Contains("--db-sync None", command);
        Assert.Equal(new[] { "env", "who" }, pac.Calls.Single().Args);
    }

    [Theory]
    [InlineData("contoso-dev")]
    [InlineData("CONTOSO-DEV.crm.dynamics.com")]
    [InlineData("https://contoso-dev.crm.dynamics.com/")]
    [InlineData("2c8a0c1e-5d1f-4b5e-8d0a-7c1b9e6d4f22")]
    public void A_confirm_that_names_the_target_deploys_with_the_environment_passed_explicitly(string confirm)
    {
        var pac = Pac();

        var result = UdeDeploy.Run(pac, "pac", Request(confirm), null, canRun: true);

        Assert.True(result.Ok, result.Error?.Message);
        var deploy = pac.Calls.Single(c => c.Args[0] == "package").Args;
        Assert.Equal(new[] { "package", "deploy", "--package-type", "erp", "--package", _package,
            "--environment", "https://contoso-dev.crm.dynamics.com/", "--db-sync", "None", "--logConsole" }, deploy);
        Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("deployed").GetBoolean());
    }

    [Fact]
    public void A_failed_deploy_is_an_error_with_pac_output_and_where_the_logs_are()
    {
        var result = UdeDeploy.Run(Pac(deployExit: 1), "pac", Request("contoso-dev"), null, canRun: true);

        Assert.Equal("DEPLOY_FAILED", result.Error?.Code);
        Assert.Contains("Package deployment failed.", result.Error!.Message);
        Assert.Contains("Operation History", result.Error.Hint);
    }

    [Fact]
    public void A_timed_out_deploy_says_the_environment_may_still_be_deploying()
    {
        var pac = new FakeRunner(args => args[0] == "env"
            ? new ProcessOutcome(0, Who, "")
            : new ProcessOutcome(-1, "", "", TimedOut: true));

        var result = UdeDeploy.Run(pac, "pac", Request("contoso-dev"), null, canRun: true, TimeSpan.FromSeconds(1));

        Assert.Equal("DEPLOY_TIMED_OUT", result.Error?.Code);
        Assert.Contains("may still be running", result.Error!.Message);
    }

    [Fact]
    public void Off_windows_a_confirmed_deploy_is_refused_but_the_dry_run_works()
    {
        var pac = Pac();

        Assert.Equal("UNSUPPORTED_PLATFORM", UdeDeploy.Run(pac, "pac", Request("contoso-dev"), null, canRun: false).Error?.Code);
        Assert.True(UdeDeploy.Run(pac, "pac", Request(dryRun: true), null, canRun: false).Ok);
        Assert.False(Deployed(pac));
    }

    [Fact]
    public void Pac_not_connected_and_no_environment_refuses()
    {
        var result = UdeDeploy.Run(Pac(connected: false), "pac", Request("contoso-dev"), null, canRun: true);

        Assert.Equal("PAC_NOT_CONNECTED", result.Error?.Code);
    }

    [Fact]
    public void An_explicit_environment_is_the_target_and_the_confirm_must_name_it()
    {
        var pac = Pac();
        var request = Request("contoso-dev", environment: "https://fabrikam-test.crm.dynamics.com");

        Assert.Equal("CONFIRMATION_REQUIRED", UdeDeploy.Run(pac, "pac", request, null, canRun: true).Error?.Code);

        var ok = UdeDeploy.Run(pac, "pac", request with { Confirm = "fabrikam-test" }, null, canRun: true);
        Assert.True(ok.Ok, ok.Error?.Message);
        Assert.Contains(ok.Warnings!, w => w.Contains("not the environment pac is connected to"));
        Assert.Contains("https://fabrikam-test.crm.dynamics.com", pac.Calls.Last().Args);
    }

    [Fact]
    public void Module_sync_needs_modules_and_modules_need_module_sync()
    {
        Assert.Equal(D365FoErrorCodes.BadInput, UdeDeploy.Run(Pac(), "pac", Request("contoso-dev", dbSync: "Module"), null, true).Error?.Code);
        Assert.Equal(D365FoErrorCodes.BadInput, UdeDeploy.Run(Pac(), "pac", Request("contoso-dev", modules: new[] { "FleetManagement" }), null, true).Error?.Code);

        var pac = Pac();
        var ok = UdeDeploy.Run(pac, "pac", Request("contoso-dev", dbSync: "module", modules: new[] { "FleetManagement,FleetReporting" }), null, true);
        Assert.True(ok.Ok, ok.Error?.Message);
        var args = pac.Calls.Last().Args;
        Assert.Equal("Module", args[Array.IndexOf(args, "--db-sync") + 1]);
        Assert.Equal("FleetManagement,FleetReporting", args[Array.IndexOf(args, "--modules") + 1]);
    }

    [Fact]
    public void Incremental_sync_is_refused_with_the_pac_command_to_run_instead()
    {
        var result = UdeDeploy.Run(Pac(), "pac", Request("contoso-dev", dbSync: "Incremental"), null, true);

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error?.Code);
        Assert.Contains("--argument-file", result.Error!.Hint);
    }

    [Fact]
    public void A_missing_or_non_zip_package_is_refused_before_pac_runs()
    {
        var pac = Pac();
        var text = Path.Combine(_root, "notes.txt");
        File.WriteAllText(text, "x");

        Assert.Equal("FILE_NOT_FOUND", UdeDeploy.Run(pac, "pac", Request("contoso-dev") with { Package = Path.Combine(_root, "nope.zip") }, null, true).Error?.Code);
        Assert.Equal(D365FoErrorCodes.BadInput, UdeDeploy.Run(pac, "pac", Request("contoso-dev") with { Package = text }, null, true).Error?.Code);
        Assert.Empty(pac.Calls);
    }

    [Fact]
    public void A_target_other_than_the_xpp_config_environment_is_a_warning_in_the_plan()
    {
        var xpp = new PlatformStatus("C:/XPPConfig", true, Array.Empty<XppConfigFile>(), new[] { "fabrikam-dev" }, "fabrikam-dev",
            new XppConfigFile("fabrikam-dev___10.0.2345.67", "fabrikam-dev", new Version(10, 0, 2345, 67), "C:/XPPConfig/x.json"),
            null, null, null);

        var result = UdeDeploy.Run(Pac(), "pac", Request(dryRun: true), xpp, true);

        Assert.Contains(result.Warnings!, w => w.StartsWith("environment-mismatch:", StringComparison.Ordinal));
    }
}
