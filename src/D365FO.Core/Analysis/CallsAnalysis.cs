using System.Text.RegularExpressions;
using D365FO.Core.Extract;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// <c>analyze calls</c>: the call tree around one method — what it calls (callees), read from
/// its body and followed into the bodies it reaches, and what calls it (callers), searched in
/// the X++ corpus.
/// </summary>
/// <remarks>
/// <para>
/// Callees are resolved by reading: <c>Class::method(</c>, <c>new Class(</c>, <c>super(</c>,
/// <c>this.method(</c> (looked up the extends chain to the class that declares it), and
/// <c>x.method(</c> when <c>x</c> is a local, a parameter, a member or an X++ global whose
/// declared type the code names. A call whose receiver type cannot be read is listed as
/// unresolved rather than guessed, and a method the index does not declare on a known type
/// (a kernel method such as <c>insert</c> on a table buffer) is listed as resolved to the type
/// with <c>declared: false</c>; neither is followed.
/// </para>
/// <para>
/// Callers come from the same method-body search as <c>find refs Owner.member</c>: methods that
/// name the member and also mention the owner, or belong to it. It is text, so an unrelated
/// <c>x.run()</c> in a method that happens to mention the owner is a possible false positive,
/// and the search scope (source-indexed and custom models unless widened) is reported with it.
/// </para>
/// </remarks>
public static partial class CallsAnalysis
{
    /// <summary>Most nodes a tree holds before it is cut; the answer says when it was.</summary>
    public const int DefaultNodeBudget = 200;

    /// <summary>Build the tree.</summary>
    /// <param name="repo">Index.</param>
    /// <param name="target"><c>Owner::method</c> or <c>Owner.method</c>; the owner is a class or a table.</param>
    /// <param name="direction">callees, callers or both.</param>
    /// <param name="depth">Callee levels to follow (1 to 5).</param>
    /// <param name="callerDepth">Caller levels to follow (1 to 3); each level is one corpus search per caller.</param>
    /// <param name="model">Restrict the caller search to one model.</param>
    /// <param name="allModels">Search every model for callers, scanning from disk the ones without a source index.</param>
    /// <param name="nodeBudget">Most nodes per tree.</param>
    public static ToolResult<object> Run(
        MetadataRepository repo, string? target, string direction = "both", int depth = 2, int callerDepth = 1,
        string? model = null, bool allModels = false, int nodeBudget = DefaultNodeBudget)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var parsed = target is null ? Match.Empty : TargetForm().Match(target.Trim());
        if (!parsed.Success)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{target}' is not a method: name it as Owner::method or Owner.method.",
                "For example `d365fo analyze calls SalesFormLetter::run`.");
        direction = (direction ?? "both").Trim().ToLowerInvariant();
        if (direction is not ("both" or "callers" or "callees"))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--direction '{direction}' is not one of both, callers, callees.");
        if (!ModelFilter.TryResolve(repo, model, out model, out var badModel)) return badModel!;
        depth = Math.Clamp(depth, 1, 5);
        callerDepth = Math.Clamp(callerDepth, 1, 3);
        nodeBudget = nodeBudget <= 0 ? DefaultNodeBudget : nodeBudget;

        var reader = new Reader(repo);
        var root = reader.Resolve(parsed.Groups["owner"].Value, parsed.Groups["method"].Value);
        if (root is null || !root.Declared)
            return ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"No indexed class or table declares '{parsed.Groups["owner"].Value}::{parsed.Groups["method"].Value}'.",
                "Check the spelling with `d365fo get method <Owner> <method>`, or `d365fo find object <Owner>`.");

        var warnings = new List<string>();
        object? callees = null, callers = null;
        bool calleesCut = false, callersCut = false;
        object? callerSearch = null;

        if (direction is "both" or "callees")
        {
            var budget = new Budget(nodeBudget);
            callees = reader.Callees(root, depth, [root.Key], budget);
            calleesCut = budget.Cut;
            if (reader.UnreadSource > 0)
                warnings.Add($"{reader.UnreadSource} method bodies could not be read from disk, so their callees are missing.");
        }

        if (direction is "both" or "callers")
        {
            var budget = new Budget(nodeBudget);
            var searches = new List<SourceRefResult>();
            callers = Callers(repo, root, callerDepth, model, allModels, [root.Key], budget, searches);
            callersCut = budget.Cut;
            var blind = searches.FirstOrDefault(s => !s.Searched);
            if (blind?.Caveat is { } c) warnings.Add(c);
            var first = searches.FirstOrDefault();
            callerSearch = first is null ? null : new
            {
                via = first.Via,
                searches = searches.Count,
                filesScanned = searches.Sum(s => s.FilesScanned),
                scope = MethodSourceSearch.CoveragePayload(first.Coverage),
                truncated = searches.Any(s => s.Truncated) ? true : (bool?)null,
            };
        }

        return ToolResult<object>.Success(new
        {
            root = new { target = root.Key, ownerKind = root.OwnerKind, model = root.Model, signature = root.Signature },
            direction,
            depth,
            callerDepth = direction == "callees" ? (int?)null : callerDepth,
            callees,
            calleesTruncated = calleesCut ? true : (bool?)null,
            callers,
            callersTruncated = callersCut ? true : (bool?)null,
            callerSearch,
            note = "Callees are read from the bodies: `resolved: false` is a call whose receiver type the code does not "
                 + "name, `declared: false` a method the index does not declare on that type (kernel, or a base class "
                 + "that is not indexed), and neither is followed. A node at the last level of `depth` or `callerDepth` "
                 + "is not expanded, so it may have calls of its own. Calls written without an owner (Global functions "
                 + "such as info(), and `next` in a chain-of-command method) are not listed. Callers are a text search for the member in methods that also mention the owner: check "
                 + "the line before relying on one.",
        }, warnings.Count == 0 ? null : warnings);
    }

    private static List<object> Callers(
        MetadataRepository repo, Resolved target, int depth, string? model, bool allModels,
        HashSet<string> path, Budget budget, List<SourceRefResult> searches)
    {
        var result = MethodSourceSearch.Find(repo, $"{target.Owner}.{target.Method}", kind: null, model: model,
            limit: Math.Max(budget.Left, 1), sampleLinesPerHit: 2, allModels: allModels);
        searches.Add(result);

        var nodes = new List<object>();
        foreach (var hit in result.Hits)
        {
            var method = MethodSourceSearch.MethodNameOf(hit);
            var key = $"{hit.Name}::{method}";
            if (string.Equals(key, target.Key, StringComparison.OrdinalIgnoreCase)) continue;
            if (!budget.Take()) break;
            var recursive = path.Contains(key);
            List<object>? children = null;
            if (!recursive && depth > 1 && !string.Equals(hit.Kind, "form", StringComparison.OrdinalIgnoreCase))
            {
                path.Add(key);
                children = Callers(repo, new Resolved(hit.Name, method, hit.Kind, hit.Model, null, true, hit.Path),
                    depth - 1, model, allModels, path, budget, searches);
                path.Remove(key);
            }
            nodes.Add(new
            {
                caller = key,
                ownerKind = hit.Kind,
                model = hit.Model,
                lines = hit.Matches.Select(m => new { m.Line, m.Text }),
                recursive = recursive ? true : (bool?)null,
                callers = children is { Count: > 0 } ? children : null,
            });
        }
        return nodes;
    }

    /// <summary>A method the index knows, or a call resolved to a type that does not declare it.</summary>
    internal sealed record Resolved(
        string Owner, string Method, string OwnerKind, string? Model, string? Signature, bool Declared, string? SourcePath)
    {
        public string Key => $"{Owner}::{Method}";
    }

    private sealed class Budget(int size)
    {
        private int _used;
        public bool Cut { get; private set; }
        public int Left => size - _used;
        public bool Take()
        {
            if (_used >= size) { Cut = true; return false; }
            _used++;
            return true;
        }
    }

    /// <summary>Index lookups and file reads, each done once per name.</summary>
    private sealed class Reader(MetadataRepository repo)
    {
        private readonly Dictionary<string, ClassDetails?> _classes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TableDetails?> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XppSourceReader.SourceResult?> _files = new(StringComparer.OrdinalIgnoreCase);
        public int UnreadSource { get; private set; }

        private readonly Dictionary<string, string?> _spelling = new(StringComparer.OrdinalIgnoreCase);

        // X++ ignores case and the detail lookups do not: custTable::find() is CustTable::find().
        private string? Spelled(string name)
        {
            if (!_spelling.TryGetValue(name, out var s)) _spelling[name] = s = repo.SpellingOf(name);
            return s;
        }

        private ClassDetails? Class(string name)
        {
            if (!_classes.TryGetValue(name, out var d))
                _classes[name] = d = Spelled(name) is { } spelled ? repo.GetClassDetails(spelled) : null;
            return d;
        }

        /// <summary>The class <paramref name="name"/> extends, or null.</summary>
        public string? ParentOf(string name) => Class(name)?.Class.Extends is { Length: > 0 } p ? p : null;

        private TableDetails? Table(string name)
        {
            if (!_tables.TryGetValue(name, out var d)) 
                _tables[name] = d = Spelled(name) is { } spelled ? repo.GetTableDetails(spelled) : null;
            return d;
        }

        /// <summary>
        /// The method <paramref name="method"/> as <paramref name="type"/> answers it: its own, or
        /// the nearest ancestor's. Null when the index knows no class or table of that name.
        /// </summary>
        public Resolved? Resolve(string type, string method)
        {
            if (Class(type) is { } c)
            {
                var own = c.Methods.FirstOrDefault(m => string.Equals(m.Name, method, StringComparison.OrdinalIgnoreCase));
                if (own is not null)
                    return new Resolved(c.Class.Name, own.Name, "class", c.Class.Model, own.Signature, true, c.Class.SourcePath);
                var inherited = c.InheritedMethods.FirstOrDefault(m => string.Equals(m.Name, method, StringComparison.OrdinalIgnoreCase));
                if (inherited?.DeclaringClass is { } declaring && Class(declaring) is { } dc)
                    return new Resolved(dc.Class.Name, inherited.Name, "class", dc.Class.Model, inherited.Signature, true, dc.Class.SourcePath);
                return new Resolved(c.Class.Name, method, "class", c.Class.Model, null, false, null);
            }
            if (Table(type) is { } t)
            {
                var own = t.Methods.FirstOrDefault(m => string.Equals(m.Name, method, StringComparison.OrdinalIgnoreCase));
                return own is null
                    ? new Resolved(t.Table.Name, method, "table", t.Table.Model, null, false, null)
                    : new Resolved(t.Table.Name, own.Name, "table", t.Table.Model, own.Signature, true, t.Table.SourcePath);
            }
            return null;
        }

        private string? Body(Resolved r)
        {
            if (r.SourcePath is not { Length: > 0 } path) return null;
            if (!_files.TryGetValue(path, out var src)) _files[path] = src = XppSourceReader.Read(path);
            return src is null ? null : XppSourceReader.FindMethod(src, r.Method)?.Body;
        }

        private string? Declaration(Resolved r)
        {
            if (r.SourcePath is not { Length: > 0 } path) return null;
            if (!_files.TryGetValue(path, out var src)) _files[path] = src = XppSourceReader.Read(path);
            return src?.Declaration;
        }

        public List<object> Callees(Resolved from, int depth, HashSet<string> path, Budget budget)
        {
            var nodes = new List<object>();
            var body = Body(from);
            if (body is null)
            {
                UnreadSource++;
                return nodes;
            }
            var code = ModelCodeCorpus.Mask(body);
            var types = DeclaredTypes(code);
            if (Declaration(from) is { } decl)
                foreach (var (v, t) in DeclaredTypes(ModelCodeCorpus.Mask(decl))) types.TryAdd(v, t);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var call in Calls(code, from, types, this))
            {
                if (!seen.Add(call.Text)) continue;
                if (!budget.Take()) break;
                var line = ModelCodeCorpus.LineOf(code, call.Index);
                if (call.Target is null)
                {
                    nodes.Add(new { call = call.Text, kind = call.Kind, line, resolved = false });
                    continue;
                }
                var t = call.Target;
                var recursive = path.Contains(t.Key);
                List<object>? children = null;
                if (t.Declared && !recursive && depth > 1)
                {
                    path.Add(t.Key);
                    children = Callees(t, depth - 1, path, budget);
                    path.Remove(t.Key);
                }
                nodes.Add(new
                {
                    call = call.Text,
                    kind = call.Kind,
                    line,
                    target = t.Key,
                    ownerKind = t.OwnerKind,
                    model = t.Model,
                    declared = t.Declared ? (bool?)null : false,
                    recursive = recursive ? true : (bool?)null,
                    callees = children is { Count: > 0 } ? children : null,
                });
            }
            return nodes;
        }
    }

    private sealed record Call(string Text, string Kind, int Index, Resolved? Target);

    /// <summary>The calls in <paramref name="code"/>, in source order.</summary>
    private static IEnumerable<Call> Calls(string code, Resolved from, Dictionary<string, string> types, Reader reader)
    {
        var calls = new List<Call>();
        foreach (Match m in StaticCall().Matches(code))
        {
            var cls = m.Groups["cls"].Value;
            if (cls is "super" or "this") continue;
            calls.Add(new Call($"{cls}::{m.Groups["m"].Value}", "static", m.Groups["m"].Index,
                reader.Resolve(cls, m.Groups["m"].Value)));
        }
        foreach (Match m in NewCall().Matches(code))
            calls.Add(new Call($"new {m.Groups["cls"].Value}", "new", m.Groups["cls"].Index,
                reader.Resolve(m.Groups["cls"].Value, "new")));
        foreach (Match m in SuperCall().Matches(code))
        {
            // super() calls the same method one level up the extends chain.
            var parent = from.OwnerKind == "class" ? reader.ParentOf(from.Owner) : null;
            calls.Add(new Call("super", "super", m.Index, parent is null ? null : reader.Resolve(parent, from.Method)));
        }
        foreach (Match m in InstanceCall().Matches(code))
        {
            var receiver = m.Groups["recv"].Success ? m.Groups["recv"].Value : null;
            var name = m.Groups["m"].Value;
            string? type = receiver is null ? null
                : string.Equals(receiver, "this", StringComparison.OrdinalIgnoreCase) ? from.Owner
                : types.TryGetValue(receiver, out var t) ? t
                : GlobalVariables.TryGetValue(receiver, out var g) ? g : null;
            var text = $"{receiver ?? "(…)"}.{name}";
            calls.Add(new Call(text, receiver is not null && receiver.Equals("this", StringComparison.OrdinalIgnoreCase) ? "this" : "instance",
                m.Groups["m"].Index, type is null ? null : reader.Resolve(type, name)));
        }
        return calls.OrderBy(c => c.Index);
    }

    /// <summary>Local variables, parameters and members with their declared type.</summary>
    private static Dictionary<string, string> DeclaredTypes(string code)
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

    [GeneratedRegex(@"^(?<owner>[A-Za-z_]\w*)\s*(?:::|\.)\s*(?<method>[A-Za-z_]\w*)$")]
    private static partial Regex TargetForm();

    [GeneratedRegex(@"(?<![.#\w])(?<cls>[A-Za-z_]\w*)\s*::\s*(?<m>[A-Za-z_]\w*)\s*\(")]
    private static partial Regex StaticCall();

    [GeneratedRegex(@"\bnew\s+(?<cls>[A-Za-z_]\w*)\s*\(")]
    private static partial Regex NewCall();

    [GeneratedRegex(@"(?<![.\w])super\s*\(")]
    private static partial Regex SuperCall();

    [GeneratedRegex(@"(?:(?<![#\w])(?<recv>[A-Za-z_]\w*)|\))\s*\.\s*(?<m>[A-Za-z_]\w*)\s*\(")]
    private static partial Regex InstanceCall();

    [GeneratedRegex(@"(?<![\w.])(?<type>[A-Za-z_]\w*)\s+(?<var>[A-Za-z_]\w*)\s*(?=[;=,)])")]
    private static partial Regex Declaration();
}
