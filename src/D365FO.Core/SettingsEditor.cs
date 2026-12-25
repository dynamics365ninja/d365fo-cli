namespace D365FO.Core;

/// <summary>
/// <c>config set</c>: change one setting in the global <c>settings.json</c> or in a profile file,
/// and say which value is in effect afterwards.
/// </summary>
/// <remarks>
/// The list settings are kept as the separated text they are stored as. <c>--add</c> and
/// <c>--remove</c> read the list from the file being written, not the effective value, so an
/// environment variable or another file's value is never copied into this one.
/// </remarks>
public static class SettingsEditor
{
    /// <summary>Settings that hold a list, and the separator each is written with.</summary>
    public static readonly IReadOnlyDictionary<string, char> ListKeys = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase)
    {
        ["D365FO_CUSTOM_MODELS"] = ',',
        ["D365FO_CUSTOM_PACKAGES_PATH"] = ';',
        [D365FoSettings.ReadOnlyPackagesKey] = ';',
        ["D365FO_LABEL_LANGUAGES"] = ',',
    };

    /// <summary>The change asked for.</summary>
    public enum Action { Set, Add, Remove, Unset }

    /// <summary>What <see cref="Apply"/> did.</summary>
    /// <param name="Key">The setting.</param>
    /// <param name="File">The file written: settings.json or the profile file.</param>
    /// <param name="Before">The value in that file before.</param>
    /// <param name="After">The value in that file now (null when unset).</param>
    /// <param name="Changed">False when the file already held that value.</param>
    /// <param name="Effective">The value commands now use.</param>
    /// <param name="EffectiveSource">Where that value comes from: env, profile:&lt;name&gt; or settings.</param>
    public sealed record Result(string Key, string File, string? Before, string? After, bool Changed, string? Effective, string? EffectiveSource);

    /// <summary>
    /// Change <paramref name="key"/> in <paramref name="profile"/>'s file, or in settings.json when
    /// it is null. Throws <see cref="ArgumentException"/> for a list action on a key that is not a list.
    /// </summary>
    public static Result Apply(string key, Action action, string? value, string? profile)
    {
        if (action is Action.Add or Action.Remove && !ListKeys.ContainsKey(key))
            throw new ArgumentException($"{key} is not a list setting. Lists: {string.Join(", ", ListKeys.Keys)}.");
        if (action is not Action.Unset && string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A value is required.");

        var current = profile is null ? D365FoSettings.ReadGlobalJson() : D365FoProfiles.Load(profile);
        current.TryGetValue(key, out var before);
        var after = action switch
        {
            Action.Set => value!.Trim(),
            Action.Unset => null,
            Action.Add => AddTo(before, value!, ListKeys[key]),
            _ => RemoveFrom(before, value!, ListKeys[key]),
        };
        var changed = !string.Equals(before ?? "", after ?? "", StringComparison.Ordinal);

        string file;
        if (profile is null)
        {
            file = D365FoSettings.ConfigPathOverrideForTests ?? D365FoSettings.GetDefaultConfigPath();
            if (changed)
            {
                if (after is null) D365FoSettings.SaveJsonConfig(new Dictionary<string, string>(), remove: [key]);
                else D365FoSettings.SaveJsonConfig(new Dictionary<string, string> { [key] = after });
            }
        }
        else
        {
            file = D365FoProfiles.GetProfilePath(profile);
            if (changed)
            {
                if (after is null) D365FoProfiles.Save(profile, new Dictionary<string, string>(), remove: [key]);
                else D365FoProfiles.Save(profile, new Dictionary<string, string> { [key] = after });
            }
        }

        var (effective, source) = D365FoSettings.ResolveWithSource(key);
        return new Result(key, file, before, after, changed, effective, source);
    }

    /// <summary><paramref name="value"/> added to the list, unless it is there already (case ignored).</summary>
    public static string AddTo(string? list, string value, char separator)
    {
        var items = Items(list);
        foreach (var v in Items(value))
            if (!items.Contains(v, StringComparer.OrdinalIgnoreCase)) items.Add(v);
        return string.Join(separator, items);
    }

    /// <summary>The list without <paramref name="value"/> (case ignored); null when nothing is left.</summary>
    public static string? RemoveFrom(string? list, string value, char separator)
    {
        var drop = Items(value);
        var items = Items(list).Where(i => !drop.Contains(i, StringComparer.OrdinalIgnoreCase)).ToList();
        return items.Count == 0 ? null : string.Join(separator, items);
    }

    private static List<string> Items(string? list) =>
        string.IsNullOrWhiteSpace(list)
            ? []
            : list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
