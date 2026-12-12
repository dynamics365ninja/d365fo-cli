using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// BP007: a local declared in an outer block but used only inside one inner block, and the
/// shapes where moving it would change what the code does, which must stay silent.
/// </summary>
public class LocalScopeRulesTests
{
    private static IReadOnlyList<XppViolation> Bp007(string code)
        => XppValidator.Validate(code).Where(v => v.Rule == LocalScopeRules.Rule).ToList();

    [Fact]
    public void A_local_used_only_inside_an_if_is_reported_at_its_declaration()
    {
        const string code = """
            public void run(boolean _post)
            {
                CustAccount account;
                Amount      total;

                total = 10;
                if (_post)
                {
                    account = 'X';
                    info(account);
                }
                info(strFmt('%1', total));
            }
            """;

        var finding = Assert.Single(Bp007(code));
        Assert.Equal(3, finding.Line);
        Assert.Contains("'account'", finding.Fix);
        Assert.Contains("'if' block at line 7", finding.Fix);
    }

    [Fact]
    public void The_innermost_covering_block_is_named()
    {
        const string code = """
            public void run(boolean _a, boolean _b)
            {
                int n;
                if (_a)
                {
                    if (_b)
                    {
                        n = 1;
                        info(int2Str(n));
                    }
                }
            }
            """;

        Assert.Contains("block at line 6", Assert.Single(Bp007(code)).Fix);
    }

    [Theory]
    [InlineData("""
        public void run()
        {
            ItemId last;
            InventTable inventTable;
            while select inventTable
            {
                if (inventTable.ItemId != last) { info(inventTable.ItemId); }
                last = inventTable.ItemId;
            }
        }
        """)] // carried across iterations: a loop body is never suggested
    [InlineData("""
        public void run(boolean _a)
        {
            int n;
            if (_a) { n = 1; } else { n = 2; }
            info(int2Str(n));
        }
        """)] // used in the method block too
    [InlineData("""
        public void run(boolean _a)
        {
            int n;
            if (_a) { n = 1; } else { n = 2; }
        }
        """)] // two sibling blocks
    [InlineData("""
        public void run()
        {
            boolean done;
            if (!done) { done = true; }
        }
        """)] // tested in the if's own header
    [InlineData("""
        public void run(CustAccount _a)
        {
            CustTable custTable = CustTable::find(_a);
            if (_a) { info(custTable.AccountNum); }
        }
        """)] // the initializer calls something
    [InlineData("""
        public void run(int _k)
        {
            int n;
            switch (_k) { case 1: n = 1; break; default: n = 2; }
        }
        """)] // switch body
    [InlineData("""
        public class Foo
        {
            int counter;
            public void bump() { counter++; }
        }
        """)] // a class member
    [InlineData("""
        public void run(boolean _a)
        {
            if (_a)
            {
                int n = 1;
                info(int2Str(n));
            }
        }
        """)] // already in the smallest scope
    public void Shapes_where_moving_would_change_behaviour_or_gain_nothing_stay_silent(string code)
        => Assert.Empty(Bp007(code));

    [Fact]
    public void Names_in_strings_comments_members_and_statics_are_not_uses()
    {
        const string code = """
            public void run(CustTable _c, boolean _a)
            {
                Name name;
                info('name'); // name
                info(_c.name);
                if (_a) { name = 'x'; info(name); }
            }
            """;

        Assert.Single(Bp007(code));
    }

    [Fact]
    public void Unbalanced_braces_are_skipped()
        => Assert.Empty(Bp007("public void run() { int n; if (true) { n = 1; }"));
}
