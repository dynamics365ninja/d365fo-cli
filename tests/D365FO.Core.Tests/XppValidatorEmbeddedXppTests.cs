using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// An AxClass, AxForm or other AOT document carries its X++ in Declaration and Source CDATA
/// blocks. The xml-any mode checked only the XML around them, so `validate xpp` on an AxClass
/// file answered "No violations found" for methods that break the X++ rules.
/// </summary>
public class XppValidatorEmbeddedXppTests
{
    private const string ContosoClass = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
        	<Name>ContosoDateHelper</Name>
        	<SourceCode>
        		<Declaration><![CDATA[
        public class ContosoDateHelper
        {
        }
        ]]></Declaration>
        		<Methods>
        			<Method>
        				<Name>currentDate</Name>
        				<Source><![CDATA[
            public static date currentDate()
            {
                return today();
            }

        ]]></Source>
        			</Method>
        		</Methods>
        	</SourceCode>
        </AxClass>
        """;

    [Fact]
    public void Xml_any_checks_the_xpp_inside_an_AxClass()
    {
        var v = XppValidator.Validate(ContosoClass, XppValidator.CodeTypeXmlAny);
        var hit = Assert.Single(v, x => x.Rule == "SEL001");
        // The line is the line in the document, not in the extracted X++.
        var lines = ContosoClass.Split('\n');
        Assert.Contains("today()", lines[hit.Line!.Value - 1]);
    }

    [Fact]
    public void Clean_AxClass_still_reports_nothing()
    {
        var clean = ContosoClass.Replace("return today();",
            "return DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone());");
        Assert.DoesNotContain(XppValidator.Validate(clean, XppValidator.CodeTypeXmlAny), x => x.Rule == "SEL001");
    }

    [Fact]
    public void Caller_that_checks_the_xpp_itself_can_opt_out()
    {
        var v = XppValidator.Validate(ContosoClass, XppValidator.CodeTypeXmlAny, includeEmbeddedXpp: false);
        Assert.DoesNotContain(v, x => x.Rule == "SEL001");
    }

    [Fact]
    public void Xml_text_outside_the_source_blocks_is_not_read_as_xpp()
    {
        // today() in a property value is not X++ and must not be reported.
        var xml = ContosoClass.Replace("<Name>ContosoDateHelper</Name>",
            "<Name>ContosoDateHelper</Name>\n\t<HelpText>Wraps today() for callers</HelpText>")
            .Replace("return today();", "return DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone());");
        Assert.DoesNotContain(XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny), x => x.Rule == "SEL001");
    }

    [Fact]
    public void EmbeddedXpp_maps_every_line_to_the_document()
    {
        var embedded = XppValidator.EmbeddedXpp(ContosoClass);
        Assert.NotNull(embedded);
        var docLines = ContosoClass.Split('\n');
        var xppLines = embedded!.Value.Xpp.Split('\n');
        Assert.Equal(xppLines.Length, embedded.Value.LineMap.Count);
        for (var i = 0; i < xppLines.Length; i++)
            Assert.EndsWith(xppLines[i], docLines[embedded.Value.LineMap[i] - 1]);
    }

    [Fact]
    public void Document_without_xpp_has_no_embedded_source()
        => Assert.Null(XppValidator.EmbeddedXpp("<AxEdt><Name>ContosoAmount</Name></AxEdt>"));
}
