using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>STM001: a method call on a field, as a statement. Each case is a compile probe (xppc 7.0.8199.32).</summary>
public class XppValidatorStatementCallRulesTests
{
    private static List<XppViolation> Rule(string body)
        => XppValidator.Validate($"public void m(int a)\n{{\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == StatementCallRules.Rule).ToList();

    [Theory]
    [InlineData("    orderInfo.Items.Add(itemInfo);", "orderInfo.Items", "Add")]
    [InlineData("    this.list.addEnd(1);", "this.list", "addEnd")]
    [InlineData("    this.me().list.addEnd(1);", "this.me().list", "addEnd")]
    [InlineData("    Contoso::make().list.addEnd(1);", "Contoso::make().list", "addEnd")]
    [InlineData("    this.set.Tables.Add('x').Columns.Clear();", "this.set.Tables", "Add")]
    [InlineData("    System.GC.Collect();", "System.GC", "Collect")]
    [InlineData("    if (a)\n        this.list.addEnd(1);", "this.list", "addEnd")]
    [InlineData("    while (a) { this.list.addEnd(1); }", "this.list", "addEnd")]
    [InlineData("    switch (a) { case 1: this.list.addEnd(1); break; }", "this.list", "addEnd")]
    [InlineData("    if (a) { } else this.list.addEnd(1);", "this.list", "addEnd")]
    public void A_call_on_a_field_as_a_statement_is_an_error(string body, string field, string method)
    {
        var v = Assert.Single(Rule(body));
        Assert.Equal("error", v.Severity);
        Assert.Contains($"\"var target = {field};\"", v.Fix);
        Assert.Contains($"\"target.{method}(…);\"", v.Fix);
    }

    [Theory]
    [InlineData("    var x = this.list.addEnd(1);")]
    [InlineData("    if (orderInfo.Items.Contains(1)) { }")]
    [InlineData("    info(this.list.toString());")]
    [InlineData("    return this.list.toString();")]
    [InlineData("    this.me().run();")]
    [InlineData("    list.addEnd(1);")]
    [InlineData("    System.IO.File::Delete('x');")]
    [InlineData("    new System.Text.StringBuilder().Append('x');")]
    [InlineData("    this.set.Name = strFmt('x');")]
    [InlineData("    str s = a ? this.list.toString() : this.list.toString();")]
    [InlineData("    for (a = 1; this.list.contains(a); a++) { }")]
    [InlineData("    // this.list.addEnd(1);")]
    [InlineData("    str s = 'x; this.list.addEnd(1);';")]
    public void A_call_that_compiles_is_not_reported(string body) => Assert.Empty(Rule(body));
}
