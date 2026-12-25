using D365FO.Core.Bridge;
using D365FO.Core.ObjectTypes;
using System.Xml.Linq;
using D365FO.Core.Scaffolding;

namespace D365FO.Core.Journal;

/// <summary>
/// Removes an AOT object — through the live metadata provider when a model is named, or from
/// disk when a path is — and journals the removal so <c>undo</c> can put it back.
/// </summary>
/// <remarks>
/// The pre-image is captured before the delete, and a delete that cannot capture one is refused.
/// A deletion nothing can undo is not a deletion an agent should be able to make by accident,
/// and the bridge is the only thing that can render the object as the provider sees it.
/// </remarks>
public static class AotObjectDeleter
{
    /// <summary>
    /// Delete one object. A data entity takes its own staging table along (see
    /// <see cref="OwnStagingTable"/>) unless <paramref name="keepStaging"/> is set: left behind,
    /// the table's DataEntity relation points at a missing table and fails the build.
    /// </summary>
    /// <param name="kind">Kind id, Ax* root or AOT folder (<c>data-entity</c> too).</param>
    /// <param name="name">Object name.</param>
    /// <param name="installTo">Model to delete from through the bridge; exclusive with <paramref name="path"/>.</param>
    /// <param name="path">XML file to delete; exclusive with <paramref name="installTo"/>.</param>
    /// <param name="model">Model for the journal entry of a <paramref name="path"/> delete.</param>
    /// <param name="keepStaging">Keep a deleted data entity's staging table.</param>
    public static ToolResult<object> Delete(string? kind, string? name, string? installTo, string? path, string? model, bool keepStaging = false)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "kind is required.");
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "name is required.");

        var hasInstall = !string.IsNullOrWhiteSpace(installTo);
        var hasPath = !string.IsNullOrWhiteSpace(path);
        if (hasInstall == hasPath)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Exactly one of installTo (delete through the metadata provider) or path (delete the file) is required.");

        if (hasInstall)
        {
            // The bridge knows a kind only by its registry id (dataentityview, not data-entity).
            var type = ObjectTypeRegistry.Find(kind!);
            if (type?.ProviderCollection is null)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{kind}' is not a kind the metadata bridge can delete.",
                    "Kinds: " + string.Join(", ", ObjectTypeRegistry.All.Where(t => t.ProviderCollection is not null).Select(t => t.Kind)) +
                    " (also data-entity, AxDataEntityView, ...).");
            }
            var axKind = type.Kind;

            // Capture the exact pre-image BEFORE deleting so `undo` can recreate it.
            var preImage = BridgeGate.TryReadObjectXml(axKind, name!);
            if (preImage is null)
                return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                    $"Could not read {axKind} '{name}' via the bridge before deleting — refusing to delete without a pre-image to undo with.",
                    "Ensure D365FO_BRIDGE_ENABLED=1 and the object exists in the given model.");

            var (ok, err) = BridgeGate.TryDeleteObject(axKind, name!, installTo!);
            if (!ok)
                return ToolResult<object>.Fail(D365FoErrorCodes.DeleteFailed,
                    $"Could not delete {axKind} '{name}' in model '{installTo}' via the metadata bridge: {err}");

            RecordBridgeDelete(axKind, name!, installTo!, preImage);
            var bridgeWarnings = new List<string> { $"Index not auto-refreshed — run `d365fo index refresh --model {installTo}`." };
            string? stagingDeleted = null;
            if (axKind == "dataentityview" && !keepStaging)
            {
                string? stagingXml = null;
                var staging = OwnStagingTable(preImage, name!, t => stagingXml = BridgeGate.TryReadObjectXml("table", t));
                if (staging is not null)
                {
                    var (stagingOk, stagingErr) = BridgeGate.TryDeleteObject("table", staging, installTo!);
                    if (stagingOk)
                    {
                        RecordBridgeDelete("table", staging, installTo!, stagingXml!);
                        stagingDeleted = staging;
                    }
                    bridgeWarnings.Add(StagingWarning(staging, stagingOk, stagingErr, $"--install-to {installTo}"));
                }
            }
            if (axKind == "dataentityview")
                bridgeWarnings.AddRange(PrivilegeWarnings(name!, p => BridgeGate.TryReadObjectXml("securityprivilege", p), $"--install-to {installTo}"));
            return ToolResult<object>.Success(new
            {
                kind = axKind,
                name,
                model = installTo,
                source = "bridge",
                stagingTable = stagingDeleted,
            }, bridgeWarnings);
        }

        try
        {
            // The staging table sits in the same model folder: <model>/AxTable/<staging>.xml.
            string? stagingPath = null;
            if (!keepStaging && ObjectTypeRegistry.Find(kind!)?.Kind == "dataentityview" && File.Exists(path))
            {
                var tables = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path!)))!, "AxTable");
                var staging = OwnStagingTable(File.ReadAllText(path!), name!, t =>
                    File.Exists(Path.Combine(tables, t + ".xml")) ? File.ReadAllText(Path.Combine(tables, t + ".xml")) : null);
                if (staging is not null) stagingPath = Path.Combine(tables, staging + ".xml");
            }

            var isEntity = ObjectTypeRegistry.Find(kind!)?.Kind == "dataentityview";
            var privilegeDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path!)))!, "AxSecurityPrivilege");
            var res = ScaffoldFileWriter.Delete(path!, model);
            var fileWarnings = new List<string> { "Index not auto-refreshed — run `d365fo index refresh`." };
            if (isEntity)
                fileWarnings.AddRange(PrivilegeWarnings(name!, p =>
                    File.Exists(Path.Combine(privilegeDir, p + ".xml")) ? File.ReadAllText(Path.Combine(privilegeDir, p + ".xml")) : null,
                    $"--path {Path.Combine(privilegeDir, "<NAME>.xml")}"));
            string? stagingDeleted = null;
            if (stagingPath is not null)
            {
                var staging = Path.GetFileNameWithoutExtension(stagingPath);
                string? error = null;
                try { ScaffoldFileWriter.Delete(stagingPath, model); stagingDeleted = staging; }
                catch (Exception ex) { error = ex.Message; }
                fileWarnings.Add(StagingWarning(staging, error is null, error, $"--path {stagingPath}"));
            }
            return ToolResult<object>.Success(new
            {
                kind,
                name,
                path = res.Path,
                source = "scaffold",
                stagingTable = stagingDeleted,
                // An AxSkill's SKILL.md folder, removed with the element and restored by undo.
                companionFolder = res.CompanionDirectory,
            }, fileWarnings);
        }
        catch (FileNotFoundException)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.SourceUnreadable, $"File not found: {path}");
        }
        catch (Exception ex)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.DeleteFailed, ex.Message);
        }
    }

    /// <summary>
    /// The staging table a data entity was generated with: the table its
    /// <c>DataManagementStagingTable</c> names, when that table points back at the entity (the
    /// DataEntity relation). A table that does not point back is not the entity's own and is kept.
    /// </summary>
    /// <param name="entityXml">The entity's XML.</param>
    /// <param name="entityName">The entity's name.</param>
    /// <param name="readTable">Reads a table's XML by name; null when it does not exist.</param>
    internal static string? OwnStagingTable(string entityXml, string entityName, Func<string, string?> readTable)
    {
        try
        {
            var staging = XDocument.Parse(entityXml).Root?.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "DataManagementStagingTable")?.Value.Trim();
            if (string.IsNullOrEmpty(staging) || readTable(staging) is not { } tableXml) return null;
            var pointsBack = XDocument.Parse(tableXml).Descendants()
                .Any(e => e.Name.LocalName == "RelatedTable" && string.Equals(e.Value.Trim(), entityName, StringComparison.OrdinalIgnoreCase));
            return pointsBack ? staging : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// A warning for each of the entity's own privileges (<c>&lt;Entity&gt;View</c>,
    /// <c>&lt;Entity&gt;Maintain</c>, as <c>generate entity</c> writes them) that still grants it:
    /// they name a missing entity now, and the build fails until they are deleted.
    /// </summary>
    // shortcut: only the two conventional names are checked, not every privilege granting the entity; a where-used lookup would find the rest.
    private static IEnumerable<string> PrivilegeWarnings(string entityName, Func<string, string?> readPrivilege, string location)
    {
        foreach (var privilege in new[] { entityName + "View", entityName + "Maintain" })
        {
            bool grants;
            try
            {
                grants = readPrivilege(privilege) is { } xml && XDocument.Parse(xml).Descendants()
                    .Any(e => e.Name.LocalName == "AxSecurityDataEntityPermission" && e.Elements()
                        .Any(n => n.Name.LocalName == "Name" && string.Equals(n.Value.Trim(), entityName, StringComparison.OrdinalIgnoreCase)));
            }
            catch (System.Xml.XmlException)
            {
                grants = false;
            }
            if (grants)
                yield return $"Privilege '{privilege}' still grants the deleted entity, and the build fails until it is gone: " +
                             $"`d365fo delete --kind securityprivilege --name {privilege} {location.Replace("<NAME>", privilege)}`.";
        }
    }

    private static string StagingWarning(string staging, bool deleted, string? error, string location) => deleted
        ? $"Also deleted the entity's staging table '{staging}' (its DataEntity relation pointed at the entity); " +
          "`undo --steps 2` restores both, `--keep-staging` keeps it next time."
        : $"The entity's staging table '{staging}' was not deleted ({error}); its DataEntity relation now points at a missing " +
          $"table and fails the build. Delete it: `d365fo delete --kind table --name {staging} {location}`.";

    /// <summary>
    /// Best-effort journal append for a bridge-mediated delete. Carries the pre-image, so undo
    /// recreates the object through the provider rather than leaving a hole.
    /// </summary>
    private static void RecordBridgeDelete(string axKind, string name, string model, string preImage)
    {
        try
        {
            ModificationJournal.ForIndex().Append(new JournalEntry(
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Command: "delete --install-to",
                TargetType: JournalTargetType.AotObject,
                Kind: axKind,
                ObjectName: name,
                SecondaryKey: null,
                Model: model,
                Operation: JournalOperation.Delete,
                WritePath: JournalWritePath.Bridge,
                TargetPath: null,
                PreImage: preImage,
                IsTombstone: false,
                RnrProjDelta: null));
        }
        catch { /* best-effort */ }
    }
}
