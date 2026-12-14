using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// OP002: C operators X++ does not have (compile probes, xppc 7.0.8358.21, platform 10.0.2919.42).
/// </summary>
public class XppValidatorOperatorCompileRulesTests
{
    private static List<XppViolation> Rule(string body)
        => XppValidator.Validate($"public void m(int a, int b)\n{{\n    int i, x;\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == "OP002").ToList();

    [Theory]
    [InlineData("    x = a % b;", "mod")]
    [InlineData("    x %= b;", "x = x mod y")]
    public void Op002_flags_the_percent_operator(string body, string fix)
    {
        var v = Assert.Single(Rule(body));
        Assert.Equal("error", v.Severity);
        Assert.Contains(fix, v.Fix);
    }

    [Theory]
    [InlineData("    x = i++;")]
    [InlineData("    this.f(i--);")]
    [InlineData("    x = ++i;")]
    [InlineData("    con[i++] = 1;")]
    [InlineData("    while (i++ < b) { }")]
    [InlineData("    return i++;")]
    public void Op002_flags_increment_inside_an_expression(string body)
    {
        var v = Assert.Single(Rule(body));
        Assert.Contains("statement", v.Fix);
    }

    [Theory]
    [InlineData("    i++;")]
    [InlineData("    ++i;")]
    [InlineData("    i--;\n    --i;")]
    [InlineData("    if (a) i++;")]
    [InlineData("    if (a) ++i;")]
    [InlineData("    else i--;")]
    [InlineData("    for (i = 0; i < b; i++) { }")]
    [InlineData("    for (++i; i <= b; ++i) { }")]
    [InlineData("    switch (a) { case 1: i++; break; }")]
    [InlineData("    this.counter++;")]
    [InlineData("    arr[a]++;")]
    [InlineData("    x = a mod b;\n    x = a div b;")]
    [InlineData("    str s = strFmt('%1 %', a);")]
    [InlineData("    str s = 'i++ and x = y++';")]
    [InlineData("    // count the lines\n    i++;")]                      // a comment on the line before
    [InlineData("    /* next */ i++;")]
    public void Op002_stays_quiet(string body) => Assert.Empty(Rule(body));

    [Fact]
    public void Op002_flags_both_increments_of_a_comma_separated_for_clause()
        // Compile probe: xppc answers "')' expected".
        => Assert.Equal(2, Rule("    for (i = 0; i < b; i++, x++) { }").Count);

    [Fact]
    public void Op002_skips_macro_bodies()
    {
        var code = "#localmacro.Inc\n    %1 = %1 + 1;\n    x = y % 2;\n#endmacro\npublic void m()\n{\n}";
        Assert.DoesNotContain(XppValidator.Validate(code, XppValidator.CodeTypeXpp), v => v.Rule == "OP002");
    }
}
