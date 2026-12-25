using D365FO.Cli.Commands.Get;
using D365FO.Core;
using D365FO.Core.Journal;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;
using D365FO.Core.Bridge;

namespace D365FO.Cli.Commands.Journal;

/// <summary>
/// Delete an AOT object — either via the live metadata provider (bridge <c>deleteObject</c>,
/// <c>--install-to</c>) or a direct on-disk file delete (<c>--path</c>). Added alongside the
/// modification journal (issue #113) so the "delete → undo restores the file" acceptance
/// criterion is reachable through the CLI, not just through the journal/undo engine's unit
/// tests: both paths capture the exact pre-image before removing anything, so `d365fo undo`
/// can recreate the object afterwards.
/// </summary>
public sealed class DeleteObjectCommand : Command<DeleteObjectCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "[NAME]")]
        [System.ComponentModel.Description("Object name; the same as --name.")]
        public string? NameArgument { get; init; }

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("AOT kind: class | table | edt | enum | form | data-entity | view | map | query | table-extension | ... (a kind id, its Ax* root name or its AOT folder).")]
        public string Kind { get; init; } = "";

        [CommandOption("--name <NAME>")]
        [System.ComponentModel.Description("Object name, when it is not given as the first argument.")]
        public string Name { get; init; } = "";

        [CommandOption("--install-to <MODEL>")]
        [System.ComponentModel.Description("Delete via the metadata bridge (D365FO_BRIDGE_ENABLED=1) from this model. Exactly one of --install-to / --path is required.")]
        public string? InstallTo { get; init; }

        [CommandOption("--path <PATH>")]
        [System.ComponentModel.Description("Delete the on-disk XML file directly at this path. Exactly one of --install-to / --path is required.")]
        public string? Path { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Model name for --path deletes (used only for the optional .rnrproj bookkeeping delta; not required).")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("Also take the object out of this Visual Studio project (a project beside the model folder is updated without it).")]
        public string? Project { get; init; }

        [CommandOption("--keep-staging")]
        [System.ComponentModel.Description("Deleting a data entity also deletes its own staging table (the one whose DataEntity relation points at it), which otherwise fails the build. This keeps the table.")]
        public bool KeepStaging { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var output = OutputMode.Resolve(settings.Output);
        var name = string.IsNullOrWhiteSpace(settings.Name) ? settings.NameArgument?.Trim() ?? "" : settings.Name;
        if (!string.IsNullOrWhiteSpace(settings.NameArgument)
            && !string.Equals(name, settings.NameArgument.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return RenderHelpers.Render(output, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Two names were given: '{settings.NameArgument}' and --name '{settings.Name}'. Nothing was deleted.",
                "Pass the object's name once."));
        }
        if (string.IsNullOrWhiteSpace(settings.InstallTo) == string.IsNullOrWhiteSpace(settings.Path))
        {
            return RenderHelpers.Render(output, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Exactly one of --install-to <MODEL> (delete through the metadata bridge) or --path <FILE> (delete the XML file) is required.",
                $"Example: d365fo delete --kind {(string.IsNullOrWhiteSpace(settings.Kind) ? "class" : settings.Kind)} --name {(name.Length == 0 ? "<NAME>" : name)} --install-to <MODEL>"));
        }

        var result = AotObjectDeleter.Delete(settings.Kind, name, settings.InstallTo, settings.Path, settings.Model, settings.KeepStaging);
        if (result.Ok && !string.IsNullOrWhiteSpace(settings.Project))
        {
            var warnings = result.Warnings?.ToList() ?? new List<string>();
            try
            {
                var folder = D365FO.Core.ObjectTypes.ObjectTypeRegistry.Find(settings.Kind)?.AotSubfolder ?? settings.Kind;
                var removed = new List<(string Folder, string Name)> { (folder, name) };
                if (System.Text.Json.JsonSerializer.SerializeToElement(result.Data).TryGetProperty("stagingTable", out var staging)
                    && staging.GetString() is { } stagingTable)
                    removed.Add(("AxTable", stagingTable));
                foreach (var (f, n) in removed)
                {
                    var delta = RnrProjRegistry.RemoveFromProject(settings.Project!, f, n);
                    warnings.Add(delta is null
                        ? $"project: {settings.Project} did not list {n}."
                        : $"project: removed {delta.Include} from {settings.Project} (`undo` restores the file, not this entry: `d365fo project add`).");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Xml.XmlException)
            {
                warnings.Add($"project: {name} was deleted but {settings.Project} was not updated: {ex.Message}");
            }
            result = result with { Warnings = warnings };
        }
        return RenderHelpers.Render(output, result);
    }
}
