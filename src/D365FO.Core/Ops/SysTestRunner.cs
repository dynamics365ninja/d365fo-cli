using System.Xml.Linq;

namespace D365FO.Core.Ops;

/// <summary>
/// Finding the SysTest console runner and checking, before it starts, the two things that make it
/// fail on a OneBox.
/// </summary>
/// <remarks>
/// <para>
/// The runner on a current OneBox is <c>PackagesLocalDirectory\bin\SysTestConsole.17.0.exe</c>; the
/// name carries the Visual Studio version, and the folder is not on PATH. A bare
/// <c>SysTestConsole.exe</c> is never found there.
/// </para>
/// <para>
/// Its <c>.config</c> is a template: it redirects <c>System.ValueTuple</c> to 4.0.3.0, whose DLL is
/// only in <c>AosService\webroot\bin</c>, and its <c>DataAccess.*</c> keys name the build database
/// (<c>AxDbRain</c>) with user <c>AOSUser</c> and a <c>$CREDENTIAL_PLACEHOLDER$</c> password. Run as
/// shipped, the runner stops on a FileNotFoundException for the DLL, then on SQL error 18456. Both
/// are reported here with the fix, before a run that would only time out or print a stack trace.
/// The files are not changed: they belong to the platform installation.
/// </para>
/// </remarks>
public static class SysTestRunner
{
    /// <summary>Override for the runner path (env var or settings.json).</summary>
    public const string RunnerEnvVar = "D365FO_SYSTESTCONSOLE_PATH";

    /// <summary>The password value the shipped runner config holds instead of a real one.</summary>
    public const string CredentialPlaceholder = "$CREDENTIAL_PLACEHOLDER$";

    /// <summary>Where the runner was found, and every place that was looked at.</summary>
    public sealed record Resolution(ToolPath Tool, IReadOnlyList<string> Tried);

    /// <summary>
    /// Finds the runner: <c>--runner</c>, then <see cref="RunnerEnvVar"/>, then <c>&lt;packages&gt;\bin</c>
    /// and the OneBox roots (<c>SysTestConsole.exe</c>, else the highest-versioned
    /// <c>SysTestConsole.*.exe</c>), then PATH.
    /// </summary>
    public static Resolution Resolve(string? explicitPath, string? packagesPath) =>
        Resolve(explicitPath, D365FoSettings.Resolve(RunnerEnvVar), packagesPath, BuildTooling.OneBoxPackagesRoots,
            File.Exists, dir => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "SysTestConsole*.exe") : [],
            () => BuildTooling.FindOnPath("SysTestConsole.exe"));

    /// <summary>The testable core of <see cref="Resolve(string?, string?)"/>: no file system, no environment.</summary>
    public static Resolution Resolve(
        string? explicitPath, string? configuredPath, string? packagesPath, IEnumerable<string> oneBoxRoots,
        Func<string, bool> exists, Func<string, IEnumerable<string>> runnersIn, Func<string?> onPath)
    {
        const string name = "SysTestConsole";
        var tried = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath)) return Explicit(explicitPath!, "--runner");
        if (!string.IsNullOrWhiteSpace(configuredPath)) return Explicit(configuredPath!, RunnerEnvVar);

        var roots = new List<(string Root, string Source)>();
        if (!string.IsNullOrWhiteSpace(packagesPath)) roots.Add((packagesPath!, @"packages\bin"));
        roots.AddRange(oneBoxRoots.Select(r => (r, @"OneBox packages\bin")));
        foreach (var (root, source) in roots)
        {
            var bin = Path.Combine(root, "bin");
            if (tried.Contains(bin, StringComparer.OrdinalIgnoreCase)) continue;
            tried.Add(bin);
            var plain = Path.Combine(bin, "SysTestConsole.exe");
            if (exists(plain)) return new Resolution(new ToolPath(name, plain, source), tried);
            var versioned = runnersIn(bin)
                .Select(p => (Path: p, Version: VersionOf(p)))
                .Where(p => p.Version is not null)
                .OrderByDescending(p => p.Version)
                .FirstOrDefault();
            if (versioned.Path is not null) return new Resolution(new ToolPath(name, versioned.Path, source), tried);
        }

        tried.Add("PATH");
        var found = onPath();
        if (found is not null) return new Resolution(new ToolPath(name, found, "PATH"), tried);
        return new Resolution(new ToolPath(name, null, @"packages\bin",
            $"SysTestConsole not found. Tried: {string.Join("; ", tried)}. " +
            $"Pass --runner <path to SysTestConsole*.exe>, set {RunnerEnvVar}, or set D365FO_PACKAGES_PATH to the PackagesLocalDirectory."), tried);

        Resolution Explicit(string path, string source)
        {
            tried.Add(path);
            return exists(path)
                ? new Resolution(new ToolPath(name, path, source), tried)
                : new Resolution(new ToolPath(name, null, source, $"Not found: {path} (from {source})."), tried);
        }
    }

    /// <summary><c>SysTestConsole.17.0.exe</c> → 17.0; <c>SysTestConsole.exe</c> → 0.0; anything else → null.</summary>
    internal static Version? VersionOf(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.Equals(stem, "SysTestConsole", StringComparison.OrdinalIgnoreCase)) return new Version(0, 0);
        const string prefix = "SysTestConsole.";
        if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = stem[prefix.Length..];
        if (!rest.Contains('.')) rest += ".0";
        return Version.TryParse(rest, out var v) ? v : null;
    }

    /// <summary>What <see cref="Check"/> found.</summary>
    /// <param name="Problems">Things that stop the run; each says what to change.</param>
    /// <param name="Warnings">Things that may give a wrong result.</param>
    public sealed record CheckResult(IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

    /// <summary>
    /// Read the runner's <c>.config</c> (and the AOS <paramref name="webConfigPath"/>, when it exists)
    /// for the problems in the remarks above.
    /// </summary>
    public static CheckResult Check(string runnerPath, string? webConfigPath)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var configPath = runnerPath + ".config";
        XDocument? config = null;
        try { if (File.Exists(configPath)) config = XDocument.Load(configPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            warnings.Add($"{configPath} could not be read ({ex.Message}), so it was not checked.");
        }
        if (config is null) return new CheckResult(problems, warnings);

        var runnerDir = Path.GetDirectoryName(runnerPath)!;
        var webBin = webConfigPath is null ? null : Path.Combine(Path.GetDirectoryName(webConfigPath)!, "bin");
        foreach (var assembly in config.Descendants().Where(e => e.Name.LocalName == "assemblyIdentity")
                     .Select(e => (string?)e.Attribute("name")).OfType<string>()
                     .Where(n => n.Equals("System.ValueTuple", StringComparison.OrdinalIgnoreCase)))
        {
            if (File.Exists(Path.Combine(runnerDir, assembly + ".dll"))) continue;
            var source = webBin is not null && File.Exists(Path.Combine(webBin, assembly + ".dll"))
                ? Path.Combine(webBin, assembly + ".dll") : null;
            problems.Add($"The runner's config redirects {assembly} to a version that is not in {runnerDir}, so the runner cannot start. " +
                         (source is not null ? $"Copy {source} to {runnerDir}." : $"Copy {assembly}.dll from AosService\\webroot\\bin to {runnerDir}."));
        }

        string? Setting(XDocument doc, string key) => doc.Descendants().Where(e => e.Name.LocalName == "add")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("key"), key, StringComparison.OrdinalIgnoreCase))
            ?.Attribute("value")?.Value;
        var user = Setting(config, "DataAccess.SqlUser");
        var password = Setting(config, "DataAccess.SqlPwd");
        var database = Setting(config, "DataAccess.Database");
        if (password is not null && password.Contains(CredentialPlaceholder, StringComparison.Ordinal))
            problems.Add($"{configPath} still has the shipped database settings (user '{user}', password {CredentialPlaceholder}), so the runner cannot log in to SQL Server. " +
                         "Set DataAccess.Database and DataAccess.DbServer to the AOS values (AosService\\webroot\\web.config) and DataAccess.SqlUser and DataAccess.SqlPwd to empty, for Windows authentication.");

        var aos = webConfigPath is null ? null : SdlcRunner.ReadAosDatabase(webConfigPath);
        if (aos is not null && database is not null && !string.Equals(database, aos.Database, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"The runner uses database '{database}', the AOS uses '{aos.Database}' ({webConfigPath}). The tests run against the runner's database.");
        return new CheckResult(problems, warnings);
    }

    /// <summary>A hint for a known failure in the runner's output, or null.</summary>
    public static string? HintFor(string output)
    {
        if (output.Contains("Login failed for user", StringComparison.OrdinalIgnoreCase) || output.Contains("18456", StringComparison.Ordinal))
            return "SQL Server refused the runner's login. Check DataAccess.SqlUser, DataAccess.SqlPwd and DataAccess.Database in the runner's .config; empty user and password use Windows authentication.";
        if (output.Contains("System.ValueTuple", StringComparison.OrdinalIgnoreCase))
            return "The runner could not load System.ValueTuple. Copy System.ValueTuple.dll from AosService\\webroot\\bin to the runner's folder.";
        if (output.Contains("Cannot read keys", StringComparison.OrdinalIgnoreCase))
            return "The runner waited for a key press. This runner does not accept /unattended; run it in an interactive console.";
        var unknown = System.Text.RegularExpressions.Regex.Match(output, @"There is no class with the name (\w+)");
        if (unknown.Success)
            return $"There is no class {unknown.Groups[1].Value} in the built assemblies. Check the name and build its model. The runner stops at an unknown class, so no Class.method test ran.";
        if (System.Text.RegularExpressions.Regex.IsMatch(output, @"Invalid option:\s*/?tst", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "This runner cannot run single methods (/tst:). Give whole class names.";
        return null;
    }
}
