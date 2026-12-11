using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

public class SysGuidFieldTests
{
    [Theory]
    [InlineData("RefRecId")]
    [InlineData("refrecid")]
    public void StandardReferenceEdtWithMissingIndexedBaseTypeCreatesInt64Field(string edt)
    {
        var document = XppScaffolder.Table("SampleReferenceFieldTest",
            fields: new[] { new TableFieldSpec("MessageRecId", edt, null, true) },
            edtBaseTypeResolver: _ => "");
        var field = document.Descendants("AxTableField").Single();
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        Assert.Equal("AxTableFieldInt64", (string?)field.Attribute(xsi + "type"));
        Assert.Null(field.Element("StringSize"));
        Assert.Equal(edt, (string?)field.Element("ExtendedDataType"));
    }

    [Theory]
    [InlineData("SysGuid")]
    [InlineData("sysguid")]
    public void StandardGuidEdtWithMissingIndexedBaseTypeCreatesGuidField(string edt)
    {
        var document = XppScaffolder.Table("SampleGuidFieldTest",
            fields: new[] { new TableFieldSpec("RequestId", edt, null, true) },
            edtBaseTypeResolver: _ => "");
        var field = document.Descendants("AxTableField").Single();
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        Assert.Equal("AxTableFieldGuid", (string?)field.Attribute(xsi + "type"));
        Assert.Equal(edt, (string?)field.Element("ExtendedDataType"));
    }
}
