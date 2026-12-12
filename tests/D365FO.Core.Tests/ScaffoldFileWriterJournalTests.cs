using System.Xml.Linq;
using D365FO.Core.Journal;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Verifies that <see cref="ScaffoldFileWriter"/> — the single choke point every
/// <c>generate *</c> CLI command and the MCP <c>generate_object</c> tool funnel disk writes
/// through — journals every write (issue #113) without the caller having to opt in.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ScaffoldFileWriterJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sfw-journal-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string? _prevIndexDb;

    public ScaffoldFileWriterJournalTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "index", "d365fo-index.sqlite");
        _prevIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _dbPath);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _prevIndexDb);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ModificationJournal Journal() => ModificationJournal.ForIndex();

    /// <summary>
    /// <c>generate entity --overwrite</c> left <c>&lt;file&gt;.xml.bak</c> beside every entity and
    /// privilege, in the version-controlled model folder. The journal holds the pre-image, so the
    /// .bak goes once the entry is written.
    /// </summary>
    [Fact]
    public void An_overwrite_journals_the_pre_image_and_leaves_no_backup()
    {
        var path = Path.Combine(_dir, "AxTable", "ConBak.xml");
        ScaffoldFileWriter.Write(TableDoc("ConBak"), path);

        var result = ScaffoldFileWriter.Write(TableDoc("ConBak"), path, overwrite: true);

        Assert.Null(result.BackupPath);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bak"));
        var update = Journal().List(10).First();
        Assert.Equal(JournalOperation.Update, update.Operation);
        Assert.Contains("<Name>ConBak</Name>", update.PreImage);
    }

    [Fact]
    public void An_overwrite_keeps_the_backup_when_the_journal_cannot_be_written()
    {
        // A file where the journal folder should be: the journal cannot be created.
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_dbPath)!, "journal"), "not a folder");
        var path = Path.Combine(_dir, "AxTable", "ConKeep.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "<AxTable><Name>Before</Name></AxTable>");

        var result = ScaffoldFileWriter.Write(TableDoc("ConKeep"), path, overwrite: true);

        Assert.Equal(path + ".bak", result.BackupPath);
        Assert.Contains("Before", File.ReadAllText(result.BackupPath!));
    }

    private static XDocument TableDoc(string name) => XDocument.Parse(
        $"<AxTable xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>{name}</Name></AxTable>");

    /// <summary>
    /// The staging table generated with an entity points back at it (DataEntity relation); left
    /// behind after the entity is deleted, it fails the VS build with "Table '…' does not exist".
    /// </summary>
    [Theory]
    [InlineData(false, "ConVehicleEntity", false)]   // the entity's own staging table goes with it
    [InlineData(true, "ConVehicleEntity", true)]     // --keep-staging
    [InlineData(false, "SomeOtherEntity", true)]     // a table that does not point back is not the entity's
    public void Deleting_a_data_entity_takes_its_own_staging_table_along(bool keepStaging, string stagingPointsAt, bool stagingKept)
    {
        var fields = new[] { new EntityFieldSpec("VehicleId", "VehicleId", true) };
        var entityPath = Path.Combine(_dir, "AxDataEntityView", "ConVehicleEntity.xml");
        var stagingPath = Path.Combine(_dir, "AxTable", "ConVehicleEntityStaging.xml");
        ScaffoldFileWriter.Write(XppScaffolder.DataEntity("ConVehicleEntity", "FmVehicle", fields: fields,
            dataManagementEnabled: true, keyFields: ["VehicleId"]), entityPath);
        ScaffoldFileWriter.Write(XppScaffolder.EntityStagingTable("ConVehicleEntityStaging", fields,
            entityName: stagingPointsAt, keyFields: ["VehicleId"]), stagingPath);

        var result = AotObjectDeleter.Delete("data-entity", "ConVehicleEntity", null, entityPath, null, keepStaging);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(File.Exists(entityPath));
        Assert.Equal(stagingKept, File.Exists(stagingPath));
        var reported = System.Text.Json.JsonSerializer.SerializeToElement(result.Data).GetProperty("stagingTable");
        Assert.Equal(stagingKept ? null : "ConVehicleEntityStaging", reported.GetString());
        if (!stagingKept) Assert.Equal("ConVehicleEntityStaging", Journal().Peek()!.ObjectName);   // undo restores it first
    }

    [Fact]
    public void Deleting_a_data_entity_names_the_privileges_that_still_grant_it()
    {
        var entityPath = Path.Combine(_dir, "AxDataEntityView", "ConVehicleEntity.xml");
        ScaffoldFileWriter.Write(XppScaffolder.DataEntity("ConVehicleEntity", "FmVehicle", keyFields: ["VehicleId"]), entityPath);
        ScaffoldFileWriter.Write(XppScaffolder.Privilege("ConVehicleEntityMaintain", null, null, dataEntity: "ConVehicleEntity", dataEntityAccess: "maintain"),
            Path.Combine(_dir, "AxSecurityPrivilege", "ConVehicleEntityMaintain.xml"));

        var result = AotObjectDeleter.Delete("data-entity", "ConVehicleEntity", null, entityPath, null);

        Assert.True(result.Ok, result.Error?.Message);
        var warning = Assert.Single(result.Warnings ?? [], w => w.Contains("still grants"));
        Assert.Contains("--kind securityprivilege --name ConVehicleEntityMaintain", warning);
        Assert.True(File.Exists(Path.Combine(_dir, "AxSecurityPrivilege", "ConVehicleEntityMaintain.xml")));   // warned, not deleted
    }

    [Fact]
    public void Write_of_a_new_file_journals_a_tombstone_create()
    {
        var path = Path.Combine(_dir, "AxTable", "BrandNew.xml");
        ScaffoldFileWriter.Write(TableDoc("BrandNew"), path);

        var entry = Journal().Peek();

        Assert.NotNull(entry);
        Assert.Equal(JournalOperation.Create, entry!.Operation);
        Assert.True(entry.IsTombstone);
        Assert.Null(entry.PreImage);
        Assert.Equal("BrandNew", entry.ObjectName);
        Assert.Equal("Table", entry.Kind);
        Assert.Equal(JournalWritePath.Disk, entry.WritePath);
        Assert.Equal(Path.GetFullPath(path), entry.TargetPath);
    }

    [Fact]
    public void Write_over_an_existing_file_journals_an_update_with_the_preimage()
    {
        var path = Path.Combine(_dir, "AxTable", "Existing.xml");
        ScaffoldFileWriter.Write(TableDoc("Existing"), path);
        var firstWriteText = File.ReadAllText(path);

        ScaffoldFileWriter.Write(TableDoc("Existing"), path, overwrite: true);

        var entry = Journal().Peek();

        Assert.NotNull(entry);
        Assert.Equal(JournalOperation.Update, entry!.Operation);
        Assert.False(entry.IsTombstone);
        Assert.Equal(firstWriteText, entry.PreImage);
    }

    [Fact]
    public void Undo_of_a_generate_style_create_removes_the_file()
    {
        var path = Path.Combine(_dir, "AxTable", "Scratch.xml");
        ScaffoldFileWriter.Write(TableDoc("Scratch"), path);
        Assert.True(File.Exists(path));

        var journal = Journal();
        var result = UndoEngine.Undo(journal, 1, dryRun: false);

        Assert.True(result.AllOk);
        Assert.False(File.Exists(path));
    }
}
