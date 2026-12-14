using D365FO.Core.Analysis;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>lint --category jobject-add-anytype</c>: an anytype value passed straight to a Newtonsoft
/// <c>JObject.Add</c> or <c>JArray.Add</c>. The compiler converts a typed value to a JValue but
/// passes an anytype through, so <c>obj.Add('id', conPeek(ids, i))</c> builds clean and fails at
/// run time with "Unable to cast object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'".
/// </summary>
public sealed class JObjectAnytypeLintTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-json-lint-{Guid.NewGuid():N}", "Fleet", "Fleet");

    public JObjectAnytypeLintTests()
    {
        Directory.CreateDirectory(Path.Combine(_model, "AxClass"));
        Directory.CreateDirectory(Path.Combine(_model, "AxForm"));
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_model))!, recursive: true); } catch { }
    }

    [Fact]
    public void ConPeek_passed_to_JObject_Add_is_reported_with_the_typed_local_fix()
    {
        WriteClass("FleetVehicleJson", "class FleetVehicleJson\n{\n}",
            ("toJson", "public str toJson(container _ids)\n{\n    JObject obj = new JObject();\n    obj.Add('id', conPeek(_ids, 1));\n    return obj.ToString();\n}"));

        var hit = Assert.Single(Run());

        Assert.Equal("FleetVehicleJson::toJson", hit.TargetName);
        Assert.Equal("Fleet", hit.Model);
        Assert.StartsWith("line 4:", hit.Detail);
        Assert.Contains("conPeek(…)", hit.Detail);
        Assert.Contains("Unable to cast object of type 'System.String'", hit.Detail);
        Assert.Contains("str value = conPeek(_ids, 1);", hit.Detail);
    }

    [Fact]
    public void Enumerator_and_iterator_values_passed_to_a_JObject_field_are_reported()
    {
        WriteClass("FleetTripJson", "class FleetTripJson\n{\n    Newtonsoft.Json.Linq.JObject trips;\n}",
            ("addAll", "public void addAll(Set _ids, Map _names)\n{\n    SetEnumerator se = _ids.getEnumerator();\n    MapIterator mi = new MapIterator(_names);\n"
                       + "    while (se.moveNext())\n    {\n        trips.Add('id', se.current());\n    }\n    trips.Add('name', mi.value());\n}"));

        var hits = Run();

        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.Detail!.Contains("SetEnumerator.current()"));
        Assert.Contains(hits, h => h.Detail!.Contains("MapIterator.value()"));
    }

    [Fact]
    public void JArray_Add_takes_object_and_is_not_reported_but_its_set_Item_is()
    {
        // JArray.Add(object) wraps the value (shipped code passes current() to it). Its indexer takes a JToken.
        WriteClass("FleetKeyJson", "class FleetKeyJson\n{\n}",
            ("keys", "public void keys(ListEnumerator _le)\n{\n    JArray keys = new JArray();\n    keys.Add(_le.current());\n    keys.set_Item(0, _le.current());\n}"));

        var hit = Assert.Single(Run());

        Assert.Contains("keys.set_Item(…)", hit.Detail);
    }

    [Fact]
    public void An_anytype_local_and_set_Item_are_reported()
    {
        WriteClass("FleetPlanJson", "class FleetPlanJson\n{\n}",
            ("build", "public void build(MapEnumerator _me)\n{\n    JObject obj = new JObject();\n    anytype key = _me.currentKey();\n"
                      + "    obj.set_Item('key', key);\n    obj.Add('value', _me.currentValue());\n}"));

        var hits = Run();

        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.Detail!.Contains("'key'"));
        Assert.Contains(hits, h => h.Detail!.Contains("MapEnumerator.currentValue()"));
    }

    [Fact]
    public void A_set_or_list_receiver_is_not_a_json_receiver()
    {
        // Set.add and List.addEnd take anytype on purpose.
        WriteClass("FleetIdSet", "class FleetIdSet\n{\n    JObject unused;\n}",
            ("collect", "public Set collect(container _ids)\n{\n    Set ids = new Set(Types::String);\n    ids.add(conPeek(_ids, 1));\n    return ids;\n}"));

        Assert.Empty(Run());
    }

    [Fact]
    public void A_typed_or_wrapped_value_is_not_reported()
    {
        WriteClass("FleetTypedJson", "class FleetTypedJson\n{\n}",
            ("toJson", "public void toJson(container _ids, SetEnumerator _se)\n{\n    JObject obj = new JObject();\n    str id = conPeek(_ids, 1);\n"
                       + "    obj.Add('id', id);\n    obj.Add('name', any2Str(conPeek(_ids, 2)));\n    obj.Add('count', conPeek(_ids, 3) + 0);\n"
                       + "    // obj.Add('old', conPeek(_ids, 4));\n    obj.Add('text', \"conPeek(_ids, 5)\");\n}"));

        Assert.Empty(Run());
    }

    [Fact]
    public void A_receiver_declared_in_another_method_is_not_this_methods_receiver()
    {
        WriteClass("FleetSplitJson", "class FleetSplitJson\n{\n}",
            ("first", "public void first()\n{\n    JObject obj = new JObject();\n}"),
            ("second", "public void second(container _ids)\n{\n    List obj = new List(Types::String);\n    obj.Add(conPeek(_ids, 1));\n}"));

        Assert.Empty(Run());
    }

    [Fact]
    public void A_form_control_method_is_named_by_its_control()
    {
        File.WriteAllText(Path.Combine(_model, "AxForm", "FleetJsonForm.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><AxForm xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>FleetJsonForm</Name>"
            + "<SourceCode><Methods><Method><Name>classDeclaration</Name><Source><![CDATA[public class FleetJsonForm extends FormRun\n{\n    JObject payload;\n}]]></Source></Method></Methods></SourceCode>"
            + "<Design><Controls><AxFormControl xmlns=\"\" i:type=\"AxFormButtonControl\"><Name>SendButton</Name><Type>Button</Type>"
            + "<Methods><Method><Name>clicked</Name><Source><![CDATA[public void clicked()\n{\n    payload.Add('id', conPeek(element.args().parmObject().pack(), 1));\n    super();\n}]]></Source></Method></Methods>"
            + "</AxFormControl></Controls></Design></AxForm>");

        var hit = Assert.Single(Run());

        Assert.Equal("FleetJsonForm::SendButton.clicked", hit.TargetName);
    }

    [Fact]
    public void The_category_is_in_the_shared_rule_table()
        => Assert.Contains(AotFileLint.JObjectAddAnytype, LintRules.All);

    private IReadOnlyList<D365FO.Core.Index.LintHit> Run()
        => AotFileLint.JsonAddsOfAnytype([("Fleet", _model)]);

    private void WriteClass(string name, string declaration, params (string Name, string Source)[] methods)
    {
        var methodXml = string.Concat(methods.Select(m =>
            $"<Method><Name>{m.Name}</Name><Source><![CDATA[{m.Source}]]></Source></Method>"));
        File.WriteAllText(Path.Combine(_model, "AxClass", name + ".xml"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name>"
            + $"<SourceCode><Declaration><![CDATA[{declaration}]]></Declaration><Methods>{methodXml}</Methods></SourceCode></AxClass>");
    }
}
