using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Journal;

/// <summary>
/// <c>d365fo move &lt;KIND&gt; &lt;NAME&gt; --to-model &lt;M&gt;</c>: move an object's file to another custom
/// model, optionally renaming a class on the way, with <c>tf rename</c> or <c>git mv</c> so the
/// file's history follows it.
/// </summary>
public sealed class MoveObjectCommand : Command<MoveObjectCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, form, edt, enum, …")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        [System.ComponentModel.Description("Object name.")]
        public string Name { get; init; } = "";

        [CommandOption("--to-model <MODEL>")]
        [System.ComponentModel.Description("Custom model to move the object to. Required.")]
        public string? ToModel { get; init; }

        [CommandOption("--from-model <MODEL>")]
        [System.ComponentModel.Description("Custom model the object is in. Found from the files when omitted.")]
        public string? FromModel { get; init; }

        [CommandOption("--rename <NEW>")]
        [System.ComponentModel.Description("Classes only: the new name. The <Name>, the declaration and self-references in the class source are changed.")]
        public string? Rename { get; init; }

        [CommandOption("--vcs <TOOL>")]
        [System.ComponentModel.Description("auto (default): git mv when git tracks the file, else tf rename when the folder is mapped in TFVC, else a plain move. Or tf, git, none.")]
        public string Vcs { get; init; } = "auto";

        [CommandOption("--dry-run")]
        [System.ComponentModel.Description("Report what would be moved, and change nothing.")]
        public bool DryRun { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.ToModel))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--to-model is required."));
        var cfg = D365FoSettings.FromEnvironment();
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* the setting decides then */ }
        var matcher = new ModelMatcher(cfg.CustomModels);
        bool IsCustom(string model)
        {
            try
            {
                var known = repo?.ListModels().FirstOrDefault(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
                if (known is not null) return known.IsCustom;
            }
            catch { /* the setting decides */ }
            return matcher.IsMatch(model);
        }
        var result = ObjectMover.Move(
            new ObjectMover.Request(settings.Kind, settings.Name.Trim(), settings.ToModel.Trim(), settings.FromModel?.Trim(), settings.Rename,
                settings.Vcs, settings.DryRun),
            cfg.ModelRoots.ToList(), IsCustom, repo);
        return RenderHelpers.Render(kind, result);
    }
}
