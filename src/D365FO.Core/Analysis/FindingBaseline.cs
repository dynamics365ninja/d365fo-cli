using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace D365FO.Core.Analysis;

/// <summary>One finding as a baseline file keeps it: the rule, the object or element it is on, and its text.</summary>
public sealed record BaselineFinding(string Rule, string Target, string? Detail);

/// <summary>
/// The findings a code base already has, kept in a file so that a run reports only the new
/// ones. <c>lint --baseline</c> and <c>bp check --baseline</c> both use it. A finding is matched
/// by its rule, its target and its text with line and column numbers left out, so an edit above
/// it that moves it down does not make it new. Matching counts: a baseline that holds one finding
/// of a key hides one, and a second identical finding is reported as new.
/// </summary>
public sealed class FindingBaseline
{
    /// <summary>The <c>kind</c> written into every baseline file.</summary>
    public const string Kind = "d365fo-findings-baseline";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // "line 12:", "(12,5)", "line 12, column 5" and "Line=12": a position, not part of what the finding says.
    private static readonly Regex Positions = new(
        @"\bline\s*[=:]?\s*\d+(\s*,\s*col(umn)?\s*[=:]?\s*\d+)?\s*:?|\(\d+\s*,\s*\d+\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, int> _counts;

    private FindingBaseline(string tool, IReadOnlyList<BaselineFinding> findings)
    {
        Tool = tool;
        Findings = findings;
        _counts = findings.GroupBy(Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    /// <summary>The command the baseline was written by (<c>lint</c>, <c>bp check</c>).</summary>
    public string Tool { get; }

    /// <summary>Every finding of the baseline.</summary>
    public IReadOnlyList<BaselineFinding> Findings { get; }

    /// <summary>A baseline of <paramref name="findings"/>, ordered so that the file diffs well.</summary>
    public static FindingBaseline Of(string tool, IEnumerable<BaselineFinding> findings)
        => new(tool, findings
            .OrderBy(f => f.Rule, StringComparer.Ordinal)
            .ThenBy(f => f.Target, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Detail, StringComparer.Ordinal)
            .ToList());

    /// <summary>The matching key of a finding: rule, target and text, case-insensitive, positions removed.</summary>
    public static string Key(BaselineFinding f)
        => string.Join('\u001f', f.Rule, f.Target, Normalize(f.Detail)).ToLowerInvariant();

    private static string Normalize(string? detail)
        => Regex.Replace(Positions.Replace(detail ?? "", " "), @"\s+", " ").Trim();

    /// <summary>
    /// Split <paramref name="findings"/> into the new ones and the count the baseline hid. The
    /// order of the new findings is kept.
    /// </summary>
    public (IReadOnlyList<T> New, int Known) Split<T>(IEnumerable<T> findings, Func<T, BaselineFinding> describe)
    {
        var left = new Dictionary<string, int>(_counts, StringComparer.Ordinal);
        var fresh = new List<T>();
        var known = 0;
        foreach (var item in findings)
        {
            var key = Key(describe(item));
            if (left.TryGetValue(key, out var n) && n > 0)
            {
                left[key] = n - 1;
                known++;
            }
            else fresh.Add(item);
        }
        return (fresh, known);
    }

    /// <summary>How many findings of the baseline <see cref="Split"/> did not meet: fixed since, or moved to another target.</summary>
    public int Unmatched<T>(IEnumerable<T> findings, Func<T, BaselineFinding> describe)
    {
        var left = new Dictionary<string, int>(_counts, StringComparer.Ordinal);
        foreach (var item in findings)
        {
            var key = Key(describe(item));
            if (left.TryGetValue(key, out var n) && n > 0) left[key] = n - 1;
        }
        return left.Values.Sum();
    }

    /// <summary>Write the baseline to <paramref name="path"/>, creating its folder.</summary>
    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var dto = new FileDto { Kind = FindingBaseline.Kind, Tool = Tool, Count = Findings.Count, Findings = [.. Findings] };
        File.WriteAllText(full, JsonSerializer.Serialize(dto, JsonOptions) + Environment.NewLine);
    }

    /// <summary>
    /// Read the baseline at <paramref name="path"/>. Null with the reason when the file is missing,
    /// is not a baseline, or was written by another command: a baseline that cannot be read must
    /// not pass for an empty one, which would report every finding as new.
    /// </summary>
    public static (FindingBaseline? Baseline, string? Error) Load(string path, string tool)
    {
        if (!File.Exists(path)) return (null, $"there is no baseline file at {path}");
        FileDto? dto;
        try { dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), JsonOptions); }
        catch (JsonException ex) { return (null, $"{path} is not valid JSON: {ex.Message}"); }
        catch (IOException ex) { return (null, ex.Message); }
        catch (UnauthorizedAccessException ex) { return (null, ex.Message); }
        if (dto is null || !string.Equals(dto.Kind, Kind, StringComparison.Ordinal) || dto.Findings is null)
            return (null, $"{path} is not a findings baseline (expected \"kind\": \"{Kind}\")");
        if (!string.Equals(dto.Tool, tool, StringComparison.OrdinalIgnoreCase))
            return (null, $"{path} is a baseline of `{dto.Tool}`, not of `{tool}`");
        var findings = dto.Findings
            .Where(f => !string.IsNullOrWhiteSpace(f.Rule) && !string.IsNullOrWhiteSpace(f.Target))
            .ToList();
        return (new FindingBaseline(dto.Tool!, findings), null);
    }

    private sealed class FileDto
    {
        public string? Kind { get; set; }
        public string? Tool { get; set; }
        public int Count { get; set; }
        public List<BaselineFinding>? Findings { get; set; }
    }
}
