using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Rules for X++ that compiles cleanly and is wrong at run time: SEL012, SEL016, SEL017, EXC001,
/// EXC002, TYP002, COL001 and EVT003, ported from the upstream MCP server with the same ids,
/// severities and detection. Each shape was accepted by xppc 7.0.8358.21 and misbehaved on a
/// 10.0.2919.42 runtime. The cases are the upstream tests' own: the negative ones are the shapes
/// shipped code uses correctly, and matter as much as the positive ones.
/// </summary>
public class XppValidatorRuntimeRulesTests
{
    private static IReadOnlyList<XppViolation> Run(string code) => XppValidator.Validate(code, XppValidator.CodeTypeXpp);

    private static List<string> Rules(string code) => Run(code).Select(v => v.Rule).ToList();

    private static XppViolation? Find(string code, string rule) => Run(code).FirstOrDefault(v => v.Rule == rule);

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    // ── SEL012 — next after select firstOnly ─────────────────────────────────

    [Fact]
    public void Sel012_flags_next_on_a_buffer_fetched_with_firstOnly()
    {
        var code = Lines(
            "",
            "void run()",
            "{",
            "    CustTable custTable;",
            "    select firstOnly custTable where custTable.CustGroup == '10';",
            "    while (custTable)",
            "    {",
            "        next custTable;",
            "    }",
            "}");
        var v = Find(code, "SEL012");
        Assert.NotNull(v);
        Assert.Equal("warning", v.Severity);
        Assert.Equal(8, v.Line);
        Assert.Contains("xpp-select-statement", v.Fix);
    }

    [Fact]
    public void Sel012_accepts_next_after_a_plain_select_or_firstOnly10()
    {
        Assert.DoesNotContain("SEL012", Rules(Lines(
            "void run()",
            "{",
            "    CustTable custTable;",
            "    select custTable;",
            "    next custTable;",
            "    select firstOnly10 custTable;",
            "    next custTable;",
            "}")));
    }

    [Fact]
    public void Sel012_ignores_a_next_before_the_firstOnly_select_or_on_a_buffer_it_did_not_declare()
    {
        Assert.DoesNotContain("SEL012", Rules(Lines(
            "boolean getNext(InventTrans _inventTrans)",
            "{",
            "    if (!list)",
            "    {",
            "        next _inventTrans;",
            "        return _inventTrans.RecId != 0;",
            "    }",
            "    select firstonly forupdate _inventTrans where _inventTrans.RecId == list.current();",
            "    return true;",
            "}")));
    }

    [Fact]
    public void Sel012_stays_quiet_when_any_select_of_the_buffer_has_no_firstOnly()
    {
        Assert.DoesNotContain("SEL012", Rules(Lines(
            "void run()",
            "{",
            "    CustTable custTable;",
            "    select firstOnly custTable;",
            "    select custTable where custTable.CustGroup == '10';",
            "    next custTable;",
            "}")));
    }

    [Fact]
    public void Sel012_does_not_carry_a_firstOnly_from_one_method_to_another()
    {
        Assert.DoesNotContain("SEL012", Rules(Lines(
            "class C",
            "{",
            "    void a()",
            "    {",
            "        CustTable custTable;",
            "        select firstOnly custTable;",
            "    }",
            "    void b(CustTable custTable)",
            "    {",
            "        next custTable;",
            "    }",
            "}")));
    }

    // ── SEL016 — while select whose where tests no field ─────────────────────

    [Fact]
    public void Sel016_flags_a_where_on_local_variables_only()
    {
        var v = Find(Lines(
            "void run()",
            "{",
            "    CustTable custTable;",
            "    boolean found;",
            "    while select custTable where !found",
            "    {",
            "        found = true;",
            "    }",
            "}"), "SEL016");
        Assert.NotNull(v);
        Assert.Equal("warning", v.Severity);
        Assert.Equal(5, v.Line);
        Assert.Contains("xpp-while-select", v.Fix);
    }

    [Fact]
    public void Sel016_accepts_a_field_compared_to_a_local()
    {
        Assert.DoesNotContain("SEL016", Rules(Lines(
            "void run(CustGroupId _group)",
            "{",
            "    CustTable custTable;",
            "    while select custTable where custTable.CustGroup == _group && !stop",
            "    {",
            "    }",
            "}")));
    }

    [Fact]
    public void Sel016_accepts_a_field_of_a_joined_buffer()
    {
        Assert.DoesNotContain("SEL016", Rules(Lines(
            "void run()",
            "{",
            "    SalesTable salesTable;",
            "    SalesLine salesLine;",
            "    while select salesTable",
            "        join salesLine where salesLine.SalesId == salesTable.SalesId",
            "    {",
            "    }",
            "}")));
    }

    [Fact]
    public void Sel016_accepts_the_field_id_form()
    {
        Assert.DoesNotContain("SEL016", Rules(Lines(
            "void run(Common _common, FieldId _fieldId, RecId _id)",
            "{",
            "    while select _common where _common.(_fieldId) == _id",
            "    {",
            "    }",
            "}")));
    }

    [Fact]
    public void Sel016_accepts_an_unqualified_field_name_and_a_field_named_Group()
    {
        Assert.DoesNotContain("SEL016", Rules(Lines(
            "void run(str containerName, RecId _group)",
            "{",
            "    RetailStorageSecurity storageSecurity;",
            "    WorkerGroupAssignment groupAssignment;",
            "    while select storageSecurity where ContainerName == containerName",
            "    {",
            "    }",
            "    while select groupAssignment where groupAssignment.Group == _group",
            "    {",
            "    }",
            "}")));
    }

    [Fact]
    public void Sel016_accepts_a_crosscompany_list_before_the_buffer()
    {
        Assert.DoesNotContain("SEL016", Rules(Lines(
            "void run(DataAreaId _company)",
            "{",
            "    ProjCategory projCategory;",
            "    while select crosscompany : [_company] projCategory where projCategory.CategoryType == 1",
            "    {",
            "    }",
            "}")));
    }

    [Fact]
    public void Sel016_accepts_a_while_select_with_no_where()
        => Assert.DoesNotContain("SEL016", Rules("void run() { CustTable c; while select c { } }"));

    [Fact]
    public void Sel016_flags_a_where_that_tests_another_unselected_buffer()
    {
        Assert.Contains("SEL016", Rules(Lines(
            "void run(CustTable _other)",
            "{",
            "    CustTable custTable;",
            "    while select custTable where _other.CustGroup == '10'",
            "    {",
            "    }",
            "}")));
    }

    // ── SEL017 — forUpdate select and update in different tts blocks ─────────

    [Fact]
    public void Sel017_flags_the_shape_Learn_documents_for_the_ttsLevel_check()
    {
        var code = Lines(
            "",
            "void run()",
            "{",
            "    MyTable myTable;",
            "    ttsbegin;",
            "    select forUpdate myTable;",
            "    myTable.MyField = 'xyz';",
            "    ttscommit;",
            "",
            "    ttsbegin;",
            "    myTable.update();",
            "    ttscommit;",
            "}");
        var v = Find(code, "SEL017");
        Assert.NotNull(v);
        Assert.Equal("warning", v.Severity);
        Assert.Equal(11, v.Line);
        Assert.Equal("myTable.update()", v.Excerpt);
        Assert.Contains("xpp-transaction", v.Fix);
        Assert.Contains("UpdateConflict", v.Fix);
        Assert.Contains("pessimisticLock is always rejected", v.Fix);
    }

    [Fact]
    public void Sel017_accepts_select_and_update_in_one_block_even_with_nested_tts()
    {
        Assert.DoesNotContain("SEL017", Rules(Lines(
            "void run()",
            "{",
            "    MyTable myTable;",
            "    ttsbegin;",
            "    select forUpdate myTable;",
            "    ttsbegin;",
            "    myTable.update();",
            "    ttscommit;",
            "    myTable.delete();",
            "    ttscommit;",
            "}")));
    }

    [Fact]
    public void Sel017_accepts_a_reselect_inside_the_second_block()
    {
        Assert.DoesNotContain("SEL017", Rules(Lines(
            "void run()",
            "{",
            "    MyTable myTable;",
            "    ttsbegin;",
            "    select forUpdate myTable;",
            "    ttscommit;",
            "    ttsbegin;",
            "    select forUpdate myTable where myTable.RecId == 5;",
            "    myTable.update();",
            "    ttscommit;",
            "}")));
    }

    [Fact]
    public void Sel017_accepts_a_buffer_reassigned_in_between()
    {
        Assert.DoesNotContain("SEL017", Rules(Lines(
            "void run()",
            "{",
            "    MyTable myTable;",
            "    ttsbegin;",
            "    select forUpdate myTable;",
            "    ttscommit;",
            "    ttsbegin;",
            "    myTable = MyTable::find(1, true);",
            "    myTable.update();",
            "    ttscommit;",
            "}")));
    }

    [Fact]
    public void Sel017_ignores_a_forUpdate_select_made_outside_any_transaction()
    {
        Assert.DoesNotContain("SEL017", Rules(Lines(
            "void run()",
            "{",
            "    MyTable myTable;",
            "    select forUpdate myTable;",
            "    ttsbegin;",
            "    myTable.update();",
            "    ttscommit;",
            "}")));
    }

    // ── EXC001 — throw Exception::Error with no message ──────────────────────

    [Fact]
    public void Exc001_flags_a_bare_throw_with_nothing_logged()
    {
        var v = Find(Lines(
            "void run(int _qty)",
            "{",
            "    if (_qty < 0)",
            "    {",
            "        throw Exception::Error;",
            "    }",
            "}"), "EXC001");
        Assert.NotNull(v);
        Assert.Equal("warning", v.Severity);
        Assert.Equal(5, v.Line);
        Assert.Contains("throw error(", v.Fix);
        Assert.Contains("xpp-exceptions", v.Fix);
    }

    [Fact]
    public void Exc001_accepts_throw_error()
        => Assert.DoesNotContain("EXC001", Rules("void run() { throw error(\"@SYS1\"); }"));

    [Fact]
    public void Exc001_accepts_a_throw_after_a_message_was_written()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run()",
            "{",
            "    error(\"@SYS1\");",
            "    throw Exception::Error;",
            "}")));
    }

    [Fact]
    public void Exc001_accepts_a_throw_after_a_validate_call_that_may_have_logged()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run(CustTable _c)",
            "{",
            "    if (!_c.validateWrite())",
            "    {",
            "        throw Exception::Error;",
            "    }",
            "}")));
    }

    [Fact]
    public void Exc001_accepts_a_rethrow_inside_catch()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run()",
            "{",
            "    try",
            "    {",
            "        this.doWork();",
            "    }",
            "    catch (Exception::Error)",
            "    {",
            "        throw Exception::Error;",
            "    }",
            "}")));
    }

    [Fact]
    public void Exc001_accepts_a_throw_inside_a_try_which_jumps_to_the_methods_own_catch()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run(str _url)",
            "{",
            "    try",
            "    {",
            "        if (_url == '')",
            "        {",
            "            throw Exception::Error;",
            "        }",
            "    }",
            "    catch",
            "    {",
            "        error('@SYS1');",
            "    }",
            "}")));
    }

    [Fact]
    public void Exc001_accepts_a_throw_guarded_by_an_if_that_calls_a_method()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run()",
            "{",
            "    if (!this.canPost())",
            "    {",
            "        throw Exception::Error;",
            "    }",
            "}")));
    }

    [Fact]
    public void Exc001_is_not_fooled_by_comments_next_to_the_catch_or_inside_the_guarded_block()
    {
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "void run()",
            "{",
            "    try",
            "    {",
            "        this.calc();",
            "    }",
            "    catch (errorEx) // the same as Exception::Error",
            "    {",
            "        throw Exception::Error;",
            "    }",
            "}")));
        Assert.DoesNotContain("EXC001", Rules(Lines(
            "boolean validateDelete()",
            "{",
            "    if (!super())",
            "    {",
            "        // delete needs an exception to abort the transaction",
            "        throw Exception::Error;",
            "    }",
            "    return true;",
            "}")));
    }

    [Fact]
    public void Exc001_leaves_the_other_exception_kinds_alone()
        => Assert.DoesNotContain("EXC001", Rules("void run() { throw Exception::UpdateConflict; }"));

    // ── EXC002 — empty catch block ───────────────────────────────────────────

    [Fact]
    public void Exc002_flags_an_empty_catch_with_and_without_an_exception_type()
    {
        var hits = Run(Lines(
            "void run()",
            "{",
            "    try { this.a(); }",
            "    catch { }",
            "    try { this.b(); }",
            "    catch (Exception::Error)",
            "    {",
            "    }",
            "}")).Where(v => v.Rule == "EXC002").ToList();
        Assert.Equal(2, hits.Count);
        Assert.Equal(new int?[] { 4, 6 }, hits.Select(h => h.Line));
        Assert.Equal("warning", hits[0].Severity);
        Assert.Contains("xpp-exceptions", hits[0].Fix);
    }

    [Fact]
    public void Exc002_accepts_a_catch_that_explains_itself_in_a_comment()
    {
        Assert.DoesNotContain("EXC002", Rules(Lines(
            "void run()",
            "{",
            "    try { this.a(); }",
            "    catch (Exception::Error)",
            "    {",
            "        // Optional cleanup: a failure here is not the caller's concern.",
            "    }",
            "}")));
    }

    [Fact]
    public void Exc002_accepts_a_catch_that_does_something()
        => Assert.DoesNotContain("EXC002", Rules("void run() { try { this.a(); } catch { exceptionTextFallThrough(); } }"));

    // ── TYP002 — conPeek at position 0 ───────────────────────────────────────

    [Fact]
    public void Typ002_flags_conPeek_at_position_zero()
    {
        var v = Find("void run(container _c) { str s = conPeek(_c, 0); }", "TYP002");
        Assert.NotNull(v);
        Assert.Equal("warning", v.Severity);
        Assert.Equal("conPeek(_c, 0)", v.Excerpt);
        Assert.Contains("xpp-data-composite", v.Fix);
    }

    [Fact]
    public void Typ002_accepts_positions_from_one_and_expressions()
        => Assert.DoesNotContain("TYP002",
            Rules("void run(container _c, int i) { str s = conPeek(_c, 1); s = conPeek(_c, i - 0); s = conPeek(_c, 10); }"));

    [Fact]
    public void Typ002_reads_the_second_argument_past_a_nested_call()
        => Assert.Contains("TYP002", Rules("void run() { str s = conPeek(this.pack(1, 2), 0); }"));

    // ── COL001 — a Map constructed with one type ─────────────────────────────

    [Fact]
    public void Col001_flags_new_Map_with_only_one_Types_argument()
    {
        var v = Find("void run() { Map m = new Map(Types::String); }", "COL001");
        Assert.NotNull(v);
        Assert.Equal("error", v.Severity);
        Assert.Equal("new Map(Types::String)", v.Excerpt);
        Assert.Contains("two types", v.Fix);
        Assert.Contains("xpp-data-collection", v.Fix);
    }

    [Fact]
    public void Col001_accepts_two_types_AnyType_values_and_other_constructors()
    {
        // Types::AnyType is shipped 569 times in List, Set, Array and Map: not a defect.
        Assert.DoesNotContain("COL001", Rules(Lines(
            "void run(container _packed)",
            "{",
            "    List l = new List(Types::AnyType);",
            "    Set s = new Set(Types::AnyType);",
            "    Map m = new Map(Types::String, Types::AnyType);",
            "    Map u = Map::create(_packed);",
            "}")));
    }

    // ── EVT003 — delegate shape ──────────────────────────────────────────────

    [Fact]
    public void Evt003_flags_a_delegate_that_returns_a_value()
    {
        var v = Find("delegate boolean onValidating(Common _record) { }", "EVT003");
        Assert.NotNull(v);
        Assert.Equal("error", v.Severity);
        Assert.Contains("EventHandlerResult", v.Fix);
        Assert.Contains("xpp-data-composite", v.Fix);
        Assert.DoesNotContain("never runs", v.Fix);
    }

    [Fact]
    public void Evt003_flags_a_delegate_with_code_in_its_body()
    {
        var v = Find("delegate void onPosted(Common _record) { info(\"x\"); }", "EVT003");
        Assert.NotNull(v);
        Assert.Contains("never runs", v.Fix);
        Assert.DoesNotContain("EventHandlerResult", v.Fix);
    }

    [Fact]
    public void Evt003_accepts_void_delegates_with_empty_bodies_comments_included()
    {
        Assert.DoesNotContain("EVT003", Rules(Lines(
            "delegate void onPosted(Common _record, EventHandlerResult _result)",
            "{",
            "    // Subscribers set the result.",
            "}")));
    }
}
