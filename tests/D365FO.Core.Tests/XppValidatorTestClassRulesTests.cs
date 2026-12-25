using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>TST001 to TST003 (SysTest shapes that test nothing) and RPT103 (an unknown report parameter visibility).</summary>
public class XppValidatorTestClassRulesTests
{
    private static List<XppViolation> Rules(string code, string prefix, string codeType = XppValidator.CodeTypeXpp)
        => XppValidator.Validate(code, codeType).Where(v => v.Rule.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    // Raw literals take the file's line endings, which a Windows checkout may make CRLF.
    private static string N(string s) => s.Replace("\r\n", "\n");

    private static readonly string TestClass = N("""
        [SysTestTarget(classStr(FmVehicleRental), UtilElementType::Class)]
        public final class FmVehicleRentalTest extends SysTestCase
        {
            [SysTestMethod]
            public void testRentalTotal()
            {
                FmVehicleRental rental = new FmVehicleRental();
                this.assertEquals(100, rental.total());
            }

            /// <summary>Checks that a negative mileage is refused.</summary>
            [SysTestMethod]
            public void negativeMileageIsRefused()
            {
                this.parmExceptionExpected(true);
                new FmVehicleRental().parmMileage(-1);
            }

            [SysTestMethod]
            public void lineIsPosted()
            {
                this.assertExpectedLines(1);
            }
        }
        """);

    [Fact]
    public void A_test_class_that_asserts_and_declares_its_exceptions_is_clean()
        => Assert.Empty(Rules(TestClass, "TST"));

    [Fact]
    public void Tst001_flags_assertExpectedException()
    {
        var code = TestClass.Replace("this.parmExceptionExpected(true);", "this.assertExpectedException();");
        var v = Assert.Single(Rules(code, "TST001"));
        Assert.Equal("error", v.Severity);
        Assert.Contains("parmExceptionExpected(true)", v.Fix);
    }

    [Fact]
    public void Tst001_ignores_the_name_in_a_comment_or_string()
    {
        var code = TestClass.Replace("this.parmExceptionExpected(true);",
            "this.parmExceptionExpected(true); // not assertExpectedException()\n        info('assertExpectedException()');");
        Assert.Empty(Rules(code, "TST001"));
    }

    [Fact]
    public void Tst002_flags_a_test_class_that_extends_nothing()
    {
        var v = Assert.Single(Rules(TestClass.Replace(" extends SysTestCase", ""), "TST002"));
        Assert.Equal("error", v.Severity);
        Assert.Equal(2, v.Line);
        Assert.Contains("FmVehicleRentalTest", v.Fix);
    }

    [Fact]
    public void Tst002_accepts_any_base_class_and_an_extends_on_the_next_line()
    {
        // Most shipped test classes reach SysTestCase through a test base of their own.
        Assert.Empty(Rules(TestClass.Replace(" extends SysTestCase", "\n    extends FmVehicleTestBase"), "TST002"));
    }

    [Fact]
    public void Tst002_ignores_a_class_that_only_names_the_attribute_in_a_string()
    {
        const string code = """
            public class FmVehicleTrace
            {
                public void log()
                {
                    info('[SysTestMethod]');
                }
            }
            """;
        Assert.Empty(Rules(code, "TST"));
    }

    [Fact]
    public void Tst003_flags_a_test_method_with_no_assertion()
    {
        var code = TestClass.Replace("this.assertExpectedLines(1);", "new FmVehicleRental().post();");
        var v = Assert.Single(Rules(code, "TST003"));
        Assert.Equal("warning", v.Severity);
        Assert.Contains("lineIsPosted", v.Fix);
    }

    [Fact]
    public void Tst003_reads_past_attributes_and_doc_comments_to_the_signature()
    {
        var code = TestClass.Replace("this.parmExceptionExpected(true);", "")
            .Replace("[SysTestMethod]\n    public void negativeMileageIsRefused", "[SysTestMethod]\n    /// The doc.\n    [SysTestCategory('Fleet')]\n    public void negativeMileageIsRefused");
        var v = Assert.Single(Rules(code, "TST003"));
        Assert.Contains("negativeMileageIsRefused", v.Fix);
    }

    private static string Report(string visibility) => N($"""
        <?xml version="1.0" encoding="utf-8"?>
        <AxReport xmlns:i="http://www.w3.org/2001/XMLSchema-instance" xmlns="Microsoft.Dynamics.AX.Metadata.V6">
          <Name>FmVehicleReport</Name>
          <DataSets>
            <AxReportDataSet xmlns="">
              <Name>FmVehicleDS</Name>
              <Query>SELECT * FROM FmVehicleDP.FmVehicleTmp</Query>
              <Parameters>
                <AxReportDataSetParameter>
                  <Name>AX_PartitionKey</Name>
                  <UserVisibility>Hidden</UserVisibility>
                </AxReportDataSetParameter>
                <AxReportDataSetParameter>
                  <Name>FmVehicleId</Name>
                  {visibility}
                </AxReportDataSetParameter>
              </Parameters>
            </AxReportDataSet>
          </DataSets>
          <Designs>
            <AxReportDesign xmlns="" i:type="AxReportPrecisionDesign">
              <Name>Report</Name>
            </AxReportDesign>
          </Designs>
        </AxReport>
        """);

    [Theory]
    [InlineData("<UserVisibility>Internal</UserVisibility>")]
    [InlineData("<UserVisibility>Visible</UserVisibility>")] // ParameterVisibility's default
    [InlineData("")]
    public void Rpt103_accepts_the_values_of_the_enum_and_a_left_out_element(string visibility)
        => Assert.Empty(Rules(Report(visibility), "RPT103", XppValidator.CodeTypeXmlReport));

    [Theory]
    [InlineData("True")]
    [InlineData("Yes")]
    public void Rpt103_flags_a_value_the_enum_does_not_have(string value)
    {
        var v = Assert.Single(Rules(Report($"<UserVisibility>{value}</UserVisibility>"), "RPT103", XppValidator.CodeTypeXmlReport));
        Assert.Equal("warning", v.Severity);
        Assert.Equal(15, v.Line);
        Assert.Contains($"'{value}'", v.Fix);
    }
}
