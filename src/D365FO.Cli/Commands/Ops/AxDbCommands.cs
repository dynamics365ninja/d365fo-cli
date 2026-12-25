using System.ComponentModel;
using D365FO.Core;
using D365FO.Core.Ops;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Ops;

/// <summary>
/// <c>d365fo axdb query "SELECT …"</c>: one read-only SELECT against the business database of a
/// development machine, with the caller's Windows identity.
/// </summary>
public sealed class AxDbQueryCommand : Command<AxDbQueryCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "[SQL]")]
        [Description("One SELECT (or WITH … SELECT). Quote it for the shell.")]
        public string? Sql { get; init; }

        [CommandOption("--file <PATH>")]
        [Description("Read the statement from a .sql file instead.")]
        public string? File { get; init; }

        [CommandOption("--server <SERVER>")]
        [Description("SQL Server. Default: the AOS web.config next to D365FO_PACKAGES_PATH, then localhost.")]
        public string? Server { get; init; }

        [CommandOption("--database <NAME>")]
        [Description("Database. Default: the AOS web.config, then AxDB.")]
        public string? Database { get; init; }

        [CommandOption("-l|--limit <N>")]
        [Description("Rows returned at most (default 100, at most 10000). The reader stops there.")]
        public int Limit { get; init; } = AxDbQuery.DefaultMaxRows;

        [CommandOption("--timeout <SECONDS>")]
        [Description("Command timeout in seconds (default 30).")]
        public int Timeout { get; init; } = 30;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var hasSql = !string.IsNullOrWhiteSpace(settings.Sql);
        var hasFile = !string.IsNullOrWhiteSpace(settings.File);
        if (hasSql == hasFile)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasSql ? "Pass the statement or --file, not both." : "No statement.",
                "d365fo axdb query \"SELECT TOP 10 ACCOUNTNUM, DATAAREAID FROM CUSTTABLE\""));
        }
        string sql;
        try { sql = hasSql ? settings.Sql! : System.IO.File.ReadAllText(settings.File!); }
        catch (IOException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("FILE_NOT_FOUND", ex.Message));
        }

        return RenderHelpers.Render(kind, AxDbQuery.Run(sql, settings.Server, settings.Database,
            D365FoSettings.FromEnvironment().PackagesPath, settings.Limit, settings.Timeout));
    }
}
