using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// SEL013–SEL015: select shapes xppc rejects (compile probes, xppc 7.0.8358.21, platform
/// 10.0.2919.42). The quiet cases matter as much as the firing ones: these are error-severity
/// rules, so a finding on code that compiles is a defect.
/// </summary>
public class XppValidatorSelectCompileRulesTests
{
    private static List<XppViolation> Rule(string body, string rule)
        => XppValidator.Validate($"public void m(CustAccount _acc)\n{{\n    CustTable custTable;\n    CustTrans custTrans;\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == rule).ToList();

    // ── SEL013 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("    delete_from custTable join custTrans where custTrans.AccountNum == custTable.AccountNum;")]
    [InlineData("    delete_from custTable where custTable.Blocked == CustVendorBlocked::All\n        outer join custTrans where custTrans.AccountNum == custTable.AccountNum;")]
    public void Sel013_flags_delete_from_with_a_join_that_is_not_exists(string body)
    {
        var v = Assert.Single(Rule(body, "SEL013"));
        Assert.Equal("error", v.Severity);
        Assert.Contains("Only exists or notexists", v.Fix);
    }

    [Theory]
    [InlineData("    delete_from custTable exists join custTrans where custTrans.AccountNum == custTable.AccountNum;")]
    [InlineData("    delete_from custTable notexists join custTrans where custTrans.AccountNum == custTable.AccountNum;")]
    [InlineData("    delete_from custTable where custTable.AccountNum == _acc;")]
    [InlineData("    str s = 'delete_from custTable join custTrans';")]
    // A plain join after the exists join belongs to the subquery (shipped, compiles).
    [InlineData("    delete_from custTable exists join custTrans where custTrans.AccountNum == custTable.AccountNum\n        join custGroup where custGroup.CustGroup == custTable.CustGroup;")]
    public void Sel013_stays_quiet(string body) => Assert.Empty(Rule(body, "SEL013"));

    // ── SEL014 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("    insert_recordset custTable (AccountNum, Name) select AccountNum, 'x' from custTrans;")]
    [InlineData("    insert_recordset custTable (AccountNum, CreditMax) select AccountNum, 100 from custTrans;")]
    [InlineData("    insert_recordset custTable (AccountNum, Name)\n        select AccountNum from custTrans\n        join \"n\" from custGroup where custGroup.CustGroup == custTrans.AccountNum;")]
    public void Sel014_flags_a_literal_in_the_source_field_list(string body)
    {
        var v = Assert.Single(Rule(body, "SEL014"));
        Assert.Equal("error", v.Severity);
    }

    [Theory]
    [InlineData("    NoYes flag = NoYes::Yes;\n    insert_recordset custTable (AccountNum, Blocked) select AccountNum, flag from custTrans;")]
    [InlineData("    insert_recordset custTable (AccountNum) select AccountNum from custTrans where custTrans.AmountMST > 100;")]
    [InlineData("    insert_recordset custTable (AccountNum, CreditMax) select AccountNum, sum(AmountMST) from custTrans group by AccountNum;")]
    [InlineData("    insert_recordset custTable select firstonly10 custTrans where custTrans.Txt == 'x';")]
    public void Sel014_stays_quiet(string body) => Assert.Empty(Rule(body, "SEL014"));

    // ── SEL015 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Sel015_flags_a_join_inside_a_select_expression()
    {
        var v = Assert.Single(Rule(
            "    str n = (select firstonly CustTable join CustTrans where CustTrans.AccountNum == CustTable.AccountNum).Name;",
            "SEL015"));
        Assert.Equal("error", v.Severity);
        Assert.Contains("join", v.Fix);
    }

    [Theory]
    [InlineData("    str n = (select firstonly CustTable where CustTable.AccountNum == _acc).Name;")]
    [InlineData("    CustAccount acc = _acc;\n    str n = (select firstonly CustTable where CustTable.AccountNum == acc).Name;")]
    [InlineData("    str n = (select firstonly CustTable where CustTable.Blocked == CustVendorBlocked::No && CustTable.AccountNum == #Acc).Name;")]
    [InlineData("    if ((select firstonly CustTable where CustTable.AccountNum == _acc).RecId) { }")]
    [InlineData("    while select custTable join custTrans where custTrans.AccountNum == custTable.AccountNum { }")]
    // A bare name in the where may be an inherited member, so it is not judged.
    [InlineData("    str n = (select firstonly CustTable where CustTable.AccountNum == jobId).Name;")]
    public void Sel015_stays_quiet(string body) => Assert.Empty(Rule(body, "SEL015"));
}
