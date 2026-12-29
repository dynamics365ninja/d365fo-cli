using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary><c>d365fo modify add-service-operation</c> — add an operation to a custom service.</summary>
public sealed class ModifyAddServiceOperationCommand : Command<ModifyAddServiceOperationCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<SERVICE>")]
        [System.ComponentModel.Description("Custom service (AxService).")]
        public string Service { get; init; } = "";

        [CommandArgument(1, "<OPERATION>")]
        [System.ComponentModel.Description("Operation name, as callers see it.")]
        public string Operation { get; init; } = "";

        [CommandOption("--method <METHOD>")]
        [System.ComponentModel.Description("Method of the service class the operation calls. Defaults to the operation name.")]
        public string? Method { get; init; }

        [CommandOption("--subscriber-access <LEVEL>")]
        [System.ComponentModel.Description("SubscriberAccessLevel of the operation: Unset (default) | NoAccess | Invoke.")]
        public string? SubscriberAccess { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddServiceOperation,
            Kind = "service",
            ObjectName = settings.Service,
            Member = settings.Operation,
            ServiceMethod = settings.Method,
            SubscriberAccess = settings.SubscriberAccess,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify remove-service-operation</c> — remove an operation from a custom service.</summary>
public sealed class ModifyRemoveServiceOperationCommand : Command<ModifyRemoveServiceOperationCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<SERVICE>")]
        [System.ComponentModel.Description("Custom service (AxService).")]
        public string Service { get; init; } = "";

        [CommandArgument(1, "<OPERATION>")]
        [System.ComponentModel.Description("Operation to remove.")]
        public string Operation { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveServiceOperation,
            Kind = "service",
            ObjectName = settings.Service,
            Member = settings.Operation,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>Settings shared by the commands that add a service to a group or remove it.</summary>
public class ModifyGroupServiceSettings : ModifyObjectSettings
{
    [CommandArgument(0, "<GROUP>")]
    [System.ComponentModel.Description("Service group (AxServiceGroup).")]
    public string Group { get; init; } = "";

    [CommandArgument(1, "<SERVICE>")]
    [System.ComponentModel.Description("Service.")]
    public string Service { get; init; } = "";

    internal ObjectModifyEngine.ModifyRequest Request(ObjectModifyEngine.Operation operation) => new()
    {
        Operation = operation,
        Kind = "servicegroup",
        ObjectName = Group,
        Member = Service,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary><c>d365fo modify add-group-service</c> — add a service to a service group.</summary>
public sealed class ModifyAddGroupServiceCommand : Command<ModifyGroupServiceSettings>
{
    public override int Execute(CommandContext ctx, ModifyGroupServiceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddGroupService));
}

/// <summary><c>d365fo modify remove-group-service</c> — remove a service from a service group.</summary>
public sealed class ModifyRemoveGroupServiceCommand : Command<ModifyGroupServiceSettings>
{
    public override int Execute(CommandContext ctx, ModifyGroupServiceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemoveGroupService));
}
