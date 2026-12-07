using System.Xml;
using System.Xml.Linq;
using D365FO.Core.Metadata;

namespace D365FO.Core.Validation;

/// <summary>
/// XML007 — a member the AOT type does not declare, which the reader silently discards —
/// XML008, an enum value the AOT does not define, which stops the read outright, and XML015,
/// a member written after one the reader reads later, which the reader also discards.
/// </summary>
/// <remarks>
/// <para>
/// The AOT's on-disk format is a DataContract, and <c>DataContractSerializer</c> ignores
/// elements the type does not know: the file parses, every other validator passes, and the
/// value is simply gone. That is how <c>&lt;Image&gt;</c> on a menu item and
/// <c>&lt;Datasets&gt;</c> on a report (it is <c>DataSets</c>) went unnoticed. This is the
/// offline half of what <c>d365fo validate metadata</c> proves against the live provider —
/// same catalog, no VM needed.
/// </para>
/// <para>
/// The rule only speaks about types the catalog knows
/// (<see cref="MetadataContracts"/>, generated from <c>Microsoft.Dynamics.AX.Metadata.dll</c>),
/// so an unrecognised root or a hand-rolled fragment is left alone rather than guessed at.
/// </para>
/// <para>
/// <b>Order, and why the order rule is narrow (XML015).</b> The reader is forward-only: it
/// keeps an element only when the contract declares it after every member it has already
/// kept. A member written too late is skipped like an unknown one, and the file still parses.
/// That holds for shipped Microsoft files too. Run through the provider, a few of them lose
/// values this way. A rule that flags every late member would therefore flag Microsoft's own
/// files, so XML015 names only members that are proven dropped and that no shipped file writes
/// late: today <c>OperationalDomain</c> on <c>AxTable</c>. Widening it is a change to
/// <see cref="LateMembersReported"/>, with <c>oracle sweep</c> as the gate.
/// </para>
/// </remarks>
public static class ContractShapeRules
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>A member the type does not declare — silently dropped on read.</summary>
    public const string RuleUnknownMember = "XML007";

    /// <summary>A value outside its enum — the whole document fails to deserialize.</summary>
    public const string RuleInvalidEnumValue = "XML008";

    /// <summary>A member written after one the reader reads later — silently dropped on read.</summary>
    public const string RuleMemberReadTooLate = "XML015";

    /// <summary>
    /// The root types and members XML015 reports. Each one is proven dropped by the metadata
    /// provider when written late, and none is written late in any file Microsoft ships.
    /// </summary>
    /// <remarks>
    /// Other <c>AxTable</c> members are dropped the same way (<c>Label</c>,
    /// <c>SaveDataPerCompany</c>, <c>TitleField1</c> and <c>SubscriberAccessLevel</c> were all
    /// checked), but shipped tables already write them late, so reporting them would flag
    /// Microsoft's files. They are left out until that is settled.
    /// </remarks>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> LateMembersReported =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["AxTable"] = new HashSet<string>(StringComparer.Ordinal) { "OperationalDomain" },
        };


    /// <summary>Appends any contract-shape violations found in <paramref name="xml"/>.</summary>
    public static void Check(string xml, List<XppViolation> violations)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return; // Not well-formed — other rules and the parser report that.
        }

        if (doc.Root is null) return;

        // An unrecognised root means this is not an AOT document, and nothing inside it is
        // governed by the metadata contracts — descending anyway made the rule speak about
        // whatever element name happened to collide with a type name. That is not hypothetical:
        // every model ships a BP suppression list (AxIgnoreDiagnosticList/<Model>_BPSuppressions.xml,
        // root <IgnoreDiagnostics>), whose <Diagnostic> entries collided with the catalog's
        // Diagnostic type and produced 1 463 findings in one model alone.
        var rootContract = MetadataContracts.GoverningContract(doc.Root, parent: null);
        if (rootContract is null) return;

        // A BP suppression list is not read by the metadata serializer. Every model ships one
        // (AxIgnoreDiagnosticList/<Model>_BPSuppressions.xml), and every entry in it carries
        // <ItemSpecific> and <Line>, which AxIgnoreDiagnosticItem genuinely does not declare —
        // reflected off Microsoft.Dynamics.AX.Metadata.dll on a live installation, the type has
        // exactly seven members and neither is among them. So the elements ARE outside that
        // contract, and the file is still correct: it is written and read by the best-practice
        // tooling, not by the metadata provider. Saying "dropped on read" about it would be
        // stating a consequence that does not follow, 1 463 times in one model.
        if (string.Equals(doc.Root.Name.LocalName, "IgnoreDiagnostics", StringComparison.Ordinal)) return;

        CheckElement(doc.Root, doc.Root.Name.LocalName, rootContract, violations);
        CheckReadOrder(doc.Root, rootContract, violations);
    }

    /// <summary>
    /// XML015: a reported member written after a member the contract declares later.
    /// </summary>
    /// <remarks>
    /// Models the reader the way it behaves: it walks the contract forward, so an element is
    /// kept only when its member comes after the last member kept. An unknown element and a
    /// late one are skipped and do not move the reader. An empty or <c>i:nil</c> element carries
    /// no value, so nothing is lost and nothing is reported.
    /// </remarks>
    private static void CheckReadOrder(XElement root, MetadataContract contract, List<XppViolation> violations)
    {
        if (!LateMembersReported.TryGetValue(contract.Name, out var reported)) return;

        var lastIndex = -1;
        XElement? lastKept = null;
        foreach (var child in root.Elements())
        {
            var name = child.Name.LocalName;
            var index = contract.IndexOf(name);
            if (index < 0) continue; // XML007's business. The reader skips it without moving.

            if (index > lastIndex)
            {
                lastIndex = index;
                lastKept = child;
                continue;
            }

            if (!reported.Contains(name) || !CarriesValue(child)) continue;

            // The fix names the first kept member the late one must go before.
            var before = root.Elements()
                .TakeWhile(e => e != child)
                .FirstOrDefault(e => contract.IndexOf(e.Name.LocalName) > index)?.Name.LocalName
                ?? lastKept!.Name.LocalName;

            violations.Add(new XppViolation(
                RuleMemberReadTooLate,
                "error",
                (child as IXmlLineInfo)?.LineNumber,
                $"{root.Name.LocalName}/{name}",
                $"<{name}> is written after <{lastKept!.Name.LocalName}>, but {contract.Name} reads {name} first. " +
                $"The reader does not go back, so this value is dropped on read while build and best-practice " +
                $"checks stay clean. Move <{name}> above <{before}>."));
        }
    }

    private static bool CarriesValue(XElement element)
        => element.Attribute(Xsi + "nil")?.Value != "true"
           && (element.HasElements || element.Value.Trim().Length > 0);

    private static void CheckElement(XElement element, string path, MetadataContract? contract, List<XppViolation> violations)
    {
        foreach (var child in element.Elements())
        {
            var name = child.Name.LocalName;
            var childContract = MetadataContracts.GoverningContract(child, contract);

            // An element named after a type is a collection item or a nested object, not a
            // member of the enclosing one — judging <AxTableField> as a member of AxTableField
            // would flag every collection in every file. Unless the enclosing type declares a
            // member by that name, in which case that is what it is: a handful of member names
            // collide with type names, and reading them as types judged their contents against
            // an unrelated contract.
            var isMember = MetadataContracts.Find(name) is null
                || (contract is not null && MetadataContracts.AcceptsMember(contract, name));

            if (contract is not null && isMember)
            {
                // Subtypes count when the named contract is abstract: the element then stands in
                // for a derived type, with no i:type to announce it.
                if (!MetadataContracts.AcceptsMember(contract, name))
                {
                    violations.Add(new XppViolation(
                        RuleUnknownMember,
                        "error",
                        (child as IXmlLineInfo)?.LineNumber,
                        $"{path}/{name}",
                        $"<{name}> is not a member of {contract.Name}. The serializer ignores unknown " +
                        $"elements, so this value is dropped on read while the file still looks correct. " +
                        $"Closest members: {Closest(contract, name)}."));
                    continue;
                }

                CheckEnumValue(contract, child, path, violations);
            }

            CheckElement(child, path + "/" + name, childContract, violations);
        }
    }

    /// <summary>
    /// Flags a leaf whose text is outside the enum its member is typed as.
    /// </summary>
    /// <remarks>
    /// Unlike an unknown member, this one is not silent: <c>DataContractSerializer</c> throws on
    /// an unrecognised enum value and abandons the document, so a single bad word makes the whole
    /// object unreadable. Both cases seen in this repo looked entirely plausible —
    /// <c>Style=TileSection</c> on a workspace group and <c>TabStyle=TOCList</c> on a
    /// table-of-contents form — which is exactly why they survived review.
    /// </remarks>
    private static void CheckEnumValue(MetadataContract contract, XElement child, string path, List<XppViolation> violations)
    {
        if (child.HasElements) return;

        var value = child.Value.Trim();
        if (value.Length == 0) return;

        var name = child.Name.LocalName;
        var enumName = MetadataContracts.EnumForMember(contract, name);
        if (enumName is null) return;

        var allowed = MetadataContracts.EnumValues(enumName);
        if (allowed.Count == 0 || allowed.Contains(value, StringComparer.Ordinal)) return;

        var suggestion = allowed.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase))
            ?? allowed.FirstOrDefault(v => v.StartsWith(value[..Math.Min(3, value.Length)], StringComparison.OrdinalIgnoreCase));

        violations.Add(new XppViolation(
            RuleInvalidEnumValue,
            "error",
            (child as IXmlLineInfo)?.LineNumber,
            $"{path}/{name}",
            $"'{value}' is not a value of {enumName}. The serializer throws on an unknown enum " +
            $"value, so the whole object fails to load rather than losing one property. " +
            (suggestion is not null ? $"Did you mean '{suggestion}'? " : string.Empty) +
            $"Valid: {string.Join(", ", allowed.Take(12))}{(allowed.Count > 12 ? ", …" : string.Empty)}."));
    }

    /// <summary>
    /// Members whose names look like the one that was written — usually the answer is a
    /// casing or plural slip (<c>Datasets</c> → <c>DataSets</c>).
    /// </summary>
    private static string Closest(MetadataContract contract, string written)
    {
        var near = contract.Members
            .Where(m => m.StartsWith(written[..Math.Min(3, written.Length)], StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m, written, StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();

        return near.Count > 0
            ? string.Join(", ", near)
            : string.Join(", ", contract.Members.Take(6)) + (contract.Members.Count > 6 ? ", …" : string.Empty);
    }
}
