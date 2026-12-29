using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using System.Xml.Linq;
using Xunit;

namespace D365FO.Core.Tests;

// Both this class and ScaffoldFileWriterJournalTests call ScaffoldFileWriter.Write, which
// (issue #113) journals via the process-wide D365FO_INDEX_DB env var that the journal test
// overrides. A private collection only stopped those two racing each other — separate xUnit
// collections still run in parallel, so any other test writing a scaffold could still observe
// the overridden variable. They now share the assembly-wide, non-parallel Environment
// collection (issue #158).
[Collection(EnvironmentCollectionDefinition.Name)]
public class ExtractPipelineTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-extract-{Guid.NewGuid():N}.sqlite");
    private readonly string _workRoot = Path.Combine(Path.GetTempPath(), $"d365fo-work-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) File.Delete(p);
        }
        if (Directory.Exists(_workRoot)) Directory.Delete(_workRoot, recursive: true);
    }

    [Fact]
    public void ApplyExtract_is_idempotent_and_counts_match()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();

        var batch = new ExtractBatch(
            Model: "Fleet",
            Publisher: "Contoso",
            Layer: "usr",
            IsCustom: true,
            Tables: new[] { new ExtractedTable("FleetVehicle", "Vehicle", "/x/FleetVehicle.xml",
                new[] { new ExtractedTableField("Vin", "ExtendedDataType", "VinEdt", "VIN", true) }) },
            Classes: new[] { new ExtractedClass("FleetService", null, false, true, "/x/FleetService.xml",
                new[] { new ExtractedMethod("run", "public void run()", "void", false) }) },
            Edts: new[] { new ExtractedEdt("VinEdt", null, "String", "VIN", 17) },
            Enums: new[] { new ExtractedEnum("FleetKind", "Kind", new[] { new ExtractedEnumValue("Car", 0, "Car") }) },
            MenuItems: new[] { new ExtractedMenuItem("FleetForm", "Display", "FleetVehicleForm", "Form", null) },
            CocExtensions: new[] { new ExtractedCoc("CustTable", "update", "CustTable_Extension") },
            Labels: new[] { new ExtractedLabel("FleetLabels", "en-us", "VIN", "Vehicle Identification Number") })
        {
            // Extension that adds a field to a DIFFERENT table (CustTable) using the
            // same EDT as the base FleetVehicle.Vin field. Exercises the base +
            // extension union in FindTablesByField (find-fields gap fix).
            Extensions = new[]
            {
                new ExtractedObjectExtension("Table", "CustTable", "CustTable.FleetExtension",
                    "/x/CustTable.FleetExtension.xml")
                {
                    AddedFields = new[]
                    {
                        new ExtractedTableField("FleetVin", "ExtendedDataType", "VinEdt", "Fleet VIN", false),
                    },
                },
            },
        };

        repo.ApplyExtract(batch);
        var counts1 = repo.CountAll();
        Assert.Equal(1, counts1.Tables);
        Assert.Equal(1, counts1.Fields);
        Assert.Equal(1, counts1.Classes);
        Assert.Equal(1, counts1.Enums);
        Assert.Equal(1, counts1.Coc);

        // Re-apply is idempotent — counts must not double.
        repo.ApplyExtract(batch);
        var counts2 = repo.CountAll();
        Assert.Equal(counts1, counts2);

        var en = repo.GetEnum("FleetKind");
        Assert.NotNull(en);
        Assert.Single(en!.Values);

        var usages = repo.FindUsages("Fleet");
        Assert.NotEmpty(usages);

        // Field-level lookup: exact field name and exact EDT name should both
        // resolve to the same table (issue #101 — relation-based results were
        // being confused with actual field membership).
        var byFieldName = repo.FindTablesByField("Vin");
        var hit = Assert.Single(byFieldName);
        Assert.Equal("FleetVehicle", hit.TableName);
        Assert.Equal("VinEdt", hit.EdtName);
        Assert.Equal("base", hit.Source);

        // EDT lookup now spans base-table fields AND extension-added fields, so it
        // reconciles with a direct SQL column query (find-fields gap fix).
        var byEdtName = repo.FindTablesByField("VinEdt");
        Assert.Equal(2, byEdtName.Count);
        Assert.Contains(byEdtName, r => r.TableName == "FleetVehicle" && r.Source == "base");
        var extByEdt = Assert.Single(byEdtName, r => r.Source == "extension");
        Assert.Equal("CustTable", extByEdt.TableName);
        Assert.Equal("CustTable.FleetExtension", extByEdt.ExtensionName);

        // The extension-added field also resolves by its own name and carries provenance.
        var byExtField = repo.FindTablesByField("FleetVin");
        var extHit = Assert.Single(byExtField);
        Assert.Equal("CustTable", extHit.TableName);
        Assert.Equal("extension", extHit.Source);
        Assert.Equal("CustTable.FleetExtension", extHit.ExtensionName);

        Assert.Empty(repo.FindTablesByField("NoSuchFieldOrEdt"));
    }

    [Fact]
    public void FindTablesByField_limit_returns_deterministic_alphabetical_order_across_base_and_extension()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();

        // Base tables declaring "SharedField" directly, inserted in REVERSE
        // alphabetical order so the two alphabetically-earliest names (AlphaTable,
        // BravoTable) are the LAST rows written. Without an ORDER BY before the
        // SQL-side LIMIT, SQLite's unordered scan returns rows in insertion order,
        // so a naive `LIMIT @limit` would truncate away exactly the earliest names
        // before the final in-memory sort ever sees them.
        var baseTableNames = new[]
        {
            "GolfTable", "FoxtrotTable", "EchoTable", "DeltaTable", "CharlieTable", "BravoTable", "AlphaTable",
        };
        var tables = baseTableNames.Select(n => new ExtractedTable(n, null, $"/x/{n}.xml",
            new[] { new ExtractedTableField("SharedField", "String", null, null, false) })).ToArray();

        // Extension-added "SharedField" on further tables, sorting well after the
        // base tables above but also inserted in reverse order, to exercise the
        // same truncation risk on the ExtensionFields query.
        var extTableNames = new[]
        {
            "NovemberTable", "MikeTable", "LimaTable", "KiloTable", "JulietTable", "IndiaTable", "HotelTable",
        };
        var extensions = extTableNames.Select(n => new ExtractedObjectExtension(
            "Table", n, $"{n}.SharedExt", $"/x/{n}.SharedExt.xml")
        {
            AddedFields = new[] { new ExtractedTableField("SharedField", "String", null, null, false) },
        }).ToArray();

        var batch = new ExtractBatch(
            Model: "Shared",
            Publisher: "Contoso",
            Layer: "usr",
            IsCustom: true,
            Tables: tables,
            Classes: Array.Empty<ExtractedClass>(),
            Edts: Array.Empty<ExtractedEdt>(),
            Enums: Array.Empty<ExtractedEnum>(),
            MenuItems: Array.Empty<ExtractedMenuItem>(),
            CocExtensions: Array.Empty<ExtractedCoc>(),
            Labels: Array.Empty<ExtractedLabel>())
        {
            Extensions = extensions,
        };

        repo.ApplyExtract(batch);

        // 14 total matches (7 base + 7 extension); ask for far fewer so the
        // per-source SQL-side LIMIT actually kicks in on both queries.
        var results = repo.FindTablesByField("SharedField", limit: 5);

        Assert.Equal(
            new[] { "AlphaTable", "BravoTable", "CharlieTable", "DeltaTable", "EchoTable" },
            results.Select(r => r.TableName).ToArray());
    }

    [Fact]
    public void MetadataExtractor_reads_a_synthetic_model()
    {
        var model = Path.Combine(_workRoot, "Contoso", "Contoso");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        Directory.CreateDirectory(Path.Combine(model, "AxEnum"));

        File.WriteAllText(Path.Combine(model, "AxTable", "DemoTable.xml"), """
            <AxTable>
              <Name>DemoTable</Name>
              <Label>Demo</Label>
              <Fields>
                <AxTableField>
                  <Name>Code</Name>
                  <ExtendedDataType>Name</ExtendedDataType>
                  <Mandatory>Yes</Mandatory>
                </AxTableField>
              </Fields>
            </AxTable>
            """);
        File.WriteAllText(Path.Combine(model, "AxEnum", "DemoEnum.xml"), """
            <AxEnum>
              <Name>DemoEnum</Name>
              <EnumValues>
                <AxEnumValue><Name>One</Name><Value>0</Value></AxEnumValue>
                <AxEnumValue><Name>Two</Name><Value>1</Value></AxEnumValue>
              </EnumValues>
            </AxEnum>
            """);

        var ex = new MetadataExtractor();
        var batches = ex.ExtractAll(_workRoot).ToList();
        var batch = Assert.Single(batches);
        Assert.Equal("Contoso", batch.Model);
        var table = Assert.Single(batch.Tables);
        Assert.Equal("DemoTable", table.Name);
        var field = Assert.Single(table.Fields);
        Assert.True(field.Mandatory);
        Assert.Equal("Name", field.EdtName);
        var en = Assert.Single(batch.Enums);
        Assert.Equal(2, en.Values.Count);
    }

    [Fact]
    public void MetadataExtractor_synthesizes_positional_values_for_UseEnumValue_No()
    {
        var model = Path.Combine(_workRoot, "Contoso", "Contoso");
        Directory.CreateDirectory(Path.Combine(model, "AxEnum"));
        File.WriteAllText(Path.Combine(model, "AxEnum", "TierEnum.xml"), """
            <AxEnum>
              <Name>TierEnum</Name>
              <UseEnumValue>No</UseEnumValue>
              <IsExtensible>true</IsExtensible>
              <EnumValues>
                <AxEnumValue><Name>Standard</Name></AxEnumValue>
                <AxEnumValue><Name>Silver</Name></AxEnumValue>
                <AxEnumValue><Name>Gold</Name></AxEnumValue>
              </EnumValues>
            </AxEnum>
            """);

        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var en = Assert.Single(Assert.Single(batches).Enums);
        // UseEnumValue=No omits <Value>; the compiled value is positional.
        Assert.Equal(new int?[] { 0, 1, 2 }, en.Values.Select(v => v.Value).ToArray());
    }

    [Fact]
    public void MetadataExtractor_keeps_explicit_values_for_UseEnumValue_Yes()
    {
        var model = Path.Combine(_workRoot, "Contoso", "Contoso");
        Directory.CreateDirectory(Path.Combine(model, "AxEnum"));
        File.WriteAllText(Path.Combine(model, "AxEnum", "GapEnum.xml"), """
            <AxEnum>
              <Name>GapEnum</Name>
              <EnumValues>
                <AxEnumValue><Name>A</Name><Value>10</Value></AxEnumValue>
                <AxEnumValue><Name>B</Name><Value>20</Value></AxEnumValue>
              </EnumValues>
            </AxEnum>
            """);

        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var en = Assert.Single(Assert.Single(batches).Enums);
        Assert.Equal(new int?[] { 10, 20 }, en.Values.Select(v => v.Value).ToArray());
    }

    [Fact]
    public void MetadataExtractor_marks_models_matching_custom_pattern()
    {
        foreach (var name in new[] { "AslCore", "AslFinance", "MsExtensions" })
        {
            var dir = Path.Combine(_workRoot, "Pkg", name, "AxTable");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "T.xml"), "<AxTable><Name>T</Name></AxTable>");
        }

        var ex = new MetadataExtractor();
        var batches = ex.ExtractAll(_workRoot, labelLanguages: null, customModelPatterns: new[] { "Asl*" })
            .ToDictionary(b => b.Model, b => b.IsCustom);

        Assert.True(batches["AslCore"]);
        Assert.True(batches["AslFinance"]);
        Assert.False(batches["MsExtensions"]);
    }

    [Theory]
    [InlineData("classStr")]
    [InlineData("classstr")]
    [InlineData("CLASSSTR")]
    public void MetadataExtractor_detects_ExtensionOf_regardless_of_intrinsic_casing(string intrinsic)
    {
        // X++ is case-insensitive and real AOTs mix the casing freely
        // (classStr / classstr / dataentityviewstr). A case-sensitive match
        // silently dropped those class extensions from CoC indexing.
        var model = Path.Combine(_workRoot, "CocCase", "CocCase");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "CustTableHelper.xml"), $$"""
            <AxClass>
              <Name>CustTableHelper</Name>
              <SourceCode>
                <Declaration>[ExtensionOf({{intrinsic}}(CustTable))]
            final class CustTableHelper
            {
            }</Declaration>
                <Methods>
                  <Method><Name>insert</Name><Source>public void insert() { next insert(); }</Source></Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = Assert.Single(new MetadataExtractor().ExtractAll(_workRoot).ToList());
        var coc = Assert.Single(batch.CocExtensions);
        Assert.Equal("CustTable", coc.TargetClass);
        Assert.Equal("insert", coc.TargetMethod);
    }

    [Fact]
    public void Scaffolder_writes_table_atomically_and_leaves_no_backup_beside_it()
    {
        var target = Path.Combine(_workRoot, "out", "MyTable.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "<old/>");

        var doc = XppScaffolder.Table("MyTable", "Hi", new[] { new TableFieldSpec("A", "Name", null, false) });
        var res = ScaffoldFileWriter.Write(doc, target, overwrite: true);
        Assert.True(File.Exists(target));
        // The pre-image is journaled, so the swap's .bak does not stay in the (model) folder.
        Assert.Null(res.BackupPath);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*.bak"));
        var written = XDocument.Load(target);
        Assert.Equal("AxTable", written.Root!.Name.LocalName);
    }

    [Fact]
    public void MetadataExtractor_AllowDuplicates_Yes_means_duplicate()
    {
        var model = Path.Combine(_workRoot, "PkgFix2", "PkgFix2");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        // Index with AllowDuplicates="Yes"
        File.WriteAllText(Path.Combine(model, "AxTable", "T2.xml"), """
            <AxTable>
              <Name>T2</Name>
              <Indexes>
                <AxTableIndex>
                  <Name>IX_Dup</Name>
                  <AllowDuplicates>Yes</AllowDuplicates>
                  <Fields>
                    <AxTableIndexField><DataField>Code</DataField></AxTableIndexField>
                  </Fields>
                </AxTableIndex>
              </Indexes>
            </AxTable>
            """);
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix2");
        var table = Assert.Single(batch.Tables);
        var ix = Assert.Single(table.Indexes);
        Assert.True(ix.AllowDuplicates, "AllowDuplicates=Yes should be true");
    }

    [Fact]
    public void MetadataExtractor_AllowDuplicates_absent_means_unique()
    {
        var model = Path.Combine(_workRoot, "PkgFix2b", "PkgFix2b");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        // Index WITHOUT AllowDuplicates element — D365FO default is unique
        File.WriteAllText(Path.Combine(model, "AxTable", "T2b.xml"), """
            <AxTable>
              <Name>T2b</Name>
              <Indexes>
                <AxTableIndex>
                  <Name>IX_Unique</Name>
                  <Fields>
                    <AxTableIndexField><DataField>Code</DataField></AxTableIndexField>
                  </Fields>
                </AxTableIndex>
              </Indexes>
            </AxTable>
            """);
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix2b");
        var table = Assert.Single(batch.Tables);
        var ix = Assert.Single(table.Indexes);
        Assert.False(ix.AllowDuplicates, "Missing AllowDuplicates should default to unique (false)");
    }

    [Fact]
    public void MetadataExtractor_reads_table_fields_when_FieldGroups_precede_Fields()
    {
        // Regression: FieldGroups contain their own <Fields> children.
        // The extractor must pick the root-level <Fields>, not a nested one.
        var model = Path.Combine(_workRoot, "PkgFG", "PkgFG");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        File.WriteAllText(Path.Combine(model, "AxTable", "TWithFG.xml"), """
            <AxTable>
              <Name>TWithFG</Name>
              <FieldGroups>
                <AxTableFieldGroup>
                  <Name>AutoReport</Name>
                  <Fields>
                    <AxTableFieldGroupField><DataField>AccountNum</DataField></AxTableFieldGroupField>
                  </Fields>
                </AxTableFieldGroup>
              </FieldGroups>
              <Fields>
                <AxTableFieldString>
                  <Name>AccountNum</Name>
                  <ExtendedDataType>CustAccount</ExtendedDataType>
                  <Mandatory>Yes</Mandatory>
                </AxTableFieldString>
                <AxTableFieldString>
                  <Name>Name</Name>
                  <ExtendedDataType>Name</ExtendedDataType>
                </AxTableFieldString>
              </Fields>
            </AxTable>
            """);
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFG");
        var table = Assert.Single(batch.Tables);
        Assert.Equal(2, table.Fields.Count);
        Assert.Equal("AccountNum", table.Fields[0].Name);
        Assert.Equal("Name", table.Fields[1].Name);
    }

    [Fact]
    public void MetadataExtractor_reads_view_fields_when_FieldGroups_precede_Fields()
    {
        // Regression: AxView puts <FieldGroups> (each with its own empty <Fields>)
        // BEFORE the view's real <Fields> — the layout every shipped view uses. A
        // Descendants() scan matched the field group's empty one first, so views
        // indexed with zero fields.
        var model = Path.Combine(_workRoot, "PkgViewFG", "PkgViewFG");
        Directory.CreateDirectory(Path.Combine(model, "AxView"));
        File.WriteAllText(Path.Combine(model, "AxView", "VWithFG.xml"), """
            <AxView xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>VWithFG</Name>
              <Query>VQuery</Query>
              <FieldGroups>
                <AxTableFieldGroup>
                  <Name>AutoReport</Name>
                  <Fields />
                </AxTableFieldGroup>
              </FieldGroups>
              <Fields>
                <AxViewField i:type="AxViewFieldBound">
                  <Name>AccountNum</Name>
                  <DataField>AccountNum</DataField>
                  <DataSource>CustTable</DataSource>
                </AxViewField>
                <AxViewField i:type="AxViewFieldComputedReal">
                  <Name>Total</Name>
                  <ViewMethod>getTotalSQL</ViewMethod>
                </AxViewField>
              </Fields>
            </AxView>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgViewFG");
        var view = Assert.Single(batch.Views);
        Assert.Equal("VQuery", view.QueryName);
        Assert.Equal(2, view.Fields.Count);
        Assert.Equal("AccountNum", view.Fields[0].Name);
        Assert.Equal("CustTable", view.Fields[0].DataSource);
        // A computed field projects no column — the absence is the correct answer.
        Assert.Equal("Total", view.Fields[1].Name);
        Assert.Null(view.Fields[1].DataSource);
    }

    [Fact]
    public void MetadataExtractor_reads_data_entity_fields_when_FieldGroups_precede_Fields()
    {
        // Regression: AxDataEntityView can contain FieldGroups with nested <Fields>.
        // The extractor must pick the root-level <Fields> with AxDataEntityViewField nodes.
        var model = Path.Combine(_workRoot, "PkgEntityFG", "PkgEntityFG");
        Directory.CreateDirectory(Path.Combine(model, "AxDataEntityView"));
        File.WriteAllText(Path.Combine(model, "AxDataEntityView", "VendVendorGroupEntity.xml"), """
            <AxDataEntityView>
              <Name>VendVendorGroupEntity</Name>
              <FieldGroups>
                <AxTableFieldGroup>
                  <Name>AutoReport</Name>
                  <Fields>
                    <AxTableFieldGroupField><DataField>VendorGroupId</DataField></AxTableFieldGroupField>
                  </Fields>
                </AxTableFieldGroup>
              </FieldGroups>
              <Fields>
                <AxDataEntityViewField>
                  <Name>VendorGroupId</Name>
                  <DataField>VendGroup</DataField>
                  <DataSource>VendGroup</DataSource>
                  <IsMandatory>Yes</IsMandatory>
                </AxDataEntityViewField>
                <AxDataEntityViewField>
                  <Name>Description</Name>
                  <DataField>Name</DataField>
                  <DataSource>VendGroup</DataSource>
                </AxDataEntityViewField>
              </Fields>
            </AxDataEntityView>
            """);

        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgEntityFG");
        var entity = Assert.Single(batch.DataEntities);
        Assert.Equal(2, entity.Fields.Count);
        Assert.Equal("VendorGroupId", entity.Fields[0].Name);
        Assert.Equal("Description", entity.Fields[1].Name);
        Assert.True(entity.Fields[0].IsMandatory);
    }

    [Fact]
    public void MetadataExtractor_reads_form_datasources_when_SourceCode_DataSources_precede_metadata()
    {
        // Regression (issue #99): a form that carries datasource override methods
        // has a form-level <SourceCode><DataSources> block whose <DataSource>
        // children are NOT AxFormDataSource, and it appears BEFORE the metadata
        // <DataSources>. The extractor must still pick the metadata container and
        // index the real datasource, not the (first-in-document) SourceCode one.
        var model = Path.Combine(_workRoot, "PkgFormDS", "PkgFormDS");
        Directory.CreateDirectory(Path.Combine(model, "AxForm"));
        File.WriteAllText(Path.Combine(model, "AxForm", "DemoForm.xml"), """
            <AxForm xmlns="Microsoft.Dynamics.AX.Metadata.V6" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>DemoForm</Name>
              <SourceCode>
                <DataSources xmlns="">
                  <DataSource>
                    <Name>DemoDS</Name>
                    <Methods>
                      <Method><Name>active</Name><Source><![CDATA[public int active(){return super();}]]></Source></Method>
                    </Methods>
                    <Fields />
                  </DataSource>
                </DataSources>
              </SourceCode>
              <DataSources>
                <AxFormDataSource xmlns="">
                  <Name>DemoDS</Name>
                  <Table>DemoTable</Table>
                </AxFormDataSource>
              </DataSources>
              <Design />
            </AxForm>
            """);

        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFormDS");
        var form = Assert.Single(batch.Forms);
        Assert.Equal("DemoForm", form.Name);
        var ds = Assert.Single(form.DataSources);
        Assert.Equal("DemoDS", ds.Name);
        Assert.Equal("DemoTable", ds.Table);
    }

    [Fact]
    public void MetadataExtractor_detects_abstract_with_newline_in_declaration()
    {
        var model = Path.Combine(_workRoot, "PkgFix4", "PkgFix4");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        // Declaration split over a newline (no space on either side of "abstract")
        File.WriteAllText(Path.Combine(model, "AxClass", "BaseClass.xml"), @"
<AxClass>
  <Name>BaseClass</Name>
  <SourceCode>
    <Declaration>public abstract
class BaseClass extends SysOperationServiceBase
{
}</Declaration>
  </SourceCode>
</AxClass>");;
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix4");
        var cls = Assert.Single(batch.Classes);
        Assert.True(cls.IsAbstract, "abstract with trailing newline should be detected by word-boundary regex");
    }

    [Fact]
    public void MetadataExtractor_detects_ExtensionOf_intrinsics_case_insensitively()
    {
        var model = Path.Combine(_workRoot, "PkgCocCase", "PkgCocCase");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Unrelated_Extension.xml"), """
            <AxClass>
              <Name>Unrelated_Extension</Name>
              <SourceCode>
                <Declaration><![CDATA[
            [extensionof(tablestr(CustTable))]
            final class Unrelated_Extension
            {
            }
                ]]></Declaration>
                <Methods>
                  <Method>
                    <Name>update</Name>
                    <Source><![CDATA[public void update() { next update(); }]]></Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgCocCase");
        var coc = Assert.Single(batch.CocExtensions);
        Assert.Equal("CustTable", coc.TargetClass);
        Assert.Equal("update", coc.TargetMethod);
        Assert.Equal("Unrelated_Extension", coc.ExtensionClass);
    }

    [Fact]
    public void MetadataExtractor_today_in_comment_does_not_flag_HasTodayCall()
    {
        var model = Path.Combine(_workRoot, "PkgFix5", "PkgFix5");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "SomeClass.xml"), @"
<AxClass>
  <Name>SomeClass</Name>
  <SourceCode>
    <Methods>
      <Method>
        <Name>run</Name>
        <Source>
public void run()
{
    // NOTE: today() is deprecated, use DateTimeUtil::getToday(...)
    TransDate d = DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone());
}
        </Source>
      </Method>
    </Methods>
  </SourceCode>
</AxClass>");;
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix5");
        var cls = Assert.Single(batch.Classes);
        var method = Assert.Single(cls.Methods);
        Assert.False(method.HasTodayCall,
            "today() inside a // comment must not flag HasTodayCall");
    }

    [Fact]
    public void MetadataExtractor_today_in_string_literal_does_not_flag_HasTodayCall()
    {
        var model = Path.Combine(_workRoot, "PkgFix5b", "PkgFix5b");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "SomeClass2.xml"), @"
<AxClass>
  <Name>SomeClass2</Name>
  <SourceCode>
    <Methods>
      <Method>
        <Name>run</Name>
        <Source>
public void run()
{
    str msg = ""Do not use today() - use DateTimeUtil instead"";
    info(msg);
}
        </Source>
      </Method>
    </Methods>
  </SourceCode>
</AxClass>");
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix5b");
        var cls = Assert.Single(batch.Classes);
        var method = Assert.Single(cls.Methods);
        Assert.False(method.HasTodayCall,
            "today() inside a string literal must not flag HasTodayCall");
    }

    [Fact]
    public void MetadataExtractor_security_skips_disabled_entry_points()
    {
        var model = Path.Combine(_workRoot, "PkgFix10", "PkgFix10");
        Directory.CreateDirectory(Path.Combine(model, "AxSecurityPrivilege"));
        File.WriteAllText(Path.Combine(model, "AxSecurityPrivilege", "FleetPriv.xml"), """
            <AxSecurityPrivilege>
              <Name>FleetPriv</Name>
              <EntryPoints>
                <AxSecurityEntryPointReference>
                  <ObjectName>FleetForm</ObjectName>
                  <ObjectType>MenuItemDisplay</ObjectType>
                  <AccessLevel>Read</AccessLevel>
                </AxSecurityEntryPointReference>
                <AxSecurityEntryPointReference>
                  <ObjectName>FleetOldForm</ObjectName>
                  <ObjectType>MenuItemDisplay</ObjectType>
                  <AccessLevel>Read</AccessLevel>
                  <Enabled>No</Enabled>
                </AxSecurityEntryPointReference>
              </EntryPoints>
            </AxSecurityPrivilege>
            """);
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix10");
        var priv = Assert.Single(batch.Privileges);
        // Only enabled entry point should appear
        var ep = Assert.Single(priv.EntryPoints);
        Assert.Equal("FleetForm", ep.ObjectName);
    }

    [Theory]
    [InlineData("ServiceOperation", "Invoke")]
    [InlineData("MenuItemDisplay", "Delete")]
    public void A_service_operation_grant_with_invoke_is_not_reported_as_delete(string objectType, string expected)
    {
        var model = Path.Combine(_workRoot, "PkgInvoke", "PkgInvoke");
        Directory.CreateDirectory(Path.Combine(model, "AxSecurityPrivilege"));
        File.WriteAllText(Path.Combine(model, "AxSecurityPrivilege", "FleetPriv.xml"), $"""
            <AxSecurityPrivilege>
              <Name>FleetPriv</Name>
              <EntryPoints>
                <AxSecurityEntryPointReference>
                  <Name>reserve</Name>
                  <Grant><Correct>Allow</Correct><Create>Allow</Create><Delete>Allow</Delete><Invoke>Allow</Invoke><Read>Allow</Read><Update>Allow</Update></Grant>
                  <ObjectChildName>reserve</ObjectChildName>
                  <ObjectName>FleetService</ObjectName>
                  <ObjectType>{objectType}</ObjectType>
                </AxSecurityEntryPointReference>
              </EntryPoints>
            </AxSecurityPrivilege>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).Single(b => b.Model == "PkgInvoke");

        Assert.Equal(expected, Assert.Single(Assert.Single(batch.Privileges).EntryPoints).AccessLevel);
    }

    [Fact]
    public void MetadataExtractor_parses_AxMap()
    {
        var model = Path.Combine(_workRoot, "PkgFix11", "PkgFix11");
        Directory.CreateDirectory(Path.Combine(model, "AxMap"));
        File.WriteAllText(Path.Combine(model, "AxMap", "DirPartyAddress.xml"), """
            <AxMap>
              <Name>DirPartyAddress</Name>
              <Label>@SYS12345</Label>
              <Fields>
                <AxMapBaseField>
                  <Name>Street</Name>
                  <ExtendedDataType>LogisticsAddressStreet</ExtendedDataType>
                </AxMapBaseField>
                <AxMapBaseField>
                  <Name>City</Name>
                  <ExtendedDataType>LogisticsAddressCity</ExtendedDataType>
                </AxMapBaseField>
              </Fields>
              <Mappings>
                <AxTableMapping>
                  <MappingTable>LogisticsPostalAddress</MappingTable>
                </AxTableMapping>
                <AxTableMapping>
                  <MappingTable>LogisticsLocationAddress</MappingTable>
                </AxTableMapping>
              </Mappings>
            </AxMap>
            """);
        var batches = new MetadataExtractor().ExtractAll(_workRoot).ToList();
        var batch = batches.Single(b => b.Model == "PkgFix11");
        var map = Assert.Single(batch.Maps);
        Assert.Equal("DirPartyAddress", map.Name);
        Assert.Equal(2, map.Fields.Count);
        Assert.Equal("Street", map.Fields[0].Name);
        Assert.Equal("LogisticsAddressStreet", map.Fields[0].EdtName);
        Assert.Equal(2, map.MappedTables.Count);
        Assert.Contains("LogisticsPostalAddress", map.MappedTables);
    }

    [Fact]
    public void ApplyExtract_roundtrips_AxMaps_and_SearchMaps_finds_them()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();

        var mapField = new ExtractedMapField("Street", "ExtendedDataType", "LogisticsAddressStreet", null);
        var map = new ExtractedMap("DirPartyAddress", "@SYS12345", "/model/AxMap/DirPartyAddress.xml",
            new[] { mapField })
        {
            MappedTables = new[] { "LogisticsPostalAddress" },
        };
        var batch = ExtractBatch.Empty("ApplicationSuite") with { Maps = new[] { map } };

        repo.ApplyExtract(batch);

        // SearchMaps
        var hits = repo.SearchMaps("DirParty");
        var hit = Assert.Single(hits);
        Assert.Equal("DirPartyAddress", hit.Name);
        Assert.Equal("ApplicationSuite", hit.Model);

        // GetMap full detail
        var detail = repo.GetMap("DirPartyAddress");
        Assert.NotNull(detail);
        var field = Assert.Single(detail!.Fields);
        Assert.Equal("Street", field.Name);
        Assert.Equal("LogisticsAddressStreet", field.EdtName);
        var table = Assert.Single(detail.MappedTables);
        Assert.Equal("LogisticsPostalAddress", table);

        // Re-apply is idempotent — no duplicate rows
        repo.ApplyExtract(batch);
        Assert.Single(repo.SearchMaps("DirParty"));
    }

    [Fact]
    public void MetadataExtractor_doc_comment_is_not_the_signature()
    {
        // A doc comment is one of the three things that can legally precede a declaration
        // (blank line, attribute block, comment) and it was the only one not skipped —
        // so every documented method reported "/// <summary>" as its exact signature.
        var model = Path.Combine(_workRoot, "PkgSig1", "PkgSig1");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Documented.xml"), """
            <AxClass>
              <Name>Documented</Name>
              <SourceCode>
                <Methods>
                  <Method>
                    <Name>agreementIsLinked</Name>
                    <Source>
            /// &lt;summary&gt;
            /// Tells whether the agreement is linked.
            /// &lt;/summary&gt;
            /// &lt;returns&gt;true when linked.&lt;/returns&gt;
            display public SalesAgreementIsLinked agreementIsLinked()
            {
                return true;
            }
                    </Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgSig1");
        var method = Assert.Single(Assert.Single(batch.Classes).Methods);
        Assert.Equal("display public SalesAgreementIsLinked agreementIsLinked()", method.Signature);
        Assert.True(method.HasDocComment, "the doc comment is still recorded, just not as the signature");
    }

    [Fact]
    public void MetadataExtractor_line_and_block_comments_are_not_the_signature()
    {
        var model = Path.Combine(_workRoot, "PkgSig2", "PkgSig2");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Commented.xml"), """
            <AxClass>
              <Name>Commented</Name>
              <SourceCode>
                <Methods>
                  <Method>
                    <Name>lineComment</Name>
                    <Source>
            // legacy, kept for the batch job
            public void lineComment()
            {
            }
                    </Source>
                  </Method>
                  <Method>
                    <Name>blockComment</Name>
                    <Source>
            /* ----------------------------
               banner spanning lines
               ---------------------------- */
            protected int blockComment(int _n)
            {
                return _n;
            }
                    </Source>
                  </Method>
                  <Method>
                    <Name>closesOnDeclarationLine</Name>
                    <Source>
            /* opened here
               and closed */ public void closesOnDeclarationLine()
            {
            }
                    </Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgSig2");
        var methods = Assert.Single(batch.Classes).Methods.ToDictionary(m => m.Name, m => m.Signature);
        Assert.Equal("public void lineComment()", methods["lineComment"]);
        Assert.Equal("protected int blockComment(int _n)", methods["blockComment"]);
        Assert.Equal("public void closesOnDeclarationLine()", methods["closesOnDeclarationLine"]);
    }

    [Fact]
    public void MetadataExtractor_comment_before_attribute_still_finds_the_declaration()
    {
        // Comments and attributes interleave: the skip for one must not consume the other.
        var model = Path.Combine(_workRoot, "PkgSig3", "PkgSig3");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Mixed.xml"), """
            <AxClass>
              <Name>Mixed</Name>
              <SourceCode>
                <Methods>
                  <Method>
                    <Name>handler</Name>
                    <Source>
            /// &lt;summary&gt;Handles the event.&lt;/summary&gt;
            [FormEventHandler(
                formStr(CustTable),
                FormEventType::Initialized)]
            public static void handler(FormRun _sender, FormEventArgs _e)
            {
            }
                    </Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgSig3");
        var method = Assert.Single(Assert.Single(batch.Classes).Methods);
        Assert.Equal("public static void handler(FormRun _sender, FormEventArgs _e)", method.Signature);
        Assert.True(method.IsStatic, "IsStatic is derived from the signature, so it was wrong too");
    }

    [Fact]
    public void MetadataExtractor_a_declaration_that_starts_with_static_is_static()
    {
        // The signature line is trimmed, so `static` has no space before it. A search for
        // " static " indexed every such method, `static void main` included, as an instance one.
        var model = Path.Combine(_workRoot, "PkgStatic", "PkgStatic");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Starter.xml"), """
            <AxClass>
              <Name>Starter</Name>
              <SourceCode>
                <Methods>
                  <Method>
                    <Name>main</Name>
                    <Source>
                static void main(Args _args)
                {
                }
                    </Source>
                  </Method>
                  <Method>
                    <Name>staticLike</Name>
                    <Source>
                public void staticLike()
                {
                }
                    </Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgStatic");
        var methods = Assert.Single(batch.Classes).Methods.ToDictionary(m => m.Name, m => m.IsStatic);
        Assert.True(methods["main"]);
        Assert.False(methods["staticLike"]);
    }

    [Fact]
    public void MetadataExtractor_comment_only_source_yields_no_signature()
    {
        var model = Path.Combine(_workRoot, "PkgSig4", "PkgSig4");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "Empty.xml"), """
            <AxClass>
              <Name>Empty</Name>
              <SourceCode>
                <Methods>
                  <Method>
                    <Name>nothing</Name>
                    <Source>
            // everything here is commented out
            // public void nothing() {}
                    </Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgSig4");
        var method = Assert.Single(Assert.Single(batch.Classes).Methods);
        Assert.Equal(string.Empty, method.Signature);
    }


    [Fact]
    public void MetadataExtractor_reads_a_delete_action_from_the_element_the_AOT_writes()
    {
        // AxTableDeleteAction declares `Name, DeleteAction, Relation, Table, Tags` - the related
        // table is <Table>. The extractor looked for <RelatedTable>, which the contract does not
        // have, so it skipped EVERY delete action: measured against a real installation, the
        // index held 0 rows across 214 packages while shipped tables plainly declare them.
        var model = Path.Combine(_workRoot, "PkgDelAct", "PkgDelAct");
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        File.WriteAllText(Path.Combine(model, "AxTable", "ParentTable.xml"), """
            <AxTable>
              <Name>ParentTable</Name>
              <DeleteActions>
                <AxTableDeleteAction>
                  <Name>JournalError</Name>
                  <DeleteAction>Cascade</DeleteAction>
                  <Relation></Relation>
                  <Table>JournalError</Table>
                </AxTableDeleteAction>
              </DeleteActions>
            </AxTable>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgDelAct");
        var action = Assert.Single(Assert.Single(batch.Tables).DeleteActions);
        Assert.Equal("JournalError", action.RelatedTable);
        Assert.Equal("Cascade", action.DeleteAction);
    }

    [Fact]
    public void MetadataExtractor_reads_the_datasource_element_names_the_AOT_writes()
    {
        // Shipped queries use AxQuerySimpleRootDataSource and AxQuerySimpleEmbeddedDataSource.
        // The extractor matched AxQuerySimpleDataSource / AxQueryDataSource, which occur in no
        // shipped query at all - so the index held 4,896 queries and zero datasources, and
        // `get query` answered "no datasources" for every one of them. Only the sample fixtures
        // used the shorter name, which is why the suite stayed green.
        var model = Path.Combine(_workRoot, "PkgQds", "PkgQds");
        Directory.CreateDirectory(Path.Combine(model, "AxQuery"));
        File.WriteAllText(Path.Combine(model, "AxQuery", "RealShapeQuery.xml"), """
            <AxQuery>
              <Name>RealShapeQuery</Name>
              <DataSources>
                <AxQuerySimpleRootDataSource>
                  <Name>CustTable</Name>
                  <Table>CustTable</Table>
                  <DataSources>
                    <AxQuerySimpleEmbeddedDataSource>
                      <Name>CustTrans</Name>
                      <Table>CustTrans</Table>
                      <JoinMode>InnerJoin</JoinMode>
                    </AxQuerySimpleEmbeddedDataSource>
                  </DataSources>
                </AxQuerySimpleRootDataSource>
              </DataSources>
            </AxQuery>
            """);

        var batch = new MetadataExtractor().ExtractAll(_workRoot).ToList().Single(b => b.Model == "PkgQds");
        var query = Assert.Single(batch.Queries);
        Assert.Equal(2, query.DataSources.Count);

        var root = Assert.Single(query.DataSources, d => d.Name == "CustTable");
        Assert.Equal("CustTable", root.Table);
        Assert.Null(root.ParentDs);

        var nested = Assert.Single(query.DataSources, d => d.Name == "CustTrans");
        Assert.Equal("CustTable", nested.ParentDs);
        Assert.Equal("InnerJoin", nested.JoinMode);
    }

    [Theory]
    // The real names.
    [InlineData("AxQuerySimpleRootDataSource", true)]
    [InlineData("AxQuerySimpleEmbeddedDataSource", true)]
    // The fixture spelling, still accepted.
    [InlineData("AxQuerySimpleDataSource", true)]
    // Members of a datasource, which a prefix match would have swept in as datasources.
    [InlineData("AxQuerySimpleDataSourceField", false)]
    [InlineData("AxQuerySimpleDataSourceRange", false)]
    [InlineData("AxQuerySimpleDataSourceRelation", false)]
    [InlineData("AxTableField", false)]
    public void MetadataExtractor_datasource_predicate_matches_only_datasources(string localName, bool expected)
        => Assert.Equal(expected, MetadataExtractor.IsQueryDataSourceElement(localName));

}
