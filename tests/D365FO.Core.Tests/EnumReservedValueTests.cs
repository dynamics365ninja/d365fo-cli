using D365FO.Core.Index;
using D365FO.Mcp;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>xppc refuses enum value 255 ("Value '255' is reserved and cannot be used").</summary>
public class EnumReservedValueTests
{
    [Fact]
    public void Generated_enum_values_step_over_255()
    {
        var db = Path.Combine(Path.GetTempPath(), $"d365fo-enum-{Guid.NewGuid():N}.sqlite");
        var names = Enumerable.Range(0, 258).Select(i => $"V{i}").ToArray();

        var result = new ToolHandlers(new MetadataRepository(db)).GenerateEnum("FmBig", null, names);

        Assert.True(result.Ok, result.Error?.Message);
        var xml = JsonSerializer.SerializeToElement(result.Data).GetProperty("xml").GetString()!;
        var values = XDocument.Parse(xml).Descendants("AxEnumValue")
            .Select(v => int.Parse(v.Element("Value")!.Value)).ToList();
        Assert.Equal(258, values.Distinct().Count());
        Assert.DoesNotContain(255, values);
        Assert.Equal(258, values.Max());
    }
}
