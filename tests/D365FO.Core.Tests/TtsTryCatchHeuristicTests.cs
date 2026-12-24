using D365FO.Core.Extract;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>tts-try-catch</c> reads the keywords and their nesting: a try inside an open transaction
/// whose catch cannot run there, not any method with <c>ttsbegin</c> and the letters "try".
/// </summary>
public class TtsTryCatchHeuristicTests
{
    private static bool Flags(string source) => MetadataExtractor.HasTryCatchInsideTts(XppSourceScan.Mask(source));

    [Fact]
    public void Words_that_contain_try_are_not_a_try_block()
    {
        Assert.False(Flags("""
            void run()
            {
                LogisticsAddressCountryRegion country;
                ttsbegin;
                select forupdate country where country.CountryRegionId == 'DK';
                ledgerEntry.retryCount = 1;
                ttscommit;
            }
            """));
    }

    [Fact]
    public void Recommended_update_conflict_retry_around_the_transaction_is_not_reported()
    {
        Assert.False(Flags("""
            void run()
            {
                try
                {
                    ttsbegin;
                    custTable.update();
                    ttscommit;
                }
                catch (Exception::UpdateConflict)
                {
                    retry;
                }
                catch
                {
                    error("Failed");
                }
            }
            """));
    }

    [Fact]
    public void Try_after_the_transaction_is_closed_is_not_reported()
    {
        Assert.False(Flags("""
            void run()
            {
                ttsbegin;
                custTable.update();
                ttscommit;
                try { this.send(); } catch { warning("x"); }
            }
            """));
    }

    [Fact]
    public void Catch_all_inside_the_transaction_is_reported()
    {
        Assert.True(Flags("""
            void run()
            {
                ttsbegin;
                try
                {
                    custTable.update();
                }
                catch
                {
                    error("never runs");
                }
                ttscommit;
            }
            """));
    }

    [Fact]
    public void Catch_of_an_error_inside_the_transaction_is_reported_after_an_allowed_catch()
    {
        Assert.True(Flags("""
            ttsbegin;
            try { custTable.insert(); }
            catch (Exception::DuplicateKeyException) { retry; }
            catch (Exception::Error) { throw; }
            ttscommit;
            """));
    }

    [Fact]
    public void Duplicate_key_and_update_conflict_catches_inside_the_transaction_are_not_reported()
    {
        Assert.False(Flags("""
            ttsbegin;
            try { custTable.insert(); }
            catch (Exception::DuplicateKeyException) { custTable.update(); }
            catch (Exception::UpdateConflict) { throw; }
            finally { this.cleanUp(); }
            ttscommit;
            """));
    }

    [Fact]
    public void Try_and_ttsbegin_in_comments_or_strings_are_not_code()
    {
        Assert.False(Flags("""
            // ttsbegin; try { } catch { }
            /* ttsbegin;
               try { a(); } catch { } */
            info("ttsbegin; try { } catch { }");
            """));
    }
}
