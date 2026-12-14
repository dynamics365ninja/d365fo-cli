using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// COL002 — adding to or removing from a Set or Map inside the <c>moveNext()</c> loop of
/// an enumerator over that same collection.
/// </summary>
/// <remarks>
/// <para>
/// It compiles. At run time the enumerator no longer matches the collection: the loop skips or
/// repeats elements, or the next <c>moveNext()</c> throws. Collect the changes in a second
/// collection and apply them after the loop.
/// </para>
/// <para>
/// A warning, and narrow: the enumerator has to come from <c>coll.getEnumerator()</c> (or
/// <c>new ListEnumerator(coll)</c> and its Set and Map siblings) in the same method, the loop
/// has to be <c>while (en.moveNext())</c>, and the call in its body has to be <c>add</c> or
/// <c>remove</c> on the same variable (a Set's add and remove, a Map's remove). A loop that
/// assigns the variable again is left alone, and so are <c>Map.insert</c> (shipped code
/// replaces the value of the current key in place, which the enumerator survives) and
/// <c>List.addEnd</c> / <c>addStart</c> (shipped code appends to a list it is walking, on
/// purpose). Iterators (<c>more()</c> / <c>next()</c>) are not judged.
/// </para>
/// </remarks>
public static class CollectionMutationRules
{
    /// <summary>The rule id.</summary>
    public const string Rule = "COL002";

    /// <summary>Appends COL002 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        if (!Regex.IsMatch(masked, @"\bmoveNext\s*\(", RegexOptions.IgnoreCase)) return;
        var lines = code.Split('\n');

        foreach (Match loop in Regex.Matches(masked, @"\bwhile\s*\(\s*([A-Za-z_]\w*)\s*\.\s*moveNext\s*\(\s*\)\s*\)", RegexOptions.IgnoreCase))
        {
            var en = loop.Groups[1].Value;
            var collection = CollectionOf(masked, en, loop.Index);
            if (collection is null) continue;

            var (bodyStart, bodyEnd) = Body(masked, loop.Index + loop.Length);
            if (bodyStart < 0) continue;
            var body = masked[bodyStart..bodyEnd];
            var name = Regex.Escape(collection);
            if (Regex.IsMatch(body, $@"(?<![\w.]){name}\s*=(?!=)", RegexOptions.IgnoreCase)) continue;

            var mutation = Regex.Match(body, $@"(?<![\w.]){name}\s*\.\s*(add|remove)\s*\(", RegexOptions.IgnoreCase);
            if (!mutation.Success) continue;

            var line = LineNumber(masked, bodyStart + mutation.Index);
            var excerpt = line - 1 < lines.Length ? lines[line - 1].Trim() : mutation.Value;
            violations.Add(new XppViolation(Rule, "warning", line, excerpt.Length > 120 ? excerpt[..120] : excerpt,
                $"{collection}.{mutation.Groups[1].Value}() changes the collection that {en} is enumerating: the loop then " +
                "skips or repeats elements, or the next moveNext() fails. Collect the changes in a second List or Set " +
                "inside the loop and apply them to " + collection + " after it."));
        }
    }

    /// <summary>The collection variable <paramref name="en"/> was last made to enumerate, before <paramref name="before"/>.</summary>
    private static string? CollectionOf(string masked, string en, int before)
    {
        var name = Regex.Escape(en);
        var head = masked[MethodStart(masked, before)..before];
        // `en = coll.getEnumerator();`, `Enumerator en = coll.getEnumerator();`,
        // `en = new ListEnumerator(coll);` (Set/Map siblings).
        var pattern = $@"(?<![\w.]){name}\s*=\s*(?:([A-Za-z_]\w*)\s*\.\s*getEnumerator\s*\(\s*\)|new\s+(?:List|Set|Map)Enumerator\s*\(\s*([A-Za-z_]\w*)\s*\))";
        var matches = Regex.Matches(head, pattern, RegexOptions.IgnoreCase);
        if (matches.Count == 0) return null;
        var last = matches[^1];
        var collection = last.Groups[1].Success ? last.Groups[1].Value : last.Groups[2].Value;
        return Regex.IsMatch(collection, "^(?:this|super|element)$", RegexOptions.IgnoreCase) ? null : collection;
    }

    /// <summary>
    /// Where the method holding <paramref name="at"/> opens: the outermost enclosing brace whose
    /// header is a declaration (<c>… name(…)</c>). The start of the text when there is none.
    /// </summary>
    private static int MethodStart(string masked, int at)
    {
        var start = 0;
        var depth = 0;
        for (var i = at - 1; i >= 0; i--)
        {
            if (masked[i] == '}') depth++;
            else if (masked[i] == '{')
            {
                if (depth > 0) { depth--; continue; }
                var hs = masked.LastIndexOfAny([';', '{', '}'], Math.Max(0, i - 1)) + 1;
                var header = i > 0 ? masked[hs..i].TrimEnd() : "";
                if (header.EndsWith(')') && !Regex.IsMatch(header,
                        @"^\s*(?:if|while|for|switch|catch|using|changecompany|else)\b", RegexOptions.IgnoreCase))
                    start = i;
            }
        }
        return start;
    }

    /// <summary>The loop body after the header that ends at <paramref name="from"/>: a block or one statement.</summary>
    private static (int Start, int End) Body(string masked, int from)
    {
        var i = from;
        while (i < masked.Length && char.IsWhiteSpace(masked[i])) i++;
        if (i >= masked.Length) return (-1, -1);
        if (masked[i] != '{')
        {
            var semi = masked.IndexOf(';', i);
            return semi < 0 ? (-1, -1) : (i, semi);
        }
        var depth = 0;
        for (var j = i; j < masked.Length; j++)
        {
            if (masked[j] == '{') depth++;
            else if (masked[j] == '}' && --depth == 0) return (i, j);
        }
        return (-1, -1);
    }

    private static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
