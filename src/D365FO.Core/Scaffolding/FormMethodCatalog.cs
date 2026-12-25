namespace D365FO.Core.Scaffolding;

/// <summary>
/// One overridable framework method: the X++ signature needed to emit a
/// compile-safe <c>super()</c> stub. <see cref="ReturnType"/> drives whether
/// the stub captures and returns a <c>ret</c> value; <see cref="Parameters"/>
/// is the verbatim parameter list (X++ syntax) and <see cref="SuperArgs"/> the
/// argument list forwarded to <c>super(...)</c>. <see cref="Summary"/>,
/// <see cref="Returns"/> and <see cref="ParameterDocs"/> are the text of the stub's doc comment.
/// </summary>
public sealed record FormMethodSignature(
    string Name,
    string ReturnType,
    string Parameters = "",
    string SuperArgs = "",
    string? Summary = null,
    string? Returns = null,
    IReadOnlyList<(string Name, string Text)>? ParameterDocs = null);

/// <summary>
/// Curated catalog of the commonly-overridden D365FO <c>FormDataSource</c> and
/// <c>FormControl</c> framework methods, with their exact X++ signatures.
///
/// Why a catalog and not a free-form name: an X++ override must match the base
/// method's signature (return type AND parameters), otherwise it does not
/// compile / does not actually override. A naive <c>public void {name}()</c>
/// stub (as the CoC scaffolder emits) produces broken code for methods like
/// <c>active()</c> (returns int) or <c>validateWrite()</c> (returns boolean).
/// Keeping the canonical signatures here lets <see cref="FormMethodScaffolder"/>
/// generate stubs that are correct against the framework — consistent with the
/// project's "grounded, no hallucinated signatures" guarantee.
///
/// The set is intentionally a high-confidence subset. For a method outside the
/// catalog the caller can pass an explicit <c>--return-type</c> escape hatch;
/// the scaffolder then emits a parameterless stub and warns that the signature
/// must be verified against the framework.
/// </summary>
public static class FormMethodCatalog
{
    public enum Target { DataSource, Control }

    // FormDataSource — verified canonical signatures.
    private static readonly FormMethodSignature[] DataSourceMethods =
    {
        new("active",         "int", Summary: "Runs when another record becomes the current one.",
            Returns: "The result of activating the record, as <c>super</c> returned it."),
        new("init",           "void", Summary: "Initializes the data source when the form opens."),
        new("executeQuery",   "void", Summary: "Runs the query of the data source and loads its records."),
        new("delete",         "void", Summary: "Deletes the current record."),
        new("write",          "void", Summary: "Writes the current record to the database."),
        new("create",         "void",    "boolean _append = false", "_append",
            Summary: "Creates a new record.",
            ParameterDocs: [("_append", "true to add the record after the current one; false to insert it before.")]),
        new("validateWrite",  "boolean", Summary: "Validates the current record before it is written.",
            Returns: "true if the record can be written; otherwise, false."),
        new("validateDelete", "boolean", Summary: "Validates that the current record can be deleted.",
            Returns: "true if the record can be deleted; otherwise, false."),
        new("initValue",      "void", Summary: "Sets the default values of a new record."),
        new("linkActive",     "void", Summary: "Refreshes the data source when the record it is linked to changes."),
        new("markChanged",    "void", Summary: "Runs when the set of marked records changes."),
        new("refresh",        "void", Summary: "Redraws the current record with the values held in the form cache."),
        new("reread",         "void", Summary: "Reads the current record from the database again."),
        new("first",          "void", Summary: "Moves to the first record."),
        new("last",           "void", Summary: "Moves to the last record."),
    };

    // FormControl — verified canonical signatures.
    private static readonly FormMethodSignature[] ControlMethods =
    {
        new("modified",   "boolean", Summary: "Runs when the user has changed the value of the control.",
            Returns: "true if the change is accepted; otherwise, false."),
        new("validate",   "boolean", Summary: "Validates the value the user entered in the control.",
            Returns: "true if the value is valid; otherwise, false."),
        new("leave",      "boolean", Summary: "Runs when the user moves away from the control.",
            Returns: "true if the control can lose the focus; otherwise, false."),
        new("clicked",    "void", Summary: "Runs when the user clicks the control."),
        new("enter",      "void", Summary: "Runs when the user moves into the control."),
        new("gotFocus",   "void", Summary: "Runs when the control has received the focus."),
        new("lostFocus",  "void", Summary: "Runs when the control has lost the focus."),
        new("jumpRef",    "void", Summary: "Opens the form that shows the record the control refers to."),
        new("lookup",     "void", Summary: "Opens the lookup of the control."),
        new("textChange", "void", Summary: "Runs each time the text in the control changes."),
    };

    private static FormMethodSignature[] For(Target target) =>
        target == Target.DataSource ? DataSourceMethods : ControlMethods;

    /// <summary>All catalogued method names for the given target (ordinal-sorted by definition order).</summary>
    public static IReadOnlyList<FormMethodSignature> List(Target target) => For(target);

    /// <summary>
    /// Look up a catalogued signature by method name (case-insensitive).
    /// Returns null when the method is not in the curated set.
    /// </summary>
    public static FormMethodSignature? TryGet(Target target, string methodName) =>
        For(target).FirstOrDefault(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase));
}
