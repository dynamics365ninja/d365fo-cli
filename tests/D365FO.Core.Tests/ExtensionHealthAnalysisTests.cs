using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>analyze extension-health</c>: a model's chain-of-command wrappers, event handlers and object
/// extensions checked against a base model that has moved on. Contoso fixtures, read by the real extractor.
/// </summary>
public sealed class ExtensionHealthAnalysisTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365fo-exthealth-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_root, "index.sqlite");

    public ExtensionHealthAnalysisTests()
    {
        // The base model, as it looks after the update.
        Class("ContosoBase", "ContosoProcessor", "public class ContosoProcessor\n{\n}",
            ("run", "public void run(int _count)\n{\n}"),
            ("locked", "[Hookable(false)]\npublic void locked()\n{\n}"),
            ("sealedOp", "public final void sealedOp()\n{\n}"),
            ("openSealedOp", "[Wrappable(true)]\npublic final void openSealedOp()\n{\n}"),
            ("oldOp", "[SysObsolete('Use run instead', false)]\npublic void oldOp()\n{\n}"),
            ("process", "public void process(str _text, int _count = 0)\n{\n}"),
            ("notify", "delegate void notify()\n{\n}"));
        Class("ContosoBase", "ContosoChild", "public class ContosoChild extends ContosoProcessor\n{\n}");
        Write("ContosoBase", "AxTable", "ContosoTable",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTable</Name>"
            + "<SourceCode><Methods><Method><Name>contosoCheck</Name><Source><![CDATA[\npublic boolean contosoCheck(str _value)\n{\n    return true;\n}\n]]></Source></Method></Methods></SourceCode>"
            + "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>AccountNum</Name></AxTableField></Fields></AxTable>");
        Write("ContosoBase", "AxForm", "ContosoForm",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoForm</Name>"
            + "<DataSources><AxFormDataSource xmlns=\"\"><Name>ContosoTable</Name><Table>ContosoTable</Table></AxFormDataSource></DataSources><Design /></AxForm>");

        Class("ContosoBase", "ContosoOrphan", "public class ContosoOrphan extends ContosoNotIndexed\n{\n}");
        Class("ContosoBase", "ContosoNoted", "public class ContosoNoted\n{\n}",
            ("calc", "public int calc(int _count)\n{\n    return 0;\n}"),
            ("wide", "#define.Width(35)\npublic str wide(int _a = strLen(''),\n                str _b = '')\n{\n    return '';\n}"),
            ("grown", "public void grown(int _a,\n                  int _b)\n{\n}"),
            ("retired", "[SysObsolete('Pass 1, true for the new way', false)]\npublic void retired()\n{\n}"));

        // The extension model, written against the old base.
        Class("ContosoExt", "ContosoOrphan_Extension", "[ExtensionOf(classStr(ContosoOrphan))]\nfinal class ContosoOrphan_Extension\n{\n}",
            ("inherited", "public void inherited()\n{\n    next inherited();\n}"));
        Class("ContosoExt", "ContosoNoted_Extension", "[ExtensionOf(classStr(ContosoNoted))]\nfinal class ContosoNoted_Extension\n{\n}",
            ("calc", "/// <summary>Wraps calc() {see the base}.</summary>\npublic int calc(int _count)\n{\n    return next calc(_count);\n}"),
            ("wide", "public str wide(int _a, str _b)\n{\n    return next wide(_a, _b);\n}"),
            ("grown", "public void grown(int _a)\n{\n    next grown(_a);\n}"),
            ("retired", "public void retired()\n{\n    next retired();\n}"));
        // A class shares the form's name; the delegate is the form's. The entity's is read from its file.
        Class("ContosoBase", "ContosoDelegateForm", "public class ContosoDelegateForm\n{\n}");
        Write("ContosoBase", "AxForm", "ContosoDelegateForm",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoDelegateForm</Name>"
            + "<SourceCode><Methods><Method><Name>picked</Name><Source><![CDATA[\n    delegate void picked()\n    {\n    }\n]]></Source></Method></Methods></SourceCode><Design /></AxForm>");
        Write("ContosoBase", "AxDataEntityView", "ContosoDelegateEntity",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoDelegateEntity</Name>"
            + "<SourceCode><Methods><Method><Name>loaded</Name><Source><![CDATA[\n    delegate void loaded()\n    {\n    }\n]]></Source></Method></Methods></SourceCode></AxDataEntityView>");
        Class("ContosoExt", "ContosoDelegateHandlers", "public final class ContosoDelegateHandlers\n{\n}",
            ("onPicked", "[SubscribesTo(formStr(ContosoDelegateForm), delegateStr(ContosoDelegateForm, picked))]\npublic static void onPicked()\n{\n}"),
            ("onUnpicked", "[SubscribesTo(formStr(ContosoDelegateForm), delegateStr(ContosoDelegateForm, unpicked))]\npublic static void onUnpicked()\n{\n}"),
            ("onLoaded", "[SubscribesTo(tableStr(ContosoDelegateEntity), delegateStr(ContosoDelegateEntity, loaded))]\npublic static void onLoaded()\n{\n}"));
        Class("ContosoExt", "ContosoCombined_Extension", "[ContosoMark, ExtensionOf(classStr(ContosoGoneToo))]\nfinal class ContosoCombined_Extension\n{\n}",
            ("go", "public void go()\n{\n    next go();\n}"));
        Class("ContosoExt", "ContosoFormAddedDs_Extension", "[ExtensionOf(formDataSourceStr(ContosoForm, ContosoAddedDs))]\nfinal class ContosoFormAddedDs_Extension\n{\n}",
            ("init", "public void init()\n{\n    next init();\n}"));
        Write("ContosoExt", "AxFormExtension", "ContosoForm.ContosoExt",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxFormExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoForm.ContosoExt</Name>"
            + "<DataSources><AxFormDataSource xmlns=\"\"><Name>ContosoAddedDs</Name><Table>ContosoTable</Table></AxFormDataSource></DataSources></AxFormExtension>");
        Class("ContosoExt", "ContosoProcessor_Extension", "[ExtensionOf(classStr(ContosoProcessor))]\nfinal class ContosoProcessor_Extension\n{\n}",
            ("run", "public void run(int _count)\n{\n    next run(_count);\n}"),
            ("locked", "public void locked()\n{\n    next locked();\n}"),
            ("sealedOp", "public void sealedOp()\n{\n    next sealedOp();\n}"),
            ("openSealedOp", "public void openSealedOp()\n{\n    next openSealedOp();\n}"),
            ("oldOp", "public void oldOp()\n{\n    next oldOp();\n}"),
            ("process", "public void process(str _text)\n{\n    next process(_text);\n}"),
            ("removedOp", "public void removedOp()\n{\n    next removedOp();\n}"),
            ("contosoHelper", "public void contosoHelper()\n{\n    // next contosoHelper(); in a comment is not a wrapper\n}"));
        Class("ContosoExt", "ContosoChild_Extension", "[ExtensionOf(classStr(ContosoChild))]\nfinal class ContosoChild_Extension\n{\n}",
            ("run", "public void run(int _count)\n{\n    next run(_count);\n}"));
        Class("ContosoExt", "ContosoRemoved_Extension", "[ExtensionOf(classStr(ContosoRemoved))]\nfinal class ContosoRemoved_Extension\n{\n}",
            ("go", "public void go()\n{\n    next go();\n}"));
        Class("ContosoExt", "ContosoTable_Extension", "[ExtensionOf(tableStr(ContosoTable))]\nfinal class ContosoTable_Extension\n{\n}",
            ("contosoCheck", "public boolean contosoCheck(str _value, boolean _strict)\n{\n    return next contosoCheck(_value, _strict);\n}"),
            ("validateWrite", "public boolean validateWrite()\n{\n    return next validateWrite();\n}"));
        Class("ContosoExt", "ContosoFormDs_Extension", "[ExtensionOf(formDataSourceStr(ContosoForm, ContosoGoneDs))]\nfinal class ContosoFormDs_Extension\n{\n}",
            ("init", "public void init()\n{\n    next init();\n}"));
        Class("ContosoExt", "ContosoHandlers", "public final class ContosoHandlers\n{\n}",
            ("onNotify", "[SubscribesTo(classStr(ContosoProcessor), delegateStr(ContosoProcessor, notify))]\npublic static void onNotify()\n{\n}"),
            ("onRemoved", "[SubscribesTo(classStr(ContosoProcessor), delegateStr(ContosoProcessor, removedDelegate))]\npublic static void onRemoved()\n{\n}"),
            ("afterLocked", "[PostHandlerFor(classStr(ContosoProcessor), methodStr(ContosoProcessor, locked))]\npublic static void afterLocked(XppPrePostArgs _args)\n{\n}"),
            ("afterRun", "[PostHandlerFor(classStr(ContosoProcessor), methodStr(ContosoProcessor, run))]\npublic static void afterRun(XppPrePostArgs _args)\n{\n}"),
            ("beforeLockedCased", "[PreHandlerfor(classStr(ContosoProcessor), methodStr(ContosoProcessor, locked))]\npublic static void beforeLockedCased(XppPrePostArgs _args)\n{\n}"),
            ("beforeGoneForm", "[PreHandlerFor(formStr(ContosoGoneForm), formMethodStr(ContosoGoneForm, init))]\npublic static void beforeGoneForm(XppPrePostArgs _args)\n{\n}"),
            ("onGoneForm", "[FormEventHandler(formStr(ContosoGoneForm), FormEventType::Initialized)]\npublic static void onGoneForm(xFormRun _sender, FormEventArgs _e)\n{\n}"),
            ("onInserted", "[DataEventHandler(tableStr(ContosoTable), DataEventType::Inserted)]\npublic static void onInserted(Common _sender, DataEventArgs _e)\n{\n}"),
            ("onNotifyLower", "[SubscribesTo(classStr(contosoProcessor), delegateStr(contosoProcessor, notify))]\npublic static void onNotifyLower()\n{\n}"),
            ("onUserInfo", "[DataEventHandler(tableStr(UserInfo), DataEventType::Inserted)]\npublic static void onUserInfo(Common _sender, DataEventArgs _e)\n{\n}"));
        Write("ContosoExt", "AxTableExtension", "ContosoTable.ContosoExt",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxTableExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTable.ContosoExt</Name>"
            + "<Fields><AxTableField i:type=\"AxTableFieldString\"><Name>AccountNum</Name></AxTableField>"
            + "<AxTableField i:type=\"AxTableFieldString\"><Name>ContosoNote</Name></AxTableField></Fields></AxTableExtension>");
        Write("ContosoExt", "AxTableExtension", "ContosoGoneTable.ContosoExt",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxTableExtension xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoGoneTable.ContosoExt</Name></AxTableExtension>");

        var repo = new MetadataRepository(DbPath);
        repo.EnsureSchema();
        Apply(repo, "ContosoBase", []);
        Apply(repo, "ContosoExt", ["ContosoBase"]);
    }

    private void Apply(MetadataRepository repo, string model, string[] dependsOn)
    {
        var dir = Path.Combine(_root, model, model);
        Directory.CreateDirectory(dir);
        var batch = new MetadataExtractor().ExtractModel(dir, model, [], isCustom: true) with { Dependencies = dependsOn };
        repo.ApplyExtract(batch, sourceFingerprint: "fp-" + model);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(DbPath);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private void Write(string model, string folder, string name, string xml)
    {
        var dir = Path.Combine(_root, model, model, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), xml);
    }

    private void Class(string model, string name, string declaration, params (string Name, string Source)[] methods)
    {
        var body = string.Concat(methods.Select(m => $"<Method><Name>{m.Name}</Name><Source><![CDATA[\n{m.Source}\n]]></Source></Method>"));
        Write(model, "AxClass", name,
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[\n{declaration}\n]]></Declaration><Methods>{body}</Methods></SourceCode></AxClass>");
    }

    private (ToolResult<object> Result, JsonElement Data) Run(string model = "ContosoExt")
    {
        var result = ExtensionHealthAnalysis.Run(new MetadataRepository(DbPath), model, limit: 0);
        Assert.True(result.Ok, result.Error?.Message);
        return (result, JsonSerializer.SerializeToElement(result.Data, D365Json.Options));
    }

    private static (string Rule, string Severity, string Subject)[] Findings(JsonElement data) =>
        data.GetProperty("findings").EnumerateArray()
            .Select(f => (f.GetProperty("rule").GetString()!, f.GetProperty("severity").GetString()!, f.GetProperty("subject").GetString()!))
            .ToArray();

    private static string? RuleFor(JsonElement data, string subject) =>
        Findings(data).Where(f => f.Subject == subject).Select(f => f.Rule).FirstOrDefault();

    [Fact]
    public void A_wrapper_of_a_method_that_still_exists_is_healthy()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoProcessor_Extension.run"));
        Assert.Null(RuleFor(data, "ContosoProcessor_Extension.openSealedOp"));
        Assert.Null(RuleFor(data, "ContosoChild_Extension.run"));
    }

    [Fact]
    public void A_method_that_is_not_a_wrapper_is_not_checked()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoProcessor_Extension.contosoHelper"));
    }

    [Fact]
    public void A_wrapped_method_the_base_no_longer_declares_is_an_error()
    {
        var (_, data) = Run();
        Assert.Contains(("method-missing", "error", "ContosoProcessor_Extension.removedOp"), Findings(data));
    }

    [Fact]
    public void Hookable_false_and_final_stop_the_wrapper()
    {
        var (_, data) = Run();
        Assert.Contains(("not-wrappable", "error", "ContosoProcessor_Extension.locked"), Findings(data));
        Assert.Contains(("not-wrappable", "error", "ContosoProcessor_Extension.sealedOp"), Findings(data));
    }

    [Fact]
    public void A_wrapped_obsolete_method_is_a_warning_with_its_message()
    {
        var (_, data) = Run();
        var finding = data.GetProperty("findings").EnumerateArray()
            .Single(f => f.GetProperty("subject").GetString() == "ContosoProcessor_Extension.oldOp");
        Assert.Equal("target-obsolete", finding.GetProperty("rule").GetString());
        Assert.Equal("warning", finding.GetProperty("severity").GetString());
        Assert.Contains("Use run instead", finding.GetProperty("message").GetString());
    }

    [Fact]
    public void A_changed_signature_is_a_mismatch_and_a_default_value_is_not()
    {
        var (_, data) = Run();
        Assert.Contains(("signature-mismatch", "error", "ContosoProcessor_Extension.process"), Findings(data));
        Assert.Contains(("signature-mismatch", "error", "ContosoTable_Extension.contosoCheck"), Findings(data));
        Assert.Null(RuleFor(data, "ContosoTable_Extension.validateWrite"));
    }

    [Fact]
    public void Missing_targets_classes_and_data_sources_are_errors()
    {
        var (_, data) = Run();
        Assert.Contains(("target-missing", "error", "ContosoRemoved_Extension"), Findings(data));
        Assert.Contains(("datasource-missing", "error", "ContosoFormDs_Extension"), Findings(data));
    }

    [Fact]
    public void Handlers_of_removed_delegates_forms_and_unhookable_methods_are_errors()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoHandlers.onNotify"));
        Assert.Null(RuleFor(data, "ContosoHandlers.afterRun"));
        Assert.Null(RuleFor(data, "ContosoHandlers.onInserted"));
        Assert.Equal("delegate-missing", RuleFor(data, "ContosoHandlers.onRemoved"));
        Assert.Equal("not-hookable", RuleFor(data, "ContosoHandlers.afterLocked"));
        Assert.Equal("source-missing", RuleFor(data, "ContosoHandlers.onGoneForm"));
    }

    [Fact]
    public void Table_extensions_of_a_missing_table_and_fields_now_in_the_base_are_errors()
    {
        var (_, data) = Run();
        Assert.Contains(("target-missing", "error", "ContosoGoneTable.ContosoExt"), Findings(data));
        Assert.Contains(("field-now-in-base", "error", "ContosoTable.ContosoExt.AccountNum"), Findings(data));
        Assert.Null(RuleFor(data, "ContosoTable.ContosoExt.ContosoNote"));
    }

    [Fact]
    public void Errors_sort_first_and_the_summary_counts_them()
    {
        var (_, data) = Run();
        var severities = Findings(data).Select(f => f.Severity).ToArray();
        Assert.Equal(severities.OrderBy(s => s == "error" ? 0 : 1), severities);
        Assert.Equal(severities.Count(s => s == "error"), data.GetProperty("summary").GetProperty("errors").GetInt32());
    }

    [Fact]
    public void A_dependency_the_index_does_not_hold_turns_missing_targets_into_warnings()
    {
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO ModelDependencies (ModelId, Target) SELECT ModelId, 'ContosoElsewhere' FROM Models WHERE Name = 'ContosoExt'";
            cmd.ExecuteNonQuery();
        }
        SqlitePool.ReleaseFor(DbPath);
        var (result, data) = Run();
        Assert.Contains(result.Warnings!, w => w.Contains("ContosoElsewhere", StringComparison.Ordinal));
        Assert.Contains(("target-missing", "warning", "ContosoRemoved_Extension"), Findings(data));
    }

    [Fact]
    public void Without_a_descriptor_or_dependency_rows_a_missing_target_is_a_warning()
    {
        // What `index extract` leaves: no ModelDependencies rows at all.
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM ModelDependencies";
            cmd.ExecuteNonQuery();
        }
        SqlitePool.ReleaseFor(DbPath);
        var (result, data) = Run();
        Assert.Contains(result.Warnings!, w => w.Contains("is not known", StringComparison.Ordinal));
        Assert.Contains(("target-missing", "warning", "ContosoRemoved_Extension"), Findings(data));

        // With a descriptor the missing model is named instead.
        var folder = Directory.CreateDirectory(Path.Combine(_root, "ContosoExt", "Descriptor")).FullName;
        File.WriteAllText(Path.Combine(folder, "ContosoExt.xml"),
            "<AxModelInfo><ModelModule>ContosoExt</ModelModule><ModuleReferences xmlns:d2p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\">"
            + "<d2p1:string>ContosoBase</d2p1:string><d2p1:string>ContosoFar</d2p1:string></ModuleReferences><Name>ContosoExt</Name></AxModelInfo>");
        (result, data) = Run();
        Assert.Contains(result.Warnings!, w => w.Contains("depends on ContosoFar,", StringComparison.Ordinal));
        Assert.Contains(("target-missing", "warning", "ContosoRemoved_Extension"), Findings(data));
    }

    [Fact]
    public void A_wrapper_whose_base_class_is_not_indexed_is_unverified_not_healthy()
    {
        var (result, data) = Run();
        Assert.Contains("ContosoOrphan_Extension.inherited -> ContosoOrphan.inherited",
            data.GetProperty("unverified").EnumerateArray().Select(u => u.GetString()));
        Assert.Contains(result.Warnings!, w => w.Contains("could not be judged", StringComparison.Ordinal));
    }

    [Fact]
    public void A_doc_comment_naming_the_method_is_not_its_signature()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoNoted_Extension.calc"));
    }

    [Fact]
    public void A_header_over_several_lines_or_after_a_macro_is_compared_whole()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoNoted_Extension.wide"));
        Assert.Equal("signature-mismatch", RuleFor(data, "ContosoNoted_Extension.grown"));
    }

    [Fact]
    public void Delegates_of_forms_and_data_entities_are_looked_up_in_their_source()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoDelegateHandlers.onPicked"));
        Assert.Null(RuleFor(data, "ContosoDelegateHandlers.onLoaded"));
        Assert.Equal("delegate-missing", RuleFor(data, "ContosoDelegateHandlers.onUnpicked"));
    }

    [Fact]
    public void True_inside_the_obsolete_message_is_not_the_error_flag()
    {
        var (_, data) = Run();
        Assert.Contains(("target-obsolete", "warning", "ContosoNoted_Extension.retired"), Findings(data));
    }

    [Fact]
    public void ExtensionOf_after_another_attribute_and_handlers_in_any_case_are_checked()
    {
        var (_, data) = Run();
        Assert.Equal("target-missing", RuleFor(data, "ContosoCombined_Extension"));
        Assert.Equal("not-hookable", RuleFor(data, "ContosoHandlers.beforeLockedCased"));
        Assert.Equal("source-missing", RuleFor(data, "ContosoHandlers.beforeGoneForm"));
    }

    [Fact]
    public void A_data_source_a_form_extension_adds_is_not_missing()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoFormAddedDs_Extension"));
    }

    [Fact]
    public void A_missing_model_is_refused_with_a_hint()
    {
        var result = ExtensionHealthAnalysis.Run(new MetadataRepository(DbPath), null);
        Assert.False(result.Ok);
        Assert.Contains("--model", result.Error!.Hint);
    }

    [Fact]
    public void Names_match_without_case_and_kernel_objects_are_not_missing()
    {
        var (_, data) = Run();
        Assert.Null(RuleFor(data, "ContosoHandlers.onNotifyLower"));
        Assert.Null(RuleFor(data, "ContosoHandlers.onUserInfo"));
    }
}
