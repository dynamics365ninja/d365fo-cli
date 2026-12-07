using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate entity</c> writes the View and Maintain privileges of a public entity, as Visual
/// Studio's wizard does: the build fails on a public entity no privilege grants (VM round 4).
/// </summary>
[Collection("EnvIndexDb")]
public sealed class GenerateEntityPrivilegeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-entitypriv-{Guid.NewGuid():N}");
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public GenerateEntityPrivilegeTests()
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

    private static (int Exit, string Json) Run(params string[] args)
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
            return (app.Run([.. args, "--output", "json"]), writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_public_entity_gets_its_view_and_maintain_privileges(bool noPrivileges)
    {
        var entityPath = Path.Combine(_root, "AxDataEntityView", "ZzVehicleEntity.xml");
        string[] args = ["generate", "entity", "ZzVehicleEntity", "--table", "ZzVehicle", "--field", "VehicleId", "--key", "VehicleId", "--out", entityPath];
        var (exit, json) = Run(noPrivileges ? [.. args, "--no-privileges"] : args);

        Assert.True(exit == 0, json);
        var privileges = Path.Combine(_root, "AxSecurityPrivilege");
        if (noPrivileges)
        {
            Assert.False(Directory.Exists(privileges));
            return;
        }
        foreach (var (name, grant) in new[] { ("ZzVehicleEntityView", "Read"), ("ZzVehicleEntityMaintain", "Delete") })
        {
            var permission = XDocument.Load(Path.Combine(privileges, name + ".xml")).Root!
                .Element("DataEntityPermissions")!.Element("AxSecurityDataEntityPermission")!;
            Assert.Equal("ZzVehicleEntity", permission.Element("Name")!.Value);
            Assert.NotNull(permission.Element("Grant")!.Element(grant));
        }
        var reported = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("privileges");
        Assert.Equal(2, reported.GetArrayLength());
    }
}
