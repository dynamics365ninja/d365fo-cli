using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Anti-hallucination gate tests: every reference in generated X++ is either
/// proven by the seeded index or reported with the right severity.
/// </summary>
public class ReferenceResolverTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"refres-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public ReferenceResolverTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        Seed();
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) { try { File.Delete(p); } catch { } }
        }
    }

    private void Seed()
    {
        var batch = new ExtractBatch(
            Model: "ApplicationSuite",
            Publisher: "Microsoft",
            Layer: "app",
            IsCustom: false,
            Tables: new[]
            {
                new ExtractedTable("CustTable", "@SYS1234", "x", new[]
                {
                    new ExtractedTableField("AccountNum", "ExtendedDataType", "CustAccount", null, true),
                    new ExtractedTableField("CustGroup", "ExtendedDataType", "CustGroupId", null, false),
                })
                {
                    Methods = new[]
                    {
                        new ExtractedMethod("checkCreditLimit", "boolean checkCreditLimit(real _amount)", "boolean", false),
                    },
                },
            },
            Classes: new[]
            {
                new ExtractedClass("CustBalance", null, false, false, "x", new[]
                {
                    new ExtractedMethod("construct", "static CustBalance construct()", "CustBalance", true),
                    new ExtractedMethod("calc", "real calc(CustTable _custTable, boolean _includeOpen = true)", "real", false),
                }),
                new ExtractedClass("CustBalanceSub", "CustBalance", false, false, "x",
                    Array.Empty<ExtractedMethod>()),
                // Kernel classes the AOT carries only in part: Args has no dataset() on disk.
                new ExtractedClass("Args", null, false, false, "x", new[]
                {
                    new ExtractedMethod("caller", "public Object caller()", "Object", false),
                }),
                new ExtractedClass("Box", null, false, false, "x", new[]
                {
                    new ExtractedMethod("yesNo", "public static DialogButton yesNo(str _text, DialogButton _defaultButton)", "DialogButton", true),
                }),
            },
            Edts: new[] { new ExtractedEdt("CustAccount", null, "String", null, 20) },
            Enums: new[] { new ExtractedEnum("CustVendorBlocked", null, new[] { new ExtractedEnumValue("No", 0, null) }) },
            MenuItems: new[] { new ExtractedMenuItem("CustTableListPage", "Display", "CustTable", "Form", null) },
            CocExtensions: new[] { new ExtractedCoc("SalesTable", "insert", "SalesTable_MyExt_Extension") },
            Labels: new[]
            {
                new ExtractedLabel("MyModel", "en-us", "CustomerCreated", "Customer was created."),
                new ExtractedLabel("SYS", "en-us", "12345", "Some standard text"),
                new ExtractedLabel("SampleLabels", "en-US",
                    "@SampleLabels:TextInvalid",
                    "Enter a message containing between 1 and 60 characters."),
            });
        _repo.ApplyExtract(batch);

        // Extension-added field on CustTable (AxTableExtension path).
        var extBatch = new ExtractBatch(
            Model: "MyModel",
            Publisher: "Me",
            Layer: "usr",
            IsCustom: true,
            Tables: Array.Empty<ExtractedTable>(),
            Classes: Array.Empty<ExtractedClass>(),
            Edts: Array.Empty<ExtractedEdt>(),
            Enums: Array.Empty<ExtractedEnum>(),
            MenuItems: Array.Empty<ExtractedMenuItem>(),
            CocExtensions: Array.Empty<ExtractedCoc>(),
            Labels: Array.Empty<ExtractedLabel>())
        {
            Extensions = new[]
            {
                new ExtractedObjectExtension("Table", "CustTable", "CustTable.MyExt", "x")
                {
                    AddedFields = new[] { new ExtractedTableField("MyCustomField", "ExtendedDataType", "Name", null, false) },
                },
            },
        };
        _repo.ApplyExtract(extBatch);
    }

    private ResolveResult Resolve(string code) => ReferenceResolver.Resolve(code, _repo);

    // ── Intrinsics ───────────────────────────────────────────────────────────

    [Fact]
    public void Known_tableStr_verifies()
    {
        var r = Resolve("str s = tableStr(CustTable);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-intrinsic-target");
        Assert.True(r.VerifiedCount > 0);
    }

    [Fact]
    public void Hallucinated_tableStr_is_error()
    {
        var r = Resolve("str s = tableStr(CustTableFake);");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-intrinsic-target" && v.Severity == "error");
    }

    [Fact]
    public void Hallucinated_field_in_fieldStr_is_error()
    {
        var r = Resolve("str s = fieldStr(CustTable, CustomerName);");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-field" && v.Severity == "error" && v.Identifier == "CustTable.CustomerName");
    }

    [Fact]
    public void Known_field_in_fieldStr_verifies()
    {
        var r = Resolve("str s = fieldStr(CustTable, AccountNum);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-field");
    }

    [Fact]
    public void Extension_added_field_verifies()
    {
        var r = Resolve("str s = fieldStr(CustTable, MyCustomField);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-field");
    }

    [Fact]
    public void Known_menu_item_intrinsic_verifies()
    {
        var r = Resolve("str s = menuItemDisplayStr(CustTableListPage);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-intrinsic-target");
    }

    [Fact]
    public void Enum_intrinsic_verifies()
    {
        var r = Resolve("int n = enumNum(CustVendorBlocked);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-intrinsic-target");
    }

    // ── Kernel / system intrinsics (no AOT index rows) ───────────────────────

    private const string KernelRepro = """
        class KernelIntrinsicReferenceRepro
        {
            public void run()
            {
                str a = methodStr(FormStringControl, lookup);
                str b = methodStr(FormButtonControl, clicked);
                str c = methodStr(FormDateControl, modified);
                int t = tableNum(UserInfo);
                int f1 = fieldNum(UserInfo, id);
                int f2 = fieldNum(UserInfo, name);
                int f3 = fieldNum(UserInfo, Enable);
                int e = extendedTypeNum(UserId);
            }
        }
        """;

    [Fact]
    public void Kernel_intrinsic_repro_has_no_errors_and_all_members_verified()
    {
        var r = Resolve(KernelRepro);
        Assert.DoesNotContain(r.Violations, v => v.Severity == "error");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-intrinsic-target");
        Assert.True(r.VerifiedCount >= 8, $"expected all 8 intrinsics verified, got {r.VerifiedCount}");
    }

    [Theory]
    [InlineData("info(methodStr(FormStringControl, lookup));")]
    [InlineData("info(methodStr(FormButtonControl, clicked));")]
    [InlineData("info(methodStr(FormDateControl, modified));")]
    [InlineData("info(tableNum(UserInfo));")]
    [InlineData("info(fieldNum(UserInfo, id));")]
    [InlineData("info(fieldNum(UserInfo, name));")]
    [InlineData("info(fieldNum(UserInfo, Enable));")]
    [InlineData("info(extendedTypeNum(UserId));")]
    public void Each_kernel_intrinsic_is_accepted(string code)
    {
        var r = Resolve(code);
        Assert.Empty(r.Violations);
        Assert.Equal(1, r.VerifiedCount);
    }

    [Fact]
    public void Kernel_declared_types_and_intrinsics_are_treated_consistently()
    {
        var r = Resolve("""
            UserInfo ui;
            UserId id;
            int t = tableNum(UserInfo);
            int e = extendedTypeNum(UserId);
            """);
        Assert.Empty(r.Violations);
    }

    [Theory]
    [InlineData("info(tableNum(NoSuchTable));")]
    [InlineData("info(classStr(NoSuchClass));")]
    [InlineData("info(extendedTypeNum(NoSuchEdt));")]
    [InlineData("info(tableNum(UserInfoo));")]
    [InlineData("info(extendedTypeNum(UserIdd));")]
    public void Unknown_or_misspelled_targets_remain_blocking(string code)
    {
        var r = Resolve(code);
        Assert.Contains(r.Violations, v => v.Kind == "unknown-intrinsic-target" && v.Severity == "error");
    }

    [Theory]
    [InlineData("info(extendedTypeNum(UserInfo));")]
    [InlineData("info(tableNum(UserId));")]
    [InlineData("info(tableNum(FormStringControl));")]
    public void Kernel_name_used_with_the_wrong_intrinsic_kind_is_blocking(string code)
    {
        var r = Resolve(code);
        Assert.Contains(r.Violations, v => v.Kind == "unknown-intrinsic-target" && v.Severity == "error");
    }

    [Fact]
    public void Misspelled_kernel_table_field_is_error_not_verified()
    {
        var r = Resolve("info(fieldNum(UserInfo, idd));");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-field" && v.Severity == "error" && v.Identifier == "UserInfo.idd");
        Assert.Equal(0, r.VerifiedCount);
    }

    [Fact]
    public void Kernel_table_buffer_fields_use_the_catalog_when_not_indexed()
    {
        var r = Resolve("UserInfo ui; ui.id = 1; ui.idd = 1;");

        var finding = Assert.Single(r.Violations);
        Assert.Equal("unknown-field", finding.Kind);
        Assert.Equal("UserInfo.idd", finding.Identifier);
    }

    [Fact]
    public void Indexed_table_fields_take_precedence_over_the_kernel_catalog()
    {
        _repo.ApplyExtract(new ExtractBatch(
            Model: "TestModel",
            Publisher: "SamplePublisher",
            Layer: "usr",
            IsCustom: true,
            Tables: new[]
            {
                new ExtractedTable("UserInfo", null, "UserInfo.xml", new[]
                {
                    new ExtractedTableField("accountType", "String", null, null, false),
                }),
            },
            Classes: Array.Empty<ExtractedClass>(),
            Edts: Array.Empty<ExtractedEdt>(),
            Enums: Array.Empty<ExtractedEnum>(),
            MenuItems: Array.Empty<ExtractedMenuItem>(),
            CocExtensions: Array.Empty<ExtractedCoc>(),
            Labels: Array.Empty<ExtractedLabel>()));

        var r = Resolve("UserInfo ui; ui.id = 1;");

        Assert.Contains(r.Violations, v =>
            v.Kind == "unknown-field" && v.Identifier == "UserInfo.id");
    }

    [Fact]
    public void Index_hit_wins_over_kernel_catalog_for_application_objects()
    {
        var r = Resolve("str s = fieldStr(CustTable, CustomerName);");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-field" && v.Severity == "error");
    }

    // ── Static access ────────────────────────────────────────────────────────

    [Fact]
    public void Known_static_method_verifies()
    {
        var r = Resolve("CustBalance b = CustBalance::construct();");
        Assert.DoesNotContain(r.Violations, v => v.Severity == "error");
    }

    [Fact]
    public void Hallucinated_static_member_is_error()
    {
        var r = Resolve("CustBalance::newFromCustomer();");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-static-member" && v.Severity == "error");
    }

    [Fact]
    public void Hallucinated_type_in_static_access_is_error()
    {
        var r = Resolve("CustBalanceHelper::construct();");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-type" && v.Severity == "error");
    }

    [Theory]
    [InlineData("No")]
    [InlineData("SampleExtensionValue")]
    public void Enum_value_access_verifies_enum_type(string member)
    {
        var r = Resolve($"if (blocked == CustVendorBlocked::{member}) return;");
        Assert.DoesNotContain(r.Violations, v => v.Identifier.StartsWith("CustVendorBlocked"));
    }

    [Fact]
    public void Kernel_enum_member_from_provider_catalog_verifies()
    {
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>
        {
            ["SecurableType"] = ["MenuItemDisplay", "MenuItemAction"],
        });

        var result = ReferenceResolver.Resolve(
            "SecurableType kind = SecurableType::MenuItemDisplay;", index);

        Assert.DoesNotContain(result.Violations, v => v.Severity == "error");
        Assert.True(result.VerifiedCount > 0);
    }

    [Fact]
    public void Invalid_kernel_enum_member_is_error()
    {
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>
        {
            ["SecurableType"] = ["MenuItemDisplay", "MenuItemAction"],
        });

        var result = ReferenceResolver.Resolve(
            "return SecurableType::NotAValue;", index);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unknown-enum-member" &&
            v.Severity == "error" &&
            v.Identifier == "SecurableType::NotAValue");
    }

    [Fact]
    public void Empty_authoritative_enum_catalog_rejects_all_members()
    {
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>
        {
            ["SecurableType"] = [],
        });

        var result = ReferenceResolver.Resolve("return SecurableType::NotAValue;", index);

        Assert.Contains(result.Violations, v => v.Kind == "unknown-enum-member" && v.Severity == "error");
        Assert.DoesNotContain(result.Violations, v => v.Kind == "unverified-enum-member");
    }

    [Fact]
    public void Kernel_enum_without_provider_catalog_is_reported_unverified()
    {
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>());

        var result = ReferenceResolver.Resolve("return NoYes::Yes;", index);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unverified-enum-member" &&
            v.Severity == "warning" &&
            v.Identifier == "NoYes::Yes");
    }

    [Fact]
    public void Unknown_enum_type_remains_error()
    {
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>());

        var result = ReferenceResolver.Resolve(
            "return InventedKernelEnum::SomeValue;", index);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unknown-type" &&
            v.Severity == "error" &&
            v.Identifier == "InventedKernelEnum::SomeValue");
    }

    [Fact]
    public void Enum_catalog_failure_is_not_downgraded_to_unverified()
    {
        var index = new EnumCatalogReferenceIndex(
            _repo, new Dictionary<string, string[]>(), FailLookup: true);

        var exception = Assert.Throws<InvalidOperationException>(
            () => ReferenceResolver.Resolve("return NoYes::Yes;", index));

        Assert.Equal("Enum catalog failed.", exception.Message);
    }

    [Fact]
    public void Kernel_static_is_not_flagged()
    {
        var r = Resolve("utcdatetime now = DateTimeUtil::utcNow();");
        Assert.DoesNotContain(r.Violations, v => v.Severity == "error");
    }

    [Fact]
    public void Arity_mismatch_is_error()
    {
        var r = Resolve("CustBalance::construct(1, 2, 3);");
        Assert.Contains(r.Violations, v => v.Kind == "arity-mismatch" && v.Severity == "error");
    }

    /// <summary>
    /// The indexed text is judged only when it holds the method's own, complete parameter list.
    /// Standard code produced every one of these.
    /// </summary>
    [Theory]
    [InlineData("#define.maxCol(256)", "1, 2", false)]                              // a macro line, not the declaration
    [InlineData("#ParmMethod(ItemId)", "", false)]
    [InlineData("public static void run(int _a,", "1, 2, 3", false)]               // the first line of a longer one
    [InlineData("static void run(int _a)//, int _b)", "1", false)]                  // a comment after it
    [InlineData("static void run(int _a)//, int _b)", "1, 2", true)]
    [InlineData("static void run(int _a /* (x, y) */, int _b)", "1, 2", false)]
    [InlineData("static void run(int _a, str _b = strFmt('%1,', 2))", "1", false)]
    [InlineData("static void run(int _a, str _b = strFmt('%1,', 2))", "1, 2, 3", true)]
    [InlineData("static void run(int _a, int _b)", "x < y ? x : y, 2", false)]      // a comparison, not a generic type
    [InlineData("static void run(int _a, int _b)", "x > y ? x : y, 2", false)]
    [InlineData("static void run(int _a, int _b)", "x < y ? x : y", true)]
    [InlineData("static void run(int _a, int _b)", "x < y ? x : y, 2, 3", true)]
    [InlineData("static void run(Object _a)", "new Dictionary<str, int>()", false)]
    [InlineData("static void run(Dictionary<str, int> _a)", "1, 2", true)]
    public void Arity_is_judged_on_the_methods_own_parameter_list(string signature, string arguments, bool mismatch)
    {
        _repo.ApplyExtract(ExtractBatch.Empty("FmModel") with
        {
            Classes = [new ExtractedClass("FmRunner", null, false, false, "x", [new ExtractedMethod("run", signature, "void", true)])],
        });

        var hits = Resolve($"void go(int x, int y) {{ FmRunner::run({arguments}); }}").Violations.Where(v => v.Kind == "arity-mismatch");

        Assert.Equal(mismatch ? 1 : 0, hits.Count());
    }

    [Fact]
    public void Inherited_static_method_found_through_chain()
    {
        var r = Resolve("CustBalanceSub::construct();");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-static-member");
    }

    private sealed class EnumCatalogReferenceIndex(
        IReferenceIndex inner,
        IReadOnlyDictionary<string, string[]> enumValues,
        bool FailLookup = false) : IReferenceIndex
    {
        public IReadOnlyList<string> SymbolKinds(string name) => inner.SymbolKinds(name);
        public bool MenuItemExists(string name) => inner.MenuItemExists(name);
        public MethodLookup? FindMethod(string ownerName, string methodName) => inner.FindMethod(ownerName, methodName);
        public MemberResolution LookupMember(string ownerName, string memberName, DeclaringKind kind, string? ignoreExtensionClass = null)
            => inner.LookupMember(ownerName, memberName, kind, ignoreExtensionClass);
        public bool FieldExists(string tableName, string fieldName) => inner.FieldExists(tableName, fieldName);
        public bool LabelExists(string key, string? labelFile) => inner.LabelExists(key, labelFile);
        public bool LabelFileExists(string fileId) => inner.LabelFileExists(fileId);
        public IReadOnlyList<string>? EnumMemberNames(string enumName) =>
            FailLookup ? throw new InvalidOperationException("Enum catalog failed.") :
            enumValues.TryGetValue(enumName, out var names) ? names : inner.EnumMemberNames(enumName);
    }

    // ── Buffer field access ──────────────────────────────────────────────────

    [Fact]
    public void Bound_buffer_hallucinated_field_is_error()
    {
        var code = """
            CustTable custTable;
            select custTable;
            info(strFmt("%1", custTable.CustomerName));
            """;
        var r = Resolve(code);
        Assert.Contains(r.Violations, v => v.Kind == "unknown-field" && v.Identifier == "CustTable.CustomerName");
    }

    [Fact]
    public void Bound_buffer_real_field_and_system_field_verify()
    {
        var code = """
            CustTable custTable;
            select custTable;
            print custTable.AccountNum, custTable.RecId, custTable.MyCustomField;
            """;
        var r = Resolve(code);
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-field");
    }

    [Fact]
    public void Table_builtin_method_verifies()
    {
        var code = """
            CustTable custTable;
            custTable.insert();
            """;
        var r = Resolve(code);
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-method");
    }

    [Fact]
    public void Indexed_table_method_verifies()
    {
        var code = """
            CustTable custTable;
            custTable.checkCreditLimit(100.0);
            """;
        var r = Resolve(code);
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-method");
    }

    [Fact]
    public void Unknown_instance_method_is_warning_not_error()
    {
        var code = """
            CustTable custTable;
            custTable.frobnicate();
            """;
        var r = Resolve(code);
        var hit = r.Violations.Single(v => v.Kind == "unknown-method");
        Assert.Equal("warning", hit.Severity);
    }

    // ── Declared types ───────────────────────────────────────────────────────

    [Fact]
    public void Unknown_declared_type_is_warning()
    {
        var r = Resolve("MadeUpHelperClass helper;");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-type" && v.Severity == "warning");
    }

    [Fact]
    public void A_kernel_edt_parameter_type_is_not_an_unknown_type()
    {
        // DataAreaId, FieldId, ClassId live in the kernel, not in the AOT XML the index reads.
        var r = Resolve("void run(DataAreaId _company, FieldId _field, ClassId _class) { }");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-type");
    }

    [Fact]
    public void A_static_on_a_data_entity_is_unverified_not_an_error()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ApplicationSuiteEntities") with
        {
            DataEntities = new[]
            {
                new ExtractedDataEntity("ForecastStagedImportPlanningDataEntity", null, null, null, null, null, "x",
                    Array.Empty<ExtractedDataEntityField>()),
            },
        });

        var r = Resolve("ForecastStagedImportPlanningDataEntity::RunForecastDemandPlanImportService(1);");

        Assert.DoesNotContain(r.Violations, v => v.Severity == "error");
        Assert.Contains(r.Violations, v => v.Kind == "unverified-static-member" && v.Severity == "warning");
    }

    [Fact]
    public void A_hallucinated_static_on_a_class_is_still_an_error()
    {
        var r = Resolve("CustBalance::noSuchMethod();");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-static-member" && v.Severity == "error");
    }

    [Fact]
    public void A_call_to_a_method_of_the_object_being_edited_resolves_before_the_index_knows_it()
    {
        var code = "static void walk(int _depth) { if (_depth > 0) { ContosoHelper::walk(_depth - 1); ContosoHelper::sibling(); } }";

        var without = ReferenceResolver.Resolve(code, _repo);
        var with = ReferenceResolver.Resolve(code, _repo, "ContosoHelper", new[] { "walk", "sibling" });

        Assert.Contains(without.Violations, v => v.Severity == "error");
        Assert.DoesNotContain(with.Violations, v => v.Severity == "error");
    }

    [Fact]
    public void Kernel_declared_type_verifies()
    {
        var r = Resolve("Map m = new Map(Types::String, Types::String);");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-type");
    }

    // ── Kernel types and members the AOT metadata does not carry (#230) ──────

    [Fact]
    public void Kernel_enums_controls_and_args_members_from_issue_230_verify()
    {
        var code = """
            class Repro
            {
                public void run(Args _args)
                {
                    QueryBuildRange range;
                    DialogButton answer;
                    FormReferenceControl referenceControl;
                    XppPrePostArgs ppa;

                    range.status(RangeStatus::Hidden);
                    answer = Box::yesNo("Continue?", DialogButton::No);

                    if (answer == DialogButton::Yes
                        && _args.dataset() == tableNum(CustTable))
                    {
                        info(_args.caller() ? "a" : "b");
                    }
                }
            }
            """;
        var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>
        {
            ["RangeStatus"] = ["Hidden"],
            ["DialogButton"] = ["No", "Yes"],
        });
        var r = ReferenceResolver.Resolve(code, index);
        Assert.Empty(r.Violations);
    }

    [Fact]
    public void Hallucinated_args_member_is_still_reported()
    {
        var r = Resolve("Args args = new Args();\nargs.frobnicate();");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-method" && v.Identifier == "Args.frobnicate()");
    }

    [Fact]
    public void Kernel_types_from_the_setting_verify_in_static_access_and_declarations()
    {
        var saved = Environment.GetEnvironmentVariable(ReferenceResolver.ExtraKernelTypesKey);
        try
        {
            const string code = "Issue230KernelEnum e = Issue230KernelEnum::Value;\nIssue230KernelClass c;";

            Environment.SetEnvironmentVariable(ReferenceResolver.ExtraKernelTypesKey, null);
            var before = Resolve(code);
            Assert.Contains(before.Violations, v => v.Identifier == "Issue230KernelEnum::Value" && v.Severity == "error");
            Assert.Contains(before.Violations, v => v.Identifier == "Issue230KernelClass");

            Environment.SetEnvironmentVariable(ReferenceResolver.ExtraKernelTypesKey, " Issue230KernelEnum ; issue230kernelclass,");
            var after = Resolve(code);
            Assert.Empty(after.Violations);
            Assert.True(ReferenceResolver.IsKernelType("ISSUE230KERNELENUM"));

            Environment.SetEnvironmentVariable(ReferenceResolver.ExtraKernelTypesKey, "NoYes");
            var index = new EnumCatalogReferenceIndex(_repo, new Dictionary<string, string[]>
            {
                ["NoYes"] = ["No", "Yes"],
            });
            var invalid = ReferenceResolver.Resolve("return NoYes::NotAValue;", index);
            Assert.Contains(invalid.Violations, v => v.Kind == "unknown-enum-member" && v.Severity == "error");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ReferenceResolver.ExtraKernelTypesKey, saved);
        }
    }

    // ── Labels ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Entry")]
    [InlineData("@Entry")]
    [InlineData("SampleTokens:Entry")]
    [InlineData("@SampleTokens:Entry")]
    public void Indexed_label_key_formats_verify(string storedKey)
    {
        _repo.ApplyExtract(new ExtractBatch(
            Model: "SampleModel", Publisher: null, Layer: "usr", IsCustom: true,
            Tables: [], Classes: [], Edts: [], Enums: [], MenuItems: [], CocExtensions: [],
            Labels: [new ExtractedLabel("SampleTokens", "en-us", storedKey, "Sample text.")]));

        var result = Resolve("info(\"@SampleTokens:Entry\");");

        Assert.DoesNotContain(result.Violations, v => v.Kind == "unknown-label");
        Assert.True(result.VerifiedCount > 0);
    }

    [Fact]
    public void Known_modern_label_verifies()
    {
        var r = Resolve("info(\"@MyModel:CustomerCreated\");");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-label");
    }

    [Fact]
    public void Missing_label_in_known_file_is_error()
    {
        var r = Resolve("info(\"@MyModel:DoesNotExist\");");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-label" && v.Severity == "error");
    }

    [Fact]
    public void Full_modern_label_token_stored_as_key_verifies()
    {
        var result = Resolve("return checkFailed(\"@SampleLabels:TextInvalid\");");
        Assert.DoesNotContain(result.Violations, v => v.Kind == "unknown-label");
        Assert.True(result.VerifiedCount > 0);
    }

    [Fact]
    public void Missing_full_token_label_in_known_file_is_error()
    {
        var result = Resolve("return checkFailed(\"@SampleLabels:MissingLabel\");");
        Assert.Contains(result.Violations, v =>
            v.Kind == "unknown-label" &&
            v.Severity == "error" &&
            v.Identifier == "@SampleLabels:MissingLabel");
    }

    [Fact]
    public void Unknown_label_file_is_warning()
    {
        var r = Resolve("info(\"@BrandNewModel:SomeLabel\");");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-label" && v.Severity == "warning");
    }

    [Fact]
    public void Legacy_label_found_verifies()
    {
        var r = Resolve("info(\"@SYS12345\");");
        Assert.DoesNotContain(r.Violations, v => v.Kind == "unknown-label");
    }

    [Fact]
    public void Legacy_label_missing_is_warning()
    {
        var r = Resolve("info(\"@SYS99999\");");
        Assert.Contains(r.Violations, v => v.Kind == "unknown-label" && v.Severity == "warning");
    }

    // ── Comments / strings are inert ─────────────────────────────────────────

    [Fact]
    public void References_in_comments_are_ignored()
    {
        var code = """
            // CustTableFake::frobnicate() should not be resolved
            /* tableStr(NopeTable) neither */
            str s = "CustBalanceHelper::construct()";
            """;
        var r = Resolve(code);
        Assert.Empty(r.Violations);
    }

    // ── Clean generated CoC compiles against the gate ────────────────────────

    [Fact]
    public void Clean_coc_wrapper_passes()
    {
        var code = """
            [ExtensionOf(tableStr(CustTable))]
            final class CustTable_MyExt_Extension
            {
                public boolean checkCreditLimit(real _amount)
                {
                    boolean ret = next checkCreditLimit(_amount);
                    if (this.CustGroup == '')
                    {
                        ret = checkFailed("@MyModel:CustomerCreated");
                    }
                    return ret;
                }
            }
            """;
        var r = Resolve(code);
        Assert.DoesNotContain(r.Violations, v => v.Severity == "error");
    }
}
