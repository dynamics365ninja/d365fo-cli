using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --category interface-method-no-body</c>: an interface method declared C#-style,
/// <c>void m(str _a);</c>. xppc stops with "'{' expected", and the follow-up errors on implementors
/// ("declared private on the base class") and callers ("expects 0 argument(s)") point away from
/// the cause. A sweep over the standard models (61k classes) finds nothing, so a hit is never noise.
/// </summary>
public sealed class InterfaceMethodLintTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-iface-lint-{Guid.NewGuid():N}", "Fleet", "Fleet");

    public InterfaceMethodLintTests() => Directory.CreateDirectory(Path.Combine(_model, "AxClass"));

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_model))!, recursive: true); } catch { }
    }

    [Fact]
    public void A_semicolon_declared_interface_method_is_reported_with_the_fix()
    {
        WriteClass("FleetPanelI", "public interface FleetPanelI\n{\n}",
            ("setPlan", "void setPlan(str _calcNum, str _deals);"),
            ("setKpi", "public void setKpi(str _kpi)\n{\n}"));

        var hit = Assert.Single(Run());

        Assert.Equal("FleetPanelI", hit.TargetName);
        Assert.Equal("Fleet", hit.Model);
        Assert.StartsWith("setPlan:", hit.Detail);
        Assert.Contains("'{' expected", hit.Detail);
    }

    [Fact]
    public void A_class_is_not_an_interface_even_when_it_mentions_one()
    {
        // Abstract methods of a class are not interface methods, and a comment or a name that
        // contains the word does not make the class one.
        WriteClass("FleetInterfaceHelper",
            "// Implements the interface FleetPanelI for the planner.\npublic abstract class FleetInterfaceHelper implements FleetPanelI\n{\n}",
            ("setPlan", "abstract void setPlan(str _calcNum);"));

        Assert.Empty(Run());
    }

    [Fact]
    public void A_body_after_a_doc_comment_and_attribute_counts_as_a_body()
    {
        WriteClass("FleetRunI", "/// <summary>Runs.</summary>\ninterface FleetRunI\n{\n}",
            ("run", "/// <summary>Run it; then stop.</summary>\n[Hookable(false)]\npublic void run()\n{\n}"));

        Assert.Empty(Run());
    }

    [Theory]
    [InlineData("void setUrl(str _url = 'http://fleet') { }", true)]
    [InlineData("void setUrl(str _url = \"{\");", false)]
    [InlineData("// can't { here\nvoid setPlan();", false)]
    public void Strings_and_comments_do_not_decide_what_a_body_is(string source, bool expected)
        => Assert.Equal(expected, AotFileLint.HasBody(source));

    [Theory]
    [InlineData("[SysObsolete('Use the interface FleetI instead')]\npublic class FleetOld\n{\n}", false)]
    [InlineData("public interface FleetI\n{\n}", true)]
    [InlineData("interface FleetI extends BaseI\n{\n}", true)]
    [InlineData("/* interface Old */ public class FleetI\n{\n}", false)]
    [InlineData("public class FleetInterfaceMap\n{\n}", false)]
    public void Interface_declarations_are_told_from_classes(string declaration, bool expected)
        => Assert.Equal(expected, AotFileLint.IsInterfaceDeclaration(declaration));

    private IReadOnlyList<D365FO.Core.Index.LintHit> Run()
        => AotFileLint.InterfaceMethodsWithoutBody([("Fleet", _model)]);

    private void WriteClass(string name, string declaration, params (string Name, string Source)[] methods)
    {
        var methodXml = string.Concat(methods.Select(m =>
            $"<Method><Name>{m.Name}</Name><Source><![CDATA[{m.Source}]]></Source></Method>"));
        File.WriteAllText(Path.Combine(_model, "AxClass", name + ".xml"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[{declaration}]]></Declaration><Methods>{methodXml}</Methods></SourceCode></AxClass>");
    }
}
