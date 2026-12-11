using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using D365FO.Core.Bridge;

namespace D365FO.Core.Index;

/// <summary>
/// Reads enum members the index does not carry (kernel enums) from the metadata provider through
/// one bridge client for the lifetime of a validation run.
/// </summary>
/// <remarks>
/// A bridge cold start can take up to a minute, so a client per enum name made a snippet with a
/// handful of kernel enums wait minutes. The client is started at most once, the run as a whole
/// gets <see cref="DefaultBudget"/>, and after the bridge proves unavailable (disabled, missing,
/// timed out, metadata provider down) no further name is tried.
/// </remarks>
internal sealed class EnumMemberCatalog : IDisposable
{
    /// <summary>Total time one validation run may spend in the provider catalog.</summary>
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(90);

    private readonly Func<BridgeClient?> clientFactory;
    private readonly bool ownsClient;
    private readonly TimeSpan budget;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    // A resolved enum is the same enum in any spelling, so hits are shared case-insensitively.
    // A miss is kept under its exact spelling only: it must not answer for another spelling.
    private readonly Dictionary<string, IReadOnlyList<string>> found = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> missed = new(StringComparer.Ordinal);
    // Lists the bridge built from the CLR enum (source "bridge-kernel"), not from an AxEnum.
    private readonly HashSet<string> clrSourced = new(StringComparer.OrdinalIgnoreCase);
    private BridgeClient? client;
    private bool started;
    private bool unavailable;

    internal EnumMemberCatalog(Func<BridgeClient?> clientFactory, bool ownsClient, TimeSpan? budget = null)
    {
        this.clientFactory = clientFactory;
        this.ownsClient = ownsClient;
        this.budget = budget ?? DefaultBudget;
    }

    /// <summary>A catalog over the configured bridge, or one that answers nothing when it is off.</summary>
    internal static EnumMemberCatalog ForConfiguredBridge()
        => new(() => BridgeGate.ShouldTry() && BridgeClient.IsAvailable()
            ? new BridgeClient(BridgeGate.DefaultOptions())
            : null, ownsClient: true);

    /// <summary>
    /// Member names of <paramref name="enumName"/>, an empty list for a known enum without
    /// members, or null when the provider does not know the enum or could not be asked.
    /// </summary>
    internal IReadOnlyList<string>? MemberNames(string enumName)
    {
        if (found.TryGetValue(enumName, out var cached)) return cached;
        if (missed.Contains(enumName) || unavailable) return null;

        var members = Read(enumName);
        if (members is null) missed.Add(enumName);
        else found[enumName] = members;
        return members;
    }

    /// <summary>
    /// True when the members of <paramref name="enumName"/> are the field names of its CLR enum.
    /// They are not always the X++ member names: X++ writes <c>ConcurrencyModel::Optimistic</c>,
    /// and the CLR enum has <c>OptimisticLock</c>. A name missing from such a list is not proof.
    /// </summary>
    internal bool IsClrSourced(string enumName) => clrSourced.Contains(enumName);

    private IReadOnlyList<string>? Read(string enumName)
    {
        var remaining = budget - elapsed.Elapsed;
        if (remaining <= TimeSpan.Zero) return Unavailable();

        JsonObject? reply;
        try
        {
            if (!started)
            {
                started = true;
                client = clientFactory();
            }
            if (client is null) return Unavailable();

            using var cancel = new CancellationTokenSource(remaining);
            reply = client.SendAsync("readEnum", new JsonObject { ["name"] = enumName }, cancel.Token)
                .GetAwaiter().GetResult();
        }
        catch (BridgeException)
        {
            return Unavailable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return Unavailable();
        }
        catch (OperationCanceledException)
        {
            return Unavailable();
        }

        if (reply is null) return Unavailable();
        if ((bool?)reply["ok"] != true)
        {
            // NOT_FOUND and READ_FAILED concern this one name; anything else (METADATA_UNAVAILABLE,
            // an unknown code) means the provider itself cannot answer, so stop asking.
            var error = (string?)reply["error"];
            if (error is not ("NOT_FOUND" or "READ_FAILED")) unavailable = true;
            return null;
        }

        if (reply["data"] is not JsonObject data
            || !string.Equals((string?)data["Name"], enumName, StringComparison.OrdinalIgnoreCase)
            || data["EnumValues"] is not JsonArray values)
            return null;

        if (string.Equals((string?)reply["source"], "bridge-kernel", StringComparison.Ordinal))
            clrSourced.Add(enumName);

        var names = new List<string>(values.Count);
        foreach (var value in values)
        {
            if (value is not JsonObject item
                || item["Name"] is not JsonValue nameValue
                || !nameValue.TryGetValue<string>(out var name)
                || string.IsNullOrWhiteSpace(name))
                return null;

            names.Add(name);
        }

        return names;
    }

    private IReadOnlyList<string>? Unavailable()
    {
        unavailable = true;
        return null;
    }

    public void Dispose()
    {
        if (ownsClient) client?.Dispose();
        client = null;
    }
}
