using D365FO.Core;
using D365FO.Core.Index;

namespace D365FO.Cli.Tests;

/// <summary>
/// The CLI side of read-through freshness: which commands count as reads, that it is opt-in,
/// and that a rendered read carries what the check synced.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class ReadFreshnessCliTests : IDisposable
{
    private readonly string? _savedOptIn = Environment.GetEnvironmentVariable(IndexReadFreshness.CliEnvVar);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(IndexReadFreshness.CliEnvVar, _savedOptIn);
        RenderHelpers.PendingFreshness = null;
    }

    [Theory]
    [InlineData(new[] { "search", "class", "Fleet" }, true)]
    [InlineData(new[] { "get", "table", "FleetVehicle" }, true)]
    [InlineData(new[] { "find", "coc", "FleetVehicle" }, true)]
    [InlineData(new[] { "labels", "search", "vehicle" }, true)]
    [InlineData(new[] { "labels", "create", "x" }, false)]
    [InlineData(new[] { "generate", "class", "X" }, false)]
    [InlineData(new[] { "index", "status" }, false)]
    [InlineData(new[] { "daemon", "start" }, false)]
    [InlineData(new string[0], false)]
    public void Only_read_commands_run_the_check(string[] args, bool expected)
        => Assert.Equal(expected, ReadFreshnessArgs.IsRead(args));

    [Fact]
    public void The_cli_check_is_off_unless_opted_in()
    {
        Environment.SetEnvironmentVariable(IndexReadFreshness.CliEnvVar, null);

        Assert.Null(ReadFreshnessArgs.Run(new[] { "search", "class", "Fleet" }));
    }

    [Fact]
    public void A_rendered_read_carries_the_models_the_check_synced()
    {
        RenderHelpers.PendingFreshness = new IndexReadFreshness.Outcome(
            new[] { "ContosoExt" }, new[] { "ContosoExt" }, 1234, Array.Empty<string>());

        var output = Capture(() => RenderHelpers.Render(OutputMode.Kind.Json, ToolResult<object>.Success(new { count = 1 })));

        Assert.Contains("\"freshness\":{\"synced\":[\"ContosoExt\"],\"ms\":1234}", output, StringComparison.Ordinal);
        Assert.Null(RenderHelpers.PendingFreshness);
    }

    [Fact]
    public void A_busy_warning_reaches_the_rendered_read()
    {
        RenderHelpers.PendingFreshness = new IndexReadFreshness.Outcome(
            new[] { "ContosoExt" }, Array.Empty<string>(), 5, new[] { "index-busy: ContosoExt changed on disk" });

        var output = Capture(() => RenderHelpers.Render(OutputMode.Kind.Json, ToolResult<object>.Success(new { count = 1 })));

        Assert.Contains("index-busy: ContosoExt", output, StringComparison.Ordinal);
        Assert.DoesNotContain("freshness", output, StringComparison.Ordinal);
    }

    private static string Capture(Func<int> render)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            render();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
