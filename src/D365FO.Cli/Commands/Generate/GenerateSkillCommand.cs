using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;

namespace D365FO.Cli.Commands.Generate;

/// <summary>
/// Scaffolds an <c>AxSkill</c>: the element, its <c>SKILL.md</c> and any resources, in one
/// journaled write (see <see cref="SkillScaffolder"/>).
/// </summary>
public sealed class GenerateSkillCommand : Command<GenerateSkillCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Element name (the AOT object, e.g. ContosoRentalSkill). The skill's own name is the `name` in the SKILL.md front matter.")]
        public string Name { get; init; } = "";

        [CommandOption("--instructions-file <PATH>")]
        [System.ComponentModel.Description("The SKILL.md to write: YAML front matter (name, description, optional fno-is-listed and metadata.version) then the Markdown body. Required. Checked the way the platform's skill sync reads it before anything is written.")]
        public string? InstructionsFile { get; init; }

        [CommandOption("--resource <SPEC>")]
        [System.ComponentModel.Description("Repeatable: <relativePath>=<file>. A text file written into the skill folder at relativePath and listed on the element, e.g. references/catalogue.md=./catalogue.md.")]
        public string[] Resources { get; init; } = Array.Empty<string>();

        [CommandOption("--feature-class <CLASS>")]
        [System.ComponentModel.Description("Class implementing IFeature (typically a Flight) that gates the skill: the platform skips it while the feature is off.")]
        public string? FeatureClass { get; init; }

        [CommandOption("--model <NAME>")]
        [System.ComponentModel.Description("Model whose folder holds the skill, for the Instructions path. Defaults to --install-to, or to the model folder --out sits in.")]
        public string? Model { get; init; }

        [CommandOption("--package <NAME>")]
        [System.ComponentModel.Description("Package of --model, for the Instructions path. Defaults to the package folder --out sits in, or to the model name.")]
        public string? Package { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Skill name required."));
        if (string.IsNullOrWhiteSpace(settings.InstructionsFile))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--instructions-file <PATH> required.",
                "A skill without SKILL.md is skipped by the platform. Write the front matter (name, description) and the body to a file and pass it."));

        if (!TryRead(settings.InstructionsFile!, "--instructions-file", out var instructions, out var readFailure))
            return RenderHelpers.Render(kind, readFailure!);

        var resources = new List<SkillScaffolder.Resource>();
        foreach (var raw in settings.Resources)
        {
            var kv = raw.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2 || kv[0].Length == 0 || kv[1].Length == 0)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Invalid --resource '{raw}'. Expected <relativePath>=<file>."));
            if (!TryRead(kv[1], "--resource", out var content, out var resourceFailure))
                return RenderHelpers.Render(kind, resourceFailure!);
            resources.Add(new SkillScaffolder.Resource(kv[0], content!));
        }

        // Refused before anything is written: an element whose SKILL.md the skill sync rejects
        // is a skill that silently never appears on the environment.
        var prepared = SkillScaffolder.Prepare(instructions, resources);
        if (prepared.Error is not null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("SKILL_REFUSED",
                $"Skill {settings.Name} not written. {prepared.Error}",
                "Fix SKILL.md and run the command again."));

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.Skill, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        var (pathPackage, pathModel) = SkillScaffolder.PackageAndModelOf(Path.GetFullPath(outPath!));
        var model = FirstSet(settings.Model, settings.InstallTo, pathModel);
        if (model is null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The Instructions path needs the skill's package and model, and --out is not inside a <package>/<model>/AxSkill/ folder.",
                "Pass --model <Model> (and --package <Package> when it differs), or write with --install-to <Model>."));
        var package = FirstSet(settings.Package,
            string.Equals(pathModel, model, StringComparison.OrdinalIgnoreCase) ? pathPackage : null,
            model)!;

        XDocument doc;
        try
        {
            doc = SkillScaffolder.Skill(settings.Name, SkillScaffolder.InstructionsPath(package, model, settings.Name),
                prepared.Resources.Select(r => r.RelativePath), settings.FeatureClass);
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message));
        }

        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.FeatureClass))
            warnings.Add("No --feature-class: the skill is served in every environment the package reaches, with no switch to turn it off.");

        try
        {
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite, SkillScaffolder.Companions(prepared));
            var front = prepared.Front!;
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxSkill",
                name = settings.Name,
                skillName = front.Name,
                version = front.Version.Length > 0 ? front.Version : null,
                listed = front.Listed.Length > 0 ? front.Listed : null,
                featureClass = settings.FeatureClass,
                instructions = SkillScaffolder.InstructionsPath(package, model, settings.Name),
                resources = prepared.Resources.Select(r => r.RelativePath).ToArray(),
                files = res.Companions,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model,
            }, warnings);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static bool TryRead(string path, string option, out string? text, out ToolResult<object>? failure)
    {
        text = null;
        failure = null;
        try
        {
            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            failure = ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"{option} '{path}' could not be read: {ex.Message}");
            return false;
        }
    }
}
