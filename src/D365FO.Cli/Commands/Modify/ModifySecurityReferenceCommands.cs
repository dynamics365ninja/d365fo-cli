using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>Settings shared by the commands that put a privilege in a duty or a role.</summary>
public class ModifyPrivilegeReferenceSettings : ModifyObjectSettings
{
    [CommandArgument(0, "<DUTY_OR_ROLE>")]
    [System.ComponentModel.Description("Security duty (or role, with --role) that holds the privilege.")]
    public string Owner { get; init; } = "";

    [CommandArgument(1, "<PRIVILEGE>")]
    [System.ComponentModel.Description("Security privilege.")]
    public string Privilege { get; init; } = "";

    [CommandOption("--role")]
    [System.ComponentModel.Description("The first argument is a security role, not a duty.")]
    public bool Role { get; init; }

    internal ObjectModifyEngine.ModifyRequest Request(ObjectModifyEngine.Operation operation) => new()
    {
        Operation = operation,
        Kind = Role ? "securityrole" : "securityduty",
        ObjectName = Owner,
        Member = Privilege,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary>Settings shared by the commands that put a duty in a role.</summary>
public class ModifyDutyReferenceSettings : ModifyObjectSettings
{
    [CommandArgument(0, "<ROLE>")]
    [System.ComponentModel.Description("Security role that holds the duty.")]
    public string RoleName { get; init; } = "";

    [CommandArgument(1, "<DUTY>")]
    [System.ComponentModel.Description("Security duty.")]
    public string Duty { get; init; } = "";

    internal ObjectModifyEngine.ModifyRequest Request(ObjectModifyEngine.Operation operation) => new()
    {
        Operation = operation,
        Kind = "securityrole",
        ObjectName = RoleName,
        Member = Duty,
        Model = Model,
        ExtensionSuffix = ResolvedExtensionSuffix,
        ExtensionModel = ExtensionModel,
        RequireExtension = RequireExtension,
    };
}

/// <summary><c>d365fo modify add-privilege</c> — put a privilege in a security duty or role.</summary>
public sealed class ModifyAddPrivilegeCommand : Command<ModifyPrivilegeReferenceSettings>
{
    public override int Execute(CommandContext ctx, ModifyPrivilegeReferenceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddPrivilegeReference));
}

/// <summary><c>d365fo modify remove-privilege</c> — take a privilege out of a security duty or role.</summary>
public sealed class ModifyRemovePrivilegeCommand : Command<ModifyPrivilegeReferenceSettings>
{
    public override int Execute(CommandContext ctx, ModifyPrivilegeReferenceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemovePrivilegeReference));
}

/// <summary><c>d365fo modify add-duty</c> — put a duty in a security role.</summary>
public sealed class ModifyAddDutyCommand : Command<ModifyDutyReferenceSettings>
{
    public override int Execute(CommandContext ctx, ModifyDutyReferenceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.AddDutyReference));
}

/// <summary><c>d365fo modify remove-duty</c> — take a duty out of a security role.</summary>
public sealed class ModifyRemoveDutyCommand : Command<ModifyDutyReferenceSettings>
{
    public override int Execute(CommandContext ctx, ModifyDutyReferenceSettings settings) =>
        ModifyRunner.Run(settings, settings.Request(ObjectModifyEngine.Operation.RemoveDutyReference));
}
