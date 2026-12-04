using D365FO.Core;
using D365FO.Core.Journal;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

/// <summary>
/// <c>d365fo verify</c> — does the model on disk and its Visual Studio project agree?
/// </summary>
/// <remarks>
/// <c>generate --verify</c> answers a different question: it reads one freshly written artefact
/// back through the metadata provider. This one asks about the model as a whole — every object
/// file present, every project entry pointing at a file that exists. An object the project does
/// not list is not compiled, and nothing anywhere says so.
/// </remarks>
public sealed class VerifyCommand : Command<VerifyCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "[MODEL]")]
        [System.ComponentModel.Description("Model name (resolved under the configured packages paths), or a path to the inner <Model>/<Model> folder.")]
        public string? Model { get; init; }

        [CommandOption("--path <PATH>")]
        [System.ComponentModel.Description("Model folder to check, when the name cannot be resolved.")]
        public string? Path { get; init; }

        [CommandOption("--expect <NAME>")]
        [System.ComponentModel.Description("Repeatable: an object you believe you created — AxTable/ConFleetVehicle or plain ConFleetVehicle. Each is answered by name.")]
        public string[] Expect { get; init; } = Array.Empty<string>();

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("Check this Visual Studio project instead of one beside the model: the model's changed files (git diff + untracked) missing from it, and its items whose file is gone. The model defaults to the project's <Model>.")]
        public string? Project { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var folder = settings.Path;
        var model = settings.Model;
        if (string.IsNullOrWhiteSpace(folder) && string.IsNullOrWhiteSpace(model) && RnrProjRegistry.IsProjectFile(settings.Project))
            model = ProjectModel(settings.Project!);
        if (string.IsNullOrWhiteSpace(folder))
        {
            if (string.IsNullOrWhiteSpace(model))
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "A model name, --path or --project is required."));

            // A path given as the argument is used as one; otherwise the name is resolved the
            // same way `index sync` resolves it, so both agree about where a model lives.
            folder = Directory.Exists(model!)
                ? model!
                : ResolveModelFolder(model!);

            if (folder is null)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail("MODEL_NOT_FOUND",
                    $"No model directory called '{model}' under any configured packages path.",
                    "Set D365FO_PACKAGES_PATH (and D365FO_CUSTOM_PACKAGES_PATH for custom-model roots), or pass --path."));
        }

        var result = ProjectVerifier.Verify(folder!, settings.Expect, settings.Project);
        var rc = RenderHelpers.Render(kind, result);

        // A disagreement is a finding, not a failure of the command — but it must not read as
        // "all good" to a script.
        if (rc != 0) return rc;
        return result.Ok && result.Data is not null && HasIssues(result.Data) ? 2 : 0;
    }

    private static string? ProjectModel(string project)
    {
        try
        {
            var root = System.Xml.Linq.XDocument.Load(project).Root;
            return root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Model")?.Value.Trim();
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? ResolveModelFolder(string model)
        => D365FO.Core.Index.IndexSync.FindModelDir(D365FoSettings.FromEnvironment().ModelRoots, model);

    private static bool HasIssues(object data)
    {
        var prop = data.GetType().GetProperty("issueCount");
        return prop?.GetValue(data) is int count && count > 0;
    }
}
