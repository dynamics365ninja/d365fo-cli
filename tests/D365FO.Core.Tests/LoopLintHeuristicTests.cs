using D365FO.Core.Extract;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>insert-in-loop</c> and <c>nested-select</c> read the loop bodies: a record insert inside a
/// loop, a <c>while select</c> inside another loop. A method that only has the words somewhere is
/// not reported.
/// </summary>
public class LoopLintHeuristicTests
{
    private static bool InsertInLoop(string source)
    {
        var masked = XppSourceScan.Mask(source);
        return MetadataExtractor.ContainsInsertInLoop(masked, XppSourceScan.LoopBodies(masked));
    }

    private static bool NestedSelect(string source)
    {
        var masked = XppSourceScan.Mask(source);
        return MetadataExtractor.ContainsNestedSelect(masked, XppSourceScan.LoopBodies(masked));
    }

    [Fact]
    public void Map_insert_in_a_loop_is_not_a_record_insert()
    {
        Assert.False(InsertInLoop("""
            Map values = new Map(Types::String, Types::AnyType);
            for (i = 1; i <= conLen(names); i++)
            {
                values.insert(conPeek(names, i), this.valueOf(i));
            }
            """));
    }

    [Fact]
    public void A_record_insert_after_the_loop_is_not_reported()
    {
        Assert.False(InsertInLoop("""
            while select custTable
            {
                total += custTable.CreditMax;
            }
            contosoSummary.Total = total;
            contosoSummary.insert();
            """));
    }

    [Theory]
    [InlineData("while select custTable\n{\n    contosoLine.AccountNum = custTable.AccountNum;\n    contosoLine.insert();\n}")]
    [InlineData("for (i = 1; i <= 10; i++)\n    contosoLine.insert();")]
    [InlineData("do\n{\n    contosoLine.LineNum++;\n    contosoLine.insert();\n} while (contosoLine.LineNum < 10);")]
    [InlineData("while (queryRun.next())\n{\n    if (ok)\n    {\n        contosoLine . insert ( );\n    }\n}")]
    public void A_record_insert_inside_a_loop_is_reported(string source) => Assert.True(InsertInLoop(source));

    [Fact]
    public void Insert_in_a_comment_or_a_string_inside_a_loop_is_not_reported()
    {
        Assert.False(InsertInLoop("""
            while select custTable
            {
                // contosoLine.insert();
                info("contosoLine.insert()");
            }
            """));
    }

    [Fact]
    public void An_insert_with_a_string_argument_is_not_a_record_insert()
    {
        // InventCostItemDim.updateModelAdjustment: settlementIssue.insert('') in a loop.
        Assert.False(InsertInLoop("while (mi.more())\n{\n    settlementIssue.insert('');\n}"));
    }

    [Fact]
    public void A_method_named_do_is_not_a_loop()
    {
        // BatchRun.do and SysUtilScanSource.do are shipped methods.
        Assert.False(InsertInLoop("protected void do()\n{\n    contosoLog.insert();\n}"));
        Assert.False(NestedSelect("protected void do()\n{\n    while select custTable { count++; }\n}"));
    }

    [Fact]
    public void Text_after_a_multi_line_verbatim_string_is_still_read()
    {
        Assert.True(InsertInLoop("while select custTable\n{\n    sql = @'\n  WHERE x }\n';\n    contosoLine.insert();\n}"));
    }

    [Fact]
    public void Two_while_selects_one_after_the_other_are_not_nested()
    {
        Assert.False(NestedSelect("""
            while select custTable
            {
                count++;
            }
            while select vendTable
            {
                count++;
            }
            """));
    }

    [Theory]
    [InlineData("while select custTable\n{\n    while select custTrans where custTrans.AccountNum == custTable.AccountNum\n    {\n        total += custTrans.AmountMST;\n    }\n}")]
    [InlineData("for (i = 1; i <= 3; i++)\n{\n    while select custTable where custTable.CustGroup == groups[i]\n    {\n        count++;\n    }\n}")]
    [InlineData("while (queryRun.next())\n    while select custTrans { count++; }")]
    public void A_while_select_inside_another_loop_is_reported(string source) => Assert.True(NestedSelect(source));
}
