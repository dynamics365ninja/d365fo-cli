using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary><c>d365fo modify add-query-range</c> — add a range to an AOT query's datasource.</summary>
public sealed class ModifyAddQueryRangeCommand : Command<ModifyAddQueryRangeCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<QUERY>")]
        [System.ComponentModel.Description("AOT query to add the range to.")]
        public string Query { get; init; } = "";

        [CommandArgument(1, "<FIELD>")]
        [System.ComponentModel.Description("Field the range filters on. Also names the range, as every shipped query does.")]
        public string Field { get; init; } = "";

        [CommandOption("--data-source <NAME>")]
        [System.ComponentModel.Description("Datasource the range belongs to. Optional when the query has exactly one.")]
        public string? DataSource { get; init; }

        [CommandOption("--value <EXPRESSION>")]
        [System.ComponentModel.Description("Range expression, e.g. \"1\" or \"!Closed\". Omit for a range whose value is set at run time via QueryBuildRange.value().")]
        public string? Value { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddQueryRange,
            Kind = "query",
            ObjectName = settings.Query,
            Member = settings.Field,
            DataSourceName = settings.DataSource,
            RangeValue = settings.Value,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify remove-query-range</c> — remove a range from an AOT query's datasource.</summary>
public sealed class ModifyRemoveQueryRangeCommand : Command<ModifyRemoveQueryRangeCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<QUERY>")]
        [System.ComponentModel.Description("AOT query holding the range.")]
        public string Query { get; init; } = "";

        [CommandArgument(1, "<FIELD>")]
        [System.ComponentModel.Description("Field the range filters on.")]
        public string Field { get; init; } = "";

        [CommandOption("--data-source <NAME>")]
        [System.ComponentModel.Description("Datasource the range belongs to. Optional when the query has exactly one.")]
        public string? DataSource { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveQueryRange,
            Kind = "query",
            ObjectName = settings.Query,
            Member = settings.Field,
            DataSourceName = settings.DataSource,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify add-entry-point</c> — grant an entry point on a security privilege.</summary>
public sealed class ModifyAddEntryPointCommand : Command<ModifyAddEntryPointCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<PRIVILEGE>")]
        [System.ComponentModel.Description("Security privilege to grant on.")]
        public string Privilege { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object granted: the menu item, or the service of a ServiceOperation.")]
        public string ObjectName { get; init; } = "";

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("AOT type of the entry point: MenuItemDisplay, MenuItemAction, MenuItemOutput, ServiceOperation, Form, … Required.")]
        public string? Type { get; init; }

        [CommandOption("--entry-method <NAME>")]
        [System.ComponentModel.Description("Operation of the service that a ServiceOperation entry point grants (Method Name in Visual Studio). Required for ServiceOperation, refused for other types.")]
        public string? EntryMethod { get; init; }

        [CommandOption("--access <LEVEL>")]
        [System.ComponentModel.Description("Read (default) | Update | Create | Correct | Delete | Invoke. Levels are cumulative, and are written as the six independent permissions the security model actually has. A ServiceOperation defaults to Invoke, which grants all six, and also takes NoAccess.")]
        public string? Access { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntryPoint,
            Kind = "securityprivilege",
            ObjectName = settings.Privilege,
            Member = settings.ObjectName,
            EntryPointType = settings.Type,
            EntryMethod = settings.EntryMethod,
            Access = settings.Access,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify remove-entry-point</c> — revoke an entry point from a security privilege.</summary>
public sealed class ModifyRemoveEntryPointCommand : Command<ModifyRemoveEntryPointCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<PRIVILEGE>")]
        [System.ComponentModel.Description("Security privilege to revoke on.")]
        public string Privilege { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Entry point to revoke, by name or object name.")]
        public string ObjectName { get; init; } = "";

        [CommandOption("--entry-method <NAME>")]
        [System.ComponentModel.Description("Operation to revoke, when the privilege grants several operations of the same service.")]
        public string? EntryMethod { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveEntryPoint,
            Kind = "securityprivilege",
            ObjectName = settings.Privilege,
            Member = settings.ObjectName,
            EntryMethod = settings.EntryMethod,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify add-entity-method-grant</c> — grant Invoke on a data entity method (OData action).</summary>
public sealed class ModifyAddEntityMethodGrantCommand : Command<ModifyAddEntityMethodGrantCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<PRIVILEGE>")]
        [System.ComponentModel.Description("Security privilege to grant on.")]
        public string Privilege { get; init; } = "";

        [CommandArgument(1, "<ENTITY>")]
        [System.ComponentModel.Description("Data entity the method belongs to. The privilege must grant it, or pass --entity-access.")]
        public string Entity { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("X++ method name of the OData action, not the action name given in its SysODataActionAttribute.")]
        public string Method { get; init; } = "";

        [CommandOption("--entity-access <ACCESS>")]
        [System.ComponentModel.Description("view | maintain | a level | a list such as Read,Update. When the privilege does not grant the entity yet, add that grant on it too. Without it, such a privilege is refused.")]
        public string? EntityAccess { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntityMethodGrant,
            Kind = "securityprivilege",
            ObjectName = settings.Privilege,
            Member = settings.Method,
            DataEntity = settings.Entity,
            Access = settings.EntityAccess,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify add-entity-permission</c> — grant a data entity in a privilege, or change the grant's permissions.</summary>
public sealed class ModifyAddEntityPermissionCommand : Command<ModifyAddEntityPermissionCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<PRIVILEGE>")]
        [System.ComponentModel.Description("Security privilege to grant on.")]
        public string Privilege { get; init; } = "";

        [CommandArgument(1, "<ENTITY>")]
        [System.ComponentModel.Description("Data entity to grant.")]
        public string Entity { get; init; } = "";

        [CommandOption("--access <ACCESS>")]
        [System.ComponentModel.Description("Required. view (Read) | maintain (Correct, Create, Delete, Read, Update) | one level, cumulative (Update = Read, Update) | a list of permissions (Read,Update). An existing grant on the entity is replaced; its method and field grants are kept.")]
        public string? Access { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntityPermission,
            Kind = "securityprivilege",
            ObjectName = settings.Privilege,
            Member = settings.Entity,
            DataEntity = settings.Entity,
            Access = settings.Access,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify remove-entity-method-grant</c> — remove a data entity method grant from a privilege.</summary>
public sealed class ModifyRemoveEntityMethodGrantCommand : Command<ModifyRemoveEntityMethodGrantCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<PRIVILEGE>")]
        [System.ComponentModel.Description("Security privilege holding the grant.")]
        public string Privilege { get; init; } = "";

        [CommandArgument(1, "<ENTITY>")]
        [System.ComponentModel.Description("Data entity the method belongs to.")]
        public string Entity { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("X++ method name of the OData action.")]
        public string Method { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RemoveEntityMethodGrant,
            Kind = "securityprivilege",
            ObjectName = settings.Privilege,
            Member = settings.Method,
            DataEntity = settings.Entity,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify batch</c> — several changes to one object in a single read-edit-write, or,
/// when the steps name their objects, to many objects in one process (issue #268).
/// </summary>
/// <remarks>
/// Adding a field, an index over it and a field group showing it is three commands, three bridge
/// round trips, three journal entries — and two intermediate states published to disk, one of
/// them a table carrying a field no index covers. Batched, the object moves from one valid state
/// to the next in a single write. A step that refuses discards the whole batch with nothing
/// written, so a half-applied change cannot reach the AOT.
/// </remarks>
public sealed class ModifyBatchCommand : Command<ModifyBatchCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "[KIND]")]
        [System.ComponentModel.Description("Object kind: table, form, enum, query, securityprivilege, … Omit it when every step names its own \"kind\" and \"object\".")]
        public string? Kind { get; init; }

        [CommandArgument(1, "[OBJECT]")]
        [System.ComponentModel.Description("Object every step applies to. Omit it when the steps name their objects; a step that names none takes this one.")]
        public string? ObjectName { get; init; }

        [CommandOption("--operations <JSON>")]
        [System.ComponentModel.Description("JSON array of steps, e.g. [[{\"operation\":\"add-field\",\"member\":\"Note\",\"type\":\"Notes\"},{\"operation\":\"add-index\",\"member\":\"NoteIdx\",\"fields\":[[\"Note\"]]}]]. Use --operations-file for anything long.")]
        public string? Operations { get; init; }

        [CommandOption("--operations-file <PATH>")]
        [System.ComponentModel.Description("File holding the same JSON array; `-` reads it from stdin. Shell quoting makes a long inline array painful; this avoids it. Method steps (add-method, method) take \"source\", or \"sourceFile\" with the path of an X++ file.")]
        public string? OperationsFile { get; init; }

        [CommandOption("--dry-run")]
        [System.ComponentModel.Description("Read each object and apply the steps in memory, then report what would change. Nothing is journaled or written.")]
        public bool DryRun { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var outputKind = OutputMode.Resolve(settings.Output);

        var json = settings.Operations;
        if (settings.OperationsFile == "-")
        {
            json = Console.In.ReadToEnd();
        }
        else if (!string.IsNullOrWhiteSpace(settings.OperationsFile))
        {
            if (!File.Exists(settings.OperationsFile))
            {
                return RenderHelpers.Render(outputKind, ToolResult<object>.Fail(
                    D365FoErrorCodes.BadInput, $"No such file: {settings.OperationsFile}"));
            }
            json = File.ReadAllText(settings.OperationsFile);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return RenderHelpers.Render(outputKind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput, "--operations or --operations-file is required.",
                "Each step is {\"operation\":\"<name>\", \"member\":\"<name>\", …} — the operation names are the "
                + "`modify` sub-commands: add-field, add-index, add-relation, add-field-group, add-delete-action, "
                + "rename-field, property, add-enum-value, add-control, add-data-source, add-query-range, add-entry-point, add-method, method, and the remove-* forms."));
        }

        List<ObjectModifyEngine.ModifyRequest> steps;
        bool manyObjects;
        try
        {
            steps = BatchStepParser.Parse(json!, settings.Kind ?? "", settings.ObjectName ?? "", settings.Model, File.ReadAllText);
            manyObjects = BatchStepParser.NamesObjects(json!)
                          || string.IsNullOrWhiteSpace(settings.Kind)
                          || string.IsNullOrWhiteSpace(settings.ObjectName);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(outputKind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput, $"--operations is not a usable step array: {ex.Message}"));
        }

        if (steps.Count == 0)
        {
            return RenderHelpers.Render(outputKind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput, "The step array is empty."));
        }

        var header = new ObjectModifyEngine.ModifyRequest
        {
            // Placeholders: the header names the object, the steps carry the operations.
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = settings.Kind ?? "",
            ObjectName = settings.ObjectName ?? "",
            Member = "batch",
            Batch = steps,
            Model = settings.Model,
            DryRun = settings.DryRun,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        };

        if (!manyObjects)
            return ModifyRunner.Run(settings, header);

        // Steps that name their objects: one process and one bridge for all of them (#268).
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* engine surfaces the degraded-mode warning */ }
        var many = ObjectModifyEngine.ModifyMany(steps, header, repo);
        if (!string.IsNullOrWhiteSpace(settings.Project) && many.Ok)
        {
            many = many with
            {
                Warnings = (many.Warnings ?? Array.Empty<string>())
                    .Append("project: a batch over several objects does not register them; use `d365fo project add` for each.").ToList(),
            };
        }
        return RenderHelpers.Render(outputKind, many);
    }
}
