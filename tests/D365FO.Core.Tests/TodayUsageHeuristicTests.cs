using D365FO.Core.Extract;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>today-usage</c> matches calls to the global <c>today()</c> function, not names that end in
/// "Today" or methods named today on an object or class.
/// </summary>
public class TodayUsageHeuristicTests
{
    private static bool Flags(string source) => MetadataExtractor.CallsToday(XppSourceScan.Mask(source));

    [Theory]
    [InlineData("TransDate d = today();")]
    [InlineData("if (x.TransDate < Today ())")]
    [InlineData("d = max(today(), x);")]
    [InlineData("d = !today() ? a : b;")]
    [InlineData("d = useMax ? maxDate() :today();")]
    public void A_call_of_the_global_function_is_reported(string code) => Assert.True(Flags(code));

    [Theory]
    [InlineData("d = this.userToday();")]
    [InlineData("d = userToday();")]
    [InlineData("d = dates.today();")]
    [InlineData("d = ContosoDates::today();")]
    [InlineData("// d = today();")]
    [InlineData("/* d = today(); */")]
    [InlineData("info(\"use today() sparingly\");")]
    [InlineData("info('today()');")]
    [InlineData("d = DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone());")]
    public void Names_that_end_in_today_comments_and_strings_are_not_reported(string code) => Assert.False(Flags(code));
}
