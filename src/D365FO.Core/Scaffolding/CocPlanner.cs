using System.Text.RegularExpressions;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Knowledge;
using D365FO.Core.Validation;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// What <c>generate coc</c> needs to know before it writes anything: whether the target can be
/// extended from another model at all, and the exact declaration of every method it wraps.
/// </summary>
/// <remarks>
/// The wrapper used to be a fixed <c>public void m() { next m(); }</c> whatever the target
/// declared. The reference gate then said "the wrapper declares 0 parameter(s), the target 6" —
/// as a warning — and the file was written anyway, to fail the build. A CoC wrapper has exactly
/// one correct signature, the target's, so it is copied, and a target that cannot be read is a
/// refusal rather than a guess.
/// </remarks>
public static class CocPlanner
{
    /// <summary>One wrapper: the method name and its full X++ source.</summary>
    public sealed record Wrapper(string Method, string Source, string Declaration);

    /// <summary>What the target class declaration says about who may extend it.</summary>
    public sealed record ClassFacts(bool IsInternal, bool IsFinal, bool InternalUseOnly);

    /// <summary>The result: wrappers to write, or the code and reason the target is refused.</summary>
    public sealed record Plan(
        IReadOnlyList<Wrapper> Wrappers,
        string? ErrorCode,
        string? Error,
        string? Hint,
        IReadOnlyList<string> Warnings);

    /// <summary>The target cannot be extended: internal from another model, private, Hookable(false), …</summary>
    public const string NotExtensible = "COC_TARGET_NOT_EXTENSIBLE";

    /// <summary>The target method's declaration could not be read, so no correct wrapper can be written.</summary>
    public const string SignatureUnresolved = "COC_SIGNATURE_UNRESOLVED";

    /// <summary>
    /// The extension class name: <paramref name="name"/> as given, else
    /// <c>&lt;Target&gt;_&lt;Suffix&gt;_&lt;Kind&gt;_Extension</c> when a suffix is given, else
    /// <c>&lt;Target&gt;_Extension</c>.
    /// </summary>
    public static string ExtensionName(string target, string targetKind, string? name, string? suffix)
    {
        if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        if (string.IsNullOrWhiteSpace(suffix)) return target + "_Extension";
        var word = targetKind.ToLowerInvariant() switch
        {
            "table" => "Table",
            "form" => "Form",
            "map" => "Map",
            "view" => "View",
            "data-entity" or "entity" => "DataEntity",
            _ => "Class",
        };
        return $"{target}_{suffix.Trim().Trim('_')}_{word}_Extension";
    }

    /// <summary>
    /// The suffix most extension classes in <paramref name="names"/> carry
    /// (<c>X_FAB_Class_Extension</c> → FAB), when at least half of them follow one; else null.
    /// </summary>
    public static string? ConventionalSuffix(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return null;
        var top = names
            .Select(n => Regex.Match(n, @"_([A-Za-z0-9]+)_(?:Class|Table|Form|Map|View|DataEntity|Entity)_Extension$"))
            .Where(m => m.Success)
            .GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return top is not null && top.Count() * 2 >= names.Count ? top.Key : null;
    }

    /// <summary>Object kinds a CoC can target, most likely first: a class or table wins over a same-named form.</summary>
    public static readonly IReadOnlyList<string> TargetKinds = ["class", "table", "form", "data-entity", "view", "map"];

    /// <summary>
    /// The kind of <paramref name="target"/> to extend. SalesLine is a table, a form, a query and a menu
    /// item; the index lists them alphabetically, so "the first one" used to be the form. Among the
    /// kinds the index holds, the first in <see cref="TargetKinds"/> order on which every method
    /// resolves wins; when none resolves them all, the first in that order. "class" when the index
    /// knows none.
    /// </summary>
    /// <param name="repo">Index, or null.</param>
    /// <param name="target">CoC target object.</param>
    /// <param name="methods">Methods to wrap.</param>
    /// <param name="others">The other kinds the name also has, for a "pass --kind" hint.</param>
    public static string DetectKind(
        MetadataRepository? repo, string target, IReadOnlyList<string> methods, out IReadOnlyList<string> others)
    {
        others = Array.Empty<string>();
        if (repo is null) return "class";
        var indexed = Safe(() => repo.SymbolKinds(target)) ?? (IReadOnlyList<string>)Array.Empty<string>();
        var candidates = TargetKinds.Where(k => indexed.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) return "class";
        var chosen = candidates.Count == 1
            ? candidates[0]
            : candidates.FirstOrDefault(k => methods.All(m => ReadDeclaration(repo, target, k, m).Declaration is not null))
              ?? candidates[0];
        others = candidates.Where(k => k != chosen).ToList();
        return chosen;
    }

    /// <summary>Facts from a class declaration's text (<c>internal final class X</c>, <c>[InternalUseOnly]</c>).</summary>
    public static ClassFacts ReadClassFacts(string? declaration)
    {
        if (string.IsNullOrWhiteSpace(declaration)) return new ClassFacts(false, false, false);
        var masked = XppLexer.Mask(declaration);
        var header = Regex.Match(masked, @"(?<mods>(?:\b(?:public|internal|final|abstract|static)\s+)*)\bclass\b", RegexOptions.IgnoreCase);
        var mods = header.Success ? header.Groups["mods"].Value : string.Empty;
        var attributes = header.Success ? masked[..header.Index] : masked;
        return new ClassFacts(
            Regex.IsMatch(mods, @"\binternal\b", RegexOptions.IgnoreCase),
            Regex.IsMatch(mods, @"\bfinal\b", RegexOptions.IgnoreCase),
            Regex.IsMatch(attributes, @"\[\s*InternalUseOnly\b", RegexOptions.IgnoreCase));
    }

    /// <param name="repo">Index; the targets' AOT files are read through the paths it holds.</param>
    /// <param name="target">CoC target object.</param>
    /// <param name="targetKind">class | table | form | data-entity | view | map.</param>
    /// <param name="methods">Methods to wrap.</param>
    /// <param name="installTo">Model the extension goes into; an internal target is fine inside its own model.</param>
    /// <param name="allowStub">Write an unchecked stub for a method whose declaration cannot be read, typed when the index or the kernel knows it.</param>
    public static Plan Build(
        MetadataRepository? repo, string target, string targetKind, IReadOnlyList<string> methods,
        string? installTo, bool allowStub)
    {
        var warnings = new List<string>();
        var wrappers = new List<Wrapper>();
        var kind = targetKind.ToLowerInvariant();

        // ---- the class itself ----
        if (repo is not null && kind == "class" && Safe(() => repo.GetClassDetails(target)) is { } cls)
        {
            var facts = ReadClassFacts(Safe(() => XppSourceReader.Read(cls.Class.SourcePath ?? string.Empty))?.Declaration);
            var otherModel = installTo is null || !string.Equals(installTo, cls.Class.Model, StringComparison.OrdinalIgnoreCase);
            if (facts.IsInternal && otherModel)
            {
                return Refuse(NotExtensible,
                    $"Class '{target}' is internal in model '{cls.Class.Model}' and cannot be extended by a class in model '{installTo ?? "another model"}' " +
                    "(compiler: ExtensionTargetClassCannotBeInternal).",
                    "Look for a public API, delegate or event the class exposes (`d365fo get class " + target + " --brief`), or extend its public caller.");
            }
            if (facts.InternalUseOnly)
                warnings.Add($"Class '{target}' is marked [InternalUseOnly]: extending it is unsupported and may break on any update.");
        }

        foreach (var method in methods)
        {
            // The aosValidate* methods take a wrapper that compiles and then never runs.
            var kernel = TableDataMethods.Lookup(method);
            if (kind is "table" or "data-entity" && kernel is { CocEligible: false } reserved)
            {
                return Refuse(NotExtensible, $"{target}.{method} cannot be wrapped: the platform reserves it.",
                    string.Join(" ", reserved.Contract));
            }

            var (declaration, owner) = ReadDeclaration(repo, target, kind, method);
            // Views and maps descend from Common too, but Learn documents wrapping an undeclared
            // system method on tables and data entities only, so no kernel signature is assumed here.
            if (declaration is null && kind is "view" or "map" && kernel is not null)
            {
                if (kind == "view" && TableDataMethods.IsWritePath(method))
                {
                    return Refuse(NotExtensible,
                        $"{target}.{method} cannot be wrapped: a view is read-only, so {method}() never runs on it.",
                        "Wrap the method on the table the view selects from instead.");
                }
                if (!allowStub)
                {
                    return Refuse(SignatureUnresolved,
                        $"{target} does not declare {method}; it is a kernel data method ({kernel.Signature}), and wrapping an undeclared " +
                        $"system method is documented for tables and data entities only, not for a {kind}.",
                        $"Wrap it on the table the {kind} reads from, or pass --allow-stub to write an unchecked stub and prove it with a build.");
                }
            }
            if (declaration is null)
            {
                if (!allowStub)
                {
                    return Refuse(SignatureUnresolved,
                        $"The declaration of {target}.{method} could not be read from the index, so a correct wrapper cannot be written.",
                        $"Check the name (`d365fo get {(kind == "table" ? "table" : "class")} {target}`), refresh the index " +
                        "(`d365fo index refresh`), or pass --allow-stub to write an unchecked stub to edit by hand.");
                }
                var (stub, note) = Stub(repo, target, kind, method, kernel);
                if (Unwrappable(stub, string.Empty) is { } stubWhy)
                {
                    return Refuse(NotExtensible, $"{target}.{method} cannot be wrapped: {stubWhy}. The index declares it as \"{stub.Render()}\".",
                        "Wrap a public or protected method of the same flow instead, or subscribe to a delegate/event it raises.");
                }
                warnings.Add($"{target}.{method}: {note} (--allow-stub). Check it against the target before building.");
                wrappers.Add(Render(stub));
                continue;
            }

            if (Unwrappable(declaration.Value.Decl, declaration.Value.Header) is { } why)
            {
                return Refuse(NotExtensible,
                    $"{owner ?? target}.{method} cannot be wrapped: {why}. It is declared as \"{declaration.Value.Decl.Render()}\".",
                    "Wrap a public or protected method of the same flow instead, or subscribe to a delegate/event it raises.");
            }

            wrappers.Add(Render(declaration.Value.Decl));
        }

        return new Plan(wrappers, null, null, null, warnings);
    }

    /// <summary>The wrapper for <paramref name="target"/>: its access, static-ness, return type and parameters, defaults dropped.</summary>
    public static Wrapper Render(XppDeclaration target)
    {
        var modifiers = target.Modifiers
            .Where(m => m is "public" or "protected" or "static")
            .ToList();
        if (!modifiers.Any(m => m is "public" or "protected")) modifiers.Insert(0, "public");
        var parameters = string.Join(", ", target.Parameters.Select(p => $"{p.Type} {p.Name}"));
        var arguments = string.Join(", ", target.Parameters.Select(p => p.Name));
        var declaration = $"{string.Join(' ', modifiers)} {target.ReturnType} {target.Name}({parameters})";
        var isVoid = string.Equals(target.ReturnType, "void", StringComparison.OrdinalIgnoreCase);
        var body = isVoid
            ? $"next {target.Name}({arguments});\n// extension logic here\n"
            : $"{target.ReturnType} ret = next {target.Name}({arguments});\n// extension logic here\nreturn ret;\n";
        var doc = XppDocComment.Method(
            $"Extends <c>{target.Name}</c>: runs the logic of this extension after the next method in the chain.",
            target.Parameters.Select(p => (p.Name, $"The <c>{p.Type}</c> argument, passed on to the next method in the chain.")),
            isVoid ? null : "The value returned by the next method in the chain.",
            indent: "    ");
        return new Wrapper(target.Name, doc + MethodSource(declaration, body), declaration);
    }

    /// <summary>
    /// A method as Visual Studio stores it in the class XML: declaration and braces in column 5,
    /// body in column 9 — anything else is BPIndentationError.
    /// </summary>
    /// <param name="declaration">The method's declaration line.</param>
    /// <param name="body">Body lines, unindented.</param>
    private static string MethodSource(string declaration, string body)
    {
        var lines = body.TrimEnd('\n').Split('\n').Select(l => l.Length == 0 ? l : "        " + l);
        return $"    {declaration}\n    {{\n{string.Join("\n", lines)}\n    }}\n";
    }

    /// <summary>Why <paramref name="decl"/> cannot be wrapped from another model, or null.</summary>
    internal static string? Unwrappable(XppDeclaration decl, string header)
    {
        if (decl.Hookable == false) return "it is marked [Hookable(false)]";
        if (decl.Has("private") && decl.Hookable != true) return "it is private";
        if (decl.Has("internal")) return "it is internal";
        if (decl.Has("final") && decl.Wrappable != true) return "it is final and has no [Wrappable(true)]";
        if (decl.Wrappable == false) return "it is marked [Wrappable(false)]";
        if (decl.IsDelegate) return "it is a delegate; subscribe to it instead";
        if (Regex.IsMatch(header, @"\[\s*InternalUseOnly\b", RegexOptions.IgnoreCase)) return "it is marked [InternalUseOnly]";
        return null;
    }

    private static ((XppDeclaration Decl, string Header)? Declaration, string? Owner) ReadDeclaration(
        MetadataRepository? repo, string target, string kind, string method)
    {
        if (repo is null) return (null, null);
        string? source = null;
        string? owner = null;
        if (kind is "class" or "table")
        {
            var found = Safe(() => repo.LookupMember(target, method, kind == "class" ? DeclaringKind.Class : DeclaringKind.Table));
            if (found is { State: MemberState.Found })
            {
                source = found.Source;
                owner = found.Owner;
            }
            // A validateWrite or insert that no table in the chain overrides has no row anywhere:
            // it is the kernel's, and wrapping it is the commonest table CoC there is.
            else if (kind == "table" && found is { State: MemberState.Missing or MemberState.Contributed }
                     && TableDataMethods.Lookup(method) is { } inherited)
            {
                source = inherited.Signature + "\n{\n}";
            }
        }
        else
        {
            // Forms, data entities, views and maps have no method rows; read the object's file.
            var path = kind switch
            {
                "form" => Safe(() => repo.GetForm(target))?.Form.SourcePath,
                "data-entity" => Safe(() => repo.GetDataEntity(target))?.Entity.SourcePath,
                "view" => Safe(() => repo.GetView(target))?.View.SourcePath,
                "map" => Safe(() => repo.GetMap(target))?.Map.SourcePath,
                _ => null,
            };
            var read = path is null ? null : Safe(() => XppSourceReader.Read(path));
            source = read is null ? null : XppSourceReader.FindMember(read, method)?.Body;
            // Learn: "Unimplemented system methods on tables and data entities can be wrapped" (PU22+).
            if (source is null && read is not null && kind == "data-entity" && TableDataMethods.Lookup(method) is { } inherited)
                source = inherited.Signature + "\n{\n}";
        }

        if (source is null || XppDeclaration.Parse(source, method) is not { } decl) return (null, owner);
        var masked = XppLexer.Mask(source);
        var at = Regex.Match(masked, $@"\b{Regex.Escape(method)}\s*\(", RegexOptions.IgnoreCase);
        return ((decl, at.Success ? masked[..at.Index] : string.Empty), owner);
    }

    /// <summary>
    /// The --allow-stub declaration for a method whose declaration could not be read: the index's
    /// signature line, else the kernel signature, else the return type the index has; void only
    /// when nothing is known. The note says which, for the warning.
    /// </summary>
    private static (XppDeclaration Decl, string Note) Stub(
        MetadataRepository? repo, string target, string kind, string method, TableDataMethod? kernel)
    {
        // The index keeps a declaration's first line even when the AOT file it came from is gone.
        var line = repo is null ? null : Safe(() => repo.FindMethod(target, method))?.Signature;
        if (line is not null && XppDeclaration.Parse(line + "\n{\n}", method) is { } indexed)
            return (indexed, $"declaration file not readable; wrote a stub from the index's signature line ({line.Trim()}), its attributes unchecked");

        if (kernel is not null && XppDeclaration.Parse(kernel.Signature + "\n{\n}", method) is { } k)
        {
            return (k, $"wrote a stub with the kernel signature ({kernel.Signature}); " + (kind is "view" or "map"
                ? $"wrapping it on a {kind} is not documented, so only a build proves it"
                : $"an override in {target} with other parameters is not checked"));
        }
        var ret = line is null ? null : Regex.Match(XppLexer.Mask(line), $@"\b([A-Za-z_]\w*)\s+{Regex.Escape(method)}\s*\(", RegexOptions.IgnoreCase);
        if (ret is { Success: true })
        {
            return (new XppDeclaration(["public"], ret.Groups[1].Value, method, [], null, null, null),
                $"wrote a stub returning {ret.Groups[1].Value} (from the index); its parameters are a guess");
        }

        return (new XppDeclaration(["public"], "void", method, [], null, null, null),
            "declaration not found; wrote a stub whose signature (public void, no parameters) is a guess");
    }

    private static Plan Refuse(string code, string error, string hint)
        => new(Array.Empty<Wrapper>(), code, error, hint, Array.Empty<string>());

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }
}
