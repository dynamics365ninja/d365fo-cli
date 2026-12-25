using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>SEL019: the buffer of a while select assigned to another buffer inside the loop.</summary>
public class XppValidatorLoopBufferRulesTests
{
    private static List<XppViolation> Rule(string body)
        => XppValidator.Validate(
                $"public CustTable m()\n{{\n    CustTable custTable;\n    CustTable best;\n    real amount;\n{body}\n    return best;\n}}",
                XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == "SEL019").ToList();

    [Theory]
    [InlineData("    while select custTable\n    {\n        if (custTable.CreditMax > amount)\n        {\n            best = custTable;\n        }\n    }")]
    [InlineData("    while select custTable where custTable.CreditMax > 0\n        best = custTable;")]
    [InlineData("    while select AccountNum, CreditMax from custTable\n    {\n        best = custTable;\n    }")]
    public void Sel019_flags_keeping_the_loop_buffer_by_reference(string body)
    {
        var v = Assert.Single(Rule(body));
        Assert.Equal("warning", v.Severity);
        Assert.Contains("best.data(custTable);", v.Fix);
        Assert.Contains("buf2Buf(custTable, best);", v.Fix);
    }

    [Theory]
    [InlineData("    while select custTable\n    {\n        best.data(custTable);\n    }")]
    [InlineData("    while select custTable\n    {\n        buf2Buf(custTable, best);\n    }")]
    [InlineData("    while select custTable\n    {\n        best = custTable.data();\n    }")]
    [InlineData("    while select custTable\n    {\n        amount = custTable.CreditMax;\n    }")]
    [InlineData("    select firstOnly custTable;\n    best = custTable;")]                                   // not in a loop
    [InlineData("    while select custTable\n    {\n    }\n    best = custTable;")]                            // after the loop
    public void Sel019_leaves_copies_and_other_assignments_alone(string body)
        => Assert.Empty(Rule(body));

    /// <summary>
    /// No fetch follows, or the alias ends with the iteration. Shipped code has each shape
    /// (MCRRCTransBatchTable.findOpenBatchFromTenderTypeId, InventCostItemDim.updateMarking).
    /// </summary>
    [Theory]
    [InlineData("    while select custTable\n    {\n        if (custTable.CreditMax)\n        {\n            best = custTable;\n            break;\n        }\n    }")]
    [InlineData("    while select custTable\n    {\n        best = custTable; // found\n        return best;\n    }")]
    [InlineData("    while select custTable\n    {\n        switch (amount)\n        {\n            case 1:\n                best = custTable;\n                return best;\n        }\n    }")]
    [InlineData("    while select custTable\n    {\n        CustTable current = custTable;\n        amount += current.CreditMax;\n    }")]
    public void Sel019_leaves_an_alias_no_later_fetch_can_overwrite_alone(string body)
        => Assert.Empty(Rule(body));

    /// <summary>The break leaves the inner construct only, so the select fetches again.</summary>
    [Theory]
    [InlineData("    while select custTable\n    {\n        switch (amount)\n        {\n            case 1:\n                best = custTable;\n                break;\n        }\n    }")]
    [InlineData("    while select custTable\n    {\n        while (amount > 0)\n        {\n            best = custTable;\n            break;\n        }\n    }")]
    [InlineData("    while select custTable\n    {\n        for (amount = 0; amount < 3; amount++)\n        {\n            if (amount)\n            {\n                best = custTable;\n                break;\n            }\n        }\n    }")]
    public void Sel019_still_flags_a_break_out_of_an_inner_switch_or_loop(string body)
        => Assert.Single(Rule(body));

    [Fact]
    public void Sel019_ignores_an_assignment_to_a_buffer_of_another_type()
    {
        var code = "public void m()\n{\n    CustTable custTable;\n    Common common;\n    while select custTable\n    {\n        common = custTable;\n    }\n}";
        Assert.DoesNotContain(XppValidator.Validate(code, XppValidator.CodeTypeXpp), v => v.Rule == "SEL019");
    }
}
