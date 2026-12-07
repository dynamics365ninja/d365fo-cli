using D365FO.Core.Index;
using D365FO.Core.Platform;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Reading the XPP configs of a unified developer environment and working out what a profile bound
/// to one of them needs. A fixture folder holds two platform versions of one environment.
/// </summary>
public sealed class UdePlatformTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-udeplatform-" + Guid.NewGuid().ToString("N"));
    private readonly string _xppDir;

    public UdePlatformTests()
    {
        _xppDir = Path.Combine(_root, "XPPConfig");
        Directory.CreateDirectory(_xppDir);
        WriteConfig("fleet-dev", "10.0.100.1");
        WriteConfig("fleet-dev", "10.0.200.5");
        // Not an XPP config: no ___<version> in the name.
        File.WriteAllText(Path.Combine(_xppDir, "notes.json"), "{}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Packages(string version) => Path.Combine(_root, version, "PackagesLocalDirectory");
    private string ModelStore => Path.Combine(_root, "repo", "Metadata");

    private void WriteConfig(string env, string version, string? body = null)
        => File.WriteAllText(Path.Combine(_xppDir, $"{env}___{version}.json"), body ?? $$"""
            {
              "CrossReferencesDatabaseName": "XRef_{{env}}{{version.Replace(".", "")}}",
              "CrossReferencesDbServerName": "(LocalDB)\\MSSQLLocalDB",
              "ModelStoreFolder": {{System.Text.Json.JsonSerializer.Serialize(ModelStore)}},
              "FrameworkDirectory": {{System.Text.Json.JsonSerializer.Serialize(Packages(version))}},
              "Description": "Cross Reference DB Name XRef_stale_name_from_an_older_copy."
            }
            """);

    private static IReadOnlyDictionary<string, string> Profile(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Configs_are_listed_newest_first_and_other_json_files_are_ignored()
    {
        var configs = UdePlatform.ListConfigs(_xppDir);

        Assert.Equal(new[] { "fleet-dev___10.0.200.5", "fleet-dev___10.0.100.1" }, configs.Select(c => c.Name));
        Assert.All(configs, c => Assert.Equal("fleet-dev", c.Environment));
    }

    [Fact]
    public void Missing_folder_lists_nothing_and_select_refuses()
    {
        var status = UdePlatform.Status(Path.Combine(_root, "nope"), null, null, null);

        Assert.False(status.DirectoryExists);
        Assert.Null(status.DoctorLine());
        var selected = UdePlatform.Select(status, null);
        Assert.False(selected.Ok);
        Assert.Equal(D365FoErrorCodes.XppConfigNotFound, selected.Error!.Code);
    }

    [Fact]
    public void Select_picks_the_newest_by_default_and_the_named_one_when_asked()
    {
        var status = UdePlatform.Status(_xppDir, Packages("10.0.100.1"), null, null);

        var newest = UdePlatform.Select(status, null);
        Assert.True(newest.Ok);
        Assert.Equal("fleet-dev___10.0.200.5", newest.Data!.File.Name);
        Assert.Equal(Packages("10.0.200.5"), newest.Data.FrameworkDirectory);
        // The field, not the free-text Description, names the database.
        Assert.Equal("XRef_fleet-dev1002005", newest.Data.XrefDatabase);

        var named = UdePlatform.Select(status, "fleet-dev___10.0.100.1.json");
        Assert.True(named.Ok);
        Assert.Equal("fleet-dev___10.0.100.1", named.Data!.File.Name);

        var unknown = UdePlatform.Select(status, "fleet-dev___9.9.9.9");
        Assert.False(unknown.Ok);
        Assert.Equal(D365FoErrorCodes.XppConfigNotFound, unknown.Error!.Code);
    }

    [Fact]
    public void An_unreadable_config_is_refused()
    {
        WriteConfig("fleet-dev", "10.0.300.1", "{ not json");
        var status = UdePlatform.Status(_xppDir, null, null, null);

        var selected = UdePlatform.Select(status, null);

        Assert.False(selected.Ok);
        Assert.Equal(D365FoErrorCodes.XppConfigUnreadable, selected.Error!.Code);
        Assert.Contains("fleet-dev___10.0.300.1", selected.Error.Message);
    }

    [Fact]
    public void A_config_without_FrameworkDirectory_is_refused()
    {
        WriteConfig("fleet-dev", "10.0.300.1", """{ "ModelStoreFolder": "C:\\x" }""");

        var selected = UdePlatform.Select(UdePlatform.Status(_xppDir, null, null, null), null);

        Assert.Equal(D365FoErrorCodes.XppConfigUnreadable, selected.Error!.Code);
    }

    [Fact]
    public void Two_environments_need_a_stamp_or_a_name()
    {
        WriteConfig("other-ude", "10.0.900.1");

        var unbound = UdePlatform.Status(_xppDir, null, null, null);
        Assert.Null(unbound.Environment);
        Assert.Equal(D365FoErrorCodes.XppConfigAmbiguous, UdePlatform.Select(unbound, null).Error!.Code);
        Assert.False(unbound.DoctorLine()!.Value.Warn);

        // The packages path names a version only one environment has.
        var byPath = UdePlatform.Status(_xppDir, Packages("10.0.100.1"), null, null);
        Assert.Equal("fleet-dev", byPath.Environment);
        Assert.Equal("fleet-dev___10.0.200.5", byPath.Newest!.Name);

        // The stamp wins, so the newer config of the other environment is never chosen.
        var stamped = UdePlatform.Status(_xppDir, null, "10.0.200.5", "fleet-dev___10.0.200.5");
        Assert.Equal("fleet-dev___10.0.200.5", UdePlatform.Select(stamped, null).Data!.File.Name);
    }

    [Fact]
    public void Doctor_warns_when_a_newer_config_exists()
    {
        var behind = UdePlatform.Status(_xppDir, Packages("10.0.100.1"), null, null).DoctorLine();
        Assert.NotNull(behind);
        Assert.True(behind!.Value.Warn);
        Assert.Contains("profile on 10.0.100.1, newer config 10.0.200.5 exists", behind.Value.Detail);

        var current = UdePlatform.Status(_xppDir, Packages("10.0.200.5"), null, null).DoctorLine();
        Assert.False(current!.Value.Warn);

        // A path with no version folder (a junction, a cloud VM) falls back to the stamp.
        var stampOnly = UdePlatform.Status(_xppDir, @"K:\AosService\PackagesLocalDirectory", "10.0.100.1", "fleet-dev___10.0.100.1");
        Assert.True(stampOnly.DoctorLine()!.Value.Warn);

        // Nothing says which platform: compared with nothing, and said so rather than passing as current.
        var unknown = UdePlatform.Status(_xppDir, @"K:\AosService\PackagesLocalDirectory", null, null).DoctorLine();
        Assert.False(unknown!.Value.Warn);
        Assert.Contains("not compared", unknown.Value.Detail);
    }

    [Fact]
    public void Bind_plan_changes_the_platform_keys_and_keeps_the_rest()
    {
        var config = UdePlatform.Select(UdePlatform.Status(_xppDir, null, null, null), null).Data!;
        var current = Profile(
            ("D365FO_PACKAGES_PATH", Packages("10.0.100.1")),
            ("D365FO_BIN_PATH", Path.Combine(Packages("10.0.100.1"), "bin")),
            ("D365FO_CUSTOM_PACKAGES_PATH", ModelStore + ";" + @"D:\Other\Metadata"),
            ("D365FO_WORKSPACE_PATH", @"D:\Workspace"),
            ("D365FO_XREF_CONNECTIONSTRING", "Server=x;Database=old;User Id=sa;Password=secret"),
            ("D365FO_CUSTOM_MODELS", "Fleet*"));

        var plan = UdePlatform.PlanBind(config, current);
        var keys = plan.Changes.Select(c => c.Key).ToList();

        Assert.Equal(new[]
        {
            "D365FO_PACKAGES_PATH", "D365FO_BIN_PATH", "D365FO_XREF_CONNECTIONSTRING",
            UdePlatform.StampVersionKey, UdePlatform.StampConfigKey,
        }, keys);
        Assert.Equal(Packages("10.0.200.5"), plan.Values["D365FO_PACKAGES_PATH"]);
        Assert.Equal("10.0.200.5", plan.Values[UdePlatform.StampVersionKey]);
        Assert.Contains("Integrated Security=true", plan.Values["D365FO_XREF_CONNECTIONSTRING"]);
        Assert.Contains("Database=XRef_fleet-dev1002005", plan.Values["D365FO_XREF_CONNECTIONSTRING"]);
        // The model store is already one of the custom roots, and the workspace was chosen on purpose.
        Assert.DoesNotContain("D365FO_CUSTOM_PACKAGES_PATH", keys);
        Assert.DoesNotContain("D365FO_WORKSPACE_PATH", keys);
        Assert.Contains(plan.Notes, n => n.Contains("D365FO_WORKSPACE_PATH kept"));
        Assert.DoesNotContain("D365FO_CUSTOM_MODELS", keys);

        // A password in the value being replaced is never echoed.
        var before = plan.Changes.Single(c => c.Key == "D365FO_XREF_CONNECTIONSTRING").Before;
        Assert.DoesNotContain("secret", UdePlatform.RedactSecrets(before));
    }

    [Fact]
    public void Bind_plan_adds_the_model_store_in_front_of_other_custom_roots()
    {
        var config = UdePlatform.Select(UdePlatform.Status(_xppDir, null, null, null), null).Data!;

        var plan = UdePlatform.PlanBind(config, Profile(("D365FO_CUSTOM_PACKAGES_PATH", @"D:\Other\Metadata")));

        Assert.Equal(ModelStore + ";" + @"D:\Other\Metadata", plan.Values["D365FO_CUSTOM_PACKAGES_PATH"]);
        Assert.Equal(ModelStore, plan.Values["D365FO_WORKSPACE_PATH"]);    // unset before, so set
    }

    [Fact]
    public void Binding_twice_changes_nothing()
    {
        var config = UdePlatform.Select(UdePlatform.Status(_xppDir, null, null, null), null).Data!;
        var first = UdePlatform.PlanBind(config, Profile());

        var second = UdePlatform.PlanBind(config, first.Values);

        Assert.Empty(second.Changes);
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\Dynamics365\10.0.2919.42\PackagesLocalDirectory", "10.0.2919.42")]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\Dynamics365\10.0.2919.42\PackagesLocalDirectory\ApplicationSuite\Foundation\AxClass\A.xml", "10.0.2919.42")]
    [InlineData(@"K:\AosService\PackagesLocalDirectory", null)]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\Dynamics365\Current\PackagesLocalDirectory", null)]
    [InlineData(null, null)]
    public void Version_is_read_from_the_version_folder_above_PackagesLocalDirectory(string? path, string? expected)
        => Assert.Equal(expected, UdePlatform.VersionFromPath(path)?.ToString());

    [Fact]
    public void Refresh_warning_fires_only_on_a_platform_change_that_the_run_does_not_already_handle()
    {
        var old = new Version(10, 0, 100, 1);
        var now = new Version(10, 0, 200, 5);

        Assert.Contains("platform-changed", UdePlatform.RefreshWarning(old, now, forced: false, prune: false));
        Assert.Contains("--force --prune", UdePlatform.RefreshWarning(old, now, forced: true, prune: false));
        Assert.Contains("--force --prune", UdePlatform.RefreshWarning(old, now, forced: false, prune: true));
        Assert.Null(UdePlatform.RefreshWarning(old, now, forced: true, prune: true));
        Assert.Null(UdePlatform.RefreshWarning(now, now, forced: false, prune: false));
        Assert.Null(UdePlatform.RefreshWarning(null, now, forced: false, prune: false));
    }

    [Fact]
    public void Index_platform_is_the_version_folder_of_the_standard_models()
    {
        var db = Path.Combine(_root, "index.sqlite");
        try
        {
            var repo = new MetadataRepository(db);
            repo.EnsureSchema();
            repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuite") with
            {
                Classes = new[] { new ExtractedClass("SalesTable", null, false, false,
                    Path.Combine(Packages("10.0.100.1"), "ApplicationSuite", "Foundation", "AxClass", "SalesTable.xml"),
                    Array.Empty<ExtractedMethod>()) },
            });
            // A custom model's path says nothing about the platform.
            repo.ApplyExtract(ExtractBatch.Empty("FleetExt") with
            {
                IsCustom = true,
                Classes = new[] { new ExtractedClass("FleetThing", null, false, false,
                    Path.Combine(ModelStore, "FleetExt", "FleetExt", "AxClass", "FleetThing.xml"),
                    Array.Empty<ExtractedMethod>()) },
            });

            Assert.Equal(new Version(10, 0, 100, 1), UdePlatform.IndexPlatform(repo));
        }
        finally
        {
            SqlitePool.ReleaseFor(db);
        }
    }
}
