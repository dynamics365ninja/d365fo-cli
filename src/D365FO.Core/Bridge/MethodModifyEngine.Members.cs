using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Journal;
using D365FO.Core.Validation;

namespace D365FO.Core.Bridge;

/// <summary>
/// The object-level edits next to method bodies: replace a declaration, remove a method, rename a
/// class, table, EDT or base enum. Same contract as the rest of the engine — read the live object through the bridge, edit
/// the parsed document, journal the pre-image, write back — so each one is undoable.
/// </summary>
public static partial class MethodModifyEngine
{
    /// <summary>Kinds whose declaration <c>modify declaration</c> replaces.</summary>
    private static readonly IReadOnlySet<string> DeclarationKinds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "class", "table", "form", "entity", "dataentityview" };

    // ------------------------------------------------------------------ declaration

    /// <summary>Inputs for <c>d365fo modify declaration</c>.</summary>
    public sealed record DeclarationRequest(
        string Kind, string ObjectName, string Source, string? Model = null, string? GroundingToken = null);

    /// <summary>Replace the declaration (doc comment, attributes, header, members) of a class, table, form or data entity.</summary>
    public static ToolResult<object> SetDeclaration(DeclarationRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckDeclarationInput(request) is { } inputFailure) return inputFailure;
        return WithBridge("modify declaration", bridgeOptions, client => SetDeclarationCore(request, repo, client));
    }

    /// <summary>Checks that need no bridge: a supported kind and a source that declares this object.</summary>
    internal static ToolResult<object>? CheckDeclarationInput(DeclarationRequest request)
    {
        if (!DeclarationKinds.Contains(request.Kind ?? string.Empty))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A declaration cannot be set on kind '{request.Kind}'. Supported: class, table, form, entity.");
        }
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(request.Source))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The declaration source is required.", "CLI: --source <XPP> or --source-file <PATH>. MCP: `source`.");
        }

        var masked = XppLexer.Mask(request.Source);
        if (masked.Count(c => c == '{') != masked.Count(c => c == '}'))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The declaration has unbalanced braces.");
        if (!Regex.IsMatch(masked, $@"\bclass\s+{Regex.Escape(request.ObjectName)}\b", RegexOptions.IgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source does not declare class {request.ObjectName}.",
                $"Pass the whole declaration: doc comment, attributes, `public class {request.ObjectName} ...` and its member block. " +
                "To rename the class use `d365fo modify rename class`.");
        }
        if (MethodSourceSplicer.DeclaredMethodNames(StripClassHeader(request.Source)) is { Count: > 0 } methods)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The declaration also declares method(s) {string.Join(", ", methods)}; a declaration holds members only.",
                "Add methods with `d365fo modify add-method`.");
        }
        return null;
    }

    internal static ToolResult<object> SetDeclarationCore(
        DeclarationRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
    {
        if (CheckDeclarationInput(request) is { } inputFailure) return inputFailure;
        var kind = ObjectModifyEngine.NormalizeKind(request.Kind);
        var model = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (string.IsNullOrWhiteSpace(model)) return ModelNotResolved(kind, request.ObjectName);
        if (!ObjectModifyEngine.IsCustomModel(model!, repo))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{kind} '{request.ObjectName}' belongs to model '{model}', which is not a configured custom model, so its declaration cannot be replaced.",
                "Add the model to D365FO_CUSTOM_MODELS if you own it; otherwise add members in an extension class.");
        }

        var (xml, doc, readFailure) = ReadLive(client, kind, request.ObjectName);
        if (readFailure is not null) return readFailure;
        // A table or entity written without its declaration gets one here, which the new source then
        // replaces. An entity also gets its ViewMetadata classDeclaration, which the source does not set.
        var hadDeclaration = doc!.Root!.Elements().Any(e => e.Name.LocalName == "SourceCode" && e.Elements().Any(d => d.Name.LocalName == "Declaration"));
        var shapeRepair = RepairSourceCode(kind, doc.Root!, request.ObjectName);

        // A class, table and entity keep it in SourceCode/Declaration; a form keeps it as the
        // classDeclaration method. Only the object's own SourceCode counts: an entity's ViewMetadata
        // has one too.
        var root = doc!.Root!;
        var target = kind == "form"
            ? LocateMethodsContainer(root)?.Elements()
                .Where(e => e.Name.LocalName == "Method")
                .FirstOrDefault(e => string.Equals(Local(e, "Name"), "classDeclaration", StringComparison.OrdinalIgnoreCase))
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Source")
            : root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration");
        if (target is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.MemberNotFound,
                $"{kind} '{request.ObjectName}' has no declaration to replace.");
        }

        var oldDeclaration = kind is "table" or "dataentityview" && !hadDeclaration ? null : target.Value;
        var warnings = new List<string>();
        if (shapeRepair is not null) warnings.Add(shapeRepair);
        var (grounding, gateFailure) = CheckGrounding(
            new ModifyRequest(kind, request.ObjectName, "classDeclaration", null, model, request.GroundingToken, request.Source),
            repo, warnings, oldDeclaration);
        if (gateFailure is not null) return gateFailure;

        target.ReplaceAll(new XCData(request.Source));
        var newXml = doc.ToString(SaveOptions.DisableFormatting);
        ObjectModifyEngine.RecordJournalEntry(
            new ObjectModifyEngine.WriteTarget(kind, request.ObjectName, model!, IsExtension: false, Exists: true),
            xml!, $"modify declaration {kind} {request.ObjectName}", journalDbOverride);
        if (WriteBack(client, kind, request.ObjectName, model!, newXml) is { } writeFailure) return writeFailure;

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            model,
            source = "bridge",
            mode = "declaration",
            oldDeclaration,
            newDeclaration = request.Source,
            grounding,
        }, warnings);
    }

    /// <summary>The source with its <c>class X ... {</c> header and outer braces removed, to look for methods in the member block.</summary>
    private static string StripClassHeader(string source)
    {
        var open = source.IndexOf('{');
        var close = source.LastIndexOf('}');
        return open >= 0 && close > open ? source[(open + 1)..close] : source;
    }

    // ------------------------------------------------------------------ remove a method

    /// <summary>Remove a method from a class, table or form in a custom model.</summary>
    public static ToolResult<object> RemoveMethod(
        string kind, string objectName, string methodName, string? model, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckRemoveInput(kind, objectName, methodName) is { } inputFailure) return inputFailure;
        return WithBridge("modify remove-method", bridgeOptions,
            client => RemoveMethodCore(kind, objectName, methodName, model, repo, client));
    }

    internal static ToolResult<object>? CheckRemoveInput(string kind, string objectName, string methodName)
    {
        if (!AddableKinds.Contains(kind ?? string.Empty))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A method cannot be removed from kind '{kind}'. Supported: {string.Join(", ", AddableKinds)}.");
        }
        if (string.IsNullOrWhiteSpace(objectName) || string.IsNullOrWhiteSpace(methodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object and method names are required.");
        if (string.Equals(methodName, "classDeclaration", StringComparison.OrdinalIgnoreCase))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "classDeclaration cannot be removed; replace it with `d365fo modify declaration`.");
        return null;
    }

    internal static ToolResult<object> RemoveMethodCore(
        string kind, string objectName, string methodName, string? model, MetadataRepository? repo,
        BridgeClient client, string? journalDbOverride = null)
    {
        if (CheckRemoveInput(kind, objectName, methodName) is { } inputFailure) return inputFailure;
        kind = kind.Trim().ToLowerInvariant();
        model = ResolveModel(kind, objectName, model, repo);
        if (string.IsNullOrWhiteSpace(model)) return ModelNotResolved(kind, objectName);
        if (RefuseRemoveInPlace(kind, objectName, model!, repo) is { } notCustomFailure) return notCustomFailure;

        var (xml, doc, readFailure) = ReadLive(client, kind, objectName);
        if (readFailure is not null) return readFailure;
        var warnings = new List<string>();
        var (removedSource, editFailure) = RemoveFromDocument(doc!, kind, objectName, methodName, warnings);
        if (editFailure is not null) return editFailure;
        var newXml = doc!.ToString(SaveOptions.DisableFormatting);
        ObjectModifyEngine.RecordJournalEntry(
            new ObjectModifyEngine.WriteTarget(kind, objectName, model!, IsExtension: false, Exists: true),
            xml!, $"modify remove-method {kind} {objectName} {methodName}", journalDbOverride);
        if (WriteBack(client, kind, objectName, model!, newXml) is { } writeFailure) return writeFailure;

        return ToolResult<object>.Success(new
        {
            kind,
            name = objectName,
            method = methodName,
            model,
            source = "bridge",
            mode = "remove",
            removedSource,
        }, warnings);
    }

    /// <summary>A method of an object this installation does not own is not removed; null when it may be.</summary>
    private static ToolResult<object>? RefuseRemoveInPlace(string kind, string objectName, string model, MetadataRepository? repo)
        => ObjectModifyEngine.IsCustomModel(model, repo)
            ? null
            : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{kind} '{objectName}' belongs to model '{model}', which is not a configured custom model, so its methods cannot be removed.",
                "Add the model to D365FO_CUSTOM_MODELS if you own it.");

    /// <summary>Take a method out of the document. Writes nothing.</summary>
    private static (string? RemovedSource, ToolResult<object>? Failure) RemoveFromDocument(
        XDocument doc, string kind, string objectName, string methodName, List<string> warnings)
    {
        var shapeRepair = RepairSourceCode(kind, doc.Root!, objectName);
        var method = LocateMethodsContainer(doc.Root)?.Elements()
            .Where(e => e.Name.LocalName == "Method")
            .FirstOrDefault(e => string.Equals(Local(e, "Name"), methodName, StringComparison.OrdinalIgnoreCase));
        if (method is null)
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"Method '{methodName}' does not exist on {kind} '{objectName}'."));
        }

        var removedSource = Local(method, "Source");
        method.Remove();
        warnings.Add($"Callers of {objectName}.{methodName} are not checked: search with `d365fo find refs {methodName}` before building.");
        if (shapeRepair is not null) warnings.Add(shapeRepair);
        return (removedSource, null);
    }


    // ------------------------------------------------------------------ rename an object

    /// <summary>The kinds <c>modify rename</c> takes, each only in a custom model.</summary>
    /// <remarks>
    /// These four are named by their own file and by references the index can list. Other kinds
    /// carry their name in places a rename of the one object cannot follow: a data entity in its
    /// public entity and collection names and its staging table, a form, view or query in the
    /// menu items, privileges and data sources that bind it, a menu item or security object in
    /// the role tree. Those stay with Visual Studio. An extension is named after the object it
    /// extends, so it is refused rather than renamed.
    /// </remarks>
    public static readonly IReadOnlyList<string> RenameKinds = new[] { "class", "table", "edt", "enum" };

    /// <summary>Methods listed in <c>data.codeReferences</c> before the list is cut.</summary>
    internal const int RenameCodeReferenceLimit = 50;

    /// <summary>
    /// Rename a class, table, EDT or base enum in a custom model: create it under the new name,
    /// delete the old one, and keep <paramref name="project"/> in step when one is named.
    /// </summary>
    public static ToolResult<object> RenameObject(
        string kind, string oldName, string newName, string? model, MetadataRepository? repo,
        string? project = null, BridgeOptions? bridgeOptions = null)
    {
        if (CheckRenameInput(kind, oldName, newName) is { } inputFailure) return inputFailure;
        return WithBridge("modify rename", bridgeOptions,
            client => RenameObjectCore(kind, oldName, newName, model, repo, client, project: project));
    }

    internal static ToolResult<object>? CheckRenameInput(string kind, string oldName, string newName)
    {
        var type = string.IsNullOrWhiteSpace(kind) ? null : ObjectTypes.ObjectTypeRegistry.Find(kind);
        // An extension's name is <Base>.<Suffix>: it says which object it extends, so a new name
        // would detach it or collide with another model's extension.
        if (type?.Kind.EndsWith("extension", StringComparison.Ordinal) == true || (oldName ?? string.Empty).Contains('.'))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{oldName}' is an extension, and an extension is not renamed: its name says which object it extends.",
                "Create a new extension with `d365fo generate extension` and move the members to it, then delete this one.");
        }
        if (type is null || !RenameKinds.Contains(type.Kind))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Kind '{kind}' cannot be renamed here. Supported: {string.Join(", ", RenameKinds)}.",
                "A table field: `d365fo modify rename-field`. Forms, data entities, views, queries, menu items and security objects: " +
                "rename in Visual Studio, then fix what `d365fo find refs <Name>` lists.");
        }
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"The old and the new {type.Kind} name are required.");
        if (!Regex.IsMatch(newName, @"^[A-Za-z_]\w*$"))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{newName}' is not a valid X++ identifier.");
        // X++ names are case-insensitive: a case-only "rename" would create over the object and then delete it.
        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The new name is the old name (X++ names ignore case).");
        return null;
    }

    /// <summary>
    /// The object's own XML is rewritten: its <c>&lt;Name&gt;</c>, every self-reference in its
    /// X++ (<c>Old::find()</c>, <c>select ... from Old</c>, <c>new Old()</c>), and for a table the
    /// relations and delete actions that point at itself. References from other objects are
    /// listed, not changed.
    /// </summary>
    internal static ToolResult<object> RenameObjectCore(
        string kind, string oldName, string newName, string? model, MetadataRepository? repo,
        BridgeClient client, string? journalDbOverride = null, string? project = null)
    {
        if (CheckRenameInput(kind, oldName, newName) is { } inputFailure) return inputFailure;
        var type = ObjectTypes.ObjectTypeRegistry.Find(kind)!;
        kind = type.Kind;
        var noun = kind switch { "edt" => "EDT", "enum" => "Enum", _ => char.ToUpperInvariant(kind[0]) + kind[1..] };
        if (!string.IsNullOrWhiteSpace(project) && !RnrProjRegistry.IsProjectFile(project))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{project}' is not an existing .rnrproj file.", "Nothing was renamed.");

        model = ResolveModel(kind, oldName, model, repo);
        if (string.IsNullOrWhiteSpace(model)) return ModelNotResolved(kind, oldName);
        if (NotCustomModel(kind, oldName, model!, repo) is { } locked)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{noun} '{oldName}' belongs to model '{locked}', which is not a configured custom model, so it cannot be renamed.",
                $"Only an object you own is renamed. If {locked} is yours: `d365fo config set D365FO_CUSTOM_MODELS --add {locked}`. " +
                $"Otherwise create your own {kind} under the new name.");
        }
        if (repo?.SymbolKinds(newName) is { Count: > 0 } taken)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"'{newName}' is already a {string.Join("/", taken)} in the index.", "Pick another name.");
        }

        var (xml, doc, readFailure) = ReadLive(client, kind, oldName);
        if (readFailure is not null) return readFailure;

        var root = doc!.Root!;
        var nameEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name");
        if (nameEl is null) return ToolResult<object>.Fail("READ_FAILED", $"{noun} '{oldName}' has no <Name>.");
        nameEl.Value = newName;

        // Case-sensitive on purpose: `ContosoTable contosoTable;` keeps its variable name.
        var word = new Regex($@"(?<![\w.]){Regex.Escape(oldName)}\b");
        var selfReferences = 0;
        foreach (var source in root.Descendants().Where(e => e.Name.LocalName is "Declaration" or "Source"))
        {
            var text = source.Value;
            selfReferences += word.Matches(XppLexer.Mask(text)).Count;
            source.ReplaceAll(new XCData(ReplaceOutsideStrings(text, word, newName)));
        }

        // A table that relates to itself (a parent row, a hierarchy) names itself in the relation
        // and in a cascading delete action. Field groups and indexes name fields, not the table.
        var selfRelations = 0;
        if (kind == "table")
        {
            foreach (var target in root.Descendants().Where(e =>
                         (e.Name.LocalName == "RelatedTable"
                          || (e.Name.LocalName == "Table" && e.Ancestors().Any(a => a.Name.LocalName == "DeleteActions")))
                         && !e.HasElements
                         && string.Equals(e.Value.Trim(), oldName, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                target.Value = newName;
                selfRelations++;
            }
        }

        // The index can be behind the model (an object written a moment ago), so ask the provider too.
        if (ReadLive(client, kind, newName).Failure is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, $"A {kind} '{newName}' already exists.", "Pick another name.");

        var command = $"modify rename {kind} {oldName} {newName}";
        var projectNotes = new List<string>();

        // Create first: a failed create leaves the old object untouched. Each step is journaled only
        // once it has happened — undoing a "create" that failed would delete whatever holds the name.
        if (Send(client, "createObject", new JsonObject
            {
                ["kind"] = kind, ["name"] = newName, ["model"] = model, ["xml"] = doc.ToString(SaveOptions.DisableFormatting),
            }) is { } createFailure)
        {
            return createFailure;
        }
        var added = ProjectStep(project, projectNotes, () =>
        {
            var registration = RnrProjRegistry.RegisterInProject(project!, type.AotSubfolder, newName, model);
            projectNotes.Add(registration.Added
                ? $"project: added {registration.Include} to {project}."
                : $"project: {registration.Include} was already in {project}.");
            return registration.Delta;
        }, $"{newName} was created but not added to {project}");
        RecordRenameJournal(kind, newName, model!, null, JournalOperation.Create, command, journalDbOverride, added);

        if (Send(client, "deleteObject", new JsonObject { ["kind"] = kind, ["name"] = oldName, ["model"] = model }) is { } deleteFailure)
        {
            return ToolResult<object>.Fail(deleteFailure.Error!.Code,
                $"'{newName}' was created but '{oldName}' could not be deleted: {deleteFailure.Error.Message}",
                $"Delete the old {kind} with `d365fo delete --kind {kind} --name {oldName} --install-to {model}`, or `d365fo undo` to drop the new one.");
        }
        var removed = ProjectStep(project, projectNotes, () =>
        {
            var delta = RnrProjRegistry.RemoveFromProject(project!, type.AotSubfolder, oldName);
            projectNotes.Add(delta is null
                ? $"project: {project} did not list {oldName}."
                : $"project: removed {delta.Include} from {project}.");
            return delta;
        }, $"{oldName} was deleted but not taken out of {project}");
        RecordRenameJournal(kind, oldName, model!, xml, JournalOperation.Delete, command, journalDbOverride, removed);

        // Who still names the old object. The index has not been refreshed yet, so it still knows
        // the old name; the renamed object's own rows are left out, they were rewritten above.
        IReadOnlyList<MetadataRepository.StructuralReference> references = Array.Empty<MetadataRepository.StructuralReference>();
        try
        {
            references = (repo?.FindStructuralReferences(oldName) ?? references)
                .Where(r => !string.Equals(r.Name, oldName, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch { /* listing only */ }

        IReadOnlyList<SourceRefHit> code = Array.Empty<SourceRefHit>();
        var codeTruncated = false;
        string? codeCaveat = null;
        if (repo is not null)
        {
            try
            {
                var found = MethodSourceSearch.Find(repo, oldName, kind: null, model: null,
                    limit: RenameCodeReferenceLimit, sampleLinesPerHit: 0);
                code = found.Hits.Where(h => !string.Equals(h.Name, oldName, StringComparison.OrdinalIgnoreCase)).ToList();
                codeTruncated = found.Truncated;
                codeCaveat = found.Caveat;
            }
            catch { /* listing only */ }
        }

        var warnings = new List<string>
        {
            $"Other objects that use '{oldName}' are not changed: {references.Count} metadata reference(s) in data.references, " +
            $"{code.Count}{(codeTruncated ? "+" : string.Empty)} method(s) in data.codeReferences. " +
            $"`d365fo find refs {oldName} --all-models` also searches the models outside the default scope.",
            "Two journal entries were written (create + delete): `d365fo undo --steps 2` reverts the rename.",
        };
        if (codeCaveat is not null) warnings.Add(codeCaveat);
        if (kind == "table")
        {
            warnings.Add($"A table's name is its database table's name: the next database synchronization creates '{newName}' empty. " +
                         $"Rows in '{oldName}' are not carried over.");
        }
        warnings.AddRange(projectNotes);
        return ToolResult<object>.Success(new
        {
            kind,
            oldName,
            newName,
            model,
            source = "bridge",
            selfReferencesRewritten = selfReferences,
            selfRelationsRewritten = selfRelations,
            references = references.Select(r => new { r.Kind, r.Name, r.Model, r.Via }).ToList(),
            codeReferences = code.Select(h => new { h.Kind, h.Name, h.Model, h.Method }).ToList(),
            codeReferencesTruncated = codeTruncated,
        }, warnings);
    }

    /// <summary>
    /// One project edit of a rename. It never fails the rename: the object is already written,
    /// so a project that could not be changed is reported and the delta is null.
    /// </summary>
    private static RnrProjDelta? ProjectStep(string? project, List<string> notes, Func<RnrProjDelta?> step, string failure)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        try { return step(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.Xml.XmlException or InvalidDataException)
        {
            notes.Add($"project: {failure}: {ex.Message}");
            return null;
        }
    }

    private static string ReplaceOutsideStrings(string text, Regex word, string replacement)
    {
        var masked = XppLexer.Mask(text);
        var result = new System.Text.StringBuilder(text);
        foreach (Match m in word.Matches(masked).Reverse())
            result.Remove(m.Index, m.Length).Insert(m.Index, replacement);
        return result.ToString();
    }

    private static void RecordRenameJournal(
        string kind, string name, string model, string? preImage, JournalOperation operation, string command,
        string? journalDbOverride, RnrProjDelta? projectDelta)
    {
        try
        {
            ModificationJournal.ForIndex(journalDbOverride).Append(new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: command,
                TargetType: JournalTargetType.AotObject,
                Kind: kind,
                ObjectName: name,
                SecondaryKey: null,
                Model: model,
                Operation: operation,
                WritePath: JournalWritePath.Bridge,
                TargetPath: null,
                PreImage: preImage,
                IsTombstone: operation == JournalOperation.Create,
                RnrProjDelta: projectDelta));
        }
        catch { /* best-effort, as every journal write */ }
    }

    private static ToolResult<object>? Send(BridgeClient client, string verb, JsonObject args)
    {
        JsonObject? result;
        try { result = client.SendAsync(verb, args).GetAwaiter().GetResult(); }
        catch (BridgeException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Bridge error on {verb}: {ex.Message}"); }
        if (result is null) return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Bridge returned no result for {verb}.");
        if ((bool?)result["ok"] == true) return null;
        return ToolResult<object>.Fail((string?)result["error"] ?? D365FoErrorCodes.WriteFailed,
            $"Bridge could not {verb} {(string?)args["kind"]} '{(string?)args["name"]}': {(string?)result["message"] ?? "unknown error"}");
    }

    private static ToolResult<object> WithBridge(string command, BridgeOptions? bridgeOptions, Func<BridgeClient, ToolResult<object>> run)
    {
        var options = bridgeOptions ?? DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(options))
            return BridgeUnavailable(command, switchedOff);
        using var client = new BridgeClient(options);
        return run(client);
    }
}
