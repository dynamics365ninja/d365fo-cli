using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using D365FO.Core.Platform;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>ude status</c> with <c>pac</c> and HTTP replaced: no process starts and no environment is
/// called.
/// </summary>
public sealed class UdeStatusTests
{
    private const string Who = """
        Connected as admin@contoso.onmicrosoft.com
        Connected to... Contoso Dev

        Organization Information
          Org ID:                 5f0e1c1a-7b5e-4c55-9c5c-2f0f6ad7b0a1
          Unique Name:            unq5f0e1c1a7b5e4c55
          Friendly Name:          Contoso Dev
          Org URL:                https://contoso-dev.crm.dynamics.com/
          User ID:                0d5b6e0c-3f8f-4e1e-9c8e-1d5b2b9d7c11
          Environment ID:         2c8a0c1e-5d1f-4b5e-8d0a-7c1b9e6d4f22
        """;

    /// <summary>Answers each command line with a canned outcome and records what was asked.</summary>
    internal sealed class FakeRunner : IProcessRunner
    {
        private readonly Func<IReadOnlyList<string>, ProcessOutcome> _answer;
        public List<(string File, string[] Args)> Calls { get; } = new();

        public FakeRunner(Func<IReadOnlyList<string>, ProcessOutcome> answer) => _answer = answer;

        public ProcessOutcome Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout)
        {
            Calls.Add((fileName, args.ToArray()));
            return _answer(args);
        }
    }

    /// <summary>Answers every request with one response and records the requests.</summary>
    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
        public List<HttpRequestMessage> Requests { get; } = new();

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _answer(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private static PlatformStatus Xpp(string environment) =>
        new("C:/XPPConfig", true,
            new[] { new XppConfigFile($"{environment}___10.0.2345.67", environment, new Version(10, 0, 2345, 67), $"C:/XPPConfig/{environment}___10.0.2345.67.json") },
            new[] { environment }, environment,
            new XppConfigFile($"{environment}___10.0.2345.67", environment, new Version(10, 0, 2345, 67), $"C:/XPPConfig/{environment}___10.0.2345.67.json"),
            new Version(10, 0, 2345, 67), "packages path", null);

    private static HttpResponseMessage Unauthorized()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.TryAddWithoutValidation("WWW-Authenticate",
            "Bearer authorization_uri=https://login.microsoftonline.com/72f988bf-86f1-41af-91ab-2d7cd011db47/oauth2/authorize, resource_id=https://contoso-dev.crm.dynamics.com/");
        return response;
    }

    private static (JsonElement Data, IReadOnlyList<string> Warnings) Run(
        IProcessRunner runner, PlatformStatus xpp, HttpMessageHandler? handler, bool network = true, string? url = null)
    {
        var result = UdeEnvironment.Status(runner, "pac", xpp, url, network, handler);
        Assert.True(result.Ok, result.Error?.Message);
        return (JsonSerializer.SerializeToElement(result.Data), result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public void Who_output_is_read_into_the_connection()
    {
        var c = UdeEnvironment.ParseWho(Who)!;

        Assert.Equal("admin@contoso.onmicrosoft.com", c.User);
        Assert.Equal("Contoso Dev", c.FriendlyName);
        Assert.Equal("https://contoso-dev.crm.dynamics.com/", c.Url);
        Assert.Equal("contoso-dev.crm.dynamics.com", c.Host);
        Assert.Equal("2c8a0c1e-5d1f-4b5e-8d0a-7c1b9e6d4f22", c.EnvironmentId);
    }

    [Fact]
    public void A_connected_pac_on_the_xpp_config_environment_reports_a_match_and_the_tenant()
    {
        var runner = new FakeRunner(_ => new ProcessOutcome(0, Who, ""));
        var handler = new FakeHandler(_ => Unauthorized());

        var (data, warnings) = Run(runner, Xpp("contoso-dev"), handler);

        Assert.Empty(warnings);
        Assert.True(data.GetProperty("sameEnvironment").GetBoolean());
        Assert.True(data.GetProperty("endpoint").GetProperty("reachable").GetBoolean());
        Assert.Equal(401, data.GetProperty("endpoint").GetProperty("status").GetInt32());
        Assert.Equal("72f988bf-86f1-41af-91ab-2d7cd011db47", data.GetProperty("endpoint").GetProperty("tenant").GetString());
        Assert.Equal(new[] { "env", "who" }, runner.Calls.Single().Args);
    }

    [Fact]
    public void The_probe_sends_no_credentials_and_reads_only_the_web_api_root()
    {
        var handler = new FakeHandler(_ => Unauthorized());

        Run(new FakeRunner(_ => new ProcessOutcome(0, Who, "")), Xpp("contoso-dev"), handler);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://contoso-dev.crm.dynamics.com/api/data/v9.2/", request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public void Pac_on_another_environment_than_the_xpp_config_is_a_mismatch_warning()
    {
        var (data, warnings) = Run(new FakeRunner(_ => new ProcessOutcome(0, Who, "")), Xpp("fabrikam-dev"),
            new FakeHandler(_ => Unauthorized()));

        Assert.False(data.GetProperty("sameEnvironment").GetBoolean());
        Assert.Contains(warnings, w => w.StartsWith("environment-mismatch:", StringComparison.Ordinal) && w.Contains("fabrikam-dev"));
    }

    [Fact]
    public void Pac_not_installed_is_reported_and_nothing_is_probed()
    {
        var handler = new FakeHandler(_ => throw new InvalidOperationException("must not be called"));

        var (data, warnings) = Run(new FakeRunner(_ => new ProcessOutcome(-1, "", "not found", NotFound: true)), Xpp("contoso-dev"), handler);

        Assert.False(data.GetProperty("pac").GetProperty("found").GetBoolean());
        Assert.Contains(warnings, w => w.StartsWith("pac-not-found:", StringComparison.Ordinal) && w.Contains("D365FO_PAC_PATH"));
        Assert.Empty(handler.Requests);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("sameEnvironment").ValueKind);
    }

    [Fact]
    public void Pac_without_a_profile_is_not_connected()
    {
        var (data, warnings) = Run(
            new FakeRunner(_ => new ProcessOutcome(1, "", "Error: No profiles were found on this computer.")),
            Xpp("contoso-dev"), handler: null, network: false);

        Assert.True(data.GetProperty("pac").GetProperty("found").GetBoolean());
        Assert.False(data.GetProperty("pac").GetProperty("connected").GetBoolean());
        Assert.Contains(warnings, w => w.Contains("No profiles were found") && w.Contains("pac auth create"));
    }

    [Fact]
    public void A_server_error_or_no_answer_is_unreachable()
    {
        var (data, warnings) = Run(new FakeRunner(_ => new ProcessOutcome(0, Who, "")), Xpp("contoso-dev"),
            new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        Assert.False(data.GetProperty("endpoint").GetProperty("reachable").GetBoolean());
        Assert.Contains(warnings, w => w.StartsWith("endpoint-unreachable:", StringComparison.Ordinal));

        var down = UdeEnvironment.ProbeEndpoint("https://contoso-dev.crm.dynamics.com",
            new FakeHandler(_ => throw new HttpRequestException("No such host is known.")));
        Assert.False(down.Reachable);
        Assert.Contains("No such host", down.Error);
    }

    [Fact]
    public void No_network_skips_the_probe()
    {
        var handler = new FakeHandler(_ => throw new InvalidOperationException("must not be called"));
        var (data, _) = Run(new FakeRunner(_ => new ProcessOutcome(0, Who, "")), Xpp("contoso-dev"), handler, network: false);

        Assert.Equal(JsonValueKind.Null, data.GetProperty("endpoint").ValueKind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Pac_installed_as_a_cmd_file_is_found_on_path()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pac-{Guid.NewGuid():N}");
        var empty = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var tools = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(tools, "pac.cmd"), "@echo Friendly Name: %1-%2");
            var path = string.Join(Path.PathSeparator, empty, tools);
            var found = UdeEnvironment.FindOnPath(path);
            Assert.Equal(Path.Combine(tools, "pac.cmd"), found);
            Assert.Null(UdeEnvironment.FindOnPath(empty));

            if (OperatingSystem.IsWindows())
            {
                var run = ProcessRunner.Instance.Run(found!, ["env", "who"], TimeSpan.FromSeconds(30));
                Assert.True(run.Succeeded, run.StdErr);
                Assert.Contains("env-who", run.StdOut);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_plain_http_url_is_not_probed()
    {
        var handler = new FakeHandler(_ => throw new InvalidOperationException("must not be called"));
        var probe = UdeEnvironment.ProbeEndpoint("http://contoso-dev.crm.dynamics.com", handler);

        Assert.False(probe.Reachable);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("contoso-dev", true)]
    [InlineData("Contoso-Dev", true)]
    [InlineData("unq5f0e1c1a7b5e4c55", true)]
    [InlineData("fabrikam-dev", false)]
    public void The_xpp_config_environment_matches_the_host_unique_name_or_display_name(string environment, bool expected)
    {
        Assert.Equal(expected, UdeEnvironment.Matches(environment, UdeEnvironment.ParseWho(Who)));
    }
}
