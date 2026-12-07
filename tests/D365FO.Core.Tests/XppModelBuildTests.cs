using System.Text.Json;
using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Cover for issue #211: an <c>.rnrproj</c> is compiled with LabelC/xppc because MSBuild cannot
/// run its tasks outside Visual Studio, and the Visual Studio install judged for the build is
/// one that carries the Dynamics 365 dev tools rather than whatever vswhere lists first.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public class XppModelBuildTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("d365fo-xppbuild-");

    public void Dispose() => root.Delete(recursive: true);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(root.FullName, relative.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void A_log_another_build_holds_is_recognised()
    {
        const string output = "Error: The process cannot access the file 'K:\\AosService\\PackagesLocalDirectory\\FAB\\BuildModelResult.log' because it is being used by another process.";

        Assert.Equal("BuildModelResult.log", XppModelBuild.LockedBy(output, "BuildModelResult.log"));
        Assert.Null(XppModelBuild.LockedBy("Compile succeeded.", "BuildModelResult.log"));
    }

    [Fact]
    public void Form_pattern_errors_of_the_built_forms_are_build_errors()
    {
        var good = D365FO.Core.Scaffolding.XppScaffolder.Form("FABGood", "CustTable",
            D365FO.Core.Scaffolding.FormPattern.TableOfContents, "@X",
            gridFields: new[] { "AccountNum" }, sections: new[] { new D365FO.Core.Scaffolding.FormSectionSpec("TabPageGeneral", "General") });
        var broken = System.Xml.Linq.XDocument.Parse(good.Replace("FABGood", "FABBroken"));
        broken.Descendants().First(e => e.Name.LocalName == "AxFormControl" && (string?)e.Element("Name") == "TabPageGeneralTitleGroup").Remove();
        Write(@"Packages\FAB\FAB\AxForm\FABGood.xml", good);
        Write(@"Packages\FAB\FAB\AxForm\FABBroken.xml", broken.ToString());
        Write(@"Packages\FAB\FAB\AxForm\FABUnlisted.xml", broken.ToString().Replace("FABBroken", "FABUnlisted"));
        var project = Write(@"Projects\FAB.rnrproj", Project("FAB").Replace("</Project>",
            "<ItemGroup><Content Include=\"AxForm\\FABGood\" /><Content Include=\"AxForm\\FABBroken\" /></ItemGroup></Project>"));
        var packages = Path.Combine(root.FullName, "Packages");

        var whole = XppModelBuild.FormPatternErrors(new XppModelBuild.Target("FAB", "FAB", packages, null)).ToList();
        var listed = XppModelBuild.FormPatternErrors(new XppModelBuild.Target("FAB", "FAB", packages, project)).ToList();

        string Object(object e) => JsonSerializer.SerializeToElement(e).GetProperty("object").GetString()!;
        Assert.Equal(new[] { "FABBroken", "FABUnlisted" }, whole.Select(Object).Distinct().OrderBy(n => n));
        Assert.Equal(new[] { "FABBroken" }, listed.Select(Object).Distinct());
    }

    [Fact]
    public void A_locked_log_is_reported_even_when_the_built_forms_break_their_patterns()
    {
        if (OperatingSystem.IsWindows()) return; // the fake compiler is a shell script
        var form = D365FO.Core.Scaffolding.XppScaffolder.Form("FABBroken", "CustTable",
            D365FO.Core.Scaffolding.FormPattern.TableOfContents, "@X",
            gridFields: new[] { "AccountNum" }, sections: new[] { new D365FO.Core.Scaffolding.FormSectionSpec("TabPageGeneral", "General") });
        var broken = System.Xml.Linq.XDocument.Parse(form);
        broken.Descendants().First(e => e.Name.LocalName == "AxFormControl" && (string?)e.Element("Name") == "TabPageGeneralTitleGroup").Remove();
        Write(@"Packages\FAB\FAB\AxForm\FABBroken.xml", broken.ToString());
        var packages = Path.Combine(root.FullName, "Packages");
        var xppc = Write(@"Packages\bin\xppc.exe",
            "#!/bin/sh\necho \"Error: The process cannot access the file 'BuildModelResult.log' because it is being used by another process.\"\nexit 255\n");
        File.SetUnixFileMode(xppc, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = XppModelBuild.Build([new XppModelBuild.Target("FAB", "FAB", packages, null)], packages,
            incremental: false, reason: "test");

        Assert.False(result.Ok);
        Assert.Equal(D365FO.Core.D365FoErrorCodes.BuildLogLocked, result.Error!.Code);
    }

    /// <summary>A model with one form missing its TOC title group, and an xppc that compiles it.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string BrokenFormModelThatCompiles()
    {
        var form = D365FO.Core.Scaffolding.XppScaffolder.Form("FABBroken", "CustTable",
            D365FO.Core.Scaffolding.FormPattern.TableOfContents, "@X",
            gridFields: new[] { "AccountNum" }, sections: new[] { new D365FO.Core.Scaffolding.FormSectionSpec("TabPageGeneral", "General") });
        var broken = System.Xml.Linq.XDocument.Parse(form);
        broken.Descendants().First(e => e.Name.LocalName == "AxFormControl" && (string?)e.Element("Name") == "TabPageGeneralTitleGroup").Remove();
        Write(@"Packages\FAB\FAB\AxForm\FABBroken.xml", broken.ToString());
        var xppc = Write(@"Packages\bin\xppc.exe", "#!/bin/sh\necho Compile succeeded.\nexit 0\n");
        File.SetUnixFileMode(xppc, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.Combine(root.FullName, "Packages");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", false)]
    public void Form_pattern_findings_fail_the_build_only_when_enforced(string? enforce, bool succeeds)
    {
        if (OperatingSystem.IsWindows()) return; // the fake compiler is a shell script
        var packages = BrokenFormModelThatCompiles();
        var key = D365FO.Core.Bridge.ObjectModifyEngine.FormPatternEnforceKey;
        var previous = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, enforce);
        try
        {
            var result = XppModelBuild.Build([new XppModelBuild.Target("FAB", "FAB", packages, null)], packages,
                incremental: false, reason: "test");

            Assert.True(result.Ok);
            var data = JsonSerializer.SerializeToElement(result.Data);
            Assert.Equal(succeeds, data.GetProperty("buildSucceeded").GetBoolean());
            var listed = data.GetProperty(succeeds ? "warnings" : "errors").EnumerateArray()
                .Where(e => e.GetProperty("kind").GetString() == "FormPattern").ToList();
            Assert.NotEmpty(listed);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    private static string Project(string model) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup><Model>{model}</Model></PropertyGroup>
        </Project>
        """;

    [Fact]
    public void A_solution_yields_the_xpp_projects_it_lists_and_nothing_else()
    {
        Write(@"src\A\A.rnrproj", Project("ModelA"));
        Write(@"src\B\B.rnrproj", Project("ModelB"));
        var sln = Write("Customer.sln",
            """
            Project("{FC65038C-1B2F-41E1-A629-BED71D161FFF}") = "A", "src\A\A.rnrproj", "{1}"
            EndProject
            Project("{FC65038C-1B2F-41E1-A629-BED71D161FFF}") = "B", "src\B\B.rnrproj", "{2}"
            EndProject
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Tools", "tools\Tools.csproj", "{3}"
            EndProject
            """);

        var projects = XppModelBuild.ProjectFiles(sln);

        Assert.Equal(
            [Path.Combine(root.FullName, "src", "A", "A.rnrproj"), Path.Combine(root.FullName, "src", "B", "B.rnrproj")],
            projects);
        // A folder with one solution builds that solution, as MSBuild would.
        Assert.Equal(projects, XppModelBuild.ProjectFiles(root.FullName));
    }

    [Fact]
    public void A_non_xpp_project_is_left_to_msbuild()
    {
        var csproj = Write("Tool.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        Assert.Empty(XppModelBuild.ProjectFiles(csproj));
        Assert.Empty(XppModelBuild.ProjectFiles(Path.Combine(root.FullName, "missing.rnrproj")));
    }

    [Fact]
    public void The_model_is_read_from_the_project_and_located_by_its_descriptor()
    {
        var project = Write("P.rnrproj", Project("ContosoCore"));
        Write(@"custom\ContosoPackage\Descriptor\ContosoCore.xml", "<AxModelInfo />");
        Write(@"platform\ApplicationSuite\Descriptor\Foundation.xml", "<AxModelInfo />");

        Assert.Equal("ContosoCore", XppModelBuild.ReadModel(project));

        var target = XppModelBuild.Locate("ContosoCore",
            [Path.Combine(root.FullName, "custom"), Path.Combine(root.FullName, "platform")], project);

        Assert.NotNull(target);
        Assert.Equal("ContosoPackage", target.Module);
        Assert.Equal(Path.Combine(root.FullName, "custom"), target.MetadataRoot);
        Assert.Equal(project, target.Project);
        Assert.Null(XppModelBuild.Locate("NoSuchModel", [Path.Combine(root.FullName, "custom")]));
    }

    [Fact]
    public void Xppc_arguments_follow_what_visual_studio_logs()
    {
        // K:\AosService\PackagesLocalDirectory on a VM; built with the host's separators so the
        // test runs on every CI leg.
        var pld = Path.Combine(root.FullName, "PackagesLocalDirectory");
        var pkg = Path.Combine(pld, "Pkg");
        var target = new XppModelBuild.Target("M", "Pkg", pld, null);

        var args = XppModelBuild.XppcArgs(target, pld, incremental: false);

        Assert.Equal(
        [
            $"-metadata={pld}",
            $"-compilermetadata={pld}",
            "-modelmodule=Pkg",
            $"-output={Path.Combine(pkg, "bin")}",
            $"-referencefolder={pld}",
            $"-refPath={Path.Combine(pkg, "bin")}",
            $"-log={Path.Combine(pkg, "BuildModelResult.log")}",
            $"-xmlLog={Path.Combine(pkg, "BuildModelResult.xml")}",
        ], args);
        Assert.Equal(
            [$"-metadata={pld}", $"-output={Path.Combine(pkg, "Resources")}", "-modelmodule=Pkg"],
            XppModelBuild.LabelcArgs(target).Take(3));
    }

    [Fact]
    public void Extra_roots_become_reference_folders_deduplicated()
    {
        var custom = Directory.CreateDirectory(Path.Combine(root.FullName, "UDE2", "Custom")).FullName;
        var framework = Directory.CreateDirectory(Path.Combine(root.FullName, "Dynamics365b", "PackagesLocalDirectory")).FullName;
        var artifacts = Directory.CreateDirectory(Path.Combine(root.FullName, "Artifacts")).FullName;
        var missing = Path.Combine(root.FullName, "DoesNotExist");
        var target = new XppModelBuild.Target("M", "Pkg", custom, null);

        var args = XppModelBuild.XppcArgs(target, framework, incremental: false,
            extraReferenceFolders: [custom, artifacts, artifacts, missing, framework]);

        Assert.Equal(1, args.Count(a => a == $"-referencefolder={artifacts}"));
        Assert.Equal(1, args.Count(a => a == $"-referencefolder={custom}"));
        Assert.Equal(1, args.Count(a => a == $"-referencefolder={framework}"));
        Assert.DoesNotContain($"-referencefolder={missing}", args);
    }

    [Fact]
    public void On_a_ude_layout_both_roots_are_reference_folders()
    {
        var custom = Path.Combine(root.FullName, "UDE", "Custom");
        var framework = Path.Combine(root.FullName, "Dynamics365", "PackagesLocalDirectory");
        var target = new XppModelBuild.Target("M", "Pkg", custom, null);

        var args = XppModelBuild.XppcArgs(target, framework, incremental: true);

        Assert.Contains($"-metadata={custom}", args);
        // Compiled metadata lands next to the source, as Visual Studio writes it, never in the platform.
        Assert.Contains($"-compilermetadata={custom}", args);
        Assert.DoesNotContain($"-compilermetadata={framework}", args);
        Assert.Contains($"-referencefolder={framework}", args);
        Assert.Contains($"-referencefolder={custom}", args);
        Assert.Contains($"-output={Path.Combine(custom, "Pkg", "bin")}", args);
        Assert.Equal("-incremental", args[^1]);
    }

    [Fact]
    public void An_rnrproj_is_planned_for_xppc_and_anything_else_for_msbuild()
    {
        var packages = Path.Combine(root.FullName, "packages");
        Write(@"packages\ContosoPackage\Descriptor\ContosoCore.xml", "<AxModelInfo />");
        var project = Write("P.rnrproj", Project("ContosoCore"));
        var csproj = Write("Tool.csproj", "<Project />");

        var (targets, failure, reason) = SdlcRunner.PlanXppBuild(project, null, packages);
        Assert.Null(failure);
        Assert.Equal("ContosoPackage", Assert.Single(targets).Module);
        Assert.Contains("#211", reason);

        var (none, noFailure, _) = SdlcRunner.PlanXppBuild(csproj, null, packages);
        Assert.Empty(none);
        Assert.Null(noFailure);
    }

    [Fact]
    public void An_unresolvable_xpp_build_fails_with_a_code_instead_of_falling_back_to_msbuild()
    {
        var packages = Path.Combine(root.FullName, "packages");
        Directory.CreateDirectory(packages);
        var noModel = Write("NoModel.rnrproj", "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\" />");

        var (_, missingModel, _) = SdlcRunner.PlanXppBuild(noModel, null, packages);
        Assert.Equal("PROJECT_HAS_NO_MODEL", Code(missingModel));

        var (_, unknown, _) = SdlcRunner.PlanXppBuild(null, "NoSuchModel", packages);
        Assert.Equal("MODEL_NOT_FOUND", Code(unknown));
    }

    [Fact]
    public void An_unknown_engine_is_rejected() =>
        Assert.Equal("BAD_INPUT", Code(SdlcRunner.Build(null, null, engine: "devenv")));

    private static string? Code(ToolResult<object>? result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result, D365Json.Options))
            .RootElement.GetProperty("error").GetProperty("code").GetString();

    [Fact]
    public void Vswhere_output_is_read_and_ranked_dev_tools_first_and_ssms_last()
    {
        var vs2022 = Directory.CreateDirectory(Path.Combine(root.FullName, "VS2022")).FullName;
        var ssms = Directory.CreateDirectory(Path.Combine(root.FullName, "SQL Server Management Studio 22")).FullName;
        Directory.CreateDirectory(Path.Combine(vs2022, "Common7", "IDE", "Extensions", "abc"));
        File.WriteAllText(Path.Combine(vs2022, "Common7", "IDE", "Extensions", "abc", BuildTooling.DynamicsBuildTasksAssembly), "");

        var json = JsonSerializer.Serialize(new object[]
        {
            new { installationPath = ssms, installationVersion = "22.0.1", productId = "Microsoft.VisualStudio.Product.Ssms", instanceId = "s" },
            new { installationPath = vs2022, installationVersion = "17.14.0", productId = "Microsoft.VisualStudio.Product.Professional", instanceId = "v" },
            new { installationPath = Path.Combine(root.FullName, "gone"), installationVersion = "18.0", productId = "x", instanceId = "g" },
        });

        var installs = BuildTooling.ParseVswhere(json);

        Assert.Equal(2, installs.Count); // an install whose folder is gone is not one
        var ranked = BuildTooling.RankInstalls(installs).ToList();
        Assert.Equal(vs2022, ranked[0].InstallPath);
        Assert.NotNull(ranked[0].DynamicsTools);
        Assert.True(ranked[1].IsSsms);
        Assert.Empty(BuildTooling.ParseVswhere("not json"));
    }

    [Fact]
    public void Without_dev_tools_anywhere_a_visual_studio_still_ranks_above_ssms()
    {
        var ranked = BuildTooling.RankInstalls(
        [
            new BuildTooling.VisualStudioInstall(@"C:\Program Files\Microsoft SQL Server Management Studio 22\Release", new Version(22, 0), "Microsoft.VisualStudio.Product.Ssms", null),
            new BuildTooling.VisualStudioInstall(@"C:\Program Files\Microsoft Visual Studio\18\Professional", new Version(18, 0), "Microsoft.VisualStudio.Product.Professional", null),
        ]).ToList();

        Assert.False(ranked[0].IsSsms);
    }

    [Theory]
    [InlineData("2019", 16)]
    [InlineData("2022", 17)]
    [InlineData("18", 18)]
    public void Install_folder_names_map_to_major_versions(string folder, int major) =>
        Assert.Equal(major, BuildTooling.FolderVersion(folder)!.Major);

    // The log the real LabelC.exe writes to -OutLog (7.0, read on a VM).
    private const string LabelcCompleted =
        "Starting label compilation...\r\nDone compiling 1 label files!\r\n"
        + "Completed label compilation in 2 seconds with exit code 0.\r\n";

    // What LabelC.exe of platform 10.0.2919.42 writes to standard output and to -OutLog: it never
    // writes "Completed label compilation", it ends with its error summary.
    private const string LabelcSummary =
        "Generating primary resource assembly for DynTpm\r\n"
        + "Generating satellite resource assembly for label file C:\\Metadata\\M\\M\\AxLabelFile\\DynTpm_en-US.xml\r\n"
        + "Completed with 0 error(s) and 0 warning(s).\r\n"
        + "Total time: 00:00:01.2677729. Exit code: 0.\r\n";

    [Fact]
    public void Labelc_that_reports_completion_succeeded()
        => Assert.Null(XppModelBuild.LabelcFailure(0, LabelcCompleted));

    [Fact]
    public void Labelc_that_reports_its_error_summary_succeeded()
        => Assert.Null(XppModelBuild.LabelcFailure(0, LabelcSummary));

    [Theory]
    [InlineData(0, "")]                                          // printed its usage and compiled nothing
    [InlineData(0, "Starting label compilation...\r\n")]          // stopped before finishing
    [InlineData(0, "Completed label compilation in 1 seconds with exit code 5.\r\n")]
    [InlineData(1, "Completed label compilation in 1 seconds with exit code 0.\r\n")]
    [InlineData(0, "Completed with 2 error(s) and 0 warning(s).\r\nTotal time: 00:00:01.2. Exit code: 0.\r\n")]
    [InlineData(0, "Completed with 0 error(s) and 0 warning(s).\r\nTotal time: 00:00:01.2. Exit code: 3.\r\n")]
    [InlineData(1, "Completed with 0 error(s) and 0 warning(s).\r\nTotal time: 00:00:01.2. Exit code: 0.\r\n")]
    public void Labelc_that_does_not_report_success_failed(int exitCode, string log)
        => Assert.NotNull(XppModelBuild.LabelcFailure(exitCode, log));
}
