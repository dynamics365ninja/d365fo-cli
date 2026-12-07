using D365FO.Core.Index;

namespace D365FO.Cli;

/// <summary>
/// Read-through freshness for one-shot CLI reads, opt-in with <c>D365FO_READ_FRESHNESS_CLI=1</c>.
/// </summary>
/// <remarks>
/// <para>
/// The MCP adapter checks before every read (at most once per TTL). A one-shot CLI process has
/// no earlier call to share a TTL with, so each read would pay for the walk of every custom
/// model folder. That is why it is opt-in here: a shell user who knows the index is current does
/// not pay it, and an agent that drives the CLI after edits made elsewhere can turn it on.
/// </para>
/// <para>
/// Only the commands below run the check. Writes refresh their own model already, and index,
/// daemon and configuration commands must see the index as it is.
/// </para>
/// </remarks>
public static class ReadFreshnessArgs
{
    /// <summary>Top-level commands that only read the index.</summary>
    private static readonly HashSet<string> ReadCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "search", "get", "find", "security", "resolve", "suggest", "prepare", "validate", "read",
        "models", "analyze", "stats", "lint", "report-integrations",
    };

    /// <summary><c>labels</c> sub-commands that read. The others write label files.</summary>
    private static readonly HashSet<string> LabelReads = new(StringComparer.OrdinalIgnoreCase)
    {
        "search", "resolve", "info", "audit",
    };

    /// <summary>True when <paramref name="args"/> (after the global flags were peeled off) run a read command.</summary>
    public static bool IsRead(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return false;
        var verb = args[0];
        if (ReadCommands.Contains(verb)) return true;
        return verb.Equals("labels", StringComparison.OrdinalIgnoreCase)
               && args.Count > 1 && LabelReads.Contains(args[1]);
    }

    /// <summary>
    /// Run the check when the CLI opted in and <paramref name="args"/> is a read. Returns what it
    /// did, for <see cref="RenderHelpers"/> to report, or null.
    /// </summary>
    public static IndexReadFreshness.Outcome? Run(IReadOnlyList<string> args)
    {
        if (!IndexReadFreshness.CliEnabledByEnvironment() || !IsRead(args)) return null;
        try
        {
            return IndexReadFreshness.EnsureFresh();
        }
        catch (Exception ex)
        {
            return IndexReadFreshness.Failed(ex);
        }
    }
}
