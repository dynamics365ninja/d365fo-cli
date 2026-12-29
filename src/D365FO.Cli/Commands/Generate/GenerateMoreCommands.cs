using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;

namespace D365FO.Cli.Commands.Generate;

/// <summary>Scaffolds an <c>AxDataEntityView</c>. ROADMAP §6.</summary>
public sealed class GenerateEntityCommand : Command<GenerateEntityCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<ENTITY>")]
        public string EntityName { get; init; } = "";

        [CommandOption("--table <TABLE>")]
        [System.ComponentModel.Description("Root data source table for the entity.")]
        public string? Table { get; init; }

        [CommandOption("--public-entity <NAME>")]
        public string? PublicEntity { get; init; }

        [CommandOption("--public-collection <NAME>")]
        public string? PublicCollection { get; init; }

        [CommandOption("--field <SPEC>")]
        [System.ComponentModel.Description("Repeatable: <name>[[:<dataField>[[:mandatory]]]]. With --all-fields, added to the table's fields (a field of the same name replaces the table's).")]
        public string[] Fields { get; init; } = Array.Empty<string>();

        [CommandOption("--all-fields")]
        [System.ComponentModel.Description("Populate <Fields /> from the source table's columns, plus any --field. Requires the table to be indexed.")]
        public bool AllFields { get; init; }

        [CommandOption("--key-recid")]
        [System.ComponentModel.Description("Key the entity on the table's RecId: adds the field RecId1 (data field RecId) and makes it the EntityKey. For a table with no unique index.")]
        public bool KeyRecId { get; init; }

        [CommandOption("--data-management")]
        [System.ComponentModel.Description("Emit DataManagementEnabled=Yes. Off by default: the staging table is NOT generated, so enabling this without an existing <ENTITY>Staging table fails the next build.")]
        public bool DataManagement { get; init; }

        [CommandOption("--staging-table <TABLE>")]
        [System.ComponentModel.Description("Staging table name when --data-management is set. Default: <ENTITY>Staging, or <ENTITY without 'Entity'>Staging when the --install-to model's entities clearly name theirs that way.")]
        public string? StagingTable { get; init; }

        [CommandOption("--label <LABEL>")]
        [System.ComponentModel.Description("The entity's Label. A @File:Key token also labels the View and Maintain privileges with @File:KeyView / @File:KeyMaintain when those labels exist.")]
        public string? Label { get; init; }

        [CommandOption("--primary-company-context <FIELD>")]
        [System.ComponentModel.Description("PrimaryCompanyContext. Default: DataAreaId when the root table saves data per company (read from the index). 'none' leaves it out.")]
        public string? PrimaryCompanyContext { get; init; }

        [CommandOption("--set-based")]
        [System.ComponentModel.Description("Write SupportsSetBasedSqlOperations=Yes, so DMF imports and exports run set-based.")]
        public bool SetBased { get; init; }

        [CommandOption("--key <FIELD>")]
        [System.ComponentModel.Description("Repeatable or comma-separated: entity field forming the EntityKey. Each must be a field of the entity. Derived from the table's alternate-key index when omitted — a public entity is invalid without one.")]
        public string[] Keys { get; init; } = Array.Empty<string>();

        [CommandOption("--relation <SPEC>")]
        [System.ComponentModel.Description("Repeatable: <Name>:<RelatedEntity>:<field>=<relatedField>[[,<field>=<relatedField>]][[:<Cardinality>]][[:<RelationshipType>]][[:<RelatedCardinality>]]. <Cardinality> is this entity's side (ZeroMore for lines), <RelatedCardinality> the related entity's side (ExactlyOne for their header). Example: --relation Header:MyHeaderEntity:JournalId=JournalId:ZeroMore:Association:ExactlyOne")]
        public string[] Relations { get; init; } = Array.Empty<string>();

        [CommandOption("--computed-field <SPEC>")]
        [System.ComponentModel.Description("Repeatable: <Name>:<staticMethodName>[[:<EDT>]]. Emits an AxDataEntityViewUnmappedField with IsComputedField=Yes; write the method on the entity yourself — it must return the SQL text of the expression.")]
        public string[] ComputedFields { get; init; } = Array.Empty<string>();

        [CommandOption("--out-staging <PATH>")]
        [System.ComponentModel.Description("Where to write the DMF staging table generated alongside a --data-management entity (default: a sibling of the entity, under AxTable when --install-to is used).")]
        public string? OutStaging { get; init; }

        [CommandOption("--no-privileges")]
        [System.ComponentModel.Description("Do not write the <ENTITY>View and <ENTITY>Maintain privileges a public entity (one with a key) gets, as Visual Studio's entity wizard writes them; the build fails on a public entity no privilege grants.")]
        public bool NoPrivileges { get; init; }

        [CommandOption("--no-staging-table")]
        [System.ComponentModel.Description("With --data-management, do not generate the staging table. The entity then names a table that must already exist, or the next build fails.")]
        public bool NoStagingTable { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.EntityName))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Entity name required."));
        if (string.IsNullOrWhiteSpace(settings.Table))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--table <TABLE> required."));
        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));
        var outPath = settings.Out;
        if (hasInstall && !hasOut)
        {
            outPath = GenerateInstaller.ResolveInstallPath(kind, Folders.DataEntityView, settings.EntityName, settings.InstallTo!, out var fail);
            if (fail.HasValue) return fail.Value;
        }

        var fields = settings.Fields.Select(ParseField).ToList();
        if (settings.KeyRecId && !fields.Any(f => string.Equals(f.Name, "RecId1", StringComparison.OrdinalIgnoreCase)))
            fields.Add(new EntityFieldSpec("RecId1", "RecId", false));
        var autoFromTable = false;
        if (settings.AllFields)
        {
            var repo = RepoFactory.Create();
            var tableDetails = repo.GetTableDetails(settings.Table!);
            if (tableDetails is null)
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                    D365FoErrorCodes.TableNotFound,
                    $"Table '{settings.Table}' not found in the index. Extract the model first or pass explicit --field <SPEC>."));
            // --field adds to the table's fields: it used to replace them, so --all-fields with one
            // extra field gave an entity with that field only.
            var given = fields.ToList();
            fields = tableDetails.Fields
                .Where(f => !given.Any(g => string.Equals(g.Name, f.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(f => new EntityFieldSpec(f.Name, f.Name, f.Mandatory))
                .Concat(given)
                .ToList();
            autoFromTable = true;
        }
        var (keys, keySource, keyFailure) = ResolveKeys(kind, settings, fields);
        if (keyFailure.HasValue) return keyFailure.Value;

        if (!TryParseRelations(settings.Relations, out var relations, out var relErr))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, relErr!));
        if (!TryParseComputedFields(settings.ComputedFields, out var computed, out var compErr))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, compErr!));

        var defaultsRepo = RepoFactory.Create();
        var notes = new List<string>();

        // PrimaryCompanyContext: a company table's entity without it reads and writes across
        // companies, and nothing said so (gap 42).
        string? companyContext = settings.PrimaryCompanyContext;
        if (string.Equals(companyContext, "none", StringComparison.OrdinalIgnoreCase)) companyContext = null;
        else if (string.IsNullOrWhiteSpace(companyContext))
        {
            D365FO.Core.Index.TableInfo? rootTable = null;
            try { rootTable = defaultsRepo.GetTableDetails(settings.Table!)?.Table; } catch { /* unknown */ }
            if (rootTable is null)
                notes.Add($"COMPANY_CONTEXT_UNKNOWN: table '{settings.Table}' is not in the index, so PrimaryCompanyContext was not set. " +
                          "Pass --primary-company-context DataAreaId for a company table.");
            else if (!string.Equals(rootTable.SaveDataPerCompany, "No", StringComparison.OrdinalIgnoreCase))
                companyContext = "DataAreaId";
        }

        // OData creates cannot set a table field with AllowEditOnCreate=No, whatever the entity
        // field says: setting AllowEditOnCreate=Yes on the entity field did not help (gap 48).
        string? rootTablePath = null;
        try { rootTablePath = defaultsRepo.GetTableDetails(settings.Table!)?.Table.SourcePath; } catch { /* unknown */ }
        var lockedOnCreate = EntityDefaults.FieldsNotEditableOnCreate(rootTablePath)
            .Where(f => fields.Any(e => string.Equals(e.DataField ?? e.Name, f, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (lockedOnCreate.Count > 0)
            notes.Add($"FIELD_NOT_EDITABLE_ON_CREATE: {settings.Table} has AllowEditOnCreate=No on {string.Join(", ", lockedOnCreate)}, " +
                      "so an OData or DMF create cannot set them through the entity. Set them in the entity's code " +
                      "(mapEntityToDataSource or insertEntityDataSource), or change the table field.");

        // The staging table's name follows the model's own pattern when it has a clear one (gap 13).
        var stagingName = settings.StagingTable;
        string? stagingNameSource = string.IsNullOrWhiteSpace(stagingName) ? null : "option";
        if (settings.DataManagement && string.IsNullOrWhiteSpace(stagingName))
        {
            IReadOnlyList<(string, string?)> existing = [];
            if (hasInstall)
                try { existing = defaultsRepo.EntityStagingTables(settings.InstallTo!); } catch { /* default name */ }
            (stagingName, stagingNameSource) = EntityDefaults.StagingTableName(settings.EntityName, existing);
        }

        var doc = XppScaffolder.DataEntity(
            settings.EntityName, settings.Table!, settings.PublicEntity, settings.PublicCollection, fields,
            settings.DataManagement, stagingName, entityCategory: null, keyFields: keys,
            relations: relations, computedFields: computed,
            label: string.IsNullOrWhiteSpace(settings.Label) ? null : settings.Label,
            primaryCompanyContext: companyContext,
            supportsSetBasedSqlOperations: settings.SetBased);

        // --overwrite replaces the whole file: say what goes, as a label set later with
        // `modify property` silently went (gap 12).
        if (settings.Overwrite && !string.IsNullOrWhiteSpace(outPath) && File.Exists(outPath))
        {
            string? old = null;
            try { old = File.ReadAllText(outPath!); } catch (IOException) { }
            var dropped = EntityDefaults.DroppedOnOverwrite(old, doc);
            if (dropped.Count > 0)
                notes.Add($"OVERWRITE_DROPS: the old {settings.EntityName} had {string.Join(", ", dropped)}, which the new file does not. " +
                          "Pass the option again, or set it after with `d365fo modify property` (`d365fo undo` restores the old file).");
        }
        try
        {
            // Grounding gate (issue #161): uniform across every generate subcommand.
            var gate = GenerateInstaller.Gate(settings, settings.EntityName, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);

            // The staging table is not optional decoration: DataManagementEnabled=Yes names a
            // table, and the build fails on the next compile if it is not there (issue #162).
            object? staging = null;
            var stagingWarnings = notes;
            if (settings.DataManagement && !settings.NoStagingTable && stagingName is not null)
            {

                var stagingPath = settings.OutStaging;
                if (string.IsNullOrWhiteSpace(stagingPath))
                {
                    stagingPath = hasInstall && !hasOut
                        ? GenerateInstaller.ResolveInstallPath(kind, Folders.Table, stagingName, settings.InstallTo!, out var sf)
                        : GenerateInstaller.CompanionPath(res.Path, Folders.Table, stagingName);
                    if (stagingPath is null)
                        return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                            $"Wrote the entity but could not resolve where to put its staging table '{stagingName}'."));
                }

                var rootPath = RepoFactory.Create().GetTableDetails(settings.Table!)?.Table.SourcePath;
                var columns = StagingColumns.FromTableFile(rootPath);
                var untyped = fields.Where(f => !columns.ContainsKey(f.DataField ?? f.Name)).Select(f => f.Name).ToList();
                var stagingRes = GenerateInstaller.Write(gate,
                    XppScaffolder.EntityStagingTable(stagingName, fields,
                        entityName: settings.EntityName, keyFields: keys,
                        columnType: f => columns.GetValueOrDefault(f.DataField ?? f.Name),
                        rootTitleFields: StagingColumns.TitleFieldsFromTableFile(rootPath)),
                    stagingPath!, settings.Overwrite);
                if (untyped.Count > 0)
                    stagingWarnings.Add(
                        $"STAGING_FIELDS_LEFT_OUT: the type of {string.Join(", ", untyped)} could not be read from table "
                        + $"'{settings.Table}' (is it indexed, and is the field its own rather than an extension's?). "
                        + $"Add them to {stagingName} with `d365fo modify add-field` before building.");
                staging = new { name = stagingName, nameSource = stagingNameSource, path = stagingRes.Path, bytes = stagingRes.Bytes, leftOut = untyped };
            }

            // A public entity (it has a key) that no privilege grants fails the build; Visual
            // Studio's wizard writes these two beside it.
            var privileges = new List<object>();
            if (keys.Count > 0 && !settings.NoPrivileges)
            {
                foreach (var (suffix, access) in new[] { ("View", "view"), ("Maintain", "maintain") })
                {
                    var privilegeName = settings.EntityName + suffix;
                    var privilegePath = hasInstall && !hasOut
                        ? GenerateInstaller.ResolveInstallPath(kind, Folders.SecurityPrivilege, privilegeName, settings.InstallTo!, out _)
                        : GenerateInstaller.CompanionPath(res.Path, Folders.SecurityPrivilege, privilegeName);
                    if (privilegePath is null)
                        return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                            $"Wrote the entity but could not resolve where to put its privilege '{privilegeName}'."));
                    var privilegeLabel = PrivilegeLabel(settings.Label, suffix, defaultsRepo, stagingWarnings);
                    var privilegeRes = GenerateInstaller.Write(gate,
                        XppScaffolder.Privilege(privilegeName, null, null, label: privilegeLabel,
                            dataEntity: settings.EntityName, dataEntityAccess: access),
                        privilegePath, settings.Overwrite);
                    privileges.Add(new { name = privilegeName, access, label = privilegeLabel, path = privilegeRes.Path });
                }
                stagingWarnings.Add($"Wrote privileges {settings.EntityName}View and {settings.EntityName}Maintain; add them to a duty " +
                                    "or role (`d365fo generate duty --privilege …`) so users get the entity.");
            }

            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxDataEntityView",
                name = settings.EntityName,
                table = settings.Table,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                fieldCount = fields.Count,
                fieldsFromTable = autoFromTable,
                keyFields = keys,
                keySource,
                label = settings.Label,
                primaryCompanyContext = companyContext,
                relations = relations.Select(r => new { r.Name, related = r.RelatedDataEntity, constraints = r.Constraints.Count }).ToList(),
                computedFields = computed.Select(c => new { c.Name, c.Method, c.Edt }).ToList(),
                stagingTable = staging,
                privileges,
                model = settings.InstallTo,
            }, stagingWarnings.Count > 0 ? stagingWarnings : null);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }

    /// <summary>
    /// Parse <c>--relation &lt;Name&gt;:&lt;RelatedEntity&gt;:&lt;f&gt;=&lt;rf&gt;[,…][:Cardinality][:RelationshipType]</c>.
    /// </summary>
    /// <remarks>
    /// The enum values are checked here rather than left to the writer: they come from the
    /// contract catalog, and a value outside the enum is XML008 — the whole entity fails to
    /// deserialize, so refusing at parse time with the list of valid values is strictly better
    /// than a rejected write.
    /// </remarks>
    private static bool TryParseRelations(
        string[] raw, out List<EntityRelationSpec> relations, out string? error)
    {
        relations = [];
        error = null;

        foreach (var spec in raw.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            var parts = spec.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length < 3)
            {
                error = $"Invalid --relation '{spec}'. Expected <Name>:<RelatedEntity>:<field>=<relatedField>[,…][:<Cardinality>][:<RelationshipType>].";
                return false;
            }

            var constraints = new List<EntityRelationConstraintSpec>();
            foreach (var pair in parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kv = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                if (kv.Length != 2 || kv[0].Length == 0 || kv[1].Length == 0)
                {
                    error = $"Invalid constraint '{pair}' in --relation '{spec}'. Expected <field>=<relatedField>.";
                    return false;
                }
                constraints.Add(new EntityRelationConstraintSpec(kv[0], kv[1]));
            }
            if (constraints.Count == 0)
            {
                error = $"--relation '{spec}' has no constraints. A relation that joins on nothing is not a relation.";
                return false;
            }

            string? cardinality = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null;
            string? relationshipType = parts.Length > 4 && parts[4].Length > 0 ? parts[4] : null;
            string? relatedCardinality = parts.Length > 5 && parts[5].Length > 0 ? parts[5] : null;

            if (!EnumValueOk("Cardinality", cardinality, out error)) return false;
            if (!EnumValueOk("RelationshipType", relationshipType, out error)) return false;
            if (!EnumValueOk("RelatedTableCardinality", relatedCardinality, out error)) return false;

            relations.Add(new EntityRelationSpec(
                parts[0], parts[1], constraints,
                Cardinality: cardinality,
                RelatedCardinality: relatedCardinality,
                RelationshipType: relationshipType));
        }

        return true;
    }

    private static bool EnumValueOk(string enumName, string? value, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;

        var allowed = D365FO.Core.Metadata.MetadataContracts.EnumValues(enumName);
        if (allowed.Count == 0 || allowed.Contains(value, StringComparer.Ordinal)) return true;

        error = $"'{value}' is not a value of {enumName}. Valid: {string.Join(", ", allowed)}.";
        return false;
    }

    /// <summary>Parse <c>--computed-field &lt;Name&gt;:&lt;method&gt;[:&lt;EDT&gt;]</c>.</summary>
    private static bool TryParseComputedFields(
        string[] raw, out List<EntityComputedFieldSpec> computed, out string? error)
    {
        computed = [];
        error = null;

        foreach (var spec in raw.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            var parts = spec.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                error = $"Invalid --computed-field '{spec}'. Expected <Name>:<staticMethodName>[:<EDT>].";
                return false;
            }
            computed.Add(new EntityComputedFieldSpec(
                parts[0], parts[1], parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null));
        }

        return true;
    }

    private static EntityFieldSpec ParseField(string raw)
    {
        var parts = raw.Split(':', StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 ? parts[0] : "";
        var data = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
        var mandatory = parts.Length > 2 && string.Equals(parts[2], "mandatory", StringComparison.OrdinalIgnoreCase);
        return new EntityFieldSpec(name, data, mandatory);
    }

    /// <summary>
    /// The EntityKey's fields, and where they came from. A public data entity without
    /// one is rejected by the metadata validator outright, so this refuses to guess:
    /// the table's own alternate key is the answer when the index knows it, an
    /// explicitly-mandatory field is the fallback, and otherwise the caller is asked
    /// rather than handed an entity that cannot load.
    /// </summary>
    /// <summary>
    /// The label of the <c>&lt;Entity&gt;&lt;suffix&gt;</c> privilege: the entity label's key plus the
    /// suffix (<c>@File:KeyView</c>), as the model's existing privileges are labelled, when that
    /// label exists. A token that does not resolve fails the build, so it is not written blind.
    /// </summary>
    private static string? PrivilegeLabel(string? entityLabel, string suffix, D365FO.Core.Index.MetadataRepository repo, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(entityLabel) || !entityLabel.StartsWith('@')) return null;
        var colon = entityLabel.IndexOf(':');
        if (colon < 2 || colon == entityLabel.Length - 1) return null;
        var file = entityLabel[1..colon];
        var key = entityLabel[(colon + 1)..] + suffix;
        bool exists;
        try { exists = repo.LabelExists(key, file); } catch { exists = false; }
        if (exists) return $"@{file}:{key}";
        warnings.Add($"PRIVILEGE_LABEL_MISSING: label @{file}:{key} was not found, so the {suffix} privilege has no label. " +
                     $"Create it (`d365fo label create {key} \"<text>\" --label-file {file} --install-to <MODEL>`) and set it with `d365fo modify property privilege <name> Label @{file}:{key}`.");
        return null;
    }

    private static (IReadOnlyList<string> Keys, string Source, int? Failure) ResolveKeys(
        OutputMode.Kind kind, Settings settings, List<EntityFieldSpec> fields)
    {
        if (settings.Keys.Length > 0 || settings.KeyRecId)
        {
            // "--key A,B" was one key field named "A B", and the build failed on it.
            var keys = settings.Keys
                .SelectMany(k => k.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList();
            if (keys.Count == 0) keys.Add("RecId1");
            var names = fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = keys.Where(k => !names.Contains(k)).ToList();
            if (unknown.Count > 0)
                return ([], "option", RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Key field(s) {string.Join(", ", unknown)} are not fields of '{settings.EntityName}'.",
                    $"A key names entity fields. Fields: {string.Join(", ", fields.Select(f => f.Name).Take(40))}.")));
            // The entity's own spelling of each name.
            return (keys.Select(k => fields.First(f => string.Equals(f.Name, k, StringComparison.OrdinalIgnoreCase)).Name).ToList(), "option", null);
        }

        var mapped = fields
            .Select(f => f.DataField ?? f.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The table's alternate key is what a data entity key normally mirrors.
        try
        {
            var repo = RepoFactory.Create();
            var alternate = repo.GetTableIndexes(settings.Table!)
                .Where(i => i.AlternateKey && !string.IsNullOrWhiteSpace(i.FieldsCsv))
                .Select(i => i.FieldsCsv!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .FirstOrDefault(f => f.Length > 0 && f.All(mapped.Contains));

            // The key names entity fields, which can be named apart from the table fields they map.
            if (alternate is not null)
                return (alternate.Select(a => fields.First(f => string.Equals(f.DataField ?? f.Name, a, StringComparison.OrdinalIgnoreCase)).Name).ToList(),
                    "alternate-key-index", null);
        }
        catch (Exception)
        {
            // No index configured — fall through to the field-level fallbacks. The
            // caller still gets an actionable error below if nothing else works.
        }

        var mandatory = fields.Where(f => f.IsMandatory).Select(f => f.DataField ?? f.Name).ToList();
        if (mandatory.Count > 0) return (mandatory, "mandatory-fields", null);

        return ([], "none", RenderHelpers.Render(kind, ToolResult<object>.Fail(
            D365FoErrorCodes.BadInput,
            $"Cannot determine an EntityKey for '{settings.EntityName}'.",
            $"A public data entity is invalid without one. Pass --key <FIELD> (repeatable), mark a field mandatory " +
            $"(--field <NAME>::mandatory), or index '{settings.Table}' so its alternate key can be read.")));
    }
}

/// <summary>Scaffolds <c>AxTableExtension</c> / <c>AxFormExtension</c> / <c>AxEdtExtension</c> / <c>AxEnumExtension</c>. ROADMAP §6.</summary>
public sealed class GenerateExtensionCommand : Command<GenerateExtensionCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Extension kind: Table, Form, Edt, Enum, View, Query, DataEntityView, Map, Menu, SecurityDuty, SecurityRole, MenuItemDisplay, MenuItemAction, MenuItemOutput.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<TARGET>")]
        public string Target { get; init; } = "";

        [CommandOption("--suffix <SUFFIX>")]
        [System.ComponentModel.Description("Extension suffix. Defaults to D365FO_EXTENSION_SUFFIX, then the InstallTo model name, then 'Extension'.")]
        public string? Suffix { get; init; }

        [CommandOption("--field <SPEC>")]
        [System.ComponentModel.Description("Repeatable; Table only: <name>:<edt>[[:mandatory]]. Example: --field QuantityD:Qty:mandatory")]
        public string[] Fields { get; init; } = Array.Empty<string>();

        [CommandOption("--privilege <NAME>")]
        [System.ComponentModel.Description("Repeatable; SecurityDuty/SecurityRole only: privilege reference to add to the base duty/role.")]
        public string[] Privileges { get; init; } = Array.Empty<string>();

        [CommandOption("--duty <NAME>")]
        [System.ComponentModel.Description("Repeatable; SecurityRole only: duty reference to add to the base role.")]
        public string[] Duties { get; init; } = Array.Empty<string>();

        [CommandOption("--set-property <SPEC>")]
        [System.ComponentModel.Description("Repeatable; SecurityDuty/SecurityRole/MenuItem* only: <Member>=<Value>. Overrides a property of the base object (Enabled, Label, Description, ContextString… on a duty or role; Object, Label, HelpText, ConfigurationKey… on a menu item) without overlaying it. A menu item member is checked against the base menu item type.")]
        public string[] PropertyModifications { get; init; } = Array.Empty<string>();

        [CommandOption("--submenu <SPEC>")]
        [System.ComponentModel.Description("Repeatable; Menu only: a NEW submenu the extension adds, [[<parentElement>/]]<name>[[:<label>]]. Items placed under its name nest inside it.")]
        public string[] Submenus { get; init; } = Array.Empty<string>();

        [CommandOption("--item <SPEC>")]
        [System.ComponentModel.Description("Repeatable; Menu only: [[<parent>/]]<menuItem>[[:Display|Action|Output]]. <parent> is a submenu this extension adds or an EXISTING element of the base menu (written as Parent).")]
        public string[] Items { get; init; } = Array.Empty<string>();

        [CommandOption("--tile <SPEC>")]
        [System.ComponentModel.Description("Repeatable; Menu only: [[<parent>/]]<tile>.")]
        public string[] Tiles { get; init; } = Array.Empty<string>();

        [CommandOption("--menu-ref <SPEC>")]
        [System.ComponentModel.Description("Repeatable; Menu only: [[<parent>/]]<menu>.")]
        public string[] MenuRefs { get; init; } = Array.Empty<string>();

        [CommandOption("--in-content-area")]
        [System.ComponentModel.Description("Menu only: stamp DisplayInContentArea=Yes on every added menu item.")]
        public bool InContentArea { get; init; }

        [CommandOption("--position <POS>")]
        [System.ComponentModel.Description("Menu only: where ROOT-LEVEL additions land among the base menu's elements — Begin | End (default) | AfterItem (with --after). Additions under a parent land at the end of that parent.")]
        public string? Position { get; init; }

        [CommandOption("--after <ELEMENT>")]
        [System.ComponentModel.Description("Menu only: the base-menu element the additions follow (implies --position AfterItem).")]
        public string? After { get; init; }
    }

    /// <summary>
    /// Parse <c>--field &lt;name&gt;:&lt;edt&gt;[:mandatory]</c>, the same spelling
    /// <c>generate table --field</c> takes — a field added through an extension is the same
    /// declaration, so it should not need a second syntax to remember.
    /// </summary>
    private static TableFieldSpec ParseField(string raw)
    {
        var parts = raw.Split(':', StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 ? parts[0] : "";
        var edt = parts.Length > 1 ? parts[1] : null;
        var mandatory = parts.Length > 2 && string.Equals(parts[2], "mandatory", StringComparison.OrdinalIgnoreCase);
        return new TableFieldSpec(name, string.IsNullOrEmpty(edt) ? null : edt, null, mandatory);
    }

    /// <summary>Parse <c>--set-property &lt;Member&gt;=&lt;Value&gt;</c> pairs.</summary>
    /// <remarks>
    /// The member is not checked against the base type's contract here: an extension's
    /// PropertyModifications name members of the object being extended, and this command does
    /// not read that object. A misspelled member is caught where it shows — the provider
    /// ignores the modification — which is a weaker guarantee than the rest of the write path
    /// gives and is called out in the command's help rather than papered over.
    /// </remarks>
    private static bool TryParsePropertyModifications(
        string[] raw, out List<XppScaffolder.PropertyModificationSpec> mods, out string? error)
    {
        mods = [];
        error = null;

        foreach (var spec in raw.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var kv = spec.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2 || kv[0].Length == 0)
            {
                error = $"Invalid --set-property '{spec}'. Expected <Member>=<Value>.";
                return false;
            }
            mods.Add(new XppScaffolder.PropertyModificationSpec(kv[0], kv[1]));
        }

        return true;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Kind))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Extension kind required."));
        if (string.IsNullOrWhiteSpace(settings.Target))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Target object required."));
        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));

        if (ExtensionSuffix.Problem(settings.Suffix) is { } suffixProblem)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, suffixProblem));
        var suffix = GenerateSuffix.Resolve(settings.Suffix, settings.InstallTo, "Extension", out var suffixWarning);
        var normalizedKind = settings.Kind.Replace("-", "").Replace("_", "");
        var axFolder = normalizedKind.ToLowerInvariant() switch
        {
            "table" => "AxTableExtension",
            "form" => "AxFormExtension",
            "edt" => "AxEdtExtension",
            "enum" => "AxEnumExtension",
            "view" => "AxViewExtension",
            // A query's extension type is AxQuerySimpleExtension. There is no AxQueryExtension
            // type and no folder of that name on any AOS.
            "query" => "AxQuerySimpleExtension",
            "dataentityview" => "AxDataEntityViewExtension",
            "map" => "AxMapExtension",
            "menu" => "AxMenuExtension",
            "securityduty" => "AxSecurityDutyExtension",
            "securityrole" => "AxSecurityRoleExtension",
            "menuitemdisplay" => "AxMenuItemDisplayExtension",
            "menuitemaction" => "AxMenuItemActionExtension",
            "menuitemoutput" => "AxMenuItemOutputExtension",
            _ => null,
        };
        if (axFolder is null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Unsupported extension kind: {settings.Kind}. Expected Table|Form|Edt|Enum|View|Query|DataEntityView|Map|Menu|SecurityDuty|SecurityRole|MenuItemDisplay|MenuItemAction|MenuItemOutput."));

        // A dotted target already names an extension (AOT object names never contain a dot) —
        // compose against its base so "CustTable.Ext" does not become "CustTable.Ext.Ext".
        var targetBase = settings.Target;
        var targetDot = targetBase.IndexOf('.');
        string? targetRewriteNote = null;
        if (targetDot > 0)
        {
            targetRewriteNote = $"Target \"{settings.Target}\" names an extension, not its base — composed against \"{targetBase[..targetDot]}\" instead.";
            targetBase = targetBase[..targetDot];
        }
        var fullName = $"{targetBase}.{suffix}";
        var outPath = settings.Out;
        if (hasInstall && !hasOut)
        {
            outPath = GenerateInstaller.ResolveInstallPath(kind, axFolder, fullName, settings.InstallTo!, out var fail);
            if (fail.HasValue) return fail.Value;
        }

        if (!TryParsePropertyModifications(settings.PropertyModifications, out var propertyMods, out var pmErr))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, pmErr!));
        var menuItemType = axFolder is { } f && f.StartsWith("AxMenuItem", StringComparison.Ordinal)
            ? f["AxMenuItem".Length..^"Extension".Length]
            : null;
        if (propertyMods.Count > 0 && menuItemType is null
            && axFolder is not ("AxSecurityDutyExtension" or "AxSecurityRoleExtension"))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                $"--set-property applies to SecurityDuty, SecurityRole and menu item extensions only; {axFolder} has no PropertyModifications member, " +
                "so the overrides would be dropped on read."));

        // Menu additions: parsed once, the same spelling `generate menu` takes.
        var hasMenuContent = settings.Submenus.Length + settings.Items.Length + settings.Tiles.Length + settings.MenuRefs.Length > 0
                             || settings.InContentArea || settings.Position is not null || settings.After is not null;
        if (hasMenuContent && axFolder != "AxMenuExtension")
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                $"--submenu/--item/--tile/--menu-ref/--in-content-area/--position/--after apply to Menu extensions only; {axFolder} has no Elements to add to."));
        if (!MenuSpecs.TryParse(settings.Submenus, settings.Items, settings.Tiles, settings.MenuRefs,
                out var menuSubmenus, out var menuEntries, out var menuSpecError))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, menuSpecError!));

        var fieldSpecs = settings.Fields
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(ParseField)
            .ToList();
        if (fieldSpecs.Count > 0 && axFolder != "AxTableExtension")
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                $"--field applies to Table extensions only; {axFolder} has no Fields member, " +
                "so the fields would be dropped on read."));
        if (fieldSpecs.Any(f => string.IsNullOrWhiteSpace(f.Name)))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput, "Every --field needs a name: <name>:<edt>[:mandatory]."));
        if (fieldSpecs.FirstOrDefault(f => string.IsNullOrWhiteSpace(f.Edt)) is { } noEdt)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                $"--field '{noEdt.Name}' has no EDT. Every field on a table extension needs one: <name>:<edt>[:mandatory].",
                "Run `d365fo suggest edt <name>` to find one, or `d365fo generate edt` to create it."));

        XDocument doc;
        var typeResolver = GenerateInstaller.BuildEdtBaseTypeResolver();
        try
        {
            doc = axFolder switch
            {
            "AxMenuExtension" => NavigationScaffolder.MenuExtension(targetBase, suffix, menuSubmenus, menuEntries,
                settings.InContentArea, new MenuExtensionPlacement(settings.Position ?? "End", settings.After)),
            "AxSecurityDutyExtension" => XppScaffolder.SecurityDutyExtension(targetBase, suffix, settings.Privileges, propertyMods),
            "AxSecurityRoleExtension" => XppScaffolder.SecurityRoleExtension(targetBase, suffix, settings.Duties, settings.Privileges, propertyMods),
            _ when menuItemType is not null => XppScaffolder.MenuItemExtension(menuItemType, targetBase, suffix, propertyMods),
            // The scaffolder takes the base kind, not the type name — and the two differ for
            // queries, whose extension is AxQuerySimpleExtension.
            "AxQuerySimpleExtension" => XppScaffolder.Extension("query", targetBase, suffix),
            // The EDT case needs the index-backed base-type resolver to pin the concrete
            // AxEdt*Extension subtype; for a table extension the same resolver picks the
            // concrete AxTableField* subtype per field. The other kinds ignore it.
            _ => XppScaffolder.Extension(axFolder["Ax".Length..^"Extension".Length], targetBase, suffix,
                     typeResolver.Resolve, fieldSpecs, typeResolver.EnumType),
            };
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message));
        }

        // Grounding gate: the target object must exist in the index; fail
        // closed under D365FO_GROUNDING_ENFORCE=true. The EDTs a field names are
        // required too — a hallucinated EDT is the failure this gate exists for —
        // and so are the menu items a menu extension adds. The base menu itself is not
        // a symbol the index carries (menus are not indexed), so it is not required.
        var gate = GenerateInstaller.Gate(settings, targetBase, doc,
            requiredSymbols: (axFolder == "AxMenuExtension" ? Array.Empty<string>() : new[] { targetBase })
                .Concat(fieldSpecs.Select(f => f.Edt!))
                .Concat(MenuSpecs.MenuItemsOf(menuEntries))
                .ToArray());
        if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

        try
        {
            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = axFolder,
                name = fullName,
                target = targetBase,
                targetRewritten = targetRewriteNote,
                suffix,
                fields = fieldSpecs.Count == 0
                    ? null
                    : fieldSpecs.Select(f => new { name = f.Name, edt = f.Edt, mandatory = f.Mandatory }).ToArray(),
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
                grounding = gate.Grounding,
            }, new[] { typeResolver.Warning(), suffixWarning }.OfType<string>().ToArray() is { Length: > 0 } extra ? extra : null);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>The extension suffix of a <c>generate</c> command that takes <c>--suffix</c> and <c>--install-to</c>.</summary>
internal static class GenerateSuffix
{
    /// <summary><c>--suffix</c>, else the setting, else the model name, else <paramref name="noModelFallback"/>.</summary>
    internal static string Resolve(string? suffix, string? installTo, string noModelFallback, out string? warning)
    {
        var model = string.IsNullOrWhiteSpace(installTo) ? null : installTo.Trim();
        D365FO.Core.Index.MetadataRepository? repo = null;
        if (model is not null)
        {
            try { repo = RepoFactory.Create(); } catch { /* the index only adds a hint */ }
        }
        return ExtensionSuffix.Resolve(suffix, model ?? noModelFallback, repo, model, out warning);
    }
}

/// <summary>Scaffolds an event-handler subscriber class. ROADMAP §6.</summary>
public sealed class GenerateEventHandlerCommand : Command<GenerateEventHandlerCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<CLASS_NAME>")]
        public string ClassName { get; init; } = "";

        [CommandOption("--source-kind <KIND>")]
        [System.ComponentModel.Description("Form | FormDataSource | Table | Class.")]
        public string SourceKind { get; init; } = "Form";

        [CommandOption("--source-object <NAME>")]
        public string? SourceObject { get; init; }

        [CommandOption("--event <NAME>")]
        [System.ComponentModel.Description("The event type's member (Form: Initialized, Closing; FormDataSource: Activated, Written; Table: Inserted, Deleting, ValidatedWrite), or the class delegate's name.")]
        public string Event { get; init; } = "OnInitialized";

        [CommandOption("--method <NAME>")]
        public string HandlerMethod { get; init; } = "OnEvent";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.ClassName))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Class name required."));
        if (string.IsNullOrWhiteSpace(settings.SourceObject))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--source-object required."));

        if (XppScaffolder.NormalizeEventSourceKind(settings.SourceKind) is not { } sourceKind)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source-kind '{settings.SourceKind}' is not an event source.", $"Use {string.Join(", ", XppScaffolder.EventSourceKinds)}."));

        // A delegate's handler repeats the delegate's parameters, which only its declaration knows.
        var delegateParameters = sourceKind == "Class"
            ? XppScaffolder.DelegateParameters(GenerateInstaller.TryRepo(), settings.SourceObject!, settings.Event)
            : null;
        var doc = XppScaffolder.EventHandler(settings.ClassName, sourceKind, settings.SourceObject!, settings.Event,
            settings.HandlerMethod, delegateParameters);

        // Grounding gate: the event source object must exist in the index;
        // fail closed under D365FO_GROUNDING_ENFORCE=true.
        var gate = GenerateInstaller.Gate(settings, settings.SourceObject!, doc,
            requiredSymbols: new[] { settings.SourceObject! });
        if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);
        if (sourceKind == "Class" && delegateParameters is null)
            gate.Warnings.Add(XppScaffolder.DelegateSignatureWarning(settings.SourceObject!, settings.Event));

        return GenerateInstaller.Emit(
            kind, gate, settings, "class", Folders.Class, settings.ClassName,
            doc,
            r => new
            {
                kind = "AxClass",
                role = "EventHandler",
                name = settings.ClassName,
                sourceKind,
                sourceObject = settings.SourceObject,
                @event = settings.Event,
                method = settings.HandlerMethod,
                source = r.Source,
                path = r.Path,
                bytes = r.Bytes,
                backup = r.Backup,
                model = settings.InstallTo,
                grounding = gate.Grounding,
            },
            gate.Warnings);
    }
}

/// <summary>Scaffolds a security privilege granting a single entry point. ROADMAP §6.</summary>
public sealed class GeneratePrivilegeCommand : Command<GeneratePrivilegeCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--entry-point <NAME>")]
        public string? EntryPoint { get; init; }

        [CommandOption("--entry-kind <KIND>")]
        [System.ComponentModel.Description("MenuItemDisplay | MenuItemAction | MenuItemOutput | ServiceOperation. ServiceOperation takes the service in --entry-point and needs --entry-method.")]
        public string EntryKind { get; init; } = "MenuItemDisplay";

        [CommandOption("--entry-object <NAME>")]
        [System.ComponentModel.Description("Target object name when different from --entry-point.")]
        public string? EntryObject { get; init; }

        [CommandOption("--entry-method <NAME>")]
        [System.ComponentModel.Description("Operation of the service that a ServiceOperation entry point grants (Method Name in Visual Studio). Required for ServiceOperation, refused for other kinds.")]
        public string? EntryMethod { get; init; }

        [CommandOption("--access <LEVEL>")]
        [System.ComponentModel.Description("NoAccess | Read | Update | Create | Correct | Delete. Defaults to Read. A ServiceOperation also takes Invoke, its default, which grants all six permissions.")]
        public string? Access { get; init; }

        [CommandOption("--label <TEXT>")]
        public string? Label { get; init; }

        [CommandOption("--data-entity <NAME>")]
        [System.ComponentModel.Description("Grant OData/DMF permissions on this data entity (emits <DataEntityPermissions>).")]
        public string? DataEntity { get; init; }

        [CommandOption("--data-entity-access <ACCESS>")]
        [System.ComponentModel.Description("view (Read only, default) | maintain (Correct/Create/Delete/Read/Update) | one level, cumulative (Update = Read, Update) | a list of permissions (Read,Update).")]
        public string DataEntityAccess { get; init; } = "view";

        [CommandOption("--data-entity-method <NAME>")]
        [System.ComponentModel.Description("Repeatable. Entity method (OData action) to grant Invoke on, by its X++ method name. '*' grants every method with SysODataActionAttribute the entity file has. Needs --data-entity.")]
        public string[] DataEntityMethods { get; init; } = Array.Empty<string>();

        [CommandOption("--into-role <PATH>")]
        [System.ComponentModel.Description("Path to an existing AxSecurityRole XML; after scaffolding, merge this privilege's Name into the role's <Privileges>.")]
        public string? IntoRole { get; init; }
    }

    /// <summary>
    /// The OData actions of <paramref name="entity"/>, read from its file as the index locates
    /// it, or null when the index does not know the entity or the file cannot be read.
    /// </summary>
    internal static IReadOnlyList<EntityMethodGrants.ODataAction>? EntityActions(string entity)
    {
        try
        {
            var path = RepoFactory.Create().GetDataEntity(entity)?.Entity.SourcePath;
            return EntityMethodGrants.FromFile(path);
        }
        catch (Exception)
        {
            // No index, or an index that cannot be opened: the actions are unknown, not absent.
            return null;
        }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Privilege name required."));
        if (string.IsNullOrWhiteSpace(settings.EntryPoint) && string.IsNullOrWhiteSpace(settings.DataEntity))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--entry-point or --data-entity required."));
        if (!EntityAccess.TryParse(settings.DataEntityAccess, out var entityPermissions, out var accessError))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--data-entity-access: {accessError}"));
        if (settings.DataEntityMethods.Length > 0 && string.IsNullOrWhiteSpace(settings.DataEntity))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--data-entity-method needs --data-entity: a method grant sits under the grant of its entity.",
                "Add --data-entity <ENTITY>, or add the grant to an existing privilege with `d365fo modify add-entity-method-grant`."));
        if (string.IsNullOrWhiteSpace(settings.EntryPoint) && !string.IsNullOrWhiteSpace(settings.EntryMethod))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--entry-method needs --entry-point: it names an operation of that service.",
                "Add --entry-point <SERVICE> --entry-kind ServiceOperation."));
        var isServiceEntry = !string.IsNullOrWhiteSpace(settings.EntryPoint) && ServiceOperationSecurity.IsServiceOperation(settings.EntryKind);
        var entryObject = settings.EntryObject ?? settings.EntryPoint;
        D365FO.Core.Index.MetadataRepository? repo = null;
        if (isServiceEntry)
        {
            try { repo = RepoFactory.Create(); }
            catch (Exception) { /* no index: the operations of the service are unknown */ }
        }
        if (!string.IsNullOrWhiteSpace(settings.EntryPoint)
            && ServiceOperationSecurity.Validate(settings.EntryKind, entryObject!, settings.EntryMethod, settings.Access, repo) is { } refusal)
            return RenderHelpers.Render(kind, refusal);

        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));
        var outPath = settings.Out;
        if (hasInstall && !hasOut)
        {
            outPath = GenerateInstaller.ResolveInstallPath(kind, Folders.SecurityPrivilege, settings.Name, settings.InstallTo!, out var fail);
            if (fail.HasValue) return fail.Value;
        }

        IReadOnlyList<string> methods = [];
        var methodWarnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.DataEntity))
            (methods, methodWarnings) = EntityMethodGrants.Plan(settings.DataEntity!, settings.DataEntityMethods, EntityActions(settings.DataEntity!));
        if (isServiceEntry)
            methodWarnings = [.. methodWarnings, .. ServiceOperationSecurity.Warnings(entryObject!, settings.EntryMethod!, settings.Access, repo)];
        var access = isServiceEntry ? ServiceOperationSecurity.EffectiveAccess(settings.Access) : settings.Access ?? "Read";

        var doc = XppScaffolder.Privilege(settings.Name, settings.EntryPoint, settings.EntryKind, settings.EntryObject, access, settings.Label,
            settings.DataEntity, settings.DataEntityAccess, methods, settings.EntryMethod);
        try
        {
            // Grounding gate (issue #161): uniform across every generate subcommand.
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            object? intoRole = null;
            if (!string.IsNullOrWhiteSpace(settings.IntoRole))
            {
                if (SecurityRoleMerge.AddReferences(settings.IntoRole!, duties: null, privileges: new[] { settings.Name }, out var mergeResult, out var err))
                {
                    intoRole = mergeResult;
                }
                else
                {
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, err!));
                }
            }
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxSecurityPrivilege",
                name = settings.Name,
                entryPoint = settings.EntryPoint,
                entryKind = isServiceEntry ? ServiceOperationSecurity.EntryPointType : settings.EntryKind,
                entryMethod = settings.EntryMethod,
                access,
                dataEntity = settings.DataEntity,
                dataEntityAccess = settings.DataEntity is null ? null : settings.DataEntityAccess,
                dataEntityPermissions = settings.DataEntity is null ? null : entityPermissions,
                dataEntityMethods = methods,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
                intoRole,
            }, methodWarnings.Count > 0 ? methodWarnings : null);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>Scaffolds a security duty grouping one or more privileges. ROADMAP §6.</summary>
public sealed class GenerateDutyCommand : Command<GenerateDutyCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--privilege <NAME>")]
        [System.ComponentModel.Description("Repeatable. Privileges to aggregate under this duty.")]
        public string[] Privileges { get; init; } = Array.Empty<string>();

        [CommandOption("--label <TEXT>")]
        public string? Label { get; init; }

        [CommandOption("--into-role <PATH>")]
        [System.ComponentModel.Description("Path to an existing AxSecurityRole XML; after scaffolding, merge this duty's Name into the role's <Duties>.")]
        public string? IntoRole { get; init; }

        [CommandOption("--description <TEXT>")]
        [System.ComponentModel.Description("Description shown to administrators in the security-configuration UI.")]
        public string? Description { get; init; }

        [CommandOption("--context-string <TEXT>")]
        [System.ComponentModel.Description("ContextString the role-assignment rules match on.")]
        public string? ContextString { get; init; }

        [CommandOption("--disabled")]
        [System.ComponentModel.Description("Emit Enabled=No — the duty ships switched off.")]
        public bool Disabled { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Duty name required."));
        if (settings.Privileges.Length == 0)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "At least one --privilege required."));
        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));
        var outPath = settings.Out;
        if (hasInstall && !hasOut)
        {
            outPath = GenerateInstaller.ResolveInstallPath(kind, Folders.SecurityDuty, settings.Name, settings.InstallTo!, out var fail);
            if (fail.HasValue) return fail.Value;
        }

        var doc = XppScaffolder.Duty(
            settings.Name, settings.Privileges, settings.Label,
            description: settings.Description,
            enabled: settings.Disabled ? false : null,
            contextString: settings.ContextString);
        try
        {
            // Grounding gate (issue #161): uniform across every generate subcommand.
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            object? intoRole = null;
            if (!string.IsNullOrWhiteSpace(settings.IntoRole))
            {
                if (SecurityRoleMerge.AddReferences(settings.IntoRole!, duties: new[] { settings.Name }, privileges: null, out var mergeResult, out var err))
                {
                    intoRole = mergeResult;
                }
                else
                {
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, err!));
                }
            }
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxSecurityDuty",
                name = settings.Name,
                privilegeCount = settings.Privileges.Length,
                privileges = settings.Privileges,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
                intoRole,
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>
/// Scaffolds a new <c>AxSecurityRole</c> or, with <c>--add-to</c>, appends duty /
/// privilege references to an existing role document. ROADMAP §6.
/// </summary>
public sealed class GenerateRoleCommand : Command<GenerateRoleCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--duty <NAME>")]
        [System.ComponentModel.Description("Repeatable. Duties referenced by this role.")]
        public string[] Duties { get; init; } = Array.Empty<string>();

        [CommandOption("--privilege <NAME>")]
        [System.ComponentModel.Description("Repeatable. Privileges referenced directly by this role.")]
        public string[] Privileges { get; init; } = Array.Empty<string>();

        [CommandOption("--label <TEXT>")]
        public string? Label { get; init; }

        [CommandOption("--description <TEXT>")]
        public string? Description { get; init; }

        [CommandOption("--add-to <PATH>")]
        [System.ComponentModel.Description("Path to an existing AxSecurityRole XML file; duties/privileges are merged in-place instead of creating a new file.")]
        public string? AddTo { get; init; }

        [CommandOption("--sub-role <NAME>")]
        [System.ComponentModel.Description("Repeatable. Roles composed into this one — how the shipped roles are actually built.")]
        public string[] SubRoles { get; init; } = Array.Empty<string>();

        [CommandOption("--context-string <TEXT>")]
        [System.ComponentModel.Description("ContextString the role-assignment rules match on.")]
        public string? ContextString { get; init; }

        [CommandOption("--disabled")]
        [System.ComponentModel.Description("Emit Enabled=No — the role ships switched off.")]
        public bool Disabled { get; init; }

        [CommandOption("--no-delete-from-ui")]
        [System.ComponentModel.Description("Emit CanBeDeletedFromUI=No — administrators cannot remove the role.")]
        public bool NoDeleteFromUI { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        if (!string.IsNullOrWhiteSpace(settings.AddTo))
            return ExecuteAddTo(kind, settings);

        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Role name required."));
        if (settings.Duties.Length == 0 && settings.Privileges.Length == 0 && settings.SubRoles.Length == 0)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                "At least one --duty, --privilege or --sub-role required."));

        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));
        var outPath = settings.Out;
        if (hasInstall && !hasOut)
        {
            outPath = GenerateInstaller.ResolveInstallPath(kind, Folders.SecurityRole, settings.Name, settings.InstallTo!, out var fail);
            if (fail.HasValue) return fail.Value;
        }

        var doc = XppScaffolder.Role(
            settings.Name, settings.Duties, settings.Privileges, settings.Label, settings.Description,
            subRoles: settings.SubRoles,
            contextString: settings.ContextString,
            enabled: settings.Disabled ? false : null,
            canBeDeletedFromUI: settings.NoDeleteFromUI ? false : null);
        try
        {
            // Grounding gate (issue #161): uniform across every generate subcommand.
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxSecurityRole",
                name = settings.Name,
                dutyCount = settings.Duties.Length,
                privilegeCount = settings.Privileges.Length,
                duties = settings.Duties,
                privileges = settings.Privileges,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }

    private static int ExecuteAddTo(OutputMode.Kind kind, Settings settings)
    {
        var path = settings.AddTo!;
        if (!System.IO.File.Exists(path))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Role file not found: {path}"));
        if (settings.Duties.Length == 0 && settings.Privileges.Length == 0)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.BadInput,
                "At least one --duty or --privilege required when using --add-to."));

        try
        {
            var doc = System.Xml.Linq.XDocument.Load(path);
            var changed = XppScaffolder.AddToRole(doc, settings.Duties, settings.Privileges);
            if (!changed)
            {
                return GenerateInstaller.Done(kind, gate: null, settings, new
                {
                    kind = "AxSecurityRole",
                    path,
                    changed = false,
                    note = "All supplied duties / privileges were already referenced.",
                });
            }

            var backup = D365FO.Core.Scaffolding.ScaffoldFileWriter.SaveInPlace(doc, path);

            return GenerateInstaller.Done(kind, gate: null, settings, new
            {
                kind = "AxSecurityRole",
                path,
                changed = true,
                backup,
                addedDuties = settings.Duties,
                addedPrivileges = settings.Privileges,
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>
/// Scaffolds an <c>AxReport</c> + matching <c>SrsReportDataProviderBase</c> AxClass.
/// Mirrors upstream MCP <c>generate_smart_report</c>. ROADMAP §P3.
/// </summary>
public sealed class GenerateReportCommand : Command<GenerateReportCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("AOT report name, e.g. FleetVehicleReport.")]
        public string Name { get; init; } = "";

        [CommandOption("--dp <CLASS>")]
        [System.ComponentModel.Description("Primary data provider class name. Defaults to <Name>DP.")]
        public string? DpClass { get; init; }

        [CommandOption("--tmp <TABLE>")]
        [System.ComponentModel.Description("Temp table class name used by the primary DP. Defaults to <Name>Tmp.")]
        public string? TmpTable { get; init; }

        [CommandOption("--dataset <NAME>")]
        [System.ComponentModel.Description("Primary dataset name inside the report. Defaults to <Name>DS.")]
        public string? DatasetName { get; init; }

        [CommandOption("--caption <TEXT>")]
        public string? Caption { get; init; }

        [CommandOption("--field <FIELD>")]
        [System.ComponentModel.Description("Tablix column field name (repeatable). Generates header + data rows in the tablix.")]
        public string[]? Fields { get; init; }

        [CommandOption("--parameter <SPEC>")]
        [System.ComponentModel.Description("Report parameter (repeatable). Format: Name or Name:Type. Type: String (default), Integer, DateTime, Boolean, Decimal.")]
        public string[]? Parameters { get; init; }

        [CommandOption("--extra-dataset <SPEC>")]
        [System.ComponentModel.Description("Additional dataset (repeatable). Format: DatasetName:DPClassName[[:Field1,Field2]]. Each produces its own table data region; fields default to --field.")]
        public string[]? ExtraDatasets { get; init; }

        [CommandOption("--out-dp <PATH>")]
        [System.ComponentModel.Description("Output path for the primary DP class XML. Defaults to sibling of --out named <DpClass>.xml.")]
        public string? OutDp { get; init; }

        [CommandOption("--out-contract <PATH>")]
        [System.ComponentModel.Description("Output path for the DataContract class XML. Auto-derived when --parameter is used.")]
        public string? OutContract { get; init; }

        [CommandOption("--pre-process")]
        [System.ComponentModel.Description("DP extends SrsReportDataProviderPreProcessTempDB: rows are written to the TempDB table BEFORE SSRS renders — the route for heavy computations. PreProcessTempDB is the base shipped code pairs a TempDB table with.")]
        public bool PreProcess { get; init; }

        [CommandOption("--controller-type <TYPE>")]
        [System.ComponentModel.Description("simple (default, SrsReportRunController) | print-mgmt (SrsPrintMgmtController with the abstract runPrintMgmt() implemented and initPrintMgmtReportRun() placeholders — there is no parmPrintMgmtDocType).")]
        public string? ControllerType { get; init; }

        [CommandOption("--ui-builder")]
        [System.ComponentModel.Description("Also generate <Name>UIBuilder (extends SrsReportDataContractUIBuilder), bound on the contract via SysOperationContractProcessing — for custom dialog lookups and dependent fields. Requires --parameter (the binding lives on the contract).")]
        public bool UiBuilder { get; init; }

        [CommandOption("--no-tmp-table")]
        [System.ComponentModel.Description("Skip the TempDB table each DP fills. The DP references it either way, so the model will not compile without one.")]
        public bool NoTmpTable { get; init; }

        [CommandOption("--no-controller")]
        [System.ComponentModel.Description("Skip the SrsReportRunController class.")]
        public bool NoController { get; init; }

        [CommandOption("--no-menu-item")]
        [System.ComponentModel.Description("Skip the output menu item that opens the report.")]
        public bool NoMenuItem { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Report name required."));

        var hasInstall = !string.IsNullOrWhiteSpace(settings.InstallTo);
        var hasOut     = !string.IsNullOrWhiteSpace(settings.Out);
        if (!hasInstall && !hasOut)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--out or --install-to is required."));

        // --- Parse extra datasets ---
        List<ReportDatasetSpec>? extraDatasets = null;
        if (settings.ExtraDatasets is { Length: > 0 })
        {
            extraDatasets = [];
            foreach (var raw in settings.ExtraDatasets)
            {
                var parts = raw.Split(':', 3);
                if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"--extra-dataset '{raw}' must be in Name:DPClass[[:field,field]] format."));

                // A dataset with no fields is rejected outright ("The dataset X has no
                // fields specified"), and its table data region with it ("Missing Data
                // fields"). Its temp table would be empty too. Falling back to the
                // report's own --field list keeps the dataset, the temp table, the DP
                // getter and the design region describing the same columns.
                var fields = parts.Length > 2 && !string.IsNullOrWhiteSpace(parts[2])
                    ? parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : settings.Fields;

                if (fields is not { Length: > 0 })
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"--extra-dataset '{parts[0]}' has no fields.",
                        "Give them inline (Name:DPClass:Field1,Field2) or pass --field, which extra datasets inherit."));

                extraDatasets.Add(new ReportDatasetSpec(parts[0], parts[1], fields));
            }
        }

        // --- Parse parameters ---
        List<ReportParameterSpec>? paramSpecs = null;
        if (settings.Parameters is { Length: > 0 })
        {
            paramSpecs = settings.Parameters.Select(p =>
            {
                var parts = p.Split(':', 2);
                return new ReportParameterSpec(parts[0], parts.Length > 1 ? parts[1] : "String");
            }).ToList();
        }

        var controllerType = (settings.ControllerType ?? "simple").Trim().ToLowerInvariant();
        if (controllerType is not ("simple" or "print-mgmt" or "printmgmt"))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Unknown --controller-type '{settings.ControllerType}'. Expected simple | print-mgmt."));
        var printMgmt = controllerType is "print-mgmt" or "printmgmt";
        if (printMgmt && settings.NoController)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--controller-type print-mgmt and --no-controller contradict each other."));
        if (settings.UiBuilder && (settings.Parameters is not { Length: > 0 }))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--ui-builder requires --parameter: the builder is bound on the DataContract via " +
                "SysOperationContractProcessing, and without parameters no contract is generated.",
                "Add at least one --parameter, or drop --ui-builder."));

        var spec = new ReportSpec(
            settings.Name,
            settings.DpClass,
            settings.TmpTable,
            settings.DatasetName,
            settings.Caption,
            extraDatasets is { Count: > 0 }
                ? [new ReportDatasetSpec(
                    string.IsNullOrWhiteSpace(settings.DatasetName) ? settings.Name + "DS" : settings.DatasetName,
                    string.IsNullOrWhiteSpace(settings.DpClass)     ? settings.Name + "DP" : settings.DpClass,
                    settings.Fields), .. extraDatasets]
                : null,
            settings.Fields,
            paramSpecs)
        {
            PreProcess = settings.PreProcess,
            PrintMgmtController = printMgmt,
            UiBuilder = settings.UiBuilder,
        };

        var hasContract = spec.Parameters is { Count: > 0 };

        // --- Resolve output paths ---
        string? reportPath, dpPath, contractPath;
        if (hasInstall && !hasOut)
        {
            reportPath = GenerateInstaller.ResolveInstallPath(kind, Folders.Report, settings.Name, settings.InstallTo!, out var f1);
            if (f1.HasValue) return f1.Value;

            if (!string.IsNullOrWhiteSpace(settings.OutDp))
            {
                dpPath = settings.OutDp;
            }
            else
            {
                dpPath = GenerateInstaller.ResolveInstallPath(kind, Folders.Class, spec.EffectiveDpClass, settings.InstallTo!, out var f2);
                if (f2.HasValue) return f2.Value;
            }

            if (hasContract)
            {
                if (!string.IsNullOrWhiteSpace(settings.OutContract))
                {
                    contractPath = settings.OutContract;
                }
                else
                {
                    contractPath = GenerateInstaller.ResolveInstallPath(kind, Folders.Class, spec.ContractClass, settings.InstallTo!, out var f3);
                    if (f3.HasValue) return f3.Value;
                }
            }
            else contractPath = null;
        }
        else
        {
            reportPath   = settings.Out!;
            dpPath       = settings.OutDp ?? GenerateInstaller.CompanionPath(settings.Out!, Folders.Class, spec.EffectiveDpClass);
            contractPath = hasContract
                ? (settings.OutContract ?? GenerateInstaller.CompanionPath(settings.Out!, Folders.Class, spec.ContractClass))
                : null;
        }

        var dpDoc = XppScaffolder.ReportDp(spec);

        // Grounding gate (issue #161) — the DP class carries the report's X++.
        var gate = GenerateInstaller.Gate(settings, spec.Name, dpDoc);
        if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

        try
        {
            var reportResult   = GenerateInstaller.Write(gate, XppScaffolder.Report(spec), reportPath!, settings.Overwrite);
            var dpResult       = GenerateInstaller.Write(gate, dpDoc,                      dpPath!,     settings.Overwrite);

            ScaffoldFileWriter.WriteResult? contractResult = null;
            if (hasContract && contractPath is not null)
            {
                var contractDoc = XppScaffolder.ReportContract(spec);
                if (contractDoc is not null)
                    contractResult = GenerateInstaller.Write(gate, contractDoc, contractPath, settings.Overwrite);
            }

            // The rest of the stack. A report is not one object: the DP declares and selects
            // from a TempDB table, and something has to open the report — previously neither
            // was generated, so the very first build failed on a table that did not exist.
            string SiblingOf(string basePath, string objectName, string axFolder)
                => hasInstall && !hasOut
                    ? GenerateInstaller.ResolveInstallPath(kind, axFolder, objectName, settings.InstallTo!, out _)!
                    : GenerateInstaller.CompanionPath(basePath, axFolder, objectName);

            var tmpTables = new List<object>();
            if (!settings.NoTmpTable)
            {
                foreach (var ds in spec.EffectiveDatasets)
                {
                    var tmpName = ds.DpClass + "Tmp";
                    var written = GenerateInstaller.Write(gate,
                        XppScaffolder.ReportTmpTable(ds), SiblingOf(dpPath!, tmpName, Folders.Table), settings.Overwrite);
                    tmpTables.Add(new { name = tmpName, path = written.Path, bytes = written.Bytes });
                }
            }

            ScaffoldFileWriter.WriteResult? controllerResult = null;
            if (!settings.NoController)
            {
                controllerResult = GenerateInstaller.Write(gate,
                    XppScaffolder.ReportController(spec),
                    SiblingOf(dpPath!, spec.EffectiveController, Folders.Class),
                    settings.Overwrite);
            }

            ScaffoldFileWriter.WriteResult? uiBuilderResult = null;
            if (spec.UiBuilder && XppScaffolder.ReportUiBuilder(spec) is { } uiBuilderDoc)
            {
                uiBuilderResult = GenerateInstaller.Write(gate,
                    uiBuilderDoc,
                    SiblingOf(dpPath!, spec.UiBuilderClass, Folders.Class),
                    settings.Overwrite);
            }

            ScaffoldFileWriter.WriteResult? menuItemResult = null;
            if (!settings.NoMenuItem)
            {
                // The menu item opens the controller when there is one, and the report directly
                // otherwise — pointing at a class that was not generated would be a dangling ref.
                var target = settings.NoController ? spec.Name : spec.EffectiveController;
                var targetType = settings.NoController ? MenuItemObjectType.Report : MenuItemObjectType.Class;

                menuItemResult = GenerateInstaller.Write(gate,
                    MenuItemScaffolder.MenuItem(
                        MenuItemKind.Output, spec.EffectiveMenuItem, target, targetType, spec.Caption),
                    SiblingOf(reportPath!, spec.EffectiveMenuItem, Folders.MenuItemOutput),
                    settings.Overwrite);
            }

            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind        = "AxReport",
                name        = spec.Name,
                dpClass     = spec.EffectiveDpClass,
                dpBase      = spec.PreProcess ? "SrsReportDataProviderPreProcessTempDB" : "SrsReportDataProviderBase",
                controllerType = settings.NoController ? null : (spec.PrintMgmtController ? "print-mgmt" : "simple"),
                contractClass = spec.ContractClass,
                datasets    = spec.EffectiveDatasets.Select(ds => new { ds.Name, ds.DpClass }).ToList(),
                parameters  = spec.Parameters?.Select(p => new { p.Name, p.DataType }).ToList(),
                report      = new { path = reportResult.Path,   bytes = reportResult.Bytes,   backup = reportResult.BackupPath },
                dp          = new { path = dpResult.Path,       bytes = dpResult.Bytes,       backup = dpResult.BackupPath },
                tmpTables,
                controller  = controllerResult is null ? null : new { name = spec.EffectiveController, path = controllerResult.Path, bytes = controllerResult.Bytes },
                uiBuilder   = uiBuilderResult is null ? null : new { name = spec.UiBuilderClass, path = uiBuilderResult.Path, bytes = uiBuilderResult.Bytes },
                menuItem    = menuItemResult is null ? null : new { name = spec.EffectiveMenuItem, path = menuItemResult.Path, bytes = menuItemResult.Bytes },
                contract    = contractResult is null ? null : new { path = contractResult.Path, bytes = contractResult.Bytes, backup = contractResult.BackupPath },
                model       = settings.InstallTo,
                grounding   = gate.Grounding,
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>
/// Idempotent &quot;add duty / privilege reference into an existing role&quot; merge,
/// used by <c>generate role --add-to</c> and by the <c>--into-role</c> flag on
/// <c>generate duty</c> / <c>generate privilege</c>. Loads the role XML,
/// merges via <see cref="XppScaffolder.AddToRole"/>, and writes atomically
/// with a <c>.bak</c> sibling.
/// </summary>
internal static class SecurityRoleMerge
{
    public static bool AddReferences(string path, string[]? duties, string[]? privileges, out object result, out string? error)
    {
        result = null!;
        if (!System.IO.File.Exists(path))
        {
            error = $"Role file not found: {path}";
            return false;
        }
        System.Xml.Linq.XDocument doc;
        try { doc = System.Xml.Linq.XDocument.Load(path); }
        catch (Exception ex) { error = $"Failed to parse role XML: {ex.Message}"; return false; }

        bool changed;
        try { changed = D365FO.Core.Scaffolding.XppScaffolder.AddToRole(doc, duties, privileges); }
        catch (InvalidOperationException ex) { error = ex.Message; return false; }

        if (!changed)
        {
            result = new { path, changed = false, note = "All supplied duties / privileges were already referenced." };
            error = null;
            return true;
        }

        try
        {
            var backup = D365FO.Core.Scaffolding.ScaffoldFileWriter.SaveInPlace(doc, path);
            result = new
            {
                path,
                changed = true,
                backup,
                addedDuties = duties ?? Array.Empty<string>(),
                addedPrivileges = privileges ?? Array.Empty<string>(),
            };
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
