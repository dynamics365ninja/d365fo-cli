using D365FO.Core;
using D365FO.Core.Index;
using Spectre.Console;
using Spectre.Console.Cli;
using D365FO.Core.Bridge;

namespace D365FO.Cli.Commands.Get;

public sealed class GetTableCommand : Command<GetTableCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--include <PARTS>")]
        [System.ComponentModel.Description("Comma list of parts: fields,indexes,relations,deleteActions,fieldGroups,methods — or all. Default: every part but methods (a large table declares hundreds; `methodCount` says how many were left out). With --merged: fields,indexes,relations,fieldGroups.")]
        public string? Include { get; init; }

        [CommandOption("--merged")]
        [System.ComponentModel.Description("Return the EFFECTIVE shape: the base table with every TableExtension folded in, each member labelled with the object that contributes it. This is what the AOS sees; the plain output is the base table alone.")]
        public bool Merged { get; init; }

        [CommandOption("--brief")]
        [System.ComponentModel.Description("Summary only: properties, field name/type/EDT, index names and fields, relation names and related table. A fraction of the full answer — read it first, then ask for the parts you need. Combines with --include methods (each method's name, static flag, return type and its base type); not with other parts or --merged.")]
        public bool Brief { get; init; }
    }

    /// <summary>The parts <c>--include</c> selects, keyed by their JSON name.</summary>
    internal static readonly string[] Parts = ["fields", "indexes", "relations", "deleteActions", "fieldGroups", "methods"];

    /// <summary>
    /// Parse <c>--include</c>. Null means the default: every part but methods, which on a
    /// table like SalesLine is most of a ~44k-token answer to "what fields does it have".
    /// </summary>
    internal static bool TryParseInclude(string? include, out HashSet<string> parts, out ToolResult<object>? failure)
    {
        parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        failure = null;
        if (string.IsNullOrWhiteSpace(include))
        {
            parts.UnionWith(Parts.Where(p => p != "methods"));
            return true;
        }

        foreach (var raw in include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(raw, "all", StringComparison.OrdinalIgnoreCase)) { parts.UnionWith(Parts); continue; }
            var part = Parts.FirstOrDefault(p => string.Equals(p, raw.Replace("-", ""), StringComparison.OrdinalIgnoreCase));
            if (part is null)
            {
                failure = ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--include: unknown part '{raw}'.",
                    "Use a comma list of: " + string.Join(", ", Parts) + " — or all.");
                return false;
            }
            parts.Add(part);
        }
        return true;
    }

    /// <summary>
    /// The parts <c>--include</c> names one by one — not those <c>all</c> or the default
    /// brings in — so a part that cannot be served is refused only when it was asked for.
    /// </summary>
    internal static HashSet<string> NamedParts(string? include)
    {
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(include)) return named;
        foreach (var raw in include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = Parts.FirstOrDefault(p => string.Equals(p, raw.Replace("-", ""), StringComparison.OrdinalIgnoreCase));
            if (part is not null) named.Add(part);
        }
        return named;
    }

    /// <summary>
    /// Drop the unselected parts from a bridge payload (the serialised AxTable, whose
    /// collections are named like the parts) and say how many methods were left out.
    /// </summary>
    internal static int ApplyInclude(System.Text.Json.Nodes.JsonObject payload, HashSet<string> parts)
    {
        var omitted = 0;
        foreach (var part in Parts.Where(p => !parts.Contains(p)))
        {
            var key = payload.Select(kv => kv.Key)
                .FirstOrDefault(k => string.Equals(k, part, StringComparison.OrdinalIgnoreCase));
            if (key is null) continue;
            if (part == "methods" && payload[key] is System.Text.Json.Nodes.JsonArray methods)
                payload["methodCount"] = omitted = methods.Count;
            payload.Remove(key);
        }
        return omitted;
    }

    /// <summary>
    /// <c>--brief</c>: the summary shape (<see cref="D365FO.Core.Analysis.TableBrief"/>), from
    /// the bridge when it answers, else from the index. A fixed shape, so <c>--include</c> and
    /// <c>--merged</c> are refused rather than ignored.
    /// </summary>
    internal static ToolResult<object> Brief(Settings settings)
    {
        // The brief adds one part on request: methods. Any other part, or the merged view, is
        // a different shape and is refused rather than ignored.
        var withMethods = false;
        if (!string.IsNullOrWhiteSpace(settings.Include))
        {
            var named = settings.Include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            withMethods = named.Length > 0 && named.All(p => p.Equals("methods", StringComparison.OrdinalIgnoreCase));
        }
        if ((!string.IsNullOrWhiteSpace(settings.Include) && !withMethods) || settings.Merged)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--brief is a fixed summary shape and combines only with --include methods, not with "
                + (settings.Merged ? "--merged." : "--include " + settings.Include + "."),
                "Drop --brief to choose parts with --include (or fold extensions with --merged), "
                + "or drop " + (settings.Merged ? "--merged" : "--include") + " to read the summary.");
        }

        var repo = RepoFactory.Create();
        if (BridgeGate.ShouldTry()
            && BridgeGate.TryReadTable(settings.Name) is System.Text.Json.Nodes.JsonObject bridged)
        {
            return ToolResult<object>.Success(
                D365FO.Core.Analysis.TableBrief.FromBridge(bridged, repo.GetTableDetails(settings.Name), repo.GetEdtBaseType,
                    withMethods ? new TypeDescriber(repo) : null));
        }

        var details = repo.GetTableDetails(settings.Name);
        if (details is null && KernelTypeLookup.Result("table", settings.Name) is { } kernel) return kernel;
        return details is null
            ? ToolResult<object>.Fail("TABLE_NOT_FOUND", $"Table '{settings.Name}' not found in index.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Table, settings.Name)
                ?? "Run 'd365fo index build' after extracting metadata.")
            : ToolResult<object>.Success(D365FO.Core.Analysis.TableBrief.FromIndex(details, repo.GetEdtBaseType,
                withMethods ? new TypeDescriber(repo) : null));
    }

    private static IReadOnlyList<string>? MethodsOmitted(int count) => count == 0 ? null :
        [$"{count} method(s) not shown — pass --include methods (or --include all) to list them."];

    /// <summary>
    /// Warnings for the index answer: the methods left out, and field groups asked for by
    /// name, which the index does not record (the merged view and the bridge do).
    /// </summary>
    private static IReadOnlyList<string>? IndexWarnings(string? include, HashSet<string> parts, int methodCount)
    {
        var warnings = new List<string>(MethodsOmitted(parts.Contains("methods") ? 0 : methodCount) ?? []);
        if (NamedParts(include).Contains("fieldGroups"))
            warnings.Add("The index does not record field groups — pass --merged to list them (folded with every extension's).");
        return warnings.Count > 0 ? warnings : null;
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (settings.Brief)
            return RenderHelpers.Render(kind, Brief(settings));

        if (!TryParseInclude(settings.Include, out var parts, out var badInclude))
            return RenderHelpers.Render(kind, badInclude!);

        // The merged view is assembled from the index plus each extension's own XML, so it
        // cannot come from the bridge's single-object read — resolve it before that gate.
        if (settings.Merged)
        {
            // The merge folds fields, indexes, relations and field groups only. A part it does
            // not carry is refused when named, rather than answered with silence.
            var notMerged = NamedParts(settings.Include)
                .Where(p => !D365FO.Core.Analysis.ExtensionAnswers.MergedParts.Contains(p, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (notMerged.Count > 0)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"--merged does not fold {string.Join(" or ", notMerged)}: the merged view carries "
                    + string.Join(", ", D365FO.Core.Analysis.ExtensionAnswers.MergedParts) + ".",
                    "Drop --merged to read " + string.Join(" and ", notMerged) + " from the base table, "
                    + "or drop them from --include."));
            }

            // Through the shared answer, so `get table --merged` and the MCP
            // extension_info(mode=table-merge) return the same document rather than two that
            // agree by inspection.
            return RenderHelpers.Render(kind,
                D365FO.Core.Analysis.ExtensionAnswers.TableMerge(RepoFactory.Create(), settings.Name, parts));
        }

        if (BridgeGate.ShouldTry())
        {
            var bridged = BridgeGate.TryReadTable(settings.Name);
            if (bridged is not null)
            {
                var omitted = bridged is System.Text.Json.Nodes.JsonObject bridgedObj ? ApplyInclude(bridgedObj, parts) : 0;
                return RenderHelpers.Render(kind, ToolResult<object>.Success(bridged, MethodsOmitted(omitted)));
            }
        }

        var repo = RepoFactory.Create();
        var details = repo.GetTableDetails(settings.Name);

        if (details is null && KernelTypeLookup.Result("table", settings.Name) is { } kernelTable)
            return RenderHelpers.Render(kind, kernelTable);
        if (details is null)
        {
            var hint = NameSuggester.HintFor(repo, NameSuggester.Kind.Table, settings.Name)
                       ?? "Run 'd365fo index build' after extracting metadata.";
            return RenderHelpers.Render(kind,
                ToolResult<object>.Fail("TABLE_NOT_FOUND", $"Table '{settings.Name}' not found in index.", hint));
        }

        // Unselected parts are null and so left out of the JSON (D365Json ignores nulls).
        var result = ToolResult<object>.Success(new
        {
            table = details.Table,
            fields = parts.Contains("fields") ? details.Fields : null,
            relations = parts.Contains("relations") ? details.Relations : null,
            methods = parts.Contains("methods") ? details.Methods : null,
            methodCount = parts.Contains("methods") ? (int?)null : details.Methods.Count,
            indexes = parts.Contains("indexes") ? details.Indexes : null,
            deleteActions = parts.Contains("deleteActions") ? details.DeleteActions : null,
        }, IndexWarnings(settings.Include, parts, details.Methods.Count));

        return RenderHelpers.Render(kind, result, _ =>
        {
            AnsiConsole.MarkupLine($"[bold]{RenderHelpers.Escape(details.Table.Name)}[/] — {RenderHelpers.Escape(details.Table.Label) ?? "(no label)"}  [grey]({details.Table.Model})[/]");
            if (parts.Contains("fields"))
            {
                var table = new Table().AddColumn("Field").AddColumn("Type/EDT").AddColumn("Label").AddColumn("Mand.");
                foreach (var f in details.Fields)
                    table.AddRow(f.Name, f.EdtName ?? f.Type ?? "-", RenderHelpers.Escape(f.Label) ?? "-", f.Mandatory ? "yes" : "");
                AnsiConsole.Write(table);
            }
            if (parts.Contains("indexes") && details.Indexes.Count > 0)
            {
                AnsiConsole.MarkupLine("[bold]Indexes[/]");
                var ix = new Table().AddColumn("Name").AddColumn("Fields").AddColumn("AllowDup").AddColumn("AltKey");
                foreach (var i in details.Indexes)
                    ix.AddRow(i.Name, i.FieldsCsv ?? "-", i.AllowDuplicates ? "yes" : "", i.AlternateKey ? "yes" : "");
                AnsiConsole.Write(ix);
            }
            if (parts.Contains("relations") && details.Relations.Count > 0)
            {
                AnsiConsole.MarkupLine("[bold]Relations[/]");
                var rel = new Table().AddColumn("From").AddColumn("To").AddColumn("Cardinality").AddColumn("Name");
                foreach (var r in details.Relations)
                    rel.AddRow(r.FromTable, r.ToTable, r.Cardinality ?? "-", r.RelationName ?? "-");
                AnsiConsole.Write(rel);
            }
            if (parts.Contains("deleteActions") && details.DeleteActions.Count > 0)
            {
                AnsiConsole.MarkupLine("[bold]Delete actions[/]");
                var da = new Table().AddColumn("Name").AddColumn("Related").AddColumn("Action");
                foreach (var d in details.DeleteActions)
                    da.AddRow(d.Name ?? "-", d.RelatedTable, d.DeleteAction ?? "-");
                AnsiConsole.Write(da);
            }
            if (!parts.Contains("methods") && details.Methods.Count > 0)
                AnsiConsole.MarkupLine($"[grey]{details.Methods.Count} method(s) not shown — pass --include methods.[/]");
            else if (details.Methods.Count > 0)
            {
                AnsiConsole.MarkupLine("[bold]Methods[/]");
                var mt = new Table().AddColumn("Name").AddColumn("Return").AddColumn("Static").AddColumn("Signature");
                foreach (var m in details.Methods)
                    mt.AddRow(m.Name, m.ReturnType ?? "-", m.IsStatic ? "yes" : "", RenderHelpers.Escape(m.Signature) ?? "-");
                AnsiConsole.Write(mt);
            }
        });
    }
}

public sealed class GetEdtCommand : Command<GetEdtCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        if (BridgeGate.ShouldTry())
        {
            var bridged = BridgeGate.TryReadEdt(settings.Name);
            if (bridged is not null)
            {
                // The serialised AxEdt carries its base type only as its CLR subtype, which the
                // payload drops; a root EDT has no Extends to follow either. The index has it.
                if (bridged is System.Text.Json.Nodes.JsonObject edtObj && !edtObj.ContainsKey("BaseType")
                    && repo.GetEdtBaseType(settings.Name) is { } baseType)
                    edtObj["BaseType"] = baseType;
                return RenderHelpers.Render(kind, ToolResult<object>.Success(bridged));
            }
        }
        var resolved = repo.GetEdtResolved(settings.Name);
        if (resolved is null && KernelTypeLookup.Result("edt", settings.Name) is { } kernelEdt)
            return RenderHelpers.Render(kind, kernelEdt);
        var result = resolved is null
            ? ToolResult<object>.Fail("EDT_NOT_FOUND", $"EDT '{settings.Name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Edt, settings.Name))
            : ToolResult<object>.Success(
                (object)resolved.Value.Edt,
                resolved.Value.StringSizeInheritedFrom is null
                    ? null
                    : new List<string>
                    {
                        $"StringSize {resolved.Value.Edt.StringSize} is inherited from {resolved.Value.StringSizeInheritedFrom} — this EDT declares none of its own.",
                    });
        return RenderHelpers.Render(kind, result);
    }
}

/// <summary>
/// <c>get map</c>: an AxMap — its fields with their base types, the tables it is mapped onto,
/// and its methods (read from the map's XML; the index keeps no map methods).
/// </summary>
public sealed class GetMapCommand : Command<GetMapCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
        => RenderHelpers.Render(OutputMode.Resolve(settings.Output), ObjectLookup.FetchMap(RepoFactory.Create(), settings.Name));
}

public sealed class GetClassCommand : Command<GetClassCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--brief")]
        [System.ComponentModel.Description("Summary only: properties, and each method's name and signature without its body. A fraction of the full answer — read it first, then `get method` for the body you need.")]
        public bool Brief { get; init; }
    }

    /// <summary>
    /// <c>--brief</c>: the summary shape (<see cref="D365FO.Core.Analysis.ClassBrief"/>), from
    /// the bridge when it answers, else from the index.
    /// </summary>
    /// <summary>
    /// Give each method of a bridge payload the <c>Access</c> its source declares. The payload's
    /// own <c>Visibility</c> says <c>Private</c> for methods the source declares public, so it is
    /// no guide to whether another model may call a method.
    /// </summary>
    internal static void AddMethodAccess(System.Text.Json.Nodes.JsonObject payload)
    {
        var methods = payload.FirstOrDefault(kv => kv.Key.Equals("Methods", StringComparison.OrdinalIgnoreCase)).Value;
        IEnumerable<System.Text.Json.Nodes.JsonObject> items = methods switch
        {
            System.Text.Json.Nodes.JsonArray array => array.OfType<System.Text.Json.Nodes.JsonObject>(),
            System.Text.Json.Nodes.JsonObject single => [single],
            _ => [],
        };
        foreach (var method in items)
        {
            var name = (method["Name"] as System.Text.Json.Nodes.JsonValue)?.ToString();
            var source = (method["Source"] as System.Text.Json.Nodes.JsonValue)?.ToString();
            if (name is not null && D365FO.Core.Analysis.MethodShape.FromSource(name, source) is { } shape)
                method["Access"] = shape.Access;
        }
    }

    internal static ToolResult<object> Brief(string name)
    {
        var repo = RepoFactory.Create();
        if (BridgeGate.ShouldTry()
            && BridgeGate.TryReadClass(name) is System.Text.Json.Nodes.JsonObject bridged)
        {
            return ToolResult<object>.Success(
                D365FO.Core.Analysis.ClassBrief.FromBridge(bridged, repo.GetClassDetails(name)));
        }

        var details = repo.GetClassDetails(name);
        if (details is null && KernelTypeLookup.Result("class", name) is { } kernel) return kernel;
        return details is null
            ? ToolResult<object>.Fail("CLASS_NOT_FOUND", $"Class '{name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Class, name))
            : ToolResult<object>.Success(D365FO.Core.Analysis.ClassBrief.FromIndex(details));
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (settings.Brief)
            return RenderHelpers.Render(kind, Brief(settings.Name));

        // Bridge-primary path (opt-in via D365FO_BRIDGE_ENABLED=1).
        // Silently falls back to the SQLite index when the bridge is missing,
        // disabled, or returns NOT_IMPLEMENTED (POC stub). Errors from a
        // running bridge are surfaced via --verbose only; the final result
        // is still produced from the index so the user never sees a hole.
        if (BridgeGate.ShouldTry())
        {
            var bridged = BridgeGate.TryReadClass(settings.Name);
            if (bridged is not null)
            {
                if (bridged is System.Text.Json.Nodes.JsonObject classObj) AddMethodAccess(classObj);
                return RenderHelpers.Render(kind, ToolResult<object>.Success(bridged));
            }
        }

        var repo = RepoFactory.Create();
        var details = repo.GetClassDetails(settings.Name);
        if (details is null && KernelTypeLookup.Result("class", settings.Name) is { } kernelClass)
            return RenderHelpers.Render(kind, kernelClass);
        var result = details is null
            ? ToolResult<object>.Fail("CLASS_NOT_FOUND", $"Class '{settings.Name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Class, settings.Name))
            : ToolResult<object>.Success(details);
        return RenderHelpers.Render(kind, result);
    }
}

public sealed class GetMenuItemCommand : Command<GetMenuItemCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Menu item name. The answer names its kind (Display/Action/Output) and the object it opens (object, objectType).")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var mi = repo.GetMenuItem(settings.Name);
        var result = mi is null
            ? ToolResult<object>.Fail("MENU_ITEM_NOT_FOUND", $"Menu item '{settings.Name}' not found.",
                $"To find the menu items that open an object named '{settings.Name}', run `d365fo find menu-items {settings.Name}`.")
            : ToolResult<object>.Success(mi);
        return RenderHelpers.Render(kind, result);
    }
}

public sealed class GetTileCommand : Command<GetTileCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var (data, code, message) = ObjectLookup.FetchTile(RepoFactory.Create(), settings.Name);
        return RenderHelpers.Render(kind, data is null
            ? ToolResult<object>.Fail(code ?? "TILE_NOT_FOUND", message ?? $"Tile '{settings.Name}' not found.")
            : ToolResult<object>.Success(data));
    }
}

public sealed class GetMenuCommand : Command<GetMenuCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--merged")]
        [System.ComponentModel.Description("Include menu extensions in the returned element tree.")]
        public bool Merged { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var (data, code, message) = ObjectLookup.FetchMenu(RepoFactory.Create(), settings.Name, settings.Merged);
        return RenderHelpers.Render(kind, data is null
            ? ToolResult<object>.Fail(code ?? "MENU_NOT_FOUND", message ?? $"Menu '{settings.Name}' not found.")
            : ToolResult<object>.Success(data));
    }
}

public sealed class GetSecurityCommand : Command<GetSecurityCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<OBJECT>")]
        public string Object { get; init; } = "";

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("Required. Matched literally against the indexed AOT ObjectType — e.g. MenuItemDisplay|MenuItemAction|MenuItemOutput|Table|Form|Report|Class. There is no usable default: entry points are always indexed as one of the specific MenuItem* kinds, never bare \"Menuitem\".")]
        public string? Type { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Type))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "--type is required. Use the specific indexed ObjectType, e.g. MenuItemDisplay|MenuItemAction|MenuItemOutput|Table|Form|Report|Class."));
        var repo = RepoFactory.Create();
        var coverage = repo.GetSecurityCoverage(settings.Object, settings.Type);
        return RenderHelpers.Render(kind, ToolResult<object>.Success(coverage));
    }
}

public sealed class GetEnumCommand : Command<GetEnumCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (BridgeGate.ShouldTry())
        {
            var bridged = BridgeGate.TryReadEnum(settings.Name);
            if (bridged is not null)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Success(bridged));
            }
        }
        var repo = RepoFactory.Create();
        var details = repo.GetEnum(settings.Name);
        if (details is null && KernelTypeLookup.Result("enum", settings.Name) is { } kernelEnum)
            return RenderHelpers.Render(kind, kernelEnum);
        return RenderHelpers.Render(kind, details is null
            ? ToolResult<object>.Fail("ENUM_NOT_FOUND", $"Enum '{settings.Name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Enum, settings.Name))
            : ToolResult<object>.Success(details));
    }
}

public sealed class GetLabelCommand : Command<GetLabelCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<FILE_OR_KEY>")]
        [System.ComponentModel.Description("Label file name (e.g. SYS) when <KEY> is given, otherwise the bare key / @File+Id token to look up across all files.")]
        public string File { get; init; } = "";

        [CommandArgument(1, "[KEY]")]
        [System.ComponentModel.Description("Label key inside <FILE>. Omit to search every indexed file for <FILE_OR_KEY> as a key.")]
        public string? Key { get; init; }

        [CommandOption("--lang <LANG>")]
        public string Language { get; init; } = "en-us";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();

        // Single-argument form: treat as either an @File+Id token or a bare
        // key to look up across every indexed label file. Keeps muscle
        // memory from `d365fo resolve label` working in the `get` tree.
        if (string.IsNullOrWhiteSpace(settings.Key))
        {
            var needle = settings.File;
            if (string.IsNullOrWhiteSpace(needle))
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                    "BAD_INPUT", "Label key required.",
                    "Pass `<FILE> <KEY>` or a single `@File+Id` / bare key argument."));
            }

            IReadOnlyList<D365FO.Core.Index.LabelMatch> hits;
            IReadOnlyList<D365FO.Core.Index.LabelMatch> likeHits = Array.Empty<D365FO.Core.Index.LabelMatch>();
            if (needle.StartsWith('@'))
            {
                hits = repo.ResolveLabel(needle, new[] { settings.Language });
            }
            else
            {
                // SearchLabels is case-insensitive on the LIKE side; keep a
                // copy for the fallback hint and post-filter to exact Key
                // (case-insensitive) for the primary answer so the result
                // stays focused.
                likeHits = repo.SearchLabels(needle, new[] { settings.Language });
                hits = likeHits
                    .Where(h => string.Equals(h.Key, needle, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (hits.Count == 0)
            {
                var hint = likeHits.Count > 0
                    ? $"No exact key match. `d365fo search label {needle}` returns {likeHits.Count} substring hit(s)."
                    : $"Try `d365fo search label {needle}` for substring matches, or pass `@File+Id` / `<FILE> <KEY>`.";
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(
                    "LABEL_NOT_FOUND", $"No label with key '{needle}' in language '{settings.Language}'.", hint));
            }

            var items = settings.RawText
                ? hits
                : hits.Select(h => h with { Value = D365FO.Core.StringSanitizer.Sanitize(h.Value) }).ToList();
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new { count = items.Count, items }));
        }

        var hit = repo.GetLabel(settings.File, settings.Language, settings.Key);
        if (hit is null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("LABEL_NOT_FOUND", $"{settings.File}/{settings.Language}:{settings.Key} not found."));
        if (!settings.RawText)
            hit = hit with { Value = D365FO.Core.StringSanitizer.Sanitize(hit.Value) };
        return RenderHelpers.Render(kind, ToolResult<object>.Success(hit));
    }
}

public sealed class GetFormCommand : Command<GetFormCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--brief")]
        [System.ComponentModel.Description("Summary only: properties, design pattern and caption, data sources with table and join, top-level controls with how many each holds, method names. A fraction of the full answer.")]
        public bool Brief { get; init; }

        [CommandOption("--design")]
        [System.ComponentModel.Description("Return the design properties and nested control tree instead of datasources.")]
        public bool Design { get; init; }
    }

    /// <summary>
    /// <c>--brief</c>: the summary shape (<see cref="D365FO.Core.Analysis.FormBrief"/>), from
    /// the bridge when it answers, else from the index (form and data sources only).
    /// </summary>
    internal static ToolResult<object> Brief(string name)
    {
        if (BridgeGate.ShouldTry()
            && BridgeGate.TryReadForm(name) is System.Text.Json.Nodes.JsonObject bridged)
        {
            return ToolResult<object>.Success(D365FO.Core.Analysis.FormBrief.FromBridge(bridged));
        }

        var repo = RepoFactory.Create();
        var f = repo.GetForm(name);
        return f is null
            ? ToolResult<object>.Fail("FORM_NOT_FOUND", $"Form '{name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Form, name))
            : ToolResult<object>.Success(D365FO.Core.Analysis.FormBrief.FromIndex(f));
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        if (settings.Brief && settings.Design)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("BAD_INPUT",
                "--brief and --design are different shapes and do not combine.",
                "Drop --brief to read the control tree, or drop --design to read the summary."));
        if (settings.Brief)
            return RenderHelpers.Render(kind, Brief(settings.Name));
        if (settings.Design)
            return RenderHelpers.Render(kind, ObjectLookup.FetchFormDesign(RepoFactory.Create(), settings.Name));
        if (BridgeGate.ShouldTry())
        {
            var bridged = BridgeGate.TryReadForm(settings.Name);
            if (bridged is not null)
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Success(bridged));
            }
        }
        var repo = RepoFactory.Create();
        var f = repo.GetForm(settings.Name);
        return RenderHelpers.Render(kind, f is null
            ? ToolResult<object>.Fail("FORM_NOT_FOUND", $"Form '{settings.Name}' not found.",
                NameSuggester.HintFor(repo, NameSuggester.Kind.Form, settings.Name))
            : ToolResult<object>.Success(f));
    }
}

public sealed class GetRoleCommand : Command<GetRoleCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var r = repo.GetSecurityRole(settings.Name);
        return RenderHelpers.Render(kind, r is null
            ? ToolResult<object>.Fail("ROLE_NOT_FOUND", $"Role '{settings.Name}' not found.")
            : ToolResult<object>.Success(r));
    }
}

public sealed class GetDutyCommand : Command<GetDutyCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var d = repo.GetSecurityDuty(settings.Name);
        return RenderHelpers.Render(kind, d is null
            ? ToolResult<object>.Fail("DUTY_NOT_FOUND", $"Duty '{settings.Name}' not found.")
            : ToolResult<object>.Success(d));
    }
}

public sealed class GetPrivilegeCommand : Command<GetPrivilegeCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind, ObjectLookup.FetchPrivilege(RepoFactory.Create(), settings.Name));
    }
}

/// <summary>
/// <c>security any &lt;NAME&gt;</c> — and the bare <c>security &lt;NAME&gt;</c>, which
/// <see cref="ArgumentShapes"/> rewrites to it. Resolves the name as a role, duty or
/// privilege, else returns the coverage of the object it names, without the caller
/// having to know which it is.
/// </summary>
public sealed class SecurityAnyCommand : Command<SecurityAnyCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("A role, duty or privilege name, or a secured object (menu item, form, table, entity …). Artifacts win over coverage; `alsoMatched` lists the other kinds the name matched.")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        // Same envelope as MCP `security_info(mode=any)` — one implementation, two surfaces.
        var result = new D365FO.Mcp.ToolHandlers(RepoFactory.Create()).ResolveSecurityName(settings.Name);
        return RenderHelpers.Render(kind, result);
    }
}

public sealed class GetQueryCommand : Command<GetQueryCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind, ObjectLookup.FetchQuery(RepoFactory.Create(), settings.Name));
    }
}

public sealed class GetViewCommand : Command<GetViewCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var v = RepoFactory.Create().GetView(settings.Name);
        return RenderHelpers.Render(kind, v is null
            ? ToolResult<object>.Fail("VIEW_NOT_FOUND", $"View '{settings.Name}' not found.")
            : ToolResult<object>.Success(v));
    }
}

public sealed class GetEntityCommand : Command<GetEntityCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";

        [CommandOption("--odata-metadata")]
        [System.ComponentModel.Description("Emit OData $metadata fragment (EntityType declaration) instead of the standard JSON detail.")]
        public bool ODataMetadata { get; init; }
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var e = repo.GetDataEntity(settings.Name);
        if (e is null)
            return RenderHelpers.Render(kind, ToolResult<object>.Fail("ENTITY_NOT_FOUND", $"Data entity '{settings.Name}' not found.",
                $"Looked for an AOT name, PublicEntityName or PublicCollectionName equal to '{settings.Name}'. For a partial name run `d365fo search entity {settings.Name}`."));

        if (settings.ODataMetadata)
        {
            var metadata = BuildODataMetadata(e);
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new { metadata }));
        }

        return RenderHelpers.Render(kind, ObjectLookup.FetchEntity(e));
    }

    private static string BuildODataMetadata(D365FO.Core.Index.DataEntityDetails e)
    {
        var entityName = e.Entity.PublicEntityName ?? e.Entity.Name;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"<EntityType Name=\"{entityName}\">");

        // Key fields: mandatory non-readonly fields treated as key candidates.
        var keyFields = e.Fields.Where(f => f.IsMandatory && !f.IsReadOnly).ToList();
        if (keyFields.Count > 0)
        {
            sb.AppendLine("  <Key>");
            foreach (var kf in keyFields)
                sb.AppendLine($"    <PropertyRef Name=\"{kf.Name}\" />");
            sb.AppendLine("  </Key>");
        }

        foreach (var f in e.Fields)
        {
            var nullable = f.IsMandatory ? "" : " Nullable=\"true\"";
            sb.AppendLine($"  <Property Name=\"{f.Name}\" Type=\"Edm.String\"{nullable} />");
        }

        sb.AppendLine($"</EntityType>");
        sb.AppendLine($"<EntitySet Name=\"{e.Entity.PublicCollectionName ?? entityName + "s"}\" EntityType=\"{entityName}\" />");
        return sb.ToString();
    }
}

public sealed class GetReportCommand : Command<GetReportCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var r = RepoFactory.Create().GetReport(settings.Name);
        return RenderHelpers.Render(kind, r is null
            ? ToolResult<object>.Fail("REPORT_NOT_FOUND", $"Report '{settings.Name}' not found.")
            : ToolResult<object>.Success(r));
    }
}

public sealed class GetServiceCommand : Command<GetServiceCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var s = RepoFactory.Create().GetService(settings.Name);
        return RenderHelpers.Render(kind, s is null
            ? ToolResult<object>.Fail("SERVICE_NOT_FOUND", $"Service '{settings.Name}' not found.")
            : ToolResult<object>.Success(s));
    }
}

public sealed class GetServiceGroupCommand : Command<GetServiceGroupCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")] public string Name { get; init; } = "";
    }
    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var g = RepoFactory.Create().GetServiceGroup(settings.Name);
        return RenderHelpers.Render(kind, g is null
            ? ToolResult<object>.Fail("SERVICE_GROUP_NOT_FOUND", $"Service group '{settings.Name}' not found.")
            : ToolResult<object>.Success(g));
    }
}

public sealed class GetObjectCommand : Command<GetObjectCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("class|table|map|edt|enum|form|menu|tile|menu-item|query|view|entity|report|service|service-group|role|duty|privilege")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--design")]
        [System.ComponentModel.Description("Return the control tree; only valid for forms.")]
        public bool Design { get; init; }

        [CommandOption("--merged")]
        [System.ComponentModel.Description("Include extensions; only valid for menus.")]
        public bool Merged { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var output = OutputMode.Resolve(settings.Output);
        if (string.IsNullOrWhiteSpace(settings.Kind) || string.IsNullOrWhiteSpace(settings.Name))
            return RenderHelpers.Render(output, ToolResult<object>.Fail("BAD_INPUT", "Kind and name are required."));

        var repo = RepoFactory.Create();
        return RenderHelpers.Render(output, ObjectLookup.FetchResult(repo, settings.Kind, settings.Name, settings.Design, settings.Merged));
    }
}

/// <summary>
/// Batch object lookup — port of the upstream MCP <c>batch_get_info</c> tool.
/// Fetches up to 10 objects in one CLI invocation; one failed lookup never
/// fails the batch (each item carries its own ok/error).
/// </summary>
public sealed class GetBatchCommand : Command<GetBatchCommand.Settings>
{
    public const int MaxItems = 10;

    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<SPEC>")]
        [System.ComponentModel.Description("Object specs, each as <kind>:<name> (e.g. table:CustTable class:SalesLineType). Max 10 per call.")]
        public string[] Specs { get; init; } = Array.Empty<string>();

        [CommandOption("--design")]
        [System.ComponentModel.Description("Include control trees for form specs; other kinds are unchanged.")]
        public bool Design { get; init; }

        [CommandOption("--merged")]
        [System.ComponentModel.Description("Include extensions for menu specs; other kinds are unchanged.")]
        public bool Merged { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var output = OutputMode.Resolve(settings.Output);
        if (settings.Specs.Length == 0)
            return RenderHelpers.Render(output, ToolResult<object>.Fail("BAD_INPUT",
                "At least one <kind>:<name> spec is required.",
                "Example: d365fo get batch table:CustTable class:CustTableType edt:CustAccount"));
        if (settings.Specs.Length > MaxItems)
            return RenderHelpers.Render(output, ToolResult<object>.Fail("BAD_INPUT",
                $"Too many objects: {settings.Specs.Length} (max {MaxItems} per call).",
                "Split the request into multiple `get batch` calls."));

        var repo = RepoFactory.Create();
        var items = new List<object>(settings.Specs.Length);
        var found = 0;
        foreach (var spec in settings.Specs)
        {
            var idx = spec.IndexOf(':');
            if (idx <= 0 || idx == spec.Length - 1)
            {
                items.Add(new { spec, ok = false, error = new { code = "BAD_INPUT", message = $"Spec '{spec}' is not <kind>:<name>." } });
                continue;
            }
            var kind = spec[..idx].Trim();
            var name = spec[(idx + 1)..].Trim();
            var normalized = ObjectLookup.NormalizeKind(kind);
            var result = ObjectLookup.FetchResult(repo, kind, name,
                settings.Design && normalized == "form", settings.Merged && normalized == "menu");
            if (!result.Ok)
            {
                items.Add(new { spec, kind, name, ok = false, error = result.Error });
            }
            else
            {
                found++;
                items.Add(new { spec, kind, name, ok = true, data = result.Data, warnings = result.Warnings });
            }
        }

        return RenderHelpers.Render(output, ToolResult<object>.Success(new
        {
            requested = settings.Specs.Length,
            found,
            items,
        }));
    }
}

public sealed class GetBusinessEventCommand : Command<GetBusinessEventCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var item = repo.GetBusinessEvent(settings.Name);
        return RenderHelpers.Render(kind, item is null
            ? ToolResult<object>.Fail("NOT_FOUND", $"Business event '{settings.Name}' not found.")
            : ToolResult<object>.Success(item));
    }
}

public sealed class GetSecurityPolicyCommand : Command<GetSecurityPolicyCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var item = SecurityPolicyReader.Resolve(repo, settings.Name);
        return RenderHelpers.Render(kind, item is null
            ? ToolResult<object>.Fail("NOT_FOUND", $"Security policy '{settings.Name}' not found.")
            : ToolResult<object>.Success(item));
    }
}
