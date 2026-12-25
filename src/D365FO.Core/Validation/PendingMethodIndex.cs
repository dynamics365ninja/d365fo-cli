namespace D365FO.Core.Validation;

/// <summary>
/// An index plus the methods a batch is about to write, so the steps of one batch can call each
/// other, in any order and across objects, before any of them is on disk.
/// </summary>
/// <remarks>A pending method takes the place of an indexed one with the same owner and name: the
/// batch replaces that source, so its new signature is the one a caller must match.</remarks>
public sealed class PendingMethodIndex(
    IReferenceIndex inner, IEnumerable<(string Owner, string Method, string Source)> pending) : IReferenceIndex
{
    private readonly Dictionary<string, Dictionary<string, string>> _pending = pending
        .GroupBy(p => p.Owner, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            g => g.Key,
            g => g.GroupBy(p => p.Method, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(m => m.Key, m => m.Last().Source, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    private string? SourceOf(string owner, string method)
        => _pending.TryGetValue(owner, out var methods) && methods.TryGetValue(method, out var source) ? source : null;

    private bool Names(string method) => _pending.Values.Any(m => m.ContainsKey(method));

    /// <inheritdoc/>
    public MethodLookup? FindMethod(string ownerName, string methodName)
    {
        if (!Names(methodName)) return inner.FindMethod(ownerName, methodName);
        if (SourceOf(ownerName, methodName) is { } own) return new MethodLookup(HeaderOf(own, methodName));

        // The new method can be on a base of the named type.
        foreach (var kind in Enum.GetValues<DeclaringKind>())
        {
            if (LookupMember(ownerName, methodName, kind) is { State: MemberState.Found, Owner: { } declaring }
                && SourceOf(declaring, methodName) is { } inherited)
                return new MethodLookup(HeaderOf(inherited, methodName));
        }
        return inner.FindMethod(ownerName, methodName);
    }

    /// <inheritdoc/>
    public MemberResolution LookupMember(string ownerName, string memberName, DeclaringKind kind, string? ignoreExtensionClass = null)
    {
        var found = inner.LookupMember(ownerName, memberName, kind, ignoreExtensionClass);
        if (!Names(memberName)) return found;
        for (var i = 0; i < found.Chain.Count; i++)
        {
            if (SourceOf(found.Chain[i], memberName) is { } source)
                return new MemberResolution(MemberState.Found, found.Chain[i], source, found.Chain.Take(i + 1).ToList());
        }
        return found;
    }

    /// <summary>The declaration without its body, which is what a signature in the index looks like.</summary>
    private static string? HeaderOf(string source, string method)
        => Analysis.MethodShape.FromSource(method, source)?.Signature;

    /// <inheritdoc/>
    public IReadOnlyList<string> SymbolKinds(string name) => inner.SymbolKinds(name);

    /// <inheritdoc/>
    public bool MenuItemExists(string name) => inner.MenuItemExists(name);

    /// <inheritdoc/>
    public bool? DeclaresStaticField(string ownerName, string fieldName, DeclaringKind kind)
        => inner.DeclaresStaticField(ownerName, fieldName, kind);

    /// <inheritdoc/>
    public bool FieldExists(string tableName, string fieldName) => inner.FieldExists(tableName, fieldName);

    /// <inheritdoc/>
    public bool LabelExists(string key, string? labelFile) => inner.LabelExists(key, labelFile);

    /// <inheritdoc/>
    public bool LabelFileExists(string fileId) => inner.LabelFileExists(fileId);

    /// <inheritdoc/>
    public IReadOnlyList<string>? EnumMemberNames(string enumName) => inner.EnumMemberNames(enumName);

    /// <inheritdoc/>
    public IDisposable? BeginEnumMemberScope() => inner.BeginEnumMemberScope();

    /// <inheritdoc/>
    public bool EnumMembersAreClrNames(string enumName) => inner.EnumMembersAreClrNames(enumName);

    /// <inheritdoc/>
    public string? StandardModelOf(string typeName) => inner.StandardModelOf(typeName);
}
