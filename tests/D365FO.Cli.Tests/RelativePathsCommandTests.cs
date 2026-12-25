using System.Text.Json;
using D365FO.Cli.Commands.Agent;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Mcp;
using Spectre.Console;
using Spectre.Console.Cli;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>--relative-paths</c>, MCP <c>relativePaths</c> and <c>D365FO_RELATIVE_PATHS</c>: off by default,
/// one root list per answer when on, and the same answer on both surfaces.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class RelativePathsCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-relpaths-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly string _standard;
    private readonly string _custom;
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldSetting = Environment.GetEnvironmentVariable(RelativeSourcePaths.SettingKey);
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");
    private readonly string? _oldCustomModels = Environment.GetEnvironmentVariable("D365FO_CUSTOM_MODELS");

    public RelativePathsCommandTests()
    {
        _standard = Path.Combine(_root, "PackagesLocalDirectory");
        _custom = Path.Combine(_root, "Metadata");
        _db = Path.Combine(_root, "index.sqlite");
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        Environment.SetEnvironmentVariable(RelativeSourcePaths.SettingKey, null);
        // The index marks Fleet custom. Without this, the machine's own settings.json decides,
        // and opening the index corrects the flag to match it.
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "Fleet");

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("FleetCore") with
        {
            Classes = new[]
            {
                Class(_standard, "FleetCore", "FmVehicleBase"),
                Class(_standard, "FleetCore", "FmVehicleRules"),
            },
        });
        repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            Classes = new[] { Class(_custom, "Fleet", "FmVehicleService") },
        });
    }

    /// <summary>A class whose file exists, so a recombined path can be checked against the disk.</summary>
    private static ExtractedClass Class(string root, string model, string name)
    {
        var path = Path.Combine(root, model, model, "AxClass", name + ".xml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "<AxClass />");
        return new ExtractedClass(name, null, false, false, path, Array.Empty<ExtractedMethod>());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable(RelativeSourcePaths.SettingKey, _oldSetting);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", _oldCustomModels);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static (int Exit, JsonElement Envelope) Run(params string[] args)
    {
        var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
        }));
        var originalOut = Console.Out;
        var writer = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(writer);
            exit = app.Run([.. args, "--output", "json"]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
    }

    private JsonElement Mcp(string tool, string args)
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == tool);
        using var doc = JsonDocument.Parse(args);
        var raw = ToolCatalog.InvokeWithIndexRefresh(descriptor, new ToolHandlers(new MetadataRepository(_db)), doc.RootElement.Clone());
        return JsonDocument.Parse(D365Json.Serialize(raw)).RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Items(JsonElement envelope) =>
        envelope.GetProperty("data").GetProperty("items").EnumerateArray();

    [Fact]
    public void Without_the_option_paths_stay_absolute_and_no_sourceRoots_is_added()
    {
        var (exit, envelope) = Run("search", "class", "FmVehicle");

        Assert.Equal(0, exit);
        Assert.False(envelope.GetProperty("data").TryGetProperty("sourceRoots", out _));
        Assert.All(Items(envelope), i => Assert.True(Path.IsPathRooted(i.GetProperty("sourcePath").GetString())));
    }

    [Fact]
    public void Relative_paths_list_each_root_once_and_every_hit_resolves_back_to_its_file()
    {
        var (exit, envelope) = Run("search", "class", "FmVehicle", "--relative-paths");

        Assert.Equal(0, exit);
        var roots = envelope.GetProperty("data").GetProperty("sourceRoots").EnumerateArray().Select(r => r.GetString()!).ToList();
        Assert.Equal(2, roots.Count);
        Assert.Equal(roots.Count, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(_standard, roots);
        Assert.Contains(_custom, roots);

        var items = Items(envelope).ToList();
        Assert.Equal(3, items.Count);
        foreach (var item in items)
        {
            var relative = item.GetProperty("sourcePath").GetString()!;
            Assert.False(Path.IsPathRooted(relative));
            var root = roots[item.GetProperty("sourceRoot").GetInt32()];
            Assert.True(File.Exists(Path.Combine(root, relative)), $"{relative} does not resolve under {root}.");
        }
    }

    [Fact]
    public void One_root_needs_no_per_hit_index()
    {
        var (_, envelope) = Run("search", "class", "FmVehicle", "--model", "FleetCore", "--relative-paths");

        Assert.Equal(_standard, Assert.Single(envelope.GetProperty("data").GetProperty("sourceRoots").EnumerateArray()).GetString());
        Assert.All(Items(envelope), i => Assert.False(i.TryGetProperty("sourceRoot", out _)));
    }

    [Fact]
    public void The_setting_turns_relative_paths_on_for_a_covered_command()
    {
        Environment.SetEnvironmentVariable(RelativeSourcePaths.SettingKey, "1");

        var (_, envelope) = Run("search", "class", "FmVehicle");

        Assert.True(envelope.GetProperty("data").TryGetProperty("sourceRoots", out _));
    }

    [Fact]
    public void A_command_with_no_paths_does_not_accept_the_option_it_could_only_ignore()
    {
        // EDT hits carry no file, so the option is refused rather than accepted and dropped.
        var ex = Assert.Throws<CommandParseException>(() => Run("search", "edt", "FmVehicle", "--relative-paths"));
        Assert.Contains("relative-paths", ex.Message);
    }

    [Fact]
    public void Mcp_search_with_relativePaths_answers_like_the_cli_option()
    {
        var mcp = Mcp("search", """{"type":"class","query":"FmVehicle","relativePaths":true}""");
        var (_, cli) = Run("search", "class", "FmVehicle", "--relative-paths");

        Assert.Equal(JsonSerializer.Serialize(cli.GetProperty("data")), JsonSerializer.Serialize(mcp.GetProperty("data")));
    }

    [Fact]
    public void Mcp_relativePaths_false_overrides_the_setting_for_one_call()
    {
        Environment.SetEnvironmentVariable(RelativeSourcePaths.SettingKey, "1");

        var byDefault = Mcp("search", """{"type":"class","query":"FmVehicle"}""");
        var optedOut = Mcp("search", """{"type":"class","query":"FmVehicle","relativePaths":false}""");

        Assert.True(byDefault.GetProperty("data").TryGetProperty("sourceRoots", out _));
        Assert.False(optedOut.GetProperty("data").TryGetProperty("sourceRoots", out _));
        Assert.All(Items(optedOut), i => Assert.True(Path.IsPathRooted(i.GetProperty("sourcePath").GetString())));
    }

    [Fact]
    public void Mcp_tool_that_does_not_take_relativePaths_ignores_the_setting()
    {
        Environment.SetEnvironmentVariable(RelativeSourcePaths.SettingKey, "1");

        var get = Mcp("get_object_info", """{"objectType":"class","name":"FmVehicleService"}""");

        Assert.True(get.GetProperty("ok").GetBoolean());
        Assert.False(get.GetProperty("data").TryGetProperty("sourceRoots", out _));
    }

    /// <summary>
    /// Parity: every command that takes <c>--relative-paths</c> publishes it, and routes only to MCP
    /// tools that take <c>relativePaths</c> and declare it in their schema.
    /// </summary>
    [Fact]
    public void Every_command_with_relative_paths_maps_to_an_mcp_tool_that_takes_relativePaths()
    {
        var manifest = SchemaCommand.Commands().ToDictionary(c => c.Command, StringComparer.Ordinal);
        var problems = new List<string>();

        var covered = CliSurface.Leaves()
            .Where(l => SettingsType(l.CommandType) is { } s && typeof(D365PathOutputSettings).IsAssignableFrom(s))
            .ToList();
        Assert.NotEmpty(covered);

        foreach (var leaf in covered)
        {
            if (!manifest.TryGetValue(leaf.Path, out var spec))
            {
                problems.Add($"{leaf.Path}: not in the manifest.");
                continue;
            }
            if (!spec.Options.Contains("--relative-paths"))
                problems.Add($"{leaf.Path}: takes --relative-paths but the manifest does not list it.");
            foreach (var tool in spec.McpTool.Select(c => c.Split('(', 2)[0].Trim()))
            {
                if (!ToolCatalog.RelativePathTools.Contains(tool))
                    problems.Add($"{leaf.Path}: routes to '{tool}', which does not take relativePaths.");
                var schema = ToolCatalog.All.Single(d => d.Name == tool).InputSchema["properties"]!.AsObject();
                if (!schema.ContainsKey("relativePaths"))
                    problems.Add($"{leaf.Path}: '{tool}' does not declare relativePaths in its schema.");
            }
        }

        var coveredPaths = covered.Select(l => l.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var spec in manifest.Values.Where(s => s.Options.Contains("--relative-paths") && !coveredPaths.Contains(s.Command)))
            problems.Add($"{spec.Command}: the manifest lists --relative-paths but the command does not take it.");

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static Type? SettingsType(Type? command)
    {
        for (var t = command; t is not null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericArguments() is [var settings] && typeof(CommandSettings).IsAssignableFrom(settings))
                return settings;
        return null;
    }
}
