namespace D365FO.Core;

/// <summary>
/// Canonical machine-readable error codes used in <see cref="ToolResult{T}.Fail(string, string, string?)"/>.
/// These are part of the CLI / MCP public contract — JSON consumers switch on them.
/// New error codes should be added here and referenced by name rather than
/// string-literal throughout the codebase.
/// </summary>
public static class D365FoErrorCodes
{
    // Input / generic
    public const string BadInput = "BAD_INPUT";
    public const string InvalidArgs = "INVALID_ARGS";
    public const string InvalidRange = "INVALID_RANGE";
    public const string Unhandled = "UNHANDLED";
    public const string HandlerThrew = "HANDLER_THREW";
    public const string WriteFailed = "WRITE_FAILED";
    public const string ChangeNotApplied = "CHANGE_NOT_APPLIED";
    public const string SourceUnreadable = "SOURCE_UNREADABLE";
    /// <summary>
    /// The extension's file is in a model folder but the metadata provider does not return it.
    /// Writing would replace the file with an object holding only the new change.
    /// </summary>
    public const string ExtensionUnreadable = "EXTENSION_UNREADABLE";

    // Index / metadata not found
    public const string NoIndex = "NO_INDEX";
    /// <summary>
    /// Another process holds the index write lock (<c>IndexWriteLock</c>) — a refresh, extract or
    /// sync of the same database — and did not finish within the wait. Nothing was written.
    /// </summary>
    public const string IndexBusy = "INDEX_BUSY";
    public const string TableNotFound = "TABLE_NOT_FOUND";
    public const string EdtNotFound = "EDT_NOT_FOUND";
    public const string ClassNotFound = "CLASS_NOT_FOUND";
    public const string EnumNotFound = "ENUM_NOT_FOUND";
    public const string MenuItemNotFound = "MENU_ITEM_NOT_FOUND";
    public const string FormNotFound = "FORM_NOT_FOUND";
    public const string QueryNotFound = "QUERY_NOT_FOUND";
    public const string ViewNotFound = "VIEW_NOT_FOUND";
    public const string EntityNotFound = "ENTITY_NOT_FOUND";
    public const string ReportNotFound = "REPORT_NOT_FOUND";
    public const string ServiceNotFound = "SERVICE_NOT_FOUND";
    public const string ServiceGroupNotFound = "SERVICE_GROUP_NOT_FOUND";
    public const string RoleNotFound = "ROLE_NOT_FOUND";
    public const string DutyNotFound = "DUTY_NOT_FOUND";
    public const string PrivilegeNotFound = "PRIVILEGE_NOT_FOUND";
    public const string SecurityNotFound = "SECURITY_NOT_FOUND";
    public const string ModelNotFound = "MODEL_NOT_FOUND";
    public const string LabelNotFound = "LABEL_NOT_FOUND";
    public const string MethodNotFound = "METHOD_NOT_FOUND";

    // Filesystem / environment
    public const string PackagesPathMissing = "PACKAGES_PATH_MISSING";
    public const string PackagesPathNotFound = "PACKAGES_PATH_NOT_FOUND";

    // Configuration profiles (issue #210)
    public const string ProfileNotFound = "PROFILE_NOT_FOUND";
    public const string InvalidProfileName = "INVALID_PROFILE_NAME";
    public const string ConfigUnreadable = "CONFIG_UNREADABLE";

    // UDE platform binding (`platform status`, `platform bind`)
    public const string XppConfigNotFound = "XPP_CONFIG_NOT_FOUND";
    public const string XppConfigUnreadable = "XPP_CONFIG_UNREADABLE";
    public const string XppConfigAmbiguous = "XPP_CONFIG_AMBIGUOUS";
    public const string ProfileRequired = "PROFILE_REQUIRED";

    // Build / SDLC
    public const string BuildFailed = "BUILD_FAILED";

    /// <summary>The build could not write its log because another build (usually Visual Studio) holds it.</summary>
    public const string BuildLogLocked = "BUILD_LOG_LOCKED";
    public const string SyncFailed = "SYNC_FAILED";
    public const string TestsFailed = "TESTS_FAILED";
    public const string BpFailed = "BP_FAILED";
    public const string GitFailed = "GIT_FAILED";
    public const string DoctorFailed = "DOCTOR_FAILED";

    // Daemon
    public const string DaemonNotRunning = "DAEMON_NOT_RUNNING";
    public const string DaemonPidCorrupt = "DAEMON_PID_CORRUPT";

    // MCP dispatcher
    public const string UnknownTool = "UNKNOWN_TOOL";

    // Bridge / structured method modify (#112)
    public const string BridgeRequired = "BRIDGE_REQUIRED";
    public const string XrefUnavailable = "XREF_UNAVAILABLE";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string GroundingRequired = "GROUNDING_REQUIRED";

    // MCP HTTP transport
    public const string Unauthorized = "UNAUTHORIZED";
    public const string ModeNotAllowed = "MODE_NOT_ALLOWED";
    public const string RateLimited = "RATE_LIMITED";

    // Modification journal / undo (issue #113)
    public const string JournalEmpty = "JOURNAL_EMPTY";
    public const string UndoFailed = "UNDO_FAILED";
    public const string InstallFailed = "INSTALL_FAILED";
    public const string DeleteFailed = "DELETE_FAILED";

    // Knowledge base (`d365fo knowledge`, MCP get_knowledge)
    public const string TopicNotFound = "TOPIC_NOT_FOUND";

    // Structured object modification beyond method bodies
    public const string FieldNotFound = "FIELD_NOT_FOUND";
    public const string ControlNotFound = "CONTROL_NOT_FOUND";
    /// <summary>The parent control cannot take a child of that type. Nothing was written.</summary>
    public const string ControlNotAllowed = "CONTROL_NOT_ALLOWED";
    public const string DataSourceNotFound = "DATA_SOURCE_NOT_FOUND";
    public const string PropertyNotFound = "PROPERTY_NOT_FOUND";

    /// <summary>
    /// A named member of a collection an object owns — index, relation, field group, delete
    /// action, enum value — is not there. Distinct from the per-kind codes above because the
    /// removal operations share one implementation and the collection is a parameter to it.
    /// </summary>
    public const string MemberNotFound = "MEMBER_NOT_FOUND";
    public const string AlreadyExists = "ALREADY_EXISTS";

    /// <summary>A table operation was aimed at a data entity, which takes its fields from its datasources.</summary>
    public const string NotSupportedForEntity = "NOT_SUPPORTED_FOR_ENTITY";

    /// <summary>
    /// A batch over several objects wrote some of them and refused others (issue #268). The
    /// result still carries every object's outcome in <c>data.results</c>.
    /// </summary>
    public const string BatchPartial = "BATCH_PARTIAL";
}
