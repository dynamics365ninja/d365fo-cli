using System.Xml.Linq;
using D365FO.Core.Scaffolding;
using D365FO.Core.Index;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace D365FO.Core.Extract;

/// <summary>
/// Walks a D365FO <c>PackagesLocalDirectory</c>-style tree and produces an
/// <see cref="ExtractBatch"/> per model. The layout we expect:
/// <code>
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxTable/*.xml
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxClass/*.xml
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxEdt/*.xml
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxEnum/*.xml
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxMenuItem*/*.xml
/// &lt;packages-root&gt;/&lt;Package&gt;/&lt;Model&gt;/AxLabelFile/*.xml
/// </code>
/// AOT XML uses namespaced elements inconsistently; we resolve by local-name
/// to be schema-version tolerant. Unknown elements are ignored rather than
/// failing the whole pass — extraction is best-effort by design.
/// </summary>
public sealed class MetadataExtractor
{
    private readonly ILogger _log;

    public MetadataExtractor(ILogger? log = null) => _log = log ?? NullLogger.Instance;

    /// <summary>
    /// v15 opt-in: when true, each extracted method keeps its raw X++ body in
    /// <see cref="ExtractedMethod.Body"/> so <c>ApplyExtract</c> can feed the
    /// <c>MethodSourceFts</c> full-text index. Off by default — bodies are
    /// discarded after deriving lint flags, keeping batches lean. Set once
    /// before extraction; read concurrently by the per-model parse tasks.
    /// </summary>
    public bool CaptureMethodSource { get; init; }

    public IEnumerable<ExtractBatch> ExtractAll(
        string packagesRoot,
        IReadOnlyCollection<string>? labelLanguages = null,
        IReadOnlyCollection<string>? customModelPatterns = null)
    {
        if (string.IsNullOrWhiteSpace(packagesRoot))
            throw new ArgumentException("packagesRoot required", nameof(packagesRoot));
        if (!Directory.Exists(packagesRoot))
            throw new DirectoryNotFoundException($"Packages root not found: {packagesRoot}");

        var matcher = new ModelMatcher(customModelPatterns ?? Array.Empty<string>());

        foreach (var packageDir in EnumerateDirectories(packagesRoot))
        {
            // Skip FormAdaptor companion packages (e.g. *_FormAdaptor, *FormAdaptor) unless
            // D365FO_INDEX_FORM_ADAPTORS is set: see SkipFormAdaptorPackage.
            if (SkipFormAdaptorPackage(Path.GetFileName(packageDir))) continue;
            var descriptors = LoadPackageDescriptors(packageDir);
            foreach (var modelDir in EnumerateDirectories(packageDir))
            {
                // Skip anything that does not look like a model folder.
                if (!HasAnyAotSubfolder(modelDir)) continue;
                if (SkipFormAdaptorPackage(Path.GetFileName(modelDir))) continue;
                var model = Path.GetFileName(modelDir)!;
                ExtractBatch batch;
                try
                {
                    batch = ExtractModel(modelDir, model, labelLanguages, matcher.IsMatch(model));
                    if (descriptors.TryGetValue(model, out var d))
                        batch = batch with { Publisher = d.Publisher, Layer = d.Layer, Dependencies = d.Dependencies };
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Skipping model {Model}: {Msg}", model, ex.Message);
                    continue;
                }
                yield return batch;
            }
        }
    }

    private static Dictionary<string, (string? Publisher, string? Layer, IReadOnlyList<string> Dependencies)> LoadPackageDescriptors(string packageDir)
    {
        var result = new Dictionary<string, (string?, string?, IReadOnlyList<string>)>(StringComparer.OrdinalIgnoreCase);
        var descDir = Path.Combine(packageDir, "Descriptor");
        if (!Directory.Exists(descDir)) return result;
        foreach (var file in Directory.EnumerateFiles(descDir, "*.xml", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var doc = XDocument.Load(file, LoadOptions.None);
                var root = doc.Root;
                if (root is null) continue;
                var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
                var publisher = Local(root, "Publisher");
                var layer = Local(root, "Layer");
                // ModuleReferences contains <string>Foo</string> entries. The
                // exact wrapper element name varies across versions (ModuleReferences
                // / ModelReferences), so we match by local name.
                var deps = root.Descendants()
                    .Where(e => e.Name.LocalName is "ModuleReferences" or "ModelReferences")
                    .SelectMany(e => e.Elements())
                    .Where(e => e.Name.LocalName == "string" || e.Name.LocalName == "ModuleReference")
                    .Select(e => (e.Value ?? string.Empty).Trim())
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                result[name] = (publisher, layer, deps);
            }
            catch { /* malformed descriptor — ignore */ }
        }
        return result;
    }

    public ExtractBatch ExtractModel(
        string modelRoot,
        string modelName,
        IReadOnlyCollection<string>? labelLanguages = null,
        bool isCustom = false)
    {
        // Run all independent type reads concurrently. The ThreadPool handles
        // nested parallelism — ReadAll itself uses Parallel.ForEach internally.
        // coc/subscribers are derived from classes and must run after this block.
        List<ExtractedTable>             tables        = null!;
        List<ExtractedClass>             classes       = null!;
        List<ExtractedEdt>               edts          = null!;
        List<ExtractedEnum>              enums         = null!;
        List<ExtractedForm>              forms         = null!;
        List<ExtractedMenuItem>          menuItems     = null!;
        List<ExtractedObjectExtension>   extensions    = null!;
        List<ExtractedLabel>             labels        = null!;
        List<ExtractedLabelFile>         labelFiles    = null!;
        List<ExtractedSecurityRole>      roles         = null!;
        List<ExtractedSecurityDuty>      duties        = null!;
        List<ExtractedSecurityPrivilege> privileges    = null!;
        List<ExtractedSecurityExtension> securityExts  = null!;
        List<ExtractedQuery>             queries       = null!;
        List<ExtractedView>              views         = null!;
        List<ExtractedDataEntity>        dataEntities  = null!;
        List<ExtractedReport>            reports       = null!;
        List<ExtractedService>           services      = null!;
        List<ExtractedServiceGroup>      serviceGroups = null!;
        List<ExtractedWorkflowType>      workflowTypes    = null!;
        List<ExtractedMap>               maps             = null!;
        List<ExtractedBusinessEvent>     businessEvents   = null!;
        List<ExtractedSecurityPolicy>    securityPolicies = null!;
        List<ExtractedConfigurationKey>  configKeys       = null!;
        List<ExtractedTile>              tiles            = null!;
        List<ExtractedWorkspace>         workspaces       = null!;
        List<ExtractedAotObject>         aotObjects       = null!;
        IReadOnlyList<LabelAudit.FileUses>? labelUses     = null;

        Parallel.Invoke(
            () => tables       = ReadAll(Path.Combine(modelRoot, Folder("table")), ParseTable),
            () => classes      = ReadAll(Path.Combine(modelRoot, Folder("class")), ParseClass),
            () => edts         = ReadAll(Path.Combine(modelRoot, Folder("edt")),   ParseEdt),
            () => enums        = ReadAll(Path.Combine(modelRoot, Folder("enum")),  ParseEnum),
            () => forms        = ReadAll(Path.Combine(modelRoot, Folder("form")),  ParseForm),
            () =>
            {
                var mi = new List<ExtractedMenuItem>();
                foreach (var kind in new[] { Folder("menuitemdisplay"), Folder("menuitemaction"), Folder("menuitemoutput") })
                    mi.AddRange(ReadAll(Path.Combine(modelRoot, kind), (doc, path) => ParseMenuItem(doc, path, kind)));
                menuItems = mi;
            },
            () =>
            {
                // Object extensions: each AxXxxExtension/*.xml represents one extension
                // whose root element name is e.g. "CustTable.FleetExtension" (Name element).
                var exts = new List<ExtractedObjectExtension>();
                foreach (var (dir, kind) in new[] {
                    (Folder("tableextension"), "Table"),
                    (Folder("formextension"),  "Form"),
                    (Folder("edtextension"),   "Edt"),
                    (Folder("enumextension"),  "Enum"),
                    (Folder("viewextension"),  "View"),
                    (Folder("mapextension"),   "Map"),
                    (Folder("menuextension"),  "Menu"),
                    (Folder("queryextension"),          "Query"),
                    (Folder("dataentityviewextension"), "DataEntityView"),
                    // No registry rows (nothing generates or modifies them yet), so the folder
                    // is named outright. Each one exists in every shipped package (census
                    // 2026-12-21, 178 packages): the folder is the root element, as for every
                    // other AOT type. The kind is the base object's registry kind, so
                    // `lower(Kind) || 'extension'` stays the extension's own kind.
                    ("AxMenuItemDisplayExtension",  "MenuItemDisplay"),
                    ("AxMenuItemActionExtension",   "MenuItemAction"),
                    ("AxMenuItemOutputExtension",   "MenuItemOutput"),
                    ("AxWorkflowTemplateExtension", "WorkflowTemplate"),
                    ("AxWorkflowApprovalExtension", "WorkflowApproval"),
                    ("AxWorkflowTaskExtension",     "WorkflowTask"),
                })
                {
                    var extDir = Path.Combine(modelRoot, dir);
                    if (!Directory.Exists(extDir)) continue;
                    foreach (var f in Directory.EnumerateFiles(extDir, "*.xml", SearchOption.TopDirectoryOnly))
                    {
                        var ext = ParseObjectExtension(kind, f);
                        if (ext is not null) exts.Add(ext);
                    }
                }
                extensions = exts;
            },
            () =>
            {
                // Label files: parallelize across individual *.label.txt files since
                // each can be several MB and the files are fully independent.
                var lbls = new List<ExtractedLabel>();
                var lblFiles = new List<ExtractedLabelFile>();
                var labelsDir = Path.Combine(modelRoot, Folder("labelfile"));
                if (Directory.Exists(labelsDir))
                {
                    // Modern D365 layout: AxLabelFile/LabelResources/<lang>/<Name>.<lang>.label.txt
                    // (the AxLabelFile/*.xml manifests only declare supported languages).
                    // Legacy layout kept the .label.txt next to the manifest.
                    var labelTxts = Directory.EnumerateFiles(labelsDir, "*.label.txt", SearchOption.AllDirectories).ToArray();
                    if (labelTxts.Length > 0)
                    {
                        var labelBag = new System.Collections.Concurrent.ConcurrentBag<ExtractedLabel>();
                        var fileBag = new System.Collections.Concurrent.ConcurrentBag<ExtractedLabelFile>();
                        Parallel.ForEach(labelTxts, txt =>
                        {
                            // Record where the file physically lives even when no entry passes the
                            // language filter — the disk check verifies existence across ALL
                            // language variants of a label file.
                            if (TryParseLabelFileName(txt, out var lf, out var lg))
                                fileBag.Add(new ExtractedLabelFile(lf, lg, txt));
                            foreach (var entry in ReadLabelTxtFromPath(txt, labelLanguages))
                                labelBag.Add(entry);
                        });
                        lbls.AddRange(labelBag);
                        lblFiles.AddRange(fileBag);
                    }
                    // Inline <AxLabel> entries inside the XML manifest (rare).
                    foreach (var manifest in Directory.EnumerateFiles(labelsDir, "*.xml", SearchOption.TopDirectoryOnly))
                        lbls.AddRange(ParseLabelManifestInline(manifest, labelLanguages));
                }
                labels = lbls;
                labelFiles = lblFiles;
            },
            () => roles        = ReadAll(Path.Combine(modelRoot, Folder("securityrole")),      ParseSecurityRole),
            () => duties       = ReadAll(Path.Combine(modelRoot, Folder("securityduty")),      ParseSecurityDuty),
            () => privileges   = ReadAll(Path.Combine(modelRoot, Folder("securityprivilege")), ParseSecurityPrivilege),
            () => securityExts =
                ReadAll(Path.Combine(modelRoot, Folder("securityroleextension")), (d, f) => ParseSecurityExtension(d, f, "Role"))
                .Concat(ReadAll(Path.Combine(modelRoot, Folder("securitydutyextension")), (d, f) => ParseSecurityExtension(d, f, "Duty")))
                .ToList(),
            // Queries all live in AxQuery — the concrete AxQuerySimple appears as the root's
            // i:type, never as a folder (registry: query, ground-truthed against a full AOS
            // folder census).
            () => queries      = ReadAll(Path.Combine(modelRoot, Folder("query")), ParseQuery),
            // Views and data entities carry methods too; their bodies join MethodSourceFts with source capture on.
            () => views        = ReadAll(Path.Combine(modelRoot, Folder("view")),
                                     (d, f) => ParseView(d, f) is { } v ? v with { MethodBodies = TopLevelMethodBodies(d) } : null),
            () => dataEntities = ReadAll(Path.Combine(modelRoot, Folder("dataentityview")),
                                     (d, f) => ParseDataEntity(d, f) is { } e ? e with { MethodBodies = TopLevelMethodBodies(d) } : null),
            // AxReportSsrs was read here too; no such folder exists on any AOS (census 2026-08-05)
            // — SSRS reports are AxReport files whose design is RDL.
            () => reports      = ReadAll(Path.Combine(modelRoot, Folder("report")), (d, f) => ParseReport(d, f, "Rdl")),
            () => services         = ReadAll(Path.Combine(modelRoot, Folder("service")),          ParseService),
            () => serviceGroups    = ReadAll(Path.Combine(modelRoot, Folder("servicegroup")),     ParseServiceGroup),
            () => workflowTypes    = ReadAll(Path.Combine(modelRoot, Folder("workflowtemplate")), ParseWorkflowType),
            () => maps             = ReadAll(Path.Combine(modelRoot, Folder("map")),
                                         (d, f) => ParseMap(d, f) is { } m ? m with { MethodBodies = TopLevelMethodBodies(d) } : null),
            () => securityPolicies = ReadAll(Path.Combine(modelRoot, Folder("securitypolicy")),   ParseSecurityPolicy),
            () => configKeys       = ReadAll(Path.Combine(modelRoot, Folder("configurationkey")), ParseConfigurationKey),
            () => tiles            = ReadAll(Path.Combine(modelRoot, Folder("tile")),             ParseTile),
            // Workspaces were read from AxWorkspace, a folder that exists on no AOS (census
            // 2026-08-05) — so this has always yielded zero rows. A D365FO workspace is an
            // AxForm whose design Pattern is Workspace; indexing them properly means walking
            // forms, not a folder. Left empty rather than pretending to read something.
            () => workspaces       = new List<ExtractedWorkspace>(),
            () => aotObjects       = AotObjectKinds
                .SelectMany(k => ReadAll(Path.Combine(modelRoot, Folder(k.Kind)), (d, f) => ParseAotObject(d, f, k.Label, k.Detail)))
                .ToList(),
            // v28: with the method bodies, the label tokens every XML file uses, so `labels audit`
            // reads only the files changed since this extract.
            () => labelUses        = CaptureMethodSource ? LabelAudit.ScanModel(modelRoot) : null
        );

        var coc = classes.SelectMany(DetectCoc).ToList();
        var subscribers = classes.SelectMany(DetectSubscribers).ToList();
        businessEvents = DeriveBusinessEvents(classes);

        return new ExtractBatch(
            Model: modelName,
            Publisher: null,
            Layer: null,
            IsCustom: isCustom,
            Tables: tables,
            Classes: classes,
            Edts: edts,
            Enums: enums,
            MenuItems: menuItems,
            CocExtensions: coc,
            Labels: labels)
        {
            LabelFiles = labelFiles,
            Forms = forms,
            Extensions = extensions,
            EventSubscribers = subscribers,
            Roles = roles,
            Duties = duties,
            Privileges = privileges,
            SecurityExtensions = securityExts,
            Queries = queries,
            Views = views,
            DataEntities = dataEntities,
            Reports = reports,
            Services = services,
            ServiceGroups = serviceGroups,
            WorkflowTypes    = workflowTypes,
            Maps             = maps,
            BusinessEvents   = businessEvents,
            SecurityPolicies = securityPolicies,
            ConfigurationKeys = configKeys,
            Tiles            = tiles,
            Workspaces       = workspaces,
            AotObjects       = aotObjects,
            LabelUses        = labelUses,
        };
    }

    private static IEnumerable<string> EnumerateDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root);
        }
        catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>
    /// Setting that puts the FormAdaptor packages in the index. Off by default.
    /// </summary>
    public const string IndexFormAdaptorsKey = "D365FO_INDEX_FORM_ADAPTORS";

    /// <summary>
    /// True when a FormAdaptor package or model is to be left out: it is one, and
    /// <see cref="IndexFormAdaptorsKey"/> is not set. Every walk of the packages roots (extract,
    /// sync, prune, staleness, the source reader) asks this, so they agree on what is indexed.
    /// </summary>
    public static bool SkipFormAdaptorPackage(string? name)
    {
        if (!IsFormAdaptorPackage(name)) return false;
        try { return !D365FoSettings.ResolveFlag(IndexFormAdaptorsKey); }
        catch { return true; }
    }

    /// <summary>
    /// FormAdaptor packages (e.g. <c>ApplicationSuiteFormAdaptor</c>, <c>Dimensions_FormAdaptor</c>)
    /// hold the generated form adaptor classes that UI tests drive forms with
    /// (<c>SalesTableFormAdaptor</c>; about 5,700 classes in <c>ApplicationSuiteFormAdaptor</c>).
    /// Production code never uses them, so they are left out of the index by default, as the
    /// upstream d365fo-mcp-server does; <see cref="IndexFormAdaptorsKey"/> puts them in.
    /// </summary>
    public static bool IsFormAdaptorPackage(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (name.EndsWith("FormAdaptor", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith("_FormAdaptor", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// AOT subfolder for a registry kind. Every folder this extractor reads comes through
    /// here, so a folder name can only be wrong in one place — and
    /// <c>ObjectTypeRegistryTests</c> asserts each one exists on a real AOS.
    /// </summary>
    private static string Folder(string kind)
        => D365FO.Core.ObjectTypes.ObjectTypeRegistry.Subfolder(kind);

    /// <summary>
    /// Folder names that identify <paramref name="dir"/> as a model root. Driven by
    /// <see cref="D365FO.Core.ObjectTypes.ObjectTypeRegistry"/> so this list cannot drift
    /// from the folders the extractor actually reads, and so names that exist on no AOS
    /// (the <c>AxWorkflowType</c> class of bug) cannot creep back in.
    /// </summary>
    private static bool HasAnyAotSubfolder(string dir)
        => D365FO.Core.ObjectTypes.ObjectTypeRegistry.IsModelDirectory(dir);

    private List<T> ReadAll<T>(string dir, Func<XDocument, string, T?> parser) where T : class
    {
        if (!Directory.Exists(dir)) return new List<T>();
        var files = Directory.EnumerateFiles(dir, "*.xml", SearchOption.TopDirectoryOnly).ToArray();
        if (files.Length == 0) return new List<T>();

        var bag = new System.Collections.Concurrent.ConcurrentBag<T>();
        var opts = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };
        Parallel.ForEach(files, opts, file =>
        {
            XDocument doc;
            try
            {
                doc = XDocument.Load(file, LoadOptions.None);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "skip malformed {File}", file);
                return;
            }
            try
            {
                var parsed = parser(doc, file);
                if (parsed is not null) bag.Add(parsed);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "parser failed on {File}", file);
            }
        });
        return bag.ToList();
    }

    // ---- parsers (schema-version tolerant, local-name lookups) ----

    private static string? Local(XElement? e, string name) =>
        e?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;

    private static IEnumerable<XElement> Children(XElement e, string name) =>
        e.Elements().Where(x => x.Name.LocalName == name);

    /// <summary>
    /// Strips single-line X++ comments (<c>// ...</c>) and double-quoted string
    /// literals from a source snippet before pattern-matching for lint heuristics.
    /// Prevents false positives where forbidden calls appear only in comments or
    /// error-message strings (e.g. <c>// today() is deprecated</c>).
    /// </summary>
    private static string StripCommentsAndStrings(string source)
    {
        // Replace each // … comment with spaces so character offsets stay stable.
        var withoutLineComments = System.Text.RegularExpressions.Regex.Replace(
            source, @"//[^\n]*", m => new string(' ', m.Length));
        // Replace double-quoted string literals with empty strings.
        var withoutStrings = System.Text.RegularExpressions.Regex.Replace(
            withoutLineComments, @"""(?:[^""\\]|\\.)*""", "\"\"");
        return withoutStrings;
    }

    private ExtractedTable? ParseTable(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        var fields = new List<ExtractedTableField>();
        var fieldsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Fields");
        if (fieldsContainer is not null)
        {
            foreach (var fe in fieldsContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableField", StringComparison.Ordinal)))
            {
                var fname = Local(fe, "Name");
                if (string.IsNullOrEmpty(fname)) continue;
                var edt = Local(fe, "ExtendedDataType");
                var ftype = Local(fe, "Type") ?? (string.IsNullOrEmpty(edt) ? null : "ExtendedDataType");
                var flabel = Local(fe, "Label");
                var mand = string.Equals(Local(fe, "Mandatory"), "Yes", StringComparison.OrdinalIgnoreCase);
                fields.Add(new ExtractedTableField(fname!, ftype, edt, flabel, mand, Local(fe, "EnumType")));
            }
        }

        var relations = ParseRelations(root);

        var indexes = new List<ExtractedTableIndex>();
        var idxContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Indexes");
        if (idxContainer is not null)
        {
            foreach (var ie in idxContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableIndex", StringComparison.Ordinal)))
            {
                var iname = Local(ie, "Name");
                if (string.IsNullOrEmpty(iname)) continue;
                // "Yes" = duplicates allowed. Missing element means the D365FO default,
                // which is "No" (unique). The previous negation !="No" was inverting this
                // default — fixing to a positive "=="Yes"" test.
                var allowDup = string.Equals(Local(ie, "AllowDuplicates"), "Yes", StringComparison.OrdinalIgnoreCase);
                var altKey = string.Equals(Local(ie, "AlternateKey"), "Yes", StringComparison.OrdinalIgnoreCase);
                var idxFieldsContainer = ie.Elements().FirstOrDefault(x => x.Name.LocalName == "Fields");
                var idxFields = new List<string>();
                if (idxFieldsContainer is not null)
                {
                    foreach (var fe in idxFieldsContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableIndex", StringComparison.Ordinal)))
                    {
                        var df = Local(fe, "DataField");
                        if (!string.IsNullOrEmpty(df)) idxFields.Add(df!);
                    }
                }
                indexes.Add(new ExtractedTableIndex(iname!, allowDup, altKey, idxFields));
            }
        }

        var deleteActions = new List<ExtractedTableDeleteAction>();
        var daContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "DeleteActions");
        if (daContainer is not null)
        {
            foreach (var de in daContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableDeleteAction", StringComparison.Ordinal)))
            {
                // The member is <Table>. AxTableDeleteAction declares
                // `Name, DeleteAction, Relation, Table, Tags` — there is no RelatedTable, so
                // looking for one skipped EVERY delete action: measured against this repo's own
                // installation, the index held 0 rows across 214 packages while shipped tables
                // plainly declare them, and `get table` answered `deleteActions: []` for all of
                // them. `RelatedTable` is still accepted, for documents written by the tool
                // before this was understood.
                var related = Local(de, "Table") ?? Local(de, "RelatedTable");
                if (string.IsNullOrEmpty(related)) continue;
                deleteActions.Add(new ExtractedTableDeleteAction(
                    Local(de, "Name"),
                    related!,
                    Local(de, "DeleteAction")));
            }
        }

        var methods = ExtractMethods(root);

        return new ExtractedTable(name, label, file, fields)
        {
            Relations = relations,
            Indexes = indexes,
            DeleteActions = deleteActions,
            Methods = methods,
            SaveDataPerCompany      = Local(root, "SaveDataPerCompany"),
            CacheLookup             = Local(root, "CacheLookup"),
            OccEnabled              = string.Equals(Local(root, "OccEnabled"), "Yes", StringComparison.OrdinalIgnoreCase),
            ValidTimeStateFieldType = Local(root, "ValidTimeStateFieldType"),
            TableExtends            = Local(root, "Extends"),
            AOSAuthorization        = Local(root, "AOSAuthorization"),
            FormRef                 = Local(root, "FormRef"),
            ListPageRef             = Local(root, "ListPageRef"),
            SystemTable             = string.Equals(Local(root, "SystemTable"), "Yes", StringComparison.OrdinalIgnoreCase),
            TableGroup              = Local(root, "TableGroup"),
            ClusteredIndex          = Local(root, "ClusteredIndex"),
        };
    }

    /// <summary>The <c>&lt;Relations&gt;</c> of an AxTable or an AxTableExtension, which share the shape.</summary>
    private static List<ExtractedTableRelation> ParseRelations(XElement root)
    {
        var relations = new List<ExtractedTableRelation>();
        var relContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Relations");
        if (relContainer is not null)
        {
            foreach (var re in relContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableRelation", StringComparison.Ordinal)))
            {
                var related = Local(re, "RelatedTable");
                if (string.IsNullOrEmpty(related)) continue;
                relations.Add(new ExtractedTableRelation(
                    Local(re, "Name"),
                    related!,
                    Local(re, "Cardinality"),
                    Local(re, "RelationshipType"))
                {
                    OnDelete = Local(re, "OnDelete"),
                });
            }
        }
        return relations;
    }

    private static readonly System.Text.RegularExpressions.Regex PublicInstanceFieldRx = new(
        @"^\s*public\s+\w[\w\s]*\s+\w+\s*;",
        System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

    private ExtractedClass? ParseClass(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var decl = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "SourceCode")
                    ?.Elements().FirstOrDefault(x => x.Name.LocalName == "Declaration")?.Value ?? string.Empty;

        // AxClass has no Extends property — the contract is Name/SourceCode/IsObsolete/Tags/
        // Visibility, and no shipped class file carries one. The base class lives in the X++
        // declaration, so read it from there; the element is still honoured when present so
        // older generated files keep working.
        var extends = Local(root, "Extends");
        if (string.IsNullOrWhiteSpace(extends))
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                decl, @"\bclass\s+[\w]+\s+extends\s+([\w]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) extends = m.Groups[1].Value;
        }
        // Use word-boundary patterns so that "public abstract\nclass" (newline) or
        // "public abstract\tclass" (tab) are correctly detected. The previous " abstract "
        // space-delimited check silently missed those variants.
        var isAbstract = System.Text.RegularExpressions.Regex.IsMatch(decl, @"\babstract\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var isFinal    = System.Text.RegularExpressions.Regex.IsMatch(decl, @"\bfinal\b",    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var (methods, methodSources) = ExtractMethodsWithSources(root);

        var attributes = new List<ExtractedClassAttribute>();
        foreach (var a in ParseAttributes(decl))
            attributes.Add(new ExtractedClassAttribute(null, a.Name, a.Args));
        foreach (var (mname, src) in methodSources)
        {
            foreach (var a in ParseAttributes(src))
                attributes.Add(new ExtractedClassAttribute(mname, a.Name, a.Args));
        }

        // v12: class-level lint flags
        var isRunBaseBatch = string.Equals(extends, "RunBaseBatch", StringComparison.OrdinalIgnoreCase);
        // HasCanGoBatch: the class can be sent to batch. RunBaseBatch.canGoBatch() already
        // returns true, so only an override that returns false takes that away.
        var hasCanGoBatch = true;
        foreach (var (cbName, cbSrc) in methodSources)
        {
            if (string.Equals(cbName, "canGoBatch", StringComparison.OrdinalIgnoreCase))
            {
                hasCanGoBatch = !CanGoBatchReturnsFalse(cbSrc);
                break;
            }
        }
        var hasPublicInstanceFields = !string.IsNullOrEmpty(decl) && PublicInstanceFieldRx.IsMatch(decl);

        return new ExtractedClass(name, extends, isAbstract, isFinal, file, methods, decl)
        {
            Attributes = attributes,
            IsRunBaseBatch = isRunBaseBatch,
            HasCanGoBatch = hasCanGoBatch,
            HasPublicInstanceFields = hasPublicInstanceFields,
        };
    }

    private static readonly System.Text.RegularExpressions.Regex ReturnOtherRx = new(
        @"\breturn\b(?!\s+false\s*;)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex ReturnFalseRx = new(
        @"\breturn\s+false\s*;",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether a <c>canGoBatch()</c> override switches batch off: it returns <c>false</c> and
    /// nothing else. An override that also returns an expression or <c>super()</c> may allow
    /// batch, so it is not judged. Comments and strings are ignored.
    /// </summary>
    /// <remarks>
    /// <c>RunBaseBatch.canGoBatch()</c> returns true, so a subclass without the override can be
    /// scheduled. The flag used to be set only by an override containing <c>return true</c>,
    /// which reported 896 of the 993 shipped RunBaseBatch subclasses: every one that inherits
    /// the method.
    /// </remarks>
    internal static bool CanGoBatchReturnsFalse(string source)
    {
        var code = StripCommentsAndStrings(System.Text.RegularExpressions.Regex.Replace(
            source, @"/\*.*?\*/", " ", System.Text.RegularExpressions.RegexOptions.Singleline));
        return ReturnFalseRx.IsMatch(code) && !ReturnOtherRx.IsMatch(code);
    }

    private IReadOnlyList<ExtractedMethod> ExtractMethods(XElement root)
    {
        var (methods, sources) = ExtractMethodsWithSources(root);
        // For table methods, apply the IsEmptyOverride flag based on body contents.
        var result = new List<ExtractedMethod>(methods.Count);
        for (int i = 0; i < methods.Count; i++)
        {
            var src = i < sources.Count ? sources[i].Item2 : string.Empty;
            result.Add(methods[i] with { IsEmptyOverride = IsMethodBodyEmpty(src) });
        }
        return result;
    }

    private (IReadOnlyList<ExtractedMethod> Methods, List<(string Name, string Source)> Sources) ExtractMethodsWithSources(XElement root)
    {
        var methods = new List<ExtractedMethod>();
        var sources = new List<(string, string)>();
        // Pick the *first* <Methods> container that is a direct child of the
        // root or of a SourceCode/Methods block. AxForm contains nested
        // <Methods> under DataSources etc.; we want only the top-level one.
        var methodsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods")
            ?? root.Descendants().FirstOrDefault(x =>
                x.Name.LocalName == "Methods" &&
                x.Parent is { } p && p.Name.LocalName == "SourceCode");
        if (methodsContainer is null) return (methods, sources);

        foreach (var me in Children(methodsContainer, "Method"))
        {
            var mname = Local(me, "Name");
            if (string.IsNullOrEmpty(mname)) continue;
            var source = Local(me, "Source") ?? string.Empty;
            // The whole declaration, up to its closing parenthesis and on one line: framework
            // methods put one parameter on each line, and the first line alone is no signature.
            var signature = D365FO.Core.Analysis.MethodShape.FromSource(mname!, source)?.Signature
                ?? ExtractSignatureLine(source);
            var returnType = InferReturnType(signature);
            // The signature line is trimmed, so `static void main(Args _args)` has no space before
            // `static`; a " static " search missed it and indexed every such method as an instance one.
            var paren = signature.IndexOf('(');
            var isStatic = D365FO.Core.Validation.AotMethodSourceRules.StaticModifier.IsMatch(
                paren < 0 ? signature : signature[..paren]);
            var hasDocComment     = DocSummaryRx.IsMatch(source);
            // Strip single-line comments and string literals before checking for
            // forbidden call patterns so that commented-out code (// today()) or
            // error messages (str s = "today() is deprecated") don't create false
            // lint positives.
            var codeOnly = StripCommentsAndStrings(source);
            var hasTodayCall      = CallsToday(XppSourceScan.Mask(source));
            var hasDoInsertUpdate = codeOnly.Contains("doInsert(", StringComparison.OrdinalIgnoreCase)
                                 || codeOnly.Contains("doUpdate(", StringComparison.OrdinalIgnoreCase)
                                 || codeOnly.Contains("doDelete(", StringComparison.OrdinalIgnoreCase);

            // v12 lint flags
            var masked                  = XppSourceScan.Mask(source);
            var loops                   = XppSourceScan.LoopBodies(masked);
            var hasInsertInLoop         = ContainsInsertInLoop(masked, loops);
            var hasNestedSelect         = ContainsNestedSelect(masked, loops);
            var hasForceLiterals        = codeOnly.Contains("forceLiterals", StringComparison.OrdinalIgnoreCase);
            var hasTryCatchInTts        = HasTryCatchInsideTts(XppSourceScan.Mask(source));
            // IsEmptyOverride is only meaningful for table methods; always false here.

            methods.Add(new ExtractedMethod(mname!, signature, returnType, isStatic,
                hasDocComment, hasTodayCall, hasDoInsertUpdate,
                hasInsertInLoop, hasNestedSelect, hasForceLiterals,
                hasTryCatchInTts,
                IsEmptyOverride: false)
            {
                CallsNext = System.Text.RegularExpressions.Regex.IsMatch(codeOnly,
                    $@"\bnext\s+{System.Text.RegularExpressions.Regex.Escape(mname!)}\s*\(",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                // v15: keep the body only when source indexing is requested.
                Body = CaptureMethodSource ? source : null,
            });
            sources.Add((mname!, source));
        }
        return (methods, sources);
    }

    // ---- v12 lint heuristic helpers ----

    private static readonly System.Text.RegularExpressions.Regex RecordInsertRx = new(
        @"\.\s*insert\s*\(\s*\)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex WhileSelectRx = new(
        @"\bwhile\s+select\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TodayCallRx = new(
        @"(?<![\w.]|::)today\s*\(\s*\)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether <paramref name="masked"/> (from <see cref="XppSourceScan.Mask"/>) calls the
    /// global <c>today()</c> function: the name on its own, not the end of a longer name
    /// (<c>userToday()</c>, <c>TrvExpRecurringDates.userToday</c>) and not a method of an object
    /// or class (<c>this.today()</c>, <c>MyDates::today()</c>). A space before the parenthesis
    /// is allowed, and comments and string literals are not code.
    /// </summary>
    internal static bool CallsToday(string masked) => TodayCallRx.IsMatch(masked);

    /// <summary>A <c>/// &lt;summary&gt;</c> doc comment, with or without the space (<c>///&lt;summary&gt;</c>).</summary>
    private static readonly System.Text.RegularExpressions.Regex DocSummaryRx = new(
        @"///\s*<summary>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A record insert, <c>buffer.insert()</c>, inside the body of a <c>while</c>,
    /// <c>while select</c>, <c>for</c> or <c>do</c> loop.
    /// </summary>
    /// <remarks>
    /// <paramref name="masked"/> is the source from <see cref="XppSourceScan.Mask"/> and
    /// <paramref name="loops"/> its <see cref="XppSourceScan.LoopBodies"/>. The rule used to
    /// fire on a method with any <c>.insert(</c> and any loop keyword anywhere, so a
    /// <c>Map.insert(key, value)</c> (for example <c>ReflectionHelper::getPropertyValuesOnObject</c>)
    /// or an insert after the loop was reported. A record's <c>insert()</c> takes no argument,
    /// which is what tells it from <c>Map.insert</c> and <c>Set</c>-style collections.
    /// </remarks>
    internal static bool ContainsInsertInLoop(string masked, IReadOnlyList<(int Keyword, int Start, int End)> loops)
    {
        if (loops.Count == 0) return false;
        foreach (System.Text.RegularExpressions.Match m in RecordInsertRx.Matches(masked))
        {
            if (XppSourceScan.InsideLoop(loops, m.Index)) return true;
        }
        return false;
    }

    /// <summary>
    /// A <c>while select</c> inside the body of another loop (<c>BPCheckNestedLoopInCode</c>).
    /// Two <c>while select</c> loops one after the other are not nested.
    /// </summary>
    internal static bool ContainsNestedSelect(string masked, IReadOnlyList<(int Keyword, int Start, int End)> loops)
    {
        foreach (System.Text.RegularExpressions.Match m in WhileSelectRx.Matches(masked))
        {
            if (XppSourceScan.InsideLoop(loops, m.Index)) return true;
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex TtsOrTryRx = new(
        @"\b(?:ttsbegin|ttscommit|ttsabort|try)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex CatchClauseRx = new(
        @"\G\s*catch\b\s*(?:\((?<what>[^)]*)\))?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex CatchableInTtsRx = new(
        @"^\s*Exception\s*::\s*(?:UpdateConflict|DuplicateKeyException)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A <c>try</c> opened while a <c>ttsbegin</c> is still open, with a <c>catch</c> that can
    /// never run there. Inside a transaction only an explicit
    /// <c>catch (Exception::UpdateConflict)</c> or <c>catch (Exception::DuplicateKeyException)</c>
    /// gets control; any other exception goes to the innermost catch outside the transaction.
    /// </summary>
    /// <remarks>
    /// <paramref name="masked"/> is the source from <see cref="XppSourceScan.Mask"/>. The rule
    /// used to fire on any method that contained both <c>ttsbegin</c> and the letters
    /// <c>try</c> anywhere, so <c>Country</c>, <c>retry</c>, <c>entry</c> and the recommended
    /// <c>try { ttsbegin; … ttscommit; } catch (Exception::UpdateConflict)</c> were all reported.
    /// The transaction level is counted in text order, which is the method's own scope only.
    /// </remarks>
    internal static bool HasTryCatchInsideTts(string masked)
    {
        var ttsLevel = 0;
        foreach (System.Text.RegularExpressions.Match m in TtsOrTryRx.Matches(masked))
        {
            var word = m.Value.ToLowerInvariant();
            if (word == "ttsbegin") { ttsLevel++; continue; }
            if (word is "ttscommit" or "ttsabort") { if (ttsLevel > 0) ttsLevel--; continue; }
            if (ttsLevel == 0) continue;

            // A try inside the transaction: read its catch list after the try block.
            var (_, end) = XppSourceScan.BodyAfter(masked, m.Index + m.Length);
            var at = end + 1;
            while (at < masked.Length)
            {
                var clause = CatchClauseRx.Match(masked, at);
                if (!clause.Success) break;
                if (!clause.Groups["what"].Success || !CatchableInTtsRx.IsMatch(clause.Groups["what"].Value)) return true;
                (_, end) = XppSourceScan.BodyAfter(masked, clause.Index + clause.Length);
                at = end + 1;
            }
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex DelegateOrStaticRx = new(
        @"\b(?:delegate|static)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Checks whether a method body is effectively empty (only whitespace and
    /// semicolons between its braces). Used to flag table-method overrides that do nothing.
    /// </summary>
    /// <remarks>
    /// The body is the block that follows the declaration, found on the masked source, so a
    /// <c>/// &lt;summary&gt;</c> comment, an attribute or a multi-line parameter list before it
    /// is never mistaken for the body. A delegate always has an empty body and is not an
    /// override: 131 of the 151 shipped hits were delegates such as
    /// <c>CategoryTable.deleteChildCategory</c>. A static method cannot override anything either,
    /// so it is skipped too. A body that holds only a comment says why it is empty, so it is not
    /// reported, and a source without a body is not empty.
    /// </remarks>
    internal static bool IsMethodBodyEmpty(string source)
    {
        var masked = XppSourceScan.Mask(source);
        var open = masked.IndexOf('{');
        if (open < 0) return false;
        if (DelegateOrStaticRx.IsMatch(masked[..open])) return false;
        var close = XppSourceScan.MatchClose(masked, open);
        if (close < 0) return false;
        return source[(open + 1)..close].Replace(";", "").Trim().Length == 0;
    }

    private static ExtractedEdt? ParseEdt(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var extends = Local(root, "Extends");
        var baseType = EdtBaseTypeOf(root);
        var label = Local(root, "Label");
        int? stringSize = int.TryParse(Local(root, "StringSize"), out var s) ? s : null;
        var (referenceTable, referenceField) = EdtReferenceOf(root);
        return new ExtractedEdt(name, extends, baseType, label, stringSize)
        {
            ReferenceTable = referenceTable,
            ReferenceField = referenceField,
            FormHelp       = Local(root, "FormHelp"),
            AnalysisUsage  = Local(root, "AnalysisUsage"),
            EnumType       = Local(root, "EnumType"),
        };
    }

    /// <summary>
    /// The table an EDT refers to and the field of it the reference joins on.
    /// </summary>
    /// <remarks>
    /// The field is written in <c>&lt;TableReferences&gt;</c> (or the older <c>&lt;Relations&gt;</c>)
    /// and is often not named after the EDT — a surrogate key joins on <c>RecId</c>. An EDT with
    /// only <c>&lt;ReferenceTable&gt;</c> records no field.
    /// </remarks>
    private static (string? Table, string? Field) EdtReferenceOf(XElement root)
    {
        var table = Local(root, "ReferenceTable");
        var entries = root.Elements()
            .Where(e => e.Name.LocalName is "TableReferences" or "Relations")
            .OrderByDescending(e => e.Name.LocalName == "TableReferences")
            .Elements()
            .Select(e => (Table: Local(e, "Table"), Field: Local(e, "RelatedField")))
            .Where(e => !string.IsNullOrEmpty(e.Table) && !string.IsNullOrEmpty(e.Field))
            .ToList();
        var match = entries.FirstOrDefault(e => string.IsNullOrEmpty(table)
            || string.Equals(e.Table, table, StringComparison.OrdinalIgnoreCase));
        return (string.IsNullOrEmpty(table) ? match.Table : table, match.Field);
    }

    private static readonly XName XsiType = XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance");

    /// <summary>
    /// The primitive base type of an EDT file (<c>Real</c>, <c>Int64</c>, <c>Enum</c>, …).
    /// </summary>
    /// <remarks>
    /// Issue #233. Every EDT file, shipped or custom, has the abstract root element
    /// <c>&lt;AxEdt&gt;</c> and names the concrete type in its discriminator,
    /// <c>i:type="AxEdtReal"</c>. Reading the element name alone stored an empty base type for
    /// every EDT in the index, and every scaffolder that types a field from it fell back to a
    /// name guess that defaults to String. The element name is still honoured when there is no
    /// discriminator, for a file written with the concrete element as its root.
    /// </remarks>
    internal static string? EdtBaseTypeOf(XElement root)
    {
        var typeName = (string?)root.Attribute(XsiType);
        if (string.IsNullOrWhiteSpace(typeName)) typeName = root.Name.LocalName;
        // A discriminator may carry a namespace prefix of its own (`q1:AxEdtReal`).
        var colon = typeName.IndexOf(':');
        if (colon >= 0) typeName = typeName[(colon + 1)..];
        const string prefix = "AxEdt";
        return typeName.StartsWith(prefix, StringComparison.Ordinal) && typeName.Length > prefix.Length
            ? typeName[prefix.Length..]
            : null;
    }

    private static ExtractedEnum? ParseEnum(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        // Extensible enums carry UseEnumValue=No and omit <Value>; each
        // member's runtime value is then its declaration order, not 0/unknown.
        var explicitValues = !string.Equals(Local(root, "UseEnumValue"), "No", StringComparison.OrdinalIgnoreCase);
        var values = new List<ExtractedEnumValue>();
        var container = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "EnumValues");
        if (container is not null)
        {
            foreach (var v in Children(container, "AxEnumValue"))
            {
                var vname = Local(v, "Name");
                if (string.IsNullOrEmpty(vname)) continue;
                int? val = explicitValues
                    ? (int.TryParse(Local(v, "Value"), out var i) ? i : null)
                    : values.Count;
                values.Add(new ExtractedEnumValue(vname!, val, Local(v, "Label")));
            }
        }
        return new ExtractedEnum(name, label, values);
    }

    private static ExtractedMenuItem? ParseMenuItem(XDocument doc, string file, string kindDir)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var obj = Local(root, "Object");
        var objType = Local(root, "ObjectType");
        var label = Local(root, "Label");
        var kind = kindDir.Replace("AxMenuItem", "", StringComparison.Ordinal); // Display/Action/Output
        return new ExtractedMenuItem(name, kind, obj, objType, label);
    }

    /// <summary>
    /// Read a single <c>*.label.txt</c> file. The language and logical file
    /// name are derived from the filename: <c>&lt;File&gt;.&lt;lang&gt;.label.txt</c>.
    /// </summary>
    /// <summary>
    /// Derive the logical label-file id and language from a <c>&lt;File&gt;.&lt;lang&gt;.label.txt</c>
    /// path, normalized the same way the label rows are ingested.
    /// </summary>
    private static bool TryParseLabelFileName(string txt, out string labelFile, out string language)
    {
        labelFile = "";
        language = "";
        var fileName = Path.GetFileName(txt); // e.g. SysLabel.en-us.label.txt
        var nameNoExt = fileName.EndsWith(".label.txt", StringComparison.OrdinalIgnoreCase)
            ? fileName.Substring(0, fileName.Length - ".label.txt".Length)
            : Path.GetFileNameWithoutExtension(fileName);
        var dotIdx = nameNoExt.LastIndexOf('.');
        if (dotIdx < 0) return false;
        labelFile = nameNoExt.Substring(0, dotIdx);
        language = NormalizeLocale(nameNoExt.Substring(dotIdx + 1));
        return labelFile.Length > 0 && language.Length > 0;
    }

    private static IEnumerable<ExtractedLabel> ReadLabelTxtFromPath(string txt, IReadOnlyCollection<string>? langs)
    {
        // Normalize to BCP-47 canonical form: 'en-us' → 'en-US', 'es-mx' → 'es-MX'.
        // Microsoft packages on Linux store locale dirs as lowercase; custom packages
        // use mixed-case. Normalize on ingest so DB comparisons are consistent.
        if (!TryParseLabelFileName(txt, out var labelFile, out var language)) yield break;
        if (!LangPasses(langs, language)) yield break;

        foreach (var entry in ReadLabelTxt(txt, labelFile, language))
            yield return entry;
    }

    /// <summary>
    /// Parse inline <c>&lt;AxLabel&gt;</c> entries from an AxLabelFile manifest.
    /// Legacy shape; modern D365 uses LabelResources/&lt;lang&gt;/*.label.txt instead.
    /// </summary>
    private static IEnumerable<ExtractedLabel> ParseLabelManifestInline(string file, IReadOnlyCollection<string>? langs)
    {
        XDocument doc;
        try { doc = XDocument.Load(file, LoadOptions.None); }
        catch { yield break; }
        if (doc.Root is null) yield break;

        var logicalName = Local(doc.Root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        const string prefix = "AxLabelFile_";
        if (logicalName.StartsWith(prefix, StringComparison.Ordinal))
            logicalName = logicalName.Substring(prefix.Length);

        foreach (var loc in Children(doc.Root, "Labels"))
        {
            var language = NormalizeLocale(Local(loc, "Language") ?? "en-us");
            if (!LangPasses(langs, language)) continue;
            foreach (var entry in loc.Descendants().Where(x => x.Name.LocalName == "AxLabel"))
            {
                var key = Local(entry, "Name");
                if (string.IsNullOrEmpty(key)) continue;
                yield return new ExtractedLabel(logicalName, language, key!, Local(entry, "Label"));
            }
        }
    }

    private static IEnumerable<ExtractedLabel> ParseLabelFile(string file, IReadOnlyCollection<string>? langs)
    {
        // D365 label files come in two shapes:
        //   1. XML manifest at AxLabelFile/<Name>.xml that declares languages
        //   2. sibling .txt files `<Name>.<language>.label.txt` that carry
        //      the actual key=value payload (one entry per line, optionally
        //      preceded by a ;-comment).
        // We walk both so indexed labels match what Visual Studio resolves.

        XDocument? doc = null;
        try { doc = XDocument.Load(file, LoadOptions.None); } catch { }

        string logicalName = doc?.Root is { } xr ? (Local(xr, "Name") ?? Path.GetFileNameWithoutExtension(file))
                                                 : Path.GetFileNameWithoutExtension(file);

        // Strip the AxLabelFile_ prefix some shipments use ("AxLabelFile_SysLabel").
        const string prefix = "AxLabelFile_";
        if (logicalName.StartsWith(prefix, StringComparison.Ordinal))
            logicalName = logicalName.Substring(prefix.Length);

        // (1) inline <AxLabel> entries (rare but supported)
        if (doc?.Root is { } inlineRoot)
        {
            foreach (var loc in Children(inlineRoot, "Labels"))
            {
                var language = NormalizeLocale(Local(loc, "Language") ?? "en-us");
                if (!LangPasses(langs, language)) continue;
                var entries = loc.Descendants().Where(x => x.Name.LocalName == "AxLabel");
                foreach (var entry in entries)
                {
                    var key = Local(entry, "Name");
                    if (string.IsNullOrEmpty(key)) continue;
                    yield return new ExtractedLabel(logicalName, language, key!, Local(entry, "Label"));
                }
            }
        }

        // (2) sibling .label.txt files — D365's canonical format.
        var dir = Path.GetDirectoryName(file)!;
        foreach (var txt in Directory.EnumerateFiles(dir, "*.label.txt", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(txt); // e.g. SysLabel.en-us.label.txt
            var nameNoExt = fileName.EndsWith(".label.txt", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ".label.txt".Length)
                : Path.GetFileNameWithoutExtension(fileName);
            var dotIdx = nameNoExt.LastIndexOf('.');
            if (dotIdx < 0) continue;
            var labelFile = nameNoExt.Substring(0, dotIdx);
            var language = NormalizeLocale(nameNoExt.Substring(dotIdx + 1));
            if (!LangPasses(langs, language)) continue;

            // Only index labels that belong to the manifest we're reading.
            if (!string.Equals(labelFile, logicalName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(logicalName) &&
                doc is not null)
                continue;

            foreach (var entry in ReadLabelTxt(txt, labelFile, language))
                yield return entry;
        }
    }

    /// <summary>
    /// Normalize a locale string to BCP-47 canonical form.
    /// 'en-us' → 'en-US', 'es-mx' → 'es-MX', 'zh-hans' → 'zh-Hans'.
    /// Only the last subtag is uppercased; single-subtag locales are lowercased.
    /// </summary>
    private static string NormalizeLocale(string locale)
    {
        if (string.IsNullOrEmpty(locale)) return locale;
        var parts = locale.Split('-');
        for (int i = 0; i < parts.Length; i++)
            parts[i] = i == 0 ? parts[i].ToLowerInvariant() : parts[i].ToUpperInvariant();
        return string.Join('-', parts);
    }

    private static bool LangPasses(IReadOnlyCollection<string>? langs, string language) =>
        langs is null || langs.Count == 0 || langs.Contains(language, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<ExtractedLabel> ReadLabelTxt(string path, string labelFile, string language)
    {
        // File format: "KEY=Value\n" with optional ";"-comments and BOM. Values
        // may contain '=' so we split on the first occurrence only. Keys are
        // case-sensitive in D365 (labels map directly to AOT resource ids).
        using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(';')) continue;
            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;
            var key = trimmed.Substring(0, eq).TrimEnd();
            var value = trimmed.Substring(eq + 1);
            if (string.IsNullOrEmpty(key)) continue;
            yield return new ExtractedLabel(labelFile, language, key, value);
        }
    }

    /// <summary>
    /// The declaration line of a method body, skipping everything that can legally precede it.
    /// </summary>
    /// <remarks>
    /// Three kinds of thing sit between the start of a method's source and its declaration:
    /// blank lines, attribute blocks, and COMMENTS. Only the first two were skipped, so any
    /// method carrying an XML doc comment reported <c>/// &lt;summary&gt;</c> as its signature —
    /// 362 of the 621 methods on <c>SalesTable</c>, and the same for a plain <c>//</c> or a
    /// <c>/* … */</c> banner. That is worse than an empty signature: <c>prepare change</c> and
    /// <c>get table</c> present it as the exact declaration a CoC wrapper has to match, which is
    /// the one thing a green build cannot correct.
    /// </remarks>
    /// <summary>
    /// Name, signature, return type and static flag of each top-level method in an AOT XML
    /// document, read the way the extractor reads class and table methods. <c>get map</c> uses
    /// it: the index keeps a map's fields and mapped tables, not its methods.
    /// </summary>
    public static IReadOnlyList<(string Name, string Signature, string? ReturnType, bool IsStatic)> MethodSummaries(string xml)
    {
        var root = XDocument.Parse(xml).Root;
        if (root is null) return [];
        var container = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods")
            ?? root.Descendants().FirstOrDefault(x =>
                x.Name.LocalName == "Methods" && x.Parent is { } p && p.Name.LocalName == "SourceCode");
        if (container is null) return [];
        var methods = new List<(string, string, string?, bool)>();
        foreach (var me in Children(container, "Method"))
        {
            var name = Local(me, "Name");
            if (string.IsNullOrEmpty(name)) continue;
            var signature = ExtractSignatureLine(Local(me, "Source") ?? string.Empty);
            var paren = signature.IndexOf('(');
            var isStatic = D365FO.Core.Validation.AotMethodSourceRules.StaticModifier.IsMatch(
                paren < 0 ? signature : signature[..paren]);
            methods.Add((name!, signature, InferReturnType(signature), isStatic));
        }
        return methods;
    }

    private static string ExtractSignatureLine(string source)
    {
        // Find the first non-empty, non-attribute, non-comment line — that's the
        // actual method signature. Attribute lines start with '[' and may span
        // multiple lines (e.g. [FormEventHandler(\n    formStr(X),\n ...)]).
        using var reader = new StringReader(source);
        int attrDepth = 0;
        bool inBlockComment = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var t = line.TrimStart();

            // A /* … */ banner opened on an earlier line runs until it closes; the
            // declaration may follow on the very line that closes it.
            if (inBlockComment)
            {
                var close = t.IndexOf("*/", StringComparison.Ordinal);
                if (close < 0) continue;
                inBlockComment = false;
                t = t[(close + 2)..].TrimStart();
            }

            if (t.Length == 0) continue;

            // `///` doc comments and `//` line comments precede a declaration, they are never it.
            if (t.StartsWith("//", StringComparison.Ordinal)) continue;

            if (t.StartsWith("/*", StringComparison.Ordinal))
            {
                var close = t.IndexOf("*/", StringComparison.Ordinal);
                if (close < 0) { inBlockComment = true; continue; }
                t = t[(close + 2)..].TrimStart();
                if (t.Length == 0) continue;
            }

            if (attrDepth > 0)
            {
                foreach (var ch in t) { if (ch == '[') attrDepth++; else if (ch == ']') attrDepth--; }
                if (attrDepth > 0) continue;
                continue;
            }
            if (t.StartsWith('['))
            {
                attrDepth = 0;
                foreach (var ch in t) { if (ch == '[') attrDepth++; else if (ch == ']') attrDepth--; }
                continue;
            }
            return t.Trim();
        }
        return string.Empty;
    }

    private static string? InferReturnType(string signature)
    {
        // Heuristic: "public void foo(...)" -> "void"; skip the modifiers. `internal`, `display`
        // and `edit` were not skipped, so ~45k class methods on a full AOT were indexed with
        // return type "internal" and every display/edit method with "display"/"edit". X++ is
        // case-insensitive, so the modifiers are too.
        var tokens = signature.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var modifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "public", "protected", "private", "internal", "static", "final", "abstract",
            "client", "server", "display", "edit", "extern",
        };
        foreach (var tok in tokens)
        {
            if (modifiers.Contains(tok)) continue;
            if (tok.Contains('(')) return null; // method name without explicit return type
            return tok;
        }
        return null;
    }

    private static string InferTargetFromExtensionName(string extName)
    {
        // "CustTable_Extension" -> "CustTable"
        const string suffix = "_Extension";
        return extName.EndsWith(suffix, StringComparison.Ordinal)
            ? extName[..^suffix.Length]
            : string.Empty;
    }

    // Matches [ExtensionOf(classStr(Name))], [ExtensionOf(tableStr(Name))],
    // [ExtensionOf(formStr(Name))], [ExtensionOf(formDataSourceStr(Form, DS))], etc.
    // For data-source / control variants the *first* identifier is the target
    // form/table — that's what downstream queries key on.
    // Case-insensitive: X++ is a case-insensitive language and the intrinsic
    // casing varies freely across real AOTs (classStr / classstr /
    // dataentityviewstr all occur), so a case-sensitive match silently drops
    // those class extensions from CoC indexing. The `[ExtensionOf(` prefix keeps
    // the looser match anchored — unlike the bare *Str( scan in StrArgRx, where
    // IgnoreCase would also swallow the X++ subStr() intrinsic.
    // The further arguments of the data-source / control variants name the element inside
    // the form (formDataSourceStr(Form, DS), formDataFieldStr(Form, DS, Field)).
    private static readonly System.Text.RegularExpressions.Regex ExtensionOfRx = new(
        @"\[\s*ExtensionOf\s*\(\s*(?<kind>\w+)Str\s*\(\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)" +
        @"(?:\s*,\s*(?<el1>[A-Za-z_][A-Za-z0-9_]*))?(?:\s*,\s*(?<el2>[A-Za-z_][A-Za-z0-9_]*))?",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static IEnumerable<ExtractedCoc> DetectCoc(ExtractedClass c)
    {
        string? target = null, kind = null, element = null;
        if (!string.IsNullOrEmpty(c.Declaration))
        {
            var m = ExtensionOfRx.Match(c.Declaration!);
            if (m.Success)
            {
                target = m.Groups["name"].Value;
                // The kind keeps a form-data-source wrapper on VendTrans apart from a table
                // wrapper on VendTrans: both name the same target, and as one row a method
                // added to the form resolved on the table buffer.
                kind = m.Groups["kind"].Value.ToLowerInvariant();
                if (m.Groups["el1"].Success)
                    element = m.Groups["el2"].Success
                        ? m.Groups["el1"].Value + "." + m.Groups["el2"].Value
                        : m.Groups["el1"].Value;
            }
        }
        // Fallback: naming convention + no base class.
        if (string.IsNullOrEmpty(target)
            && string.IsNullOrEmpty(c.Extends)
            && c.Name.EndsWith("_Extension", StringComparison.Ordinal))
        {
            target = InferTargetFromExtensionName(c.Name);
        }
        if (string.IsNullOrEmpty(target)) yield break;
        // A class that declares no method still extends its target: one row with no method, so
        // `find coc` lists it like `find extensions` does.
        if (c.Methods.Count == 0)
        {
            yield return new ExtractedCoc(target!, null, c.Name, kind, element) { Wraps = false };
            yield break;
        }
        // A method that calls next wraps the target's method. One that does not is added.
        foreach (var m in c.Methods)
            yield return new ExtractedCoc(target!, m.Name, c.Name, kind, element) { Wraps = m.CallsNext };
    }

    // -------- attributes & event subscribers --------

    private static readonly System.Text.RegularExpressions.Regex AttrRx = new(
        @"\[\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\(\s*(?<args>[^\]]*)\))?\s*\]",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static IEnumerable<(string Name, string Args)> ParseAttributes(string source)
    {
        if (string.IsNullOrEmpty(source)) yield break;
        foreach (System.Text.RegularExpressions.Match bracket in AttrRx.Matches(source))
        foreach (var part in SplitAttributeList(bracket.Value[1..^1]))
        {
            var m = OneAttrRx.Match(part);
            if (!m.Success) continue;
            var n = m.Groups["name"].Value;
            // Filter out obvious non-attributes: X++ does not have `[Hint]`-style
            // annotations inside method bodies, but `[i]` array indexers do appear.
            // Accept only PascalCase identifiers and attribute names ending in
            // "Handler", "Of", "SubscribesTo", "Attribute". Keep it permissive —
            // we later filter again when turning attributes into subscribers.
            // A handler attribute is kept in any casing: X++ ignores case, and a lower-case
            // [dataEventHandler(...)] subscribes like any other.
            if (n.Length < 2 || (!char.IsUpper(n[0]) && !HandlerKinds.ContainsKey(HandlerName(n)))) continue;
            yield return (n, m.Groups["args"].Value);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex OneAttrRx = new(
        @"^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\(\s*(?<args>.*)\))?\s*$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>
    /// The attributes of one pair of brackets: <c>[Hookable(false), PostHandlerFor(...)]</c> is two.
    /// Shipped code writes over a hundred handlers that way, and read as one attribute the list
    /// was a <c>Hookable</c> with the handler inside its arguments.
    /// </summary>
    private static IEnumerable<string> SplitAttributeList(string text)
    {
        int depth = 0, start = 0;
        char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        yield return text[start..];
    }

    /// <summary>X++ takes an attribute class with or without its <c>Attribute</c> suffix (<c>DataEventHandlerAttribute</c>).</summary>
    private static string HandlerName(string attributeName)
    {
        const string suffix = "Attribute";
        return attributeName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && HandlerKinds.ContainsKey(attributeName[..^suffix.Length])
                ? attributeName[..^suffix.Length]
                : attributeName;
    }

    // Up to three identifiers of each *Str(...) intrinsic, e.g. formStr(CustTable),
    // formDataSourceStr(CustTable, CustTable) or formDataFieldStr(CustTable, CustTable, AccountNum).
    // Case-insensitive like X++ (classstr, tablestr). Only attribute arguments are scanned, so the
    // subStr() intrinsic cannot turn up here.
    private static readonly System.Text.RegularExpressions.Regex StrArgRx = new(
        @"(?<kind>\w+)Str\s*\(\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*,\s*(?<extra>[A-Za-z_][A-Za-z0-9_]*))?(?:\s*,\s*(?<extra2>[A-Za-z_][A-Za-z0-9_]*))?",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // FormEventType::Initialized, DataEventType::Inserting, etc. X++ writes `::`; `.` is kept for
    // older text that used it.
    private static readonly System.Text.RegularExpressions.Regex EventTypeRx = new(
        @"(?<group>FormEventType|DataEventType|FormDataSourceEventType|FormDataFieldEventType|FormControlEventType)\s*(?:::|\.)\s*(?<type>[A-Za-z_][A-Za-z0-9_]*)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The handler attributes, matched without case, and the <c>SourceKind</c> each one records.
    /// The MCP server reads the same list, so both tools find the same handlers.
    /// <c>PreHandlerFor</c> and <c>PostHandlerFor</c> are <c>Method</c> handlers: the member is
    /// the method the <c>*MethodStr</c> names, and the event type is <c>Pre</c> or <c>Post</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> HandlerKinds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SubscribesTo"] = "Delegate",
            ["DataEventHandler"] = "Table",
            ["FormEventHandler"] = "Form",
            ["FormDataSourceEventHandler"] = "FormDataSource",
            ["FormDataFieldEventHandler"] = "FormDataField",
            ["FormControlEventHandler"] = "FormControl",
            ["PreHandlerFor"] = "Method",
            ["PostHandlerFor"] = "Method",
        };

    private static IEnumerable<ExtractedEventSubscriber> DetectSubscribers(ExtractedClass c)
    {
        foreach (var attr in c.Attributes)
        {
            if (attr.MethodName is null) continue; // method-level only
            var (kind, src, mem, et) = ClassifyHandler(HandlerName(attr.AttributeName), attr.RawArgs);
            if (kind is null || src is null) continue;
            yield return new ExtractedEventSubscriber(c.Name, attr.MethodName, kind, src, mem, et);
        }
    }

    private static (string? Kind, string? Source, string? Member, string? EventType) ClassifyHandler(string attrName, string args)
    {
        if (!HandlerKinds.TryGetValue(attrName, out var kind)) return (null, null, null, null);

        var matches = StrArgRx.Matches(args ?? string.Empty);
        if (matches.Count == 0) return (null, null, null, null);
        var first = matches[0];
        var source = first.Groups["name"].Value;
        static string? Group(System.Text.RegularExpressions.Match m, string g) =>
            m.Groups[g].Success && m.Groups[g].Length > 0 ? m.Groups[g].Value : null;
        // The member a later argument names: delegateStr(X, d) → d, methodStr(X, m) → m. A
        // one-argument form (delegateStr(d)) names it directly.
        static string? MemberOf(System.Text.RegularExpressions.Match m) => Group(m, "extra") ?? Group(m, "name");

        string? member;
        string? eventType = null;
        switch (kind)
        {
            case "Delegate":
                // [SubscribesTo(classStr(X), delegateStr(X, d))]: the delegate is the second
                // argument of the second intrinsic. Its first was recorded, which is X again.
                member = matches.Count >= 2 ? MemberOf(matches[1]) : null;
                break;
            case "Method":
                // [PostHandlerFor(classStr(X), methodStr(X, m))], tableMethodStr, staticMethodStr …
                var method = matches.Cast<System.Text.RegularExpressions.Match>().Skip(1)
                    .FirstOrDefault(m => m.Groups["kind"].Value.EndsWith("method", StringComparison.OrdinalIgnoreCase));
                member = method is null ? null : MemberOf(method);
                eventType = attrName.StartsWith("Pre", StringComparison.OrdinalIgnoreCase) ? "Pre" : "Post";
                break;
            case "FormDataField":
                // formDataFieldStr(Form, DataSource, Field) → DataSource.Field
                member = Group(first, "extra") is { } ds
                    ? Group(first, "extra2") is { } field ? ds + "." + field : ds
                    : null;
                break;
            default:
                member = Group(first, "extra");
                break;
        }

        if (eventType is null)
        {
            var em = EventTypeRx.Match(args ?? string.Empty);
            if (em.Success) eventType = em.Groups["type"].Value;
        }
        return (kind, source, member, eventType);
    }

    // -------- forms --------

    private ExtractedForm? ParseForm(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var datasources = new List<ExtractedFormDataSource>();
        // The form-level metadata datasources live in the <DataSources> element that
        // is a DIRECT child of <AxForm>. A form may ALSO carry a <SourceCode><DataSources>
        // block (datasource override methods — see generate datasource-method) whose
        // <DataSource> children are NOT AxFormDataSource. Using Descendants() here would
        // pick whichever <DataSources> appears first in document order (the SourceCode
        // one comes first in VS-emitted XML), yielding zero datasources and silently
        // dropping the form's real datasources from the index. Scope to direct children
        // and prefer the container that actually holds AxFormDataSource elements.
        var dsContainer = root.Elements()
            .Where(x => x.Name.LocalName == "DataSources")
            .FirstOrDefault(c => c.Elements().Any(e => e.Name.LocalName.StartsWith("AxFormDataSource", StringComparison.Ordinal)))
            ?? root.Elements().FirstOrDefault(x => x.Name.LocalName == "DataSources");
        if (dsContainer is not null)
        {
            foreach (var ds in dsContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxFormDataSource", StringComparison.Ordinal)))
            {
                var dsName = Local(ds, "Name");
                if (string.IsNullOrEmpty(dsName)) continue;
                datasources.Add(new ExtractedFormDataSource(dsName!, Local(ds, "Table"))
                {
                    JoinSource = Local(ds, "JoinSource"),
                });
            }
        }
        // <Design> sits directly under <AxForm>; pattern hints live there.
        var design = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Design");
        string? pattern = null, patternVersion = null, style = null, titleDs = null;
        if (design is not null)
        {
            pattern = Local(design, "Pattern");
            patternVersion = Local(design, "PatternVersion");
            style = Local(design, "Style");
            titleDs = Local(design, "TitleDataSource");
        }
        return new ExtractedForm(name, file, datasources)
        {
            Pattern = pattern,
            PatternVersion = patternVersion,
            Style = style,
            TitleDataSource = titleDs,
            // v15 source capture covers form methods too (Kind=Form in MethodSourceFts).
            MethodBodies = CaptureMethodSource
                ? FormMethodSource.Enumerate(root)
                : Array.Empty<FormMethodSource.Member>(),
        };
    }

    // -------- object extensions (AxTableExtension, AxFormExtension, ...) --------

    private static ExtractedObjectExtension? ParseObjectExtension(string kind, string file)
    {
        XDocument doc;
        try { doc = XDocument.Load(file, LoadOptions.None); }
        catch { return null; }
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        // Extension names follow "<Target>.<Suffix>" convention, e.g. "CustTable.Fleet".
        var dot = name.IndexOf('.');
        var target = dot > 0 ? name.Substring(0, dot) : name;

        // Table extensions carry added fields in the same <Fields>/<AxTableField*>
        // shape as base tables. Indexing them lets the reference resolver prove
        // `buffer.MyCustomField` against extension-added fields.
        var addedFields = new List<ExtractedTableField>();
        if (kind == "Table")
        {
            var fieldsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Fields");
            if (fieldsContainer is not null)
            {
                foreach (var fe in fieldsContainer.Elements().Where(x => x.Name.LocalName.StartsWith("AxTableField", StringComparison.Ordinal)))
                {
                    var fname = Local(fe, "Name");
                    if (string.IsNullOrEmpty(fname)) continue;
                    var edt = Local(fe, "ExtendedDataType");
                    var ftype = Local(fe, "Type") ?? (string.IsNullOrEmpty(edt) ? null : "ExtendedDataType");
                    var flabel = Local(fe, "Label");
                    var mand = string.Equals(Local(fe, "Mandatory"), "Yes", StringComparison.OrdinalIgnoreCase);
                    addedFields.Add(new ExtractedTableField(fname!, ftype, edt, flabel, mand, Local(fe, "EnumType")));
                }
            }
        }
        return new ExtractedObjectExtension(kind, target, name, file)
        {
            AddedFields = addedFields,
            AddedRelations = kind == "Table" ? ParseRelations(root) : Array.Empty<ExtractedTableRelation>(),
        };
    }

    // -------- security --------

    private static ExtractedSecurityRole? ParseSecurityRole(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        var duties = CollectNames(root, "Duties");
        var privileges = CollectNames(root, "Privileges");
        return new ExtractedSecurityRole(name, label, duties, privileges);
    }

    private static ExtractedSecurityDuty? ParseSecurityDuty(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        var privileges = CollectNames(root, "Privileges");
        return new ExtractedSecurityDuty(name, label, privileges);
    }

    private static ExtractedSecurityPrivilege? ParseSecurityPrivilege(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        var eps = new List<ExtractedSecurityEntryPoint>();
        var epc = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "EntryPoints");
        if (epc is not null)
        {
            foreach (var ep in epc.Elements())
            {
                var obj = Local(ep, "ObjectName");
                if (string.IsNullOrEmpty(obj)) continue;
                // Skip entry points explicitly disabled in the AOT XML.
                // Including them would overstate the privilege's actual access surface.
                if (string.Equals(Local(ep, "Enabled"), "No", StringComparison.OrdinalIgnoreCase)) continue;
                eps.Add(new ExtractedSecurityEntryPoint(
                    obj!,
                    Local(ep, "ObjectType"),
                    Local(ep, "ObjectChildName"),
                    GrantedAccess(ep)));
            }
        }
        // Data entity grants live in <DataEntityPermissions>, not <EntryPoints>. They are kept as
        // entry points of type DataEntity, so the security chain of an entity can be traced like
        // the chain of a menu item.
        var dep = root.Elements().FirstOrDefault(x => x.Name.LocalName == "DataEntityPermissions");
        if (dep is not null)
        {
            foreach (var perm in dep.Elements())
            {
                var entity = Local(perm, "Name");
                if (string.IsNullOrEmpty(entity)) continue;
                eps.Add(new ExtractedSecurityEntryPoint(entity!, DataEntityEntryPointType, null, GrantedAccess(perm)));
            }
        }
        return new ExtractedSecurityPrivilege(name, label, eps);
    }

    /// <summary>The entry-point type the index gives a privilege's data entity grant.</summary>
    public const string DataEntityEntryPointType = "DataEntity";

    /// <summary>
    /// An AxSecurityRoleExtension or AxSecurityDutyExtension. Its name is
    /// <c>&lt;Target&gt;.&lt;Suffix&gt;</c>, so the target is the part before the first dot.
    /// </summary>
    private static ExtractedSecurityExtension? ParseSecurityExtension(XDocument doc, string file, string kind)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var dot = name.IndexOf('.');
        if (dot <= 0) return null;
        var duties = kind == "Role" ? CollectNames(root, "Duties") : new List<string>();
        var privileges = CollectNames(root, "Privileges");
        return new ExtractedSecurityExtension(kind, name, name[..dot], duties, privileges);
    }

    /// <summary>
    /// The strongest permission an entry point's <c>&lt;Grant&gt;</c> allows, as the access
    /// level a reader expects to see.
    /// </summary>
    /// <remarks>
    /// There is no <c>AccessLevel</c> element in the AOT — access is six independent Allow/Deny
    /// permissions inside <c>&lt;Grant&gt;</c>. Reading a member that does not exist returned
    /// null for every shipped privilege, so the index recorded no access level at all and
    /// <c>get privilege</c> reported blanks across the board.
    /// </remarks>
    private static string? GrantedAccess(XElement entryPoint)
    {
        var grant = entryPoint.Elements().FirstOrDefault(x => x.Name.LocalName == "Grant");
        if (grant is null) return null;

        var allowed = grant.Elements()
            .Where(p => string.Equals(p.Value.Trim(), "Allow", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name.LocalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (allowed.Count == 0) return null;

        // On a service operation Visual Studio's Invoke level is all six permissions, so Invoke is
        // the strongest one there. Reporting Delete made a complete grant look like it lacked Invoke.
        if (allowed.Contains("Invoke") && ServiceOperationSecurity.IsServiceOperation(Local(entryPoint, "ObjectType")))
            return "Invoke";

        // Strongest first: a grant that allows Delete also allows everything below it.
        if (allowed.Contains("Delete")) return "Delete";
        if (allowed.Contains("Create")) return "Create";
        if (allowed.Contains("Correct")) return "Correct";
        if (allowed.Contains("Update")) return "Update";
        if (allowed.Contains("Invoke")) return "Invoke";
        return allowed.Contains("Read") ? "Read" : null;
    }

    private static List<string> CollectNames(XElement root, string containerName)
    {
        var names = new List<string>();
        var c = root.Descendants().FirstOrDefault(x => x.Name.LocalName == containerName);
        if (c is null) return names;
        foreach (var child in c.Elements())
        {
            var n = Local(child, "Name");
            if (!string.IsNullOrEmpty(n)) names.Add(n!);
        }
        return names;
    }

    // -------- queries --------

    private static ExtractedQuery? ParseQuery(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var ds = new List<ExtractedQueryDataSource>();
        CollectQueryDataSources(root, parent: null, ds);
        return new ExtractedQuery(name, file, ds);
    }

    /// <summary>Is this element, directly under a <c>&lt;DataSources&gt;</c>, a datasource?</summary>
    /// <remarks>
    /// The names the AOT actually writes are <c>AxQuerySimpleRootDataSource</c> and
    /// <c>AxQuerySimpleEmbeddedDataSource</c>. The code looked for <c>AxQuerySimpleDataSource</c>
    /// and <c>AxQueryDataSource</c>, neither of which occurs in a shipped query — so the index
    /// held <b>4 896 queries and zero datasources</b>, and `get query` answered "no datasources"
    /// for every query in the installation. The sample fixtures use the shorter name, which is
    /// why nothing in the suite noticed; it is still accepted here.
    ///
    /// Matching on the suffix rather than a prefix also keeps <c>AxQuerySimpleDataSourceField</c>,
    /// <c>…Range</c> and <c>…Relation</c> out, which a prefix match would have swept in.
    /// </remarks>
    internal static bool IsQueryDataSourceElement(string localName) =>
        localName.StartsWith("AxQuery", StringComparison.Ordinal)
        && localName.EndsWith("DataSource", StringComparison.Ordinal);

    private static void CollectQueryDataSources(XElement parentEl, string? parent, List<ExtractedQueryDataSource> acc)
    {
        var container = parentEl.Elements().FirstOrDefault(x => x.Name.LocalName == "DataSources");
        if (container is null) return;
        foreach (var ds in container.Elements().Where(x => IsQueryDataSourceElement(x.Name.LocalName)))
        {
            var dsName = Local(ds, "Name");
            if (string.IsNullOrEmpty(dsName)) continue;
            acc.Add(new ExtractedQueryDataSource(
                dsName!,
                Local(ds, "Table"),
                Local(ds, "JoinMode"),
                parent));
            CollectQueryDataSources(ds, dsName, acc);
        }
    }

    /// <summary>
    /// The object's own methods (<c>SourceCode/Methods</c>, not those of its data sources), when
    /// source capture is on. Empty otherwise.
    /// </summary>
    private IReadOnlyList<FormMethodSource.Member> TopLevelMethodBodies(XDocument doc)
    {
        if (!CaptureMethodSource || doc.Root is null) return Array.Empty<FormMethodSource.Member>();
        var container = doc.Root.Elements().FirstOrDefault(x => x.Name.LocalName == "SourceCode")
            ?.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods");
        if (container is null) return Array.Empty<FormMethodSource.Member>();
        var bodies = new List<FormMethodSource.Member>();
        foreach (var me in Children(container, "Method"))
        {
            var name = Local(me, "Name");
            var source = Local(me, "Source");
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(source))
                bodies.Add(new FormMethodSource.Member(name!, source!));
        }
        return bodies;
    }

    // -------- views --------

    private static ExtractedView? ParseView(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var label = Local(root, "Label");
        var query = Local(root, "Query");
        var fields = new List<ExtractedViewField>();
        // Direct children only, like every other parser here. A Descendants() scan
        // matched the empty <Fields> nested inside the first <AxTableFieldGroup>,
        // which the AOT emits BEFORE the view's real <Fields> — so every shipped view
        // indexed with zero fields. Same shape of bug as the table-side one fixed by
        // MetadataExtractor_reads_table_fields_when_FieldGroups_precede_Fields.
        var fieldsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Fields");
        if (fieldsContainer is not null)
        {
            foreach (var fe in fieldsContainer.Elements())
            {
                var fn = Local(fe, "Name");
                if (string.IsNullOrEmpty(fn)) continue;
                fields.Add(new ExtractedViewField(fn!, Local(fe, "DataSource"), Local(fe, "DataField")));
            }
        }
        return new ExtractedView(name, label, query, file, fields);
    }

    // -------- data entities --------

    private static ExtractedDataEntity? ParseDataEntity(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var fields = new List<ExtractedDataEntityField>();
        var fieldsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Fields");
        if (fieldsContainer is not null)
        {
            foreach (var fe in fieldsContainer.Elements())
            {
                var fn = Local(fe, "Name");
                if (string.IsNullOrEmpty(fn)) continue;
                var mand = string.Equals(Local(fe, "IsMandatory"), "Yes", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Local(fe, "Mandatory"), "Yes", StringComparison.OrdinalIgnoreCase);
                var ro = string.Equals(Local(fe, "AllowEdit"), "No", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(Local(fe, "IsReadOnly"), "Yes", StringComparison.OrdinalIgnoreCase);
                fields.Add(new ExtractedDataEntityField(fn!, Local(fe, "DataSource"), Local(fe, "DataField"), mand, ro));
            }
        }
        return new ExtractedDataEntity(
            name,
            Local(root, "PublicEntityName"),
            Local(root, "PublicCollectionName"),
            Local(root, "DataManagementStagingTable"),
            Local(root, "Query"),
            Local(root, "Label"),
            file,
            fields)
        {
            DataSources = EntityDataSources(root),
        };
    }

    /// <summary>
    /// An entity's own data sources are under <c>&lt;ViewMetadata&gt;</c>, in the same
    /// <c>AxQuerySimple…DataSource</c> shape as a query's.
    /// </summary>
    private static List<ExtractedQueryDataSource> EntityDataSources(XElement root)
    {
        var ds = new List<ExtractedQueryDataSource>();
        var viewMetadata = root.Elements().FirstOrDefault(x => x.Name.LocalName == "ViewMetadata");
        if (viewMetadata is not null) CollectQueryDataSources(viewMetadata, parent: null, ds);
        return ds;
    }

    // -------- reports --------

    private static ExtractedReport? ParseReport(XDocument doc, string file, string kind)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var datasets = new List<ExtractedReportDataSet>();
        var dsContainer = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "DataSets");
        if (dsContainer is not null)
        {
            foreach (var ds in dsContainer.Elements())
            {
                var dsName = Local(ds, "Name");
                if (string.IsNullOrEmpty(dsName)) continue;
                // Query-backed DS has <Query> child; RDP has <DataSetProvider>/<Class>.
                var dsKind = Local(ds, "DataSetType")
                    ?? (!string.IsNullOrEmpty(Local(ds, "Query")) ? "Query"
                        : !string.IsNullOrEmpty(Local(ds, "Class")) ? "ReportDataProvider" : null);
                var target = Local(ds, "Query") ?? Local(ds, "Class");
                datasets.Add(new ExtractedReportDataSet(dsName!, dsKind, target));
            }
        }
        return new ExtractedReport(name, kind, file, datasets);
    }

    // -------- services --------

    private static ExtractedService? ParseService(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var cls = Local(root, "Class");
        var ops = new List<ExtractedServiceOperation>();
        // An AxService lists its operations in <ServiceOperations>. Only "Operations" was read
        // before, which no AxService file has, so no operation was ever indexed.
        var opsContainer = root.Elements().FirstOrDefault(x => x.Name.LocalName == "ServiceOperations")
                           ?? root.Descendants().FirstOrDefault(x => x.Name.LocalName == "Operations");
        if (opsContainer is not null)
        {
            foreach (var op in opsContainer.Elements())
            {
                var opName = Local(op, "Name");
                if (string.IsNullOrEmpty(opName)) continue;
                ops.Add(new ExtractedServiceOperation(opName!, Local(op, "Method") ?? Local(op, "MethodName")));
            }
        }
        return new ExtractedService(name, cls, file, ops);
    }

    private static ExtractedServiceGroup? ParseServiceGroup(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        var members = new List<string>();
        var container = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "Services");
        if (container is not null)
        {
            foreach (var s in container.Elements())
            {
                var sn = Local(s, "Service") ?? Local(s, "Name");
                if (!string.IsNullOrEmpty(sn)) members.Add(sn!);
            }
        }
        return new ExtractedServiceGroup(name, file, members);
    }

    // -------- workflow types --------

    private static ExtractedWorkflowType? ParseWorkflowType(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedWorkflowType(
            name,
            Local(root, "Category"),
            Local(root, "DocumentClass") ?? Local(root, "Document"),
            file);
    }

    // -------- maps --------

    /// <summary>
    /// Parses an AxMap XML file and returns the extracted map metadata.
    /// AxMap objects share a field layout across multiple tables and are
    /// commonly used for cross-module integration patterns in D365FO
    /// (e.g., <c>DirPartyAddress</c>, <c>LogisticsPostalAddress</c>).
    /// </summary>
    private static ExtractedMap? ParseMap(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);

        // Fields live in <Fields> → child elements whose local name is the field type
        var fieldsEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        var fields = new List<ExtractedMapField>();
        if (fieldsEl is not null)
        {
            foreach (var f in fieldsEl.Elements())
            {
                var fn = Local(f, "Name");
                if (string.IsNullOrEmpty(fn)) continue;
                // A map field is written <AxMapBaseField i:type="AxMapFieldEnum">: the concrete
                // type is the i:type, not the element name, which is the same for every field.
                var concrete = f.Attributes().FirstOrDefault(a => a.Name.LocalName == "type")?.Value ?? f.Name.LocalName;
                fields.Add(new ExtractedMapField(fn!, Local(f, "ExtendedDataType") ?? concrete, Local(f, "ExtendedDataType"), Local(f, "Label")));
            }
        }

        // Mapped tables live in <Mappings> → <AxTableMapping> → <MappingTable>
        var mappingsEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Mappings");
        var mappedTables = new List<string>();
        if (mappingsEl is not null)
        {
            foreach (var m in mappingsEl.Elements())
            {
                var tname = Local(m, "MappingTable") ?? Local(m, "Table");
                if (!string.IsNullOrEmpty(tname)) mappedTables.Add(tname!);
            }
        }

        return new ExtractedMap(name, Local(root, "Label"), file, fields)
        {
            MappedTables = mappedTables,
        };
    }

    // -------- v11: security policies --------

    // `ConstrainedTable` is the NoYes flag ("the primary table is constrained"); the table itself
    // is `PrimaryTable`. An omitted member stays null — the provider default applies, which this
    // offline read cannot know — rather than being guessed here.
    private static ExtractedSecurityPolicy? ParseSecurityPolicy(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedSecurityPolicy(
            name,
            PrimaryTable:     NullIfEmpty(Local(root, "PrimaryTable")),
            ConstrainedTable: NullIfEmpty(Local(root, "ConstrainedTable")),
            PolicyQuery:      NullIfEmpty(Local(root, "Query")),
            OperationType:    NullIfEmpty(Local(root, "Operation")),
            ContextType:      NullIfEmpty(Local(root, "ContextType")),
            ContextString:    NullIfEmpty(Local(root, "ContextString")),
            RoleName:         NullIfEmpty(Local(root, "RoleName")),
            Enabled:          NullIfEmpty(Local(root, "Enabled")),
            UseNotExistJoin:  NullIfEmpty(Local(root, "UseNotExistJoin")),
            SourcePath:       file)
        {
            ConstrainedTables = ParsePolicyConstrainedTables(root),
        };
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static IReadOnlyList<ExtractedPolicyConstrainedTable> ParsePolicyConstrainedTables(XElement parent)
    {
        var container = parent.Elements().FirstOrDefault(x => x.Name.LocalName == "ConstrainedTables");
        if (container is null) return Array.Empty<ExtractedPolicyConstrainedTable>();

        var nodes = new List<ExtractedPolicyConstrainedTable>();
        foreach (var node in container.Elements())
        {
            var nodeName = NullIfEmpty(Local(node, "Name"));
            if (nodeName is null) continue;
            var kind = node.Attributes().FirstOrDefault(a => a.Name.LocalName == "type")?.Value;
            var colon = kind?.IndexOf(':') ?? -1;
            if (colon >= 0) kind = kind![(colon + 1)..];
            nodes.Add(new ExtractedPolicyConstrainedTable(
                nodeName,
                NullIfEmpty(Local(node, "Constrained")),
                NullIfEmpty(Local(node, "TableRelation")),
                NullIfEmpty(kind) ?? node.Name.LocalName,
                ParsePolicyConstrainedTables(node)));
        }
        return nodes;
    }

    // -------- v11: configuration keys --------

    private static ExtractedConfigurationKey? ParseConfigurationKey(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedConfigurationKey(
            name,
            Label:       Local(root, "Label"),
            IsEnabled:   !string.Equals(Local(root, "IsEnabled"), "No", StringComparison.OrdinalIgnoreCase),
            ParentKey:   Local(root, "Parent") ?? Local(root, "ParentKey"),
            LicenseCode: Local(root, "LicenseCode"));
    }

    // -------- v11: tiles --------

    private static ExtractedTile? ParseTile(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedTile(
            name,
            MenuItemName: Local(root, "MenuItemName"),
            MenuItemType: Local(root, "MenuItemType"),
            Label:        Local(root, "Label"),
            TileType:     Local(root, "Type") ?? Local(root, "TileType"),
            SourcePath:   file);
    }

    // -------- v31: KPIs, aggregates, license codes, macros and resources --------

    /// <summary>The kinds read into <c>AotObjects</c>: registry kind, the label the index shows, and the detail to keep.</summary>
    private static readonly (string Kind, string Label, Func<XElement, string?> Detail)[] AotObjectKinds =
    [
        ("kpi", "Kpi", r => Local(r, "Measurement")),
        ("aggregatemeasurement", "AggregateMeasurement", r => JoinDistinct(r.Descendants()
            .Where(e => e.Name.LocalName == "AxMeasureGroup").Select(g => Local(g, "Table")))),
        ("aggregatedimension", "AggregateDimension", r => Local(r, "Table")),
        ("licensecode", "LicenseCode", r => Local(r, "Type")),
        ("macrodictionary", "MacroDictionary", _ => null),
        ("resource", "Resource", r => (Local(r, "TypeOfResource"), Local(r, "FileName")) switch
        {
            (null, null) => null,
            (var t, null) => t,
            (null, var f) => f,
            var (t, f) => $"{t}: {f}",
        }),
    ];

    private static string? JoinDistinct(IEnumerable<string?> values)
    {
        var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return list.Count == 0 ? null : string.Join(", ", list);
    }

    private static ExtractedAotObject? ParseAotObject(XDocument doc, string file, string kind, Func<XElement, string?> detail)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedAotObject(kind, name, Local(root, "Label"), detail(root), file);
    }

    // -------- v11: workspaces --------

    private static ExtractedWorkspace? ParseWorkspace(XDocument doc, string file)
    {
        var root = doc.Root;
        if (root is null) return null;
        var name = Local(root, "Name") ?? Path.GetFileNameWithoutExtension(file);
        return new ExtractedWorkspace(name, Local(root, "Label"), file);
    }

    // -------- v11: business events derived from classes --------

    private static readonly System.Text.RegularExpressions.Regex ClassStrRx =
        new(@"classStr\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex QuotedStringRx =
        new(@"""([^""\\]*(?:\\.[^""\\]*)*)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static List<ExtractedBusinessEvent> DeriveBusinessEvents(IReadOnlyList<ExtractedClass> classes)
    {
        var result = new List<ExtractedBusinessEvent>();
        foreach (var cls in classes)
        {
            if (!string.Equals(cls.Extends, "BusinessEventsBase", StringComparison.OrdinalIgnoreCase))
                continue;

            var attr = cls.Attributes.FirstOrDefault(a =>
                a.MethodName is null &&
                string.Equals(a.AttributeName, "BusinessEvents", StringComparison.OrdinalIgnoreCase));

            string? contractClass = null;
            string? category = null;

            if (attr is not null)
            {
                var classStrMatches = ClassStrRx.Matches(attr.RawArgs ?? string.Empty);
                // First classStr() is the event class itself; second is the contract class.
                if (classStrMatches.Count >= 2)
                    contractClass = classStrMatches[1].Groups[1].Value;

                var quotedMatches = QuotedStringRx.Matches(attr.RawArgs ?? string.Empty);
                // First quoted string is the category label.
                if (quotedMatches.Count >= 1)
                    category = quotedMatches[0].Groups[1].Value;
            }

            result.Add(new ExtractedBusinessEvent(cls.Name, category, contractClass, cls.SourcePath));
        }
        return result;
    }
}
