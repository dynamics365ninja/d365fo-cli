using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// Chains of calls: <c>order.customer().group().nowhere()</c>. The declared return type of each
/// method says what the next one is called on, so a member that does not exist is found at any link.
/// </summary>
/// <remarks>
/// xppc rejects each case reported here (probes, xppc 7.0.8199.32): a method no type in the chain of
/// bases declares, a field the table does not have, and a method on a value of a primitive type, an
/// EDT or an enum. The walk stops without a finding where the index cannot answer: a kernel or .NET
/// type, a view or data entity, a member variable, a base class outside the index, a kernel method.
/// </remarks>
public static partial class ReferenceResolver
{
    /// <summary>Where a chain starts and what it starts on.</summary>
    /// <param name="Index">Offset of the first character.</param>
    /// <param name="End">Offset after the part the type belongs to.</param>
    /// <param name="Type">The type the first link is called on.</param>
    /// <param name="FirstLinkChecked">The caller already judged the first link (<c>buffer.member</c>).</param>
    private sealed record ChainStart(int Index, int End, string Type, bool FirstLinkChecked);

    private static IEnumerable<ReferenceViolation> CheckChains(
        string cleaned, IReferenceIndex index, LocalScope locals, string? self, IReadOnlySet<string> ownMembers,
        Func<string, IReadOnlyList<string>> kindsOf)
    {
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in ChainStarts(cleaned, index, locals, self, kindsOf))
        {
            foreach (var finding in WalkChain(cleaned, index, start, self, ownMembers, kindsOf))
                if (reported.Add($"{finding.Kind}|{finding.Identifier}")) yield return finding;
        }
    }

    private static IEnumerable<ChainStart> ChainStarts(
        string cleaned, IReferenceIndex index, LocalScope locals, string? self, Func<string, IReadOnlyList<string>> kindsOf)
    {
        foreach (Match m in Regex.Matches(cleaned, @"(?<![\w.:)\]#])([A-Za-z_]\w*)(?=\s*\.\s*[A-Za-z_])"))
        {
            var name = m.Groups[1].Value;
            if (name.Equals("this", StringComparison.OrdinalIgnoreCase))
            {
                if (self is not null) yield return new ChainStart(m.Index, m.Index + m.Length, self, false);
            }
            else if (!locals.Ambiguous.Contains(name) && locals.Bindings.TryGetValue(name, out var type))
            {
                yield return new ChainStart(m.Index, m.Index + m.Length, type, true);
            }
        }

        foreach (Match m in Regex.Matches(cleaned, @"(?<![\w.:#])([A-Za-z_]\w*)\s*::\s*([A-Za-z_]\w*)\s*(?=\()"))
        {
            var type = m.Groups[1].Value;
            if (locals.DeclaredNames.Contains(type) || OwnerKind(type, kindsOf) is null) continue;
            var close = CloseOf(cleaned, m.Index + m.Length);
            if (close > 0 && ReturnType(SafeFindMethod(index, type, m.Groups[2].Value)?.Signature, m.Groups[2].Value) is { } returns)
                yield return new ChainStart(m.Index, close + 1, returns, false);
        }
    }

    private static IEnumerable<ReferenceViolation> WalkChain(
        string cleaned, IReferenceIndex index, ChainStart start, string? self, IReadOnlySet<string> ownMembers,
        Func<string, IReadOnlyList<string>> kindsOf)
    {
        var type = start.Type;
        var at = start.End;
        for (var link = 0; ; link++)
        {
            var next = Regex.Match(cleaned[at..Math.Min(cleaned.Length, at + 400)], @"^\s*\.\s*([A-Za-z_]\w*)\s*(\()?");
            if (!next.Success) yield break;
            var member = next.Groups[1].Value;
            var isCall = next.Groups[2].Success;
            if (!isCall && NamesMap(cleaned, at + next.Length)) yield break;
            var line = LineOf(cleaned, at + next.Groups[1].Index);
            var known = link == 0 && start.FirstLinkChecked;

            if (OwnerKind(type, kindsOf) is not { } kind)
            {
                if (isCall && !known && IsValueType(type, kindsOf))
                {
                    yield return new ReferenceViolation("method-on-value", "error", line, $"{type}.{member}()",
                        $"\"{member}\" is called on a value of type {type}. The compiler accepts a method call only on a class or a table.");
                }
                yield break;
            }

            if (!isCall)
            {
                // A class field can be anything; a table field ends the chain.
                if (kind == DeclaringKind.Table && !known && !SafeFieldExists(index, type, member))
                {
                    yield return new ReferenceViolation("unknown-field", "error", line, $"{type}.{member}",
                        $"Field \"{member}\" not found on {type} (checked fields, system fields, table extensions). Use `d365fo get table {type}`.");
                }
                yield break;
            }

            var isSelf = self is not null && type.Equals(self, StringComparison.OrdinalIgnoreCase);
            if (SafeFindMethod(index, type, member) is not { } method)
            {
                if (known || (isSelf && ownMembers.Contains(member)) || IsKernelMember(kind, member)
                    || SafeLookupMember(index, type, member, kind) is not { State: MemberState.Missing, MayComeFromElsewhere: false }) yield break;
                yield return new ReferenceViolation("unknown-method", "error", line, $"{type}.{member}()",
                    $"{type} has no method \"{member}\" (checked the kernel methods, base types and extensions), so the compiler rejects the call. " +
                    (link == 0 ? "" : $"The part in front of it returns {type}. ") +
                    $"Use `d365fo get {(kind == DeclaringKind.Table ? "table" : "class")} {type}`.");
                yield break;
            }

            var close = CloseOf(cleaned, at + next.Length - 1);
            if (close < 0 || ReturnType(method.Signature, member) is not { } returns) yield break;
            type = returns;
            at = close + 1;
        }
    }

    /// <summary>What ends at <paramref name="at"/> is a map: <c>buffer.SomeMap::method()</c>, not a member.</summary>
    private static bool NamesMap(string code, int at)
        => Regex.IsMatch(code[at..Math.Min(code.Length, at + 40)], @"^\s*::");

    /// <summary>Class or table, when the index can say which methods the type has; else null.</summary>
    private static DeclaringKind? OwnerKind(string type, Func<string, IReadOnlyList<string>> kindsOf)
    {
        // A kernel class is in the index with part of its members, if at all.
        if (IsKernelType(type)) return null;
        var kinds = kindsOf(type);
        if (kinds.Contains("table", StringComparer.OrdinalIgnoreCase)) return DeclaringKind.Table;
        return kinds.Contains("class", StringComparer.OrdinalIgnoreCase) ? DeclaringKind.Class : null;
    }

    private static bool IsValueType(string type, Func<string, IReadOnlyList<string>> kindsOf)
    {
        if (PrimitiveTypes.Contains(type)) return true;
        if (KernelTypes.Contains(type)) return false;
        var kinds = kindsOf(type);
        return kinds.Count > 0 && kinds.All(k => k.Equals("edt", StringComparison.OrdinalIgnoreCase) || k.Equals("enum", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The simple name a signature gives as return type; null for none, a .NET type or an array.</summary>
    private static string? ReturnType(string? signature, string method)
    {
        if (signature is null) return null;
        var m = Regex.Match(CleanCode(signature).Cleaned,
            $@"(?<![\w.>\]])([A-Za-z_]\w*)\s+{Regex.Escape(method)}\s*\(", RegexOptions.IgnoreCase);
        return m.Success && !XppKeywords.Contains(m.Groups[1].Value) ? m.Groups[1].Value : null;
    }

    private static int CloseOf(string code, int open)
        => ExtractCallArgs(code, open) is { } args ? open + args.Length + 1 : -1;

    /// <summary>
    /// The type <c>this</c> is in a method of <paramref name="owner"/>: in an extension class, the
    /// type it extends. Null when that type's members are not in the index (a form).
    /// </summary>
    private static string? SelfType(string? owner, string maskedDeclaration)
    {
        var extension = Regex.Match(maskedDeclaration, @"\bExtensionOf\s*\(\s*(\w+)Str\s*\(\s*(\w+)", RegexOptions.IgnoreCase);
        if (!extension.Success) return owner;
        return extension.Groups[1].Value.ToLowerInvariant() is "class" or "table" ? extension.Groups[2].Value : null;
    }
}
