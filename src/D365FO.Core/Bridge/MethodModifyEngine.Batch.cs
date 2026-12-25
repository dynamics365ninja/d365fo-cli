using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Validation;

namespace D365FO.Core.Bridge;

/// <summary>
/// The method steps of <c>modify batch</c>: the same checks and edits as the single commands, on the
/// document the batch holds in memory, so a class with twenty new methods is one read and one write.
/// </summary>
public static partial class MethodModifyEngine
{
    /// <summary>The batch operations that work on methods rather than on metadata elements.</summary>
    internal static readonly IReadOnlySet<ObjectModifyEngine.Operation> BatchOperations =
        new HashSet<ObjectModifyEngine.Operation>
        {
            ObjectModifyEngine.Operation.AddMethod,
            ObjectModifyEngine.Operation.SetMethod,
            ObjectModifyEngine.Operation.RemoveMethod,
        };

    /// <summary>The checks of a method step that need no object: kind, name, and a source that declares this method.</summary>
    internal static ToolResult<object>? CheckStep(ObjectModifyEngine.ModifyRequest step, string kind)
    {
        switch (step.Operation)
        {
            case ObjectModifyEngine.Operation.AddMethod:
                return !string.IsNullOrWhiteSpace(step.Body)
                    ? ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"add-method '{step.Member}' takes the whole method in \"source\" (or \"sourceFile\"), not a \"body\".",
                        "The source is the signature, the braces and the body.")
                    : CheckAddInput(AddRequestOf(step, kind));
            case ObjectModifyEngine.Operation.SetMethod:
                return SupportedKinds.ContainsKey(kind)
                    ? CheckInput(ChangeRequestOf(step, kind))
                    : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                        $"Unsupported object kind '{kind}' for a method. Supported: {string.Join(", ", SupportedKinds.Keys)}.");
            default:
                return CheckRemoveInput(kind, step.ObjectName, step.Member);
        }
    }

    /// <summary>Apply one method step to the batch's document. Writes nothing.</summary>
    /// <param name="doc">The object, as the earlier steps left it.</param>
    /// <param name="step">The step, already through <see cref="CheckStep"/>.</param>
    /// <param name="kind">Canonical object kind.</param>
    /// <param name="model">Model that owns the object.</param>
    /// <param name="repo">Index; null skips the reference check.</param>
    /// <param name="references">The index plus the methods the whole batch adds.</param>
    /// <param name="pendingMethods">Methods the batch adds to this object, in any step.</param>
    /// <param name="warnings">Receives the findings, each with the method it is about.</param>
    internal static (object? Applied, ToolResult<object>? Failure) ApplyStep(
        XDocument doc, ObjectModifyEngine.ModifyRequest step, string kind, string model, MetadataRepository? repo,
        IReferenceIndex? references, IReadOnlyCollection<string> pendingMethods, List<string> warnings)
    {
        var found = new List<string>();
        (object? Applied, ToolResult<object>? Failure) result;
        switch (step.Operation)
        {
            case ObjectModifyEngine.Operation.AddMethod:
            {
                var request = AddRequestOf(step, kind);
                if (RefuseAddInPlace(kind, request, model, repo) is { } refusal) return (null, refusal);
                var (added, failure) = AppendToDocument(doc, request, kind, model, repo, references, pendingMethods, found);
                result = (added is null ? null : new { method = step.Member, mode = "add", isStatic = AotMethodSourceRules.DeclaresStatic(added.Source) }, failure);
                break;
            }
            case ObjectModifyEngine.Operation.SetMethod:
            {
                if (RefuseChangeInPlace(kind, step.ObjectName, step.Member, model, repo) is { } refusal) return (null, refusal);
                var request = ChangeRequestOf(step, kind);
                var (replaced, failure) = ReplaceInDocument(doc, request, repo, references, pendingMethods, found);
                result = (replaced is null ? null : new { method = step.Member, mode = request.NewBody is null ? "source" : "body" }, failure);
                break;
            }
            default:
            {
                if (RefuseRemoveInPlace(kind, step.ObjectName, model, repo) is { } refusal) return (null, refusal);
                var (_, failure) = RemoveFromDocument(doc, kind, step.ObjectName, step.Member, found);
                result = (failure is null ? new { method = step.Member, mode = "remove" } : null, failure);
                break;
            }
        }
        warnings.AddRange(found.Select(w => $"{step.ObjectName}.{step.Member}: {w}"));
        return result;
    }

    private static AddRequest AddRequestOf(ObjectModifyEngine.ModifyRequest step, string kind)
        => new(kind, step.ObjectName, step.Member, step.Source ?? string.Empty, step.Model, step.GroundingToken);

    private static ModifyRequest ChangeRequestOf(ObjectModifyEngine.ModifyRequest step, string kind)
        => new(SupportedKinds.GetValueOrDefault(kind, kind), step.ObjectName, step.Member, step.Body, step.Model, step.GroundingToken, step.Source);
}
