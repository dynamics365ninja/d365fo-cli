using D365FO.Core.Index;

namespace D365FO.Core.FormPatterns;

/// <summary>
/// The control type a bound field gets, derived from the field's own concrete
/// <c>AxTableField*</c> type rather than guessed from its EDT's name.
/// </summary>
/// <remarks>
/// <para>
/// Issue #164 / R5, the one item of the predecessor's form-engine material that was a real
/// defect rather than a missing convenience. Every field control the form templates emitted was
/// an <c>AxFormStringControl</c> with <c>&lt;Type&gt;String&lt;/Type&gt;</c>, whatever the field
/// actually was: a quantity, a date, a status enum. The form loads, and then the control renders
/// and validates as text — a `Qty` field that accepts "abc", a date with no picker, an enum with
/// no list.
/// </para>
/// <para>
/// <b>Where the mapping comes from.</b> Mined from 1,200 shipped <c>AxForm</c> files against
/// 1,500 shipped <c>AxTable</c> files on a live installation, joining each bound control to the
/// field it names through its datasource. The result is not a judgement call — every non-enum
/// case is unanimous or near-unanimous in the sample:
/// </para>
/// <list type="table">
/// <item><description><c>AxTableFieldString</c> → <c>AxFormStringControl</c> (518 of 518)</description></item>
/// <item><description><c>AxTableFieldReal</c> → <c>AxFormRealControl</c> (119 of 119)</description></item>
/// <item><description><c>AxTableFieldDate</c> → <c>AxFormDateControl</c> (55 of 55)</description></item>
/// <item><description><c>AxTableFieldInt</c> → <c>AxFormIntegerControl</c> (26 of 27)</description></item>
/// <item><description><c>AxTableFieldUtcDateTime</c> → <c>AxFormDateTimeControl</c> (20 of 20)</description></item>
/// <item><description><c>AxTableFieldTime</c> → <c>AxFormTimeControl</c> (9 of 9)</description></item>
/// <item><description><c>AxTableFieldInt64</c> → <c>AxFormInt64Control</c> (6 of 6)</description></item>
/// <item><description><c>AxTableFieldGuid</c> → <c>AxFormGuidControl</c> (2 of 2)</description></item>
/// </list>
/// <para>
/// The enum case is the only one that splits, and it splits cleanly along a line that is worth
/// knowing: a <c>NoYes</c>-typed field is a <c>CheckBox</c> (111 of 111) and every other enum is
/// a <c>ComboBox</c> (106 of 108, the remaining two being <c>RadioButton</c>). So the enum's
/// identity, not just its kind, decides the control.
/// </para>
/// </remarks>
public static class FieldControlTypes
{
    /// <summary>What the templates emitted for every field before this existed.</summary>
    public const string DefaultControl = "AxFormStringControl";

    private static readonly IReadOnlyDictionary<string, (string AxType, string TypeElement)> ByFieldType =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["AxTableFieldString"] = ("AxFormStringControl", "String"),
            ["AxTableFieldMemo"] = ("AxFormStringControl", "String"),
            ["AxTableFieldReal"] = ("AxFormRealControl", "Real"),
            ["AxTableFieldDate"] = ("AxFormDateControl", "Date"),
            ["AxTableFieldInt"] = ("AxFormIntegerControl", "Integer"),
            ["AxTableFieldInt64"] = ("AxFormInt64Control", "Int64"),
            ["AxTableFieldUtcDateTime"] = ("AxFormDateTimeControl", "DateTime"),
            ["AxTableFieldTime"] = ("AxFormTimeControl", "Time"),
            ["AxTableFieldGuid"] = ("AxFormGuidControl", "Guid"),
            ["AxTableFieldContainer"] = ("AxFormImageControl", "Image"),
        };

    /// <summary>
    /// Enums whose fields are rendered as a checkbox rather than a drop-down.
    /// </summary>
    /// <remarks>
    /// Two-valued yes/no enums only. This is a list rather than "any enum with two values"
    /// because the platform has plenty of two-valued enums that are genuinely drop-downs
    /// (<c>Gender</c>, <c>DebCredProposal</c>) — the checkbox is about the enum <em>meaning</em>
    /// a boolean, which is a naming convention the platform holds to.
    /// </remarks>
    private static readonly IReadOnlySet<string> CheckBoxEnums =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NoYes", "NoYesId", "NoYesCombo" };

    /// <summary>
    /// The concrete form-control type and its <c>&lt;Type&gt;</c> value for a bound field.
    /// </summary>
    /// <param name="axTableFieldType">
    /// The field's <c>i:type</c> (<c>AxTableFieldString</c>, <c>AxTableFieldEnum</c>, …), or null
    /// when the caller could not resolve it.
    /// </param>
    /// <param name="enumType">
    /// The enum the field is typed as, when <paramref name="axTableFieldType"/> is
    /// <c>AxTableFieldEnum</c>. Decides checkbox versus combo box.
    /// </param>
    /// <returns>
    /// The control to emit. Falls back to a string control when the field type is unknown —
    /// the same thing the templates always did, so an unresolvable field is no worse off than
    /// before, and a resolvable one is now right.
    /// </returns>
    public static (string AxType, string TypeElement) For(string? axTableFieldType, string? enumType = null)
    {
        if (string.IsNullOrWhiteSpace(axTableFieldType)) return (DefaultControl, "String");

        if (string.Equals(axTableFieldType, "AxTableFieldEnum", StringComparison.Ordinal))
        {
            return !string.IsNullOrWhiteSpace(enumType) && CheckBoxEnums.Contains(enumType!)
                ? ("AxFormCheckBoxControl", "CheckBox")
                : ("AxFormComboBoxControl", "ComboBox");
        }

        return ByFieldType.TryGetValue(axTableFieldType!, out var hit) ? hit : (DefaultControl, "String");
    }

    /// <summary>
    /// The same answer from an EDT's primitive base type, for callers that have the index but
    /// not the field element.
    /// </summary>
    /// <remarks>
    /// The index records an EDT's <c>BaseType</c> (String, Integer, Real, Date, …), which is the
    /// same fact the field's <c>i:type</c> encodes — <c>XppScaffolder</c> already uses it to pin
    /// <c>AxTableField{Suffix}</c> when it generates a table. Going through the field type keeps
    /// one mapping rather than two that can disagree.
    /// </remarks>
    public static (string AxType, string TypeElement) ForEdtBaseType(string? edtBaseType, string? enumType = null)
        => For(edtBaseType is null ? null : "AxTableField" + NormalizeBaseType(edtBaseType), enumType);

    /// <summary>
    /// The control for a field typed by an EDT: its base type, and for an enum EDT the enum at
    /// the end of its <c>Extends</c> chain.
    /// </summary>
    /// <remarks>
    /// A field typed by <c>NoYesId</c> is an EDT field in the index, not an enum field. Its base
    /// type is <c>Enum</c>, and the enum (<c>NoYes</c>) is on the EDT or one of its parents. Read
    /// without the enum, it was a <c>ComboBox</c>, where every shipped form has a <c>CheckBox</c>.
    /// When no EDT on the chain names an enum, the EDT's own name decides (<c>NoYesId</c>).
    /// </remarks>
    public static (string AxType, string TypeElement) ForEdt(MetadataRepository repo, string edt)
    {
        string? baseType = null;
        try { baseType = repo.GetEdtBaseType(edt); }
        catch { /* index hiccup: fall back below */ }
        if (!string.Equals(baseType?.Trim(), "Enum", StringComparison.OrdinalIgnoreCase))
            return ForEdtBaseType(baseType);

        string? enumType = null;
        try { enumType = repo.GetEdtEnumType(edt); }
        catch { /* the EDT's name still decides */ }
        return For("AxTableFieldEnum", enumType ?? edt);
    }

    /// <summary>
    /// Field name → control, for the fields of <paramref name="tables"/> in the index. The first
    /// table that has a field wins: the header's fields are the ones a pattern's primary controls
    /// bind to. Null when there is no index, or none of the tables is in it; the templates then
    /// write string controls, as they always did.
    /// </summary>
    public static Func<string, (string AxType, string TypeElement)>? Resolver(MetadataRepository? repo, params string?[] tables)
    {
        if (repo is null) return null;
        var byField = new Dictionary<string, (string? Edt, string? EnumType)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var t in tables.Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                var details = repo.GetTableDetails(t!);
                if (details is null) continue;
                foreach (var f in details.Fields)
                {
                    if (byField.ContainsKey(f.Name)) continue;
                    // The index records the field's kind in Type ("ExtendedDataType" /
                    // "EnumType") and the name of that type in EdtName — one column doing two
                    // jobs, so which job it is doing has to be read off Type.
                    // Since schema v25 a field typed directly by an enum carries it in EnumType,
                    // with no Type and no EdtName: read that way, it was a String control.
                    var isEnum = string.Equals(f.Type, "EnumType", StringComparison.OrdinalIgnoreCase);
                    var enumType = !string.IsNullOrWhiteSpace(f.EnumType) ? f.EnumType : isEnum ? f.EdtName : null;
                    byField[f.Name] = (enumType is null ? f.EdtName : null, enumType);
                }
            }
        }
        catch { return null; }
        if (byField.Count == 0) return null;

        return field =>
        {
            if (!byField.TryGetValue(field, out var info)) return (DefaultControl, "String");
            if (info.EnumType is not null) return For("AxTableFieldEnum", info.EnumType);
            return info.Edt is null ? (DefaultControl, "String") : ForEdt(repo, info.Edt);
        };
    }

    /// <summary>
    /// The control for one field of a table, from the index: by its enum, or by its EDT. Null when
    /// the index does not know the field, so a caller can ask for the type instead of writing a
    /// string control for a field it could not see.
    /// </summary>
    public static (string AxType, string TypeElement)? ForField(MetadataRepository repo, string table, string field)
    {
        MetadataRepository.FieldTypeRow? row;
        try { row = repo.GetFieldType(table, field); }
        catch { return null; }
        if (row is null) return null;
        var isEnum = string.Equals(row.Type, "EnumType", StringComparison.OrdinalIgnoreCase);
        var enumType = !string.IsNullOrWhiteSpace(row.EnumType) ? row.EnumType : isEnum ? row.EdtName : null;
        if (enumType is not null) return For("AxTableFieldEnum", enumType);
        return string.IsNullOrWhiteSpace(row.EdtName) ? (DefaultControl, "String") : ForEdt(repo, row.EdtName!);
    }

    private static string NormalizeBaseType(string baseType) => baseType.Trim() switch
    {
        "Integer" => "Int",
        "DateTime" => "UtcDateTime",
        var other => other,
    };
}
