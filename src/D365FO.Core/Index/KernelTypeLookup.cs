using D365FO.Core.Knowledge;
using D365FO.Core.Validation;

namespace D365FO.Core.Index;

/// <summary>
/// The answer <c>get</c> gives for a kernel type: a name the X++ runtime defines with no AOT
/// element (<c>RecId</c>, <c>CreatedDateTime</c>, <c>NoYes</c>, <c>Common</c>, <c>xSession</c>).
/// </summary>
/// <remarks>
/// The index is built from AOT XML, so it has no row for these, and <c>get edt RecId</c> used to
/// say EDT_NOT_FOUND: the same answer as for a name that does not exist. A caller that checks
/// names (d365fo-er-cli checks the AOT names in ER data sources) could not tell the two apart.
/// The lists are the ones <c>validate</c> already trusts (<see cref="KernelEdts"/>,
/// <see cref="ReferenceResolver.IsKernelClass"/>, <see cref="ReferenceResolver.IsKernelEnum"/>,
/// <see cref="KernelTableCatalog"/>), so <c>get</c> and <c>validate</c> agree on what is kernel.
/// </remarks>
public static class KernelTypeLookup
{
    /// <summary>The text every kernel answer carries.</summary>
    public const string Note = "Defined by the X++ runtime: there is no AOT element, so the index has no metadata for it. The name is valid.";

    /// <summary>
    /// The kernel answer for <paramref name="name"/> as <paramref name="kind"/>, or null when it is
    /// not a kernel type of that kind. Kinds are normalized (<see cref="ObjectLookup.NormalizeKind"/>).
    /// </summary>
    public static KernelTypeInfo? Find(string kind, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        return ObjectLookup.NormalizeKind(kind) switch
        {
            "edt" when KernelEdts.Contains(trimmed) =>
                new KernelTypeInfo(Canonical(KernelEdts.Names, trimmed), "edt", true, KernelEdts.BaseType(trimmed), Note),
            "enum" when ReferenceResolver.IsKernelEnum(trimmed) =>
                new KernelTypeInfo(trimmed, "enum", true, "Enum", Note),
            "class" when ReferenceResolver.IsKernelClass(trimmed) && !IsTableBase(trimmed) =>
                new KernelTypeInfo(trimmed, "class", true, null, Note),
            "table" when KernelTableCatalog.IsKernelTable(trimmed) || IsTableBase(trimmed) =>
                new KernelTypeInfo(trimmed, "table", true, null, Note),
            _ => null,
        };
    }

    /// <summary>The kernel answer as a successful result, or null when the name is not a kernel type of that kind.</summary>
    public static ToolResult<object>? Result(string kind, string name)
        => Find(kind, name) is { } info ? ToolResult<object>.Success(info) : null;

    // Common and xRecord are the base of every table buffer: a table type, not a class.
    private static bool IsTableBase(string name)
        => name.Equals("Common", StringComparison.OrdinalIgnoreCase) || name.Equals("xRecord", StringComparison.OrdinalIgnoreCase);

    private static string Canonical(IEnumerable<string> names, string name)
        => names.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
}

/// <summary>A kernel type: its name, kind, the <c>kernel</c> flag, its base type where known, and why there is no more.</summary>
public sealed record KernelTypeInfo(string Name, string Kind, bool Kernel, string? BaseType, string Note);
