using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: an anytype value passed straight to a Newtonsoft JObject or JArray.</summary>
    public const string JObjectAddAnytype = "jobject-add-anytype";

    // The AOT folders whose files carry X++ methods.
    private static readonly string[] JsonMethodFolders = ["AxClass", "AxTable", "AxForm", "AxMap", "AxView", "AxDataEntityView"];

    /// <summary>
    /// <c>jobject-add-anytype</c>: <c>JObject.Add(name, value)</c>, or <c>set_Item</c> on a
    /// <c>JObject</c> or <c>JArray</c>, called with an anytype value, such as
    /// <c>obj.Add('id', conPeek(ids, i))</c>. Those parameters are typed <c>JToken</c>. The compiler
    /// turns a typed <c>str</c> or <c>int</c> into a <c>JValue</c>, but passes an anytype through as
    /// the boxed CLR value, so the call compiles clean and fails at run time with "Unable to cast
    /// object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'".
    /// </summary>
    /// <remarks>
    /// A value counts as anytype when the whole argument is a <c>conPeek(…)</c> call, a
    /// <c>current()</c>, <c>currentKey()</c> or <c>currentValue()</c> call on a declared
    /// <c>SetEnumerator</c>, <c>MapEnumerator</c> or <c>ListEnumerator</c>, a <c>value()</c> or
    /// <c>key()</c> call on a declared <c>SetIterator</c>, <c>MapIterator</c> or <c>ListIterator</c>,
    /// or a variable declared <c>anytype</c>. The receiver must be declared <c>JObject</c> or
    /// <c>JArray</c> in the method or its class, so <c>Set.add(conPeek(…))</c> is not reported.
    /// A wrapped value (<c>any2Str(conPeek(…))</c>) is typed and is not reported either.
    /// <c>JArray.Add(value)</c> and <c>JObject.Add(content)</c> are not reported: both also take
    /// <c>object</c> (<c>JContainer.Add</c>), which wraps the value. Three shipped methods pass an
    /// enumerator's <c>current()</c> to <c>JArray.Add</c>.
    /// </remarks>
    public static IReadOnlyList<LintHit> JsonAddsOfAnytype(IEnumerable<(string Model, string ModelDir)> models)
    {
        var hits = new List<LintHit>();
        foreach (var (model, dir) in models)
        {
            foreach (var folderName in JsonMethodFolders)
            {
                var folder = Path.Combine(dir, folderName);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
                {
                    string text;
                    try { text = File.ReadAllText(file); }
                    catch { continue; }
                    // Cheap pre-filter: only a file that names one of the types can declare a receiver.
                    if (text.IndexOf("JObject", StringComparison.OrdinalIgnoreCase) < 0
                        && text.IndexOf("JArray", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    XElement root;
                    try { root = XElement.Parse(text); }
                    catch { continue; }
                    var objectName = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim()
                                     ?? Path.GetFileNameWithoutExtension(file);
                    foreach (var (method, line, detail) in FindJsonAddsOfAnytype(root))
                        hits.Add(new LintHit($"{objectName}::{method}", model, $"line {line}: {detail}"));
                }
            }
        }
        return hits;
    }

    /// <summary>
    /// The anytype values passed to a JObject or JArray in one AOT file, as the method, the line in
    /// that method and what to do.
    /// </summary>
    public static IEnumerable<(string Method, int Line, string Detail)> FindJsonAddsOfAnytype(XElement root)
    {
        // The class declaration (and a form's classDeclaration method) declares the fields every
        // method sees.
        var classScope = new List<string>();
        foreach (var e in root.Descendants())
        {
            if (e.Name.LocalName == "Declaration") classScope.Add(Blank(e.Value));
            else if (e.Name.LocalName == "Method" && MethodName(e).Equals("classDeclaration", StringComparison.OrdinalIgnoreCase)
                     && e.Elements().FirstOrDefault(s => s.Name.LocalName == "Source") is { } src)
                classScope.Add(Blank(src.Value));
        }
        var classTypes = DeclaredTypes(classScope);

        foreach (var method in root.Descendants().Where(e => e.Name.LocalName == "Method"))
        {
            var source = method.Elements().FirstOrDefault(e => e.Name.LocalName == "Source")?.Value;
            if (source is null) continue;
            var code = Blank(source);
            var types = new Dictionary<string, string>(classTypes, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in DeclaredTypes([code])) types[kv.Key] = kv.Value;
            if (!types.Values.Any(t => t is "JObject" or "JArray")) continue;

            foreach (Match call in JsonAddCall().Matches(code))
            {
                var receiver = call.Groups["recv"].Value;
                if (!types.TryGetValue(receiver, out var receiverType) || receiverType is not ("JObject" or "JArray")) continue;
                var member = call.Groups["member"].Value;
                if (receiverType == "JArray" && !member.Equals("set_Item", StringComparison.OrdinalIgnoreCase)) continue;
                var args = Arguments(code, call.Index + call.Length);
                if (args is null) continue;
                // JObject.Add(name, value) and set_Item(key, value) take a JToken. A one-argument
                // Add (JArray.Add, JObject.Add(content)) also takes object and wraps an anytype.
                if (args.Count != 2) continue;
                var value = args[^1].Trim();
                if (AnytypeSource(value, types) is not { } what) continue;
                var line = code[..call.Index].Count(c => c == '\n') + 1;
                yield return (OwnerPath(method), line,
                    $"{receiver}.{member}(…) gets {what}, an anytype. It compiles, but fails at run time with "
                    + "\"Unable to cast object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'\": the compiler "
                    + "converts only a typed value to a JValue. Assign it to a typed local first "
                    + $"(`str value = {Shorten(value)}; {receiver}.{member}(…, value);`).");
            }
        }
    }

    /// <summary>What makes <paramref name="value"/> an anytype, or null when it is typed.</summary>
    private static string? AnytypeSource(string value, IReadOnlyDictionary<string, string> types)
    {
        if (ConPeekCall().Match(value) is { Success: true } peek && ClosesAtEnd(value, peek.Length - 1)) return "conPeek(…)";
        if (EnumeratorCall().Match(value) is { Success: true } en
            && types.TryGetValue(en.Groups["recv"].Value, out var t))
        {
            var member = en.Groups["member"].Value.ToLowerInvariant();
            var isEnumerator = t.EndsWith("Enumerator", StringComparison.Ordinal);
            if (isEnumerator && member is "current" or "currentkey" or "currentvalue") return $"{t}.{en.Groups["member"].Value}()";
            if (!isEnumerator && t.EndsWith("Iterator", StringComparison.Ordinal) && member is "value" or "key")
                return $"{t}.{en.Groups["member"].Value}()";
        }
        if (Identifier().IsMatch(value) && types.TryGetValue(value, out var vt) && vt == "anytype") return $"'{value}'";
        return null;
    }

    // True when the parenthesis opened at the end of the matched prefix closes on the last character.
    private static bool ClosesAtEnd(string value, int open)
    {
        var depth = 0;
        for (var i = open; i < value.Length; i++)
        {
            if (value[i] == '(') depth++;
            else if (value[i] == ')' && --depth == 0) return i == value.Length - 1;
        }
        return false;
    }

    /// <summary>
    /// The arguments of the call whose open parenthesis ends at <paramref name="start"/>, split at
    /// the commas of that level, or null when the parentheses do not close.
    /// </summary>
    private static List<string>? Arguments(string code, int start)
    {
        var args = new List<string>();
        var depth = 1;
        var from = start;
        for (var i = start; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (--depth == 0)
                {
                    args.Add(code[from..i]);
                    return args.Count == 1 && args[0].Trim().Length == 0 ? [] : args;
                }
            }
            else if (c == ',' && depth == 1)
            {
                args.Add(code[from..i]);
                from = i + 1;
            }
        }
        return null;
    }

    /// <summary>
    /// The variables and parameters <paramref name="sources"/> declare with a type this rule cares
    /// about, keyed by name, mapped to the type.
    /// </summary>
    private static Dictionary<string, string> DeclaredTypes(IEnumerable<string> sources)
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in sources)
        {
            foreach (Match m in TypedDeclaration().Matches(code))
            {
                var type = Canonical(m.Groups["type"].Value);
                // `JObject a, b = new JObject();` declares both. A parameter list stops at the
                // first piece that is not a bare name.
                foreach (var piece in SplitTopLevel(m.Groups["rest"].Value))
                {
                    var name = DeclaredName().Match(piece);
                    if (!name.Success) break;
                    types[name.Groups[1].Value] = type;
                }
            }
            foreach (Match m in VarDeclaration().Matches(code))
                types[m.Groups["name"].Value] = Canonical(m.Groups["type"].Value);
        }
        return types;
    }

    private static string Canonical(string type)
    {
        var last = type[(type.LastIndexOf('.') + 1)..];
        foreach (var known in JsonRuleTypes)
            if (known.Equals(last, StringComparison.OrdinalIgnoreCase)) return known;
        return last;
    }

    private static readonly string[] JsonRuleTypes =
    [
        "JObject", "JArray", "anytype",
        "SetEnumerator", "MapEnumerator", "ListEnumerator", "SetIterator", "MapIterator", "ListIterator",
    ];

    private static IEnumerable<string> SplitTopLevel(string text)
    {
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            else if (c == ',' && depth == 0)
            {
                yield return text[from..i];
                from = i + 1;
            }
        }
        yield return text[from..];
    }

    private static string MethodName(XElement method)
        => method.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim() ?? "?";

    /// <summary>
    /// A method's name with the controls or data sources that hold it on a form
    /// (<c>Grid.Button.clicked</c>), or just its name on a class.
    /// </summary>
    private static string OwnerPath(XElement method)
    {
        var parts = new List<string> { MethodName(method) };
        for (var e = method.Parent; e?.Parent is not null; e = e.Parent)
        {
            if (e.Name.LocalName is "Methods" or "Controls" or "DataSources" or "Fields" or "SourceCode") continue;
            if (e.Parent?.Parent is null) break; // the root object, named by the target already
            if (e.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value.Trim() is { Length: > 0 } name)
                parts.Insert(0, name);
        }
        return string.Join('.', parts);
    }

    private static string Shorten(string value)
    {
        var flat = Regex.Replace(value, @"\s+", " ");
        return flat.Length <= 40 ? flat : flat[..37] + "...";
    }

    // Comments become spaces and string literals keep their quotes with blank contents, so that a
    // comma, parenthesis or type name inside either does not count, and lines keep their numbers.
    private static string Blank(string source)
        => CommentsAndStrings().Replace(source, m =>
        {
            var s = m.Value;
            if (s.StartsWith('"') || s.StartsWith('\'')) return s[0] + new string(' ', s.Length - 2) + s[^1];
            return new string(s.Select(c => c == '\n' ? '\n' : ' ').ToArray());
        });

    [GeneratedRegex(@"(?<!\w)(?<recv>\w+)\s*\.\s*(?<member>Add|set_Item)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex JsonAddCall();

    [GeneratedRegex(@"^(?:Global\s*::\s*)?conPeek\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex ConPeekCall();

    [GeneratedRegex(@"^(?<recv>\w+)\s*\.\s*(?<member>current|currentKey|currentValue|value|key)\s*\(\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex EnumeratorCall();

    [GeneratedRegex(@"^\w+$")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"(?<![\w.])(?<type>(?:Newtonsoft\.Json\.Linq\.)?(?:JObject|JArray)|anytype|SetEnumerator|MapEnumerator|ListEnumerator|SetIterator|MapIterator|ListIterator)\s+(?<rest>\w[^;)]*)", RegexOptions.IgnoreCase)]
    private static partial Regex TypedDeclaration();

    [GeneratedRegex(@"^\s*(\w+)\s*(?:=|$)")]
    private static partial Regex DeclaredName();

    [GeneratedRegex(@"\bvar\s+(?<name>\w+)\s*=\s*new\s+(?<type>(?:Newtonsoft\.Json\.Linq\.)?(?:JObject|JArray))\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex VarDeclaration();
}
