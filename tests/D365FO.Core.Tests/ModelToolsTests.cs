using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Model setup without hand-edits: a new model's descriptor (<c>models create</c>), references
/// and InternalsVisibleTo (<c>models descriptor</c>), and one setting (<c>config set</c>).
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ModelToolsTests : IDisposable
{
    private static readonly XNamespace Arrays = "http://schemas.microsoft.com/2003/10/Serialization/Arrays";
    private static readonly string[] IsolatedVars =
    {
        D365FoSettings.ConfigDirKey, D365FoProfiles.ProfileKey, "D365FO_CUSTOM_MODELS", "D365FO_CUSTOM_PACKAGES_PATH", "D365FO_LABEL_LANGUAGES",
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-modeltools-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = new();

    public ModelToolsTests()
    {
        foreach (var v in IsolatedVars)
        {
            _saved[v] = Environment.GetEnvironmentVariable(v);
            Environment.SetEnvironmentVariable(v, null);
        }
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, Path.Combine(_root, "config"));
        D365FoProfiles.FlagProfile = null;
        D365FoSettings.ConfigPathOverrideForTests = null;
        D365FoSettings.ClearCacheForTests();
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        D365FoSettings.ClearCacheForTests();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string Value(XElement root, string member) => root.Elements().Single(e => e.Name.LocalName == member).Value;
    private static string[] Strings(XElement root, string member) =>
        root.Elements().Single(e => e.Name.LocalName == member).Elements(Arrays + "string").Select(e => e.Value).ToArray();

    // ---- models create ----

    [Fact]
    public void Create_writes_the_package_the_model_folder_and_a_descriptor_in_the_platform_layout()
    {
        var created = ModelDescriptor.Create(_root, "ConTests", "Contoso", "var", ["ApplicationSuite", "ApplicationPlatform", "ConCore"], "Tests.");

        Assert.True(Directory.Exists(Path.Combine(_root, "ConTests", "ConTests")));
        var text = File.ReadAllText(created.DescriptorPath);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<AxModelInfo", text);
        Assert.Contains("\r\n\t<Layer>10</Layer>\r\n", text);
        Assert.NotEqual(0xEF, File.ReadAllBytes(created.DescriptorPath)[0]);   // no BOM

        var root = XDocument.Parse(text).Root!;
        Assert.Equal("ConTests", Value(root, "ModelModule"));
        Assert.Equal("Contoso", Value(root, "Publisher"));
        Assert.Equal(created.Id.ToString(), Value(root, "Id"));
        Assert.Equal(new[] { "ApplicationPlatform", "ApplicationSuite", "ConCore" }, Strings(root, "ModuleReferences"));
        // Members in contract (alphabetical) order, as the metadata provider reads them.
        var names = root.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
    }

    [Fact]
    public void Create_refuses_an_existing_folder_and_skips_a_used_id()
    {
        var first = ModelDescriptor.Create(_root, "ConA", "Contoso", "usr", []);
        Assert.Throws<InvalidOperationException>(() => ModelDescriptor.Create(_root, "ConA", "Contoso", "usr", []));
        Assert.Throws<ArgumentException>(() => ModelDescriptor.Create(_root, "ConB", "Contoso", "xyz", []));

        var other = Path.Combine(_root, "other");
        var again = ModelDescriptor.Create(other, "ConA", "Contoso", "usr", [], usedIds: ModelDescriptor.UsedIds([_root]));
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal(first.DescriptorPath, ModelDescriptor.Find([_root], "cona"));
    }

    // ---- models descriptor ----

    [Fact]
    public void Edit_adds_and_removes_references_and_internals_visible_to_in_order_and_reports_no_ops()
    {
        var path = ModelDescriptor.Create(_root, "ConCore", "Contoso", "usr", ["ApplicationPlatform", "ApplicationSuite"]).DescriptorPath;

        var edited = ModelDescriptor.Edit(path,
            addReferences: ["ApplicationFoundation", "applicationsuite"], removeReferences: ["ApplicationPlatform", "NotThere"],
            addInternalsVisibleTo: ["ConCoreTests"]);

        Assert.Equal(new[] { "ApplicationFoundation" }, edited.AddedReferences);
        Assert.Equal(new[] { "ApplicationPlatform" }, edited.RemovedReferences);
        Assert.Equal(new[] { "ConCoreTests" }, edited.AddedInternalsVisibleTo);
        Assert.Equal(2, edited.Unchanged.Count);
        var text = File.ReadAllText(path);
        var root = XDocument.Parse(text).Root!;
        Assert.Equal(new[] { "ApplicationFoundation", "ApplicationSuite" }, Strings(root, "ModuleReferences"));
        Assert.Equal(new[] { "ConCoreTests" }, Strings(root, "InternalsVisibleTo"));
        Assert.Contains("\r\n\t\t<d2p1:string>ConCoreTests</d2p1:string>\r\n", text);

        var before = File.GetLastWriteTimeUtc(path);
        Assert.False(ModelDescriptor.Edit(path, addInternalsVisibleTo: ["ConCoreTests"]).Changed);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void Edit_adds_a_missing_list_in_contract_order()
    {
        var path = Path.Combine(_root, "Desc.xml");
        File.WriteAllText(path, "<AxModelInfo xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Id>1</Id><Layer>14</Layer><Name>X</Name></AxModelInfo>");

        ModelDescriptor.Edit(path, addInternalsVisibleTo: ["XTests"]);

        var root = XDocument.Load(path).Root!;
        Assert.Equal(new[] { "Id", "InternalsVisibleTo", "Layer", "Name" }, root.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal(new[] { "XTests" }, Strings(root, "InternalsVisibleTo"));
    }

    // ---- config set ----

    [Fact]
    public void Config_set_adds_and_removes_list_items_and_unsets_in_settings_json()
    {
        var added = SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Set, "ConCore", null);
        Assert.Null(added.Before);
        Assert.Equal("ConCore", added.Effective);
        Assert.Equal("settings", added.EffectiveSource);

        var again = SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Add, "ConTests", null);
        Assert.Equal("ConCore,ConTests", again.After);
        Assert.False(SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Add, "contests", null).Changed);

        Assert.Equal("ConTests", SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Remove, "ConCore", null).After);
        var unset = SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Unset, null, null);
        Assert.Null(unset.After);
        Assert.Null(unset.Effective);
        Assert.Throws<ArgumentException>(() => SettingsEditor.Apply("D365FO_PACKAGES_PATH", SettingsEditor.Action.Add, "x", null));
    }

    [Fact]
    public void Config_set_reports_an_environment_variable_that_wins()
    {
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "FromEnv");
        var result = SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Set, "ConCore", null);
        Assert.Equal("ConCore", result.After);
        Assert.Equal("FromEnv", result.Effective);
        Assert.Equal(D365FoSettings.SourceEnv, result.EffectiveSource);
    }

    [Theory]
    [InlineData(null, "A", ';', "A")]
    [InlineData("C:\\x;C:\\y", "C:\\z", ';', "C:\\x;C:\\y;C:\\z")]
    [InlineData("a, b", "B", ',', "a,b")]
    public void List_items_are_added_once(string? list, string value, char separator, string expected)
        => Assert.Equal(expected, SettingsEditor.AddTo(list, value, separator));
}
