using D365FO.Core.Extract;
using D365FO.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// KPIs, aggregate measurements and dimensions, license codes, macro dictionaries and resources
/// were never read into the index: <c>get</c>, <c>models objects</c> and <c>search any</c> could not
/// find them, so an agent concluded they did not exist and wrote a duplicate.
/// </summary>
public sealed class AotObjectsIndexTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365fo-aotobjects-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly MetadataRepository _repo;

    public AotObjectsIndexTests()
    {
        var model = Path.Combine(_dir, "ContosoFleet", "ContosoFleet");
        Write(model, "AxKPI", "ContosoFleetUtilization", """
            <AxKPI xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoFleetUtilization</Name>
              <Label>@ContosoFleet:Utilization</Label>
              <Measurement>ContosoFleetMeasure</Measurement>
              <Value><Measure>TripCount</Measure><MeasureGroup>ContosoFleetTrips</MeasureGroup></Value>
            </AxKPI>
            """);
        Write(model, "AxAggregateMeasurement", "ContosoFleetMeasure", """
            <AxAggregateMeasurement xmlns:i="http://www.w3.org/2001/XMLSchema-instance" xmlns="Microsoft.Dynamics.AX.Metadata.V2">
              <Name>ContosoFleetMeasure</Name>
              <Label>@ContosoFleet:Measure</Label>
              <Usage>StagedEntityStore</Usage>
              <MeasureGroups>
                <AxMeasureGroup xmlns="">
                  <Name>ContosoFleetTrips</Name>
                  <Table>ContosoFleetTripTable</Table>
                </AxMeasureGroup>
              </MeasureGroups>
            </AxAggregateMeasurement>
            """);
        Write(model, "AxAggregateDimension", "ContosoFleetVehicleDimension", """
            <AxAggregateDimension xmlns:i="http://www.w3.org/2001/XMLSchema-instance" xmlns="Microsoft.Dynamics.AX.Metadata.V2">
              <Name>ContosoFleetVehicleDimension</Name>
              <Table>ContosoFleetVehicleTable</Table>
            </AxAggregateDimension>
            """);
        Write(model, "AxLicenseCode", "ContosoFleetLicense", """
            <AxLicenseCode xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoFleetLicense</Name>
              <Label>@ContosoFleet:License</Label>
              <Type>Number</Type>
            </AxLicenseCode>
            """);
        Write(model, "AxMacroDictionary", "ContosoFleetMacros", """
            <AxMacroDictionary xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoFleetMacros</Name>
              <Source>#define.ContosoFleetMaxTrips(100)</Source>
            </AxMacroDictionary>
            """);
        Write(model, "AxClass", "ContosoFleetHelper", """
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoFleetHelper</Name>
              <SourceCode><Declaration><![CDATA[public class ContosoFleetHelper
            {
            }]]></Declaration><Methods /></SourceCode>
            </AxClass>
            """);
        Write(model, "AxResource", "ContosoFleetLogo", """
            <AxResource xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoFleetLogo</Name>
              <FileName>ContosoFleetLogo.png</FileName>
              <TypeOfResource>Images</TypeOfResource>
            </AxResource>
            """);

        _db = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_db);
        _repo.EnsureSchema();
        foreach (var batch in new MetadataExtractor().ExtractAll(_dir))
            _repo.ApplyExtract(batch);
    }

    private static void Write(string model, string folder, string name, string xml)
    {
        var dir = Path.Combine(model, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".xml"), "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + xml);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("ContosoFleetUtilization", "kpi")]
    [InlineData("ContosoFleetMeasure", "aggregatemeasurement")]
    [InlineData("ContosoFleetVehicleDimension", "aggregatedimension")]
    [InlineData("ContosoFleetLicense", "licensecode")]
    [InlineData("ContosoFleetMacros", "macrodictionary")]
    [InlineData("ContosoFleetLogo", "resource")]
    public void Each_kind_is_found_by_name(string name, string kind)
    {
        var row = Assert.Single(_repo.FindObjectsByName(name.ToLowerInvariant()));
        Assert.Equal(kind, row.Kind);
        Assert.Equal(name, row.Name);
        Assert.Equal("ContosoFleet", row.Model);
        Assert.EndsWith(name + ".xml", row.SourcePath);
    }

    [Theory]
    [InlineData("Kpi", "ContosoFleetUtilization", "ContosoFleetMeasure")]
    [InlineData("AggregateMeasurement", "ContosoFleetMeasure", "ContosoFleetTripTable")]
    [InlineData("AggregateDimension", "ContosoFleetVehicleDimension", "ContosoFleetVehicleTable")]
    [InlineData("LicenseCode", "ContosoFleetLicense", "Number")]
    [InlineData("MacroDictionary", "ContosoFleetMacros", null)]
    [InlineData("Resource", "ContosoFleetLogo", "Images: ContosoFleetLogo.png")]
    public void Models_objects_lists_each_kind_with_its_detail(string kind, string name, string? detail)
    {
        Assert.Contains(kind, MetadataRepository.ModelObjectKinds);
        var row = Assert.Single(_repo.ListModelObjects("ContosoFleet", kind));
        Assert.Equal(name, row.Name);
        Assert.Equal(detail, row.Detail);
    }

    [Fact]
    public void Search_any_finds_them()
    {
        var kinds = _repo.FindUsages("ContosoFleet", 100).Select(r => r.Kind).ToHashSet();
        foreach (var k in new[] { "Kpi", "AggregateMeasurement", "AggregateDimension", "LicenseCode", "MacroDictionary", "Resource" })
            Assert.Contains(k, kinds);

        var kpi = _repo.FindUsagesFiltered("Utilization", ["kpi"], 10);
        Assert.Equal("ContosoFleetUtilization", Assert.Single(kpi).Name);
    }

    [Fact]
    public void Re_extract_replaces_the_rows()
    {
        foreach (var batch in new MetadataExtractor().ExtractAll(_dir))
            _repo.ApplyExtract(batch);
        Assert.Single(_repo.ListModelObjects("ContosoFleet", "Kpi"));
    }

    [Fact]
    public void Upgrade_from_v28_re_reads_the_models_that_hold_these_kinds()
    {
        var other = Path.Combine(_dir, "ContosoOther", "ContosoOther", "AxClass", "ContosoOtherHelper.xml");
        _repo.ApplyExtract(ExtractBatch.Empty("ContosoOther") with
        {
            Classes = [new ExtractedClass("ContosoOtherHelper", null, false, false, other, [])],
        });
        using (var conn = new SqliteConnection($"Data Source={_db};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Models SET SourceFingerprint = 'x'; DROP TABLE AotObjects; PRAGMA user_version = 28;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        new MetadataRepository(_db).EnsureSchema();

        using var check = new SqliteConnection($"Data Source={_db};Pooling=False");
        check.Open();
        using var q = check.CreateCommand();
        q.CommandText = "SELECT SourceFingerprint FROM Models WHERE Name = 'ContosoFleet'";
        Assert.Null(q.ExecuteScalar() as string);
        q.CommandText = "SELECT SourceFingerprint FROM Models WHERE Name = 'ContosoOther'";
        Assert.Null(q.ExecuteScalar() as string); // v32 reads every model again
        q.CommandText = "SELECT COUNT(*) FROM AotObjects";
        Assert.Equal(0L, (long)q.ExecuteScalar()!);
    }
}
