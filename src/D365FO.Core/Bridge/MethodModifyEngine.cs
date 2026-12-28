// <copyright file="MethodModifyEngine.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Guardrails;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using D365FO.Core.Bridge;

namespace D365FO.Core.Bridge;

/// <summary>
/// Structured method-level modify via <c>D365FO.Bridge</c> (issue #112) — the CLI/MCP
/// parity feature for upstream <c>d365fo_file(action=modify)</c>. Round-trips a single
/// method body through Microsoft's <c>IMetadataProvider</c>:
/// <list type="number">
/// <item><description>read the live object as XML via the bridge's <c>readObjectXml</c>
/// (never the on-disk file, never the SQLite index — those only supply the owning
/// model name and better error messages),</description></item>
/// <item><description>locate the target <c>&lt;Method&gt;</c> with <see cref="XDocument"/>
/// element navigation (never raw string/regex surgery on the XML text),</description></item>
/// <item><description>run <see cref="ReferenceResolver"/> + <see cref="XppValidator"/> over
/// the replacement body and fail closed on any error-severity violation,</description></item>
/// <item><description>write the modified document back via the bridge's
/// <c>updateObject</c>, which itself round-trips through <c>IMetadataProvider</c>.</description></item>
/// </list>
/// There is deliberately no on-disk fallback: when the bridge is unavailable (non-Windows,
/// or <c>D365FO_BRIDGE_ENABLED</c> not set) this fails <see cref="D365FoErrorCodes.BridgeRequired"/>
/// rather than falling back to CDATA string-replacement, which is exactly the failure mode
/// this command replaces (see docs/MIGRATION_FROM_MCP.md).
/// </summary>
public static partial class MethodModifyEngine
{
    private static readonly IReadOnlyDictionary<string, string> SupportedKinds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["class"] = "class",
            ["table"] = "table",
            ["edt"] = "edt",
            ["form"] = "form",
            ["dataentityview"] = "dataentityview",
            ["entity"] = "dataentityview",
        };

    /// <summary>Inputs for a single method replacement.</summary>
    /// <remarks>
    /// Exactly one of <c>NewBody</c> and <c>NewSource</c> is supplied. <c>NewBody</c> is statements
    /// only: they replace what sits between the method's outer braces, and the doc comment,
    /// attributes and signature are kept (issue #231). <c>NewSource</c> is the whole method and
    /// replaces the <c>&lt;Source&gt;</c> as given.
    /// </remarks>
    public sealed record ModifyRequest(
        string Kind,
        string ObjectName,
        string MethodName,
        string? NewBody,
        string? Model = null,
        string? GroundingToken = null,
        string? NewSource = null);

    /// <summary>
    /// Build <see cref="BridgeOptions"/> from the unified config resolver (env vars or
    /// settings.json).
    /// </summary>
    /// <remarks>
    /// This was a copy of <see cref="BridgeGate.DefaultOptions"/>, kept because the gate lived in
    /// the CLI project and Core cannot depend upwards. The gate is in Core now, so the copy —
    /// four settings keys that had to be kept identical in three places or the bridge would be
    /// configured differently depending on which entry point reached it — is gone.
    /// </remarks>
    public static BridgeOptions DefaultBridgeOptions() => BridgeGate.DefaultOptions();

    /// <summary>
    /// Entry point used by the CLI (<c>d365fo modify method</c>) and the MCP
    /// <c>modify_method</c> tool. Spawns (or resolves) the bridge process itself and
    /// fails <see cref="D365FoErrorCodes.BridgeRequired"/> up front when it is not
    /// available — no XML fallback is attempted.
    /// </summary>
    public static ToolResult<object> Modify(ModifyRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckInput(request) is { } inputFailure)
            return inputFailure;

        var options = bridgeOptions ?? DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(options))
            return BridgeUnavailable("modify method", switchedOff);

        using var client = new BridgeClient(options);
        return ModifyCore(request, repo, client);
    }

    private static ToolResult<object> BridgeUnavailable(string command, bool switchedOff)
        => ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired,
                $"d365fo {command} requires D365FO.Bridge (.NET Framework 4.8, Windows-only, IMetadataProvider-backed) — " +
                (switchedOff
                    ? "it is switched off here (D365FO_BRIDGE_ENABLED is set to something other than 1/true)."
                    : "it is not available in this environment (non-Windows OS, or the bridge executable could not be resolved)."),
                "Run on a D365FO VM with D365FO_BRIDGE_ENABLED=1 and D365FO_BRIDGE_PATH / D365FO_PACKAGES_PATH set. " +
                "This command intentionally has no raw-XML fallback (see docs/MIGRATION_FROM_MCP.md, issue #112).");

    /// <summary>
    /// The bridge round-trip itself, decoupled from process spawning so tests can pass
    /// a fake in-process <see cref="BridgeClient"/> (see <c>BridgeClientTests.FakeBridge</c>
    /// pattern). Callers are responsible for the <see cref="D365FoErrorCodes.BridgeRequired"/>
    /// availability gate — <see cref="Modify"/> does that for real callers.
    /// </summary>
    internal static ToolResult<object> ModifyCore(
        ModifyRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
    {
        var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (!SupportedKinds.TryGetValue(kind, out var canonicalKind))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Unsupported object kind '{request.Kind}'. Supported: {string.Join(", ", SupportedKinds.Keys)}.",
                "Enums have no method bodies to modify; use `d365fo generate enum` to change values.");
        }
        kind = canonicalKind;
        request = request with { Kind = kind };
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(request.MethodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Method name is required.");
        if (CheckInput(request) is { } inputFailure)
            return inputFailure;
        var hasBody = !string.IsNullOrWhiteSpace(request.NewBody);

        // ---- 1. Resolve the owning model (index lookup; --model overrides) ----
        var model = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ObjectName);

        // A method of an object in a Microsoft or ISV model is changed through an extension,
        // never in place. add-method, declaration, remove-method and rename already refused
        // such an object; this path wrote the new source into the owning model (PR #333 review).
        if (RefuseChangeInPlace(kind, request.ObjectName, request.MethodName, model!, repo) is { } notCustomFailure)
            return notCustomFailure;

        // ---- 2-3. Read the live object via the bridge, then locate the target method ----
        var (xml, doc, readFailure) = ReadLive(client, kind, request.ObjectName);
        if (readFailure is not null) return readFailure;
        var warnings = new List<string>();
        var (replaced, editFailure) = ReplaceInDocument(doc!, request, repo, repo, [], warnings);
        if (editFailure is not null) return editFailure;

        // ---- 6. Write back via the bridge (IMetadataProvider, never disk) ----
        var newXml = doc!.ToString(SaveOptions.DisableFormatting);

        // Journal the exact pre-image before the write. This path used to read the live
        // XML, edit it, and drop the original on the floor — making `modify method` the
        // one write in the CLI that `d365fo undo` could not revert. The entry goes in
        // first so a crash mid-write still leaves an undo record.
        ObjectModifyEngine.RecordJournalEntry(
            new ObjectModifyEngine.WriteTarget(kind, request.ObjectName, model!, IsExtension: false, Exists: true),
            xml!,
            $"modify method {kind} {request.ObjectName} {request.MethodName}",
            journalDbOverride);

        if (WriteBack(client, kind, request.ObjectName, model!, newXml) is { } writeFailure)
            return writeFailure;

        // Incremental refresh: the touched model's index rows are now stale. No
        // single-object refresh primitive exists yet (index refresh is model-scoped),
        // so — mirroring the existing form-method commands (GenerateFormMethodCommands) —
        // surface a warning instead of re-entrantly invoking the index pipeline.
        warnings.Add($"Index not auto-refreshed — run `d365fo index refresh --model {model}` so '{request.MethodName}' is searchable.");

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            method = request.MethodName,
            model,
            source = "bridge",
            mode = hasBody ? "body" : "source",
            oldBody = replaced!.OldBody,
            newBody = replaced.NewSource,
            grounding = replaced.Grounding,
        }, warnings);
    }

    /// <summary>What <see cref="ReplaceInDocument"/> did.</summary>
    private sealed record Replaced(string OldBody, string NewSource, object Grounding);

    /// <summary>Validate a method's new body or source and put it in the document. Writes nothing.</summary>
    /// <param name="doc">The object as the bridge returned it, or as earlier batch steps left it.</param>
    /// <param name="request">The edit, with a canonical kind.</param>
    /// <param name="repo">Index for the property statistics; null skips the self-check.</param>
    /// <param name="references">What references resolve against: the index, or the index plus a batch's new methods.</param>
    /// <param name="pendingMethods">Methods later steps of the same batch add to this object.</param>
    /// <param name="warnings">Receives every non-blocking finding.</param>
    private static (Replaced? Result, ToolResult<object>? Failure) ReplaceInDocument(
        XDocument doc, ModifyRequest request, MetadataRepository? repo, IReferenceIndex? references,
        IReadOnlyCollection<string> pendingMethods, List<string> warnings)
    {
        var kind = request.Kind;
        var hasBody = !string.IsNullOrWhiteSpace(request.NewBody);
        var shapeRepair = RepairSourceCode(kind, doc.Root!, request.ObjectName);

        var methodsContainer = LocateMethodsContainer(doc.Root);
        if (methodsContainer is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"{kind} '{request.ObjectName}' has no top-level <Methods> container — nothing to modify."));
        }

        var existing = methodsContainer.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Method" &&
                                  string.Equals(Local(e, "Name"), request.MethodName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var known = methodsContainer.Elements()
                .Where(e => e.Name.LocalName == "Method")
                .Select(e => Local(e, "Name"))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"Method '{request.MethodName}' does not exist on {kind} '{request.ObjectName}'.",
                known.Count > 0
                    ? $"Existing methods: {string.Join(", ", known)}."
                    : $"{request.ObjectName} declares no methods. Use `d365fo generate` commands to scaffold a new object instead."));
        }

        var oldBody = Local(existing, "Source") ?? string.Empty;

        // ---- 3b. Build the new <Source> before anything is validated or journaled ----
        // --body is spliced between the outer braces, so the doc comment, attributes and
        // signature survive (issue #231). It used to become the whole <Source>.
        string newSource;
        if (hasBody)
        {
            if (kind == "class" && IsInterface(doc.Root))
            {
                return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{request.ObjectName}' is an interface, and an interface method has no body to replace.",
                    "Implement the method in a class that implements the interface."));
            }

            var spliced = MethodSourceSplicer.Splice(oldBody, request.NewBody!, request.MethodName);
            if (spliced.Error is not null)
                return (null, ToolResult<object>.Fail(spliced.Code!, spliced.Error, spliced.Hint));
            newSource = spliced.Source!;
        }
        else
        {
            newSource = IndentForStorage(request.NewSource!);
        }

        // ---- 4. Grounding + fail-closed validation gate ----
        if (shapeRepair is not null) warnings.Add(shapeRepair);
        var siblings = methodsContainer.Elements()
            .Where(e => e.Name.LocalName == "Method")
            .Select(e => Local(e, "Name") ?? string.Empty)
            .Concat(pendingMethods)
            .ToList();
        var (grounding, gateFailure) = CheckGrounding(request, repo, warnings, oldBody, siblings, OwnDeclaration(doc.Root, methodsContainer), references);
        if (gateFailure is not null) return (null, gateFailure);

        // ---- 5. Structured replace: only the <Source> CDATA of the matched <Method> ----
        var srcEl = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Source");
        if (srcEl is null)
        {
            srcEl = new XElement(existing.Name.Namespace + "Source");
            existing.Add(srcEl);
        }
        srcEl.ReplaceAll(new XCData(newSource));
        return (new Replaced(oldBody, newSource, grounding), null);
    }

    /// <summary>A method of an object this installation does not own is not changed in place; null when it may be.</summary>
    private static ToolResult<object>? RefuseChangeInPlace(
        string kind, string objectName, string methodName, string model, MetadataRepository? repo)
    {
        if (NotCustomModel(kind, objectName, model, repo) is not { } notCustom) return null;
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{kind} '{objectName}' belongs to model '{notCustom}', {ObjectModifyEngine.NotOwned(notCustom)}, " +
            $"so its method '{methodName}' cannot be changed in place.",
            kind is "class" or "table" or "form"
                ? $"Wrap the method with Chain of Command in an extension class in your model instead " +
                  $"(`d365fo generate coc {objectName}` creates one), or add the model to D365FO_CUSTOM_MODELS if you own it."
                : $"Change the behaviour from an extension class in your model instead, " +
                  "or add the model to D365FO_CUSTOM_MODELS if you own it.");
    }

    // ------------------------------------------------------------------ add a method (#256)

    /// <summary>Kinds a method can be added to.</summary>
    private static readonly IReadOnlySet<string> AddableKinds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "class", "table", "form", "dataentityview" };

    /// <summary>Inputs for adding one new method to an existing object (issue #256).</summary>
    /// <remarks>
    /// <c>Source</c> is the whole method: doc comment, attributes, signature and body. It is stored
    /// as given, so <c>static</c> in the signature is what makes the method a class (static) method.
    /// </remarks>
    public sealed record AddRequest(
        string Kind,
        string ObjectName,
        string MethodName,
        string Source,
        string? Model = null,
        string? GroundingToken = null)
    {
        /// <summary>Set by <c>modify add-odata-action</c>, whose source holds the attribute.</summary>
        public ODataActionInfo? ODataAction { get; init; }

        internal string Command => ODataAction is null ? "modify add-method" : "modify add-odata-action";
    }

    /// <summary>
    /// Entry point for <c>d365fo modify add-method</c> and MCP <c>modify_method</c> with
    /// <c>add=true</c>. Fails <see cref="D365FoErrorCodes.BridgeRequired"/> when the bridge is absent.
    /// </summary>
    public static ToolResult<object> Add(AddRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckAddInput(request) is { } inputFailure)
            return inputFailure;

        var options = bridgeOptions ?? DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(options))
            return BridgeUnavailable(request.Command, switchedOff);

        using var client = new BridgeClient(options);
        return AddCore(request, repo, client);
    }

    /// <summary>
    /// The add round-trip: read the live object, refuse a name it already has, validate the
    /// source, append one <c>&lt;Method&gt;</c>, journal the pre-image and write back. The class
    /// declaration and every other member stay as the bridge returned them.
    /// </summary>
    internal static ToolResult<object> AddCore(
        AddRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
    {
        if (CheckAddInput(request) is { } inputFailure)
            return inputFailure;
        var kind = ObjectModifyEngine.NormalizeKind(request.Kind);

        // ---- 1. Owning model, and whether this installation may write into it ----
        var model = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ObjectName);

        // A new method on an object of a Microsoft or ISV model is an overlayering change. The
        // modify family redirects such writes to an extension, but a method added there is a
        // member of the extension class, written in a different way: refuse rather than guess.
        if (RefuseAddInPlace(kind, request, model!, repo) is { } notCustomFailure)
            return notCustomFailure;

        // ---- 2. Read the live object ----
        var (xml, doc, readFailure) = ReadLive(client, kind, request.ObjectName);
        if (readFailure is not null) return readFailure;

        // ---- 3-4. Refuse a name it has, validate the source, append one <Method> ----
        var warnings = new List<string>();
        var (added, editFailure) = AppendToDocument(doc!, request, kind, model!, repo, repo, [], warnings);
        if (editFailure is not null) return editFailure;

        // ---- 5. Journal the pre-image, then write back through the bridge ----
        var newXml = doc!.ToString(SaveOptions.DisableFormatting);
        ObjectModifyEngine.RecordJournalEntry(
            new ObjectModifyEngine.WriteTarget(kind, request.ObjectName, model!, IsExtension: false, Exists: true),
            xml!,
            $"{request.Command} {kind} {request.ObjectName} {request.MethodName}",
            journalDbOverride);

        if (WriteBack(client, kind, request.ObjectName, model!, newXml) is { } writeFailure)
            return writeFailure;

        warnings.Add($"Index not auto-refreshed — run `d365fo index refresh --model {model}` so '{request.MethodName}' is searchable.");

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            method = request.MethodName,
            model,
            source = "bridge",
            mode = "add",
            isStatic = AotMethodSourceRules.DeclaresStatic(request.Source),
            odataAction = request.ODataAction is { } action
                ? new { name = action.Name, boundTo = action.Bound ? "record" : "collection" }
                : null,
            newBody = added!.Source,
            grounding = added.Grounding,
        }, warnings);
    }

    /// <summary>What <see cref="AppendToDocument"/> did.</summary>
    private sealed record Added(string Source, object Grounding);

    /// <summary>Validate a new method and append it to the document. Writes nothing.</summary>
    /// <inheritdoc cref="ReplaceInDocument"/>
    private static (Added? Result, ToolResult<object>? Failure) AppendToDocument(
        XDocument doc, AddRequest request, string kind, string model, MetadataRepository? repo, IReferenceIndex? references,
        IReadOnlyCollection<string> pendingMethods, List<string> warnings)
    {
        var root = doc.Root!;
        var shapeRepair = RepairSourceCode(kind, root, request.ObjectName);
        var container = LocateMethodsContainer(root);
        var existing = container?.Elements()
            .Where(e => e.Name.LocalName == "Method")
            .Select(e => Local(e, "Name"))
            .FirstOrDefault(n => string.Equals(n, request.MethodName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{kind} '{request.ObjectName}' already has a method '{existing}'.",
                $"To change it, use `d365fo modify method {kind} {request.ObjectName} {existing} --source ...` (or --body)."));
        }

        // Grounding + fail-closed validation gate (the same one `modify method` runs)
        if (shapeRepair is not null) warnings.Add(shapeRepair);
        if (CheckODataAction(root, request, warnings) is { } actionFailure) return (null, actionFailure);
        var (grounding, gateFailure) = CheckGrounding(
            new ModifyRequest(kind, request.ObjectName, request.MethodName, null, model, request.GroundingToken, request.Source),
            repo, warnings, oldCode: null,
            ownMembers: (container?.Elements()
                    .Where(e => e.Name.LocalName == "Method")
                    .Select(e => Local(e, "Name") ?? string.Empty) ?? Enumerable.Empty<string>())
                .Append(request.MethodName).Concat(pendingMethods).ToList(),
            ownDeclaration: OwnDeclaration(root, container), references: references);
        if (gateFailure is not null) return (null, gateFailure);

        // Create <Methods> only when the object has none.
        var createdContainer = false;
        if (container is null)
        {
            var parent = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                         ?? AddChild(root, "SourceCode");
            container = AddChild(parent, "Methods");
            createdContainer = true;
        }
        var ns = container.Name.Namespace;
        var storedSource = IndentForStorage(request.Source);
        container.Add(new XElement(ns + "Method",
            new XElement(ns + "Name", request.MethodName),
            new XElement(ns + "Source", new XCData(storedSource))));

        // A container appended after a later-ordered sibling is dropped by the AOT reader;
        // ObjectModifyEngine canonicalises for the same reason.
        if (createdContainer) D365FO.Core.Scaffolding.ContractOrderCanonicalizer.Apply(doc);
        return (new Added(storedSource, grounding), null);
    }

    /// <summary>A method is not added to an object this installation does not own; null when it may be.</summary>
    private static ToolResult<object>? RefuseAddInPlace(string kind, AddRequest request, string model, MetadataRepository? repo)
    {
        if (NotCustomModel(kind, request.ObjectName, model, repo) is not { } notCustom) return null;
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{kind} '{request.ObjectName}' belongs to model '{notCustom}', {ObjectModifyEngine.NotOwned(notCustom)}, " +
            "so a method cannot be added to it.",
            request.ODataAction is not null
                ? ODataExtensionHint
                : kind == "class"
                ? $"Add the method to an extension class in your model instead (`d365fo generate coc {request.ObjectName}` " +
                  "creates one), or add the model to D365FO_CUSTOM_MODELS if you own it."
                : $"Add the method to an extension class of the {kind} in your model instead, " +
                  "or add the model to D365FO_CUSTOM_MODELS if you own it.");
    }

    /// <summary>
    /// Checks that need no bridge: a kind that holds methods, the names, and a source that
    /// declares exactly this one method. Run before the bridge gate, so a malformed call is
    /// answered the same way on any machine.
    /// </summary>
    internal static ToolResult<object>? CheckAddInput(AddRequest request)
    {
        var kind = ObjectModifyEngine.NormalizeKind(request.Kind);
        if (!AddableKinds.Contains(kind))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A method cannot be added to kind '{request.Kind}'. Supported: {string.Join(", ", AddableKinds)}.",
                "Form data source and control methods: `d365fo generate datasource-method` / `generate control-method`.");
        }
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(request.MethodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Method name is required.");
        if (string.IsNullOrWhiteSpace(request.Source))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The method source is required: the whole new method, signature and body.",
                "CLI: --source <XPP> or --source-file <PATH>. MCP: `source`.");
        }

        // The header walk skips a body by brace matching and does not notice one left open, so
        // count the braces outside strings and comments first.
        var masked = XppLexer.Mask(request.Source);
        var declared = masked.Count(c => c == '{') == masked.Count(c => c == '}')
            ? MethodSourceSplicer.DeclaredMethodNames(request.Source)
            : null;
        if (declared is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The source cannot be checked statically (a macro-declared method, or unbalanced braces).",
                "Pass one complete X++ method with balanced braces.");
        }
        if (declared.Count == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares no method. It must be the whole method '{request.MethodName}': signature, braces and body.",
                $"For example: public void {request.MethodName}() {{ ... }}, or public static ... for a class (static) method.");
        }
        if (declared.Count > 1)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares {declared.Count} methods ({string.Join(", ", declared)}). One call adds one method.",
                "Run the command once per method.");
        }
        if (!string.Equals(declared[0], request.MethodName, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares '{declared[0]}', but the method being added is '{request.MethodName}'.",
                "Use the same name in the command and in the signature.");
        }
        return null;
    }

    // ------------------------------------------------------------------ shared legs

    private static string? ResolveModel(string kind, string objectName, string? model, MetadataRepository? repo)
    {
        if (!string.IsNullOrWhiteSpace(model) || repo is null) return model;
        return kind switch
        {
            "class" => repo.GetClassDetails(objectName)?.Class.Model,
            "table" => repo.GetTableDetails(objectName)?.Table.Model,
            "edt" => repo.GetEdt(objectName)?.Model,
            "enum" => repo.GetEnum(objectName)?.Enum.Model,
            "form" => repo.GetForm(objectName)?.Form.Model,
            "dataentityview" => ObjectModifyEngine.DataEntityModel(repo, objectName),
            _ => null,
        };
    }

    /// <summary>
    /// The model that keeps the object from being changed in place, or null when it may be. Both
    /// the target model and the owner the index knows must be custom: --model names where to
    /// write, so naming a custom model must not open a Microsoft or ISV object.
    /// </summary>
    private static string? NotCustomModel(string kind, string objectName, string model, MetadataRepository? repo)
    {
        if (!ObjectModifyEngine.IsCustomModel(model, repo)) return model;
        var owner = ResolveModel(kind, objectName, null, repo);
        return !string.IsNullOrWhiteSpace(owner)
               && !string.Equals(owner, model, StringComparison.OrdinalIgnoreCase)
               && !ObjectModifyEngine.IsCustomModel(owner!, repo)
            ? owner
            : null;
    }

    private static ToolResult<object> ModelNotResolved(string kind, string objectName)
        => ToolResult<object>.Fail(NotFoundCodeFor(kind),
            $"{kind} '{objectName}' was not found in the SQLite index and no --model override was supplied.",
            "Run `d365fo index build` + `d365fo index extract`, or pass --model <MODEL> explicitly.");

    /// <summary>Read the live object as XML through the bridge and parse it.</summary>
    private static (string? Xml, XDocument? Doc, ToolResult<object>? Failure) ReadLive(
        BridgeClient client, string kind, string objectName)
    {
        JsonObject? readResult;
        try
        {
            readResult = client.SendAsync("readObjectXml", new JsonObject { ["kind"] = kind, ["name"] = objectName })
                .GetAwaiter().GetResult();
        }
        catch (BridgeException ex)
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired, "Bridge error while reading the object: " + ex.Message));
        }
        if (readResult is null)
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired, "Bridge returned no result for readObjectXml."));
        if ((bool?)readResult["ok"] != true)
        {
            var code = (string?)readResult["error"] ?? "READ_FAILED";
            var msg = (string?)readResult["message"] ?? "unknown error";
            return (null, null, ToolResult<object>.Fail(code == "NOT_FOUND" ? NotFoundCodeFor(kind) : code,
                $"Bridge could not read {kind} '{objectName}': {msg}"));
        }
        var xml = (string?)readResult["xml"];
        if (string.IsNullOrWhiteSpace(xml))
            return (null, null, ToolResult<object>.Fail("READ_FAILED", "Bridge returned an empty xml payload for " + objectName + "."));

        try
        {
            return (xml, XDocument.Parse(xml), null);
        }
        catch (Exception ex)
        {
            return (null, null, ToolResult<object>.Fail("READ_FAILED", "Could not parse XML returned by the bridge: " + ex.Message));
        }
    }

    /// <summary>
    /// Give a table or data entity the <c>SourceCode</c> block Visual Studio writes on every one:
    /// right after <c>Name</c>, its class declaration first and its methods inside, and on an entity
    /// also the <c>classDeclaration</c> of its <c>ViewMetadata</c> query. A table without the
    /// declaration compiles but its own methods misbehave at runtime (a form cannot save it), an
    /// entity without it builds and reads but never writes a row (ENT001, ENT003), and a
    /// <c>Methods</c> element at the root is not part of <c>AxTable</c>, so the AOT reader drops it.
    /// Returns a warning naming what was repaired, or null when nothing was missing.
    /// </summary>
    /// <param name="kind">The object kind; only <c>table</c> and <c>dataentityview</c> are touched.</param>
    /// <param name="root">The object's root element.</param>
    /// <param name="objectName">The object's name, for the declaration.</param>
    internal static string? RepairSourceCode(string kind, XElement root, string objectName)
    {
        var isEntity = kind is "dataentityview" or "entity";
        if (kind != "table" && !isEntity) return null;
        var ns = root.Name.Namespace;
        var repaired = new List<string>();
        var sourceCode = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode");
        if (sourceCode is null)
        {
            sourceCode = new XElement(ns + "SourceCode");
            if (root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name") is { } name) name.AddAfterSelf(sourceCode);
            else root.AddFirst(sourceCode);
        }
        if (sourceCode.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration") is not { } declaration
            || string.IsNullOrWhiteSpace(declaration.Value))
        {
            sourceCode.Elements().Where(e => e.Name.LocalName == "Declaration").Remove();
            sourceCode.AddFirst(new XElement(ns + "Declaration", new XCData($"public class {objectName} extends common\n{{\n}}\n")));
            repaired.Add($"added its class declaration `public class {objectName} extends common`");
        }
        if (!sourceCode.Elements().Any(e => e.Name.LocalName == "Methods"))
            sourceCode.Add(new XElement(ns + "Methods"));
        if (root.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods") is { } stray)
        {
            stray.Remove();
            sourceCode.Elements().First(e => e.Name.LocalName == "Methods").Add(stray.Elements());
            repaired.Add("moved its methods into <SourceCode>, where Visual Studio reads them");
        }
        if (isEntity && RepairEntityQueryDeclaration(root)) repaired.Add("added the classDeclaration of its ViewMetadata query");
        var what = isEntity ? "Data entity" : "Table";
        return repaired.Count == 0 ? null : $"{what} '{objectName}' was not in Visual Studio's shape; " + string.Join(" and ", repaired) + ".";
    }

    /// <summary>
    /// Give an entity's <c>ViewMetadata</c> its <c>classDeclaration</c> method when it has none.
    /// Returns true when it added one.
    /// </summary>
    private static bool RepairEntityQueryDeclaration(XElement root)
    {
        if (EntityShapeRules.HasQueryDeclaration(root)) return false;
        var ns = root.Name.Namespace;
        var viewMetadata = root.Elements().First(e => e.Name.LocalName == "ViewMetadata");
        var sourceCode = viewMetadata.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode");
        if (sourceCode is null)
        {
            sourceCode = new XElement(ns + "SourceCode");
            if (viewMetadata.Elements().FirstOrDefault(e => e.Name.LocalName == "Name") is { } name) name.AddAfterSelf(sourceCode);
            else viewMetadata.AddFirst(sourceCode);
        }
        var methods = sourceCode.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
        if (methods is null) sourceCode.Add(methods = new XElement(ns + "Methods"));
        methods.Elements()
            .Where(m => m.Name.LocalName == "Method"
                        && string.Equals(m.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim(), "classDeclaration", StringComparison.OrdinalIgnoreCase))
            .Remove();
        methods.AddFirst(Scaffolding.XppScaffolder.EntityQuerySourceCode(ns)
            .Elements().First().Elements().First());
        return true;
    }

    /// <summary>Write the edited object back through the bridge's <c>updateObject</c>; null on success.</summary>
    private static ToolResult<object>? WriteBack(BridgeClient client, string kind, string objectName, string model, string newXml)
    {
        JsonObject? updateResult;
        try
        {
            updateResult = client.SendAsync("updateObject", new JsonObject
            {
                ["kind"] = kind,
                ["name"] = objectName,
                ["model"] = model,
                ["xml"] = newXml,
            }).GetAwaiter().GetResult();
        }
        catch (BridgeException ex)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, "Bridge error while writing the object: " + ex.Message);
        }
        if (updateResult is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, "Bridge returned no result for updateObject.");
        if ((bool?)updateResult["ok"] != true)
        {
            var code = (string?)updateResult["error"] ?? D365FoErrorCodes.WriteFailed;
            var msg = (string?)updateResult["message"] ?? "unknown error";
            return ToolResult<object>.Fail(code, $"Bridge could not update {kind} '{objectName}': {msg}");
        }
        return null;
    }

    private static XElement AddChild(XElement parent, string localName)
    {
        var child = new XElement(parent.Name.Namespace + localName);
        parent.Add(child);
        return child;
    }

    /// <summary>
    /// A method as Visual Studio stores it: declaration in column 5, body in column 9. A source
    /// written flush left (every line starting in column 1 at its outermost level) is shifted by
    /// four spaces; one that is already indented, or holds a verbatim string that a shift would
    /// change, is kept as given. A source whose signature alone is flush left, the shape read
    /// commands return, gets only its signature indented to match the lines below it.
    /// Otherwise the written method fails BPIndentationError.
    /// </summary>
    /// <param name="source">The method source as the caller gave it.</param>
    internal static string IndentForStorage(string source)
    {
        if (source.Contains("@\"", StringComparison.Ordinal)) return source;
        // Each line keeps its own ending, so a source mixing LF and CRLF is shifted on every line.
        var lines = System.Text.RegularExpressions.Regex.Split(source, "(?<=\n)");
        var code = lines.Where(l => l.Trim().Length > 0).ToList();
        if (code.Count == 0 || code.All(l => l[0] is ' ' or '\t')) return source;
        if (code.Count > 1 && code.Skip(1).All(l => l[0] is ' ' or '\t'))
        {
            var indent = code.Skip(1).Select(l => l[..(l.Length - l.TrimStart(' ', '\t').Length)])
                .MinBy(i => i.Length)!;
            var first = Array.IndexOf(lines, code[0]);
            lines[first] = indent + lines[first];
            return string.Concat(lines);
        }
        return string.Concat(lines.Select(l => l.Trim().Length == 0 ? l : "    " + l));
    }

    /// <summary>The object's declaration source: <c>SourceCode/Declaration</c>, or a form's <c>classDeclaration</c> method.</summary>
    private static string? OwnDeclaration(XElement? root, XElement? methods)
        => root?.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
               ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration")?.Value
           ?? methods?.Elements()
               .FirstOrDefault(e => e.Name.LocalName == "Method"
                   && string.Equals(Local(e, "Name"), "classDeclaration", StringComparison.OrdinalIgnoreCase))
               ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Source")?.Value;

    /// <summary>
    /// Grounding token (opt-in enforcement, same convention as
    /// <c>D365FO.Cli.Commands.Generate.GroundingGate</c>) plus an <b>unconditional</b>
    /// reference/BP validation gate — acceptance criteria for #112 requires the write
    /// to be blocked on validation failure regardless of D365FO_GROUNDING_ENFORCE,
    /// since this mutates a live, already-shipped object rather than a scaffold file.
    /// </summary>
    /// <param name="request">The edit: object, method, and the new body or source.</param>
    /// <param name="repo">Index the references are resolved against; null skips the self-check.</param>
    /// <param name="warnings">Receives every non-blocking finding.</param>
    /// <param name="oldCode">The method's source before the edit: a reference it already made is
    /// reported as a warning, not a block, because the edit did not introduce it.</param>
    /// <param name="ownMembers">Methods the object has, plus the one being added, so a call to
    /// itself or to a sibling added since the last index refresh is not "unknown".</param>
    /// <param name="ownDeclaration">The object's declaration: its imports and constants are in scope.</param>
    /// <param name="references">What references resolve against when it is not <paramref name="repo"/> itself.</param>
    private static (object Grounding, ToolResult<object>? Failure) CheckGrounding(
        ModifyRequest request, MetadataRepository? repo, List<string> warnings,
        string? oldCode = null, IReadOnlyCollection<string>? ownMembers = null, string? ownDeclaration = null,
        IReferenceIndex? references = null)
    {
        int refErrors = 0, refWarnings = 0, bpErrors = 0, bpWarnings = 0, verified = 0;
        var violationDetails = new List<string>();

        if (repo is not null)
        {
            try
            {
                var code = (string.IsNullOrWhiteSpace(request.NewBody) ? request.NewSource : request.NewBody) ?? string.Empty;
                var resolved = ReferenceResolver.Resolve(code, references ?? repo, request.ObjectName, ownMembers, ownDeclaration);
                verified = resolved.VerifiedCount;
                var inherited = string.IsNullOrWhiteSpace(oldCode)
                    ? new HashSet<(string, string)>()
                    : ReferenceResolver.Resolve(oldCode, references ?? repo, request.ObjectName, ownMembers, ownDeclaration).Violations
                        .Select(v => (v.Kind, v.Identifier.ToLowerInvariant())).ToHashSet();
                foreach (var v in resolved.Violations)
                {
                    var preExisting = inherited.Contains((v.Kind, v.Identifier.ToLowerInvariant()));
                    if (v.Severity == "error" && !preExisting) refErrors++; else refWarnings++;
                    violationDetails.Add($"[{v.Kind}] line {v.Line}: {v.Identifier} — {v.Detail}"
                        + (preExisting ? " (already in the old source, not introduced by this edit)" : string.Empty));
                }

                var stats = repo.HasPropertyStats() ? repo : (IPropertyStatsProvider?)null;
                foreach (var v in XppValidator.Validate(code, XppValidator.CodeTypeXpp, stats, ownerKind: request.Kind))
                {
                    if (v.Severity == "error") bpErrors++; else bpWarnings++;
                    violationDetails.Add($"[{v.Rule}] line {v.Line}: {v.Excerpt} — {v.Fix}");
                }
            }
            catch (Exception ex)
            {
                warnings.Add("validation self-check skipped: " + ex.Message);
            }
        }
        else
        {
            warnings.Add("validation self-check skipped: no index available (run `d365fo index build` + `d365fo index extract`).");
        }

        var enforceToken = ProvenanceStore.EnforcementEnabled;
        bool tokenValid = false;
        string? tokenReason = null;
        if (!string.IsNullOrWhiteSpace(request.GroundingToken) || enforceToken)
        {
            (tokenValid, var reason) = ProvenanceStore.Validate(request.GroundingToken, request.ObjectName);
            if (!tokenValid)
            {
                tokenReason = reason;
                if (enforceToken)
                {
                    var groundingFail = new
                    {
                        enforced = true,
                        tokenValid = false,
                    };
                    return (groundingFail, ToolResult<object>.Fail(D365FoErrorCodes.GroundingRequired, reason,
                        $"Run `d365fo prepare change {request.ObjectName} --method {request.MethodName}` and pass the returned token via --grounding-token."));
                }
                warnings.Add("grounding: " + reason);
            }
        }

        var grounding = new
        {
            enforced = enforceToken,
            tokenSupplied = !string.IsNullOrWhiteSpace(request.GroundingToken),
            tokenValid,
            tokenReason,
            verifiedReferences = verified,
            referenceErrors = refErrors,
            referenceWarnings = refWarnings,
            bpErrors,
            bpWarnings,
            violations = violationDetails.Count > 0 ? violationDetails : null,
        };

        if (refErrors > 0 || bpErrors > 0)
        {
            return (grounding, ToolResult<object>.Fail(D365FoErrorCodes.ValidationFailed,
                $"New body for {request.ObjectName}::{request.MethodName} contains {refErrors} unresolved reference(s) " +
                $"and {bpErrors} BP error(s):\n" + string.Join("\n", violationDetails),
                "Fix the identifiers / BP issues (`d365fo validate references`, `d365fo validate xpp`), then retry. " +
                "Unlike `generate`, this gate is not bypassable via D365FO_GROUNDING_ENFORCE — it always blocks writes to a live object."));
        }

        foreach (var detail in violationDetails)
            warnings.Add("validation: " + detail);

        return (grounding, null);
    }

    /// <summary>
    /// Checks that need no bridge: exactly one of body and source, a body that is not a whole
    /// declaration, a source that declares this one method. <see cref="Modify"/> runs them before
    /// the bridge gate, so a malformed call is answered the same way on any machine.
    /// </summary>
    internal static ToolResult<object>? CheckInput(ModifyRequest request)
    {
        var hasBody = !string.IsNullOrWhiteSpace(request.NewBody);
        var hasSource = !string.IsNullOrWhiteSpace(request.NewSource);
        if (hasBody == hasSource)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasBody
                    ? "Pass either a body or a full source, not both."
                    : "A method body (or a full method source) is required.",
                "--body (MCP: `body`) takes the statements between the braces and keeps the signature. " +
                "--source (MCP: `source`) replaces the whole method, signature included.");
        }

        // A full declaration passed as a body would be spliced inside the old method's braces.
        if (hasBody && MethodSourceSplicer.RefuseDeclarationAsBody(request.NewBody!, request.MethodName ?? string.Empty) is { } refusal)
            return ToolResult<object>.Fail(refusal.Code!, refusal.Error!, refusal.Hint);

        return hasSource ? CheckFullSource(request.NewSource!, request.MethodName ?? string.Empty) : null;
    }

    /// <summary>
    /// A full source must declare exactly one method, under the method's own name. Otherwise the
    /// write would leave a <c>&lt;Method&gt;</c> node the metadata provider rejects (XML014).
    /// </summary>
    private static ToolResult<object>? CheckFullSource(string source, string methodName)
    {
        var declared = MethodSourceSplicer.DeclaredMethodNames(source);
        if (declared is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The source cannot be checked statically (a macro-declared method, or unbalanced braces).",
                "Pass a complete X++ method with balanced braces, or edit this method in Visual Studio.");
        }

        if (declared.Count == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares no method. It replaces the whole method, so it needs the signature of '{methodName}' and its braces.",
                "To replace only the statements and keep the signature, use --body (MCP: `body`) instead.");
        }

        if (declared.Count > 1)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares {declared.Count} methods ({string.Join(", ", declared)}). One <Method> node holds one method.",
                "Pass one method. Add further methods with `generate` instead.");
        }

        if (!string.Equals(declared[0], methodName, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares '{declared[0]}', but the method being replaced is '{methodName}'.",
                "Keep the method's name. Renaming a method is not a body change.");
        }

        return null;
    }

    /// <summary>
    /// True for an interface: the <c>IsInterface</c> property when the XML carries it, else the
    /// <c>interface</c> keyword in the declaration's header (the on-disk AOT file has only that).
    /// </summary>
    private static bool IsInterface(XElement? root)
    {
        var value = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "IsInterface")?.Value?.Trim();
        if (string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            return true;

        var declaration = root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Declaration")?.Value;
        if (string.IsNullOrEmpty(declaration)) return false;
        var blanked = AotMethodSourceRules.BlankComments(declaration);
        var open = blanked.IndexOf('{');
        var header = open < 0 ? blanked : blanked[..open];
        return System.Text.RegularExpressions.Regex.IsMatch(header, @"\binterface\b");
    }

    private static string NotFoundCodeFor(string kind) => kind switch
    {
        "class" => D365FoErrorCodes.ClassNotFound,
        "table" => D365FoErrorCodes.TableNotFound,
        "edt" => D365FoErrorCodes.EdtNotFound,
        "form" => D365FoErrorCodes.FormNotFound,
        "dataentityview" => D365FoErrorCodes.EntityNotFound,
        _ => "NOT_FOUND",
    };

    /// <summary>
    /// Locate the top-level method container: a direct child <c>&lt;Methods&gt;</c>
    /// of the root (AxTable's shape) or a <c>&lt;Methods&gt;</c> whose parent is
    /// <c>&lt;SourceCode&gt;</c> (AxClass/AxForm's shape) — mirrors the same
    /// resolution order <c>MetadataExtractor.ExtractMethodsWithSources</c> uses, so
    /// "the method the index knows about" and "the method this command edits" never
    /// disagree. Deliberately ignores nested Methods containers under DataSources/
    /// DataControls (form datasource/control override methods — see
    /// <c>FormMethodScaffolder</c>, which has its own dedicated commands).
    /// </summary>
    internal static XElement? LocateMethodsContainer(XElement? root)
    {
        if (root is null) return null;
        var direct = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods");
        if (direct is not null) return direct;

        // The object's own <SourceCode> wins. A data entity also carries a <SourceCode> inside
        // ViewMetadata, which holds the methods of its embedded query, not the entity's. Found
        // first by a document-order walk only when the entity's own has no <Methods>, so a new
        // entity method could land on the query.
        var own = root.Elements().FirstOrDefault(x => x.Name.LocalName == "SourceCode");
        if (own is not null)
            return own.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods");

        return root.Descendants().FirstOrDefault(x =>
            x.Name.LocalName == "Methods" &&
            x.Parent is { } p && p.Name.LocalName == "SourceCode");
    }

    private static string? Local(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
}
