using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>bp check reads xppbp's XML log and scopes it to a project's objects.</summary>
public sealed class BpDiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-bp-{Guid.NewGuid():N}");

    public BpDiagnosticsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    // The shape xppbp -xmlLog writes (platform 10.0.2919): line and column only on some findings.
    private const string Log = """
        <?xml version="1.0" encoding="utf-8"?>
        <Diagnostics GenerationTime="2026-12-21T13:15:05.5215784+00:00">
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
              <DiagnosticType>CodeAnalysis</DiagnosticType>
              <Severity>Error</Severity>
              <Path>dynamics://EdtString/FmPlate</Path>
              <ElementType>AxEdt</ElementType>
              <Moniker>BPErrorEDTNotMigrated</Moniker>
              <Message>EDT relation not migrated.</Message>
            </Diagnostic>
            <Diagnostic>
              <DiagnosticType>CodeAnalysis</DiagnosticType>
              <Severity>Warning</Severity>
              <Path>dynamics://Table/FmOther</Path>
              <ElementType>AxTable</ElementType>
              <Moniker>BPCheckAlternateKeyAbsent</Moniker>
              <Message>No alternate key.</Message>
            </Diagnostic>
          </Items>
        </Diagnostics>
        """;

    private const string Project = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <ItemGroup>
            <Content Include="AxClass\FmVehicleService"><SubType>Content</SubType></Content>
            <Content Include="AxEdt\FmPlate"><SubType>Content</SubType></Content>
          </ItemGroup>
        </Project>
        """;

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Reads_every_finding_with_its_object_and_position()
    {
        var all = BpDiagnostics.Read(Write("bp.xml", Log));

        Assert.Equal(3, all.Count);
        var first = all[0];
        Assert.Equal(("Warning", "BPErrorLabelIsText", "Class", "FmVehicleService", 24, 29),
            (first.Severity, first.Moniker, first.ObjectType, first.ObjectName, first.Line, first.Column));
        Assert.Null(all[1].Line);
    }

    [Fact]
    public void A_missing_or_broken_log_gives_no_findings()
    {
        Assert.Empty(BpDiagnostics.Read(Path.Combine(_dir, "none.xml")));
        Assert.Empty(BpDiagnostics.Read(Write("broken.xml", "<Diagnostics>")));
    }

    [Fact]
    public void A_project_scopes_the_findings_to_its_objects_also_when_the_path_narrows_the_type()
    {
        var objects = BpDiagnostics.ProjectObjects(Write("Fm.rnrproj", Project));
        Assert.Equal(new[] { ("Class", "FmVehicleService"), ("Edt", "FmPlate") }, objects.ToArray());

        var inProject = BpDiagnostics.Read(Write("bp.xml", Log)).Where(d => BpDiagnostics.InProject(d, objects)).ToList();

        // AxEdt in the project, EdtString in the path.
        Assert.Equal(new[] { "FmVehicleService", "FmPlate" }, inProject.Select(d => d.ObjectName).ToArray());
    }

    // A clean run writes a log with no items. A run that left no log said nothing about the model.
    [Fact]
    public void An_exit_0_without_an_xml_log_is_a_failure_and_not_a_clean_model()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"d365fo-bp-nolog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string tool;
            if (OperatingSystem.IsWindows())
            {
                tool = Path.Combine(dir, "xppbp.cmd");
                File.WriteAllText(tool, "@echo Checked\r\n@exit /b 0\r\n");
            }
            else
            {
                tool = Path.Combine(dir, "xppbp.sh");
                File.WriteAllText(tool, "#!/bin/sh\necho Checked\nexit 0\n");
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var result = SdlcRunner.BpCheck("FleetModel", tool, dir, dir);

            Assert.False(result.Ok);
            Assert.Equal("BP_FAILED", result.Error!.Code);
            Assert.Contains("no readable XML log", result.Error.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
