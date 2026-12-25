using D365FO.Core.Analysis;
using D365FO.Core.Index;

namespace D365FO.Core.Ops;

/// <summary>
/// What a <c>bp check</c> reports beyond the project filter: the objects named with
/// <c>--object</c>, the objects changed against a git ref (<c>--changed</c>), the findings a
/// baseline does not hold (<c>--baseline</c>), and SARIF instead of the JSON envelope.
/// </summary>
/// <remarks>
/// xppbp checks the whole model whatever is asked, and a model that has carried its findings for
/// years buries the one a change just added. These cut what is reported, never what xppbp runs.
/// </remarks>
public sealed record BpCheckScope(
    IReadOnlyList<string>? Objects = null,
    string? ChangedRef = null,
    string? Baseline = null,
    string? WriteBaseline = null,
    bool Sarif = false)
{
    /// <summary>The <see cref="FindingBaseline.Tool"/> of a <c>bp check</c> baseline.</summary>
    public const string BaselineTool = "bp check";

    public static readonly BpCheckScope None = new();

    /// <summary>A baseline finding for <paramref name="d"/>: the moniker, its dynamics:// path and the message.</summary>
    public static BaselineFinding Describe(BpDiagnostics.Diagnostic d) => new(d.Moniker, d.Path, d.Message);

    /// <summary>
    /// The objects of <paramref name="modelDir"/> changed against <paramref name="baseRef"/> (and
    /// untracked), as (AOT folder without <c>Ax</c>, name), or null with the reason.
    /// </summary>
    public static (IReadOnlyList<(string Type, string Name)>? Objects, string? Error) ChangedObjects(string modelDir, string baseRef)
    {
        var (files, error) = WorkspaceReview.ChangedFiles(modelDir, baseRef);
        if (files is null) return (null, error);
        return (files
            .Where(f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Folder: Path.GetFileName(Path.GetDirectoryName(f)) ?? "", Name: Path.GetFileNameWithoutExtension(f)))
            .Where(o => o.Folder.StartsWith("Ax", StringComparison.Ordinal) && o.Folder.Length > 2)
            .Select(o => (o.Folder[2..], o.Name))
            .Distinct()
            .ToList(), null);
    }

    /// <summary>Whether <paramref name="d"/> is on an object named in <paramref name="names"/>, of any kind.</summary>
    public static bool OnObject(BpDiagnostics.Diagnostic d, IReadOnlyList<string> names)
        => names.Any(n => string.Equals(n.Trim(), d.ObjectName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// SARIF 2.1.0 for <paramref name="findings"/>: one rule per moniker, a result per finding with
    /// its level (Error, Warning, Informational as error, warning, note), the dynamics:// path as a
    /// logical location and, when <paramref name="locate"/> finds the object's file, the file.
    /// </summary>
    /// <remarks>
    /// xppbp counts lines in the object's X++ source (declaration and methods joined), not in its
    /// XML file, and writes 0 where it has none. A <c>region</c> of those would mark an unrelated
    /// line of the file, and SARIF refuses 0, so the X++ line and column are properties.
    /// </remarks>
    public static Dictionary<string, object?> ToSarif(string model, IReadOnlyList<BpDiagnostics.Diagnostic> findings,
        Func<BpDiagnostics.Diagnostic, string?>? locate = null)
    {
        static string Level(string severity) => severity.ToLowerInvariant() switch
        {
            "error" => "error",
            "warning" => "warning",
            _ => "note",
        };

        var rules = findings.GroupBy(d => d.Moniker, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new
            {
                id = g.Key,
                name = g.Key,
                shortDescription = new { text = Knowledge.BpMonikerCatalog.Find(g.Key)?.Message is { Length: > 0 } m ? m : g.Key },
                defaultConfiguration = new { level = Level(g.First().Severity) },
            }).ToArray();

        var results = findings.Select(d =>
        {
            var file = locate?.Invoke(d);
            return new
            {
                ruleId = d.Moniker,
                level = Level(d.Severity),
                message = new { text = d.Message.Length > 0 ? d.Message : d.Moniker },
                locations = new[]
                {
                    new
                    {
                        physicalLocation = file is null ? null : new
                        {
                            artifactLocation = new { uri = new Uri(Path.GetFullPath(file)).AbsoluteUri },
                        },
                        logicalLocations = new[] { new { fullyQualifiedName = d.Path, name = d.ObjectName, kind = "module" } },
                    },
                },
                properties = new { model, objectType = d.ObjectType, sourceLine = d.Line is > 0 ? d.Line : null, sourceColumn = d.Column is > 0 ? d.Column : null },
            };
        }).ToArray();

        return new Dictionary<string, object?>
        {
            ["$schema"] = "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "xppbp",
                            fullName = "Dynamics 365 Finance and Operations best practice checks (xppbp.exe), through d365fo-cli",
                            version = ProductVersion.Version,
                            rules,
                        },
                    },
                    results,
                },
            },
        };
    }

    /// <summary>
    /// A SARIF locator over <paramref name="modelDir"/>: a finding's object file, from the AOT
    /// folder its path names (<c>EdtString</c> and the other EDT spellings are in <c>AxEdt</c>,
    /// <c>QuerySimple</c> is in <c>AxQuery</c>).
    /// </summary>
    public static Func<BpDiagnostics.Diagnostic, string?> FileLocator(string? modelDir)
        => d =>
        {
            if (modelDir is null || d.ObjectType.Length == 0 || d.ObjectName.Length == 0) return null;
            var folder = d.ObjectType switch
            {
                "QuerySimple" => "AxQuery",
                var t when t.StartsWith("Edt", StringComparison.Ordinal) && !t.EndsWith("Extension", StringComparison.Ordinal) => "AxEdt",
                var t => "Ax" + t,
            };
            var file = Path.Combine(modelDir, folder, d.ObjectName + ".xml");
            return File.Exists(file) ? file : null;
        };

    /// <summary>The folder of <paramref name="model"/> under <paramref name="metadataRoot"/>, or null.</summary>
    public static string? ModelDir(string metadataRoot, string model)
        => Directory.Exists(metadataRoot) ? IndexSync.EnumerateModelDirs(metadataRoot, model).FirstOrDefault() : null;
}
