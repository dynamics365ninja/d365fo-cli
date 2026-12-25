using System.Text.RegularExpressions;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// <c>analyze obsolete</c>: where a model's X++ still reaches for a class or method marked
/// <c>[SysObsolete]</c>, grouped by the obsolete member with its message, and what the model
/// itself marks obsolete.
/// </summary>
/// <remarks>
/// <para>
/// The obsolete set comes from the index (<c>ClassAttributes</c>), the uses from the model's
/// method bodies read from disk with comments and strings blanked. Three shapes are matched:
/// a reference to an obsolete class by name, <c>Class::method(</c> on an obsolete method, and
/// <c>x.method(</c>. A method is looked up as the compiler does, from the named class up its extends
/// chain to the first class that declares it. <c>x.method(</c> is pinned exactly when the receiver is <c>this</c> or a variable
/// whose declared type the method body names; otherwise it is reported as a name-only match,
/// and only when every declaration of that method name in the index is obsolete — so a call to
/// a common name such as <c>init</c> is never blamed on the one class that retired its own.
/// </para>
/// <para>
/// Code that is itself obsolete is skipped: a retired method calling another retired method is
/// not work for the model's owner. Table and form methods marked obsolete are not in the index,
/// and the result says so.
/// </para>
/// </remarks>
public static partial class ObsoleteAnalysis
{
    /// <summary>One use of an obsolete member.</summary>
    public sealed record Site(string Owner, string OwnerKind, string Method, int Line, string Text, string Match);

    /// <summary>The parsed attribute arguments.</summary>
    public sealed record Note(string? Message, bool Error);

    /// <summary>Run the analysis over <paramref name="model"/>.</summary>
    /// <param name="repo">Index.</param>
    /// <param name="model">Model whose code is searched.</param>
    /// <param name="limit">Most obsolete members listed (0 = all).</param>
    /// <param name="sitesPerTarget">Most use sites listed per member (0 = all).</param>
    /// <param name="includeNameOnly">
    /// Also report <c>x.method()</c> calls whose receiver type is unknown, pinned by the method name
    /// alone. Off by default: kernel classes are not in the index, so a form control's
    /// <c>setFocus()</c> looks like the one indexed class that retired its own.
    /// </param>
    public static ToolResult<object> Run(
        MetadataRepository repo, string? model, int limit = 50, int sitesPerTarget = 5, bool includeNameOnly = false)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(model))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <NAME>: the model whose code is checked for uses of obsolete classes and methods.");
        if (!ModelFilter.TryResolve(repo, model, out model, out var badModel)) return badModel!;

        var obsolete = repo.ListObsoleteMembers().Where(IsReallyObsolete).ToList();
        // Values carry the indexed spelling, so a use written in another case reports the declared name.
        var classes = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
        var methods = new Dictionary<(string Class, string Method), Target>(ClassMethodComparer.Instance);
        foreach (var o in obsolete)
        {
            if (o.MethodName is null) classes.TryAdd(o.ClassName, new Target(o.ClassName, o.Model, Parse(o.RawArgs)));
            else methods.TryAdd((o.ClassName, o.MethodName), new Target($"{o.ClassName}::{o.MethodName}", o.Model, Parse(o.RawArgs)));
        }
        // A bare name is matched in its declared case. X++ ignores case, but a variable is named
        // after its type in camelCase (SysTestProject sysTestProject), and every later use of the
        // variable is not another use of the class. Before :: a name can only be a type, so
        // static calls keep ignoring case.
        var classesByExactName = classes.Values.Where(t => !t.Key.Contains("::", StringComparison.Ordinal))
            .ToDictionary(t => t.Key, StringComparer.Ordinal);
        var byKey = classes.Values.Concat(methods.Values).ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);

        // A name every declaration of which is obsolete: `x.name()` can only reach one of them.
        var obsoleteByName = methods.Keys.GroupBy(k => k.Method, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(k => k.Class).ToList(), StringComparer.OrdinalIgnoreCase);
        var declared = repo.CountMethodDeclarations(obsoleteByName.Keys);
        var nameOnly = obsoleteByName
            .Where(kv => declared.TryGetValue(kv.Key, out var n) && n == kv.Value.Count)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        // The class that answers type.method(): the type itself or its nearest ancestor that declares it,
        // so an override that is not obsolete hides the obsolete method it overrides.
        var parents = repo.ListClassParents();
        var declaring = repo.ListClassesDeclaring(obsoleteByName.Keys).ToHashSet(ClassMethodComparer.Instance);
        Target? Answering(string type, string method)
        {
            if (!obsoleteByName.ContainsKey(method)) return null;
            var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var c = type; c is not null && walked.Add(c); c = parents.GetValueOrDefault(c))
            {
                if (methods.TryGetValue((c, method), out var target)) return target;
                if (declaring.Contains((c, method))) return null;
            }
            return null;
        }

        var corpus = ModelCodeCorpus.Read(repo, [model!]);
        // In an extension class, `this` is the class it extends.
        var extended = corpus.Methods
            .Where(m => m.OwnerKind == "class" && m.Method == "classDeclaration")
            .Select(m => (m.Owner, Of: ExtensionOfClass().Match(m.Code)))
            .Where(e => e.Of.Success)
            .GroupBy(e => e.Owner, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Of.Groups["cls"].Value, StringComparer.OrdinalIgnoreCase);
        // Member variables are declared once in the class declaration and typed for every method.
        var memberTypes = corpus.Methods
            .Where(m => m.Method == "classDeclaration")
            .GroupBy(m => (m.OwnerKind, m.Owner))
            .ToDictionary(g => g.Key, g => DeclaredTypes(g.First().Code));
        var sites = new Dictionary<string, List<Site>>(StringComparer.OrdinalIgnoreCase);
        var skippedObsoleteCode = 0;

        foreach (var m in corpus.Methods)
        {
            if (m.OwnerKind == "class"
                && (classes.ContainsKey(m.Owner) || methods.ContainsKey((m.Owner, m.Method))))
            {
                skippedObsoleteCode++;
                continue;
            }

            var code = m.Code;
            var types = DeclaredTypes(code);
            if (memberTypes.TryGetValue((m.OwnerKind, m.Owner), out var members))
                foreach (var (v, t) in members) types.TryAdd(v, t);
            var seen = new HashSet<(string, int)>();
            void Add(string target, int index, string match)
            {
                var line = ModelCodeCorpus.LineOf(code, index);
                if (!seen.Add((target, line))) return;
                if (!sites.TryGetValue(target, out var list)) sites[target] = list = [];
                list.Add(new Site(m.Owner, m.OwnerKind, m.Method, line, ModelCodeCorpus.LineText(m.Source, line), match));
            }

            if (classes.Count > 0)
                foreach (Match t in Identifier().Matches(code))
                    if (classesByExactName.TryGetValue(t.Value, out var cls) && !string.Equals(t.Value, m.Owner, StringComparison.OrdinalIgnoreCase))
                        Add(cls.Key, t.Index, "exact");

            foreach (Match s in StaticCall().Matches(code))
                if (Answering(s.Groups["cls"].Value, s.Groups["m"].Value) is { } hit)
                    Add(hit.Key, s.Groups["m"].Index, "exact");

            foreach (Match c in InstanceCall().Matches(code))
            {
                // No receiver group: a chained call, `a.b().c(`, whose receiver type is unknown.
                var receiver = c.Groups["recv"].Success ? c.Groups["recv"].Value : null;
                var name = c.Groups["m"].Value;
                string? type = receiver is null ? null
                    : string.Equals(receiver, "this", StringComparison.OrdinalIgnoreCase)
                        ? extended.GetValueOrDefault(m.Owner, m.Owner)
                    : types.TryGetValue(receiver, out var t) ? t
                    : GlobalVariables.TryGetValue(receiver, out var g) ? g : null;
                // The line of the method name: a chained call spans lines, and its receiver's
                // closing parenthesis is on the line before.
                var at = c.Groups["m"].Index;
                if (type is not null && Answering(type, name) is { } hit)
                    Add(hit.Key, at, "exact");
                else if (type is null && includeNameOnly && nameOnly.TryGetValue(name, out var owners))
                    foreach (var owner in owners)
                        Add(methods[(owner, name)].Key, at, "name-only");
            }
        }

        var targets = sites
            .Select(kv =>
            {
                var t = byKey[kv.Key];
                return new
                {
                    target = kv.Key,
                    kind = kv.Key.Contains("::", StringComparison.Ordinal) ? "method" : "class",
                    declaredIn = t.Model,
                    message = t.Note.Message,
                    error = t.Note.Error,
                    uses = kv.Value.Count,
                    nameOnly = kv.Value.All(s => s.Match == "name-only") ? true : (bool?)null,
                    sites = (sitesPerTarget > 0 ? kv.Value.Take(sitesPerTarget) : kv.Value).ToList(),
                };
            })
            .OrderByDescending(t => t.error)
            .ThenBy(t => t.nameOnly == true)
            .ThenByDescending(t => t.uses)
            .ThenBy(t => t.target, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ownDeclared = obsolete
            .Where(o => string.Equals(o.Model, model, StringComparison.OrdinalIgnoreCase))
            .Select(o =>
            {
                var target = o.MethodName is null ? o.ClassName : $"{o.ClassName}::{o.MethodName}";
                var note = Parse(o.RawArgs);
                return new
                {
                    target,
                    message = note.Message,
                    error = note.Error,
                    usesInModel = sites.TryGetValue(target, out var s) ? s.Count : 0,
                };
            })
            .ToList();

        var warnings = new List<string>();
        if (corpus.Caveat is { } caveat) warnings.Add(caveat);
        // The obsolete set holds indexed models only: without the models the code calls, no finding is not a clean bill.
        var references = ModelReferenceMap.Read(repo);
        if (!references.Known(model!))
            warnings.Add($"What {model} references is not known (no descriptor could be read). Obsolete classes and methods of a model "
                         + "the index does not hold are not reported.");
        else if (references.NotIndexed(model!) is { Count: > 0 } missing)
            warnings.Add($"{model} references {string.Join(", ", missing)}, which the index does not hold. Uses of their obsolete classes "
                         + "and methods are not reported: index them for a full answer.");
        return ToolResult<object>.Success(new
        {
            model,
            coverage = corpus.Coverage,
            obsoleteIndexed = new { classes = classes.Count, methods = methods.Count },
            summary = new
            {
                targets = targets.Count,
                uses = targets.Sum(t => t.uses),
                errorTargets = targets.Count(t => t.error),
                skippedObsoleteCode,
            },
            total = targets.Count,
            truncated = limit > 0 && targets.Count > limit ? true : (bool?)null,
            targets = limit > 0 ? targets.Take(limit).ToList() : targets,
            declared = ownDeclared,
            note = "error = the attribute's second argument is true, so the use is a compile error, not a warning. "
                 + (includeNameOnly
                     ? "nameOnly = the receiver's type is unknown and the call is pinned on this member only because every "
                       + "indexed method of that name is obsolete; kernel classes are not indexed, so check these. "
                     : "Calls whose receiver type is unknown are left out; pass --include-name-only to pin them by method name. ")
                 + "Table and form methods are not in the obsolete set: the index records attributes for classes only. "
                 + "Neither is a member whose SysObsolete shares its brackets with another attribute, such as [DataMember, SysObsolete(...)].",
        }, warnings.Count == 0 ? null : warnings);
    }

    /// <summary>
    /// False for a "class-level" row that is really an attribute on a member of the declaration
    /// block — a constant or a field — which the index records against the class. Decided from
    /// the class's file: the attribute must come before the <c>class</c> keyword. A file that
    /// cannot be read keeps the row.
    /// </summary>
    private static bool IsReallyObsolete(MetadataRepository.ObsoleteMember o)
    {
        if (o.MethodName is not null || o.SourcePath is not { Length: > 0 } path) return true;
        var declaration = Extract.XppSourceReader.Read(path)?.Declaration;
        if (declaration is null) return true;
        var masked = ModelCodeCorpus.Mask(declaration);
        var header = ClassKeyword().Match(masked);
        return header.Success && SysObsoleteWord().IsMatch(masked[..header.Index]);
    }

    /// <summary>Message (the first string argument) and error flag (a <c>true</c> argument) of the attribute.</summary>
    public static Note Parse(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs)) return new Note(null, false);
        var text = QuotedText().Match(rawArgs);
        var message = text.Success ? (text.Groups["d"].Success ? text.Groups["d"].Value : text.Groups["s"].Value) : null;
        var rest = text.Success ? rawArgs.Remove(text.Index, text.Length) : rawArgs;
        return new Note(message, TrueWord().IsMatch(rest));
    }

    /// <summary>Local variables and parameters with their declared type: <c>CustTable custTable;</c>, <c>(Args _args)</c>.</summary>
    internal static Dictionary<string, string> DeclaredTypes(string code)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match d in Declaration().Matches(code))
        {
            var type = d.Groups["type"].Value;
            if (Keywords.Contains(type)) continue;
            map.TryAdd(d.Groups["var"].Value, type);
        }
        return map;
    }

    /// <summary>An obsolete member: <c>Class</c> or <c>Class::method</c> as indexed, its model and note.</summary>
    private sealed record Target(string Key, string Model, Note Note);

    /// <summary>The X++ global variables and the class each one is an instance of.</summary>
    private static readonly Dictionary<string, string> GlobalVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["infolog"] = "Info",
        ["appl"] = "Application",
        ["classFactory"] = "ClassFactory",
    };

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "return", "new", "throw", "case", "else", "select", "while", "if", "for", "next", "print",
        "public", "private", "protected", "internal", "static", "final", "void", "var",
    };

    private sealed class ClassMethodComparer : IEqualityComparer<(string Class, string Method)>
    {
        public static readonly ClassMethodComparer Instance = new();
        public bool Equals((string Class, string Method) x, (string Class, string Method) y) =>
            string.Equals(x.Class, y.Class, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Method, y.Method, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Class, string Method) o) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(o.Class), StringComparer.OrdinalIgnoreCase.GetHashCode(o.Method));
    }

    // Not after '.': System.Web and using Microsoft.Foo.Flighting name namespaces, not the class.
    // Not after '#': a macro, #define.Name(…), is not code.
    [GeneratedRegex(@"(?<![.#\w])[A-Za-z_]\w*\b")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\b(?:class|interface)\s+[A-Za-z_]\w*", RegexOptions.IgnoreCase)]
    private static partial Regex ClassKeyword();

    [GeneratedRegex(@"\[\s*SysObsolete(?:Attribute)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex SysObsoleteWord();

    [GeneratedRegex(@"\bExtensionOf(?:Attribute)?\s*\(\s*classStr\s*\(\s*(?<cls>[A-Za-z_]\w*)", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionOfClass();

    [GeneratedRegex(@"(?<![.#\w])(?<cls>[A-Za-z_]\w*)\s*::\s*(?<m>[A-Za-z_]\w*)\s*\(")]
    private static partial Regex StaticCall();

    [GeneratedRegex(@"(?:(?<![#\w])(?<recv>[A-Za-z_]\w*)|\))\s*\.\s*(?<m>[A-Za-z_]\w*)\s*\(")]
    private static partial Regex InstanceCall();

    [GeneratedRegex(@"(?<![\w.])(?<type>[A-Za-z_]\w*)\s+(?<var>[A-Za-z_]\w*)\s*(?=[;=,)])")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"""(?<d>[^""]*)""|'(?<s>[^']*)'")]
    private static partial Regex QuotedText();

    [GeneratedRegex(@"\btrue\b", RegexOptions.IgnoreCase)]
    private static partial Regex TrueWord();
}
