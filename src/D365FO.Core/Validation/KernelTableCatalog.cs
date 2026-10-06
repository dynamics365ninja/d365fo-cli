namespace D365FO.Core.Validation;

/// <summary>
/// Kernel tables: tables that live in the platform binaries rather than in
/// PackagesLocalDirectory metadata XML, so the AOT index has no row for them and an
/// index-only check would call <c>tableNum(UserInfo)</c> a hallucination.
///
/// Each field list is complete (taken from the Microsoft Learn reference for
/// <c>Dynamics.AX.Application.UserInfo</c>), so a field that is not listed is a provable
/// error rather than an unverifiable one.
/// </summary>
public static class KernelTableCatalog
{
    private static readonly HashSet<string> CommonFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConcurrencySignature", "dEL_CreatedTime", "dEL_ModifiedTime", "RelationType",
        "rowNumber", "sequenceNum", "UnderlyingObjectType", "unionAllBranchId",
    };

    private static readonly Dictionary<string, HashSet<string>> Tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UserInfo"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "accountType", "autoInfo", "autoLogOff", "autoUpdate", "clientAccessLogLevel",
            "company", "compilerWarningLevel", "confirmDelete", "confirmUpdate",
            "credentialRecId", "debuggerPopup", "debugInfo", "defaultPartition",
            "DEL__unused1", "DEL__unused2", "DEL_defaultModelId", "DEL_osAccountName",
            "DEL_password", "DEL_startupMenu", "enable", "enabledOnce", "externalId",
            "externalIdType", "externalUser", "filterByGridOnByDefault", "formFontName",
            "formFontSize", "garbagecollectlimit", "generalInfo", "globalExcelExportFilePath",
            "globalExcelExportMode", "globalFormOpenMode", "globalListPageLinkMode",
            "helplanguage", "historyLimit", "homePageRefreshDuration", "id",
            "identityProvider", "infologLevel", "interactiveLogon", "isMicrosoftAccount",
            "issuerRecId", "language", "messageLimit", "name", "networkAlias",
            "networkDomain", "notifyTimeZoneMismatch", "objectId", "preferredCalendar",
            "preferredLocale", "preferredTimeZone", "propertyFontName", "propertyFontSize",
            "querytimeLimit", "reportBottomMargin", "reportFontName", "reportFontSize",
            "reportLeftMargin", "reportRightMargin", "reportTopMargin", "showAOTLayer",
            "showModelNameInAOT", "showStatusLine", "showToolbar", "sid", "startupProject",
            "statuslineInfo", "toolbarInfo", "traceInfo",
        },
    };

    /// <summary>True when <paramref name="name"/> is a kernel table this catalog knows.</summary>
    public static bool IsKernelTable(string name) => Tables.ContainsKey(name);

    /// <summary>Field membership for a kernel table (Common fields included).</summary>
    public static bool HasField(string table, string field)
        => Tables.TryGetValue(table, out var fields)
           && (fields.Contains(field) || CommonFields.Contains(field));
}
