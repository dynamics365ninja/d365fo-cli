using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>COL002: changing a collection inside the moveNext() loop of its own enumerator.</summary>
public class XppValidatorCollectionMutationRulesTests
{
    private static List<XppViolation> Rule(string body)
        => XppValidator.Validate($"public void m(Set _set, Map _map)\n{{\n    List list = new List(Types::String);\n{body}\n}}", XppValidator.CodeTypeXpp)
            .Where(v => v.Rule == "COL002").ToList();

    [Theory]
    [InlineData("    SetEnumerator se = _set.getEnumerator();\n    while (se.moveNext())\n    {\n        _set.add(se.current() + 'x');\n    }", "add")]
    [InlineData("    SetEnumerator se = _set.getEnumerator();\n    while (se.moveNext())\n    {\n        if (se.current())\n        {\n            _set.remove(se.current());\n        }\n    }", "remove")]
    [InlineData("    MapEnumerator me = new MapEnumerator(_map);\n    while (me.moveNext())\n        _map.remove(me.currentKey());", "remove")]
    public void Col002_flags_a_change_to_the_enumerated_collection(string body, string call)
    {
        var v = Assert.Single(Rule(body));
        Assert.Equal("warning", v.Severity);
        Assert.Contains($".{call}()", v.Fix);
    }

    [Theory]
    [InlineData("    List other = new List(Types::String);\n    ListEnumerator en = list.getEnumerator();\n    while (en.moveNext())\n    {\n        other.addEnd(en.current());\n    }")]
    [InlineData("    ListEnumerator en = list.getEnumerator();\n    while (en.moveNext())\n    {\n        info(en.current());\n    }\n    list.addEnd('x');")]
    [InlineData("    ListEnumerator en = list.getEnumerator();\n    while (en.moveNext())\n    {\n        list = new List(Types::String);\n        list.addEnd('x');\n    }")]
    [InlineData("    ListIterator it = new ListIterator(list);\n    while (it.more())\n    {\n        list.addEnd('x');\n        it.next();\n    }")]
    // Shipped code replaces the current key's value, and appends to a list it walks, on purpose.
    [InlineData("    MapEnumerator me = _map.getEnumerator();\n    while (me.moveNext())\n    {\n        _map.insert(me.currentKey(), 0);\n    }")]
    [InlineData("    ListEnumerator en = list.getEnumerator();\n    while (en.moveNext())\n    {\n        list.addEnd(en.current());\n    }")]
    public void Col002_stays_quiet(string body) => Assert.Empty(Rule(body));
}
