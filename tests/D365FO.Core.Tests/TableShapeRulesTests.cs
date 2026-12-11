using D365FO.Core.Analysis;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// TBL001 and the lint category <c>table-no-declaration</c>: a table, other than a staging table,
/// with no class declaration.
/// </summary>
public sealed class TableShapeRulesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-table-lint-{Guid.NewGuid():N}");
    private readonly string _model;

    public TableShapeRulesTests()
    {
        _model = Path.Combine(_root, "Fleet", "Fleet");
        Directory.CreateDirectory(Path.Combine(_model, "AxTable"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void A_table_without_a_declaration_is_a_warning_with_the_fix()
    {
        var violation = Assert.Single(Validate(Table("FleetVehicle", declaration: null)), v => v.Rule == "TBL001");

        Assert.Equal("warning", violation.Severity);
        Assert.Contains("public class FleetVehicle extends common", violation.Fix);
        Assert.Contains("modify declaration table FleetVehicle", violation.Fix);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_declaration_counts_as_missing(string declaration)
        => Assert.Contains(Validate(Table("FleetVehicle", declaration)), v => v.Rule == "TBL001");

    [Fact]
    public void A_table_with_a_declaration_a_staging_table_and_other_families_are_silent()
    {
        Assert.DoesNotContain(Validate(Table("FleetVehicle")), v => v.Rule == "TBL001");
        // 3,058 shipped staging tables have no declaration, and DMF uses them.
        Assert.DoesNotContain(Validate(Table("FleetVehicleStaging", declaration: null, tableGroup: "Staging")), v => v.Rule == "TBL001");
        Assert.DoesNotContain(Validate("<AxClass><Name>FleetHelper</Name><SourceCode><Methods /></SourceCode></AxClass>"),
            v => v.Rule == "TBL001");
    }

    [Fact]
    public void The_table_generators_write_a_declaration()
    {
        var table = XppScaffolder.Table("FleetVehicle").ToString();
        var staging = XppScaffolder.EntityStagingTable("FleetVehicleStaging", entityName: "FleetVehicleEntity").ToString();

        Assert.DoesNotContain(Validate(table), v => v.Rule == "TBL001");
        Assert.Contains("public class FleetVehicleStaging extends common", staging);
    }

    [Fact]
    public void Lint_reports_tables_without_a_declaration_and_skips_staging_tables()
    {
        Write("FleetVehicle", Table("FleetVehicle", declaration: null));
        Write("FleetDriver", Table("FleetDriver"));
        Write("FleetVehicleStaging", Table("FleetVehicleStaging", declaration: null, tableGroup: "Staging"));
        File.WriteAllText(Path.Combine(_model, "AxTable", "Broken.xml"), "<AxTable><Name>");

        var hit = Assert.Single(AotFileLint.TablesWithoutDeclaration([("Fleet", _model)]));

        Assert.Equal("FleetVehicle", hit.TargetName);
        Assert.Equal("Fleet", hit.Model);
        Assert.Contains("extends common", hit.Detail);
    }

    [Fact]
    public void Table_no_declaration_is_a_lint_category()
        => Assert.Contains(AotFileLint.TableNoDeclaration, LintRules.All);

    private static IReadOnlyList<XppViolation> Validate(string xml) => XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny);

    private void Write(string name, string xml) => File.WriteAllText(Path.Combine(_model, "AxTable", name + ".xml"), xml);

    private static string Table(string name, string? declaration = "public class {0} extends common\n{\n}", string? tableGroup = null)
    {
        var decl = declaration is null ? "" : $"<Declaration><![CDATA[{declaration.Replace("{0}", name)}]]></Declaration>";
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + $"<Name>{name}</Name><SourceCode>{decl}<Methods /></SourceCode>"
            + (tableGroup is null ? "" : $"<TableGroup>{tableGroup}</TableGroup>")
            + "<Fields /><Indexes /></AxTable>";
    }
}
