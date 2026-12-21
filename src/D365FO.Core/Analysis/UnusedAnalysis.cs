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
/// <item>Low confidence: a class that extends a class from another model or carries an attribute,
/// since plug-in factories and attribute-driven discovery construct classes by reflection; and a
/// method whose class has an ancestor the index does not know.</item>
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
        var dependents = dependencies?.DependedBy ?? [];
        var known = repo.ListModels().Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var readable = dependents.Where(known.Contains).ToList();
        var warnings = new List<string>();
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
                         + "index them (and their descriptors) first.");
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
        var attributes = repo.ListClassAttributes(model!);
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
        var interfaces = modelClasses.ToDictionary(
            c => c,
            c => declarations.TryGetValue(c, out var d) ? Implements(d) : [],
            StringComparer.OrdinalIgnoreCase);
        var inherited = repo.ListMethodNamesOf(ancestry.Values.SelectMany(a => a.Known).Concat(interfaces.Values.SelectMany(i => i)));

        var excluded = new Dictionary<string, int>(StringComparer.Ordinal);
        void Exclude(string reason) => excluded[reason] = excluded.GetValueOrDefault(reason) + 1;

        var classHits = new List<object>();
        var deadClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in modelClasses)
        {
            var anc = ancestry[cls];
            var attrs = classAttrs[cls].ToList();
            if (attrs.Any(a => a is "ExtensionOf" or "ExtensionOfAttribute")) { Exclude("chain-of-command class"); continue; }
            if (anc.Known.Contains("SysTestCase", StringComparer.OrdinalIgnoreCase)) { Exclude("test class"); continue; }
            if (IsHandlerClass(cls, attributes)) { Exclude("event handler class"); continue; }

            var outside = total.GetValueOrDefault(cls) - (byOwner.TryGetValue(cls, out var self) ? self.GetValueOrDefault(cls) : 0);
            // An attribute class is written without its suffix: [ContosoExport] for ContosoExportAttribute.
            if (cls.EndsWith("Attribute", StringComparison.OrdinalIgnoreCase) && cls.Length > "Attribute".Length)
                outside += total.GetValueOrDefault(cls[..^"Attribute".Length]);
            if (outside > 0) continue;
            if (repo.FindStructuralReferences(cls).Count > 0) { Exclude("referenced by metadata"); continue; }

            var reasons = new List<string>();
            if (bases.TryGetValue(cls, out var b) && b is not null && !modelClasses.Contains(b, StringComparer.OrdinalIgnoreCase))
                reasons.Add($"extends {b} from another model: a factory or plug-in may construct it by reflection");
            if (attrs.Any(a => a is not ("SysObsolete" or "SysObsoleteAttribute")))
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
            if (classAttrs[m.ClassName].Any(a => a is "ExtensionOf" or "ExtensionOfAttribute")) { Exclude("chain-of-command class"); continue; }
            if (methodAttrs.Contains((m.ClassName.ToLowerInvariant(), m.MethodName.ToLowerInvariant()))) { Exclude("has an attribute"); continue; }
            var anc = ancestry.TryGetValue(m.ClassName, out var ownAncestry) ? ownAncestry : Ancestors(m.ClassName, bases);
            if (anc.Known.Concat(interfaces.GetValueOrDefault(m.ClassName) ?? [])
                    .Any(a => inherited[a].Contains(m.MethodName, StringComparer.OrdinalIgnoreCase)))
            { Exclude("overrides or implements"); continue; }
            if (anc.Known.Contains("SysTestCase", StringComparer.OrdinalIgnoreCase)) { Exclude("test class"); continue; }

            var own = byMethod.TryGetValue((m.ClassName.ToLowerInvariant(), m.MethodName.ToLowerInvariant()), out var c)
                ? c.GetValueOrDefault(m.MethodName) : 0;
            if (total.GetValueOrDefault(m.MethodName) - own > 0) continue;

            var confidence = anc.Unknown is null ? "high" : "low";
            if (confidence == "low" && !includeLow) { Exclude("low confidence (pass --include-low)"); continue; }
            methodHits.Add(new
            {
                owner = m.ClassName,
                method = m.MethodName,
                signature = m.Signature,
                confidence,
                why = anc.Unknown is null ? null
                    : $"{m.ClassName} extends {anc.Unknown}, which the index does not know: the method may override one of its methods",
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

    /// <summary>The interfaces a class declaration implements.</summary>
    internal static IReadOnlyList<string> Implements(string declaration)
    {
        var m = ImplementsClause().Match(declaration);
        return m.Success
            ? m.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    private static bool IsHandlerClass(string cls, IReadOnlyList<MetadataRepository.ClassAttributeRow> attributes) =>
        attributes.Any(a => a.MethodName is not null
                            && string.Equals(a.ClassName, cls, StringComparison.OrdinalIgnoreCase)
                            && (a.AttributeName.EndsWith("Handler", StringComparison.Ordinal)
                                || a.AttributeName.EndsWith("HandlerAttribute", StringComparison.Ordinal)
                                || a.AttributeName is "SubscribesTo" or "SubscribesToAttribute"
                                || a.AttributeName.StartsWith("PostHandlerFor", StringComparison.Ordinal)
                                || a.AttributeName.StartsWith("PreHandlerFor", StringComparison.Ordinal)));

    [GeneratedRegex(@"\b[A-Za-z_]\w*\b")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\bimplements\s+(?<list>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)")]
    private static partial Regex ImplementsClause();
}
