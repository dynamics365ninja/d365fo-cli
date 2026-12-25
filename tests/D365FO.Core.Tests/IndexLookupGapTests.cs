using System.Text.Json;
using D365FO.Core.Analysis;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Lookups the index answered wrongly or not at all: names in another casing, kernel types,
/// table maps, field and return base types, exact names lost among substring hits, and the
/// FormAdaptor packages.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class IndexLookupGapTests : IDisposable
{
    private static readonly string[] SavedKeys =
    [
        "D365FO_BRIDGE_ENABLED", "D365FO_PACKAGES_PATH", "D365FO_CUSTOM_PACKAGES_PATH", "D365FO_EXTRA_PACKAGES_PATH",
        MetadataExtractor.IndexFormAdaptorsKey, D365FoSettings.ConfigDirKey, D365FoProfiles.ProfileKey,
    ];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-indexgaps-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _saved = SavedKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
    private readonly string? _flagProfile = D365FoProfiles.FlagProfile;
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public IndexLookupGapTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var key in SavedKeys) Environment.SetEnvironmentVariable(key, null);
        Environment.SetEnvironmentVariable(D365FoSettings.ConfigDirKey, Path.Combine(_dir, "config"));
        Environment.SetEnvironmentVariable("D365FO_BRIDGE_ENABLED", "0");
        D365FoProfiles.FlagProfile = null;
        D365FoSettings.ClearCacheForTests();

        _db = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
        var mapFile = Path.Combine(_dir, "FmPaymentMap.xml");
        File.WriteAllText(mapFile, MapXml);
        _repo.ApplyExtract(ExtractBatch.Empty("FmModel") with
        {
            Classes = [new ExtractedClass("FmParty", null, false, false, null, [])],
            Edts =
            [
                new ExtractedEdt("FmAccount", null, "String", null, 20),
                new ExtractedEdt("FmAmount", null, "Real", null, null),
            ],
            Enums = [new ExtractedEnum("FmEmploymentType", null, [new ExtractedEnumValue("Full", 0, null)])],
            Tables =
            [
                new ExtractedTable("FmCustTable", null, null,
                [
                    new ExtractedTableField("Account", "ExtendedDataType", "FmAccount", null, true),
                    new ExtractedTableField("Kind", null, null, null, false, "FmEmploymentType"),
                ])
                {
                    Methods =
                    [
                        new ExtractedMethod("find", "public static FmCustTable find(FmAccount _account)", "FmCustTable", true),
                        new ExtractedMethod("balance", "public display FmAmount balance()", "FmAmount", false),
                        new ExtractedMethod("isBlocked", "public NoYes isBlocked()", "NoYes", false),
                        new ExtractedMethod("clearCache", "public void clearCache()", "void", false),
                    ],
                },
                new ExtractedTable("FmCustTableAlias", null, null, []),
                new ExtractedTable("AFmCustTable", null, null, []),
            ],
            Maps =
            [
                new ExtractedMap("FmPaymentMap", null, mapFile,
                [
                    new ExtractedMapField("Account", "FmAccount", "FmAccount", null),
                    // As an index from before the i:type fix stored it: the XML has the type.
                    new ExtractedMapField("Kind", "AxMapBaseField", null, null),
                ]) { MappedTables = ["FmCustTable"] },
            ],
        });
    }

    private const string MapXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <AxMap xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>FmPaymentMap</Name>
          <SourceCode>
            <Declaration><![CDATA[public class FmPaymentMap extends common
        {
        }]]></Declaration>
            <Methods>
              <Method>
                <Name>amount</Name>
                <Source><![CDATA[    /// <summary>The amount.</summary>
            public display FmAmount amount()
            {
                return 0;
            }]]></Source>
              </Method>
              <Method>
                <Name>findAny</Name>
                <Source><![CDATA[    internal static FmPaymentMap findAny()
            {
                return null;
            }]]></Source>
              </Method>
            </Methods>
          </SourceCode>
          <Fields>
            <AxMapBaseField xmlns="" i:type="AxMapFieldString">
              <Name>Account</Name>
              <ExtendedDataType>FmAccount</ExtendedDataType>
            </AxMapBaseField>
            <AxMapBaseField xmlns="" i:type="AxMapFieldEnum">
              <Name>Kind</Name>
              <EnumType>FmEmploymentType</EnumType>
            </AxMapBaseField>
          </Fields>
          <Mappings>
            <AxTableMapping><MappingTable>FmCustTable</MappingTable></AxTableMapping>
          </Mappings>
        </AxMap>
        """;

    public void Dispose()
    {
        foreach (var (key, value) in _saved) Environment.SetEnvironmentVariable(key, value);
        D365FoProfiles.FlagProfile = _flagProfile;
        D365FoSettings.ClearCacheForTests();
        SqlitePool.ReleaseFor(_db);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static JsonElement Json(object? data) => JsonDocument.Parse(D365Json.Serialize(data)).RootElement;

    [Theory]
    [InlineData("class", "fmparty", "FmParty")]
    [InlineData("table", "FMCUSTTABLE", "FmCustTable")]
    [InlineData("enum", "fmemploymenttype", "FmEmploymentType")]
    [InlineData("edt", "fmaccount", "FmAccount")]
    [InlineData("map", "fmpaymentmap", "FmPaymentMap")]
    public void Get_matches_names_in_any_casing_and_answers_with_the_AOT_casing(string kind, string requested, string expected)
    {
        var result = ObjectLookup.FetchResult(_repo, kind, requested);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains($"\"{expected}\"", D365Json.Serialize(result.Data));
    }

    [Theory]
    [InlineData("edt", "CreatedDateTime", "UtcDateTime")]
    [InlineData("edt", "recid", "Int64")]
    [InlineData("edt", "DataAreaId", "String")]
    [InlineData("enum", "NoYes", "Enum")]
    [InlineData("enum", "dialogbutton", "Enum")]
    [InlineData("class", "xSession", null)]
    [InlineData("class", "DateTimeUtil", null)]
    [InlineData("table", "Common", null)]
    public void A_kernel_type_is_answered_as_kernel_not_as_not_found(string kind, string name, string? baseType)
    {
        var result = ObjectLookup.FetchResult(_repo, kind, name);

        Assert.True(result.Ok, result.Error?.Message);
        var data = Json(result.Data);
        Assert.True(data.GetProperty("kernel").GetBoolean());
        Assert.Equal(kind, data.GetProperty("kind").GetString());
        if (baseType is null) Assert.False(data.TryGetProperty("baseType", out _));
        else Assert.Equal(baseType, data.GetProperty("baseType").GetString());
    }

    [Theory]
    [InlineData("class", "RecId", "CLASS_NOT_FOUND")]
    [InlineData("edt", "FmNoSuchEdt", "EDT_NOT_FOUND")]
    [InlineData("table", "xSession", "TABLE_NOT_FOUND")]
    [InlineData("class", "Common", "CLASS_NOT_FOUND")]
    public void A_name_that_is_not_kernel_for_that_kind_is_still_not_found(string kind, string name, string code)
    {
        var result = ObjectLookup.FetchResult(_repo, kind, name);

        Assert.False(result.Ok);
        Assert.Equal(code, result.Error!.Code);
    }

    [Fact]
    public void Map_gives_field_base_types_mapped_tables_and_methods_from_its_xml()
    {
        var result = ObjectLookup.FetchResult(_repo, "map", "FmPaymentMap");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(result.Warnings);
        var data = Json(result.Data);
        var fields = data.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("String", fields["Account"].GetProperty("baseType").GetString());
        Assert.Equal("Enum", fields["Kind"].GetProperty("baseType").GetString());
        Assert.Equal("FmCustTable", Assert.Single(data.GetProperty("mappedTables").EnumerateArray()).GetString());
        var methods = data.GetProperty("methods").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!);
        Assert.Equal("FmAmount", methods["amount"].GetProperty("returnType").GetString());
        Assert.Equal("public display FmAmount amount()", methods["amount"].GetProperty("signature").GetString());
        Assert.Equal("FmPaymentMap", methods["findAny"].GetProperty("returnType").GetString());
        Assert.True(methods["findAny"].GetProperty("isStatic").GetBoolean());
    }

    [Fact]
    public void Unknown_kind_hint_lists_map()
    {
        var result = ObjectLookup.FetchResult(_repo, "widget", "FmPaymentMap");

        Assert.Equal("BAD_INPUT", result.Error!.Code);
        Assert.Contains("map", result.Error.Hint);
    }

    [Fact]
    public void Table_fields_carry_their_base_type()
    {
        var result = ObjectLookup.FetchResult(_repo, "table", "FmCustTable");

        var fields = Json(result.Data).GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("ExtendedDataType", fields["Account"].GetProperty("type").GetString());
        Assert.Equal("String", fields["Account"].GetProperty("baseType").GetString());
        Assert.Equal("Enum", fields["Kind"].GetProperty("baseType").GetString());
    }

    [Fact]
    public void Brief_with_methods_types_each_return_type()
    {
        var details = _repo.GetTableDetails("FmCustTable")!;

        var data = Json(TableBrief.FromIndex(details, _repo.GetEdtBaseType, new TypeDescriber(_repo)));

        var methods = data.GetProperty("methods").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!);
        Assert.Equal(("table", (string?)null, true), Describe(methods["find"]));
        Assert.Equal(("edt", "Real", false), Describe(methods["balance"]));
        Assert.Equal(("enum", "Enum", false), Describe(methods["isBlocked"]));
        Assert.Equal(("primitive", (string?)null, false), Describe(methods["clearCache"]));

        static (string?, string?, bool) Describe(JsonElement m) => (
            m.GetProperty("returnKind").GetString(),
            m.TryGetProperty("returnBaseType", out var b) ? b.GetString() : null,
            m.TryGetProperty("static", out var s) && s.GetBoolean());
    }

    [Fact]
    public void Brief_without_methods_keeps_only_the_count()
    {
        var data = Json(TableBrief.FromIndex(_repo.GetTableDetails("FmCustTable")!, _repo.GetEdtBaseType));

        Assert.Equal(4, data.GetProperty("methodCount").GetInt32());
        Assert.False(data.TryGetProperty("methods", out _));
    }

    [Fact]
    public void An_exact_name_comes_before_the_names_that_contain_it()
    {
        Assert.Equal("FmCustTable", Assert.Single(_repo.FindUsagesFiltered("fmcusttable", ["table"], 1)).Name);
        Assert.Equal("FmCustTable", Assert.Single(_repo.FindUsages("FmCustTable", 1)).Name);
        Assert.Equal("FmCustTable", Assert.Single(_repo.SearchTables("FmCustTable", null, 1)).Name);
    }

    [Fact]
    public void Method_return_types_skip_internal_display_and_edit()
    {
        var methods = MetadataExtractor.MethodSummaries("""
            <AxClass><SourceCode><Methods>
              <Method><Name>a</Name><Source>internal boolean a()
            {
            }</Source></Method>
              <Method><Name>b</Name><Source>public display FmAmount b()
            {
            }</Source></Method>
              <Method><Name>c</Name><Source>edit FmAccount c(boolean _set, FmAccount _value)
            {
            }</Source></Method>
              <Method><Name>d</Name><Source>Internal Static FmCustTable d()
            {
            }</Source></Method>
            </Methods></SourceCode></AxClass>
            """).ToDictionary(m => m.Name);

        Assert.Equal("boolean", methods["a"].ReturnType);
        Assert.Equal("FmAmount", methods["b"].ReturnType);
        Assert.Equal("FmAccount", methods["c"].ReturnType);
        Assert.Equal("FmCustTable", methods["d"].ReturnType);
        Assert.True(methods["d"].IsStatic);
    }

    [Fact]
    public void Extract_records_a_map_field_by_its_concrete_type()
    {
        var root = Path.Combine(_dir, "packages");
        var model = Path.Combine(root, "FmPkg", "FmPkg", "AxMap");
        Directory.CreateDirectory(model);
        File.WriteAllText(Path.Combine(model, "FmPaymentMap.xml"), MapXml);

        var map = Assert.Single(new MetadataExtractor().ExtractAll(root).Single().Maps);

        var kind = map.Fields.Single(f => f.Name == "Kind");
        Assert.Equal("AxMapFieldEnum", kind.Type);
        Assert.Equal("FmAccount", map.Fields.Single(f => f.Name == "Account").Type);
    }

    [Fact]
    public void FormAdaptor_packages_are_indexed_only_when_the_setting_asks()
    {
        var root = Path.Combine(_dir, "adaptors");
        foreach (var package in new[] { "FmSuite", "FmSuiteFormAdaptor" })
        {
            var classes = Path.Combine(root, package, package, "AxClass");
            Directory.CreateDirectory(classes);
            File.WriteAllText(Path.Combine(classes, package + "Thing.xml"), $"<AxClass><Name>{package}Thing</Name></AxClass>");
        }

        string[] Models() => IndexSync.EnumerateModelDirs(root, null).Select(Path.GetFileName).OrderBy(n => n).ToArray()!;

        Assert.Equal(["FmSuite"], Models());
        Assert.Equal(["FmSuite"], new MetadataExtractor().ExtractAll(root).Select(b => b.Model).ToArray());

        Environment.SetEnvironmentVariable(MetadataExtractor.IndexFormAdaptorsKey, "1");
        D365FoSettings.ClearCacheForTests();

        Assert.Equal(["FmSuite", "FmSuiteFormAdaptor"], Models());
        Assert.Equal(["FmSuite", "FmSuiteFormAdaptor"],
            new MetadataExtractor().ExtractAll(root).Select(b => b.Model).OrderBy(n => n).ToArray());
    }
}
