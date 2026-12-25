using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>Settings shared by the commands that name a table and one of its members.</summary>
public class ModifyTableMemberSettings : ModifyObjectSettings
{
    [CommandArgument(0, "<TABLE>")]
    [System.ComponentModel.Description("Table. A table of another model is changed through its extension.")]
    public string Table { get; init; } = "";

    [CommandArgument(1, "<NAME>")]
    [System.ComponentModel.Description("Full-text index name, or map name.")]
    public string Name { get; init; } = "";

    internal ObjectModifyEngine.ModifyRequest Request(ObjectModifyEngine.Operation operation, IReadOnlyList<string>? fields = null) => new()
    {
        Operation = operation,
        Kind = "table",
        ObjectName = Table,
        Member = Name,
        Fields = fields is { Count: > 0 } ? fields : null,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary><c>d365fo modify add-full-text-index</c> — add a full-text index to a table.</summary>
public sealed class ModifyAddFullTextIndexCommand : Command<ModifyAddFullTextIndexCommand.Settings>
{
    public sealed class Settings : ModifyTableMemberSettings
    {
        [CommandOption("--field <FIELD>")]
        [System.ComponentModel.Description("Field of the table, repeatable.")]
        public string[] Fields { get; init; } = [];
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddFullTextIndex, settings.Fields));
}

/// <summary><c>d365fo modify remove-full-text-index</c> — remove a full-text index from a table.</summary>
public sealed class ModifyRemoveFullTextIndexCommand : Command<ModifyTableMemberSettings>
{
    public override int Execute(CommandContext ctx, ModifyTableMemberSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemoveFullTextIndex));
}

/// <summary><c>d365fo modify add-mapping</c> — map a table to a map, field by field.</summary>
public sealed class ModifyAddMappingCommand : Command<ModifyAddMappingCommand.Settings>
{
    public sealed class Settings : ModifyTableMemberSettings
    {
        [CommandOption("--connect <MAPFIELD=TABLEFIELD>")]
        [System.ComponentModel.Description("Connection, repeatable: the map's field = the table's field.")]
        public string[] Connections { get; init; } = [];
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddMapping, settings.Connections));
}

/// <summary><c>d365fo modify remove-mapping</c> — remove the mapping of a table to a map.</summary>
public sealed class ModifyRemoveMappingCommand : Command<ModifyTableMemberSettings>
{
    public override int Execute(CommandContext ctx, ModifyTableMemberSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemoveMapping));
}
