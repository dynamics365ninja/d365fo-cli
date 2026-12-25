using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A CoC row kept only the first identifier of <c>[ExtensionOf(…Str(…))]</c>. A wrapper of the
/// form data source <c>formDataSourceStr(ContosoVehicle, ContosoVehicle)</c> and a wrapper of the
/// table <c>tableStr(ContosoVehicle)</c> were the same row, so <c>find coc ContosoVehicle</c>
/// mixed them, and a method the form wrapper adds resolved on a ContosoVehicle table buffer.
/// </summary>
public class CocTargetKindTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-cockind-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public CocTargetKindTests()
    {
        _dbPath = Path.Combine(_root, "index.sqlite");
        var model = Path.Combine(_root, "Packages", "ContosoFleet", "ContosoFleet");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        Directory.CreateDirectory(Path.Combine(model, "AxTable"));
        File.WriteAllText(Path.Combine(model, "AxTable", "ContosoVehicle.xml"), """
            <?xml version="1.0" encoding="utf-8"?>
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoVehicle</Name>
              <SourceCode><Declaration><![CDATA[public class ContosoVehicle extends common
            {
            }]]></Declaration><Methods /></SourceCode>
              <Fields />
            </AxTable>
            """);
        Class(model, "ContosoVehicle_Extension", "[ExtensionOf(tableStr(ContosoVehicle))]", "validateWrite");
        Class(model, "ContosoVehicleForm_DS_Extension", "[ExtensionOf(formDataSourceStr(ContosoVehicle, ContosoVehicle))]", "parmContosoOverride");
        Class(model, "ContosoVehicleForm_Ok_Extension", "[ExtensionOf(formControlStr(ContosoVehicle, ContosoOkButton))]", "clicked");
        Class(model, "ContosoVehicleForm_Id_Extension", "[ExtensionOf(formDataFieldStr(ContosoVehicle, ContosoVehicle, VehicleId))]", "validate");
        Class(model, "ContosoVehicleForm_Extension", "[ExtensionOf(formStr(ContosoVehicle))]", "init");
        // No attribute: the target is inferred from the name, and nothing says what kind it is.
        Class(model, "ContosoFleetHelper_Extension", "", "describe");

        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(Path.Combine(_root, "Packages")))
            _repo.ApplyExtract(batch, sourceFingerprint: "fp-" + batch.Model);
    }

    private static void Class(string model, string name, string attribute, string method)
        => File.WriteAllText(Path.Combine(model, "AxClass", name + ".xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>{{name}}</Name>
              <SourceCode>
                <Declaration><![CDATA[{{attribute}}
            final class {{name}}
            {
            }]]></Declaration>
                <Methods>
                  <Method><Name>{{method}}</Name><Source><![CDATA[public void {{method}}() { next {{method}}(); }]]></Source></Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Each_row_keeps_the_target_kind_and_element()
    {
        var rows = _repo.FindCocExtensions("ContosoVehicle").ToDictionary(r => r.ExtensionClass);

        Assert.Equal(5, rows.Count);
        Assert.Equal(("table", (string?)null), (rows["ContosoVehicle_Extension"].TargetKind, rows["ContosoVehicle_Extension"].TargetElement));
        Assert.Equal(("formdatasource", "ContosoVehicle"), (rows["ContosoVehicleForm_DS_Extension"].TargetKind, rows["ContosoVehicleForm_DS_Extension"].TargetElement));
        Assert.Equal(("formcontrol", "ContosoOkButton"), (rows["ContosoVehicleForm_Ok_Extension"].TargetKind, rows["ContosoVehicleForm_Ok_Extension"].TargetElement));
        Assert.Equal(("formdatafield", "ContosoVehicle.VehicleId"), (rows["ContosoVehicleForm_Id_Extension"].TargetKind, rows["ContosoVehicleForm_Id_Extension"].TargetElement));
        Assert.Equal(("form", (string?)null), (rows["ContosoVehicleForm_Extension"].TargetKind, rows["ContosoVehicleForm_Extension"].TargetElement));
    }

    [Fact]
    public void A_target_inferred_from_the_class_name_has_no_kind()
    {
        var row = Assert.Single(_repo.FindCocExtensions("ContosoFleetHelper"));
        Assert.Null(row.TargetKind);
        Assert.Null(row.TargetElement);
    }

    [Fact]
    public void A_form_wrapper_method_does_not_resolve_on_the_table_buffer()
    {
        Assert.Null(_repo.FindMethod("ContosoVehicle", "parmContosoOverride"));
        Assert.Null(_repo.FindMethod("ContosoVehicle", "clicked"));
        Assert.NotNull(_repo.FindMethod("ContosoVehicle", "validateWrite"));
    }

    [Fact]
    public void LookupMember_counts_only_extensions_of_the_same_kind()
    {
        Assert.Equal(MemberState.Contributed,
            _repo.LookupMember("ContosoVehicle", "validateWrite", DeclaringKind.Table).State);
        Assert.NotEqual(MemberState.Contributed,
            _repo.LookupMember("ContosoVehicle", "parmContosoOverride", DeclaringKind.Table).State);
    }

    [Fact]
    public void Validate_references_reports_a_form_wrapper_method_called_on_a_table_buffer()
    {
        static string Code(string call) => $$"""
            public class ContosoCaller
            {
                public void run()
                {
                    ContosoVehicle vehicle;
                    vehicle.{{call}}();
                }
            }
            """;

        var formMethod = ReferenceResolver.Resolve(Code("parmContosoOverride"), _repo);
        Assert.Contains(formMethod.Violations, v => v.Identifier.Contains("parmContosoOverride", StringComparison.Ordinal));

        var tableMethod = ReferenceResolver.Resolve(Code("validateWrite"), _repo);
        Assert.DoesNotContain(tableMethod.Violations, v => v.Identifier.Contains("validateWrite", StringComparison.Ordinal));
    }

    [Fact]
    public void Upgrading_a_v28_index_adds_the_columns_and_re_extracts_models_with_coc_rows()
    {
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoNoCoc"), sourceFingerprint: "fp-ContosoNoCoc");
        using (var conn = new SqliteConnection(_repo.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE CocExtensions DROP COLUMN TargetKind; " +
                              "ALTER TABLE CocExtensions DROP COLUMN TargetElement; PRAGMA user_version = 28;";
            cmd.ExecuteNonQuery();
        }

        var upgraded = new MetadataRepository(_dbPath);
        Assert.True(upgraded.EnsureSchema());

        var fingerprints = upgraded.GetModelFingerprints();
        Assert.Null(fingerprints["ContosoFleet"]);
        Assert.Null(fingerprints["ContosoNoCoc"]); // v32 reads every model again
        // Rows from before the upgrade read as "kind unknown" until the re-extract.
        Assert.All(upgraded.FindCocExtensions("ContosoVehicle"), r => Assert.Null(r.TargetKind));
    }
}
