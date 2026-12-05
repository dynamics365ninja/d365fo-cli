using System.ComponentModel;
using D365FO.Core;
using D365FO.Core.Platform;
using Spectre.Console;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

/// <summary>Shared plumbing of <c>platform status</c> and <c>platform bind</c>.</summary>
internal static class PlatformCommandSupport
{
    internal static PlatformStatus CurrentStatus()
        => UdePlatform.Status(
            UdePlatform.ResolveXppConfigDirectory(),
            D365FoSettings.Resolve("D365FO_PACKAGES_PATH"),
            D365FoSettings.Resolve(UdePlatform.StampVersionKey),
            D365FoSettings.Resolve(UdePlatform.StampConfigKey));

    /// <summary>
    /// Keys a bind writes that a process environment variable overrides, so the profile change would not
    /// take effect in this shell.
    /// </summary>
    internal static string[] ShadowedByEnvironment()
        => UdePlatform.BoundKeys
            .Where(k => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k)))
            .ToArray();

    internal static string ShadowWarning(string[] keys)
        => $"Process environment variables override the profile for: {string.Join(", ", keys)}. "
           + "Commands in this shell keep using them. Remove them (for example the d365fo-cli block in your shell profile) to let the profile apply.";

    internal static object Describe(XppConfigFile f) => new
    {
        name = f.Name,
        environment = f.Environment,
        version = f.Version.ToString(),
        path = f.Path,
    };
}

/// <summary>
/// <c>d365fo platform status</c>: the newest XPP config of the UDE against what the active profile
/// points at. Reads only.
/// </summary>
public sealed class PlatformStatusCommand : Command<PlatformStatusCommand.Settings>
{
    public sealed class Settings : D365OutputSettings { }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var status = PlatformCommandSupport.CurrentStatus();
        var warnings = new List<string>();

        XppConfig? newest = null;
        string? newestError = null;
        if (status.Newest is { } file && !UdePlatform.TryRead(file, out newest, out newestError))
            warnings.Add($"xpp-config-unreadable: {newestError}");

        if (!status.DirectoryExists)
            warnings.Add($"no-xpp-config-folder: {status.Directory} does not exist, so nothing was compared. "
                + $"This is not a unified developer environment, or {UdePlatform.XppConfigDirKey} points elsewhere.");
        else if (status.Configs.Count == 0)
            warnings.Add($"no-xpp-config: {status.Directory} holds no <environment>___<version>.json, so nothing was compared.");
        else if (status.DoctorLine() is { } line && (line.Warn || status.Newest is null || status.ProfileVersion is null))
            warnings.Add((line.Warn ? "platform-behind: " : "platform-not-compared: ") + line.Detail);

        var shadowed = PlatformCommandSupport.ShadowedByEnvironment();
        if (shadowed.Length > 0) warnings.Add(PlatformCommandSupport.ShadowWarning(shadowed));

        var xrefCs = D365FoSettings.Resolve("D365FO_XREF_CONNECTIONSTRING");
        var payload = ToolResult<object>.Success(new
        {
            xppConfigDirectory = status.Directory,
            environment = status.Environment,
            environments = status.Environments.Count > 1 ? status.Environments : null,
            configs = status.Configs.Select(PlatformCommandSupport.Describe).ToArray(),
            newest = status.Newest is null ? null : new
            {
                name = status.Newest.Name,
                version = status.Newest.Version.ToString(),
                packagesPath = newest?.FrameworkDirectory,
                modelStoreFolder = newest?.ModelStoreFolder,
                xrefServer = newest?.XrefServer,
                xrefDatabase = newest?.XrefDatabase,
            },
            profile = new
            {
                name = D365FoProfiles.GetActive()?.Name,
                version = status.ProfileVersion?.ToString(),
                versionSource = status.ProfileVersionSource,
                boundConfig = status.StampConfig,
                packagesPath = D365FoSettings.Resolve("D365FO_PACKAGES_PATH"),
                xrefDatabase = XrefDatabaseOf(xrefCs),
            },
            newerConfigExists = status.NewerExists,
            next = status.NewerExists
                ? "d365fo platform bind --dry-run, then d365fo platform bind, then d365fo index refresh --force --prune"
                : null,
        }, warnings.Count > 0 ? warnings : null);

        return RenderHelpers.Render(kind, payload, _ =>
        {
            AnsiConsole.MarkupLine($"XPP configs: [bold]{status.Configs.Count}[/] in {RenderHelpers.Escape(status.Directory)}");
            if (status.Newest is not null)
                AnsiConsole.MarkupLine($"Newest: [bold]{RenderHelpers.Escape(status.Newest.Name)}[/]"
                    + (newest?.XrefDatabase is { } db ? $" [grey](XRef {RenderHelpers.Escape(db)})[/]" : ""));
            AnsiConsole.MarkupLine(status.ProfileVersion is null
                ? "Profile: [grey]no platform version[/]"
                : $"Profile: [bold]{status.ProfileVersion}[/] [grey](from {RenderHelpers.Escape(status.ProfileVersionSource ?? "-")})[/]");
            ConfigCommandSupport.RenderWarnings(payload.Warnings);
        });
    }

    internal static string? XrefDatabaseOf(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2
                && (kv[0].Trim().Equals("Database", StringComparison.OrdinalIgnoreCase)
                    || kv[0].Trim().Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase)))
                return kv[1].Trim();
        }
        return null;
    }
}

/// <summary>
/// <c>d365fo platform bind</c>: point the active profile at an XPP config (the newest of its UDE by
/// default) and stamp the platform version. Writes only the profile file.
/// </summary>
public sealed class PlatformBindCommand : Command<PlatformBindCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("--xpp-config <NAME>")]
        [Description("XPP config to bind to, by file name without .json (e.g. contoso-dev___10.0.2345.67). Default: the newest config of the profile's environment.")]
        public string? XppConfig { get; init; }

        [CommandOption("--dry-run")]
        [Description("Show what would change and write nothing.")]
        public bool DryRun { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var active = D365FoProfiles.GetActive();
        if (active is null)
            return ConfigCommandSupport.Fail(kind, new ToolError(D365FoErrorCodes.ProfileRequired,
                "No profile is selected. `platform bind` writes only into a named profile, never into the global settings.json.",
                D365FoProfiles.ExistingProfilesHint(
                    "Select one with the global `--profile <name>` or D365FO_PROFILE, or create one with `d365fo init --profile <name>`.")));
        if (D365FoProfiles.CheckActive() is { } profileError)
            return ConfigCommandSupport.Fail(kind, profileError);
        if (D365FoSettings.CheckConfigFiles() is { } configError)
            return ConfigCommandSupport.Fail(kind, configError);

        // The profile's own values decide the plan, not the resolved ones: an env var that shadows a key
        // must not be copied into the file as if the profile held it.
        var current = D365FoProfiles.Load(active.Name);
        var status = UdePlatform.Status(
            UdePlatform.ResolveXppConfigDirectory(),
            current.TryGetValue("D365FO_PACKAGES_PATH", out var pp) ? pp : null,
            current.TryGetValue(UdePlatform.StampVersionKey, out var sv) ? sv : null,
            current.TryGetValue(UdePlatform.StampConfigKey, out var sc) ? sc : null);

        var selected = UdePlatform.Select(status, settings.XppConfig);
        if (!selected.Ok)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(selected.Error!.Code, selected.Error.Message, selected.Error.Hint));
        var config = selected.Data!;

        var plan = UdePlatform.PlanBind(config, current);
        var warnings = new List<string>();
        if (!Directory.Exists(config.FrameworkDirectory))
        {
            // Bound to a folder that is not there, every command that reads packages would fail.
            if (!settings.DryRun)
                return ConfigCommandSupport.Fail(kind, new ToolError(D365FoErrorCodes.PackagesPathNotFound,
                    $"{config.File.Name} names {config.FrameworkDirectory}, which does not exist. Nothing was written.",
                    "The platform of that config is not on this machine (yet). Download it first, or name another config with --xpp-config."));
            warnings.Add($"packages-path-missing: {config.FrameworkDirectory} does not exist. A bind without --dry-run refuses this config.");
        }
        var shadowed = PlatformCommandSupport.ShadowedByEnvironment();
        if (shadowed.Length > 0) warnings.Add(PlatformCommandSupport.ShadowWarning(shadowed));

        var write = plan.Changes.Count > 0 && !settings.DryRun;
        string? writtenTo = null;
        if (write)
        {
            try
            {
                writtenTo = D365FoProfiles.Save(active.Name, plan.Values);
            }
            catch (ConfigUnreadableException ex)
            {
                return ConfigCommandSupport.Fail(kind, new ToolError(D365FoErrorCodes.ConfigUnreadable, ex.Message, ConfigUnreadableException.Hint));
            }
        }

        var platformChanged = plan.Changes.Any(c => c.Key == UdePlatform.StampVersionKey || c.Key == "D365FO_PACKAGES_PATH");
        var changes = plan.Changes.Select(c => new
        {
            key = c.Key,
            before = UdePlatform.RedactSecrets(c.Before),
            after = UdePlatform.RedactSecrets(c.After),
        }).ToArray();

        var payload = ToolResult<object>.Success(new
        {
            profile = active.Name,
            profilePath = active.FilePath,
            xppConfig = PlatformCommandSupport.Describe(config.File),
            dryRun = settings.DryRun,
            written = write,
            writtenTo,
            alreadyBound = plan.Changes.Count == 0,
            changes,
            kept = plan.Notes.Count > 0 ? plan.Notes : null,
            next = platformChanged
                ? (settings.DryRun ? "d365fo platform bind, then " : "") + "d365fo index refresh --force --prune"
                : null,
            notDone = "Downloading a platform and creating its cross-reference database are not part of this command. "
                + "Use `d365fo build --model <Model> --xref` to fill an empty cross-reference database for a custom model.",
        }, warnings.Count > 0 ? warnings : null);

        return RenderHelpers.Render(kind, payload, _ =>
        {
            AnsiConsole.MarkupLine($"Profile [bold]{RenderHelpers.Escape(active.Name)}[/] -> [bold]{RenderHelpers.Escape(config.File.Name)}[/]");
            if (changes.Length == 0)
                AnsiConsole.MarkupLine("[green]Already bound.[/] Nothing to change.");
            foreach (var c in changes)
            {
                AnsiConsole.MarkupLine($"  {RenderHelpers.Escape(c.key)}");
                AnsiConsole.MarkupLine($"    [red]- {RenderHelpers.Escape(c.before ?? "(unset)")}[/]");
                AnsiConsole.MarkupLine($"    [green]+ {RenderHelpers.Escape(c.after ?? "")}[/]");
            }
            foreach (var n in plan.Notes) AnsiConsole.MarkupLine($"[grey]{RenderHelpers.Escape(n)}[/]");
            if (settings.DryRun && changes.Length > 0) AnsiConsole.MarkupLine("[yellow]Dry run: nothing written.[/]");
            else if (write) AnsiConsole.MarkupLine($"[green]Written[/] to {RenderHelpers.Escape(writtenTo!)}");
            if (platformChanged)
                AnsiConsole.MarkupLine("Next: [bold]d365fo index refresh --force --prune[/] (reads every model again, removes departed ones).");
            ConfigCommandSupport.RenderWarnings(payload.Warnings);
        });
    }
}
