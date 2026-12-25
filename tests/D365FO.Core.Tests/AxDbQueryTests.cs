using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365FO.Core.Ops;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>axdb query</c> without a SQL Server: the statement check, the read-only connection string,
/// and the rolled-back transaction, run on SQLite through the same <c>DbConnection</c> path.
/// </summary>
public sealed class AxDbQueryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"axdb-{Guid.NewGuid():N}");
    private readonly string _db;

    public AxDbQueryTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "axdb.sqlite");
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE CUSTTABLE (ACCOUNTNUM TEXT, DATAAREAID TEXT, CREDITMAX REAL, RECID INTEGER);
            INSERT INTO CUSTTABLE VALUES ('US-001', 'usmf', 1000.5, 5637144576);
            INSERT INTO CUSTTABLE VALUES ('US-002', 'usmf', NULL, 5637144577);
            INSERT INTO CUSTTABLE VALUES ('DE-001', 'demf', 250, 5637144578);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={_db};Pooling=False");
        c.Open();
        return c;
    }

    private long Count()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM CUSTTABLE";
        return (long)cmd.ExecuteScalar()!;
    }

    [Theory]
    [InlineData("SELECT TOP 10 ACCOUNTNUM FROM CUSTTABLE")]
    [InlineData("select ACCOUNTNUM from CUSTTABLE where DATAAREAID = 'usmf';")]
    [InlineData("WITH c AS (SELECT ACCOUNTNUM FROM CUSTTABLE) SELECT * FROM c")]
    [InlineData("SELECT 'DELETE FROM CUSTTABLE; DROP TABLE x' AS Note")]
    [InlineData("SELECT [KEY], [SET] FROM SYSCONFIG -- a comment: UPDATE x SET y = 1")]
    [InlineData("SELECT ACCOUNTNUM /* EXEC xp_cmdshell 'dir' /* nested */ */ FROM CUSTTABLE")]
    [InlineData("SELECT ACCOUNTNUM FROM CUSTTABLE ORDER BY RECID OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY")]
    [InlineData("SELECT DELETED, UPDATEDBY FROM SYSDATABASELOG")]
    public void A_single_select_passes_the_check(string sql)
    {
        var (ok, reason) = AxDbQuery.Check(sql);
        Assert.True(ok, reason);
    }

    [Theory]
    [InlineData("DELETE FROM CUSTTABLE", "starts with DELETE")]
    [InlineData("UPDATE CUSTTABLE SET CREDITMAX = 0", "starts with UPDATE")]
    [InlineData("SELECT * INTO #copy FROM CUSTTABLE", "INTO")]
    [InlineData("SELECT 1; DELETE FROM CUSTTABLE", "one statement")]
    [InlineData("WITH c AS (SELECT RECID FROM CUSTTABLE) DELETE FROM CUSTTABLE WHERE RECID IN (SELECT RECID FROM c)", "DELETE")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1')", "OPENROWSET")]
    [InlineData("EXEC sp_who", "starts with EXEC")]
    [InlineData("SELECT 1 EXEC('DROP TABLE CUSTTABLE')", "EXEC")]
    [InlineData("SELECT NEXT VALUE FOR dbo.SEQ", "sequence")]
    [InlineData("SELECT 1 COMMIT", "COMMIT")]
    [InlineData("SELECT 1 WAITFOR DELAY '00:01:00'", "WAITFOR")]
    [InlineData("SELECT 'unclosed FROM CUSTTABLE", "not closed")]
    [InlineData("  ", "empty")]
    public void Anything_but_one_read_is_refused_before_connecting(string sql, string reason)
    {
        var (ok, why) = AxDbQuery.Check(sql);
        Assert.False(ok);
        Assert.Contains(reason, why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_refused_statement_never_opens_a_connection()
    {
        var opened = false;
        var result = AxDbQuery.Run("DELETE FROM CUSTTABLE", null, null, null,
            connect: _ => { opened = true; return Open(); });

        Assert.Equal("NOT_READ_ONLY", result.Error?.Code);
        Assert.False(opened);
        Assert.Equal(3, Count());
    }

    [Fact]
    public void The_connection_is_read_only_intent_windows_authentication_and_unpooled()
    {
        var b = new SqlConnectionStringBuilder(AxDbQuery.ConnectionString("localhost", "AxDB", 30));

        Assert.Equal(ApplicationIntent.ReadOnly, b.ApplicationIntent);
        Assert.True(b.IntegratedSecurity);
        Assert.False(b.Pooling);
        Assert.Equal("AxDB", b.InitialCatalog);
        Assert.Equal("d365fo-cli axdb", b.ApplicationName);
    }

    [Fact]
    public void A_select_returns_columns_and_rows_capped_at_the_limit()
    {
        string? connectionString = null;
        var result = AxDbQuery.Run("SELECT ACCOUNTNUM, CREDITMAX FROM CUSTTABLE ORDER BY ACCOUNTNUM", "localhost", "AxDB", null, maxRows: 2,
            connect: cs => { connectionString = cs; return new SqliteConnection($"Data Source={_db};Pooling=False"); });

        Assert.True(result.Ok, result.Error?.Message);
        var data = JsonSerializer.SerializeToElement(result.Data);
        Assert.Equal(new[] { "ACCOUNTNUM", "CREDITMAX" }, data.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray());
        Assert.Equal(2, data.GetProperty("rowCount").GetInt32());
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal("DE-001", data.GetProperty("rows")[0][0].GetString());
        Assert.Equal(1000.5, data.GetProperty("rows")[1][1].GetDouble());
        Assert.Equal(ApplicationIntent.ReadOnly, new SqlConnectionStringBuilder(connectionString).ApplicationIntent);
    }

    [Fact]
    public void A_write_that_got_past_the_check_is_rolled_back()
    {
        using (var c = Open())
        {
            AxDbQuery.Execute(c, "DELETE FROM CUSTTABLE", 10, 30);
        }

        Assert.Equal(3, Count());
    }

    [Fact]
    public void The_target_comes_from_the_options_then_the_aos_web_config_then_the_onebox_default()
    {
        var packages = Path.Combine(_root, "AosService", "PackagesLocalDirectory");
        var webroot = Path.Combine(_root, "AosService", "webroot");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(webroot);
        File.WriteAllText(Path.Combine(webroot, "web.config"), """
            <configuration><appSettings>
              <add key="DataAccess.DbServer" value="DEVSQL01" />
              <add key="DataAccess.Database" value="AxDB_Dev" />
            </appSettings></configuration>
            """);

        Assert.Equal(("DEVSQL01", "AxDB_Dev", "web.config"), AxDbQuery.ResolveTarget(null, null, packages));
        Assert.Equal(("other", "AxDB_Dev", "options"), AxDbQuery.ResolveTarget("other", null, packages));
        Assert.Equal(("localhost", "AxDB", "default"), AxDbQuery.ResolveTarget(null, null, Path.Combine(_root, "nowhere", "PackagesLocalDirectory")));
    }

    [Fact]
    public void A_connection_failure_names_the_target_and_the_options()
    {
        var result = AxDbQuery.Run("SELECT 1", "nosuchserver", "AxDB", null,
            connect: _ => throw new InvalidOperationException("A network-related error occurred."));

        Assert.Equal("AXDB_UNAVAILABLE", result.Error?.Code);
        Assert.Contains("nosuchserver", result.Error!.Message);
        Assert.Contains("--server", result.Error.Hint);
    }

    // SQL Server reads a number up to the last character that can belong to it, so a statement may
    // start right behind one, and it ends a -- comment at a lone carriage return as well.
    [Theory]
    [InlineData("SELECT 1eDELETE FROM CUSTTABLE", "DELETE")]
    [InlineData("SELECT 1.eDELETE CUSTTABLE", "DELETE")]
    [InlineData("SELECT .5e+DELETE CUSTTABLE", "DELETE")]
    [InlineData("SELECT 0xINSERT CUSTTABLE SELECT 1", "INSERT")]
    [InlineData("SELECT 0xabcSHUTDOWN", "SHUTDOWN")]
    [InlineData("SELECT $1eCOMMIT", "COMMIT")]
    [InlineData("SELECT 1 --\rDELETE CUSTTABLE COMMIT", "DELETE")]
    [InlineData("SELECT 1 RAISERROR('x', 16, 1) WITH LOG", "RAISERROR")]
    [InlineData("SELECT 1 DISABLE TRIGGER t ON CUSTTABLE", "TRIGGER")]
    [InlineData("SELECT 1 WHILE 1 = 1 SELECT 2", "WHILE")]
    [InlineData("SELECT 1 REVERT", "REVERT")]
    [InlineData("SELECT 1 END CONVERSATION @h WITH CLEANUP", "CONVERSATION")]
    public void A_statement_hidden_behind_a_number_a_comment_or_no_separator_is_refused(string sql, string word)
    {
        var (ok, why) = AxDbQuery.Check(sql);
        Assert.False(ok);
        Assert.Contains(word, why);
    }

    [Theory]
    [InlineData("SELECT 1e5, 0xDEADBEEF, 1.5e-3, $12.50, RECID FROM CUSTTABLE WHERE RECID = 5637144576")]
    [InlineData("SELECT 1 -- a comment\r\n, 2 AS B")]
    [InlineData("SELECT T1.OPENBALANCE, T1.CLOSED, IIF(T1.BLOCKED = 1, 'y', 'n') FROM CUSTTABLE T1")]
    public void Numbers_and_ordinary_names_still_pass(string sql)
    {
        var (ok, reason) = AxDbQuery.Check(sql);
        Assert.True(ok, reason);
    }

}
