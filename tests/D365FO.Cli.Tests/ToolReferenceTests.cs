using System.Text.Json;
using System.Text.RegularExpressions;
using D365FO.Cli.Commands.Agent;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// The per-kind parameters of <c>generate_object</c> and <c>modify_object</c>, moved out of the
/// tool descriptions into <c>get_knowledge(kind=tool)</c>, stay one call away.
/// </summary>
/// <remarks>
/// The two descriptions carried every objectType's and every action's options, value formats and
/// caveats — about 12 400 characters a host injects on every turn. Trimming them is only safe while
/// nothing is lost on the way: an objectType, an action or a schema property that the short
/// description names but no reference section explains is a parameter an agent has to guess.
/// </remarks>
public sealed class ToolReferenceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-toolref-{Guid.NewGuid():N}.sqlite");

    public void Dispose()
    {
        foreach (var ext in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + ext); } catch (IOException) { /* temp, still held by the pool */ }
    }

    /// <summary>Ask the way an agent asks: through the get_knowledge binder.</summary>
    private JsonElement Fetch(string tool, string? section = null)
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        var descriptor = ToolCatalog.All.Single(d => d.Name == "get_knowledge");
        var args = section is null
            ? JsonSerializer.Serialize(new { kind = "tool", topic = tool })
            : JsonSerializer.Serialize(new { kind = "tool", topic = tool, section });
        using var doc = JsonDocument.Parse(args);
        var result = descriptor.Invoke(new ToolHandlers(repo), doc.RootElement);
        return JsonDocument.Parse(D365Json.Serialize(result)).RootElement.Clone();
    }

    private static string Text(JsonElement envelope)
    {
        Assert.True(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return string.Join("\n", envelope.GetProperty("data").GetProperty("sections").EnumerateArray()
            .Select(s => s.GetProperty("text").GetString()));
    }

    private static string Description(string tool) => ToolCatalog.All.Single(d => d.Name == tool).Description;

    [Theory]
    [InlineData("generate_object", "section=<objectType>")]
    [InlineData("modify_object", "section=<action>")]
    public void The_short_description_says_how_to_fetch_what_it_left_out(string tool, string section)
    {
        Assert.Contains($"get_knowledge(kind=tool, topic={tool}, {section})", Description(tool));
        Assert.Contains("kind=tool", Description("get_knowledge"));
    }

    /// <summary>
    /// Every generate sub-command the manifest routes to an objectType has that objectType's
    /// parameters in a reference section, so the chain CLI command → objectType → parameters has
    /// no gap a new scaffold can fall through.
    /// </summary>
    [Fact]
    public void Every_generate_object_type_has_its_parameters_one_fetch_away()
    {
        var objectTypes = SchemaCommand.Commands()
            .SelectMany(c => c.McpTool)
            .Select(claim => Regex.Match(claim, @"^generate_object \(objectType=(?<type>[a-z-]+)"))
            .Where(m => m.Success)
            .Select(m => m.Groups["type"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(objectTypes);
        foreach (var type in objectTypes)
        {
            var text = Text(Fetch("generate_object", type));
            Assert.Contains("groundingToken", text); // the common section rides along
            Assert.True(text.Length > 40, $"objectType={type} has an empty reference section");
        }
    }

    [Theory]
    [MemberData(nameof(ModifyOperations))]
    public void Every_modify_action_has_its_parameters_one_fetch_away(string action)
    {
        var text = Text(Fetch("modify_object", action));
        Assert.Contains("BRIDGE_REQUIRED", text); // the common section rides along
        Assert.Contains(action, Description("modify_object"));
    }

    public static TheoryData<string> ModifyOperations()
    {
        var data = new TheoryData<string>();
        foreach (var name in ObjectModifyEngine.OperationNames) data.Add(name);
        return data;
    }

    /// <summary>
    /// A property the schema accepts but neither the description nor the reference explains is
    /// one the agent sends by guessing its meaning from its name.
    /// </summary>
    [Theory]
    [InlineData("generate_object")]
    [InlineData("modify_object")]
    public void No_schema_property_is_left_unexplained(string tool)
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == tool);
        var served = Description(tool) + "\n" + Text(Fetch(tool));

        var unexplained = descriptor.InputSchema["properties"]!.AsObject()
            .Select(p => p.Key)
            .Where(name => !served.Contains($"`{name}", StringComparison.Ordinal))
            .ToList();

        Assert.True(unexplained.Count == 0,
            $"{tool} accepts these properties but nothing an agent can read says what they are: "
            + string.Join(", ", unexplained));
    }

    /// <summary>
    /// The caveats the trimmed descriptions carried, one per line of defence. Each is a refusal,
    /// a default or a value format an agent gets wrong without it.
    /// </summary>
    [Theory]
    [InlineData("generate_object", "is refused when an identifier cannot be proved")]
    [InlineData("generate_object", "resolves the path from the configured packages paths")]
    [InlineData("generate_object", "\"<name>:<edt>[:mandatory]\"")]
    [InlineData("generate_object", "Hookable/Wrappable(false)")]
    [InlineData("generate_object", "<target>_<suffix>_Class_Extension")]
    [InlineData("generate_object", "a class or table wins over a same-named form")]
    [InlineData("generate_object", "\"*\" = every action the entity has")]
    [InlineData("generate_object", "\"<OldTable>=<NewTable>\"")]
    [InlineData("generate_object", "the scaffold fails on purpose so the first run is red")]
    [InlineData("generate_object", "nothing here produces it")]
    [InlineData("generate_object", "method bodies to merge, not a document")]
    [InlineData("generate_object", "\"<field>:<group>:<dimension>:<attribute>:<edt>\"")]
    [InlineData("modify_object", "`SubscriberAccessLevel.Read` = Allow")]
    [InlineData("modify_object", "NoYes properties take Yes/No")]
    [InlineData("modify_object", "default ZeroOne for an optional field")]
    [InlineData("modify_object", "CONTROL_NOT_ALLOWED")]
    [InlineData("modify_object", "only the properties the platform merges")]
    [InlineData("modify_object", "not the action name in [SysODataActionAttribute]")]
    [InlineData("modify_object", "The entity grant alone does not let a caller invoke an action")]
    [InlineData("modify_object", "empty is legal")]
    [InlineData("modify_object", "a step that refuses discards the whole batch with nothing written")]
    [InlineData("modify_object", "BATCH_PARTIAL")]
    [InlineData("modify_object", "D365FO_CUSTOM_MODELS")]
    [InlineData("modify_object", "undo_last_modification")]
    public void The_trimmed_caveats_are_still_served(string tool, string fact)
    {
        Assert.Contains(fact, Text(Fetch(tool)));
    }

    [Fact]
    public void An_unknown_section_names_the_sections_there_are()
    {
        var envelope = Fetch("generate_object", "widget");

        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Contains("aggregate-entity", envelope.GetProperty("error").GetProperty("hint").GetString());
    }

    /// <summary>
    /// The descriptions are paid on every turn. A size ceiling keeps the next per-kind paragraph
    /// out of them and in the reference, where it costs nothing until it is needed.
    /// </summary>
    [Theory]
    [InlineData("generate_object")]
    [InlineData("modify_object")]
    public void The_widest_descriptions_do_not_regrow(string tool)
    {
        Assert.True(Description(tool).Length <= 1_800,
            $"{tool}'s description is {Description(tool).Length} characters. Put per-kind detail in ToolReference.");
    }

    /// <summary>
    /// <c>MCP_TOOLSETS=author</c> without <c>knowledge</c> would publish tools whose descriptions
    /// send the agent to a tool the server does not offer.
    /// </summary>
    [Fact]
    public void A_toolset_with_generate_or_modify_also_offers_their_reference()
    {
        Assert.Contains("get_knowledge", Toolsets.Resolve("author", out _)!);
        Assert.Contains("get_knowledge", Toolsets.Resolve("modify_object", out _)!);
        Assert.DoesNotContain("get_knowledge", Toolsets.Resolve("read", out _)!);
    }
}
