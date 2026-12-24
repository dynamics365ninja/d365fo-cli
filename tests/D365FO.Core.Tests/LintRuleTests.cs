using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Unit tests for Phase 4 lint rules. Uses a synthetic in-memory repo
/// with pre-set extraction flags to verify that each lint query fires on
/// positive fixtures and does not fire on negative fixtures.
/// </summary>
public class LintRuleTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-lint-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;

    public LintRuleTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) File.Delete(p);
        }
    }

    private void ApplyBatch(D365FO.Core.Index.ExtractBatch batch) => _repo.ApplyExtract(batch);

    // Helper: minimal batch with one custom model
    private static D365FO.Core.Index.ExtractBatch MinimalBatch(
        string model,
        IReadOnlyList<D365FO.Core.Index.ExtractedClass> classes,
        IReadOnlyList<D365FO.Core.Index.ExtractedTable>? tables = null) =>
        new(model, "Contoso", "usr", IsCustom: true,
            Tables: tables ?? Array.Empty<D365FO.Core.Index.ExtractedTable>(),
            Classes: classes,
            Edts: Array.Empty<D365FO.Core.Index.ExtractedEdt>(),
            Enums: Array.Empty<D365FO.Core.Index.ExtractedEnum>(),
            MenuItems: Array.Empty<D365FO.Core.Index.ExtractedMenuItem>(),
            CocExtensions: Array.Empty<D365FO.Core.Index.ExtractedCoc>(),
            Labels: Array.Empty<D365FO.Core.Index.ExtractedLabel>());

    // ---- --model / --object filters ----

    [Fact]
    public void Lint_findings_are_filtered_by_model_and_object()
    {
        var hits = new Dictionary<string, IReadOnlyList<LintHit>>
        {
            ["today-usage"] = new[]
            {
                new LintHit("FABHelper::run", "FAB", null),
                new LintHit("FABOther::run", "FAB", null),
                new LintHit("ContosoHelper::run", "Contoso", null),
            },
            ["string-without-edt"] = new[] { new LintHit("FABTable.Note", "FAB", null) },
        };

        var byModel = D365FO.Core.Analysis.LintRules.Filter(hits, "FAB", null);
        var byObject = D365FO.Core.Analysis.LintRules.Filter(hits, null, new[] { "fabhelper", "FABTable" });

        Assert.Equal(2, byModel["today-usage"].Count);
        Assert.Equal(new[] { "FABHelper::run" }, byObject["today-usage"].Select(h => h.TargetName));
        Assert.Single(byObject["string-without-edt"]);
    }

    // ---- cache-lookup-mismatch ----

    [Fact]
    public void CacheLookup_is_judged_against_the_table_group()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"d365fo-lint-tables-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string Table(string name, string group)
            {
                var path = Path.Combine(dir, name + ".xml");
                File.WriteAllText(path, $"<AxTable><Name>{name}</Name><TableGroup>{group}</TableGroup><Fields /></AxTable>");
                return path;
            }

            ApplyBatch(MinimalBatch("ModelA", Array.Empty<D365FO.Core.Index.ExtractedClass>(), new[]
            {
                new D365FO.Core.Index.ExtractedTable("ConParameters", null, Table("ConParameters", "Parameter"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()) { CacheLookup = "Found" },
                new D365FO.Core.Index.ExtractedTable("ConGroup", null, Table("ConGroup", "Group"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()) { CacheLookup = "EntireTable" },
                new D365FO.Core.Index.ExtractedTable("ConTrans", null, Table("ConTrans", "Transaction"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()) { CacheLookup = "EntireTable" },
                new D365FO.Core.Index.ExtractedTable("ConTransFound", null, Table("ConTransFound", "Transaction"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()) { CacheLookup = "Found" },
            }));

            var hits = _repo.FindCacheLookupMismatches();

            var hit = Assert.Single(hits);
            Assert.Equal("ConTrans", hit.TargetName);
            Assert.Contains("TableGroup Transaction", hit.Detail);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---- table-no-index ----

    [Fact]
    public void TableNoIndex_does_not_report_an_InMemory_table()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"d365fo-lint-tables-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string Table(string name, string? tableType)
            {
                var path = Path.Combine(dir, name + ".xml");
                var type = tableType is null ? "" : $"<TableType>{tableType}</TableType>";
                File.WriteAllText(path, $"<AxTable><Name>{name}</Name><Label>@SYS1</Label>{type}<DeleteActions /><Fields /><Indexes /></AxTable>");
                return path;
            }

            ApplyBatch(MinimalBatch("ModelA", Array.Empty<D365FO.Core.Index.ExtractedClass>(), new[]
            {
                new D365FO.Core.Index.ExtractedTable("ContosoTmpBuffer", null, Table("ContosoTmpBuffer", "InMemory"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()),
                new D365FO.Core.Index.ExtractedTable("ContosoTmpDbBuffer", null, Table("ContosoTmpDbBuffer", "TempDB"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()),
                new D365FO.Core.Index.ExtractedTable("ContosoRegular", null, Table("ContosoRegular", null), Array.Empty<D365FO.Core.Index.ExtractedTableField>()),
                new D365FO.Core.Index.ExtractedTable("ContosoNoFile", null, Path.Combine(dir, "missing.xml"), Array.Empty<D365FO.Core.Index.ExtractedTableField>()),
            }));

            var hits = _repo.FindTablesWithoutIndex().Select(h => h.TargetName).ToList();

            Assert.DoesNotContain("ContosoTmpBuffer", hits);
            Assert.Contains("ContosoTmpDbBuffer", hits);
            Assert.Contains("ContosoRegular", hits);
            Assert.Contains("ContosoNoFile", hits);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---- doc-comment-missing ----

    [Fact]
    public void DocCommentMissing_reports_only_public_and_protected_methods()
    {
        D365FO.Core.Index.ExtractedMethod M(string name, string signature) => new(name, signature, "void", false);
        ApplyBatch(MinimalBatch("ModelDoc",
            new[] { new D365FO.Core.Index.ExtractedClass("ContosoDocClass", null, false, false, null, new[]
            {
                M("run", "public void run()"),
                M("implicitPublic", "void implicitPublic()"),
                M("guarded", "protected void guarded()"),
                M("create", "public static ContosoDocClass create()"),
                M("helper", "private void helper()"),
                M("staticHelper", "private static void staticHelper(str _internalName)"),
                M("assemblyOnly", "internal void assemblyOnly()"),
                M("subclassToo", "protected internal void subclassToo()"),
                M("documented", "public void documented()") with { HasDocComment = true },
            }) }));

        var hits = _repo.FindMissingDocCommentMethods().Select(h => h.TargetName).ToList();

        Assert.Equal(
            new[] { "ContosoDocClass::create", "ContosoDocClass::guarded", "ContosoDocClass::implicitPublic", "ContosoDocClass::run", "ContosoDocClass::subclassToo" },
            hits.OrderBy(h => h, StringComparer.Ordinal).ToArray());
    }

    // ---- 4.1 insert-in-loop ----

    [Fact]
    public void InsertInLoop_fires_when_HasInsertInLoop_is_true()
    {
        ApplyBatch(MinimalBatch("ModelA",
            new[] { new D365FO.Core.Index.ExtractedClass("InsertLoopClass", null, false, true, null,
                new[] { new D365FO.Core.Index.ExtractedMethod("badMethod", null, "void", false,
                    HasInsertInLoop: true) }) }));

        var hits = _repo.FindInsertInLoopMethods();
        Assert.Contains(hits, h => h.TargetName == "InsertLoopClass::badMethod");
    }

    [Fact]
    public void InsertInLoop_silent_when_flag_false()
    {
        ApplyBatch(MinimalBatch("ModelB",
            new[] { new D365FO.Core.Index.ExtractedClass("CleanClass", null, false, true, null,
                new[] { new D365FO.Core.Index.ExtractedMethod("goodMethod", null, "void", false) }) }));

        var hits = _repo.FindInsertInLoopMethods();
        Assert.DoesNotContain(hits, h => h.TargetName == "CleanClass::goodMethod");
    }

    // ---- 4.2 nested-select ----

    [Fact]
    public void NestedSelect_fires_when_HasNestedSelect_is_true()
    {
        ApplyBatch(MinimalBatch("ModelC",
            new[] { new D365FO.Core.Index.ExtractedClass("NestedSelectClass", null, false, true, null,
                new[] { new D365FO.Core.Index.ExtractedMethod("query", null, "void", false,
                    HasNestedSelect: true) }) }));

        var hits = _repo.FindNestedSelectMethods();
        Assert.Contains(hits, h => h.TargetName == "NestedSelectClass::query");
    }

    // ---- 4.4 force-literals ----

    [Fact]
    public void ForceLiterals_fires_when_flag_set()
    {
        ApplyBatch(MinimalBatch("ModelD",
            new[] { new D365FO.Core.Index.ExtractedClass("ForceLitClass", null, false, true, null,
                new[] { new D365FO.Core.Index.ExtractedMethod("selectMethod", null, "void", false,
                    HasForceLiterals: true) }) }));

        var hits = _repo.FindForceLiteralsMethods();
        Assert.Contains(hits, h => h.TargetName == "ForceLitClass::selectMethod");
    }

    // ---- 4.5 tts-try-catch ----

    [Fact]
    public void TtsTryCatch_fires_when_flag_set()
    {
        ApplyBatch(MinimalBatch("ModelE",
            new[] { new D365FO.Core.Index.ExtractedClass("TtsClass", null, false, true, null,
                new[] { new D365FO.Core.Index.ExtractedMethod("writeMethod", null, "void", false,
                    HasTryCatchInTts: true) }) }));

        var hits = _repo.FindTtsTryCatchMethods();
        Assert.Contains(hits, h => h.TargetName == "TtsClass::writeMethod");
    }

    // ---- 4.6 batch-no-cango ----

    [Fact]
    public void BatchNoCango_fires_for_RunBaseBatch_whose_canGoBatch_returns_false()
    {
        ApplyBatch(MinimalBatch("ModelF",
            new[] { new D365FO.Core.Index.ExtractedClass("MyBatchJob", null, false, false, null,
                Array.Empty<D365FO.Core.Index.ExtractedMethod>())
            {
                IsRunBaseBatch = true,
                HasCanGoBatch = false,
            } }));

        var hits = _repo.FindRunBaseBatchWithoutCanGoBatch();
        Assert.Contains(hits, h => h.TargetName == "MyBatchJob");
    }

    [Fact]
    public void BatchNoCango_silent_when_HasCanGoBatch_is_true()
    {
        ApplyBatch(MinimalBatch("ModelG",
            new[] { new D365FO.Core.Index.ExtractedClass("GoodBatch", null, false, false, null,
                Array.Empty<D365FO.Core.Index.ExtractedMethod>())
            {
                IsRunBaseBatch = true,
                HasCanGoBatch = true,
            } }));

        var hits = _repo.FindRunBaseBatchWithoutCanGoBatch();
        Assert.DoesNotContain(hits, h => h.TargetName == "GoodBatch");
    }

    // ---- 4.7 public-instance-field ----

    [Fact]
    public void PublicInstanceField_fires_when_flag_set()
    {
        ApplyBatch(MinimalBatch("ModelH",
            new[] { new D365FO.Core.Index.ExtractedClass("BadEncapsulation", null, false, false, null,
                Array.Empty<D365FO.Core.Index.ExtractedMethod>())
            {
                HasPublicInstanceFields = true,
            } }));

        var hits = _repo.FindPublicInstanceFieldClasses();
        Assert.Contains(hits, h => h.TargetName == "BadEncapsulation");
    }
}
