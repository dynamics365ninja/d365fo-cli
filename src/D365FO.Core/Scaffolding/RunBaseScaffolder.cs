using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

public sealed record DialogParamSpec(string Name, string Edt);

/// <summary>
/// Scaffolds a legacy <c>RunBase</c> / <c>RunBaseBatch</c> class for D365FO.
/// Emits <c>dialog()</c>, <c>getFromDialog()</c>, <c>pack()</c>, <c>unpack()</c>,
/// and optionally <c>canGoBatch()</c> for batch-enabled classes.
/// </summary>
public static class RunBaseScaffolder
{
    /// <summary>
    /// Scaffolds an <c>AxClass</c> extending <c>RunBase</c> or <c>RunBaseBatch</c>.
    /// </summary>
    public static XDocument RunBaseClass(
        string className,
        bool isBatch,
        IReadOnlyList<DialogParamSpec>? dialogParams = null)
    {
        var baseClass = isBatch ? "RunBaseBatch" : "RunBase";
        var parms     = (dialogParams ?? Array.Empty<DialogParamSpec>()).ToList();

        // Declaration: dialog field members + packing version constant
        var dialogFieldDecls = parms.Count > 0
            ? string.Join("\n", parms.Select(p => $"    DialogField dialog{p.Name};")) + "\n    "
            : "    ";

        var declaration =
            XppDocComment.Class(isBatch
                ? "Job that asks for its parameters in a dialog and runs directly or in batch."
                : "Job that asks for its parameters in a dialog and runs directly.") +
            $"public class {className} extends {baseClass}\n" +
            "{\n" +
            $"    {dialogFieldDecls}// Packing version constant\n" +
            "    private static int currentVersion = 1;\n" +
            "}\n";

        // dialog() method
        var dialogAddFields = parms.Count > 0
            ? string.Join("\n", parms.Select(p =>
                $"        dialog{p.Name} = dialog.addFieldValue(extendedTypeStr({p.Edt}), {p.Edt}::defaultValue());")) + "\n"
            : "";

        var dialogSrc =
            XppDocComment.Method("Builds the dialog that asks the user for the parameters.", returns: "The dialog to show.") +
            "public Object dialog()\n" +
            "{\n" +
            "    DialogRunbase dialog = super();\n" +
            dialogAddFields +
            "    return dialog;\n" +
            "}\n";

        // getFromDialog() method
        var getFromDialogAssignments = parms.Count > 0
            ? string.Join("\n", parms.Select(p =>
                $"        // {LowerFirst(p.Name)} = dialog{p.Name}.value();")) + "\n"
            : "";

        var getFromDialogSrc =
            XppDocComment.Method("Reads the parameters back from the dialog once the user confirms it.",
                returns: "true if the values were read; otherwise, false.") +
            "public boolean getFromDialog()\n" +
            "{\n" +
            getFromDialogAssignments +
            "    return super();\n" +
            "}\n";

        // pack() method
        var packFieldsList = parms.Count > 0
            ? ", " + string.Join(", ", parms.Select(p => LowerFirst(p.Name)))
            : "";

        var packSrc =
            XppDocComment.Method("Serializes the parameters so that they can be stored between runs.",
                returns: "A container holding the version and the parameters.") +
            "public container pack()\n" +
            "{\n" +
            $"    return [currentVersion{packFieldsList}];\n" +
            "}\n";

        // unpack() method
        var unpackFieldsList = parms.Count > 0
            ? ", " + string.Join(", ", parms.Select(p => LowerFirst(p.Name)))
            : "";

        var unpackSrc =
            XppDocComment.Method("Restores the parameters stored by <c>pack</c>.",
                [("_packedClass", "The container returned by <c>pack</c>.")],
                "true if the stored version is known and was restored; otherwise, false.") +
            "public boolean unpack(container _packedClass)\n" +
            "{\n" +
            "    int version = RunBase::getVersion(_packedClass);\n" +
            "    if (version == currentVersion)\n" +
            "    {\n" +
            $"        [version{unpackFieldsList}] = _packedClass;\n" +
            "        return true;\n" +
            "    }\n" +
            "    return false;\n" +
            "}\n";

        // run() method
        var runSrc =
            XppDocComment.Method("Does the work of the class with the parameters the user entered.") +
            "public void run()\n" +
            "{\n" +
            "    // TODO: implement\n" +
            "}\n";

        // main() method
        var mainSrc =
            XppDocComment.Method("Entry point: shows the dialog and runs the operation when the user confirms it.",
                [("_args", "The arguments the class was started with.")]) +
            "public static void main(Args _args)\n" +
            "{\n" +
            $"    {className} runObject = new {className}();\n" +
            "    if (runObject.prompt())\n" +
            "        runObject.runOperationNow();\n" +
            "}\n";

        var methodElements = new List<XElement>
        {
            new XElement("Method", new XElement("Name", "dialog"),        new XElement("Source", new XCData(dialogSrc))),
            new XElement("Method", new XElement("Name", "getFromDialog"), new XElement("Source", new XCData(getFromDialogSrc))),
            new XElement("Method", new XElement("Name", "pack"),          new XElement("Source", new XCData(packSrc))),
            new XElement("Method", new XElement("Name", "unpack"),        new XElement("Source", new XCData(unpackSrc))),
        };

        if (isBatch)
        {
            var canGoBatchSrc =
                XppDocComment.Method("Allows the job to be scheduled as a batch job.", returns: "true, because the job can run in batch.") +
                "public boolean canGoBatch()\n" +
                "{\n" +
                "    return true;\n" +
                "}\n";
            methodElements.Add(new XElement("Method", new XElement("Name", "canGoBatch"), new XElement("Source", new XCData(canGoBatchSrc))));
        }

        methodElements.Add(new XElement("Method", new XElement("Name", "run"),  new XElement("Source", new XCData(runSrc))));
        methodElements.Add(new XElement("Method", new XElement("Name", "main"), new XElement("Source", new XCData(mainSrc))));

        return new XDocument(
            new XElement("AxClass",
                new XElement("Name", className),
                new XElement("SourceCode",
                    new XElement("Declaration", new XCData(declaration)),
                    new XElement("Methods", methodElements))));
    }

    private static string LowerFirst(string s) => s.Length == 0 ? s : char.ToLower(s[0]) + s[1..];
}
