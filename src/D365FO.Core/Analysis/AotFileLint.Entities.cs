using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using D365FO.Core.Validation;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: an <c>AxDataEntityView</c> without a declaration (ENT001).</summary>
    public const string EntityNoDeclaration = "entity-no-declaration";

    /// <summary>Lint category: an entity whose <c>ViewMetadata</c> has no <c>classDeclaration</c> (ENT003).</summary>
    public const string EntityNoQueryDeclaration = "entity-no-query-declaration";

    /// <summary>Lint category: a written data source joined by a run-time relation (ENT002).</summary>
    public const string EntityRelationNotWritten = "entity-relation-not-written";

    /// <summary>Lint category: a DMF staging table with no index led by DefinitionGroup, ExecutionId.</summary>
    public const string StagingIndexShape = "staging-index-shape";

    /// <summary>
    /// Lint category: an entity OData action that no privilege granting the entity grants
    /// <c>Invoke</c> on. The entity grant alone does not cover an action: the call fails at run
    /// time with a permission error, and the build says nothing.
    /// </summary>
    public const string EntityActionNotGranted = "entity-action-not-granted";

    /// <summary>What one pass over the data entity files found, per category.</summary>
    /// <param name="Hits">Findings keyed by the category names above.</param>
    /// <param name="StagingNotChecked">
    /// Staging tables named by an entity that the index does not have, as <c>Entity → Staging</c>.
    /// <c>staging-index-shape</c> could not judge them.
    /// </param>
    public sealed record EntityLintResult(
        IReadOnlyDictionary<string, IReadOnlyList<LintHit>> Hits,
        IReadOnlyList<string> StagingNotChecked);

    /// <summary>
    /// Read every <c>AxDataEntityView</c> file of the models once and run the three entity
    /// categories over it. <paramref name="indexFieldLists"/> answers the index field lists of
    /// the staging tables (see <see cref="MetadataRepository.GetIndexFieldLists"/>).
    /// </summary>
    /// <remarks>
    /// <c>staging-index-shape</c> asks only that some index of the staging table starts with
    /// <c>DefinitionGroup, ExecutionId</c>. Without one, DMF cannot keep the rows of one execution
    /// apart (an index on <c>ExecutionId</c> alone lets one row per execution in, and the rest fail
    /// with "The record already exists"). It does not ask that the index also carries the entity
    /// key: 146 shipped staging tables leave a key field out (often <c>DataAreaId</c> or a RecId),
    /// so that check would be noise. Over the staging tables of the 4,705 shipped DMF entities the
    /// index knows it finds one, <c>ElectronicTaxDeclarationServerStaging</c>, whose only index is
    /// on <c>InternetAddress</c>.
    /// </remarks>
    public static EntityLintResult DataEntities(
        IEnumerable<(string Model, string ModelDir)> models,
        Func<IEnumerable<string>, IReadOnlyDictionary<string, IReadOnlyList<string[]>>> indexFieldLists)
    {
        var noDeclaration = new List<LintHit>();
        var noQueryDeclaration = new List<LintHit>();
        var notWritten = new List<LintHit>();
        var staged = new List<(string Entity, string Model, string Staging)>();
        var actions = new List<(string Entity, string Model, IReadOnlyList<EntityMethodGrants.ODataAction> Actions)>();
        var privileges = new List<XElement>();

        foreach (var (model, dir) in models)
        {
            var privilegeFolder = Path.Combine(dir, "AxSecurityPrivilege");
            if (Directory.Exists(privilegeFolder))
            {
                foreach (var file in Directory.EnumerateFiles(privilegeFolder, "*.xml"))
                {
                    try
                    {
                        var privilege = XElement.Load(file);
                        if (privilege.Name.LocalName == "AxSecurityPrivilege") privileges.Add(privilege);
                    }
                    catch { }
                }
            }

            var folder = Path.Combine(dir, "AxDataEntityView");
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
            {
                XElement root;
                try { root = XElement.Load(file); }
                catch { continue; }
                if (root.Name.LocalName != "AxDataEntityView") continue;
                var entity = Value(root, "Name") ?? Path.GetFileNameWithoutExtension(file);

                if (!EntityShapeRules.HasDeclaration(root))
                    noDeclaration.Add(new LintHit(entity, model, EntityShapeRules.MissingDeclarationFix(entity)));

                if (!EntityShapeRules.HasQueryDeclaration(root))
                    noQueryDeclaration.Add(new LintHit(entity, model, EntityShapeRules.MissingQueryDeclarationFix(entity)));

                foreach (var dataSource in EntityShapeRules.WrittenDynamicRelationDataSources(root))
                    notWritten.Add(new LintHit(entity, model, EntityShapeRules.DynamicRelationFix(Value(dataSource, "Name") ?? "?")));

                var entityActions = EntityMethodGrants.Find(root);
                if (entityActions.Count > 0) actions.Add((entity, model, entityActions));

                var staging = Value(root, "DataManagementStagingTable");
                if (staging is not null
                    && string.Equals(Value(root, "DataManagementEnabled"), "Yes", StringComparison.OrdinalIgnoreCase))
                    staged.Add((entity, model, staging));
            }
        }

        var stagingHits = new List<LintHit>();
        var notChecked = new List<string>();
        var lists = staged.Count == 0
            ? new Dictionary<string, IReadOnlyList<string[]>>()
            : indexFieldLists(staged.Select(s => s.Staging));
        foreach (var (entity, model, staging) in staged)
        {
            if (!lists.TryGetValue(staging, out var indexes))
            {
                notChecked.Add($"{entity} → {staging}");
                continue;
            }
            if (indexes.Any(LedByExecution)) continue;
            stagingHits.Add(new LintHit(entity, model,
                $"Staging table '{staging}' has no index that starts with DefinitionGroup, ExecutionId. DMF cannot keep the rows "
                + "of one execution apart, and imports fail with \"The record already exists\". Give it "
                + "StagingIdx (AlternateKey=Yes) = DefinitionGroup, ExecutionId, then the entity key fields, and sync the database."));
        }

        return new EntityLintResult(
            new Dictionary<string, IReadOnlyList<LintHit>>
            {
                [EntityNoDeclaration] = noDeclaration,
                [EntityNoQueryDeclaration] = noQueryDeclaration,
                [EntityRelationNotWritten] = notWritten,
                [StagingIndexShape] = stagingHits,
                [EntityActionNotGranted] = ActionsNotGranted(actions, privileges),
            },
            notChecked);
    }

    /// <summary>
    /// One finding per OData action that the privileges granting its entity do not grant Invoke on.
    /// </summary>
    /// <remarks>
    /// Only privileges read in the same run are judged, and an entity that none of them grants is
    /// not reported: its privileges are somewhere this run did not read, or it has none, which the
    /// build already refuses for a public entity. An action that one privilege grants is enough —
    /// a view privilege that leaves an action out is a choice, and a privilege per action is common.
    /// </remarks>
    internal static IReadOnlyList<LintHit> ActionsNotGranted(
        IEnumerable<(string Entity, string Model, IReadOnlyList<EntityMethodGrants.ODataAction> Actions)> actions,
        IReadOnlyList<XElement> privileges)
    {
        var hits = new List<LintHit>();
        foreach (var (entity, model, entityActions) in actions)
        {
            var granting = privileges
                .Select(p => (Name: Value(p, "Name") ?? "?", Granted: EntityMethodGrants.InvokeGranted(p, entity)))
                .Where(p => p.Granted is not null)
                .ToList();
            if (granting.Count == 0) continue;

            foreach (var action in entityActions)
            {
                if (granting.Any(p => p.Granted!.Contains(action.Method))) continue;
                var names = string.Join(", ", granting.Select(p => p.Name));
                hits.Add(new LintHit($"{entity}::{action.Method}", model,
                    $"OData action '{action.Method}'" + (action.ActionName is { } a && !string.Equals(a, action.Method, StringComparison.OrdinalIgnoreCase) ? $" (action name '{a}')" : "")
                    + $" has no Invoke grant in a privilege that grants '{entity}' ({names}). The entity grant does not cover "
                    + "an action, so a caller gets a permission error. Grant it with "
                    + $"`d365fo modify add-entity-method-grant {granting[^1].Name} {entity} {action.Method}`."));
            }
        }
        return hits;
    }

    /// <summary>True when the index field list starts with DefinitionGroup, ExecutionId.</summary>
    public static bool LedByExecution(string[] fields)
        => fields.Length >= 2
           && string.Equals(fields[0], "DefinitionGroup", StringComparison.OrdinalIgnoreCase)
           && string.Equals(fields[1], "ExecutionId", StringComparison.OrdinalIgnoreCase);

    private static string? Value(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim() is { Length: > 0 } v ? v : null;
}
