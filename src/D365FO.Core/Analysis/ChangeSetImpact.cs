using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Analysis;

/// <summary>
/// Change-set impact over a git diff: what a branch changed in the AOT, the database sync it needs,
/// who depends on what it changed, the entry points it adds without a privilege, the BP suppressions
/// it adds and the test classes that name what it changed. <c>analyze impact --git</c> and MCP
/// <c>analyze</c> with <c>mode=impact</c> and <c>gitBase</c> run it.
/// </summary>
/// <remarks>
/// Read-only. The diff is taken like a pull request's: from the merge base of the base and the head.
/// Without a head it is the working tree, uncommitted and untracked files included. The index answers
/// the dependents, the privileges and the tests, so a stale index gives a stale answer for those three.
/// </remarks>
public static class ChangeSetImpact
{
    /// <summary>One AOT object the diff touches.</summary>
    /// <param name="Kind">The AOT folder (<c>AxTable</c>, <c>AxClass</c> …), or <c>Descriptor</c> for a model descriptor.</param>
    /// <param name="Name">The object, from its file name.</param>
    /// <param name="Model">The model folder above the AOT folder.</param>
    /// <param name="Change">added, modified, deleted or renamed.</param>
    /// <param name="From">The old name of a renamed object.</param>
    /// <param name="Path">The file, relative to the repository root.</param>
    public sealed record ChangedObject(string Kind, string Name, string Model, string Change, string? From, string Path);

    /// <summary>Database sync levels, weakest first.</summary>
    public static readonly string[] SyncLevels = ["None", "Module", "Full"];

    /// <summary>
    /// AOT kinds whose change needs a database sync, and why. Conservative: a kind is here when any
    /// change to it can alter what the sync writes. <c>AxQuery</c> is decided per object (a view or
    /// entity built on it). Everything else (classes, forms, menu items, labels, reports) needs none.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ModuleSyncKinds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AxTable"] = "the sync creates the table's columns and indexes",
            ["AxTableExtension"] = "the sync adds the extension's fields and indexes to the table",
            ["AxTableCollection"] = "table collections decide which tables are shared in the database",
            ["AxView"] = "the sync creates the view in SQL",
            ["AxViewExtension"] = "the sync recreates the extended view in SQL",
            ["AxDataEntityView"] = "a data entity is a SQL view the sync creates",
            ["AxDataEntityViewExtension"] = "the sync recreates the extended entity view in SQL",
            ["AxEdt"] = "fields typed on the EDT take its type and string size in the database",
            ["AxEdtExtension"] = "an EDT extension can change the string size of every field typed on it",
            ["AxEnum"] = "the sync writes enum values to the database",
            ["AxEnumExtension"] = "the sync assigns the integer values of enum extension values",
            ["AxConfigurationKey"] = "configuration keys decide which tables and fields exist in the database",
            ["AxSecurityRole"] = "the sync writes security metadata to the database",
            ["AxSecurityRoleExtension"] = "the sync writes security metadata to the database",
            ["AxSecurityDuty"] = "the sync writes security metadata to the database",
            ["AxSecurityDutyExtension"] = "the sync writes security metadata to the database",
            ["AxSecurityPrivilege"] = "the sync writes security metadata to the database",
            ["AxSecurityPolicy"] = "the sync writes security policies (XDS) to the database",
        };

    private static readonly HashSet<string> MenuItemKinds =
        new(StringComparer.OrdinalIgnoreCase) { "AxMenuItemDisplay", "AxMenuItemAction", "AxMenuItemOutput" };

    private static readonly Regex ExtendsClause = new(
        @"\bclass\s+\w+\s+extends\s+(?<base>\w+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AttributeSuppression = new(
        @"SuppressBPWarning\s*\(\s*['""](?<moniker>[^'""]+)['""]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>What the dependents list cannot contain, so a short list is not read as complete.</summary>
    public const string DependentsNotCovered =
        "references in X++ code (find_references), and everything StructuralWhereUsed lists as not covered: "
        + StructuralWhereUsed.NotCovered;

    /// <summary>What this command does not check at all.</summary>
    public const string NotChecked =
        "service operations as entry points, and the duty and role chain above a privilege (security coverage answers both)";

    /// <summary>Most objects the dependents and tests are looked up for.</summary>
    public const int MaxObjectsLookedUp = 300;

    /// <summary>Split <c>base</c>, <c>base..head</c> or <c>base...head</c>.</summary>
    public static bool TryParseRange(string? spec, out string baseRev, out string? headRev)
    {
        baseRev = "";
        headRev = null;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        spec = spec.Trim();
        var dots = spec.IndexOf("..", StringComparison.Ordinal);
        if (dots < 0) { baseRev = spec; return true; }
        baseRev = spec[..dots];
        var rest = spec[(dots + 2)..];
        if (rest.StartsWith('.')) rest = rest[1..];
        headRev = rest.Length == 0 ? null : rest;
        return baseRev.Length > 0 && !rest.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>
    /// Parse one path of <c>git diff --name-status</c> into the AOT object it holds, or null when it is
    /// no AOT object (labels, project files, scripts). AOT XML lives at
    /// <c>…/&lt;Package&gt;/&lt;Model&gt;/Ax&lt;Kind&gt;/&lt;Name&gt;.xml</c>, a descriptor at
    /// <c>…/&lt;Package&gt;/Descriptor/&lt;Model&gt;.xml</c>.
    /// </summary>
    public static (string Kind, string Name, string Model)? ParseAotPath(string path)
    {
        if (!path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return null;
        var seg = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length < 3) return null;
        var folder = seg[^2];
        var name = seg[^1][..^4];
        if (string.Equals(folder, "Descriptor", StringComparison.OrdinalIgnoreCase))
            return ("Descriptor", name, name);
        if (folder.Length > 2 && folder.StartsWith("Ax", StringComparison.Ordinal) && char.IsUpper(folder[2]))
            return (folder, name, seg[^3]);
        return null;
    }

    /// <summary>The sync level one changed object needs, and why. Null why for None.</summary>
    public static (string Level, string? Why) SyncFor(ChangedObject o, bool queryFeedsAView)
    {
        if (o.Kind == "Descriptor")
            return o.Change is "added" or "deleted" or "renamed"
                ? ("Full", "a model was added or removed, so every model's schema is synchronized")
                : ("None", null);
        if (ModuleSyncKinds.TryGetValue(o.Kind, out var why)) return ("Module", why);
        if ((o.Kind.Equals("AxQuery", StringComparison.OrdinalIgnoreCase)
             || o.Kind.Equals("AxQuerySimpleExtension", StringComparison.OrdinalIgnoreCase)) && queryFeedsAView)
            return ("Module", "a view or data entity in the index is built on this query");
        return ("None", null);
    }

    /// <param name="repo">The index, or null to report the diff and the sync level only.</param>
    /// <param name="repoPath">The git work tree (root, subfolder or linked worktree), or null for the current folder.</param>
    /// <param name="baseRev">The base revision. The diff starts at its merge base with the head.</param>
    /// <param name="headRev">The head revision, or null for the working tree (uncommitted and untracked files included).</param>
    /// <param name="limit">Most dependents and tests listed. The counts stay complete.</param>
    public static ToolResult<object> Run(MetadataRepository? repo, string? repoPath, string baseRev, string? headRev, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(baseRev))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A base revision is required.",
                "Pass --git <base>[..<head>], for example --git origin/main or --git HEAD~5.");
        if (limit <= 0) limit = 50;
        var started = System.Diagnostics.Stopwatch.StartNew();

        var start = string.IsNullOrWhiteSpace(repoPath) ? Directory.GetCurrentDirectory() : repoPath!;
        if (!Directory.Exists(start)) return WorkspaceReview.NotAGitRepo(start);
        (int Exit, string StdOut, string StdErr) top;
        try { top = WorkspaceReview.RunGit(["-C", start, "rev-parse", "--show-toplevel"]); }
        catch (System.ComponentModel.Win32Exception)
        {
            return ToolResult<object>.Fail("GIT_NOT_FOUND", "git could not be started.",
                "Install git and make sure it is on PATH.");
        }
        var root = top.StdOut.Trim();
        if (top.Exit != 0 || root.Length == 0) return WorkspaceReview.NotAGitRepo(start);
        root = Path.GetFullPath(root);

        (int, string, string) Git(params string[] args) =>
            WorkspaceReview.RunGit(new[] { "-C", root, "-c", "core.quotepath=off", "--no-pager" }.Concat(args));

        if (baseRev.StartsWith('-') || headRev?.StartsWith('-') == true)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A revision cannot start with '-'.",
                "Pass a branch, tag or commit.");

        // Refuse a revision git does not know instead of answering "nothing changed".
        foreach (var rev in new[] { baseRev, headRev }.Where(r => r is not null))
        {
            var (e, _, err) = Git("rev-parse", "--verify", "--quiet", rev + "^{commit}");
            if (e != 0)
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{rev}' is not a commit in {root}.",
                    "Check the name with `git rev-parse " + rev + "`. Fetch first if it is a remote branch." + (err.Length > 0 ? " " + err.Trim() : ""));
        }
        var (mbExit, mbOut, mbErr) = Git("merge-base", baseRev, headRev ?? "HEAD");
        if (mbExit != 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.GitFailed,
                $"'{baseRev}' and '{headRev ?? "HEAD"}' have no merge base.", mbErr.Trim());
        var mergeBase = mbOut.Trim();

        var diffArgs = new List<string> { "diff", "--name-status", "-M", mergeBase };
        if (headRev is not null) diffArgs.Add(headRev);
        var (dExit, dOut, dErr) = Git(diffArgs.ToArray());
        if (dExit != 0) return ToolResult<object>.Fail(D365FoErrorCodes.GitFailed, dErr.Trim());

        var lines = dOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var untracked = new List<string>();
        if (headRev is null)
        {
            var (uExit, uOut, _) = Git("ls-files", "--others", "--exclude-standard");
            if (uExit == 0)
                untracked = uOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        var objects = new List<ChangedObject>();
        int otherFiles = 0;
        void Add(string status, string path, string? oldPath)
        {
            var parsed = ParseAotPath(path);
            if (parsed is null) { otherFiles++; return; }
            var (kind, name, model) = parsed.Value;
            var change = status[0] switch
            {
                'A' => "added",
                'D' => "deleted",
                'R' => "renamed",
                'C' => "added",
                _ => "modified",
            };
            string? from = null;
            if (change == "renamed" && oldPath is not null)
            {
                var old = ParseAotPath(oldPath);
                from = old?.Name;
                if (old is not null && string.Equals(old.Value.Name, name, StringComparison.OrdinalIgnoreCase)) change = "modified";
            }
            objects.Add(new ChangedObject(kind, name, model, change, from, path));
        }
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            if (parts[0].StartsWith('R') || parts[0].StartsWith('C'))
            {
                if (parts.Length >= 3) Add(parts[0], parts[2], parts[1]);
            }
            else Add(parts[0], parts[1], null);
        }
        foreach (var path in untracked) Add("A", path, null);

        var warnings = new List<string>();
        var changedNames = new HashSet<string>(objects.Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
        bool indexed;
        try { indexed = repo is not null && repo.GetModelSourceStates().Count > 0; }
        catch (Exception) { indexed = false; }
        if (!indexed)
            warnings.Add("No index: dependents, entry-point privileges and tests were not checked. Only the diff and the sync level are answered.");

        // ---- dependents (structural where-used of what changed) ----
        var lookups = objects
            .Where(o => o.Change != "added" && o.Kind != "Descriptor" && !o.Name.Contains('.'))
            .Select(o => (Object: o, Name: o.Change == "renamed" && o.From is not null ? o.From : o.Name))
            .ToList();
        if (lookups.Count > MaxObjectsLookedUp)
        {
            warnings.Add($"{lookups.Count} changed objects. Dependents were looked up for the first {MaxObjectsLookedUp} only.");
            lookups = lookups.Take(MaxObjectsLookedUp).ToList();
        }
        var dependents = new List<(string Of, MetadataRepository.StructuralReference Ref)>();
        int inChangeSet = 0;
        var queriesFeedingViews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (indexed)
        {
            foreach (var (name, r) in repo!.FindStructuralReferences(lookups.Select(l => l.Name).ToList()))
            {
                if (r.Via == "Query" && (r.Kind == "View" || r.Kind == "DataEntityView")) queriesFeedingViews.Add(name);
                if (changedNames.Contains(r.Name)) { inChangeSet++; continue; }
                dependents.Add((name, r));
            }
        }
        // A query extension is named Query.Suffix. A view on the base query is what the sync recreates.
        bool QueryFeedsAView(ChangedObject o)
        {
            var name = o.Kind.Equals("AxQuerySimpleExtension", StringComparison.OrdinalIgnoreCase) && o.Name.Contains('.')
                ? o.Name[..o.Name.IndexOf('.')]
                : o.Name;
            if (queriesFeedingViews.Contains(name)) return true;
            // An added query, or one past the lookup cap: ask for it on its own.
            if (!indexed || !o.Kind.StartsWith("AxQuery", StringComparison.OrdinalIgnoreCase)
                || lookups.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
            return repo!.FindStructuralReferences(name)
                .Any(r => r.Via == "Query" && (r.Kind == "View" || r.Kind == "DataEntityView"));
        }

        // ---- sync level ----
        var syncRows = objects.Select(o =>
        {
            var (level, why) = SyncFor(o, QueryFeedsAView(o));
            return (Object: o, Level: level, Why: why);
        }).ToList();
        var level = syncRows.Count == 0 ? "None"
            : SyncLevels[syncRows.Max(r => Array.IndexOf(SyncLevels, r.Level))];
        if (objects.Any(o => o.Kind.StartsWith("AxQuery", StringComparison.OrdinalIgnoreCase)) && !indexed)
            warnings.Add("Changed queries were counted as None: without an index the views and entities built on them are unknown.");

        // ---- new entry points without a privilege ----
        string? ReadHead(string path)
        {
            if (headRev is null)
            {
                var full = Path.Combine(root, path);
                try { return File.Exists(full) ? File.ReadAllText(full) : null; } catch (IOException) { return null; }
            }
            var (e, o, _) = Git("show", headRev + ":" + path);
            return e == 0 ? o : null;
        }
        string? ReadBase(string path)
        {
            var (e, o, _) = Git("show", mergeBase + ":" + path);
            return e == 0 ? o : null;
        }

        // A privilege grants a menu item through EntryPoints/…/ObjectName and a data entity through
        // DataEntityPermissions/…/Name. The index keeps only the first, so privilege XML is read too:
        // the ones in the change, then any other privilege in the repository that names a candidate.
        var granted = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void ReadGrants(string path, string privilege, string? text)
        {
            if (text is null) return;
            try
            {
                var names = XDocument.Parse(text).Descendants()
                    .Where(e => (e.Name.LocalName == "ObjectName" && e.Parent?.Name.LocalName == "AxSecurityEntryPointReference")
                             || (e.Name.LocalName == "Name" && e.Parent?.Name.LocalName == "AxSecurityDataEntityPermission"))
                    .Select(e => e.Value.Trim());
                foreach (var n in names)
                {
                    if (!granted.TryGetValue(n, out var set)) granted[n] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(privilege);
                }
            }
            catch (System.Xml.XmlException) { warnings.Add($"{path} is not well-formed XML. Its grants were not read."); }
        }
        foreach (var p in objects.Where(o => o.Kind == "AxSecurityPrivilege" && o.Change != "deleted"))
            ReadGrants(p.Path, p.Name, ReadHead(p.Path));

        var candidates = new List<ChangedObject>();
        foreach (var o in objects.Where(o => o.Change == "added" || o.Change == "renamed"))
        {
            bool candidate = MenuItemKinds.Contains(o.Kind);
            if (!candidate && o.Kind == "AxDataEntityView")
            {
                var text = ReadHead(o.Path);
                candidate = text is not null && Regex.IsMatch(text, @"<IsPublic>\s*Yes\s*</IsPublic>", RegexOptions.IgnoreCase);
            }
            if (candidate) candidates.Add(o);
        }
        bool Granted(ChangedObject o) =>
            granted.ContainsKey(o.Name) || (indexed && repo!.FindPrivilegesGranting(o.Name).Count > 0);
        var open = candidates.Where(o => !Granted(o)).ToList();
        if (open.Count > 0)
        {
            var grepArgs = new List<string> { "grep", "-l", "-F", "-w" };
            if (headRev is null) grepArgs.Add("--untracked");
            foreach (var o in open) { grepArgs.Add("-e"); grepArgs.Add(o.Name); }
            if (headRev is not null) grepArgs.Add(headRev);
            grepArgs.Add("--");
            grepArgs.Add("*/AxSecurityPrivilege/*.xml");
            var (gExit, gOut, _) = Git(grepArgs.ToArray());
            if (gExit is 0)
            {
                foreach (var line in gOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    // With a revision git names the file "<rev>:<path>".
                    var path = headRev is not null && line.StartsWith(headRev + ":", StringComparison.Ordinal)
                        ? line[(headRev.Length + 1)..] : line;
                    ReadGrants(path, Path.GetFileNameWithoutExtension(path), ReadHead(path));
                }
            }
        }
        var newEntryPoints = candidates.Where(o => !Granted(o))
            .Select(o => new { kind = o.Kind, name = o.Name, model = o.Model })
            .ToList();
        int entryPointsChecked = candidates.Count;
        if (entryPointsChecked > 0 && !indexed)
            warnings.Add("Entry points were checked against the privileges in the repository only, not against the index.");

        // ---- new BP suppressions ----
        var suppressions = new List<object>();
        foreach (var f in objects.Where(o => o.Kind == "AxIgnoreDiagnosticList" && o.Change != "deleted"))
        {
            var before = ReadSuppressions(f.Change == "added" ? null : ReadBase(f.Path));
            var after = ReadSuppressions(ReadHead(f.Path));
            foreach (var s in after.Where(a => !before.Contains(a)))
                suppressions.Add(new { source = "suppression list", moniker = s.Moniker, path = s.Path, justification = s.Justification, file = f.Path });
        }
        {
            // The prefixes are named so diff.noprefix or diff.mnemonicPrefix in the user's config
            // cannot hide the file name, and with it every added attribute.
            var gArgs = new List<string>
            {
                "diff", "--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/",
                "-U0", "-G", "SuppressBPWarning", mergeBase,
            };
            if (headRev is not null) gArgs.Add(headRev);
            var (gExit, gOut, _) = Git(gArgs.ToArray());
            if (gExit == 0)
            {
                string? file = null;
                foreach (var raw in gOut.Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (line.StartsWith("+++ ", StringComparison.Ordinal))
                    {
                        file = line.StartsWith("+++ b/", StringComparison.Ordinal) ? line[6..] : null;
                        continue;
                    }
                    if (file is null || !line.StartsWith('+')) continue;
                    foreach (Match m in AttributeSuppression.Matches(line))
                        suppressions.Add(new { source = "attribute", moniker = m.Groups["moniker"].Value, path = (string?)null, justification = (string?)null, file });
                }
            }
            foreach (var path in untracked.Where(p => p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
            {
                string text;
                try { text = File.ReadAllText(Path.Combine(root, path)); } catch (IOException) { continue; }
                foreach (Match m in AttributeSuppression.Matches(text))
                    suppressions.Add(new { source = "attribute", moniker = m.Groups["moniker"].Value, path = (string?)null, justification = (string?)null, file = path });
            }
        }

        // ---- tests that name what changed ----
        object? tests = null;
        if (indexed)
            tests = FindTests(repo!, objects, ReadHead, limit, warnings);

        var depItems = dependents
            .OrderBy(d => d.Of, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Ref.Kind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Ref.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(d => new { of = d.Of, kind = d.Ref.Kind, name = d.Ref.Name, model = d.Ref.Model, element = d.Ref.Element, via = d.Ref.Via })
            .ToList();

        return ToolResult<object>.Success(new
        {
            repo = root,
            @base = baseRev,
            head = headRev ?? "working tree",
            mergeBase,
            counts = new
            {
                changedFiles = lines.Count + untracked.Count,
                untrackedFiles = headRev is null ? untracked.Count : (int?)null,
                aotObjects = objects.Count,
                otherFiles,
            },
            byKind = Tally(objects.Select(o => o.Kind)),
            byModel = Tally(objects.Select(o => o.Model)),
            byChange = Tally(objects.Select(o => o.Change)),
            dbSync = new
            {
                level,
                objects = syncRows.Count(r => r.Level != "None"),
                why = syncRows.Where(r => r.Level != "None")
                    .OrderByDescending(r => Array.IndexOf(SyncLevels, r.Level))
                    .ThenBy(r => r.Object.Kind, StringComparer.Ordinal).ThenBy(r => r.Object.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new { level = r.Level, kind = r.Object.Kind, name = r.Object.Name, change = r.Object.Change, why = r.Why })
                    .ToList(),
                rule = "Module for tables, table extensions, views, data entities, EDTs, enums, configuration keys, "
                     + "security objects and queries a view or entity is built on. Full for an added or removed model. "
                     + "None for everything else (classes, forms, menu items, labels, reports).",
            },
            objects = objects
                .OrderBy(o => o.Kind, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .Select(o => new { kind = o.Kind, name = o.Name, model = o.Model, change = o.Change, from = o.From, path = o.Path })
                .ToList(),
            dependents = indexed ? new
            {
                source = "index",
                scope = MetadataRepository.StructuralReferenceSources,
                notCovered = DependentsNotCovered,
                lookedUp = lookups.Count,
                count = dependents.Count,
                inChangeSet,
                truncated = dependents.Count > depItems.Count,
                byObject = Tally(dependents.Select(d => d.Of)),
                byKind = Tally(dependents.Select(d => d.Ref.Kind)),
                items = depItems,
            } : null,
            newEntryPoints = new
            {
                scope = "menu items and public data entities added in the change, against the privileges in the repository"
                      + (indexed ? " and in the index" : ""),
                @checked = entryPointsChecked,
                withoutPrivilege = newEntryPoints.Count,
                items = newEntryPoints,
            },
            newSuppressions = new { count = suppressions.Count, items = suppressions },
            tests,
            notChecked = NotChecked,
            elapsedMs = started.ElapsedMilliseconds,
        }, warnings.Count > 0 ? warnings : null);
    }

    private sealed record Suppression(string Moniker, string Path, string? Justification);

    private static HashSet<Suppression> ReadSuppressions(string? xml)
    {
        var set = new HashSet<Suppression>();
        if (string.IsNullOrWhiteSpace(xml)) return set;
        try
        {
            foreach (var d in XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "Diagnostic"))
            {
                string? Child(string n) => d.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim();
                var moniker = Child("Moniker");
                if (string.IsNullOrEmpty(moniker)) continue;
                set.Add(new Suppression(moniker, Child("Path") ?? "", Child("Justification")));
            }
        }
        catch (System.Xml.XmlException) { }
        return set;
    }

    /// <summary>
    /// The SysTest classes whose method bodies name a changed object: from the source index for
    /// indexed models, from the class XML on disk for test classes in custom models that are not.
    /// </summary>
    private static object FindTests(MetadataRepository repo, List<ChangedObject> objects, Func<string, string?> readHead,
        int limit, List<string> warnings)
    {
        var testClasses = repo.FindTestClasses();
        var testNames = new HashSet<string>(testClasses.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var states = repo.GetModelSourceStates();
        var ftsModels = states.Where(s => s.Level >= SourceIndexLevel.ClassesAndTables).Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var customModels = states.Where(s => s.IsCustom).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var testModelsFts = testClasses.Select(t => t.Model).Where(ftsModels.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var diskClasses = testClasses.Where(t => !ftsModels.Contains(t.Model) && customModels.Contains(t.Model)).ToList();
        var skipped = testClasses.Where(t => !ftsModels.Contains(t.Model) && !customModels.Contains(t.Model)).ToList();

        var names = objects
            .Where(o => o.Kind != "Descriptor" && o.Kind != "AxIgnoreDiagnosticList" && !o.Name.Contains('.'))
            .Where(o => !testNames.Contains(o.Name))
            .Select(o => o.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxObjectsLookedUp)
            .ToList();

        var refs = new Dictionary<string, (string Model, SortedSet<string> Names)>(StringComparer.OrdinalIgnoreCase);
        void Hit(string cls, string model, string name)
        {
            if (!refs.TryGetValue(cls, out var e)) refs[cls] = e = (model, new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
            e.Names.Add(name);
        }
        foreach (var name in names)
            foreach (var (cls, model) in repo.FindClassesMentioning(name, testModelsFts))
                if (testNames.Contains(cls)) Hit(cls, model, name);

        if (diskClasses.Count > 0 && names.Count > 0)
        {
            var rx = new Regex(@"\b(" + string.Join("|", names.Select(Regex.Escape)) + @")\b", RegexOptions.IgnoreCase);
            foreach (var t in diskClasses)
            {
                if (string.IsNullOrEmpty(t.SourcePath) || !File.Exists(t.SourcePath)) continue;
                string text;
                try { text = File.ReadAllText(t.SourcePath); } catch (IOException) { continue; }
                foreach (Match m in rx.Matches(text))
                    Hit(t.Name, t.Model, names.First(n => string.Equals(n, m.Value, StringComparison.OrdinalIgnoreCase)));
            }
        }

        var changedTests = objects.Where(o => testNames.Contains(o.Name)).Select(o => o.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A test class the change adds is not in the index yet. Its declaration says whether it is one.
        foreach (var o in objects.Where(o => o.Kind == "AxClass" && o.Change != "deleted" && !testNames.Contains(o.Name)))
        {
            var text = readHead(o.Path);
            var m = text is null ? Match.Empty : ExtendsClause.Match(text);
            if (m.Success && (string.Equals(m.Groups["base"].Value, "SysTestCase", StringComparison.OrdinalIgnoreCase)
                              || testNames.Contains(m.Groups["base"].Value)))
                changedTests.Add(o.Name);
        }

        if (testClasses.Count == 0)
            warnings.Add("The index holds no class that extends SysTestCase, so no test was found.");
        if (skipped.Count > 0)
            warnings.Add($"{skipped.Count} test classes in {skipped.Select(s => s.Model).Distinct(StringComparer.OrdinalIgnoreCase).Count()} "
                       + "standard models without a source index were not searched.");

        var all = refs.Select(kv => new
            {
                @class = kv.Key,
                model = kv.Value.Model,
                changed = changedTests.Contains(kv.Key),
                references = kv.Value.Names.ToList(),
            })
            .Concat(changedTests.Where(c => !refs.ContainsKey(c)).Select(c => new
            {
                @class = c,
                model = objects.First(o => string.Equals(o.Name, c, StringComparison.OrdinalIgnoreCase)).Model,
                changed = true,
                references = new List<string>(),
            }))
            .OrderBy(t => t.@class, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new
        {
            source = testModelsFts.Count > 0 ? (diskClasses.Count > 0 ? "fts+scan" : "fts") : (diskClasses.Count > 0 ? "scan" : "none"),
            rule = "classes that extend SysTestCase and name a changed object in a method body, plus test classes the change touches",
            testClasses = testClasses.Count,
            searched = testClasses.Count - skipped.Count,
            count = all.Count,
            truncated = all.Count > limit,
            items = all.Take(limit).ToList(),
        };
    }

    private static Dictionary<string, int> Tally(IEnumerable<string> keys) =>
        keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
}
