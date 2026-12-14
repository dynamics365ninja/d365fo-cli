using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// VAR001: declarations xppc rejects (compile probes, xppc 7.0.8358.21, platform 10.0.2919.42).
/// </summary>
public class XppValidatorLocalDeclarationRulesTests
{
    private static List<XppViolation> Rule(string code)
        => XppValidator.Validate(code, XppValidator.CodeTypeXpp).Where(v => v.Rule == "VAR001").ToList();

    private static string Method(string body) => $"public void m(int _n)\n{{\n{body}\n}}";

    [Fact]
    public void Var001_flags_var_without_a_value()
    {
        var v = Assert.Single(Rule(Method("    var x;")));
        Assert.Equal("error", v.Severity);
        Assert.Contains("var x = …", v.Fix);
    }

    [Fact]
    public void Var001_flags_a_const_computed_by_a_call()
    {
        var v = Assert.Single(Rule(Method("    const int c = this.size();")));
        Assert.Contains("size", v.Fix);
        Assert.Single(Rule(Method("    const int d = MyClass::limit();")));
    }

    [Fact]
    public void Var001_flags_a_name_declared_again_in_a_nested_block()
    {
        var v = Assert.Single(Rule(Method("    int i;\n    if (_n)\n    {\n        int i = 2;\n    }")));
        Assert.Equal(6, v.Line);
        Assert.Contains("line 3", v.Fix);
    }

    [Fact]
    public void Var001_flags_a_redeclaration_two_blocks_deep()
    {
        Assert.Single(Rule(Method("    str s;\n    while (_n)\n    {\n        if (_n > 1)\n        {\n            str s = 'a';\n        }\n    }")));
    }

    [Theory]
    [InlineData("    var x = 1;")]
    [InlineData("    const int c = 5;")]
    [InlineData("    const TableId t = tableNum(CustTable);")]                         // a compile-time intrinsic
    [InlineData("    const str s = classStr(Global);")]
    [InlineData("    const container empty = [conNull(), conNull()];")]                 // shipped, compiles
    [InlineData("    const container both = [a, w.statuses().find(b)];")]               // shipped, compiles
    [InlineData("    if (_n) { int i = 1; }\n    else { int i = 2; }")]               // sibling blocks
    [InlineData("    for (int k = 0; k < _n; k++) { }\n    for (int k = 0; k < _n; k++) { }")] // loop-scoped
    [InlineData("    if (_n) { int i = 1; }\n    int i = 2;")]                         // the outer one comes after
    [InlineData("    str s = 'var x;';")]
    public void Var001_stays_quiet(string body) => Assert.Empty(Rule(Method(body)));

    [Fact]
    public void Var001_lets_a_local_shadow_a_class_member()
    {
        var code = "class C\n{\n    int count;\n\n    public void m()\n    {\n        int count = 1;\n    }\n}";
        Assert.Empty(Rule(code));
    }

    [Fact]
    public void Var001_does_not_carry_names_from_one_method_to_the_next()
    {
        var code = "public void a()\n{\n    int i;\n}\npublic void b()\n{\n    if (true) { int i; }\n}";
        Assert.Empty(Rule(code));
    }
}
