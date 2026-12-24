-- D365FO metadata index schema (v1)
-- Mirrors SQLite layout used by the upstream MCP server so both
-- D365FO.Cli and D365FO.Mcp can read the same artifact.
--
-- NOTE: per-connection PRAGMAs (foreign_keys, journal_mode) are applied by
-- MetadataRepository.Open() at connection acquisition time, not here. Mixing
-- them into the schema script causes issues when the script is run inside a
-- transaction (journal_mode is ignored silently inside transactions).

CREATE TABLE IF NOT EXISTS SchemaVersion (
    Version     INTEGER PRIMARY KEY,
    AppliedUtc  TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS Models (
    ModelId             INTEGER PRIMARY KEY AUTOINCREMENT,
    Name                TEXT NOT NULL UNIQUE,
    Publisher           TEXT,
    Layer               TEXT,
    IsCustom            INTEGER NOT NULL DEFAULT 0,
    LastExtractedUtc    TEXT,
    SourceFingerprint   TEXT,
    -- v20: which of the model's method bodies are in MethodSourceFts (SourceIndexLevel):
    -- 0 none, 1 classes and tables, 2 classes, tables and forms. A re-extract that names
    -- neither --index-source nor --no-index-source keeps the model indexed.
    SourceIndexed       INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS Tables (
    TableId                 INTEGER PRIMARY KEY AUTOINCREMENT,
    Name                    TEXT NOT NULL,
    ModelId                 INTEGER NOT NULL,
    Label                   TEXT,
    SourcePath              TEXT,
    SaveDataPerCompany      TEXT,
    CacheLookup             TEXT,
    OccEnabled              INTEGER NOT NULL DEFAULT 0,
    ValidTimeStateFieldType TEXT,
    TableExtends            TEXT,
    AOSAuthorization        TEXT,
    FormRef                 TEXT,
    ListPageRef             TEXT,
    SystemTable             INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Tables_Name ON Tables(Name);

CREATE TABLE IF NOT EXISTS TableFields (
    FieldId     INTEGER PRIMARY KEY AUTOINCREMENT,
    TableId     INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    Type        TEXT,
    EdtName     TEXT,
    Label       TEXT,
    Mandatory   INTEGER NOT NULL DEFAULT 0,
    EnumType    TEXT,      -- v25: AxTableFieldEnum's enum
    FOREIGN KEY (TableId) REFERENCES Tables(TableId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_TableFields_TableId ON TableFields(TableId);

CREATE TABLE IF NOT EXISTS Classes (
    ClassId                 INTEGER PRIMARY KEY AUTOINCREMENT,
    Name                    TEXT NOT NULL,
    ModelId                 INTEGER NOT NULL,
    ExtendsName             TEXT,
    IsAbstract              INTEGER NOT NULL DEFAULT 0,
    IsFinal                 INTEGER NOT NULL DEFAULT 0,
    SourcePath              TEXT,
    IsRunBaseBatch          INTEGER NOT NULL DEFAULT 0,
    HasCanGoBatch           INTEGER NOT NULL DEFAULT 0,
    HasPublicInstanceFields INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Classes_Name ON Classes(Name);

CREATE TABLE IF NOT EXISTS Methods (
    MethodId                    INTEGER PRIMARY KEY AUTOINCREMENT,
    ClassId                     INTEGER NOT NULL,
    Name                        TEXT NOT NULL,
    Signature                   TEXT,
    IsStatic                    INTEGER NOT NULL DEFAULT 0,
    ReturnType                  TEXT,
    HasDocComment               INTEGER NOT NULL DEFAULT 0,
    HasTodayCall                INTEGER NOT NULL DEFAULT 0,
    HasDoInsertOrUpdate         INTEGER NOT NULL DEFAULT 0,
    HasInsertInLoop             INTEGER NOT NULL DEFAULT 0,
    HasNestedSelect             INTEGER NOT NULL DEFAULT 0,
    HasForceLiterals            INTEGER NOT NULL DEFAULT 0,
    HasForUpdateWithoutUpdate   INTEGER NOT NULL DEFAULT 0,
    HasTryCatchInTts            INTEGER NOT NULL DEFAULT 0,
    HasEmptyLoop                INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (ClassId) REFERENCES Classes(ClassId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_Methods_ClassId_Name ON Methods(ClassId, Name);

CREATE TABLE IF NOT EXISTS CocExtensions (
    CocId           INTEGER PRIMARY KEY AUTOINCREMENT,
    TargetClass     TEXT NOT NULL,
    TargetMethod    TEXT,           -- v30: null on the one row of an extension class with no method
    ExtensionClass  TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    TargetKind      TEXT,           -- v29: class, table, form, formdatasource, formcontrol, ...
    TargetElement   TEXT,           -- v29: the data source / control the extension targets
    Wraps           INTEGER,        -- v30: 1 = calls next (wrapper), 0 = added method or no method
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Coc_Target ON CocExtensions(TargetClass, TargetMethod);

CREATE TABLE IF NOT EXISTS Edts (
    EdtId           INTEGER PRIMARY KEY AUTOINCREMENT,
    Name            TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    ExtendsName     TEXT,
    BaseType        TEXT,
    Label           TEXT,
    StringSize      INTEGER,
    ReferenceTable  TEXT,
    FormHelp        TEXT,
    AnalysisUsage   TEXT,
    EnumType        TEXT,
    ReferenceField  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Edts_Name ON Edts(Name);
-- Case-insensitive twin for EdtSuggester's exact-name lookup. A COLLATE NOCASE
-- comparison cannot use the BINARY index above, so without this every exact
-- lookup scans Edts (~25k rows on a full AOT).
CREATE INDEX IF NOT EXISTS IX_Edts_Name_NoCase ON Edts(Name COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS Enums (
    EnumId      INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    ModelId     INTEGER NOT NULL,
    Label       TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Enums_Name ON Enums(Name);

CREATE TABLE IF NOT EXISTS EnumValues (
    EnumValueId INTEGER PRIMARY KEY AUTOINCREMENT,
    EnumId      INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    Value       INTEGER,
    Label       TEXT,
    FOREIGN KEY (EnumId) REFERENCES Enums(EnumId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_EnumValues_EnumId ON EnumValues(EnumId);

CREATE TABLE IF NOT EXISTS Labels (
    LabelId     INTEGER PRIMARY KEY AUTOINCREMENT,
    LabelFile   TEXT NOT NULL,
    Language    TEXT NOT NULL,
    Key         TEXT NOT NULL,
    Value       TEXT
);
CREATE INDEX IF NOT EXISTS IX_Labels_Key ON Labels(LabelFile, Language, Key);
CREATE INDEX IF NOT EXISTS IX_Labels_Value ON Labels(Value);

-- v17: where each indexed .label.txt physically lives, so label search/resolve
-- can confirm a hit against the disk before recommending it. The index is a
-- snapshot that is never invalidated on delete or rollback; a label row left
-- behind by a rolled-back session reads as reusable and the failure only
-- surfaces at build time as BPErrorUnknownLabel. Empty on databases extracted
-- before v17 — the disk check then honestly reports "could not verify".
CREATE TABLE IF NOT EXISTS LabelFiles (
    LabelFileId INTEGER PRIMARY KEY AUTOINCREMENT,
    LabelFile   TEXT NOT NULL,
    Language    TEXT NOT NULL,
    SourcePath  TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_LabelFiles_File ON LabelFiles(LabelFile, Language);

-- v28: the label tokens each XML file of a source-indexed model uses, as `labels audit` reads
-- them (every property whose value is one token, and string literals in X++), with the file's
-- size and write time at the read. The audit takes a file's uses from here while both still
-- match and reads the file again otherwise, so a stale row is never trusted.
CREATE TABLE IF NOT EXISTS LabelUseFiles (
    FileId            INTEGER PRIMARY KEY AUTOINCREMENT,
    ModelId           INTEGER NOT NULL,
    Path              TEXT NOT NULL,
    LastWriteUtcTicks INTEGER NOT NULL,
    Length            INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_LabelUseFiles_Model ON LabelUseFiles(ModelId);
CREATE TABLE IF NOT EXISTS LabelUses (
    FileId     INTEGER NOT NULL,
    Seq        INTEGER NOT NULL,
    Token      TEXT NOT NULL,
    Kind       TEXT NOT NULL,
    ObjectName TEXT NOT NULL,
    Element    TEXT,
    Property   TEXT NOT NULL,
    Method     TEXT,
    FOREIGN KEY (FileId) REFERENCES LabelUseFiles(FileId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_LabelUses_File ON LabelUses(FileId, Seq);

CREATE TABLE IF NOT EXISTS MenuItems (
    MenuItemId  INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Kind        TEXT NOT NULL,       -- Display/Action/Output
    Object      TEXT,
    ObjectType  TEXT,                -- Form/Class/Report/Job
    Label       TEXT,
    ModelId     INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_MenuItems_Name ON MenuItems(Name);

CREATE TABLE IF NOT EXISTS Relations (
    RelationId      INTEGER PRIMARY KEY AUTOINCREMENT,
    FromTable       TEXT NOT NULL,
    ToTable         TEXT NOT NULL,
    Cardinality     TEXT,
    RelationName    TEXT,
    OnDelete        TEXT         -- v32: None, Cascade, Restricted, CascadeRestricted
);
CREATE INDEX IF NOT EXISTS IX_Relations_From ON Relations(FromTable);
CREATE INDEX IF NOT EXISTS IX_Relations_To   ON Relations(ToTable);

CREATE TABLE IF NOT EXISTS SecurityRoles (
    RoleId      INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Label       TEXT,
    ModelId     INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE TABLE IF NOT EXISTS SecurityMap (
    MapId       INTEGER PRIMARY KEY AUTOINCREMENT,
    Role        TEXT NOT NULL,
    Duty        TEXT,
    Privilege   TEXT,
    EntryPoint  TEXT,
    ObjectName  TEXT,
    ObjectType  TEXT
);
CREATE INDEX IF NOT EXISTS IX_Sec_Object ON SecurityMap(ObjectName, ObjectType);

-- v3 additions -----------------------------------------------------------

CREATE TABLE IF NOT EXISTS TableMethods (
    Id                          INTEGER PRIMARY KEY AUTOINCREMENT,
    TableId                     INTEGER NOT NULL,
    Name                        TEXT NOT NULL,
    Signature                   TEXT,
    IsStatic                    INTEGER NOT NULL DEFAULT 0,
    ReturnType                  TEXT,
    HasDocComment               INTEGER NOT NULL DEFAULT 0,
    HasTodayCall                INTEGER NOT NULL DEFAULT 0,
    HasDoInsertOrUpdate         INTEGER NOT NULL DEFAULT 0,
    IsEmptyOverride             INTEGER NOT NULL DEFAULT 0,
    HasInsertInLoop             INTEGER NOT NULL DEFAULT 0,
    HasNestedSelect             INTEGER NOT NULL DEFAULT 0,
    HasForceLiterals            INTEGER NOT NULL DEFAULT 0,
    HasTryCatchInTts            INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (TableId) REFERENCES Tables(TableId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_TableMethods_TableId ON TableMethods(TableId, Name);

CREATE TABLE IF NOT EXISTS TableIndexes (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    TableId         INTEGER NOT NULL,
    Name            TEXT NOT NULL,
    AllowDuplicates INTEGER NOT NULL DEFAULT 1,
    AlternateKey    INTEGER NOT NULL DEFAULT 0,
    FieldsCsv       TEXT,
    FOREIGN KEY (TableId) REFERENCES Tables(TableId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS TableDeleteActions (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    TableId         INTEGER NOT NULL,
    Name            TEXT,
    RelatedTable    TEXT NOT NULL,
    DeleteAction    TEXT,
    FOREIGN KEY (TableId) REFERENCES Tables(TableId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS Forms (
    FormId          INTEGER PRIMARY KEY AUTOINCREMENT,
    Name            TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    SourcePath      TEXT,
    Pattern         TEXT,        -- v8: <Design><Pattern>SimpleList</Pattern>
    PatternVersion  TEXT,        -- v8: <Design><PatternVersion>1.1</PatternVersion>
    Style           TEXT,        -- v8: <Design><Style>...</Style>
    TitleDataSource TEXT,        -- v8: <Design><TitleDataSource>...
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Forms_Name ON Forms(Name);
CREATE INDEX IF NOT EXISTS IX_Forms_Pattern ON Forms(Pattern);

CREATE TABLE IF NOT EXISTS FormDataSources (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    FormId      INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    TableName   TEXT,
    OrderIndex  INTEGER NOT NULL DEFAULT 0,    -- v8: 0 = first / driving datasource
    JoinSource  TEXT,                          -- v8: parent datasource for inner-joins
    FOREIGN KEY (FormId) REFERENCES Forms(FormId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_FormDs_Table ON FormDataSources(TableName);

-- Generic object extensions (TableExtension / FormExtension / EdtExtension /
-- EnumExtension / ViewExtension / MapExtension). Lets callers query
-- "which extensions touch CustTable?" regardless of artifact kind.
CREATE TABLE IF NOT EXISTS ObjectExtensions (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    Kind            TEXT NOT NULL,    -- Table/Form/Edt/Enum/View/Map/Menu/Query/DataEntityView/MenuItemDisplay|Action|Output/WorkflowTemplate|Approval|Task
    TargetName      TEXT NOT NULL,
    ExtensionName   TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    SourcePath      TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ObjExt_Target ON ObjectExtensions(Kind, TargetName);

CREATE TABLE IF NOT EXISTS ClassAttributes (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    ClassId         INTEGER NOT NULL,
    MethodName      TEXT,         -- NULL = on the class itself
    AttributeName   TEXT NOT NULL,
    RawArgs         TEXT,
    FOREIGN KEY (ClassId) REFERENCES Classes(ClassId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_ClsAttr_Name ON ClassAttributes(AttributeName);

CREATE TABLE IF NOT EXISTS EventSubscribers (
    Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    SubscriberClass     TEXT NOT NULL,
    SubscriberMethod    TEXT NOT NULL,
    SourceKind          TEXT NOT NULL,    -- Form/FormDataSource/FormControl/Table/DataEvent/Delegate
    SourceObject        TEXT NOT NULL,    -- form/table/class name
    SourceMember        TEXT,             -- datasource / control / delegate method
    EventType           TEXT,             -- Initialized / Clicked / Inserting / ...
    ModelId             INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_EvtSub_Source ON EventSubscribers(SourceKind, SourceObject);

CREATE TABLE IF NOT EXISTS SecurityDuties (
    DutyId      INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Label       TEXT,
    ModelId     INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_SecDuty_Name ON SecurityDuties(Name);

CREATE TABLE IF NOT EXISTS SecurityPrivileges (
    PrivilegeId INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Label       TEXT,
    ModelId     INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_SecPriv_Name ON SecurityPrivileges(Name);

CREATE TABLE IF NOT EXISTS SecurityRoleDuties (
    Role    TEXT NOT NULL,
    Duty    TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SecRoleDuty ON SecurityRoleDuties(Role);

CREATE TABLE IF NOT EXISTS SecurityDutyPrivileges (
    Duty        TEXT NOT NULL,
    Privilege   TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SecDutyPriv ON SecurityDutyPrivileges(Duty);

CREATE TABLE IF NOT EXISTS SecurityRolePrivileges (
    Role        TEXT NOT NULL,
    Privilege   TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SecRolePriv ON SecurityRolePrivileges(Role);

CREATE TABLE IF NOT EXISTS SecurityPrivilegeEntryPoints (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    Privilege       TEXT NOT NULL,
    ObjectName      TEXT NOT NULL,
    ObjectType      TEXT,
    ObjectChild     TEXT,
    AccessLevel     TEXT
);
CREATE INDEX IF NOT EXISTS IX_SecPrivEP_Priv ON SecurityPrivilegeEntryPoints(Privilege);
CREATE INDEX IF NOT EXISTS IX_SecPrivEP_Obj  ON SecurityPrivilegeEntryPoints(ObjectName, ObjectType);

-- v26: what an AxSecurityRoleExtension or AxSecurityDutyExtension adds. TargetKind is Role or
-- Duty, GrantKind is Duty or Privilege. Kept apart from SecurityRoleDuties and
-- SecurityDutyPrivileges because those rows are cleared with the model that owns the role or
-- duty, while an extension belongs to the model that extends it.
CREATE TABLE IF NOT EXISTS SecurityExtensionGrants (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    ExtensionName   TEXT NOT NULL,
    TargetKind      TEXT NOT NULL,
    Target          TEXT NOT NULL,
    GrantKind       TEXT NOT NULL,
    GrantName       TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_SecExtGrant_Grant   ON SecurityExtensionGrants(GrantKind, GrantName COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_SecExtGrant_ModelId ON SecurityExtensionGrants(ModelId);

-- v4 additions -----------------------------------------------------------

CREATE TABLE IF NOT EXISTS Queries (
    QueryId     INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Queries_Name ON Queries(Name);

CREATE TABLE IF NOT EXISTS QueryDataSources (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    QueryId     INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    TableName   TEXT,
    JoinMode    TEXT,
    ParentDs    TEXT,
    FOREIGN KEY (QueryId) REFERENCES Queries(QueryId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_QueryDs_QueryId ON QueryDataSources(QueryId);

CREATE TABLE IF NOT EXISTS Views (
    ViewId      INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    ModelId     INTEGER NOT NULL,
    Label       TEXT,
    QueryName   TEXT,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Views_Name ON Views(Name);

CREATE TABLE IF NOT EXISTS ViewFields (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    ViewId      INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    DataSource  TEXT,
    DataField   TEXT,
    FOREIGN KEY (ViewId) REFERENCES Views(ViewId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS DataEntities (
    EntityId        INTEGER PRIMARY KEY AUTOINCREMENT,
    Name            TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    PublicEntityName TEXT,
    PublicCollectionName TEXT,
    StagingTable    TEXT,
    QueryName       TEXT,
    Label           TEXT,
    SourcePath      TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_DataEntities_Name ON DataEntities(Name);
CREATE INDEX IF NOT EXISTS IX_DataEntities_Public ON DataEntities(PublicEntityName);

CREATE TABLE IF NOT EXISTS DataEntityFields (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    EntityId        INTEGER NOT NULL,
    Name            TEXT NOT NULL,
    DataSource      TEXT,
    DataField       TEXT,
    IsMandatory     INTEGER NOT NULL DEFAULT 0,
    IsReadOnly      INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (EntityId) REFERENCES DataEntities(EntityId) ON DELETE CASCADE
);

-- v25: An entity's own data sources (ViewMetadata/DataSources), nested ones with their parent.
CREATE TABLE IF NOT EXISTS DataEntityDataSources (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    EntityId        INTEGER NOT NULL,
    Name            TEXT NOT NULL,
    TableName       TEXT,
    ParentDs        TEXT,
    FOREIGN KEY (EntityId) REFERENCES DataEntities(EntityId) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_DataEntityDataSources_EntityId ON DataEntityDataSources(EntityId);

CREATE TABLE IF NOT EXISTS Reports (
    ReportId    INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Kind        TEXT,        -- Ssrs / Rdl / Legacy
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Reports_Name ON Reports(Name);

CREATE TABLE IF NOT EXISTS ReportDataSets (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    ReportId    INTEGER NOT NULL,
    Name        TEXT NOT NULL,
    Kind        TEXT,        -- Query / ReportDataProvider / BusinessLogic
    QueryOrClass TEXT,
    FOREIGN KEY (ReportId) REFERENCES Reports(ReportId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS Services (
    ServiceId   INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Class       TEXT,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Services_Name ON Services(Name);

CREATE TABLE IF NOT EXISTS ServiceOperations (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    ServiceId   INTEGER NOT NULL,
    OperationName TEXT NOT NULL,
    MethodName  TEXT,
    FOREIGN KEY (ServiceId) REFERENCES Services(ServiceId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS ServiceGroups (
    GroupId     INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ServiceGroups_Name ON ServiceGroups(Name);

CREATE TABLE IF NOT EXISTS ServiceGroupMembers (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    GroupId     INTEGER NOT NULL,
    ServiceName TEXT NOT NULL,
    FOREIGN KEY (GroupId) REFERENCES ServiceGroups(GroupId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS WorkflowTypes (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Category    TEXT,        -- Approval / Task / Hierarchy
    DocumentClass TEXT,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_WorkflowTypes_Name ON WorkflowTypes(Name);

-- Model-to-model references parsed from Descriptor/*.xml. One row per
-- referenced module; Target is the raw module name as it appears in the
-- descriptor (it may or may not match an indexed Models.Name, e.g. when the
-- reference is to a Microsoft package not present in this extraction).
CREATE TABLE IF NOT EXISTS ModelDependencies (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    ModelId     INTEGER NOT NULL,
    Target      TEXT NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ModelDependencies_Model ON ModelDependencies(ModelId);
CREATE INDEX IF NOT EXISTS IX_ModelDependencies_Target ON ModelDependencies(Target);

-- v6 additions -----------------------------------------------------------
-- Full-text search over labels. Content-linked virtual table + triggers keep
-- LabelFts in lock-step with Labels, so `d365fo search label "customer
-- invoice"` drops from a LIKE scan (hundreds of ms on a real workspace) to a
-- rank-sorted MATCH (tens of ms). After a schema upgrade the caller must run
-- `INSERT INTO LabelFts(LabelFts) VALUES('rebuild')` once to backfill from
-- existing Labels rows — EnsureSchema() takes care of that.

CREATE VIRTUAL TABLE IF NOT EXISTS LabelFts USING fts5(
    Value, Key, LabelFile, Language,
    content='Labels', content_rowid='LabelId',
    tokenize = 'unicode61 remove_diacritics 1'
);

CREATE TRIGGER IF NOT EXISTS Labels_ai AFTER INSERT ON Labels BEGIN
    INSERT INTO LabelFts(rowid, Value, Key, LabelFile, Language)
    VALUES (new.LabelId, new.Value, new.Key, new.LabelFile, new.Language);
END;

CREATE TRIGGER IF NOT EXISTS Labels_ad AFTER DELETE ON Labels BEGIN
    INSERT INTO LabelFts(LabelFts, rowid, Value, Key, LabelFile, Language)
    VALUES ('delete', old.LabelId, old.Value, old.Key, old.LabelFile, old.Language);
END;

CREATE TRIGGER IF NOT EXISTS Labels_au AFTER UPDATE ON Labels BEGIN
    INSERT INTO LabelFts(LabelFts, rowid, Value, Key, LabelFile, Language)
    VALUES ('delete', old.LabelId, old.Value, old.Key, old.LabelFile, old.Language);
    INSERT INTO LabelFts(rowid, Value, Key, LabelFile, Language)
    VALUES (new.LabelId, new.Value, new.Key, new.LabelFile, new.Language);
END;

-- v7 additions -----------------------------------------------------------
-- Per-model fingerprints for content-addressed incremental refresh and an
-- ExtractionRuns audit table for `d365fo stats extract-history`. The columns
-- on Models are also injected via ALTER TABLE in EnsureSchema() so pre-v7
-- databases pick them up without a full rebuild.

CREATE TABLE IF NOT EXISTS ExtractionRuns (
    RunId           INTEGER PRIMARY KEY AUTOINCREMENT,
    StartedUtc      TEXT NOT NULL,
    Model           TEXT NOT NULL,
    ElapsedMs       INTEGER NOT NULL,
    Tables          INTEGER NOT NULL DEFAULT 0,
    Classes         INTEGER NOT NULL DEFAULT 0,
    Edts            INTEGER NOT NULL DEFAULT 0,
    Enums           INTEGER NOT NULL DEFAULT 0,
    Labels          INTEGER NOT NULL DEFAULT 0,
    IsCustom        INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS IX_ExtractionRuns_Model ON ExtractionRuns(Model);
CREATE INDEX IF NOT EXISTS IX_ExtractionRuns_StartedUtc ON ExtractionRuns(StartedUtc);

-- AxMap indexing: Maps are AOT objects that define a shared field layout
-- re-used across multiple tables (e.g. LogisticsPostalAddress pattern).
-- They are referenced in cross-module integration code and often appear in
-- CoC/event-handler targets, so indexing them alongside Tables and Classes
-- is important for accurate `d365fo search` results.

CREATE TABLE IF NOT EXISTS Maps (
    MapId      INTEGER PRIMARY KEY AUTOINCREMENT,
    Name       TEXT NOT NULL,
    ModelId    INTEGER NOT NULL,
    Label      TEXT,
    SourcePath TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Maps_Name ON Maps(Name);

CREATE TABLE IF NOT EXISTS MapFields (
    MapFieldId INTEGER PRIMARY KEY AUTOINCREMENT,
    MapId      INTEGER NOT NULL,
    Name       TEXT NOT NULL,
    Type       TEXT,
    EdtName    TEXT,
    Label      TEXT,
    FOREIGN KEY (MapId) REFERENCES Maps(MapId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS MapTables (
    MapTableId INTEGER PRIMARY KEY AUTOINCREMENT,
    MapId      INTEGER NOT NULL,
    TableName  TEXT NOT NULL,
    FOREIGN KEY (MapId) REFERENCES Maps(MapId) ON DELETE CASCADE
);

-- v11 additions ----------------------------------------------------------

-- Business events: classes extending BusinessEventsBase. Derived from AxClass
-- during extraction; the [BusinessEvents(...)] attribute provides category and
-- contract class name.
CREATE TABLE IF NOT EXISTS BusinessEvents (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    Name            TEXT NOT NULL,
    Category        TEXT,
    ContractClass   TEXT,
    ModelId         INTEGER NOT NULL,
    SourcePath      TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_BusinessEvents_Name     ON BusinessEvents(Name);
CREATE INDEX IF NOT EXISTS IX_BusinessEvents_Category ON BusinessEvents(Category);

-- XDS / AxSecurityPolicy objects restrict row-level data access.
-- ConstrainedTable is the NoYes flag ("the primary table is constrained"), not a table name;
-- the table is PrimaryTable. Enabled / UseNotExistJoin are Yes/No, NULL when the source file
-- omitted them (the provider default applies). ExtractVersion 0 = row predates the full shape.
-- IsEnabled / IsMandatory are legacy columns no longer written.
CREATE TABLE IF NOT EXISTS SecurityPolicies (
    Id               INTEGER PRIMARY KEY AUTOINCREMENT,
    Name             TEXT NOT NULL,
    ConstrainedTable TEXT,
    PolicyQuery      TEXT,
    OperationType    TEXT,
    ContextType      TEXT,
    IsEnabled        INTEGER NOT NULL DEFAULT 1,
    IsMandatory      INTEGER NOT NULL DEFAULT 0,
    ModelId          INTEGER NOT NULL,
    SourcePath       TEXT,
    PrimaryTable     TEXT,
    ContextString    TEXT,
    RoleName         TEXT,
    Enabled          TEXT,
    UseNotExistJoin  TEXT,
    ExtractVersion   INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicies_Name         ON SecurityPolicies(Name);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicies_Table        ON SecurityPolicies(ConstrainedTable);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicies_PrimaryTable ON SecurityPolicies(PrimaryTable);

-- A policy's ConstrainedTables tree, flattened: ParentId is NULL for top-level nodes.
CREATE TABLE IF NOT EXISTS SecurityPolicyConstrainedTables (
    Id            INTEGER PRIMARY KEY AUTOINCREMENT,
    PolicyId      INTEGER NOT NULL,
    ParentId      INTEGER,
    Ordinal       INTEGER NOT NULL,
    Name          TEXT NOT NULL,
    Constrained   TEXT,
    TableRelation TEXT,
    Kind          TEXT,
    FOREIGN KEY (PolicyId) REFERENCES SecurityPolicies(Id)
);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicyConstrainedTables_Policy ON SecurityPolicyConstrainedTables(PolicyId);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicyConstrainedTables_Name   ON SecurityPolicyConstrainedTables(Name);

-- AxConfigurationKey objects gate feature availability.
CREATE TABLE IF NOT EXISTS ConfigurationKeys (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Label       TEXT,
    IsEnabled   INTEGER NOT NULL DEFAULT 1,
    ParentKey   TEXT,
    LicenseCode TEXT,
    ModelId     INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ConfigurationKeys_Name ON ConfigurationKeys(Name);

-- AxTile objects used in workspaces / navigation tile panels.
CREATE TABLE IF NOT EXISTS Tiles (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    Name            TEXT NOT NULL,
    MenuItemName    TEXT,
    MenuItemType    TEXT,
    Label           TEXT,
    TileType        TEXT,
    ModelId         INTEGER NOT NULL,
    SourcePath      TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Tiles_Name ON Tiles(Name);

-- v31: objects the index keeps by name only (Kind: Kpi, AggregateMeasurement,
-- AggregateDimension, LicenseCode, MacroDictionary, Resource). Detail holds the one
-- property a list shows (a KPI's measurement, the tables a measurement reads, …).
CREATE TABLE IF NOT EXISTS AotObjects (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    Kind        TEXT NOT NULL,
    Name        TEXT NOT NULL,
    Label       TEXT,
    Detail      TEXT,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_AotObjects_Name ON AotObjects(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_AotObjects_Model ON AotObjects(ModelId, Kind);

-- AxWorkspace descriptors (navigation workspace declarations, not AxForm).
CREATE TABLE IF NOT EXISTS Workspaces (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    Name        TEXT NOT NULL,
    Label       TEXT,
    ModelId     INTEGER NOT NULL,
    SourcePath  TEXT,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_Workspaces_Name ON Workspaces(Name);

-- v13: Command performance counters (telemetry-free, local only).
CREATE TABLE IF NOT EXISTS CommandTimings (
    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
    Command     TEXT NOT NULL,
    ElapsedMs   INTEGER NOT NULL,
    ExecutedUtc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_CommandTimings_Command ON CommandTimings(Command);

-- v14: Fields added by table extensions. Lets the reference resolver prove
-- `buffer.MyCustomField` when the field lives in an AxTableExtension rather
-- than the base AxTable.
CREATE TABLE IF NOT EXISTS ExtensionFields (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    TargetTable     TEXT NOT NULL,
    Name            TEXT NOT NULL,
    Type            TEXT,
    EdtName         TEXT,
    ExtensionName   TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    EnumType        TEXT,      -- v25: AxTableFieldEnum's enum
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ExtFields_Target ON ExtensionFields(TargetTable, Name);

-- v25: Relations added by table extensions. Kept apart from Relations, which is keyed by the
-- table's own name and cleared when the model that owns the table is re-extracted.
CREATE TABLE IF NOT EXISTS ExtensionRelations (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    TargetTable     TEXT NOT NULL,
    ToTable         TEXT NOT NULL,
    Cardinality     TEXT,
    RelationName    TEXT,
    ExtensionName   TEXT NOT NULL,
    ModelId         INTEGER NOT NULL,
    FOREIGN KEY (ModelId) REFERENCES Models(ModelId)
);
CREATE INDEX IF NOT EXISTS IX_ExtRelations_ModelId ON ExtensionRelations(ModelId);

-- v14: Property statistics mined from STANDARD (non-custom) models during
-- extract. Answers "what does the standard platform set on this node type"
-- so validate-xpp property rules and scaffolder defaults are data-driven
-- instead of opinion-driven. Presence is encoded as the special values
-- '(present)' / '(absent)'; enumerable properties store their actual value.
CREATE TABLE IF NOT EXISTS PropertyStats (
    NodeType    TEXT NOT NULL,
    Property    TEXT NOT NULL,
    Value       TEXT NOT NULL,
    Model       TEXT NOT NULL,
    Count       INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (NodeType, Property, Value, Model)
);
CREATE INDEX IF NOT EXISTS IX_PropStats_NodeProp ON PropertyStats(NodeType, Property);

-- v15: Full-text search over X++ method bodies. OPT-IN — only populated when
-- `index extract --index-source` is passed; an empty table is the default so
-- the DB stays lean for users who don't need code search. This is a *standalone*
-- FTS5 table (not content-linked like LabelFts) because method bodies are not
-- stored in any base table — the canonical source remains the XML on disk and
-- `read`/`find refs` still read bodies from there. The Kind/ObjectName/
-- MethodName/Model/SourcePath columns are UNINDEXED locator metadata so a MATCH
-- on Body can point callers straight at the method without a tokenize cost.
-- Populated/cleared per model inside ApplyExtract.
CREATE VIRTUAL TABLE IF NOT EXISTS MethodSourceFts USING fts5(
    Body,
    Kind        UNINDEXED,
    ObjectName  UNINDEXED,
    MethodName  UNINDEXED,
    Model       UNINDEXED,
    SourcePath  UNINDEXED,
    tokenize = 'unicode61'
);


-- ---------------------------------------------------------------------------
-- v18: indexes for the per-model re-extract path.
--
-- ApplyExtract clears a model's rows before re-inserting them, which is ~40
-- statements of the shape `DELETE FROM X WHERE ModelId=@m` plus a dozen nested
-- `DELETE FROM Child WHERE ParentId IN (SELECT ParentId FROM Parent WHERE
-- ModelId=@m)`. Of the 28 tables carrying ModelId, exactly one was indexed on
-- it, so every one of those statements was a full table scan — over 60k
-- classes, 525k methods and 1.4M labels, repeated for each of ~200 models.
--
-- Measured before this: one model (241 classes, no tables, no labels) took
-- 4.8s extracted on its own and 57s inside a full run. The model had not
-- changed; the database had grown. The cost was O(models x database size),
-- which is why a full extract took about an hour and got slower as it went.
--
-- These are pure additions: no table shape changes, so an existing database
-- picks them up on the next EnsureSchema without a re-extract.
-- ---------------------------------------------------------------------------
CREATE INDEX IF NOT EXISTS IX_Tables_ModelId             ON Tables(ModelId);
CREATE INDEX IF NOT EXISTS IX_Classes_ModelId            ON Classes(ModelId);
CREATE INDEX IF NOT EXISTS IX_CocExtensions_ModelId      ON CocExtensions(ModelId);
CREATE INDEX IF NOT EXISTS IX_Edts_ModelId               ON Edts(ModelId);
CREATE INDEX IF NOT EXISTS IX_Enums_ModelId              ON Enums(ModelId);
CREATE INDEX IF NOT EXISTS IX_MenuItems_ModelId          ON MenuItems(ModelId);
CREATE INDEX IF NOT EXISTS IX_SecurityRoles_ModelId      ON SecurityRoles(ModelId);
CREATE INDEX IF NOT EXISTS IX_Forms_ModelId              ON Forms(ModelId);
CREATE INDEX IF NOT EXISTS IX_ObjectExtensions_ModelId   ON ObjectExtensions(ModelId);
CREATE INDEX IF NOT EXISTS IX_EventSubscribers_ModelId   ON EventSubscribers(ModelId);
CREATE INDEX IF NOT EXISTS IX_SecurityDuties_ModelId     ON SecurityDuties(ModelId);
CREATE INDEX IF NOT EXISTS IX_SecurityPrivileges_ModelId ON SecurityPrivileges(ModelId);
CREATE INDEX IF NOT EXISTS IX_Queries_ModelId            ON Queries(ModelId);
CREATE INDEX IF NOT EXISTS IX_Views_ModelId              ON Views(ModelId);
CREATE INDEX IF NOT EXISTS IX_DataEntities_ModelId       ON DataEntities(ModelId);
CREATE INDEX IF NOT EXISTS IX_Reports_ModelId            ON Reports(ModelId);
CREATE INDEX IF NOT EXISTS IX_Services_ModelId           ON Services(ModelId);
CREATE INDEX IF NOT EXISTS IX_ServiceGroups_ModelId      ON ServiceGroups(ModelId);
CREATE INDEX IF NOT EXISTS IX_WorkflowTypes_ModelId      ON WorkflowTypes(ModelId);
CREATE INDEX IF NOT EXISTS IX_Maps_ModelId               ON Maps(ModelId);
CREATE INDEX IF NOT EXISTS IX_BusinessEvents_ModelId     ON BusinessEvents(ModelId);
CREATE INDEX IF NOT EXISTS IX_SecurityPolicies_ModelId   ON SecurityPolicies(ModelId);
CREATE INDEX IF NOT EXISTS IX_ConfigurationKeys_ModelId  ON ConfigurationKeys(ModelId);
CREATE INDEX IF NOT EXISTS IX_Tiles_ModelId              ON Tiles(ModelId);
CREATE INDEX IF NOT EXISTS IX_Workspaces_ModelId         ON Workspaces(ModelId);
CREATE INDEX IF NOT EXISTS IX_ExtensionFields_ModelId    ON ExtensionFields(ModelId);

-- The nested deletes scan the CHILD table too, so the parent key needs covering
-- on both sides of the IN.
CREATE INDEX IF NOT EXISTS IX_ClassAttributes_ClassId    ON ClassAttributes(ClassId);
CREATE INDEX IF NOT EXISTS IX_TableIndexes_TableId       ON TableIndexes(TableId);
CREATE INDEX IF NOT EXISTS IX_TableDeleteActions_TableId ON TableDeleteActions(TableId);
CREATE INDEX IF NOT EXISTS IX_ViewFields_ViewId          ON ViewFields(ViewId);
CREATE INDEX IF NOT EXISTS IX_DataEntityFields_EntityId  ON DataEntityFields(EntityId);
CREATE INDEX IF NOT EXISTS IX_ReportDataSets_ReportId    ON ReportDataSets(ReportId);
CREATE INDEX IF NOT EXISTS IX_ServiceOperations_SvcId    ON ServiceOperations(ServiceId);
CREATE INDEX IF NOT EXISTS IX_ServiceGroupMembers_GrpId  ON ServiceGroupMembers(GroupId);
CREATE INDEX IF NOT EXISTS IX_MapFields_MapId            ON MapFields(MapId);
CREATE INDEX IF NOT EXISTS IX_MapTables_MapId            ON MapTables(MapId);
CREATE INDEX IF NOT EXISTS IX_SecurityMap_Role           ON SecurityMap(Role);

-- Foreign keys are enforced (PRAGMA foreign_keys = ON), and SQLite checks a parent
-- DELETE by looking for referencing child rows. Without an index on the child's FK
-- column that check is a full scan of the child table *per parent row deleted*:
-- `DELETE FROM Forms WHERE ModelId=?` for a 222-form model spent 1.27s scanning
-- FormDataSources 222 times over. Every other FK column in this schema is already
-- covered by an index; this was the only one that was not.
CREATE INDEX IF NOT EXISTS IX_FormDataSources_FormId     ON FormDataSources(FormId);

-- v24: names are compared with COLLATE NOCASE (X++ is case-insensitive), which none of the
-- BINARY indexes above can serve. Without these twins every symbol or member lookup is a
-- scan; `validate references` over one large class made minutes of them on a full AOT.
-- IX_Edts_Name_NoCase is declared with Edts.
CREATE INDEX IF NOT EXISTS IX_Tables_Name_NoCase         ON Tables(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Classes_Name_NoCase        ON Classes(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Enums_Name_NoCase          ON Enums(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Forms_Name_NoCase          ON Forms(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Queries_Name_NoCase        ON Queries(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Views_Name_NoCase          ON Views(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_DataEntities_Name_NoCase   ON DataEntities(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Maps_Name_NoCase           ON Maps(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_MenuItems_Name_NoCase      ON MenuItems(Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_ObjExt_Name_NoCase         ON ObjectExtensions(ExtensionName COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Methods_ClassId_NameNoCase ON Methods(ClassId, Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_TableMethods_NameNoCase    ON TableMethods(TableId, Name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Coc_Target_NoCase          ON CocExtensions(TargetClass COLLATE NOCASE, TargetMethod COLLATE NOCASE);
-- Labels is the largest table (1.4M rows on a full AOT). A label token is checked by file
-- and key, case-insensitively; a legacy @SYS token also by key alone, in any file.
CREATE INDEX IF NOT EXISTS IX_Labels_FileKey_NoCase      ON Labels(LabelFile COLLATE NOCASE, Key COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_Labels_KeyOnly             ON Labels(Key);
