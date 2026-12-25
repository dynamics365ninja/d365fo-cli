using D365FO.Core;
using D365FO.Core.Labels;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Label;

/// <summary>
/// <c>d365fo labels export --model M --out F</c>: the model's label texts to a CSV (a column per
/// language) or an XLIFF 1.2 file (one source and one target language) for translation.
/// </summary>
public sealed class LabelExportCommand : Command<LabelExportCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("-m|--model <MODEL>")]
        [System.ComponentModel.Description("Model whose label files are exported. Its folder is found under the configured packages roots.")]
        public string? Model { get; init; }

        [CommandOption("--path <DIR>")]
        [System.ComponentModel.Description("The model folder itself (<package>\\<model>), instead of looking it up.")]
        public string? Path { get; init; }

        [CommandOption("--out <FILE>")]
        [System.ComponentModel.Description("The file to write. Required.")]
        public string? Out { get; init; }

        [CommandOption("--format <FORMAT>")]
        [System.ComponentModel.Description("csv or xliff. Default: by the --out extension (.csv, .xlf, .xliff), else csv.")]
        public string? Format { get; init; }

        [CommandOption("--label-file <NAME>")]
        [System.ComponentModel.Description("Only this label file of the model.")]
        public string? LabelFile { get; init; }

        [CommandOption("--lang <LANG>")]
        [System.ComponentModel.Description("CSV: the language columns, comma-separated or repeated. All of the model's languages when omitted.")]
        public string[]? Lang { get; init; }

        [CommandOption("--source-lang <LANG>")]
        [System.ComponentModel.Description("XLIFF: the source language. Default en-US when the model has it, else its first language.")]
        public string? SourceLang { get; init; }

        [CommandOption("--target-lang <LANG>")]
        [System.ComponentModel.Description("XLIFF: the target language. Required for XLIFF.")]
        public string? TargetLang { get; init; }

        [CommandOption("--untranslated-only")]
        [System.ComponentModel.Description("Only keys with no text in the target language (XLIFF) or in one of the language columns (CSV).")]
        public bool UntranslatedOnly { get; init; }

        [CommandOption("--force")]
        [System.ComponentModel.Description("Replace the --out file when it exists.")]
        public bool Force { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Out))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out <FILE> is required."));

        var format = settings.Format is null
            ? LabelTransfer.FormatOfPath(settings.Out!) ?? LabelTransfer.Format.Csv
            : LabelTransfer.ParseFormat(settings.Format);
        if (format is null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown format '{settings.Format}'.", "Use csv or xliff."));
        if (format == LabelTransfer.Format.Xliff && settings.Lang is { Length: > 0 })
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--lang picks CSV columns; XLIFF has one source and one target language.", "Pass --source-lang and --target-lang instead."));
        if (format == LabelTransfer.Format.Csv && (settings.SourceLang is not null || settings.TargetLang is not null))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--source-lang and --target-lang are for XLIFF.", "Pass --format xliff, or use --lang to pick CSV columns."));

        var (name, root, failure) = LabelTransfer.ResolveModel(settings.Model, settings.Path);
        if (failure is not null) return RenderHelpers.Render(kind, failure);

        var languages = settings.Lang?.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        return RenderHelpers.Render(kind, LabelTransfer.Export(root!, name!, settings.Out!, format.Value, settings.LabelFile,
            languages, settings.SourceLang, settings.TargetLang, settings.UntranslatedOnly, settings.Force));
    }
}

/// <summary>
/// <c>d365fo labels import --model M --in F</c>: translated texts from a CSV or XLIFF 1.2 file into
/// the model's existing label files. A text that differs from the current one is a conflict
/// unless <c>--overwrite</c>.
/// </summary>
public sealed class LabelImportCommand : Command<LabelImportCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("-m|--model <MODEL>")]
        [System.ComponentModel.Description("Model whose label files are written. Its folder is found under the configured packages roots.")]
        public string? Model { get; init; }

        [CommandOption("--path <DIR>")]
        [System.ComponentModel.Description("The model folder itself (<package>\\<model>), instead of looking it up.")]
        public string? Path { get; init; }

        [CommandOption("--in <FILE>")]
        [System.ComponentModel.Description("The CSV or XLIFF file to read. Required.")]
        public string? In { get; init; }

        [CommandOption("--format <FORMAT>")]
        [System.ComponentModel.Description("csv or xliff. Default: by the file extension.")]
        public string? Format { get; init; }

        [CommandOption("--label-file <NAME>")]
        [System.ComponentModel.Description("Only rows of this label file.")]
        public string? LabelFile { get; init; }

        [CommandOption("--lang <LANG>")]
        [System.ComponentModel.Description("Only these languages, comma-separated or repeated.")]
        public string[]? Lang { get; init; }

        [CommandOption("--overwrite")]
        [System.ComponentModel.Description("Replace a text that differs from the incoming one. Without it, that key is a conflict and left alone.")]
        public bool Overwrite { get; init; }

        [CommandOption("--dry-run")]
        [System.ComponentModel.Description("Report what would be created, updated and in conflict. Write nothing.")]
        public bool DryRun { get; init; }

        [CommandOption("-l|--limit <N>")]
        [System.ComponentModel.Description("Entries listed per outcome (default 50). The counts are always complete.")]
        public int Limit { get; init; } = 50;
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.In))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--in <FILE> is required."));

        LabelTransfer.Format? format = null;
        if (settings.Format is not null)
        {
            format = LabelTransfer.ParseFormat(settings.Format);
            if (format is null)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown format '{settings.Format}'.", "Use csv or xliff."));
        }

        var (name, root, failure) = LabelTransfer.ResolveModel(settings.Model, settings.Path);
        if (failure is not null) return RenderHelpers.Render(kind, failure);

        var languages = settings.Lang?.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        return RenderHelpers.Render(kind, LabelTransfer.Import(root!, name!, settings.In!, format, settings.LabelFile,
            languages, settings.Overwrite, settings.DryRun, settings.Limit));
    }
}
