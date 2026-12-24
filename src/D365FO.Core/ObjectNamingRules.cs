namespace D365FO.Core;

/// <summary>
/// Lightweight, index-free conventions check used by upstream parity tool
/// <c>validate_object_naming</c>. Rules follow Microsoft's
/// <see href="https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-standards">
/// X++ naming guidelines</see>.
/// Kinds understood: <c>Table</c>, <c>Class</c>, <c>Edt</c>, <c>Enum</c>,
/// <c>Form</c>, <c>View</c>, <c>Query</c>, <c>Report</c>, <c>Entity</c>,
/// <c>Service</c>, <c>MenuItem</c>, <c>TableExtension</c>, <c>FormExtension</c>,
/// <c>Coc</c>. Unknown kinds still get the PascalCase / length checks.
/// </summary>
public static class ObjectNamingRules
{
    public readonly record struct Violation(string Code, string Severity, string Message);

    /// <summary>
    /// Normalise an extension TARGET a caller (or an LLM) spelled as the extension itself:
    /// <c>Base.AnySuffix</c> → <c>Base</c> (AOT object names never contain a dot, so a dot
    /// unambiguously marks an extension suffix) and <c>Base_Extension</c> → <c>Base</c>.
    /// Without this, <c>generate coc SalesFormLetter_CtsoExtension</c> grew a second suffix
    /// and a dotted target produced a class name with a dot in it — not a legal AOT class.
    /// Idempotent; <paramref name="note"/> carries one line per rewrite for callers that
    /// surface it.
    /// </summary>
    public static string NormalizeExtensionTarget(string target, out string? note)
    {
        note = null;
        if (string.IsNullOrWhiteSpace(target)) return target;
        var effective = target.Trim();

        var dot = effective.IndexOf('.');
        if (dot > 0)
        {
            effective = effective[..dot];
            note = $"Target \"{target}\" names an extension, not its base — rewritten to \"{effective}\" (a dot unambiguously marks an extension suffix).";
            return effective;
        }

        if (effective.EndsWith("_Extension", StringComparison.OrdinalIgnoreCase))
        {
            effective = effective[..^"_Extension".Length];
            note = $"Target \"{target}\" already carries the _Extension suffix — rewritten to base \"{effective}\" so the suffix is not doubled.";
        }

        return effective;
    }

    /// <summary>
    /// Kinds whose objects are named <c>&lt;Base&gt;.&lt;Suffix&gt;</c> — the element extensions.
    /// Takes a kind already passed through <see cref="NormalizeKind"/>.
    /// </summary>
    private static bool IsElementExtensionKind(string kind) => kind switch
    {
        "TableExtension" or "FormExtension" or "EdtExtension" or "EnumExtension"
            or "ViewExtension" or "MapExtension" or "QueryExtension"
            or "DataEntityViewExtension" or "MenuExtension" or "MenuItemExtension"
            or "SecurityRoleExtension" or "SecurityDutyExtension" or "SecurityPrivilegeExtension" => true,
        _ => false,
    };

    /// <summary>
    /// Map the kind as a caller spelled it to the canonical name the rules switch on.
    /// The shell hands over what the user typed (<c>tableextension</c>, <c>table-extension</c>,
    /// <c>AxTableExtension</c>, <c>coc</c>), and the rules used to compare it case-sensitively,
    /// so every spelling but the exact PascalCase one skipped the kind rules and answered
    /// "no violations" for a name that breaks them. Unknown kinds come back trimmed, as given.
    /// </summary>
    public static string NormalizeKind(string? kind)
    {
        var raw = (kind ?? "").Trim();
        var key = new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (key.StartsWith("ax", StringComparison.Ordinal) && key.Length > 2 && CanonicalKinds.ContainsKey(key[2..]))
            key = key[2..];
        return CanonicalKinds.TryGetValue(key, out var canonical) ? canonical : raw;
    }

    private static readonly Dictionary<string, string> CanonicalKinds = new(StringComparer.Ordinal)
    {
        ["table"] = "Table",
        ["class"] = "Class",
        ["edt"] = "Edt",
        ["extendeddatatype"] = "Edt",
        ["enum"] = "Enum",
        ["baseenum"] = "Enum",
        ["form"] = "Form",
        ["view"] = "View",
        ["query"] = "Query",
        ["querysimple"] = "Query",
        ["report"] = "Report",
        ["entity"] = "Entity",
        ["dataentity"] = "Entity",
        ["dataentityview"] = "Entity",
        ["service"] = "Service",
        ["menuitem"] = "MenuItem",
        ["menuitemdisplay"] = "MenuItemDisplay",
        ["menuitemaction"] = "MenuItemAction",
        ["menuitemoutput"] = "MenuItemOutput",
        ["coc"] = "Coc",
        ["cocclass"] = "CocClass",
        ["tableextension"] = "TableExtension",
        ["formextension"] = "FormExtension",
        ["edtextension"] = "EdtExtension",
        ["enumextension"] = "EnumExtension",
        ["baseenumextension"] = "EnumExtension",
        ["viewextension"] = "ViewExtension",
        ["mapextension"] = "MapExtension",
        ["queryextension"] = "QueryExtension",
        ["querysimpleextension"] = "QueryExtension",
        ["dataentityextension"] = "DataEntityViewExtension",
        ["dataentityviewextension"] = "DataEntityViewExtension",
        ["menuextension"] = "MenuExtension",
        ["menuitemextension"] = "MenuItemExtension",
        ["menuitemdisplayextension"] = "MenuItemExtension",
        ["menuitemactionextension"] = "MenuItemExtension",
        ["menuitemoutputextension"] = "MenuItemExtension",
        ["securityroleextension"] = "SecurityRoleExtension",
        ["securitydutyextension"] = "SecurityDutyExtension",
        ["securityprivilegeextension"] = "SecurityPrivilegeExtension",
    };

    public static IReadOnlyList<Violation> Validate(string kind, string name, string? prefix = null)
    {
        var v = new List<Violation>();
        if (string.IsNullOrWhiteSpace(name))
        {
            v.Add(new("EMPTY_NAME", "error", "Name is empty."));
            return v;
        }

        if (name.Length > 80)
            v.Add(new("NAME_TOO_LONG", "warn",
                $"Name is {name.Length} chars (soft limit 80, metadata XML filename hits FS limits above 160)."));

        // An element extension is named <Base>.<Suffix>, and the dot is not a typo: of the 1 093
        // AxTableExtension objects in a stock installation, 1 093 carry it and none use the
        // underscore form. The character rule used to reject that dot outright, so the validator
        // called the only shape Microsoft ships illegal — while the kind rule below recommended
        // it in the same breath.
        var kindNorm = NormalizeKind(kind);
        var extensionKind = IsElementExtensionKind(kindNorm);
        var dotAt = extensionKind ? name.IndexOf('.') : -1;
        var dotIsSuffixSeparator = dotAt > 0 && dotAt < name.Length - 1
                                   && name.IndexOf('.', dotAt + 1) < 0;

        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsLetterOrDigit(ch) || ch == '_') continue;
            if (ch == '.' && dotIsSuffixSeparator && i == dotAt) continue;

            v.Add(new("INVALID_CHARS", "error", ch == '.' && extensionKind
                ? "An extension name carries at most one '.', separating the base object from the suffix "
                  + "(e.g. CustTable.FleetExtension)."
                : $"Character '{ch}' is not allowed. Only letters, digits and underscore are legal."));
            break;
        }

        if (char.IsDigit(name[0]))
            v.Add(new("LEADS_WITH_DIGIT", "error", "Name must not start with a digit."));

        if (!char.IsUpper(name[0]) && name[0] != '_')
            v.Add(new("NOT_PASCAL_CASE", "warn", "Name should start with an uppercase letter (PascalCase)."));

        if (extensionKind)
        {
            if (!name.Contains(".", StringComparison.Ordinal) &&
                !name.EndsWith("_Extension", StringComparison.Ordinal))
                v.Add(new("EXTENSION_SUFFIX", "warn",
                    "Extension objects are named <Base>.<Suffix> — the form every shipped extension uses. "
                    + "Base_Extension is also accepted, but nothing in a stock installation is named that way."));
        }

        switch (kindNorm)
        {
            case "Coc":
            case "CocClass":
                if (!name.EndsWith("_Extension", StringComparison.Ordinal))
                    v.Add(new("COC_SUFFIX", "warn", "Chain-of-Command classes should end with '_Extension'."));
                break;
            case "Table":
                if (name.EndsWith("Table", StringComparison.Ordinal) && name.Length > 5 && char.IsLower(name[^6]))
                    v.Add(new("TABLE_SUFFIX", "info", "Tables conventionally carry the functional area prefix, e.g. CustTable."));
                break;
            case "Enum":
                if (name.StartsWith("Enum", StringComparison.Ordinal))
                    v.Add(new("ENUM_PREFIX_REDUNDANT", "info", "Avoid the redundant 'Enum' prefix on enum names."));
                break;
            case "Edt":
                // Convention: Extended Data Types rarely carry the 'Edt' suffix
                // but are fine either way — no hard rule.
                break;
            case "MenuItem":
            case "MenuItemDisplay":
            case "MenuItemAction":
            case "MenuItemOutput":
                break;
        }

        if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, StringComparison.Ordinal))
            v.Add(new("MISSING_PUBLISHER_PREFIX", "warn",
                $"Name does not start with the expected prefix '{prefix}'. Custom ISV artefacts must use the publisher prefix to avoid collisions."));

        return v;
    }
}
