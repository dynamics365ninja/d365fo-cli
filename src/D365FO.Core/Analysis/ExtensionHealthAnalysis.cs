using System.Text.RegularExpressions;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// <c>analyze extension-health</c>: after a platform or application update, which of a model's
/// extensions point at something that is gone or changed. Chain-of-command wrappers, event
/// handlers, object extensions and table extension fields are checked against the index.
/// </summary>
/// <remarks>
/// A wrapper is a method of an <c>[ExtensionOf]</c> class that calls <c>next</c> on its own name.
/// Methods that do not are new methods, which need no target. The rules follow Microsoft's
/// "Method wrapping and Chain of Command" page: the wrapper repeats the target's signature without
/// default values, a private method cannot be wrapped, a final one only when it is
/// <c>[Wrappable(true)]</c>, and <c>[Wrappable(false)]</c> or <c>[Hookable(false)]</c> stop it.
/// </remarks>
public static partial class ExtensionHealthAnalysis
{
    public sealed record Finding(string Area, string Rule, string Severity, string Subject, string Target, string Message);

    [GeneratedRegex(@"\bExtensionOf(?:Attribute)?\s*\(\s*(?<kind>\w+?)Str\s*\(\s*(?<a>\w+)\s*(?:,\s*(?<b>\w+))?", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionOfForm();

    [GeneratedRegex(@"(?<kind>\w+?)Str\s*\(\s*(?<a>\w+)\s*(?:,\s*(?<b>\w+))?", RegexOptions.IgnoreCase)]
    private static partial Regex StrArg();

    private static readonly string[] TableLike = ["table", "data-entity", "view", "map"];

    /// <summary>
    /// Kernel objects that platform code extends or subscribes to and that <c>ReferenceResolver</c>'s
    /// kernel list does not name: the class <c>Form</c> (ApplicationPlatform wraps it) and the system
    /// table <c>SysLastValue</c>. Found by running this analysis over ApplicationPlatform.
    /// </summary>
    private static readonly HashSet<string> MoreKernelObjects = new(StringComparer.OrdinalIgnoreCase) { "Form", "SysLastValue" };

    public static ToolResult<object> Run(MetadataRepository repo, string? model, int limit = 200)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(model))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <NAME>: the model whose extensions are checked against the index.");
        if (!ModelFilter.TryResolve(repo, model, out model, out var badModel)) return badModel!;

        var warnings = new List<string>();
        var references = ModelReferenceMap.Read(repo);
        var missingDeps = references.NotIndexed(model!);
        var unknownDeps = !references.Known(model!);
        if (unknownDeps)
            warnings.Add($"What {model} references is not known (no descriptor could be read), so a missing target may be in a model the index "
                         + "does not hold. Those findings are warnings, not errors.");
        else if (missingDeps.Count > 0)
            warnings.Add($"{model} depends on {string.Join(", ", missingDeps)}, which the index does not hold. A target in those models "
                         + "reads as missing, so those findings are warnings, not errors. Index them to be sure.");

        var findings = new List<Finding>();
        var checkedCounts = new Dictionary<string, int>(StringComparer.Ordinal) { ["wrappers"] = 0, ["handlers"] = 0, ["objectExtensions"] = 0 };
        var check = new Checker(repo, findings, unknownDeps || missingDeps.Count > 0);

        // Chain of command: read the extension classes' own source.
        var extensionClasses = repo.ListExtensionClasses(model!).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var corpus = ModelCodeCorpus.Read(repo, [model!], ["class"]);
        if (corpus.Caveat is { } caveat) warnings.Add(caveat);
        foreach (var owner in corpus.Methods.Where(m => extensionClasses.Contains(m.Owner)).GroupBy(m => m.Owner, StringComparer.OrdinalIgnoreCase))
        {
            var declaration = owner.FirstOrDefault(m => m.Method == "classDeclaration")?.Code;
            var form = declaration is null ? Match.Empty : ExtensionOfForm().Match(declaration);
            if (!form.Success) continue;
            var kind = form.Groups["kind"].Value.ToLowerInvariant();
            var target = form.Groups["a"].Value;
            var member = form.Groups["b"].Success ? form.Groups["b"].Value : null;
            if (!check.ExtensionTarget(owner.Key, kind, target, member)) continue;

            foreach (var method in owner.Where(m => m.Method != "classDeclaration"))
            {
                if (!Regex.IsMatch(method.Code, @"\bnext\s+" + Regex.Escape(method.Method) + @"\s*\(", RegexOptions.IgnoreCase)) continue;
                checkedCounts["wrappers"]++;
                check.Wrapper(owner.Key, method, kind, target);
            }
        }

        // Event handlers: the index records delegate, form and data event subscriptions; pre- and post-handlers come from the attributes.
        foreach (var handler in repo.ListEventSubscribers(model!).Where(h => h.SourceKind != "Delegate"))
        {
            checkedCounts["handlers"]++;
            check.Handler(handler);
        }
        foreach (var (cls, method, attribute, args) in repo.ListHandlerAttributes(model!))
        {
            checkedCounts["handlers"]++;
            if (attribute.StartsWith("SubscribesTo", StringComparison.OrdinalIgnoreCase)) check.Subscription($"{cls}.{method}", args ?? "");
            else check.PrePostHandler($"{cls}.{method}", attribute, args ?? "");
        }

        // Object extensions and their fields.
        foreach (var extension in repo.ListObjectExtensions(model!))
        {
            checkedCounts["objectExtensions"]++;
            check.ObjectExtension(extension);
        }
        foreach (var field in repo.ListExtensionFieldsInBase(model!))
            findings.Add(new Finding("objectExtension", "field-now-in-base", "error", $"{field.ExtensionName}.{field.Name}", $"{field.TargetTable}.{field.Name}",
                $"{field.TargetTable} now declares a field named {field.Name} itself. The extension's field clashes with it: rename or remove one."));

        if (check.Unverified.Count > 0)
            warnings.Add($"{check.Unverified.Count} wrappers or handlers could not be judged and are listed under unverified: the method was not found, "
                         + "but a base class of the target is not in the index and may declare it, or the target kind is not one this command reads.");

        var ordered = findings
            .OrderBy(f => f.Severity == "error" ? 0 : 1)
            .ThenBy(f => f.Area, StringComparer.Ordinal)
            .ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return ToolResult<object>.Success(new
        {
            model,
            @checked = checkedCounts,
            coverage = corpus.Coverage,
            summary = new
            {
                errors = ordered.Count(f => f.Severity == "error"),
                warnings = ordered.Count(f => f.Severity == "warning"),
                byRule = ordered.GroupBy(f => f.Rule).ToDictionary(g => g.Key, g => g.Count()),
            },
            unverified = check.Unverified.Count == 0 ? null : check.Unverified,
            truncated = limit > 0 && ordered.Count > limit ? true : (bool?)null,
            findings = limit > 0 ? ordered.Take(limit).ToList() : ordered,
            notChecked = "Menu and workflow extensions (the index holds no menus or workflow templates), form control names, "
                         + "kernel methods of tables and forms, the attributes of table and form methods, "
                         + "and whether the table or form method a pre- or post-handler names still exists.",
        }, warnings.Count == 0 ? null : warnings);
    }

    private sealed class Checker(MetadataRepository repo, List<Finding> findings, bool depsMissing)
    {
        private readonly Dictionary<string, IReadOnlyList<string>> _kinds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ClassDetails?> _classes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _dataSources = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>What was looked at and could not be judged, as <c>subject -> target</c>.</summary>
        public List<string> Unverified { get; } = [];

        // The form's own data sources and those its extensions add, which X++ names the same way.
        private bool HasDataSource(string form, string dataSource)
        {
            if (!_dataSources.TryGetValue(form, out var names))
            {
                _dataSources[form] = names = repo.ListFormDataSourceNames(form).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in repo.ListFormExtensionPaths(form))
                {
                    try
                    {
                        names.UnionWith(System.Xml.Linq.XDocument.Load(path).Descendants()
                            .Where(e => e.Name.LocalName == "AxFormDataSource")
                            .Select(e => e.Elements().FirstOrDefault(n => n.Name.LocalName == "Name")?.Value.Trim() ?? ""));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
                    { Unverified.Add($"{Path.GetFileNameWithoutExtension(path)} (unreadable) -> {form}"); }
                }
            }
            return names.Contains(dataSource);
        }

        private IReadOnlyList<string> Kinds(string name) =>
            _kinds.TryGetValue(name, out var k) ? k : _kinds[name] = repo.SymbolKinds(name);

        // X++ names ignore case, and code writes classStr(info) for Info: look the class up as the index spells it.
        private ClassDetails? Class(string name) =>
            _classes.TryGetValue(name, out var c) ? c
                : _classes[name] = repo.GetClassDetails(name) ?? (repo.FindClassName(name) is { } spelled ? repo.GetClassDetails(spelled) : null);

        private string MissingSeverity => depsMissing ? "warning" : "error";

        // Kernel types (Common, xInfo, UserInfo and the like) live in the platform binaries, not in the
        // metadata the index reads, so their absence proves nothing.
        private void Missing(string area, string rule, string subject, string target, string message)
        {
            var name = target.Split('.')[0];
            if (D365FO.Core.Validation.ReferenceResolver.IsKernelType(name) || MoreKernelObjects.Contains(name)) return;
            if (rule is "target-missing" or "source-missing")
                message += $" If {name} is a kernel type, add it to {D365FO.Core.Validation.ReferenceResolver.ExtraKernelTypesKey}.";
            findings.Add(new Finding(area, rule, MissingSeverity, subject, target, message));
        }

        /// <summary>False when the target is gone, so its methods are not checked one by one.</summary>
        public bool ExtensionTarget(string subject, string kind, string target, string? member)
        {
            switch (kind)
            {
                case "class":
                    if (Class(target) is not null) return true;
                    Missing("coc", "target-missing", subject, target, $"Class {target} is not in the index: it was removed or renamed.");
                    return false;
                case "table" or "dataentityview" or "view" or "map":
                    if (Kinds(target).Any(k => TableLike.Contains(k))) return true;
                    Missing("coc", "target-missing", subject, target, $"{target} is not in the index as a table, data entity, view or map.");
                    return false;
                case "form" or "formdatasource" or "formdatafield" or "formcontrol":
                    if (!Kinds(target).Contains("form"))
                    {
                        Missing("coc", "target-missing", subject, target, $"Form {target} is not in the index: it was removed or renamed.");
                        return false;
                    }
                    if (kind is "formdatasource" or "formdatafield" && member is not null
                        && !HasDataSource(target, member))
                    {
                        Missing("coc", "datasource-missing", subject, $"{target}.{member}", $"Form {target} has no data source {member} any more.");
                        return false;
                    }
                    return true;
                default:
                    Unverified.Add($"{subject} -> {kind}Str({target})");
                    return false;
            }
        }

        public void Wrapper(string owner, ModelCodeCorpus.CodeMethod method, string kind, string target)
        {
            var subject = $"{owner}.{method.Method}";
            var own = ParseSignature(HeaderOf(method.Code, method.Method));
            if (kind == "class")
            {
                var cls = Class(target)!;
                var found = cls.Methods.FirstOrDefault(m => Same(m.Name, method.Method))
                            ?? cls.InheritedMethods.FirstOrDefault(m => Same(m.Name, method.Method));
                if (found is null)
                {
                    if (AncestryKnown(cls))
                        Missing("coc", "method-missing", subject, $"{target}.{method.Method}",
                            $"Neither {target} nor its base classes declare {method.Method} any more, so the wrapper has nothing to wrap.");
                    else Unverified.Add($"{subject} -> {target}.{method.Method}");
                    return;
                }
                var declaring = found.DeclaringClass ?? target;
                var header = Header("class", declaring, found.Name, found.Signature);
                var attributes = repo.ListMethodAttributes(declaring, found.Name);
                if (attributes.Any(a => Is(a.Name, "Hookable") && IsFalse(a.RawArgs)))
                    findings.Add(new Finding("coc", "not-wrappable", "error", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is now [Hookable(false)], which stops chain of command."));
                else if (attributes.Any(a => Is(a.Name, "Wrappable") && IsFalse(a.RawArgs)))
                    findings.Add(new Finding("coc", "not-wrappable", "error", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is now [Wrappable(false)]."));
                else if (Modifiers(header).Contains("final") && !attributes.Any(a => Is(a.Name, "Wrappable") && !IsFalse(a.RawArgs)))
                    findings.Add(new Finding("coc", "not-wrappable", "error", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is now final, and a final method can be wrapped only when it is [Wrappable(true)]."));
                else if (Modifiers(header).Contains("private"))
                    findings.Add(new Finding("coc", "not-wrappable", "error", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is now private, and private methods cannot be wrapped."));
                if (attributes.FirstOrDefault(a => Is(a.Name, "SysObsolete")) is { Name: not null } obsolete)
                {
                    var note = ObsoleteAnalysisNote(obsolete.RawArgs);
                    findings.Add(new Finding("coc", "target-obsolete", note.Error ? "error" : "warning", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is marked [SysObsolete]" + (note.Message is null ? "." : $": {note.Message}")));
                }
                CompareSignatures(subject, $"{declaring}.{found.Name}", own, ParseSignature(header));
            }
            else if (kind is "table" or "dataentityview" or "view" or "map")
            {
                // A method the object does not declare is the kernel's (insert, validateWrite), which the index does not hold.
                foreach (var k in Kinds(target).Where(k => TableLike.Contains(k)))
                    if (Header(k, target, method.Method, k == "table" ? repo.GetTableMethodSignature(target, method.Method) : null) is { } signature)
                    {
                        CompareSignatures(subject, $"{target}.{method.Method}", own, ParseSignature(signature));
                        break;
                    }
            }
        }

        public void Handler(EventSubscriberRow h)
        {
            var subject = $"{h.SubscriberClass}.{h.SubscriberMethod}";
            switch (h.SourceKind)
            {
                case "Table":
                    if (!Kinds(h.SourceObject).Any(k => TableLike.Contains(k)))
                        Missing("handler", "source-missing", subject, h.SourceObject, $"Table {h.SourceObject} is not in the index: it was removed or renamed.");
                    break;
                case "Form" or "FormDataSource" or "FormControl":
                    if (!Kinds(h.SourceObject).Contains("form"))
                        Missing("handler", "source-missing", subject, h.SourceObject, $"Form {h.SourceObject} is not in the index: it was removed or renamed.");
                    else if (h.SourceKind == "FormDataSource" && h.SourceMember is { } ds
                             && !HasDataSource(h.SourceObject, ds))
                        Missing("handler", "datasource-missing", subject, $"{h.SourceObject}.{ds}", $"Form {h.SourceObject} has no data source {ds} any more.");
                    break;
            }
        }

        public void Subscription(string subject, string args)
        {
            var parts = StrArg().Matches(args).ToList();
            if (parts.Count == 0) return;
            var kind = parts[0].Groups["kind"].Value.ToLowerInvariant();
            var source = parts[0].Groups["a"].Value;
            var d = parts.Count > 1 ? (parts[1].Groups["b"].Success ? parts[1].Groups["b"].Value : parts[1].Groups["a"].Value) : null;
            // The intrinsic names the kind: a form, a table and a class can share one name.
            switch (kind)
            {
                case "class":
                    if (Class(source) is not { } cls) break;
                    if (d is null || cls.Methods.Concat(cls.InheritedMethods).Any(m => Same(m.Name, d))) return;
                    if (AncestryKnown(cls)) DelegateMissing();
                    else Unverified.Add($"{subject} -> {source}.{d}");
                    return;
                case "table" or "dataentityview" or "view" or "map" or "form":
                    var sources = Kinds(source).Where(k => kind == "form" ? k == "form" : TableLike.Contains(k)).ToList();
                    if (sources.Count == 0) break;
                    if (d is null || sources.Any(k => Declares(k, source, d) == true)) return;
                    if (sources.Any(k => Declares(k, source, d) is null)) Unverified.Add($"{subject} -> {source}.{d} (source file not readable)");
                    else DelegateMissing();
                    return;
                default:
                    Unverified.Add($"{subject} -> {kind}Str({source})");
                    return;
            }
            Missing("handler", "source-missing", subject, source, $"{source} is not in the index: it was removed or renamed.");

            void DelegateMissing() =>
                Missing("handler", "delegate-missing", subject, $"{source}.{d}", $"{source} no longer declares the delegate {d}.");
        }

        private readonly Dictionary<(string Kind, string Name), Extract.XppSourceReader.SourceResult?> _sources = [];

        private Extract.XppSourceReader.SourceResult? Source(string kind, string name)
        {
            var key = (kind, name.ToLowerInvariant());
            if (!_sources.TryGetValue(key, out var source))
                _sources[key] = source = repo.FindSourcePath(kind, name) is { } path ? Extract.XppSourceReader.Read(path) : null;
            return source;
        }

        /// <summary>Whether the object's own file declares the method; null when the file cannot be read.</summary>
        private bool? Declares(string kind, string name, string method) =>
            Source(kind, name) is { } source ? Extract.XppSourceReader.FindMethod(source, method) is not null : null;

        /// <summary>
        /// The method's whole header from its file. The index keeps one line of it, which is short for a header
        /// that spans lines and is a macro when one precedes the declaration.
        /// </summary>
        private string? Header(string kind, string owner, string method, string? indexed) =>
            Source(kind, owner) is { } source && Extract.XppSourceReader.FindMethod(source, method) is { } body
                ? HeaderOf(ModelCodeCorpus.Mask(body.Body), method) ?? indexed
                : indexed;

        public void PrePostHandler(string subject, string attribute, string args)
        {
            var parts = StrArg().Matches(args).ToList();
            if (parts.Count < 2) return;
            var kind = parts[0].Groups["kind"].Value.ToLowerInvariant();
            var source = parts[0].Groups["a"].Value;
            var method = parts[1].Groups["b"].Success ? parts[1].Groups["b"].Value : parts[1].Groups["a"].Value;
            if (kind == "class")
            {
                if (Class(source) is not { } cls)
                {
                    Missing("handler", "source-missing", subject, source, $"Class {source} is not in the index: it was removed or renamed.");
                    return;
                }
                var found = cls.Methods.FirstOrDefault(m => Same(m.Name, method)) ?? cls.InheritedMethods.FirstOrDefault(m => Same(m.Name, method));
                if (found is null)
                {
                    if (AncestryKnown(cls))
                        Missing("handler", "method-missing", subject, $"{source}.{method}", $"{source} no longer declares {method}, so the {attribute} handler never runs.");
                    else Unverified.Add($"{subject} -> {source}.{method}");
                    return;
                }
                var declaring = found.DeclaringClass ?? source;
                if (repo.ListMethodAttributes(declaring, found.Name).Any(a => Is(a.Name, "Hookable") && IsFalse(a.RawArgs)))
                    findings.Add(new Finding("handler", "not-hookable", "error", subject, $"{declaring}.{found.Name}",
                        $"{declaring}.{found.Name} is now [Hookable(false)], which stops pre- and post-handlers."));
            }
            else if (kind == "table" && !Kinds(source).Any(k => TableLike.Contains(k)))
                Missing("handler", "source-missing", subject, source, $"Table {source} is not in the index: it was removed or renamed.");
            else if (kind == "form" && !Kinds(source).Contains("form"))
                Missing("handler", "source-missing", subject, source, $"Form {source} is not in the index: it was removed or renamed.");
            else if (kind is not ("table" or "form"))
                Unverified.Add($"{subject} -> {kind}Str({source})");
        }

        public void ObjectExtension(ObjectExtensionRow e)
        {
            string[]? kinds = e.Kind switch
            {
                "Table" => ["table"],
                "Form" => ["form"],
                "Edt" => ["edt"],
                "Enum" => ["enum"],
                "View" => ["view"],
                "Map" => ["map"],
                "DataEntityView" => ["data-entity"],
                "Query" => ["query"],
                "MenuItemDisplay" or "MenuItemAction" or "MenuItemOutput" => ["menu-item"],
                _ => null,
            };
            if (kinds is null || Kinds(e.TargetName).Any(k => kinds.Contains(k))) return;
            Missing("objectExtension", "target-missing", e.ExtensionName, e.TargetName,
                $"{e.Kind} {e.TargetName} is not in the index: it was removed or renamed.");
        }

        private bool AncestryKnown(ClassDetails cls)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var c = cls; c is not null && seen.Add(c.Class.Name);)
            {
                if (string.IsNullOrEmpty(c.Class.Extends)) return true;
                c = Class(c.Class.Extends!);
                if (c is null) return false;
            }
            return false;
        }

        private void CompareSignatures(string subject, string target, Signature? own, Signature? theirs)
        {
            if (own is null || theirs is null) return;
            if (own.IsStatic != theirs.IsStatic)
            {
                findings.Add(new Finding("coc", "signature-mismatch", "error", subject, target,
                    $"{target} is {(theirs.IsStatic ? "" : "not ")}static now, and the wrapper must match."));
                return;
            }
            if (own.Types.Count != theirs.Types.Count || own.Types.Zip(theirs.Types).Any(p => !Same(p.First, p.Second)))
                findings.Add(new Finding("coc", "signature-mismatch", "error", subject, target,
                    $"{target} now takes ({string.Join(", ", theirs.Types)}), the wrapper takes ({string.Join(", ", own.Types)})."));
        }
    }

    internal sealed record Signature(bool IsStatic, IReadOnlyList<string> Types);

    /// <summary>Parameter types and static-ness of a method header. Default values and parameter names are dropped.</summary>
    internal static Signature? ParseSignature(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var open = header.IndexOf('(');
        var close = header.LastIndexOf(')');
        if (open < 0 || close < open) return null;
        var types = new List<string>();
        foreach (var part in SplitTopLevel(header[(open + 1)..close]))
        {
            var p = part.Trim();
            var eq = p.IndexOf('=');
            if (eq >= 0) p = p[..eq].Trim();
            if (p.Length == 0) continue;
            var tokens = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // "Type name" or "Type[] name": the type is everything before the last token.
            types.Add(tokens.Length > 1 ? string.Join(" ", tokens[..^1]) : tokens[0]);
        }
        return new Signature(Modifiers(header).Contains("static"), types);
    }

    private static IEnumerable<string> SplitTopLevel(string s)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '(' or '[' or '<') depth++;
            else if (s[i] is ')' or ']' or '>') depth--;
            else if (s[i] == ',' && depth == 0) { yield return s[start..i]; start = i + 1; }
        }
        yield return s[start..];
    }

    private static HashSet<string> Modifiers(string? header)
    {
        if (string.IsNullOrEmpty(header)) return [];
        var open = header.IndexOf('(');
        var head = open < 0 ? header : header[..open];
        return head.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant()).ToHashSet();
    }

    /// <summary>
    /// The header of a masked method body on one line: modifiers, type, name and the balanced parameter
    /// list, without attributes and macro lines. Null when the name and its list are not found.
    /// </summary>
    internal static string? HeaderOf(string code, string name)
    {
        code = Regex.Replace(code, @"^[ \t]*#[^\n]*", "", RegexOptions.Multiline);
        var at = Regex.Match(code, @"\b" + Regex.Escape(name) + @"\s*\(", RegexOptions.IgnoreCase);
        // The same name inside an attribute's arguments is not the declaration.
        while (at.Success && code.LastIndexOf('[', at.Index) > code.LastIndexOf(']', at.Index)) at = at.NextMatch();
        if (!at.Success) return null;
        var depth = 0;
        for (var i = at.Index + at.Length - 1; i < code.Length; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0)
            {
                var start = code.LastIndexOf(']', at.Index) + 1;
                return Regex.Replace(code[start..(i + 1)], @"\s+", " ").Trim();
            }
        }
        return null;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Is(string attribute, string name) =>
        Same(attribute, name) || Same(attribute, name + "Attribute");

    private static bool IsFalse(string? rawArgs) =>
        rawArgs is not null && Regex.IsMatch(rawArgs, @"^\s*\(?\s*false\b", RegexOptions.IgnoreCase);

    /// <summary>Message and error flag of a <c>[SysObsolete('message', true)]</c> argument list.</summary>
    private static (string? Message, bool Error) ObsoleteAnalysisNote(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs)) return (null, false);
        var message = Regex.Match(rawArgs, @"(['""])(?<m>.*?)\1");
        // The flag is an argument, not a ", true" inside the message.
        var rest = message.Success ? rawArgs.Remove(message.Index, message.Length) : rawArgs;
        var error = Regex.IsMatch(rest, @",\s*true\b", RegexOptions.IgnoreCase);
        return (message.Success ? message.Groups["m"].Value : null, error);
    }
}
