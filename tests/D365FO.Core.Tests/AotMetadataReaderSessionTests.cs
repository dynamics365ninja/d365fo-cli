using System.Text.Json;
using System.Text.Json.Nodes;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>A merged menu read sends the base menu and all its extensions through one bridge process.</summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class AotMetadataReaderSessionTests : IDisposable
{
    private static readonly string[] Keys =
    [
        "D365FO_BRIDGE_ENABLED", "D365FO_PACKAGES_PATH", "D365FO_CUSTOM_PACKAGES_PATH",
        "D365FO_EXTRA_PACKAGES_PATH", D365FoSettings.ConfigDirKey, D365FoProfiles.ProfileKey,
    ];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-readersession-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _saved = Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
    private readonly string? _flagProfile = D365FoProfiles.FlagProfile;
    private readonly MetadataRepository _repo;

    public AotMetadataReaderSessionTests()
    {
        var extensions = Path.Combine(_dir, "Packages", "AxMenuExtension");
        Directory.CreateDirectory(extensions);
        foreach (var suffix in new[] { "First", "Second" })
            File.WriteAllText(Path.Combine(extensions, $"SampleMenu.{suffix}.xml"), "<AxMenuExtension />");
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _dir);
        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, null);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "1");
        Environment.SetEnvironmentVariable("D365FO_PACKAGES_PATH", Path.Combine(_dir, "Packages"));
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", null);
        Environment.SetEnvironmentVariable("D365FO_EXTRA_PACKAGES_PATH", null);
        D365FoProfiles.FlagProfile = null;
        D365FoSettings.ClearCacheForTests();
        _repo = new MetadataRepository(Path.Combine(_dir, "index.sqlite"));
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        AotMetadataReader.BridgeClientFactory = null;
        foreach (var (key, value) in _saved) Environment.SetEnvironmentVariable(key, value);
        D365FoProfiles.FlagProfile = _flagProfile;
        D365FoSettings.ClearCacheForTests();
        SqlitePool.ReleaseFor(Path.Combine(_dir, "index.sqlite"));
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Reply(string xml) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["result"] = new JsonObject { ["ok"] = true, ["xml"] = xml } }.ToJsonString();

    private static string Extension(string suffix, string tile) =>
        NavigationScaffolder.MenuExtension("SampleMenu", suffix,
            entries: [new MenuEntrySpec(null, MenuEntryKind.Tile, tile)]).ToString();

    [Fact]
    public void Merged_menu_reads_the_menu_and_every_extension_through_one_bridge_client()
    {
        var requests = new StringWriter();
        var replies = string.Join("\n",
            Reply("<AxMenu><Name>SampleMenu</Name><Elements /></AxMenu>"),
            Reply(Extension("First", "FirstTile")),
            Reply(Extension("Second", "SecondTile"))) + "\n";
        var created = 0;
        AotMetadataReader.BridgeClientFactory = () =>
        {
            created++;
            return new BridgeClient(requests, new StringReader(replies));
        };

        var result = ObjectLookup.FetchResult(_repo, "menu", "SampleMenu", merged: true);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, created);
        var names = requests.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (string)JsonNode.Parse(line)!["params"]!["name"]!).ToArray();
        Assert.Equal(["SampleMenu", "SampleMenu.First", "SampleMenu.Second"], names);
        using var doc = JsonDocument.Parse(D365Json.Serialize(result.Data));
        Assert.Equal(["FirstTile", "SecondTile"], doc.RootElement.GetProperty("menu").GetProperty("elements")
            .EnumerateArray().Select(e => e.GetProperty("tile").GetString()!).ToArray());
    }
}
