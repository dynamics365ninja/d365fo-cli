using System.Text.Json;
using System.Text.RegularExpressions;
using D365FO.Core.Index;

namespace D365FO.Core.Platform;

/// <summary>
/// One XPP config file of a unified developer environment (UDE):
/// <c>%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig\&lt;environment&gt;___&lt;version&gt;.json</c>.
/// </summary>
/// <param name="Name">File name without <c>.json</c>, e.g. <c>contoso-dev___10.0.2345.67</c>.</param>
/// <param name="Environment">The part before <c>___</c>.</param>
/// <param name="Version">The platform version the file name carries.</param>
/// <param name="Path">Full path of the file.</param>
public sealed record XppConfigFile(string Name, string Environment, Version Version, string Path);

/// <summary>The fields of an XPP config this CLI binds a profile to.</summary>
/// <param name="File">Which file they were read from.</param>
/// <param name="FrameworkDirectory">The platform's <c>PackagesLocalDirectory</c> (standard models and <c>bin</c>).</param>
/// <param name="ModelStoreFolder">Where the custom models live (the folder Visual Studio and git see), or null.</param>
/// <param name="XrefServer">Cross-reference database server, or null.</param>
/// <param name="XrefDatabase">Cross-reference database name, or null.</param>
public sealed record XppConfig(
    XppConfigFile File,
    string FrameworkDirectory,
    string? ModelStoreFolder,
    string? XrefServer,
    string? XrefDatabase)
{
    /// <summary>The metadata and compiler binaries of the platform.</summary>
    public string BinPath => System.IO.Path.Combine(FrameworkDirectory, "bin");

    /// <summary>
    /// Integrated-security connection string for the config's cross-reference database, or null when
    /// the config names no server or database.
    /// </summary>
    public string? XrefConnectionString =>
        string.IsNullOrWhiteSpace(XrefServer) || string.IsNullOrWhiteSpace(XrefDatabase)
            ? null
            : $"Server={XrefServer};Database={XrefDatabase};Integrated Security=true;TrustServerCertificate=true";
}

/// <summary>Where a profile stands against the XPP configs on disk.</summary>
/// <param name="Directory">The XPP config folder looked in.</param>
/// <param name="DirectoryExists">Whether it exists. A machine without one is not a UDE.</param>
/// <param name="Configs">Every config found, newest first.</param>
/// <param name="Environments">The environments they belong to.</param>
/// <param name="Environment">The profile's environment, or null when that cannot be told.</param>
/// <param name="Newest">The newest config of <paramref name="Environment"/>, or null.</param>
/// <param name="ProfileVersion">The platform the profile points at, or null when nothing says.</param>
/// <param name="ProfileVersionSource">Where <paramref name="ProfileVersion"/> came from: the packages path or the stamp.</param>
/// <param name="StampConfig">The config the last bind wrote from, or null.</param>
public sealed record PlatformStatus(
    string Directory,
    bool DirectoryExists,
    IReadOnlyList<XppConfigFile> Configs,
    IReadOnlyList<string> Environments,
    string? Environment,
    XppConfigFile? Newest,
    Version? ProfileVersion,
    string? ProfileVersionSource,
    string? StampConfig)
{
    /// <summary>The environment has a config newer than the platform the profile points at.</summary>
    public bool NewerExists => Newest is not null && ProfileVersion is not null && Newest.Version > ProfileVersion;

    /// <summary>
    /// The doctor line: severity (<c>ok</c> or <c>warn</c>) and detail, or null when the machine has no XPP
    /// config at all, so the check does not apply.
    /// </summary>
    public (bool Warn, string Detail)? DoctorLine()
    {
        if (Configs.Count == 0) return null;
        if (Newest is null)
            return (false, $"{Configs.Count} XPP config(s) of {Environments.Count} environments in {Directory}. "
                + "Nothing in the profile says which is its own, so no version was compared. "
                + "`d365fo platform bind --xpp-config <name>` binds it to one.");
        if (ProfileVersion is null)
            return (false, $"The profile names no platform version (D365FO_PACKAGES_PATH has no version folder and there is no "
                + $"{UdePlatform.StampVersionKey}), so it was not compared with the newest config {Newest.Name}. "
                + "`d365fo platform bind` binds it.");
        if (NewerExists)
            return (true, $"profile on {ProfileVersion}, newer config {Newest.Version} exists ({Newest.Name}). "
                + "Run `d365fo platform bind`, then `d365fo index refresh --force --prune`.");
        return (false, $"profile on {ProfileVersion} (from {ProfileVersionSource}). Newest config: {Newest.Name}.");
    }
}

/// <param name="Key">Profile key.</param>
/// <param name="Before">Its value before the bind, or null when unset.</param>
/// <param name="After">The value the bind writes.</param>
public sealed record BindChange(string Key, string? Before, string After);

/// <param name="Changes">Keys whose value changes. Empty when the profile is already bound to the config.</param>
/// <param name="Notes">Keys left alone on purpose, and why.</param>
public sealed record BindPlan(IReadOnlyList<BindChange> Changes, IReadOnlyList<string> Notes)
{
    /// <summary>The values to merge into the profile.</summary>
    public IReadOnlyDictionary<string, string> Values =>
        Changes.ToDictionary(c => c.Key, c => c.After, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Binds a profile to the platform version a UDE runs. On a UDE the platform changes about every two
/// weeks: a new <c>PackagesLocalDirectory</c> under a version folder, a new cross-reference database and
/// a new XPP config that names both. This reads the XPP configs (never writes them) and works out what
/// the profile needs, so the paths do not have to be rewritten by a script after each update.
/// </summary>
/// <remarks>
/// Downloading a platform (<c>pac tool xpp install</c>) and creating its cross-reference database stay
/// outside this tool. It only points a profile at what is already on disk.
/// </remarks>
public static class UdePlatform
{
    /// <summary>Setting that moves the XPP config folder (tests, or a non-default SDK root).</summary>
    public const string XppConfigDirKey = "D365FO_XPP_CONFIG_DIR";

    /// <summary>Profile stamp: the platform version <c>platform bind</c> last wrote.</summary>
    public const string StampVersionKey = "D365FO_PLATFORM_VERSION";

    /// <summary>Profile stamp: the XPP config <c>platform bind</c> last wrote from.</summary>
    public const string StampConfigKey = "D365FO_PLATFORM_XPP_CONFIG";

    /// <summary>The keys a bind may write, in the order a diff lists them.</summary>
    public static readonly string[] BoundKeys =
    {
        "D365FO_PACKAGES_PATH",
        "D365FO_BIN_PATH",
        "D365FO_CUSTOM_PACKAGES_PATH",
        "D365FO_WORKSPACE_PATH",
        "D365FO_XREF_CONNECTIONSTRING",
        StampVersionKey,
        StampConfigKey,
    };

    private static readonly Regex FileNameRegex =
        new(@"^(?<env>.+?)___(?<ver>\d+(?:\.\d+){1,3})$", RegexOptions.CultureInvariant);

    // ...\Dynamics365\10.0.2345.67\PackagesLocalDirectory\... — the layout the UDE tooling installs.
    private static readonly Regex VersionInPathRegex =
        new(@"[\\/](?<ver>\d+\.\d+\.\d+\.\d+)[\\/]PackagesLocalDirectory(?:[\\/]|$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// The XPP config folder: <see cref="XppConfigDirKey"/> when set, otherwise
    /// <c>%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig</c>.
    /// </summary>
    public static string ResolveXppConfigDirectory()
        => D365FoSettings.Resolve(XppConfigDirKey)
           ?? System.IO.Path.Combine(
               System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
               "Microsoft", "Dynamics365", "XPPConfig");

    /// <summary>XPP config files in <paramref name="directory"/>, newest version first. Empty when the folder is missing.</summary>
    public static IReadOnlyList<XppConfigFile> ListConfigs(string directory)
    {
        if (!Directory.Exists(directory)) return Array.Empty<XppConfigFile>();
        var list = new List<XppConfigFile>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            var m = FileNameRegex.Match(name);
            if (!m.Success || !Version.TryParse(m.Groups["ver"].Value, out var version)) continue;
            list.Add(new XppConfigFile(name, m.Groups["env"].Value, version, path));
        }
        return list
            .OrderByDescending(f => f.Version)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The environment part of a config name (<c>env___1.2.3.4</c>), or null when it has none.</summary>
    public static string? EnvironmentOf(string? configName)
    {
        if (string.IsNullOrWhiteSpace(configName)) return null;
        var m = FileNameRegex.Match(configName.Trim());
        return m.Success ? m.Groups["env"].Value : null;
    }

    /// <summary>
    /// Read the fields a bind needs. False, with <paramref name="error"/> saying why, when the file cannot
    /// be read or names no <c>FrameworkDirectory</c>.
    /// </summary>
    public static bool TryRead(XppConfigFile file, out XppConfig? config, out string? error)
    {
        config = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file.Path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = $"{file.Path} is not a JSON object.";
                return false;
            }
            string? Str(string name)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                        return p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString())
                            ? p.Value.GetString()!.Trim()
                            : null;
                return null;
            }

            var framework = Str("FrameworkDirectory");
            if (framework is null)
            {
                error = $"{file.Path} has no FrameworkDirectory, so it names no PackagesLocalDirectory.";
                return false;
            }
            config = new XppConfig(file, framework, Str("ModelStoreFolder"),
                Str("CrossReferencesDbServerName"), Str("CrossReferencesDatabaseName"));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = $"{file.Path} cannot be read: {ex.Message}";
            return false;
        }
    }

    /// <summary>The platform version in a <c>...\&lt;version&gt;\PackagesLocalDirectory</c> path, or null.</summary>
    public static Version? VersionFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var m = VersionInPathRegex.Match(path);
        return m.Success && Version.TryParse(m.Groups["ver"].Value, out var v) ? v : null;
    }

    /// <summary>The stamp <c>platform bind</c> wrote, read from the resolved settings, or null.</summary>
    public static Version? StampVersion()
        => Version.TryParse(D365FoSettings.Resolve(StampVersionKey), out var v) ? v : null;

    /// <summary>
    /// The platform the standard models of the index were read from: the version folder most of their
    /// source paths sit under. Null when the index has no standard model, or their paths carry no
    /// version (a cloud-hosted VM's <c>K:\AosService\PackagesLocalDirectory</c>).
    /// </summary>
    public static Version? IndexPlatform(MetadataRepository repo)
        => repo.GetModelLocations()
            .Where(l => !l.IsCustom)
            .Select(l => VersionFromPath(l.SamplePath))
            .Where(v => v is not null)
            .GroupBy(v => v!)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

    /// <summary>
    /// The warning <c>index refresh</c> gives when the index was read from another platform than the
    /// profile is bound to, or null. A refresh does not rebuild by itself: a full read of the standard
    /// models takes many minutes, and the caller should choose when.
    /// </summary>
    /// <param name="indexPlatform">From <see cref="IndexPlatform"/>.</param>
    /// <param name="boundPlatform">The version in the packages path being read, or the profile stamp when the path carries none.</param>
    /// <param name="forced">The run is <c>--force</c>.</param>
    /// <param name="prune">The run is <c>--prune</c>.</param>
    public static string? RefreshWarning(Version? indexPlatform, Version? boundPlatform, bool forced, bool prune)
    {
        if (indexPlatform is null || boundPlatform is null || indexPlatform == boundPlatform) return null;
        if (forced && prune) return null;
        return $"platform-changed: the standard models in the index were read from platform {indexPlatform}, "
            + $"and this refresh reads platform {boundPlatform}. A refresh skips a model whose files look unchanged, "
            + "so its rows keep pointing at the old platform, and models the new platform dropped stay. "
            + "Run `d365fo index refresh --force --prune` to read every model again and remove the departed ones.";
    }

    /// <summary>
    /// What binding <paramref name="current"/> (the profile's own key/values) to <paramref name="config"/>
    /// changes. Every key not in <see cref="BoundKeys"/> is kept as it is.
    /// </summary>
    /// <remarks>
    /// The custom packages path may hold several roots. The model store is added in front when it is
    /// missing, and the other roots stay. The workspace path is set only when it is unset, so a
    /// workspace the user chose is kept.
    /// </remarks>
    public static BindPlan PlanBind(XppConfig config, IReadOnlyDictionary<string, string> current)
    {
        string? Get(string key) => current.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        var changes = new List<BindChange>();
        var notes = new List<string>();
        void Set(string key, string value)
        {
            var before = Get(key);
            if (!string.Equals(before, value, StringComparison.Ordinal)) changes.Add(new BindChange(key, before, value));
        }

        Set("D365FO_PACKAGES_PATH", config.FrameworkDirectory);
        Set("D365FO_BIN_PATH", config.BinPath);

        if (config.ModelStoreFolder is { } store)
        {
            var roots = (Get("D365FO_CUSTOM_PACKAGES_PATH") ?? "")
                .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!roots.Any(r => SamePath(r, store)))
            {
                roots.Insert(0, store);
                Set("D365FO_CUSTOM_PACKAGES_PATH", string.Join(";", roots));
            }

            var workspace = Get("D365FO_WORKSPACE_PATH");
            if (workspace is null)
                Set("D365FO_WORKSPACE_PATH", store);
            else if (!SamePath(workspace, store))
                notes.Add($"D365FO_WORKSPACE_PATH kept ({workspace}). It is not the config's ModelStoreFolder ({store}), "
                    + "so it was chosen on purpose. Change it with `d365fo init` or by editing the profile.");
        }
        else
        {
            notes.Add("The config names no ModelStoreFolder, so D365FO_CUSTOM_PACKAGES_PATH and D365FO_WORKSPACE_PATH are kept.");
        }

        if (config.XrefConnectionString is { } cs)
            Set("D365FO_XREF_CONNECTIONSTRING", cs);
        else
            notes.Add("The config names no cross-reference database (CrossReferencesDbServerName, CrossReferencesDatabaseName), "
                + "so D365FO_XREF_CONNECTIONSTRING is kept.");

        Set(StampVersionKey, config.File.Version.ToString());
        Set(StampConfigKey, config.File.Name);
        return new BindPlan(changes, notes);
    }

    /// <summary>
    /// Where the profile stands against the XPP configs on disk.
    /// </summary>
    /// <param name="directory">The XPP config folder.</param>
    /// <param name="packagesPath">The resolved <c>D365FO_PACKAGES_PATH</c>.</param>
    /// <param name="stampVersion">The resolved <see cref="StampVersionKey"/>.</param>
    /// <param name="stampConfig">The resolved <see cref="StampConfigKey"/>.</param>
    public static PlatformStatus Status(string directory, string? packagesPath, string? stampVersion, string? stampConfig)
    {
        var configs = ListConfigs(directory);
        var environments = configs.Select(c => c.Environment).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Which UDE the profile belongs to: the stamp, else the config whose platform the packages path
        // points at, else the only environment there is.
        var pathVersion = VersionFromPath(packagesPath);
        var environment = EnvironmentOf(stampConfig);
        if (environment is null && pathVersion is not null)
        {
            var sameVersion = configs.Where(c => c.Version == pathVersion).Select(c => c.Environment)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (sameVersion.Count == 1) environment = sameVersion[0];
        }
        if (environment is null && environments.Count == 1) environment = environments[0];

        var newest = environment is null
            ? null
            : configs.FirstOrDefault(c => string.Equals(c.Environment, environment, StringComparison.OrdinalIgnoreCase));

        Version? profileVersion = pathVersion;
        string? profileVersionSource = pathVersion is null ? null : "D365FO_PACKAGES_PATH";
        if (profileVersion is null && Version.TryParse(stampVersion, out var stamped))
        {
            profileVersion = stamped;
            profileVersionSource = StampVersionKey;
        }

        return new PlatformStatus(directory, Directory.Exists(directory), configs, environments, environment,
            newest, profileVersion, profileVersionSource, stampConfig);
    }

    /// <summary>
    /// The config a bind uses: the one named, or the newest of the profile's environment. Fails when
    /// none matches, or when several environments are there and nothing says which.
    /// </summary>
    public static ToolResult<XppConfig> Select(PlatformStatus status, string? requested)
    {
        if (status.Configs.Count == 0)
            return ToolResult<XppConfig>.Fail(D365FoErrorCodes.XppConfigNotFound,
                $"No XPP config (<environment>___<version>.json) in {status.Directory}.",
                $"This is not a unified developer environment, or its platform is not downloaded yet. "
                + $"Set {XppConfigDirKey} when the configs live elsewhere.");

        XppConfigFile? file;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var name = requested.Trim();
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
            name = System.IO.Path.GetFileName(name);
            file = status.Configs.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (file is null)
                return ToolResult<XppConfig>.Fail(D365FoErrorCodes.XppConfigNotFound,
                    $"No XPP config '{name}' in {status.Directory}.",
                    "Configs there: " + string.Join(", ", status.Configs.Select(c => c.Name)) + ".");
        }
        else if (status.Newest is null)
        {
            return ToolResult<XppConfig>.Fail(D365FoErrorCodes.XppConfigAmbiguous,
                $"{status.Directory} holds configs of {status.Environments.Count} environments "
                + $"({string.Join(", ", status.Environments)}), and the profile names none of them.",
                "Pass --xpp-config <name>. Configs there: " + string.Join(", ", status.Configs.Select(c => c.Name)) + ".");
        }
        else
        {
            file = status.Newest;
        }

        if (!TryRead(file, out var config, out var error))
            return ToolResult<XppConfig>.Fail(D365FoErrorCodes.XppConfigUnreadable, error!,
                "Nothing was written. Fix or regenerate the config (Visual Studio writes it when it connects to the environment), "
                + "or name another one with --xpp-config.");
        return ToolResult<XppConfig>.Success(config!);
    }

    /// <summary>
    /// A connection string with any password replaced by <c>***</c>. A bound one uses integrated
    /// security and has none, but the value it replaces may.
    /// </summary>
    public static string? RedactSecrets(string? value)
        => value is null
            ? null
            : Regex.Replace(value, @"(?i)\b(password|pwd)\s*=\s*[^;]*", "$1=***", RegexOptions.CultureInvariant);

    private static bool SamePath(string a, string b)
        => string.Equals(
            a.Trim().TrimEnd('\\', '/'),
            b.Trim().TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
}
