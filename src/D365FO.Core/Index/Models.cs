namespace D365FO.Core.Index;

/// <summary>Minimal record types returned by the metadata repository.</summary>
public sealed record ModelInfo(long ModelId, string Name, string? Publisher, string? Layer, bool IsCustom);

public sealed record ModelDependencies(ModelInfo Model, IReadOnlyList<string> DependsOn, IReadOnlyList<string> DependedBy);

/// <summary>Per-model counters for <c>d365fo stats</c>.</summary>
public sealed record PerModelStat(
    string Model, bool IsCustom,
    long Tables, long Classes, long Edts, long Enums,
    long MenuItems, long Forms, long Extensions, long Coc, long Labels);

/// <summary>Top-N table by field count.</summary>
public sealed record TopTableStat(string Name, string Model, long FieldCount);

/// <summary>Top-N class by method count.</summary>
public sealed record TopClassStat(string Name, string Model, long MethodCount);

/// <summary>Top-N Chain-of-Command target class by extension count.</summary>
public sealed record TopCocStat(string Target, long ExtensionCount);

/// <summary>Aggregate roll-up used by <c>d365fo stats</c>.</summary>
public sealed record IndexStats(
    IReadOnlyList<PerModelStat> PerModel,
    IReadOnlyList<TopTableStat> TopTables,
    IReadOnlyList<TopClassStat> TopClasses,
    IReadOnlyList<TopCocStat> TopCocTargets);

/// <summary>Finding from <c>d365fo lint</c>.</summary>
public sealed record LintHit(string TargetName, string Model, string? Detail);

/// <summary>One row of <c>_ExtractionRuns</c> (see ROADMAP §1.3).</summary>
public sealed record ExtractionRunRow(
    long RunId,
    string StartedUtc,
    string Model,
    long ElapsedMs,
    long Tables,
    long Classes,
    long Edts,
    long Enums,
    long Labels,
    bool IsCustom);


public sealed record TableInfo(
    long TableId,
    string Name,
    string Model,
    string? Label,
    string? SourcePath,
    string? SaveDataPerCompany = null,
    string? CacheLookup = null,
    bool OccEnabled = false,
    string? ValidTimeStateFieldType = null,
    string? TableExtends = null,
    string? AOSAuthorization = null,
    string? FormRef = null,
    string? ListPageRef = null,
    bool SystemTable = false);

/// <param name="Name">Field name.</param>
/// <param name="Type">"ExtendedDataType" for an EDT-typed field, as the extractor records it.</param>
/// <param name="EdtName">The field's EDT.</param>
/// <param name="Label">The field's label token.</param>
/// <param name="Mandatory">The field is mandatory.</param>
/// <param name="EnumType">The enum of a field typed directly by an enum (<c>AxTableFieldEnum</c> with
/// <c>&lt;EnumType&gt;</c>, no EDT). Null for an EDT-typed field, and in an index older than schema v25.</param>
public sealed record TableFieldInfo(
    string Name,
    string? Type,
    string? EdtName,
    string? Label,
    bool Mandatory,
    string? EnumType = null);

/// <summary>
/// A table that has a field whose name or EDT matches a lookup — used by
/// <see cref="MetadataRepository.FindTablesByField"/> to answer "which tables
/// contain field X" precisely (as opposed to relation-based heuristics).
/// <para>
/// <see cref="Source"/> is <c>"base"</c> when the field is declared on the base
/// table (<c>TableFields</c>) and <c>"extension"</c> when it is added by an
/// <c>AxTableExtension</c> (<c>ExtensionFields</c>). Extension-added fields land
/// on the same physical SQL column as base fields, so both must be returned to
/// reconcile with a direct database column query. <see cref="ExtensionName"/>
/// names the owning extension for <c>"extension"</c> rows and is null otherwise.
/// </para>
/// </summary>
public sealed record TableFieldMatch(
    string TableName,
    string Model,
    string FieldName,
    string? Type,
    string? EdtName,
    bool Mandatory,
    string Source = "base",
    string? ExtensionName = null);

public sealed record TableDetails(
    TableInfo Table,
    IReadOnlyList<TableFieldInfo> Fields,
    IReadOnlyList<RelationInfo> Relations,
    IReadOnlyList<TableMethodInfo> Methods,
    IReadOnlyList<TableIndexInfo> Indexes,
    IReadOnlyList<TableDeleteActionInfo> DeleteActions);

public sealed record ClassInfo(
    long ClassId,
    string Name,
    string Model,
    string? Extends,
    bool IsAbstract,
    bool IsFinal,
    string? SourcePath);

public sealed record MethodInfo(
    string Name,
    string? Signature,
    string? ReturnType,
    bool IsStatic)
{
    /// <summary>
    /// The access modifier the signature declares: <c>public</c>, <c>protected</c>, <c>private</c>
    /// or <c>internal</c>; <c>public</c> when it declares none, as X++ treats it.
    /// </summary>
    public string Access => D365FO.Core.Analysis.MethodShape.AccessOf(Signature);

    /// <summary>
    /// Class the method is actually declared on. Null for methods declared on the
    /// class being inspected; set only on entries in
    /// <see cref="ClassDetails.InheritedMethods"/>.
    /// </summary>
    /// <remarks>
    /// Deliberately a property rather than a positional parameter: the queries that
    /// materialize <see cref="MethodInfo"/> through Dapper select only the four
    /// positional columns, and Dapper requires a constructor matching the projection
    /// exactly. Inherited entries are constructed in code instead.
    /// </remarks>
    public string? DeclaringClass { get; init; }
}

/// <param name="Class">Header row for the class itself.</param>
/// <param name="Methods">Methods declared on the class itself.</param>
/// <param name="InheritedMethods">
/// Methods reachable through the <c>extends</c> chain but not redeclared locally,
/// nearest base class first, each stamped with its <c>DeclaringClass</c>. Empty when
/// the class has no base, when the base is outside the index, or when every base
/// method is overridden. Kept separate from <see cref="Methods"/> so callers can
/// still tell "this class defines it" from "it inherits it".
/// </param>
public sealed record ClassDetails(
    ClassInfo Class,
    IReadOnlyList<MethodInfo> Methods,
    IReadOnlyList<MethodInfo> InheritedMethods);

public sealed record EdtInfo(
    string Name,
    string Model,
    string? Extends,
    string? BaseType,
    string? Label,
    long? StringSize,
    string? ReferenceTable = null,
    string? FormHelp = null,
    string? AnalysisUsage = null,
    string? EnumType = null,
    string? ReferenceField = null);

public sealed record EnumInfo(string Name, string Model, string? Label);

public sealed record EnumValueInfo(string Name, long? Value, string? Label);

public sealed record EnumDetails(EnumInfo Enum, IReadOnlyList<EnumValueInfo> Values);

public sealed record LabelMatch(string File, string Language, string Key, string? Value);

/// <summary>A method-body full-text hit from the opt-in <c>MethodSourceFts</c> index.</summary>
/// <summary>One object's declaration of a method, from the index.</summary>
/// <param name="Owner">Declaring object.</param>
/// <param name="OwnerKind">class | table.</param>
/// <param name="Model">Model the declaring object belongs to.</param>
/// <param name="Signature">Signature as extracted, or null when the extractor captured none.</param>
public sealed record MethodDeclaration(string Owner, string OwnerKind, string Model, string? Signature);

/// <summary>One model as a method-body search sees it: custom or not, and how much of it is in the source index.</summary>
/// <param name="Name">Model name.</param>
/// <param name="IsCustom">Extracted as a custom model (<c>Models.IsCustom</c>).</param>
/// <param name="Level">A <see cref="SourceIndexLevel"/> value.</param>
public sealed record ModelSourceState(string Name, bool IsCustom, int Level);

public sealed record MethodSourceMatch(
    string Kind,
    string ObjectName,
    string MethodName,
    string Model,
    string? SourcePath,
    string? Snippet)
{
    /// <summary>The method's source, returned only for a method of the name asked for with it.</summary>
    public string? Body { get; init; }
}

public sealed record MenuItemInfo(
    string Name,
    string Kind,
    string? Object,
    string? ObjectType,
    string? Label,
    string Model)
{
    /// <summary>
    /// True when the AOT XML carries no <c>ObjectType</c> element and <see cref="ObjectType"/>
    /// is the platform default, <c>Form</c>.
    /// </summary>
    public bool ObjectTypeIsDefault { get; init; }
}

public sealed record RelationInfo(string FromTable, string ToTable, string? Cardinality, string? RelationName);

/// <param name="TargetClass">The object the extension class extends (the form, for a data source or control wrapper).</param>
/// <param name="TargetMethod">The method the extension class declares. Null on the one row of an
/// extension class that declares no method (v30).</param>
/// <param name="ExtensionClass">The extension class.</param>
/// <param name="Model">The model the extension class is in.</param>
/// <param name="TargetKind">What the extension class extends: <c>class</c>, <c>table</c>,
/// <c>form</c>, <c>formdatasource</c>, <c>formdatafield</c>, <c>formcontrol</c>, … Null for a row
/// inferred from the class name, or extracted before schema v29.</param>
/// <param name="TargetElement">The data source or control inside the target, or null.</param>
/// <param name="Wraps">v30: true when the method calls <c>next</c> (a CoC wrapper), false for a
/// method the extension adds and for a class with no method. Null for a row extracted before v30.</param>
public sealed record CocExtensionInfo(
    string TargetClass,
    string? TargetMethod,
    string ExtensionClass,
    string Model,
    string? TargetKind = null,
    string? TargetElement = null,
    bool? Wraps = null);

/// <param name="ObjectName">Secured AOT object the coverage was computed for.</param>
/// <param name="ObjectType">Kind of that object (Table, Form, Menuitem, …).</param>
/// <param name="Routes">Role → duty → privilege → entry-point paths that grant access.</param>
/// <param name="RowLevel">
/// Record-level (XDS) coverage. Reported explicitly — including when it cannot be
/// determined — rather than left out, so an absent section is never mistaken for
/// "this table is unconstrained".
/// </param>
public sealed record SecurityCoverage(
    string ObjectName,
    string ObjectType,
    IReadOnlyList<SecurityRoute> Routes,
    RowLevelSecurityCoverage RowLevel);

/// <param name="State">
/// One of:
/// <list type="bullet">
/// <item><c>Constrained</c> — at least one enabled AxSecurityPolicy constrains the table, as
/// its primary table or as a constrained node of its tree; see <paramref name="Policies"/>.</item>
/// <item><c>NotConstrained</c> — the index holds full-shape evidence for every policy and none
/// of them constrains this table. Policies that only pass through the table, or are disabled,
/// are still listed but do not make it Constrained.</item>
/// <item><c>Unknown</c> — the evidence cannot prove either answer: the index holds no security
/// policies, or some were indexed before the policy shape was captured. See
/// <paramref name="Note"/>; re-run <c>d365fo index refresh</c>.</item>
/// <item><c>NotApplicable</c> — XDS constrains tables; the queried object is not
/// one.</item>
/// </list>
/// </param>
/// <param name="Policies">
/// Policies that apply to the table (declared on it or reaching it through their tree), each
/// stamped with how it applies and whether it is in force. Empty when none match.
/// </param>
/// <param name="Evidence"><c>Complete</c> or <c>Incomplete</c>; see <paramref name="State"/>.</param>
/// <param name="Note">Human-readable reason when the evidence is incomplete.</param>
public sealed record RowLevelSecurityCoverage(
    string State,
    IReadOnlyList<SecurityPolicyInfo> Policies,
    string Evidence = "Complete",
    string? Note = null)
{
    /// <summary>Indexed policies written before the policy shape was captured; they cannot be matched to a table.</summary>
    public int LegacyPolicies { get; init; }
}

public sealed record SecurityRoute(string Role, string? Duty, string? Privilege, string? EntryPoint);

public sealed record ObjectExtensionInfo(string Kind, string TargetName, string ExtensionName, string Model, string? SourcePath);

public sealed record EventSubscriberInfo(
    string SubscriberClass,
    string SubscriberMethod,
    string SourceKind,
    string SourceObject,
    string? SourceMember,
    string? EventType,
    string Model);

public sealed record FormInfo(long FormId, string Name, string Model, string? SourcePath);
public sealed record FormDataSourceInfo(string Name, string? TableName);
public sealed record FormDetails(FormInfo Form, IReadOnlyList<FormDataSourceInfo> DataSources);

// FormPatternRow / FormPatternSummary are exposed as classes (not positional
// records) because Dapper's record-constructor matcher misreads
// Microsoft.Data.Sqlite's COUNT(*) / COALESCE columns as byte[]. Property
// binding by name is robust regardless of the reported reader type.
public sealed class FormPatternRow
{
    public string Name { get; init; } = "";
    public string? Pattern { get; init; }
    public string? PatternVersion { get; init; }
    public string? Style { get; init; }
    public string? TitleDataSource { get; init; }
    public string Model { get; init; } = "";
    public string? SourcePath { get; init; }
    public string? PrimaryTable { get; init; }
    public long DataSourceCount { get; init; }
}

public sealed class FormPatternSummary
{
    public string Pattern { get; init; } = "";
    public long Count { get; init; }
}

public sealed record SecurityRoleDetails(
    string Name,
    string? Label,
    string Model,
    IReadOnlyList<string> Duties,
    IReadOnlyList<string> Privileges);

public sealed record SecurityDutyDetails(
    string Name,
    string? Label,
    string Model,
    IReadOnlyList<string> Privileges);

public sealed record SecurityPrivilegeDetails(
    string Name,
    string? Label,
    string Model,
    IReadOnlyList<SecurityEntryPointInfo> EntryPoints);

public sealed record SecurityEntryPointInfo(string ObjectName, string? ObjectType, string? ObjectChild, string? AccessLevel);

/// <summary>
/// What a bare security name turned out to be (<c>security any</c> /
/// <c>security_info(mode=any)</c>), so a caller who does not know the kind gets the
/// lookup it would have asked for instead of a usage error.
/// </summary>
/// <param name="Name">The name as asked.</param>
/// <param name="ResolvedAs">
/// <c>role</c>, <c>duty</c> or <c>privilege</c> when the name is a security artifact
/// (checked in that order), otherwise <c>coverage</c>.
/// </param>
/// <param name="Role">The role, when <paramref name="ResolvedAs"/> is <c>role</c>.</param>
/// <param name="Duty">The duty, when <paramref name="ResolvedAs"/> is <c>duty</c>.</param>
/// <param name="Privilege">The privilege, when <paramref name="ResolvedAs"/> is <c>privilege</c>.</param>
/// <param name="Coverage">
/// For <c>coverage</c>: one entry per way the object is secured — each entry-point
/// type it is granted under, each menu item that opens it, and the table itself for
/// record-level (XDS) coverage. Empty for an artifact.
/// </param>
/// <param name="AlsoMatched">
/// Other kinds the same name matched, so a caller can ask for them with the strict
/// command (<c>security duty</c>, <c>security coverage --type …</c>).
/// </param>
public sealed record SecurityLookup(
    string Name,
    string ResolvedAs,
    SecurityRoleDetails? Role,
    SecurityDutyDetails? Duty,
    SecurityPrivilegeDetails? Privilege,
    IReadOnlyList<SecurityCoverage> Coverage,
    IReadOnlyList<string> AlsoMatched);

public sealed record TableMethodInfo(string Name, string? Signature, string? ReturnType, bool IsStatic);
public sealed record TableIndexInfo(string Name, bool AllowDuplicates, bool AlternateKey, string? FieldsCsv);
public sealed record TableDeleteActionInfo(string? Name, string RelatedTable, string? DeleteAction);

public sealed record QueryInfo(long QueryId, string Name, string Model, string? SourcePath);
public sealed record QueryDataSourceInfo(string Name, string? TableName, string? JoinMode, string? ParentDs);
public sealed record QueryDetails(QueryInfo Query, IReadOnlyList<QueryDataSourceInfo> DataSources);

public sealed record ViewInfo(long ViewId, string Name, string Model, string? Label, string? QueryName, string? SourcePath);
public sealed record ViewFieldInfo(string Name, string? DataSource, string? DataField);
public sealed record ViewDetails(ViewInfo View, IReadOnlyList<ViewFieldInfo> Fields);

public sealed record DataEntityInfo(
    long EntityId,
    string Name,
    string Model,
    string? PublicEntityName,
    string? PublicCollectionName,
    string? StagingTable,
    string? QueryName,
    string? Label,
    string? SourcePath);
public sealed record DataEntityFieldInfo(string Name, string? DataSource, string? DataField, bool IsMandatory, bool IsReadOnly);
/// <remarks><c>MatchedOn</c> is the identifier the lookup matched: <c>name</c> (the AOT name),
/// <c>publicEntityName</c> or <c>publicCollectionName</c> (the OData entity set).</remarks>
public sealed record DataEntityDetails(DataEntityInfo Entity, IReadOnlyList<DataEntityFieldInfo> Fields, string MatchedOn = "name");

public sealed record ReportInfo(long ReportId, string Name, string? Kind, string Model, string? SourcePath);
public sealed record ReportDataSetInfo(string Name, string? Kind, string? QueryOrClass);
public sealed record ReportDetails(ReportInfo Report, IReadOnlyList<ReportDataSetInfo> DataSets);

public sealed record ServiceInfo(long ServiceId, string Name, string? Class, string Model, string? SourcePath);
public sealed record ServiceOperationInfo(string OperationName, string? MethodName);
public sealed record ServiceDetails(ServiceInfo Service, IReadOnlyList<ServiceOperationInfo> Operations);

public sealed record ServiceGroupInfo(long GroupId, string Name, string Model, string? SourcePath);
public sealed record ServiceGroupDetails(ServiceGroupInfo Group, IReadOnlyList<string> Members);

public sealed record WorkflowTypeInfo(string Name, string? Category, string? DocumentClass, string Model, string? SourcePath);

// ---- AxMap DTOs (v10) ---------------------------------------------------

/// <summary>Summary info about a D365FO AxMap object.</summary>
public sealed record MapInfo(long MapId, string Name, string Model, string? Label, string? SourcePath);

/// <summary>A field defined on an AxMap.</summary>
public sealed record MapFieldInfo(string Name, string? Type, string? EdtName, string? Label);

/// <summary>Full detail of an AxMap including fields and mapped tables.</summary>
public sealed record MapDetails(MapInfo Map, IReadOnlyList<MapFieldInfo> Fields, IReadOnlyList<string> MappedTables);

// ---- v11 DTOs -----------------------------------------------------------

public sealed record BusinessEventInfo(
    long Id,
    string Name,
    string? Category,
    string? ContractClass,
    string Model,
    string? SourcePath);

/// <summary>
/// An indexed AxSecurityPolicy. Flag properties are <c>Yes</c>/<c>No</c>/null, where null means
/// the source file omitted the member and the metadata provider's default applies — it is never
/// read as "off".
/// </summary>
/// <param name="Id">Index row id.</param>
/// <param name="Name">The policy's AOT name.</param>
/// <param name="PrimaryTable">The table the policy is declared on.</param>
/// <param name="ConstrainedTable">
/// The <c>NoYes</c> flag "the primary table is constrained" — not a table name.
/// </param>
/// <param name="PolicyQuery">The query that selects the rows the policy allows.</param>
/// <param name="OperationType">The operations the policy applies to, as stated in the source.</param>
/// <param name="ContextType">How the policy is activated (role, context string, ...).</param>
/// <param name="ContextString">The context string, when activated by one.</param>
/// <param name="RoleName">The role, when activated by role membership.</param>
/// <param name="Enabled">The <c>NoYes</c> enabled flag.</param>
/// <param name="UseNotExistJoin">The <c>NoYes</c> not-exists-join flag.</param>
/// <param name="ExtractVersion">
/// 0 for rows written before the policy shape was captured (their flags and tree are unknown),
/// 1 once the full shape is stored.
/// </param>
/// <param name="Model">The model that declares the policy.</param>
/// <param name="SourcePath">The policy's source XML file.</param>
public sealed record SecurityPolicyInfo(
    long Id,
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
    long ExtractVersion,
    string Model,
    string? SourcePath)
{
    /// <summary>The <c>ConstrainedTables</c> tree; filled in by the repository after the row read.</summary>
    public IReadOnlyList<PolicyConstrainedTableInfo> ConstrainedTables { get; init; } =
        Array.Empty<PolicyConstrainedTableInfo>();

    /// <summary>
    /// How this policy applies to the table coverage was asked about: <c>Primary</c> (declared on
    /// it), <c>Constrained</c> (a tree node it restricts), <c>Traversed</c> (a tree node it only
    /// passes through), <c>Referenced</c> (a tree node whose <c>Constrained</c> flag the source
    /// omitted, so the provider default decides). Null outside coverage results.
    /// </summary>
    public string? AppliesAs { get; init; }

    /// <summary>
    /// Whether this policy is in force for the queried table: it constrains the table and is not
    /// explicitly disabled. <c>null</c> means the source omitted a flag the answer depends on, so
    /// it is undetermined rather than "not enforced". Null outside coverage results too.
    /// </summary>
    public bool? InForce { get; init; }

    /// <summary><c>index</c>, or <c>bridge</c> once omitted properties were filled from the provider.</summary>
    public string Source { get; init; } = "index";

    /// <summary>
    /// Properties this policy's source did not state; the metadata provider's default applies to
    /// them. Empty for a legacy row (<see cref="ExtractVersion"/> 0), whose evidence is unknown
    /// altogether rather than merely sparse.
    /// </summary>
    public IReadOnlyList<string> Unspecified => ExtractVersion < 1
        ? Array.Empty<string>()
        : SecurityPolicyDetails.CollectUnspecified(ConstrainedTable, Enabled, OperationType, ContextType, ConstrainedTables);
}

/// <summary>One node of an indexed policy's <c>ConstrainedTables</c> tree.</summary>
public sealed record PolicyConstrainedTableInfo(
    string Name,
    string? Constrained,
    string? TableRelation,
    string? Kind,
    IReadOnlyList<PolicyConstrainedTableInfo> Children);

/// <summary>
/// Full XDS policy properties for <c>get security-policy</c>, whichever source supplied them.
/// </summary>
/// <param name="Source"><c>bridge</c> (provider-deserialized, effective values) or <c>index</c>.</param>
/// <param name="Evidence">
/// <c>Complete</c> when every property is accounted for; <c>Partial</c> when the source omitted
/// some (listed in <paramref name="Unspecified"/>); <c>Legacy</c> for an index row written before
/// the policy shape was captured — re-run <c>index refresh</c>.
/// </param>
/// <param name="Name">The policy's AOT name.</param>
/// <param name="PrimaryTable">The table the policy is declared on.</param>
/// <param name="ConstrainedTable">
/// The <c>NoYes</c> flag "the primary table is constrained" — not a table name.
/// </param>
/// <param name="Operation">The operations the policy applies to.</param>
/// <param name="Enabled">The <c>NoYes</c> enabled flag.</param>
/// <param name="ContextType">How the policy is activated (role, context string, ...).</param>
/// <param name="ContextString">The context string, when activated by one.</param>
/// <param name="RoleName">The role, when activated by role membership.</param>
/// <param name="Query">The query that selects the rows the policy allows.</param>
/// <param name="UseNotExistJoin">The <c>NoYes</c> not-exists-join flag.</param>
/// <param name="Label">The policy label, when the source supplies one.</param>
/// <param name="ConstrainedTables">The policy's <c>ConstrainedTables</c> tree.</param>
/// <param name="Model">The model that declares the policy.</param>
/// <param name="SourcePath">The policy's source XML file.</param>
/// <param name="Note">A caveat about the evidence, when one applies.</param>
/// <param name="Unspecified">
/// Property names or tree paths the source did not state. For the index these take the metadata provider's
/// default, which only the bridge can report — they are never assumed to mean "not enforced".
/// </param>
public sealed record SecurityPolicyDetails(
    string Source,
    string Evidence,
    string Name,
    string? PrimaryTable,
    string? ConstrainedTable,
    string? Operation,
    string? Enabled,
    string? ContextType,
    string? ContextString,
    string? RoleName,
    string? Query,
    string? UseNotExistJoin,
    string? Label,
    IReadOnlyList<PolicyConstrainedTableInfo> ConstrainedTables,
    IReadOnlyList<string> Unspecified,
    string? Model,
    string? SourcePath,
    string? Note)
{
    internal static IReadOnlyList<string> CollectUnspecified(
        string? constrainedTable, string? enabled, string? operation, string? contextType,
        IReadOnlyList<PolicyConstrainedTableInfo> tree)
    {
        var missing = new List<string>();
        if (constrainedTable is null) missing.Add("ConstrainedTable");
        if (enabled is null) missing.Add("Enabled");
        if (operation is null) missing.Add("Operation");
        if (contextType is null) missing.Add("ContextType");
        CollectTree(tree, "ConstrainedTables");
        return missing;

        void CollectTree(IReadOnlyList<PolicyConstrainedTableInfo> level, string path)
        {
            for (int i = 0; i < level.Count; i++)
            {
                var node = level[i];
                var nodePath = $"{path}[{i}]";
                if (node.Constrained is null) missing.Add($"{nodePath}.Constrained");
                CollectTree(node.Children, $"{nodePath}.ConstrainedTables");
            }
        }
    }
}

public sealed record ConfigurationKeyInfo(
    long Id,
    string Name,
    string? Label,
    bool IsEnabled,
    string? ParentKey,
    string? LicenseCode,
    string Model);

public sealed record TileInfo(
    long Id,
    string Name,
    string? MenuItemName,
    string? MenuItemType,
    string? Label,
    string? TileType,
    string Model,
    string? SourcePath);

public sealed record WorkspaceInfo(
    long Id,
    string Name,
    string? Label,
    string Model,
    string? SourcePath);

// ---- Phase 7: developer experience DTOs ---------------------------------

/// <summary>Aggregated per-command timing row from <c>d365fo stats --perf</c>.</summary>
public sealed record CommandTimingRow(string Command, long Calls, double AvgMs, long MaxMs, long MinMs);

/// <summary>Change-impact report from <c>d365fo analyze impact</c>.</summary>
public sealed record ImpactReport(
    string ObjectName,
    IReadOnlyList<object> Direct,
    IReadOnlyList<CocExtensionInfo>    CocWrappers,
    IReadOnlyList<EventSubscriberInfo> EventHandlers,
    IReadOnlyList<ObjectExtensionInfo> Extensions,
    IReadOnlyList<object>              FormDataSources,
    IReadOnlyList<object>              DataEntities,
    IReadOnlyList<object>              Queries);

// ---- Phase 5: integration analysis DTOs ---------------------------------

/// <summary>A single integration-readiness finding from <c>d365fo analyze integration</c>.</summary>
public sealed record IntegrationIssue(string EntityName, string Model, string Code, string Detail);

/// <summary>Aggregated integration surface report from <c>d365fo report integrations</c>.</summary>
public sealed record IntegrationReport(
    IReadOnlyList<DataEntityInfo>    ODataEntities,
    IReadOnlyList<ServiceInfo>       CustomServices,
    IReadOnlyList<BusinessEventInfo> BusinessEvents,
    IReadOnlyList<WorkflowTypeInfo>  WorkflowTypes,
    IReadOnlyList<ClassInfo>         BatchJobs);

// ---- Index maintenance DTOs ----------------------------------------------

/// <summary>Result of <c>d365fo index optimize</c> (VACUUM + ANALYZE).</summary>
public sealed record OptimizeResult(long SizeBeforeBytes, long SizeAfterBytes, long ElapsedMs);

/// <summary>Row counts returned by <c>d365fo daemon warmup</c>.</summary>
public sealed record WarmupResult(
    long Tables,
    long Classes,
    long Methods,
    long Edts,
    long Enums,
    long Labels,
    long Forms,
    long CocExtensions,
    long DataEntities);
