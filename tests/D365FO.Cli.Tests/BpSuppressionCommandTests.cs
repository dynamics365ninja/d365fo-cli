using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>modify add-bp-suppression</c>, <c>modify remove-bp-suppression</c> and
/// <c>bp-moniker suppressions</c> on a custom model: the file is created and edited in place,
/// the writes are journaled for <c>undo</c>, a standard model is refused, and the stale entries
/// are listed with their reason.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class BpSuppressionCommandTests : IDisposable
{
    private const string Model = "FleetModel";
    private const string Moniker = "BPErrorLabelIsText";
    private const string VehiclePath = "dynamics://Table/FmVehicle";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-bp-suppress-{Guid.NewGuid():N}");
    private readonly string _file;
    private readonly string _db;
    private readonly Dictionary<string, string?> _saved = new();

    public BpSuppressionCommandTests()
    {
        var store = Path.Combine(_root, "Metadata");
        var model = Path.Combine(store, Model, Model);
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        File.WriteAllText(Path.Combine(model, "AxTable", "FmVehicle.xml"),
            "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FmVehicle</Name></AxTable>");
        Directory.CreateDirectory(Path.Combine(store, "ApplicationSuite", "Foundation"));
        _file = Path.Combine(model, "AxIgnoreDiagnosticList", "FleetModel_BPSuppressions.xml");

        var db = _db = Path.Combine(_root, "index.sqlite");
        Set(D365FoSettings.ConfigDirKey, Path.Combine(_root, "config"));
        Set(D365FoProfiles.ProfileKey, null);
        Set("D365FO_INDEX_DB", db);
        Set("D365FO_PACKAGES_PATH", null);
        Set("D365FO_WORKSPACE_PATH", null);
        Set("D365FO_BRIDGE_ENABLED", "0");
        Set("D365FO_AUTO_REFRESH", "0");
        Set("D365FO_CUSTOM_PACKAGES_PATH", store);
        D365FoProfiles.FlagProfile = null;

        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty(Model) with { IsCustom = true });
        repo.ApplyExtract(ExtractBatch.Empty("Foundation") with { IsCustom = false });
    }

    public void Dispose()
    {
        foreach (var (key, value) in _saved) Environment.SetEnvironmentVariable(key, value);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Add_creates_the_file_and_a_second_add_of_the_same_suppression_is_refused()
    {
        var added = Run("modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath,
            "--justification", "Kept as a code for the integration.");

        Assert.True(added.GetProperty("ok").GetBoolean(), added.ToString());
        Assert.True(added.GetProperty("data").GetProperty("created").GetBoolean());
        Assert.True(File.Exists(_file));
        Assert.Contains("<Path>dynamics://Table/FmVehicle</Path>", File.ReadAllText(_file));

        var again = Run("modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath, "--justification", "x");
        Assert.False(again.GetProperty("ok").GetBoolean());
        Assert.Equal(D365FoErrorCodes.AlreadyExists, again.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("--path", "FmVehicle", "dynamics://")]
    [InlineData("--severity", "Fatal", "Warning or Error")]
    public void Add_refuses_a_bad_path_or_severity_and_writes_nothing(string option, string value, string reason)
    {
        var args = new List<string> { "modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath, "--justification", "j" };
        var at = args.IndexOf(option);
        if (at >= 0) args[at + 1] = value; else args.AddRange([option, value]);

        var answer = Run([.. args]);

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains(reason, answer.GetProperty("error").GetProperty("message").GetString());
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void Add_refuses_an_unknown_moniker_a_missing_justification_and_a_standard_model()
    {
        Assert.Equal(D365FoErrorCodes.TopicNotFound, Code(Run("modify", "add-bp-suppression", Model, "BPCheckNamingConventions",
            "--path", VehiclePath, "--justification", "j")));
        Assert.Equal(D365FoErrorCodes.BadInput, Code(Run("modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath)));
        var standard = Run("modify", "add-bp-suppression", "Foundation", Moniker, "--path", VehiclePath, "--justification", "j");
        Assert.Contains("not a custom model", standard.GetProperty("error").GetProperty("message").GetString());
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void Remove_takes_the_suppression_out_and_undo_puts_it_back()
    {
        Run("modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath, "--justification", "j");
        Run("modify", "add-bp-suppression", Model, Moniker, "--path", "dynamics://Table/FmTrip", "--justification", "j");
        var two = File.ReadAllText(_file);

        var removed = Run("modify", "remove-bp-suppression", Model, Moniker, "--path", "dynamics://Table/FmTrip");
        Assert.True(removed.GetProperty("ok").GetBoolean(), removed.ToString());
        Assert.DoesNotContain("FmTrip", File.ReadAllText(_file));

        var missing = Run("modify", "remove-bp-suppression", Model, Moniker, "--path", "dynamics://Table/FmTrip");
        Assert.Equal(D365FoErrorCodes.MemberNotFound, Code(missing));

        Assert.True(Run("undo", "--output", "json").GetProperty("ok").GetBoolean());
        Assert.Equal(two, File.ReadAllText(_file));
    }

    [Fact]
    public void Suppressions_lists_the_entries_and_marks_the_stale_ones()
    {
        Run("modify", "add-bp-suppression", Model, Moniker, "--path", VehiclePath, "--justification", "j");
        Run("modify", "add-bp-suppression", Model, Moniker, "--path", "dynamics://Table/FmTrip", "--justification", "j");

        var all = Run("bp-moniker", "suppressions", Model).GetProperty("data");
        Assert.Equal(2, all.GetProperty("count").GetInt32());
        Assert.Equal(1, all.GetProperty("stale").GetInt32());

        var stale = Run("bp-moniker", "suppressions", Model, "--stale").GetProperty("data").GetProperty("items");
        var item = Assert.Single(stale.EnumerateArray());
        Assert.Equal("dynamics://Table/FmTrip", item.GetProperty("path").GetString());
        Assert.Equal("object-missing", item.GetProperty("stale").GetProperty("reason").GetString());

        var mcp = JsonSerializer.SerializeToElement(
            new D365FO.Mcp.ToolHandlers(new MetadataRepository(_db)).BpSuppressions(Model, staleOnly: true), D365Json.Options);
        Assert.Equal(stale.ToString(), mcp.GetProperty("data").GetProperty("items").ToString());
    }

    private static string? Code(JsonElement answer) => answer.GetProperty("error").GetProperty("code").GetString();

    private void Set(string key, string? value)
    {
        if (!_saved.ContainsKey(key)) _saved[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }

    private static JsonElement Run(params string[] args)
    {
        var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
        }));
        var originalOut = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            app.Run(args.Contains("--output") ? args : [.. args, "--output", "json"]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return JsonDocument.Parse(writer.ToString()).RootElement;
    }
}
