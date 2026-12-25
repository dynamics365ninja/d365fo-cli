using System.Text.Json;
using System.Xml.Linq;
using D365FO.Cli.Commands.Generate;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>generate extension MenuItemDisplay|MenuItemAction|MenuItemOutput</c>. A menu item of
/// another model could only be changed by overlaying it, because no command wrote the
/// extension that carries the property overrides.
/// </summary>
// Captures Console.Out, which is process-global — see GenerateWorkflowCommandTests.
[Collection("EnvIndexDb")]
public class GenerateMenuItemExtensionTests
{
    private static readonly XNamespace V1 = "Microsoft.Dynamics.AX.Metadata.V1";

    private static (int Exit, JsonDocument Json) Run(GenerateExtensionCommand.Settings settings)
    {
        var saved = Console.Out;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var exit = new GenerateExtensionCommand().Execute(null!, settings);
            return (exit, JsonDocument.Parse(writer.ToString()));
        }
        finally
        {
            Console.SetOut(saved);
        }
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "d365fo-miext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void An_action_menu_item_extension_carries_its_overrides_in_the_shipped_shape()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "ReqCalcExplode.Contoso.xml");
            var (exit, json) = Run(new GenerateExtensionCommand.Settings
            {
                Kind = "MenuItemAction",
                Target = "ReqCalcExplode",
                Suffix = "Contoso",
                PropertyModifications = new[] { "object=ContosoPlanningRunner", "Label=@Contoso:PlanRun" },
                Out = path,
                Output = "json",
            });

            Assert.Equal(0, exit);
            Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("AxMenuItemActionExtension", json.RootElement.GetProperty("data").GetProperty("kind").GetString());

            var root = XDocument.Load(path).Root!;
            // The V1 namespace every shipped menu item extension declares; the modifications
            // themselves are in no namespace, as in ReqCalcExplode.MasterPlanningService.
            Assert.Equal(V1 + "AxMenuItemActionExtension", root.Name);
            Assert.Equal("ReqCalcExplode.Contoso", root.Element(V1 + "Name")!.Value);
            var mods = root.Element(V1 + "PropertyModifications")!.Elements("AxPropertyModification").ToList();
            // The member is spelled as the contract spells it, whatever the caller typed.
            Assert.Equal(new[] { "Object", "Label" }, mods.Select(m => m.Element("Name")!.Value));
            Assert.Equal("ContosoPlanningRunner", mods[0].Element("Value")!.Value);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("MenuItemDisplay", "AxMenuItemDisplayExtension")]
    [InlineData("menu-item-output", "AxMenuItemOutputExtension")]
    public void Display_and_output_menu_items_get_their_own_extension_type(string kindArg, string root)
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "CustTable.Contoso.xml");
            var (exit, _) = Run(new GenerateExtensionCommand.Settings
            {
                Kind = kindArg,
                Target = "CustTable",
                Suffix = "Contoso",
                PropertyModifications = new[] { "HelpText=@Contoso:CustHelp" },
                Out = path,
                Output = "json",
            });

            Assert.Equal(0, exit);
            Assert.Equal(root, XDocument.Load(path).Root!.Name.LocalName);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("NoSuchProperty=1", "has no property")]
    [InlineData("Name=Other", "cannot rename")]
    [InlineData("OpenMode=Sideways", "is not a value of")]
    public void An_override_the_menu_item_type_cannot_hold_is_refused_and_nothing_is_written(string spec, string message)
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "CustTable.Contoso.xml");
            var (exit, json) = Run(new GenerateExtensionCommand.Settings
            {
                Kind = "MenuItemDisplay",
                Target = "CustTable",
                Suffix = "Contoso",
                PropertyModifications = new[] { spec },
                Out = path,
                Output = "json",
            });

            Assert.NotEqual(0, exit);
            Assert.Equal("BAD_INPUT", json.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains(message, json.RootElement.GetProperty("error").GetProperty("message").GetString());
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
