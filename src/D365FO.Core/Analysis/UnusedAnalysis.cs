using System.Text.RegularExpressions;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// <c>analyze unused</c>: the classes and class methods of a model that nothing appears to
/// reach — no X++ in the model or in the models that depend on it names them, and no metadata
/// points at them. Report only: it changes nothing.
/// </summary>
/// <remarks>
/// <para>
/// The test is by name, which errs on the side of "used": a method called <c>validate</c> is
/// kept alive by every other <c>validate</c> call in the corpus. A name that appears nowhere but
/// in its own declaration is what is reported. That makes the false positives the ones that
/// matter — code reached without its name being written — and those are excluded outright or
/// marked <c>confidence: low</c>:
/// </para>
/// <list type="bullet">
/// <item>Excluded: Chain-of-Command classes and their methods, event handlers and any method with an
/// attribute (the framework calls them), overrides of a method an ancestor declares, methods an
/// implemented interface declares, framework entry points (<c>main</c>, <c>new</c>, <c>run</c>,
/// <c>pack</c>, …), SysTest classes, and classes any metadata references (menu items, extends,
/// security, services, …).</item>
/// <item>Low confidence: a class that extends a class or implements an interface from another model,
/// or carries an attribute, since plug-in factories, workflow templates and attribute-driven discovery
/// construct classes by name; a class with a static <c>main</c>, which <c>SysClassRunner</c> runs from
/// the URL; and a method whose class has an ancestor or interface the index does not know.</item>
/// </list>
/// </remarks>
public static partial class UnusedAnalysis
{
    /// <summary>More dependent models than this are not read; the answer says so.</summary>
    public const int DependentModelCap = 25;

    /// <summary>Method names the runtime or a framework base calls without the code naming them.</summary>
    private static readonly HashSet<string> EntryPoints = new(StringComparer.OrdinalIgnoreCase)
    {
        "classDeclaration", "new", "main", "construct", "finalize", "run", "runOperation", "pack", "unpack",
        "canGoBatch", "canGoBatchJournal", "caption", "description", "dialog", "getFromDialog", "validate",
        "initParmDefault", "parmClassName", "parmMethodName", "isRetryable", "canRunInNewSession",
        "setUp", "tearDown", "setUpTestCase", "tearDownTestCase", "toString", "equals", "hashCode",
    };

    /// <summary>Run the analysis over <paramref name="model"/>.</summary>
    /// <param name="repo">Index.</param>
    /// <param name="model">Model whose classes and methods are checked.</param>
    /// <param name="includeLow">List the low-confidence candidates too.</param>
    /// <param name="limit">Most classes and most methods listed (0 = all).</param>
    public static ToolResult<object> Run(MetadataRepository repo, string? model, bool includeLow = false, int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(model))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <NAME>: the model whose classes and methods are checked for uses.");
        if (!ModelFilter.TryResolve(repo, model, out model, out var badModel)) return badModel!;

        // The corpus: the model and the models that depend on it, which are the only code that can call it.
        var dependencies = repo.GetModelDependencies(model!);
        var references = ModelReferenceMap.Read(repo);
        var readable = references.DependentsOf(model!);
        var warnings = new List<string>();
        // A model the checked one references cannot reference it back, so its own references do not matter here.
        var unread = references.Unread.Where(m => !references.References(m, model!) && !references.References(model!, m)
                                                  && !string.Equals(m, model, StringComparison.OrdinalIgnoreCase)).ToList();
        if (unread.Count > 0)
            warnings.Add($"What these models reference is not known (no descriptor could be read), so their code was not searched: {string.Join(", ", unread)}.");
        var skipped = 0;
        if (readable.Count > DependentModelCap)
        {
            skipped = readable.Count - DependentModelCap;
            warnings.Add($"{readable.Count} indexed models depend on {model}. The first {DependentModelCap} were searched, so uses in the "
                         + $"other {skipped} are not seen and a candidate may be used there. This command is meant for a model few others depend on.");
            readable = readable.Take(DependentModelCap).ToList();
        }
        // A standard model is called from packages the index may not hold, and a model whose
        // descriptor was not read has no recorded dependents at all: either way the corpus is short.
        if (dependencies?.Model.IsCustom == false)
            warnings.Add($"{model} is not a custom model. Standard code is called from packages the index may not hold, "
                         + "so a candidate may be used there. This command is meant for your own models.");
        else if (readable.Count == 0)
            warnings.Add($"No indexed model depends on {model}, so only its own X++ was searched. If other models call it, "
                         + "index them first.");
        var corpus = ModelCodeCorpus.Read(repo, [model!, .. readable]);
        if (corpus.Caveat is { } caveat) warnings.Add(caveat);
        // Blind, every class would look unused. Say nothing rather than list them all.
        if (corpus.Blind)
            return ToolResult<object>.Success(new
            {
                model,
                searched = new { models = corpus.Models, dependentsNotSearched = skipped },
                coverage = corpus.Coverage,
                summary = new { classes = 0, methods = 0 },
                classes = Array.Empty<object>(),
                methods = Array.Empty<object>(),
            }, warnings);

        // Identifier counts, overall and per method, so a name's own declaration can be taken out.
        var total = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byOwner = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var byMethod = new Dictionary<(string Owner, string Method), Dictionary<string, int>>();
        foreach (var m in corpus.Methods)
        {
            var own = m.OwnerKind == "class" && string.Equals(m.Model, model, StringComparison.OrdinalIgnoreCase);
            Dictionary<string, int>? ownerCounts = null, methodCounts = null;
            if (own)
            {
                if (!byOwner.TryGetValue(m.Owner, out ownerCounts)) byOwner[m.Owner] = ownerCounts = new(StringComparer.OrdinalIgnoreCase);
                var key = (m.Owner.ToLowerInvariant(), m.Method.ToLowerInvariant());
                if (!byMethod.TryGetValue(key, out methodCounts)) byMethod[key] = methodCounts = new(StringComparer.OrdinalIgnoreCase);
            }
            foreach (Match t in Identifier().Matches(m.Code))
            {
                total[t.Value] = total.GetValueOrDefault(t.Value) + 1;
                if (ownerCounts is not null) ownerCounts[t.Value] = ownerCounts.GetValueOrDefault(t.Value) + 1;
                if (methodCounts is not null) methodCounts[t.Value] = methodCounts.GetValueOrDefault(t.Value) + 1;
            }
        }

        var bases = repo.ListClassBases();
        var methods = repo.ListClassMethods(model!);
        // The index records no attribute that shares its brackets with another ([DataMember, SysObsolete]),
        // so the attributes above each declaration are read from the source as well.
        var attributes = repo.ListClassAttributes(model!)
            .Concat(corpus.Methods
                .Where(m => m.OwnerKind == "class" && string.Equals(m.Model, model, StringComparison.OrdinalIgnoreCase))
                .SelectMany(m => LeadingAttributes(m.Code).Select(a =>
                    new MetadataRepository.ClassAttributeRow(m.Owner, m.Method == "classDeclaration" ? null : m.Method, a))))
            .Distinct()
            .ToList();
        var classAttrs = attributes.Where(a => a.MethodName is null)
            .ToLookup(a => a.ClassName, a => a.AttributeName, StringComparer.OrdinalIgnoreCase);
        var methodAttrs = attributes.Where(a => a.MethodName is not null)
            .Select(a => (a.ClassName.ToLowerInvariant(), a.MethodName!.ToLowerInvariant())).ToHashSet();
        var modelClasses = methods.Select(m => m.ClassName)
            .Concat(corpus.Methods.Where(m => m.OwnerKind == "class" && string.Equals(m.Model, model, StringComparison.OrdinalIgnoreCase)).Select(m => m.Owner))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var declarations = corpus.Methods
            .Where(m => m.Method == "classDeclaration" && m.OwnerKind == "class")
            .GroupBy(m => m.Owner, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Code, StringComparer.OrdinalIgnoreCase);

        // Ancestors and interfaces, and the method names they declare: an override is called by its base.
        var ancestry = modelClasses.ToDictionary(c => c, c => Ancestors(c, bases), StringComparer.OrdinalIgnoreCase);
        // The class's own interfaces, those its searched ancestors implement, and what each of them extends.
        // The index records no base for an interface, so that is read from its declaration.
        var extendedInterfaces = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> WithBases(string contract)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([contract]);
            while (queue.TryDequeue(out var i))
            {
                if (!found.Add(i)) continue;
                if (!extendedInterfaces.TryGetValue(i, out var up))
                {
                    var text = declarations.GetValueOrDefault(i)
                        ?? (repo.GetClassSourcePath(i) is { } path && Extract.XppSourceReader.Read(path)?.Declaration is { } d ? ModelCodeCorpus.Mask(d) : "");
                    extendedInterfaces[i] = up = NamesOf(InterfaceExtendsClause().Match(text));
                }
                foreach (var next in up) queue.Enqueue(next);
            }
            return found;
        }
        var interfaces = modelClasses.ToDictionary(
            c => c,
            c => ancestry[c].Known.Prepend(c)
                .SelectMany(a => declarations.TryGetValue(a, out var d) ? Implements(d) : [])
                .SelectMany(WithBases)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);
        var inherited = repo.ListMethodNamesOf(ancestry.Values.SelectMany(a => a.Known).Concat(interfaces.Values.SelectMany(i => i)));
        var ownClasses = modelClasses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runnable = methods.Where(m => m.IsStatic && string.Equals(m.MethodName, "main", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.ClassName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var excluded = new Dictionary<string, int>(StringComparer.Ordinal);
        void Exclude(string reason) => excluded[reason] = excluded.GetValueOrDefault(reason) + 1;

        // One query for every class no code names, not one full pass over the metadata per class.
        var unnamed = modelClasses.Where(c => OutsideUses(c) == 0).ToList();
        var inMetadata = repo.FindStructuralReferences(unnamed).Select(r => r.Of).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int OutsideUses(string cls)
        {
            var outside = total.GetValueOrDefault(cls) - (byOwner.TryGetValue(cls, out var self) ? self.GetValueOrDefault(cls) : 0);
            // An attribute class is written without its suffix: [ContosoExport] for ContosoExportAttribute.
            if (cls.EndsWith("Attribute", StringComparison.OrdinalIgnoreCase) && cls.Length > "Attribute".Length)
                outside += total.GetValueOrDefault(cls[..^"Attribute".Length]);
            return outside;
        }

        var classHits = new List<object>();
        var deadClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in modelClasses)
        {
            var anc = ancestry[cls];
            var attrs = classAttrs[cls].ToList();
            if (attrs.Any(IsExtensionOf)) { Exclude("chain-of-command class"); continue; }
            if (anc.Known.Contains("SysTestCase", StringComparer.OrdinalIgnoreCase)) { Exclude("test class"); continue; }
            if (IsHandlerClass(cls, attributes)) { Exclude("event handler class"); continue; }

            if (OutsideUses(cls) > 0) continue;
            if (inMetadata.Contains(cls)) { Exclude("referenced by metadata"); continue; }

            var reasons = new List<string>();
            if (bases.TryGetValue(cls, out var b) && b is not null && !ownClasses.Contains(b))
                reasons.Add($"extends {b} from another model: a factory or plug-in may construct it by reflection");
            if (interfaces[cls].FirstOrDefault(i => !ownClasses.Contains(i)) is { } contract)
                reasons.Add($"implements {contract} from another model: a framework (a workflow template, a plug-in factory) may construct it by name");
            if (runnable.Contains(cls))
                reasons.Add("declares a static main: SysClassRunner can run it from the URL");
            if (attrs.Any(a => !IsAttribute(a, "SysObsolete")))
                reasons.Add($"carries [{string.Join(", ", attrs)}]: attribute-driven discovery may construct it");
            var confidence = reasons.Count == 0 ? "high" : "low";
            deadClasses.Add(cls);
            if (confidence == "low" && !includeLow) { Exclude("low confidence (pass --include-low)"); continue; }
            classHits.Add(new { name = cls, extends = b, confidence, why = reasons.Count == 0 ? null : reasons });
        }

        var methodHits = new List<object>();
        foreach (var m in methods)
        {
            // A dead class's methods are dead with it; listing them again is noise.
            if (deadClasses.Contains(m.ClassName)) continue;
            if (EntryPoints.Contains(m.MethodName)) { Exclude("framework entry point"); continue; }
            if (classAttrs[m.ClassName].Any(IsExtensionOf)) { Exclude("chain-of-command class"); continue; }
            if (methodAttrs.Contains((m.ClassName.ToLowerInvariant(), m.MethodName.ToLowerInvariant()))) { Exclude("has an attribute"); continue; }
            var anc = ancestry.TryGetValue(m.ClassName, out var ownAncestry) ? ownAncestry : Ancestors(m.ClassName, bases);
            if (anc.Known.Concat(interfaces.GetValueOrDefault(m.ClassName) ?? [])
                    .Any(a => inherited[a].Contains(m.MethodName, StringComparer.OrdinalIgnoreCase)))
            { Exclude("overrides or implements"); continue; }
            if (anc.Known.Contains("SysTestCase", StringComparer.OrdinalIgnoreCase)) { Exclude("test class"); continue; }

            var own = byMethod.TryGetValue((m.ClassName.ToLowerInvariant(), m.MethodName.ToLowerInvariant()), out var c)
                ? c.GetValueOrDefault(m.MethodName) : 0;
            if (total.GetValueOrDefault(m.MethodName) - own > 0) continue;

            var unknown = anc.Unknown is not null ? $"extends {anc.Unknown}"
                : interfaces.GetValueOrDefault(m.ClassName)?.FirstOrDefault(i => !bases.ContainsKey(i)) is { } contract ? $"implements {contract}" : null;
            var confidence = unknown is null ? "high" : "low";
            if (confidence == "low" && !includeLow) { Exclude("low confidence (pass --include-low)"); continue; }
            methodHits.Add(new
            {
                owner = m.ClassName,
                method = m.MethodName,
                signature = m.Signature,
                confidence,
                why = unknown is null ? null
                    : $"{m.ClassName} {unknown}, which the index does not know: the method may override or implement one of its methods",
            });
        }

        return ToolResult<object>.Success(new
        {
            model,
            searched = new { models = corpus.Models, dependentsNotSearched = skipped },
            coverage = corpus.Coverage,
            summary = new { classes = classHits.Count, methods = methodHits.Count, excluded },
            truncated = limit > 0 && (classHits.Count > limit || methodHits.Count > limit) ? true : (bool?)null,
            classes = limit > 0 ? classHits.Take(limit).ToList() : classHits,
            methods = limit > 0 ? methodHits.Take(limit).ToList() : methodHits,
            note = "Report only. A candidate is a class or method whose name appears nowhere in the searched X++ but "
                 + "its own declaration, and that no metadata references. Names are matched as words, so dynamic "
                 + "calls (a method name built in a string, DictClass.callObject) are not seen: check before deleting.",
        }, warnings.Count == 0 ? null : warnings);
    }

    /// <summary>The known ancestors of <paramref name="cls"/>, and the first one the index does not know.</summary>
    internal static (IReadOnlyList<string> Known, string? Unknown) Ancestors(string cls, IReadOnlyDictionary<string, string?> bases)
    {
        var known = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cls };
        var current = cls;
        while (bases.TryGetValue(current, out var parent) && parent is not null)
        {
            if (!seen.Add(parent)) break;
            if (!bases.ContainsKey(parent)) return (known, parent);
            known.Add(parent);
            current = parent;
        }
        return (known, null);
    }

    /// <summary>The names of the attributes in the bracket groups <paramref name="code"/> (masked) starts with.</summary>
    internal static IReadOnlyList<string> LeadingAttributes(string code)
    {
        var names = new List<string>();
        var at = 0;
        while (true)
        {
            while (at < code.Length && char.IsWhiteSpace(code[at])) at++;
            if (at >= code.Length || code[at] != '[') return names;
            // A name follows the opening bracket and every comma that is not inside an argument list.
            var parens = 0;
            var expectName = true;
            for (at++; at < code.Length && (code[at] != ']' || parens > 0); at++)
            {
                var c = code[at];
                if (c == '(') parens++;
                else if (c == ')') parens--;
                else if (c == ',' && parens == 0) expectName = true;
                else if (expectName && parens == 0 && (char.IsLetter(c) || c == '_'))
                {
                    var start = at;
                    while (at + 1 < code.Length && (char.IsLetterOrDigit(code[at + 1]) || code[at + 1] is '_' or '.')) at++;
                    names.Add(code[start..(at + 1)].Split('.')[^1]);
                    expectName = false;
                }
            }
            at++;
        }
    }

    /// <summary>The interfaces a class declaration implements.</summary>
    internal static IReadOnlyList<string> Implements(string declaration) => NamesOf(ImplementsClause().Match(declaration));

    private static string[] NamesOf(Match clause) => clause.Success
        ? clause.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : [];

    private static bool IsHandlerClass(string cls, IReadOnlyList<MetadataRepository.ClassAttributeRow> attributes) =>
        attributes.Any(a => a.MethodName is not null
                            && string.Equals(a.ClassName, cls, StringComparison.OrdinalIgnoreCase)
                            && (a.AttributeName.EndsWith("Handler", StringComparison.OrdinalIgnoreCase)
                                || a.AttributeName.EndsWith("HandlerAttribute", StringComparison.OrdinalIgnoreCase)
                                || IsAttribute(a.AttributeName, "SubscribesTo")
                                || a.AttributeName.StartsWith("PostHandlerFor", StringComparison.OrdinalIgnoreCase)
                                || a.AttributeName.StartsWith("PreHandlerFor", StringComparison.OrdinalIgnoreCase)));

    private static bool IsExtensionOf(string attribute) => IsAttribute(attribute, "ExtensionOf");

    // X++ ignores case: the platform itself writes [Extensionof(...)] and [PostHandlerfor(...)].
    private static bool IsAttribute(string attribute, string name) =>
        string.Equals(attribute, name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(attribute, name + "Attribute", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b[A-Za-z_]\w*\b")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\binterface\s+\w+\s+extends\s+(?<list>[A-Za-z_][\w.]*(?:\s*,\s*[A-Za-z_][\w.]*)*)", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceExtendsClause();

    [GeneratedRegex(@"\bimplements\s+(?<list>[A-Za-z_][\w.]*(?:\s*,\s*[A-Za-z_][\w.]*)*)", RegexOptions.IgnoreCase)]
    private static partial Regex ImplementsClause();
}
