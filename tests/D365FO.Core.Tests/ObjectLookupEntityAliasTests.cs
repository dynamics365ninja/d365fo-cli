using System.Text.Json;
using System.Text.Json.Nodes;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// An entity looked up by its public name is enriched from the source of the entity the index
/// resolved: the bridge is asked for the AOT name, and <c>matchedOn</c> survives enrichment.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ObjectLookupEntityAliasTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-entityalias-" + Guid.NewGuid().ToString("N"));
    private readonly string? _enabled = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");
    private readonly string? _configDir = Environment.GetEnvironmentVariable(D365FoSettings.ConfigDirKey);
    private readonly string? _profile = Environment.GetEnvironmentVariable(D365FoProfiles.ProfileKey);
    private readonly string? _flagProfile = D365FoProfiles.FlagProfile;
    private readonly MetadataRepository _repo;

    public ObjectLookupEntityAliasTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _dir);
        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, null);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "1");
        D365FoProfiles.FlagProfile = null;
        D365FoSettings.ClearCacheForTests();
        _repo = new MetadataRepository(Path.Combine(_dir, "index.sqlite"));
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("SampleModel") with
        {
            DataEntities = new[]
            {
                new ExtractedDataEntity("SampleOrderEntity", "SampleOrder", "SampleOrders", null, null, null,
                    Path.Combine(_dir, "missing.xml"), Array.Empty<ExtractedDataEntityField>()),
            },
        });
    }

    public void Dispose()
    {
        AotMetadataReader.BridgeReadOverride = null;
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _enabled);
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, _configDir);
        Environment.SetEnvironmentVariable(D365FoProfiles.ProfileKey, _profile);
        D365FoProfiles.FlagProfile = _flagProfile;
        D365FoSettings.ClearCacheForTests();
        SqlitePool.ReleaseFor(Path.Combine(_dir, "index.sqlite"));
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("SampleOrders", "publicCollectionName")]
    [InlineData("SampleOrder", "publicEntityName")]
    [InlineData("SampleOrderEntity", "name")]
    public void Entity_alias_reads_the_bridge_by_canonical_name_and_keeps_matchedOn(string requested, string matchedOn)
    {
        var asked = new List<string>();
        AotMetadataReader.BridgeReadOverride = (kind, name) =>
        {
            asked.Add(name);
            return name == "SampleOrderEntity"
                ? new JsonObject
                {
                    ["ok"] = true,
                    ["xml"] = "<AxDataEntityView><Name>SampleOrderEntity</Name><Keys><AxDataEntityViewKey><Name>EntityKey</Name>" +
                              "<Fields><AxDataEntityViewKeyField><DataField>OrderId</DataField></AxDataEntityViewKeyField></Fields>" +
                              "</AxDataEntityViewKey></Keys></AxDataEntityView>",
                }
                : new JsonObject { ["ok"] = false, ["message"] = $"No entity '{name}'." };
        };

        var result = ObjectLookup.FetchResult(_repo, "entity", requested);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("SampleOrderEntity", Assert.Single(asked));
        using var doc = JsonDocument.Parse(D365Json.Serialize(result.Data));
        Assert.Equal(matchedOn, doc.RootElement.GetProperty("matchedOn").GetString());
        Assert.Equal("EntityKey", doc.RootElement.GetProperty("keys")[0].GetProperty("name").GetString());
    }
}
