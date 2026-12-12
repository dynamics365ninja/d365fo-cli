using System.Text.Json.Nodes;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <see cref="RelativeSourcePaths"/>: a list answer names each packages root once, and every
/// shortened path still leads back to its file.
/// </summary>
public class RelativeSourcePathsTests
{
    private static readonly string Standard = Path.Combine(Path.GetTempPath(), "rsp-standard", "PackagesLocalDirectory");
    private static readonly string Custom = Path.Combine(Path.GetTempPath(), "rsp-custom", "Metadata");

    private static string File(string root, string package, string model, string folder, string name) =>
        Path.Combine(root, package, model, folder, name + ".xml");

    [Fact]
    public void Split_root_is_the_folder_above_package_and_model_so_the_path_recombines()
    {
        var path = File(Standard, "ApplicationSuite", "Foundation", "AxClass", "SalesFormLetter");

        Assert.True(RelativeSourcePaths.TrySplit(path, out var root, out var relative));

        Assert.Equal(Standard, root);
        Assert.Equal(Path.Combine("ApplicationSuite", "Foundation", "AxClass", "SalesFormLetter.xml"), relative);
        Assert.Equal(path, Path.Combine(root, relative));
    }

    [Fact]
    public void Split_label_file_at_its_AxLabelFile_folder_not_at_the_language_folder()
    {
        var path = Path.Combine(Custom, "Fleet", "Fleet", "AxLabelFile", "LabelResources", "en-US", "Fleet.en-US.label.txt");

        Assert.True(RelativeSourcePaths.TrySplit(path, out var root, out var relative));

        Assert.Equal(Custom, root);
        Assert.Equal(path, Path.Combine(root, relative));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Fleet/Fleet/AxClass/FmVehicle.xml")]          // already relative
    [InlineData("/Classes/FmVehicle/Methods/run")]             // an AOT path, not a file
    public void Split_refuses_what_is_not_an_absolute_AOT_file(string? path)
    {
        Assert.False(RelativeSourcePaths.TrySplit(path, out _, out _));
    }

    [Fact]
    public void Split_refuses_an_AOT_folder_with_no_package_and_model_above_it()
    {
        var path = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "AxClass", "FmVehicle.xml");
        Assert.False(RelativeSourcePaths.TrySplit(path, out _, out _));
    }

    [Fact]
    public void Apply_lists_a_shared_root_once_and_adds_no_per_hit_index()
    {
        var data = Data(
            File(Standard, "ApplicationSuite", "Foundation", "AxClass", "A"),
            File(Standard, "ApplicationSuite", "Foundation", "AxClass", "B"),
            File(Standard, "Directory", "Directory", "AxTable", "C"));

        Assert.Equal(3, RelativeSourcePaths.Apply(data));

        var roots = data[RelativeSourcePaths.RootsProperty]!.AsArray();
        Assert.Equal(Standard, Assert.Single(roots)!.GetValue<string>());
        foreach (var item in data["items"]!.AsArray())
        {
            Assert.Null(item![RelativeSourcePaths.RootIndexProperty]);
            Assert.False(Path.IsPathRooted(item["sourcePath"]!.GetValue<string>()));
        }
    }

    [Fact]
    public void Apply_with_two_roots_indexes_each_hit_so_every_path_recombines_to_its_own_file()
    {
        var originals = new[]
        {
            File(Custom, "Fleet", "Fleet", "AxClass", "FmVehicle"),
            File(Standard, "ApplicationSuite", "Foundation", "AxClass", "SalesTable"),
            File(Custom, "Fleet", "Fleet", "AxTable", "FmVehicleLine"),
        };
        var data = Data(originals);

        RelativeSourcePaths.Apply(data);

        var roots = data[RelativeSourcePaths.RootsProperty]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
        Assert.Equal(new[] { Custom, Standard }, roots);
        var items = data["items"]!.AsArray();
        for (var i = 0; i < originals.Length; i++)
        {
            var root = roots[items[i]![RelativeSourcePaths.RootIndexProperty]!.GetValue<int>()];
            Assert.Equal(originals[i], Path.Combine(root, items[i]!["sourcePath"]!.GetValue<string>()));
        }
    }

    [Fact]
    public void Apply_leaves_a_path_it_cannot_split_absolute_and_untouched()
    {
        var odd = Path.Combine(Path.GetTempPath(), "rsp-elsewhere", "notes.xml");
        var data = Data(File(Standard, "ApplicationSuite", "Foundation", "AxClass", "A"), odd);

        Assert.Equal(1, RelativeSourcePaths.Apply(data));

        Assert.Equal(odd, data["items"]![1]!["sourcePath"]!.GetValue<string>());
    }

    [Fact]
    public void Apply_with_no_path_to_shorten_adds_no_sourceRoots()
    {
        var data = new JsonObject { ["count"] = 1, ["items"] = new JsonArray(new JsonObject { ["name"] = "FmVehicle" }) };

        Assert.Equal(0, RelativeSourcePaths.Apply(data));
        Assert.False(data.ContainsKey(RelativeSourcePaths.RootsProperty));
    }

    [Fact]
    public void Apply_on_an_envelope_keeps_a_failure_and_its_warnings_as_they_are()
    {
        var failed = ToolResult<object>.Fail("NOT_FOUND", "none");
        Assert.Same(failed, RelativeSourcePaths.Apply(failed));

        var ok = ToolResult<object>.Success(new { items = new[] { new { sourcePath = File(Standard, "P", "M", "AxClass", "A") } } },
            new List<string> { "kept" });
        var applied = RelativeSourcePaths.Apply(ok);
        Assert.Equal(new[] { "kept" }, applied.Warnings);
        Assert.IsType<JsonObject>(applied.Data);
    }

    private static JsonObject Data(params string[] paths)
    {
        var items = new JsonArray();
        foreach (var p in paths) items.Add(new JsonObject { ["name"] = Path.GetFileNameWithoutExtension(p), ["sourcePath"] = p });
        return new JsonObject { ["count"] = paths.Length, ["items"] = items };
    }
}
