using D365FO.Core.Index;

namespace D365FO.Core;

/// <summary>
/// The suffix a new extension gets when the caller names none: <c>CustTable.&lt;Suffix&gt;</c>.
/// </summary>
/// <remarks>
/// A model's name often differs from the suffix its team uses (model <c>ContosoApp</c>, suffix
/// <c>CNT</c>). Each command had its own fallback, the model name or <c>Extension</c>, so a call
/// without a suffix left a misnamed object behind. All of them now ask here: the explicit suffix,
/// else the <see cref="SettingKey"/> setting (environment, active profile, settings.json), else the
/// command's own fallback, with a warning when most extensions of the model use another suffix.
/// </remarks>
public static class ExtensionSuffix
{
    /// <summary>Setting that names the default suffix.</summary>
    public const string SettingKey = "D365FO_EXTENSION_SUFFIX";

    /// <summary>
    /// <paramref name="suffix"/> without surrounding whitespace and leading dots, or null when
    /// nothing is left. <c>.CNT</c> is how the suffix reads in an object name, and composing it as
    /// given produced <c>CustTable..CNT</c>.
    /// </summary>
    public static string? Normalize(string? suffix)
    {
        var s = suffix?.Trim().TrimStart('.').Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>
    /// Why the suffix <paramref name="requested"/>, or the setting when it is null, cannot be part of an
    /// object name; null when it can. The suffix also becomes a file name, so a path in it would write
    /// outside the model's folder, and a bad setting would misname every extension after it.
    /// </summary>
    /// <param name="requested">Suffix the caller asked for, or null.</param>
    /// <param name="inClassName">The suffix goes into a class name (<c>FmDP_CNT</c>), which holds no dot.</param>
    public static string? Problem(string? requested, bool inClassName = false)
    {
        var fromCall = Normalize(requested);
        if ((fromCall ?? Configured()) is not { } suffix
            || (ValidSuffix.IsMatch(suffix) && !(inClassName && suffix.Contains('.')))) return null;
        return $"'{suffix}'{(fromCall is null ? $" (from {SettingKey})" : "")} is not an extension suffix: use letters, digits and underscores, as in CustTable.CNT.";
    }

    // A dot inside is allowed: Microsoft ships <Table>.Extension.Retail.
    private static readonly System.Text.RegularExpressions.Regex ValidSuffix = new(@"\A[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)*\z");

    /// <summary>The configured default suffix, or null when the setting is not set.</summary>
    public static string? Configured() => Normalize(D365FoSettings.Resolve(SettingKey));

    /// <summary>
    /// The suffix to use. <paramref name="warning"/> is set only when <paramref name="fallback"/>
    /// was used and most extensions of <paramref name="model"/> carry another suffix.
    /// </summary>
    /// <param name="requested">Suffix the caller asked for, or null.</param>
    /// <param name="fallback">What the command uses when neither the caller nor the setting names one.</param>
    /// <param name="repo">Index, or null when there is none.</param>
    /// <param name="model">Model the extension is written to, or null when unknown.</param>
    /// <param name="warning">What to tell the caller, or null.</param>
    public static string Resolve(string? requested, string fallback, MetadataRepository? repo, string? model, out string? warning)
    {
        warning = null;
        if ((Normalize(requested) ?? Configured()) is { } suffix) return suffix;

        if (repo is not null && !string.IsNullOrWhiteSpace(model))
        {
            try
            {
                if (Usual(repo.ObjectExtensionNamesInModel(model)) is { } usual
                    && !usual.Equals(fallback, StringComparison.OrdinalIgnoreCase))
                    warning = $"No extension suffix was given, so '{fallback}' was used, but most extensions in {model} use '{usual}'. "
                        + $"Pass the suffix, or set the default: `d365fo config set {SettingKey} {usual}`.";
            }
            catch { /* convention hint only */ }
        }
        return fallback;
    }

    /// <summary>
    /// The suffix at least half of <paramref name="extensionNames"/> carry
    /// (<c>CustTable.CNT</c> gives <c>CNT</c>), else null.
    /// </summary>
    public static string? Usual(IReadOnlyList<string> extensionNames)
    {
        var top = extensionNames
            .Select(n => n.IndexOf('.') is var dot && dot > 0 ? Normalize(n[dot..]) : null)
            .OfType<string>()
            .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return top is not null && top.Count() * 2 >= extensionNames.Count ? top.Key : null;
    }
}
