using D365FO.Cli.Commands.Ops;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>
/// Options every structured-modify sub-command shares: how to reach the object, and
/// whether the change goes into the object itself or into an extension of it.
/// </summary>
public abstract class ModifyObjectSettings : D365OutputSettings
{
    [CommandOption("--model <MODEL>")]
    [System.ComponentModel.Description("Owning model of the target object. Resolved via the index when omitted.")]
    public string? Model { get; init; }

    [CommandOption("--extension [SUFFIX]")]
    [System.ComponentModel.Description("Write to the <Target>.<SUFFIX> extension instead of the object itself (default suffix: the one the model's own extension of the object already uses, else D365FO_EXTENSION_SUFFIX, else 'Extension'). Implied automatically when the object lives outside D365FO_CUSTOM_MODELS.")]
    public Spectre.Console.Cli.FlagValue<string>? Extension { get; init; }

    [CommandOption("--extension-model <MODEL>")]
    [System.ComponentModel.Description("Model to create/update the extension in. Defaults to the first configured custom model.")]
    public string? ExtensionModel { get; init; }

    [CommandOption("--require-extension")]
    [System.ComponentModel.Description("Fail rather than ever modifying the base object in place.")]
    public bool RequireExtension { get; init; }

    [CommandOption("--project <RNRPROJ>")]
    [System.ComponentModel.Description("After the write, list the object it wrote (the base object, or the extension it created) in this Visual Studio project, once.")]
    public string? Project { get; init; }

    /// <summary>
    /// Suffix requested via <c>--extension</c>; null when the flag was not passed, empty when it was
    /// passed without a value (extend, with the default suffix).
    /// </summary>
    internal string? ResolvedExtensionSuffix => Extension is { IsSet: true } f ? f.Value ?? "" : null;
}

internal static class ModifyRunner
{
    /// <summary>
    /// Shared execution tail: build a repository (degrading to bridge-only when the index
    /// is unavailable), run the engine, and render.
    /// </summary>
    internal static int Run(ModifyObjectSettings settings, ObjectModifyEngine.ModifyRequest request)
    {
        var kind = OutputMode.Resolve(settings.Output);
        MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* engine surfaces the degraded-mode warning */ }
        var result = ObjectModifyEngine.Modify(request, repo);
        if (!request.DryRun && ProjectItems.WrittenObject(result) is { } wrote)
            result = ProjectItems.RegisterAfterWrite(result, settings.Project, wrote.Kind, wrote.Name, wrote.Model);
        return RenderHelpers.Render(kind, result);
    }
}

/// <summary>
/// <c>d365fo modify property</c> — set a simple property on a live AOT object
/// (Label, ConfigurationKey, TableGroup, …).
/// </summary>
public sealed class ModifyPropertyCommand : Command<ModifyPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, edt, enum, form, entity (dataentityview), privilege (securityprivilege), duty (securityduty), role (securityrole), view, query, menuitemdisplay, menu, tile, service, servicegroup, report, map, configurationkey, … `d365fo schema --output json` lists every writable kind.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name.")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Property element name, e.g. Label, ConfigurationKey, TableGroup. A property with child elements takes one child at a time: SubscriberAccessLevel.Read.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Required, unless --clear is given.")]
        public string? Value { get; init; }

        [CommandOption("--clear")]
        [System.ComponentModel.Description("Remove the property instead of setting it, which puts it back to its default (for example ClusteredIndex). Not with --value.")]
        public bool Clear { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty,
            Kind = settings.Kind,
            ObjectName = settings.ObjectName,
            Member = settings.Property,
            Value = settings.Value,
            Clear = settings.Clear,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify add-field</c> — add a field to a live table, or a mapped or virtual field to a
/// live data entity (or to either one's extension).
/// </summary>
public sealed class ModifyAddFieldCommand : Command<ModifyAddFieldCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table to add the field to, or the data entity's AOT name with --kind entity, --data-source or --virtual.")]
        public string Table { get; init; } = "";

        [CommandArgument(1, "<FIELD>")]
        [System.ComponentModel.Description("New field name.")]
        public string Field { get; init; } = "";

        [CommandOption("--edt <EDT>")]
        [System.ComponentModel.Description("Extended Data Type (or base enum) backing the field. Required for a table field and a virtual entity field — it decides the concrete field subtype. A mapped entity field takes its type from the field it maps, so it refuses --edt.")]
        public string? Edt { get; init; }

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("table (default) or entity. Implied as entity by --data-source or --virtual.")]
        public string? Kind { get; init; }

        [CommandOption("--data-source <NAME>")]
        [System.ComponentModel.Description("Data entity: the entity data source the field maps to (a name in its query, nested ones included).")]
        public string? DataSource { get; init; }

        [CommandOption("--data-field <NAME>")]
        [System.ComponentModel.Description("Data entity: the field of --data-source's table to map. Defaults to the new field's own name.")]
        public string? DataField { get; init; }

        [CommandOption("--virtual")]
        [System.ComponentModel.Description("Data entity: add an unmapped (virtual) field typed by --edt, for postLoad or mapEntityToDataSource to fill.")]
        public bool Virtual { get; init; }

        [CommandOption("--label <LABEL>")]
        [System.ComponentModel.Description("Label token (@File:Id) for the field.")]
        public string? Label { get; init; }

        [CommandOption("--mandatory")]
        [System.ComponentModel.Description("Set Mandatory=Yes on the new field.")]
        public bool Mandatory { get; init; }

        [CommandOption("--no-edit")]
        [System.ComponentModel.Description("Set AllowEdit=No on the new field (typical for key fields).")]
        public bool NoEdit { get; init; }

        [CommandOption("--no-edit-on-create")]
        [System.ComponentModel.Description("Set AllowEditOnCreate=No on the new field.")]
        public bool NoEditOnCreate { get; init; }

        [CommandOption("--after <NAME>")]
        [System.ComponentModel.Description("Field the new one follows. Without --after or --before it is added at the end.")]
        public string? After { get; init; }

        [CommandOption("--before <NAME>")]
        [System.ComponentModel.Description("Field the new one goes in front of.")]
        public string? Before { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddField,
            After = settings.After,
            Before = settings.Before,
            Kind = settings.Kind
                   ?? (settings.Virtual || !string.IsNullOrWhiteSpace(settings.DataSource) ? "dataentityview" : "table"),
            ObjectName = settings.Table,
            Member = settings.Field,
            Type = settings.Edt,
            DataSource = settings.DataSource,
            DataField = settings.DataField,
            Virtual = settings.Virtual,
            Label = settings.Label,
            Mandatory = settings.Mandatory,
            NoEdit = settings.NoEdit,
            NoEditOnCreate = settings.NoEditOnCreate,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify field-property</c> — set one property (AllowEdit, AllowEditOnCreate,
/// Mandatory, HelpText, …) on an existing table field.
/// </summary>
public sealed class ModifyFieldPropertyCommand : Command<ModifyFieldPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table or data entity holding the field.")]
        public string Table { get; init; } = "";

        [CommandArgument(1, "<FIELD>")]
        [System.ComponentModel.Description("Field name.")]
        public string Field { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Field property, e.g. AllowEdit, AllowEditOnCreate, Mandatory, Visible, HelpText, IgnoreEDTRelation, StringSize. Checked against the field's AOT contract.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Required, unless --clear is given. NoYes properties take Yes/No (true/false also accepted).")]
        public string? Value { get; init; }

        [CommandOption("--clear")]
        [System.ComponentModel.Description("Remove the property instead of setting it, which puts it back to its default (for example a Label that copies the EDT's). Not with --value.")]
        public bool Clear { get; init; }

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("table or entity. Default: table, or entity when the index has a data entity of that name and no table.")]
        public string? Kind { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetFieldProperty,
            Kind = ModifyKinds.TableOrEntity(settings.Kind, settings.Table),
            ObjectName = settings.Table,
            Member = settings.Field,
            Property = settings.Property,
            Value = settings.Value,
            Clear = settings.Clear,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify add-menu-element</c> — add a submenu, menu item, tile or menu reference to a
/// menu of a custom model.
/// </summary>
public sealed class ModifyAddMenuElementCommand : Command<ModifyAddMenuElementCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<MENU>")]
        [System.ComponentModel.Description("Menu to add the element to. It must be in a custom model; for another model's menu use `generate extension Menu`.")]
        public string Menu { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        [System.ComponentModel.Description("Element name. For a menu item, tile or menu reference it is also the object it opens, unless --target says otherwise.")]
        public string Name { get; init; } = "";

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("SubMenu, MenuItem (default), Tile or MenuReference.")]
        public string? Type { get; init; }

        [CommandOption("--target <OBJECT>")]
        [System.ComponentModel.Description("The menu item, tile or menu the element opens. Defaults to <NAME>.")]
        public string? Target { get; init; }

        [CommandOption("--menu-item-type <TYPE>")]
        [System.ComponentModel.Description("For a menu item: Display (default), Action or Output.")]
        public string? MenuItemType { get; init; }

        [CommandOption("--parent <SUBMENU>")]
        [System.ComponentModel.Description("Submenu to add the element to, found anywhere in the menu. Without it the element goes on the menu itself.")]
        public string? Parent { get; init; }

        [CommandOption("--after <ELEMENT>")]
        [System.ComponentModel.Description("Element of the same container the new one follows. Without it the element is added at the end.")]
        public string? After { get; init; }

        [CommandOption("--label <LABEL>")]
        [System.ComponentModel.Description("For a submenu: its label token (@File:Id) or text.")]
        public string? Label { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddMenuElement,
            Kind = "menu",
            ObjectName = settings.Menu,
            Member = settings.Name,
            MenuElementType = settings.Type,
            MenuTarget = settings.Target,
            MenuItemType = settings.MenuItemType,
            Parent = settings.Parent,
            After = settings.After,
            Label = settings.Label,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify relation-property</c> — set or clear one property (Validate,
/// RelatedTableCardinality, OnDelete, …) of an existing relation of a table, or (Role,
/// RelatedDataEntityRole, …) of a data entity.
/// </summary>
public sealed class ModifyRelationPropertyCommand : Command<ModifyRelationPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table or data entity holding the relation.")]
        public string Table { get; init; } = "";

        [CommandArgument(1, "<RELATION>")]
        [System.ComponentModel.Description("Relation name.")]
        public string Relation { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Relation property: on a table e.g. Validate, RelatedTableCardinality, Cardinality, RelationshipType, OnDelete, EDTRelation; on a data entity e.g. Role, RelatedDataEntityRole. Checked against the relation's contract.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Required, unless --clear is given. NoYes properties take Yes/No (true/false also accepted).")]
        public string? Value { get; init; }

        [CommandOption("--clear")]
        [System.ComponentModel.Description("Remove the property instead of setting it, which puts it back to its default. Not with --value.")]
        public bool Clear { get; init; }

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("table or entity. Default: table, or entity when the index has a data entity of that name and no table.")]
        public string? Kind { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetRelationProperty,
            Kind = ModifyKinds.TableOrEntity(settings.Kind, settings.Table),
            ObjectName = settings.Table,
            Member = settings.Relation,
            Property = settings.Property,
            Value = settings.Value,
            Clear = settings.Clear,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify delete-action-property</c> — set or clear one property (Relation,
/// DeleteAction, …) of an existing delete action of a table.
/// </summary>
public sealed class ModifyDeleteActionPropertyCommand : Command<ModifyDeleteActionPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table holding the delete action.")]
        public string Table { get; init; } = "";

        [CommandArgument(1, "<DELETE-ACTION>")]
        [System.ComponentModel.Description("Delete action name (usually the related table's).")]
        public string DeleteAction { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Delete action property: Relation (the relation of the related table it follows; BPUpgradeMetadataDeleteAction asks for it), DeleteAction, Table. Checked against the AxTableDeleteAction contract.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Required, unless --clear is given.")]
        public string? Value { get; init; }

        [CommandOption("--clear")]
        [System.ComponentModel.Description("Remove the property instead of setting it. Not with --value.")]
        public bool Clear { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetDeleteActionProperty,
            Kind = "table",
            ObjectName = settings.Table,
            Member = settings.DeleteAction,
            Property = settings.Property,
            Value = settings.Value,
            Clear = settings.Clear,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify add-enum-value</c> — add a value to a live base enum (or its extension).</summary>
public sealed class ModifyAddEnumValueCommand : Command<ModifyAddEnumValueCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<ENUM>")]
        [System.ComponentModel.Description("Base enum to extend.")]
        public string Enum { get; init; } = "";

        [CommandArgument(1, "<VALUE>")]
        [System.ComponentModel.Description("New enum value name.")]
        public string Value { get; init; } = "";

        [CommandOption("--label <LABEL>")]
        [System.ComponentModel.Description("Label token (@File:Id) for the value.")]
        public string? Label { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEnumValue,
            Kind = "enum",
            ObjectName = settings.Enum,
            Member = settings.Value,
            Label = settings.Label,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify add-control</c> — add a control to a live form's design (or its extension).</summary>
public sealed class ModifyAddControlCommand : Command<ModifyAddControlCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form to add the control to.")]
        public string Form { get; init; } = "";

        [CommandArgument(1, "<CONTROL>")]
        [System.ComponentModel.Description("New control name.")]
        public string Control { get; init; } = "";

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("Normalized control type: Grid, Group, Tab, TabPage, ActionPane, ButtonGroup, String, Int, CheckBox, … Required, unless --datasource and --datafield are given: then the type follows from the field's EDT or enum in the index (CheckBox for NoYes, ComboBox for another enum, Date, Real, …).")]
        public string? Type { get; init; }

        [CommandOption("--parent <CONTROL>")]
        [System.ComponentModel.Description("Container control to add into. Omit to add at the Design root.")]
        public string? Parent { get; init; }

        [CommandOption("--datasource <DS>")]
        [System.ComponentModel.Description("Form datasource to bind to (with --datafield or --data-method; alone on a container such as a Grid). Must exist on the form.")]
        public string? DataSource { get; init; }

        [CommandOption("--datafield <FIELD>")]
        [System.ComponentModel.Description("Table field to bind to. Makes the control data-bound.")]
        public string? DataField { get; init; }

        [CommandOption("--data-method <METHOD>")]
        [System.ComponentModel.Description("Display or edit method to bind to, instead of --datafield: a method of the datasource or its table, or <Class>.<method> for one an extension class adds. Needs --datasource.")]
        public string? DataMethod { get; init; }

        [CommandOption("--caption <TEXT>")]
        [System.ComponentModel.Description("Caption (groups, tab pages, grids): a label id such as @FAB:MyCaption.")]
        public string? Caption { get; init; }

        [CommandOption("--text <TEXT>")]
        [System.ComponentModel.Description("Text (buttons, static text): a label id.")]
        public string? Text { get; init; }

        [CommandOption("--style <STYLE>")]
        [System.ComponentModel.Description("Style of the control; the value is checked against the control type's enum.")]
        public string? Style { get; init; }

        [CommandOption("--pattern <PATTERN>")]
        [System.ComponentModel.Description("Sub-pattern of a container (FieldsFieldGroups, ToolbarList, ...).")]
        public string? Pattern { get; init; }

        [CommandOption("--pattern-version <VERSION>")]
        [System.ComponentModel.Description("Version of --pattern, e.g. 1.1.")]
        public string? PatternVersion { get; init; }

        [CommandOption("--command <COMMAND>")]
        [System.ComponentModel.Description("Command of a command button (New, DeleteRecord, ...).")]
        public string? Command { get; init; }

        [CommandOption("--data-group <GROUP>")]
        [System.ComponentModel.Description("Table field group a group control shows (with --datasource).")]
        public string? DataGroup { get; init; }

        [CommandOption("--property <NAME=VALUE>")]
        [System.ComponentModel.Description("Repeatable. Any other property of the control type, e.g. --property MenuItemName=MyMenuItem. Checked against the control type's AOT contract.")]
        public string[] Properties { get; init; } = Array.Empty<string>();

        [CommandOption("--after <NAME>")]
        [System.ComponentModel.Description("Control of the same container the new one follows. Without --after or --before it is added at the end.")]
        public string? After { get; init; }

        [CommandOption("--before <NAME>")]
        [System.ComponentModel.Description("Control of the same container the new one goes in front of.")]
        public string? Before { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in settings.Properties)
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                return RenderHelpers.Render(OutputMode.Resolve(settings.Output), ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--property '{raw}' is not NAME=VALUE."));
            }
            properties[raw[..eq].Trim()] = raw[(eq + 1)..];
        }
        foreach (var (name, value) in new[]
                 {
                     ("Caption", settings.Caption), ("Text", settings.Text), ("Style", settings.Style),
                     ("Pattern", settings.Pattern), ("PatternVersion", settings.PatternVersion),
                     ("Command", settings.Command), ("DataGroup", settings.DataGroup),
                 })
        {
            if (value is not null) properties[name] = value;
        }

        return ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Properties = properties.Count > 0 ? properties : null,
            Operation = ObjectModifyEngine.Operation.AddControl,
            After = settings.After,
            Before = settings.Before,
            Kind = "form",
            ObjectName = settings.Form,
            Member = settings.Control,
            Type = settings.Type,
            Parent = settings.Parent,
            DataSource = settings.DataSource,
            DataField = settings.DataField,
            DataMethod = settings.DataMethod,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
    }
}

/// <summary><c>d365fo modify control-property</c> — set a property on one control of a live form, or of its base form from an extension.</summary>
public sealed class ModifyControlPropertyCommand : Command<ModifyControlPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form that holds the control.")]
        public string Form { get; init; } = "";

        [CommandArgument(1, "<CONTROL>")]
        [System.ComponentModel.Description("Control name.")]
        public string Control { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Property of the control's type: Caption, Text, Style, Pattern, PatternVersion, Command, NormalImage, ButtonDisplay, MultiSelect, NeedsRecord, Skip, WidthMode, FrameType, AllowUserSetup, ColumnsMode, DataGroup, MenuItemName, MenuItemType, ... — or `tile` on a TileButtonControl / `targetName` on a FormPartControl. On a control of the base form, a form extension can change only what the platform merges: Visible, Enabled, AllowEdit, Label, Caption, Text, HelpText, CountryRegionCodes, NeededPermission, Pattern, ...")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Enum values are checked (Yes/No, Auto/SizeToContent, ...).")]
        public string? Value { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetControlProperty,
            Kind = "form",
            ObjectName = settings.Form,
            Member = settings.Control,
            Property = settings.Property,
            Value = settings.Value,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify data-source-field-property</c> — set a property on one field of a form datasource.</summary>
public sealed class ModifyDataSourceFieldPropertyCommand : Command<ModifyDataSourceFieldPropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form that holds the datasource.")]
        public string Form { get; init; } = "";

        [CommandArgument(1, "<DATASOURCE>")]
        [System.ComponentModel.Description("Datasource name. In a form extension: one the extension adds.")]
        public string DataSource { get; init; } = "";

        [CommandArgument(2, "<FIELD>")]
        [System.ComponentModel.Description("Field of the datasource's table.")]
        public string Field { get; init; } = "";

        [CommandArgument(3, "<PROPERTY>")]
        [System.ComponentModel.Description("AllowEdit, Enabled, Mandatory, Visible, Skip or AllowAdd.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Enum values are checked (Yes/No; AllowAdd has its own).")]
        public string? Value { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetDataSourceFieldProperty,
            Kind = "form",
            ObjectName = settings.Form,
            DataSource = settings.DataSource,
            Member = settings.Field,
            Property = settings.Property,
            Value = settings.Value,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify datasource-property</c> — set a property on one data source of a live form.</summary>
public sealed class ModifyDataSourcePropertyCommand : Command<ModifyDataSourcePropertyCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form that holds the data source.")]
        public string Form { get; init; } = "";

        [CommandArgument(1, "<DATASOURCE>")]
        [System.ComponentModel.Description("Data source name.")]
        public string DataSource { get; init; } = "";

        [CommandArgument(2, "<PROPERTY>")]
        [System.ComponentModel.Description("Data source property: AllowCreate, AllowDelete, AllowEdit, InsertIfEmpty, InsertAtEnd, LinkType, JoinSource, DelayActive, AutoQuery, OnlyFetchActive, ... Checked against the AxFormDataSource contract.")]
        public string Property { get; init; } = "";

        [CommandOption("--value <VALUE>")]
        [System.ComponentModel.Description("New value. Required. Enum values are checked (Yes/No, Delayed/Active/InnerJoin, ...).")]
        public string? Value { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetDataSourceProperty,
            Kind = "form",
            ObjectName = settings.Form,
            Member = settings.DataSource,
            Property = settings.Property,
            Value = settings.Value,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify rename-control</c> — rename a control of a live form, with the references
/// the form holds to it.
/// </summary>
public sealed class ModifyRenameControlCommand : Command<ModifyRenameControlCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form that holds the control.")]
        public string Form { get; init; } = "";

        [CommandArgument(1, "<CONTROL>")]
        [System.ComponentModel.Description("Current control name.")]
        public string Control { get; init; } = "";

        [CommandOption("--new-name <NAME>")]
        [System.ComponentModel.Description("New control name. Required; unique in the form.")]
        public string? NewName { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.RenameControl,
            Kind = "form",
            ObjectName = settings.Form,
            Member = settings.Control,
            NewName = settings.NewName,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>
/// <c>d365fo modify add-data-source</c> — add a datasource to a live form (or its extension), or a
/// joined table to a data entity.
/// </summary>
public sealed class ModifyAddDataSourceCommand : Command<ModifyAddDataSourceCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<FORM>")]
        [System.ComponentModel.Description("Form or data entity to add the datasource to.")]
        public string Form { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("form or entity. Default: form, or entity when the index has a data entity of that name.")]
        public string? Kind { get; init; }

        [CommandOption("--link <SPEC>")]
        [System.ComponentModel.Description("Entity only, repeatable, required: <field>=<relatedField>, a field of the join source and the field of the new datasource it equals.")]
        public string[] Links { get; init; } = Array.Empty<string>();

        [CommandOption("--join-mode <MODE>")]
        [System.ComponentModel.Description("Entity only: InnerJoin (default), OuterJoin, ExistsJoin or NoExistsJoin.")]
        public string? JoinMode { get; init; }

        [CommandOption("--read-only")]
        [System.ComponentModel.Description("Entity only: IsReadOnly=Yes, for a lookup the entity does not write.")]
        public bool ReadOnly { get; init; }

        [CommandArgument(1, "<DATASOURCE>")]
        [System.ComponentModel.Description("New datasource name. Must be unused on the form and its extensions.")]
        public string DataSource { get; init; } = "";

        [CommandOption("--table <TABLE>")]
        [System.ComponentModel.Description("Table, view, data entity or map the datasource reads. Required.")]
        public string? Table { get; init; }

        [CommandOption("--join-source <DS>")]
        [System.ComponentModel.Description("Parent datasource to join to. On a form the join uses the relation between the two tables; on an entity it defaults to the root data source and uses --link.")]
        public string? JoinSource { get; init; }

        [CommandOption("--link-type <TYPE>")]
        [System.ComponentModel.Description("With --join-source: InnerJoin, OuterJoin, ExistJoin, NotExistJoin, Active, Delayed or Passive. Omitted, the platform default (Delayed) applies.")]
        public string? LinkType { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddDataSource,
            Kind = ModifyKinds.FormOrEntity(settings.Kind, settings.Form),
            ObjectName = settings.Form,
            Member = settings.DataSource,
            Table = settings.Table,
            JoinSource = settings.JoinSource,
            // An entity's join mode travels where a form's link type does: one request member, one
            // MCP parameter (linkType), one batch key.
            LinkType = string.IsNullOrWhiteSpace(settings.JoinMode) ? settings.LinkType : settings.JoinMode,
            Fields = settings.Links,
            NoEdit = settings.ReadOnly,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary>The kind a <c>modify</c> command that takes a table or form, or an entity, works on.</summary>
internal static class ModifyKinds
{
    /// <summary><c>table</c>, or <c>dataentityview</c> when asked for or when only an entity has the name.</summary>
    public static string TableOrEntity(string? kind, string name)
    {
        if (!string.IsNullOrWhiteSpace(kind)) return kind;
        try
        {
            var repo = RepoFactory.Create();
            if (repo.GetTableDetails(name) is null && IsEntityName(repo, name)) return "dataentityview";
        }
        catch { /* no index: the default */ }
        return "table";
    }

    /// <summary><c>form</c>, or <c>dataentityview</c> when asked for or when an entity has the name.</summary>
    public static string FormOrEntity(string? kind, string name)
    {
        if (!string.IsNullOrWhiteSpace(kind)) return kind;
        try
        {
            if (IsEntityName(RepoFactory.Create(), name)) return "dataentityview";
        }
        catch { /* no index: the default */ }
        return "form";
    }

    // The entity's own name: the lookup also matches public names, which a form may share.
    private static bool IsEntityName(D365FO.Core.Index.MetadataRepository repo, string name)
        => string.Equals(repo.GetDataEntity(name)?.Entity.Name, name, StringComparison.OrdinalIgnoreCase);
}
