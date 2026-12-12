using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The five static rules the upstream MCP server added after the 1.15.0 wave: DOC001, SET001 and
/// OP001 (upstream 1.16.0), SEL011 (1.22.0) and INT001 (1.26.0). The cases are the upstream
/// tests' own, positive and negative alike: a rule that fires on correct code is worse than no
/// rule, so the no-fire half matters as much as the fire half.
/// </summary>
public class XppValidatorLaterUpstreamRulesTests
{
    private static IReadOnlyList<XppViolation> Run(string code) => XppValidator.Validate(code, XppValidator.CodeTypeXpp);

    private static List<XppViolation> Rule(string code, string rule) => Run(code).Where(v => v.Rule == rule).ToList();

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    // ── INT001 — an interface method with ';' instead of a body ──────────────

    [Fact]
    public void Int001_flags_a_method_header_ending_in_semicolon_inside_the_interface()
    {
        var code = Lines(
            "public interface ContosoRentalPricingI",
            "{",
            "    public void setRentalPeriod(str _from, str _to);",
            "    public real calcPrice()",
            "    {",
            "    }",
            "}");
        var v = Assert.Single(Rule(code, "INT001"));
        Assert.Equal("error", v.Severity);
        Assert.Equal(3, v.Line);
        Assert.Equal("public void setRentalPeriod(str _from, str _to);", v.Excerpt);
        Assert.Contains("public void setRentalPeriod(…) { }", v.Fix);
    }

    [Fact]
    public void Int001_flags_the_csharp_shape_without_modifier_and_with_an_edt_return_type()
    {
        var code = "interface ContosoRentalI\n{\n    AmountMST total();\n    void reset();\n}";
        Assert.Equal(new int?[] { 3, 4 }, Rule(code, "INT001").Select(v => v.Line));
    }

    [Fact]
    public void Int001_flags_methods_written_after_the_declaration_as_axclass_xml_stores_them()
    {
        var code = Lines(
            "public interface ContosoRentalI",
            "{",
            "}",
            "",
            "public void setRentalPeriod(TransDate _from = dateNull(), TransDate _to = maxDate());");
        Assert.Equal(5, Assert.Single(Rule(code, "INT001")).Line);
    }

    [Fact]
    public void Int001_reads_a_header_spanning_several_lines_as_one_statement()
    {
        var code = Lines(
            "interface ContosoRentalI",
            "{",
            "    public void setRentalPeriod(",
            "        TransDate _from,",
            "        TransDate _to);",
            "}");
        Assert.Equal(3, Assert.Single(Rule(code, "INT001")).Line);
    }

    [Fact]
    public void Int001_reports_the_header_line_after_a_doc_comment()
    {
        var code = Lines(
            "internal interface ContosoRentalRefresher",
            "{",
            "}",
            "",
            "    /// <summary>",
            "    /// Refreshes the rental data sources.",
            "    /// </summary>",
            "    public void doRefresh();");
        Assert.Equal(8, Assert.Single(Rule(code, "INT001")).Line);
    }

    [Fact]
    public void Int001_finds_the_method_after_a_block_comment()
    {
        var code = Lines(
            "interface ContosoRentalBatchable",
            "{",
            "}",
            "",
            "    /*",
            "    Returns the rental batch information.",
            "    */",
            "    public ContosoRentalInfo rentalInfo();");
        Assert.Equal(new int?[] { 8 }, Rule(code, "INT001").Select(v => v.Line));
    }

    [Fact]
    public void Int001_accepts_an_array_return_type()
    {
        var code = "public interface ContosoRentalFeatures\n{\n}\n\npublic str[] enabledFeatures();";
        Assert.Single(Rule(code, "INT001"));
    }

    [Fact]
    public void Int001_accepts_interface_methods_with_an_empty_body()
    {
        var code = Lines(
            "public interface ContosoRentalPricingI",
            "{",
            "    public void setRentalPeriod(str _from, str _to)",
            "    {",
            "    }",
            "",
            "    [Hookable(false)]",
            "    public real calcPrice()",
            "    {",
            "    }",
            "}");
        Assert.Empty(Rule(code, "INT001"));
    }

    [Fact]
    public void Int001_ignores_a_class_even_one_that_implements_an_interface()
    {
        var code = Lines(
            "public class ContosoRentalPricing implements ContosoRentalPricingI",
            "{",
            "    TransDate fromDate;",
            "",
            "    public void setRentalPeriod(str _from, str _to)",
            "    {",
            "        fromDate = str2Date(_from, 321);",
            "        this.calcPrice();",
            "    }",
            "}");
        Assert.Empty(Rule(code, "INT001"));
    }

    [Fact]
    public void Int001_ignores_statements_inside_a_method_body_that_follows_the_interface()
    {
        var code = Lines(
            "interface ContosoRentalI",
            "{",
            "}",
            "public void reset()",
            "{",
            "    ContosoRentalTable table = ContosoRentalTable::find(curExt());",
            "    info(strFmt(\"@ContosoExt:Reset\", table.RentalId));",
            "}");
        Assert.Empty(Rule(code, "INT001"));
    }

    [Fact]
    public void Int001_ignores_the_word_interface_in_a_comment_or_a_string()
    {
        var code = Lines(
            "// interface ContosoRentalI",
            "public class ContosoRentalJob",
            "{",
            "    str label = \"interface ContosoRentalI\";",
            "    public void run();",
            "}");
        Assert.Empty(Rule(code, "INT001"));
    }

    // ── DOC001 — /// doc comments are parsed as XML ─────────────────────────

    [Fact]
    public void Doc001_flags_a_bare_ampersand_in_doc_comment_prose_as_a_warning()
    {
        var code = Lines(
            "    /// <summary>",
            "    /// Applies discount & rebate in one pass.",
            "    /// </summary>",
            "    public void apply()",
            "    {",
            "    }");
        var v = Assert.Single(Rule(code, "DOC001"));
        Assert.Equal("warning", v.Severity);
        Assert.Equal(2, v.Line);
        Assert.Contains("BPXmlDocMalformed", v.Fix);
        Assert.Contains("does not survive the write path", v.Fix);
    }

    [Fact]
    public void Doc001_flags_a_bare_less_than()
    {
        Assert.Single(Rule("    /// Runs when version < CTP8.\n    public void m()\n    {\n    }", "DOC001"));
    }

    [Fact]
    public void Doc001_accepts_a_real_character_entity()
    {
        var code = "    /// Discount &amp; rebate, plus &#39;quoted&#39; text.\n    public void apply()\n    {\n    }";
        Assert.Empty(Rule(code, "DOC001"));
    }

    [Fact]
    public void Doc001_accepts_the_xml_tags_doc_comments_are_made_of()
    {
        var code = Lines(
            "    /// <summary>",
            "    /// Finds the record.",
            "    /// </summary>",
            "    /// <param name = \"_accountNum\">The account.</param>",
            "    /// <returns>The record, or an empty buffer.</returns>",
            "    /// <remarks>See <c>CustTable</c> and <see cref=\"find\" />.</remarks>",
            "    public void find()",
            "    {",
            "    }");
        Assert.Empty(Rule(code, "DOC001"));
    }

    [Fact]
    public void Doc001_ignores_an_ampersand_in_ordinary_code_and_in_strings()
    {
        var code = Lines(
            "    public void bits()",
            "    {",
            "        int flags = 1 & 2;",
            "        str text = 'a & b';",
            "        str url = 'file:///a & b';",
            "        boolean both = flags && true;",
            "    }");
        Assert.Empty(Rule(code, "DOC001"));
    }

    // ── SET001 — set-based statements with no where ──────────────────────────

    [Fact]
    public void Set001_flags_update_recordset_without_a_where()
    {
        var code = Lines(
            "    public void raiseAll()",
            "    {",
            "        CustTable custTable;",
            "",
            "        update_recordset custTable",
            "            setting CreditMax = 1000;",
            "    }");
        var v = Assert.Single(Rule(code, "SET001"));
        Assert.Equal(5, v.Line);
        Assert.Equal("update_recordset custTable", v.Excerpt);
    }

    [Fact]
    public void Set001_flags_delete_from_without_a_where_as_a_warning()
    {
        var v = Assert.Single(Rule("public void wipe()\n{\n    CustTable custTable;\n\n    delete_from custTable;\n}", "SET001"));
        Assert.Equal("warning", v.Severity);
    }

    [Theory]
    [InlineData("TmpCustTable tmp;\n    delete_from tmp;")]                                   // Tmp in the type name
    [InlineData("InventSumDeltaTmp delta;\n    delete_from delta;")]                         // Tmp at the end
    [InlineData("CustTable buf;\n    buf.setTmp();\n    delete_from buf;")]                     // setTmp()
    [InlineData("CustTable buf;\n    buf.linkPhysicalTableInstance(_other);\n    delete_from buf;")] // a temp instance
    [InlineData("MyStagingTemp stage;\n    update_recordset stage setting Done = 1;")]          // Temp at the end
    [InlineData("delete_from BAAMetricTargetTmpTable;")]                                  // the table named directly
    public void Set001_stays_quiet_on_a_temporary_buffer(string body)
    {
        Assert.Empty(Rule($"public void wipe()\n{{\n    {body}\n}}", "SET001"));
    }

    [Fact]
    public void Set001_does_not_read_Template_as_a_temporary_table()
    {
        Assert.Single(Rule("public void wipe()\n{\n    SalesQuotationTemplate t;\n    delete_from t;\n}", "SET001"));
    }

    [Fact]
    public void Set001_stays_quiet_when_the_where_comes_after_setting()
    {
        var code = Lines(
            "    public void raiseGroup(CustGroupId _group)",
            "    {",
            "        CustTable custTable;",
            "",
            "        update_recordset custTable",
            "            setting CreditMax = 1000",
            "            where custTable.CustGroup == _group;",
            "    }");
        Assert.Empty(Rule(code, "SET001"));
    }

    [Fact]
    public void Set001_stays_quiet_when_the_where_sits_on_a_joined_table()
    {
        var code = Lines(
            "    public void raiseJoined()",
            "    {",
            "        CustTable custTable;",
            "        CustGroup custGroup;",
            "",
            "        update_recordset custTable",
            "            setting CreditMax = 1000",
            "            join custGroup",
            "                where custGroup.CustGroup == custTable.CustGroup;",
            "    }");
        Assert.Empty(Rule(code, "SET001"));
    }

    [Fact]
    public void Set001_does_not_read_the_words_inside_a_string_literal()
    {
        Assert.Empty(Rule("    public str sql()\n    {\n        return 'delete_from CUSTTABLE';\n    }", "SET001"));
    }

    // ── OP001 — && and || have equal precedence in X++ ──────────────────────

    [Fact]
    public void Op001_flags_an_unparenthesised_or_before_and()
    {
        var v = Assert.Single(Rule("public boolean m(boolean a, boolean b, boolean c)\n{\n    return a || b && c;\n}", "OP001"));
        Assert.Equal("warning", v.Severity);
        Assert.Equal(3, v.Line);
        Assert.Contains("EQUAL precedence", v.Fix);
        Assert.Contains("left to right", v.Fix);
    }

    [Theory]
    [InlineData("return a || (b && c);")]                    // parenthesised: that is the fix
    [InlineData("return (a && (b || c)) || (d && a);")]      // nested groups
    [InlineData("return a && b || c;")]                      // && first groups the same everywhere
    [InlineData("return a && b && c;")]                      // one operator only
    [InlineData("return 'a || b && c';")]                    // inside a literal
    public void Op001_stays_quiet(string statement)
    {
        var code = $"public boolean m(boolean a, boolean b, boolean c, boolean d)\n{{\n    {statement}\n}}";
        Assert.Empty(Rule(code, "OP001"));
    }

    [Fact]
    public void Op001_reads_a_condition_over_several_lines_as_one_expression()
    {
        var code = Lines(
            "public boolean m(boolean a, boolean b, boolean c)",
            "{",
            "    return a",
            "        || b",
            "        && c;",
            "}");
        var v = Assert.Single(Rule(code, "OP001"));
        Assert.Equal(5, v.Line);
    }

    [Theory]
    // The || sits in a group opened on an earlier line and closed before the &&.
    [InlineData("if ((a ||\n        b)\n        && c)\n    {\n    }")]
    [InlineData("if (a\n        && (b\n        || c)\n        && d)\n    {\n    }")]
    // One argument's || does not pair with the next argument's &&.
    [InlineData("this.f(a || b,\n        c && d);")]
    // A conditional's branches are separate expressions.
    [InlineData("x = a || b ?\n        c && d : false;")]
    // A select's where after the join is a new condition.
    [InlineData("select t where t.A || t.B\n        join u where u.C && u.D;")]
    // Statements on consecutive lines are separate.
    [InlineData("x = a || b;\n    y = c && d;")]
    public void Op001_stays_quiet_across_lines(string statement)
    {
        var code = $"public void m(boolean a, boolean b, boolean c, boolean d)\n{{\n    {statement}\n}}";
        Assert.Empty(Rule(code, "OP001"));
    }

    // ── SEL011 — update()/delete() on a buffer not selected for update ───────

    [Fact]
    public void Sel011_flags_update_inside_a_while_select_without_forupdate()
    {
        var code = Lines(
            "PurchTable purchTable;",
            "ttsbegin;",
            "while select purchTable where purchTable.PurchStatus == PurchStatus::Backorder",
            "{",
            "    purchTable.update();",
            "}",
            "ttscommit;");
        var v = Assert.Single(Rule(code, "SEL011"));
        Assert.Equal("warning", v.Severity);
        Assert.Equal(5, v.Line);
        Assert.Equal("purchTable.update()", v.Excerpt);
        Assert.Contains("select forupdate purchTable", v.Fix);
    }

    [Fact]
    public void Sel011_flags_delete_after_a_field_list_select_of_the_buffer()
    {
        var code = Lines(
            "ProjDependency dependency;",
            "while select PredecessorHierarchyTaskId from dependency where dependency.ProjPlanHierarchyId == _id",
            "{",
            "    dependency.delete();",
            "}");
        Assert.Single(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_flags_the_buffer_updated_next_to_the_one_selected_forupdate()
    {
        // Shipped RetailSizeGroupTrans.checkSizeLength: the loop locks sizeGroupTrans2 and
        // updates sizeGroupTrans.
        var code = Lines(
            "RetailSizeGroupTrans sizeGroupTrans, sizeGroupTrans2;",
            "select firstonly sizeGroupTrans where sizeGroupTrans.SizeGroup == this.SizeGroup;",
            "while select forupdate sizeGroupTrans2 where sizeGroupTrans2.SizeGroup == this.SizeGroup",
            "{",
            "    sizeGroupTrans.update();",
            "}");
        Assert.Equal("sizeGroupTrans.update()", Assert.Single(Rule(code, "SEL011")).Excerpt);
    }

    [Theory]
    [InlineData("forupdate")]
    [InlineData("pessimisticlock")]
    [InlineData("optimisticlock")]
    [InlineData("firstonly forupdate")]
    public void Sel011_accepts_a_lock_hint(string hint)
    {
        var code = $"CustTable custTable;\nselect {hint} custTable where custTable.AccountNum == _account;\ncustTable.update();";
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_accepts_a_buffer_refilled_after_its_select()
    {
        var code = Lines(
            "CustTable custTable;",
            "select custTable where custTable.AccountNum == _account;",
            "custTable = CustTable::find(_account, true);",
            "custTable.update();");
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_accepts_a_buffer_given_selectForUpdate()
    {
        var code = Lines(
            "CustTable custTable;",
            "custTable.selectForUpdate(true);",
            "select custTable where custTable.AccountNum == _account;",
            "custTable.update();");
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_does_not_count_a_field_list_entry_as_a_select_of_the_buffer()
    {
        // Shipped DirPartyPostalAddressView.delete: Location is a FIELD in the list.
        var code = Lines(
            "LogisticsLocation location;",
            "DirPartyLocation dirPartyLocation;",
            "location = LogisticsLocation::find(this.Location, true);",
            "select firstonly RecId, Location, Party from dirPartyLocation where dirPartyLocation.Location == this.Location;",
            "location.delete();");
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_does_not_count_a_where_clause_mention_as_a_select_of_the_buffer()
    {
        var code = Lines(
            "CaseAssociation caseAssociation = CaseAssociation::qmsFindRecid(_rec, true);",
            "QMSCAPACaseAssociationInventDim dim;",
            "select count(RecId) from dim where dim.CaseAssociation == caseAssociation.RecId;",
            "caseAssociation.delete();");
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Theory]
    [InlineData("SalesTmpLine tmpLine;\nwhile select tmpLine { tmpLine.delete(); }")]                                  // temp table
    [InlineData("JmgStampJournalTable tmpref = stampJournalTable;\nwhile select tmpref { tmpref.delete(); }")]       // buffer copy
    [InlineData("this.update();")]                                                                                  // this
    [InlineData("public void post(CustTable _custTable)\n{\n    _custTable.update();\n}")]                          // never selected here
    public void Sel011_stays_quiet_where_the_origin_is_unknown(string code)
    {
        Assert.Empty(Rule(code, "SEL011"));
    }

    [Fact]
    public void Sel011_scopes_the_selects_to_the_buffers_own_declaration()
    {
        // The same name selected without forupdate in an EARLIER method is not this buffer.
        var code = Lines(
            "public void a()",
            "{",
            "    CustTable custTable;",
            "    select custTable where custTable.AccountNum == 'x';",
            "}",
            "public void b()",
            "{",
            "    CustTable custTable = CustTable::find('x', true);",
            "    custTable.update();",
            "}");
        Assert.Empty(Rule(code, "SEL011"));
    }
}
