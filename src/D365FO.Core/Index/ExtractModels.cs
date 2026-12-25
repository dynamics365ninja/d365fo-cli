namespace D365FO.Core.Index;

/// <summary>
/// In-memory bundle of one model's extracted metadata. Produced by the
/// <see cref="Extract.MetadataExtractor"/> and consumed by
/// <see cref="MetadataRepository.ApplyExtract(ExtractBatch)"/>.
/// </summary>
public sealed record ExtractBatch(
    string Model,
    string? Publisher,
    string? Layer,
    bool IsCustom,
    IReadOnlyList<ExtractedTable> Tables,
    IReadOnlyList<ExtractedClass> Classes,
    IReadOnlyList<ExtractedEdt> Edts,
    IReadOnlyList<ExtractedEnum> Enums,
    IReadOnlyList<ExtractedMenuItem> MenuItems,
    IReadOnlyList<ExtractedCoc> CocExtensions,
    IReadOnlyList<ExtractedLabel> Labels)
{
    public IReadOnlyList<ExtractedForm> Forms { get; init; } = Array.Empty<ExtractedForm>();
    public IReadOnlyList<ExtractedObjectExtension> Extensions { get; init; } = Array.Empty<ExtractedObjectExtension>();
    public IReadOnlyList<ExtractedEventSubscriber> EventSubscribers { get; init; } = Array.Empty<ExtractedEventSubscriber>();
    public IReadOnlyList<ExtractedSecurityRole> Roles { get; init; } = Array.Empty<ExtractedSecurityRole>();
    public IReadOnlyList<ExtractedSecurityDuty> Duties { get; init; } = Array.Empty<ExtractedSecurityDuty>();
    public IReadOnlyList<ExtractedSecurityPrivilege> Privileges { get; init; } = Array.Empty<ExtractedSecurityPrivilege>();
    /// <summary>AxSecurityRoleExtension and AxSecurityDutyExtension objects of the model (v26).</summary>
    public IReadOnlyList<ExtractedSecurityExtension> SecurityExtensions { get; init; } = Array.Empty<ExtractedSecurityExtension>();
    public IReadOnlyList<ExtractedQuery> Queries { get; init; } = Array.Empty<ExtractedQuery>();
    public IReadOnlyList<ExtractedView> Views { get; init; } = Array.Empty<ExtractedView>();
    public IReadOnlyList<ExtractedDataEntity> DataEntities { get; init; } = Array.Empty<ExtractedDataEntity>();
    public IReadOnlyList<ExtractedReport> Reports { get; init; } = Array.Empty<ExtractedReport>();
    public IReadOnlyList<ExtractedService> Services { get; init; } = Array.Empty<ExtractedService>();
    public IReadOnlyList<ExtractedServiceGroup> ServiceGroups { get; init; } = Array.Empty<ExtractedServiceGroup>();
    public IReadOnlyList<ExtractedWorkflowType> WorkflowTypes { get; init; } = Array.Empty<ExtractedWorkflowType>();
    public IReadOnlyList<string> Dependencies { get; init; } = Array.Empty<string>();
    /// <summary>AxMap objects found in the model's AxMap folder.</summary>
    public IReadOnlyList<ExtractedMap> Maps { get; init; } = Array.Empty<ExtractedMap>();
    // v17: where each indexed .label.txt physically lives (per file+language),
    // so label search/resolve can confirm a hit against the disk.
    public IReadOnlyList<ExtractedLabelFile> LabelFiles { get; init; } = Array.Empty<ExtractedLabelFile>();
    // v28: the label tokens each XML file uses, as `labels audit` reads them. Recorded with the
    // method bodies (--index-source) and null otherwise, which clears the model's rows.
    public IReadOnlyList<LabelAudit.FileUses>? LabelUses { get; init; }

    // v11 additions
    public IReadOnlyList<ExtractedBusinessEvent>    BusinessEvents    { get; init; } = Array.Empty<ExtractedBusinessEvent>();
    public IReadOnlyList<ExtractedSecurityPolicy>   SecurityPolicies  { get; init; } = Array.Empty<ExtractedSecurityPolicy>();
    public IReadOnlyList<ExtractedConfigurationKey> ConfigurationKeys { get; init; } = Array.Empty<ExtractedConfigurationKey>();
    public IReadOnlyList<ExtractedTile>             Tiles             { get; init; } = Array.Empty<ExtractedTile>();
    public IReadOnlyList<ExtractedWorkspace>        Workspaces        { get; init; } = Array.Empty<ExtractedWorkspace>();
    /// <summary>v31: KPIs, aggregate measurements and dimensions, license codes, macro dictionaries and resources.</summary>
    public IReadOnlyList<ExtractedAotObject>        AotObjects        { get; init; } = Array.Empty<ExtractedAotObject>();

    public static ExtractBatch Empty(string model) => new(
        model, null, null, false,
        Array.Empty<ExtractedTable>(),
        Array.Empty<ExtractedClass>(),
        Array.Empty<ExtractedEdt>(),
        Array.Empty<ExtractedEnum>(),
        Array.Empty<ExtractedMenuItem>(),
        Array.Empty<ExtractedCoc>(),
        Array.Empty<ExtractedLabel>());
}

public sealed record ExtractedTable(string Name, string? Label, string? SourcePath, IReadOnlyList<ExtractedTableField> Fields)
{
    public IReadOnlyList<ExtractedTableRelation> Relations { get; init; } = Array.Empty<ExtractedTableRelation>();
    public IReadOnlyList<ExtractedTableIndex> Indexes { get; init; } = Array.Empty<ExtractedTableIndex>();
    public IReadOnlyList<ExtractedTableDeleteAction> DeleteActions { get; init; } = Array.Empty<ExtractedTableDeleteAction>();
    public IReadOnlyList<ExtractedMethod> Methods { get; init; } = Array.Empty<ExtractedMethod>();
    // v11 gap-fill properties
    public string? SaveDataPerCompany { get; init; }
    public string? CacheLookup { get; init; }
    public bool OccEnabled { get; init; }
    public string? ValidTimeStateFieldType { get; init; }
    public string? TableExtends { get; init; }
    public string? AOSAuthorization { get; init; }
    public string? FormRef { get; init; }
    public string? ListPageRef { get; init; }
    public bool SystemTable { get; init; }
    // v14 property-stats inputs (mined, not persisted on Tables)
    public string? TableGroup { get; init; }
    public string? ClusteredIndex { get; init; }
}
// EnumType: the enum of an AxTableFieldEnum. The AOT writes it whether or not the field also has an EDT.
public sealed record ExtractedTableField(string Name, string? Type, string? EdtName, string? Label, bool Mandatory, string? EnumType = null);
public sealed record ExtractedTableRelation(string? Name, string RelatedTable, string? Cardinality, string? RelationshipType)
{
    /// <summary>v32: the relation's <c>OnDelete</c> (None, Cascade, Restricted, CascadeRestricted), or null when unset.</summary>
    public string? OnDelete { get; init; }
}
public sealed record ExtractedTableIndex(string Name, bool AllowDuplicates, bool AlternateKey, IReadOnlyList<string> Fields);
public sealed record ExtractedTableDeleteAction(string? Name, string RelatedTable, string? DeleteAction);

public sealed record ExtractedClass(string Name, string? Extends, bool IsAbstract, bool IsFinal, string? SourcePath, IReadOnlyList<ExtractedMethod> Methods, string? Declaration = null)
{
    public IReadOnlyList<ExtractedClassAttribute> Attributes { get; init; } = Array.Empty<ExtractedClassAttribute>();
    // v12 class-level lint flags
    public bool IsRunBaseBatch { get; init; }
    /// <summary>
    /// The class can be sent to batch: it has no <c>canGoBatch()</c> override, or one that does
    /// not just return false (<c>RunBaseBatch.canGoBatch()</c> returns true).
    /// </summary>
    public bool HasCanGoBatch { get; init; } = true;
    public bool HasPublicInstanceFields { get; init; }
}
public sealed record ExtractedMethod(string Name, string? Signature, string? ReturnType, bool IsStatic,
    bool HasDocComment = false, bool HasTodayCall = false, bool HasDoInsertOrUpdate = false,
    // v12 method-level lint flags
    bool HasInsertInLoop = false, bool HasNestedSelect = false, bool HasForceLiterals = false,
    bool HasTryCatchInTts = false,
    // v12 table-method-only flag
    bool IsEmptyOverride = false)
{
    /// <summary>
    /// The body calls <c>next &lt;name&gt;(</c>, outside comments and strings: in an
    /// <c>[ExtensionOf]</c> class that makes the method a Chain of Command wrapper.
    /// </summary>
    public bool CallsNext { get; init; }

    /// <summary>
    /// v15: Raw X++ source of the method body. Transient — only populated when
    /// the extractor runs with source capture enabled (<c>index extract
    /// --index-source</c>) and consumed by <c>ApplyExtract</c> to feed the
    /// <c>MethodSourceFts</c> index. Never persisted as a column; null otherwise.
    /// </summary>
    public string? Body { get; init; }
}
public sealed record ExtractedClassAttribute(string? MethodName, string AttributeName, string RawArgs);
public sealed record ExtractedEventSubscriber(
    string SubscriberClass,
    string SubscriberMethod,
    string SourceKind,
    string SourceObject,
    string? SourceMember,
    string? EventType);

public sealed record ExtractedEdt(string Name, string? Extends, string? BaseType, string? Label, int? StringSize)
{
    // v11 gap-fill properties
    public string? ReferenceTable { get; init; }
    /// <summary>The field of <see cref="ReferenceTable"/> the reference joins on (v23).</summary>
    public string? ReferenceField { get; init; }
    public string? FormHelp { get; init; }
    public string? AnalysisUsage { get; init; }
    public string? EnumType { get; init; }
}
public sealed record ExtractedEnum(string Name, string? Label, IReadOnlyList<ExtractedEnumValue> Values);
public sealed record ExtractedEnumValue(string Name, int? Value, string? Label);
public sealed record ExtractedMenuItem(string Name, string Kind, string? Object, string? ObjectType, string? Label);
/// <param name="TargetClass">The object the extension class extends: the first argument of its
/// <c>[ExtensionOf(…Str(…))]</c> (the form, for a data source or control wrapper).</param>
/// <param name="TargetMethod">The method the extension class declares. Null on the one row of an
/// extension class that declares no method.</param>
/// <param name="ExtensionClass">The extension class.</param>
/// <param name="TargetKind">The intrinsic's kind, lower-case (<c>class</c>, <c>table</c>,
/// <c>form</c>, <c>formdatasource</c>, <c>formdatafield</c>, <c>formcontrol</c>,
/// <c>dataentityview</c>, …). Null when the target was inferred from the class name.</param>
/// <param name="TargetElement">The element inside the target the further arguments name: the
/// data source or control, or <c>DataSource.Field</c>. Null for a whole-object extension.</param>
public sealed record ExtractedCoc(string TargetClass, string? TargetMethod, string ExtensionClass,
    string? TargetKind = null, string? TargetElement = null)
{
    /// <summary>
    /// v30: the method calls <c>next</c>, so it wraps the target's method. False for a method the
    /// extension adds, and for the row of a class with no method.
    /// </summary>
    public bool Wraps { get; init; }
}
public sealed record ExtractedLabel(string File, string Language, string Key, string? Value);

/// <summary>One physical <c>.label.txt</c> the extractor read: its logical file id, language, and disk path.</summary>
public sealed record ExtractedLabelFile(string File, string Language, string SourcePath);

/// <summary>A D365FO AxMap object — a shared field template mapped onto multiple tables.</summary>
public sealed record ExtractedMap(string Name, string? Label, string? SourcePath, IReadOnlyList<ExtractedMapField> Fields)
{
    /// <summary>Method bodies, transient like <see cref="ExtractedForm.MethodBodies"/>.</summary>
    public IReadOnlyList<D365FO.Core.Extract.FormMethodSource.Member> MethodBodies { get; init; }
        = Array.Empty<D365FO.Core.Extract.FormMethodSource.Member>();

    /// <summary>Names of the tables that implement this map.</summary>
    public IReadOnlyList<string> MappedTables { get; init; } = Array.Empty<string>();
}
/// <summary>A field on an <see cref="ExtractedMap"/>.</summary>
public sealed record ExtractedMapField(string Name, string? Type, string? EdtName, string? Label);

public sealed record ExtractedForm(string Name, string? SourcePath, IReadOnlyList<ExtractedFormDataSource> DataSources)
{
    /// <summary>v8: <c>&lt;Design&gt;&lt;Pattern&gt;</c> — null when the form has no Microsoft pattern applied.</summary>
    public string? Pattern { get; init; }
    public string? PatternVersion { get; init; }
    public string? Style { get; init; }
    public string? TitleDataSource { get; init; }
    /// <summary>
    /// Method bodies of the form, its data sources, their fields and its controls, named by
    /// <see cref="D365FO.Core.Extract.FormMethodSource"/>. Transient like
    /// <see cref="ExtractedMethod.Body"/>: only filled when source capture is on, and consumed by
    /// <c>ApplyExtract</c> to feed <c>MethodSourceFts</c>.
    /// </summary>
    public IReadOnlyList<D365FO.Core.Extract.FormMethodSource.Member> MethodBodies { get; init; }
        = Array.Empty<D365FO.Core.Extract.FormMethodSource.Member>();
}
public sealed record ExtractedFormDataSource(string Name, string? Table)
{
    public string? JoinSource { get; init; }
}

public sealed record ExtractedObjectExtension(string Kind, string TargetName, string ExtensionName, string? SourcePath)
{
    /// <summary>Fields added by an AxTableExtension (empty for other kinds).</summary>
    public IReadOnlyList<ExtractedTableField> AddedFields { get; init; } = Array.Empty<ExtractedTableField>();
    /// <summary>Relations added by an AxTableExtension (empty for other kinds).</summary>
    public IReadOnlyList<ExtractedTableRelation> AddedRelations { get; init; } = Array.Empty<ExtractedTableRelation>();
}

public sealed record ExtractedSecurityRole(
    string Name,
    string? Label,
    IReadOnlyList<string> Duties,
    IReadOnlyList<string> Privileges);

public sealed record ExtractedSecurityDuty(
    string Name,
    string? Label,
    IReadOnlyList<string> Privileges);

public sealed record ExtractedSecurityPrivilege(
    string Name,
    string? Label,
    IReadOnlyList<ExtractedSecurityEntryPoint> EntryPoints);

/// <summary>
/// An AxSecurityRoleExtension (<paramref name="Kind"/> <c>Role</c>) or AxSecurityDutyExtension
/// (<c>Duty</c>): the duties and privileges it adds to <paramref name="Target"/>.
/// </summary>
public sealed record ExtractedSecurityExtension(
    string Kind,
    string Name,
    string Target,
    IReadOnlyList<string> Duties,
    IReadOnlyList<string> Privileges);

public sealed record ExtractedSecurityEntryPoint(
    string ObjectName,
    string? ObjectType,
    string? ObjectChild,
    string? AccessLevel);

public sealed record ExtractedQuery(string Name, string? SourcePath, IReadOnlyList<ExtractedQueryDataSource> DataSources);
public sealed record ExtractedQueryDataSource(string Name, string? Table, string? JoinMode, string? ParentDs);

public sealed record ExtractedView(string Name, string? Label, string? QueryName, string? SourcePath, IReadOnlyList<ExtractedViewField> Fields)
{
    /// <summary>Method bodies, transient like <see cref="ExtractedForm.MethodBodies"/>.</summary>
    public IReadOnlyList<D365FO.Core.Extract.FormMethodSource.Member> MethodBodies { get; init; }
        = Array.Empty<D365FO.Core.Extract.FormMethodSource.Member>();
}
public sealed record ExtractedViewField(string Name, string? DataSource, string? DataField);

public sealed record ExtractedDataEntity(
    string Name,
    string? PublicEntityName,
    string? PublicCollectionName,
    string? StagingTable,
    string? QueryName,
    string? Label,
    string? SourcePath,
    IReadOnlyList<ExtractedDataEntityField> Fields)
{
    /// <summary>The data sources under <c>ViewMetadata</c>, a nested one with its parent.</summary>
    public IReadOnlyList<ExtractedQueryDataSource> DataSources { get; init; } = Array.Empty<ExtractedQueryDataSource>();

    /// <summary>Method bodies, transient like <see cref="ExtractedForm.MethodBodies"/>.</summary>
    public IReadOnlyList<D365FO.Core.Extract.FormMethodSource.Member> MethodBodies { get; init; }
        = Array.Empty<D365FO.Core.Extract.FormMethodSource.Member>();
}
public sealed record ExtractedDataEntityField(string Name, string? DataSource, string? DataField, bool IsMandatory, bool IsReadOnly);

public sealed record ExtractedReport(string Name, string Kind, string? SourcePath, IReadOnlyList<ExtractedReportDataSet> DataSets);
public sealed record ExtractedReportDataSet(string Name, string? Kind, string? QueryOrClass);

public sealed record ExtractedService(string Name, string? Class, string? SourcePath, IReadOnlyList<ExtractedServiceOperation> Operations);
public sealed record ExtractedServiceOperation(string OperationName, string? MethodName);
public sealed record ExtractedServiceGroup(string Name, string? SourcePath, IReadOnlyList<string> Members);

public sealed record ExtractedWorkflowType(string Name, string? Category, string? DocumentClass, string? SourcePath);

// ---- v11 extract records ------------------------------------------------

/// <summary>A D365FO Business Event (class extending BusinessEventsBase).</summary>
public sealed record ExtractedBusinessEvent(
    string Name,
    string? Category,
    string? ContractClass,
    string? SourcePath);

/// <summary>
/// An AxSecurityPolicy (XDS row-level security policy).
/// </summary>
/// <remarks>
/// <c>ConstrainedTable</c> is the <c>NoYes</c> flag ("the primary table is constrained"), not a
/// table name — the table is <c>PrimaryTable</c>. Every property the source file omits is
/// <c>null</c> (meaning "the metadata provider's default applies"), never a guessed default.
/// </remarks>
public sealed record ExtractedSecurityPolicy(
    string Name,
    string? PrimaryTable,
    string? ConstrainedTable,
    string? PolicyQuery,
    string? OperationType,
    string? ContextType,
    string? ContextString,
    string? RoleName,
    string? Enabled,
    string? UseNotExistJoin,
    string? SourcePath)
{
    /// <summary>The <c>ConstrainedTables</c> tree, in document order.</summary>
    public IReadOnlyList<ExtractedPolicyConstrainedTable> ConstrainedTables { get; init; } =
        Array.Empty<ExtractedPolicyConstrainedTable>();
}

/// <summary>One node of a policy's <c>ConstrainedTables</c> tree.</summary>
/// <param name="Name">Table or entity the policy reaches.</param>
/// <param name="Constrained"><c>Yes</c>/<c>No</c> as written, or null when omitted.</param>
/// <param name="TableRelation">Relation used to reach this node, when present.</param>
/// <param name="Kind">The element's <c>i:type</c> (local name), when present.</param>
/// <param name="Children">Nodes reached through this one.</param>
public sealed record ExtractedPolicyConstrainedTable(
    string Name,
    string? Constrained,
    string? TableRelation,
    string? Kind,
    IReadOnlyList<ExtractedPolicyConstrainedTable> Children);

/// <summary>An AxConfigurationKey gating feature availability.</summary>
public sealed record ExtractedConfigurationKey(
    string Name,
    string? Label,
    bool IsEnabled,
    string? ParentKey,
    string? LicenseCode);

/// <summary>An AxTile used in navigation tile panels.</summary>
public sealed record ExtractedTile(
    string Name,
    string? MenuItemName,
    string? MenuItemType,
    string? Label,
    string? TileType,
    string? SourcePath);

/// <summary>
/// v31: an object of a kind the index keeps only by name: <c>Kpi</c>, <c>AggregateMeasurement</c>,
/// <c>AggregateDimension</c>, <c>LicenseCode</c>, <c>MacroDictionary</c> or <c>Resource</c>.
/// <paramref name="Detail"/> is the one property worth showing in a list: a KPI's measurement,
/// the tables a measurement or dimension reads, a license code's type, a resource's type and file.
/// </summary>
public sealed record ExtractedAotObject(
    string Kind,
    string Name,
    string? Label,
    string? Detail,
    string? SourcePath);

/// <summary>An AxWorkspace navigation descriptor.</summary>
public sealed record ExtractedWorkspace(
    string Name,
    string? Label,
    string? SourcePath);

public sealed record ExtractCounts(
    long Models,
    long Tables,
    long Fields,
    long Classes,
    long Methods,
    long Edts,
    long Enums,
    long MenuItems,
    long Labels,
    long Coc)
{
    public long Forms { get; init; }
    public long Extensions { get; init; }
    public long EventSubscribers { get; init; }
    public long Relations { get; init; }
    public long Roles { get; init; }
    public long Duties { get; init; }
    public long Privileges { get; init; }
    public long Queries { get; init; }
    public long Views { get; init; }
    public long DataEntities { get; init; }
    public long Reports { get; init; }
    public long Services { get; init; }
    public long WorkflowTypes { get; init; }
}
