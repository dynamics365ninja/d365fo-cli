using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A repository can name its profile in <c>.d365fo/settings.json</c>, found from the working folder
/// upwards. <c>--profile</c> and <c>D365FO_PROFILE</c> still win, and the global settings.json
/// comes after it.
/// </summary>
/// <remarks>
/// The profile came from the flag, the environment or the global settings.json only, so one
/// machine-wide default decided which customer a call without <c>--profile</c> answered from.
/// </remarks>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ProfileWorkingFolderTests : IDisposable
{
    private readonly string _configRoot;
    private readonly string _repoRoot;
    private readonly string _deep;
    private readonly Dictionary<string, string?> _saved = new();

    public ProfileWorkingFolderTests()
    {
        foreach (var v in new[] { D365FoSettings.ConfigDirKey, D365FoProfiles.ProfileKey, "D365FO_PACKAGES_PATH" })
        {
            _saved[v] = Environment.GetEnvironmentVariable(v);
            Environment.SetEnvironmentVariable(v, null);
        }
        var root = Path.Combine(Path.GetTempPath(), "d365fo-wfprofile-" + Guid.NewGuid().ToString("N"));
        _configRoot = Path.Combine(root, "config");
        _repoRoot = Path.Combine(root, "repos", "ContosoFleet");
        _deep = Path.Combine(_repoRoot, "Metadata", "ContosoFleet", "AxClass");
        Directory.CreateDirectory(Path.Combine(_configRoot, "profiles"));
        Directory.CreateDirectory(_deep);
        File.WriteAllText(Path.Combine(_configRoot, "profiles", "contoso.json"), """{"D365FO_PACKAGES_PATH": "C:/Contoso"}""");
        File.WriteAllText(Path.Combine(_configRoot, "profiles", "fabrikam.json"), """{"D365FO_PACKAGES_PATH": "C:/Fabrikam"}""");
        File.WriteAllText(Path.Combine(_configRoot, "settings.json"), """{"D365FO_PROFILE": "fabrikam"}""");
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _configRoot);
        D365FoProfiles.FlagProfile = null;
        D365FoProfiles.WorkingFolderStartForTests = _deep;
        D365FoSettings.ClearCacheForTests();
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        D365FoProfiles.FlagProfile = null;
        D365FoProfiles.WorkingFolderStartForTests = null;
        D365FoSettings.ClearCacheForTests();
        try { Directory.Delete(Path.GetDirectoryName(_configRoot)!, recursive: true); } catch { }
    }

    private void WriteFolderSettings(string json)
    {
        Directory.CreateDirectory(Path.Combine(_repoRoot, ".d365fo"));
        File.WriteAllText(Path.Combine(_repoRoot, ".d365fo", "settings.json"), json);
        D365FoSettings.ClearCacheForTests();
    }

    [Fact]
    public void A_working_folder_settings_file_picks_the_profile_from_a_subfolder()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso"}""");

        var active = D365FoProfiles.GetActive()!;

        Assert.Equal(("contoso", ProfileSource.WorkingFolder), (active.Name, active.Source));
        Assert.Contains(Path.Combine(_repoRoot, ".d365fo", "settings.json"), active.SourceLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("C:/Contoso", D365FoSettings.Resolve("D365FO_PACKAGES_PATH"));
    }

    [Fact]
    public void Without_a_working_folder_file_the_global_settings_choose()
    {
        var active = D365FoProfiles.GetActive()!;

        Assert.Equal(("fabrikam", ProfileSource.Settings), (active.Name, active.Source));
    }

    [Fact]
    public void The_flag_and_the_environment_still_win_over_the_working_folder()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso"}""");

        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, "fabrikam");
        Assert.Equal(ProfileSource.Environment, D365FoProfiles.GetActive()!.Source);

        D365FoProfiles.FlagProfile = "fabrikam";
        Assert.Equal(ProfileSource.Flag, D365FoProfiles.GetActive()!.Source);
    }

    [Fact]
    public void A_working_folder_file_without_a_profile_key_falls_through_to_the_global_settings()
    {
        WriteFolderSettings("""{"D365FO_SOMETHING_ELSE": "x"}""");

        Assert.Equal(("fabrikam", ProfileSource.Settings),
            (D365FoProfiles.GetActive()!.Name, D365FoProfiles.GetActive()!.Source));
    }

    [Fact]
    public void A_nearer_file_without_the_key_does_not_hide_the_one_above_that_sets_it()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso"}""");
        Directory.CreateDirectory(Path.Combine(_deep, ".d365fo"));
        File.WriteAllText(Path.Combine(_deep, ".d365fo", "settings.json"), """{"D365FO_SOMETHING_ELSE": "x"}""");
        D365FoSettings.ClearCacheForTests();

        Assert.Equal(("contoso", ProfileSource.WorkingFolder),
            (D365FoProfiles.GetActive()!.Name, D365FoProfiles.GetActive()!.Source));
    }

    [Fact]
    public void An_unreadable_working_folder_file_is_an_error_not_the_global_profile()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso" """);

        var error = (D365FoProfiles.CheckActive() ?? D365FoSettings.CheckConfigFiles())!;
        Assert.Equal(D365FoErrorCodes.ConfigUnreadable, error.Code);
        Assert.Contains(Path.Combine(_repoRoot, ".d365fo"), error.Message, StringComparison.OrdinalIgnoreCase);

        // A profile chosen by name does not depend on the file.
        D365FoProfiles.FlagProfile = "contoso";
        Assert.Null(D365FoProfiles.CheckActive() ?? D365FoSettings.CheckConfigFiles());
    }

    [Fact]
    public void A_file_changed_while_the_process_runs_does_not_switch_the_profile()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso"}""");
        Assert.Equal("C:/Contoso", D365FoSettings.Resolve("D365FO_PACKAGES_PATH"));

        // A checkout under a running MCP server, which keeps the first profile's index open.
        File.WriteAllText(Path.Combine(_repoRoot, ".d365fo", "settings.json"), """{"D365FO_PROFILE": "fabrikam"}""");

        Assert.Equal("C:/Contoso", D365FoSettings.Resolve("D365FO_PACKAGES_PATH"));
    }

    [Fact]
    public void A_working_folder_naming_a_missing_profile_fails_like_any_other_source()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "northwind"}""");

        var error = D365FoProfiles.CheckActive()!;

        Assert.Equal(D365FoErrorCodes.ProfileNotFound, error.Code);
        Assert.Contains(".d365fo", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_answer_envelope_names_the_profile_and_where_it_came_from()
    {
        WriteFolderSettings("""{"D365FO_PROFILE": "contoso"}""");

        Assert.Equal(new ProfileStamp("contoso", "folder"), ProfileStamp.Current());
        var json = D365Json.Serialize(ToolResult<object>.Success(new { count = 0 }) with { Profile = ProfileStamp.Current() });
        Assert.Contains("\"profile\":{\"name\":\"contoso\",\"from\":\"folder\"}", json, StringComparison.Ordinal);
    }

    [Fact]
    public void With_no_profile_the_envelope_has_no_profile_field()
    {
        File.Delete(Path.Combine(_configRoot, "settings.json"));
        D365FoSettings.ClearCacheForTests();

        Assert.Null(ProfileStamp.Current());
        Assert.DoesNotContain("profile", D365Json.Serialize(ToolResult<object>.Success(new { count = 0 })), StringComparison.Ordinal);
    }
}
