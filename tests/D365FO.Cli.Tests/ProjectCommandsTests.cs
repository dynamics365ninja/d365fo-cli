using D365FO.Cli.Commands.Journal;
using D365FO.Cli.Commands.Ops;

namespace D365FO.Cli.Tests;

/// <summary><c>project add/remove</c> and the project side of <c>delete</c>.</summary>
[Collection("EnvIndexDb")] // captures Console.Out
public sealed class ProjectCommandsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-project-{Guid.NewGuid():N}");
    private readonly string _project;

    public ProjectCommandsTests()
    {
        Directory.CreateDirectory(_dir);
        _project = Path.Combine(_dir, "FAB.rnrproj");
        File.WriteAllText(_project,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n" +
            "  <PropertyGroup>\r\n    <Model>FAB</Model>\r\n  </PropertyGroup>\r\n" +
            "  <ItemGroup>\r\n  </ItemGroup>\r\n" +
            "</Project>\r\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Project_add_lists_an_existing_object_once_with_its_folder()
    {
        var settings = new ProjectAddCommand.Settings { Project = _project, Kind = "tableextension", Name = "ForecastSales.FAB", Model = "FAB", Output = "json" };

        Assert.Equal(0, new ProjectAddCommand().Execute(null!, settings));
        Assert.Equal(0, new ProjectAddCommand().Execute(null!, settings));

        var text = File.ReadAllText(_project);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, @"Include=""AxTableExtension\\ForecastSales\.FAB"""));
        Assert.Contains("<Folder Include=", text);
    }

    [Fact]
    public void Project_add_and_remove_handle_both_entries_of_a_label_file()
    {
        Assert.Equal(0, new ProjectAddCommand().Execute(null!, new ProjectAddCommand.Settings { Project = _project, Kind = "labelfile", Name = "FAB_nl", Output = "json" }));
        var text = File.ReadAllText(_project);
        Assert.Contains(@"<Content Include=""AxLabelFile\FAB_nl"">", text);
        Assert.Contains(@"<DependentUpon>AxLabelFile\FAB_nl</DependentUpon>", text);

        Assert.Equal(0, new ProjectRemoveCommand().Execute(null!, new ProjectRemoveCommand.Settings { Project = _project, Kind = "labelfile", Name = "FAB_nl", Output = "json" }));
        Assert.DoesNotContain("<Content", File.ReadAllText(_project));
    }

    [Fact]
    public void Project_add_finds_a_resources_file_name_through_the_configured_packages_path()
    {
        // The project sits apart from the metadata, so only its <Model> leads to the XML.
        var packages = Path.Combine(_dir, "Metadata");
        var folder = Path.Combine(packages, "FABPackage", "FAB", "AxResource");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "FABTemplate.xml"),
            "<AxResource><Name>FABTemplate</Name><FileName>Template_V1.xlsx</FileName></AxResource>");
        var previous = Environment.GetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH");
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", packages);
        try
        {
            Assert.Equal(0, new ProjectAddCommand().Execute(null!, new ProjectAddCommand.Settings { Project = _project, Kind = "resource", Name = "FABTemplate", Output = "json" }));
        }
        finally { Environment.SetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH", previous); }

        var text = File.ReadAllText(_project);
        Assert.Contains(@"<Content Include=""AxResource\FABTemplate"">", text);
        Assert.Contains(@"<Content Include=""Template_V1.xlsx"">", text);
        Assert.Contains(@"<DependentUpon>AxResource\FABTemplate</DependentUpon>", text);

        Assert.Equal(0, new ProjectRemoveCommand().Execute(null!, new ProjectRemoveCommand.Settings { Project = _project, Kind = "resource", Name = "FABTemplate", Output = "json" }));
        Assert.DoesNotContain("<Content", File.ReadAllText(_project));
    }

    [Fact]
    public void Generate_resource_lists_the_file_it_names_in_the_project()
    {
        var outPath = Path.Combine(_dir, "FAB", "FAB", "AxResource", "FABLogo.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

        Assert.Equal(0, new D365FO.Cli.Commands.Generate.GenerateResourceCommand().Execute(null!, new()
        {
            Name = "FABLogo", FileName = "Logo-2026.png", Model = "FAB", Out = outPath, Project = _project, Output = "json",
        }));

        Assert.Contains(@"<Content Include=""Logo-2026.png"">", File.ReadAllText(_project));
    }

    [Fact]
    public void Project_add_refuses_an_object_of_another_model()
    {
        var settings = new ProjectAddCommand.Settings { Project = _project, Kind = "class", Name = "X", Model = "Other", Output = "json" };

        Assert.Equal(1, new ProjectAddCommand().Execute(null!, settings));
    }

    [Fact]
    public void Project_remove_takes_the_item_out()
    {
        new ProjectAddCommand().Execute(null!, new ProjectAddCommand.Settings { Project = _project, Kind = "class", Name = "FABHelper", Output = "json" });

        Assert.Equal(0, new ProjectRemoveCommand().Execute(null!, new ProjectRemoveCommand.Settings { Project = _project, Kind = "class", Name = "FABHelper", Output = "json" }));

        Assert.DoesNotContain("FABHelper", File.ReadAllText(_project));
    }

    [Fact]
    public void Delete_without_install_to_or_path_says_so_in_the_options_it_takes()
    {
        var output = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(output);
        int exit;
        try
        {
            exit = new DeleteObjectCommand().Execute(null!, new DeleteObjectCommand.Settings { Kind = "class", Name = "X", Output = "json" });
        }
        finally
        {
            Console.SetOut(previous);
        }

        Assert.Equal(1, exit);
        Assert.Contains("--install-to", output.ToString());
        Assert.Contains("--path", output.ToString());
    }
}
