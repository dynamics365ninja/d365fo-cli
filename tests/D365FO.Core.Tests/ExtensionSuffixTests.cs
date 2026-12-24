using System.Text.Json;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The default extension suffix (issue 407): caller, then <c>D365FO_EXTENSION_SUFFIX</c>, then the
/// command's fallback with a warning when the model names its extensions otherwise.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ExtensionSuffixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-suffix-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable(ExtensionSuffix.SettingKey);
    private readonly string? _previousConfig = D365FoSettings.ConfigPathOverrideForTests;
    private readonly MetadataRepository _repo;

    public ExtensionSuffixTests()
    {
        Directory.CreateDirectory(_dir);
        // The machine's own settings.json must not name a suffix here.
        D365FoSettings.ConfigPathOverrideForTests = Path.Combine(_dir, "settings.json");
        Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, null);
        _repo = new MetadataRepository(Path.Combine(_dir, "index.sqlite"));
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoApp") with
        {
            IsCustom = true,
            Extensions =
            [
                new ExtractedObjectExtension("Table", "CustTable", "CustTable.CNT", null),
                new ExtractedObjectExtension("Form", "CustTable", "CustTable.CNT", null),
                new ExtractedObjectExtension("Table", "VendTable", "VendTable.Extension", null),
            ],
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, _previous);
        D365FoSettings.ConfigPathOverrideForTests = _previousConfig;
        SqlitePool.ReleaseFor(_repo.DatabasePath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(".CNT", "CNT")]
    [InlineData(" CNT ", "CNT")]
    [InlineData("..CNT", "CNT")]
    [InlineData(".", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Leading_dots_and_whitespace_are_dropped(string? given, string? expected)
        => Assert.Equal(expected, ExtensionSuffix.Normalize(given));

    [Fact]
    public void The_fallback_warns_with_the_suffix_the_model_uses()
    {
        Assert.Equal("ContosoApp", ExtensionSuffix.Resolve(null, "ContosoApp", _repo, "ContosoApp", out var warning));
        Assert.Contains("most extensions in ContosoApp use 'CNT'", warning);
        Assert.Contains("config set D365FO_EXTENSION_SUFFIX CNT", warning);
    }

    [Fact]
    public void A_named_or_configured_suffix_raises_no_warning()
    {
        Assert.Equal("FAB", ExtensionSuffix.Resolve(".FAB", "ContosoApp", _repo, "ContosoApp", out var warning));
        Assert.Null(warning);

        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"D365FO_EXTENSION_SUFFIX":".CNX"}""");
        Assert.Equal("CNX", ExtensionSuffix.Resolve(null, "ContosoApp", _repo, "ContosoApp", out warning));
        Assert.Null(warning);
    }

    [Fact]
    public void A_model_with_no_common_suffix_raises_no_warning()
    {
        Assert.Null(ExtensionSuffix.Usual([]));
        Assert.Null(ExtensionSuffix.Usual(["A.One", "B.Two", "C.Three"]));
        ExtensionSuffix.Resolve(null, "Extension", _repo, "NoSuchModel", out var warning);
        Assert.Null(warning);
    }

    [Theory]
    [InlineData("""{"objectType":"extension","extensionKind":"table","target":"CustTable"}""", "CustTable.CNT", "CustTable.Extension")]
    [InlineData("""{"objectType":"report-extension","pattern":"dataset","dpClass":"FmDP","tmpTable":"FmTmp"}""", "FmDP_CNT", "FmDP_Extension")]
    public void Mcp_generate_object_takes_the_setting_too(string arguments, string configured, string unconfigured)
    {
        string Generate()
        {
            using var args = JsonDocument.Parse(arguments);
            return D365Json.Serialize(ToolCatalog.All.Single(d => d.Name == "generate_object").Invoke(new ToolHandlers(_repo), args.RootElement));
        }

        Assert.Contains($"\"{unconfigured}\"", Generate());
        Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, ".CNT");
        Assert.Contains($"\"{configured}\"", Generate());
    }

    [Theory]
    [InlineData("CNT", true)]
    [InlineData(".CNT", true)]
    [InlineData("Extension.Retail", true)]
    [InlineData("a/b", false)]
    [InlineData(@"..\..\evil", false)]
    [InlineData("my suffix", false)]
    [InlineData("CNT\n", true)]
    public void A_suffix_that_cannot_be_in_an_object_name_is_refused_from_the_call_and_the_setting(string suffix, bool valid)
    {
        Assert.Equal(valid, ExtensionSuffix.Problem(suffix) is null);

        Environment.SetEnvironmentVariable(ExtensionSuffix.SettingKey, suffix);
        Assert.Equal(valid, ExtensionSuffix.Problem(null) is null);
        if (valid) return;
        Assert.Contains(ExtensionSuffix.SettingKey, ExtensionSuffix.Problem(null)!);

        var result = new ToolHandlers(_repo).GenerateExtension("table", "CustTable", null);
        Assert.False(result.Ok);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
        Assert.False(new ToolHandlers(_repo).GenerateReportExtension("dataset", "FmDP", "FmTmp", null, null, null, null, null, null, null).Ok);
        // A suffix in the call still wins over a bad setting.
        Assert.True(new ToolHandlers(_repo).GenerateExtension("table", "CustTable", "CNT").Ok);
    }

    [Fact]
    public void A_dotted_suffix_is_refused_where_it_goes_into_a_class_name()
    {
        Assert.Null(ExtensionSuffix.Problem("Extension.Retail"));
        Assert.NotNull(ExtensionSuffix.Problem("Extension.Retail", inClassName: true));
    }
}
