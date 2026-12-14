using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// TYP001 and TYP003: type mistakes xppc rejects (compile probes, xppc 7.0.8358.21, platform
/// 10.0.2919.42). Only types the method declares are judged.
/// </summary>
public class XppValidatorTypeCompileRulesTests
{
    private static List<XppViolation> Rule(string body, string rule)
        => XppValidator.Validate($"public void m(utcdatetime _at, int _days)\n{{\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == rule).ToList();

    // ── TYP001 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("    utcdatetime dt = _at + 1;")]
    [InlineData("    utcdatetime dt = _at - _days;")]
    [InlineData("    utcdatetime dt;\n    int n = 2;\n    dt = dt + n;")]
    [InlineData("    utcdatetime dt = 1 + _at;")]
    [InlineData("    date a, b;\n    a = a + b;")]
    public void Typ001_flags_arithmetic_xppc_rejects(string body)
    {
        var v = Assert.Single(Rule(body, "TYP001"));
        Assert.Equal("error", v.Severity);
    }

    [Theory]
    [InlineData("    utcdatetime dt = DateTimeUtil::addDays(_at, 1);")]
    [InlineData("    date a;\n    a = a + 1;")]                              // date + int compiles
    [InlineData("    date a, b;\n    int d = a - b;")]                       // date - date compiles
    [InlineData("    TransDateTime t;\n    t = t + 1;")]                    // an EDT: type unknown here
    [InlineData("    int64 x = _at.ticks + 1;")]                            // a member access, not the local
    [InlineData("    str s = 'at + 1';")]
    [InlineData("    date a, b, c;\n    date r = b - a + c;")]                // int + date compiles
    public void Typ001_stays_quiet(string body) => Assert.Empty(Rule(body, "TYP001"));

    [Fact]
    public void Typ001_skips_a_name_declared_with_two_types_in_one_method()
    {
        var body = "    if (_days) { utcdatetime x; }\n    else { int x; x = x + 1; }";
        Assert.Empty(Rule(body, "TYP001"));
    }

    // ── TYP003 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("    List list = new List(Types::String);\n    container c = [list, 1];")]
    [InlineData("    Query q = new Query();\n    container c;\n    c = conIns(c, 1, q);")]
    [InlineData("    List list = new List(Types::String);\n    return [list];")]
    public void Typ003_flags_an_object_in_a_container(string body)
    {
        var v = Assert.Single(Rule(body, "TYP003"));
        Assert.Equal("error", v.Severity);
    }

    [Theory]
    [InlineData("    List list = new List(Types::String);\n    container c = [list.pack(), 1];")]
    [InlineData("    CustTable ct;\n    container c = [ct, 1];")]                // a table buffer is allowed
    [InlineData("    MyHelper h = MyHelper::construct();\n    container c = [h];")]  // type not known here
    [InlineData("    MyHelper h = new MyHelper();\n    container c = [1, h];")]  // shipped code does this and compiles
    [InlineData("    List list;\n    container c;\n    [list] = c;")]           // unpacking, not a literal
    [InlineData("    Array arr = new Array(Types::Integer);\n    int i = arr.value(1);\n    container c = [i];")]
    public void Typ003_stays_quiet(string body) => Assert.Empty(Rule(body, "TYP003"));
}
