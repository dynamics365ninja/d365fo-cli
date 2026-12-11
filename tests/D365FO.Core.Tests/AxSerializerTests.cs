using System.Text.Json.Nodes;
using D365FO.Bridge;
using Xunit;

namespace D365FO.Core.Tests;

public sealed class AxSerializerTests
{
    [Fact]
    public void Empty_enum_values_are_preserved_but_other_empty_arrays_are_omitted()
    {
        var result = AxSerializer.ToJson(new EnumDto()).AsObject();

        Assert.Empty(result["EnumValues"]!.AsArray());
        Assert.Null(result["OtherValues"]);
    }

    private sealed class EnumDto
    {
        public string Name { get; set; } = "SampleEmptyEnum";
        public object[] EnumValues { get; set; } = [];
        public object[] OtherValues { get; set; } = [];
    }
}
