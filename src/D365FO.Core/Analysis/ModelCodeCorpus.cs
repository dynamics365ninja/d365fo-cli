using System.Text.RegularExpressions;
using D365FO.Core.Extract;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// The X++ method bodies of one or more models, read from the XML files the index points at,
/// with comments and string literals blanked out so a name in a comment or a message is not
/// read as a use.
/// </summary>
/// <remarks>
/// Shared by the model-wide code analyses (<c>analyze obsolete</c>, <c>analyze calls</c>,
/// <c>analyze unused</c>, <c>analyze extension-health</c>). It reads from disk rather than from
/// the opt-in source index, so it answers on any index that recorded source paths, and it
/// counts the files it could not open: an analysis over a corpus it did not read says so
/// instead of reporting an empty result as a fact.
/// </remarks>
public static partial class ModelCodeCorpus
{
    /// <summary>One method body.</summary>
    /// <param name="OwnerKind">class | table | form | data-entity | view | map | query.</param>
    /// <param name="Owner">The object that declares the method.</param>
    /// <param name="Model">The owner's model.</param>
    /// <param name="Method">Method name; <c>classDeclaration</c> for the declaration block.</param>
    /// <param name="Path">The owner's XML file.</param>
    /// <param name="Source">The body as written.</param>
    /// <param name="Code">The body with comments and string literals blanked, same length and line breaks.</param>
    public sealed record CodeMethod(
        string OwnerKind, string Owner, string Model, string Method, string Path, string Source, string Code);

    /// <summary>What was read, and how much of it could not be.</summary>
    /// <param name="Methods">Every method body read.</param>
    /// <param name="Models">The models asked for.</param>
    /// <param name="FilesRead">XML files opened and parsed.</param>
    /// <param name="FilesUnreadable">Objects whose file was missing, unrecorded or would not parse.</param>
    /// <param name="Unreadable">Up to <see cref="UnreadableListCap"/> of them, as <c>kind:Name</c>.</param>
    public sealed record Corpus(
        IReadOnlyList<CodeMethod> Methods, IReadOnlyList<string> Models,
        int FilesRead, int FilesUnreadable, IReadOnlyList<string> Unreadable)
    {
        /// <summary>True when nothing could be read: every answer drawn from it is empty by blindness.</summary>
        public bool Blind => FilesRead == 0 && FilesUnreadable > 0;

        /// <summary>Why an empty answer from this corpus is not evidence of absence, when it is not.</summary>
        public string? Caveat => FilesUnreadable == 0
            ? null
            : Blind
                ? $"No source file of {string.Join(", ", Models)} could be read ({FilesUnreadable} objects): the index was built on another "
                  + "machine or the packages moved. Nothing below is evidence of absence. Run `d365fo index refresh` here."
                : $"{FilesUnreadable} of {FilesRead + FilesUnreadable} source files could not be read, so the answer may miss uses in them.";

        /// <summary>The coverage block every analysis reports.</summary>
        public object Coverage => new
        {
            models = Models,
            filesRead = FilesRead,
            filesUnreadable = FilesUnreadable,
            unreadable = Unreadable.Count == 0 ? null : Unreadable,
            methods = Methods.Count,
        };
    }

    /// <summary>How many unreadable objects a corpus names; the rest are a count.</summary>
    public const int UnreadableListCap = 20;

    /// <summary>Read the method bodies of <paramref name="models"/>.</summary>
    /// <param name="repo">Index that names the objects and their files.</param>
    /// <param name="models">Models to read.</param>
    /// <param name="kinds">Owner kinds to read; null for every kind that carries X++.</param>
    public static Corpus Read(MetadataRepository repo, IReadOnlyList<string> models, IEnumerable<string>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(models);
        var files = repo.ListModelSourceFiles(models, kinds);

        var methods = new System.Collections.Concurrent.ConcurrentBag<CodeMethod>();
        var unreadable = new System.Collections.Concurrent.ConcurrentBag<string>();
        var read = 0;
        Parallel.ForEach(files, f =>
        {
            var src = f.SourcePath is { Length: > 0 } p ? XppSourceReader.Read(p) : null;
            if (src is null)
            {
                unreadable.Add($"{f.Kind}:{f.Name}");
                return;
            }
            Interlocked.Increment(ref read);
            if (src.Declaration is { Length: > 0 } decl)
                methods.Add(new CodeMethod(f.Kind, f.Name, f.Model, "classDeclaration", src.Path, decl, Mask(decl)));
            foreach (var m in src.Methods)
                methods.Add(new CodeMethod(f.Kind, f.Name, f.Model, m.Name, src.Path, m.Body, Mask(m.Body)));
        });

        var sorted = methods
            .OrderBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Owner, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Method, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var missing = unreadable.Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new Corpus(sorted, models, read, missing.Count, missing.Take(UnreadableListCap).ToList());
    }

    /// <summary>
    /// <paramref name="source"/> with every comment and string literal replaced by spaces. Line
    /// breaks are kept, so an offset into the result is the same line and column in the source.
    /// </summary>
    public static string Mask(string source)
    {
        if (string.IsNullOrEmpty(source)) return source ?? string.Empty;
        return CommentsAndStrings().Replace(source, m =>
        {
            var chars = m.Value.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (chars[i] != '\n' && chars[i] != '\r') chars[i] = ' ';
            return new string(chars);
        });
    }

    /// <summary>1-based line of <paramref name="index"/> in <paramref name="text"/>.</summary>
    public static int LineOf(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    /// <summary>The trimmed source line <paramref name="line"/> (1-based) of <paramref name="text"/>.</summary>
    public static string LineText(string text, int line)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Split('\n');
        return line >= 1 && line <= lines.Length ? lines[line - 1].Trim() : string.Empty;
    }

    // One pass, left to right, so that "//" inside a string is not a comment and a quote inside a
    // comment does not open a string. A verbatim @"..." string doubles its quotes.
    [GeneratedRegex(@"//[^\n]*|/\*.*?\*/|@""(?:[^""]|"""")*""|""(?:[^""\\\r\n]|\\.)*""|'(?:[^'\\\r\n]|\\.)*'", RegexOptions.Singleline)]
    private static partial Regex CommentsAndStrings();
}
