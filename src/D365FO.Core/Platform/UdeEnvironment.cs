using System.Net;
using System.Text.RegularExpressions;

namespace D365FO.Core.Platform;

/// <summary>The environment the Power Platform CLI (<c>pac</c>) is connected to, from <c>pac env who</c>.</summary>
/// <param name="User">The signed-in user.</param>
/// <param name="FriendlyName">The environment's display name.</param>
/// <param name="UniqueName">The organization's unique name.</param>
/// <param name="Url">The Dataverse organization URL.</param>
/// <param name="EnvironmentId">The Power Platform environment id.</param>
/// <param name="OrganizationId">The Dataverse organization id.</param>
public sealed record PacConnection(
    string? User, string? FriendlyName, string? UniqueName, string? Url, string? EnvironmentId, string? OrganizationId)
{
    /// <summary>The host of <see cref="Url"/>, or null.</summary>
    public string? Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : null;
}

/// <summary>
/// The parts of a unified developer environment (UDE) the CLI can see from the developer machine:
/// which environment <c>pac</c> deploys to, whether that is the one the XPP config was written
/// for, and whether its endpoint answers.
/// </summary>
public static class UdeEnvironment
{
    /// <summary>Setting or environment variable naming the <c>pac</c> executable.</summary>
    public const string PacPathKey = "D365FO_PAC_PATH";

    /// <summary>How long <c>pac env who</c> may take.</summary>
    public static readonly TimeSpan WhoTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The <c>pac</c> to run: the option, then <see cref="PacPathKey"/>, then <c>pac</c> on PATH.</summary>
    public static string ResolvePac(string? option) =>
        !string.IsNullOrWhiteSpace(option) ? option!
        : D365FoSettings.Resolve(PacPathKey) is { Length: > 0 } configured ? configured
        : (OperatingSystem.IsWindows() ? FindOnPath(System.Environment.GetEnvironmentVariable("PATH")) : null) ?? "pac";

    /// <summary>
    /// The <c>pac</c> a Windows shell would run. Starting a process by the bare name finds only
    /// <c>pac.exe</c>, and an install can put a <c>pac.cmd</c> on PATH instead.
    /// </summary>
    internal static string? FindOnPath(string? path) => (path ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .SelectMany(dir => new[] { "pac.exe", "pac.cmd" }.Select(name => Path.Combine(dir.Trim('"'), name)))
        .FirstOrDefault(File.Exists);

    private static readonly Regex Field = new(@"^\s*(?<k>[A-Za-z][A-Za-z ]*?)\s*:\s*(?<v>\S.*?)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex ConnectedAs = new(@"^\s*Connected as\s+(?<v>\S+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Read the output of <c>pac env who</c>: <c>Connected as …</c> and then <c>Name: value</c>
    /// lines. Null when it names no environment.
    /// </summary>
    public static PacConnection? ParseWho(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? user = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (ConnectedAs.Match(line) is { Success: true } c) { user ??= c.Groups["v"].Value; continue; }
            if (Field.Match(line) is { Success: true } m)
                fields.TryAdd(m.Groups["k"].Value.Replace(" ", ""), m.Groups["v"].Value);
        }

        string? Get(params string[] names) =>
            names.Select(n => fields.TryGetValue(n, out var v) ? v : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var url = Get("OrgURL", "OrganizationURL", "EnvironmentURL", "URL");
        var envId = Get("EnvironmentID", "EnvironmentId");
        if (url is null && envId is null) return null;
        return new PacConnection(
            user ?? Get("UserEmail", "User"),
            Get("FriendlyName", "DisplayName"),
            Get("UniqueName"),
            url,
            envId,
            Get("OrgID", "OrganizationID"));
    }

    /// <summary>Run <c>pac env who</c> and read it.</summary>
    /// <returns>The connection, or null with the reason.</returns>
    public static (PacConnection? Connection, string? Problem, bool PacFound) Who(IProcessRunner runner, string pac)
    {
        var run = runner.Run(pac, ["env", "who"], WhoTimeout);
        if (run.NotFound)
            return (null, $"pac was not found ({pac}). Install the Power Platform CLI, or point {PacPathKey} at pac.exe.", false);
        if (run.TimedOut)
            return (null, $"`pac env who` did not answer within {WhoTimeout.TotalSeconds:0} s.", true);
        var connection = run.ExitCode == 0 ? ParseWho(run.StdOut) : null;
        if (connection is null)
        {
            var said = FirstLine(run.StdErr) ?? FirstLine(run.StdOut);
            return (null, "pac is not connected to an environment"
                + (said is null ? "." : $": {said}") + " `pac auth create --environment <url>` connects it.", true);
        }
        return (connection, null, true);
    }

    private static string? FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

    /// <summary>
    /// Whether the XPP config's environment name is the environment <c>pac</c> is connected to:
    /// the first label of the host, the unique name or the display name. Null when either side
    /// is unknown.
    /// </summary>
    public static bool? Matches(string? xppEnvironment, PacConnection? connection)
    {
        if (string.IsNullOrWhiteSpace(xppEnvironment) || connection is null) return null;
        var names = new[]
        {
            connection.Host?.Split('.')[0],
            connection.UniqueName,
            connection.FriendlyName,
            connection.FriendlyName?.Replace(' ', '-'),
        };
        return names.Any(n => string.Equals(n, xppEnvironment, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What an unauthenticated request to the environment's Web API endpoint answered.</summary>
    /// <param name="Url">The URL requested.</param>
    /// <param name="Reachable">It answered (any status below 500, a 401 included: that is the sign-in it asks for).</param>
    /// <param name="Status">The HTTP status code, or null when nothing answered.</param>
    /// <param name="Tenant">The tenant id the sign-in challenge names, when it names one.</param>
    /// <param name="ElapsedMs">How long the answer took.</param>
    /// <param name="Error">Why nothing answered.</param>
    public sealed record Probe(string Url, bool Reachable, int? Status, string? Tenant, long ElapsedMs, string? Error);

    private static readonly Regex Authority = new(
        @"authorization_uri=""?https://[^/""]+/(?<tenant>[0-9a-fA-F-]{36}|[A-Za-z0-9.-]+)/", RegexOptions.CultureInvariant);

    /// <summary>
    /// Ask the environment's Web API endpoint, without credentials, whether it answers. Sends no
    /// token and reads no data: a reachable environment answers 401 with the sign-in it expects.
    /// </summary>
    public static Probe ProbeEndpoint(string environmentUrl, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        var url = environmentUrl.TrimEnd('/') + "/api/data/v9.2/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return new Probe(url, false, null, null, 0, "Only an https environment URL is probed.");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = timeout ?? TimeSpan.FromSeconds(15);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            sw.Stop();
            var status = (int)response.StatusCode;
            string? tenant = null;
            // The raw header: the typed WwwAuthenticate list drops a challenge it cannot parse.
            if (response.Headers.TryGetValues("WWW-Authenticate", out var challenges))
            {
                foreach (var challenge in challenges)
                {
                    if (Authority.Match(challenge) is { Success: true } m) { tenant = m.Groups["tenant"].Value; break; }
                }
            }
            return new Probe(url, status < 500, status, tenant, sw.ElapsedMilliseconds,
                status < 500 ? null : $"The endpoint answered {status} {response.ReasonPhrase}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            sw.Stop();
            return new Probe(url, false, null, null, sw.ElapsedMilliseconds,
                ex is HttpRequestException ? ex.Message : $"No answer within {client.Timeout.TotalSeconds:0} s.");
        }
    }

    /// <summary>
    /// <c>d365fo ude status</c>: which environment <c>pac</c> is connected to, the XPP config of
    /// this machine, whether they are the same environment, and whether the endpoint answers.
    /// Reads only.
    /// </summary>
    /// <param name="runner">Runs <c>pac</c>.</param>
    /// <param name="pac">The <c>pac</c> executable.</param>
    /// <param name="xpp">The XPP config status of this machine.</param>
    /// <param name="environmentUrl">Probe this URL instead of the one <c>pac</c> is connected to.</param>
    /// <param name="network">Probe the endpoint at all.</param>
    /// <param name="handler">The HTTP handler (tests).</param>
    public static ToolResult<object> Status(
        IProcessRunner runner, string pac, PlatformStatus xpp, string? environmentUrl, bool network,
        HttpMessageHandler? handler = null)
    {
        var warnings = new List<string>();
        var (connection, problem, pacFound) = Who(runner, pac);
        if (problem is not null) warnings.Add((pacFound ? "pac-not-connected: " : "pac-not-found: ") + problem);

        var xppEnvironment = xpp.Newest?.Environment ?? xpp.Environment
            ?? (xpp.Environments.Count == 1 ? xpp.Environments[0] : null);
        var match = Matches(xppEnvironment, connection);
        if (match == false)
        {
            warnings.Add($"environment-mismatch: pac is connected to {connection!.Host ?? connection.FriendlyName}, "
                + $"and the newest XPP config is for {xppEnvironment}. A deploy goes to the environment pac is connected to. "
                + "`pac auth select` switches it, or Visual Studio > Tools > Connect to Dataverse.");
        }
        if (!xpp.DirectoryExists)
            warnings.Add($"no-xpp-config-folder: {xpp.Directory} does not exist. This machine is not set up for a UDE.");

        Probe? probe = null;
        var target = !string.IsNullOrWhiteSpace(environmentUrl) ? environmentUrl : connection?.Url;
        if (network && target is not null)
        {
            probe = ProbeEndpoint(target!, handler);
            if (!probe.Reachable) warnings.Add($"endpoint-unreachable: {probe.Url}: {probe.Error}");
        }

        return ToolResult<object>.Success(new
        {
            pac = new
            {
                path = pac,
                found = pacFound,
                connected = connection is not null,
                user = connection?.User,
                environment = connection is null ? null : new
                {
                    name = connection.FriendlyName,
                    uniqueName = connection.UniqueName,
                    url = connection.Url,
                    environmentId = connection.EnvironmentId,
                    organizationId = connection.OrganizationId,
                },
            },
            xppConfig = new
            {
                directory = xpp.Directory,
                environment = xppEnvironment,
                newest = xpp.Newest is null ? null : new { name = xpp.Newest.Name, version = xpp.Newest.Version.ToString() },
                profileVersion = xpp.ProfileVersion?.ToString(),
            },
            sameEnvironment = match,
            endpoint = probe is null ? null : new
            {
                url = probe.Url,
                reachable = probe.Reachable,
                status = probe.Status,
                tenant = probe.Tenant,
                elapsedMs = probe.ElapsedMs,
                error = probe.Error,
            },
        }, warnings.Count > 0 ? warnings : null);
    }
}
