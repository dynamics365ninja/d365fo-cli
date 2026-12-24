using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary><c>d365fo modify add-query-data-source</c> — add a data source to an AOT query.</summary>
public sealed class ModifyAddQueryDataSourceCommand : Command<ModifyAddQueryDataSourceCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<QUERY>")]
        [System.ComponentModel.Description("AOT query of your own model.")]
        public string Query { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        [System.ComponentModel.Description("Name of the new data source.")]
        public string Name { get; init; } = "";

        [CommandOption("--table <TABLE>")]
        [System.ComponentModel.Description("Table or view the data source reads.")]
        public string? Table { get; init; }

        [CommandOption("--parent <DATASOURCE>")]
        [System.ComponentModel.Description("Data source to join under. Optional when the query has one root.")]
        public string? Parent { get; init; }

        [CommandOption("--join-mode <MODE>")]
        [System.ComponentModel.Description("InnerJoin (default), OuterJoin, ExistsJoin or NoExistsJoin.")]
        public string? JoinMode { get; init; }

        [CommandOption("--link <PARENTFIELD=FIELD>")]
        [System.ComponentModel.Description("Join link, repeatable: the parent's field = the new data source's field. Without one the join uses the table relations.")]
        public string[] Links { get; init; } = [];
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddQueryDataSource,
            Kind = "query",
            ObjectName = settings.Query,
            Member = settings.Name,
            Table = settings.Table,
            JoinSource = settings.Parent,
            LinkType = settings.JoinMode,
            Fields = settings.Links.Length == 0 ? null : settings.Links,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify remove-query-data-source</c> — remove a data source, and what joins under it, from an AOT query.</summary>
public sealed class ModifyRemoveQueryDataSourceCommand : Command<ModifyRemoveQueryDataSourceCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<QUERY>")]
        [System.ComponentModel.Description("AOT query of your own model.")]
        public string Query { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        [System.ComponentModel.Description("Data source to remove, at any depth.")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveQueryDataSource,
            Kind = "query",
            ObjectName = settings.Query,
            Member = settings.Name,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>Settings shared by the commands that change the field list of a query data source.</summary>
public class ModifyQueryFieldSettings : ModifyObjectSettings
{
    [CommandArgument(0, "<QUERY>")]
    [System.ComponentModel.Description("AOT query of your own model.")]
    public string Query { get; init; } = "";

    [CommandArgument(1, "<FIELD>")]
    [System.ComponentModel.Description("Field of the data source's table.")]
    public string Field { get; init; } = "";

    [CommandOption("--data-source <NAME>")]
    [System.ComponentModel.Description("Data source, at any depth. Optional when the query has one.")]
    public string? DataSource { get; init; }

    internal ObjectModifyEngine.ModifyRequest Request(ObjectModifyEngine.Operation operation) => new()
    {
        Operation = operation,
        Kind = "query",
        ObjectName = Query,
        Member = Field,
        DataSourceName = DataSource,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary><c>d365fo modify add-query-field</c> — add a field to the field list of a query data source.</summary>
public sealed class ModifyAddQueryFieldCommand : Command<ModifyQueryFieldSettings>
{
    public override int Execute(CommandContext ctx, ModifyQueryFieldSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddQueryField));
}

/// <summary><c>d365fo modify remove-query-field</c> — remove a field from the field list of a query data source.</summary>
public sealed class ModifyRemoveQueryFieldCommand : Command<ModifyQueryFieldSettings>
{
    public override int Execute(CommandContext ctx, ModifyQueryFieldSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemoveQueryField));
}
