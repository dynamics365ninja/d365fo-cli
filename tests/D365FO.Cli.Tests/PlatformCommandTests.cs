using System.Text.Json;
using D365FO.Cli.Commands.Index;
using D365FO.Cli.Commands.Ops;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Platform;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>platform bind</c>, <c>platform status</c>, the doctor line and the refresh warning, against a
/// fixture XPP config folder with two platform versions of one UDE and a throw-away config root.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class PlatformCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-platform-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _xppDir;
    private readonly string _store;

    private static readonly string[] IsolatedKeys =
    {
        "D365FO_PACKAGES_PATH", "D365FO_BIN_PATH", "D365FO_CUSTOM_PACKAGES_PATH", "D365FO_EXTRA_PACKAGES_PATH",
        "D365FO_WORKSPACE_PATH", "D365FO_XREF_CONNECTIONSTRING", "D365FO_INDEX_DB", "D365FO_CUSTOM_MODELS",
        UdePlatform.StampVersionKey, UdePlatform.StampConfigKey,
    };

    public PlatformCommandTests()
    {
        _xppDir = Path.Combine(_root, "XPPConfig");
        _store = Path.Combine(_root, "repo", "Metadata");
        Directory.CreateDirectory(_xppDir);
        Directory.CreateDirectory(_store);
        foreach (var v in new[] { "10.0.100.1", "10.0.200.5" })
        {
            Directory.CreateDirectory(Path.Combine(Packages(v), "bin"));
            File.WriteAllText(Path.Combine(_xppDir, $"fleet-dev___{v}.json"), JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["CrossReferencesDatabaseName"] = "XRef_fleet-dev" + v.Replace(".", ""),
                ["CrossReferencesDbServerName"] = @"(LocalDB)\MSSQLLocalDB",
                ["ModelStoreFolder"] = _store,
                ["FrameworkDirectory"] = Packages(v),
            }));
        }

        Set(D365FoSettings.ConfigDirKey, Path.Combine(_root, "config"));
        Set(UdePlatform.XppConfigDirKey, _xppDir);
        Set(D365FoProfiles.ProfileKey, "fleet");
        foreach (var k in IsolatedKeys) Set(k, null);
        D365FoProfiles.FlagProfile = null;

        D365FoProfiles.Save("fleet", new Dictionary<string, string>
        {
            ["D365FO_PACKAGES_PATH"] = Packages("10.0.100.1"),
            ["D365FO_BIN_PATH"] = Path.Combine(Packages("10.0.100.1"), "bin"),
            ["D365FO_CUSTOM_PACKAGES_PATH"] = _store,
            ["D365FO_CUSTOM_MODELS"] = "FleetExt*",
            ["D365FO_LABEL_LANGUAGES"] = "en-us,da",
            ["D365FO_BRIDGE_ENABLED"] = "1",
        });
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        D365FoProfiles.FlagProfile = null;
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Packages(string version) => Path.Combine(_root, version, "PackagesLocalDirectory");
    private string ProfilePath => D365FoProfiles.GetProfilePath("fleet");

    private void Set(string key, string? value)
    {
        if (!_saved.ContainsKey(key)) _saved[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }

    private static Dictionary<string, string> ReadProfile(string path)
        => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;

    private static (int Exit, JsonElement Root) Run(Func<int> command)
    {
        var saved = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var exit = command();
            return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
        }
        finally
        {
            Console.SetOut(saved);
        }
    }

    private static (int Exit, JsonElement Root) Bind(string? xppConfig = null, bool dryRun = false)
        => Run(() => new PlatformBindCommand().Execute(null!,
            new PlatformBindCommand.Settings { Output = "json", XppConfig = xppConfig, DryRun = dryRun }));

    [Fact]
    public void Bind_picks_the_newest_config_and_keeps_every_other_key()
    {
        var (exit, root) = Bind();

        Assert.Equal(0, exit);
        Assert.True(root.GetProperty("data").GetProperty("written").GetBoolean());
        var profile = ReadProfile(ProfilePath);
        Assert.Equal(Packages("10.0.200.5"), profile["D365FO_PACKAGES_PATH"]);
        Assert.Equal(Path.Combine(Packages("10.0.200.5"), "bin"), profile["D365FO_BIN_PATH"]);
        Assert.Contains("Database=XRef_fleet-dev1002005", profile["D365FO_XREF_CONNECTIONSTRING"]);
        Assert.Equal("10.0.200.5", profile[UdePlatform.StampVersionKey]);
        Assert.Equal("fleet-dev___10.0.200.5", profile[UdePlatform.StampConfigKey]);
        Assert.Equal(_store, profile["D365FO_WORKSPACE_PATH"]);
        // Keys a bind does not own are left exactly as they were.
        Assert.Equal("FleetExt*", profile["D365FO_CUSTOM_MODELS"]);
        Assert.Equal("en-us,da", profile["D365FO_LABEL_LANGUAGES"]);
        Assert.Equal("1", profile["D365FO_BRIDGE_ENABLED"]);
        Assert.Equal(_store, profile["D365FO_CUSTOM_PACKAGES_PATH"]);

        // A second bind finds nothing to do.
        var (_, again) = Bind();
        Assert.True(again.GetProperty("data").GetProperty("alreadyBound").GetBoolean());
        Assert.False(again.GetProperty("data").GetProperty("written").GetBoolean());
    }

    [Fact]
    public void Bind_with_xpp_config_picks_that_one()
    {
        D365FoProfiles.Save("fleet", new Dictionary<string, string> { ["D365FO_PACKAGES_PATH"] = Packages("10.0.200.5") });

        var (exit, _) = Bind(xppConfig: "fleet-dev___10.0.100.1");

        Assert.Equal(0, exit);
        var profile = ReadProfile(ProfilePath);
        Assert.Equal(Packages("10.0.100.1"), profile["D365FO_PACKAGES_PATH"]);
        Assert.Equal("10.0.100.1", profile[UdePlatform.StampVersionKey]);
    }

    [Fact]
    public void Dry_run_shows_the_diff_and_writes_nothing()
    {
        var before = File.ReadAllBytes(ProfilePath);

        var (exit, root) = Bind(dryRun: true);

        Assert.Equal(0, exit);
        Assert.Equal(before, File.ReadAllBytes(ProfilePath));
        var data = root.GetProperty("data");
        Assert.False(data.GetProperty("written").GetBoolean());
        var change = data.GetProperty("changes").EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == "D365FO_PACKAGES_PATH");
        Assert.Equal(Packages("10.0.100.1"), change.GetProperty("before").GetString());
        Assert.Equal(Packages("10.0.200.5"), change.GetProperty("after").GetString());
    }

    [Fact]
    public void Unreadable_config_is_refused_and_nothing_is_written()
    {
        File.WriteAllText(Path.Combine(_xppDir, "fleet-dev___10.0.300.1.json"), "{ broken");
        var before = File.ReadAllBytes(ProfilePath);

        var (exit, root) = Bind();

        Assert.NotEqual(0, exit);
        Assert.Equal(D365FoErrorCodes.XppConfigUnreadable, root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllBytes(ProfilePath));
    }

    [Fact]
    public void Config_naming_a_missing_platform_folder_is_refused()
    {
        Directory.Delete(Path.Combine(_root, "10.0.200.5"), recursive: true);
        var before = File.ReadAllBytes(ProfilePath);

        var (exit, root) = Bind();

        Assert.NotEqual(0, exit);
        Assert.Equal(D365FoErrorCodes.PackagesPathNotFound, root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllBytes(ProfilePath));
    }

    [Fact]
    public void Bind_without_a_profile_is_refused()
    {
        Set(D365FoProfiles.ProfileKey, null);

        var (exit, root) = Bind();

        Assert.NotEqual(0, exit);
        Assert.Equal(D365FoErrorCodes.ProfileRequired, root.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(D365FoSettings.GetDefaultConfigPath()));
    }

    [Fact]
    public void Status_reports_the_newer_config_and_the_xref_database()
    {
        var (exit, root) = Run(() => new PlatformStatusCommand().Execute(null!, new PlatformStatusCommand.Settings { Output = "json" }));

        Assert.Equal(0, exit);
        var data = root.GetProperty("data");
        Assert.True(data.GetProperty("newerConfigExists").GetBoolean());
        Assert.Equal("10.0.100.1", data.GetProperty("profile").GetProperty("version").GetString());
        Assert.Equal("XRef_fleet-dev1002005", data.GetProperty("newest").GetProperty("xrefDatabase").GetString());
        Assert.Contains(root.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.StartsWith("platform-behind:"));
    }

    [Fact]
    public void Doctor_warns_when_the_profile_is_behind_and_not_after_a_bind()
    {
        static JsonElement? PlatformRow()
        {
            var (_, root) = Run(() => new DoctorCommand().Execute(null!, new DoctorCommand.Settings { Output = "json" }));
            foreach (var c in root.GetProperty("data").GetProperty("checks").EnumerateArray())
                if (c.GetProperty("name").GetString()!.StartsWith("platform.xppConfig")) return c;
            return null;
        }

        var behind = PlatformRow();
        Assert.NotNull(behind);
        Assert.Equal("warn", behind!.Value.GetProperty("severity").GetString());
        Assert.Contains("profile on 10.0.100.1, newer config 10.0.200.5 exists", behind.Value.GetProperty("detail").GetString());

        Bind();

        Assert.Equal("ok", PlatformRow()!.Value.GetProperty("severity").GetString());
    }

    [Fact]
    public void Doctor_has_no_platform_row_on_a_machine_without_xpp_configs()
    {
        Set(UdePlatform.XppConfigDirKey, Path.Combine(_root, "no-such-folder"));

        var (_, root) = Run(() => new DoctorCommand().Execute(null!, new DoctorCommand.Settings { Output = "json" }));

        Assert.DoesNotContain(root.GetProperty("data").GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("name").GetString()!.StartsWith("platform.xppConfig"));
    }

    [Fact]
    public void Refresh_reports_a_platform_change_and_does_not_rebuild_by_itself()
    {
        var db = Path.Combine(_root, "index.sqlite");
        Set("D365FO_INDEX_DB", db);
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
        {
            Classes = new[] { new ExtractedClass("SalesTable", null, false, false,
                Path.Combine(Packages("10.0.100.1"), "ApplicationSuite", "Foundation", "AxClass", "SalesTable.xml"),
                Array.Empty<ExtractedMethod>()) },
        });
        Bind();     // profile now on 10.0.200.5, the index still on 10.0.100.1
        try
        {
            static IndexRefreshCommand.Settings S(bool force, bool prune) =>
                new() { Output = "json", Force = force, Prune = prune };

            var (exit, root) = Run(() => IndexRefreshCommand.RefreshCore(OutputMode.Kind.Json, S(false, false)));
            Assert.Equal(0, exit);
            var warning = Assert.Single(root.GetProperty("warnings").EnumerateArray()).GetString()!;
            Assert.StartsWith("platform-changed:", warning);
            Assert.Contains("10.0.100.1", warning);
            Assert.Contains("10.0.200.5", warning);
            Assert.Contains("--force --prune", warning);
            // Reported, not acted on: the old platform's rows are still there.
            Assert.Contains(new MetadataRepository(db).ListModels(), m => m.Name == "ApplicationSuite");

            // The run the warning asks for says nothing more.
            var (_, full) = Run(() => IndexRefreshCommand.RefreshCore(OutputMode.Kind.Json, S(true, true)));
            Assert.False(full.TryGetProperty("warnings", out _));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }
}
