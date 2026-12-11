using D365FO.Core.Extract;
using D365FO.Core.FormPatterns;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Field → control through the index: a field typed by an enum EDT such as <c>NoYesId</c> is a
/// <c>CheckBox</c>, as on every shipped form, not a <c>ComboBox</c>.
/// </summary>
public sealed class FieldControlTypesIndexTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fieldctl-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public FieldControlTypesIndexTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("Foundation") with
        {
            Edts = new[]
            {
                new ExtractedEdt("NoYesId", null, "Enum", null, null) { EnumType = "NoYes" },
                // A model's own flag EDT: names no enum, extends NoYesId.
                new ExtractedEdt("ConWebStore", "NoYesId", "Enum", null, null),
                new ExtractedEdt("ConImportStatusId", null, "Enum", null, null) { EnumType = "ConImportStatus" },
                new ExtractedEdt("ConQty", null, "Real", null, null),
            },
            Tables = new[]
            {
                new ExtractedTable("ConStore", null, "x", new[]
                {
                    new ExtractedTableField("WebStore", "ExtendedDataType", "NoYesId", null, false),
                    new ExtractedTableField("Online", "ExtendedDataType", "ConWebStore", null, false),
                    new ExtractedTableField("Status", "ExtendedDataType", "ConImportStatusId", null, false),
                    new ExtractedTableField("Blocked", "EnumType", "NoYes", null, false),
                    new ExtractedTableField("Qty", "ExtendedDataType", "ConQty", null, false),
                    // As the extractor writes an AxTableFieldEnum with <EnumType>: no Type, no EDT.
                    new ExtractedTableField("PriceInclTax", null, null, null, false, EnumType: "NoYes"),
                    new ExtractedTableField("Kind", null, null, null, false, EnumType: "ConImportStatus"),
                }),
            },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("WebStore", "AxFormCheckBoxControl", "CheckBox")]   // EDT NoYesId → enum NoYes
    [InlineData("Online", "AxFormCheckBoxControl", "CheckBox")]     // EDT extends NoYesId, names no enum
    [InlineData("Blocked", "AxFormCheckBoxControl", "CheckBox")]    // typed by the enum itself
    [InlineData("Status", "AxFormComboBoxControl", "ComboBox")]     // any other enum EDT
    [InlineData("Qty", "AxFormRealControl", "Real")]
    [InlineData("PriceInclTax", "AxFormCheckBoxControl", "CheckBox")] // <EnumType>NoYes</EnumType>
    [InlineData("Kind", "AxFormComboBoxControl", "ComboBox")]         // <EnumType> of another enum
    [InlineData("NotAField", "AxFormStringControl", "String")]
    public void A_field_gets_its_control_through_its_EDT_chain(string field, string axType, string typeElement)
    {
        var resolve = FieldControlTypes.Resolver(_repo, "ConStore");

        Assert.NotNull(resolve);
        Assert.Equal((axType, typeElement), resolve!(field));
    }

    [Fact]
    public void An_EDT_the_index_does_not_hold_falls_back_on_its_own_name()
        => Assert.Equal(("AxFormCheckBoxControl", "CheckBox"), FieldControlTypes.For("AxTableFieldEnum", "NoYesId"));

    [Fact]
    public void No_index_or_no_known_table_gives_no_resolver()
    {
        Assert.Null(FieldControlTypes.Resolver(null, "ConStore"));
        Assert.Null(FieldControlTypes.Resolver(_repo, "NotATable"));
    }

    [Fact]
    public void A_generated_simple_list_puts_a_checkbox_on_a_NoYesId_field()
    {
        var xml = XppScaffolder.Form("ConStoreList", "ConStore", FormPattern.SimpleList, null,
            new[] { "WebStore", "Status" }, controlTypeResolver: FieldControlTypes.Resolver(_repo, "ConStore"));

        Assert.Contains("i:type=\"AxFormCheckBoxControl\"", xml);
        Assert.Contains("i:type=\"AxFormComboBoxControl\"", xml);
    }

    [Fact]
    public void For_field_reads_inherited_and_extension_fields_and_is_null_for_an_unknown_field()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ConExt") with
        {
            Tables = new[] { new ExtractedTable("ConWebStoreTable", null, "x", Array.Empty<ExtractedTableField>()) { TableExtends = "ConStore" } },
            Extensions = new[]
            {
                new ExtractedObjectExtension("Table", "ConStore", "ConStore.ConExt", null)
                {
                    AddedFields = new[] { new ExtractedTableField("ConActive", "ExtendedDataType", "NoYesId", null, false) },
                },
            },
        });

        Assert.Equal("CheckBox", FieldControlTypes.ForField(_repo, "ConStore", "webstore")!.Value.TypeElement);
        Assert.Equal("Real", FieldControlTypes.ForField(_repo, "ConWebStoreTable", "Qty")!.Value.TypeElement);   // inherited
        Assert.Equal("CheckBox", FieldControlTypes.ForField(_repo, "ConStore", "ConActive")!.Value.TypeElement); // table extension
        Assert.Equal("ComboBox", FieldControlTypes.ForField(_repo, "ConStore", "Kind")!.Value.TypeElement);
        Assert.Null(FieldControlTypes.ForField(_repo, "ConStore", "NoSuchField"));
        Assert.Null(FieldControlTypes.ForField(_repo, "NoSuchTable", "Qty"));
    }
}
