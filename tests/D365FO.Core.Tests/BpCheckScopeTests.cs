using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>bp check --object</c>, <c>--changed</c>, <c>--baseline</c> and <c>--format sarif</c>: what
/// they keep of an xppbp log, and that a bad ref or baseline is refused before xppbp would run.
/// </summary>
public sealed class BpCheckScopeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-bp-scope-{Guid.NewGuid():N}");

    public BpCheckScopeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { /* temp */ }
    }

    // The shape xppbp -xmlLog writes: line and column only on some findings.
    private const string Log = """
        <?xml version="1.0" encoding="utf-8"?>
        <Diagnostics>
          <Items>
            <Diagnostic>
              <DiagnosticType>BestPractices</DiagnosticType>
              <Severity>Warning</Severity>
              <Path>dynamics://Class/FmVehicleService/Method/run</Path>
              <ElementType>AxClass</ElementType>
              <Moniker>BPErrorLabelIsText</Moniker>
              <Line>24</Line>
              <Column>29</Column>
              <Message>BPErrorLabelIsText: 'Done' is not a label ID.</Message>
            </Diagnostic>
            <Diagnostic>
              <DiagnosticType>BestPractices</DiagnosticType>
              <Severity>Error</Severity>
              <Path>dynamics://EdtString/FmPlate</Path>
              <ElementType>AxEdt</ElementType>
              <Moniker>BPErrorEDTNotMigrated</Moniker>
              <Message>EDT relation not migrated.</Message>
            </Diagnostic>
            <Diagnostic>
              <DiagnosticType>BestPractices</DiagnosticType>
              <Severity>Informational</Severity>
              <Path>dynamics://Table/FmTrip</Path>
              <ElementType>AxTable</ElementType>
              <Moniker>BPCheckAlternateKeyAbsent</Moniker>
              <Message>No alternate key.</Message>
            </Diagnostic>
          </Items>
        </Diagnostics>
        """;

    private IReadOnlyList<BpDiagnostics.Diagnostic> Findings()
    {
        var path = Path.Combine(_dir, "log.xml");
        File.WriteAllText(path, Log);
        return BpDiagnostics.Read(path);
    }

    [Fact]
    public void Object_keeps_the_findings_on_the_named_objects_of_any_kind()
    {
        var kept = Findings().Where(d => BpCheckScope.OnObject(d, ["fmplate", "FmTrip"])).Select(d => d.ObjectName);

        Assert.Equal(["FmPlate", "FmTrip"], kept);
    }

    [Fact]
    public void A_baseline_of_the_findings_leaves_only_a_new_one_whatever_its_line()
    {
        var before = Findings();
        var file = Path.Combine(_dir, "bp-baseline.json");
        FindingBaseline.Of(BpCheckScope.BaselineTool, before.Take(2).Select(BpCheckScope.Describe)).Save(file);
        var (baseline, error) = FindingBaseline.Load(file, BpCheckScope.BaselineTool);
        Assert.Null(error);

        // The method grew: the same finding is now on line 31.
        var after = before.Select(d => d.Line is null ? d : d with { Line = 31 }).ToList();
        var (fresh, known) = baseline!.Split(after, BpCheckScope.Describe);

        Assert.Equal(2, known);
        Assert.Equal("BPCheckAlternateKeyAbsent", Assert.Single(fresh).Moniker);
        Assert.NotNull(FindingBaseline.Load(file, "lint").Error);
    }

    [Fact]
    public void Sarif_has_a_rule_per_moniker_the_levels_and_the_file_when_it_is_found()
    {
        var model = Path.Combine(_dir, "FleetModel", "FleetModel");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "FmVehicleService.xml"), "<AxClass><Name>FmVehicleService</Name></AxClass>");

        var doc = JsonSerializer.SerializeToElement(BpCheckScope.ToSarif("FleetModel", Findings(), BpCheckScope.FileLocator(model)));

        Assert.Equal("2.1.0", doc.GetProperty("version").GetString());
        var run = doc.GetProperty("runs")[0];
        Assert.Equal(["BPCheckAlternateKeyAbsent", "BPErrorEDTNotMigrated", "BPErrorLabelIsText"],
            run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        var results = run.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["warning", "error", "note"], results.Select(r => r.GetProperty("level").GetString()));
        var located = results[0].GetProperty("locations")[0];
        Assert.EndsWith("/AxClass/FmVehicleService.xml", located.GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString());
        // Line 24 is in the class's X++ source. The XML file has one line.
        Assert.False(located.GetProperty("physicalLocation").TryGetProperty("region", out _));
        Assert.Equal(24, results[0].GetProperty("properties").GetProperty("sourceLine").GetInt32());
        Assert.Equal("dynamics://Class/FmVehicleService/Method/run",
            located.GetProperty("logicalLocations")[0].GetProperty("fullyQualifiedName").GetString());
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("locations")[0].GetProperty("physicalLocation").ValueKind);
    }

    [Fact]
    public void Changed_names_the_objects_of_the_model_changed_against_a_ref_and_untracked()
    {
        var model = GitModel(out _);
        File.AppendAllText(Path.Combine(model, "AxClass", "FmVehicleService.xml"), "\n");
        Directory.CreateDirectory(Path.Combine(model, "AxEdt"));
        File.WriteAllText(Path.Combine(model, "AxEdt", "FmPlate.xml"), "<AxEdt />");

        var (objects, error) = BpCheckScope.ChangedObjects(model, "HEAD");

        Assert.Null(error);
        Assert.Equal([("Class", "FmVehicleService"), ("Edt", "FmPlate")], objects!.OrderBy(o => o.Type));
        Assert.Contains("not a git revision", BpCheckScope.ChangedObjects(model, "--output=x").Error);
    }

    [Fact]
    public void Nothing_changed_answers_without_running_xppbp()
    {
        var model = GitModel(out var store);

        var result = SdlcRunner.BpCheck("FleetModel", Path.Combine(_dir, "no-such-xppbp.exe"), store, store,
            scope: new BpCheckScope(ChangedRef: "HEAD"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("xppbp was not run", Assert.Single(result.Warnings!));
    }

    [Fact]
    public void A_baseline_that_does_not_read_is_refused_before_xppbp_would_run()
    {
        GitModel(out var store);
        var bad = Path.Combine(_dir, "bad.json");
        File.WriteAllText(bad, "{ not json");

        var result = SdlcRunner.BpCheck("FleetModel", Path.Combine(_dir, "no-such-xppbp.exe"), store, store,
            scope: new BpCheckScope(Baseline: bad));

        Assert.False(result.Ok);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
    }

    private string GitModel(out string store)
    {
        store = Path.Combine(_dir, "store");
        var model = Path.Combine(store, "FleetModel", "FleetModel");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "FmVehicleService.xml"), "<AxClass><Name>FmVehicleService</Name></AxClass>");
        Git(store, "init", "-q");
        Git(store, "add", ".");
        Git(store, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
        return model;
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    // xppbp writes <Line>0</Line> on CompilerMetadataMissing; SARIF lines start at 1.
    [Fact]
    public void Sarif_never_carries_line_zero()
    {
        var finding = new BpDiagnostics.Diagnostic("Warning", "CompilerMetadataMissing", "Not compiled.",
            "dynamics://Class/FmVehicleService", "Class", "Class", "FmVehicleService", 0, 0);

        var json = JsonSerializer.Serialize(BpCheckScope.ToSarif("FleetModel", [finding], _ => Path.Combine(_dir, "FmVehicleService.xml")));

        Assert.DoesNotContain("\"startLine\":0", json);
        Assert.DoesNotContain("\"sourceLine\":0", json);
    }

    [Theory]
    [InlineData("EdtString", "FmPlate", "AxEdt")]
    [InlineData("EdtExtension", "Name.FleetExtension", "AxEdtExtension")]
    [InlineData("QuerySimple", "FmVehicleQuery", "AxQuery")]
    public void The_locator_finds_the_file_of_a_type_that_is_not_its_folder(string type, string name, string folder)
    {
        Directory.CreateDirectory(Path.Combine(_dir, folder));
        var file = Path.Combine(_dir, folder, name + ".xml");
        File.WriteAllText(file, "<x />");

        var found = BpCheckScope.FileLocator(_dir)(new BpDiagnostics.Diagnostic("Warning", "M", "", $"dynamics://{type}/{name}", "", type, name, null, null));

        Assert.Equal(file, found);
    }

    // An xppbp that finds nothing and writes the log it is asked for.
    private string CleanXppbp()
    {
        string tool;
        if (OperatingSystem.IsWindows())
        {
            tool = Path.Combine(_dir, "xppbp.cmd");
            File.WriteAllText(tool, """
                @echo off
                if exist "%~dp0args.txt" del "%~dp0args.txt"
                for %%a in (%*) do echo %%a>>"%~dp0args.txt"
                for /f "usebackq tokens=1* delims=:" %%a in ("%~dp0args.txt") do if "%%a"=="-xmlLog" echo ^<Diagnostics^>^<Items /^>^</Diagnostics^>>"%%b"
                exit /b 0
                """.ReplaceLineEndings("\r\n"));
        }
        else
        {
            tool = Path.Combine(_dir, "xppbp.sh");
            File.WriteAllText(tool, "#!/bin/sh\necho Checked\nfor a in \"$@\"; do case \"$a\" in -xmlLog:*) echo '<Diagnostics><Items /></Diagnostics>' > \"${a#-xmlLog:}\";; esac; done\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return tool;
    }

    [Fact]
    public void Runs_of_one_model_in_the_same_second_do_not_share_a_log()
    {
        GitModel(out var store);
        var tool = CleanXppbp();

        var logs = Enumerable.Range(0, 3).Select(_ =>
        {
            var result = SdlcRunner.BpCheck("FleetModel", tool, store, store);
            Assert.True(result.Ok, result.Error?.Message);
            return JsonSerializer.SerializeToElement(result.Data).GetProperty("xmlLog").GetString()!;
        }).ToList();

        try { Assert.Equal(3, logs.Distinct(StringComparer.OrdinalIgnoreCase).Count()); }
        finally { logs.ForEach(File.Delete); }
    }

    [Fact]
    public void A_baseline_that_cannot_be_written_is_a_refusal_and_not_an_exception()
    {
        GitModel(out var store);
        var tool = CleanXppbp();

        // A folder stands where the file should go.
        var result = SdlcRunner.BpCheck("FleetModel", tool, store, store, scope: new BpCheckScope(WriteBaseline: _dir));

        Assert.False(result.Ok);
        Assert.Contains("--write-baseline could not write", result.Error!.Message);
    }
}
