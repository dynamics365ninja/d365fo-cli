using System.Text.RegularExpressions;
using D365FO.Core.Eval;

namespace D365FO.Core.Ops;

/// <summary>
/// The tests a caller asked for, split the way SysTestConsole needs them, and the check that each
/// one ran.
/// </summary>
/// <remarks>
/// <para>
/// The runner has two options. <c>/test:</c> takes class names. <c>/tst:</c>, which its help text
/// does not list, takes <c>Class.method</c> names. A <c>Class.method</c> in <c>/test:</c> is dropped
/// without a message and the runner exits 0, as is a class it does not know. In <c>/tst:</c> an
/// unknown method is a failed test, and an unknown class stops the run. With both options in one
/// call the runner does two runs that write the same result document, so the first is lost: classes
/// and methods need a call each. All of this was seen on SysTestConsole.17.0 (7.0.8199).
/// </para>
/// </remarks>
/// <param name="Classes">Whole classes, for <c>/test:</c>.</param>
/// <param name="Methods"><c>Class.method</c> names whose class is not in <paramref name="Classes"/>, for <c>/tst:</c>.</param>
/// <param name="Covered"><c>Class.method</c> names that run as part of a class in <paramref name="Classes"/>.</param>
public sealed record SysTestSelection(
    IReadOnlyList<string> Classes, IReadOnlyList<string> Methods, IReadOnlyList<string> Covered)
{
    /// <summary>Splits the requested names; a value may itself be a comma-separated list.</summary>
    public static SysTestSelection Parse(IEnumerable<string>? requested)
    {
        var names = (requested ?? [])
            .Where(v => v is not null)
            .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var classes = names.Where(n => !n.Contains('.')).ToList();
        var methods = names.Where(n => n.Contains('.')).ToLookup(n =>
            classes.Contains(n[..n.LastIndexOf('.')], StringComparer.OrdinalIgnoreCase));
        return new SysTestSelection(classes, methods[false].ToList(), methods[true].ToList());
    }

    /// <summary>Every requested name, classes first.</summary>
    public IReadOnlyList<string> All => [.. Classes, .. Methods, .. Covered];

    /// <summary>The requested names that <paramref name="results"/> has no test case for.</summary>
    public IReadOnlyList<string> NotIn(SysTestRunResults results) =>
        [.. Classes.Where(c => !results.Cases.Any(r => IsOfClass(r.Name, c))
                               && !results.SuitesWithCases.Contains(c, StringComparer.OrdinalIgnoreCase)),
         .. Methods.Concat(Covered).Where(m => !results.Cases.Any(r => IsMethod(r.Name, m)))];

    // A case is Class.method, Class[FeatureConfiguration].method, or either with #row at the end.
    private static bool IsOfClass(string caseName, string className) =>
        caseName.Length > className.Length
        && caseName.StartsWith(className, StringComparison.OrdinalIgnoreCase)
        && caseName[className.Length] is '.' or '[';

    private static bool IsMethod(string caseName, string method)
    {
        if (!method.Contains('[')) caseName = Regex.Replace(caseName, @"\[[^\]]*\]", "");
        return caseName.Equals(method, StringComparison.OrdinalIgnoreCase)
               || caseName.StartsWith(method + "#", StringComparison.OrdinalIgnoreCase);
    }
}
