using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Index;
using Spectre.Console;
using Xunit;

namespace D365FO.Cli.Tests;

/// <summary>
/// <c>analyze impact --git</c> through the real command parser: the change-set answer, and the
/// refusals that keep one-object mode and change-set mode apart.
/// </summary>
[Collection("EnvIndexDb")]
public sealed class AnalyzeImpactGitCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-impact-cli-{Guid.NewGuid():N}");
    private readonly string _repo;
    private readonly string _db;
    private readonly string? _oldIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
    private readonly string? _oldBridge = Environment.GetEnvironmentVariable("D365FO_BRIDGE_ENABLED");

    public AnalyzeImpactGitCommandTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _db = Path.Combine(_root, "index.sqlite");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _db);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");

        var repo = new MetadataRepository(_db);
        repo.EnsureSchema();
        repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmVehicle", null, null, Array.Empty<ExtractedTableField>()) },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _oldIndexDb);
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", _oldBridge);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void A_change_set_is_classified_from_the_command_line()
    {
        if (!GitAvailable()) return;
        Git("init", "-q");
        WriteTable("<AxTable><Name>FmVehicle</Name></AxTable>");
        Commit("base");
        WriteTable("<AxTable><Name>FmVehicle</Name><Fields /></AxTable>");
        Commit("change");

        var (exit, envelope) = Run("analyze", "impact", "--git", "HEAD~1..HEAD", "--repo", _repo);

        Assert.Equal(0, exit);
        Assert.True(envelope.GetProperty("ok").GetBoolean(), envelope.ToString());
        var data = envelope.GetProperty("data");
        Assert.Equal("Module", data.GetProperty("dbSync").GetProperty("level").GetString());
        Assert.Equal(1, data.GetProperty("byKind").GetProperty("AxTable").GetInt32());
    }

    [Fact]
    public void An_object_and_git_together_are_refused()
    {
        var (_, envelope) = Run("analyze", "impact", "FmVehicle", "--git", "HEAD~1");

        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Neither_an_object_nor_git_is_refused_with_a_hint()
    {
        var (_, envelope) = Run("analyze", "impact");

        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Contains("--git", envelope.GetProperty("error").GetProperty("hint").GetString());
    }

    private void WriteTable(string xml)
    {
        var file = Path.Combine(_repo, "Metadata", "Fleet", "Fleet", "AxTable", "FmVehicle.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, xml);
    }

    private void Commit(string message)
    {
        Git("add", "-A");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", message);
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return false;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {se}{so.Result}");
    }

    private static (int Exit, JsonElement Envelope) Run(params string[] args)
    {
        var app = CliApp.Build(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
        }));
        var originalOut = Console.Out;
        var writer = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(writer);
            exit = app.Run([.. args, "--output", "json"]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return (exit, JsonDocument.Parse(writer.ToString()).RootElement.Clone());
    }
}
