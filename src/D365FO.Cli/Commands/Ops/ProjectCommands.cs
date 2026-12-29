using D365FO.Core;
using D365FO.Core.Journal;
using D365FO.Core.ObjectTypes;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

/// <summary>Settings shared by <c>project add</c> and <c>project remove</c>.</summary>
public class ProjectItemSettings : D365OutputSettings
{
    [CommandArgument(0, "<RNRPROJ>")]
    [System.ComponentModel.Description("The Visual Studio project (.rnrproj) to change.")]
    public string Project { get; init; } = "";

    [CommandArgument(1, "<KIND>")]
    [System.ComponentModel.Description("AOT kind: class, table, form, tableextension, formextension, labelfile, edt, enum, menuitemdisplay, … (or the Ax folder name).")]
    public string Kind { get; init; } = "";

    [CommandArgument(2, "<NAME>")]
    [System.ComponentModel.Description("Object name, as its file is named (an extension: MyTable.FAB).")]
    public string Name { get; init; } = "";
}

/// <summary>
/// <c>d365fo project add</c> — list an existing object in a project, the way Visual Studio does
/// (Content + Link, the display Folder entries, and the content file entry of a label file or resource), once.
/// </summary>
public sealed class ProjectAddCommand : Command<ProjectAddCommand.Settings>
{
    public sealed class Settings : ProjectItemSettings
    {
        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Model the object belongs to; refused when the project builds another one.")]
        public string? Model { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (ProjectItems.Folder(settings.Kind) is not { } folder)
            return RenderHelpers.Render(kind, ProjectItems.UnknownKind(settings.Kind));

        try
        {
            var registration = RnrProjRegistry.RegisterInProject(settings.Project, folder, settings.Name, settings.Model);
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new
            {
                project = registration.ProjectPath,
                include = registration.Include,
                textInclude = registration.TextInclude,
                added = registration.Added,
            }, ProjectItems.AddWarnings(registration)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.Xml.XmlException)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message));
        }
    }
}

/// <summary><c>d365fo project remove</c> — take an object out of a project (the file itself is not touched).</summary>
public sealed class ProjectRemoveCommand : Command<ProjectRemoveCommand.Settings>
{
    public sealed class Settings : ProjectItemSettings
    {
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (ProjectItems.Folder(settings.Kind) is not { } folder)
            return RenderHelpers.Render(kind, ProjectItems.UnknownKind(settings.Kind));

        try
        {
            var delta = RnrProjRegistry.RemoveFromProject(settings.Project, folder, settings.Name);
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new
            {
                project = settings.Project,
                include = delta?.Include ?? $"{folder}\\{settings.Name}",
                textInclude = delta?.DependentInclude,
                removed = delta is not null,
            }, delta is not null ? null : new[] { "The project does not list it; nothing changed." }));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Xml.XmlException)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message));
        }
    }
}

/// <summary>Kind to AOT folder, and the project registration that follows a write.</summary>
internal static class ProjectItems
{
    public static string? Folder(string kind) => ObjectTypeRegistry.Find(kind)?.AotSubfolder;

    public static ToolResult<object> UnknownKind(string kind)
        => ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown AOT kind '{kind}'.",
            "Use a kind such as class, table, form, edt, enum, data-entity, table-extension, data-entity-extension, or the Ax folder name (AxTable). Hyphens and case do not matter.");

    /// <summary>What <c>project add</c> says beyond "added": nothing changed, only the content file's entry was missing, or it is unknown.</summary>
    public static IReadOnlyList<string>? AddWarnings(RnrProjRegistry.ProjectRegistration registration)
    {
        var warnings = new List<string>();
        if (registration.Delta is not { } delta)
            warnings.Add($"{registration.Include} was already in the project; nothing changed.");
        else if (!string.Equals(delta.Include, registration.Include, StringComparison.Ordinal))
            warnings.Add($"{registration.Include} was already in the project without the entry for its file; added {delta.Include}.");
        if (registration.Warning is { } w) warnings.Add(w);
        return warnings.Count > 0 ? warnings : null;
    }

    /// <summary>
    /// After a successful write, list the object it wrote in <paramref name="project"/>; the outcome
    /// is added to the result's warnings, so a failed registration never hides a done write.
    /// </summary>
    public static ToolResult<object> RegisterAfterWrite(ToolResult<object> result, string? project, string kind, string name, string? model)
    {
        if (string.IsNullOrWhiteSpace(project) || !result.Ok) return result;
        var warnings = result.Warnings?.ToList() ?? new List<string>();
        if (Folder(kind) is not { } folder)
        {
            warnings.Add($"project: '{kind}' has no AOT folder, so {name} was not added to {project}.");
        }
        else
        {
            try
            {
                var registration = RnrProjRegistry.RegisterInProject(project!, folder, name, model);
                warnings.Add(registration.Added
                    ? $"project: added {registration.Delta!.Include} to {project}."
                    : $"project: {registration.Include} was already in {project}.");
                if (registration.Warning is { } w) warnings.Add($"project: {w}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.Xml.XmlException)
            {
                warnings.Add($"project: {name} was written but not added to {project}: {ex.Message}");
            }
        }
        return result with { Warnings = warnings };
    }

    /// <summary>Kind, name and model of what a modify engine result says it wrote.</summary>
    public static (string Kind, string Name, string? Model)? WrittenObject(ToolResult<object> result)
    {
        if (!result.Ok || result.Data is null) return null;
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Data);
        if (json.TryGetProperty("wroteTo", out var to) && to.ValueKind == System.Text.Json.JsonValueKind.Object)
            return (to.GetProperty("kind").GetString()!, to.GetProperty("name").GetString()!, to.TryGetProperty("model", out var m) ? m.GetString() : null);
        if (json.TryGetProperty("kind", out var k) && json.TryGetProperty("name", out var n)
            && k.ValueKind == System.Text.Json.JsonValueKind.String && n.ValueKind == System.Text.Json.JsonValueKind.String)
            return (k.GetString()!, n.GetString()!, json.TryGetProperty("model", out var mm) ? mm.GetString() : null);
        return null;
    }
}
