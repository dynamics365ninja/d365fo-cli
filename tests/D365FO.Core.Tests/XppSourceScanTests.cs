using D365FO.Core.Extract;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The structural helpers behind the extract-time lint heuristics: the mask keeps offsets and
/// blanks every comment and string, and loop bodies are found by their braces.
/// </summary>
public class XppSourceScanTests
{
    [Fact]
    public void Mask_blanks_comments_and_strings_and_keeps_offsets()
    {
        var src = "a = \"try\"; b = 'today()'; // insert()\n/* ttsbegin\n */ c = @\"x\"\"y\"; d();";
        var masked = XppSourceScan.Mask(src);

        Assert.Equal(src.Length, masked.Length);
        Assert.DoesNotContain("try", masked);
        Assert.DoesNotContain("today", masked);
        Assert.DoesNotContain("insert", masked);
        Assert.DoesNotContain("ttsbegin", masked);
        Assert.DoesNotContain("x", masked);
        Assert.Equal(src.IndexOf("d();", StringComparison.Ordinal), masked.IndexOf("d();", StringComparison.Ordinal));
        Assert.Equal(src.Split('\n').Length, masked.Split('\n').Length);
    }

    [Fact]
    public void Mask_ends_a_verbatim_string_at_its_quote()
    {
        // Shipped shapes: a multi-line SQL statement in @'…', a path that ends in a backslash.
        var src = "sql = @'\nWHILE x BEGIN {\n'; a(); path = @'C:\\temp\\'; b(); q = @\"'\"; c();";
        var masked = XppSourceScan.Mask(src);

        Assert.DoesNotContain("WHILE", masked);
        Assert.DoesNotContain("{", masked);
        foreach (var call in new[] { "a();", "b();", "c();" })
        {
            Assert.Equal(src.IndexOf(call, StringComparison.Ordinal), masked.IndexOf(call, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_method_named_do_is_not_a_loop()
    {
        var code = XppSourceScan.Mask("protected void do()\n{\n    a();\n}");
        Assert.Empty(XppSourceScan.LoopBodies(code));
        Assert.Empty(XppSourceScan.LoopBodies("this.do(); a();"));
    }

    [Fact]
    public void LoopBodies_cover_block_and_single_statement_bodies()
    {
        var code = XppSourceScan.Mask(
            "while select custTable { a(); }\n" +
            "for (i = 1; i <= 3; i++) b();\n" +
            "c();\n" +
            "do { d(); } while (x);\n" +
            "e();");
        var loops = XppSourceScan.LoopBodies(code);

        Assert.True(XppSourceScan.InsideLoop(loops, code.IndexOf("a()", StringComparison.Ordinal)));
        Assert.True(XppSourceScan.InsideLoop(loops, code.IndexOf("b()", StringComparison.Ordinal)));
        Assert.False(XppSourceScan.InsideLoop(loops, code.IndexOf("c()", StringComparison.Ordinal)));
        Assert.True(XppSourceScan.InsideLoop(loops, code.IndexOf("d()", StringComparison.Ordinal)));
        Assert.False(XppSourceScan.InsideLoop(loops, code.IndexOf("e()", StringComparison.Ordinal)));
    }

    [Fact]
    public void MatchClose_skips_nested_braces()
    {
        var code = "{ if (a) { b(); } }";
        Assert.Equal(code.Length - 1, XppSourceScan.MatchClose(code, 0));
        Assert.Equal(-1, XppSourceScan.MatchClose("{ {", 0));
    }
}
