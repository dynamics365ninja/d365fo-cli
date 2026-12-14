using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>SEL018: direct SQL text built from values that are not literals.</summary>
public class XppValidatorSqlStatementRulesTests
{
    private static List<XppViolation> Rule(string body)
        => XppValidator.Validate($"public void m(str _name, Statement _stmt)\n{{\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == "SEL018").ToList();

    [Theory]
    [InlineData("    _stmt.executeQuery('SELECT * FROM CUSTTABLE WHERE NAME = ' + _name);", "+")]
    [InlineData("    _stmt.executeUpdate(strFmt('DELETE FROM T WHERE NAME = %1', _name));", "strFmt")]
    [InlineData("    str sql = 'SELECT * FROM T WHERE NAME = ' + _name;\n    _stmt.executeQuery(sql);", "+")]
    [InlineData("    str sql;\n    sql = strFmt('SELECT %1', _name);\n    _stmt.executeQuery(sql);", "strFmt")]
    [InlineData("    str sql = 'SELECT * FROM T';\n    sql += ' WHERE NAME = ' + _name;\n    _stmt.executeQuery(sql);", "+=")]
    public void Sel018_flags_sql_built_from_non_literals(string body, string how)
    {
        var v = Assert.Single(Rule(body));
        Assert.Equal("warning", v.Severity);
        Assert.Contains($"built with {how}", v.Fix);
        Assert.Contains("WithParameters", v.Fix);
    }

    [Theory]
    [InlineData("    _stmt.executeQuery('SELECT 1');")]
    [InlineData("    _stmt.executeQuery('SELECT * ' + 'FROM T');")]                       // literals only
    [InlineData("    _stmt.executeQuery(strFmt('SELECT * FROM %1', #TableName));")]      // a macro is compile-time
    [InlineData("    str sql = 'SELECT 1';\n    _stmt.executeQuery(sql);")]
    [InlineData("    _stmt.executeQueryWithParameters(sql, params);")]
    [InlineData("    custTable_ds.executeQuery();")]                                      // a form data source
    [InlineData("    str s = '_stmt.executeQuery(x + y)';")]
    [InlineData("    str sql = strFmt('DELETE FROM %1', t.name());\n    _mgr.executeUpdate(sql, _params);")]  // parameters bound
    public void Sel018_stays_quiet(string body) => Assert.Empty(Rule(body));
}
