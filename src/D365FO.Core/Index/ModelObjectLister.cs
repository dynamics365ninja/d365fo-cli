using System.Text.RegularExpressions;
using D365FO.Core.Extract;

namespace D365FO.Core.Index;

/// <summary>
/// <c>models objects</c>: every indexed object of one model, optionally of one kind, and with
/// <c>withMethods</c> each class's access modifier and its methods with their line counts.
/// </summary>
/// <remarks>
/// The index has no access modifier and no method sizes, so <c>withMethods</c> reads each class's
/// XML from the <c>SourcePath</c> the index records. A class whose file cannot be read is listed
/// with <c>sourceUnavailable</c> rather than dropped.
/// </remarks>
public static class ModelObjectLister
{
    /// <summary>One method of a class: its name and the number of lines of its source.</summary>
    public sealed record MethodSize(string Name, int Lines);

    /// <summary>One listed object.</summary>
    /// <param name="Kind">Object kind (see <see cref="MetadataRepository.ModelObjectKinds"/>).</param>
    /// <param name="Name">Object name.</param>
    /// <param name="Extends">Class or EDT: what it extends.</param>
    /// <param name="Detail">MenuItem: Display/Action/Output. Extension: the kind and object it extends.</param>
    /// <param name="Abstract">Class: true when abstract; null for other kinds.</param>
    /// <param name="Final">Class: true when final; null for other kinds.</param>
    /// <param name="Access">Class with methods asked for: public, internal, private or protected.</param>
    /// <param name="Methods">Class with methods asked for: its methods.</param>
    /// <param name="SourceUnavailable">Class with methods asked for: true when its XML could not be read.</param>
    public sealed record ModelObject(
        string Kind, string Name, string? Extends, string? Detail, bool? Abstract, bool? Final,
        string? Access, IReadOnlyList<MethodSize>? Methods, bool? SourceUnavailable);

    private static readonly Regex AccessWord = new(
        @"^\s*(?:\[[^\]]*\]\s*)*(?<words>(?:\w+\s+)*?)class\b", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>List the objects; a failure when the model or the kind is unknown.</summary>
    public static ToolResult<object> List(MetadataRepository repo, string model, string? kind, bool withMethods)
    {
        var known = repo.ListModels().FirstOrDefault(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
        if (known is null)
            return ToolResult<object>.Fail("MODEL_NOT_FOUND", $"Model '{model}' is not in the index.",
                "Run `d365fo models list` for the indexed models, or `d365fo index refresh --model <MODEL>`.");
        if (kind is not null && !MetadataRepository.ModelObjectKinds.Contains(kind, StringComparer.OrdinalIgnoreCase))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--kind '{kind}' is not a kind this lists.",
                $"Use one of: {string.Join(", ", MetadataRepository.ModelObjectKinds)}.");

        var items = repo.ListModelObjects(known.Name, kind).Select(r => Project(r, withMethods)).ToList();
        var counts = items.GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count());
        return ToolResult<object>.Success(new { model = known.Name, known.IsCustom, kind, withMethods, count = items.Count, counts, items });
    }

    private static ModelObject Project(MetadataRepository.ModelObjectRow row, bool withMethods)
    {
        var isClass = row.Kind == "Class";
        var extends = row.Kind is "Class" or "Edt" ? row.Detail : null;
        var detail = row.Kind is "Class" or "Edt" ? null : row.Detail;
        if (!isClass || !withMethods)
            return new ModelObject(row.Kind, row.Name, extends, detail,
                isClass ? row.IsAbstract : null, isClass ? row.IsFinal : null, null, null, null);

        var source = row.SourcePath is null ? null : XppSourceReader.Read(row.SourcePath);
        if (source is null)
            return new ModelObject(row.Kind, row.Name, extends, null, row.IsAbstract, row.IsFinal, null, null, true);
        var methods = source.Methods.Select(m => new MethodSize(m.Name, LineCount(m.Body))).ToList();
        return new ModelObject(row.Kind, row.Name, extends, null, row.IsAbstract, row.IsFinal,
            AccessOf(source.Declaration), methods, null);
    }

    /// <summary>
    /// The access modifier of a class declaration. A class with no modifier is public: that is
    /// the X++ default.
    /// </summary>
    internal static string AccessOf(string? declaration)
    {
        if (declaration is null) return "public";
        var match = AccessWord.Match(declaration);
        if (!match.Success) return "public";
        foreach (var word in match.Groups["words"].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var w = word.ToLowerInvariant();
            if (w is "public" or "internal" or "private" or "protected") return w;
        }
        return "public";
    }

    internal static int LineCount(string body)
    {
        var trimmed = body.Trim('\r', '\n');
        return trimmed.Length == 0 ? 0 : trimmed.Split('\n').Length;
    }
}
