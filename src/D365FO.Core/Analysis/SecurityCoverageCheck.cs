using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// Checks that each menu item, data entity and service operation in scope is reachable from a
/// role: some privilege grants it, that privilege sits in a duty or directly in a role, and the
/// duty sits in a role. Role and duty extensions count. The scope is a model, or the objects a
/// git diff touches (<c>security coverage --model</c> / <c>--changed</c>, MCP
/// <c>security_info(mode=coverage)</c> with no <c>object</c>).
/// </summary>
/// <remarks>
/// Only the chain in metadata is seen. Roles and assignments made in the database, licence and
/// configuration keys, and whether a role is assigned to anyone are not. A gap names the first
/// link the index cannot prove: <c>privilege</c> (no privilege grants it), <c>duty</c> (its
/// privileges are in no duty and no role) or <c>role</c> (their duties are in no role).
/// </remarks>
public static class SecurityCoverageCheck
{
    private static readonly Dictionary<string, string> EntryPointFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AxMenuItemDisplay"] = "MenuItemDisplay",
        ["AxMenuItemAction"] = "MenuItemAction",
        ["AxMenuItemOutput"] = "MenuItemOutput",
        ["AxDataEntityView"] = "DataEntity",
        ["AxService"] = "ServiceOperation",
    };

    /// <summary>Run the check.</summary>
    /// <param name="repo">The index.</param>
    /// <param name="model">Model to check. With <paramref name="changed"/> it narrows the changed objects to this model.</param>
    /// <param name="changed">Check only the objects changed in git against <paramref name="baseRev"/>.</param>
    /// <param name="baseRev">Revision to compare against, from its merge base with <c>HEAD</c>. Default <c>HEAD</c> (uncommitted and untracked work).</param>
    /// <param name="repoPath">A path in the git work tree. Default the current directory.</param>
    /// <param name="limit">Most gaps to list. 0 lists every gap.</param>
    public static ToolResult<object> Run(MetadataRepository repo, string? model, bool changed,
        string? baseRev = null, string? repoPath = null, int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (!changed && string.IsNullOrWhiteSpace(model))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Name the scope: a model, or the objects changed in git.",
                "Pass --model <MODEL>, or --changed [--base <REV>] (MCP: model, or changed=true).");
        if (limit < 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "limit must be 0 or more.");

        if (!ModelFilter.TryResolve(repo, model, out var resolvedModel, out var modelFailure))
            return modelFailure!;

        var warnings = new List<string>();
        IReadOnlyList<SecurityEntryPointRef> scope;
        object? changeInfo = null;

        if (changed)
        {
            var b = string.IsNullOrWhiteSpace(baseRev) ? "HEAD" : baseRev!;
            var failure = WorkspaceReview.TryListChangedFiles(repoPath, b, headRev: null, includeUntracked: true,
                fromMergeBase: true, out var root, out var files, out var mergeBase);
            if (failure is not null) return failure;
            scope = ChangedEntryPoints(repo, root, files, resolvedModel, warnings, out var changedObjects);
            changeInfo = new { repo = root, baseRev = b, mergeBase, changedFiles = files.Count, changedObjects };
        }
        else
        {
            scope = repo.ListSecurityEntryPoints(resolvedModel!);
        }

        var graph = repo.LoadSecurityGrantGraph();

        // An index built before schema v26 holds no data entity grant at all. Every entity would
        // then read as ungranted, so entities are left out rather than reported as gaps.
        var entitiesNotChecked = 0;
        if (graph.DataEntityGrantRows == 0)
        {
            entitiesNotChecked = scope.Count(e => e.EntryPointType == "DataEntity");
            if (entitiesNotChecked > 0)
                scope = scope.Where(e => e.EntryPointType != "DataEntity").ToList();
        }

        var gaps = new List<object>();
        int covered = 0, noPrivilege = 0, noDuty = 0, noRole = 0;
        foreach (var ep in scope)
        {
            var gap = Check(graph, ep);
            if (gap is null) { covered++; continue; }
            switch (gap.MissingLink)
            {
                case "privilege": noPrivilege++; break;
                case "duty": noDuty++; break;
                default: noRole++; break;
            }
            gaps.Add(gap);
        }

        var byKind = scope.GroupBy(e => e.EntryPointType, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        if (graph.ExtensionGrantRows == 0 && graph.DataEntityGrantRows == 0)
            warnings.Add("The index holds no role or duty extensions and no data entity grants. It was built before " +
                         "schema v26 or not read again since. Run `d365fo index refresh`: until then an object granted " +
                         "only through a role or duty extension shows as a gap.");
        if (entitiesNotChecked > 0)
            warnings.Add($"{entitiesNotChecked} data entities were not checked: the index holds no data entity grant. " +
                         "Run `d365fo index refresh` to read them.");
        if (scope.Count == 0)
            warnings.Add(changed
                ? "No menu item, data entity or service changed in the diff, so nothing was checked."
                : $"Model '{resolvedModel}' has no indexed menu item, data entity or service operation, so nothing was checked.");
        warnings.Add("Only metadata is read. Roles, duties and assignments made in the database, licence and " +
                     "configuration keys, and whether a role is assigned to anyone are not checked.");

        var total = gaps.Count;
        var listed = limit == 0 ? gaps : gaps.Take(limit).ToList();
        return ToolResult<object>.Success(new
        {
            mode = changed ? "changed" : "model",
            model = resolvedModel,
            changes = changeInfo,
            @checked = scope.Count,
            byKind,
            covered,
            dataEntitiesNotChecked = entitiesNotChecked > 0 ? entitiesNotChecked : (int?)null,
            gapCount = total,
            gapsByMissingLink = new { privilege = noPrivilege, duty = noDuty, role = noRole },
            gaps = listed,
            truncated = listed.Count < total ? true : (bool?)null,
        }, warnings);
    }

    /// <summary>The first missing link for <paramref name="ep"/>, or null when a role reaches it.</summary>
    internal static SecurityCoverageGap? Check(SecurityGrantGraph graph, SecurityEntryPointRef ep)
    {
        graph.EntryPointPrivileges.TryGetValue(SecurityGrantGraph.Key(ep.EntryPointType, ep.Name, ep.Operation), out var privileges);
        if (privileges is null || privileges.Count == 0)
            return Gap(ep, "privilege", "No privilege grants it.", null, null);

        if (privileges.Any(graph.PrivilegesInRole.Contains)) return null;
        var duties = privileges
            .SelectMany(p => graph.PrivilegeDuties.TryGetValue(p, out var d) ? d : (IEnumerable<string>)Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (duties.Count == 0)
            return Gap(ep, "duty", "Its privileges are in no duty and in no role.", privileges, null);
        if (duties.Any(graph.DutiesInRole.Contains)) return null;
        return Gap(ep, "role", "The duties that hold its privileges are in no role.", privileges, duties);
    }

    private static SecurityCoverageGap Gap(SecurityEntryPointRef ep, string missing, string reason,
        IEnumerable<string>? privileges, IReadOnlyList<string>? duties) =>
        new(ep.EntryPointType, ep.Name, ep.Operation, ep.Model, missing, reason,
            privileges?.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), duties);

    /// <summary>
    /// The entry points among <paramref name="files"/>: changed menu items, data entities and
    /// every operation of a changed service. A file is read as
    /// <c>…/&lt;Model&gt;/&lt;AxFolder&gt;/&lt;Name&gt;.xml</c>. A deleted file is skipped.
    /// </summary>
    private static List<SecurityEntryPointRef> ChangedEntryPoints(MetadataRepository repo, string root,
        IEnumerable<string> files, string? model, List<string> warnings, out int changedObjects)
    {
        var list = new List<SecurityEntryPointRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        changedObjects = 0;
        foreach (var rel in files)
        {
            if (!rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            if (!EntryPointFolders.TryGetValue(parts[^2], out var type)) continue;
            var fileModel = parts[^3];
            if (model is not null && !string.Equals(fileModel, model, StringComparison.OrdinalIgnoreCase)) continue;
            var full = Path.Combine(root, rel);
            if (!File.Exists(full)) { deleted++; continue; }
            var name = Path.GetFileNameWithoutExtension(rel);
            if (!seen.Add(type + "|" + name)) continue;
            changedObjects++;

            if (type != "ServiceOperation")
            {
                list.Add(new SecurityEntryPointRef(type, name, null, fileModel));
                continue;
            }
            var ops = ServiceOperationsFromFile(full);
            if (ops is null)
            {
                ops = repo.GetServiceOperationNames(name);
                warnings.Add($"Service '{name}' could not be read from {rel}. Its indexed operations were checked instead.");
            }
            if (ops.Count == 0)
                warnings.Add($"Service '{name}' has no operations, so it was not checked.");
            list.AddRange(ops.Select(op => new SecurityEntryPointRef(type, name, op, fileModel)));
        }
        if (deleted > 0)
            warnings.Add($"{deleted} deleted menu item, data entity or service file(s) were skipped.");

        // A model that is not indexed has none of its privileges, duties or roles in the index, so
        // its objects can only show as gaps.
        var indexed = repo.ListModels().Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unindexed = list.Select(e => e.Model!).Where(m => !indexed.Contains(m))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        if (unindexed.Count > 0)
            warnings.Add($"Changed objects belong to models that are not in the index: {string.Join(", ", unindexed)}. " +
                         "The privileges, duties and roles of those models are not seen, so their objects can show as gaps. " +
                         "Index them (`d365fo index sync <model>`) to check them.");
        return list;
    }

    private static IReadOnlyList<string>? ServiceOperationsFromFile(string path)
    {
        try
        {
            var doc = XDocument.Load(path);
            return doc.Descendants()
                .Where(e => e.Name.LocalName == "AxServiceOperation")
                .Select(e => e.Elements().FirstOrDefault(c => c.Name.LocalName == "Name")?.Value.Trim())
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }
}

/// <summary>
/// An entry point no role reaches. <see cref="MissingLink"/> is the first link the index cannot
/// prove: <c>privilege</c>, <c>duty</c> or <c>role</c>. <see cref="Privileges"/> lists the
/// privileges that grant it (for <c>duty</c> and <c>role</c>), <see cref="Duties"/> the duties
/// that hold them (for <c>role</c>).
/// </summary>
public sealed record SecurityCoverageGap(
    string Kind,
    string Name,
    string? Operation,
    string? Model,
    string MissingLink,
    string Reason,
    IReadOnlyList<string>? Privileges,
    IReadOnlyList<string>? Duties);
