using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Journal;
using D365FO.Core.Validation;

namespace D365FO.Core.Bridge;

/// <summary>
/// The class-level edits next to method bodies: replace a declaration, remove a method, rename a
/// class. Same contract as the rest of the engine — read the live object through the bridge, edit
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
        if (!ObjectModifyEngine.IsCustomModel(model!, repo))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{kind} '{objectName}' belongs to model '{model}', which is not a configured custom model, so its methods cannot be removed.",
                "Add the model to D365FO_CUSTOM_MODELS if you own it.");
        }

        var (xml, doc, readFailure) = ReadLive(client, kind, objectName);
        if (readFailure is not null) return readFailure;
        var shapeRepair = RepairSourceCode(kind, doc!.Root!, objectName);

        var container = LocateMethodsContainer(doc!.Root);
        var method = container?.Elements()
            .Where(e => e.Name.LocalName == "Method")
            .FirstOrDefault(e => string.Equals(Local(e, "Name"), methodName, StringComparison.OrdinalIgnoreCase));
        if (method is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"Method '{methodName}' does not exist on {kind} '{objectName}'.");
        }

        var removedSource = Local(method, "Source");
        method.Remove();
        var newXml = doc.ToString(SaveOptions.DisableFormatting);
        ObjectModifyEngine.RecordJournalEntry(
            new ObjectModifyEngine.WriteTarget(kind, objectName, model!, IsExtension: false, Exists: true),
            xml!, $"modify remove-method {kind} {objectName} {methodName}", journalDbOverride);
        if (WriteBack(client, kind, objectName, model!, newXml) is { } writeFailure) return writeFailure;

        var warnings = new List<string>
        {
            $"Callers of {objectName}.{methodName} are not checked: search with `d365fo find refs {methodName}` before building.",
        };
        if (shapeRepair is not null) warnings.Add(shapeRepair);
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

    // ------------------------------------------------------------------ rename a class

    /// <summary>Rename a class in a custom model: create it under the new name, delete the old one.</summary>
    public static ToolResult<object> RenameClass(
        string oldName, string newName, string? model, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckRenameInput(oldName, newName) is { } inputFailure) return inputFailure;
        return WithBridge("modify rename", bridgeOptions, client => RenameClassCore(oldName, newName, model, repo, client));
    }

    internal static ToolResult<object>? CheckRenameInput(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The old and the new class name are required.");
        if (!Regex.IsMatch(newName, @"^[A-Za-z_]\w*$"))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{newName}' is not a valid X++ identifier.");
        // X++ names are case-insensitive: a case-only "rename" would create over the class and then delete it.
        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The new name is the old name (X++ names ignore case).");
        return null;
    }

    /// <summary>
    /// The class's own source is rewritten (declaration and every self-reference such as
    /// <c>Old::construct()</c> / <c>new Old()</c>); references from other objects are listed,
    /// not changed.
    /// </summary>
    internal static ToolResult<object> RenameClassCore(
        string oldName, string newName, string? model, MetadataRepository? repo,
        BridgeClient client, string? journalDbOverride = null)
    {
        if (CheckRenameInput(oldName, newName) is { } inputFailure) return inputFailure;
        model = ResolveModel("class", oldName, model, repo);
        if (string.IsNullOrWhiteSpace(model)) return ModelNotResolved("class", oldName);
        if (!ObjectModifyEngine.IsCustomModel(model!, repo))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Class '{oldName}' belongs to model '{model}', which is not a configured custom model, so it cannot be renamed.");
        }
        if (repo?.SymbolKinds(newName) is { Count: > 0 } taken)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"'{newName}' is already a {string.Join("/", taken)} in the index.");
        }

        var (xml, doc, readFailure) = ReadLive(client, "class", oldName);
        if (readFailure is not null) return readFailure;

        var root = doc!.Root!;
        var nameEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name");
        if (nameEl is null) return ToolResult<object>.Fail("READ_FAILED", $"Class '{oldName}' has no <Name>.");
        nameEl.Value = newName;

        var word = new Regex($@"(?<![\w.]){Regex.Escape(oldName)}\b");
        var selfReferences = 0;
        foreach (var source in root.Descendants().Where(e => e.Name.LocalName is "Declaration" or "Source"))
        {
            var text = source.Value;
            selfReferences += word.Matches(XppLexer.Mask(text)).Count;
            source.ReplaceAll(new XCData(ReplaceOutsideStrings(text, word, newName)));
        }

        // The index can be behind the model (a class written a moment ago), so ask the provider too.
        if (ReadLive(client, "class", newName).Failure is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, $"A class '{newName}' already exists.");

        // Create first: a failed create leaves the old class untouched. Each step is journaled only
        // once it has happened — undoing a "create" that failed would delete whatever holds the name.
        if (Send(client, "createObject", new JsonObject
            {
                ["kind"] = "class", ["name"] = newName, ["model"] = model, ["xml"] = doc.ToString(SaveOptions.DisableFormatting),
            }) is { } createFailure)
        {
            return createFailure;
        }
        RecordRenameJournal(newName, model!, null, JournalOperation.Create, $"modify rename class {oldName} {newName}", journalDbOverride);

        if (Send(client, "deleteObject", new JsonObject { ["kind"] = "class", ["name"] = oldName, ["model"] = model }) is { } deleteFailure)
        {
            return ToolResult<object>.Fail(deleteFailure.Error!.Code,
                $"'{newName}' was created but '{oldName}' could not be deleted: {deleteFailure.Error.Message}",
                "Delete the old class with `d365fo delete --kind class --name " + oldName + " --install-to " + model + "`, or `d365fo undo` to drop the new one.");
        }
        RecordRenameJournal(oldName, model!, xml, JournalOperation.Delete, $"modify rename class {oldName} {newName}", journalDbOverride);

        IReadOnlyList<MetadataRepository.StructuralReference> references = Array.Empty<MetadataRepository.StructuralReference>();
        try { references = repo?.FindStructuralReferences(oldName) ?? references; }
        catch { /* listing only */ }

        var warnings = new List<string>
        {
            $"Other objects that use '{oldName}' are not changed. Code references: `d365fo find refs {oldName}`." +
            (references.Count > 0 ? $" Metadata references: {references.Count} (listed in data.references)." : string.Empty),
            "Two journal entries were written (create + delete): `d365fo undo --steps 2` reverts the rename.",
        };
        return ToolResult<object>.Success(new
        {
            kind = "class",
            oldName,
            newName,
            model,
            source = "bridge",
            selfReferencesRewritten = selfReferences,
            references = references.Select(r => new { r.Kind, r.Name, r.Model, r.Via }).ToList(),
        }, warnings);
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
        string name, string model, string? preImage, JournalOperation operation, string command, string? journalDbOverride)
    {
        try
        {
            ModificationJournal.ForIndex(journalDbOverride).Append(new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: command,
                TargetType: JournalTargetType.AotObject,
                Kind: "class",
                ObjectName: name,
                SecondaryKey: null,
                Model: model,
                Operation: operation,
                WritePath: JournalWritePath.Bridge,
                TargetPath: null,
                PreImage: preImage,
                IsTombstone: operation == JournalOperation.Create,
                RnrProjDelta: null));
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
