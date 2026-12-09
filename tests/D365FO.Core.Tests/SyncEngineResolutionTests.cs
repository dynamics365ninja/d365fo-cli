using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>d365fo sync</c> started a bare <c>SyncEngine.exe</c> and let PATH decide. On a OneBox the
/// exe is in <c>PackagesLocalDirectory\bin</c>, which is not on PATH, so the command always
/// failed. These tests cover the lookup and the arguments without a VM: the file system and
/// PATH are injected.
/// </summary>
public class SyncEngineResolutionTests
{
    private static readonly string Packages = Path.Combine(Path.GetTempPath(), "pkgs", "PackagesLocalDirectory");
    private static readonly string OneBoxC = Path.Combine(Path.GetTempPath(), "c", "AosService", "PackagesLocalDirectory");
    private static readonly string OneBoxK = Path.Combine(Path.GetTempPath(), "k", "AosService", "PackagesLocalDirectory");

    private static string Exe(string root) => Path.Combine(root, "bin", "SyncEngine.exe");

    private static BuildTooling.SyncEngineResolution Resolve(
        string? explicitPath = null, string? configured = null, string? packages = null,
        string? onPath = null, params string[] existing) =>
        BuildTooling.ResolveSyncEngine(explicitPath, configured, packages, [OneBoxC, OneBoxK],
            p => existing.Contains(p, StringComparer.OrdinalIgnoreCase), () => onPath);

    [Fact]
    public void The_configured_packages_root_is_probed_first()
    {
        var r = Resolve(packages: Packages, existing: [Exe(Packages), Exe(OneBoxC)]);

        Assert.True(r.Tool.Ok);
        Assert.Equal(Exe(Packages), r.Tool.Path);
        Assert.Equal(@"packages\bin", r.Tool.Source);
        Assert.Equal(Packages, r.PackagesRoot);
    }

    [Fact]
    public void Without_a_packages_root_the_OneBox_locations_are_found()
    {
        var r = Resolve(existing: [Exe(OneBoxK)]);

        Assert.True(r.Tool.Ok);
        Assert.Equal(Exe(OneBoxK), r.Tool.Path);
        Assert.Equal(OneBoxK, r.PackagesRoot);
        Assert.Equal([Exe(OneBoxC), Exe(OneBoxK)], r.Tried);
    }

    [Fact]
    public void A_packages_root_that_is_also_a_OneBox_root_is_probed_once()
    {
        var r = Resolve(packages: OneBoxC);

        Assert.Equal([Exe(OneBoxC), Exe(OneBoxK), "PATH"], r.Tried);
    }

    [Fact]
    public void PATH_is_the_last_resort()
    {
        var onPath = Exe(Path.Combine(Path.GetTempPath(), "elsewhere"));
        var r = Resolve(packages: Packages, onPath: onPath);

        Assert.True(r.Tool.Ok);
        Assert.Equal(onPath, r.Tool.Path);
        Assert.Equal("PATH", r.Tool.Source);
        Assert.Equal("PATH", r.Tried[^1]);
    }

    [Fact]
    public void An_explicit_tool_path_wins_over_everything_else()
    {
        var custom = Path.Combine(Path.GetTempPath(), "tools", "SyncEngine.exe");
        var r = Resolve(explicitPath: custom, configured: Exe(OneBoxK), packages: Packages,
            existing: [custom, Exe(OneBoxK), Exe(Packages)]);

        Assert.Equal(custom, r.Tool.Path);
        Assert.Equal("--tool", r.Tool.Source);
        Assert.Null(r.PackagesRoot);
    }

    [Fact]
    public void The_setting_wins_over_the_packages_root()
    {
        var r = Resolve(configured: Exe(OneBoxK), packages: Packages, existing: [Exe(OneBoxK), Exe(Packages)]);

        Assert.Equal(Exe(OneBoxK), r.Tool.Path);
        Assert.Equal(BuildTooling.SyncEngineEnvVar, r.Tool.Source);
        Assert.Equal(OneBoxK, r.PackagesRoot);
    }

    [Fact]
    public void A_missing_explicit_path_is_an_error_not_a_fallback()
    {
        var custom = Path.Combine(Path.GetTempPath(), "nowhere", "SyncEngine.exe");
        var r = Resolve(explicitPath: custom, existing: [Exe(OneBoxC)]);

        Assert.False(r.Tool.Ok);
        Assert.Contains(custom, r.Tool.Problem);
        Assert.Equal([custom], r.Tried);
    }

    [Fact]
    public void When_nothing_is_found_the_problem_lists_every_path_tried_and_the_fix()
    {
        var r = Resolve(packages: Packages);

        Assert.False(r.Tool.Ok);
        Assert.Equal([Exe(Packages), Exe(OneBoxC), Exe(OneBoxK), "PATH"], r.Tried);
        foreach (var path in r.Tried) Assert.Contains(path, r.Tool.Problem);
        Assert.Contains("--tool", r.Tool.Problem);
        Assert.Contains(BuildTooling.SyncEngineEnvVar, r.Tool.Problem);
        Assert.Contains("D365FO_PACKAGES_PATH", r.Tool.Problem);
    }

    [Fact]
    public void The_OneBox_roots_include_the_C_and_K_drives()
    {
        Assert.Contains(@"C:\AosService\PackagesLocalDirectory", BuildTooling.OneBoxPackagesRoots);
        Assert.Contains(@"K:\AosService\PackagesLocalDirectory", BuildTooling.OneBoxPackagesRoots);
    }

    [Fact]
    public void A_full_sync_passes_the_metadata_root_and_a_Windows_authentication_connection()
    {
        var args = SdlcRunner.SyncArguments(true, [], Packages, new SdlcRunner.SyncDatabase("localhost", "AxDB"));

        Assert.Equal(
        [
            "-syncmode=fullall",
            "-metadatabinaries=" + Packages,
            "-connect=Data Source=localhost;Initial Catalog=AxDB;Integrated Security=True;Enlist=True;Application Name=SyncEngine",
        ], args);
    }

    [Fact]
    public void A_partial_sync_passes_the_table_list()
    {
        var args = SdlcRunner.SyncArguments(false, ["CustTable", "MyTable"], Packages, new SdlcRunner.SyncDatabase(".", "AxDB"));

        Assert.Equal("-syncmode=partiallist", args[0]);
        Assert.Equal("-synclist=CustTable,MyTable", args[1]);
    }

    [Fact]
    public void A_partial_sync_without_tables_is_refused_before_anything_runs()
    {
        var r = SdlcRunner.Sync(null, full: false);

        Assert.False(r.Ok);
        Assert.Equal("NOTHING_TO_SYNC", r.Error!.Code);
        Assert.Contains("--table", r.Error.Hint);
    }

    [Fact]
    public void Full_and_tables_together_are_refused()
    {
        var r = SdlcRunner.Sync(null, full: true, tables: ["CustTable"]);

        Assert.False(r.Ok);
        Assert.Equal("BAD_INPUT", r.Error!.Code);
    }

    [Fact]
    public void An_unfound_engine_fails_with_the_paths_tried()
    {
        var empty = Directory.CreateTempSubdirectory("d365fo-sync-");
        try
        {
            var missing = Path.Combine(empty.FullName, "SyncEngine.exe");
            var r = SdlcRunner.Sync(missing, full: true);

            Assert.False(r.Ok);
            Assert.Equal("SYNC_ENGINE_NOT_FOUND", r.Error!.Code);
            Assert.Contains(missing, r.Error.Message);
            Assert.Contains(missing, r.Error.Hint);
        }
        finally
        {
            empty.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_database_is_read_from_the_AOS_web_config()
    {
        var root = Directory.CreateTempSubdirectory("d365fo-aos-");
        try
        {
            var packages = Path.Combine(root.FullName, "PackagesLocalDirectory");
            var webroot = Path.Combine(root.FullName, "webroot");
            Directory.CreateDirectory(webroot);
            File.WriteAllText(Path.Combine(webroot, "web.config"),
                "<configuration><appSettings>" +
                "<add key=\"DataAccess.DbServer\" value=\"SQL01\" />" +
                "<add key=\"DataAccess.Database\" value=\"AxDB_Dev\" />" +
                "<add key=\"DataAccess.SqlPwd\" value=\"not-read\" />" +
                "</appSettings></configuration>");

            Assert.Equal(Path.Combine(webroot, "web.config"), SdlcRunner.AosWebConfigPath(packages));
            Assert.Equal(new SdlcRunner.SyncDatabase("SQL01", "AxDB_Dev"),
                SdlcRunner.ReadAosDatabase(SdlcRunner.AosWebConfigPath(packages)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_missing_or_broken_web_config_gives_no_database()
    {
        var root = Directory.CreateTempSubdirectory("d365fo-aos-");
        try
        {
            var path = Path.Combine(root.FullName, "web.config");
            Assert.Null(SdlcRunner.ReadAosDatabase(path));

            File.WriteAllText(path, "<configuration><not closed");
            Assert.Null(SdlcRunner.ReadAosDatabase(path));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
