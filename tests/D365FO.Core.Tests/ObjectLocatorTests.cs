using System.Text.Json;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary><c>find &lt;NAME&gt;</c>: kind, model and file of every object with that exact name.</summary>
public class ObjectLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-locate-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public ObjectLocatorTests()
    {
        _dbPath = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(Path.Combine(_root, "packages", "ConPkg", "ConModel", "AxEdt"));
        File.WriteAllText(Path.Combine(_root, "packages", "ConPkg", "ConModel", "AxEdt", "ConDealId.xml"), "<AxEdt />");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("ConModel") with
        {
            Edts = new[] { new ExtractedEdt("ConDealId", null, "String", null, 20) },
            MenuItems = new[] { new ExtractedMenuItem("ConDealId", "Display", "ConDealForm", "Form", null) },
            Extensions = new[] { new ExtractedObjectExtension("Table", "CustTable", "CustTable.ConModel", null) },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private List<JsonElement> Items(string name)
    {
        var result = ObjectLocator.Find(_repo, name, [Path.Combine(_root, "packages")]);
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options).GetProperty("items").EnumerateArray().ToList();
    }

    [Fact]
    public void Every_kind_with_the_name_is_listed_and_the_file_is_found_in_the_model_folder()
    {
        var items = Items("condealid");

        var edt = items.Single(i => i.GetProperty("kind").GetString() == "edt");
        Assert.Equal("ConModel", edt.GetProperty("model").GetString());
        Assert.Equal(Path.Combine(_root, "packages", "ConPkg", "ConModel", "AxEdt", "ConDealId.xml"), edt.GetProperty("path").GetString());

        var menuItem = items.Single(i => i.GetProperty("kind").GetString() == "menuitemdisplay");
        Assert.False(menuItem.TryGetProperty("path", out var path) && path.ValueKind != JsonValueKind.Null);   // no file on disk
    }

    [Fact]
    public void An_extension_matches_by_its_own_name()
        => Assert.Equal("tableextension", Assert.Single(Items("CustTable.ConModel")).GetProperty("kind").GetString());

    [Fact]
    public void An_unknown_name_is_not_found_with_a_pointer_to_search()
    {
        var result = ObjectLocator.Find(_repo, "ConNothing", []);
        Assert.Equal("NOT_FOUND", result.Error!.Code);
        Assert.Contains("d365fo search ConNothing", result.Error.Hint);
    }
}
