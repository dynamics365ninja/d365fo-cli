using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace D365FO.Core.Xref;

/// <summary>
/// The two <c>doctor</c> checks on the cross-reference database: <c>xref.reachable</c> (the
/// configured connection opens, with the LocalDB state) and <c>xref.populated</c> (each custom
/// model's module has rows). Read-only and bounded by a timeout.
/// </summary>
/// <remarks>
/// A stopped LocalDB instance is not opened: a connection would start it, which takes tens of
/// seconds and is a side effect a health check should not have. The check says so instead.
/// The decisions are here, the database and <c>SqlLocalDB</c> are passed in, so each case is
/// tested without either.
/// </remarks>
public static class XrefDoctor
{
    /// <summary>The check names <c>doctor</c> prints.</summary>
    public const string Reachable = "xref.reachable";

    /// <inheritdoc cref="Reachable"/>
    public const string Populated = "xref.populated";

    /// <summary>Most time the probe gets, connection and coverage query together.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    /// <summary>One check: <c>ok</c> or <c>warn</c>. These checks never fail <c>doctor</c>.</summary>
    /// <param name="Name"><see cref="Reachable"/> or <see cref="Populated"/>.</param>
    /// <param name="Warn">Something to act on, or something that could not be checked.</param>
    /// <param name="Detail">What was found, or why it was not checked.</param>
    public sealed record Check(string Name, bool Warn, string Detail);

    /// <summary>A custom model and the module (package) the cross-reference database keys it by.</summary>
    /// <param name="Model">Model name, what <c>build --model</c> takes.</param>
    /// <param name="Module">Package folder, or null when the index records no path for the model.</param>
    public sealed record CustomModel(string Model, string? Module);

    /// <summary>What the probe saw.</summary>
    /// <param name="Error">Why the connection or the query failed, else null.</param>
    /// <param name="HasRows">Per module asked for, whether the database holds any row for it.</param>
    public sealed record ProbeResult(string? Error, IReadOnlyDictionary<string, bool>? HasRows);

    /// <summary>Open the connection and ask which <paramref name="modules"/> have rows.</summary>
    public delegate ProbeResult Probe(string connectionString, IReadOnlyList<string> modules);

    /// <summary>
    /// Run both checks. <paramref name="configured"/> is the <c>D365FO_XREF_CONNECTIONSTRING</c>
    /// setting, null when unset.
    /// </summary>
    public static IReadOnlyList<Check> Run(
        string? configured, IReadOnlyList<CustomModel> customModels, Probe probe, ProcessRunner runner, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return
            [
                new(Reachable, false, "not configured: D365FO_XREF_CONNECTIONSTRING is not set, so it was not probed. " +
                    $"`find refs --xref` tries the default ({XrefQuery.DefaultConnectionString})."),
                new(Populated, false, "not checked: no cross-reference connection is configured."),
            ];
        }

        string connectionString;
        try { connectionString = XrefReferences.Normalize(configured); }
        catch (Exception ex)
        {
            return
            [
                new(Reachable, true, "D365FO_XREF_CONNECTIONSTRING is not a valid connection string: " + ex.Message),
                new(Populated, true, "not checked: the connection string does not parse."),
            ];
        }

        var target = Describe(connectionString);
        var instance = LocalDbControl.InstanceOf(connectionString);
        string? stateNote = null;
        if (instance is not null)
        {
            var (state, problem) = LocalDbControl.State(instance, runner);
            stateNote = state is null ? $"LocalDB instance '{instance}': state unknown ({problem})" : $"LocalDB instance '{instance}': {state}";
            if (state is not null && !string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
            {
                // Stopped is LocalDB's normal idle state: it stops itself after a few idle minutes
                // and the next connection starts it. Any other state is worth a look.
                var idle = string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase);
                return
                [
                    new(Reachable, !idle, $"{target}. {stateNote}. Not opened: a connection starts the instance, which can " +
                        "take up to a minute. The next `find refs --xref` starts it. If that fails with \"SQL Server process " +
                        "failed to start\", add --repair-localdb to it (stops and starts the instance) or run " +
                        $"`SqlLocalDB stop {instance}` and ask again."),
                    new(Populated, !idle, $"not checked: the LocalDB instance '{instance}' is not running."),
                ];
            }
        }

        var modules = customModels
            .Select(m => m.Module)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var watch = Stopwatch.StartNew();
        ProbeResult result;
        var task = Task.Run(() => probe(connectionString, modules));
        try
        {
            result = task.Wait(timeout)
                ? task.Result
                : new ProbeResult(XrefReferences.ServerUnreachable + $"no answer within {timeout.TotalSeconds:0} s", null);
        }
        catch (AggregateException ex)
        {
            var inner = ex.InnerException ?? ex;
            result = new ProbeResult(inner.GetType().Name + ": " + inner.Message, null);
        }
        var elapsed = watch.ElapsedMilliseconds;
        var where = stateNote is null ? target : $"{target}. {stateNote}";

        if (result.Error is { } error)
        {
            // The LocalDB steps only help when no server answered: a login or a missing database
            // is answered by a running instance.
            var unreachable = error.StartsWith(XrefReferences.ServerUnreachable, StringComparison.Ordinal);
            if (unreachable) error = error[XrefReferences.ServerUnreachable.Length..];
            var hint = unreachable && instance is not null
                ? " " + XrefReferences.LocalDbHint(connectionString, startupFailed: LocalDbControl.IsInstanceStartupFailure(error))
                : "";
            return
            [
                new(Reachable, true, $"{where}. Could not be queried ({elapsed} ms): {error.TrimEnd('.')}.{hint}"),
                new(Populated, true, "not checked: the database could not be queried."),
            ];
        }

        var checks = new List<Check> { new(Reachable, false, $"{where}. Opened and queried in {elapsed} ms.") };
        checks.Add(Coverage(customModels, result.HasRows ?? new Dictionary<string, bool>()));
        return checks;
    }

    /// <summary>The <see cref="Populated"/> verdict over the custom models.</summary>
    internal static Check Coverage(IReadOnlyList<CustomModel> customModels, IReadOnlyDictionary<string, bool> hasRows)
    {
        if (customModels.Count == 0)
            return new(Populated, false, "not checked: the index has no custom model.");

        var empty = new List<CustomModel>();
        var covered = new List<string>();
        var unknown = new List<string>();
        foreach (var m in customModels.OrderBy(m => m.Model, StringComparer.OrdinalIgnoreCase))
        {
            if (m.Module is null) unknown.Add(m.Model);
            else if (hasRows.TryGetValue(m.Module, out var has) && has) covered.Add(Label(m));
            else empty.Add(m);
        }

        var parts = new List<string>();
        if (empty.Count > 0)
            parts.Add("no rows for " + string.Join(", ", empty.Select(Label)) + ", so `find refs --xref` cannot answer for "
                + (empty.Count == 1 ? "it" : "them") + ". Build with "
                + string.Join(", ", empty.Select(m => $"`d365fo build --model {m.Model} --xref`")) + ".");
        if (covered.Count > 0) parts.Add("rows for " + string.Join(", ", covered) + ".");
        if (unknown.Count > 0)
            parts.Add("not checked for " + string.Join(", ", unknown) + ": the index records no package folder for them.");
        return new(Populated, empty.Count > 0 || unknown.Count > 0, string.Join(" ", parts));
    }

    private static string Label(CustomModel m) =>
        string.Equals(m.Model, m.Module, StringComparison.OrdinalIgnoreCase) ? m.Model : $"{m.Model} (module {m.Module})";

    /// <summary>Server and database of the connection string, never its credentials.</summary>
    private static string Describe(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        return $"{b.DataSource}, database {(string.IsNullOrEmpty(b.InitialCatalog) ? "(default)" : b.InitialCatalog)}";
    }

    /// <summary>
    /// The default <see cref="Probe"/>: open the connection with a connect timeout of at most
    /// five seconds, then one indexed existence query per module (<see cref="XrefQuery.ModuleCoverage"/>).
    /// </summary>
    public static ProbeResult SqlProbe(string connectionString, IReadOnlyList<string> modules)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            if (builder.ConnectTimeout > 5) builder.ConnectTimeout = 5;
            using var connection = new SqlConnection(builder.ConnectionString);
            try { connection.Open(); }
            catch (SqlException ex) when (XrefReferences.IsUnreachable(ex.Number, ex.Class, ex.Message))
            {
                return new ProbeResult(XrefReferences.ServerUnreachable + ex.GetType().Name + ": " + ex.Message, null);
            }
            var reply = XrefQuery.ModuleCoverage(connection, modules.ToList());
            if ((bool?)reply["ok"] != true)
                return new ProbeResult((string?)reply["error"] + ": " + (string?)reply["message"], null);

            var hasRows = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in reply["modules"] as JsonArray ?? [])
            {
                if (item is JsonObject o && (string?)o["module"] is { } module) hasRows[module] = (bool?)o["hasRows"] ?? false;
            }
            return new ProbeResult(null, hasRows);
        }
        catch (Exception ex)
        {
            return new ProbeResult(ex.GetType().Name + ": " + ex.Message, null);
        }
    }
}
