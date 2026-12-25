using System.Text;
using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// One unresolved reference found by <see cref="ReferenceResolver"/>.
/// Kind: unknown-type | unverified-type | unknown-static-member | unverified-static-member | unknown-method | unknown-field |
/// unknown-label | unknown-intrinsic-target | arity-mismatch | wrong-member-kind |
/// coc-target | handler-target | obsolete-method.
/// </summary>
public sealed record ReferenceViolation(string Kind, string Severity, int Line, string Identifier, string Detail);

public sealed record ResolveResult(IReadOnlyList<ReferenceViolation> Violations, int VerifiedCount);

/// <summary>Result of a method lookup: found + optional signature text.</summary>
public sealed record MethodLookup(string? Signature);

/// <summary>The kinds of type whose methods and delegates the index holds.</summary>
public enum DeclaringKind { Class, Table }

/// <summary>Where <see cref="IReferenceIndex.LookupMember"/> ended up.</summary>
public enum MemberState
{
    /// <summary>The index cannot say: the type, or a base of it, is not indexed.</summary>
    Unknown,

    /// <summary>A type in the chain declares it.</summary>
    Found,

    /// <summary>An extension class adds or wraps it.</summary>
    Contributed,

    /// <summary>Every type in the chain is indexed and none declares it.</summary>
    Missing,
}

/// <summary>A member resolved along the <c>extends</c> chain.</summary>
/// <param name="State">How the walk ended.</param>
/// <param name="Owner">The type that declares or is extended with it.</param>
/// <param name="Source">The declaring method's source, when its AOT file can be read.</param>
/// <param name="Chain">The types walked, the named one first.</param>
public sealed record MemberResolution(MemberState State, string? Owner, string? Source, IReadOnlyList<string> Chain)
{
    public static MemberResolution Unknown { get; } = new(MemberState.Unknown, null, null, []);

    /// <summary>
    /// With <see cref="MemberState.Missing"/>: no type declares it, but a call can still compile. The
    /// name is also that of an extension method, of a relation's navigation method, or of a method
    /// of an interface the type names.
    /// </summary>
    public bool MayComeFromElsewhere { get; init; }
}

/// <summary>
/// Minimal index surface the resolver needs. Implemented by
/// <c>MetadataRepository</c>; tests can supply an in-memory fake.
/// </summary>
public interface IReferenceIndex
{
    /// <summary>All kinds the name resolves to: class, table, view, map, data-entity, edt, enum, form, query.</summary>
    IReadOnlyList<string> SymbolKinds(string name);

    bool MenuItemExists(string name);

    /// <summary>Find a method on an object, walking the inheritance chain and CoC extensions.</summary>
    MethodLookup? FindMethod(string ownerName, string methodName);

    /// <summary>
    /// Resolve a method or delegate on a class or table, or on the first base that has it.
    /// <paramref name="ignoreExtensionClass"/> leaves one extension class's contributions out.
    /// </summary>
    MemberResolution LookupMember(string ownerName, string memberName, DeclaringKind kind, string? ignoreExtensionClass = null);

    /// <summary>
    /// Whether a class or table, a base of it or an extension class of those, declares the constant or static field. False
    /// only when every declaration in the chain was read; null when that is not known.
    /// </summary>
    bool? DeclaresStaticField(string ownerName, string fieldName, DeclaringKind kind) => null;

    /// <summary>Field on a table/view/entity/map incl. extension-added fields (system fields handled by the resolver).</summary>
    bool FieldExists(string tableName, string fieldName);

    /// <summary>Label key exists (optionally scoped to a label file), any language.</summary>
    bool LabelExists(string key, string? labelFile);

    bool LabelFileExists(string fileId);

    /// <summary>
    /// Return authoritative enum member names when the enum is known, or null when this
    /// index/provider cannot resolve it. A known enum with no members returns an empty list.
    /// </summary>
    IReadOnlyList<string>? EnumMemberNames(string enumName) => null;

    /// <summary>
    /// Open a scope in which <see cref="EnumMemberNames"/> reuses one provider connection and
    /// one time budget, for the length of a validation run. Null when there is nothing to share.
    /// </summary>
    IDisposable? BeginEnumMemberScope() => null;

    /// <summary>
    /// The EDT most table fields named <paramref name="fieldName"/> use, or null. Lets an unknown
    /// type that is really a field name (<c>InventSizeId</c>) point to the type to use instead.
    /// </summary>
    string? EdtOfFieldNamed(string fieldName) => null;

    /// <summary>
    /// True when <see cref="EnumMemberNames"/> answered <paramref name="enumName"/> with the field
    /// names of its CLR enum rather than an AxEnum's values. They can differ from the X++ member
    /// names, so a name missing from that list is unverified, not wrong.
    /// </summary>
    bool EnumMembersAreClrNames(string enumName) => false;

    /// <summary>
    /// The model of the class or table <paramref name="typeName"/> when that model is a standard
    /// (not custom) one; null when the type is custom, not indexed, or the index cannot say.
    /// The resolver asks it before it reports a call to an <c>internal</c> member.
    /// </summary>
    string? StandardModelOf(string typeName) => null;
}

/// <summary>
/// Semantic reference resolver for generated X++ code — port of the upstream
/// MCP server's <c>resolve_references</c> anti-hallucination gate.
///
/// Extracts every external identifier from an X++ snippet and verifies it
/// against the indexed codebase. Nothing is assumed from training data — a
/// reference is either proven by the index or reported.
///
/// Severity model (conservative — false blocks are worse than misses):
///   error   — intrinsic target missing, static type/method missing,
///             field missing on a confidently-bound table, arity mismatch,
///             modern label id missing in a known label file
///   warning — unknown declared type (kernel classes are not in metadata XML),
///             instance method missing, legacy label not found,
///             label file unknown (may be created later in the same task)
/// </summary>
public static partial class ReferenceResolver
{
    // ── X++ language tables ──────────────────────────────────────────────────

    private static readonly HashSet<string> XppKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abstract", "anytype", "as", "asc", "at", "avg", "break", "breakpoint", "by",
        "byref", "case", "catch", "changecompany", "class", "client", "const", "container",
        "continue", "count", "crosscompany", "default", "delegate", "delete_from", "desc",
        "display", "div", "do", "edit", "element", "else", "eventhandler", "exists",
        "extends", "false", "final", "finally", "firstfast", "firstonly", "firstonly10",
        "firstonly100", "firstonly1000", "flush", "for", "forceliterals", "forcenestedloop",
        "forceplaceholders", "forceselectorder", "forupdate", "from", "generateonly",
        "group", "if", "implements", "index", "insert_recordset", "interface", "internal",
        "is", "join", "like", "maxof", "minof", "mod", "new", "next", "nofetch",
        "notexists", "null", "optimisticlock", "order", "outer", "pause", "pessimisticlock",
        "print", "private", "protected", "public", "readonly", "repeatableread", "retry",
        "return", "reverse", "select", "server", "setting", "static", "sum", "super",
        "switch", "tablelock", "this", "throw", "true", "try", "ttsabort", "ttsbegin",
        "ttscommit", "update_recordset", "using", "validtimestate", "void", "where",
        "while", "window",
    };

    private static readonly HashSet<string> XppBuiltinTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "int64", "real", "str", "boolean", "date", "utcdatetime", "timeofday",
        "anytype", "container", "guid", "void", "var",
    };

    /// <summary>
    /// Kernel (binary) classes are NOT present in PackagesLocalDirectory metadata
    /// XML, so the index cannot prove them. Common ones are allow-listed; unknown
    /// declared types degrade to warnings precisely because this list is not
    /// exhaustive.
    /// </summary>
    private static readonly HashSet<string> KernelTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "object", "xrecord", "common", "xsession", "xinfo", "xglobal", "xapplication",
        "xversion", "args", "classfactory",
        // Forms
        "formrun", "formdatasource", "formdataobject", "formcontrol", "formdesign",
        "formstringcontrol", "formbuttoncontrol", "formcheckboxcontrol",
        "formcomboboxcontrol", "formdatecontrol", "formdatetimecontrol",
        "formintcontrol", "formint64control", "formrealcontrol", "formgridcontrol",
        "formgroupcontrol", "formtabcontrol", "formtabpagecontrol",
        "formreferencegroupcontrol", "formfunctionbuttoncontrol",
        "formcommandbuttoncontrol", "formmenubuttoncontrol", "formactionpanecontrol",
        "formactionpanetabcontrol", "formbuttongroupcontrol", "formstaticcontrol",
        "formwindowcontrol", "formtreecontrol", "formlistcontrol",
        // Query framework
        "query", "queryrun", "querybuilddatasource", "querybuildrange",
        "querybuildlink", "querybuildfieldlist", "queryfilter", "queryhavingfilter",
        // Collections
        "map", "set", "list", "array", "struct", "listenumerator", "listiterator",
        "mapenumerator", "setenumerator", "recordinsertlist", "recordsortedlist",
        "recordlinklist",
        // Reflection
        "dicttable", "dictfield", "dictclass", "dictenum", "dicttype", "dictindex",
        "dictrelation", "dictview", "treenode",
        // IO / misc
        "textbuffer", "binary", "xmldocument", "xmlelement", "xmlnode", "xmlnodelist",
        "xmlattribute", "xmlreader", "xmlwriter", "textio", "commaio", "asciiio",
        "connection", "userconnection", "statement", "resultset", "sqlsystem",
        "sqldatadictionary", "sqlstatementexecutepermission", "executepermission",
        "fileiopermission", "runaspermission", "datetimeutil", "random",
        "runbase", "image", "clrinterop", "clrobject", "thread", "webrequest",
        "webresponse", "gc", "session", "infolog", "debug", "global",
        // Controls, query/reflection classes and event-handler arguments absent from the
        // metadata index (#230). The enums are checked separately below.
        "formreferencecontrol",
        "formtimecontrol", "formguidcontrol", "formcontainercontrol", "formradiocontrol",
        "formhtmlcontrol", "formimagecontrol", "formbuilddatasource",
        "querybuilddynalink", "queryorderbyfield", "dictmethod", "dictfieldgroup",
        "xppprepostargs", "formcontroleventargs", "dataeventargs", "validateeventargs",
        "validatefieldvalueeventargs",
    };

    /// <summary>
    /// Kernel enums are also absent from metadata XML, but unlike kernel classes their static
    /// members must be checked against the live provider catalog when available.
    /// </summary>
    private static readonly HashSet<string> KernelEnums = new(StringComparer.OrdinalIgnoreCase)
    {
        "noyes", "exception", "types", "tablescope", "utcdatetimeorder", "dateorder",
        "dateday", "datemonth", "dateyear", "statementtype", "concurrencymodel",
        "isolationlevel", "utilelementtype", "tablegroup", "accessright", "accesstype",
        "sortorder", "joinmode", "menuitemtype", "messageseverity", "openmode", "units",
        "rangestatus", "dialogbutton", "timezone",
        // Query aggregates (QueryBuildDataSource.addSelectionField), table types, dialog box
        // types and layers: compiled X++ uses them, and no AxEnum file holds them.
        "selectionfield", "tabletype", "dialogboxtype", "utilentrylevel",
        // The rest a run over shipped classes and tables reported as unknown types: none has an
        // AxEnum file, and enum2int(<Name>::<Value>) compiles for each with xppc.
        "aggregatefunction", "autocompletedatamode", "automode", "comdispcontext",
        "comvariantinout", "comvarianttype", "clienttype", "configtype",
        "dataentitydatabaseoperation", "databaseid", "databaselogtype", "dateflags",
        "dateformat", "dateseparator", "dbbackend", "decimalseparator", "dialogsize",
        "directorytype", "displayfunctiontype", "exttypes", "fieldnamegenerationmode",
        "fieldstate", "formcontroltype", "formlistformat", "formlistnext", "formnotify",
        "formstyle", "formtreeadd", "formtreecheckedstate", "formtreeexpand", "formviewoption",
        "interopkind", "intvscale", "menuitemobjecttype", "ordermode", "queryfieldlistdynamic",
        "querytype", "refreshfrequency", "relationshiptype", "reportblocktype",
        "roleassignmentmode", "roleassignmentstatus", "securabletype", "tablerelation",
        "thousandseparator", "timeformat", "timeseparator", "uncheck", "uniontype",
        "useraccounttype", "utilfiletype", "validtimestateautoquery", "validtimestatequerytype",
        "validtimestateupdate", "vieweditmode", "workflowassociationtype",
        "workflowelementtype", "xppeventhandlercalledwhen",
    };

    /// <summary>
    /// Setting that adds names to the kernel allow-list (comma or semicolon separated), so a
    /// team can unblock a kernel type this list does not know yet without a new release.
    /// </summary>
    public const string ExtraKernelTypesKey = "D365FO_KERNEL_TYPES";

    private static (string? Raw, HashSet<string> Set) _extraKernelTypes = (null, new(StringComparer.OrdinalIgnoreCase));

    private static HashSet<string> ExtraKernelTypes()
    {
        string? raw;
        try { raw = D365FoSettings.Resolve(ExtraKernelTypesKey); }
        catch { raw = null; }
        var cached = _extraKernelTypes;
        if (string.Equals(cached.Raw, raw, StringComparison.Ordinal)) return cached.Set;

        var set = new HashSet<string>(
            (raw ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        _extraKernelTypes = (raw, set);
        return set;
    }

    /// <summary>True for a kernel class the runtime defines with no AOT element (<c>xSession</c>, <c>DateTimeUtil</c>, …).</summary>
    public static bool IsKernelClass(string name) => KernelTypes.Contains(name);

    /// <summary>True for a kernel enum the runtime defines with no AOT element (<c>NoYes</c>, <c>DialogButton</c>, …).</summary>
    public static bool IsKernelEnum(string name) => KernelEnums.Contains(name);

    /// <summary>
    /// True when <paramref name="name"/> is a kernel (binary) type or kernel enum. Those are
    /// NOT present in PackagesLocalDirectory metadata XML, so an index-only existence check is
    /// in no position to judge them — callers must treat a hit here as verified, never as a
    /// hallucination. Names listed in <see cref="ExtraKernelTypesKey"/> count as well.
    /// </summary>
    public static bool IsKernelType(string name)
        => KernelTypes.Contains(name) || KernelEnums.Contains(name) || Knowledge.KernelEdts.Contains(name)
           || ExtraKernelTypes().Contains(name) || KernelTableCatalog.IsKernelTable(name);

    /// <summary>Methods available on every table buffer via the kernel xRecord/Common base.</summary>
    private static readonly HashSet<string> TableBuiltinMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "insert", "doinsert", "update", "doupdate", "delete", "dodelete", "write",
        "validatewrite", "validatedelete", "validatefield", "validatefieldvalue",
        "initvalue", "modifiedfield", "modifiedfieldvalue", "clear", "selectforupdate",
        "selectlocked", "reread", "checkrecord", "skipdatamethods", "skipdatabaselog",
        "skipevents", "skipdeleteactions", "skipdeletemethod", "skipaosvalidation",
        "merge", "data", "orig", "postload", "caption", "helpfield", "tooltipfield",
        "tooltiprecord", "defaultfield", "defaultrow", "settmp", "settmpdata",
        "istmp", "wasvalidated", "recordlevelsecurity", "cansubmittoworkflow",
        "tablename", "fieldbuffercount", "dispose", "getfieldvalue", "setfieldvalue",
        "existsalready", "renameprimarykey", "aosvalidatedelete", "aosvalidateinsert",
        "aosvalidateread", "aosvalidateupdate", "joinchildren", "rowcount", "queryrun",
        // Temp tables, caching, locking and the rest of xRecord, each used in the standard application.
        "linkphysicaltableinstance", "takeownershipoftempdbtable", "getphysicaltablename",
        "company", "concurrencymodel", "readpast", "disablecache", "datasource", "isformdatasource",
        "checkinvalidfieldaccess", "overwritesystemfields", "validtimestateupdatemode",
        // The other X++ methods of the kernel types Common and xRecord (read from
        // Microsoft.Dynamics.AX.Xpp.Support.dll 7.0.8199.32).
        "buf2con", "canceltimeout", "checkrestricteddeleteactions", "con2buf", "context", "doclear",
        "dovalidatedelete", "equal", "fieldaccessright", "fieldbufferaccessright", "fieldstate",
        "finalize", "getallowredefault", "getdefaultingdependencies", "getextension",
        "getinstancerelationtype", "getpresencefielddata", "getsqlstatement",
        "gettableininstancehierarchy", "gettabletype", "gettimeouttimerhandle", "handle",
        "hasrelatedtable", "initforformdatasource", "inputstatus", "interactivecontext",
        "isfielddataretrieved", "isfieldset", "isnewrecord", "ispartofuowsavechanges", "istempdb",
        "joinchild", "joinparent", "notify", "notifyall", "preremoting", "querytimedout", "querytimeout",
        "readcommittedlock", "relatedtable", "relationpath", "selectrefrecord",
        "selectwithrepeatableread", "serialize", "setconnection", "setcrosspartition", "setsqltracing",
        "setxdscontext", "skippostload", "skiptemptableforinsertrecordset", "skipttscheck",
        "suppresswarnings", "tableaccessright", "tablebufferaccessright", "tostring", "usagecount",
        "wait", "wascached", "xml", "deleteentitydatasource", "encryptionpurpose",
        "findentitydatasource", "getlink", "getlinks", "initializeentitydatasource",
        "insertentitydatasource", "mapdatasourcetoentity", "mapentitytodatasource", "persistentity",
        "postcacheload", "scopeidentifier", "setlink", "shouldthrowexceptiononzerodelete",
        "skipbusinessevents", "skipdatasourcedefaultrow", "skipdatasourceinitvalue",
        "skipdatasourcevalidatedelete", "skipdatasourcevalidatefield", "skipdatasourcevalidatewrite",
        "skipnumbersequencecheck", "throwexceptiononzerodelete", "updateentitydatasource",
        "useexistingtempdbtable",
    };

    /// <summary>System fields present on every table (kernel-managed, not in metadata XML).</summary>
    internal static readonly HashSet<string> TableSystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "recid", "tableid", "dataareaid", "recversion", "partition",
        "createddatetime", "createdby", "modifieddatetime", "modifiedby",
        "createdtransactionid", "modifiedtransactionid",
        "relationtype", "rownumber", "sequencenum", "sysdatastatecode", "sysrowversion", "unionallbranchid",
    };

    /// <summary>Methods available on every class instance via the kernel Object base.</summary>
    private static readonly HashSet<string> ObjectBuiltinMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "new", "finalize", "tostring", "handle", "notify", "wait", "objectonserver",
        "usagecount", "owner", "gettimeouttimerhandle", "cancurrenttimeout",
        "setrefcountzero", "equal",
        // Every X++ class is a .NET object: 12 of 180,000 shipped methods call this.GetType().
        "gettype", "gethashcode", "equals",
    };

    /// <summary>
    /// Kernel members of classes the index does know: the AOT carries only part of them (the
    /// indexed <c>Args</c> has <c>caller</c>, <c>record</c>, <c>parm</c>, … but not
    /// <c>dataset</c>), so a miss on these would be a false positive.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> KernelClassMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["args"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "dataset", "openmode", "copycallerquery", "lookuprecord",
        },
    };

    private static readonly HashSet<string> TableLikeTypes = new(StringComparer.OrdinalIgnoreCase)
        { "table", "view", "map", "data-entity", "table-extension" };

    /// <summary>
    /// Intrinsic function → expected symbol kinds of the FIRST argument.
    /// null = any indexed symbol kind counts (e.g. menuItemDisplayStr).
    /// </summary>
    private static readonly Dictionary<string, string[]?> IntrinsicTargetTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["classstr"] = new[] { "class", "class-extension" },
        ["classnum"] = new[] { "class", "class-extension" },
        ["tablestr"] = new[] { "table", "view", "map", "data-entity", "table-extension" },
        ["tablenum"] = new[] { "table", "view", "map", "data-entity" },
        ["fieldstr"] = new[] { "table", "view", "map", "data-entity" },
        ["fieldnum"] = new[] { "table", "view", "map", "data-entity" },
        ["enumstr"] = new[] { "enum" },
        ["enumnum"] = new[] { "enum" },
        ["enumcnt"] = new[] { "enum" },
        ["extendedtypestr"] = new[] { "edt" },
        ["extendedtypenum"] = new[] { "edt" },
        ["formstr"] = new[] { "form" },
        ["querystr"] = new[] { "query" },
        ["viewstr"] = new[] { "view" },
        ["mapstr"] = new[] { "map" },
        ["methodstr"] = new[] { "class", "table", "form", "class-extension" },
        ["staticmethodstr"] = new[] { "class", "class-extension" },
        ["tablemethodstr"] = new[] { "table", "view", "map", "data-entity" },
        ["tablestaticmethodstr"] = new[] { "table", "view", "map", "data-entity" },
        ["delegatestr"] = new[] { "class", "table", "form", "view", "map", "data-entity", "class-extension" },
        ["staticdelegatestr"] = new[] { "class", "table", "form", "view", "map", "data-entity", "class-extension" },
        ["dataentitydatasourcestr"] = new[] { "data-entity" },
        ["tablefieldgroupstr"] = new[] { "table", "table-extension" },
        ["menuitemdisplaystr"] = null,
        ["menuitemactionstr"] = null,
        ["menuitemoutputstr"] = null,
        ["tilestr"] = null,
        ["resourcestr"] = null,
    };

    // ── Code preprocessing ──────────────────────────────────────────────────

    private sealed record StringLiteral(string Value, int Index);

    /// <summary>Blank comments and string literals while preserving offsets/line numbers.</summary>
    private static (string Cleaned, List<StringLiteral> Strings) CleanCode(string code)
    {
        var strings = new List<StringLiteral>();
        var chars = code.ToCharArray();
        int n = chars.Length;
        int i = 0;
        void Blank(int from, int to)
        {
            for (int k = from; k < to && k < n; k++)
                if (chars[k] != '\n') chars[k] = ' ';
        }
        while (i < n)
        {
            char c = code[i];
            char next = i + 1 < n ? code[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                int j = i;
                while (j < n && code[j] != '\n') j++;
                Blank(i, j);
                i = j;
            }
            else if (c == '/' && next == '*')
            {
                int j = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                j = j == -1 ? n : j + 2;
                Blank(i, j);
                i = j;
            }
            else if (c == '"' || c == '\'')
            {
                char quote = c;
                int j = i + 1;
                var value = new StringBuilder();
                while (j < n)
                {
                    if (code[j] == '\\' && j + 1 < n) { value.Append(code[j]).Append(code[j + 1]); j += 2; continue; }
                    if (code[j] == quote) break;
                    value.Append(code[j]);
                    j++;
                }
                strings.Add(new StringLiteral(value.ToString(), i + 1));
                Blank(i + 1, Math.Min(j, n));
                i = Math.Min(j + 1, n);
            }
            else
            {
                i++;
            }
        }
        return (new string(chars), strings);
    }

    /// <summary>True when the name at <paramref name="index"/> follows a dot, as the last part of a namespace path.</summary>
    private static bool IsNamespaceQualified(string code, int index)
    {
        var i = index - 1;
        while (i >= 0 && char.IsWhiteSpace(code[i])) i--;
        return i >= 0 && code[i] == '.';
    }

    private static int LineOf(string code, int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < code.Length; i++)
            if (code[i] == '\n') line++;
        return line;
    }

    // ── Signature arity ─────────────────────────────────────────────────────

    private static (int Min, int Max)? ParseSignatureArity(string signature, string methodName)
    {
        // Only the method's own, complete parameter list says how many arguments it takes. An
        // index can hold a macro line (`#define.maxCol(256)`) or the first line of a longer
        // declaration, and a comment after the declaration can hold parentheses.
        var code = CleanCode(signature).Cleaned;
        var name = Regex.Match(code, $@"(?<![\w.:#]){Regex.Escape(methodName)}\s*\(", RegexOptions.IgnoreCase);
        if (!name.Success || ExtractCallArgs(code, name.Index + name.Length - 1) is not { } inner) return null;
        if (inner.Trim().Length == 0) return (0, 0);
        var parameters = SplitTopLevel(inner);
        int optional = parameters.Count(p => p.Contains('='));
        return (parameters.Count - optional, parameters.Count);
    }

    /// <summary>
    /// Split on top-level commas: ignores commas inside (), [] and, unless
    /// <paramref name="angleBrackets"/> is false, &lt;&gt;.
    /// </summary>
    private static List<string> SplitTopLevel(string text, bool angleBrackets = true)
    {
        var parts = new List<string>();
        int depth = 0;
        var current = new StringBuilder();
        foreach (char ch in text)
        {
            if (ch is '(' or '[' || (angleBrackets && ch == '<')) depth++;
            else if (ch is ')' or ']' || (angleBrackets && ch == '>')) depth = Math.Max(0, depth - 1);
            if (ch == ',' && depth == 0)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.ToString().Trim().Length > 0) parts.Add(current.ToString());
        return parts;
    }

    /// <summary>Extract the balanced argument list starting at the '(' at <paramref name="openIdx"/>.</summary>
    private static string? ExtractCallArgs(string code, int openIdx)
    {
        int depth = 0;
        for (int i = openIdx; i < code.Length; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')')
            {
                depth--;
                if (depth == 0) return code.Substring(openIdx + 1, i - openIdx - 1);
            }
        }
        return null;
    }

    /// <summary>
    /// The number of arguments in a call. <c>&lt;</c> is a comparison (<c>a &lt; b ? c : d, e</c>) or
    /// opens a generic type (<c>Map&lt;str, int&gt;</c>), so with one in the text both readings count.
    /// </summary>
    private static (int AsComparison, int AsGeneric) CountCallArgs(string argsText)
        => argsText.Trim().Length == 0
            ? (0, 0)
            : (SplitTopLevel(argsText, angleBrackets: false).Count, SplitTopLevel(argsText).Count);

    // ── Local declaration collection ────────────────────────────────────────

    private sealed class LocalScope
    {
        public HashSet<string> DeclaredNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Bindings { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Names declared more than once with different types, in other blocks or methods.</summary>
        public HashSet<string> Ambiguous { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Bind(string name, string type)
        {
            DeclaredNames.Add(name);
            if (Bindings.TryGetValue(name, out var other) && !other.Equals(type, StringComparison.OrdinalIgnoreCase)) Ambiguous.Add(name);
            Bindings[name] = type;
        }
    }

    private static LocalScope CollectLocals(string cleaned)
    {
        var scope = new LocalScope();

        // Class / interface declarations inside the snippet
        foreach (Match m in Regex.Matches(cleaned, @"\b(?:class|interface)\s+([A-Za-z_]\w*)"))
            scope.DeclaredNames.Add(m.Groups[1].Value);

        // `Type var;`, `Type var = ...`, `Type var, var2;` — statement-leading position, after any
        // modifiers: a class member such as `private const InventSizeId TestSize = '17';` read
        // "private" as its type, skipped it as a keyword, and so never checked InventSizeId.
        foreach (Match m in Regex.Matches(cleaned,
            @"(^|[;{}\n])\s*(?:(?:public|private|protected|internal|static|const|readonly|final)\s+)*([A-Za-z_]\w*)\s+([A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*(?=[=;,)])",
            RegexOptions.IgnoreCase))
        {
            var typeName = m.Groups[2].Value;
            // `next` is a CoC keyword (`next methodName(...)`), never a type.
            if (XppKeywords.Contains(typeName) || typeName.Equals("next", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var raw in m.Groups[3].Value.Split(','))
            {
                var varName = raw.Trim();
                if (varName.Length == 0 || XppKeywords.Contains(varName)) continue;
                scope.Bind(varName, typeName);
            }
        }

        // Method parameters: `(Type _a, Type _b = default)`
        foreach (Match m in Regex.Matches(cleaned, @"\(([^()]*)\)"))
        {
            foreach (var param in SplitTopLevel(m.Groups[1].Value))
            {
                var pm = Regex.Match(param.Trim(), @"^([A-Za-z_]\w*)\s+([A-Za-z_]\w*)");
                if (!pm.Success) continue;
                if (XppKeywords.Contains(pm.Groups[1].Value)) continue;
                scope.Bind(pm.Groups[2].Value, pm.Groups[1].Value);
            }
        }

        return scope;
    }

    /// <summary>The <c>using</c> directives in the code: imported namespaces and <c>using X = Ns.Type</c> aliases.</summary>
    private static (IReadOnlyList<string> Namespaces, HashSet<string> Aliases) CollectImports(string cleaned)
    {
        var namespaces = new List<string>();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(cleaned,
            @"(?<=^|[;{}])\s*using\s+(?:(?<alias>[A-Za-z_]\w*)\s*=\s*)?(?<ns>@?[A-Za-z_]\w*(?:\s*\.\s*@?[A-Za-z_]\w*)*)\s*;",
            RegexOptions.IgnoreCase | RegexOptions.Multiline))
        {
            if (m.Groups["alias"].Success) aliases.Add(m.Groups["alias"].Value);
            else if (!namespaces.Contains(m.Groups["ns"].Value)) namespaces.Add(m.Groups["ns"].Value);
        }
        return (namespaces, aliases);
    }

    private static bool IsCall(string code, int index)
    {
        while (index < code.Length && char.IsWhiteSpace(code[index])) index++;
        return index < code.Length && code[index] == '(';
    }

    private static bool? SafeDeclaresStaticField(IReferenceIndex index, string owner, string name, DeclaringKind kind)
    {
        try { return index.DeclaresStaticField(owner, name, kind); }
        catch { return null; }
    }

    // ── Main resolver ───────────────────────────────────────────────────────

    public static ResolveResult Resolve(string code, IReferenceIndex index)
        => Resolve(code, index, owner: null, ownMembers: null);

    /// <summary>
    /// Resolve <paramref name="code"/> written inside <paramref name="owner"/>, whose methods
    /// <paramref name="ownMembers"/> are known even when the index has not seen them yet: the
    /// method being added (recursion) and siblings added since the last index refresh.
    /// <paramref name="ownDeclaration"/> is the owner's declaration source: its <c>using</c>
    /// imports and constants are in scope for every method.
    /// </summary>
    public static ResolveResult Resolve(string code, IReferenceIndex index, string? owner, IReadOnlyCollection<string>? ownMembers, string? ownDeclaration = null)
    {
        var violations = new List<ReferenceViolation>();
        int verifiedCount = 0;
        var (cleaned, strings) = CleanCode(code);
        var locals = CollectLocals(cleaned);
        var maskedDeclaration = ownDeclaration is null ? "" : CleanCode(ownDeclaration).Cleaned;
        var imports = CollectImports(maskedDeclaration + "\n" + cleaned);

        var kindCache = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        // One provider connection for every enum this run asks about. Found member lists answer
        // for any spelling of the name; a miss only for the spelling that missed.
        using var enumScope = index.BeginEnumMemberScope();
        var enumHits = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var enumMisses = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<string> LookupKinds(string name)
        {
            if (!kindCache.TryGetValue(name, out var kinds))
            {
                try { kinds = index.SymbolKinds(name); }
                catch { kinds = Array.Empty<string>(); }
                kindCache[name] = kinds;
            }
            return kinds;
        }

        var extraKernelTypes = ExtraKernelTypes();
        bool IsKernel(string name)
            => KernelTypes.Contains(name) || Knowledge.KernelEdts.Contains(name) || KernelEnums.Contains(name) || extraKernelTypes.Contains(name);
        var ownSet = new HashSet<string>(ownMembers ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string>? LookupEnumMembers(string name)
        {
            if (enumHits.TryGetValue(name, out var cached)) return cached;
            if (enumMisses.Contains(name)) return null;
            var members = index.EnumMemberNames(name);
            if (members is null) enumMisses.Add(name);
            else enumHits[name] = members;
            return members;
        }

        bool VerifyEnumMember(string typeName, string member, int line)
        {
            var members = LookupEnumMembers(typeName);
            if (members is null)
            {
                if (!KernelEnums.Contains(typeName)) return false;
                violations.Add(new ReferenceViolation("unverified-enum-member", "warning", line,
                    $"{typeName}::{member}",
                    $"Kernel enum values for {typeName} could not be read from the metadata provider. Enable the bridge or verify with `d365fo get enum {typeName}`."));
                return true;
            }
            if (members.Contains(member, StringComparer.OrdinalIgnoreCase))
            {
                verifiedCount++;
                return true;
            }
            if (index.EnumMembersAreClrNames(typeName))
            {
                // Shipped, compiled X++ writes ConcurrencyModel::Optimistic; the CLR enum says OptimisticLock.
                violations.Add(new ReferenceViolation("unverified-enum-member", "warning", line,
                    $"{typeName}::{member}",
                    $"\"{member}\" is not among the CLR names of kernel enum {typeName} ({string.Join(", ", members.Take(20))}{(members.Count > 20 ? ", …" : "")}), " +
                    "which do not always match the X++ names. Check the value, for example in shipped code that uses it."));
                return true;
            }

            violations.Add(new ReferenceViolation("unknown-enum-member", "error", line,
                $"{typeName}::{member}",
                $"Enum value \"{member}\" is not declared by {typeName}. Use `d365fo get enum {typeName}` to inspect its values."));
            return true;
        }

        bool IsKnownType(string name)
            => XppBuiltinTypes.Contains(name)
               || IsKernel(name)
               || KernelTableCatalog.IsKernelTable(name)
               || locals.DeclaredNames.Contains(name)
               || LookupKinds(name).Count > 0
               || LookupEnumMembers(name) is not null;

        // ── 1. Label references (from original string literals) ─────────────
        foreach (var s in strings)
        {
            var modern = Regex.Match(s.Value, @"^@([A-Za-z][A-Za-z0-9_]*):([A-Za-z0-9_]+)$");
            var legacy = Regex.Match(s.Value, @"^@([A-Z]{2,4}\d+)$");
            if (modern.Success)
            {
                var fileId = modern.Groups[1].Value;
                var labelId = modern.Groups[2].Value;
                if (index.LabelExists(labelId, fileId))
                {
                    verifiedCount++;
                }
                else
                {
                    // Distinguish: known label file with missing id (error) vs unknown file (warning)
                    bool fileKnown;
                    try { fileKnown = index.LabelFileExists(fileId); } catch { fileKnown = false; }
                    violations.Add(new ReferenceViolation("unknown-label",
                        fileKnown ? "error" : "warning",
                        LineOf(code, s.Index),
                        $"@{fileId}:{labelId}",
                        fileKnown
                            ? $"Label id \"{labelId}\" not found in label file \"{fileId}\". Use `d365fo search label` to find the right id or `d365fo label create` to add it."
                            : $"Label file \"{fileId}\" not found in the index. If it is new, create the label first (`d365fo label create`), then re-run."));
                }
            }
            else if (legacy.Success)
            {
                var key = legacy.Groups[1].Value;
                if (index.LabelExists(key, null))
                {
                    verifiedCount++;
                }
                else
                {
                    violations.Add(new ReferenceViolation("unknown-label", "warning",
                        LineOf(code, s.Index), $"@{key}",
                        $"Legacy label \"@{key}\" not found in the labels index. Verify with `d365fo resolve label @{key}`."));
                }
            }
        }

        // The compiler does not report obsolete calls made from obsolete code.
        var callerObsolete = Regex.IsMatch(cleaned, @"\bSysObsolete(?:Attribute)?\b", RegexOptions.IgnoreCase);
        var obsoleteChecked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var definedHere = TypesDefinedOrExtended(cleaned);
        var classesHere = Regex.Matches(cleaned, @"\bclass\s+(\w+)", RegexOptions.IgnoreCase)
            .Select(c => c.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declaredTypes = TypesDefinedOrExtended(maskedDeclaration);
        void CheckObsolete(string owner, string member, DeclaringKind kind, int line)
        {
            if (!obsoleteChecked.Add($"{owner}.{member}")) return;
            if (ObsoleteCall(index, owner, member, kind, line, callerObsolete) is { } obsolete) violations.Add(obsolete);
            // A class may call its own internal members; an extension class in another model may not.
            if (!classesHere.Contains(owner) && InternalCall(index, owner, member, kind, line) is { } hidden) violations.Add(hidden);
        }

        // ── 2. Intrinsic functions ───────────────────────────────────────────
        foreach (Match m in Regex.Matches(cleaned,
            @"\b([A-Za-z]+[Ss]tr|tableNum|classNum|enumNum|enumCnt|fieldNum|extendedTypeNum)\s*\(\s*([A-Za-z_]\w*)\s*(?:,\s*([A-Za-z_]\w*)\s*)?\)",
            RegexOptions.IgnoreCase))
        {
            var fn = m.Groups[1].Value;
            if (!IntrinsicTargetTypes.TryGetValue(fn, out var expected)) continue; // not an intrinsic we know (e.g. subStr)
            var target = m.Groups[2].Value;
            var member = m.Groups[3].Success ? m.Groups[3].Value : null;
            int line = LineOf(cleaned, m.Index);

            if (locals.DeclaredNames.Contains(target) && !MemberIntrinsics.ContainsKey(fn)) { verifiedCount++; continue; }
            // A kernel class declares its members in binary: nothing here can judge them.
            if (MemberIntrinsics.ContainsKey(fn) && IsKernel(target)
                && !KernelTableCatalog.IsKernelTable(target))
            {
                verifiedCount++;
                continue;
            }

            var kinds = LookupKinds(target);
            var catalogKernelTable = kinds.Count == 0 && KernelTableCatalog.IsKernelTable(target);
            if (catalogKernelTable) kinds = ["table"];
            // A class declared in this snippet is not in the index yet.
            if (kinds.Count == 0 && locals.DeclaredNames.Contains(target)) { verifiedCount++; continue; }
            bool targetOk = expected is null
                ? (kinds.Count > 0 || SafeMenuItemExists(index, target))
                : kinds.Any(t => expected.Contains(t, StringComparer.OrdinalIgnoreCase))
                  || (expected.Contains("edt") && Knowledge.KernelEdts.Contains(target));

            if (!targetOk)
            {
                violations.Add(new ReferenceViolation("unknown-intrinsic-target", "error", line,
                    $"{m.Groups[1].Value}({target}{(member is not null ? $", {member}" : "")})",
                    expected is null
                        ? $"\"{target}\" not found in the index (checked symbols and menu items)."
                        : $"\"{target}\" is not a known {string.Join("/", expected)} in the index. Use `d365fo search any {target}` to find the correct name."));
                continue;
            }

            // Second argument: fieldStr(T, F) / methodStr(C, m) / tableFieldGroupStr(T, G)
            if (member is not null)
            {
                var fnLower = fn.ToLowerInvariant();
                if (fnLower is "fieldstr" or "fieldnum")
                {
                    var fieldExists = catalogKernelTable
                        ? TableSystemFields.Contains(member) || KernelTableCatalog.HasField(target, member)
                        : SafeFieldExists(index, target, member);
                    if (fieldExists)
                    {
                        verifiedCount++;
                    }
                    else
                    {
                        violations.Add(new ReferenceViolation("unknown-field", "error", line,
                            $"{target}.{member}",
                            $"Field \"{member}\" not found on {target} (checked fields, system fields, table extensions). Use `d365fo get table {target}`."));
                    }
                }
                else if (MemberIntrinsics.TryGetValue(fnLower, out var spec))
                {
                    // A member the snippet itself declares on that type is not indexed yet.
                    var declaredHere = definedHere.Contains(target) && XppDeclaration.Parse(cleaned, member) is not null;
                    if (!declaredHere && CheckIntrinsicMember(index, spec, target, member, line, kinds) is { } finding)
                    {
                        violations.Add(finding);
                    }
                    else
                    {
                        verifiedCount++;
                    }
                }
                else
                {
                    verifiedCount++;
                }
            }
            else
            {
                verifiedCount++;
            }
        }

        // ── 3. Static member access Type::member ─────────────────────────────
        foreach (Match m in Regex.Matches(cleaned, @"\b([A-Za-z_]\w*)\s*::\s*([A-Za-z_]\w*)"))
        {
            var typeName = m.Groups[1].Value;
            var member = m.Groups[2].Value;
            int line = LineOf(cleaned, m.Index);

            if (locals.DeclaredNames.Contains(typeName)) continue;
            if (IsNamespaceQualified(cleaned, m.Index))
            {
                // System.Text.RegularExpressions.Regex::Escape: a .NET type named by its namespace.
                // .NET assemblies are not in the index, so there is nothing to check it against.
                continue;
            }
            if (KernelTypes.Contains(typeName) || Knowledge.KernelEdts.Contains(typeName)
                || (extraKernelTypes.Contains(typeName) && !KernelEnums.Contains(typeName)))
            {
                verifiedCount++; // no metadata for kernel statics
                continue;
            }
            if (owner is not null && string.Equals(typeName, owner, StringComparison.OrdinalIgnoreCase)
                && (ownSet.Contains(member) || XppDeclaration.DeclaresStaticField(maskedDeclaration, member)))
            {
                verifiedCount++;
                continue;
            }

            var kinds = LookupKinds(typeName);
            if (kinds.Count == 0)
            {
                if (VerifyEnumMember(typeName, member, line)) continue;
                if (imports.Aliases.Contains(typeName)) continue;
                if (imports.Namespaces.Count > 0)
                {
                    violations.Add(new ReferenceViolation("unverified-type", "warning", line,
                        $"{typeName}::{member}",
                        $"\"{typeName}\" not found in the index. It can be a .NET type from an imported namespace " +
                        $"({string.Join(", ", imports.Namespaces)}); .NET types are not indexed, so it could not be checked."));
                    continue;
                }
                violations.Add(new ReferenceViolation("unknown-type", "error", line,
                    $"{typeName}::{member}",
                    $"\"{typeName}\" not found in the index. Use `d365fo search any {typeName}` to find the correct name. " +
                    $"If it is a kernel type or enum (not in the AOT metadata), add it to {ExtraKernelTypesKey}."));
                continue;
            }
            if (kinds.Contains("enum", StringComparer.OrdinalIgnoreCase))
            {
                // Preserve the existing treatment of AOT enums: enum extensions can contribute
                // members outside the base enum's indexed EnumValues list. Kernel enums have no
                // AOT extension/index row, so their membership is validated through the provider.
                if (KernelEnums.Contains(typeName) && !VerifyEnumMember(typeName, member, line))
                    verifiedCount++;
                else if (!KernelEnums.Contains(typeName))
                    verifiedCount++;
                continue;
            }

            var method = SafeFindMethod(index, typeName, member);
            if (method is null
                && !kinds.Contains("class", StringComparer.OrdinalIgnoreCase)
                && !kinds.Contains("table", StringComparer.OrdinalIgnoreCase))
            {
                // The index holds no methods for views, data entities and maps, so it cannot
                // prove one missing; only a class or table lookup can.
                violations.Add(new ReferenceViolation("unverified-static-member", "warning", line,
                    $"{typeName}::{member}",
                    $"\"{typeName}\" is a {string.Join("/", kinds)}; its methods are not indexed, so \"{member}\" could not be checked. " +
                    "Check the object's XML if unsure."));
                continue;
            }
            if (method is null && !IsCall(cleaned, m.Index + m.Length))
            {
                // No parentheses, so a constant or static field: the index holds neither, the
                // declarations do.
                if ((definedHere.Contains(typeName) && XppDeclaration.DeclaresStaticField(cleaned, member))
                    || (declaredTypes.Contains(typeName) && XppDeclaration.DeclaresStaticField(maskedDeclaration, member)))
                {
                    verifiedCount++;
                    continue;
                }
                switch (SafeDeclaresStaticField(index, typeName, member,
                    kinds.Contains("class", StringComparer.OrdinalIgnoreCase) ? DeclaringKind.Class : DeclaringKind.Table))
                {
                    case true:
                        verifiedCount++;
                        break;
                    case false:
                        violations.Add(new ReferenceViolation("unknown-static-member", "error", line,
                            $"{typeName}::{member}",
                            $"No constant or static field \"{member}\" in the declaration of {typeName}, its base types or their extensions. " +
                            $"Use `d365fo read class {typeName} --declaration`."));
                        break;
                    default:
                        violations.Add(new ReferenceViolation("unverified-static-member", "warning", line,
                            $"{typeName}::{member}",
                            $"\"{member}\" is not a method of {typeName}. It can be a constant or static field, but not every " +
                            "declaration in the inheritance chain could be read, so it could not be checked."));
                        break;
                }
                continue;
            }
            if (method is null)
            {
                violations.Add(new ReferenceViolation("unknown-static-member", "error", line,
                    $"{typeName}::{member}",
                    $"Static method \"{member}\" not found on {typeName} (checked inheritance chain and extensions). Use `d365fo get class {typeName}`."));
                continue;
            }
            verifiedCount++;
            CheckObsolete(typeName, member,
                kinds.Contains("class", StringComparer.OrdinalIgnoreCase) ? DeclaringKind.Class : DeclaringKind.Table, line);

            // Arity check when the call site and the signature are both parseable
            if (method.Signature is not null)
            {
                var arity = ParseSignatureArity(method.Signature, member);
                int afterMatch = m.Index + m.Length;
                int callOpen = cleaned.IndexOf('(', afterMatch);
                var between = callOpen == -1 ? "" : cleaned[afterMatch..callOpen];
                if (arity is not null && callOpen != -1 && between.Trim().Length == 0)
                {
                    var argsText = ExtractCallArgs(cleaned, callOpen);
                    if (argsText is not null)
                    {
                        var (count, asGeneric) = CountCallArgs(argsText);
                        bool Fits(int n) => n >= arity.Value.Min && n <= arity.Value.Max;
                        if (!Fits(count) && !Fits(asGeneric))
                        {
                            violations.Add(new ReferenceViolation("arity-mismatch", "error", line,
                                $"{typeName}::{member}",
                                $"Call passes {count} argument(s), but the indexed signature expects " +
                                (arity.Value.Min == arity.Value.Max ? $"{arity.Value.Min}" : $"{arity.Value.Min}–{arity.Value.Max}") +
                                $": {method.Signature.Trim()}"));
                        }
                    }
                }
            }
        }

        // ── 4. Declared types ────────────────────────────────────────────────
        var reportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var typeName in locals.Bindings.Values)
        {
            if (!reportedTypes.Add(typeName)) continue;
            if (IsKnownType(typeName))
            {
                verifiedCount++;
            }
            else
            {
                string? fieldEdt = null;
                try { fieldEdt = index.EdtOfFieldNamed(typeName); } catch { /* the plain hint stays */ }
                violations.Add(new ReferenceViolation("unknown-type", "warning", 0, typeName,
                    $"Declared type \"{typeName}\" not found in the index. " +
                    (fieldEdt is not null
                        ? $"\"{typeName}\" is the name of a table field, not a type: most fields of that name use the EDT {fieldEdt}. Use that type. "
                        : "") +
                    $"If it is a kernel class this is a false positive (add it to {ExtraKernelTypesKey}); otherwise use `d365fo search any {typeName}`."));
            }
        }

        // ── 5. Bound buffer member access var.Field / var.method() ──────────
        foreach (var (varName, typeName) in locals.Bindings)
        {
            var kinds = LookupKinds(typeName);
            bool catalogKernelTable = kinds.Count == 0 && KernelTableCatalog.IsKernelTable(typeName);
            bool isTableLike = kinds.Any(t => TableLikeTypes.Contains(t)) || catalogKernelTable;
            bool isClass = !isTableLike && kinds.Contains("class", StringComparer.OrdinalIgnoreCase);
            if (!isTableLike && !isClass) continue;

            var checkedMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(cleaned,
                $@"(?<![\w.]){Regex.Escape(varName)}\s*\.\s*([A-Za-z_]\w*)\s*(\()?", RegexOptions.IgnoreCase))
            {
                var member = m.Groups[1].Value;
                bool isCall = m.Groups[2].Success;
                if (!checkedMembers.Add($"{member}:{isCall}")) continue;
                int line = LineOf(cleaned, m.Index);

                if (isCall)
                {
                    bool builtin = isTableLike
                        ? TableBuiltinMethods.Contains(member)
                        : ObjectBuiltinMethods.Contains(member)
                          || (KernelClassMethods.TryGetValue(typeName, out var kernelMembers) && kernelMembers.Contains(member));
                    if (builtin || SafeFindMethod(index, typeName, member) is not null)
                    {
                        verifiedCount++;
                        CheckObsolete(typeName, member, isClass ? DeclaringKind.Class : DeclaringKind.Table, line);
                    }
                    else
                    {
                        violations.Add(new ReferenceViolation("unknown-method", "warning", line,
                            $"{typeName}.{member}()",
                            $"Method \"{member}\" not found on {typeName} (checked builtins, inheritance, extensions). " +
                            $"Verify with `d365fo get {(isTableLike ? "table" : "class")} {typeName}`."));
                    }
                }
                else if (isTableLike)
                {
                    var fieldExists = catalogKernelTable
                        ? TableSystemFields.Contains(member) || KernelTableCatalog.HasField(typeName, member)
                        : SafeFieldExists(index, typeName, member);
                    // `buffer.SomeMap::method()` names a map, not a field.
                    if (!fieldExists && NamesMap(cleaned, m.Index + m.Length)) continue;
                    if (fieldExists)
                    {
                        verifiedCount++;
                    }
                    else
                    {
                        violations.Add(new ReferenceViolation("unknown-field", "error", line,
                            $"{typeName}.{member}",
                            $"Field \"{member}\" not found on {typeName} (checked fields, system fields, table extensions). Use `d365fo get table {typeName}`."));
                    }
                }
            }
        }

        // ── 5b. What a chain of calls returns at each link ───────────────────
        violations.AddRange(CheckChains(cleaned, index, locals, SelfType(owner, maskedDeclaration), ownSet, LookupKinds));

        // ── 6. What wrappers and event handlers bind to ──────────────────────
        violations.AddRange(CheckWrappers(cleaned, index));
        violations.AddRange(CheckHandlers(cleaned, index));

        return new ResolveResult(violations, verifiedCount);
    }

    private static bool SafeMenuItemExists(IReferenceIndex index, string name)
    {
        try { return index.MenuItemExists(name); } catch { return false; }
    }

    private static MethodLookup? SafeFindMethod(IReferenceIndex index, string owner, string method)
    {
        try { return index.FindMethod(owner, method); } catch { return null; }
    }

    private static bool SafeFieldExists(IReferenceIndex index, string table, string field)
    {
        if (TableSystemFields.Contains(field)) return true;
        try { return index.FieldExists(table, field); } catch { return false; }
    }
}
