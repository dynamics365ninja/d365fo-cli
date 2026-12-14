using Spectre.Console;
using Spectre.Console.Cli;
using D365FO.Core;

namespace D365FO.Cli;

/// <summary>
/// Detects interactive TTY. In non-TTY (piped, CI, agent) mode we default to
/// machine-readable JSON so downstream agents never parse ANSI tables.
/// </summary>
public static class OutputMode
{
    public static bool IsTty =>
        !Console.IsOutputRedirected
        && !Console.IsErrorRedirected
        && !D365FoSettings.ResolveFlag("D365FO_FORCE_JSON");

    public enum Kind { Json, Table, Raw }

    public static Kind Resolve(string? flag)
    {
        if (!string.IsNullOrEmpty(flag))
        {
            return flag.ToLowerInvariant() switch
            {
                "json" => Kind.Json,
                "table" => Kind.Table,
                "raw" => Kind.Raw,
                _ => Kind.Json,
            };
        }
        return IsTty ? Kind.Table : Kind.Json;
    }
}

public abstract class D365OutputSettings : CommandSettings
{
    [CommandOption("-o|--output <FORMAT>")]
    [System.ComponentModel.Description("Output format: json (default when piped), table (default when TTY), raw")]
    public string? Output { get; init; }

    [CommandOption("--raw-text")]
    [System.ComponentModel.Description("Skip sanitization of metadata strings (labels). Default: sanitize.")]
    public bool RawText { get; init; }

    [CommandOption("--resolve-labels")]
    [System.ComponentModel.Description("Resolve @File+Id label tokens inline in the response. Language from D365FO_LABEL_LANGUAGES (default en-us).")]
    public bool ResolveLabels { get; init; }

    public override ValidationResult Validate()
    {
        // Piggy-back on Validate (invoked before Execute) to propagate the
        // --resolve-labels flag to RenderHelpers via AsyncLocal, so commands
        // don't each need to call EnableLabelResolution.
        if (ResolveLabels)
        {
            RenderHelpers.EnableLabelResolution(true);
        }
        return ValidationResult.Success();
    }
}

/// <summary>
/// Output settings of the list commands whose hits carry a <c>sourcePath</c>: adds
/// <c>--relative-paths</c>. Only these accept the option, so no command takes it and ignores it.
/// </summary>
public abstract class D365PathOutputSettings : D365OutputSettings
{
    [CommandOption("--relative-paths")]
    [System.ComponentModel.Description("Each hit's sourcePath relative to its packages root, with the root(s) listed once in data.sourceRoots. D365FO_RELATIVE_PATHS=1 makes it the default.")]
    public bool RelativePaths { get; init; }

    public override ValidationResult Validate()
    {
        // Same AsyncLocal route as --resolve-labels: Validate runs before Execute.
        if (RelativePaths || D365FO.Core.Index.RelativeSourcePaths.EnabledBySetting)
            RenderHelpers.EnableRelativePaths(true);
        return base.Validate();
    }
}
