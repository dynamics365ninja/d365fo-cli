using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Bridge;
using D365FO.Core.Guardrails;
using D365FO.Core.Labels;
using D365FO.Core.Ops;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>D365FO_ADDITIONAL_METADATA_PATHS</c>: roots that are read like any custom root and that no
/// write path may touch.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ReadOnlyRootsTests : IDisposable
{
    private static readonly string[] Keys =
    [
        "D365FO_PACKAGES_PATH", "D365FO_CUSTOM_PACKAGES_PATH", "D365FO_EXTRA_PACKAGES_PATH", "D365FO_WORKSPACE_PATH",
        "D365FO_CUSTOM_MODELS", "D365FO_CONFIG_DIR", D365FoSettings.ReadOnlyPackagesKey,
    ];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-readonly-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _before = Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
    private readonly string _platform, _local, _foundation;

    public ReadOnlyRootsTests()
    {
        _platform = Path.Combine(_dir, "PackagesLocalDirectory");
        _local = Path.Combine(_dir, "local", "Metadata");
        _foundation = Path.Combine(_dir, "foundation", "Metadata");
        Directory.CreateDirectory(_platform);
        MakeModel(_local, "ContosoLocal", "ContosoFoundation");
        MakeModel(_foundation, "ContosoFoundation");

        foreach (var key in Keys) Environment.SetEnvironmentVariable(key, null);
        Environment.SetEnvironmentVariable("D365FO_CONFIG_DIR", Path.Combine(_dir, "config"));
        Environment.SetEnvironmentVariable("D365FO_PACKAGES_PATH", _platform);
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", _local);
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "Contoso*");
        Environment.SetEnvironmentVariable(D365FoSettings.ReadOnlyPackagesKey, _foundation);
    }

    public void Dispose()
    {
        foreach (var (key, value) in _before) Environment.SetEnvironmentVariable(key, value);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string MakeModel(string root, string model, params string[] references)
    {
        Directory.CreateDirectory(root);
        var created = ModelDescriptor.Create(root, model, "Contoso", "isv", references, null, usedIds: new HashSet<int>());
        Directory.CreateDirectory(Path.Combine(created.ModelFolder, "AxClass"));
        return created.ModelFolder;
    }

    private string Foundation(params string[] parts) => Path.Combine([_foundation, "ContosoFoundation", .. parts]);

    private static string[] Snapshot(string root) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(p => p + "|" + (File.Exists(p) ? File.ReadAllText(p) : "")).Order().ToArray();

    [Fact]
    public void A_read_only_root_is_read_after_the_writable_ones_and_is_no_write_root()
    {
        var cfg = D365FoSettings.FromEnvironment();

        Assert.Equal([_local, _foundation], cfg.CustomPackagesPaths);
        Assert.Equal([_local], cfg.WritablePackagesPaths);
        Assert.Equal([_local, _foundation, _platform], cfg.ModelRoots);
        Assert.DoesNotContain(_foundation, cfg.WriteRoots);
    }

    [Fact]
    public void A_root_in_both_lists_is_read_only()
    {
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", _foundation + Path.DirectorySeparatorChar + ";" + _local);

        Assert.Equal([_local], D365FoSettings.FromEnvironment().WritablePackagesPaths);
        Assert.NotNull(PathGuard.ReadOnlyRootOfModel("ContosoFoundation"));
    }

    [Fact]
    public void Every_file_writer_refuses_a_read_only_root_and_leaves_it_unchanged()
    {
        var existing = Foundation("ContosoFoundation", "AxClass", "ContosoBase.xml");
        File.WriteAllText(existing, "<AxClass><Name>ContosoBase</Name></AxClass>");
        var labels = Foundation("ContosoFoundation", "AxLabelFile", "LabelResources", "en-US", "Contoso.en-US.label.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(labels)!);
        File.WriteAllText(labels, "Hello=Hello\r\n");
        var project = Foundation("Contoso.rnrproj");
        File.WriteAllText(project, "<Project><PropertyGroup><Model>ContosoFoundation</Model></PropertyGroup><ItemGroup><Content Include=\"AxClass\\ContosoBase\" /></ItemGroup></Project>");
        var before = Snapshot(_foundation);

        var doc = XDocument.Parse("<AxClass><Name>ContosoNew</Name></AxClass>");
        Action[] writes =
        [
            () => ScaffoldFileWriter.Write(doc, Foundation("ContosoFoundation", "AxClass", "ContosoNew.xml"), overwrite: true),
            () => ScaffoldFileWriter.SaveInPlace(doc, existing),
            () => ScaffoldFileWriter.Delete(existing),
            () => LabelFileWriter.CreateOrUpdate(labels, "Bye", "Bye", overwrite: true),
            () => LabelFileWriter.Delete(labels, "Hello"),
            () => ModelDescriptor.Edit(Foundation("Descriptor", "ContosoFoundation.xml"), addReferences: ["ContosoLocal"]),
            () => Journal.RnrProjRegistry.RegisterInProject(project, "AxClass", "ContosoNew"),
            () => Journal.RnrProjRegistry.RemoveFromProject(project, "AxClass", "ContosoBase"),
        ];

        Assert.All(writes, write => Assert.Contains(D365FoSettings.ReadOnlyPackagesKey, Assert.Throws<ReadOnlyRootException>(write).Message));
        Assert.Equal(before, Snapshot(_foundation));
    }

    [Fact]
    public void The_writable_repo_is_still_written()
    {
        var path = Path.Combine(_local, "ContosoLocal", "ContosoLocal", "AxClass", "ContosoNew.xml");

        ScaffoldFileWriter.Write(XDocument.Parse("<AxClass><Name>ContosoNew</Name></AxClass>"), path, overwrite: false);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void A_junction_in_the_packages_folder_does_not_open_a_read_only_repo()
    {
        var link = Path.Combine(_platform, "ContosoFoundation");
        Assert.Null(DirectoryLinks.Create(link, Foundation()));
        try
        {
            Assert.Throws<ReadOnlyRootException>(() => PathGuard.EnsureWritable(
                Path.Combine(link, "ContosoFoundation", "AxClass", "ContosoNew.xml"), D365FoSettings.FromEnvironment()));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Of_nested_roots_the_deeper_one_decides()
    {
        // The workspace holds all repos, so it also covers the read-only one.
        Environment.SetEnvironmentVariable("D365FO_WORKSPACE_PATH", _dir);
        Assert.NotNull(PathGuard.ReadOnlyRootOf(Foundation("x.xml"), D365FoSettings.FromEnvironment()));

        // And a read-only parent does not close the writable root inside it.
        Environment.SetEnvironmentVariable("D365FO_WORKSPACE_PATH", null);
        Environment.SetEnvironmentVariable(D365FoSettings.ReadOnlyPackagesKey, _dir);
        Assert.Null(PathGuard.ReadOnlyRootOf(Path.Combine(_local, "x.xml"), D365FoSettings.FromEnvironment()));
        Assert.NotNull(PathGuard.ReadOnlyRootOf(Foundation("x.xml"), D365FoSettings.FromEnvironment()));
    }

    [Fact]
    public void A_model_in_a_read_only_root_is_not_changed_in_place()
    {
        Assert.True(ObjectModifyEngine.IsCustomModel("ContosoLocal", null));
        Assert.False(ObjectModifyEngine.IsCustomModel("ContosoFoundation", null));
        Assert.Contains("read-only", ObjectModifyEngine.NotOwned("ContosoFoundation"));
    }

    [Theory]
    [InlineData("createObject")]
    [InlineData("updateObject")]
    [InlineData("deleteObject")]
    public async Task The_bridge_client_sends_no_write_for_a_read_only_model(string method)
    {
        var sent = new StringWriter();
        using var client = new BridgeClient(sent, new StringReader("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}"""));

        var refused = await client.SendAsync(method, new JsonObject { ["kind"] = "class", ["name"] = "X", ["model"] = "ContosoFoundation" });
        Assert.Equal(D365FoErrorCodes.ModelReadOnly, (string?)refused!["error"]);
        Assert.Equal("", sent.ToString());

        var allowed = await client.SendAsync(method, new JsonObject { ["kind"] = "class", ["name"] = "X", ["model"] = "ContosoLocal" });
        Assert.True((bool)allowed!["ok"]!);
    }

    [Fact]
    public void The_bridge_gets_the_two_lists_apart()
    {
        var env = BridgeClient.BuildProcessEnvironment(BridgeGate.DefaultOptions()).ToDictionary(e => e.Key, e => e.Value);

        Assert.Equal(_local, env["D365FO_CUSTOM_PACKAGES_PATH"]);
        Assert.Equal(_foundation, env[D365FoSettings.ReadOnlyPackagesKey]);
    }

    [Fact]
    public void A_build_of_a_read_only_model_is_refused_and_one_of_the_writable_model_is_planned()
    {
        var (_, failure, _) = SdlcRunner.PlanXppBuild(null, "ContosoFoundation", null);
        Assert.Equal(D365FoErrorCodes.ModelReadOnly, failure!.Error!.Code);

        var (targets, none, _) = SdlcRunner.PlanXppBuild(null, "ContosoLocal", null);
        Assert.Null(none);
        Assert.Equal("ContosoLocal", Assert.Single(targets).Module);
    }

    [Fact]
    public void A_referenced_package_without_its_assembly_is_named()
    {
        var target = XppModelBuild.Locate("ContosoLocal", [_local])!;

        Assert.Equal("ContosoFoundation", Assert.Single(XppModelBuild.UncompiledReferences(target, _platform, [_foundation])).Module);

        Directory.CreateDirectory(Foundation("bin"));
        File.WriteAllText(Foundation("bin", "Dynamics.AX.ContosoFoundation.dll"), "");
        Assert.Empty(XppModelBuild.UncompiledReferences(target, _platform, [_foundation]));
    }

    [Fact]
    public void Undo_leaves_a_project_in_a_read_only_root_alone()
    {
        var project = Foundation("Contoso.rnrproj");
        File.WriteAllText(project, "<Project><ItemGroup><Content Include=\"AxClass\\ContosoBase\" /></ItemGroup></Project>");
        var before = File.ReadAllText(project);

        Assert.False(Journal.RnrProjRegistry.Invert(new Journal.RnrProjDelta(project, "Content", "AxClass\\ContosoBase", WasAdded: true)));
        Assert.Equal(before, File.ReadAllText(project));
    }

    [Theory]
    [InlineData("upper")]
    [InlineData("relative")]
    [InlineData("slashes")]
    [InlineData("device")]
    [InlineData("filelink")]
    public void Another_spelling_of_the_path_is_still_read_only(string spelling)
    {
        var file = Foundation("ContosoFoundation", "AxClass", "ContosoBase.xml");
        File.WriteAllText(file, "<AxClass/>");
        var link = Path.Combine(_local, "Linked.xml");
        if (spelling == "filelink")
        {
            try { File.CreateSymbolicLink(link, file); }
            catch (IOException) { return; } // no right to make symbolic links here
        }
        var path = spelling switch
        {
            "upper" => file.ToUpperInvariant(),
            "relative" => Path.Combine(_local, "..", "..", "foundation", "Metadata", "ContosoFoundation", "ContosoFoundation", "AxClass", "ContosoBase.xml"),
            "slashes" => file.Replace('\\', '/'),
            "device" => OperatingSystem.IsWindows() ? @"\\?\" + file : file,
            _ => link,
        };
        if (spelling == "upper" && !OperatingSystem.IsWindows()) return;

        Assert.Throws<ReadOnlyRootException>(() => PathGuard.EnsureNotReadOnly(path));
    }

    [Fact]
    public void MSBuild_is_not_started_on_a_project_of_a_read_only_root()
    {
        var project = Foundation("Contoso.rnrproj");
        File.WriteAllText(project, "<Project><PropertyGroup><Model>ContosoFoundation</Model></PropertyGroup></Project>");
        Assert.Equal(D365FoErrorCodes.ModelReadOnly, SdlcRunner.Build(null, project, engine: "msbuild").Error!.Code);

        // The project file is elsewhere, the model it builds is not.
        var outside = Path.Combine(_dir, "Contoso.rnrproj");
        File.Copy(project, outside);
        Assert.Equal(D365FoErrorCodes.ModelReadOnly, SdlcRunner.Build(null, outside, engine: "msbuild").Error!.Code);
    }
}
