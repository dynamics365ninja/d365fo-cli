using D365FO.Core.FormPatterns;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The <c>generate form</c> pattern gate (CLI and MCP) resolves <c>D365FO_FORM_PATTERN_ENFORCE</c>
/// through the full settings chain, not only the process environment.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class FormPatternEnforcementTests : IDisposable
{
    private const string Key = "D365FO_FORM_PATTERN_ENFORCE";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-fp-enforce-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedConfigDir = Environment.GetEnvironmentVariable(D365FoSettings.ConfigDirKey);
    private readonly string? _savedProfile = Environment.GetEnvironmentVariable(D365FoProfiles.ProfileKey);
    private readonly string? _savedFlagProfile = D365FoProfiles.FlagProfile;
    private readonly string? _savedKey = Environment.GetEnvironmentVariable(Key);

    public FormPatternEnforcementTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _root);
        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, null);
        Environment.SetEnvironmentVariable(Key, null);
        D365FoProfiles.FlagProfile = null;
        D365FoSettings.ClearCacheForTests();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _savedConfigDir);
        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, _savedProfile);
        Environment.SetEnvironmentVariable(Key, _savedKey);
        D365FoProfiles.FlagProfile = _savedFlagProfile;
        D365FoSettings.ClearCacheForTests();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Settings_file_false_disables_enforcement()
    {
        File.WriteAllText(Path.Combine(_root, D365FoSettings.ConfigFileName), $"{{\"{Key}\": \"false\"}}");
        D365FoSettings.ClearCacheForTests();

        Assert.False(FormPatternValidator.EnforcementEnabled);
    }

    [Fact]
    public void Environment_overrides_the_settings_file()
    {
        File.WriteAllText(Path.Combine(_root, D365FoSettings.ConfigFileName), $"{{\"{Key}\": \"false\"}}");
        D365FoSettings.ClearCacheForTests();
        Environment.SetEnvironmentVariable(Key, "true");

        Assert.True(FormPatternValidator.EnforcementEnabled);
    }
}
