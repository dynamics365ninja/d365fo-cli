using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace D365FO.Core.Ops;

/// <summary>
/// <c>d365fo axdb query</c>: one read-only <c>SELECT</c> against the business database of a
/// development machine (a OneBox), with the caller's Windows identity.
/// </summary>
/// <remarks>
/// <para>
/// Three layers keep it read-only, each enough on its own for the common case:
/// </para>
/// <list type="number">
/// <item><description><b>The statement.</b> <see cref="Check"/> takes one statement that starts
/// with <c>SELECT</c> or <c>WITH</c>, and refuses every keyword that writes, changes the schema,
/// runs code, changes the session or ends a transaction (<c>INSERT</c>, <c>INTO</c>,
/// <c>EXEC</c>, <c>SET</c>, <c>COMMIT</c>, <c>NEXT VALUE FOR</c>…), outside string literals,
/// comments and quoted names.</description></item>
/// <item><description><b>The connection.</b> <c>ApplicationIntent=ReadOnly</c>, so an
/// availability group routes it to a readable secondary.</description></item>
/// <item><description><b>The transaction.</b> The statement runs inside a transaction that is
/// always rolled back, whatever it did.</description></item>
/// </list>
/// <para>
/// The answer is capped at <c>maxRows</c> rows: the reader stops there, the statement is not
/// rewritten.
/// </para>
/// </remarks>
public static class AxDbQuery
{
    /// <summary>Rows returned when the caller does not say.</summary>
    public const int DefaultMaxRows = 100;

    /// <summary>The most rows one call returns.</summary>
    public const int MaxRowsCap = 10_000;

    /// <summary>
    /// Words that write, change the schema or the session, run code, or end the transaction the
    /// statement runs in. A column called one of these is written in brackets: <c>[KEY]</c>.
    /// </summary>
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "TRUNCATE", "INTO", "UPDATETEXT", "WRITETEXT",
        "CREATE", "ALTER", "DROP", "GRANT", "REVOKE", "DENY",
        "EXEC", "EXECUTE", "SP_EXECUTESQL", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "BULK",
        "BACKUP", "RESTORE", "DBCC", "SHUTDOWN", "KILL", "RECONFIGURE", "CHECKPOINT", "WAITFOR",
        "USE", "SET", "DECLARE",
        "BEGIN", "COMMIT", "ROLLBACK", "SAVE", "TRAN", "TRANSACTION", "GO",
        // A second statement needs no ';' before it, so whatever else can start one.
        "RAISERROR", "PRINT", "IF", "WHILE", "GOTO", "RETURN", "TRIGGER", "REVERT", "SETUSER", "ADD",
        "OPEN", "CLOSE", "DEALLOCATE", "READTEXT", "DUMP", "LOAD", "RECEIVE", "CONVERSATION",
    };

    private static readonly Regex Word = new(@"[0-9$][A-Za-z0-9_@#$.]*|[A-Za-z_@#][A-Za-z0-9_@#$]*", RegexOptions.CultureInvariant);
    private static readonly Regex NextValueFor = new(@"NEXT\s+VALUE\s+FOR\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Whether <paramref name="sql"/> is one read-only statement, and why not.</summary>
    public static (bool Ok, string? Reason) Check(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return (false, "The statement is empty.");

        string code;
        try { code = Strip(sql); }
        catch (FormatException ex) { return (false, ex.Message); }

        var body = code.TrimEnd();
        while (body.EndsWith(';')) body = body[..^1].TrimEnd();
        if (body.Contains(';')) return (false, "Only one statement is run: remove the ';' between statements.");

        var words = Word.Matches(body).Select(m => m.Value).ToList();
        if (words.Count == 0) return (false, "The statement is empty.");
        if (!words[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) && !words[0].Equals("WITH", StringComparison.OrdinalIgnoreCase))
            return (false, $"Only SELECT (or WITH … SELECT) is run, and this starts with {words[0].ToUpperInvariant()}.");

        var bad = words.Select(ForbiddenIn).FirstOrDefault(w => w is not null);
        if (bad is not null)
            return (false, $"{bad.ToUpperInvariant()} is not allowed in a read-only query. A column with that name is written [{bad.ToUpperInvariant()}].");
        if (NextValueFor.IsMatch(body)) return (false, "NEXT VALUE FOR advances a sequence, so it is not read-only.");
        return (true, null);
    }

    /// <summary>The forbidden word <paramref name="word"/> is, or null.</summary>
    /// <remarks>
    /// SQL Server ends a number where no more of it can follow and reads on, so <c>1eDELETE</c> is
    /// <c>1e</c> and <c>DELETE</c>, and <c>0xINSERT</c> is <c>0x</c> and <c>INSERT</c>. In a word that
    /// starts with a digit or a currency sign, a forbidden word therefore counts anywhere.
    /// </remarks>
    private static string? ForbiddenIn(string word) =>
        char.IsAsciiDigit(word[0]) || word[0] == '$'
            ? Forbidden.FirstOrDefault(f => word.Contains(f, StringComparison.OrdinalIgnoreCase))
            : Forbidden.Contains(word) || word.StartsWith("xp_", StringComparison.OrdinalIgnoreCase) ? word : null;

    /// <summary>
    /// The statement with string literals, comments and quoted names blanked out, so only its
    /// keywords and plain names are left to check.
    /// </summary>
    internal static string Strip(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                // A lone carriage return ends it too: SQL Server runs what follows.
                while (i < sql.Length && sql[i] is not ('\n' or '\r')) i++;
                sb.Append(' ');
            }
            else if (c == '/' && next == '*')
            {
                // T-SQL block comments nest.
                var depth = 0;
                do
                {
                    if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*') { depth++; i += 2; }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/') { depth--; i += 2; }
                    else if (i < sql.Length) i++;
                    else throw new FormatException("A /* comment is not closed.");
                }
                while (depth > 0);
                sb.Append(' ');
            }
            else if (c is '\'' or '"' or '[')
            {
                var close = c == '[' ? ']' : c;
                i++;
                while (true)
                {
                    if (i >= sql.Length)
                        throw new FormatException(c == '\'' ? "A string literal is not closed." : $"A {c}quoted name{close} is not closed.");
                    if (sql[i] == close)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == close) { i += 2; continue; } // doubled: an escaped close
                        i++;
                        break;
                    }
                    i++;
                }
                sb.Append(c == '\'' ? " '' " : " name ");
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// The connection string: Windows authentication, <c>ApplicationIntent=ReadOnly</c>, no
    /// pooling, and the application name <c>d365fo-cli axdb</c> so a DBA sees who asked.
    /// </summary>
    public static string ConnectionString(string server, string database, int timeoutSeconds) =>
        new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ApplicationName = "d365fo-cli axdb",
            Pooling = false,
            ConnectTimeout = Math.Clamp(timeoutSeconds, 5, 60),
        }.ConnectionString;

    /// <summary>
    /// The server and database: the caller's, else the AOS <c>web.config</c> next to
    /// <paramref name="packagesPath"/>, else <c>localhost</c> and <c>AxDB</c>.
    /// </summary>
    public static (string Server, string Database, string Source) ResolveTarget(string? server, string? database, string? packagesPath)
    {
        var fromConfig = string.IsNullOrWhiteSpace(packagesPath)
            ? null
            : SdlcRunner.ReadAosDatabase(SdlcRunner.AosWebConfigPath(packagesPath!));
        var source = !string.IsNullOrWhiteSpace(server) || !string.IsNullOrWhiteSpace(database)
            ? "options"
            : fromConfig is not null ? "web.config" : "default";
        return (
            !string.IsNullOrWhiteSpace(server) ? server!.Trim() : fromConfig?.Server ?? SdlcRunner.DefaultSyncServer,
            !string.IsNullOrWhiteSpace(database) ? database!.Trim() : fromConfig?.Database ?? SdlcRunner.DefaultSyncDatabase,
            source);
    }

    /// <summary>Check <paramref name="sql"/>, connect read-only, run it in a rolled-back transaction.</summary>
    /// <param name="sql">One SELECT.</param>
    /// <param name="server">SQL Server; see <see cref="ResolveTarget"/>.</param>
    /// <param name="database">Database; see <see cref="ResolveTarget"/>.</param>
    /// <param name="packagesPath">Where to look for the AOS web.config.</param>
    /// <param name="maxRows">Rows returned at most.</param>
    /// <param name="timeoutSeconds">Command timeout.</param>
    /// <param name="connect">Opens the connection for a connection string (tests).</param>
    public static ToolResult<object> Run(
        string? sql, string? server, string? database, string? packagesPath, int maxRows = DefaultMaxRows,
        int timeoutSeconds = 30, Func<string, DbConnection>? connect = null)
    {
        var (ok, reason) = Check(sql);
        if (!ok)
        {
            return ToolResult<object>.Fail("NOT_READ_ONLY", reason!,
                "axdb query runs one SELECT (or WITH … SELECT). Use SQL Server Management Studio for anything else.");
        }

        var (srv, db, source) = ResolveTarget(server, database, packagesPath);
        var connectionString = ConnectionString(srv, db, timeoutSeconds);
        DbConnection connection;
        try
        {
            connection = (connect ?? (cs => new SqlConnection(cs)))(connectionString);
            connection.Open();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException)
        {
            return ToolResult<object>.Fail("AXDB_UNAVAILABLE", $"Could not connect to {db} on {srv}: {ex.Message}",
                "axdb query is for a development machine with a local business database. Pass --server and --database, "
                + "or set D365FO_PACKAGES_PATH so the AOS web.config names them.");
        }

        using (connection)
        {
            try
            {
                var result = Execute(connection, sql!, Math.Clamp(maxRows, 1, MaxRowsCap), timeoutSeconds);
                return ToolResult<object>.Success(new
                {
                    server = srv,
                    database = db,
                    targetFrom = source,
                    columns = result.Columns.Select(c => new { name = c.Name, type = c.Type }).ToList(),
                    rows = result.Rows,
                    rowCount = result.Rows.Count,
                    truncated = result.Truncated ? true : (bool?)null,
                    elapsedMs = result.ElapsedMs,
                    readOnly = "ApplicationIntent=ReadOnly; ran in a transaction that was rolled back",
                });
            }
            catch (DbException ex)
            {
                return ToolResult<object>.Fail("QUERY_FAILED", ex.Message);
            }
        }
    }

    /// <summary>A column of the answer.</summary>
    public sealed record Column(string Name, string Type);

    /// <summary>The rows read.</summary>
    internal sealed record Answer(IReadOnlyList<Column> Columns, IReadOnlyList<object?[]> Rows, bool Truncated, long ElapsedMs);

    /// <summary>
    /// Run <paramref name="sql"/> on an open connection inside a transaction that is rolled back,
    /// reading at most <paramref name="maxRows"/> rows. Does not check the statement: that is
    /// <see cref="Check"/>'s job, and the rollback is the net under it.
    /// </summary>
    internal static Answer Execute(DbConnection connection, string sql, int maxRows, int timeoutSeconds)
    {
        var sw = Stopwatch.StartNew();
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.CommandTimeout = Math.Clamp(timeoutSeconds, 1, 600);

            var columns = new List<Column>();
            var rows = new List<object?[]>();
            var truncated = false;
            using (var reader = command.ExecuteReader())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                    columns.Add(new Column(reader.GetName(i), reader.GetDataTypeName(i)));
                while (reader.Read())
                {
                    if (rows.Count == maxRows)
                    {
                        // Closing the reader alone would first receive every row that is left.
                        truncated = true;
                        command.Cancel();
                        break;
                    }
                    var row = new object?[reader.FieldCount];
                    for (var i = 0; i < reader.FieldCount; i++) row[i] = Value(Read(reader, i));
                    rows.Add(row);
                }
            }
            return new Answer(columns, rows, truncated, sw.ElapsedMilliseconds);
        }
        finally
        {
            transaction.Rollback();
        }
    }

    /// <summary>A column's value; as text when it is a decimal .NET cannot hold (more than 28 digits).</summary>
    private static object? Read(DbDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return null;
        try { return reader.GetValue(i); }
        catch (OverflowException) { return reader.GetProviderSpecificValue(i).ToString(); }
    }

    /// <summary>A value as JSON can carry it: binary as base64, times as ISO 8601, the rest as is or as text.</summary>
    private static object? Value(object? v) => v switch
    {
        null => null,
        byte[] bytes => Convert.ToBase64String(bytes.Length > 256 ? bytes[..256] : bytes),
        DateTime dt => dt.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        string or bool or byte or short or int or long or float or double or decimal => v,
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
    };
}
