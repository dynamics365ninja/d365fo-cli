using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>Settings shared by the commands that set one property of a member of an object.</summary>
public abstract class ModifyMemberPropertySettings : ModifyObjectSettings
{
    [CommandOption("--value <VALUE>")]
    [System.ComponentModel.Description("New value. NoYes properties take Yes/No (true/false also accepted).")]
    public string? Value { get; init; }

    [CommandOption("--clear")]
    [System.ComponentModel.Description("Remove the property instead, which puts it back to its default. Not with --value.")]
    public bool Clear { get; init; }

    internal ObjectModifyEngine.ModifyRequest Request(
        ObjectModifyEngine.Operation operation, string kind, string objectName, string member, string property) => new()
    {
        Operation = operation,
        Kind = kind,
        ObjectName = objectName,
        Member = member,
        Property = property,
        Value = Value,
        Clear = Clear,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary><c>d365fo modify index-property</c> — set or clear one property of a table index.</summary>
public sealed class ModifyIndexPropertyCommand : Command<ModifyIndexPropertyCommand.Settings>
{
    public sealed class Settings : ModifyMemberPropertySettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table holding the index.")]
        public string Table { get; init; } = "";

        [CommandArgument(1, "<INDEX>")]
        [System.ComponentModel.Description("Index name.")]
        public string Index { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Index property, e.g. AllowDuplicates, AlternateKey, Enabled, ConfigurationKey, IndexType. Checked against the AxTableIndex contract.")]
        public string Property { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, settings.Request(
            ObjectModifyEngine.Operation.SetIndexProperty, "table", settings.Table, settings.Index, settings.Property));
}

/// <summary><c>d365fo modify enum-value-property</c> — set or clear one property of an enum value.</summary>
public sealed class ModifyEnumValuePropertyCommand : Command<ModifyEnumValuePropertyCommand.Settings>
{
    public sealed class Settings : ModifyMemberPropertySettings
    {
        [CommandArgument(0, "<ENUM>")]
        [System.ComponentModel.Description("Base enum holding the value.")]
        public string Enum { get; init; } = "";

        [CommandArgument(1, "<VALUE>")]
        [System.ComponentModel.Description("Enum value name.")]
        public string EnumValue { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Enum value property, e.g. Label, ConfigurationKey, CountryRegionCodes, FeatureClass. Checked against the AxEnumValue contract.")]
        public string Property { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, settings.Request(
            ObjectModifyEngine.Operation.SetEnumValueProperty, "enum", settings.Enum, settings.EnumValue, settings.Property));
}

/// <summary><c>d365fo modify service-operation-property</c> — set or clear one property of a service operation.</summary>
public sealed class ModifyServiceOperationPropertyCommand : Command<ModifyServiceOperationPropertyCommand.Settings>
{
    public sealed class Settings : ModifyMemberPropertySettings
    {
        [CommandArgument(0, "<SERVICE>")]
        [System.ComponentModel.Description("Custom service (AxService) holding the operation.")]
        public string Service { get; init; } = "";

        [CommandArgument(1, "<OPERATION>")]
        [System.ComponentModel.Description("Operation name.")]
        public string Operation { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Operation property: SubscriberAccessLevel (Unset | NoAccess | Invoke), Method, EnableIdempotence, OperationalDomain. Checked against the AxServiceOperation contract.")]
        public string Property { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, settings.Request(
            ObjectModifyEngine.Operation.SetServiceOperationProperty, "service", settings.Service, settings.Operation, settings.Property));
}
