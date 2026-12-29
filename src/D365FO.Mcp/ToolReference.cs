using D365FO.Core;

namespace D365FO.Mcp;

/// <summary>
/// Per-kind detail for the MCP tools whose one flat schema serves many shapes of call:
/// <c>generate_object</c> (one shape per <c>objectType</c>) and <c>modify_object</c> (one per
/// <c>action</c>). Served by <c>get_knowledge(kind=tool, topic=&lt;tool&gt;, section=&lt;key&gt;)</c>.
/// </summary>
/// <remarks>
/// A host injects every tool description into the model's context on every turn. These two
/// descriptions had grown to carry every objectType's and every action's options, value formats
/// and caveats — about 12 400 characters, a fifth of the whole <c>tools/list</c>, paid on turns
/// that generate or modify nothing. The descriptions now name every objectType and action and say
/// how to fetch the rest; the rest lives here, one section per key, so an agent pays for the one
/// kind it is about to use. <c>ToolReferenceTests</c> fails if an objectType, an action or a
/// schema property stops being reachable through this route.
/// </remarks>
public static class ToolReference
{
    /// <summary>One retrievable slice of a tool's reference.</summary>
    /// <param name="Keys">The <c>section</c> values that select it: an objectType, an action, or a topic name.</param>
    /// <param name="Text">The detail, written for the agent about to make the call.</param>
    public sealed record Section(string[] Keys, string Text);

    /// <summary>The section every <c>generate_object</c> answer carries alongside the one asked for.</summary>
    public const string CommonKey = "common";

    private static readonly Section[] GenerateObject =
    [
        new([CommonKey],
            "Every objectType that WRITES runs the same grounding gate the CLI runs: the generated X++ is proved "
            + "against the index and checked by the offline BP validator, findings come back in `grounding`, and "
            + "under D365FO_GROUNDING_ENFORCE=true a write needs a valid `groundingToken` (from `prepare`, bound to "
            + "this object) and is refused when an identifier cannot be proved. Two families share this one tool:\n"
            + "• WRITE to disk — table, class, coc, form. Requires `installTo` (model name — resolves the path from "
            + "the configured packages paths) or `out` (explicit path). `overwrite` replaces an existing file.\n"
            + "• XML-only, no file written (cloud/Linux friendly) — every other objectType. The XML comes back in "
            + "the result for you to place."),
        new(["table"],
            "Pattern-aware. `name`, `label`, `fields` \"<name>:<edt>[:mandatory]\", `pattern` "
            + "main|transaction|parameter|group|reference|miscellaneous. Writes to disk."),
        new(["class"],
            "`name`, `extends`, `nonFinal`, `access` public|internal, `abstract`, `summary` doc comment, "
            + "`attributes`, `members` member variables. Writes to disk."),
        new(["coc"],
            "`target` + `methods`; each wrapper copies the target's declaration, and a target that is internal, "
            + "private, Hookable/Wrappable(false) or unreadable is refused. `name` or `suffix` names the class "
            + "<target>_<suffix>_Class_Extension, default <target>_Extension. `allowStub` writes an unchecked stub "
            + "when the declaration cannot be read. `targetKind` class|table|form|data-entity|view|map, default "
            + "detected — a class or table wins over a same-named form. Writes to disk."),
        new(["form"],
            "`name`, `table`, `pattern` SimpleList|SimpleListDetails|DetailsMaster|DetailsTransaction|"
            + "TaskParentChild|Dialog|TableOfContents|Lookup|ListPage|Workspace, `caption`, `fields`, `linesTable` and "
            + "`linesFields` (lines grid of DetailsTransaction and TaskParentChild; TaskParentChild needs `linesTable`). "
            + "Writes to disk. The "
            + "form-pattern rules it is checked against: object_patterns(domain=form)."),
        new(["edt"], "XML-only. `name`, `extends`, `label`, `size`."),
        new(["enum"], "XML-only. `name`, `label`, `values`."),
        new(["query"], "XML-only. `name`, `rootTable` (required), `label`."),
        new(["sysoperation"],
            "XML-only. `name`, `executionMode` (default Synchronous). Returns Contract+Service+Controller."),
        new(["business-event"], "XML-only. `name`, `contractName`, `category` (default Custom)."),
        new(["runbase"], "XML-only. `name`, `batch`."),
        new(["security-policy"], "XML-only. `name`, `constrainedTable` (required), `policyQuery`."),
        new(["menu-item"],
            "XML-only. `name`, `objectName` (required), `menuKind` Display|Action|Output (default Display), "
            + "`objectTypeTarget` Form|Class|Report|Query (default Form), `label`, `neededPermission`."),
        new(["privilege"],
            "XML-only. `name`, then `entryPoint` + `entryKind`, or `dataEntity`. `access` "
            + "Read|Update|Create|Correct|Delete. `entryKind` ServiceOperation takes the service in `entryPoint`, needs "
            + "`entryMethod` (the operation) and defaults to `access` Invoke. `dataEntityAccess` view | maintain | a level | a list such as Read,Update. `dataEntityMethods` = entity "
            + "methods (OData actions) to grant Invoke on, by X++ method name, \"*\" = every action the entity has. "
            + "`label`."),
        new(["duty"], "XML-only. `name`, `privileges`, `label`."),
        new(["role"], "XML-only. `name`, `duties`, `privileges`, `label`."),
        new(["entity"],
            "XML-only. `name`, `table` (required), `fields` \"<entityField>[:<tableField>]\", `entityCategory`."),
        new(["extension"],
            "XML-only. `extensionKind` table|form|edt|enum|view|query|dataEntityView|map|menu|menuItemDisplay|"
            + "menuItemAction|menuItemOutput, `target`, `suffix` (default D365FO_EXTENSION_SUFFIX, else Extension). "
            + "A menu item extension carries `propertyModifications` "
            + "\"<Member>=<Value>\" (Object, Label, HelpText, …), each checked against the base menu item type. "
            + "A menu extension takes the menu spellings — `submenus`, `items` \"[<parent>/]<menuItem>\" where "
            + "<parent> is a new submenu or an existing element of the base menu, `tiles`, `menuRefs`, "
            + "`inContentArea`, `position` Begin|End|AfterItem, `after`."),
        new(["event-handler"],
            "XML-only. `name`, `sourceKind` Form|FormDataSource|FormControl|Table|Class, `sourceObject`, `event` "
            + "(all required), `method` (default OnEvent)."),
        new(["view"],
            "XML-only. `name`, `query` — a view projects an AxQuery — plus `fields` "
            + "\"<name>:<dataSource>[:<dataField>]\" and `computed` \"<name>:<viewMethod>:<type>\", `label`, "
            + "`configurationKey`."),
        new(["map"],
            "XML-only. `name`, `fields` \"<name>:<edt>[:<label>]\", `mapTo` "
            + "\"<table>[:<mapField>=<tableField>,…]\", `label`."),
        new(["systest"],
            "XML-only. `name`, `targetClass` or `targetTable`, `methods`, `dataAreaId`, `atl` — the scaffold fails "
            + "on purpose so the first run is red."),
        new(["migration-script"],
            "XML-only. `name`, `sourceTable`, `targetTable`, `mode` insert|update|upsert, `batchSize`."),
        new(["custom-service"],
            "XML-only. `name`, `className`, `externalName`, `groupName`, `operationSpecs` "
            + "\"<name>[:<returnType>]\", `contractParam`, `subscriberAccess` Unset|NoAccess|Invoke for every "
            + "operation. Returns class + AxService + AxServiceGroup."),
        new(["number-sequence"],
            "XML-only. `name` is the module, `edt`, `edtLabel` (the EDT's label), `scope` company|shared "
            + "(default company), `table` to also get the form handler."),
        new(["workflow"],
            "XML-only. `name`, `table`, `approvalName`, `taskName`, `category`, `documentMenuItem`, "
            + "`submitMenuItem`, `documentClass`, `query`."),
        new(["report"],
            "XML-only. The whole SSRS stack — AxReport + DP + contract + TmpTable + controller. `name`, "
            + "`dpClass`, `tmpTable`, `datasetName`, `caption`, `fields`, `parameters` \"<name>[:<dataType>]\", "
            + "`preProcess`, `controllerType` standard|print-mgmt, `uiBuilder`. The RDL design is authored in "
            + "Visual Studio — nothing here produces it."),
        new(["report-extension"],
            "XML-only. `pattern` dataset|custom-design|menu-redirect, with `dpClass`+`tmpTable`, or "
            + "`report`+`design`, or `controller`+`report`+`design`. `suffix` names the extension class "
            + "(default D365FO_EXTENSION_SUFFIX, else Extension). dataset: `datasetAccessor` is the DP's dataset accessor method — read it off "
            + "the DP, never derive it from the temp-table name. With it you get the bulk PostHandlerFor shape, "
            + "without it the per-row DataEventHandler. custom-design: `baseController` is the controller base "
            + "class (default SrsReportRunController), `documentType` the PrintMgmtDocumentType value to resolve "
            + "to your design (omitted = no print-management handler)."),
        new(["find-methods"],
            "XML-only. `table` (or `name`) — static find/exists/findRecId keyed on its unique index. Returns "
            + "method bodies to merge, not a document. `keys` are explicit key fields in order (overrides index "
            + "detection), `noExists` skips the existence check, `noFindRecId` skips findRecId, `existName` is "
            + "exist (default) or exists, `var` the local buffer variable name."),
        new(["table-relation"],
            "XML-only. `table` (or `name`), `fields` — AxTableRelation fragments derived from the EDTs the "
            + "fields use (or the EDTs those extend), marked EDTRelation=Yes with the field's EDT as SourceEDT. "
            + "`notMigrated` lists fields whose existing relation lacks those marks; fields with "
            + "IgnoreEDTRelation=Yes are skipped."),
        new(["form-clone"],
            "XML-only. `name`, `from` an indexed form name or an XML path, `rebind` \"<OldTable>=<NewTable>\" "
            + "also drops datasource fields the new table lacks and reports controls bound to them "
            + "(`removeStaleControls: true` removes them and their override methods), `caption` sets the design "
            + "caption. A quick filter default column the clone does not have is moved to the grid's first column."),
        new(["datasource-method", "control-method"],
            "XML-only. `form` (or `name`) plus `dataSource` (datasource-method) or `control` (control-method). "
            + "Omit `method` to list what is overridable, pass it to get the whole form back with the method "
            + "injected. `returnType` is the X++ return type for a method not in the built-in catalog, `body` the "
            + "X++ statements (omitted: a stub that returns super())."),
        new(["configuration-key"],
            "XML-only. `name`, `label`, `parentKey`, `licenseCode`, `description`, `disabledByDefault` "
            + "(EnabledByDefault=No)."),
        new(["form-part"], "XML-only. `name`, `form`, `caption`."),
        new(["label-file"],
            "XML-only. `name` is the label file id, `language`, `model`, `entries` \"<Key>=<Text>\". Returns the "
            + "manifest plus the content to write beside it."),
        new(["menu"],
            "XML-only. `name`, `label`, `submenus` \"<name>[:<label>]\", `items` "
            + "\"[<submenu>/]<menuItem>[:Action|Output]\", `tiles`, `menuRefs`, `inContentArea`, `setCompany`, "
            + "`configurationKey`."),
        new(["resource"],
            "XML-only. `name`, `fileName`, `model`, `resourceType`, `label`. The content file is yours to place."),
        new(["skill"],
            "WRITES (`installTo` or `out`). `name` is the element name. `instructions` the whole SKILL.md (front "
            + "matter: `name` lowercase letters, digits and hyphens, `description`, optional `fno-is-listed` and "
            + "`metadata.version` MAJOR.MINOR.PATCH) or `instructionsFile` an absolute path to it. `resources` "
            + "[{relativePath, content}] written into the skill folder and listed on the element. `featureClass` an "
            + "IFeature class gating the skill. `model`/`package` for the Instructions path when `out` is not inside "
            + "<package>/<model>/AxSkill/. A SKILL.md the skill sync would refuse is refused before anything is written. "
            + "Journaled: undo_last_modification removes the element and its SKILL.md folder."),
        new(["tile"],
            "XML-only. `name`, `tileType` Standard|Count|KPI|Link and the target it implies — `menuItem` for "
            + "Standard/Count (`menuItemType` Display|Action|Output), `kpi` for KPI, `url` for Link. Plus "
            + "`tileSize` Medium|Wide|ShortWide|Large (`size` is accepted too), `label`, `helpText`, `image`, "
            + "`display`, `query`, `configurationKey`."),
        new(["workflow-category"],
            "XML-only. `name`, `module` — a ModuleAxapta value, required and checked against the index — "
            + "`label`, `helpText`."),
        new(["composite-entity"],
            "XML-only. `name`, `roots` \"<entity>[:<ref>]\" (required), `embedded` "
            + "\"<entity>:<relation>[:<parentRef>]\", `label`, `tags`, `modules` (the module(s) the entity is "
            + "filed under), `entityCategory`."),
        new(["license-code"],
            "XML-only. `name`, `label`, `certificate` (the AxResource holding the certificate's public key .cer, the "
            + "ISV route) or `publicKey` (a number), `licenseGroup` (System, the default, Module, Access, Language, "
            + "Partner, Web), `package`, `licenseType` (Boolean, the default, or Number), `prerequisites` (up to five "
            + "license codes)."),
        new(["macro-dictionary"],
            "XML-only. `name`, `defines` \"<Name>=<Value>\", written to Source as #define.<Name>(<Value>) lines. A "
            + "class constant is usually the better choice for a value used in code."),
        new(["aggregate-measurement"],
            "XML-only. `name`, `measureGroups` \"<Group>:<Table>\", `measures` \"<Group>:<Measure>:<Field>[:<Aggregate>]\" "
            + "(Count when left out, or Sum, Min, Max, DistinctCount, AverageOfChildren, …), `dimensions` "
            + "\"<Group>:<Dimension>:<AggregateDimension>:<Attribute>:<DimensionField>=<GroupField>\", `label`. Each group "
            + "needs a measure. The aggregate dimensions are not indexed, so they are not checked."),
        new(["aggregate-dimension"],
            "XML-only. `name`, `table` (table or view), `attributes` \"<Field>\" or \"<Name>:<Field>[:key]\" (the first "
            + "is the key when none is marked, one key only), `label`."),
        new(["kpi"],
            "XML-only. `name`, `measurement` (the AxAggregateMeasurement), `measureGroup` and `measure` (the value), "
            + "then one goal: `goal` (a number) or `goalMeasure` (+ `goalMeasureGroup`, defaults to `measureGroup`). "
            + "Optional `label`, `helpText`, `scoringPattern` (MoreIsBetter, LessIsBetter, CloserToGoalIsBetter), "
            + "`thresholdType` (Value, Percentage) with `goodThreshold`/`badThreshold`, `refreshFrequency`, `ranges` and "
            + "`goalRanges` \"<Dimension>:<Attribute>=<value>\" or \"<Dimension>:<Attribute>:<offset>\", `trends` "
            + "\"<Dimension>:<Attribute>[:TopTrend|BottomTrend]\". The measurement is not indexed, so its names are not checked."),
        new(["aggregate-entity"],
            "XML-only. `name`, `measurement`, `measures` \"<field>:<group>:<measure>:<edt>\", `dimensions` "
            + "\"<field>:<group>:<dimension>:<attribute>:<edt>\", `label`."),
    ];

    private static readonly Section[] ModifyObject =
    [
        new([CommonKey],
            "Edits go through D365FO.Bridge (Windows VM, requires D365FO_BRIDGE_ENABLED=1). No on-disk fallback: "
            + "fails BRIDGE_REQUIRED when the bridge is unavailable. `action` names the edit — the same ones the "
            + "CLI's `d365fo modify` sub-commands carry. `kind` + `name` address the object, `member` the element "
            + "inside it, `model` is the owning model (resolved via the index when omitted). Every write is "
            + "journaled — revert with undo_last_modification."),
        new(["property"],
            "Set `member` (Label, ConfigurationKey, TableGroup, …) to `value` on any kind; checked against the "
            + "object's AOT contract. A property with child elements is set one child at a time with a dotted "
            + "`member` (`SubscriberAccessLevel.Read` = Allow). `clear: true` instead of `value` removes the "
            + "property, which puts it back to its default."),
        new(["add-field", "remove-field", "rename-field"],
            "A field on table `name`. On add, `type` is the EDT and decides the concrete AxTableField subtype "
            + "(`label`, `mandatory`, `noEdit`, `noEditOnCreate` optional). On rename, `newName`. add-field also "
            + "takes a data entity (`kind` entity): mapped to `dataSource` (`dataField` defaults to `member`, no "
            + "`type`), or `virtual: true` with `type` as the EDT. Position: `after` or `before` another field."),
        new(["field-property"],
            "Set `property` (AllowEdit, AllowEditOnCreate, Mandatory, Visible, HelpText, IgnoreEDTRelation, "
            + "StringSize, Label, …) of table or data entity (`kind` entity) field `member` to `value`, or remove "
            + "it with `clear: true`; checked against the field's AOT contract, NoYes properties take Yes/No."),
        new(["add-index", "remove-index"],
            "An index `member` over `fields` (order is the key order); unique unless `allowDuplicates`, "
            + "`alternateKey` marks it an alternate key."),
        new(["add-relation", "remove-relation"],
            "A foreign key `member` to `relatedTable`.`relatedField`. Add takes `fixed` / `relatedFixed` arrays "
            + "of Field=Value constraints (value an integer or Enum::Value), `cardinality`, `relatedCardinality` "
            + "(default ZeroOne for an optional field), `relationshipType`, `noValidate`. More field pairs: "
            + "`constraints` [\"Field=RelatedField\" or \"Field\"]; `relationName` (default `member`), `onDelete`, "
            + "`foreignKey: true` for an AxTableRelationForeignKey."),
        new(["relation-property"],
            "Set `property` of relation `member` on table `name` (Validate, RelatedTableCardinality, OnDelete, "
            + "EDTRelation, …) or data entity (`kind` entity: Role, RelatedDataEntityRole, …) to `value`, or "
            + "remove it with `clear: true`; checked against the relation's contract."),
        new(["delete-action-property"],
            "Set `property` (Relation, DeleteAction, Table) of delete action `member` on table `name` to `value`, "
            + "or remove it with `clear: true`; checked against the AxTableDeleteAction contract."),
        new(["add-field-group", "remove-field-group"],
            "A field group `member` over `fields` (an existing group takes the missing ones, and `label` sets "
            + "its label: `fields` may then be left out; in a table extension a group of the base table is extended). Position: `after` or `before` — for an existing "
            + "group a field of the group, for a new group another group."),
        new(["add-delete-action", "remove-delete-action"],
            "`relatedTable` governed with `deleteAction` (Cascade | Restricted | CascadeRestricted | None); the "
            + "remove form is addressed by that table. Only on a table of your own model: a table extension has "
            + "no delete actions, so one is refused."),
        new(["add-enum-value", "remove-enum-value"],
            "A value `member` on base enum `name`; numbered after the highest value, or left unnumbered where the "
            + "platform numbers it (UseEnumValue=No, an enum extension)."),
        new(["add-control", "remove-control"],
            "Control `member` of `type` (Grid, Group, TabPage, String, …; leave it out with `dataSource` + "
            + "`dataField` and it follows from the field: CheckBox for NoYes, ComboBox for an enum, Date, Real, …) "
            + "on form `name`, optionally inside `parent` and bound to `dataSource` plus `dataField` or "
            + "`dataMethod` (a display/edit method, `Class.method` for one an extension class adds). Remove takes "
            + "everything nested under it too. A `type` the parent cannot take fails CONTROL_NOT_ALLOWED. "
            + "`properties` {Caption, Text, Style, Pattern, PatternVersion, Command, DataGroup, MenuItemName, …} "
            + "are written on the new control, each checked against the control type's AOT contract. Position: "
            + "`after` or `before` a sibling. Form writes report the form-pattern rules they newly break in "
            + "`warnings`."),
        new(["control-property"],
            "Set `property` of control `member` on form `name` to `value` (Caption, Text, Style, Pattern, "
            + "NeedsRecord, Skip, WidthMode, MenuItemName, …); checked against the control type's AOT contract. "
            + "In a form extension (`extensionSuffix`, or a form outside D365FO_CUSTOM_MODELS) a control of the "
            + "base form takes a control modification: only the properties the platform merges (Visible, Enabled, "
            + "AllowEdit, Label, Caption, Text, HelpText, CountryRegionCodes, NeededPermission, Pattern, …), and "
            + "any other is refused with the list for that control type. An empty `value` empties the property. "
            + "`tile` and `targetName` bind TileButtonControl and FormPartControl extension properties. "
            + "Form writes report the form-pattern rules they newly break in `warnings`."),
        new(["datasource-property"],
            "Set `property` of data source `member` on form `name` to `value` (AllowCreate, AllowDelete, AllowEdit, "
            + "InsertIfEmpty, LinkType, …); checked against the AxFormDataSource contract. Fields and Table are refused."),
        new(["rename-control"],
            "Rename control `member` on form `name` to `newName`. Its override methods, DefaultAction / NewRecordAction / "
            + "LabelAction, quick filter targetControlName / defaultColumnName and formControlStr(Form, Control) "
            + "follow; other X++ mentions are listed in `xppMentions` and a warning."),
        new(["add-data-source"],
            "Datasource `member` over `table` on form `name`, joined with `joinSource` and `linkType` (InnerJoin, "
            + "OuterJoin, Delayed, …). On a data entity (`kind` entity) it joins `table` into the entity's query "
            + "under `joinSource` (default: the root data source): `fields` are the links "
            + "<joinSourceField>=<newField> (required), `linkType` the join mode (InnerJoin default, OuterJoin, "
            + "ExistsJoin, NoExistsJoin), `noEdit` IsReadOnly=Yes."),
        new(["data-source-field-property"],
            "Set `property` (AllowEdit, Enabled, Mandatory, Visible, Skip, AllowAdd) of field `member` of "
            + "datasource `dataSource` on form `name` to `value`; checked against the AOT contract. In a form "
            + "extension this works for a datasource the extension adds. A field of a base-form datasource is "
            + "refused, because the platform has no such modification: set the property on the control instead, "
            + "and ask the user before replacing it with X++."),
        new(["add-query-range", "remove-query-range"],
            "A range on field `member` of query `name`, in `dataSourceName` (optional when the query has one "
            + "datasource). `rangeValue` is the range EXPRESSION, and empty is legal — that is a range whose value "
            + "is set at run time."),
        new(["index-property", "enum-value-property"],
            "Set `property` of index `member` of table `name` (AllowDuplicates, AlternateKey, Enabled, "
            + "ConfigurationKey, IndexType, …), or of value `member` of enum `name` (Label, ConfigurationKey, "
            + "CountryRegionCodes, FeatureClass), to `value`, checked against the AxTableIndex / AxEnumValue "
            + "contract. `clear: true` removes the property instead. An index's Name and Fields, and an enum value's "
            + "Name and Value, are refused. In an extension only what the extension adds can be changed."),
        new(["add-full-text-index", "remove-full-text-index"],
            "Full-text index `member` on table `name`, over `fields` (each must be a field of the table). A table "
            + "has at most one. A table of another model gets it in its extension."),
        new(["add-mapping", "remove-mapping"],
            "Map table `name` to map `member`: `fields` are connections <MapField>=<TableField>. A mapping the "
            + "table already has gets the connections added, and a map field connected again is repointed. "
            + "remove-mapping removes the whole mapping. A table of another model gets it in its extension."),
        new(["add-query-data-source", "remove-query-data-source"],
            "Data source `member` on query `name` (a query of your own model), over `table`. With no data "
            + "sources it is the root. Otherwise it joins under `joinSource` (optional when the query has one root), "
            + "`linkType` InnerJoin (default) | OuterJoin | ExistsJoin | NoExistsJoin. `fields` are links "
            + "<parentField>=<field>, written as AxQuerySimpleDataSourceRelation entries. Without them the join "
            + "uses the table relations (UseRelations=Yes). Removing a data source removes the ones joined under it."),
        new(["add-query-field", "remove-query-field"],
            "Field `member` in the field list of data source `dataSourceName` (optional when the query has one) "
            + "of query `name`. The first listed field turns DynamicFields off, so the data source selects only "
            + "its listed fields. Removing the last one turns it back on."),
        new(["add-entry-point", "remove-entry-point"],
            "Grant/revoke `member` on security privilege `name`, with `entryPointType` (MenuItemDisplay, Form, …) "
            + "and `access` (Read | Update | Create | Correct | Delete | Invoke). For type ServiceOperation, `member` is the "
            + "service, `entryMethod` (required) its operation, and `access` defaults to Invoke, which grants all six "
            + "permissions. To revoke one of several operations of a service, pass `entryMethod`."),
        new(["service-operation-property"],
            "Set `property` of operation `member` on service `name` (`kind` service) to `value`, checked against the "
            + "AxServiceOperation contract: SubscriberAccessLevel (Unset | NoAccess | Invoke), Method, "
            + "EnableIdempotence, OperationalDomain. `clear: true` removes it instead. Name is refused."),
        new(["add-service-operation", "remove-service-operation", "add-group-service", "remove-group-service"],
            "Operation `member` on service `name` (`kind` service), calling `method` of the service class "
            + "(defaults to `member`) with `subscriberAccess` Unset | NoAccess | Invoke, or service `member` in service group `name` (`kind` servicegroup). A method "
            + "the indexed class lacks warns SERVICE_METHOD_NOT_FOUND, a service the index lacks SERVICE_NOT_INDEXED. "
            + "Services have no extension, so a service of another model is changed in place, with a warning."),
        new(["add-privilege", "remove-privilege", "add-duty", "remove-duty"],
            "Put privilege `member` in security duty `name` (`kind` duty) or role (`kind` role), or duty `member` "
            + "in role `name`. A duty or role of another model gets the reference in its extension, and an "
            + "extension cannot remove what the object it extends grants. A name the index does not have is "
            + "written as given, with a NOT_INDEXED warning."),
        new(["add-entity-method-grant", "remove-entity-method-grant"],
            "Grant/revoke Invoke on method `member` of data entity `dataEntity` (an OData action) in security "
            + "privilege `name`. `member` is the X++ method name, not the action name in "
            + "[SysODataActionAttribute]. The entity grant alone does not let a caller invoke an action. When the "
            + "privilege does not grant the entity yet, pass `entityAccess` (view | maintain | Read,Update …) to add that grant too."),
        new(["add-entity-permission"],
            "Grant data entity `dataEntity` in security privilege `name`, or replace the permissions of its grant "
            + "(its method and field grants are kept). `access` view | maintain | one level, cumulative (Update = "
            + "Read, Update) | a list of permissions (Read,Update: the smallest grant an OData action that changes data needs)."),
        new(["add-menu-element"],
            "Element `member` on menu `name` (`kind` menu) of a custom model: `type` SubMenu | MenuItem (default) "
            + "| Tile | MenuReference, `target` the object it opens (defaults to `member`), `menuItemType` Display "
            + "| Action | Output, `parent` a submenu anywhere in the menu, `after` a sibling, `label` for a submenu. "
            + "Another model's menu takes a menu extension instead (generate_object objectType=extension)."),
        new(["move-control"],
            "Move control `member` of form `name` after `after` / before `before` a sibling, or into container "
            + "`parent` (Design for the root)."),
        new(["add-method", "method", "remove-method"],
            "Methods of a class, table, form or data entity in a custom model, meant for `operations`: a test "
            + "class with twenty methods is one call and one write. `member` is the method. `add-method` takes `source`, the whole "
            + "new method (`static` in its signature makes a class method). `method` replaces a method: "
            + "`body` is statements only and keeps the signature, `source` is the whole method. `remove-method` "
            + "takes neither. The reference check knows every method the call adds, in any order and also on "
            + "the other objects of the batch, so they can call each other; an error-severity finding refuses "
            + "the object. `groundingToken` per step when enforcement is on. For one method, `modify_method` does the same."),
        new(["batching", "operations"],
            "`operations: [{operation, member, …}]` applies several edits to the SAME object in one "
            + "read-edit-write — one bridge round trip, one journal entry, and no intermediate state published (a "
            + "table is never briefly on disk carrying a field no index covers). Operation names are the same as "
            + "`action`. Steps inherit `kind`, `name` and `model`; a step that refuses discards the whole batch "
            + "with nothing written. Steps that name their own object (`{kind, object, model?, operation, …}`) "
            + "make it a batch over MANY objects in one call (`kind`/`name` are then optional defaults): each "
            + "object is all-or-nothing, the others still run, and `data.results` has one entry per object "
            + "(BATCH_PARTIAL when some were written and some refused). `dryRun: true` applies every step in "
            + "memory and reports it without writing."),
        new(["extension-fallback", "extension"],
            "When the object's model is not in D365FO_CUSTOM_MODELS the edit is written to the "
            + "<Target>.<Suffix> extension in a custom model instead of the object itself, creating that "
            + "extension if needed, and says so in `warnings`. The suffix is the one the "
            + "model's own extension of the object uses, else D365FO_EXTENSION_SUFFIX, else Extension. Force it "
            + "with `extensionSuffix`, pick the model with `extensionModel` (default: the first configured custom model), or refuse the in-place path "
            + "entirely with `requireExtension`."),
    ];

    /// <summary>Every tool that has a reference, by tool name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Section>> Tools { get; } =
        new Dictionary<string, IReadOnlyList<Section>>(StringComparer.OrdinalIgnoreCase)
        {
            ["generate_object"] = GenerateObject,
            ["modify_object"] = ModifyObject,
        };

    /// <summary>
    /// Answer <c>get_knowledge(kind=tool)</c>. No <paramref name="tool"/>: the tools and their
    /// section keys. A tool without <paramref name="section"/>: the whole reference. A section:
    /// that section plus the tool's <see cref="CommonKey"/> section, which states the rules every
    /// kind of call shares.
    /// </summary>
    public static ToolResult<object> Answer(string? tool, string? section)
    {
        if (string.IsNullOrWhiteSpace(tool))
            return ToolResult<object>.Success(new
            {
                tools = Tools.Select(t => new { tool = t.Key, sections = t.Value.SelectMany(s => s.Keys) }),
            });

        if (!Tools.TryGetValue(tool.Trim(), out var sections))
            return ToolResult<object>.Fail(D365FoErrorCodes.TopicNotFound,
                $"No tool reference for '{tool}'.",
                $"Tools with a reference: {string.Join(", ", Tools.Keys)}. Every other tool's description is complete.");

        if (string.IsNullOrWhiteSpace(section))
            return ToolResult<object>.Success(new { tool, sections = sections.Select(Render) });

        var wanted = section.Trim();
        var hit = sections.FirstOrDefault(s => s.Keys.Contains(wanted, StringComparer.OrdinalIgnoreCase));
        if (hit is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.TopicNotFound,
                $"The {tool} reference has no section '{section}'.",
                $"Sections: {string.Join(", ", sections.SelectMany(s => s.Keys))}.");

        var common = sections.FirstOrDefault(s => s.Keys.Contains(CommonKey, StringComparer.Ordinal));
        var answer = common is null || ReferenceEquals(common, hit) ? new[] { hit } : new[] { hit, common };
        return ToolResult<object>.Success(new { tool, sections = answer.Select(Render) });
    }

    private static object Render(Section s) => new { section = string.Join(" / ", s.Keys), text = s.Text };
}
