using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: a table or menu item whose OperationalDomain is missing or not the expected one.</summary>
    public const string OperationalDomainProperty = "operational-domain-property";

    /// <summary>Lint category: a table or menu item whose SubscriberAccessLevel is missing or not the expected one.</summary>
    public const string SubscriberAccessLevelProperty = "subscriber-access-level-property";

    /// <summary>
    /// The monikers of the property rules. The BP extensions of the newer Microsoft build packages
    /// that an Azure DevOps build pipeline restores report them. The xppbp of a development
    /// environment on an older platform does not, so a clean local BP check meets them first in
    /// the pull request build.
    /// </summary>
    public static readonly IReadOnlyList<string> PipelinePropertyMonikers =
    [
        "BPCheckTableOperationalDomainPropertyNotSpecified",
        "BPCheckTableOperationalDomainPropertyUnexpected",
        "BPCheckTableSubscriberAccessLevelPropertyNotSpecified",
        "BPCheckTableSubscriberAccessLevelPropertyUnexpected",
        "BPCheckMenuItemOperationalDomainPropertyNotSpecified",
        "BPCheckMenuItemOperationalDomainPropertyUnexpected",
        "BPCheckMenuItemSubscriberAccessLevelPropertyNotSpecified",
        "BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected",
    ];

    private static readonly string[] AccessPermissions = ["Correct", "Create", "Delete", "Invoke", "Read", "Update"];

    /// <summary>One finding of the property rules: the object, its kind, the moniker and the pipeline's message.</summary>
    public sealed record PropertyFinding(string Object, string Kind, string Moniker, string Message)
    {
        /// <summary>The lint category the moniker belongs to.</summary>
        public string Category => Moniker.Contains("OperationalDomain", StringComparison.Ordinal)
            ? OperationalDomainProperty : SubscriberAccessLevelProperty;
    }

    /// <summary>
    /// The pipeline's OperationalDomain and SubscriberAccessLevel findings on the <c>AxTable</c>,
    /// <c>AxMenuItemAction</c> and <c>AxMenuItemDisplay</c> files of the models, per category.
    /// <paramref name="formAllLocal"/> says whether every data source table of a form is Local
    /// (null when that cannot be read). Without it the Display-on-a-Local-form rule does not apply.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<LintHit>> PipelineProperties(
        IEnumerable<(string Model, string ModelDir)> models, Func<string, bool?>? formAllLocal)
    {
        var hits = new Dictionary<string, List<LintHit>>
        {
            [OperationalDomainProperty] = [],
            [SubscriberAccessLevelProperty] = [],
        };
        foreach (var (model, dir) in models)
        {
            foreach (var folder in new[] { "AxTable", "AxMenuItemAction", "AxMenuItemDisplay" })
            {
                var path = Path.Combine(dir, folder);
                if (!Directory.Exists(path)) continue;
                foreach (var file in Directory.EnumerateFiles(path, "*.xml"))
                {
                    XElement root;
                    try { root = XElement.Load(file); }
                    catch { continue; }
                    foreach (var f in PropertyFindings(root, Path.GetFileNameWithoutExtension(file), formAllLocal))
                    {
                        hits[f.Category].Add(new LintHit(f.Object, model,
                            $"{f.Moniker}: {f.Message} {PropertyFix(f)}"));
                    }
                }
            }
        }
        return hits.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<LintHit>)kv.Value);
    }

    /// <summary>
    /// The findings of one table or menu item, with the pipeline's monikers and message texts.
    /// <list type="bullet">
    /// <item>A table (not one that extends another, which takes both from its base): NotSpecified
    /// when an element is missing. OperationalDomain is Unexpected when missing, when a TempDB,
    /// InMemory or Staging table states anything but Local, or when the value is not a domain.
    /// The message names the expected value: Local, else Company or Shared from
    /// SaveDataPerCompany (default Yes). A regular table that states another domain is not judged. SubscriberAccessLevel must be No Access (every right Deny)
    /// on a Local table and must set some right on the others.</item>
    /// <item>A menu item: NotSpecified when an element is missing. An Action item on a class must
    /// be No Access, a Display item on a class must set some right, and a Display item on a form
    /// whose data sources are all Local, with an OperationalDomain set, must be Local and No Access.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<PropertyFinding> PropertyFindings(XElement root, string fileName, Func<string, bool?>? formAllLocal = null)
    {
        var kind = root.Name.LocalName;
        if (kind is not ("AxTable" or "AxMenuItemAction" or "AxMenuItemDisplay")) return [];
        var name = RootValue(root, "Name") ?? fileName;
        // NotSpecified is the enum's default: written out, it is still not set.
        var domain = RootValue(root, "OperationalDomain") is { } set && !set.Equals("NotSpecified", StringComparison.OrdinalIgnoreCase) ? set : "";
        var hasDomain = domain.Length > 0;
        var hasAccess = RootChild(root, "SubscriberAccessLevel") is not null;
        var rights = (RootChild(root, "SubscriberAccessLevel")?.Elements() ?? [])
            .GroupBy(e => e.Name.LocalName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.Ordinal);
        bool NoAccess() => AccessPermissions.All(p => rights.TryGetValue(p, out var v) && string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase));

        var found = new List<PropertyFinding>();
        void Add(string moniker, string message) => found.Add(new PropertyFinding(name, kind, moniker, message));
        const string NotSet = "The {0} property is not set.";

        if (kind == "AxTable")
        {
            if (RootValue(root, "Extends") is not null) return found;
            var (expected, localOnly, why) = ExpectedTableDomain(root);
            if (!hasDomain) Add("BPCheckTableOperationalDomainPropertyNotSpecified", string.Format(NotSet, "OperationalDomain"));
            if (!hasDomain || DomainUnexpected(domain, expected, localOnly))
                Add("BPCheckTableOperationalDomainPropertyUnexpected", $"The Expected value for OperationalDomain property is {expected}, because the value for property {why}.");
            if (!hasAccess) Add("BPCheckTableSubscriberAccessLevelPropertyNotSpecified", string.Format(NotSet, "SubscriberAccessLevel"));
            if (localOnly)
            {
                if (!NoAccess())
                    Add("BPCheckTableSubscriberAccessLevelPropertyUnexpected", $"The Expected value for SubscriberAccessLevel property is No Access, because the value for property {why}.");
            }
            else if (rights.Count == 0)
            {
                Add("BPCheckTableSubscriberAccessLevelPropertyUnexpected",
                    "The Expected value for SubscriberAccessLevel property is Read, because the value for property SubscriberAccessLevel is Unset.");
            }
            return found;
        }

        var display = kind == "AxMenuItemDisplay";
        // Form is the metadata default for every menu item kind, so a file leaves it out.
        var objectType = RootValue(root, "ObjectType") ?? "Form";
        if (!hasDomain) Add("BPCheckMenuItemOperationalDomainPropertyNotSpecified", string.Format(NotSet, "OperationalDomain"));
        if (!hasAccess) Add("BPCheckMenuItemSubscriberAccessLevelPropertyNotSpecified", string.Format(NotSet, "SubscriberAccessLevel"));
        if (string.Equals(objectType, "Class", StringComparison.OrdinalIgnoreCase))
        {
            if (!display && !NoAccess())
                Add("BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected",
                    "The Expected value for SubscriberAccessLevel property is No Access, because the menu item type is Action and ObjectType is Class.");
            // A Display item on a class with any right set passes the pipeline. Only an unset one is reported.
            if (display && rights.Count == 0)
                Add("BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected",
                    "The Expected value for SubscriberAccessLevel property is Read/Update/Create/Correct/Delete/Invoke, because the menu item type is Display and ObjectType is Class.");
        }
        else if (display && hasDomain && formAllLocal is not null
                 && string.Equals(objectType, "Form", StringComparison.OrdinalIgnoreCase)
                 && RootValue(root, "Object") is { } form && formAllLocal(form) == true)
        {
            // Only with an OperationalDomain set: where it is missing the pipeline reports
            // NotSpecified and nothing else, even for a form over TempDB tables.
            const string Why = "because the OperationalDomain property on all data sources is Local.";
            if (!string.Equals(domain, "Local", StringComparison.OrdinalIgnoreCase))
                Add("BPCheckMenuItemOperationalDomainPropertyUnexpected", $"The Expected value for OperationalDomain property is Local, {Why}");
            if (!NoAccess())
                Add("BPCheckMenuItemSubscriberAccessLevelPropertyUnexpected", $"The Expected value for SubscriberAccessLevel property is No Access, {Why}");
        }
        return found;
    }

    /// <summary>
    /// The OperationalDomain a table should have and why, in the checker's words: Local for a
    /// TempDB, InMemory or Staging table (which also need No Access), else Company or Shared from
    /// SaveDataPerCompany, which defaults to Yes.
    /// </summary>
    public static (string Domain, bool LocalOnly, string Why) ExpectedTableDomain(XElement table)
    {
        var type = RootValue(table, "TableType") ?? "";
        if (type.Equals("TempDB", StringComparison.OrdinalIgnoreCase)) return ("Local", true, "TableType is TempDB");
        if (type.Equals("InMemory", StringComparison.OrdinalIgnoreCase)) return ("Local", true, "TableType is InMemory");
        if (string.Equals(RootValue(table, "TableGroup"), "Staging", StringComparison.OrdinalIgnoreCase)) return ("Local", true, "TableGroup is Staging");
        var perCompany = RootValue(table, "SaveDataPerCompany") is not { } v || !(v.Equals("No", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
        return perCompany ? ("Company", false, "SaveDataPerCompany is Yes") : ("Shared", false, "SaveDataPerCompany is No");
    }

    /// <summary>
    /// Whether a table's stated OperationalDomain is reported as unexpected. A Local-only table
    /// (TempDB, InMemory, Staging) must state Local, and any table must state one of Company,
    /// Shared or Local. A regular table that states a domain other than the one its
    /// SaveDataPerCompany gives is left alone: shipped tables do that on purpose (hundreds of
    /// framework and DMF tables state Local), so it is a decision, not a slip.
    /// </summary>
    private static bool DomainUnexpected(string domain, string expected, bool localOnly)
    {
        if (localOnly) return !string.Equals(domain, "Local", StringComparison.OrdinalIgnoreCase);
        return !(domain.Equals("Company", StringComparison.OrdinalIgnoreCase) || domain.Equals("Shared", StringComparison.OrdinalIgnoreCase)
                 || domain.Equals("Local", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The domain a table's own file states, or the one it is expected to have when it states none.</summary>
    public static string TableDomain(XElement table)
        => RootValue(table, "OperationalDomain") ?? ExpectedTableDomain(table).Domain;

    private static string PropertyFix(PropertyFinding f)
    {
        var kind = f.Kind switch { "AxTable" => "table", "AxMenuItemAction" => "menuitemaction", _ => "menuitemdisplay" };
        return f.Category == OperationalDomainProperty
            ? $"Set it with `d365fo modify property {kind} {f.Object} OperationalDomain --value <Company|Shared|Local>`."
            : $"Set each right with `d365fo modify property {kind} {f.Object} SubscriberAccessLevel.Read --value <Allow|Deny>` (No Access is all six rights Deny).";
    }

    private static XElement? RootChild(XElement root, string name) => root.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string? RootValue(XElement root, string name)
        => RootChild(root, name)?.Value.Trim() is { Length: > 0 } v ? v : null;
}
