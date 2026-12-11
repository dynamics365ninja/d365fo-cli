using D365FO.Cli;
using D365FO.Cli.Commands.Ops;
using D365FO.Core.Journal;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>
/// Replace the body (or, with <c>--source</c>, the whole source) of an existing method on a live class/table/EDT/form/data entity via
/// <c>D365FO.Bridge</c> — the structured (never CDATA-string-surgery) counterpart
/// of upstream's <c>d365fo_file(action=modify)</c> (issue #112). Unlike the
/// <c>generate</c> family this has no on-disk scaffold mode: it always round-trips
/// the live object through <c>IMetadataProvider</c>.
/// </summary>
public sealed class ModifyMethodCommand : Command<ModifyMethodCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, edt, form, or entity (dataentityview).")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides).")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("Existing method name whose body is being replaced.")]
        public string Method { get; init; } = "";

        [CommandOption("--body <XPP>")]
        [System.ComponentModel.Description("New X++ method body (statements only — no signature/braces). Replaces what sits between the method's outer braces and keeps its doc comment, attributes and signature. A full declaration is refused. Exactly one of --body / --source / --source-file.")]
        public string? Body { get; init; }

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole method instead: doc comment, attributes, signature and body. Replaces the method's source as given. It must declare exactly one method, named <METHOD>. Exactly one of --body / --source / --source-file.")]
        public string? Source { get; init; }

        [CommandOption("--source-file <PATH>")]
        [System.ComponentModel.Description("File holding the same whole-method source as --source. Avoids quoting a multi-line method on the command line, where Windows PowerShell 5.1 strips the double quotes inside an argument to a native program.")]
        public string? SourceFile { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("After the write, list the object in this Visual Studio project, once.")]
        public string? Project { get; init; }

        [CommandOption("--grounding-token <TOKEN>")]
        [System.ComponentModel.Description("Grounding token from `d365fo prepare change`/`prepare create`. Required for the token check when D365FO_GROUNDING_ENFORCE=true; the reference/BP validation gate itself always blocks on error-severity findings.")]
        public string? GroundingToken { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var hasBody = !string.IsNullOrWhiteSpace(settings.Body);
        var hasSource = !string.IsNullOrWhiteSpace(settings.Source);
        var hasFile = !string.IsNullOrWhiteSpace(settings.SourceFile);
        var given = (hasBody ? 1 : 0) + (hasSource ? 1 : 0) + (hasFile ? 1 : 0);
        if (given != 1)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                given == 0
                    ? "--body <XPP>, --source <XPP> or --source-file <PATH> is required."
                    : "Pass one of --body, --source and --source-file, not several.",
                "--body takes the statements between the braces and keeps the signature. --source replaces the whole method; " +
                "--source-file reads the same from a file."));
        }

        var source = settings.Source;
        if (hasFile)
        {
            if (!File.Exists(settings.SourceFile))
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"No such file: {settings.SourceFile}"));
            }
            source = File.ReadAllText(settings.SourceFile!);
        }

        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* degrade to bridge-only; engine surfaces a warning */ }

        var request = new MethodModifyEngine.ModifyRequest(
            settings.Kind,
            settings.ObjectName,
            settings.Method,
            settings.Body,
            settings.Model,
            settings.GroundingToken,
            source);

        var result = MethodModifyEngine.Modify(request, repo);
        return RenderHelpers.Render(kind, ProjectItems.RegisterAfterWrite(result, settings.Project, settings.Kind, settings.ObjectName, settings.Model));
    }
}

/// <summary>
/// Add a new method to an existing class, table, form or data entity via <c>D365FO.Bridge</c> (issue #256).
/// The source is the whole method; <c>static</c> in its signature makes it a class method.
/// </summary>
public sealed class ModifyAddMethodCommand : Command<ModifyAddMethodCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, form, or entity (dataentityview).")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides). It must be in a configured custom model.")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("Name of the new method. The source must declare a method of this name, and the object must not have one yet.")]
        public string Method { get; init; } = "";

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole new method: optional doc comment and attributes, signature, body. Add `static` to the signature for a class (static) method. Exactly one of --source / --source-file.")]
        public string? Source { get; init; }

        [CommandOption("--source-file <PATH>")]
        [System.ComponentModel.Description("File holding the same X++ method source. Avoids quoting a multi-line method on the command line.")]
        public string? SourceFile { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("After the write, list the object in this Visual Studio project, once.")]
        public string? Project { get; init; }

        [CommandOption("--grounding-token <TOKEN>")]
        [System.ComponentModel.Description("Grounding token from `d365fo prepare change`. Required for the token check when D365FO_GROUNDING_ENFORCE=true; the reference/BP validation gate always blocks on error-severity findings.")]
        public string? GroundingToken { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var hasSource = !string.IsNullOrWhiteSpace(settings.Source);
        var hasFile = !string.IsNullOrWhiteSpace(settings.SourceFile);
        if (hasSource == hasFile)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasSource ? "Pass --source or --source-file, not both." : "--source <XPP> or --source-file <PATH> is required.",
                "The source is the whole new method: signature, braces and body."));
        }

        var source = settings.Source;
        if (hasFile)
        {
            if (!File.Exists(settings.SourceFile))
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"No such file: {settings.SourceFile}"));
            }
            source = File.ReadAllText(settings.SourceFile!);
        }

        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* degrade to bridge-only; engine surfaces a warning */ }

        var result = MethodModifyEngine.Add(
            new MethodModifyEngine.AddRequest(settings.Kind, settings.ObjectName, settings.Method, source!,
                settings.Model, settings.GroundingToken),
            repo);
        return RenderHelpers.Render(kind, ProjectItems.RegisterAfterWrite(result, settings.Project, settings.Kind, settings.ObjectName, settings.Model));
    }
}

/// <summary>
/// Replace the declaration of a class, table, form or data entity — doc comment, attributes, header and
/// member variables — through the bridge, validated like a method edit and journaled.
/// </summary>
public sealed class ModifyDeclarationCommand : Command<ModifyDeclarationCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, form, or entity. An entity also gets the declaration of its ViewMetadata query when it has none.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides).")]
        public string ObjectName { get; init; } = "";

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole declaration: optional /// doc comment and attributes, `public class <OBJECT>` (with its extends clause), and the member block. Exactly one of --source / --source-file.")]
        public string? Source { get; init; }

        [CommandOption("--source-file <PATH>")]
        [System.ComponentModel.Description("File holding the same declaration source.")]
        public string? SourceFile { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("After the write, list the object in this Visual Studio project, once.")]
        public string? Project { get; init; }

        [CommandOption("--grounding-token <TOKEN>")]
        [System.ComponentModel.Description("Grounding token from `d365fo prepare change`; the reference/BP gate always blocks on error-severity findings.")]
        public string? GroundingToken { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var (source, failure) = SourceArgument.Read(settings.Source, settings.SourceFile, "The declaration source");
        if (failure is not null) return RenderHelpers.Render(kind, failure);

        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* degrade to bridge-only */ }

        var result = MethodModifyEngine.SetDeclaration(
            new MethodModifyEngine.DeclarationRequest(settings.Kind, settings.ObjectName, source!, settings.Model, settings.GroundingToken),
            repo);
        return RenderHelpers.Render(kind, ProjectItems.RegisterAfterWrite(result, settings.Project, settings.Kind, settings.ObjectName, settings.Model));
    }
}

/// <summary>Remove a method from a class, table or form in a custom model; journaled for `d365fo undo`.</summary>
public sealed class ModifyRemoveMethodCommand : Command<ModifyRemoveMethodCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, or form.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name. It must be in a configured custom model.")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("Method to remove.")]
        public string Method { get; init; } = "";

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("After the write, list the object in this Visual Studio project, once.")]
        public string? Project { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* degrade to bridge-only */ }
        var result = MethodModifyEngine.RemoveMethod(settings.Kind, settings.ObjectName, settings.Method, settings.Model, repo);
        return RenderHelpers.Render(kind, ProjectItems.RegisterAfterWrite(result, settings.Project, settings.Kind, settings.ObjectName, settings.Model));
    }
}

/// <summary>
/// Rename a class in a custom model: its file and name, its own source's references to itself;
/// other objects' references are listed, not changed. Journaled as create + delete.
/// </summary>
public sealed class ModifyRenameCommand : Command<ModifyRenameCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind. Only `class` is supported.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OLD>")]
        [System.ComponentModel.Description("Current class name.")]
        public string OldName { get; init; } = "";

        [CommandArgument(2, "<NEW>")]
        [System.ComponentModel.Description("New class name.")]
        public string NewName { get; init; } = "";

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--project <RNRPROJ>")]
        [System.ComponentModel.Description("After the write, list the object in this Visual Studio project, once.")]
        public string? Project { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (!string.Equals(settings.Kind, "class", StringComparison.OrdinalIgnoreCase))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Only classes can be renamed (got '{settings.Kind}').",
                "A table field: `d365fo modify rename-field`. Other objects: rename in Visual Studio."));
        }
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* degrade to bridge-only */ }
        var result = MethodModifyEngine.RenameClass(settings.OldName, settings.NewName, settings.Model, repo);
        if (result.Ok && !string.IsNullOrWhiteSpace(settings.Project))
        {
            // The old name leaves the project with the old file; the new one takes its place.
            try { RnrProjRegistry.RemoveFromProject(settings.Project!, "AxClass", settings.OldName); }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Xml.XmlException) { /* reported by the add below */ }
            result = ProjectItems.RegisterAfterWrite(result, settings.Project, "class", settings.NewName, settings.Model);
        }
        return RenderHelpers.Render(kind, result);
    }
}

/// <summary>Exactly one of an inline source and a file holding it.</summary>
internal static class SourceArgument
{
    public static (string? Source, ToolResult<object>? Failure) Read(string? inline, string? file, string what)
    {
        var hasInline = !string.IsNullOrWhiteSpace(inline);
        var hasFile = !string.IsNullOrWhiteSpace(file);
        if (hasInline == hasFile)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasInline ? "Pass --source or --source-file, not both." : $"{what} is required: --source <XPP> or --source-file <PATH>."));
        }
        if (hasInline) return (inline, null);
        if (!File.Exists(file)) return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"No such file: {file}"));
        return (File.ReadAllText(file!), null);
    }
}
