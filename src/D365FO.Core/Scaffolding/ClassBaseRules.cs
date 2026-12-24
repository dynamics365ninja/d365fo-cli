using D365FO.Core.Extract;
using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// What the base class of a new class allows, read from the base's declaration in the index.
/// <c>generate class --extends</c> uses it to warn before it writes a class that does not compile.
/// </summary>
public static class ClassBaseRules
{
    /// <summary>
    /// The warning for a plain class written without a doc comment, or null when it has one. Only the
    /// caller knows what such a class is for, so the text is asked for rather than made up.
    /// </summary>
    public static string? MissingSummary(string? summary) => string.IsNullOrWhiteSpace(summary)
        ? "The class has no doc comment (BPXmlDocNoDocumentationComments). Pass a summary that says what the class is for."
        : null;

    /// <param name="repo">Index; the base class's AOT file is read through the path it holds. Null: no checks.</param>
    /// <param name="name">The new class.</param>
    /// <param name="extends">Its base class, or null.</param>
    /// <param name="isInternal">The new class is declared <c>internal</c>.</param>
    /// <param name="installTo">Model the new class goes into, or null when it is written with --out only.</param>
    /// <returns>One warning for each rule the new class breaks. Empty when the base is not in the index.</returns>
    public static IReadOnlyList<string> Check(
        MetadataRepository? repo, string name, string? extends, bool isInternal, string? installTo)
    {
        var warnings = new List<string>();
        if (repo is null || string.IsNullOrWhiteSpace(extends)) return warnings;
        var cls = Safe(() => repo.GetClassDetails(extends.Trim()));
        if (cls is null) return warnings;

        var facts = CocPlanner.ReadClassFacts(
            Safe(() => XppSourceReader.Read(cls.Class.SourcePath ?? string.Empty))?.Declaration);
        var baseModel = cls.Class.Model;

        if (facts.IsFinal || cls.Class.IsFinal)
            warnings.Add($"Base class '{extends}' is final, so '{name}' does not compile. Extend a class that is not final, or use Chain of Command (`d365fo generate coc {extends}`).");

        if (facts.IsInternal)
        {
            var otherModel = installTo is not null && !string.Equals(installTo, baseModel, StringComparison.OrdinalIgnoreCase);
            if (otherModel)
                warnings.Add($"Base class '{extends}' is internal in model '{baseModel}', so a class in model '{installTo}' cannot extend it.");
            else if (!isInternal)
                warnings.Add($"Base class '{extends}' is internal, so a public class cannot extend it. Pass --access internal.");
        }

        if (facts.InternalUseOnly)
            warnings.Add($"Base class '{extends}' is marked [InternalUseOnly]: extending it is unsupported and can break on any update.");
        return warnings;
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }
}
