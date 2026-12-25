namespace D365FO.Core;

/// <summary>
/// Standard envelope for every CLI and MCP tool response.
/// Matches the schema in docs/SCHEMA.md so downstream agents can rely on it.
/// </summary>
public sealed record ToolResult<T>(
    bool Ok,
    T? Data,
    ToolError? Error,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>
    /// Set only when a read re-indexed custom models that had changed on disk before it answered
    /// (see <c>IndexReadFreshness</c>). Null, and so left out of the JSON, on every other answer.
    /// </summary>
    public ReadFreshness? Freshness { get; init; }

    /// <summary>
    /// The profile the answer came from, when one is active: its name, and whether the
    /// <c>--profile</c> flag, the environment, a working folder's <c>.d365fo/settings.json</c> or
    /// the global settings chose it. Null, and so left out of the JSON, with no profile.
    /// </summary>
    public ProfileStamp? Profile { get; init; }

    public static ToolResult<T> Success(T data, IReadOnlyList<string>? warnings = null)
        => new(true, data, null, warnings);

    public static ToolResult<T> Fail(string code, string message, string? hint = null)
        => new(false, default, new ToolError(code, message, hint));
}

public sealed record ToolError(string Code, string Message, string? Hint);

/// <summary>What a read re-indexed before it answered.</summary>
/// <param name="Synced">Custom models re-read because they changed on disk after their last sync.</param>
/// <param name="Ms">Time the check and the syncs took, in milliseconds.</param>
public sealed record ReadFreshness(IReadOnlyList<string> Synced, long Ms);
