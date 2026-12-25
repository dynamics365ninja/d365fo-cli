using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.ObjectTypes;

namespace D365FO.Core.Analysis;

/// <summary>
/// One rule from a team rule pack. Exactly one of <see cref="Element"/> and <see cref="Source"/> is set.
/// </summary>
public sealed record LintPackRule(
    string Id, string Severity, string Message, string Fix, string Pack,
    LintElementCheck? Element, LintSourceCheck? Source);

/// <summary>An element rule: the path under the root of each file in <see cref="Folder"/>, and what it must hold.</summary>
public sealed record LintElementCheck(string Folder, string Path, IReadOnlyList<string> Segments, string Condition, string? Value);

/// <summary>A source rule: <see cref="Pattern"/> matches a method of a file in <see cref="Folder"/>, and so does <see cref="Requires"/> when set.</summary>
public sealed record LintSourceCheck(string Folder, Regex Pattern, Regex? Requires);

/// <summary>A pack's severity for a built-in rule: a lint category or a <c>validate xpp</c> rule id.</summary>
public sealed record LintSeverityOverride(string Rule, string Severity, string Pack);

/// <summary>The rules of the rule packs found for one lint run, and the files they came from.</summary>
public sealed class LintRulePackSet
{
    public static readonly LintRulePackSet Empty = new([], []);

    public LintRulePackSet(IReadOnlyList<string> files, IReadOnlyList<LintPackRule> rules,
        IReadOnlyList<LintSeverityOverride>? overrides = null)
    {
        Files = files;
        Rules = rules;
        Overrides = overrides ?? [];
        _byId = rules.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        _overrides = Overrides.ToDictionary(o => o.Rule, StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, LintPackRule> _byId;
    private readonly Dictionary<string, LintSeverityOverride> _overrides;

    public IReadOnlyList<string> Files { get; }
    public IReadOnlyList<LintPackRule> Rules { get; }

    /// <summary>The severities the packs set for built-in rules.</summary>
    public IReadOnlyList<LintSeverityOverride> Overrides { get; }

    public LintPackRule? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The pack's severity for the built-in rule <paramref name="rule"/>, or null when no pack sets one.</summary>
    public LintSeverityOverride? OverrideOf(string rule) => _overrides.GetValueOrDefault(rule);
}

/// <summary>A rule pack file that cannot be used, and why.</summary>
public sealed class LintRulePackException(string file, string reason)
    : InvalidOperationException($"Rule pack '{file}' cannot be used: {reason}")
{
    public string File { get; } = file;
}

/// <summary>
/// Team rule packs for <c>lint</c>: declarative rules in <c>.d365fo/rules/*.json</c> (schema
/// <c>docs/lint-rule-pack.schema.json</c>), for checks that are real for one code base and too
/// specific to ship here. Two shapes only, both evaluated over the AOT files of the models in
/// scope, so a pack cannot run code: an element path with a condition, and a regular expression
/// over method source. A pack that cannot be read is refused, never skipped, because a skipped
/// pack reads as a clean result.
/// </summary>
public static class LintRulePacks
{
    /// <summary>Setting (env, profile or settings.json): rule pack files or folders, semicolon-separated.</summary>
    public const string SettingKey = "D365FO_LINT_RULES_PATH";

    /// <summary>The folder looked for in the current folder, the workspace and each of their parents.</summary>
    public static readonly string FolderName = Path.Combine(".d365fo", "rules");

    /// <summary>The longest one regular expression may run on one method.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly string[] Conditions = ["required", "forbidden", "equals", "notEquals"];
    private static readonly string[] Severities = ["warning", "error"];

    // A built-in rule can also be lowered to a note (the SARIF level lint already uses).
    private static readonly string[] OverrideSeverities = ["note", "warning", "error"];

    // A team prefix, a slash, a name: fleet/table-needs-label. Lower case, because lint matches
    // category names lower-cased. Built-in categories have no slash, so the two never meet.
    private static readonly Regex IdShape = new(@"^[a-z][a-z0-9-]*/[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant);
    private static readonly Regex SegmentShape = new(@"^(\*|[A-Za-z_][A-Za-z0-9_.]*)$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// The packs for a lint run: <c>.d365fo/rules</c> nearest the current folder, nearest the
    /// configured workspace (<c>D365FO_WORKSPACE_PATH</c>), and the files or folders in
    /// <see cref="SettingKey"/>. Null on success, else the <c>BAD_INPUT</c> refusal naming the file.
    /// </summary>
    public static ToolResult<object>? TryLoad(out LintRulePackSet packs)
    {
        packs = LintRulePackSet.Empty;
        try
        {
            var files = Discover(
                [Directory.GetCurrentDirectory(), D365FoSettings.Resolve("D365FO_WORKSPACE_PATH")],
                D365FoSettings.Resolve(SettingKey));
            packs = Load(files);
            return null;
        }
        catch (LintRulePackException ex)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                $"Fix or remove {ex.File}. The format is in docs/lint-rule-pack.schema.json; `d365fo lint --list-rules` shows what loads.");
        }
    }

    /// <summary>
    /// The pack files: for each start folder the nearest <c>.d365fo/rules</c> folder walking up,
    /// then each configured path (a <c>.json</c> file, or a folder of them). Each file once, in
    /// that order. A configured path that does not exist is refused.
    /// </summary>
    public static IReadOnlyList<string> Discover(IEnumerable<string?> startDirs, string? configured)
    {
        var files = new List<string>();
        void Add(string file)
        {
            var full = Path.GetFullPath(file);
            if (!files.Contains(full, StringComparer.OrdinalIgnoreCase)) files.Add(full);
        }

        foreach (var start in startDirs)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
            {
                var rules = Path.Combine(dir.FullName, FolderName);
                if (!Directory.Exists(rules)) continue;
                foreach (var file in JsonFiles(rules)) Add(file);
                break;
            }
        }

        foreach (var entry in (configured ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Directory.Exists(entry)) foreach (var file in JsonFiles(entry)) Add(file);
            else if (File.Exists(entry)) Add(entry);
            else throw new LintRulePackException(entry, $"{SettingKey} names it, and there is no such file or folder.");
        }
        return files;
    }

    /// <summary>Read and check every rule of <paramref name="files"/>. Throws <see cref="LintRulePackException"/> on the first problem.</summary>
    public static LintRulePackSet Load(IReadOnlyList<string> files)
    {
        var rules = new List<LintPackRule>();
        var overrides = new List<LintSeverityOverride>();
        foreach (var file in files)
        {
            PackDto? pack;
            try { pack = JsonSerializer.Deserialize<PackDto>(File.ReadAllText(file), JsonOptions); }
            catch (JsonException ex) { throw new LintRulePackException(file, ex.Message); }
            catch (IOException ex) { throw new LintRulePackException(file, ex.Message); }
            catch (UnauthorizedAccessException ex) { throw new LintRulePackException(file, ex.Message); }
            if (pack is null || (pack.Rules is null && pack.Overrides is null))
                throw new LintRulePackException(file, "it has neither a \"rules\" nor an \"overrides\" array.");

            for (var i = 0; i < (pack.Overrides?.Count ?? 0); i++)
            {
                var o = CheckOverride(file, i, pack.Overrides![i]);
                if (overrides.FirstOrDefault(x => string.Equals(x.Rule, o.Rule, StringComparison.OrdinalIgnoreCase)) is { } twin)
                    throw new LintRulePackException(file, $"the severity of '{o.Rule}' is already set in {twin.Pack}. Set it in one pack.");
                overrides.Add(o);
            }

            for (var i = 0; i < (pack.Rules?.Count ?? 0); i++)
            {
                var rule = Check(file, i, pack.Rules![i]);
                if (rules.FirstOrDefault(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase)) is { } twin)
                    throw new LintRulePackException(file, $"rule '{rule.Id}' is already defined in {twin.Pack}. Rule ids must be unique.");
                rules.Add(rule);
            }
        }
        return new LintRulePackSet(files, rules, overrides);
    }

    /// <summary>The findings of one pack rule over the folders of the models in scope.</summary>
    public static IReadOnlyList<LintHit> Run(LintPackRule rule, IEnumerable<(string Model, string ModelDir)> models, ICollection<string>? warnings)
    {
        var hits = new List<LintHit>();
        var timedOut = new List<string>();
        var folder = rule.Element?.Folder ?? rule.Source!.Folder;
        foreach (var (model, dir) in models)
        {
            var path = Path.Combine(dir, folder);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*.xml"))
            {
                XElement root;
                try { root = XElement.Load(file); }
                catch { continue; }
                var name = Child(root, "Name")?.Value.Trim() ?? Path.GetFileNameWithoutExtension(file);
                if (rule.Element is { } element)
                {
                    if (ElementFact(root, element) is { } fact) hits.Add(new LintHit(name, model, Detail(rule, fact)));
                    continue;
                }
                foreach (var method in root.Descendants().Where(e => e.Name.LocalName == "Method"))
                {
                    if (Child(method, "Source")?.Value is not { } source) continue;
                    var target = $"{name}::{Child(method, "Name")?.Value.Trim() ?? "?"}";
                    try
                    {
                        if (SourceMatches(rule.Source!, source))
                            hits.Add(new LintHit(target, model, Detail(rule, null)));
                    }
                    catch (RegexMatchTimeoutException) { timedOut.Add(target); }
                }
            }
        }
        if (timedOut.Count > 0)
        {
            warnings?.Add($"{rule.Id} ({rule.Pack}): the pattern ran longer than {RegexTimeout.TotalSeconds:0.#} s on "
                + $"{timedOut.Count} method(s), which were not checked ({string.Join(", ", timedOut.Take(5))}{(timedOut.Count > 5 ? ", …" : "")}). "
                + "Make the pattern cheaper (anchor it, avoid nested quantifiers).");
        }
        return hits;
    }

    /// <summary>What is wrong with <paramref name="root"/> under an element rule, or null when nothing is.</summary>
    public static string? ElementFact(XElement root, LintElementCheck check)
    {
        IEnumerable<XElement> nodes = [root];
        foreach (var segment in check.Segments)
            nodes = nodes.SelectMany(n => n.Elements().Where(c => segment == "*" || c.Name.LocalName == segment));
        var found = nodes.ToList();

        static string Text(XElement e) => e.Value.Trim();
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return check.Condition switch
        {
            "required" => found.Any(n => n.HasElements || Text(n).Length > 0) ? null : $"{check.Path} is missing",
            "forbidden" => found.Count == 0 ? null : $"{check.Path} is present",
            // An element D365FO left out holds its default, which is not the value asked for.
            "equals" => found.Count == 0
                ? $"{check.Path} is not set, expected '{check.Value}'"
                : found.FirstOrDefault(n => !Same(Text(n), check.Value!)) is { } other
                    ? $"{check.Path} is '{Text(other)}', expected '{check.Value}'"
                    : null,
            "notEquals" => found.Any(n => Same(Text(n), check.Value!)) ? $"{check.Path} is '{check.Value}'" : null,
            _ => null,
        };
    }

    /// <summary>True when the method source, comments aside, matches the pattern and the <c>requires</c> pattern. May throw <see cref="RegexMatchTimeoutException"/>.</summary>
    public static bool SourceMatches(LintSourceCheck check, string methodSource)
    {
        var code = WithoutComments(methodSource);
        return check.Pattern.IsMatch(code) && (check.Requires is null || check.Requires.IsMatch(code));
    }

    // Comments go, string literals stay: a rule may well be about a literal, never about a comment.
    private static readonly Regex CommentsOrStrings = new(
        @"(?<c>//[^\n]*|/\*.*?\*/)|""(?:[^""\\\r\n]|\\.)*""|'(?:[^'\\\r\n]|\\.)*'",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static string WithoutComments(string source)
        => CommentsOrStrings.Replace(source, m => m.Groups["c"].Success ? " " : m.Value);

    internal static string Detail(LintPackRule rule, string? fact)
        => $"{rule.Message.TrimEnd('.')}{(fact is null ? "" : $" ({fact})")}. {rule.Fix}";

    internal static XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name);

    private static IEnumerable<string> JsonFiles(string dir)
        => Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.OrdinalIgnoreCase);

    private static LintPackRule Check(string file, int index, RuleDto? dto)
    {
        LintRulePackException Bad(string reason)
            => new(file, $"rules[{index}]{(dto?.Id is { Length: > 0 } id ? $" ('{id}')" : "")}: {reason}");

        if (dto is null) throw Bad("is null.");
        var id = dto.Id?.Trim() ?? "";
        if (!IdShape.IsMatch(id))
            throw Bad("\"id\" must be '<team-prefix>/<name>' in lower case, for example 'fleet/table-needs-label'.");
        var prefix = id[..id.IndexOf('/')];
        if (prefix == "d365fo" || LintRules.All.Contains(prefix) || LintRules.All.Contains(id))
            throw Bad($"the prefix '{prefix}' is reserved for the built-in rules. Use your team's own prefix.");
        if (dto.Severity is not { } severity || !Severities.Contains(severity, StringComparer.OrdinalIgnoreCase))
            throw Bad("\"severity\" must be \"warning\" or \"error\".");
        if (string.IsNullOrWhiteSpace(dto.Message)) throw Bad("\"message\" is required.");
        if (string.IsNullOrWhiteSpace(dto.Fix)) throw Bad("\"fix\" is required: say how to put it right.");
        if ((dto.Element is null) == (dto.Source is null)) throw Bad("give exactly one of \"element\" and \"source\".");

        LintElementCheck? element = null;
        LintSourceCheck? source = null;
        if (dto.Element is { } e)
        {
            var folder = Folder(e.Kind, Bad);
            var path = e.Path?.Trim().Trim('/') ?? "";
            var segments = path.Split('/');
            if (path.Length == 0 || !segments.All(SegmentShape.IsMatch))
                throw Bad("\"element.path\" must be element names separated by '/', '*' for any one element, for example 'Fields/*/ExtendedDataType'.");
            if (string.Equals(segments[0], folder, StringComparison.OrdinalIgnoreCase))
                throw Bad($"\"element.path\" starts under the root element: drop the leading '{segments[0]}/'.");
            var condition = Conditions.FirstOrDefault(c => string.Equals(c, e.Condition?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw Bad($"\"element.condition\" must be one of {string.Join(", ", Conditions)}.");
            var needsValue = condition is "equals" or "notEquals";
            if (needsValue && e.Value is null) throw Bad($"\"element.value\" is required with \"{condition}\".");
            if (!needsValue && e.Value is not null) throw Bad($"\"element.value\" has no meaning with \"{condition}\".");
            element = new LintElementCheck(folder, path, segments, condition, e.Value?.Trim());
        }
        else
        {
            var s = dto.Source!;
            var folder = Folder(s.Kind, Bad);
            if (string.IsNullOrWhiteSpace(s.Pattern)) throw Bad("\"source.pattern\" is required.");
            source = new LintSourceCheck(folder, Compile(s.Pattern, "source.pattern", Bad),
                string.IsNullOrWhiteSpace(s.Requires) ? null : Compile(s.Requires, "source.requires", Bad));
        }
        return new LintPackRule(id, severity.ToLowerInvariant(), dto.Message.Trim(), dto.Fix.Trim(), file, element, source);
    }

    private static LintSeverityOverride CheckOverride(string file, int index, OverrideDto? dto)
    {
        LintRulePackException Bad(string reason)
            => new(file, $"overrides[{index}]{(dto?.Rule is { Length: > 0 } r ? $" ('{r}')" : "")}: {reason}");

        if (dto is null) throw Bad("is null.");
        var rule = dto.Rule?.Trim() ?? "";
        // A lint category is lower case, a validator rule id upper case (SEL001): each in its own spelling.
        var category = LintRules.All.FirstOrDefault(c => string.Equals(c, rule, StringComparison.OrdinalIgnoreCase));
        var validator = Validation.XppRuleSources.All.FirstOrDefault(v => string.Equals(v, rule, StringComparison.OrdinalIgnoreCase));
        if (category is null && validator is null)
            throw Bad("\"rule\" must name a built-in lint category (see `d365fo lint --list-rules`) or a `validate xpp` rule id such as SEL001. A pack's own rules take their severity in \"rules\".");
        if (dto.Severity is not { } severity || !OverrideSeverities.Contains(severity.Trim(), StringComparer.OrdinalIgnoreCase))
            throw Bad("\"severity\" must be \"note\", \"warning\" or \"error\".");
        return new LintSeverityOverride(category ?? validator!, severity.Trim().ToLowerInvariant(), file);
    }

    private static string Folder(string? kind, Func<string, LintRulePackException> bad)
        => ObjectTypeRegistry.Find(kind)?.AotSubfolder
           ?? throw bad($"kind '{kind}' is not an AOT object type. Use the root element, for example AxTable or AxClass.");

    private static Regex Compile(string pattern, string field, Func<string, LintRulePackException> bad)
    {
        try { return new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout); }
        catch (ArgumentException ex) { throw bad($"\"{field}\" is not a valid regular expression: {ex.Message}"); }
    }

    private sealed class PackDto
    {
        [JsonPropertyName("$schema")] public string? Schema { get; set; }
        public string? Description { get; set; }
        public List<RuleDto?>? Rules { get; set; }
        public List<OverrideDto?>? Overrides { get; set; }
    }

    private sealed class OverrideDto
    {
        public string? Rule { get; set; }
        public string? Severity { get; set; }
    }

    private sealed class RuleDto
    {
        public string? Id { get; set; }
        public string? Severity { get; set; }
        public string? Message { get; set; }
        public string? Fix { get; set; }
        public ElementDto? Element { get; set; }
        public SourceDto? Source { get; set; }
    }

    private sealed class ElementDto
    {
        public string? Kind { get; set; }
        public string? Path { get; set; }
        public string? Condition { get; set; }
        public string? Value { get; set; }
    }

    private sealed class SourceDto
    {
        public string? Kind { get; set; }
        public string? Pattern { get; set; }
        public string? Requires { get; set; }
    }
}
