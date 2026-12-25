using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// The lint categories and the query behind each, shared by <c>d365fo lint</c> and the MCP
/// <c>lint</c> tool. The MCP tool used to keep its own switch with three of the categories, so the
/// other thirteen answered an empty section there, the same as a clean result.
/// </summary>
public static class LintRules
{
    /// <summary>Every category, in the order a full run reports them.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "table-no-index", "ext-named-not-attributed", "string-without-edt",
        "today-usage", "do-insert-update", "doc-comment-missing",
        "nested-select", "insert-in-loop", "tts-try-catch", "empty-table-method",
        "batch-no-cango", "force-literals", "public-instance-field",
        "cache-lookup-mismatch", "missing-delete-action", "no-alternate-key",
        "interface-method-no-body", AotFileLint.TableNoDeclaration,
        AotFileLint.EntityNoDeclaration, AotFileLint.EntityNoQueryDeclaration, AotFileLint.EntityRelationNotWritten,
        AotFileLint.StagingIndexShape, AotFileLint.EntityActionNotGranted, AotFileLint.JObjectAddAnytype, AotFileLint.SuppressUnknownLabel,
        AotFileLint.OperationalDomainProperty, AotFileLint.SubscriberAccessLevelProperty,
        AotFileLint.LabelIsText,
    ];

    /// <summary>The categories that read the AOT files of the models rather than the index.</summary>
    private static readonly HashSet<string> FileBased =
    [
        "interface-method-no-body", AotFileLint.TableNoDeclaration,
        AotFileLint.EntityNoDeclaration, AotFileLint.EntityNoQueryDeclaration, AotFileLint.EntityRelationNotWritten,
        AotFileLint.StagingIndexShape, AotFileLint.EntityActionNotGranted, AotFileLint.JObjectAddAnytype, AotFileLint.SuppressUnknownLabel,
        AotFileLint.OperationalDomainProperty, AotFileLint.SubscriberAccessLevelProperty,
        AotFileLint.LabelIsText,
    ];

    /// <summary>
    /// The requested categories, lower-cased and each once, or every category when none is named.
    /// The rules of <paramref name="packs"/> count as categories, after the built-in ones.
    /// Unknown names come back in <paramref name="unknown"/> so the caller can refuse them.
    /// </summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<string>? requested, out IReadOnlyList<string> unknown,
        LintRulePackSet? packs = null)
    {
        var known = Known(packs);
        var names = (requested ?? [])
            .SelectMany(r => r.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(r => r.ToLowerInvariant())
            .Distinct()
            .ToList();
        unknown = names.Where(n => !known.Contains(n)).ToList();
        return names.Count == 0 ? known : names;
    }

    /// <summary>The refusal for <paramref name="unknown"/> categories.</summary>
    public static ToolResult<object> Unknown(IReadOnlyList<string> unknown, LintRulePackSet? packs = null)
        => ToolResult<object>.Fail("BAD_INPUT",
            $"Unknown lint category '{string.Join("', '", unknown)}'.",
            $"Use any of: {string.Join(", ", Known(packs))}.");

    private static IReadOnlyList<string> Known(LintRulePackSet? packs)
        => packs is null || packs.Rules.Count == 0 ? All : [.. All, .. packs.Rules.Select(r => r.Id)];

    /// <summary>
    /// Every rule a run can use, built-in first, each with where it comes from (<c>built-in</c>
    /// or the pack file), its severity and what it checks.
    /// </summary>
    public static IReadOnlyList<object> Catalog(LintRulePackSet? packs)
        => All.Select(id => (object)new
            {
                id,
                origin = "built-in",
                severity = Level(id, packs),
                // A pack that changed the severity is named, with the built-in one it replaced.
                severitySetIn = packs?.OverrideOf(id)?.Pack,
                defaultSeverity = packs?.OverrideOf(id) is null ? null : Meta[id].Level,
                description = Meta[id].Help,
            })
            .Concat((packs?.Rules ?? []).Select(r => (object)new
            {
                id = r.Id,
                origin = r.Pack,
                severity = r.Severity,
                description = r.Message,
                fix = r.Fix,
                shape = r.Element is not null ? "element" : "source",
            }))
            .ToList();

    /// <summary>
    /// The severity of <paramref name="category"/> in this run: what a pack sets for a built-in
    /// category, else its built-in level, else the pack rule's own severity.
    /// </summary>
    public static string Level(string category, LintRulePackSet? packs)
        => packs?.OverrideOf(category)?.Severity
            ?? (Meta.TryGetValue(category, out var meta) ? meta.Level : packs?.Find(category)?.Severity ?? "warning");

    /// <summary>The SARIF level, rule name and help text of each built-in category.</summary>
    public static readonly IReadOnlyDictionary<string, (string Level, string Name, string Help)> Meta =
        new Dictionary<string, (string Level, string Name, string Help)>
    {
        ["table-no-index"] = ("warning", "TableWithoutIndex",
            "Tables the database holds should have at least one cluster/alternate index for predictable query plans. InMemory tables are not reported."),
        ["ext-named-not-attributed"] = ("error", "ExtensionClassMissingAttribute",
            "Classes named '*_Extension' must carry [ExtensionOf(...)] or CoC / event-handler attributes."),
        ["string-without-edt"] = ("warning", "StringFieldWithoutEdt",
            "String fields should use an Extended Data Type so they inherit length/label/help centrally."),
        ["today-usage"] = ("warning", "BPUpgradeCodeToday",
            "today() ignores the user time-zone. Use DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone())."),
        ["do-insert-update"] = ("error", "DoInsertOrUpdateBypass",
            "doInsert()/doUpdate()/doDelete() bypass overridden table methods and framework validation. Reserved for data-fix/migration scripts."),
        ["doc-comment-missing"] = ("note", "BPXmlDocNoDocumentationComments",
            "Public/protected methods should carry a meaningful /// <summary> XML doc comment."),
        ["nested-select"] = ("warning", "NestedSelectStatement",
            "A 'while select' inside the body of another loop runs one query per outer row. Replace it with a join or a set-based operation."),
        ["insert-in-loop"] = ("warning", "InsertInLoop",
            "A record insert() inside a loop body costs one database round-trip per row. Use RecordInsertList/set-based operations instead."),
        ["tts-try-catch"] = ("error", "TryCatchInsideTts",
            "Inside ttsbegin/ttscommit a catch runs only for an explicit Exception::UpdateConflict or Exception::DuplicateKeyException. Any other catch there never gets control: put the try around the transaction."),
        ["empty-table-method"] = ("note", "EmptyTableMethodOverride",
            "Table method override has an empty body. Either implement the override or remove it to avoid confusion. Delegates, whose body is always empty, and static methods are not reported."),
        ["batch-no-cango"] = ("warning", "RunBaseBatchMissingCanGoBatch",
            "The class extends RunBaseBatch but its canGoBatch() override returns false, so it cannot be scheduled in batch. RunBaseBatch.canGoBatch() already returns true: remove the override, or extend RunBase if the job is never meant for batch."),
        ["force-literals"] = ("warning", "ForceLiteralsUsage",
            "forceLiterals bypasses query parameter safety and can cause SQL injection risks. Use forcePlaceholders instead."),
        ["public-instance-field"] = ("note", "PublicInstanceField",
            "Public instance fields violate encapsulation. Use private/protected fields with accessor methods."),
        ["cache-lookup-mismatch"] = ("note", "CacheLookupSet",
            "CacheLookup does not fit the table's TableGroup (EntireTable on a table that is written often). Use Found, or NotInTTS for transaction tables."),
        ["missing-delete-action"] = ("warning", "MissingDeleteAction",
            "Nothing guards this relation on delete, so deleting the parent may leave orphaned child records. Set OnDelete on the relation, or add a delete action for the child on the parent table (Cascade/Restricted/Cascade+Restricted)."),
        ["no-alternate-key"] = ("note", "UniqueIndexWithoutAlternateKey",
            "Table has a unique index but no AlternateKey index. AlternateKey enables the framework to use the index as a surrogate key."),
        ["interface-method-no-body"] = ("error", "InterfaceMethodWithoutBody",
            "An X++ interface method needs an empty body ({ }), not a semicolon. xppc stops with \"'{' expected\"."),
        ["entity-no-declaration"] = ("error", "DataEntityWithoutDeclaration",
            "A data entity without <Declaration> builds and reads, but never writes a row. DMF reports \"Error(s) occurred while writing entity record\"."),
        ["table-no-declaration"] = ("warning", "TableWithoutDeclaration",
            "A table (not a staging table) without <Declaration> builds and syncs, but its methods misbehave at run time: a form cannot save it, an entity over it cannot insert."),
        ["entity-no-query-declaration"] = ("warning", "DataEntityQueryWithoutDeclaration",
            "A data entity whose ViewMetadata has no classDeclaration ([Query] public class Metadata extends QueryRun). Visual Studio writes it on every entity."),
        ["entity-relation-not-written"] = ("warning", "DataEntityDynamicRelationNotWritten",
            "A joined data source with UseRelations=Yes and no <Relations> is left out of the generated persister, so imports silently skip it."),
        ["staging-index-shape"] = ("warning", "StagingIndexWithoutExecution",
            "A DMF staging table needs an index that starts with DefinitionGroup, ExecutionId, or imports collide on \"The record already exists\"."),
        ["entity-action-not-granted"] = ("warning", "DataEntityActionWithoutInvokeGrant",
            "An entity OData action needs an Invoke grant (AxSecurityDataEntityMethodPermission) in a privilege. The entity grant does not cover it, and the call fails at run time with a permission error."),
        ["jobject-add-anytype"] = ("warning", "JsonAddOfAnytype",
            "An anytype value (conPeek, an enumerator's current()) passed straight to JObject.Add or JArray.Add compiles, but fails at run time with \"Unable to cast object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'\". Assign it to a typed local first."),
        [AotFileLint.OperationalDomainProperty] = ("warning", "PipelineOperationalDomainProperty",
            "A table or menu item without OperationalDomain, or with one other than expected (Local for TempDB, InMemory and Staging tables, else Company or Shared from SaveDataPerCompany). The BP extensions of the newer build packages a pipeline restores report BPCheck*OperationalDomainProperty*, the xppbp of an older development platform does not."),
        [AotFileLint.SubscriberAccessLevelProperty] = ("warning", "PipelineSubscriberAccessLevelProperty",
            "A table or menu item without SubscriberAccessLevel, or with rights the pipeline does not expect (No Access on Local tables and on Action items for a class, some right elsewhere). The pipeline's BP extensions report BPCheck*SubscriberAccessLevelProperty*, older local xppbp does not."),
        ["label-is-text"] = ("error", "LabelPropertyIsText",
            "A Label, HelpText or Caption property (or a form control's Text) holds plain text instead of a label id. xppbp reports BPErrorLabelIsText or BPErrorHelpIsText, and the text is never translated. Create a label and use @<LabelFile>:<Key>."),
        ["suppress-unknown-label"] = ("warning", "MethodSuppressesUnknownLabels",
            "A method-level SuppressBPWarning('BPErrorUnknownLabel') or ('BPUnusedStrFmtArgument') hides every unknown label of the method. Reported when the method also uses a label that does not resolve or one of its own label file. Create the label, or suppress only the other package's label in the model's best practice suppressions."),
    };

    /// <summary>
    /// Run the categories. The file-based rules read the folders of the models in scope, found
    /// under the configured packages roots, once per run. <paramref name="warnings"/> receives a
    /// line when such a rule could not read some models, so that its empty section is not taken
    /// for a clean result. <paramref name="model"/> (the indexed name, see <see cref="FindModel"/>)
    /// limits the run to one model, custom or not, and then <paramref name="onlyCustom"/> does not apply.
    /// A category that is a rule of <paramref name="packs"/> reads the files like the file-based rules.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Run(
        MetadataRepository repo, IReadOnlyList<string> categories, bool onlyCustom,
        ICollection<string>? warnings = null, string? model = null, LintRulePackSet? packs = null)
    {
        // The index queries filter on custom or all models only. For one model they run over the
        // smallest of those that holds it, and only that model's hits are kept.
        var models = repo.GetModelSourceStates();
        if (model is not null)
            onlyCustom = models.Any(m => m.IsCustom && string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<(string Model, string ModelDir)>? modelDirs = null;
        IReadOnlyList<(string Model, string ModelDir)> ModelDirs()
        {
            if (modelDirs is not null) return modelDirs;
            modelDirs = ModelFolders(repo, models, onlyCustom, model, out var missing);
            if (missing.Count > 0)
                warnings?.Add(NotChecked(categories.Where(c => FileBased.Contains(c) || packs?.Find(c) is not null).ToList(), missing));
            return modelDirs;
        }

        // The entity categories share one read of the AxDataEntityView (and privilege) files.
        AotFileLint.EntityLintResult? entities = null;
        IReadOnlyList<LintHit> Entities(string category)
        {
            if (entities is null)
            {
                entities = AotFileLint.DataEntities(ModelDirs(), repo.GetIndexFieldLists);
                if (entities.StagingNotChecked.Count > 0 && categories.Contains(AotFileLint.StagingIndexShape))
                    warnings?.Add(StagingNotChecked(entities.StagingNotChecked));
            }
            return entities.Hits[category];
        }

        // The two pipeline property categories share one read of the table and menu item files.
        Dictionary<string, IReadOnlyList<LintHit>>? properties = null;
        IReadOnlyList<LintHit> Properties(string category)
            => (properties ??= AotFileLint.PipelineProperties(ModelDirs(), FormAllLocal(repo)))[category];

        var hits = new Dictionary<string, IReadOnlyList<LintHit>>();
        foreach (var cat in categories)
        {
            var found = cat switch
            {
                "table-no-index"           => repo.FindTablesWithoutIndex(onlyCustom),
                "ext-named-not-attributed" => repo.FindExtensionNamedButNotAttributed(onlyCustom),
                "string-without-edt"       => repo.FindStringFieldsWithoutEdt(onlyCustom),
                "today-usage"              => repo.FindTodayCallMethods(onlyCustom),
                "do-insert-update"         => repo.FindDoInsertOrUpdateMethods(onlyCustom),
                "doc-comment-missing"      => repo.FindMissingDocCommentMethods(onlyCustom),
                "nested-select"            => repo.FindNestedSelectMethods(onlyCustom),
                "insert-in-loop"           => repo.FindInsertInLoopMethods(onlyCustom),
                "tts-try-catch"            => repo.FindTtsTryCatchMethods(onlyCustom),
                "empty-table-method"       => repo.FindEmptyTableMethodOverrides(onlyCustom),
                "batch-no-cango"           => repo.FindRunBaseBatchWithoutCanGoBatch(onlyCustom),
                "force-literals"           => repo.FindForceLiteralsMethods(onlyCustom),
                "public-instance-field"    => repo.FindPublicInstanceFieldClasses(onlyCustom),
                "cache-lookup-mismatch"    => repo.FindCacheLookupMismatches(onlyCustom),
                "missing-delete-action"    => repo.FindMissingDeleteActions(onlyCustom),
                "no-alternate-key"         => repo.FindTablesWithoutAlternateKey(onlyCustom),
                "interface-method-no-body" => AotFileLint.InterfaceMethodsWithoutBody(ModelDirs()),
                AotFileLint.TableNoDeclaration => AotFileLint.TablesWithoutDeclaration(ModelDirs()),
                AotFileLint.EntityNoDeclaration or AotFileLint.EntityNoQueryDeclaration or AotFileLint.EntityRelationNotWritten or AotFileLint.StagingIndexShape
                    or AotFileLint.EntityActionNotGranted
                    => Entities(cat),
                AotFileLint.SuppressUnknownLabel => AotFileLint.SuppressedUnknownLabels(ModelDirs(), (file, key) => repo.LabelExists(key, file)),
                AotFileLint.JObjectAddAnytype => AotFileLint.JsonAddsOfAnytype(ModelDirs()),
                AotFileLint.OperationalDomainProperty or AotFileLint.SubscriberAccessLevelProperty => Properties(cat),
                AotFileLint.LabelIsText => AotFileLint.LabelPropertiesWithText(ModelDirs()),
                _ when packs?.Find(cat) is { } rule => LintRulePacks.Run(rule, ModelDirs(), warnings),
                _ => throw new ArgumentException($"Unknown lint category '{cat}'.", nameof(categories)),
            };
            hits[cat] = model is null
                ? found
                : found.Where(h => string.Equals(h.Model, model, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return hits;
    }

    /// <summary>
    /// Whether every data source table of a form is Local (its own OperationalDomain, else the one
    /// its TableType, TableGroup and SaveDataPerCompany give), read through the index and the
    /// tables' files. Null when the form, a table or a file cannot be read.
    /// </summary>
    private static Func<string, bool?> FormAllLocal(MetadataRepository repo)
    {
        var tables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? DomainOf(string table)
        {
            if (tables.TryGetValue(table, out var known)) return known;
            string? domain = null;
            try
            {
                if (repo.GetTableDetails(table)?.Table.SourcePath is { } path && File.Exists(path))
                    domain = AotFileLint.TableDomain(System.Xml.Linq.XElement.Load(path));
            }
            catch { domain = null; }
            return tables[table] = domain;
        }

        return form =>
        {
            var ds = repo.GetForm(form)?.DataSources.Where(d => !string.IsNullOrWhiteSpace(d.TableName)).ToList();
            if (ds is null || ds.Count == 0) return null;
            foreach (var d in ds)
            {
                var domain = DomainOf(d.TableName!);
                if (domain is null) return null;
                if (!string.Equals(domain, "Local", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        };
    }

    /// <summary>
    /// Keep the findings in <paramref name="model"/> and on <paramref name="objects"/> (each
    /// filter applies when given). A finding's object is its target up to <c>::</c> or the first
    /// dot: <c>ConClass::run</c> and <c>ConTable.Field</c> belong to ConClass and ConTable. An
    /// extension object has a dot in its own name, so <c>CustTable.Fleet.Field</c> belongs to
    /// CustTable.Fleet as well.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> Filter(
        Dictionary<string, IReadOnlyList<LintHit>> hits, string? model, IReadOnlyCollection<string>? objects)
    {
        var wanted = objects is { Count: > 0 } ? objects.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (string.IsNullOrWhiteSpace(model) && wanted is null) return hits;
        return hits.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<LintHit>)kv.Value
            .Where(h => string.IsNullOrWhiteSpace(model) || string.Equals(h.Model, model, StringComparison.OrdinalIgnoreCase))
            .Where(h => wanted is null || IsOn(h.TargetName, wanted))
            .ToList());
    }

    // Whether the target is one of the objects or a member of one: each prefix that ends at a dot or "::".
    private static bool IsOn(string target, HashSet<string> objects)
    {
        if (objects.Contains(target)) return true;
        for (var i = 1; i < target.Length; i++)
        {
            if ((target[i] == '.' || (target[i] == ':' && i + 1 < target.Length && target[i + 1] == ':'))
                && objects.Contains(target[..i])) return true;
        }
        return false;
    }

    /// <summary>The object a finding's target names.</summary>
    public static string ObjectOf(string target)
    {
        var at = target.IndexOf("::", StringComparison.Ordinal);
        if (at > 0) return target[..at];
        at = target.IndexOf('.');
        return at > 0 ? target[..at] : target;
    }

    /// <summary>
    /// The objects of <paramref name="model"/> changed against HEAD or untracked, per git, named
    /// as their files are (<c>AxTable\ConTable.xml</c> → ConTable); null with the reason when the
    /// model folder or git cannot say.
    /// </summary>
    public static (IReadOnlyList<string>? Objects, string? Error) ChangedObjects(MetadataRepository repo, string model)
    {
        var dir = IndexSync.FindModelDir(IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath), model);
        if (dir is null) return (null, $"model '{model}' has no folder under the configured packages roots");
        var (files, error) = WorkspaceReview.ChangedFiles(dir);
        if (files is null) return (null, error);
        return (files
            .Where(f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        && Path.GetFileName(Path.GetDirectoryName(f))?.StartsWith("Ax", StringComparison.Ordinal) == true)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(), null);
    }

    /// <summary>
    /// One category's section. <c>count</c> is every finding. With <paramref name="limit"/> above
    /// zero, <c>items</c> holds the first <paramref name="limit"/> and the section says it was cut.
    /// A pack rule's section also names its pack file, severity and fix.
    /// </summary>
    public static object Section<T>(string category, IReadOnlyList<T> items, int limit, LintPackRule? rule = null,
        LintSeverityOverride? severityOverride = null)
    {
        var cut = limit > 0 && items.Count > limit;
        return new
        {
            category,
            pack = rule?.Pack,
            severity = rule?.Severity ?? severityOverride?.Severity,
            severitySetIn = severityOverride?.Pack,
            fix = rule?.Fix,
            count = items.Count,
            shown = cut ? limit : (int?)null,
            truncated = cut ? true : (bool?)null,
            items = cut ? items.Take(limit).ToList() : items,
        };
    }

    /// <summary>The indexed name of <paramref name="name"/>, matched without case, or null when no model has it.</summary>
    public static string? FindModel(MetadataRepository repo, string name)
        => repo.GetModelSourceStates()
            .FirstOrDefault(m => string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>The refusal for a model that is not in the index.</summary>
    public static ToolResult<object> UnknownModel(string name)
        => ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
            $"No indexed model is named '{name}'.",
            "List the models with `d365fo models list` (MCP `models`), or refresh the index if the model is new.");

    /// <summary>
    /// The folder of each indexed model in scope, under the configured packages roots. A model
    /// with no folder there comes back in <paramref name="missing"/>.
    /// </summary>
    private static IReadOnlyList<(string Model, string ModelDir)> ModelFolders(
        MetadataRepository repo, IReadOnlyList<ModelSourceState> models, bool onlyCustom, string? model,
        out IReadOnlyList<string> missing)
    {
        var roots = IndexAutoRefresh.ConfiguredRoots(repo.DatabasePath);
        var dirs = new List<(string, string)>();
        var notFound = new List<string>();
        foreach (var m in models)
        {
            if (onlyCustom && !m.IsCustom) continue;
            if (model is not null && !string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase)) continue;
            if (IndexSync.FindModelDir(roots, m.Name) is { } dir) dirs.Add((m.Name, dir));
            else notFound.Add(m.Name);
        }
        missing = notFound;
        return dirs;
    }

    private static string NotChecked(IReadOnlyList<string> categories, IReadOnlyList<string> models)
    {
        var what = categories.Count == 1 ? $"{categories[0]} reads" : $"{string.Join(", ", categories)} read";
        return $"{what} the AOT files: {models.Count} model(s) have no folder under the configured "
            + $"packages roots and were not checked ({Sample(models)}). Set D365FO_PACKAGES_PATH or D365FO_CUSTOM_PACKAGES_PATH.";
    }

    private static string StagingNotChecked(IReadOnlyList<string> pairs)
        => $"{AotFileLint.StagingIndexShape}: {pairs.Count} staging table(s) named by an entity are not in the index and "
            + $"were not checked ({Sample(pairs)}). Index the model that holds them.";

    private static string Sample(IReadOnlyList<string> items)
    {
        const int shown = 5;
        return string.Join(", ", items.Take(shown)) + (items.Count > shown ? ", …" : "");
    }
}
