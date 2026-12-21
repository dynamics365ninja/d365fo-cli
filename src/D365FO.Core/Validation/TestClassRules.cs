using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// TST001, TST002 and TST003: the SysTest shapes that build cleanly and then test nothing.
/// Port of the upstream MCP server's <c>validate_code</c> rules of the same ids.
/// </summary>
/// <remarks>
/// <para>
/// <b>TST001</b> (error): a call to <c>assertExpectedException</c>. X++ has no such assert. An
/// expected exception is declared with <c>this.parmExceptionExpected(true)</c> before the act.
/// The name is the one a JUnit or NUnit habit produces, and no shipped class calls it.
/// </para>
/// <para>
/// <b>TST002</b> (error): <c>[SysTestMethod]</c> in a class that extends nothing. The framework
/// finds a test class through its base, so the build is clean and the runner reports no test.
/// The rule asks for no <c>extends</c> at all rather than for <c>extends SysTestCase</c>: most
/// shipped test classes reach <c>SysTestCase</c> through a chain (a test base of their own), and
/// following the chain needs the index.
/// </para>
/// <para>
/// <b>TST003</b> (warning): a <c>[SysTestMethod]</c> method whose body has no <c>assert…(</c>,
/// no <c>fail(</c> and no <c>parmExceptionExpected</c> / <c>parmFaultExpected</c>. Such a test
/// passes whatever the code does. A warning, because a test whose point is that the act does not
/// throw is legal. The trigger is the attribute, not a <c>test</c> name prefix (few shipped test
/// methods have one), and any <c>assert…(</c> counts, so domain helpers such as
/// <c>assertExpectedLines</c> are accepted.
/// </para>
/// <para>
/// Every scan runs on the masked source, so a name inside a string literal or a comment (the
/// SysTest framework itself logs the text <c>'SysTestMethod'</c>) fires nothing.
/// </para>
/// </remarks>
public static class TestClassRules
{
    private static readonly Regex TestMethodAttribute = new(
        @"\[[^\]]*\bSysTestMethod\b[^\]]*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClassHeader = new(
        @"^[ \t]*(?:(?:public|private|protected|internal|final|abstract|static)\s+)*class\s+(\w+)([^{]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex AssertionOrExpectation = new(
        @"\bassert\w*\s*\(|\bfail\s*\(|\bparmExceptionExpected\b|\bparmFaultExpected\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Appends TST001 to TST003 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var lines = code.Split('\n');
        var maskedLines = masked.Split('\n');
        CheckAssertExpectedException(lines, maskedLines, violations);
        if (!TestMethodAttribute.IsMatch(masked)) return;
        CheckTestClassWithoutBase(lines, masked, violations);
        CheckTestMethodsWithoutAssertion(lines, maskedLines, violations);
    }

    private static void CheckAssertExpectedException(string[] lines, string[] maskedLines, List<XppViolation> v)
    {
        for (var i = 0; i < maskedLines.Length; i++)
        {
            if (!Regex.IsMatch(maskedLines[i], @"\bassertExpectedException\s*\(", RegexOptions.IgnoreCase)) continue;
            v.Add(new XppViolation("TST001", "error", i + 1, Excerpt(lines, i),
                "There is no assertExpectedException in X++. Declare the expectation before the act: " +
                "this.parmExceptionExpected(true); then call the method that must throw. The framework fails " +
                "the test when the exception does not arrive."));
        }
    }

    private static void CheckTestClassWithoutBase(string[] lines, string masked, List<XppViolation> v)
    {
        // The header runs to the opening brace, so an extends clause on the next line is read too.
        var header = ClassHeader.Match(masked);
        if (!header.Success || Regex.IsMatch(header.Groups[2].Value, @"\bextends\b", RegexOptions.IgnoreCase)) return;
        var line = masked.AsSpan(0, header.Index).Count('\n');
        v.Add(new XppViolation("TST002", "error", line + 1, Excerpt(lines, line),
            $"Class {header.Groups[1].Value} has [SysTestMethod] methods but extends nothing, so the framework does " +
            "not see it as a test class: the build is clean and the runner reports no test. Add `extends SysTestCase` " +
            "(or a test base class that derives from it)."));
    }

    private static void CheckTestMethodsWithoutAssertion(string[] lines, string[] maskedLines, List<XppViolation> v)
    {
        for (var i = 0; i < maskedLines.Length; i++)
        {
            if (!TestMethodAttribute.IsMatch(maskedLines[i])) continue;

            // The signature is the next line that is not an attribute, a comment or blank.
            var j = i + 1;
            while (j < maskedLines.Length && (IsBlankOrComment(maskedLines[j]) || maskedLines[j].TrimStart().StartsWith('['))) j++;
            if (j >= maskedLines.Length) break;
            var name = Regex.Match(maskedLines[j], @"\b(\w+)\s*\(");
            if (!name.Success) continue;

            // The body, from the signature to its closing brace by depth.
            int depth = 0, end = j;
            var started = false;
            for (var k = j; k < maskedLines.Length; k++)
            {
                foreach (var ch in maskedLines[k])
                {
                    if (ch == '{') { depth++; started = true; }
                    else if (ch == '}') depth--;
                }
                end = k;
                if (started && depth <= 0) break;
            }

            var body = string.Join('\n', maskedLines[j..(end + 1)]);
            if (!AssertionOrExpectation.IsMatch(body))
            {
                v.Add(new XppViolation("TST003", "warning", j + 1, Excerpt(lines, j),
                    $"{name.Groups[1].Value} is a [SysTestMethod] that asserts nothing, so it passes whatever the code does. " +
                    "Add the assertion the test is for (any assert…() counts, a domain helper too), or " +
                    "this.parmExceptionExpected(true) when the point is that the call throws."));
            }
            i = end;
        }
    }

    // The masker keeps a comment's opening delimiter and blanks the rest, so a /// line reads as "//" and spaces.
    private static bool IsBlankOrComment(string maskedLine)
        => Regex.IsMatch(maskedLine, @"^[ \t\r]*(?://|/\*)?[ \t\r]*$");

    private static string Excerpt(string[] lines, int index)
    {
        var text = index < lines.Length ? lines[index].Trim() : "";
        return text.Length > 120 ? text[..120] : text;
    }
}
