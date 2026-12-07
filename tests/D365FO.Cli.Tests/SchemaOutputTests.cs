using System.Text.Json;
using D365FO.Cli.Commands.Agent;
using Spectre.Console;

namespace D365FO.Cli.Tests;

[Collection("EnvIndexDb")]
public class SchemaOutputTests
{
    [Fact]
    public void Schema_accepts_json_output_and_advertises_it()
    {
        var original = Console.Out;
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
        });
        try
        {
            Console.SetOut(writer);
            Assert.Equal(0, CliApp.Build(console).Run(["schema", "--output", "json"]));
        }
        finally
        {
            Console.SetOut(original);
        }

        using var json = JsonDocument.Parse(writer.ToString());
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("--output", SchemaCommand.Commands().Single(c => c.Command == "schema").Options);
    }
}
