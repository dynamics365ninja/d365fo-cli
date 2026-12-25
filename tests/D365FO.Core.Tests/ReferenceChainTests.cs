using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The reference check stopped at the first call of a chain, so <c>data.group().record().GroupId</c>
/// passed although <c>group()</c> returns a table with no method <c>record</c>.
/// </summary>
public class ReferenceChainTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-chain-{Guid.NewGuid():N}");
    private readonly MetadataRepository _repo;

    public ReferenceChainTests()
    {
        var model = Path.Combine(_root, "Packages", "ContosoFleet", "ContosoFleet");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        File.WriteAllText(Path.Combine(model, "AxTable", "ContosoGroup.xml"), """
            <?xml version="1.0" encoding="utf-8"?>
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoGroup</Name>
              <SourceCode><Declaration><![CDATA[public class ContosoGroup extends common
            {
            }]]></Declaration><Methods>
                <Method><Name>find</Name><Source><![CDATA[public static ContosoGroup find(str _id) { return null; }]]></Source></Method>
                <Method><Name>describe</Name><Source><![CDATA[public str describe() { return ''; }]]></Source></Method>
              </Methods></SourceCode>
              <Fields><AxTableField xmlns="" i:type="AxTableFieldString"><Name>GroupId</Name></AxTableField></Fields>
              <Relations><AxTableRelation xmlns=""><Name>Owner</Name>
                <CreateNavigationPropertyMethods>Yes</CreateNavigationPropertyMethods>
                <NavigationPropertyMethodNameOverride>groupOwner</NavigationPropertyMethodNameOverride>
                <RelatedTable>ContosoGroup</RelatedTable><Constraints /></AxTableRelation></Relations>
            </AxTable>
            """);
        Class(model, "public class ContosoData", "ContosoData",
            "public static ContosoData construct() { return null; }",
            "public ContosoGroup group(int _a, str _b = '') { return null; }",
            "public ContosoData self() { return this; }",
            "public IContosoChild child() { return null; }",
            "public anytype any() { return 0; }",
            "public int count() { return 0; }",
            "public System.Object net() { return null; }",
            "public Contoso.Net.Thing thing() { return null; }",
            "public ContosoNotIndexed unknown() { return null; }",
            "public ContosoOpen open() { return null; }");
        Class(model, "public class ContosoOpen extends ContosoNotIndexed", "ContosoOpen", "public void run() { }");
        Class(model, "public interface IContosoBase", "IContosoBase", "public str id() { }");
        Class(model, "public interface IContosoChild extends IContosoBase", "IContosoChild", "public str name() { }");
        Class(model, "public static class ContosoFluent_Extension", "ContosoFluent_Extension",
            "public static ContosoData fluent(ContosoData _this) { return _this; }");

        Class(model, "[ExtensionOf(classStr(ContosoData))]\nfinal class ContosoData_Extension", "ContosoData_Extension",
            "public ContosoGroup addedGroup() { return null; }");

        var db = Path.Combine(_root, "index.sqlite");
        _repo = new MetadataRepository(db);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")))
            _repo.ApplyExtract(batch, sourceFingerprint: "fp-" + batch.Model);
    }

    private static void Class(string model, string header, string name, params string[] methods)
        => File.WriteAllText(Path.Combine(model, "AxClass", name + ".xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>{{name}}</Name>
              <SourceCode>
                <Declaration><![CDATA[{{header}}
            {
            }]]></Declaration>
                <Methods>
                  {{string.Concat(methods.Select(m => $"<Method><Name>{System.Text.RegularExpressions.Regex.Match(m, @"(\w+)\(").Groups[1].Value}</Name><Source><![CDATA[{m}]]></Source></Method>"))}}
                </Methods>
              </SourceCode>
            </AxClass>
            """);

    public void Dispose()
    {
        SqlitePool.ReleaseFor(Path.Combine(_root, "index.sqlite"));
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private List<ReferenceViolation> Errors(string body, string? owner = null, string? declaration = null, params string[] own)
        => ReferenceResolver.Resolve($"public void run()\n{{\n    ContosoData data;\n    {body}\n}}", _repo, owner, own, declaration)
            .Violations.Where(v => v.Severity == "error").ToList();

    [Theory]
    [InlineData("str s = data.group(1).record().GroupId;", "unknown-method", "ContosoGroup.record()")]
    [InlineData("str s = data.self().group(1, strFmt('%1', 2)).record().GroupId;", "unknown-method", "ContosoGroup.record()")]
    [InlineData("str s = ContosoData::construct().group(1).Nowhere;", "unknown-field", "ContosoGroup.Nowhere")]
    [InlineData("ContosoGroup::find('x').nowhere();", "unknown-method", "ContosoGroup.nowhere()")]
    [InlineData("data\n        .self()\n        .nowhere();", "unknown-method", "ContosoData.nowhere()")]
    [InlineData("str s = data.self().count().nowhere();", "method-on-value", "int.nowhere()")]
    [InlineData("str s = data.group(1).describe().nowhere();", "method-on-value", "str.nowhere()")]
    [InlineData("data.self().addedGroup().record();", "unknown-method", "ContosoGroup.record()")]   // added by an extension class
    [InlineData("data.child().nowhere();", "unknown-method", "IContosoChild.nowhere()")]
    public void A_member_that_a_later_link_does_not_have_is_an_error(string body, string kind, string identifier)
    {
        var v = Assert.Single(Errors(body));
        Assert.Equal((kind, identifier), (v.Kind, v.Identifier));
    }

    [Fact]
    public void The_finding_names_the_line_and_the_returned_type()
    {
        var v = Assert.Single(Errors("data\n        .group(1)\n        .record();"));
        Assert.Equal(6, v.Line);
        Assert.Contains("returns ContosoGroup", v.Detail);
    }

    [Theory]
    [InlineData("str s = data.group(1).GroupId;")]
    [InlineData("int64 r = data.group(1).RecId;")]
    [InlineData("str s = data.group(1).describe();")]
    [InlineData("data.group(1).isFieldSet(1);")]            // kernel method of a table
    [InlineData("data.group(1).groupOwner().describe();")]  // navigation method of a relation
    [InlineData("data.group(1).ContosoMap::check();")]      // a map
    [InlineData("data.child().id();")]                      // declared on the base interface
    [InlineData("data.self().fluent().self();")]            // extension method
    [InlineData("str s = data.self().GetType().get_FullName();")]
    [InlineData("int64 n = data.group(1).SequenceNum;")]       // kernel field
    [InlineData("data.any().whatever();")]
    [InlineData("data.net().Whatever();")]
    [InlineData("data.thing().Whatever();")]
    [InlineData("data.unknown().whatever();")]
    [InlineData("data.open().whatever();")]                 // its base class is not in the index
    [InlineData("var s = data.self().someField.whatever();")]
    public void A_member_that_exists_or_cannot_be_judged_is_not_an_error(string body) => Assert.Empty(Errors(body));

    [Fact]
    public void A_name_with_two_types_is_not_followed()
        => Assert.Empty(Errors("if (true) { ContosoGroup x; } if (true) { ContosoData x; str s = x.self().nowhere(); }"));

    [Fact]
    public void This_is_the_object_or_the_type_an_extension_class_extends()
    {
        Assert.Equal("ContosoGroup.record()", Assert.Single(Errors("this.group(1).record();", "ContosoData")).Identifier);
        Assert.Equal("ContosoGroup.record()", Assert.Single(Errors("this.group(1).record();",
            "ContosoData_Extension", "[ExtensionOf(classStr(ContosoData))]\nfinal class ContosoData_Extension\n{\n}")).Identifier);
        Assert.Empty(Errors("this.group(1).record();", "ContosoForm_Extension",
            "[ExtensionOf(formStr(ContosoData))]\nfinal class ContosoForm_Extension\n{\n}"));
        Assert.Empty(Errors("this.pending();", "ContosoData", null, "pending"));
    }

    [Fact]
    public void A_namespace_part_is_not_the_variable_of_that_name()
        => Assert.DoesNotContain(ReferenceResolver.Resolve(
            "void run() { ContosoData data; System.Data.DataSet ds = new System.Data.DataSet(); }", _repo).Violations,
            v => v.Identifier.Contains("DataSet"));

    [Fact]
    public void A_map_call_on_a_buffer_is_not_a_missing_field()
        => Assert.Empty(Errors("ContosoGroup buffer; buffer.ContosoMap::check();"));

    [Fact]
    public void Interfaces_that_name_each_other_end_the_search()
    {
        // Half-edited source can hold a cycle the compiler would refuse. It overflowed the stack.
        var model = Path.Combine(_root, "Packages", "ContosoFleet", "ContosoFleet");
        Class(model, "public interface IContosoLoopA extends IContosoLoopB", "IContosoLoopA", "public str a() { }");
        Class(model, "public interface IContosoLoopB extends IContosoLoopA", "IContosoLoopB", "public str b() { }");
        Class(model, "public class ContosoLoop implements IContosoLoopA", "ContosoLoop", "public void run() { }");
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")))
            _repo.ApplyExtract(batch, sourceFingerprint: "fp2-" + batch.Model);

        var found = _repo.LookupMember("ContosoLoop", "nowhere", DeclaringKind.Class);

        Assert.Equal(MemberState.Missing, found.State);
        Assert.False(found.MayComeFromElsewhere);
    }
}
