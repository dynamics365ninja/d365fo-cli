using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary><c>move</c>: an object's file to another custom model, optionally renamed, keeping its layout.</summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ObjectMoverTests : IDisposable
{
    private const string ClassXml =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n\t<Name>ConHelper</Name>\r\n" +
        "\t<SourceCode>\r\n\t\t<Declaration><![CDATA[\r\ninternal final class ConHelper\r\n{\r\n}\r\n]]></Declaration>\r\n\t\t<Methods>\r\n\t\t\t<Method>\r\n" +
        "\t\t\t\t<Name>construct</Name>\r\n\t\t\t\t<Source><![CDATA[\r\n    public static ConHelper construct()\r\n    {\r\n        // ConHelper stays in comments\r\n" +
        "        info(\"ConHelper\");\r\n        return new ConHelper();\r\n    }\r\n]]></Source>\r\n\t\t\t</Method>\r\n\t\t</Methods>\r\n\t</SourceCode>\r\n</AxClass>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-move-{Guid.NewGuid():N}");
    private readonly Func<string, IReadOnlyList<string>, string, (int, string)> _savedRunner = ObjectMover.RunTool;
    private readonly List<string> _calls = [];

    public ObjectMoverTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "ConCore", "ConCore", "AxClass"));
        Directory.CreateDirectory(Path.Combine(_root, "ConTests", "ConTests", "AxClass"));
        File.WriteAllText(Path.Combine(_root, "ConCore", "ConCore", "AxClass", "ConHelper.xml"), ClassXml);
        File.WriteAllText(Path.Combine(_root, "ConTests", "ConTests", "AxClass", "ConOther.xml"), "<AxClass><Name>ConOther</Name></AxClass>");
        ObjectMover.RunTool = (tool, args, dir) => { _calls.Add(tool + " " + string.Join(' ', args)); return (1, "not a repository"); };
    }

    public void Dispose()
    {
        ObjectMover.RunTool = _savedRunner;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private ToolResult<object> Move(string name, string to, string? rename = null, bool dryRun = false, string vcs = "auto")
        => ObjectMover.Move(new ObjectMover.Request("class", name, to, NewName: rename, Vcs: vcs, DryRun: dryRun), [_root], m => m.StartsWith("Con"), null);

    private string ClassPath(string model, string name) => Path.Combine(_root, model, model, "AxClass", name + ".xml");

    [Fact]
    public void Moves_the_file_unchanged_without_version_control()
    {
        var result = Move("ConHelper", "ConTests");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(File.Exists(ClassPath("ConCore", "ConHelper")));
        Assert.Equal(ClassXml, File.ReadAllText(ClassPath("ConTests", "ConHelper")));
        Assert.Contains(result.Warnings!, w => w.Contains("without version control"));
    }

    [Fact]
    public void Rename_changes_the_name_declaration_and_self_references_but_not_strings_or_comments()
    {
        var result = Move("ConHelper", "ConTests", rename: "ConHelperTest");

        Assert.True(result.Ok, result.Error?.Message);
        var text = File.ReadAllText(ClassPath("ConTests", "ConHelperTest"));
        Assert.Contains("\t<Name>ConHelperTest</Name>\r\n", text);
        Assert.Contains("internal final class ConHelperTest\r\n", text);
        Assert.Contains("public static ConHelperTest construct()", text);
        Assert.Contains("return new ConHelperTest();", text);
        Assert.Contains("// ConHelper stays in comments", text);
        Assert.Contains("info(\"ConHelper\");", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));    // CRLF kept
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rename_keeps_the_byte_order_mark_state_of_the_file(bool bom)
    {
        // The BOM was read from the old path after the move, so a renamed file always lost it.
        File.WriteAllText(ClassPath("ConCore", "ConHelper"), ClassXml, new System.Text.UTF8Encoding(bom));

        var result = Move("ConHelper", "ConTests", rename: "ConHelperTest");

        Assert.True(result.Ok, result.Error?.Message);
        var head = File.ReadAllBytes(ClassPath("ConTests", "ConHelperTest")).Take(3).ToArray();
        Assert.Equal(bom, head.SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
    }

    [Fact]
    public void Dry_run_changes_nothing()
    {
        var result = Move("ConHelper", "ConTests", rename: "ConX", dryRun: true);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(File.Exists(ClassPath("ConCore", "ConHelper")));
        Assert.False(File.Exists(ClassPath("ConTests", "ConX")));
    }

    [Fact]
    public void From_model_does_not_select_an_object_in_a_sibling_of_the_named_model()
    {
        var source = Path.Combine(_root, "ExampleModel", "ExampleModelTests", "AxClass", "ExampleClass.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.Combine(_root, "ExampleModel", "ExampleModel", "AxClass"));
        Directory.CreateDirectory(Path.Combine(_root, "DestinationModel", "DestinationModel", "AxClass"));
        File.WriteAllText(source, "<AxClass><Name>ExampleClass</Name></AxClass>");

        var result = ObjectMover.Move(
            new("class", "ExampleClass", "DestinationModel", FromModel: "ExampleModel", Vcs: "none"), [_root], _ => true, null);

        Assert.Equal("NOT_FOUND", result.Error?.Code);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(ClassPath("DestinationModel", "ExampleClass")));
    }

    [Theory]
    [InlineData("ConMissing", "ConTests", null, "NOT_FOUND")]
    [InlineData("ConHelper", "ConCore", null, "BAD_INPUT")]
    [InlineData("ConHelper", "SysModel", null, "BAD_INPUT")]
    [InlineData("ConHelper", "ConNowhere", null, "MODEL_NOT_FOUND")]
    [InlineData("ConHelper", "ConTests", "ConOther", "ALREADY_EXISTS")]
    [InlineData("ConHelper", "ConTests", "1bad", "BAD_INPUT")]
    public void Refuses_what_cannot_be_moved(string name, string to, string? rename, string code)
    {
        var result = Move(name, to, rename);
        Assert.False(result.Ok);
        Assert.Equal(code, result.Error!.Code);
        Assert.True(File.Exists(ClassPath("ConCore", "ConHelper")));
    }

    [Fact]
    public void Rename_is_refused_for_other_kinds()
    {
        var result = ObjectMover.Move(new ObjectMover.Request("table", "ConTable", "ConTests", NewName: "ConX"), [_root], _ => true, null);
        Assert.Equal("BAD_INPUT", result.Error!.Code);
    }

    [Fact]
    public void Uses_tf_rename_when_the_folder_is_mapped_and_stops_when_it_fails()
    {
        ObjectMover.RunTool = (tool, args, dir) =>
        {
            _calls.Add(tool + " " + args[0]);
            return tool == "git" ? (128, "not a git repository") : args[0] == "vc" ? (0, "Local information") : (1, "TF14098: Access denied");
        };

        var result = Move("ConHelper", "ConTests");

        Assert.Equal("VCS_FAILED", result.Error!.Code);
        Assert.Contains("tf rename", _calls);
        Assert.True(File.Exists(ClassPath("ConCore", "ConHelper")));
    }

    [Fact]
    public void Uses_git_mv_in_a_git_repository()
    {
        ObjectMover.RunTool = _savedRunner;
        string Git(params string[] args) { var (exit, output) = _savedRunner("git", args, _root); Assert.True(exit == 0, output); return output; }
        try { Git("init", "-q"); }
        catch (System.ComponentModel.Win32Exception) { return; }   // no git on this machine
        Git("-c", "user.name=t", "-c", "user.email=t@t", "add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");

        var result = Move("ConHelper", "ConTests");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("R  ConCore/ConCore/AxClass/ConHelper.xml -> ConTests/ConTests/AxClass/ConHelper.xml", Git("status", "--porcelain"));
    }
}
