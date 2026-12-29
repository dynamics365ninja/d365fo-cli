// <copyright file="ObjectModifyEngine.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Extract;
using D365FO.Core.FormPatterns;
using D365FO.Core.Guardrails;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using D365FO.Core.Journal;
using D365FO.Core.Metadata;
using D365FO.Core.ObjectTypes;
using D365FO.Core.Scaffolding;

namespace D365FO.Core.Bridge;

/// <summary>
/// Structured, live edits to an existing AOT object beyond a method body:
/// <c>d365fo modify property</c>, <c>modify add-field</c>, <c>modify add-enum-value</c>,
/// and <c>modify add-control</c>.
///
/// <para>Same contract as <see cref="MethodModifyEngine"/> — read the live object as XML
/// through the bridge, edit the parsed <see cref="XDocument"/> with element navigation
/// (never string surgery), write it back through <c>IMetadataProvider</c>, and never fall
/// back to touching on-disk XML. Two things it adds:</para>
///
/// <list type="number">
/// <item><description><b>Extension fallback.</b> The base object usually belongs to a
/// Microsoft or ISV model that must not be modified in place. When the target resolves to
/// a model outside <c>D365FO_CUSTOM_MODELS</c> — or when the caller asks for it —
/// the write is redirected to the <c>&lt;Target&gt;.&lt;Suffix&gt;</c> extension object in a
/// custom model, creating that extension if it does not exist yet. That is what the
/// bridge's new <c>tableExtension</c>/<c>formExtension</c>/… kinds are
/// for.</description></item>
/// <item><description><b>Journaling.</b> Every write records its exact pre-image in the
/// modification journal, so <c>d365fo undo</c> reverts it. <c>modify method</c> was the
/// one write path in the CLI that never did this — it captured the pre-image XML for the
/// edit and then discarded it, leaving the edit un-undoable. It now journals through the
/// same helper as everything here.</description></item>
/// </list>
/// </summary>
public static partial class ObjectModifyEngine
{
    /// <summary>What a caller wants changed.</summary>
    public enum Operation
    {
        /// <summary>Set (or add) a simple property element on the object root.</summary>
        SetProperty,

        /// <summary>Add a field to a table, or a mapped or virtual field to a data entity.</summary>
        AddField,

        /// <summary>Add a value to a base enum.</summary>
        AddEnumValue,

        /// <summary>Add a control to a form's Design tree.</summary>
        AddControl,

        /// <summary>Add an index to a table.</summary>
        AddIndex,

        /// <summary>Add a foreign-key relation to a table.</summary>
        AddRelation,

        /// <summary>Add a field group to a table.</summary>
        AddFieldGroup,

        /// <summary>Add a delete action to a table.</summary>
        AddDeleteAction,

        /// <summary>Remove a field from a table.</summary>
        RemoveField,

        /// <summary>Remove an index from a table.</summary>
        RemoveIndex,

        /// <summary>Remove a relation from a table.</summary>
        RemoveRelation,

        /// <summary>Remove a field group from a table.</summary>
        RemoveFieldGroup,

        /// <summary>Remove a delete action from a table.</summary>
        RemoveDeleteAction,

        /// <summary>Rename a field on a table.</summary>
        RenameField,

        /// <summary>Remove a value from a base enum.</summary>
        RemoveEnumValue,

        /// <summary>Remove a control from a form's Design tree.</summary>
        RemoveControl,

        /// <summary>Add a range to a datasource of an AOT query.</summary>
        AddQueryRange,

        /// <summary>Remove a range from a datasource of an AOT query.</summary>
        RemoveQueryRange,

        /// <summary>Add an entry point to a security privilege.</summary>
        AddEntryPoint,

        /// <summary>Remove an entry point from a security privilege.</summary>
        RemoveEntryPoint,

        /// <summary>Set a property (AllowEdit, Mandatory, HelpText, …) on one field of a table.</summary>
        SetFieldProperty,

        /// <summary>Set a property (Validate, RelatedTableCardinality, Cardinality, …) on one relation of a table or data entity.</summary>
        SetRelationProperty,

        /// <summary>Set a property (Relation, DeleteAction, …) on one delete action of a table.</summary>
        SetDeleteActionProperty,

        /// <summary>Add a datasource to a form.</summary>
        AddDataSource,

        /// <summary>Set a property (Caption, Style, MenuItemName, …) on one control of a form.</summary>
        SetControlProperty,

        /// <summary>Set a property (AllowCreate, AllowDelete, InsertIfEmpty, LinkType, …) on one data source of a form.</summary>
        SetDataSourceProperty,

        /// <summary>Rename one control of a form, with the references the form holds to it.</summary>
        RenameControl,

        /// <summary>Grant Invoke on a data entity method (OData action) in a security privilege.</summary>
        AddEntityMethodGrant,

        /// <summary>Add a submenu, menu item, tile or menu reference to a menu of a custom model.</summary>
        AddMenuElement,

        /// <summary>Move a control of a form to another place: after or before a sibling, or into another container.</summary>
        MoveControl,

        /// <summary>Remove a data entity method grant from a security privilege.</summary>
        RemoveEntityMethodGrant,

        /// <summary>Set a property (AllowEdit, Enabled, Mandatory, Visible, …) on one field of a form datasource.</summary>
        SetDataSourceFieldProperty,

        /// <summary>Set or clear a property (AllowDuplicates, Enabled, ConfigurationKey, …) on one index of a table.</summary>
        SetIndexProperty,

        /// <summary>Set or clear a property (Label, ConfigurationKey, CountryRegionCodes, …) on one value of an enum.</summary>
        SetEnumValueProperty,

        /// <summary>Add a full-text index to a table.</summary>
        AddFullTextIndex,

        /// <summary>Remove a full-text index from a table.</summary>
        RemoveFullTextIndex,

        /// <summary>Map a table to a map, or add connections to its mapping.</summary>
        AddMapping,

        /// <summary>Remove the mapping of a table to a map.</summary>
        RemoveMapping,

        /// <summary>Add a data source to an AOT query, as its root or joined under another.</summary>
        AddQueryDataSource,

        /// <summary>Remove a data source, and the data sources joined under it, from an AOT query.</summary>
        RemoveQueryDataSource,

        /// <summary>Add a field to the field list of a data source of an AOT query.</summary>
        AddQueryField,

        /// <summary>Remove a field from the field list of a data source of an AOT query.</summary>
        RemoveQueryField,

        /// <summary>Add an operation to a custom service.</summary>
        AddServiceOperation,

        /// <summary>Remove an operation from a custom service.</summary>
        RemoveServiceOperation,

        /// <summary>Set or clear a property (SubscriberAccessLevel, Method, EnableIdempotence, …) on one operation of a custom service.</summary>
        SetServiceOperationProperty,

        /// <summary>Add a service to a service group.</summary>
        AddGroupService,

        /// <summary>Remove a service from a service group.</summary>
        RemoveGroupService,

        /// <summary>Grant a data entity in a security privilege, or change the permissions of its grant.</summary>
        AddEntityPermission,

        /// <summary>Add a privilege to a security duty or role.</summary>
        AddPrivilegeReference,

        /// <summary>Remove a privilege from a security duty or role.</summary>
        RemovePrivilegeReference,

        /// <summary>Add a duty to a security role.</summary>
        AddDutyReference,

        /// <summary>Remove a duty from a security role.</summary>
        RemoveDutyReference,

        /// <summary>Add a method to a class, table, form or data entity of a custom model.</summary>
        AddMethod,

        /// <summary>Replace the body or the whole source of a method.</summary>
        SetMethod,

        /// <summary>Remove a method.</summary>
        RemoveMethod,
    }

    /// <summary>
    /// Operations that only ever remove something. They share one shape — find the member by
    /// name inside its collection, refuse when it is not there, remove it — so they are
    /// described once rather than repeated thirteen times.
    /// </summary>
    /// <remarks>
    /// <c>Collection</c> is the container element under the object root, <c>Item</c> the element
    /// name of one entry, and <c>Key</c> the child element carrying the name to match on. The
    /// table collections key on <c>Name</c>; a delete action is addressed by the table it
    /// governs, which the contract calls <c>Table</c> (there is no <c>RelatedTable</c> member -
    /// writing one produced a rule naming nothing, and keying on one found nothing).
    /// </remarks>
    private sealed record RemovalShape(string Collection, string Item, string Key, string Noun);

    private static readonly IReadOnlyDictionary<Operation, RemovalShape> Removals =
        new Dictionary<Operation, RemovalShape>
        {
            [Operation.RemoveField]       = new("Fields", "AxTableField", "Name", "Field"),
            [Operation.RemoveIndex]       = new("Indexes", "AxTableIndex", "Name", "Index"),
            [Operation.RemoveRelation]    = new("Relations", "AxTableRelation", "Name", "Relation"),
            [Operation.RemoveFieldGroup]  = new("FieldGroups", "AxTableFieldGroup", "Name", "Field group"),
            [Operation.RemoveDeleteAction] = new("DeleteActions", "AxTableDeleteAction", "Table", "Delete action"),
            [Operation.RemoveEnumValue]   = new("EnumValues", "AxEnumValue", "Name", "Enum value"),
        };

    /// <summary>Inputs for one structured modification.</summary>
    public sealed record ModifyRequest
    {
        public required Operation Operation { get; init; }

        /// <summary>Base object kind: class | table | edt | enum | form | dataentityview (alias entity) | …</summary>
        public required string Kind { get; init; }

        /// <summary>Base object name — always the base object, never the extension.</summary>
        public required string ObjectName { get; init; }

        /// <summary>Member being added/changed: property name, field name, enum value, or control name.</summary>
        public required string Member { get; init; }

        /// <summary>Value for <see cref="Operation.SetProperty"/>.</summary>
        public string? Value { get; init; }

        /// <summary>
        /// <see cref="Operation.SetProperty"/>: remove the property element instead of setting it,
        /// which puts the property back to its default. Not with <see cref="Value"/>.
        /// </summary>
        public bool Clear { get; init; }

        /// <summary>EDT for <see cref="Operation.AddField"/>; normalized control type for <see cref="Operation.AddControl"/>.</summary>
        public string? Type { get; init; }

        public string? Label { get; init; }

        /// <summary><see cref="Operation.AddField"/>: mark the field mandatory.</summary>
        public bool Mandatory { get; init; }

        /// <summary><see cref="Operation.AddField"/>: write <c>AllowEdit=No</c>, as a key field usually has.</summary>
        public bool NoEdit { get; init; }

        /// <summary><see cref="Operation.AddField"/>: write <c>AllowEditOnCreate=No</c>.</summary>
        public bool NoEditOnCreate { get; init; }

        /// <summary>Field property to set for <see cref="Operation.SetFieldProperty"/>; the field is <see cref="Member"/>.</summary>
        public string? Property { get; init; }

        /// <summary>
        /// <see cref="Operation.AddControl"/>: properties written on the new control (Caption, Style,
        /// Pattern, …), each checked against the control type's AOT contract like
        /// <see cref="Operation.SetControlProperty"/>.
        /// </summary>
        public IReadOnlyDictionary<string, string>? Properties { get; init; }

        /// <summary><see cref="Operation.AddControl"/>: name of the container to add into. Defaults to the Design root.</summary>
        public string? Parent { get; init; }

        /// <summary><see cref="Operation.AddControl"/>: datasource/field to bind to.</summary>
        public string? DataSource { get; init; }

        public string? DataField { get; init; }

        /// <summary>
        /// <see cref="Operation.AddField"/> on a data entity: write an unmapped (virtual) field
        /// typed by <see cref="Type"/> instead of one mapped to <see cref="DataSource"/>.
        /// </summary>
        public bool Virtual { get; init; }

        /// <summary>
        /// <see cref="Operation.AddControl"/>: display or edit method of <see cref="DataSource"/>
        /// to bind to, instead of <see cref="DataField"/>.
        /// </summary>
        public string? DataMethod { get; init; }

        /// <summary><see cref="Operation.AddDataSource"/>: table, view, data entity or map the datasource reads.</summary>
        public string? Table { get; init; }

        /// <summary><see cref="Operation.AddDataSource"/>: parent datasource this one is joined to.</summary>
        public string? JoinSource { get; init; }

        /// <summary><see cref="Operation.AddDataSource"/>: how it is joined to <see cref="JoinSource"/> (InnerJoin, OuterJoin, Delayed, …).</summary>
        public string? LinkType { get; init; }

        /// <summary>Owning model. Resolved from the index when omitted.</summary>
        public string? Model { get; init; }

        /// <summary>
        /// Force the extension path even when the base object is writable, and/or name the
        /// suffix. Null means "decide automatically"; a non-null value always extends. An empty
        /// value extends with the default suffix.
        /// </summary>
        public string? ExtensionSuffix { get; init; }

        /// <summary>Model the extension is created in. Defaults to the first configured custom model.</summary>
        public string? ExtensionModel { get; init; }

        /// <summary>Never modify the base object in place; fail instead of falling back.</summary>
        public bool RequireExtension { get; init; }

        /// <summary>
        /// Member fields, in order, for <see cref="Operation.AddIndex"/> and
        /// <see cref="Operation.AddFieldGroup"/>. Order is data, not decoration — an index's
        /// field order decides which queries it can serve.
        /// </summary>
        public IReadOnlyList<string>? Fields { get; init; }

        /// <summary>Target table for <see cref="Operation.AddRelation"/> / <see cref="Operation.AddDeleteAction"/>.</summary>
        public string? RelatedTable { get; init; }

        /// <summary>Field on <see cref="RelatedTable"/> the relation constrains to. Defaults to <see cref="Member"/>.</summary>
        public string? RelatedField { get; init; }

        /// <summary>
        /// <see cref="Operation.AddRelation"/>: fixed-value constraints on this table's fields,
        /// each <c>Field=Value</c>. The value is an integer, or <c>Enum::Value</c>.
        /// </summary>
        public IReadOnlyList<string>? FixedConstraints { get; init; }

        /// <summary>
        /// <see cref="Operation.AddRelation"/>: fixed-value constraints on the related table's fields,
        /// each <c>RelatedField=Value</c> (<c>ModuleType=MarkupModuleType::Vend</c>).
        /// </summary>
        public IReadOnlyList<string>? RelatedFixedConstraints { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: Cardinality. ZeroMore when not given.</summary>
        public string? Cardinality { get; init; }

        /// <summary>
        /// <see cref="Operation.AddRelation"/>: RelatedTableCardinality. When not given: ExactlyOne
        /// for a mandatory field, or a field not on this table's file; ZeroOne for an optional one.
        /// </summary>
        public string? RelatedCardinality { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: RelationshipType. Association when not given.</summary>
        public string? RelationshipType { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: write <c>Validate</c> No, so the relation gives a lookup but does not reject values.</summary>
        public bool NoValidate { get; init; }

        /// <summary>
        /// <see cref="Operation.AddRelation"/>: more field pairs after the first one
        /// (<see cref="Member"/> = <see cref="RelatedField"/>), each <c>Field=RelatedField</c>,
        /// or <c>Field</c> when the related field has the same name.
        /// </summary>
        public IReadOnlyList<string>? RelationConstraints { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: the relation's name. <see cref="Member"/> when not given.</summary>
        public string? RelationName { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: OnDelete (None, Restricted, Cascade, CascadeRestricted).</summary>
        public string? OnDelete { get; init; }

        /// <summary><see cref="Operation.AddRelation"/>: write an <c>AxTableRelationForeignKey</c>, the type most shipped relations have.</summary>
        public bool ForeignKey { get; init; }

        /// <summary>Cascade | Restricted | CascadeRestricted | None, for <see cref="Operation.AddDeleteAction"/>.</summary>
        public string? DeleteAction { get; init; }

        /// <summary><see cref="Operation.AddIndex"/>: allow duplicate keys. A unique index is the default.</summary>
        public bool AllowDuplicates { get; init; }

        /// <summary><see cref="Operation.AddIndex"/>: mark the index an alternate key.</summary>
        public bool AlternateKey { get; init; }

        /// <summary>New member name for <see cref="Operation.RenameField"/>.</summary>
        public string? NewName { get; init; }

        /// <summary>Query datasource the range belongs to. Defaults to the query's only datasource.</summary>
        public string? DataSourceName { get; init; }

        /// <summary>
        /// Range value for <see cref="Operation.AddQueryRange"/> — the range EXPRESSION, not a
        /// literal to be quoted. Empty is legal and common: a range with no value is one the
        /// caller sets at run time through <c>QueryBuildRange.value()</c>.
        /// </summary>
        public string? RangeValue { get; init; }

        /// <summary>AOT type of an entry point: MenuItemDisplay, MenuItemAction, MenuItemOutput, Form, …</summary>
        public string? EntryPointType { get; init; }

        /// <summary>
        /// The operation a <c>ServiceOperation</c> entry point grants (<c>ObjectChildName</c>).
        /// Required to add one. On <see cref="Operation.RemoveEntryPoint"/> it picks one of
        /// several entry points on the same service.
        /// </summary>
        public string? EntryMethod { get; init; }

        /// <summary>
        /// <see cref="Operation.AddMenuElement"/>: SubMenu, MenuItem (default), Tile or MenuReference.
        /// </summary>
        public string? MenuElementType { get; init; }

        /// <summary>
        /// <see cref="Operation.AddMenuElement"/>: the menu item, tile or menu the element opens.
        /// Defaults to <see cref="Member"/>.
        /// </summary>
        public string? MenuTarget { get; init; }

        /// <summary><see cref="Operation.AddMenuElement"/>: Display (default), Action or Output.</summary>
        public string? MenuItemType { get; init; }

        /// <summary>
        /// The element the new (or moved) one follows in its container: a control for
        /// <see cref="Operation.AddControl"/> and <see cref="Operation.MoveControl"/>, a field for
        /// <see cref="Operation.AddField"/>, a field of the group or another group for
        /// <see cref="Operation.AddFieldGroup"/>, an element for <see cref="Operation.AddMenuElement"/>.
        /// Appended when neither this nor <see cref="Before"/> is given.
        /// </summary>
        public string? After { get; init; }

        /// <summary>The element the new (or moved) one goes in front of. See <see cref="After"/>.</summary>
        public string? Before { get; init; }

        /// <summary>Access level granted to an entry point: Read | Update | Create | Correct | Delete | Invoke.</summary>
        public string? Access { get; init; }

        /// <summary>
        /// Data entity whose method <see cref="Operation.AddEntityMethodGrant"/> and
        /// <see cref="Operation.RemoveEntityMethodGrant"/> address; the method is <see cref="Member"/>.
        /// </summary>
        public string? DataEntity { get; init; }

        /// <summary>
        /// <see cref="Operation.AddServiceOperation"/>: the method of the service class the
        /// operation calls. Defaults to the operation name, as the shipped services have it.
        /// </summary>
        public string? ServiceMethod { get; init; }

        /// <summary><see cref="Operation.AddServiceOperation"/>: Unset (default), NoAccess or Invoke.</summary>
        public string? SubscriberAccess { get; init; }

        /// <summary><see cref="Operation.AddMethod"/> and <see cref="Operation.SetMethod"/>: the whole method.</summary>
        public string? Source { get; init; }

        /// <summary><see cref="Operation.SetMethod"/>: statements only; the signature stays. Not with <see cref="Source"/>.</summary>
        public string? Body { get; init; }

        /// <summary>Grounding token of a method step, checked when enforcement is on.</summary>
        public string? GroundingToken { get; init; }

        /// <summary>
        /// Several operations against the SAME object, applied in order to one in-memory
        /// document. Null or empty means this request is the single operation.
        /// </summary>
        /// <remarks>
        /// The saving is not cosmetic. Each entry would otherwise be its own bridge read, write
        /// and journal entry, and the intermediate states get published — a table is briefly on
        /// disk with a field and no index covering it. Batched, the object goes from one valid
        /// state to the next in a single write, and a step that refuses discards the whole batch
        /// with nothing written.
        ///
        /// Steps inherit <see cref="Kind"/>, <see cref="ObjectName"/> and <see cref="Model"/>
        /// from the request carrying them; anything they set for those is ignored, because a
        /// batch that could retarget mid-flight is not a batch.
        /// </remarks>
        public IReadOnlyList<ModifyRequest>? Batch { get; init; }

        /// <summary>
        /// Read the object and apply every step in memory, then report what would change without
        /// journaling or writing anything (issue #268). On a batch header it covers the whole batch.
        /// </summary>
        public bool DryRun { get; init; }
    }

    /// <summary>
    /// Every kind the bridge can read and write, taken from the registry rather than listed here.
    /// </summary>
    /// <remarks>
    /// This was a hand-written set of five — class, table, edt, enum, form — while the bridge
    /// resolves its collections from <see cref="ObjectTypeRegistry.BridgeCollections"/>, which
    /// names 41. So <c>modify property</c> refused a query, a privilege, a menu item, a service
    /// group, a view, a report and a tile that the layer underneath was perfectly able to write,
    /// and the refusal named the five as if they were the platform's limit. It is the same drift
    /// the extension-type lookup had (#171), with the same fix: one source of truth.
    ///
    /// Operations narrower than a property set still gate themselves — <c>add-field</c> on
    /// anything but a table, <c>add-index</c> on anything but a table, and so on.
    /// </remarks>
    private static readonly IReadOnlySet<string> SupportedKinds =
        ObjectTypeRegistry.BridgeCollections().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The AOT type that extends <paramref name="kind"/>, or null when there is none.
    /// </summary>
    /// <remarks>
    /// This used to be two hand-maintained dictionaries — one for the kind the bridge is
    /// asked for, one for the root element to scaffold — and they drifted from the
    /// registry the bridge itself resolves collections through, which is how a redirect
    /// to a perfectly writable <c>AxTableExtension</c> came back as INVALID_KIND (#171).
    /// One lookup, one source of truth. It also drops two wrong entries the tables
    /// carried: <c>edt</c> had no root at all and fell through to a mis-cased
    /// "AxedtExtension", and <c>query</c> named an <c>AxQueryExtension</c> type that no
    /// MetaModel assembly declares.
    /// </remarks>
    private static ObjectTypeInfo? ExtensionTypeFor(string kind)
        => ObjectTypeRegistry.ExtensionOf(kind);

    /// <summary>
    /// Lower-cases and trims a caller's kind, and maps the words the other commands use to the
    /// MetaModel name the bridge knows: <c>entity</c> (`generate entity`, `get entity`) to
    /// <c>dataentityview</c>, and <c>privilege</c> / <c>duty</c> / <c>role</c> (`generate privilege`,
    /// `get privilege`) to <c>securityprivilege</c> / <c>securityduty</c> / <c>securityrole</c>.
    /// </summary>
    internal static string NormalizeKind(string? kind)
    {
        var k = (kind ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "");
        return ObjectTypeRegistry.Find(k)?.Kind ?? k;
    }

    /// <summary>
    /// The owning model of a data entity, by its AOT name only. The index also matches an
    /// entity by its public entity or collection name, but the bridge reads and writes by
    /// AOT name, so a public-name match would send the write to an object of another name.
    /// </summary>
    internal static string? DataEntityModel(MetadataRepository repo, string name)
        => repo.GetDataEntity(name) is { MatchedOn: "name" } details ? details.Entity.Model : null;

    /// <summary>Entry point for the CLI and the MCP tool. Spawns the bridge and fails closed when it is absent.</summary>
    public static ToolResult<object> Modify(
        ModifyRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        var options = bridgeOptions ?? MethodModifyEngine.DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(options))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired,
                "d365fo modify requires D365FO.Bridge (.NET Framework 4.8, Windows-only, IMetadataProvider-backed) — " +
                (switchedOff
                    ? "it is switched off here (D365FO_BRIDGE_ENABLED is set to something other than 1/true)."
                    : "it is not available in this environment (non-Windows OS, or the bridge executable could not be resolved)."),
                "Run on a D365FO VM with D365FO_BRIDGE_ENABLED=1 and D365FO_BRIDGE_PATH / D365FO_PACKAGES_PATH set. " +
                "This command intentionally has no raw-XML fallback (see docs/MIGRATION_FROM_MCP.md).");
        }

        using var client = new BridgeClient(options);
        return ModifyCore(request, repo, client);
    }

    /// <summary>
    /// The bridge round-trip, decoupled from process spawning so tests can inject a fake
    /// client. <paramref name="journalDbOverride"/> redirects the journal to a specific
    /// index instead of the ambient one — a test seam, so verifying journaling never
    /// requires mutating process-wide environment variables (which leaks across xUnit's
    /// parallel test classes).
    /// </summary>
    internal static ToolResult<object> ModifyCore(
        ModifyRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null,
        IReferenceIndex? references = null)
    {
        request = request with { Kind = NormalizeKind(request.Kind) };
        var kind = request.Kind;

        // A batch header names the object, not an operation — its Operation and Member are
        // placeholders, so validating it as if it were a step would refuse every batch for a
        // missing member name. The steps are each validated in the loop below.
        if (request.Batch is { Count: > 0 })
        {
            if (!SupportedKinds.Contains(kind))
                return ValidateRequest(request with { Batch = null, Member = "batch" }, kind)!;
            if (string.IsNullOrWhiteSpace(request.ObjectName))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        }
        else
        {
            var validation = ValidateRequest(request, kind);
            if (validation is not null) return validation;
        }

        var warnings = new List<string>();

        // ---- 1. Resolve the owning model, then decide base-vs-extension ----
        var baseModel = request.Model ?? ResolveModel(kind, request.ObjectName, repo);
        if (kind == "table" && EntityInsteadOfTable(request, repo) is { } entityRefusal)
            return entityRefusal;
        if (string.IsNullOrWhiteSpace(baseModel))
        {
            return ToolResult<object>.Fail(NotFoundCodeFor(kind),
                $"{kind} '{request.ObjectName}' was not found in the SQLite index and no --model override was supplied.",
                "Run `d365fo index build` + `d365fo index extract`, or pass --model <MODEL> explicitly.");
        }

        var (target, planFailure) = PlanTarget(request, kind, baseModel!, repo, warnings);
        if (planFailure is not null) return planFailure;

        // ---- 2. Read the live object (or start a new extension) ----
        var (doc, preImage, readFailure) = ReadOrCreate(client, target!, kind);
        if (readFailure is not null) return readFailure;
        // Whether the object exists is what the read found, not what the plan expected.
        target = target! with { Exists = preImage is not null };

        // What the document looks like before any edit, to tell what the edit lost from what the
        // object already carried.
        var baseline = new XDocument(doc!);

        // ---- 3. Structured edit(s) ----
        // A batch applies every operation to the SAME in-memory document, so N changes cost one
        // bridge read, one write and one journal entry. Stopped at the first failure, and since
        // nothing has been written at that point the object is untouched — a half-applied batch
        // is never published.
        var operations = request.Batch is { Count: > 0 } ? request.Batch : new[] { request };
        var applied = new List<object?>(operations.Count);
        // The reference check of a method step knows every method the batch adds, in any order.
        var pendingMethods = PendingMethods(operations, request.ObjectName);
        references ??= repo is not null && pendingMethods.Count > 0 ? new PendingMethodIndex(repo, pendingMethods) : repo;
        for (var i = 0; i < operations.Count; i++)
        {
            var step = operations[i] with
            {
                // The batch header owns where the write lands; a step only says what to change.
                // `Kind` is `required` but callers can still pass null through it, which is why
                // the top of this method normalises it the same defensive way.
                Kind = request.Kind ?? string.Empty,
                ObjectName = request.ObjectName,
                Model = request.Model,
            };

            var stepValidation = ValidateRequest(step, kind);
            if (stepValidation is not null)
                return BatchFailure(stepValidation, i, operations.Count, applied);

            var (stepApplied, editFailure) = !MethodModifyEngine.BatchOperations.Contains(step.Operation)
                ? ApplyOperation(doc!, step, target!, repo, warnings, client)
                : target!.IsExtension && IsCustomModel(baseModel!, repo)
                    ? (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"`{CommandNameFor(step.Operation)}` changes {kind} '{request.ObjectName}' itself; a {target.Kind} holds no methods.",
                        "Leave out the extension options, or add the method to an extension class."))
                    : MethodModifyEngine.ApplyStep(doc!, step, kind, baseModel!, repo, references,
                        pendingMethods.Select(p => p.Method).ToList(), warnings);
            if (editFailure is not null)
                return BatchFailure(editFailure, i, operations.Count, applied);

            applied.Add(stepApplied);
        }

        // An element that arrives out of contract order is not rejected by the AOT reader, it is
        // DROPPED: DataContractSerializer matches children in order and skips anything early or
        // late. The disk write path has always canonicalised (ScaffoldFileWriter.Finalize) but
        // this one did not, so an edit that created a missing collection — `<Fields>` on a table
        // that had none, `<EnumValues>`, `<Controls>` — appended it at the end of the root and
        // the write came back "ok" with the change silently absent. Canonicalise the same way
        // before serialising; it is idempotent and leaves collection item order alone.
        var newXml = Canonical(doc!, target!);

        // The provider reads the document before storing it, and skips what its model does not
        // declare. Asked now, before anything is written, a change that would vanish is refused
        // instead of reported as applied. A dry run is asked the same question.
        if (LostByTheEdit(client, target!, Canonical(baseline, target!), newXml, warnings) is { } lost)
            return lost;

        // xppc does not run the Visual Studio pattern check, so a form write is the last place a
        // pattern violation can be seen before the VS build rejects it.
        if (kind == "form" && !target!.IsExtension
            && FormPatternRegression(Canonical(baseline, target), newXml, warnings) is { } patternFailure)
            return patternFailure;

        // Clearing what is not set changes nothing, so nothing is written: a journal entry for it
        // would be what the next `d365fo undo` reverts.
        var unchanged = target!.Exists && operations.All(o => o.Clear) && newXml == Canonical(baseline, target);

        // A dry run stops here: every step has been applied to the in-memory document and
        // validated, and nothing is journaled or written.
        if (!request.DryRun && !unchanged)
        {
            // ---- 4. Write back, journaling the pre-image first ----
            var verb = target!.Exists ? "updateObject" : "createObject";

            RecordJournalEntry(target, preImage, DescribeCommand(request, kind), journalDbOverride);

            JsonObject? writeResult;
            try
            {
                writeResult = client.SendAsync(verb, new JsonObject
                {
                    ["kind"] = target.Kind,
                    ["name"] = target.Name,
                    ["model"] = target.Model,
                    ["xml"] = newXml,
                }).GetAwaiter().GetResult();
            }
            catch (BridgeException ex)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, "Bridge error while writing the object: " + ex.Message);
            }
            if (writeResult is null)
                return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Bridge returned no result for {verb}.");
            if ((bool?)writeResult["ok"] != true)
            {
                var code = (string?)writeResult["error"] ?? D365FoErrorCodes.WriteFailed;
                var msg = (string?)writeResult["message"] ?? "unknown error";
                return ToolResult<object>.Fail(code,
                    $"Bridge could not write {target.Kind} '{target.Name}': {msg}",
                    BridgeFailureHint(code, target.Kind, target.Name, target.IsExtension));
            }

            warnings.Add($"Index not auto-refreshed — run `d365fo index refresh --model {target.Model}` so the change is searchable.");
        }

        var isBatch = request.Batch is { Count: > 0 };
        return ToolResult<object>.Success(new
        {
            operation = isBatch ? "Batch" : request.Operation.ToString(),
            operations = isBatch ? operations.Select(o => o.Operation.ToString()).ToArray() : null,
            kind,
            name = request.ObjectName,
            member = isBatch ? null : request.Member,
            wroteTo = new { kind = target!.Kind, name = target.Name, model = target.Model, extension = target.IsExtension },
            created = !target.Exists,
            dryRun = request.DryRun ? true : (bool?)null,
            source = "bridge",
            applied = isBatch ? applied : applied.FirstOrDefault(),
        }, warnings);
    }

    /// <summary>
    /// Apply steps that each name their own object (issue #268): one process, one bridge, one
    /// index connection for the lot.
    /// </summary>
    /// <param name="steps">Steps carrying <c>Kind</c>, <c>ObjectName</c> and optionally <c>Model</c>.</param>
    /// <param name="options">
    /// Batch-wide settings: <c>DryRun</c> and the extension options (<c>ExtensionSuffix</c>,
    /// <c>ExtensionModel</c>, <c>RequireExtension</c>). Its operation, kind and object are ignored.
    /// </param>
    /// <param name="repo">Index, for model resolution and validation.</param>
    /// <param name="bridgeOptions">Bridge to start; the configured one when null.</param>
    public static ToolResult<object> ModifyMany(
        IReadOnlyList<ModifyRequest> steps, ModifyRequest? options, MetadataRepository? repo,
        BridgeOptions? bridgeOptions = null)
    {
        var resolved = bridgeOptions ?? MethodModifyEngine.DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(resolved))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired,
                "d365fo modify batch requires D365FO.Bridge (.NET Framework 4.8, Windows-only, IMetadataProvider-backed) — " +
                (switchedOff
                    ? "it is switched off here (D365FO_BRIDGE_ENABLED is set to something other than 1/true)."
                    : "it is not available in this environment (non-Windows OS, or the bridge executable could not be resolved)."),
                "Run on a D365FO VM with D365FO_BRIDGE_ENABLED=1 and D365FO_BRIDGE_PATH / D365FO_PACKAGES_PATH set.");
        }

        using var client = new BridgeClient(resolved);
        return ModifyManyCore(steps, options, repo, client);
    }

    /// <summary>
    /// The many-object batch against a given bridge client.
    /// </summary>
    /// <remarks>
    /// Steps are grouped by object, keeping the order in which each object first appears and the
    /// order of the steps within it. Each object is one read-edit-write through
    /// <see cref="ModifyCore"/>, so it is atomic on its own: a step that refuses discards that
    /// object's steps and nothing of it is written. The other objects still run, because the
    /// failure this answers is a loop that stopped halfway and left the rest to be sorted out by
    /// hand. Every object's result is in the envelope, and <c>undo</c> names how many journal
    /// entries the batch wrote, so the whole batch can be reverted in one command.
    /// </remarks>
    internal static ToolResult<object> ModifyManyCore(
        IReadOnlyList<ModifyRequest> steps, ModifyRequest? options, MetadataRepository? repo,
        BridgeClient client, string? journalDbOverride = null)
    {
        if (steps.Count == 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The step array is empty.");

        var unnamed = steps
            .Select((s, i) => (s, i))
            .Where(x => string.IsNullOrWhiteSpace(x.s.Kind) || string.IsNullOrWhiteSpace(x.s.ObjectName))
            .Select(x => x.i + 1)
            .ToList();
        if (unnamed.Count > 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Step(s) {string.Join(", ", unnamed)} name no object: each step needs \"kind\" and \"object\" " +
                "when the command does not name one.",
                "Either pass <KIND> <OBJECT> for a batch on one object, or give every step its own " +
                "{\"kind\":\"table\",\"object\":\"MyTable\", …}.");
        }

        var groups = new List<(string Kind, string Name, string? Model, List<int> Indexes)>();
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var kind = s.Kind.Trim().ToLowerInvariant();
            var name = s.ObjectName.Trim();
            var model = string.IsNullOrWhiteSpace(s.Model) ? null : s.Model.Trim();
            var at = groups.FindIndex(g => g.Kind == kind
                                           && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)
                                           && string.Equals(g.Model, model, StringComparison.OrdinalIgnoreCase));
            if (at < 0) groups.Add((kind, name, model, new List<int> { i }));
            else groups[at].Indexes.Add(i);
        }

        var dryRun = options?.DryRun == true;
        var results = new List<object>(groups.Count);
        var written = 0;
        var failed = 0;
        ToolError? firstError = null;

        ToolResult<object> RunGroup(int at, bool dry, IReferenceIndex? references)
        {
            var (kind, name, model, indexes) = groups[at];
            var header = new ModifyRequest
            {
                // Placeholders: the header names the object, the steps carry the operations.
                Operation = Operation.SetProperty,
                Kind = kind,
                ObjectName = name,
                Member = "batch",
                Model = model,
                Batch = indexes.Select(i => steps[i]).ToList(),
                DryRun = dry,
                ExtensionSuffix = options?.ExtensionSuffix,
                ExtensionModel = options?.ExtensionModel,
                RequireExtension = options?.RequireExtension == true,
            };

            try
            {
                return ModifyCore(header, repo, client, journalDbOverride, references);
            }
            catch (Exception ex)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.Unhandled, $"{kind} '{name}': {ex.Message}");
            }
        }

        // Methods may call new methods of other objects in the batch. That only holds when those
        // objects are written, so with new methods in it the batch first runs in memory: an object
        // that is refused takes its methods out of the reference check, until nothing more is refused.
        IReferenceIndex? references = repo;
        var refused = new Dictionary<int, ToolResult<object>>();
        if (repo is not null && groups.Count > 1 && steps.Any(s => s.Operation is Operation.AddMethod or Operation.SetMethod))
        {
            int before;
            do
            {
                before = refused.Count;
                references = new PendingMethodIndex(repo, groups
                    .Where((_, g) => !refused.ContainsKey(g))
                    .SelectMany(g => PendingMethods(g.Indexes.Select(i => steps[i]), g.Name)));
                var lost = refused.Keys.Select(g => groups[g].Name).ToList();
                for (var g = 0; g < groups.Count; g++)
                {
                    if (refused.ContainsKey(g) || RunGroup(g, dry: true, references) is not { Ok: false } failure) continue;
                    refused[g] = lost.Count == 0 || failure.Error is not { } error
                        ? failure
                        : ToolResult<object>.Fail(error.Code, error.Message,
                            $"{error.Hint} The new methods of {string.Join(", ", lost)} do not count: this batch refused that object.".Trim());
                }
            }
            while (refused.Count > before && refused.Count < groups.Count);
        }

        for (var at = 0; at < groups.Count; at++)
        {
            var (kind, name, _, indexes) = groups[at];
            var result = refused.TryGetValue(at, out var known) ? known : RunGroup(at, dryRun, references);

            if (result.Ok) { if (!dryRun) written++; }
            else { failed++; firstError ??= result.Error; }

            results.Add(new
            {
                kind,
                @object = name,
                steps = indexes.Select(i => i + 1).ToArray(),
                ok = result.Ok,
                data = result.Ok ? result.Data : null,
                error = result.Error,
                warnings = result.Warnings is { Count: > 0 } w ? w : null,
            });
        }

        var data = new
        {
            objects = groups.Count,
            steps = steps.Count,
            written,
            failed,
            dryRun = dryRun ? true : (bool?)null,
            undo = written > 0 ? $"d365fo undo --steps {written}" : null,
            results,
        };

        if (failed == 0)
            return ToolResult<object>.Success(data);

        var message = dryRun
            ? $"{failed} of {groups.Count} object(s) would be refused (dry run: nothing written)."
            : written > 0
                ? $"{failed} of {groups.Count} object(s) failed; the other {written} were written."
                : $"All {groups.Count} object(s) failed; nothing was written.";
        return new ToolResult<object>(false, data, new ToolError(
            written > 0 ? D365FoErrorCodes.BatchPartial : firstError!.Code,
            message + " First failure: " + firstError!.Message,
            written > 0
                ? $"Each object is all-or-nothing. See `results` for which failed; `d365fo undo --steps {written}` reverts the ones written."
                : firstError.Hint));
    }

    /// <summary>The methods these steps leave on <paramref name="objectName"/> with a source of their own.</summary>
    private static List<(string Owner, string Method, string Source)> PendingMethods(
        IEnumerable<ModifyRequest> steps, string objectName)
        => steps
            .Where(s => s.Operation is Operation.AddMethod or Operation.SetMethod
                        && !string.IsNullOrWhiteSpace(s.Source) && !string.IsNullOrWhiteSpace(s.Member))
            .Select(s => (objectName.Trim(), s.Member.Trim(), s.Source!))
            .ToList();

    /// <summary>
    /// Report a batch step that refused, naming which one and what had already been applied.
    /// </summary>
    /// <remarks>
    /// Nothing has been written when this runs — the failure happens against the in-memory
    /// document, before the single write — so the object on disk is untouched. Saying so
    /// matters: "step 3 of 5 failed" reads like a half-applied change unless the answer also
    /// says the other four were discarded rather than published.
    /// </remarks>
    private static ToolResult<object> BatchFailure(
        ToolResult<object> failure, int index, int total, IReadOnlyList<object?> appliedSoFar)
    {
        if (total <= 1) return failure;

        var error = failure.Error!;
        var hint = $"Step {index + 1} of {total} refused; NOTHING was written — the {appliedSoFar.Count} " +
                   "earlier step(s) were applied to an in-memory copy and discarded, so the object is unchanged. " +
                   "Fix this step and re-run the whole batch.";
        return ToolResult<object>.Fail(error.Code, error.Message,
            string.IsNullOrWhiteSpace(error.Hint) ? hint : error.Hint + " " + hint);
    }

    /// <summary>
    /// What to tell the caller when the bridge refuses a read or a write.
    /// </summary>
    /// <remarks>
    /// INVALID_KIND used to be reported as "this platform build may not expose the
    /// collection", which sent #171 chasing a platform capability that was there all
    /// along. Both halves resolve kinds through the same <see cref="ObjectTypeRegistry"/>,
    /// so if this process planned a write to a kind the bridge does not recognise, the
    /// two binaries are from different builds — that is the thing to say.
    /// </remarks>
    private static string? BridgeFailureHint(string code, string kind, string name, bool isExtension)
    {
        if (string.Equals(code, "INVALID_KIND", StringComparison.Ordinal))
        {
            return $"The bridge does not recognise '{kind}', but this build resolves it to the " +
                   $"{ObjectTypeRegistry.Find(kind)?.ProviderCollection ?? "?"} provider collection — " +
                   "the bridge executable is from an older build. Rebuild it, or point D365FO_BRIDGE_PATH at a matching one.";
        }
        return isExtension
            ? $"Check `d365fo doctor` and the bridge log for why {kind} '{name}' was rejected."
            : null;
    }

    // ---------------------------------------------------------------- validation

    private static ToolResult<object>? ValidateRequest(ModifyRequest request, string kind)
    {
        if (!SupportedKinds.Contains(kind))
        {
            // 41 kinds is too many to print at a caller who mistyped one of them, so name the
            // near misses and point at the full list rather than filling the terminal.
            var close = SupportedKinds
                .Where(k => k.Contains(kind, StringComparison.OrdinalIgnoreCase)
                            || kind.Contains(k, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k.Length)
                .Take(5)
                .ToList();
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Unsupported object kind '{request.Kind}'.",
                close.Count > 0
                    ? $"Did you mean: {string.Join(", ", close)}? Full list: `d365fo schema --output json`."
                    : $"{SupportedKinds.Count} kinds are writable; see `d365fo schema --output json`.");
        }
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        // add-entity-permission names its entity once: as the member (CLI argument) or, in a batch
        // or MCP step, as dataEntity, the key the method grants use.
        if (string.IsNullOrWhiteSpace(request.Member)
            && !(request.Operation == Operation.AddEntityPermission && !string.IsNullOrWhiteSpace(request.DataEntity)))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A member name is required.");

        return request.Operation switch
        {
            _ when MethodModifyEngine.BatchOperations.Contains(request.Operation) => MethodModifyEngine.CheckStep(request, kind),
            _ when !string.IsNullOrWhiteSpace(request.After) && !string.IsNullOrWhiteSpace(request.Before) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Give --after or --before, not both."),
            _ when (!string.IsNullOrWhiteSpace(request.After) || !string.IsNullOrWhiteSpace(request.Before))
                   && !Positioned.Contains(request.Operation) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {CommandNameFor(request.Operation)}` does not take --after or --before.",
                    "They apply to add-control, move-control, add-field, add-field-group and add-menu-element."),
            Operation.MoveControl when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify move-control` applies to forms, not {kind}."),
            Operation.MoveControl when string.IsNullOrWhiteSpace(request.After) && string.IsNullOrWhiteSpace(request.Before)
                                       && string.IsNullOrWhiteSpace(request.Parent) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "`modify move-control` needs --after, --before or --parent: where the control goes."),
            Operation.AddMenuElement when !string.IsNullOrWhiteSpace(request.Before) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "`modify add-menu-element` takes --after, not --before."),
            not Operation.AddControl when request.Properties is { Count: > 0 } =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`properties` only applies to add-control, not {CommandNameFor(request.Operation)}.",
                    "Set a property of an existing control with control-property."),
            Operation.SetProperty when request.Clear && request.Value is not null =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "`modify property` takes --value or --clear, not both.",
                    "--clear removes the property, which puts it back to its default. --value sets it."),
            Operation.SetProperty when request.Value is null && !request.Clear =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--value is required for `modify property`.",
                    "To put the property back to its default, pass --clear instead."),
            Operation.AddField when kind != "table" && kind != "dataentityview" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify add-field` applies to tables and data entities, not {kind}.",
                    "Use `modify add-enum-value` for enums or `modify add-control` for forms."),
            Operation.AddField when kind == "table"
                                    && (request.Virtual || !string.IsNullOrWhiteSpace(request.DataSource)
                                        || !string.IsNullOrWhiteSpace(request.DataField)) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--data-source, --data-field and --virtual describe a data entity field, and a table field has none of them.",
                    "For a data entity pass `--kind entity` (or name the entity's data source with --data-source). " +
                    "For a table field pass only --edt."),
            Operation.AddField when kind == "table" && string.IsNullOrWhiteSpace(request.Type) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--edt is required for `modify add-field`."),
            Operation.AddField when kind == "dataentityview" && request.Virtual == !string.IsNullOrWhiteSpace(request.DataSource) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    request.Virtual
                        ? "A data entity field is either mapped to a data source or virtual, not both: pass --data-source or --virtual."
                        : "A data entity field needs --data-source (a field mapped to a data source of the entity) or --virtual (an unmapped field).",
                    "Mapped: `--data-source <DS> [--data-field <FIELD>]`, where --data-field defaults to the field's own name. " +
                    "Virtual: `--virtual --edt <EDT>`; postLoad or a computed method fills it."),
            Operation.AddField when kind == "dataentityview" && request.Virtual && string.IsNullOrWhiteSpace(request.Type) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--edt is required for a virtual field: it is the only thing that types it."),
            Operation.AddField when kind == "dataentityview" && request.Virtual && !string.IsNullOrWhiteSpace(request.DataField) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--data-field maps a field to a data source, and a virtual field has none.",
                    "Drop --data-field, or replace --virtual with --data-source <DS>."),
            Operation.AddField when kind == "dataentityview" && !request.Virtual && !string.IsNullOrWhiteSpace(request.Type) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "A mapped entity field takes its type from the data source field it maps, so --edt has nothing to set.",
                    "Drop --edt, or pass --virtual instead of --data-source for an unmapped field."),
            Operation.AddEnumValue when kind != "enum" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify add-enum-value` applies to enums, not {kind}."),
            Operation.AddControl when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify add-control` applies to forms, not {kind}."),
            Operation.AddControl when string.IsNullOrWhiteSpace(request.Type) && string.IsNullOrWhiteSpace(request.DataField) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--type is required for `modify add-control` (Grid, Group, TabPage, String, …), unless --datafield names the field to bind: then it follows from the field."),
            Operation.AddControl when !string.IsNullOrWhiteSpace(request.DataMethod)
                                      && !string.IsNullOrWhiteSpace(request.DataField) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "A control binds to a field or to a method, not both: pass --datafield or --data-method."),
            Operation.AddControl when !string.IsNullOrWhiteSpace(request.DataMethod)
                                      && string.IsNullOrWhiteSpace(request.DataSource) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--datasource is required with --data-method: it names the datasource whose method the control shows."),

            Operation.AddDataSource when kind is not ("form" or "dataentityview") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify add-data-source` applies to forms and data entities, not {kind}."),
            Operation.AddDataSource when string.IsNullOrWhiteSpace(request.Table) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--table is required for `modify add-data-source`."),
            Operation.AddDataSource when kind == "form" && !string.IsNullOrWhiteSpace(request.LinkType)
                                         && string.IsNullOrWhiteSpace(request.JoinSource) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--link-type describes a join, so it needs --join-source."),

            Operation.SetFieldProperty when kind is not ("table" or "dataentityview") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify field-property` applies to tables and data entities, not {kind}."),
            Operation.SetRelationProperty when kind is not ("table" or "dataentityview") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify relation-property` applies to tables and data entities, not {kind}."),
            Operation.SetFieldProperty or Operation.SetRelationProperty or Operation.SetDeleteActionProperty
                when request.Clear && request.Value is not null =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {CommandNameFor(request.Operation)}` takes --value or --clear, not both.",
                    "--clear removes the property, which puts it back to its default. --value sets it."),

            // ---- table-shaped operations ----
            _ when TableOnly.Contains(request.Operation) && kind != "table" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {CommandNameFor(request.Operation)}` applies to tables, not {kind}."),
            Operation.AddIndex when (request.Fields?.Count ?? 0) == 0 =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--field is required for `modify add-index` (repeat it; the order is the index's key order)."),
            Operation.AddFieldGroup when (request.Fields?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(request.Label) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--field is required for `modify add-field-group` (repeat it for each member).",
                    "To set the label of a group the table has, pass only --label."),
            Operation.AddRelation when string.IsNullOrWhiteSpace(request.RelatedTable) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--related-table is required for `modify add-relation`."),
            Operation.AddDeleteAction when string.IsNullOrWhiteSpace(request.RelatedTable) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--related-table is required for `modify add-delete-action`."),
            Operation.AddDeleteAction when !ValidDeleteActions.Contains(request.DeleteAction ?? "") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--action must be one of: {string.Join(", ", ValidDeleteActions)}."),
            Operation.RenameField when string.IsNullOrWhiteSpace(request.NewName) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--new-name is required for `modify rename-field`."),
            Operation.SetFieldProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify field-property` (AllowEdit, AllowEditOnCreate, Mandatory, HelpText, …)."),
            Operation.SetFieldProperty when request.Value is null && !request.Clear =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify field-property`.",
                    "To remove the property, which puts it back to its default, pass --clear instead."),
            Operation.SetRelationProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify relation-property` (Validate, RelatedTableCardinality, Cardinality, RelationshipType, …)."),
            Operation.SetRelationProperty when request.Value is null && !request.Clear =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify relation-property`.",
                    "To remove the property, which puts it back to its default, pass --clear instead."),
            Operation.SetDeleteActionProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify delete-action-property` (Relation, DeleteAction, …)."),
            Operation.SetDeleteActionProperty when request.Value is null && !request.Clear =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify delete-action-property`.",
                    "To remove the property, pass --clear instead."),
            Operation.SetControlProperty when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify control-property` applies to forms, not {kind}."),
            Operation.SetControlProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify control-property` (Caption, Style, MenuItemName, …)."),
            Operation.SetControlProperty when request.Value is null =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify control-property`."),
            Operation.SetDataSourceProperty when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify datasource-property` applies to forms, not {kind}."),
            Operation.SetDataSourceProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify datasource-property` (AllowCreate, AllowDelete, AllowEdit, InsertIfEmpty, LinkType, …)."),
            Operation.SetDataSourceProperty when request.Value is null =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify datasource-property`."),
            Operation.RenameControl when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify rename-control` applies to forms, not {kind}."),
            Operation.RenameControl when string.IsNullOrWhiteSpace(request.NewName) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--new-name is required for `modify rename-control`."),
            Operation.RenameControl when !System.Text.RegularExpressions.Regex.IsMatch(request.NewName!.Trim(), "^[A-Za-z_][A-Za-z0-9_]*$") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{request.NewName}' is not a control name: use letters, digits and underscores, not starting with a digit."),

            Operation.SetDataSourceFieldProperty when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify data-source-field-property` applies to forms, not {kind}.",
                    "A property of a table or data entity field is set with `modify field-property`."),
            Operation.SetDataSourceFieldProperty when string.IsNullOrWhiteSpace(request.DataSource) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The datasource is required for `modify data-source-field-property` (`dataSource` in a batch step)."),
            Operation.SetDataSourceFieldProperty when string.IsNullOrWhiteSpace(request.Property) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The property name is required for `modify data-source-field-property` (AllowEdit, Enabled, Mandatory, Visible, …)."),
            Operation.SetDataSourceFieldProperty when request.Value is null =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--value is required for `modify data-source-field-property`."),

            Operation.RemoveEnumValue when kind != "enum" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify remove-enum-value` applies to enums, not {kind}."),
            Operation.RemoveControl when kind != "form" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify remove-control` applies to forms, not {kind}."),

            _ when QueryOnly.Contains(request.Operation) && kind != "query" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {CommandNameFor(request.Operation)}` applies to AOT queries, not {kind}."),
            Operation.AddQueryRange when string.IsNullOrWhiteSpace(request.Member) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The range's field name is required for `modify add-query-range`."),

            Operation.AddMenuElement when kind != "menu" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"`modify add-menu-element` applies to menus, not {kind}."),
            Operation.AddMenuElement when !MenuElementTypes.ContainsKey(request.MenuElementType ?? "MenuItem") =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--type '{request.MenuElementType}' is not a menu element type.",
                    $"Use one of: {string.Join(", ", MenuElementTypes.Keys)}."),
            Operation.AddMenuElement when request.MenuItemType is not null
                && !NavigationScaffolder.MenuItemTypes.Contains(request.MenuItemType, StringComparer.OrdinalIgnoreCase) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--menu-item-type '{request.MenuItemType}' is not valid.",
                    $"Use one of: {string.Join(", ", NavigationScaffolder.MenuItemTypes)}."),
            _ when PrivilegeOnly.Contains(request.Operation) && kind != "securityprivilege" =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"`modify {CommandNameFor(request.Operation)}` applies to security privileges, not {kind}."),
            Operation.AddEntryPoint when string.IsNullOrWhiteSpace(request.EntryPointType) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "--type is required for `modify add-entry-point` (MenuItemDisplay, MenuItemAction, MenuItemOutput, ServiceOperation, Form, …)."),
            Operation.AddEntityMethodGrant or Operation.RemoveEntityMethodGrant when string.IsNullOrWhiteSpace(request.DataEntity) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The data entity is required for `modify {CommandNameFor(request.Operation)}`: a method grant sits under the grant of its entity."),
            Operation.AddEntityMethodGrant or Operation.RemoveEntityMethodGrant when string.IsNullOrWhiteSpace(request.Member) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The method name is required for `modify {CommandNameFor(request.Operation)}` (the X++ method, not the OData action name)."),
            Operation.AddEntityMethodGrant when request.Access is not null
                && !EntityAccess.TryParse(request.Access, out _, out var accessError) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--entity-access: {accessError} " +
                    "It is the grant written on the entity when the privilege does not grant it yet."),
            Operation.AddEntityPermission when !EntityAccess.TryParse(request.Access, out _, out var permissionError) =>
                ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--access is required for `modify add-entity-permission`. {permissionError}"),
            _ when ValidateSecurityReference(request, kind) is { } securityFailure => securityFailure,
            _ when ValidateServiceRequest(request, kind) is { } serviceFailure => serviceFailure,
            _ when ValidateQueryDataRequest(request, kind) is { } queryFailure => queryFailure,
            _ when ValidateTableMappingRequest(request, kind) is { } mappingFailure => mappingFailure,
            _ when ValidateMemberPropertyRequest(request, kind) is { } memberFailure => memberFailure,
            _ => null,
        };
    }

    /// <summary>Operations that take <see cref="ModifyRequest.After"/> or <see cref="ModifyRequest.Before"/>.</summary>
    private static readonly IReadOnlySet<Operation> Positioned = new HashSet<Operation>
    {
        Operation.AddControl, Operation.MoveControl, Operation.AddField, Operation.AddFieldGroup, Operation.AddMenuElement,
    };

    /// <summary>Operations that only make sense on an <c>AxQuery</c>.</summary>
    private static readonly IReadOnlySet<Operation> QueryOnly = new HashSet<Operation>
    {
        Operation.AddQueryRange, Operation.RemoveQueryRange,
    };

    /// <summary>Operations that only make sense on an <c>AxSecurityPrivilege</c>.</summary>
    private static readonly IReadOnlySet<Operation> PrivilegeOnly = new HashSet<Operation>
    {
        Operation.AddEntryPoint, Operation.RemoveEntryPoint,
        Operation.AddEntityMethodGrant, Operation.RemoveEntityMethodGrant,
        Operation.AddEntityPermission,
    };

    /// <summary>Operations that only make sense on an <c>AxTable</c>.</summary>
    private static readonly IReadOnlySet<Operation> TableOnly = new HashSet<Operation>
    {
        Operation.AddIndex, Operation.AddRelation, Operation.AddFieldGroup, Operation.AddDeleteAction,
        Operation.RemoveField, Operation.RemoveIndex, Operation.RemoveRelation,
        Operation.RemoveFieldGroup, Operation.RemoveDeleteAction, Operation.RenameField,
        Operation.SetDeleteActionProperty,
    };

    /// <summary>The four delete actions the platform defines. Anything else is a typo.</summary>
    private static readonly IReadOnlySet<string> ValidDeleteActions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Cascade", "Restricted", "CascadeRestricted", "None" };

    /// <summary>
    /// The name an operation is reached by on both surfaces: the <c>d365fo modify</c>
    /// subcommand, and the MCP <c>modify_object</c> <c>action</c>.
    /// </summary>
    /// <remarks>
    /// One spelling for both, because two spellings is how the surfaces came apart in the first
    /// place: MCP knew four of these actions and silently treated every other value as
    /// <see cref="Operation.SetProperty"/>, so <c>action="add-index"</c> wrote a property called
    /// "add-index" and reported success. Callers parse with
    /// <see cref="TryParseOperation"/>, which is built from this map, so an operation added to
    /// the enum is reachable from both surfaces or from neither.
    /// </remarks>
    public static string OperationName(Operation op) => CommandNameFor(op);

    private static readonly IReadOnlyDictionary<string, Operation> OperationsByName =
        BuildOperationLookup();

    private static Dictionary<string, Operation> BuildOperationLookup()
    {
        var map = new Dictionary<string, Operation>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in Enum.GetValues<Operation>())
        {
            map[CommandNameFor(op)] = op;
            // The same name without its hyphens, for clients that guess "addfield".
            map[CommandNameFor(op).Replace("-", "")] = op;
        }
        // Spellings of the property operation that read naturally but are not its command name.
        map["set-property"] = Operation.SetProperty;
        map["modify-property"] = Operation.SetProperty;
        return map;
    }

    /// <summary>Resolve an operation name to the operation, or fail — never to a default.</summary>
    public static bool TryParseOperation(string? name, out Operation operation)
    {
        operation = default;
        if (string.IsNullOrWhiteSpace(name)) return false;
        return OperationsByName.TryGetValue(name.Trim(), out operation);
    }

    /// <summary>Every operation name, in enum order — for error text that lists the alternatives.</summary>
    public static IReadOnlyList<string> OperationNames { get; } =
        Enum.GetValues<Operation>().Select(CommandNameFor).ToArray();

    /// <summary>The <c>modify</c> subcommand an operation is reached through, for error text.</summary>
    private static string CommandNameFor(Operation op) => op switch
    {
        Operation.SetProperty => "property",
        Operation.AddField => "add-field",
        Operation.AddEnumValue => "add-enum-value",
        Operation.AddControl => "add-control",
        Operation.AddIndex => "add-index",
        Operation.AddRelation => "add-relation",
        Operation.AddFieldGroup => "add-field-group",
        Operation.AddDeleteAction => "add-delete-action",
        Operation.RemoveField => "remove-field",
        Operation.RemoveIndex => "remove-index",
        Operation.RemoveRelation => "remove-relation",
        Operation.RemoveFieldGroup => "remove-field-group",
        Operation.RemoveDeleteAction => "remove-delete-action",
        Operation.RenameField => "rename-field",
        Operation.RemoveEnumValue => "remove-enum-value",
        Operation.RemoveControl => "remove-control",
        Operation.AddQueryRange => "add-query-range",
        Operation.RemoveQueryRange => "remove-query-range",
        Operation.AddEntryPoint => "add-entry-point",
        Operation.RemoveEntryPoint => "remove-entry-point",
        Operation.SetFieldProperty => "field-property",
        Operation.SetRelationProperty => "relation-property",
        Operation.SetDeleteActionProperty => "delete-action-property",
        Operation.AddDataSource => "add-data-source",
        Operation.SetControlProperty => "control-property",
        Operation.SetDataSourceProperty => "datasource-property",
        Operation.RenameControl => "rename-control",
        Operation.AddEntityMethodGrant => "add-entity-method-grant",
        Operation.AddMenuElement => "add-menu-element",
        Operation.MoveControl => "move-control",
        Operation.RemoveEntityMethodGrant => "remove-entity-method-grant",
        Operation.SetDataSourceFieldProperty => "data-source-field-property",
        Operation.SetIndexProperty => "index-property",
        Operation.SetEnumValueProperty => "enum-value-property",
        Operation.AddFullTextIndex => "add-full-text-index",
        Operation.RemoveFullTextIndex => "remove-full-text-index",
        Operation.AddMapping => "add-mapping",
        Operation.RemoveMapping => "remove-mapping",
        Operation.AddQueryDataSource => "add-query-data-source",
        Operation.RemoveQueryDataSource => "remove-query-data-source",
        Operation.AddQueryField => "add-query-field",
        Operation.RemoveQueryField => "remove-query-field",
        Operation.AddServiceOperation => "add-service-operation",
        Operation.RemoveServiceOperation => "remove-service-operation",
        Operation.SetServiceOperationProperty => "service-operation-property",
        Operation.AddGroupService => "add-group-service",
        Operation.RemoveGroupService => "remove-group-service",
        Operation.AddEntityPermission => "add-entity-permission",
        Operation.AddPrivilegeReference => "add-privilege",
        Operation.RemovePrivilegeReference => "remove-privilege",
        Operation.AddDutyReference => "add-duty",
        Operation.RemoveDutyReference => "remove-duty",
        Operation.AddMethod => "add-method",
        Operation.SetMethod => "method",
        Operation.RemoveMethod => "remove-method",
        _ => op.ToString(),
    };

    // ------------------------------------------------------------ target planning

    /// <summary>Where the write actually lands.</summary>
    /// <remarks>
    /// <c>Exists</c> is planned from the index and the disk, then replaced by what the live read
    /// found before anything is written: it decides between an update and a create, and a create
    /// replaces the file. <c>ExistingFile</c> is the extension's file when one is on disk.
    /// </remarks>
    internal sealed record WriteTarget(
        string Kind, string Name, string Model, bool IsExtension, bool Exists, string? ExistingFile = null);

    /// <summary>
    /// Decide whether to edit the base object or an extension of it. The rule is
    /// deliberately conservative: extend unless the base object demonstrably lives in a
    /// model this installation owns, because writing into a Microsoft or ISV model is the
    /// mistake that is expensive to undo.
    /// </summary>
    private static (WriteTarget? Target, ToolResult<object>? Failure) PlanTarget(
        ModifyRequest request, string kind, string baseModel, MetadataRepository? repo, List<string> warnings)
    {
        var forced = request.ExtensionSuffix is not null || request.RequireExtension;
        var baseWritable = !forced && IsCustomModel(baseModel, repo);

        if (baseWritable)
            return (new WriteTarget(kind, request.ObjectName, baseModel, IsExtension: false, Exists: true), null);

        var extensionType = ExtensionTypeFor(kind);
        if (extensionType is null)
        {
            if (request.RequireExtension || request.ExtensionSuffix is not null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{kind} objects have no extension form — there is nothing to extend.",
                    "Drop --extension, or make the change on the object itself."));
            }
            if (PathGuard.ReadOnlyRootOfModel(baseModel) is { } readOnlyRoot)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.ModelReadOnly,
                    $"{kind} '{request.ObjectName}' is in model '{baseModel}' under the read-only root '{readOnlyRoot}', " +
                    "and `modify` cannot put this kind in an extension.",
                    ReadOnlyRootException.Hint));
            }
            warnings.Add($"{kind} '{request.ObjectName}' lives in model '{baseModel}', which is not a configured custom model, " +
                         "and this kind has no extension form — modifying it in place.");
            return (new WriteTarget(kind, request.ObjectName, baseModel, IsExtension: false, Exists: true), null);
        }

        // AxTableExtension has no DeleteActions member, so the write could only be refused later:
        // as "extension not found", or as CHANGE_NOT_APPLIED once an extension had been made for it.
        var steps = request.Batch is { Count: > 0 } ? request.Batch : new[] { request };
        if (steps.Any(s => s.Operation is Operation.AddDeleteAction or Operation.RemoveDeleteAction))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Delete actions cannot be changed through a table extension, and '{request.ObjectName}' " +
                (forced
                    ? "was asked to be changed through one (--extension / --require-extension)."
                    : $"belongs to model '{baseModel}', which is not a configured custom model.") +
                " The platform's table extension has no delete actions. Nothing was written.",
                $"Handle the delete in code instead: a Deleted or Deleting data event handler (`d365fo generate event-handler <CLASS> --source-kind Table --source-object {request.ObjectName} --event Deleted`), " +
                $"or Chain of Command on delete() (`d365fo generate coc {request.ObjectName} --method delete`). " +
                "A table of your own model takes the action directly, without --extension."));
        }

        // Catch a type the AOT models but the provider exposes no channel for here,
        // rather than letting the bridge answer INVALID_KIND from three layers down.
        if (extensionType.ProviderCollection is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{extensionType.RootElement} cannot be written through the metadata provider, " +
                $"so '{request.ObjectName}' cannot be extended.",
                $"Scaffold the extension with `d365fo generate extension` and edit the {extensionType.RootElement} file instead."));
        }

        var extKind = extensionType.Kind;

        var extModel = request.ExtensionModel ?? FirstCustomModel(repo);
        if (string.IsNullOrWhiteSpace(extModel))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
                $"Cannot extend {kind} '{request.ObjectName}': no target model. Its own model '{baseModel}' is not a " +
                "configured custom model, so the change must go into an extension.",
                "Set D365FO_CUSTOM_MODELS, or pass --extension-model <MODEL>."));
        }

        var suffix = ExistingSuffix(request, kind, extModel!, repo);
        if (suffix is null)
        {
            if (ExtensionSuffix.Problem(request.ExtensionSuffix) is { } suffixProblem)
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, suffixProblem));
            suffix = ExtensionSuffix.Resolve(request.ExtensionSuffix, "Extension", repo, extModel, out var suffixWarning);
            if (suffixWarning is not null) warnings.Add(suffixWarning);
        }
        var extName = $"{request.ObjectName}.{suffix}";

        // An extension name is unique across models and the provider reads by name alone, so one
        // that lives in another model would be read there and written, contents and all, here.
        var home = ExtensionHome(extensionType, extName, extModel, repo);
        if (home is { } found && !string.Equals(found.Model, extModel, StringComparison.OrdinalIgnoreCase))
        {
            if (request.ExtensionModel is not null || !IsCustomModel(found.Model, repo))
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                    $"Extension '{extName}' already exists in model '{found.Model}', so it cannot be written to '{extModel}'. Nothing was written.",
                    IsCustomModel(found.Model, repo)
                        ? $"Pass --extension-model {found.Model} to change that one, or --extension <SUFFIX> with another suffix for a new one."
                        : "Pass --extension <SUFFIX> with a suffix of your own."));
            }
            extModel = found.Model;
        }

        if (!forced)
        {
            warnings.Add($"{kind} '{request.ObjectName}' belongs to model '{baseModel}', {NotOwned(baseModel)} — " +
                         $"the change was written to extension '{extName}' in '{extModel}' instead.");
        }

        return (new WriteTarget(extKind, extName, extModel!, IsExtension: true, Exists: home is not null, home?.File), null);
    }

    /// <summary>
    /// The suffix an existing extension of the same object already uses in <paramref name="model"/>,
    /// so the model does not accumulate <c>CustTable.Fleet</c> alongside <c>CustTable.Extension</c>.
    /// Without a named model and a configured suffix, one in another custom model counts too. The
    /// suffix of a Microsoft or ISV extension is not ours to write to. Null when the caller named a
    /// suffix or there is no such extension.
    /// </summary>
    /// <remarks>
    /// Only the object's own kind counts. CustTable is a table and a form, and Microsoft's models
    /// extend both: taking any extension named the new table extension after whichever one the index
    /// listed first.
    /// </remarks>
    private static string? ExistingSuffix(ModifyRequest request, string kind, string model, MetadataRepository? repo)
    {
        if (repo is null || ExtensionSuffix.Normalize(request.ExtensionSuffix) is not null) return null;
        try
        {
            var candidates = repo.FindExtensions(request.ObjectName, null)
                .Where(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) && e.ExtensionName.Contains('.'))
                .ToList();
            var existing = (candidates.FirstOrDefault(e => string.Equals(e.Model, model, StringComparison.OrdinalIgnoreCase))
                            // An explicit model is where the extension goes; do not borrow from others.
                            ?? (request.ExtensionModel is null && ExtensionSuffix.Configured() is null
                                ? candidates.FirstOrDefault(e => IsCustomModel(e.Model, repo))
                                : null))
                ?.ExtensionName;
            return existing?[(existing.IndexOf('.') + 1)..];
        }
        catch { return null; /* index hiccup — the default suffix is always safe */ }
    }

    /// <summary>
    /// The model that already holds the extension, and its file when one is on disk; null when
    /// neither the disk nor the index knows it.
    /// </summary>
    /// <remarks>
    /// The disk is asked first. The index alone used to decide, and it holds no extension written
    /// since its last refresh and held no data entity extension at all, so those were taken for
    /// new and replaced by an empty document carrying only the added member.
    /// </remarks>
    private static (string Model, string? File)? ExtensionHome(
        ObjectTypeInfo extensionType, string extensionName, string extensionModel, MetadataRepository? repo)
    {
        var roots = D365FoSettings.FromEnvironment().ModelRoots;
        foreach (var model in new[] { extensionModel, ModelOnDisk(extensionType.Kind, extensionName) })
        {
            if (model is null || IndexSync.FindModelDir(roots, model) is not { } dir) continue;
            var file = Path.Combine(dir, extensionType.AotSubfolder, extensionName + ".xml");
            if (File.Exists(file)) return (model, file);
        }

        if (repo is null) return null;
        try
        {
            var row = repo.FindExtensions(extensionName[..extensionName.IndexOf('.')], null)
                .Where(e => string.Equals(e.Kind + "Extension", extensionType.Kind, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(e.ExtensionName, extensionName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => string.Equals(e.Model, extensionModel, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (row is null) return null;
            if (string.IsNullOrWhiteSpace(row.SourcePath)) return (row.Model, null);
            // A row whose file is gone is an extension deleted since the last refresh.
            return File.Exists(row.SourcePath) ? (row.Model, row.SourcePath) : null;
        }
        catch { return null; }
    }

    /// <summary>Why <see cref="IsCustomModel"/> said no, as the end of a sentence about the model.</summary>
    internal static string NotOwned(string? model)
        => PathGuard.ReadOnlyRootOfModel(model) is { } root
            ? $"which is in the read-only root '{root}'"
            : "which is not a configured custom model";

    /// <summary>
    /// Whether objects of <paramref name="model"/> may be changed in place: it is one of
    /// D365FO_CUSTOM_MODELS and not in a read-only root.
    /// </summary>
    internal static bool IsCustomModel(string model, MetadataRepository? repo)
    {
        if (PathGuard.ReadOnlyRootOfModel(model) is not null) return false;

        // The index's IsCustom flag is authoritative when available (it is computed from
        // D365FO_CUSTOM_MODELS at extract time); otherwise fall back to matching the
        // configured patterns directly.
        if (repo is not null)
        {
            try
            {
                var known = repo.ListModels().FirstOrDefault(m =>
                    string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
                if (known is not null) return known.IsCustom;
            }
            catch { /* fall through to the pattern check */ }
        }
        return new ModelMatcher(D365FoSettings.FromEnvironment().CustomModels).IsMatch(model);
    }

    private static string? FirstCustomModel(MetadataRepository? repo)
    {
        var configured = D365FoSettings.FromEnvironment().CustomModels;
        // A literal (glob-free) entry names a model directly and is the safest default.
        var literal = configured.FirstOrDefault(p => !p.Contains('*') && !p.Contains('?') && !p.StartsWith('!')
                                                     && PathGuard.ReadOnlyRootOfModel(p) is null);
        if (literal is not null) return literal;

        if (repo is null) return null;
        try { return repo.ListModels().FirstOrDefault(m => m.IsCustom && PathGuard.ReadOnlyRootOfModel(m.Name) is null)?.Name; }
        catch { return null; }
    }

    // ------------------------------------------------------------------- read leg

    private static string Canonical(XDocument doc, WriteTarget target)
    {
        if (target.Kind == "formextension") ContractNamespaceApplier.Apply(doc);
        ContractOrderCanonicalizer.Apply(doc);
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// A failure when the provider would not store part of what the edit added; null otherwise.
    /// </summary>
    /// <remarks>
    /// An element or a value that does not arrive at all fails the call. A value that arrives
    /// spelled differently is only reported: the provider normalises some (a decimal, a number
    /// with leading zeros). A bridge that cannot answer is not a reason to refuse the write.
    /// </remarks>
    private static ToolResult<object>? LostByTheEdit(
        BridgeClient client, WriteTarget target, string beforeXml, string afterXml, List<string> warnings)
    {
        var after = DroppedByProvider(client, target.Kind, afterXml);
        if (after.Count == 0) return null;
        var added = after.Except(DroppedByProvider(client, target.Kind, beforeXml), StringComparer.Ordinal).ToList();

        var absent = added.Where(d =>
            d.Contains("— no such property", StringComparison.Ordinal)
            || d.Contains("— the whole element did not apply", StringComparison.Ordinal)
            || d.Contains("— not present in the loaded object", StringComparison.Ordinal)
            || d.EndsWith("(object has <null>)", StringComparison.Ordinal)).ToList();
        if (absent.Count > 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.ChangeNotApplied,
                $"The metadata model of {target.Kind} '{target.Name}' would not store: {string.Join("; ", absent)}. Nothing was written.",
                target.IsExtension
                    ? "An extension holds only its own members. A property of the base object is changed there, "
                      + "or with the operation that writes a property modification."
                    : "Check the property name and where it belongs.");

        foreach (var changed in added)
            warnings.Add($"The provider stores this differently from how it was given: {changed}");
        return null;
    }

    private static IReadOnlyList<string> DroppedByProvider(BridgeClient client, string kind, string xml)
    {
        try
        {
            var result = client.SendAsync("validateArtifact", new JsonObject { ["kind"] = kind, ["xml"] = xml })
                .GetAwaiter().GetResult();
            if ((bool?)result?["deserialized"] != true || result["dropped"] is not JsonArray dropped) return [];
            return dropped.Select(d => (string?)d).OfType<string>().ToList();
        }
        catch (BridgeException)
        {
            return [];
        }
    }

    private static (XDocument? Doc, string? PreImage, ToolResult<object>? Failure) ReadOrCreate(
        BridgeClient client, WriteTarget target, string kind)
    {
        // An extension is always looked up live, whatever the index says: taking an existing one
        // for new would replace everything it holds with the one member being added.
        var (existing, existingXml, failure) = ReadObjectDocument(client, target.Kind, target.Name, target.IsExtension ? kind : null);
        if (failure is null || !target.IsExtension || failure.Error!.Code != NotFoundCodeFor(kind))
            return (existing, existingXml, failure);

        if (target.ExistingFile is not null)
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"'{target.ExistingFile}' exists, but the metadata provider could not read {target.Kind} '{target.Name}'. " +
                "Nothing was written, because writing it as a new extension would replace what the file holds.",
                "Check that the file is valid XML and that D365FO_PACKAGES_PATH is the folder it is in (`d365fo doctor`)."));
        }
        if (target.Exists) return (null, null, failure);

        // A brand-new extension object: start from the minimal shape the scaffolder
        // emits, so the document the bridge deserializes is the same one
        // `generate extension` would have produced. The registry owns the root
        // element — PlanTarget already refused any kind it does not know.
        var root = ExtensionTypeFor(kind)?.RootElement
                   ?? ObjectTypeRegistry.Find(target.Kind)?.RootElement
                   ?? throw new InvalidOperationException($"No registered AOT type for '{target.Kind}'.");
        var fresh = new XDocument(new XElement(root, new XElement("Name", target.Name)));
        return (fresh, null, null);
    }

    private static (XDocument? Doc, string? PreImage, ToolResult<object>? Failure) ReadObjectDocument(
        BridgeClient client, string kind, string name, string? baseKind = null)
    {
        JsonObject? readResult;
        try
        {
            readResult = client.SendAsync("readObjectXml", new JsonObject
            {
                ["kind"] = kind,
                ["name"] = name,
            }).GetAwaiter().GetResult();
        }
        catch (BridgeException ex)
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired,
                "Bridge error while reading the object: " + ex.Message));
        }

        if (readResult is null)
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired, "Bridge returned no result for readObjectXml."));
        if ((bool?)readResult["ok"] != true)
        {
            var code = (string?)readResult["error"] ?? "READ_FAILED";
            var msg = (string?)readResult["message"] ?? "unknown error";
            return (null, null, ToolResult<object>.Fail(code == "NOT_FOUND" ? NotFoundCodeFor(baseKind ?? kind) : code,
                $"Bridge could not read {kind} '{name}': {msg}",
                BridgeFailureHint(code, kind, name, baseKind is not null)));
        }

        var xml = (string?)readResult["xml"];
        if (string.IsNullOrWhiteSpace(xml))
            return (null, null, ToolResult<object>.Fail("READ_FAILED", $"Bridge returned an empty xml payload for {name}."));

        try
        {
            return (XDocument.Parse(xml), xml, null);
        }
        catch (Exception ex)
        {
            return (null, null, ToolResult<object>.Fail("READ_FAILED", "Could not parse XML returned by the bridge: " + ex.Message));
        }
    }

    // ------------------------------------------------------------------ edit leg

    private static (object? Applied, ToolResult<object>? Failure) ApplyOperation(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo,
        List<string> warnings, BridgeClient client)
        => request.Operation switch
        {
            Operation.SetProperty => SetProperty(doc, request, target),
            Operation.AddField when request.Kind == "dataentityview" => AddEntityField(doc, request, target, repo, warnings),
            Operation.AddField => AddField(doc, request, repo, warnings),
            Operation.AddEnumValue => AddEnumValue(doc, request),
            Operation.AddControl => AddControl(doc, request, target, repo, warnings, client),
            Operation.SetControlProperty => SetControlProperty(doc, request, target, repo, client),
            Operation.SetDataSourceProperty => SetDataSourceProperty(doc, request, target),
            Operation.RenameControl => RenameControl(doc, request, target, warnings),
            Operation.SetDataSourceFieldProperty => SetDataSourceFieldProperty(doc, request, target, repo, warnings, client),
            Operation.AddDataSource when request.Kind == "dataentityview" => AddEntityDataSource(doc, request, repo, warnings),
            Operation.AddDataSource => AddDataSource(doc, request, target, repo, warnings, client),
            Operation.AddIndex => AddIndex(doc, request, target, repo),
            Operation.AddRelation => AddRelation(doc, request, target, repo),
            Operation.AddFieldGroup => AddFieldGroup(doc, request, target, warnings, client),
            Operation.RemoveField => RemoveField(doc, request, warnings),
            Operation.AddDeleteAction => AddDeleteAction(doc, request),
            Operation.RenameField => RenameField(doc, request),
            Operation.SetFieldProperty => SetFieldProperty(doc, request, target),
            Operation.SetRelationProperty => SetRelationProperty(doc, request, target),
            Operation.SetDeleteActionProperty => SetDeleteActionProperty(doc, request, target),
            Operation.RemoveControl => RemoveControl(doc, request),
            Operation.AddQueryRange => AddQueryRange(doc, request),
            Operation.RemoveQueryRange => RemoveQueryRange(doc, request),
            Operation.AddEntryPoint => AddEntryPoint(doc, request, repo, warnings),
            Operation.RemoveEntryPoint => RemoveEntryPoint(doc, request),
            Operation.AddEntityMethodGrant => AddEntityMethodGrant(doc, request, repo, warnings),
            Operation.AddMenuElement => AddMenuElement(doc, request, target),
            Operation.MoveControl => MoveControl(doc, request, target),
            Operation.RemoveEntityMethodGrant => RemoveEntityMethodGrant(doc, request),
            Operation.AddEntityPermission => AddEntityPermission(doc, request),
            Operation.RemoveFieldGroup => RemoveFieldGroup(doc, request),
            Operation.SetIndexProperty or Operation.SetEnumValueProperty => SetMemberProperty(doc, request, target),
            Operation.SetServiceOperationProperty => SetServiceOperationProperty(doc, request, target, repo, warnings),
            Operation.AddFullTextIndex => AddFullTextIndex(doc, request, target, repo, client),
            Operation.RemoveFullTextIndex => RemoveTableMember(doc, request, target, "FullTextIndexes", "Name", "full-text index"),
            Operation.AddMapping => AddMapping(doc, request, target, repo, warnings),
            Operation.RemoveMapping => RemoveTableMember(doc, request, target, "Mappings", "MappingTable", "mapping to map"),
            Operation.AddQueryDataSource => AddQueryDataSource(doc, request, target, repo, warnings),
            Operation.RemoveQueryDataSource => RemoveQueryDataSource(doc, request, target, warnings),
            Operation.AddQueryField => AddQueryField(doc, request, target, repo, warnings),
            Operation.RemoveQueryField => RemoveQueryField(doc, request, target, warnings),
            Operation.AddServiceOperation => AddServiceOperation(doc, request, repo, warnings),
            Operation.RemoveServiceOperation => RemoveServiceOperation(doc, request),
            Operation.AddGroupService => AddGroupService(doc, request, repo, warnings),
            Operation.RemoveGroupService => RemoveGroupService(doc, request),
            _ when SecurityReferenceOperations.ContainsKey(request.Operation) =>
                ModifySecurityReference(doc, request, target, repo, warnings),
            _ when Removals.TryGetValue(request.Operation, out var shape) => RemoveMember(doc, request, shape),
            _ => (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unhandled operation {request.Operation}.")),
        };

    /// <summary>
    /// The container element under the root, created in place if the object does not have one yet.
    /// </summary>
    /// <remarks>
    /// Creating it by appending to the root is only safe because the write path canonicalises
    /// member order before serialising — see the comment at the write-back step. Without that,
    /// a collection appended after a later-ordered sibling is dropped on read.
    /// </remarks>
    private static XElement EnsureCollection(XElement root, string name)
    {
        var existing = root.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        if (existing is not null) return existing;

        var created = new XElement(root.Name.Namespace + name);
        root.Add(created);
        return created;
    }

    private static bool HasNamed(XElement collection, string key, string value) =>
        collection.Elements().Any(e => string.Equals(LocalValue(e, key), value, StringComparison.OrdinalIgnoreCase));

    private static (object?, ToolResult<object>?) AddIndex(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var indexes = EnsureCollection(root, "Indexes");

        if (HasNamed(indexes, "Name", request.Member))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Index '{request.Member}' already exists on {request.ObjectName}.",
                $"Drop it first with `d365fo modify remove-index {request.ObjectName} {request.Member}`."));
        }

        // Every named field must exist on the table, or the index is one the AOS will refuse
        // after a build cycle has already been paid for.
        var known = KnownIndexableFields(root, request, target, repo);
        if (known is not null)
        {
            var missing = request.Fields!.Where(f => !known.Contains(f) && !SystemFieldNames.Contains(f)).ToList();
            if (missing.Count > 0)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                    $"{request.ObjectName} has no field named {string.Join(", ", missing.Select(m => $"'{m}'"))}.",
                    $"See the real field list with `d365fo get table {request.ObjectName}`."));
            }
        }

        var index = new XElement(ns + "AxTableIndex",
            new XElement(ns + "Name", request.Member),
            request.AlternateKey ? new XElement(ns + "AlternateKey", "Yes") : null,
            // An absent AllowDuplicates means No (unique) — the standard application omits it on
            // its unique indexes and spells out Yes on the others — so a non-unique index has to
            // say Yes. Unique keeps the explicit No it always had.
            new XElement(ns + "AllowDuplicates", request.AllowDuplicates ? "Yes" : "No"),
            new XElement(ns + "Fields",
                request.Fields!.Select(f => new XElement(ns + "AxTableIndexField",
                    new XElement(ns + "DataField", f)))));

        indexes.Add(index);
        return (new
        {
            index = request.Member,
            fields = request.Fields,
            unique = !request.AllowDuplicates,
            alternateKey = request.AlternateKey,
        }, null);
    }

    /// <summary>
    /// The fields an index on <paramref name="request"/>'s table may name, or null when they
    /// cannot be determined and the check has to be skipped.
    /// </summary>
    /// <remarks>
    /// For a table this is its own <c>&lt;Fields&gt;</c>. For a table extension the document only
    /// holds the fields that extension adds, so checking it alone refused every base-table
    /// field (an index on <c>VendInvoiceInfoTable.Num</c> came back FIELD_NOT_FOUND) and skipped
    /// the check entirely when the extension added none. An extension index may name the base
    /// table's fields (from the index), its own, and those of the table's other extensions.
    /// </remarks>
    private static HashSet<string>? KnownIndexableFields(
        XElement root, ModifyRequest request, WriteTarget target, MetadataRepository? repo)
    {
        var known = DeclaredFieldNames(root);
        if (!target.IsExtension)
            return known.Count > 0 ? known : null;

        IReadOnlyList<TableFieldInfo>? baseFields = null;
        try { baseFields = repo?.GetTableDetails(request.ObjectName)?.Fields; }
        catch { /* no usable index — fall through to "cannot tell" */ }
        if (baseFields is null || baseFields.Count == 0)
            return null;

        known.UnionWith(baseFields.Select(f => f.Name));

        IReadOnlyList<ObjectExtensionInfo> siblings = Array.Empty<ObjectExtensionInfo>();
        try { siblings = repo!.FindExtensions(request.ObjectName, null); }
        catch { /* the base fields alone still make a useful check */ }
        foreach (var ext in siblings)
        {
            if (string.Equals(ext.ExtensionName, target.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(ext.SourcePath) || !File.Exists(ext.SourcePath)) continue;
            try
            {
                var extRoot = XDocument.Load(ext.SourcePath).Root;
                if (extRoot?.Name.LocalName == "AxTableExtension")
                    known.UnionWith(DeclaredFieldNames(extRoot));
            }
            catch { /* an unreadable sibling only narrows the check */ }
        }
        return known;
    }

    private static HashSet<string> DeclaredFieldNames(XElement root) =>
        (root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields")?.Elements()
            ?? Enumerable.Empty<XElement>())
        .Select(e => LocalValue(e, "Name"))
        .Where(n => !string.IsNullOrEmpty(n))
        .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

    /// <summary>Fields the kernel puts on every table; they are indexable but never declared.</summary>
    private static readonly IReadOnlySet<string> SystemFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RecId", "RecVersion", "DataAreaId", "Partition", "createdBy", "createdDateTime",
        "modifiedBy", "modifiedDateTime", "createdTransactionId", "modifiedTransactionId",
    };

    /// <summary>
    /// Refuse a relation constraint on a field its table does not have, which the compiler
    /// rejects ("Field 'X' does not exist") only at the next build. Null when every field is
    /// known, or when the table's fields cannot be determined.
    /// </summary>
    /// <remarks>
    /// Wider than the check of an index, because shipped relations name more than declared
    /// fields: <c>TableId</c> (<c>CustInvoiceTable</c>), one element of an array field
    /// (<c>sortingId[1]</c> on <c>ProjTable</c>), and a derived table has its base tables' fields.
    /// </remarks>
    private static ToolResult<object>? UnknownRelationFields(
        XElement root, ModifyRequest request, WriteTarget target, MetadataRepository? repo, IEnumerable<string> fields)
    {
        var known = KnownIndexableFields(root, request, target, repo);
        if (known is null) return null;

        var baseTable = target.IsExtension ? request.ObjectName : LocalValue(root, "Extends");
        if (!string.IsNullOrWhiteSpace(baseTable))
        {
            var inherited = FieldsThroughInheritance(baseTable!, repo);
            if (inherited is null) return null;
            known.UnionWith(inherited);
        }

        var missing = fields
            .Where(f => !known.Contains(WithoutArrayElement(f)) && !SystemFields.Contains(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return missing.Count == 0
            ? null
            : ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                $"{request.ObjectName} has no field named {string.Join(", ", missing.Select(m => $"'{m}'"))}. Nothing was written.",
                $"See the real field list with `d365fo get table {request.ObjectName}`, or add the field first: " +
                $"`d365fo modify add-field {request.ObjectName} {missing[0]} --edt <EDT>`.");
    }

    /// <summary><c>sortingId[1]</c> as <c>sortingId</c>; any other name as it is.</summary>
    private static string WithoutArrayElement(string field)
    {
        var open = field.IndexOf('[');
        return open > 0 && field.EndsWith(']') && int.TryParse(field.AsSpan(open + 1, field.Length - open - 2), out _)
            ? field[..open]
            : field;
    }

    private static (object?, ToolResult<object>?) AddRelation(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var relations = EnsureCollection(root, "Relations");
        var relationName = string.IsNullOrWhiteSpace(request.RelationName) ? request.Member : request.RelationName!.Trim();

        if (HasNamed(relations, "Name", relationName))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Relation '{relationName}' already exists on {request.ObjectName}.",
                string.IsNullOrWhiteSpace(request.RelationName)
                    ? "Name the new one with --name (the convention is the related table's name)."
                    : null));
        }

        // The values are checked against the AxTableRelation contract, so a typo such as
        // "ZeroToOne" is refused instead of written as a value the reader rejects.
        var contract = MetadataContracts.Find("AxTableRelation");
        var (cardinality, cFail) = ContractValue(contract, "AxTableRelation", "Cardinality", request.Cardinality ?? "ZeroMore", "--cardinality");
        if (cFail is not null) return (null, cFail);
        var (relationshipType, rFail) = ContractValue(contract, "AxTableRelation", "RelationshipType", request.RelationshipType ?? "Association", "--relationship-type");
        if (rFail is not null) return (null, rFail);
        string? onDelete = null;
        if (!string.IsNullOrWhiteSpace(request.OnDelete))
        {
            var (od, odFail) = ContractValue(contract, "AxTableRelation", "OnDelete", request.OnDelete!, "--on-delete");
            if (odFail is not null) return (null, odFail);
            onDelete = od;
        }

        // Visual Studio's own relations on an optional field say ZeroOne: a record need not
        // point at a related record. ExactlyOne is kept where the field is mandatory, or not in
        // this file (a base table's field, related from an extension), as before.
        string relatedCardinality;
        if (request.RelatedCardinality is not null)
        {
            var (rc, rcFail) = ContractValue(contract, "AxTableRelation", "RelatedTableCardinality", request.RelatedCardinality, "--related-cardinality");
            if (rcFail is not null) return (null, rcFail);
            relatedCardinality = rc!;
        }
        else
        {
            var field = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields")?.Elements().FirstOrDefault(e =>
                string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
            relatedCardinality = field is not null && !string.Equals(LocalValue(field, "Mandatory"), "Yes", StringComparison.OrdinalIgnoreCase)
                ? "ZeroOne"
                : "ExactlyOne";
        }

        // The constraint's concrete i:type is mandatory: AxTableRelationConstraint is abstract
        // and the metadata reader throws on it, the same way an untyped AxTableField does.
        var relatedField = string.IsNullOrWhiteSpace(request.RelatedField) ? request.Member : request.RelatedField!;
        var pairs = new List<(string Field, string Related)> { (request.Member, relatedField) };
        foreach (var raw in request.RelationConstraints ?? [])
        {
            var eq = raw.IndexOf('=');
            var f = (eq >= 0 ? raw[..eq] : raw).Trim();
            var r = (eq >= 0 ? raw[(eq + 1)..] : raw).Trim();
            if (f.Length == 0 || r.Length == 0)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--constraint '{raw}' is not <FIELD>=<RELATED-FIELD>.",
                    "For example --constraint InvoiceId=InvoiceId, or --constraint InvoiceId when both have the same name."));
            }
            if (pairs.Any(p => string.Equals(p.Field, f, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Field '{f}' is in the relation twice.",
                    "Give each field of this table once: <FIELD> and each --constraint name different fields."));
            }
            pairs.Add((f, r));
        }
        var constraints = new XElement(ns + "Constraints", pairs.Select(p =>
            new XElement(ns + "AxTableRelationConstraint",
                new XAttribute(xsi + "type", "AxTableRelationConstraintField"),
                new XElement(ns + "Name", p.Field),
                new XElement(ns + "Field", p.Field),
                new XElement(ns + "RelatedField", p.Related))));
        var names = new HashSet<string>(pairs.Select(p => p.Field), StringComparer.OrdinalIgnoreCase);
        var ownFields = pairs.Select(p => p.Field).ToList();

        var fixedFields = new List<object>();
        foreach (var (raw, related) in (request.FixedConstraints ?? []).Select(f => (f, false))
                     .Concat((request.RelatedFixedConstraints ?? []).Select(f => (f, true))))
        {
            var option = related ? "--related-fixed" : "--fixed";
            var (name, valueElement, fail) = FixedConstraint(raw, option, ns);
            if (fail is not null) return (null, fail);
            var constraintName = names.Add(name!) ? name! : name + (related ? "_Related" : "_Fixed");
            names.Add(constraintName);
            if (!related) ownFields.Add(name!);
            constraints.Add(new XElement(ns + "AxTableRelationConstraint",
                new XAttribute(xsi + "type", related ? "AxTableRelationConstraintRelatedFixed" : "AxTableRelationConstraintFixed"),
                new XElement(ns + "Name", constraintName),
                new XElement(ns + (related ? "RelatedField" : "Field"), name),
                valueElement));
            fixedFields.Add(new { kind = related ? "relatedFixed" : "fixed", field = name, value = valueElement!.Value });
        }

        if (UnknownRelationFields(root, request, target, repo, ownFields) is { } unknown) return (null, unknown);

        // Elements in the order Visual Studio writes them: Name, Cardinality, OnDelete,
        // RelatedTable, RelatedTableCardinality, RelationshipType, Validate, Constraints.
        var relation = new XElement(ns + "AxTableRelation",
            request.ForeignKey ? new XAttribute(xsi + "type", "AxTableRelationForeignKey") : null,
            new XElement(ns + "Name", relationName),
            new XElement(ns + "Cardinality", cardinality!),
            onDelete is null ? null : new XElement(ns + "OnDelete", onDelete),
            new XElement(ns + "RelatedTable", request.RelatedTable!),
            new XElement(ns + "RelatedTableCardinality", relatedCardinality),
            new XElement(ns + "RelationshipType", relationshipType!));
        if (request.NoValidate) relation.Add(new XElement(ns + "Validate", "No"));
        relation.Add(constraints);

        if (root.Attributes().All(a => a.Value != xsi.NamespaceName))
            root.SetAttributeValue(XNamespace.Xmlns + "i", xsi.NamespaceName);

        relations.Add(relation);
        return (new
        {
            relation = relationName,
            relatedTable = request.RelatedTable,
            field = request.Member,
            relatedField,
            fields = pairs.Select(p => new { field = p.Field, relatedField = p.Related }).ToList(),
            type = request.ForeignKey ? "AxTableRelationForeignKey" : "AxTableRelation",
            onDelete,
            cardinality,
            relatedTableCardinality = relatedCardinality,
            relationshipType,
            validate = request.NoValidate ? "No" : "Yes",
            fixedConstraints = fixedFields,
        }, null);
    }

    /// <summary>
    /// One <c>--fixed</c> / <c>--related-fixed</c> value, <c>Field=Value</c>: the field, and the
    /// value element Visual Studio writes, <c>Value</c> for an integer or <c>ValueStr</c> for
    /// <c>Enum::Value</c>.
    /// </summary>
    private static (string? Field, XElement? Value, ToolResult<object>? Failure) FixedConstraint(string raw, string option, XNamespace ns)
    {
        var eq = raw.IndexOf('=');
        var field = eq > 0 ? raw[..eq].Trim() : string.Empty;
        var value = eq > 0 ? raw[(eq + 1)..].Trim() : string.Empty;
        if (field.Length == 0 || value.Length == 0)
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{option} '{raw}' is not <FIELD>=<VALUE>.",
                $"For example {option} ModuleType=MarkupModuleType::Vend, or {option} ModuleType=2."));
        }
        if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            return (field, new XElement(ns + "Value", value), null);
        var sep = value.IndexOf("::", StringComparison.Ordinal);
        if (sep > 0 && sep < value.Length - 2)
            return (field, new XElement(ns + "ValueStr", value), null);
        return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{option} '{raw}': the value '{value}' is neither an integer nor <Enum>::<Value>.",
            $"Name the enum too, as Visual Studio writes it: {option} {field}=<Enum>::{value}."));
    }

    /// <summary>
    /// A property name and value checked against <paramref name="contract"/>: the property must be
    /// a member, and an enum-typed value one of the enum's values (NoYes also takes true/false).
    /// Returns the value in the contract's spelling.
    /// </summary>
    private static (string? Value, ToolResult<object>? Failure) ContractValue(
        MetadataContract? contract, string axType, string property, string value, string what)
    {
        value = value.Trim();
        if (contract?.EnumFor(property) is { } enumName && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
        {
            if (enumName is "NoYes" or "AutoNoYes" && bool.TryParse(value, out var flag)) value = flag ? "Yes" : "No";
            var match = allowed.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{what} '{value}' is not a value of {enumName}, which {axType}.{property} takes.",
                    $"Use one of: {string.Join(", ", allowed)}."));
            }
            return (match, null);
        }
        return (value, null);
    }

    /// <summary>
    /// Set or clear one property of one relation (Validate, RelatedTableCardinality, OnDelete, …)
    /// of a table, or of a data entity (Role, RelatedDataEntityRole, …), checked against the
    /// relation's own contract: its <c>i:type</c> when it has one (a foreign key has members the
    /// base relation does not), else <c>AxTableRelation</c> / <c>AxDataEntityViewRelation</c>.
    /// </summary>
    private static (object?, ToolResult<object>?) SetRelationProperty(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        var isEntity = request.Kind == "dataentityview";
        return SetMemberProperty(doc, request, target,
            container: "Relations",
            baseType: isEntity ? "AxDataEntityViewRelation" : "AxTableRelation",
            what: "relation",
            fixedMembers: ["Name", "Constraints"],
            fixedHint: isEntity
                ? "No modify command removes or adds a relation of a data entity; change it in Visual Studio."
                : $"Remove the relation and add it again: `d365fo modify remove-relation {request.ObjectName} {request.Member}`, " +
                  "then `d365fo modify add-relation`.",
            listHint: isEntity ? $"See its relations with `d365fo get entity {request.ObjectName}`."
                               : $"See its relations with `d365fo get table {request.ObjectName}`.");
    }

    /// <summary>
    /// Set or clear one property of one delete action of a table: <c>Relation</c> (the relation
    /// of the related table it follows, which <c>BPUpgradeMetadataDeleteAction</c> asks for),
    /// <c>DeleteAction</c>, <c>Table</c>.
    /// </summary>
    private static (object?, ToolResult<object>?) SetDeleteActionProperty(XDocument doc, ModifyRequest request, WriteTarget target)
        => SetMemberProperty(doc, request, target,
            container: "DeleteActions",
            baseType: "AxTableDeleteAction",
            what: "delete action",
            fixedMembers: ["Name"],
            fixedHint: $"Remove the delete action and add it again: `d365fo modify remove-delete-action {request.ObjectName} {request.Member}`, " +
                       "then `d365fo modify add-delete-action`.",
            listHint: $"See its delete actions with `d365fo get table {request.ObjectName}`.");

    /// <summary>
    /// Set or clear one property of the member named <see cref="ModifyRequest.Member"/> in the
    /// root collection <paramref name="container"/>, checked against the member's contract.
    /// </summary>
    private static (object?, ToolResult<object>?) SetMemberProperty(
        XDocument doc, ModifyRequest request, WriteTarget target,
        string container, string baseType, string what, string[] fixedMembers, string fixedHint, string listHint)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var member = root.Elements().FirstOrDefault(e => e.Name.LocalName == container)?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (member is null)
        {
            return (null, target.IsExtension
                ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The {what} '{request.Member}' is not one the extension '{target.Name}' adds, and a {what} of " +
                    $"{request.ObjectName}'s own model cannot be changed from here.",
                    $"Only a {what} an extension adds can be changed through it.")
                : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{request.ObjectName} has no {what} named '{request.Member}'.", listHint));
        }

        var axType = (string?)member.Attribute(xsi + "type") ?? baseType;
        var colon = axType.IndexOf(':');
        if (colon >= 0) axType = axType[(colon + 1)..];
        var contract = MetadataContracts.Find(axType) ?? MetadataContracts.Find(baseType);
        var property = request.Property!.Trim();
        if (contract is not null)
        {
            var canonical = contract.Members.FirstOrDefault(m => string.Equals(m, property, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{axType} has no property '{property}'.",
                    $"Settable on a {what}: {string.Join(", ", contract.Members.Where(m => !fixedMembers.Contains(m)))}."));
            }
            property = canonical;
        }
        if (fixedMembers.Contains(property, StringComparer.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A {what}'s {property} is not a property to overwrite.", fixedHint));
        }

        if (request.Clear) return (ClearMemberProperty(member, property, what), null);

        var (value, fail) = ContractValue(contract, axType, property, request.Value!, "--value");
        if (fail is not null) return (null, fail);

        var existing = member.Elements().FirstOrDefault(e => e.Name.LocalName == property);
        var oldValue = existing?.Value;
        if (existing is not null) existing.SetValue(value!);
        else member.Add(new XElement(ns + property, value));
        return (new { member = LocalValue(member, "Name"), kind = what, axType, property, oldValue, newValue = value }, null);
    }

    /// <summary>
    /// <c>--clear</c> on a member property: remove the element, so the member reads as if the
    /// property was never set. One that is not there is reported as unchanged.
    /// </summary>
    private static object ClearMemberProperty(XElement member, string property, string what)
    {
        var existing = member.Elements().FirstOrDefault(e => e.Name.LocalName == property);
        var name = LocalValue(member, "Name");
        if (existing is null)
            return new { member = name, kind = what, property, oldValue = (string?)null, newValue = (string?)null, cleared = false,
                         note = "The property is not set, so it is at its default already." };
        var oldValue = existing.Value;
        existing.Remove();
        return new { member = name, kind = what, property, oldValue, newValue = (string?)null, cleared = true };
    }

    /// <summary>The groups every table has, whether or not its file spells them out.</summary>
    private static readonly string[] AutoFieldGroups =
        ["AutoReport", "AutoLookup", "AutoIdentification", "AutoSummary", "AutoBrowse"];

    internal static (object?, ToolResult<object>?) AddFieldGroup(
        XDocument doc, ModifyRequest request, WriteTarget target, List<string> warnings, BridgeClient client)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;

        var existing = new[] { "FieldGroups", "FieldGroupExtensions" }
            .SelectMany(c => root.Elements().Where(e => e.Name.LocalName == c).Elements())
            .FirstOrDefault(g => string.Equals(LocalValue(g, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));

        // A group that is already there takes the fields it does not hold yet, and --label sets
        // its label: BPErrorLabelNotDefined on Overview or General is fixed this way.
        if (existing is not null)
        {
            var members = EnsureCollection(existing, "Fields");
            var missing = (request.Fields ?? []).Where(f => !HasNamed(members, "DataField", f)).ToList();
            string? oldLabel = null;
            var labelChanged = false;
            if (!string.IsNullOrWhiteSpace(request.Label) && existing.Name.LocalName == "AxTableFieldGroupExtension")
            {
                if ((request.Fields?.Count ?? 0) == 0) return (null, NoGroupToLabel(request, target));
                warnings.Add($"The label was not written: '{LocalValue(existing, "Name")}' is a field group of {request.ObjectName}, "
                             + "and an extension only adds fields to it.");
            }
            else if (!string.IsNullOrWhiteSpace(request.Label))
            {
                var labelEl = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Label");
                oldLabel = labelEl?.Value;
                if (!string.Equals(oldLabel, request.Label, StringComparison.Ordinal))
                {
                    if (labelEl is not null) labelEl.SetValue(request.Label!);
                    else existing.Elements().First(e => e.Name.LocalName == "Name").AddAfterSelf(new XElement(ns + "Label", request.Label));
                    labelChanged = true;
                }
            }
            if (missing.Count == 0 && !labelChanged)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                    (request.Fields?.Count ?? 0) == 0
                        ? $"Field group '{request.Member}' on {request.ObjectName} has that label already."
                        : $"Field group '{request.Member}' already exists on {request.ObjectName} and holds every field given."));
            }
            if (missing.Count == 0)
                return (new { fieldGroup = request.Member, added = missing, existed = true, label = request.Label, oldLabel }, null);
            // Placed one after another at the anchor, in the order given.
            XElement? previous = null;
            foreach (var f in missing)
            {
                var item = GroupField(ns, f);
                if (previous is not null) previous.AddAfterSelf(item);
                else if (Place(members, item, request, $"field group '{request.Member}'", "DataField") is { } misplaced) return (null, misplaced);
                previous = item;
            }
            return (new { fieldGroup = request.Member, added = missing, existed = true,
                          label = labelChanged ? request.Label : null, oldLabel = labelChanged ? oldLabel : null }, null);
        }

        if ((request.Fields?.Count ?? 0) == 0) return (null, NoGroupToLabel(request, target));

        // A table extension adds to a group of its base table through FieldGroupExtensions: a
        // second group of the same name declared under FieldGroups does not compile.
        if (target.IsExtension)
        {
            var (baseGroup, failure) = BaseFieldGroup(request, client);
            if (failure is not null) return (null, failure);
            if (baseGroup is not null)
            {
                if (!string.IsNullOrWhiteSpace(request.After) || !string.IsNullOrWhiteSpace(request.Before))
                    return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"'{baseGroup}' is a field group of {request.ObjectName}: an extension appends its fields to it and cannot place them.",
                        "Leave out --after and --before."));
                EnsureCollection(root, "FieldGroupExtensions").Add(new XElement(ns + "AxTableFieldGroupExtension",
                    new XElement(ns + "Name", baseGroup),
                    new XElement(ns + "Fields", request.Fields!.Select(f => GroupField(ns, f)))));
                if (!string.IsNullOrWhiteSpace(request.Label))
                    warnings.Add($"The label was not written: '{baseGroup}' is a field group of {request.ObjectName}, "
                                 + "and an extension only adds fields to it.");
                return (new { fieldGroup = baseGroup, added = request.Fields, extendsBaseGroup = true }, null);
            }
        }

        var groups = EnsureCollection(root, "FieldGroups");
        var group = new XElement(ns + "AxTableFieldGroup",
            new XElement(ns + "Name", request.Member),
            string.IsNullOrWhiteSpace(request.Label) ? null : new XElement(ns + "Label", request.Label),
            new XElement(ns + "Fields", request.Fields!.Select(f => GroupField(ns, f))));

        if (Place(groups, group, request, $"{request.ObjectName} field groups", "Name") is { } groupMisplaced) return (null, groupMisplaced);
        return (new { fieldGroup = request.Member, fields = request.Fields, label = request.Label }, null);
    }

    private static ToolResult<object> NoGroupToLabel(ModifyRequest request, WriteTarget target) =>
        ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            target.IsExtension
                ? $"{target.Name} has no field group '{request.Member}' of its own, and an extension cannot change the label of a group of {request.ObjectName}."
                : $"{request.ObjectName} has no field group '{request.Member}' to set the label of.",
            target.IsExtension
                ? "Change the label in the table's own model."
                : "To add the group, pass its fields with --field as well.");

    /// <summary>
    /// The base table's own spelling of the group a table extension names, or null when the base
    /// table has no such group and the extension declares its own.
    /// </summary>
    private static (string? Name, ToolResult<object>? Failure) BaseFieldGroup(ModifyRequest request, BridgeClient client)
    {
        // Every table has the Auto* groups, so they need no read.
        var auto = AutoFieldGroups.FirstOrDefault(g => string.Equals(g, request.Member, StringComparison.OrdinalIgnoreCase));
        if (auto is not null) return (auto, null);

        var (baseTable, _, failure) = ReadObjectDocument(client, "table", request.ObjectName);
        if (failure is not null) return (null, failure);

        var declared = baseTable!.Root!.Elements().Where(e => e.Name.LocalName == "FieldGroups").Elements()
            .Select(g => LocalValue(g, "Name"))
            .FirstOrDefault(n => string.Equals(n, request.Member, StringComparison.OrdinalIgnoreCase));
        return (declared, null);
    }

    /// <summary>Remove a field group, or the fields an extension adds to a group of its base table.</summary>
    private static (object?, ToolResult<object>?) RemoveFieldGroup(XDocument doc, ModifyRequest request)
    {
        var shape = Removals[Operation.RemoveFieldGroup];
        bool Holds(string collection) => doc.Root!.Elements().Where(e => e.Name.LocalName == collection).Elements()
            .Any(g => string.Equals(LocalValue(g, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));

        if (!Holds(shape.Collection) && Holds("FieldGroupExtensions"))
            shape = new("FieldGroupExtensions", "AxTableFieldGroupExtension", "Name", "Field group extension");
        return RemoveMember(doc, request, shape);
    }

    private static XElement GroupField(XNamespace ns, string field)
        => new(ns + "AxTableFieldGroupField", new XElement(ns + "DataField", field));

    private static (object?, ToolResult<object>?) AddDeleteAction(XDocument doc, ModifyRequest request)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var actions = EnsureCollection(root, "DeleteActions");

        // A delete action is identified by the table it points at — two actions for the same
        // related table is not a richer rule, it is a conflict.
        if (HasNamed(actions, "Table", request.RelatedTable!))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{request.ObjectName} already has a delete action for '{request.RelatedTable}'.",
                $"Remove it first with `d365fo modify remove-delete-action {request.ObjectName} {request.RelatedTable}`."));
        }

        // The contract is `Name, DeleteAction, Relation, Table, Tags` — the related table is
        // <Table>. Writing <RelatedTable> produced a delete action naming NOTHING: the member
        // does not exist, so the serializer dropped it while the write reported ok, and what
        // landed on disk was a Cascade rule with no target. Shipped tables emit an empty
        // <Relation> alongside, and this matches them.
        actions.Add(new XElement(ns + "AxTableDeleteAction",
            new XElement(ns + "Name", request.RelatedTable!),
            new XElement(ns + "DeleteAction", request.DeleteAction!),
            new XElement(ns + "Relation", string.Empty),
            new XElement(ns + "Table", request.RelatedTable!)));

        return (new { deleteAction = request.DeleteAction, relatedTable = request.RelatedTable }, null);
    }

    private static (object?, ToolResult<object>?) RenameField(XDocument doc, ModifyRequest request)
    {
        var root = doc.Root!;
        var fields = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        var field = fields?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));

        if (field is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                $"{request.ObjectName} has no field named '{request.Member}'.",
                $"See the real field list with `d365fo get table {request.ObjectName}`."));
        }

        if (fields!.Elements().Any(e =>
                string.Equals(LocalValue(e, "Name"), request.NewName, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{request.ObjectName} already has a field named '{request.NewName}'."));
        }

        field.Elements().First(e => e.Name.LocalName == "Name").SetValue(request.NewName!);

        // Indexes, field groups and relations reference a field BY NAME. Renaming the field and
        // leaving those behind produces a table that no longer resolves its own index — the AOS
        // reports it as a missing field, pointing at the index rather than at this edit.
        var rewritten = new List<string>();
        foreach (var (collection, item, member) in new[]
                 {
                     ("Indexes", "AxTableIndexField", "DataField"),
                     ("FieldGroups", "AxTableFieldGroupField", "DataField"),
                 })
        {
            var container = root.Elements().FirstOrDefault(e => e.Name.LocalName == collection);
            if (container is null) continue;
            foreach (var reference in container.Descendants()
                         .Where(e => e.Name.LocalName == member)
                         .Where(e => string.Equals(e.Value, request.Member, StringComparison.OrdinalIgnoreCase)))
            {
                reference.SetValue(request.NewName!);
                rewritten.Add($"{collection}/{item}");
            }
        }

        var relations = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Relations");
        if (relations is not null)
        {
            foreach (var reference in relations.Descendants()
                         .Where(e => e.Name.LocalName == "Field")
                         .Where(e => string.Equals(e.Value, request.Member, StringComparison.OrdinalIgnoreCase)))
            {
                reference.SetValue(request.NewName!);
                rewritten.Add("Relations/AxTableRelationConstraintField");
            }
        }

        return (new
        {
            renamedField = request.Member,
            to = request.NewName,
            referencesRewritten = rewritten.Distinct().ToArray(),
            warning = "X++ that names this field by fieldStr()/fieldNum() is NOT rewritten — " +
                      $"check with `d365fo find refs {request.ObjectName}.{request.Member}` before you build.",
        }, null);
    }

    /// <summary>
    /// Put <paramref name="item"/> into <paramref name="collection"/>: after
    /// <see cref="ModifyRequest.After"/>, before <see cref="ModifyRequest.Before"/>, or at the end.
    /// Siblings are matched by their <paramref name="nameElement"/> child, case ignored. Null when
    /// placed; a refusal, with the sibling names, when the anchor is not in the collection.
    /// </summary>
    private static ToolResult<object>? Place(XElement collection, XElement item, ModifyRequest request, string what, string nameElement)
    {
        var anchorName = !string.IsNullOrWhiteSpace(request.After) ? request.After : request.Before;
        if (string.IsNullOrWhiteSpace(anchorName))
        {
            collection.Add(item);
            return null;
        }
        var siblings = collection.Elements().Where(e => e != item).ToList();
        var anchor = siblings.FirstOrDefault(e => string.Equals(LocalValue(e, nameElement), anchorName, StringComparison.OrdinalIgnoreCase));
        if (anchor is null)
        {
            var names = siblings.Select(e => LocalValue(e, nameElement)).Where(n => !string.IsNullOrEmpty(n)).ToList();
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{what} has no '{anchorName}' to put '{request.Member}' {(request.After is null ? "before" : "after")}.",
                names.Count == 0 ? "It is empty: leave out --after and --before."
                    : $"It holds: {string.Join(", ", names.Take(40))}{(names.Count > 40 ? ", …" : "")}.");
        }
        if (!string.IsNullOrWhiteSpace(request.After)) anchor.AddAfterSelf(item);
        else anchor.AddBeforeSelf(item);
        return null;
    }

    /// <summary>
    /// <c>PositionType</c> and <c>PreviousSibling</c> for a control a form extension adds under a
    /// container of the base form. <c>--after</c> names a control of that container (of the base
    /// form or added by an extension); <c>--before</c> needs the base form's order, and becomes
    /// <c>Begin</c> in front of the first control or <c>AfterItem</c> the control before it.
    /// </summary>
    private static (string? Position, string? Sibling, ToolResult<object>? Failure) ExtensionPosition(
        ModifyRequest request, XElement extensionRoot, XElement? baseParent, string? parentName, BridgeClient client)
    {
        var anchorName = !string.IsNullOrWhiteSpace(request.After) ? request.After : request.Before;
        if (string.IsNullOrWhiteSpace(anchorName)) return (null, null, null);

        var container = baseParent;
        if (container is null)
        {
            var (baseForm, _, failure) = ReadObjectDocument(client, "form", request.ObjectName);
            if (failure is not null) return (null, null, failure);
            container = FormDesignWalker.Child(baseForm!.Root!, "Design");
        }
        var baseChildren = (container?.Elements().FirstOrDefault(e => e.Name.LocalName == "Controls")?.Elements() ?? [])
            .Select(e => LocalValue(e, "Name")).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();
        var added = extensionRoot.Descendants().Where(e => e.Name.LocalName == "AxFormExtensionControl"
                && string.Equals(LocalValue(e, "Parent"), parentName, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Elements().FirstOrDefault(c => c.Name.LocalName == "FormControl") is { } c ? LocalValue(c, "Name") : null)
            .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();

        var baseIndex = baseChildren.FindIndex(n => string.Equals(n, anchorName, StringComparison.OrdinalIgnoreCase));
        var addedName = added.FirstOrDefault(n => string.Equals(n, anchorName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (baseIndex >= 0) return ("AfterItem", baseChildren[baseIndex], null);
            if (addedName is not null) return ("AfterItem", addedName, null);
        }
        else if (baseIndex >= 0)
        {
            return baseIndex == 0 ? ("Begin", null, null) : ("AfterItem", baseChildren[baseIndex - 1], null);
        }

        var known = baseChildren.Concat(added).ToList();
        return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"'{parentName ?? "Design"}' has no control '{anchorName}' to put '{request.Member}' {(request.After is null ? "before" : "after")}"
            + (request.Before is not null && addedName is not null ? " (--before takes a control of the base form; use --after)" : "") + ".",
            known.Count == 0 ? "Leave out --after and --before." : $"It holds: {string.Join(", ", known.Take(40))}."));
    }

    /// <summary>
    /// Move a control of a form within its container (<c>--after</c>/<c>--before</c>) or into another
    /// container (<c>--parent</c>, at its end unless placed). Not in a form extension: there it is a
    /// change to the base form's layout, which an extension writes differently.
    /// </summary>
    private static (object?, ToolResult<object>?) MoveControl(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        if (target.IsExtension)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Form '{request.ObjectName}' is not in a custom model, so its controls cannot be moved here.",
                "A control your extension added can be removed with `modify remove-control` and added again with --after or --before."));
        }
        var root = doc.Root!;
        var design = FormDesignWalker.Child(root, "Design") ?? root;
        var control = FindFormControl(design, request.Member);
        if (control is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Control '{request.Member}' was not found on {request.ObjectName}.",
                $"See the control tree with `d365fo get form {request.ObjectName}`."));
        }
        var from = control.Parent!.Parent!;
        var fromName = from == design ? "Design" : LocalValue(from, "Name");

        XElement destination = from;
        if (!string.IsNullOrWhiteSpace(request.Parent))
        {
            var named = string.Equals(request.Parent, "Design", StringComparison.OrdinalIgnoreCase) ? design : FindFormControl(design, request.Parent);
            if (named is null)
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                    $"Container control '{request.Parent}' was not found on {request.ObjectName}."));
            if (named == control || control.Descendants().Contains(named))
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{request.Member}' cannot go into '{request.Parent}': that is the control itself or one of its children."));
            destination = named;
        }
        var toName = destination == design ? "Design" : LocalValue(destination, "Name");
        if (destination != from && HasNamed(EnsureCollection(destination, "Controls"), "Name", request.Member))
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"'{toName}' already has a control named '{request.Member}'."));

        var collection = EnsureCollection(destination, "Controls");
        collection.Attribute(FormControlFactory.Xsi + "nil")?.Remove();
        control.Remove();
        if (Place(collection, control, request, $"'{toName}'", "Name") is { } misplaced) return (null, misplaced);

        return (new
        {
            control = request.Member,
            from = fromName,
            to = toName,
            after = string.IsNullOrWhiteSpace(request.After) ? null : request.After,
            before = string.IsNullOrWhiteSpace(request.Before) ? null : request.Before,
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveControl(XDocument doc, ModifyRequest request)
    {
        var root = doc.Root!;
        var design = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Design") ?? root;

        var control = FindFormControl(design, request.Member);

        if (control is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Control '{request.Member}' was not found on {request.ObjectName}.",
                $"See the control tree with `d365fo get form {request.ObjectName}`."));
        }

        // Removing a container takes its children with it — say so, rather than reporting "1".
        var descendants = control.Descendants().Count(IsFormControl);
        var item = control.Parent?.Name.LocalName == "AxFormExtensionControl" ? control.Parent : control;
        item.Remove();

        return (new { removedControl = request.Member, nestedControlsRemoved = descendants }, null);
    }

    /// <summary>
    /// The query datasource a range operation targets: the one named, or the only one there is.
    /// </summary>
    /// <remarks>
    /// Most queries have exactly one datasource, and making the caller name it would be asking
    /// for something the document already determines. With two or more it is genuinely ambiguous,
    /// so the refusal lists them rather than picking the first — picking would put the range on a
    /// join the caller never mentioned, and a range on the wrong datasource silently returns the
    /// wrong rows instead of failing.
    /// </remarks>
    private static (XElement? DataSource, ToolResult<object>? Failure) ResolveQueryDataSource(
        XElement root, ModifyRequest request)
    {
        var container = root.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSources");
        // Shared with the extractor: the AOT writes AxQuerySimpleRootDataSource and
        // AxQuerySimpleEmbeddedDataSource, not the shorter names the fixtures use.
        var sources = container?.Elements()
            .Where(e => MetadataExtractor.IsQueryDataSourceElement(e.Name.LocalName))
            .ToList() ?? new List<XElement>();

        if (sources.Count == 0)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Query '{request.ObjectName}' declares no datasources.",
                $"Check it with `d365fo get query {request.ObjectName}`."));
        }

        if (!string.IsNullOrWhiteSpace(request.DataSourceName))
        {
            var named = sources.FirstOrDefault(e =>
                string.Equals(LocalValue(e, "Name"), request.DataSourceName, StringComparison.OrdinalIgnoreCase));
            if (named is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"Query '{request.ObjectName}' has no datasource named '{request.DataSourceName}'.",
                    $"It has: {string.Join(", ", sources.Select(e => LocalValue(e, "Name")))}."));
            }
            return (named, null);
        }

        if (sources.Count > 1)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Query '{request.ObjectName}' has {sources.Count} datasources — name the one you mean with --data-source.",
                $"It has: {string.Join(", ", sources.Select(e => LocalValue(e, "Name")))}."));
        }

        return (sources[0], null);
    }

    private static (object?, ToolResult<object>?) AddQueryRange(XDocument doc, ModifyRequest request)
    {
        var (dataSource, failure) = ResolveQueryDataSource(doc.Root!, request);
        if (failure is not null) return (null, failure);

        var ns = doc.Root!.Name.Namespace;
        var ranges = dataSource!.Elements().FirstOrDefault(e => e.Name.LocalName == "Ranges");
        if (ranges is null)
        {
            ranges = new XElement(ns + "Ranges");
            dataSource.Add(ranges);
        }

        if (HasNamed(ranges, "Field", request.Member))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Datasource '{LocalValue(dataSource, "Name")}' already ranges on '{request.Member}'.",
                "A second range on the same field ANDs with the first, which is almost never what is wanted — " +
                "remove it first, or widen the existing value."));
        }

        // Name and Field carry the same value in every shipped query: the name is the field.
        ranges.Add(new XElement(ns + "AxQuerySimpleDataSourceRange",
            new XElement(ns + "Name", request.Member),
            new XElement(ns + "Field", request.Member),
            // An empty <Value> is legal and idiomatic — it is the shape a range gets when the
            // value is supplied at run time via QueryBuildRange.value().
            new XElement(ns + "Value", request.RangeValue ?? "")));

        return (new
        {
            range = request.Member,
            dataSource = LocalValue(dataSource, "Name"),
            value = request.RangeValue ?? "",
            note = string.IsNullOrWhiteSpace(request.RangeValue)
                ? "Empty value — set it at run time with QueryBuildRange.value()."
                : null,
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveQueryRange(XDocument doc, ModifyRequest request)
    {
        var (dataSource, failure) = ResolveQueryDataSource(doc.Root!, request);
        if (failure is not null) return (null, failure);

        var ranges = dataSource!.Elements().FirstOrDefault(e => e.Name.LocalName == "Ranges");
        var range = ranges?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Field"), request.Member, StringComparison.OrdinalIgnoreCase));

        if (range is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Datasource '{LocalValue(dataSource, "Name")}' has no range on '{request.Member}'.",
                "Nothing was changed."));
        }

        var wasValue = LocalValue(range, "Value");
        range.Remove();
        return (new { removedRange = request.Member, dataSource = LocalValue(dataSource, "Name"), wasValue }, null);
    }

    private static (object?, ToolResult<object>?) AddEntryPoint(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        if (ServiceOperationSecurity.Validate(request.EntryPointType, request.Member, request.EntryMethod, request.Access, repo) is { } refusal)
            return (null, refusal);

        var entryPoints = EnsureCollection(root, "EntryPoints");
        if (ServiceOperationSecurity.IsServiceOperation(request.EntryPointType))
            return AddServiceEntryPoint(entryPoints, request, repo, warnings);

        if (HasNamed(entryPoints, "Name", request.Member))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Privilege '{request.ObjectName}' already grants '{request.Member}'.",
                "Remove it and add it back to change the access level."));
        }

        // Contract order for AxSecurityEntryPointReference is Name, Grant, …, ObjectName,
        // ObjectType. Access is six independent permissions, never an <AccessLevel> element —
        // writing one produces a privilege that grants nothing and reads as deliberate.
        entryPoints.Add(new XElement(ns + "AxSecurityEntryPointReference",
            new XElement(ns + "Name", request.Member),
            XppScaffolder.SecurityGrant(request.Access),
            new XElement(ns + "ObjectName", request.Member),
            new XElement(ns + "ObjectType", request.EntryPointType!)));

        return (new
        {
            entryPoint = request.Member,
            objectType = request.EntryPointType,
            access = request.Access ?? "Read",
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveEntryPoint(XDocument doc, ModifyRequest request)
    {
        var entryPoints = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "EntryPoints");
        bool Is(XElement e, string key, string? value) =>
            string.Equals(LocalValue(e, key), value?.Trim(), StringComparison.OrdinalIgnoreCase);

        // The entry point's own name is unique and wins. The object name is not: a privilege can
        // grant several operations of one service, and taking the first would revoke a guess.
        var candidates = (entryPoints?.Elements() ?? [])
            .Where(e => string.IsNullOrWhiteSpace(request.EntryMethod) || Is(e, "ObjectChildName", request.EntryMethod))
            .ToList();
        var matches = candidates.Where(e => Is(e, "Name", request.Member)).ToList();
        if (matches.Count == 0) matches = candidates.Where(e => Is(e, "ObjectName", request.Member)).ToList();

        if (matches.Count == 0)
        {
            var what = string.IsNullOrWhiteSpace(request.EntryMethod) ? request.Member : $"{request.Member}.{request.EntryMethod!.Trim()}";
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"Privilege '{request.ObjectName}' does not grant '{what}'.",
                $"See what it grants with `d365fo get privilege {request.ObjectName}`."));
        }
        if (matches.Count > 1)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Privilege '{request.ObjectName}' has {matches.Count} entry points on '{request.Member}'.",
                "Name one of them: " + string.Join(", ", matches.Select(e =>
                    LocalValue(e, "ObjectChildName") is { Length: > 0 } child
                        ? $"{LocalValue(e, "Name")} (--entry-method {child})" : LocalValue(e, "Name"))) + "."));
        }

        var entryPoint = matches[0];
        var objectType = LocalValue(entryPoint, "ObjectType");
        var entryMethod = LocalValue(entryPoint, "ObjectChildName");
        entryPoint.Remove();
        return (new { removedEntryPoint = request.Member, objectType, entryMethod }, null);
    }

    /// <summary>
    /// Grant Invoke on an entity method (an OData action) in a privilege.
    /// </summary>
    /// <remarks>
    /// The method grant sits in the <c>Methods</c> of the privilege's
    /// <c>AxSecurityDataEntityPermission</c> for the entity. A grant on the entity alone — Read, or
    /// the full CRUD set — does not let a caller invoke an action, and nothing at build time says
    /// so: the call fails at run time with a permission error. When the privilege does not grant
    /// the entity yet, the entity grant is only added when <c>--entity-access</c> says which,
    /// because adding Read in silence would widen the privilege beyond what was asked.
    /// </remarks>
    private static (object?, ToolResult<object>?) AddEntityMethodGrant(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var entity = request.DataEntity!.Trim();
        var method = request.Member.Trim();

        var permission = EntityMethodGrants.EntityPermission(root, entity);
        var addedEntityGrant = false;
        if (permission is null)
        {
            if (request.Access is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                    $"Privilege '{request.ObjectName}' does not grant data entity '{entity}', so it cannot grant one of its methods.",
                    "Pass --entity-access (view, maintain or a list such as Read,Update) to add the entity grant as well, or add the method to the privilege that grants the entity " +
                    $"(`d365fo get security {entity} --type DataEntity` names them)."));
            }

            // Contract order of AxSecurityDataEntityPermission is Grant, Name, Fields, Methods.
            EntityAccess.TryParse(request.Access, out var entityPermissions, out _);
            permission = new XElement(ns + "AxSecurityDataEntityPermission",
                EntityAccess.Grant(entityPermissions, ns),
                new XElement(ns + "Name", entity),
                new XElement(ns + "Fields"),
                new XElement(ns + "Methods"));
            EnsureCollection(root, "DataEntityPermissions").Add(permission);
            addedEntityGrant = true;
        }

        var methods = permission.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
        if (methods is null)
        {
            methods = new XElement(ns + "Methods");
            permission.Add(methods);
        }

        var existing = methods.Elements().FirstOrDefault(m =>
            string.Equals(LocalValue(m, "Name"), method, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var invoke = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Grant")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Invoke")?.Value.Trim();
            if (string.Equals(invoke, "Allow", StringComparison.OrdinalIgnoreCase))
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                    $"Privilege '{request.ObjectName}' already grants Invoke on '{entity}.{method}'.",
                    "Nothing was changed."));
            }

            // Listed but without Invoke (Deny or unset): set Invoke and keep the rest of its grant.
            var grant = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Grant");
            if (grant is null)
            {
                grant = new XElement(ns + "Grant");
                existing.AddFirst(grant);
            }
            var invokeElement = grant.Elements().FirstOrDefault(e => e.Name.LocalName == "Invoke");
            if (invokeElement is null) grant.Add(new XElement(ns + "Invoke", "Allow"));
            else invokeElement.Value = "Allow";
        }
        else
        {
            methods.Add(EntityMethodGrants.MethodPermission(method, ns));
        }

        // Name a method that is not an action of the entity: a grant names the X++ method, and the
        // OData action name in the attribute is the usual wrong guess. Unknown is not wrong.
        IReadOnlyList<EntityMethodGrants.ODataAction>? actions = null;
        try { actions = EntityMethodGrants.FromFile(repo?.GetDataEntity(entity)?.Entity.SourcePath); }
        catch (Exception) { /* no index: the actions are unknown */ }
        if (actions is not null && !actions.Any(a => string.Equals(a.Method, method, StringComparison.OrdinalIgnoreCase)))
        {
            var byAction = actions.FirstOrDefault(a => string.Equals(a.ActionName, method, StringComparison.OrdinalIgnoreCase));
            warnings.Add(byAction is not null
                ? $"ENTITY_METHOD_NOT_ACTION: '{method}' is the OData action name of method '{byAction.Method}' on '{entity}'. " +
                  $"A grant names the X++ method: remove this one and grant '{byAction.Method}'."
                : $"ENTITY_METHOD_NOT_ACTION: '{method}' is not a [SysODataActionAttribute] method in the file of '{entity}'" +
                  (actions.Count > 0 ? $" (its actions: {string.Join(", ", actions.Select(a => a.Method))})" : "") +
                  ". An action that a class extension adds is not seen here.");
        }

        if (addedEntityGrant)
            warnings.Add($"Privilege '{request.ObjectName}' did not grant data entity '{entity}'; added a " +
                         $"{request.Access!.ToLowerInvariant()} grant on it to hold the method grant.");

        return (new
        {
            dataEntity = entity,
            method,
            grant = "Invoke",
            addedEntityGrant,
            updatedExisting = existing is not null,
        }, null);
    }

    /// <summary>
    /// Grant a data entity in a privilege, or set the permissions of the grant it has.
    /// </summary>
    /// <remarks>
    /// An OData action that changes data needs Read and Update on the entity, and a privilege
    /// that grants more (maintain) or less (view) had to be changed by hand. An existing grant
    /// keeps its field and method grants: only its <c>Grant</c> is replaced.
    /// </remarks>
    private static (object?, ToolResult<object>?) AddEntityPermission(XDocument doc, ModifyRequest request)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var entity = (string.IsNullOrWhiteSpace(request.DataEntity) ? request.Member : request.DataEntity).Trim();
        EntityAccess.TryParse(request.Access, out var permissions, out _);

        var permission = EntityMethodGrants.EntityPermission(root, entity);
        if (permission is null)
        {
            // Contract order of AxSecurityDataEntityPermission is Grant, Name, Fields, Methods.
            EnsureCollection(root, "DataEntityPermissions").Add(new XElement(ns + "AxSecurityDataEntityPermission",
                EntityAccess.Grant(permissions, ns),
                new XElement(ns + "Name", entity),
                new XElement(ns + "Fields"),
                new XElement(ns + "Methods")));
            return (new { dataEntity = entity, access = EntityAccess.Describe(permissions), added = true }, null);
        }

        var grant = permission.Elements().FirstOrDefault(e => e.Name.LocalName == "Grant");
        var before = EntityAccess.Allowed(grant);
        var hasDeny = grant?.Elements().Any(e => !string.Equals(e.Value.Trim(), "Allow", StringComparison.OrdinalIgnoreCase)) == true;
        if (!hasDeny && before.SequenceEqual(permissions, StringComparer.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Privilege '{request.ObjectName}' already grants {EntityAccess.Describe(permissions)} on data entity '{entity}'.",
                "Nothing was changed."));
        }

        var replacement = EntityAccess.Grant(permissions, ns);
        if (grant is null) permission.AddFirst(replacement);
        else grant.ReplaceWith(replacement);
        return (new
        {
            dataEntity = entity,
            access = EntityAccess.Describe(permissions),
            previousAccess = EntityAccess.Describe(before),
            added = false,
        }, null);
    }

    private static (object?, ToolResult<object>?) RemoveEntityMethodGrant(XDocument doc, ModifyRequest request)
    {
        var entity = request.DataEntity!.Trim();
        var permission = EntityMethodGrants.EntityPermission(doc.Root!, entity);
        var grant = permission?.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods")
            ?.Elements().FirstOrDefault(m => string.Equals(LocalValue(m, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (grant is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                permission is null
                    ? $"Privilege '{request.ObjectName}' does not grant data entity '{entity}'."
                    : $"Privilege '{request.ObjectName}' has no grant on method '{entity}.{request.Member}'.",
                $"See what it grants with `d365fo get privilege {request.ObjectName}`."));
        }

        grant.Remove();
        return (new { dataEntity = entity, removedMethodGrant = request.Member }, null);
    }

    /// <summary>
    /// Remove a table field and its field-group entries, and name what else still uses it.
    /// </summary>
    /// <remarks>
    /// A group entry only lists the field, so it goes with it — left behind, the build fails on a
    /// group naming a field that is gone. An index, a relation, a mapping or a title field changes
    /// what the table does when the field is taken out of it, so those are the caller's to decide.
    /// </remarks>
    private static (object?, ToolResult<object>?) RemoveField(XDocument doc, ModifyRequest request, List<string> warnings)
    {
        var root = doc.Root!;
        var (removed, failure) = RemoveMember(doc, request, Removals[Operation.RemoveField]);
        if (failure is not null) return (null, failure);

        bool Names(XElement e) => !e.HasElements
            && string.Equals(e.Value.Trim(), request.Member, StringComparison.OrdinalIgnoreCase);
        IEnumerable<XElement> Items(string collection)
            => root.Elements().Where(e => e.Name.LocalName == collection).Elements();

        var fromGroups = new List<string>();
        foreach (var group in Items("FieldGroups").Concat(Items("FieldGroupExtensions")))
        {
            var entries = group.Descendants()
                .Where(e => e.Name.LocalName == "AxTableFieldGroupField" && e.Elements().Any(c => c.Name.LocalName == "DataField" && Names(c)))
                .ToList();
            if (entries.Count == 0) continue;
            entries.ForEach(e => e.Remove());
            fromGroups.Add(LocalValue(group, "Name") ?? "(unnamed)");
        }

        var still = new List<string>();
        foreach (var (collection, leaf, noun) in new[]
                 {
                     ("Indexes", "DataField", "index"),
                     ("FullTextIndexes", "DataField", "full-text index"),
                     ("Relations", "Field", "relation"),
                     ("RelationExtensions", "Field", "relation extension"),
                     ("Mappings", "MapFieldTo", "mapping"),
                 })
        {
            still.AddRange(Items(collection)
                .Where(item => item.Descendants().Any(e => e.Name.LocalName == leaf && Names(e)))
                .Select(item => $"{noun} '{LocalValue(item, "Name") ?? LocalValue(item, "MappingTable")}'"));
        }
        still.AddRange(root.Elements()
            .Where(e => e.Name.LocalName is "TitleField1" or "TitleField2" && Names(e))
            .Select(e => $"table property {e.Name.LocalName}"));

        if (fromGroups.Count > 0)
            warnings.Add($"Also removed '{request.Member}' from field group(s) {string.Join(", ", fromGroups)}.");
        if (still.Count > 0)
            warnings.Add($"'{request.Member}' is removed but still used by {string.Join(", ", still)}; "
                         + "the table will not build until each is changed. They were left as they are, because each changes what the table does.");
        return (removed, null);
    }

    private static (object?, ToolResult<object>?) RemoveMember(XDocument doc, ModifyRequest request, RemovalShape shape)
    {
        var root = doc.Root!;
        var collection = root.Elements().FirstOrDefault(e => e.Name.LocalName == shape.Collection);

        // A delete action is addressed by the table it governs, everything else by its own name.
        var wanted = shape.Key == "Table" ? request.RelatedTable ?? request.Member : request.Member;

        var member = collection?.Elements()
            .FirstOrDefault(e => string.Equals(LocalValue(e, shape.Key), wanted, StringComparison.OrdinalIgnoreCase));

        if (member is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"{shape.Noun} '{wanted}' was not found on {request.ObjectName}.",
                $"Nothing was changed. Check the current members with `d365fo get {request.Kind} {request.ObjectName}`."));
        }

        var removed = member.ToString(SaveOptions.DisableFormatting);
        member.Remove();

        return (new
        {
            removed = wanted,
            of = shape.Noun,
            // The pre-image is in the journal, but printing it here is what lets a caller see
            // what it just gave up without going and reading the journal back.
            wasXml = removed.Length <= 2000 ? removed : removed[..2000] + "…",
        }, null);
    }

    /// <summary>
    /// Set one property of the object, or one child of a property that holds child elements
    /// (<c>SubscriberAccessLevel.Read</c>). Each name on the path is checked against the AOT
    /// contract of the element it lands in, so a typo is refused instead of written as an
    /// element the reader drops.
    /// </summary>
    /// <remarks>
    /// A property such as <c>SubscriberAccessLevel</c> is an <c>AccessGrant</c> with six
    /// children. Setting it to plain text used to replace those children with a text node,
    /// which the bridge then failed to deserialize (<c>Expecting state 'Element'.. Encountered
    /// 'Text'</c>). It is refused now, before anything is written, with the dotted form to use.
    /// New elements are appended; <see cref="ContractOrderCanonicalizer"/> puts them in contract
    /// order before the write.
    /// </remarks>
    private static (object?, ToolResult<object>?) SetProperty(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        var path = request.Member.Split('.', StringSplitOptions.TrimEntries);
        if (path.Any(s => s.Length == 0))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{request.Member}' is not a property path.",
                "Name a property (Label) or one child of a property (SubscriberAccessLevel.Read)."));
        }

        // An extension cannot put a property of the base object back to its default: removing an
        // element from the extension would report "not set" while the base object keeps its value.
        if (request.Clear && target.IsExtension)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--clear removes a property of the object itself, and {request.ObjectName} is changed through " +
                $"the extension '{target.Name}' here, which cannot put a base property back to its default.",
                "Clear the property only on an object of a configured custom model."));
        }

        if (target.IsExtension && path.Length == 1 && !request.Clear
            && RootContracts(root) is { } extensionContracts
            && extensionContracts.Any(c => c.IndexOf("PropertyModifications") >= 0))
            return SetPropertyModification(root, request, target);

        // An extension's root holds the extension's own members (PropertyModifications, …), not
        // the base object's, so there is no contract to check a base property name against.
        var contracts = target.IsExtension ? null : RootContracts(root);
        if (contracts is null && path.Length > 1)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{request.Member}' cannot be checked: {root.Name.LocalName} '{target.Name}' has no known AOT contract here.",
                "A dotted property path is only written where it can be checked against the contract. " +
                "Set the property on the object itself, not on an extension."));
        }

        var owner = root;
        var walked = new List<string>(path.Length);
        for (var i = 0; i < path.Length; i++)
        {
            var segment = path[i];
            MetadataContract? declaring = null;
            if (contracts is not null)
            {
                declaring = contracts.FirstOrDefault(c => c.Members.Any(m => string.Equals(m, segment, StringComparison.OrdinalIgnoreCase)));
                if (declaring is null)
                {
                    if (walked.Count == 0 && ServiceOperationPropertyHint(root, request, segment) is { } onOperation)
                        return (null, onOperation);
                    return (null, UnknownProperty(contracts, walked, segment));
                }
                segment = declaring.Members.First(m => string.Equals(m, segment, StringComparison.OrdinalIgnoreCase));
            }

            walked.Add(segment);
            var dotted = string.Join('.', walked);
            var existing = owner.Elements().FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, segment, StringComparison.OrdinalIgnoreCase));
            var held = MetadataContracts.MemberContract(declaring, segment);

            if (i == path.Length - 1)
            {
                if (request.Clear)
                {
                    if (held is not null || existing?.HasElements == true)
                    {
                        return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                            $"{dotted} holds child elements, not a value, so --clear does not apply to it.",
                            held is not null && !IsCollectionMember(held, existing)
                                ? $"Clear one child at a time: `d365fo modify property {request.Kind} {request.ObjectName} {dotted}.<CHILD> --clear`."
                                : "Change its items with the dedicated `d365fo modify` operations (remove-field, remove-index, remove-control, …)."));
                    }
                    return (ClearProperty(root, existing, dotted), null);
                }

                if (held is not null || existing?.HasElements == true)
                    return (null, HoldsChildElements(request, dotted, held));

                var value = request.Value!;
                if (declaring is not null && MetadataContracts.EnumForMember(declaring, segment) is { } enumName
                    && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
                {
                    var trimmed = value.Trim();
                    if (enumName == "NoYes" && bool.TryParse(trimmed, out var flag)) trimmed = flag ? "Yes" : "No";
                    var match = allowed.FirstOrDefault(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                    {
                        return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                            $"'{value}' is not a value of {enumName}, which {dotted} takes.",
                            $"Use one of: {string.Join(", ", allowed)}."));
                    }
                    value = match;
                }

                var oldValue = existing?.Value;
                if (existing is not null) existing.SetValue(value);
                else owner.Add(new XElement(ns + segment, value));
                return (new { property = dotted, oldValue, newValue = value }, null);
            }

            // Walking into a property: it must hold one object with members of its own, not a
            // value and not a collection of named items (those have their own operations).
            if (held is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{dotted} holds a value, not child properties, so '{request.Member}' does not exist.",
                    $"Set it directly: `d365fo modify property {request.Kind} {request.ObjectName} {dotted} --value <VALUE>`."));
            }
            if (IsCollectionMember(held, existing))
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{dotted} is a collection of {held.Name} items, not a property with child properties.",
                    "Change its items with the dedicated `d365fo modify` operations (add-field, add-index, " +
                    "add-control, …), or `d365fo modify --help` for the list."));
            }

            if (existing is null)
            {
                // Nothing to clear under a property that is not there: it is at its default already.
                if (request.Clear)
                    return (ClearProperty(root, null, string.Join('.', walked.Concat(path.Skip(i + 1)))), null);
                existing = new XElement(ns + segment);
                owner.Add(existing);
            }
            owner = existing;
            contracts = new[] { held };
        }

        // Unreachable: the loop returns on the last segment.
        return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{request.Member}' is not a property path."));
    }

    /// <summary>The menu element types and the <c>i:type</c> each is written with.</summary>
    private static readonly IReadOnlyDictionary<string, string> MenuElementTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SubMenu"] = "AxMenuElementSubMenu",
            ["MenuItem"] = "AxMenuElementMenuItem",
            ["Tile"] = "AxMenuElementTile",
            ["MenuReference"] = "AxMenuElementMenuReference",
        };

    /// <summary>
    /// Add one element to a menu of a custom model: in the menu's own <c>Elements</c>, or in the
    /// submenu <see cref="ModifyRequest.Parent"/> names (anywhere in the tree), after
    /// <see cref="ModifyRequest.After"/> or at the end. The element is written as
    /// <see cref="NavigationScaffolder"/> writes it for <c>generate menu</c>.
    /// </summary>
    /// <remarks>
    /// A menu of another model is changed through a menu extension, which
    /// <c>generate extension Menu</c> already writes (<c>--submenu</c>, <c>--item</c>,
    /// <c>--after</c>), so that case is refused here with the command to use.
    /// </remarks>
    private static (object?, ToolResult<object>?) AddMenuElement(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        if (target.IsExtension)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Menu '{request.ObjectName}' is not in a custom model, so it is changed through a menu extension.",
                $"Use `d365fo generate extension Menu {request.ObjectName} --suffix <SUFFIX> --submenu … --item … --install-to <MODEL>`."));
        }

        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        XElement container;
        string? parentName = null;
        if (string.IsNullOrWhiteSpace(request.Parent))
        {
            container = EnsureCollection(root, "Elements");
        }
        else
        {
            var parent = root.Descendants().FirstOrDefault(e =>
                e.Name.LocalName == "AxMenuElement"
                && (string?)e.Attribute(xsi + "type") == "AxMenuElementSubMenu"
                && string.Equals(LocalValue(e, "Name"), request.Parent, StringComparison.OrdinalIgnoreCase));
            if (parent is null)
            {
                var submenus = root.Descendants()
                    .Where(e => e.Name.LocalName == "AxMenuElement" && (string?)e.Attribute(xsi + "type") == "AxMenuElementSubMenu")
                    .Select(e => LocalValue(e, "Name")).Where(n => n is not null).ToList();
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Menu '{request.ObjectName}' has no submenu named '{request.Parent}'.",
                    submenus.Count > 0 ? $"Its submenus: {string.Join(", ", submenus)}." : "It has no submenus. Add one first with --type SubMenu."));
            }
            parentName = LocalValue(parent, "Name");
            // A submenu's own list is in the submenu's namespace (none, see below).
            container = parent.Elements().FirstOrDefault(e => e.Name.LocalName == "Elements") ?? AddChild(parent, parent.Name.Namespace + "Elements");
        }

        var siblings = container.Elements().Where(e => e.Name.LocalName == "AxMenuElement").ToList();
        if (siblings.Any(e => string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"'{parentName ?? request.ObjectName}' already has an element named '{request.Member}'."));
        }

        XElement? after = null;
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            after = siblings.FirstOrDefault(e => string.Equals(LocalValue(e, "Name"), request.After, StringComparison.OrdinalIgnoreCase));
            if (after is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{parentName ?? request.ObjectName}' has no element named '{request.After}' to put the new one after.",
                    siblings.Count > 0 ? $"Its elements: {string.Join(", ", siblings.Select(e => LocalValue(e, "Name")))}." : "It has no elements yet: leave out --after."));
            }
        }

        var type = MenuElementTypes.Keys.First(k => string.Equals(k, request.MenuElementType ?? "MenuItem", StringComparison.OrdinalIgnoreCase));
        var targetName = string.IsNullOrWhiteSpace(request.MenuTarget) ? request.Member : request.MenuTarget!.Trim();
        // Menu elements are in NO namespace (Visual Studio writes <AxMenuElement xmlns="" …>, and so
        // does NavigationScaffolder). An element in the menu's own namespace is skipped by the
        // DataContract reader, so the provider refused it as "not present in the loaded object".
        var itemNs = XNamespace.None;
        var element = new XElement(itemNs + "AxMenuElement",
            new XAttribute(xsi + "type", MenuElementTypes[type]),
            new XElement(itemNs + "Name", request.Member));
        switch (type)
        {
            case "SubMenu":
                if (!string.IsNullOrWhiteSpace(request.Label)) element.Add(new XElement(itemNs + "Label", request.Label));
                element.Add(new XElement(itemNs + "Elements"));
                break;
            case "MenuItem":
                element.Add(new XElement(itemNs + "MenuItemName", targetName));
                // Display is the contract default and the platform omits it; Action/Output are written.
                if (request.MenuItemType is not null && !string.Equals(request.MenuItemType, "Display", StringComparison.OrdinalIgnoreCase))
                    element.Add(new XElement(itemNs + "MenuItemType",
                        NavigationScaffolder.MenuItemTypes.First(t => string.Equals(t, request.MenuItemType, StringComparison.OrdinalIgnoreCase))));
                break;
            case "Tile":
                element.Add(new XElement(itemNs + "Tile", targetName));
                break;
            case "MenuReference":
                element.Add(new XElement(itemNs + "MenuName", targetName));
                break;
        }

        if (root.Attributes().All(a => a.Value != xsi.NamespaceName))
            root.SetAttributeValue(XNamespace.Xmlns + "i", xsi.NamespaceName);
        if (after is not null) after.AddAfterSelf(element);
        else container.Add(element);

        return (new
        {
            element = request.Member,
            type,
            target = type == "SubMenu" ? null : targetName,
            parent = parentName,
            after = after is null ? null : LocalValue(after, "Name"),
        }, null);
    }

    private static XElement AddChild(XElement parent, XName name)
    {
        var child = new XElement(name);
        parent.Add(child);
        return child;
    }

    /// <summary>
    /// <c>modify property --clear</c>: remove the property element, then each parent it leaves
    /// empty (<c>SubscriberAccessLevel</c> with no child left), so the object reads as if the
    /// property was never set. An element that is not there is reported as unchanged.
    /// </summary>
    private static object ClearProperty(XElement root, XElement? existing, string dotted)
    {
        if (existing is null)
            return new { property = dotted, oldValue = (string?)null, newValue = (string?)null, cleared = false, note = "The property is not set, so it is at its default already." };

        var oldValue = existing.Value;
        var parent = existing.Parent;
        existing.Remove();
        while (parent is not null && parent != root && !parent.HasElements && !parent.HasAttributes
               && string.IsNullOrWhiteSpace(parent.Value))
        {
            var up = parent.Parent;
            parent.Remove();
            parent = up;
        }
        return new { property = dotted, oldValue, newValue = (string?)null, cleared = true };
    }

    /// <summary>
    /// The contracts a root element's members may come from: its own, or, for an abstract root
    /// that pins no <c>i:type</c>, also every concrete type derived from it. Null when unknown.
    /// </summary>
    private static IReadOnlyList<MetadataContract>? RootContracts(XElement root)
    {
        var contract = MetadataContracts.GoverningContract(root, parent: null);
        if (contract is null) return null;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        if (!contract.IsAbstract || root.Attribute(xsi + "type") is not null) return new[] { contract };
        return new[] { contract }.Concat(MetadataContracts.DerivedFrom(contract.Name)).ToList();
    }

    /// <summary>
    /// True when a member holds a list of named items (<c>Fields</c>, <c>Indexes</c>) rather
    /// than one object (<c>SubscriberAccessLevel</c>, <c>Design</c>). The catalog records the
    /// item type for both, so this is read from the item type having a <c>Name</c>, and from
    /// the element itself when it already holds items named after a type.
    /// </summary>
    private static bool IsCollectionMember(MetadataContract held, XElement? existing)
        => held.IndexOf("Name") >= 0
           || existing?.Elements().Any(e => held.IndexOf(e.Name.LocalName) < 0) == true;

    private static ToolResult<object> UnknownProperty(
        IReadOnlyList<MetadataContract> contracts, IReadOnlyList<string> parents, string segment)
    {
        var owner = parents.Count == 0 ? contracts[0].Name : string.Join('.', parents);
        var members = contracts.SelectMany(c => c.Members).Where(m => m != "Name")
            .Distinct(StringComparer.Ordinal).ToList();
        var close = members
            .Where(m => m.Contains(segment, StringComparison.OrdinalIgnoreCase)
                        || segment.Contains(m, StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .ToList();
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{owner} has no property '{segment}'.",
            close.Count > 0
                ? $"Did you mean: {string.Join(", ", close)}?"
                : $"Settable on {owner}: {string.Join(", ", members)}.");
    }

    private static ToolResult<object> HoldsChildElements(ModifyRequest request, string dotted, MetadataContract? held)
    {
        if (held is null || IsCollectionMember(held, null))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{dotted} holds child elements, not a value, so it cannot be set to '{request.Value}'.",
                held is null
                    ? $"Set one child at a time: `d365fo modify property {request.Kind} {request.ObjectName} {dotted}.<CHILD> --value <VALUE>`."
                    : $"It is a collection of {held.Name} items. Change them with the dedicated `d365fo modify` " +
                      "operations (add-field, add-index, add-control, …).");
        }

        var children = held.Members.ToList();
        var enums = children.Select(held.EnumFor).Distinct().ToList();
        var values = enums.Count == 1 && enums[0] is { } e && MetadataContracts.EnumValues(e) is { Count: > 0 } v
            ? $" Each takes {string.Join(", ", v)}."
            : string.Empty;
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{dotted} holds child elements ({held.Name}), not a value, so it cannot be set to '{request.Value}'.",
            $"Set one child at a time: `d365fo modify property {request.Kind} {request.ObjectName} " +
            $"{dotted}.<CHILD> --value <VALUE>`. Children of {dotted}: {string.Join(", ", children)}.{values}");
    }

    private static (object?, ToolResult<object>?) AddField(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var fields = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        if (fields is null)
        {
            fields = new XElement(ns + "Fields");
            root.Add(fields);
        }

        var clash = fields.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Field '{request.Member}' already exists on {request.ObjectName}.",
                "Use `d365fo modify field-property` to change an existing field's properties."));
        }

        // The concrete i:type discriminator is mandatory — a plain <AxTableField> makes
        // the metadata reader throw on an abstract type (issue #91). Resolve it from the
        // EDT's indexed base type, exactly as `generate table` does.
        // A base enum (no EDT) is typed by <EnumType>, as `generate table` writes it (issue #233).
        var resolver = FieldTypeResolver.For(repo);
        var suffix = XppScaffolder.ConcreteFieldSuffix(request.Type!, resolver.Resolve);
        var isBaseEnum = XppScaffolder.IsBaseEnum(request.Type!, resolver.Resolve);
        if (resolver.Warning() is { } typeWarning) warnings.Add(typeWarning);

        var field = new XElement(ns + "AxTableField",
            new XAttribute(xsi + "type", $"AxTableField{suffix}"),
            new XElement(ns + "Name", request.Member),
            isBaseEnum ? null : new XElement(ns + "ExtendedDataType", request.Type!));
        if (!string.IsNullOrWhiteSpace(request.Label)) field.Add(new XElement(ns + "Label", request.Label));
        if (request.Mandatory) field.Add(new XElement(ns + "Mandatory", "Yes"));
        var enumType = isBaseEnum ? request.Type : XppScaffolder.EnumTypeBehind(request.Type!, suffix, resolver.EnumType);
        if (enumType is not null) field.Add(new XElement(ns + "EnumType", enumType));
        if (request.NoEdit) field.Add(new XElement(ns + "AllowEdit", "No"));
        if (request.NoEditOnCreate) field.Add(new XElement(ns + "AllowEditOnCreate", "No"));

        // A root without the xsi prefix bound emits an unusable i:type attribute.
        if (root.Attributes().All(a => a.Value != xsi.NamespaceName))
            root.SetAttributeValue(XNamespace.Xmlns + "i", xsi.NamespaceName);

        if (Place(fields, field, request, $"{request.ObjectName} fields", "Name") is { } misplaced) return (null, misplaced);
        return (new
        {
            field = request.Member,
            edt = isBaseEnum ? null : request.Type,
            enumType,
            axType = $"AxTableField{suffix}",
            mandatory = request.Mandatory,
            allowEdit = request.NoEdit ? "No" : null,
            allowEditOnCreate = request.NoEditOnCreate ? "No" : null,
        }, null);
    }

    /// <summary>
    /// Add one field to a data entity, or to its extension: mapped to a data source field
    /// (<c>--data-source</c>, <c>--data-field</c>) or unmapped (<c>--virtual</c>, typed by <c>--edt</c>).
    /// </summary>
    /// <remarks>
    /// The discriminator is mandatory either way. <c>AxDataEntityViewField</c> is concrete, so a
    /// field written without one reads back as the plain type: a mapped field loses DataField and
    /// DataSource, a virtual one loses ExtendedDataType and IsComputedField, and the entity
    /// exposes a column bound to nothing. A virtual field takes the typed subtype
    /// (<c>AxDataEntityViewUnmappedFieldString</c>, …) the designer writes, resolved from the EDT
    /// the same way a table field is.
    /// </remarks>
    private static (object?, ToolResult<object>?) AddEntityField(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, List<string> warnings)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var fields = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
        if (fields is null)
        {
            fields = new XElement(ns + "Fields");
            root.Add(fields);
        }

        var clash = fields.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Field '{request.Member}' already exists on {target.Name}.",
                "Use `d365fo modify property` on the entity, or remove the field first."));
        }

        XElement field;
        object applied;
        if (request.Virtual)
        {
            var resolver = FieldTypeResolver.For(repo);
            var suffix = XppScaffolder.ConcreteFieldSuffix(request.Type!, resolver.Resolve);
            var isBaseEnum = XppScaffolder.IsBaseEnum(request.Type!, resolver.Resolve);
            if (resolver.Warning() is { } typeWarning) warnings.Add(typeWarning);

            // An unmapped field has no Memo subtype: a memo EDT is a string column on an entity.
            if (suffix == "Memo") suffix = "String";
            var axType = $"AxDataEntityViewUnmappedField{suffix}";
            if (MetadataContracts.Find(axType) is null) axType = "AxDataEntityViewUnmappedField";

            var enumType = isBaseEnum ? request.Type : XppScaffolder.EnumTypeBehind(request.Type!, suffix, resolver.EnumType);
            field = new XElement(ns + "AxDataEntityViewField",
                new XAttribute(xsi + "type", axType),
                new XElement(ns + "Name", request.Member),
                isBaseEnum ? null : new XElement(ns + "ExtendedDataType", request.Type!),
                enumType is null ? null : new XElement(ns + "EnumType", enumType),
                new XElement(ns + "IsComputedField", "No"));
            warnings.Add($"VIRTUAL_FIELD_UNSET: '{request.Member}' is empty until the entity sets it — in postLoad() " +
                         "for reads, and in mapEntityToDataSource() if a write should use it.");
            applied = new
            {
                field = request.Member,
                kind = "virtual",
                edt = isBaseEnum ? null : request.Type,
                enumType,
                axType,
            };
        }
        else
        {
            var dataField = string.IsNullOrWhiteSpace(request.DataField) ? request.Member : request.DataField!.Trim();
            if (CheckEntityDataSource(root, request, target, dataField, repo, warnings) is { } failure)
                return (null, failure);

            field = new XElement(ns + "AxDataEntityViewField",
                new XAttribute(xsi + "type", "AxDataEntityViewMappedField"),
                new XElement(ns + "Name", request.Member),
                new XElement(ns + "DataField", dataField),
                new XElement(ns + "DataSource", request.DataSource!.Trim()));
            applied = new
            {
                field = request.Member,
                kind = "mapped",
                dataSource = request.DataSource!.Trim(),
                dataField,
                axType = "AxDataEntityViewMappedField",
            };
        }

        // Members of AxDataEntityViewField itself; the write canonicalises their order.
        if (!string.IsNullOrWhiteSpace(request.Label)) field.Add(new XElement(ns + "Label", request.Label));
        if (request.Mandatory) field.Add(new XElement(ns + "Mandatory", "Yes"));
        if (request.NoEdit) field.Add(new XElement(ns + "AllowEdit", "No"));
        if (request.NoEditOnCreate) field.Add(new XElement(ns + "AllowEditOnCreate", "No"));

        if (root.Attributes().All(a => a.Value != xsi.NamespaceName))
            root.SetAttributeValue(XNamespace.Xmlns + "i", xsi.NamespaceName);

        if (Place(fields, field, request, $"{request.ObjectName} fields", "Name") is { } misplaced) return (null, misplaced);

        // DMF matches staging columns to entity fields by name, so a field the staging table
        // lacks is silently not imported or exported.
        // The staging table is read from its file first: the index lags a field added a moment
        // ago, and the warning used to be given without looking at the table at all.
        var staging = LocalValue(root, "DataManagementStagingTable");
        if (!target.IsExtension && !string.IsNullOrWhiteSpace(staging)
            && string.Equals(LocalValue(root, "DataManagementEnabled"), "Yes", StringComparison.OrdinalIgnoreCase))
        {
            var has = StagingHasField(staging!, request.Member!, repo);
            if (has == false)
                warnings.Add($"STAGING_FIELD_MISSING: data management uses staging table {staging}, which needs a field " +
                             $"named '{request.Member}' too: `d365fo modify add-field {staging} {request.Member} --edt <EDT>`.");
            else if (has is null)
                warnings.Add($"STAGING_FIELD_UNCHECKED: staging table {staging} was not found, so it is not known whether it has " +
                             $"a field named '{request.Member}'. DMF imports and exports only fields the staging table has.");
        }

        return (applied, null);
    }

    /// <summary>
    /// Refuse a mapped field whose data source the entity does not have, or whose data field the
    /// data source's table does not have. Either is a field that builds into nothing.
    /// </summary>
    /// <remarks>
    /// Data sources live in the entity's embedded query, nested under each other
    /// (<c>AxQuerySimpleRootDataSource</c> → <c>AxQuerySimpleEmbeddedDataSource</c> → …). An
    /// extension holds only the data sources it adds, so on an extension a name it does not
    /// declare may be the base entity's: that is warned about, not refused.
    /// </remarks>
    private static ToolResult<object>? CheckEntityDataSource(
        XElement root, ModifyRequest request, WriteTarget target, string dataField,
        MetadataRepository? repo, List<string> warnings)
    {
        var dataSourceName = request.DataSource!.Trim();
        var dataSources = root.Descendants()
            .Where(e => e.Name.LocalName.EndsWith("DataSource", StringComparison.Ordinal)
                        && e.Elements().Any(c => c.Name.LocalName == "Name"))
            .ToList();
        var dataSource = dataSources.FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), dataSourceName, StringComparison.OrdinalIgnoreCase));

        if (dataSource is null)
        {
            if (target.IsExtension)
            {
                warnings.Add($"DATA_SOURCE_UNCHECKED: '{dataSourceName}' is not a data source {target.Name} adds; " +
                             $"it has to be one of {request.ObjectName}'s own.");
                return null;
            }
            var names = dataSources.Select(e => LocalValue(e, "Name")).Where(n => !string.IsNullOrEmpty(n)).ToList();
            return ToolResult<object>.Fail(D365FoErrorCodes.DataSourceNotFound,
                $"{request.ObjectName} has no data source named '{dataSourceName}'.",
                names.Count > 0
                    ? $"Its data sources: {string.Join(", ", names)}."
                    : $"See them with `d365fo get entity {request.ObjectName}`.");
        }

        var table = LocalValue(dataSource, "Table");
        if (string.IsNullOrWhiteSpace(table))
            return null;

        var known = FieldsThroughInheritance(table, repo);
        if (known is null)
        {
            warnings.Add($"DATA_FIELD_UNCHECKED: {table} (data source '{dataSourceName}') is not an indexed table, " +
                         $"so '{dataField}' could not be checked.");
            return null;
        }

        if (known.Contains(dataField))
            return null;

        return ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
            $"{table} (data source '{dataSourceName}') has no field named '{dataField}'.",
            $"Pass the table field with --data-field, or add it first: `d365fo modify add-field {table} {dataField} --edt <EDT>`.");
    }

    /// <summary>
    /// The fields a data source over <paramref name="table"/> can map: its own, those its table
    /// extensions add, and the same for every table it inherits from, plus the kernel's system
    /// fields. Null when the table is not in the index and the check has to be skipped.
    /// </summary>
    /// <remarks>
    /// A derived table carries its base tables' fields: <c>EcoResDistinctProductVariant</c> maps
    /// <c>DisplayProductNumber</c>, declared on <c>EcoResProduct</c>. Reading the table alone
    /// refused it.
    /// </remarks>
    public static HashSet<string>? FieldsThroughInheritance(string table, MetadataRepository? repo)
    {
        if (repo is null) return null;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexed = false;
        string? current = table;
        // A malformed index can carry a cycle; no real hierarchy is anywhere near this deep.
        for (var depth = 0; !string.IsNullOrWhiteSpace(current) && depth < 32 && visited.Add(current!); depth++)
        {
            TableDetails? details = null;
            try { details = repo.GetTableDetails(current!); }
            catch { /* no usable index: stop here */ }
            if (details is null) break;

            indexed = true;
            known.UnionWith(details.Fields.Select(f => f.Name));
            try
            {
                foreach (var ext in repo.FindExtensions(current!, null))
                {
                    if (string.IsNullOrEmpty(ext.SourcePath) || !File.Exists(ext.SourcePath)) continue;
                    try
                    {
                        var extRoot = XDocument.Load(ext.SourcePath).Root;
                        if (extRoot?.Name.LocalName == "AxTableExtension")
                            known.UnionWith(DeclaredFieldNames(extRoot));
                    }
                    catch { /* an unreadable extension only narrows the check */ }
                }
            }
            catch { /* the table's own fields still make a useful check */ }

            current = details.Table.TableExtends;
        }

        if (!indexed || known.Count == 0) return null;
        known.UnionWith(SystemFieldNames);
        return known;
    }

    /// <summary>
    /// Set one property of one table field. The property name and, for an enum-typed property,
    /// the value are checked against the field's AOT contract (<c>AxTableFieldString</c>, …), so
    /// a typo is refused instead of written as an element the reader silently drops.
    /// </summary>
    private static (object?, ToolResult<object>?) SetFieldProperty(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var field = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields")?.Elements().FirstOrDefault(e =>
            string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return (null, target.IsExtension
                ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Field '{request.Member}' is not one the extension '{target.Name}' adds, and the properties of a field " +
                    $"of {request.ObjectName}'s own model cannot be set from here.",
                    "Only fields an extension adds can be changed through it. Change the base field in its own model, " +
                    "or add the field in the extension.")
                : ToolResult<object>.Fail(D365FoErrorCodes.FieldNotFound,
                    $"{request.ObjectName} has no field named '{request.Member}'.",
                    $"See the real field list with `d365fo get table {request.ObjectName}`."));
        }

        var fieldType = (string?)field.Attribute(xsi + "type") ?? field.Name.LocalName;
        var colon = fieldType.IndexOf(':');
        if (colon >= 0) fieldType = fieldType[(colon + 1)..];
        var contract = MetadataContracts.Find(fieldType);

        var property = request.Property!.Trim();
        if (contract is not null)
        {
            var canonical = contract.Members.FirstOrDefault(m => string.Equals(m, property, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                var close = contract.Members
                    .Where(m => m.Contains(property, StringComparison.OrdinalIgnoreCase)
                                || property.Contains(m, StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .ToList();
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{fieldType} has no property '{property}'.",
                    close.Count > 0
                        ? $"Did you mean: {string.Join(", ", close)}?"
                        : $"Settable on {fieldType}: {string.Join(", ", contract.Members.Where(m => m != "Name"))}."));
            }
            property = canonical;
        }

        if (string.Equals(property, "Name", StringComparison.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "A field's Name is not a property to overwrite: indexes, field groups and relations refer to it.",
                $"Use `d365fo modify rename-field {request.ObjectName} {request.Member} --new-name <NAME>`."));
        }

        if (request.Clear) return (ClearMemberProperty(field, property, "field"), null);

        var value = request.Value!.Trim();
        if (contract?.EnumFor(property) is { } enumName && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
        {
            if (enumName is "NoYes" or "AutoNoYes" && bool.TryParse(value, out var flag)) value = flag ? "Yes" : "No";
            var match = allowed.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{value}' is not a value of {enumName}, which {property} takes.",
                    $"Use one of: {string.Join(", ", allowed)}."));
            }
            value = match;
        }

        var existing = field.Elements().FirstOrDefault(e => e.Name.LocalName == property);
        var oldValue = existing?.Value;
        if (existing is not null) existing.SetValue(value);
        else field.Add(new XElement(ns + property, value));

        return (new { field = LocalValue(field, "Name"), axType = fieldType, property, oldValue, newValue = value }, null);
    }

    private static (object?, ToolResult<object>?) AddEnumValue(XDocument doc, ModifyRequest request)
    {
        var root = doc.Root!;
        var ns = root.Name.Namespace;

        var values = root.Elements().FirstOrDefault(e => e.Name.LocalName == "EnumValues");
        if (values is null)
        {
            values = new XElement(ns + "EnumValues");
            root.Add(values);
        }

        if (values.Elements().Any(e => string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Enum value '{request.Member}' already exists on {request.ObjectName}."));
        }

        var value = new XElement(ns + "AxEnumValue", new XElement(ns + "Name", request.Member));
        if (!string.IsNullOrWhiteSpace(request.Label)) value.Add(new XElement(ns + "Label", request.Label));

        // An enum with UseEnumValue=No (every extensible one) and an enum extension are numbered
        // by the platform: a hard-coded ordinal there is what breaks when another model inserts a
        // member ahead of it. An enum that stores values needs one, or the new member reads as 0
        // and xppc reports "Duplicate value '0' detected".
        var storesValues = root.Name.LocalName == "AxEnum"
            && !string.Equals(LocalValue(root, "UseEnumValue"), "No", StringComparison.OrdinalIgnoreCase);
        int? number = null;
        if (storesValues && values.Elements().Any())
        {
            number = values.Elements()
                .Max(e => int.TryParse(LocalValue(e, "Value"), out var v) ? v : 0) + 1;
            if (number == D365FO.Core.Scaffolding.XppScaffolder.ReservedEnumValue) number++;
            value.Add(new XElement(ns + "Value", number));
        }
        values.Add(value);
        return (new { enumValue = request.Member, value = number, positional = !storesValues }, null);
    }

    private static (object?, ToolResult<object>?) AddControl(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo,
        List<string> warnings, BridgeClient client)
    {
        var isExtension = target.IsExtension;
        var root = doc.Root!;
        var design = FormDesignWalker.Child(root, "Design") ?? root;
        var parentName = string.IsNullOrWhiteSpace(request.Parent) ? null : request.Parent;
        var container = parentName is null ? design : FindFormControl(design, parentName);
        // The control the addition goes under; null for the design root.
        var parent = parentName is null ? null : container;

        if (container is null && isExtension)
        {
            var (baseForm, _, failure) = ReadObjectDocument(client, "form", request.ObjectName);
            if (failure is not null) return (null, failure);

            var baseDesign = FormDesignWalker.Child(baseForm!.Root!, "Design");
            var inherited = baseDesign is null ? null : FindFormControl(baseDesign, parentName!);
            if (inherited is not null)
            {
                parentName = LocalValue(inherited, "Name");
                parent = inherited;
                container = root;
            }
        }

        if (container is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Container control '{request.Parent}' was not found on {request.ObjectName}.",
                "Omit --parent to add at the Design root, or check the names with `d365fo get form " + request.ObjectName + "`."));
        }

        var controls = EnsureCollection(container, "Controls");
        var exists = isExtension ? FindFormControl(root, request.Member) is not null : HasNamed(controls, "Name", request.Member);
        if (exists)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"Control '{request.Member}' already exists under {request.Parent ?? "Design"}."));
        }

        string? inferredFrom = null;
        if (string.IsNullOrWhiteSpace(request.Type))
        {
            var (inferred, from, inferFailure) = InferControlType(doc, request, target, repo, client);
            if (inferFailure is not null) return (null, inferFailure);
            request = request with { Type = inferred };
            inferredFrom = from;
        }

        var (binding, bindingFailure) = ControlBinding(doc, request, target, repo, warnings, client);
        if (bindingFailure is not null) return (null, bindingFailure);

        // A refusal discards the document, so nothing done to it above is ever written.
        var parentType = parent is null
            ? FormControlContainment.DesignType
            : parent.Attribute(FormControlFactory.Xsi + "type")?.Value ?? FormControlContainment.UntypedControl;
        if (ControlPlacement(request, parentName, parentType) is { } refusal) return (null, refusal);

        var control = FormControlFactory.Create(request.Type!, request.Member, binding);
        var setProperties = new List<object>();
        var properties = new Dictionary<string, string>(request.Properties ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        // A sub-pattern given here brings the properties it requires (FieldsFieldGroups: ColumnsMode=Fill)
        // unless the caller set them.
        if (properties.TryGetValue("Pattern", out var subPattern) && FormPatternCatalog.ResolveSubPattern(subPattern)?.RequiredProperties is { } required)
            foreach (var (property, value) in required)
                properties.TryAdd(property, value);
        foreach (var (property, value) in properties)
        {
            var (set, failure) = SetControlMember(control, request.Member, property, value);
            if (failure is not null) return (null, failure);
            setProperties.Add(set!);
        }

        controls.Attribute(FormControlFactory.Xsi + "nil")?.Remove();
        if (isExtension && container == root)
        {
            // A direct extension addition refers to its parent in the base form by name.
            // The wrapper has its own identity, independent of the form control's name.
            var (position, sibling, positionFailure) = ExtensionPosition(request, root, parent, parentName, client);
            if (positionFailure is not null) return (null, positionFailure);
            control.Name = "FormControl";
            controls.Add(new XElement("AxFormExtensionControl",
                new XElement("Name", "FormExtensionControl" + Guid.NewGuid().ToString("N")[..12]),
                control,
                parentName is null ? null : new XElement("Parent", parentName),
                position is null ? null : new XElement("PositionType", position),
                sibling is null ? null : new XElement("PreviousSibling", sibling)));
        }
        else if (Place(controls, control, request, $"'{parentName ?? "Design"}'", "Name") is { } misplaced)
        {
            return (null, misplaced);
        }

        return (new
        {
            control = request.Member,
            type = FormControlFactory.CanonicalType(request.Type!),
            axType = FormControlFactory.AxTypeFor(request.Type!),
            typeFrom = inferredFrom,
            parent = parentName ?? "Design",
            bound = !string.IsNullOrWhiteSpace(request.DataField) || !string.IsNullOrWhiteSpace(request.DataMethod),
            dataSource = binding!.GetValueOrDefault("DataSource"),
            dataMethod = binding!.GetValueOrDefault("DataMethod"),
            properties = setProperties.Count > 0 ? setProperties : null,
        }, null);
    }

    /// <summary>
    /// A table operation on a name that is a data entity, not a table: an entity's fields map
    /// datasource fields, so the field belongs on the table behind it (and on the staging table),
    /// not on the entity. Said plainly instead of TABLE_NOT_FOUND.
    /// </summary>
    private static ToolResult<object>? EntityInsteadOfTable(ModifyRequest request, MetadataRepository? repo)
    {
        if (repo is null) return null;
        try
        {
            if (repo.GetTableDetails(request.ObjectName) is not null) return null;
            if (repo.GetDataEntity(request.ObjectName) is not { } entity) return null;
            var staging = entity.Entity.StagingTable;
            return ToolResult<object>.Fail(D365FoErrorCodes.NotSupportedForEntity,
                $"'{request.ObjectName}' is a data entity, not a table: `modify {CommandNameFor(request.Operation)}` cannot add to it.",
                "Add the field to the table the entity reads (`d365fo modify add-field <Table> <Field> --edt <EDT> --extension <Suffix>`)" +
                (string.IsNullOrWhiteSpace(staging) ? "" : $" and to its staging table {staging} the same way") +
                $", then map it in a data entity extension (`d365fo generate extension DataEntityView {request.ObjectName}` creates one; " +
                "the mapped field is added in Visual Studio).");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The setting that turns the form-pattern warnings of a form write into a refusal.</summary>
    public const string FormPatternEnforceKey = "D365FO_FORM_PATTERN_ENFORCE";

    /// <summary>
    /// The form-pattern violations <paramref name="after"/> has and <paramref name="before"/> did not,
    /// as warnings — a form that was already off-pattern is not blamed on this edit. They refuse the
    /// write only when <see cref="FormPatternEnforceKey"/> is set to <c>true</c> explicitly: a
    /// pattern is often completed over several calls, and a half-built tab page is a step, not a fault.
    /// </summary>
    internal static ToolResult<object>? FormPatternRegression(string before, string after, List<string> warnings)
    {
        FormPatternReport old, now;
        try
        {
            old = FormPatternValidator.ValidateXml(before);
            now = FormPatternValidator.ValidateXml(after);
        }
        catch
        {
            return null;
        }

        static string Key(FormPatternViolation v) => $"{v.Rule}|{v.Path}|{v.Excerpt}";
        var known = old.Violations.Select(Key).ToHashSet(StringComparer.Ordinal);
        var introduced = now.Violations.Where(v => !known.Contains(Key(v))).ToList();
        if (introduced.Count == 0) return null;

        var lines = introduced.Select(v => $"form-pattern {v.Rule} ({v.Severity}) at {v.Path}: {v.Excerpt} — {v.Fix}").ToList();
        var spec = string.IsNullOrWhiteSpace(now.Pattern) ? null
            : $"`d365fo form-pattern spec {now.Pattern}` shows the structure the pattern expects under each container; " +
              "`d365fo form-pattern repair <file> --control <name>` fixes one subtree.";
        string? enforce;
        try { enforce = D365FoSettings.Resolve(FormPatternEnforceKey); }
        catch { enforce = null; }
        if (introduced.Any(v => v.Severity == "error") && string.Equals(enforce?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail("FORM_PATTERN_VIOLATION",
                $"The edit breaks the form's pattern ({now.Pattern}); nothing was written:\n" + string.Join("\n", lines),
                spec ?? "Unset D365FO_FORM_PATTERN_ENFORCE to write it anyway and finish the structure in later calls.");
        }

        warnings.AddRange(lines);
        if (spec is not null) warnings.Add(spec);
        return null;
    }

    /// <summary>
    /// Set one property on an existing control: of the form, of the form extension's own controls, or,
    /// from an extension, of the base form (a control modification).
    /// </summary>
    private static (object?, ToolResult<object>?) SetControlProperty(
        XDocument doc, ModifyRequest request, WriteTarget target, MetadataRepository? repo, BridgeClient client)
    {
        var control = FindFormControl(doc.Root!, request.Member);
        if (control is null && target.IsExtension) return ModifyBaseControl(doc, request, target, repo, client);
        if (control is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Control '{request.Member}' was not found on {target.Name}.",
                $"`d365fo get form {request.ObjectName}` lists the form's controls."));
        }
        var binding = ControlExtensionBindings.Keys.FirstOrDefault(k =>
            string.Equals(k, request.Property!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (binding is not null)
            return SetControlExtensionProperty(control, request.Member, binding, ControlExtensionBindings[binding], request.Value!);
        return SetControlMember(control, request.Member, request.Property!, request.Value!);
    }

    /// <summary>
    /// Set one property (AllowCreate, AllowDelete, AllowEdit, InsertIfEmpty, LinkType, …) on a data
    /// source of the form, or of the form extension's own data sources, checked against the
    /// <c>AxFormDataSource</c> contract like a control property.
    /// </summary>
    private static (object?, ToolResult<object>?) SetDataSourceProperty(XDocument doc, ModifyRequest request, WriteTarget target)
    {
        var dataSource = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "DataSources")?.Elements()
            .FirstOrDefault(e => string.Equals(LocalValue(e, "Name"), request.Member, StringComparison.OrdinalIgnoreCase));
        if (dataSource is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.DataSourceNotFound,
                $"Data source '{request.Member}' was not found on {target.Name}.",
                target.IsExtension
                    ? "Only data sources the extension adds can be changed here."
                    : $"`d365fo get form {request.ObjectName}` lists the form's data sources."));
        }
        var property = request.Property!.Trim();
        if (property.Equals("Fields", StringComparison.OrdinalIgnoreCase) || property.Equals("Table", StringComparison.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A data source's {property} is not a property to overwrite here.",
                "Point the form at another table with `d365fo generate form-clone --rebind`, or remove and add the data source."));
        }
        var (set, failure) = SetContractMember(dataSource, "Data source", request.Member, property, request.Value!);
        return failure is not null
            ? (null, failure)
            : (new { dataSource = LocalValue(dataSource, "Name"), property = set!.Property, oldValue = set.OldValue, newValue = set.NewValue }, null);
    }

    /// <summary>
    /// Elements of a form whose value names one of its controls (found over the shipped forms): the
    /// design's and a grid's default action, a grid's new record action, a tab page's label action.
    /// <c>DefaultButton</c> is not one: it is a NoYes on the button itself, and "Yes" is a control
    /// name in some forms.
    /// </summary>
    private static readonly string[] ControlReferenceElements = ["DefaultAction", "NewRecordAction", "LabelAction"];

    /// <summary>
    /// Extension properties of a control (a quick filter) whose value names a control. A form part's
    /// <c>targetName</c> is not one: it names the hosted form, and a third of the shipped form parts
    /// give the control that same name.
    /// </summary>
    private static readonly string[] ControlReferenceExtensionProperties = ["targetControlName", "defaultColumnName"];

    /// <summary>
    /// Rename a control, and follow it into what the form holds about it: its override methods
    /// under <c>SourceCode/DataControls</c>, the elements and quick filter properties that name it,
    /// and <c>formControlStr(Form, Control)</c> in the form's X++. Other mentions in X++ are reported,
    /// not rewritten: an AutoDeclaration name is also a common word.
    /// </summary>
    private static (object?, ToolResult<object>?) RenameControl(
        XDocument doc, ModifyRequest request, WriteTarget target, List<string> warnings)
    {
        var root = doc.Root!;
        var oldName = request.Member;
        var newName = request.NewName!.Trim();
        var control = FindFormControl(root, oldName);
        if (control is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.ControlNotFound,
                $"Control '{oldName}' was not found on {target.Name}.",
                target.IsExtension
                    ? "Only controls the extension adds can be renamed here."
                    : $"`d365fo get form {request.ObjectName}` lists the form's controls."));
        }
        oldName = LocalValue(control, "Name") ?? oldName;
        if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase) && FindFormControl(root, newName) is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{target.Name} already has a control named '{newName}'.", "Control names are unique in a form."));
        }
        control.Elements().First(e => e.Name.LocalName == "Name").SetValue(newName);

        var updated = new List<string>();
        bool Is(string? value) => string.Equals(value?.Trim(), oldName, StringComparison.OrdinalIgnoreCase);

        foreach (var element in root.Descendants().Where(e => ControlReferenceElements.Contains(e.Name.LocalName) && !e.HasElements && Is(e.Value)).ToList())
        {
            element.SetValue(newName);
            updated.Add($"{LocalValue(element.Parent!, "Name") ?? element.Parent!.Name.LocalName}.{element.Name.LocalName}");
        }
        foreach (var property in root.Descendants().Where(e => e.Name.LocalName == "AxFormControlExtensionProperty").ToList())
        {
            var name = LocalValue(property, "Name");
            var value = property.Elements().FirstOrDefault(e => e.Name.LocalName == "Value");
            if (name is null || !ControlReferenceExtensionProperties.Contains(name) || value is null || !Is(value.Value)) continue;
            value.SetValue(newName);
            var owner = property.Ancestors().FirstOrDefault(IsFormControl);
            updated.Add($"{(owner is null ? "?" : LocalValue(owner, "Name"))}.{name}");
        }

        var sourceCode = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode");
        var methodsOwner = sourceCode?.Elements().FirstOrDefault(e => e.Name.LocalName == "DataControls")?.Elements()
            .FirstOrDefault(e => Is(LocalValue(e, "Name")));
        if (methodsOwner is not null)
        {
            methodsOwner.Elements().First(e => e.Name.LocalName == "Name").SetValue(newName);
            updated.Add("SourceCode/DataControls");
        }

        var formName = LocalValue(root, "Name") ?? request.ObjectName;
        var controlStr = new System.Text.RegularExpressions.Regex(
            $@"(\bformControlStr\s*\(\s*{System.Text.RegularExpressions.Regex.Escape(formName)}\s*,\s*){System.Text.RegularExpressions.Regex.Escape(oldName)}(\s*\))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var word = new System.Text.RegularExpressions.Regex($@"\b{System.Text.RegularExpressions.Regex.Escape(oldName)}\b");
        var mentions = new List<string>();
        foreach (var source in (sourceCode?.Descendants() ?? []).Where(e => e.Name.LocalName is "Source" or "Declaration"))
        {
            var text = source.Value;
            var rewritten = controlStr.Replace(text, m => m.Groups[1].Value + newName + m.Groups[2].Value);
            if (!ReferenceEquals(rewritten, text) && rewritten != text)
            {
                source.ReplaceNodes(new XCData(rewritten));
                updated.Add($"formControlStr in {MethodLabel(source)}");
            }
            if (word.IsMatch(rewritten)) mentions.Add(MethodLabel(source));
        }
        if (mentions.Count > 0)
            warnings.Add($"X++ in {string.Join(", ", mentions.Distinct())} still mentions '{oldName}'. " +
                         $"Rename the uses of the control there (an AutoDeclaration name, element.control()), then build.");
        if (target.IsExtension)
            warnings.Add("Code in extension classes of the form was not searched: check them for the old name.");

        return (new { control = newName, oldName, updated, xppMentions = mentions.Distinct().ToList() }, null);
    }

    /// <summary>The method a <c>Source</c> element belongs to, with its owner (data source or control) when nested.</summary>
    private static string MethodLabel(XElement source)
    {
        if (source.Name.LocalName == "Declaration") return "classDeclaration";
        var method = source.Parent is { } m ? LocalValue(m, "Name") : null;
        var owner = source.Ancestors().Skip(2).FirstOrDefault(a => a.Name.LocalName is "DataSource" or "Control");
        return owner is null ? method ?? "?" : $"{LocalValue(owner, "Name")}.{method}";
    }

    /// <summary>
    /// Extension-control bindings: the property name, and the <c>FormControlExtension</c> that
    /// declares it. They live in <c>ExtensionProperties</c>, not as members of the control.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ControlExtensionBindings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tile"] = "TileButtonControl",
            ["targetName"] = "FormPartControl",
        };

    /// <summary>
    /// Write a tile (<c>tile</c>) or form-part (<c>targetName</c>) binding as an entry of the
    /// <c>FormControlExtension</c> the control already carries; a control without that extension is refused.
    /// </summary>
    private static (object?, ToolResult<object>?) SetControlExtensionProperty(
        XElement control, string controlName, string property, string extensionName, string value)
    {
        var extension = control.Elements().FirstOrDefault(e => e.Name.LocalName == "FormControlExtension");
        var declared = extension is null || (string?)extension.Attribute(FormControlFactory.Xsi + "nil") == "true"
            ? null
            : LocalValue(extension, "Name");
        if (!string.Equals(declared, extensionName, StringComparison.Ordinal))
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{property}' is a {extensionName} binding, and control '{controlName}' is " +
                (declared is null ? "not an extension control." : $"a {declared}."),
                $"Add the control with `d365fo modify add-control --type {extensionName}` first."));

        var ns = extension!.Name.Namespace;
        var properties = extension.Elements().FirstOrDefault(e => e.Name.LocalName == "ExtensionProperties");
        if (properties is null)
        {
            properties = new XElement(ns + "ExtensionProperties");
            extension.Add(properties);
        }

        var entry = properties.Elements().FirstOrDefault(e => LocalValue(e, "Name") == property);
        var valueElement = entry?.Elements().FirstOrDefault(e => e.Name.LocalName == "Value");
        var oldValue = valueElement is null ? null : AotXml.Scalar(valueElement);
        if (entry is null)
        {
            properties.Add(new XElement(ns + "AxFormControlExtensionProperty",
                new XElement(ns + "Name", property),
                new XElement(ns + "Type", "String"),
                new XElement(ns + "Value", value)));
        }
        else if (valueElement is null)
            entry.Add(new XElement(entry.Name.Namespace + "Value", value));
        else
        {
            valueElement.Attribute(FormControlFactory.Xsi + "nil")?.Remove();
            valueElement.SetValue(value);
        }

        return (new { control = controlName, extension = extensionName, property, oldValue, newValue = value }, null);
    }

    /// <summary>
    /// Set <paramref name="property"/> on <paramref name="control"/>, checked against the AOT contract
    /// of the control's type (an AxFormButtonControl has Text and no DataField), with enum values
    /// checked and normalised.
    /// </summary>
    private static (object?, ToolResult<object>?) SetControlMember(XElement control, string controlName, string property, string value)
    {
        var (set, failure) = SetContractMember(control, "Control", controlName, property, value);
        return failure is not null
            ? (null, failure)
            : (new { control = controlName, property = set!.Property, oldValue = set.OldValue, newValue = set.NewValue }, null);
    }

    private sealed record MemberChange(string Property, string? OldValue, string NewValue);

    /// <summary>Set a simple member of <paramref name="element"/>, checked against the AOT contract of its type.</summary>
    private static (MemberChange? Set, ToolResult<object>? Failure) SetContractMember(
        XElement element, string noun, string name, string property, string value)
    {
        var axType = element.Attribute(FormControlFactory.Xsi + "type")?.Value;
        var contract = MetadataContracts.ForElement(element.Name.LocalName, axType);
        if (contract is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{noun} '{name}' ({axType ?? element.Name.LocalName}) has no known AOT contract, so '{property}' cannot be checked."));
        }

        var member = contract.Members.FirstOrDefault(m => string.Equals(m, property, StringComparison.OrdinalIgnoreCase));
        if (member is null || member is "Name" or "Controls" or "Methods")
            return (null, UnknownProperty(new[] { contract }, new[] { $"{name} ({contract.Name})" }, property));
        if (MetadataContracts.MemberContract(contract, member) is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{contract.Name}.{member} holds child elements, not a value."));
        }

        if (MetadataContracts.EnumForMember(contract, member) is { } enumName
            && MetadataContracts.EnumValues(enumName) is { Count: > 0 } allowed)
        {
            var trimmed = value.Trim();
            if (enumName == "NoYes" && bool.TryParse(trimmed, out var flag)) trimmed = flag ? "Yes" : "No";
            var match = allowed.FirstOrDefault(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{value}' is not a value of {enumName}, which {contract.Name}.{member} takes.",
                    $"Use one of: {string.Join(", ", allowed)}."));
            }
            value = match;
        }

        var existing = element.Elements().FirstOrDefault(e => e.Name.LocalName == member);
        var oldValue = existing?.Value;
        if (existing is not null) existing.SetValue(value);
        else element.Add(new XElement(element.Name.Namespace + member, value));
        return (new MemberChange(member, oldValue, value), null);
    }

    /// <summary>
    /// Refuse a control its parent cannot take, before anything is written: the metadata
    /// reader drops the children of a non-container, and the compiler rejects the form for the
    /// other pairings.
    /// </summary>
    private static ToolResult<object>? ControlPlacement(ModifyRequest request, string? parentName, string parentType)
    {
        var childType = FormControlFactory.AxTypeFor(request.Type!);
        if (childType.Length == 0) childType = FormControlContainment.UntypedControl;
        if (FormControlContainment.Allows(parentType, childType)) return null;

        var type = FormControlFactory.CanonicalType(request.Type!);
        var under = parentName is null ? "the Design root" : $"'{parentName}' ({parentType})";
        var reason = FormControlContainment.HoldsControls(parentType)
            ? "the compiler rejects that pairing"
            : "that control holds no child controls";
        return ToolResult<object>.Fail(D365FoErrorCodes.ControlNotAllowed,
            $"A {type} control ({childType}) cannot be added under {under}: {reason}. Nothing was written.",
            $"Parent types that accept {type}: {string.Join(", ", FormControlContainment.ParentsAccepting(childType))}. "
            + $"Pick one with --parent; `d365fo get form {request.ObjectName}` lists the form's controls.");
    }

    private static XElement? FindFormControl(XElement design, string name)
        => design.Descendants().Where(IsFormControl)
            .FirstOrDefault(e => string.Equals(LocalValue(e, "Name"), name, StringComparison.OrdinalIgnoreCase));

    private static bool IsFormControl(XElement element)
        => element.Parent?.Name.LocalName switch
        {
            "Controls" => element.Name.LocalName.StartsWith("AxFormControl", StringComparison.Ordinal),
            "AxFormExtensionControl" => element.Name.LocalName == "FormControl",
            _ => false,
        };

    // ------------------------------------------------------------------ journaling

    /// <summary>
    /// Record the pre-image so <c>d365fo undo</c> can revert this write. Best-effort by
    /// design: a journal failure must not abort a write that is otherwise valid, but it
    /// is never silent — the entry is written before the bridge call so a crash mid-write
    /// still leaves an undo record.
    /// </summary>
    internal static void RecordJournalEntry(
        WriteTarget target, string? preImage, string command, string? journalDbOverride = null)
    {
        try
        {
            ModificationJournal.ForIndex(journalDbOverride).Append(new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: command,
                TargetType: JournalTargetType.AotObject,
                Kind: target.Kind,
                ObjectName: target.Name,
                SecondaryKey: null,
                Model: target.Model,
                Operation: target.Exists ? JournalOperation.Update : JournalOperation.Create,
                WritePath: JournalWritePath.Bridge,
                TargetPath: null,
                PreImage: preImage,
                IsTombstone: !target.Exists,
                RnrProjDelta: null));
        }
        catch
        {
            // Journal storage problems (disk full, unwritable index dir) must not turn a
            // valid metadata write into a failure.
        }
    }

    private static string DescribeCommand(ModifyRequest request, string kind) => request.Operation switch
    {
        Operation.SetProperty => $"modify property {kind} {request.ObjectName} {request.Member}{(request.Clear ? " --clear" : "")}",
        Operation.AddField => $"modify add-field {request.ObjectName} {request.Member}",
        Operation.AddEnumValue => $"modify add-enum-value {request.ObjectName} {request.Member}",
        Operation.AddControl => $"modify add-control {request.ObjectName} {request.Member}",
        Operation.SetFieldProperty => $"modify field-property {request.ObjectName} {request.Member} {request.Property}{(request.Clear ? " --clear" : "")}",
        Operation.SetRelationProperty => $"modify relation-property {request.ObjectName} {request.Member} {request.Property}{(request.Clear ? " --clear" : "")}",
        Operation.SetDeleteActionProperty => $"modify delete-action-property {request.ObjectName} {request.Member} {request.Property}{(request.Clear ? " --clear" : "")}",
        Operation.SetIndexProperty => $"modify index-property {request.ObjectName} {request.Member} {request.Property}{(request.Clear ? " --clear" : "")}",
        Operation.SetEnumValueProperty => $"modify enum-value-property {request.ObjectName} {request.Member} {request.Property}{(request.Clear ? " --clear" : "")}",
        Operation.AddDataSource => $"modify add-data-source {request.ObjectName} {request.Member}",
        Operation.SetControlProperty => $"modify control-property {request.ObjectName} {request.Member} {request.Property}",
        Operation.SetDataSourceProperty => $"modify datasource-property {request.ObjectName} {request.Member} {request.Property}",
        Operation.RenameControl => $"modify rename-control {request.ObjectName} {request.Member} --new-name {request.NewName}",
        Operation.SetDataSourceFieldProperty =>
            $"modify data-source-field-property {request.ObjectName} {request.DataSource} {request.Member} {request.Property}",
        Operation.AddMenuElement => $"modify add-menu-element {request.ObjectName} {request.Member}",
        Operation.MoveControl => $"modify move-control {request.ObjectName} {request.Member}",
        Operation.AddMethod or Operation.SetMethod or Operation.RemoveMethod
            when request.Batch is not { Count: > 0 } => $"modify {CommandNameFor(request.Operation)} {kind} {request.ObjectName} {request.Member}",
        _ => $"modify {kind} {request.ObjectName}",
    };

    // ---------------------------------------------------------------------- helpers

    private static string? ResolveModel(string kind, string name, MetadataRepository? repo)
    {
        if (repo is null) return null;
        try
        {
            return kind switch
            {
                "class" => repo.GetClassDetails(name)?.Class.Model,
                "table" => repo.GetTableDetails(name)?.Table.Model,
                "edt" => repo.GetEdt(name)?.Model,
                "enum" => repo.GetEnum(name)?.Enum.Model,
                "form" => repo.GetForm(name)?.Form.Model,
                "dataentityview" => DataEntityModel(repo, name),
                "securityprivilege" => repo.GetSecurityPrivilege(name)?.Model,
                "securityduty" => repo.GetSecurityDuty(name)?.Model,
                "securityrole" => repo.GetSecurityRole(name)?.Model,
                "service" => repo.GetService(name)?.Service.Model,
                "servicegroup" => repo.GetServiceGroup(name)?.Group.Model,
                _ => null,
            } ?? ModelOnDisk(kind, name);
        }
        catch { return ModelOnDisk(kind, name); }
    }

    /// <summary>
    /// The model whose folder holds <c>&lt;AOT folder of kind&gt;\&lt;name&gt;.xml</c>, searched in the
    /// model roots, custom-model roots first. Null when no model has the file.
    /// </summary>
    /// <remarks>
    /// Menus are not in the index at all, and the index lags a write it did not refresh (an object
    /// written by another tool, or a kind the index does not read): <c>modify property
    /// securityprivilege</c> answered "not found in the SQLite index" for a privilege
    /// <c>generate entity</c> had just written, and worked only with <c>--model</c>.
    /// </remarks>
    private static string? ModelOnDisk(string kind, string name)
    {
        var folder = ObjectTypeRegistry.Find(kind)?.AotSubfolder;
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(name)) return null;
        foreach (var root in D365FoSettings.FromEnvironment().ModelRoots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var package in Directory.EnumerateDirectories(root))
            {
                IEnumerable<string> models;
                try { models = Directory.EnumerateDirectories(package); }
                catch { continue; }
                foreach (var model in models)
                {
                    if (File.Exists(Path.Combine(model, folder, name + ".xml")))
                        return Path.GetFileName(model);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="table"/> has a field named <paramref name="field"/> (case ignored):
    /// from its file when one is found, else from the index; null when neither knows the table.
    /// </summary>
    internal static bool? StagingHasField(string table, string field, MetadataRepository? repo)
    {
        string? path = null;
        try { path = repo?.GetTableDetails(table)?.Table.SourcePath; } catch { /* the file search decides */ }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            var model = ModelOnDisk("table", table);
            if (model is not null)
                path = IndexSync.FindModelDir(D365FoSettings.FromEnvironment().ModelRoots, model) is { } dir
                    ? Path.Combine(dir, "AxTable", table + ".xml") : null;
        }
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                var fieldsEl = XDocument.Load(path).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fields");
                return fieldsEl?.Elements().Any(f => string.Equals(
                    f.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value, field, StringComparison.OrdinalIgnoreCase)) ?? false;
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException) { }
        }
        try
        {
            var details = repo?.GetTableDetails(table);
            if (details is not null) return details.Fields.Any(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));
        }
        catch { }
        return null;
    }

    private static string? LocalValue(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    private static string NotFoundCodeFor(string kind) => kind switch
    {
        "class" => D365FoErrorCodes.ClassNotFound,
        "table" => D365FoErrorCodes.TableNotFound,
        "edt" => D365FoErrorCodes.EdtNotFound,
        "enum" => D365FoErrorCodes.EnumNotFound,
        "form" => D365FoErrorCodes.FormNotFound,
        "dataentityview" => D365FoErrorCodes.EntityNotFound,
        _ => "NOT_FOUND",
    };
}
