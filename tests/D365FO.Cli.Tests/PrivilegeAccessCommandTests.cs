using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate privilege --access</c>: a level nobody recognised, the documented <c>NoAccess</c>
/// among them, was written as Read.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class PrivilegeAccessCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-privaccess-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public PrivilegeAccessCommandTests()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        new MetadataRepository(db).EnsureSchema();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static (int Exit, JsonElement Json) Run(params string[] args)
    {
        var originalOut = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(new StringWriter()),
            }));
            var exit = app.Run([.. args, "--output", "json"]);
            return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private string Out => Path.Combine(_root, "FmVehiclePriv.xml");

    [Fact]
    public void Generate_privilege_with_no_access_denies_everything_and_does_not_warn_that_it_was_dropped()
    {
        var (exit, json) = Run("generate", "privilege", "FmVehiclePriv", "--entry-point", "FmVehicleListPage", "--access", "NoAccess", "--out", Out);

        Assert.True(exit == 0, json.ToString());
        var grant = XDocument.Load(Out).Descendants("Grant").Single();
        Assert.Equal(["Correct", "Create", "Delete", "Invoke", "Read", "Update"], grant.Elements().Select(e => e.Name.LocalName));
        Assert.All(grant.Elements(), e => Assert.Equal("Deny", e.Value));
        Assert.DoesNotContain("property-honesty", json.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_privilege_with_a_mistyped_level_writes_no_file()
    {
        var (exit, json) = Run("generate", "privilege", "FmVehiclePriv", "--entry-point", "FmVehicleListPage", "--access", "Raed", "--out", Out);

        AssertRefused(exit, json);
        Assert.False(File.Exists(Out));
    }

    private static void AssertRefused(int exit, JsonElement json)
    {
        Assert.Equal(1, exit);
        var error = json.GetProperty("error");
        Assert.Equal("BAD_INPUT", error.GetProperty("code").GetString());
        Assert.Contains("NoAccess, Read, Update, Create, Correct, Delete, Invoke", error.GetProperty("hint").GetString());
    }
}
