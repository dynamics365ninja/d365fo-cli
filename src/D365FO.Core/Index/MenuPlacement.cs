using D365FO.Core.Scaffolding;

namespace D365FO.Core.Index;

/// <summary>
/// "Where in the navigation is menu item X": every menu that holds the item, after the menu's
/// extensions are merged in, with the path of sub-menus to it and the routes from <c>MainMenu</c>
/// through menu references. Shared by <c>find menu-placement</c> and the MCP
/// <c>search (type=menu-placement)</c> route.
/// </summary>
/// <remarks>
/// The index records menu items but not menus, so this reads every <c>AxMenu</c> and
/// <c>AxMenuExtension</c> file under the metadata roots: about 300 files on a full platform.
/// Module menus hang off <c>MainMenu</c> through menu references that its extensions add, so a
/// placement is only reachable once those extensions are merged.
/// </remarks>
public static class MenuPlacement
{
    public const string RootMenu = "MainMenu";
    private const int MaxRoutesPerPlacement = 10;

    public static ToolResult<object> Find(MetadataRepository repo, string? name)
        => Find(repo, name, AotMetadataReader.ListMetadataFiles("AxMenu"), AotMetadataReader.ListMetadataFiles("AxMenuExtension"));

    internal static ToolResult<object> Find(MetadataRepository repo, string? name,
        IReadOnlyList<string> menuFiles, IReadOnlyList<string> extensionFiles)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A menu item or object name is required.",
                "Pass a menu item, e.g. `CustTableListPage`, or the form, class or report it opens, e.g. `CustTable`.");
        var target = name.Trim();

        // A menu item by that name wins. Otherwise the name is an object, and its menu items are placed.
        var items = new List<MenuItemInfo>();
        string matchedBy;
        if (repo.FindMenuItemsByName(target) is { Count: > 0 } named) { items.AddRange(named); matchedBy = "menuItem"; }
        else
        {
            items.AddRange(repo.FindMenuItemsByObject(target));
            matchedBy = items.Count > 0 ? "object" : "name";
        }
        // The name can also be an object that other menu items open (CustTable is a menu item and a form).
        // Those are named, so an answer about the item is not read as one about the object.
        var alsoOpenedBy = matchedBy == "menuItem"
            ? repo.FindMenuItemsByObject(target)
                .Where(o => !items.Any(i => i.Kind == o.Kind && string.Equals(i.Name, o.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(o => new { name = o.Name, kind = o.Kind }).ToList()
            : [];
        // A Display and an Output item can share a name and open different objects, so the type counts too.
        bool Wanted(MenuNodeMetadata node) => items.Count > 0
            ? ItemOf(node, items) is not null
            : string.Equals(node.MenuItemName, target, StringComparison.OrdinalIgnoreCase);

        if (menuFiles.Count == 0)
            return ToolResult<object>.Fail("SOURCE_UNAVAILABLE", "No AxMenu files were found under the metadata roots.",
                "Set the packages path (`d365fo init` or D365FO_PACKAGES_PATH) so the menus can be read.");

        var warnings = new List<string>();
        var menus = LoadMenus(menuFiles, extensionFiles, warnings);
        var labels = new LabelCache(repo);

        // Where every menu is referenced from: menu name -> (referencing menu, path of nodes to the reference).
        var referencedFrom = new Dictionary<string, List<(string Menu, IReadOnlyList<MenuNodeMetadata> Path)>>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<(string Menu, IReadOnlyList<MenuNodeMetadata> Path)>();
        foreach (var menu in menus.Values)
            Walk(menu.Metadata.Elements, [], (node, path) =>
            {
                if (IsReference(node) && !string.IsNullOrEmpty(node.MenuName))
                {
                    if (!referencedFrom.TryGetValue(node.MenuName!, out var list)) referencedFrom[node.MenuName!] = list = [];
                    list.Add((menu.Metadata.Name, path));
                }
                else if (IsMenuItem(node) && Wanted(node))
                    hits.Add((menu.Metadata.Name, path));
            });

        var placements = hits
            .OrderBy(h => h.Menu, StringComparer.OrdinalIgnoreCase)
            .Select(h =>
            {
                var node = h.Path[^1];
                var routes = Routes(h.Menu, referencedFrom, [], 0).Take(MaxRoutesPerPlacement + 1).ToList();
                var moreRoutes = routes.Count > MaxRoutesPerPlacement;
                if (moreRoutes) routes.RemoveAt(MaxRoutesPerPlacement);
                var inMenu = h.Path.Select(n => NodeLabel(n, menus, labels, items)).ToList();
                return new
                {
                    menuItem = node.MenuItemName,
                    menuItemType = TypeOf(node),
                    menu = h.Menu,
                    elementPath = h.Path.Select(n => n.Name).ToList(),
                    reachableFromMainMenu = routes.Count > 0,
                    routesTruncated = moreRoutes ? true : (bool?)null,
                    navigation = routes.Count > 0
                        ? routes.Select(r => string.Join(" > ", r.Select(n => NodeLabel(n, menus, labels, items)).Concat(inMenu))).ToList()
                        : [string.Join(" > ", new[] { MenuLabel(h.Menu, menus, labels) }.Concat(inMenu))],
                };
            })
            .ToList();

        var hint = placements.Count > 0 ? null
            : items.Count == 0
                ? $"No menu item named '{target}' or opening an object named '{target}' is indexed, and no menu holds it. "
                  + $"Check the spelling with `search any {target}`."
                : "No menu holds these menu items. They may be reached from a workspace tile, a form button or code: "
                  + $"`find references {items[0].Name}` lists those."
                  + (alsoOpenedBy.Count == 0 ? "" : $" Other menu items open an object named '{target}': see alsoOpenedBy, and place them by name.");
        return ToolResult<object>.Success(new
        {
            target,
            matchedBy,
            menuItems = items.Select(i => new { name = i.Name, kind = i.Kind, @object = i.Object, label = labels.Text(i.Label), model = i.Model }).ToList(),
            alsoOpenedBy = alsoOpenedBy.Count == 0 ? null : alsoOpenedBy,
            count = placements.Count,
            placements,
            menusRead = menus.Count,
            extensionsMerged = menus.Values.Sum(m => m.Extensions),
            hint,
        }, warnings.Count == 0 ? null : warnings);
    }

    private sealed record LoadedMenu(MenuMetadata Metadata, int Extensions);

    /// <summary>Every menu with its extensions merged. An extension that will not merge is left out and named.</summary>
    private static Dictionary<string, LoadedMenu> LoadMenus(IReadOnlyList<string> menuFiles,
        IReadOnlyList<string> extensionFiles, List<string> warnings)
    {
        var extensionsOf = extensionFiles
            .GroupBy(f => Path.GetFileNameWithoutExtension(f).Split('.')[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var menus = new Dictionary<string, LoadedMenu>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in menuFiles)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            string xml;
            try { xml = File.ReadAllText(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warnings.Add($"Could not read menu '{name}': {ex.Message}"); continue; }

            var extensions = new List<(string Name, string Xml)>();
            foreach (var path in extensionsOf.GetValueOrDefault(name) ?? [])
            {
                try { extensions.Add((Path.GetFileNameWithoutExtension(path), File.ReadAllText(path))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { warnings.Add($"Could not read menu extension '{Path.GetFileNameWithoutExtension(path)}': {ex.Message}"); }
            }
            try
            {
                menus[name] = Merge(name, xml, extensions, warnings);
            }
            catch (System.Xml.XmlException ex) { warnings.Add($"Could not parse menu '{name}': {ex.Message}"); }
            catch (InvalidDataException ex) { warnings.Add($"Could not read menu '{name}': {ex.Message}"); }
        }
        return menus;
    }

    private static LoadedMenu Merge(string name, string xml, List<(string Name, string Xml)> extensions, List<string> warnings)
    {
        if (extensions.Count == 0) return new(AotMetadataProjection.Menu(xml), 0);
        try { return new(AotMetadataProjection.Menu(xml, extensions.Select(e => e.Xml)), extensions.Count); }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
        {
            // One extension that will not merge must not hide the rest. Add them back in rounds, since an
            // extension may place its elements after ones a sibling extension adds.
            var good = new List<(string Name, string Xml)>();
            var remaining = extensions.ToList();
            var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var progress = true; progress && remaining.Count > 0;)
            {
                progress = false;
                foreach (var extension in remaining.ToList())
                {
                    try
                    {
                        AotMetadataProjection.Menu(xml, good.Append(extension).Select(e => e.Xml));
                        good.Add(extension);
                        remaining.Remove(extension);
                        progress = true;
                    }
                    catch (Exception inner) when (inner is InvalidDataException or System.Xml.XmlException)
                    { errors[extension.Name] = inner.Message; }
                }
            }
            foreach (var extension in remaining)
                warnings.Add($"Menu extension '{extension.Name}' was left out: {errors[extension.Name]}");
            try { return new(AotMetadataProjection.Menu(xml, good.Select(e => e.Xml)), good.Count); }
            catch (Exception again) when (again is InvalidDataException or System.Xml.XmlException)
            {
                warnings.Add($"The extensions of menu '{name}' do not merge together ({again.Message}). Only the menu's own elements were read.");
                return new(AotMetadataProjection.Menu(xml), 0);
            }
        }
    }

    private static void Walk(IReadOnlyList<MenuNodeMetadata> nodes, IReadOnlyList<MenuNodeMetadata> path,
        Action<MenuNodeMetadata, IReadOnlyList<MenuNodeMetadata>> visit)
    {
        foreach (var node in nodes)
        {
            var here = path.Append(node).ToList();
            visit(node, here);
            if (node.Children.Count > 0) Walk(node.Children, here, visit);
        }
    }

    /// <summary>The routes from <c>MainMenu</c> to <paramref name="menu"/>, each a path of nodes ending in a menu reference.</summary>
    private static IEnumerable<IReadOnlyList<MenuNodeMetadata>> Routes(string menu,
        Dictionary<string, List<(string Menu, IReadOnlyList<MenuNodeMetadata> Path)>> referencedFrom,
        HashSet<string> visiting, int depth)
    {
        if (string.Equals(menu, RootMenu, StringComparison.OrdinalIgnoreCase)) { yield return []; yield break; }
        if (depth > 8 || !visiting.Add(menu)) yield break;
        foreach (var (parent, path) in referencedFrom.GetValueOrDefault(menu) ?? [])
            foreach (var above in Routes(parent, referencedFrom, visiting, depth + 1))
                yield return [.. above, .. path];
        visiting.Remove(menu);
    }

    private static bool IsReference(MenuNodeMetadata n) => n.Type is "MenuReference";
    private static bool IsMenuItem(MenuNodeMetadata n) => n.Type is "MenuItem";

    // The menu XML leaves the type out for a Display item.
    private static string TypeOf(MenuNodeMetadata n) => string.IsNullOrEmpty(n.MenuItemType) ? "Display" : n.MenuItemType!;

    private static MenuItemInfo? ItemOf(MenuNodeMetadata node, List<MenuItemInfo> items) => items.FirstOrDefault(i =>
        string.Equals(i.Name, node.MenuItemName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(i.Kind, TypeOf(node), StringComparison.OrdinalIgnoreCase));

    private static string NodeLabel(MenuNodeMetadata node, Dictionary<string, LoadedMenu> menus, LabelCache labels, List<MenuItemInfo> items)
    {
        if (labels.Text(node.Label) is { } own) return own;
        if (IsReference(node) && node.MenuName is { } referenced) return MenuLabel(referenced, menus, labels);
        if (IsMenuItem(node) && node.MenuItemName is { } mi)
            return labels.Text(ItemOf(node, items)?.Label) ?? mi;
        return node.Name;
    }

    private static string MenuLabel(string menu, Dictionary<string, LoadedMenu> menus, LabelCache labels)
        => menus.TryGetValue(menu, out var m) ? labels.Text(m.Metadata.Label) ?? menu : menu;

    /// <summary>Label tokens resolved once each, en-US first.</summary>
    private sealed class LabelCache(MetadataRepository repo)
    {
        private readonly Dictionary<string, string?> _cache = new(StringComparer.Ordinal);

        public string? Text(string? label)
        {
            if (string.IsNullOrWhiteSpace(label)) return null;
            if (!label.StartsWith('@')) return label;
            if (_cache.TryGetValue(label, out var cached)) return cached ?? label;
            var matches = repo.ResolveLabel(label);
            var text = (matches.FirstOrDefault(m => string.Equals(m.Language, "en-US", StringComparison.OrdinalIgnoreCase))
                        ?? matches.FirstOrDefault())?.Value;
            _cache[label] = string.IsNullOrWhiteSpace(text) ? null : text;
            return _cache[label] ?? label;
        }
    }
}
