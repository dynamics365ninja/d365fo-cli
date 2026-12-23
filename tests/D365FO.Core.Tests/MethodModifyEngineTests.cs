using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Issue #112: structured method-level modify via D365FO.Bridge. Exercises
/// <see cref="MethodModifyEngine.ModifyCore"/> against a fake bridge (no real
/// process spawned) so the read → structured-replace → validate → write
/// sequence is verified without a D365FO VM.
/// </summary>
public sealed class MethodModifyEngineTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"methodmodify-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public MethodModifyEngineTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        var batch = new ExtractBatch(
            Model: "ApplicationSuite",
            Publisher: "Microsoft",
            Layer: "app",
            IsCustom: false,
            Tables: Array.Empty<ExtractedTable>(),
            Classes: new[]
            {
                new ExtractedClass("CustBalance", null, false, false, "x", new[]
                {
                    new ExtractedMethod("calc", "real calc()", "real", false),
                }),
            },
            Edts: Array.Empty<ExtractedEdt>(),
            Enums: Array.Empty<ExtractedEnum>(),
            MenuItems: Array.Empty<ExtractedMenuItem>(),
            CocExtensions: Array.Empty<ExtractedCoc>(),
            Labels: Array.Empty<ExtractedLabel>());
        _repo.ApplyExtract(batch);
        // `modify method` changes an object in place only when the object's own model is custom,
        // so the tests that replace a method use ContosoBalance of ContosoCustom. CustBalance stays
        // in ApplicationSuite for the tests that check the refusal.
        _repo.ApplyExtract(ExtractBatch.Empty(CustomModel) with
        {
            IsCustom = true,
            Classes = new[]
            {
                new ExtractedClass("ContosoBalance", null, false, false, "x", new[]
                {
                    new ExtractedMethod("calc", "real calc()", "real", false),
                }),
            },
        });
    }

    private const string CustomModel = "ContosoCustom";

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) { try { File.Delete(p); } catch { } }
        }
    }

    private const string ClassXmlWithMethod =
        "<AxClass><Name>CustBalance</Name><SourceCode><Methods>" +
        "<Method><Name>calc</Name><Source><![CDATA[\n    real calc()\n    {\n        return 1;\n    }\n]]></Source></Method>" +
        "</Methods></SourceCode></AxClass>";

    [Fact]
    public async Task Modify_replaces_method_source_and_writes_back_through_bridge()
    {
        JsonObject? capturedUpdateArgs = null;
        using var harness = FakeBridge.Create(request =>
        {
            var method = (string?)request["method"];
            if (method == "readObjectXml")
            {
                return Response(request, new JsonObject { ["ok"] = true, ["xml"] = ClassXmlWithMethod });
            }
            if (method == "updateObject")
            {
                capturedUpdateArgs = (JsonObject?)request["params"];
                return Response(request, new JsonObject { ["ok"] = true });
            }
            throw new InvalidOperationException("unexpected method: " + method);
        });

        var req = new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel);
        var result = MethodModifyEngine.ModifyCore(req, _repo, harness.Client);

        Assert.True(result.Ok);
        Assert.NotNull(capturedUpdateArgs);
        Assert.Equal(CustomModel, (string?)capturedUpdateArgs!["model"]);
        // The whole method, not just the statements: the signature and braces survive (#231).
        Assert.Equal("\n    real calc()\n    {\n        return 2;\n    }\n",
            WrittenSource(capturedUpdateArgs["xml"]!.GetValue<string>(), "calc"));
    }

    [Theory]
    [InlineData("return Regex::IsMatch('a', 'b') ? 1 : 2;")]
    [InlineData("return ContosoBalance::Limit;")]
    public void The_objects_imports_and_constants_are_in_scope_of_an_edited_or_added_method(string body)
    {
        const string xml =
            "<AxClass><Name>ContosoBalance</Name><SourceCode><Declaration><![CDATA[\nusing System.Text.RegularExpressions;\n" +
            "class ContosoBalance\n{\n    const real Limit = 5;\n}\n]]></Declaration><Methods>" +
            "<Method><Name>calc</Name><Source><![CDATA[\n    real calc()\n    {\n        return 1;\n    }\n]]></Source></Method>" +
            "</Methods></SourceCode></AxClass>";
        using var harness = FakeBridge.Create(request => (string?)request["method"] == "readObjectXml"
            ? Response(request, new JsonObject { ["ok"] = true, ["xml"] = xml })
            : Response(request, new JsonObject { ["ok"] = true }));
        var journal = Path.Combine(Path.GetTempPath(), $"methodscope-{Guid.NewGuid():N}", "index.sqlite");

        var modified = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", body, Model: CustomModel), _repo, harness.Client, journal);
        Assert.True(modified.Ok, modified.Error?.Message);

        var added = MethodModifyEngine.AddCore(
            new MethodModifyEngine.AddRequest("class", "ContosoBalance", "other", $"real other()\n{{\n    {body}\n}}", Model: CustomModel), _repo, harness.Client, journal);
        Assert.True(added.Ok, added.Error?.Message);
        Directory.Delete(Path.GetDirectoryName(journal)!, recursive: true);
    }

    [Fact]
    public void Modify_unknown_method_fails_METHOD_NOT_FOUND_with_known_methods_hint()
    {
        using var harness = FakeBridge.Create(request =>
            Response(request, new JsonObject { ["ok"] = true, ["xml"] = ClassXmlWithMethod }));

        var req = new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "doesNotExist", "return 2;", Model: CustomModel);
        var result = MethodModifyEngine.ModifyCore(req, _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.MethodNotFound, result.Error!.Code);
        Assert.Contains("calc", result.Error.Hint);
    }

    [Fact]
    public void Modify_unsupported_kind_fails_BAD_INPUT_without_calling_bridge()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var req = new MethodModifyEngine.ModifyRequest("enum", "SomeEnum", "x", "y");
        var result = MethodModifyEngine.ModifyCore(req, _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void Modify_unresolvable_model_fails_before_touching_bridge()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var req = new MethodModifyEngine.ModifyRequest("class", "NoSuchClassInIndex", "calc", "return 2;");
        var result = MethodModifyEngine.ModifyCore(req, _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ClassNotFound, result.Error!.Code);
    }

    [Fact]
    public void Modify_bridge_read_failure_surfaces_as_failure()
    {
        using var harness = FakeBridge.Create(request =>
            Response(request, new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND", ["message"] = "no such object" }));

        var req = new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel);
        var result = MethodModifyEngine.ModifyCore(req, _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ClassNotFound, result.Error!.Code);
    }

    [Fact]
    public void LocateMethodsContainer_finds_table_shape_direct_child()
    {
        var doc = System.Xml.Linq.XDocument.Parse("<AxTable><Methods><Method><Name>m</Name></Method></Methods></AxTable>");
        var container = MethodModifyEngine.LocateMethodsContainer(doc.Root);
        Assert.NotNull(container);
        Assert.Equal("Methods", container!.Name.LocalName);
    }

    [Fact]
    public void LocateMethodsContainer_ignores_nested_datasource_methods()
    {
        var doc = System.Xml.Linq.XDocument.Parse(
            "<AxForm><SourceCode><DataSources><DataSource><Methods><Method><Name>m</Name></Method></Methods></DataSource></DataSources></SourceCode></AxForm>");
        var container = MethodModifyEngine.LocateMethodsContainer(doc.Root);
        Assert.Null(container);
    }

    // ---- issue #231: --body is the statements between the braces, not the whole <Source> ----

    private const string DocumentedClassXml =
        "<AxClass><Name>CustBalance</Name><SourceCode><Methods>" +
        "<Method><Name>calc</Name><Source><![CDATA[\n" +
        "    /// <summary>\n" +
        "    /// Calculates the balance. Not { a brace that counts.\n" +
        "    /// </summary>\n" +
        "    [Hookable(false)]\n" +
        "    public real calc()\n" +
        "    {\n" +
        "        return 1;\n" +
        "    }\n" +
        "]]></Source></Method>" +
        "</Methods></SourceCode></AxClass>";

    private (ToolResult<object> Result, string? WrittenXml, bool WriteCalled) RunModify(
        string classXml, MethodModifyEngine.ModifyRequest request)
    {
        string? written = null;
        var writeCalled = false;
        using var harness = FakeBridge.Create(r =>
        {
            var method = (string?)r["method"];
            if (method == "readObjectXml")
                return Response(r, new JsonObject { ["ok"] = true, ["xml"] = classXml });
            if (method == "updateObject")
            {
                writeCalled = true;
                written = (string?)((JsonObject?)r["params"])!["xml"];
                return Response(r, new JsonObject { ["ok"] = true });
            }
            throw new InvalidOperationException("unexpected method: " + method);
        });

        var journal = Path.Combine(Path.GetTempPath(), $"methodmodify-journal-{Guid.NewGuid():N}.sqlite");
        var result = MethodModifyEngine.ModifyCore(request, _repo, harness.Client, journal);
        return (result, written, writeCalled);
    }

    private static string WrittenSource(string xml, string method) =>
        System.Xml.Linq.XDocument.Parse(xml).Descendants("Method")
            .Single(m => (string?)m.Element("Name") == method).Element("Source")!.Value;

    [Fact]
    public void Body_replaced_inside_braces_keeps_doc_comment_attributes_and_signature()
    {
        var (result, xml, _) = RunModify(DocumentedClassXml,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "real x = 2;\nreturn x;", Model: CustomModel));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(
            "\n" +
            "    /// <summary>\n" +
            "    /// Calculates the balance. Not { a brace that counts.\n" +
            "    /// </summary>\n" +
            "    [Hookable(false)]\n" +
            "    public real calc()\n" +
            "    {\n" +
            "        real x = 2;\n" +
            "        return x;\n" +
            "    }\n",
            WrittenSource(xml!, "calc"));
    }

    [Fact]
    public void Body_with_braces_in_strings_and_comments_of_the_old_body_replaces_the_whole_old_body()
    {
        const string xmlWithTrickyBody =
            "<AxClass><Name>CustBalance</Name><SourceCode><Methods>" +
            "<Method><Name>calc</Name><Source><![CDATA[\n" +
            "    public real calc()\n" +
            "    {\n" +
            "        str s = \"}\"; // }\n" +
            "        /* { */\n" +
            "        if (s == '{')\n" +
            "        {\n" +
            "            return 0;\n" +
            "        }\n" +
            "        return 1;\n" +
            "    }\n" +
            "]]></Source></Method>" +
            "</Methods></SourceCode></AxClass>";

        var (result, xml, _) = RunModify(xmlWithTrickyBody,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("\n    public real calc()\n    {\n        return 2;\n    }\n", WrittenSource(xml!, "calc"));
    }

    [Theory]
    [InlineData("public real calc()\n{\n    return 2;\n}")]
    [InlineData("/// <summary>x</summary>\nreturn 2;")]
    [InlineData("[Hookable(false)]\npublic real calc()\n{\n    return 2;\n}")]
    [InlineData("real calculate()\n{\n    return 2;\n}")]
    public void Full_declaration_passed_as_body_is_refused_before_the_bridge_is_touched(string body)
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", body, Model: CustomModel),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("--source", result.Error.Hint);
    }

    [Theory]
    [InlineData("[a, b] = conFunc();\nreturn a;")]
    [InlineData("if (x)\n{\n    return 2;\n}\nreturn 1;")]
    [InlineData("while select custTable where custTable.AccountNum == x\n{\n    i++;\n}\nreturn i;")]
    [InlineData("void helper()\n{\n}\nhelper();\nreturn 1;")]
    public void Statements_that_open_a_block_are_not_mistaken_for_a_declaration(string body)
    {
        Assert.Null(MethodSourceSplicer.RefuseDeclarationAsBody(body, "calc"));
    }

    [Fact]
    public void Body_is_spliced_into_a_method_whose_signature_uses_a_macro()
    {
        var classXml = "<AxClass><Name>CustBalance</Name><SourceCode><Methods>" +
                       "<Method><Name>calc</Name><Source><![CDATA[\n    public real calc(int _max = #MaxRows)\n    {\n        return 1;\n    }\n]]></Source></Method>" +
                       "</Methods></SourceCode></AxClass>";

        var (result, written, writeCalled) = RunModify(classXml,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(writeCalled);
        Assert.Contains("public real calc(int _max = #MaxRows)\n    {\n        return 2;\n    }", written!.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("    abstract real calc()\n    {\n    }\n", "abstract")]
    [InlineData("    delegate void calc(real _x)\n    {\n    }\n", "delegate")]
    [InlineData("    public real calc()\n", "no braces")]
    [InlineData("    #ParmMethod(calc)\n", "macro")]
    public void Method_without_a_body_is_refused_and_nothing_is_written(string source, string why)
    {
        var classXml = "<AxClass><Name>CustBalance</Name><SourceCode><Methods>" +
                       "<Method><Name>calc</Name><Source><![CDATA[\n" + source + "]]></Source></Method>" +
                       "</Methods></SourceCode></AxClass>";

        var (result, _, writeCalled) = RunModify(classXml,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel));

        Assert.False(result.Ok, why);
        Assert.False(writeCalled, why);
        Assert.Contains(result.Error!.Code, new[] { D365FoErrorCodes.BadInput, MethodSourceSplicer.BodyNotFound });
    }

    [Theory]
    [InlineData("<IsInterface>Yes</IsInterface><SourceCode>")]
    [InlineData("<SourceCode><Declaration><![CDATA[\n/// A { brace\npublic interface CustBalance\n{\n}\n]]></Declaration>")]
    public void Interface_method_is_refused_and_nothing_is_written(string interfaceMarker)
    {
        var interfaceXml =
            "<AxClass><Name>CustBalance</Name>" + interfaceMarker + "<Methods>" +
            "<Method><Name>calc</Name><Source><![CDATA[\n    public real calc()\n    {\n    }\n]]></Source></Method>" +
            "</Methods></SourceCode></AxClass>";

        var (result, _, writeCalled) = RunModify(interfaceXml,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel));

        Assert.False(result.Ok);
        Assert.False(writeCalled);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void Source_replaces_the_whole_method_including_its_signature()
    {
        const string source = "    public real calc(real _factor = 1)\n    {\n        return 2 * _factor;\n    }\n";
        var (result, xml, _) = RunModify(DocumentedClassXml,
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", null, Model: CustomModel, NewSource: source));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(source, WrittenSource(xml!, "calc"));
    }

    [Theory]
    [InlineData("    public real other()\n    {\n        return 2;\n    }\n", "declares 'other'")]
    [InlineData("return 2;", "declares no method")]
    [InlineData("    void calc() { }\n    void more() { }\n", "declares 2 methods")]
    public void Source_that_is_not_exactly_this_method_is_refused(string source, string message)
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", null, Model: CustomModel, NewSource: source),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains(message, result.Error.Message);
    }

    [Fact]
    public void Body_and_source_together_are_refused()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "ContosoBalance", "calc", "return 2;", Model: CustomModel,
                NewSource: "real calc() { return 2; }"),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    // ---- OData actions ----

    private static (string? Source, ToolResult<object>? Failure) PlanAction(string source, params string[] collections)
    {
        var (add, failure) = MethodModifyEngine.PlanODataAction(
            new MethodModifyEngine.ODataActionRequest("ContosoTableEntity", "DoIt", source, collections), null);
        return (add?.Source, failure);
    }

    [Theory]
    [InlineData("public void doIt()\n{\n}", "[SysODataActionAttribute(\"DoIt\", true)]\npublic void doIt()\n{\n}")]
    [InlineData("public static void doIt()\n{\n}", "[SysODataActionAttribute(\"DoIt\", false)]\npublic static void doIt()\n{\n}")]
    [InlineData("    /// <summary>static [x]</summary>\r\n    public void doIt()\r\n    {\r\n    }",
        "    /// <summary>static [x]</summary>\r\n    [SysODataActionAttribute(\"DoIt\", true)]\r\n    public void doIt()\r\n    {\r\n    }")]
    [InlineData("[Hookable(false)]\npublic void doIt()\n{\n}", "[SysODataActionAttribute(\"DoIt\", true),\n Hookable(false)]\npublic void doIt()\n{\n}")]
    public void OData_action_attribute_follows_the_signature(string source, string expected)
        => Assert.Equal(expected, PlanAction(source).Source);

    [Fact]
    public void OData_action_collections_get_their_element_type()
    {
        var (source, failure) = PlanAction("public static List doIt(Array _ids, Set _lines, str _x)\n{\n}",
            "RETURN=string", "_IDS=int64", "_lines = Record : FmVehicle");

        Assert.Null(failure);
        Assert.StartsWith("[SysODataActionAttribute(\"DoIt\", false),\n SysODataCollectionAttribute(\"return\", Types::String),\n " +
            "SysODataCollectionAttribute(\"_ids\", Types::Int64),\n SysODataCollectionAttribute(\"_lines\", Types::Record, \"FmVehicle\")]\npublic static List", source);
    }

    [Theory]
    [InlineData("void doIt()\n{\n}", "", "not public")]
    [InlineData("private void doIt()\n{\n}", "", "not public")]
    [InlineData("[SysODataAction('X', true)]\npublic void doIt()\n{\n}", "", "already has an OData attribute")]
    [InlineData("public List doIt(Set _ids)\n{\n}", "return=String", "_ids (Set)")]
    [InlineData("public void doIt(str _x)\n{\n}", "_x=String", "not a List, Set or Array")]
    [InlineData("public List doIt()\n{\n}", "return=Text", "not an element type")]
    [InlineData("public List doIt()\n{\n}", "return=Record", "needs the name")]
    [InlineData("public List doIt()\n{\n}", "String", "not a collection type")]
    [InlineData("public void a()\n{\n}\npublic void b()\n{\n}", "", "")]
    [InlineData("return 1;", "", "")]
    [InlineData("", "", "")]
    public void OData_action_that_cannot_work_is_refused(string source, string collection, string message)
    {
        var (_, failure) = PlanAction(source, collection.Length == 0 ? [] : [collection]);
        Assert.Equal(D365FoErrorCodes.BadInput, failure!.Error!.Code);
        Assert.Contains(message, failure.Error.Message);
    }

    [Fact]
    public void OData_record_collection_asks_for_the_AOT_name()
    {
        // SysODataCollectionAttribute looks the name up with tableName2Id and throws on a public name.
        var (_, failure) = PlanAction("public List doIt()\n{\n}", ["return=Record"]);
        Assert.Contains("AOT name of the entity", failure!.Error!.Hint);
    }

    [Theory]
    [InlineData("ContosoTableEntity.Extension")]
    [InlineData("ContosoHelper")]   // a class, as an extension class of an entity is
    public void OData_action_on_an_extension_is_refused(string target)
    {
        SeedCustomModel();
        var (add, failure) = MethodModifyEngine.PlanODataAction(
            new MethodModifyEngine.ODataActionRequest(target, "DoIt", "public void doIt()\n{\n}"), _repo);
        Assert.Null(add);
        Assert.Contains("extension", failure!.Error!.Hint);
    }

    [Fact]
    public void OData_action_is_written_once_and_names_what_is_left_to_do()
    {
        SeedCustomModel();
        MethodModifyEngine.AddRequest Plan(string method, string action) => MethodModifyEngine.PlanODataAction(
            new MethodModifyEngine.ODataActionRequest("ContosoTableEntity", action, $"public str {method}()\n{{\n    return '';\n}}"), _repo).Request!;

        var (result, xml, journal) = RunAdd(EntityWithoutMethodsXml, Plan("doIt", "DoIt"));

        Assert.True(result.Ok, result.Error?.Message);
        var action = Assert.Single(D365FO.Core.Scaffolding.EntityMethodGrants.Find(System.Xml.Linq.XElement.Parse(xml!)));
        Assert.Equal(("doIt", "DoIt"), (action.Method, action.ActionName));
        var data = System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("odataAction");
        Assert.Equal("record", data.GetProperty("boundTo").GetString());
        Assert.Contains(result.Warnings!, w => w.Contains("add-entity-method-grant <PRIVILEGE> ContosoTableEntity doIt"));
        Assert.Contains(result.Warnings!, w => w.StartsWith("ENTITY_NOT_PUBLIC", StringComparison.Ordinal));
        Assert.StartsWith("modify add-odata-action", Assert.Single(D365FO.Core.Journal.ModificationJournal.ForIndex(journal).List(10)).Command);

        // The same action name on another method, against the entity as it now is.
        var (second, rewritten, _) = RunAdd(xml!.Replace("</Name>", "</Name><IsPublic>Yes</IsPublic>", StringComparison.Ordinal), Plan("other", "doit"));
        Assert.Equal(D365FoErrorCodes.AlreadyExists, second.Error!.Code);
        Assert.Null(rewritten);
    }

    // ---- issue #256: add a new method to an existing object ----

    private const string CustomClassXml =
        "<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoHelper</Name><SourceCode>" +
        "<Declaration><![CDATA[\n[SysObsolete('x', false)]\npublic class ContosoHelper\n{\n    int counter;\n}\n]]></Declaration>" +
        "<Methods><Method><Name>calc</Name><Source><![CDATA[\n    public real calc()\n    {\n        return 1;\n    }\n]]></Source></Method></Methods>" +
        "</SourceCode></AxClass>";

    private void SeedCustomModel() =>
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoCustom") with
        {
            IsCustom = true,
            Classes = new[] { new ExtractedClass("ContosoHelper", null, false, false, "x", Array.Empty<ExtractedMethod>()) },
            Tables = new[] { new ExtractedTable("ContosoTable", null, "x", Array.Empty<ExtractedTableField>()) },
            DataEntities = new[]
            {
                new ExtractedDataEntity("ContosoTableEntity", "ContosoTable", "ContosoTables", null, null, null, "x",
                    Array.Empty<ExtractedDataEntityField>()),
            },
        });

    private (ToolResult<object> Result, string? WrittenXml, string Journal) RunAdd(
        string objectXml, MethodModifyEngine.AddRequest request)
    {
        SeedCustomModel();
        string? written = null;
        using var harness = FakeBridge.Create(r =>
        {
            var method = (string?)r["method"];
            if (method == "readObjectXml")
                return Response(r, new JsonObject { ["ok"] = true, ["xml"] = objectXml });
            if (method == "updateObject")
            {
                written = (string?)((JsonObject?)r["params"])!["xml"];
                return Response(r, new JsonObject { ["ok"] = true });
            }
            throw new InvalidOperationException("unexpected method: " + method);
        });

        // The journal lives in a "journal" folder next to the index, so each run gets its own folder.
        var journal = Path.Combine(Path.GetTempPath(), $"methodadd-{Guid.NewGuid():N}", "index.sqlite");
        var result = MethodModifyEngine.AddCore(request, _repo, harness.Client, journal);
        return (result, written, journal);
    }

    private static bool ResultIsStatic(ToolResult<object> result) =>
        System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("isStatic").GetBoolean();

    [Fact]
    public void Add_instance_method_appends_it_and_keeps_the_declaration_and_the_other_methods()
    {
        const string source = "    /// <summary>Twice the balance.</summary>\n    public real twice()\n    {\n        return this.calc() * 2;\n    }\n";
        var (result, xml, journal) = RunAdd(CustomClassXml,
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "twice", source));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(ResultIsStatic(result));

        var doc = System.Xml.Linq.XDocument.Parse(xml!);
        var original = System.Xml.Linq.XDocument.Parse(CustomClassXml);
        Assert.Equal(original.Descendants("Declaration").Single().Value, doc.Descendants("Declaration").Single().Value);
        Assert.Equal(new[] { "calc", "twice" }, doc.Descendants("Method").Select(m => (string?)m.Element("Name")).ToArray());
        Assert.Equal("\n    public real calc()\n    {\n        return 1;\n    }\n", WrittenSource(xml!, "calc"));
        Assert.Equal(source, WrittenSource(xml!, "twice"));

        // Journaled with the exact pre-image, so `d365fo undo` takes the method out again.
        var stored = Assert.Single(D365FO.Core.Journal.ModificationJournal.ForIndex(journal).List(10));
        Assert.Equal(CustomClassXml, stored.PreImage);
        Assert.Equal("ContosoCustom", stored.Model);
    }

    [Theory]
    [InlineData("public static ContosoHelper construct()\n{\n    return new ContosoHelper();\n}\n")]
    [InlineData("/// <summary>static in a comment is not the modifier</summary>\nstatic ContosoHelper construct()\n{\n    return new ContosoHelper();\n}\n")]
    [InlineData("[Hookable(false)]\nSTATIC ContosoHelper construct()\n{\n    return new ContosoHelper();\n}\n")]
    public void Add_static_method_is_written_in_visual_studio_columns_and_reported_static(string source)
    {
        var (result, xml, _) = RunAdd(CustomClassXml,
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "construct", source));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(ResultIsStatic(result));
        // Flush-left source is shifted to column 5 / 9, as Visual Studio stores it (BPIndentationError).
        var stored = string.Join("\n", source.Split('\n').Select(l => l.Length == 0 ? l : "    " + l));
        Assert.Equal(stored, WrittenSource(xml!, "construct"));
        Assert.Equal(stored, System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("newBody").GetString());
    }

    /// <summary>
    /// An entity whose own <c>SourceCode</c> has no <c>Methods</c> yet, while its embedded query's
    /// does, as a designer-saved entity often has.
    /// </summary>
    private const string EntityWithoutMethodsXml =
        "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTableEntity</Name>" +
        "<SourceCode><Declaration><![CDATA[\npublic class ContosoTableEntity extends common\n{\n}\n]]></Declaration></SourceCode>" +
        "<Fields /><ViewMetadata><Name>Metadata</Name><SourceCode><Methods /></SourceCode><DataSources>" +
        "<AxQuerySimpleRootDataSource><Name>ContosoTable</Name><Table>ContosoTable</Table></AxQuerySimpleRootDataSource>" +
        "</DataSources></ViewMetadata></AxDataEntityView>";

    [Fact]
    public void Add_to_an_entity_lands_in_its_own_SourceCode_not_its_querys()
    {
        // A document-order walk for the first SourceCode/Methods found the query's under
        // ViewMetadata whenever the entity's own had none, and the method went to the query.
        const string source = "public void postLoad()\n{\n    super();\n}\n";

        var (result, xml, _) = RunAdd(EntityWithoutMethodsXml,
            new MethodModifyEngine.AddRequest("entity", "ContosoTableEntity", "postLoad", source));

        Assert.True(result.Ok, result.Error?.Message);
        var root = System.Xml.Linq.XDocument.Parse(xml!).Root!;
        var own = root.Element("SourceCode")!.Element("Methods")!;
        Assert.Equal("postLoad", own.Element("Method")!.Element("Name")!.Value);
        // The query gets only the classDeclaration it was missing, never the entity's method.
        Assert.Equal(new[] { "classDeclaration" },
            root.Element("ViewMetadata")!.Element("SourceCode")!.Element("Methods")!.Elements("Method").Select(m => m.Element("Name")!.Value));
        Assert.Contains(result.Warnings ?? [], w => w.Contains("ViewMetadata query"));
    }

    [Fact]
    public void Add_to_an_entity_in_a_model_that_is_not_custom_is_refused()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationFoundation") with
        {
            IsCustom = false,
            DataEntities = new[]
            {
                new ExtractedDataEntity("SystemUserEntity", null, null, null, null, null, "x", Array.Empty<ExtractedDataEntityField>()),
            },
        });

        const string source = "public void postLoad()\n{\n}\n";

        // The kind itself is accepted; it is the owning model that refuses.
        Assert.Null(MethodModifyEngine.CheckAddInput(
            new MethodModifyEngine.AddRequest("dataentityview", "SystemUserEntity", "postLoad", source)));

        var (added, xml, _) = RunAdd(EntityWithoutMethodsXml,
            new MethodModifyEngine.AddRequest("dataentityview", "SystemUserEntity", "postLoad", source));
        Assert.False(added.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, added.Error!.Code);
        Assert.Null(xml);
    }

    [Theory]
    [InlineData("public void m()\n{\n    info(\"x\");\n}", "    public void m()\n    {\n        info(\"x\");\n    }")]
    [InlineData("    public void m()\n    {\n    }", "    public void m()\n    {\n    }")]          // already indented
    [InlineData("public void m()\r\n{\r\n}", "    public void m()\r\n    {\r\n    }")]          // line endings kept
    [InlineData("public void m()\n{\n}\r\n", "    public void m()\n    {\n    }\r\n")]           // mixed endings: every line shifted
    [InlineData("public str m()\n{\n    return @\"a\nb\";\n}", "public str m()\n{\n    return @\"a\nb\";\n}")] // verbatim string: untouched
    [InlineData("public void m()\n    {\n        info(\"x\");\n    }", "    public void m()\n    {\n        info(\"x\");\n    }")] // read-back shape: signature only
    [InlineData("public void m()\r\n\t{\r\n\t}", "\tpublic void m()\r\n\t{\r\n\t}")]                 // read-back shape keeps the body's indent
    public void A_method_source_is_stored_in_visual_studio_columns(string given, string stored)
        => Assert.Equal(stored, MethodModifyEngine.IndentForStorage(given));

    [Fact]
    public void Add_to_a_table_without_methods_creates_the_container()
    {
        const string tableXml = "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTable</Name>" +
                                "<SourceCode><Declaration><![CDATA[\npublic class ContosoTable extends common\n{\n}\n]]></Declaration></SourceCode>" +
                                "<Fields /></AxTable>";
        const string source = "public static ContosoTable find(RecId _recId)\n{\n    ContosoTable t;\n    select firstonly t where t.RecId == _recId;\n    return t;\n}\n";

        var (result, xml, _) = RunAdd(tableXml, new MethodModifyEngine.AddRequest("table", "ContosoTable", "find", source));

        Assert.True(result.Ok, result.Error?.Message);
        var root = System.Xml.Linq.XDocument.Parse(xml!).Root!;
        Assert.Empty(root.Elements("Methods"));   // not an AxTable member: the AOT reader drops it
        var methods = root.Element("SourceCode")!.Elements("Methods").Single();
        Assert.Equal("find", (string?)methods.Element("Method")!.Element("Name"));
        Assert.DoesNotContain(result.Warnings ?? [], w => w.Contains("Visual Studio's shape"));
    }

    /// <summary>
    /// A table an older CLI wrote has no class declaration (forms cannot save it) and may carry
    /// its methods at the root, where Visual Studio does not read them. Any method edit puts it
    /// back in Visual Studio's shape and says so.
    /// </summary>
    [Theory]
    [InlineData("", "added its class declaration")]
    [InlineData("<Methods><Method><Name>old</Name><Source><![CDATA[\n    public void old()\n    {\n    }\n]]></Source></Method></Methods>", "moved its methods")]
    public void Add_to_a_table_without_a_declaration_repairs_its_source_code(string rootMethods, string repair)
    {
        var tableXml = "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTable</Name>" +
                       "<Label>x</Label><Fields />" + rootMethods + "</AxTable>";

        var (result, xml, _) = RunAdd(tableXml, new MethodModifyEngine.AddRequest("table", "ContosoTable", "m", "public void m()\n{\n}\n"));

        Assert.True(result.Ok, result.Error?.Message);
        var root = System.Xml.Linq.XDocument.Parse(xml!).Root!;
        Assert.Equal(new[] { "Name", "SourceCode", "Label" }, root.Elements().Take(3).Select(e => e.Name.LocalName));
        Assert.Empty(root.Elements("Methods"));
        var sourceCode = root.Element("SourceCode")!;
        Assert.Equal("public class ContosoTable extends common\n{\n}\n", sourceCode.Element("Declaration")!.Value);
        Assert.Contains("m", sourceCode.Element("Methods")!.Elements("Method").Select(e => e.Element("Name")!.Value));
        Assert.Contains(result.Warnings ?? [], w => w.Contains(repair));
    }

    [Fact]
    public void Add_of_a_name_the_object_already_has_is_refused_and_nothing_is_written()
    {
        var (result, xml, _) = RunAdd(CustomClassXml,
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "CALC", "public real calc()\n{\n    return 2;\n}\n"));

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Contains("modify method", result.Error.Hint);
        Assert.Null(xml);
    }

    [Theory]
    [InlineData("public real other()\n{\n    return 2;\n}\n", "declares 'other'")]
    [InlineData("return 2;", "declares no method")]
    [InlineData("void twice() { }\nvoid more() { }\n", "declares 2 methods")]
    [InlineData("public real twice()\n{\n    return 2;\n", "cannot be checked")]
    [InlineData("", "source is required")]
    public void Add_with_a_source_that_is_not_exactly_this_method_is_refused_before_the_bridge(string source, string message)
    {
        SeedCustomModel();
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.AddCore(
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "twice", source), _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains(message, result.Error.Message);
    }

    [Fact]
    public void Add_to_an_object_of_a_model_that_is_not_custom_is_refused_before_the_bridge()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.AddCore(
            new MethodModifyEngine.AddRequest("class", "CustBalance", "twice", "public real twice()\n{\n    return 2;\n}\n"),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ApplicationSuite", result.Error.Message);
        Assert.Contains("generate coc CustBalance", result.Error.Hint);
    }

    [Theory]
    [InlineData(null)]                // owning model from the index
    [InlineData("ApplicationSuite")]  // the same model named with --model
    public void Modify_of_a_method_of_a_model_that_is_not_custom_is_refused_before_the_bridge(string? model)
    {
        // modify method replaced the source in place and wrote it to the owning model, so it
        // could overlayer a Microsoft class. The other method commands already refused that.
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "CustBalance", "calc", "return 2;", Model: model),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ApplicationSuite", result.Error.Message);
        Assert.Contains("generate coc CustBalance", result.Error.Hint);
    }

    [Fact]
    public void Modify_naming_a_custom_model_for_an_object_of_a_model_that_is_not_custom_is_refused()
    {
        // --model names the model to write to, not the object's owner: naming a custom model
        // must not let a Microsoft class be changed (or copied into that model).
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "CustBalance", "calc", "return 2;", Model: CustomModel),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ApplicationSuite", result.Error.Message);
    }

    [Fact]
    public void Add_naming_a_custom_model_for_an_object_of_a_model_that_is_not_custom_is_refused()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.AddCore(
            new MethodModifyEngine.AddRequest("class", "CustBalance", "extra",
                "public void extra()\n{\n}\n", Model: CustomModel),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ApplicationSuite", result.Error.Message);
    }

    [Fact]
    public void Modify_of_a_whole_source_in_a_model_that_is_not_custom_is_refused_before_the_bridge()
    {
        // --source and --source-file take the same path as --body, and are refused the same way.
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("class", "CustBalance", "calc", null,
                NewSource: "real calc()\n{\n    return 2;\n}\n"),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
    }

    [Fact]
    public void Modify_of_an_entity_method_in_a_model_that_is_not_custom_is_refused_before_the_bridge()
    {
        // Accepting the entity kind (PR #333) let modify method change a Microsoft entity in place.
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationFoundation") with
        {
            IsCustom = false,
            DataEntities = new[]
            {
                new ExtractedDataEntity("SystemUserEntity", null, null, null, null, null, "x", Array.Empty<ExtractedDataEntityField>()),
            },
        });
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.ModifyCore(
            new MethodModifyEngine.ModifyRequest("entity", "SystemUserEntity", "postLoad", "super();"),
            _repo, harness.Client);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("ApplicationFoundation", result.Error.Message);
    }

    [Fact]
    public void Modify_of_an_entity_method_in_a_custom_model_is_written_in_place()
    {
        SeedCustomModel();
        const string entityXml =
            "<AxDataEntityView><Name>ContosoTableEntity</Name><SourceCode><Methods>" +
            "<Method><Name>postLoad</Name><Source><![CDATA[\n    public void postLoad()\n    {\n        super();\n    }\n]]></Source></Method>" +
            "</Methods></SourceCode></AxDataEntityView>";

        var (result, written, writeCalled) = RunModify(entityXml,
            new MethodModifyEngine.ModifyRequest("entity", "ContosoTableEntity", "postLoad", "super();\nint counter = 1;"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(writeCalled);
        Assert.Contains("int counter = 1;", WrittenSource(written!, "postLoad"));
    }

    [Fact]
    public void Add_to_a_class_the_index_does_not_know_fails_CLASS_NOT_FOUND()
    {
        using var harness = FakeBridge.Create(_ => throw new InvalidOperationException("bridge should not be called"));

        var result = MethodModifyEngine.AddCore(
            new MethodModifyEngine.AddRequest("class", "NoSuchClass", "twice", "public real twice()\n{\n    return 2;\n}\n"),
            _repo, harness.Client);

        Assert.Equal(D365FoErrorCodes.ClassNotFound, result.Error?.Code);
    }

    [Theory]
    [InlineData("edt")]
    [InlineData("enum")]
    public void Add_to_a_kind_without_members_to_call_is_refused(string kind)
    {
        Assert.Equal(D365FoErrorCodes.BadInput,
            MethodModifyEngine.CheckAddInput(new MethodModifyEngine.AddRequest(kind, "X", "m", "void m() { }"))?.Error?.Code);
    }

    [Fact]
    public void Add_with_an_unresolved_reference_is_blocked_and_nothing_is_written()
    {
        var (result, xml, _) = RunAdd(CustomClassXml,
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "q",
                "public str q()\n{\n    return queryStr(NoSuchQueryAnywhere256);\n}\n"));

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ValidationFailed, result.Error!.Code);
        Assert.Null(xml);
    }

    [Fact]
    public void Add_of_a_recursive_static_method_is_not_blocked_by_its_own_name()
    {
        var (result, xml, _) = RunAdd(CustomClassXml,
            new MethodModifyEngine.AddRequest("class", "ContosoHelper", "depth",
                "public static int depth(int _n)\n{\n    return _n <= 0 ? 0 : ContosoHelper::depth(_n - 1) + 1;\n}\n"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.NotNull(xml);
    }

    [Fact]
    public void A_reference_the_old_body_already_made_does_not_block_the_edit()
    {
        SeedCustomModel();
        const string xmlWithLegacyCall =
            "<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoHelper</Name><SourceCode>" +
            "<Declaration><![CDATA[\npublic class ContosoHelper\n{\n}\n]]></Declaration>" +
            "<Methods><Method><Name>run</Name><Source><![CDATA[\n    public void run()\n    {\n        CustBalance::legacyNotIndexed();\n    }\n]]></Source></Method></Methods>" +
            "</SourceCode></AxClass>";

        var (kept, _, _) = RunModify(xmlWithLegacyCall, new MethodModifyEngine.ModifyRequest(
            "class", "ContosoHelper", "run", "    CustBalance::legacyNotIndexed();\n    info(\"x\");", "ContosoCustom", null));
        var (added, _, addedWrite) = RunModify(xmlWithLegacyCall, new MethodModifyEngine.ModifyRequest(
            "class", "ContosoHelper", "run", "    CustBalance::legacyNotIndexed();\n    CustBalance::anotherInvention();", "ContosoCustom", null));

        Assert.True(kept.Ok, kept.Error?.Message);
        Assert.False(added.Ok);
        Assert.Contains("anotherInvention", added.Error!.Message);
        Assert.Contains(added.Error.Message.Split('\n'),
            l => l.Contains("legacyNotIndexed", StringComparison.Ordinal) && l.Contains("already in the old source", StringComparison.Ordinal));
        Assert.False(addedWrite);
    }

    // ---- declaration, remove-method, rename (A4/A5) ----------------------------

    private (ToolResult<object> Result, List<(string Verb, JsonObject Params)> Calls) RunMembers(
        string objectXml, Func<BridgeClient, string, ToolResult<object>> run)
    {
        SeedCustomModel();
        var calls = new List<(string, JsonObject)>();
        using var harness = FakeBridge.Create(r =>
        {
            var verb = (string?)r["method"] ?? "";
            var args = (JsonObject?)r["params"]?.DeepClone() ?? new JsonObject();
            calls.Add((verb, args));
            if (verb != "readObjectXml") return Response(r, new JsonObject { ["ok"] = true });
            // Only the object under test exists.
            return objectXml.Contains($"<Name>{(string?)args["name"]}</Name>", StringComparison.Ordinal)
                ? Response(r, new JsonObject { ["ok"] = true, ["xml"] = objectXml })
                : Response(r, new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND" });
        });
        var journal = Path.Combine(Path.GetTempPath(), $"methodmembers-{Guid.NewGuid():N}", "index.sqlite");
        return (run(harness.Client, journal), calls);
    }

    [Fact]
    public void Declaration_is_replaced_with_doc_comment_attribute_and_members()
    {
        const string declaration = "/// <summary>\n/// Helper for Contoso.\n/// </summary>\n[SysObsolete('x', false)]\npublic class ContosoHelper\n{\n    int counter;\n    CustAccount account;\n}\n";

        var (result, calls) = RunMembers(CustomClassXml, (client, journal) =>
            MethodModifyEngine.SetDeclarationCore(
                new MethodModifyEngine.DeclarationRequest("class", "ContosoHelper", declaration), _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        var written = System.Xml.Linq.XDocument.Parse((string)calls.Single(c => c.Verb == "updateObject").Params["xml"]!);
        Assert.Equal(declaration, written.Descendants("Declaration").Single().Value);
        Assert.Equal("calc", written.Descendants("Method").Single().Element("Name")!.Value);
    }

    [Fact]
    public void Declaration_is_set_on_a_table_that_has_none()
    {
        const string tableXml = "<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTable</Name><Fields /></AxTable>";
        const string declaration = "/// <summary>\n/// Contoso data.\n/// </summary>\npublic class ContosoTable extends common\n{\n}\n";

        var (result, calls) = RunMembers(tableXml, (client, journal) =>
            MethodModifyEngine.SetDeclarationCore(
                new MethodModifyEngine.DeclarationRequest("table", "ContosoTable", declaration), _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        var written = System.Xml.Linq.XDocument.Parse((string)calls.Single(c => c.Verb == "updateObject").Params["xml"]!);
        Assert.Equal(declaration, written.Root!.Element("SourceCode")!.Element("Declaration")!.Value);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("oldDeclaration").ValueKind);
    }

    /// <summary>
    /// An entity an older CLI wrote has neither its own declaration nor the classDeclaration of its
    /// ViewMetadata query. Setting the declaration adds both: the given one on the entity, and the
    /// one Visual Studio writes on the query.
    /// </summary>
    [Fact]
    public void Declaration_is_set_on_an_entity_that_has_none_and_its_query_gets_one_too()
    {
        const string entityXml = "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTableEntity</Name>" +
            "<SourceCode><Methods /></SourceCode><Fields /><ViewMetadata><Name>Metadata</Name><DataSources>" +
            "<AxQuerySimpleRootDataSource><Name>ContosoTable</Name><Table>ContosoTable</Table></AxQuerySimpleRootDataSource>" +
            "</DataSources></ViewMetadata></AxDataEntityView>";
        const string declaration = "public class ContosoTableEntity extends common\n{\n}\n";

        var (result, calls) = RunMembers(entityXml, (client, journal) =>
            MethodModifyEngine.SetDeclarationCore(
                new MethodModifyEngine.DeclarationRequest("entity", "ContosoTableEntity", declaration), _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("dataentityview", (string?)calls.First(c => c.Verb == "readObjectXml").Params["kind"]);
        var root = System.Xml.Linq.XDocument.Parse((string)calls.Single(c => c.Verb == "updateObject").Params["xml"]!).Root!;
        Assert.Equal(declaration, root.Element("SourceCode")!.Element("Declaration")!.Value);
        var viewMetadata = root.Element("ViewMetadata")!;
        Assert.Equal(new[] { "Name", "SourceCode", "DataSources" }, viewMetadata.Elements().Select(e => e.Name.LocalName));
        var query = viewMetadata.Element("SourceCode")!.Element("Methods")!.Elements("Method").Single();
        Assert.Equal("classDeclaration", query.Element("Name")!.Value);
        Assert.Contains("public class Metadata extends QueryRun", query.Element("Source")!.Value);
        Assert.True(D365FO.Core.Validation.EntityShapeRules.HasDeclaration(root));
        Assert.True(D365FO.Core.Validation.EntityShapeRules.HasQueryDeclaration(root));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("oldDeclaration").ValueKind);
        Assert.Contains(result.Warnings ?? [], w => w.Contains("ViewMetadata query"));
    }

    [Fact]
    public void Declaration_of_an_entity_replaces_its_own_and_leaves_its_query_alone()
    {
        const string entityXml = "<AxDataEntityView xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>ContosoTableEntity</Name>" +
            "<SourceCode><Declaration><![CDATA[\npublic class ContosoTableEntity extends common\n{\n}\n]]></Declaration><Methods /></SourceCode>" +
            "<Fields /><ViewMetadata><Name>Metadata</Name><SourceCode><Methods><Method><Name>classDeclaration</Name>" +
            "<Source><![CDATA[\n[Query]\npublic class Metadata extends QueryRun\n{\n}\n]]></Source></Method></Methods></SourceCode>" +
            "<DataSources /></ViewMetadata></AxDataEntityView>";
        const string declaration = "/// <summary>\n/// Contoso rows.\n/// </summary>\npublic class ContosoTableEntity extends common\n{\n}\n";

        var (result, calls) = RunMembers(entityXml, (client, journal) =>
            MethodModifyEngine.SetDeclarationCore(
                new MethodModifyEngine.DeclarationRequest("entity", "ContosoTableEntity", declaration), _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        var root = System.Xml.Linq.XDocument.Parse((string)calls.Single(c => c.Verb == "updateObject").Params["xml"]!).Root!;
        Assert.Equal(declaration, root.Element("SourceCode")!.Element("Declaration")!.Value);
        Assert.Single(root.Element("ViewMetadata")!.Descendants("Method"));
        Assert.DoesNotContain(result.Warnings ?? [], w => w.Contains("Visual Studio's shape"));
        Assert.Contains("public class ContosoTableEntity extends common",
            System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("oldDeclaration").GetString());
    }

    [Theory]
    [InlineData("view")]
    [InlineData("query")]
    public void A_declaration_cannot_be_set_on_a_kind_it_does_not_cover(string kind)
    {
        var failure = MethodModifyEngine.CheckDeclarationInput(new MethodModifyEngine.DeclarationRequest(kind, "ContosoThing", "public class ContosoThing\n{\n}"));

        Assert.NotNull(failure);
        Assert.Contains("class, table, form, entity", failure!.Error!.Message);
    }

    [Theory]
    [InlineData("public class SomethingElse\n{\n}", "does not declare class ContosoHelper")]
    [InlineData("public class ContosoHelper\n{\n    public void run() { }\n}", "declares method")]
    public void A_declaration_that_is_not_this_class_s_declaration_is_refused(string source, string message)
    {
        var failure = MethodModifyEngine.CheckDeclarationInput(new MethodModifyEngine.DeclarationRequest("class", "ContosoHelper", source));

        Assert.NotNull(failure);
        Assert.Contains(message, failure!.Error!.Message);
    }

    [Fact]
    public void Remove_method_takes_one_method_out_and_journals_it()
    {
        var (result, calls) = RunMembers(CustomClassXml, (client, journal) =>
            MethodModifyEngine.RemoveMethodCore("class", "ContosoHelper", "calc", null, _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        var written = System.Xml.Linq.XDocument.Parse((string)calls.Single(c => c.Verb == "updateObject").Params["xml"]!);
        Assert.Empty(written.Descendants("Method"));
        Assert.NotNull(written.Descendants("Declaration").SingleOrDefault());
    }

    [Fact]
    public void Remove_of_a_method_the_object_does_not_have_writes_nothing()
    {
        var (result, calls) = RunMembers(CustomClassXml, (client, journal) =>
            MethodModifyEngine.RemoveMethodCore("class", "ContosoHelper", "nope", null, _repo, client, journal));

        Assert.Equal(D365FoErrorCodes.MethodNotFound, result.Error!.Code);
        Assert.DoesNotContain(calls, c => c.Verb == "updateObject");
    }

    [Fact]
    public void Rename_creates_the_new_class_with_its_self_references_then_deletes_the_old_one()
    {
        const string xml =
            "<AxClass><Name>ContosoHelper</Name><SourceCode>" +
            "<Declaration><![CDATA[\npublic class ContosoHelper\n{\n}\n]]></Declaration>" +
            "<Methods><Method><Name>construct</Name><Source><![CDATA[\n    public static ContosoHelper construct()\n    {\n        info(\"ContosoHelper\");\n        return new ContosoHelper();\n    }\n]]></Source></Method></Methods>" +
            "</SourceCode></AxClass>";

        var (result, calls) = RunMembers(xml, (client, journal) =>
            MethodModifyEngine.RenameObjectCore("class", "ContosoHelper", "ContosoHelper_FAB", null, _repo, client, journal));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "readObjectXml", "readObjectXml", "createObject", "deleteObject" }, calls.Select(c => c.Verb));
        var create = calls.Single(c => c.Verb == "createObject").Params;
        Assert.Equal("ContosoHelper_FAB", (string)create["name"]!);
        var source = (string)create["xml"]!;
        Assert.Contains("public class ContosoHelper_FAB", source);
        Assert.Contains("public static ContosoHelper_FAB construct()", source);
        Assert.Contains("new ContosoHelper_FAB()", source);
        Assert.Contains("info(\"ContosoHelper\")", source); // a string literal is not a reference
        Assert.Equal("ContosoHelper", (string)calls.Single(c => c.Verb == "deleteObject").Params["name"]!);
    }

    [Fact]
    public void Rename_to_a_name_the_index_already_has_is_refused()
    {
        var (result, calls) = RunMembers(CustomClassXml, (client, journal) =>
            MethodModifyEngine.RenameObjectCore("class", "ContosoHelper", "ContosoTable", null, _repo, client, journal));

        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.Empty(calls);
    }

    [Fact]
    public void Rename_over_a_class_the_index_has_not_seen_writes_and_journals_nothing()
    {
        const string both = "<AxClass><Name>ContosoHelper</Name><!-- <Name>ContosoFresh</Name> --></AxClass>";
        string? journalDb = null;

        var (result, calls) = RunMembers(both, (client, journal) =>
            MethodModifyEngine.RenameObjectCore("class", "ContosoHelper", "ContosoFresh", null, _repo, client, journalDb = journal));

        Assert.Equal(D365FoErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.DoesNotContain(calls, c => c.Verb is "createObject" or "deleteObject");
        Assert.Empty(D365FO.Core.Journal.ModificationJournal.ForIndex(journalDb).List());
    }

    [Fact]
    public void Rename_that_only_changes_case_is_refused()
        => Assert.Equal(D365FoErrorCodes.BadInput,
            MethodModifyEngine.CheckRenameInput("class", "ContosoHelper", "contosoHelper")!.Error!.Code);

    [Theory]
    [InlineData("public static void main(Args _args) { }", true)]
    [InlineData("static void main(Args _args) { }", true)]
    [InlineData("/// static\n[SysObsolete('static')]\npublic void run() { }", false)]
    [InlineData("public void staticHelper() { }", false)]
    [InlineData("private static server int count() { }", true)]
    public void DeclaresStatic_reads_only_the_header(string source, bool expected)
    {
        Assert.Equal(expected, D365FO.Core.Validation.AotMethodSourceRules.DeclaresStatic(source));
    }

    private static JsonObject Response(JsonObject request, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = request["id"]?.DeepClone(),
        ["result"] = result,
    };

    /// <summary>
    /// Minimal fake bridge: routes each request line to <paramref name="respondWith"/>
    /// and feeds the returned JSON-RPC envelope back as the next response line.
    /// Mirrors <c>BridgeClientTests.FakeBridge</c> (kept separate/internal to each
    /// test file rather than shared, per this repo's existing test-fixture style).
    /// </summary>
    private sealed class FakeBridge : IDisposable
    {
        public BridgeClient Client { get; }

        private FakeBridge(BridgeClient client) => Client = client;

        public static FakeBridge Create(Func<JsonObject, JsonObject> respondWith)
        {
            var reader = new DeferredResponseReader(respondWith);
            var client = new BridgeClient(writer: new TeeWriter(reader), reader: reader);
            return new FakeBridge(client);
        }

        public void Dispose() => Client.Dispose();
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly DeferredResponseReader signal;
        private readonly StringBuilder buffer = new();

        public TeeWriter(DeferredResponseReader signal) => this.signal = signal;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                var line = buffer.ToString();
                buffer.Clear();
                signal.OnRequest(line);
            }
            else
            {
                buffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            foreach (var ch in value) Write(ch);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }
    }

    private sealed class DeferredResponseReader : TextReader
    {
        private readonly Func<JsonObject, JsonObject> respondWith;
        private readonly Queue<string> queued = new();

        public DeferredResponseReader(Func<JsonObject, JsonObject> respondWith) => this.respondWith = respondWith;

        public void OnRequest(string requestLine)
        {
            var parsed = JsonNode.Parse(requestLine) as JsonObject
                ?? throw new InvalidOperationException("bad request JSON");
            var response = respondWith(parsed);
            queued.Enqueue(response.ToJsonString());
        }

        public override string? ReadLine() => queued.Count == 0 ? null : queued.Dequeue();
    }
}
