using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Generate;

/// <summary>
/// Shared plumbing for the two table-augmentation commands (<c>table-relation</c> /
/// <c>find-methods</c>): resolve the table from the index, and merge into an existing AxTable
/// XML through the SAME gated writer every generate command uses — so the grounding gate and
/// <c>--verify</c> apply here too, and the write is atomic with a backup sibling.
/// </summary>
internal static class TableAugment
{
    public static (TableDetails? Table, int? Failure) ResolveTable(OutputMode.Kind kind, string name, out MetadataRepository repo)
    {
        repo = null!;
        try { repo = RepoFactory.Create(); }
        catch (Exception ex)
        {
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail("NO_INDEX",
                $"This command requires the SQLite index: {ex.Message}",
                "Run `d365fo index build` then `d365fo index extract` first.")));
        }

        var details = repo.GetTableDetails(name);
        if (details is null)
        {
            var hint = NameSuggester.HintFor(repo, NameSuggester.Kind.Table, name)
                       ?? "Run 'd365fo index build' after extracting metadata.";
            return (null, RenderHelpers.Render(kind,
                ToolResult<object>.Fail(D365FoErrorCodes.TableNotFound, $"Table '{name}' not found in index.", hint)));
        }
        return (details, null);
    }

    /// <summary>
    /// These commands augment an EXISTING table, so the shared scaffold-output options do not
    /// apply — refusing them beats accepting-and-quietly-dropping them.
    /// </summary>
    public static int? RejectScaffoldOutputOptions(OutputMode.Kind kind, GenerateSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Out) || !string.IsNullOrWhiteSpace(settings.InstallTo))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "This command augments an EXISTING table — pass --apply-to <path-to-AxTable-xml> " +
                "(or nothing, to print the fragments), not --out/--install-to."));
        }
        return null;
    }

    /// <summary>Load an existing AxTable XML, mutate it, and write through the gated writer.</summary>
    public static (object? Applied, int? Failure) Apply(
        OutputMode.Kind kind,
        GroundingGate.GateResult gate,
        string path,
        Func<System.Xml.Linq.XDocument, IReadOnlyList<string>> mutate)
    {
        if (!File.Exists(path))
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.WriteFailed, $"Table file not found: {path}")));

        System.Xml.Linq.XDocument doc;
        try { doc = System.Xml.Linq.XDocument.Load(path); }
        catch (Exception ex)
        {
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail(
                D365FoErrorCodes.WriteFailed, $"Failed to parse table XML: {ex.Message}")));
        }

        IReadOnlyList<string> added;
        var changed = false;
        doc.Changed += (_, _) => changed = true;
        try { added = mutate(doc); }
        catch (InvalidOperationException ex)
        {
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message)));
        }

        if (!changed)
        {
            return (new
            {
                path,
                added,
                note = "Everything derived already exists on the table — nothing written.",
            }, null);
        }

        try
        {
            var res = GenerateInstaller.Write(gate, doc, path, overwrite: true);

            // The write path parks the previous file as <Table>.xml.bak beside it, which inside a
            // model folder ends up in source control. The journal already holds the pre-image,
            // so `d365fo undo` is the way back and the sibling is not kept.
            var backupRemoved = false;
            if (res.BackupPath is { } bak && File.Exists(bak))
            {
                try { File.Delete(bak); backupRemoved = true; }
                catch { /* a leftover .bak is harmless; the write itself succeeded */ }
            }

            return (new
            {
                path = res.Path,
                added,
                backup = backupRemoved ? null : res.BackupPath,
                undo = "The previous file is journaled: `d365fo undo` restores it.",
            }, null);
        }
        catch (Exception ex)
        {
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message)));
        }
    }
}

/// <summary>
/// <c>generate table-relation</c> — port of the upstream TRUDUtils "Create Table Relation":
/// for a field whose EDT carries an implicit reference to another table, generate the
/// explicit <c>&lt;AxTableRelation&gt;</c> D365FO now requires (EDT relations must be
/// migrated to table relations — <c>BPErrorEDTNotMigrated</c>). The reference table comes
/// from the indexed EDT metadata, so this works with no bridge and no VM.
/// </summary>
public sealed class GenerateTableRelationCommand : Command<GenerateTableRelationCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table whose fields to derive relations for (e.g. MyOrderLine).")]
        public string Table { get; init; } = "";

        [CommandOption("--field <NAME>")]
        [System.ComponentModel.Description("Specific field(s) to derive relations for (repeatable). Omit to scan every EDT-referencing field.")]
        public string[]? Fields { get; init; }

        [CommandOption("--apply-to <PATH>")]
        [System.ComponentModel.Description("Add the relations to this existing AxTable XML. Only the new lines are written: the rest of the file keeps its layout. The previous file is journaled for `d365fo undo`. A field that already has a relation to the same table is not related again. Omit to print the relations only.")]
        public string? ApplyTo { get; init; }

        [CommandOption("--migrate")]
        [System.ComponentModel.Description("With --apply-to: also mark a field's existing relation as a migrated EDT relation (EDTRelation=Yes, and the field's EDT as SourceEDT), which is what BPErrorEDTNotMigrated asks for. Without it, such relations are only reported.")]
        public bool Migrate { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Table))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Table name required."));
        if (TableAugment.RejectScaffoldOutputOptions(kind, settings) is int rejected) return rejected;
        if (settings.Migrate && string.IsNullOrWhiteSpace(settings.ApplyTo))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--migrate changes the table file, so it needs --apply-to <path-to-AxTable-xml>."));

        var (table, failure) = TableAugment.ResolveTable(kind, settings.Table, out var repo);
        if (failure.HasValue) return failure.Value;

        // The relations the table has now, with their fields: from the file being changed, else
        // from the table's own file. The index holds relation names only.
        var file = !string.IsNullOrWhiteSpace(settings.ApplyTo) ? settings.ApplyTo! : table!.Table.SourcePath;
        string? text = null;
        IReadOnlyList<ExistingRelation>? current = null;
        IReadOnlySet<string>? ignored = null;
        if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
        {
            try
            {
                text = File.ReadAllText(file);
                current = RelationTextSplicer.Read(text);
                ignored = RelationTextSplicer.FieldsIgnoringEdtRelation(text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                if (!string.IsNullOrWhiteSpace(settings.ApplyTo))
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                        $"Could not read the table file {file}: {ex.Message}"));
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.ApplyTo))
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Table file not found: {file}"));
        }

        var relations = TableAugmentScaffolder.DeriveRelations(
            table!, repo.GetEdt, settings.Fields, out var skipped, out var existing,
            name => repo.GetTableDetails(name), current, ignored);
        var marked = (current ?? []).Where(r => r.EdtRelation).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var alreadyMigrated = existing.Where(r => marked.Contains(r.RelationName)).ToList();
        var notMigrated = existing.Where(r => !marked.Contains(r.RelationName)).ToList();

        if (relations.Count == 0 && existing.Count == 0)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("NO_RELATIONS",
                $"No EDT-backed table relations found for '{settings.Table}'." +
                (skipped.Count > 0 ? " " + string.Join("; ", skipped) : ""),
                "Only a field whose EDT, or an EDT it extends, references a table has an EDT relation. " +
                "Use `d365fo get edt <Name>` to check an EDT's ReferenceTable."));
        }

        var warnings = new List<string>();
        foreach (var rel in relations.Where(r => repo.GetTableDetails(r.RelatedTable) is null))
            warnings.Add($"{rel.Field}: related table '{rel.RelatedTable}' is not in the index, so the related field '{rel.RelatedField}' could not be checked.");
        warnings.AddRange(skipped);
        if (notMigrated.Count > 0 && !settings.Migrate)
            warnings.Add($"{notMigrated.Count} field(s) already have a relation that is not marked as a migrated EDT relation "
                + $"({string.Join(", ", notMigrated.Select(r => $"{r.Field} → {r.RelationName}"))}), so BPErrorEDTNotMigrated stays. "
                + "Re-run with --apply-to <path> --migrate to mark them, or set IgnoreEDTRelation=Yes on a field that needs no relation "
                + $"(`d365fo modify field-property {table!.Table.Name} <Field> IgnoreEDTRelation --value Yes`).");

        // The relations are claims about OTHER tables — that is exactly what the gate proves.
        var gate = GenerateInstaller.Gate(settings, table!.Table.Name, doc: null,
            requiredSymbols: relations.Concat(existing).Select(r => r.RelatedTable).Distinct(StringComparer.OrdinalIgnoreCase));
        if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);
        warnings.AddRange(gate.Warnings);

        object? applied = null;
        if (!string.IsNullOrWhiteSpace(settings.ApplyTo))
        {
            List<string> migrated = [];
            string updated;
            try
            {
                updated = RelationTextSplicer.Add(text!, relations);
                if (settings.Migrate) updated = RelationTextSplicer.Migrate(updated, notMigrated, out migrated);
                System.Xml.Linq.XDocument.Parse(updated);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Xml.XmlException)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                    $"Could not add the relations to {settings.ApplyTo}: {ex.Message}. Nothing was written."));
            }

            if (updated == text)
            {
                applied = new { path = settings.ApplyTo, added = Array.Empty<string>(), note = "Every relation already exists on the table: nothing written." };
            }
            else
            {
                try
                {
                    var hadBom = File.ReadAllBytes(settings.ApplyTo!) is [0xEF, 0xBB, 0xBF, ..];
                    var res = GenerateInstaller.Write(gate, (hadBom ? "\uFEFF" : "") + updated, settings.ApplyTo!, overwrite: true);
                    applied = new
                    {
                        path = res.Path,
                        added = relations.Select(r => r.RelationName).ToList(),
                        migrated,
                        undo = "The previous file is journaled: `d365fo undo` restores it.",
                    };
                }
                catch (Exception ex)
                {
                    return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
                }
            }
        }

        return GenerateInstaller.Done(kind, gate, settings, new
        {
            kind = "AxTableRelation",
            table = table.Table.Name,
            count = relations.Count,
            relations = relations.Select(r => new
            {
                name = r.RelationName,
                field = r.Field,
                sourceEdt = r.Edt,
                relatedTable = r.RelatedTable,
                relatedField = r.RelatedField,
                index = r.Index,
                constraint = $"{r.Field} == {r.RelatedTable}.{r.RelatedField}",
                xml = TableAugmentScaffolder.RelationElement(r).ToString(),
            }),
            alreadyMigrated = alreadyMigrated.Count > 0 ? alreadyMigrated.Select(r => $"{r.Field} → {r.RelationName}") : null,
            notMigrated = notMigrated.Count > 0 ? notMigrated.Select(r => $"{r.Field} → {r.RelationName}") : null,
            applied,
            hint = applied is not null ? null
                : relations.Count > 0 ? "Re-run with --apply-to <path-to-AxTable-xml> to add these to the table."
                : notMigrated.Count > 0 ? "Re-run with --apply-to <path-to-AxTable-xml> --migrate to mark the relations in notMigrated."
                : null,
        }, warnings);
    }
}

/// <summary>
/// <c>generate find-methods</c> — port of the upstream TRUDUtils "Create Find Method":
/// the standard static <c>find()</c>/<c>exists()</c>/<c>findRecId()</c> for a table, keyed
/// on its alternate-key (or first unique) index, following Microsoft's shipped convention
/// (selectForUpdate guard, firstonly, key null-guard).
/// </summary>
public sealed class GenerateFindMethodsCommand : Command<GenerateFindMethodsCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [System.ComponentModel.Description("Table to generate find methods for (e.g. CustTable).")]
        public string Table { get; init; } = "";

        [CommandOption("--key <FIELD>")]
        [System.ComponentModel.Description("Explicit key field(s) for find()/exists(), in order (repeatable). Overrides index detection.")]
        public string[]? Keys { get; init; }

        [CommandOption("--no-exists")]
        [System.ComponentModel.Description("Skip the existence check (exist()).")]
        public bool NoExists { get; init; }

        [CommandOption("--exist-name <NAME>")]
        [System.ComponentModel.Description("Name of the existence check: exist (default, the standard application's CustTable::exist) or exists.")]
        public string? ExistName { get; init; }

        [CommandOption("--var <NAME>")]
        [System.ComponentModel.Description("Local buffer variable name. Default: the table name in camelCase, a leading prefix lowered as a whole (XYZPilotTable → xyzPilotTable).")]
        public string? Var { get; init; }

        [CommandOption("--no-find-recid")]
        [System.ComponentModel.Description("Skip findRecId().")]
        public bool NoFindRecId { get; init; }

        [CommandOption("--apply-to <PATH>")]
        [System.ComponentModel.Description("Merge the methods into this existing AxTable XML's <SourceCode> (atomic write; the previous file is journaled for `d365fo undo`, no .bak is left beside it; a method the table already declares is skipped, never overwritten). Omit to print the X++ only.")]
        public string? ApplyTo { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Table))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Table name required."));
        if (TableAugment.RejectScaffoldOutputOptions(kind, settings) is int rejected) return rejected;
        if (TableAugmentScaffolder.ValidateFindMethodNames(settings.ExistName, settings.Var) is { } badName)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, badName));

        var (table, failure) = TableAugment.ResolveTable(kind, settings.Table, out _);
        if (failure.HasValue) return failure.Value;

        var tableName = table!.Table.Name; // canonical AOT spelling, not the caller's casing
        var keys = TableAugmentScaffolder.ResolveKeyFields(table, settings.Keys);

        var warnings = new List<string>();
        if (keys.Count == 0)
        {
            warnings.Add(
                "No unique key could be determined (no alternate-key or unique index in the index data), so only " +
                "findRecId() is generated — RecId always exists. Pass --key <Field> to get key-based find()/exist().");
        }

        var methods = TableAugmentScaffolder.BuildFindMethods(
            tableName, keys, includeExists: !settings.NoExists, includeFindRecId: !settings.NoFindRecId,
            existName: settings.ExistName, bufferName: settings.Var);

        if (methods.Count == 0)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Nothing to generate: no unique key and findRecId() was skipped too."));

        var clash = methods.Where(m => table.Methods.Any(
            existing => string.Equals(existing.Name, m.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(m => m.Name).ToList();
        if (clash.Count > 0)
            warnings.Add($"The table already declares: {string.Join(", ", clash)} — those are skipped on --apply-to; compare before replacing by hand.");

        // The key fields' types are claims about EDTs — the gate proves them.
        var gate = GenerateInstaller.Gate(settings, tableName, doc: null,
            requiredSymbols: keys.Select(k => k.Type)
                .Where(t => t.Length > 0 && char.IsUpper(t[0]))
                .Distinct(StringComparer.OrdinalIgnoreCase));
        if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);
        warnings.AddRange(gate.Warnings);

        object? applied = null;
        if (!string.IsNullOrWhiteSpace(settings.ApplyTo))
        {
            (applied, var applyFailure) = TableAugment.Apply(kind, gate, settings.ApplyTo!,
                doc => TableAugmentScaffolder.MergeMethods(doc, tableName, methods));
            if (applyFailure.HasValue) return applyFailure.Value;
        }

        return GenerateInstaller.Done(kind, gate, settings, new
        {
            kind = "AxTableMethods",
            table = tableName,
            keyFields = keys.Select(k => new { field = k.Field, type = k.Type }),
            methods = methods.Select(m => new { name = m.Name, source = m.Source }),
            applied,
            hint = applied is null
                ? "Re-run with --apply-to <path-to-AxTable-xml> to merge these into the table's <SourceCode>."
                : null,
        }, warnings);
    }
}
