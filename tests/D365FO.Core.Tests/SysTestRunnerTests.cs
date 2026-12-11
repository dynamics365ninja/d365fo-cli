using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary><c>test run</c>: finding the SysTest runner, and the checks before it starts.</summary>
public sealed class SysTestRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-systest-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // Paths built with Path.Combine, so the lookup is tested with this platform's separators.
    private static readonly string OneBox = Path.Combine(Path.GetTempPath(), "onebox", "PackagesLocalDirectory");
    private static readonly string Pkg = Path.Combine(Path.GetTempPath(), "pkg");
    private static string Bin(string root, string exe) => Path.Combine(root, "bin", exe);

    private static SysTestRunner.Resolution Resolve(string? explicitPath, string? configured, string? packages,
        string[] files, string? onPath = null) =>
        SysTestRunner.Resolve(explicitPath, configured, packages, [OneBox],
            f => files.Contains(f, StringComparer.OrdinalIgnoreCase),
            dir => files.Where(f => string.Equals(Path.GetDirectoryName(f), dir, StringComparison.OrdinalIgnoreCase)),
            () => onPath);

    [Fact]
    public void Finds_the_versioned_runner_in_the_OneBox_bin_folder()
    {
        var result = Resolve(null, null, null, [Bin(OneBox, "SysTestConsole.16.0.exe"), Bin(OneBox, "SysTestConsole.17.0.exe")]);
        Assert.True(result.Tool.Ok);
        Assert.Equal(Bin(OneBox, "SysTestConsole.17.0.exe"), result.Tool.Path);
    }

    [Fact]
    public void Prefers_the_plain_name_and_the_packages_root()
    {
        var result = Resolve(null, null, Pkg,
            [Bin(Pkg, "SysTestConsole.exe"), Bin(Pkg, "SysTestConsole.17.0.exe"), Bin(OneBox, "SysTestConsole.17.0.exe")]);
        Assert.Equal(Bin(Pkg, "SysTestConsole.exe"), result.Tool.Path);
        Assert.Equal(@"packages\bin", result.Tool.Source);
    }

    [Fact]
    public void An_explicit_path_that_does_not_exist_is_an_error_and_a_miss_lists_what_was_tried()
    {
        var bad = Resolve(Path.Combine(Pkg, "nope.exe"), null, null, [Bin(OneBox, "SysTestConsole.17.0.exe")]);
        Assert.False(bad.Tool.Ok);
        Assert.Contains("--runner", bad.Tool.Problem);

        var none = Resolve(null, null, Pkg, []);
        Assert.False(none.Tool.Ok);
        Assert.Contains(Path.Combine(Pkg, "bin"), none.Tool.Problem);
        Assert.Contains("PATH", none.Tool.Problem);
        var onPath = Path.Combine(Pkg, "SysTestConsole.exe");
        Assert.Equal(onPath, Resolve(null, null, null, [], onPath: onPath).Tool.Path);
    }

    [Theory]
    [InlineData("SysTestConsole.exe", "0.0")]
    [InlineData("SysTestConsole.17.0.exe", "17.0")]
    [InlineData("SysTestConsole.18.exe", "18.0")]
    [InlineData("SysTestConsole.vshost.exe", null)]
    public void Reads_the_version_from_the_name(string name, string? expected)
        => Assert.Equal(expected, SysTestRunner.VersionOf(name)?.ToString());

    private const string ShippedConfig = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <appSettings>
            <add key="DataAccess.Database" value="AxDbRain" />
            <add key="DataAccess.SqlUser" value="AOSUser" />
            <add key="DataAccess.SqlPwd" value="$CREDENTIAL_PLACEHOLDER$" />
            <add key="DataAccess.DbServer" value="." />
          </appSettings>
          <runtime>
            <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
              <dependentAssembly>
                <assemblyIdentity name="System.ValueTuple" publicKeyToken="cc7b13ffcd2ddd51" culture="neutral" />
                <bindingRedirect oldVersion="0.0.0.0-4.0.3.0" newVersion="4.0.3.0" />
              </dependentAssembly>
            </assemblyBinding>
          </runtime>
        </configuration>
        """;

    private (string Runner, string WebConfig) Layout(string config)
    {
        var bin = Path.Combine(_root, "AosService", "PackagesLocalDirectory", "bin");
        var webroot = Path.Combine(_root, "AosService", "webroot");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(Path.Combine(webroot, "bin"));
        var runner = Path.Combine(bin, "SysTestConsole.17.0.exe");
        File.WriteAllText(runner, "");
        File.WriteAllText(runner + ".config", config);
        File.WriteAllText(Path.Combine(webroot, "bin", "System.ValueTuple.dll"), "");
        var web = Path.Combine(webroot, "web.config");
        File.WriteAllText(web, """<configuration><appSettings><add key="DataAccess.DbServer" value="localhost" /><add key="DataAccess.Database" value="AxDB" /></appSettings></configuration>""");
        return (runner, web);
    }

    [Fact]
    public void The_shipped_config_is_reported_with_both_fixes()
    {
        var (runner, web) = Layout(ShippedConfig);

        var check = SysTestRunner.Check(runner, web);

        Assert.Equal(2, check.Problems.Count);
        Assert.Contains(check.Problems, p => p.Contains("System.ValueTuple") && p.Contains(Path.Combine(Path.GetDirectoryName(web)!, "bin", "System.ValueTuple.dll")));
        Assert.Contains(check.Problems, p => p.Contains("AOSUser") && p.Contains("Windows authentication"));
        Assert.Contains(check.Warnings, w => w.Contains("AxDbRain") && w.Contains("AxDB"));
    }

    [Fact]
    public void A_set_up_runner_passes()
    {
        var (runner, web) = Layout(ShippedConfig.Replace("AxDbRain", "AxDB").Replace("AOSUser", "").Replace("$CREDENTIAL_PLACEHOLDER$", ""));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(runner)!, "System.ValueTuple.dll"), "");

        var check = SysTestRunner.Check(runner, web);

        Assert.Empty(check.Problems);
        Assert.Empty(check.Warnings);
    }

    [Theory]
    [InlineData("System.Data.SqlClient.SqlException: Login failed for user 'AOSUser'.", "SqlUser")]
    [InlineData("Could not load file or assembly 'System.ValueTuple, Version=4.0.3.0'", "webroot")]
    [InlineData("Cannot read keys when either application does not have a console", "interactive")]
    [InlineData("Rainier Test Suite : 0 Run, 0 Failed", null)]
    public void Known_failures_get_a_hint(string output, string? expected)
    {
        var hint = SysTestRunner.HintFor(output);
        if (expected is null) Assert.Null(hint);
        else Assert.Contains(expected, hint);
    }
}
