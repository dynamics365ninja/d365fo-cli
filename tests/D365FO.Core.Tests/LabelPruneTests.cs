using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365FO.Core;
using D365FO.Core.Index;
using D365FO.Core.Labels;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>labels prune --unused</c>: a dry run by default, the index decides what is unused, and a
/// key the model's XML mentions anywhere is kept.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class LabelPruneTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"labelprune-{Guid.NewGuid():N}");
    private readonly string _model;
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public LabelPruneTests()
    {
        _model = Path.Combine(_root, "FleetManagement", "FleetManagement");
        _dbPath = Path.Combine(_root, "index.sqlite");

        Write("AxLabelFile/LabelResources/en-US/FleetManagement.en-US.label.txt",
            "Vehicle=Vehicle\n ;The vehicle a rental is for\nUnused=Nobody uses this\nOtherModel=Used by another model\n"
            + "InComment=Only named in a comment\n");
        Write("AxLabelFile/LabelResources/de/FleetManagement.de.label.txt",
            "Vehicle=Fahrzeug\nUnused=Niemand\nOtherModel=Anderes Modell\nInComment=Nur im Kommentar\n");
        Write("AxLabelFile/LabelResources/en-US/FleetManagement_ExtensionSYS.en-US.label.txt",
            "ExtUnused=An extension nobody uses\n");

        Write("AxTable/FmVehicle.xml", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxTable xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicle</Name>
              <Label>@FleetManagement:Vehicle</Label>
            </AxTable>
            """);
        Write("AxClass/FmVehicleService.xml", """
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>FmVehicleService</Name>
              <SourceCode>
                <Declaration><![CDATA[
            public class FmVehicleService
            {
                // was @FleetManagement:InComment before the rename
            }
            ]]></Declaration>
              </SourceCode>
            </AxClass>
            """);

        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("FleetReporting") with
        {
            IsCustom = true,
            Tables = new[] { new ExtractedTable("FmRentalReport", "@FleetManagement:OtherModel", "x", Array.Empty<ExtractedTableField>()) },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_model, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string LabelFile(string language) =>
        Path.Combine(_model, "AxLabelFile", "LabelResources", language, $"FleetManagement.{language}.label.txt");

    private static JsonElement Data(ToolResult<object> result)
    {
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data);
    }

    [Fact]
    public void Without_apply_nothing_is_written_and_the_plan_is_listed()
    {
        var before = File.ReadAllText(LabelFile("en-US"));

        var data = Data(LabelPrune.Run(_repo, null, _model, null, apply: false, limit: 50));

        Assert.True(data.GetProperty("dryRun").GetBoolean());
        var entry = Assert.Single(data.GetProperty("prune").EnumerateArray());
        Assert.Equal("@FleetManagement:Unused", entry.GetProperty("label").GetString());
        Assert.Equal(new[] { "de", "en-US" }, entry.GetProperty("languages").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(2, data.GetProperty("counts").GetProperty("entries").GetInt32());
        Assert.Equal(before, File.ReadAllText(LabelFile("en-US")));
    }

    [Fact]
    public void A_key_another_indexed_model_uses_is_not_pruned()
    {
        var data = Data(LabelPrune.Run(_repo, null, _model, null, apply: false, limit: 50));

        Assert.DoesNotContain(data.GetProperty("prune").EnumerateArray(),
            e => e.GetProperty("label").GetString() == "@FleetManagement:OtherModel");
    }

    [Fact]
    public void A_key_the_model_mentions_only_in_a_comment_is_kept_and_listed()
    {
        var data = Data(LabelPrune.Run(_repo, null, _model, null, apply: false, limit: 50));

        var kept = Assert.Single(data.GetProperty("kept").EnumerateArray());
        Assert.Equal("@FleetManagement:InComment", kept.GetProperty("label").GetString());
    }

    [Fact]
    public void A_label_file_extension_is_left_alone_with_a_warning()
    {
        var result = LabelPrune.Run(_repo, null, _model, null, apply: false, limit: 50);
        var data = Data(result);

        Assert.DoesNotContain(data.GetProperty("prune").EnumerateArray(),
            e => e.GetProperty("label").GetString()!.Contains("ExtUnused", StringComparison.Ordinal));
        Assert.Contains(result.Warnings!, w => w.Contains("FleetManagement_ExtensionSYS", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_removes_the_key_and_its_comment_from_every_language_and_keeps_the_rest()
    {
        var data = Data(LabelPrune.Run(_repo, null, _model, null, apply: true, limit: 50));

        Assert.False(data.GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, data.GetProperty("counts").GetProperty("entries").GetInt32());
        Assert.Equal("d365fo undo --steps 2", data.GetProperty("undo").GetString());
        foreach (var language in new[] { "en-US", "de" })
        {
            var text = File.ReadAllText(LabelFile(language));
            Assert.DoesNotContain("Unused=", text);
            Assert.Contains("Vehicle=", text);
            Assert.Contains("OtherModel=", text);
            Assert.Contains("InComment=", text);
        }
    }

    [Fact]
    public void Without_the_index_prune_is_refused()
    {
        var result = LabelPrune.Run(null, null, _model, null, apply: false, limit: 50);
        Assert.Equal(D365FoErrorCodes.NoIndex, result.Error?.Code);
    }

    [Fact]
    public void A_model_Microsoft_publishes_is_refused()
    {
        var descriptor = Path.Combine(_root, "FleetManagement", "Descriptor", "FleetManagement.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(descriptor)!);
        File.WriteAllText(descriptor, "<AxModelInfo><Publisher>Microsoft Corporation</Publisher></AxModelInfo>");

        var result = LabelPrune.Run(_repo, null, _model, null, apply: true, limit: 50);

        Assert.Equal("FOREIGN_MODEL", result.Error?.Code);
        Assert.Contains("Unused=", File.ReadAllText(LabelFile("en-US")));
    }

    [Fact]
    public void An_unknown_label_file_is_refused_with_the_model_files_named()
    {
        var result = LabelPrune.Run(_repo, null, _model, "FleetNope", apply: false, limit: 50);

        Assert.Equal("FILE_NOT_FOUND", result.Error?.Code);
        Assert.Contains("FleetManagement", result.Error!.Hint);
    }

    private string[] Pruned() => Data(LabelPrune.Run(_repo, null, _model, null, apply: false, limit: 50))
        .GetProperty("prune").EnumerateArray().Select(e => e.GetProperty("label").GetString()!).ToArray();

    /// <summary>A second package next to the model's, on disk and not in the index.</summary>
    private void WriteOtherPackage(string reference, string file, string content)
    {
        void Put(string relative, string text)
        {
            var path = Path.Combine(_root, "FleetPortal", relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        Directory.CreateDirectory(Path.Combine(_root, "FleetManagement", "Descriptor"));
        Put("Descriptor/FleetPortal.xml", $"<AxModelInfo><ModuleReferences><string>{reference}</string></ModuleReferences></AxModelInfo>");
        Put("FleetPortal/" + file, content);
    }

    [Theory]
    [InlineData("AxTable/FmPortal.xml", "<AxTable><Name>FmPortal</Name><Fields><AxTableField><Name>F</Name><HelpText>@FleetManagement:Unused</HelpText></AxTableField></Fields></AxTable>")]
    [InlineData("AxForm/FmPortal.xml", "<AxForm><Name>FmPortal</Name><Design><Caption>@FleetManagement:Unused</Caption></Design></AxForm>")]
    [InlineData("AxClass/FmPortal.xml", "<AxClass><Name>FmPortal</Name><SourceCode><Methods><Method><Name>m</Name><Source><![CDATA[ info(\"@FleetManagement:Unused\"); ]]></Source></Method></Methods></SourceCode></AxClass>")]
    [InlineData("AxResource/ResourceContent/Html/FmPortal.html", "<p>@FleetManagement:Unused</p>")]
    public void A_use_the_index_does_not_hold_in_a_referencing_model_keeps_the_key(string file, string content)
    {
        WriteOtherPackage("FleetManagement", file, content);

        Assert.Empty(Pruned());
    }

    [Fact]
    public void A_model_that_does_not_reference_the_package_is_not_read()
    {
        WriteOtherPackage("ApplicationSuite", "AxTable/FmPortal.xml", "<AxTable><HelpText>@FleetManagement:Unused</HelpText></AxTable>");

        Assert.Equal(["@FleetManagement:Unused"], Pruned());
    }

    [Theory]
    [InlineData("\"@FleetManagement:\" + enum2Symbol(e, v)")]
    [InlineData("\"@FleetManagement:Un\" + suffix")]
    [InlineData("strFmt(\"@FleetManagement:Un%1\", suffix)")]
    public void A_key_an_id_built_at_run_time_could_name_is_kept(string expression)
    {
        Write("AxClass/FmBuilt.xml", $"<AxClass><Name>FmBuilt</Name><SourceCode><Declaration><![CDATA[ {expression}; ]]></Declaration></SourceCode></AxClass>");

        Assert.Empty(Pruned());
    }

    [Fact]
    public void A_whole_id_does_not_keep_the_longer_keys_that_start_like_it()
    {
        Write("AxLabelFile/LabelResources/en-US/FleetManagement.en-US.label.txt", "Vehicle=Vehicle\nVehicleOld=Not used\n");
        Write("AxClass/FmUse.xml", "<AxClass><Name>FmUse</Name><SourceCode><Declaration><![CDATA[ info(\"@FleetManagement:Vehicle\"); ]]></Declaration></SourceCode></AxClass>");

        Assert.Contains("@FleetManagement:VehicleOld", Pruned());
    }

    [Fact]
    public void A_legacy_label_file_is_read_by_its_own_ids()
    {
        // The shape of SYS.en-us.label.txt and of an upgraded AX 2012 model's label files.
        Write("AxLabelFile/LabelResources/en-US/FLM.en-US.label.txt", "@FLM100=In a property\n@FLM101=In a comment\n@FLM102=Nowhere\n");
        Write("AxTable/FmLegacy.xml", "<AxTable><Name>FmLegacy</Name><Label>@FLM100</Label><DeveloperDocumentation>see @FLM101 too</DeveloperDocumentation></AxTable>");

        Assert.Equal(["@FleetManagement:Unused", "@FLM:@FLM102"], Pruned());
    }

    [Fact]
    public void More_entries_than_the_journal_keeps_are_not_removed()
    {
        var before = File.ReadAllText(LabelFile("en-US"));
        var saved = Environment.GetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES");
        Environment.SetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES", "1");
        try
        {
            var result = LabelPrune.Run(_repo, null, _model, null, apply: true, limit: 50);

            Assert.False(result.Ok);
            Assert.Contains("journal", result.Error!.Message);
            Assert.Equal(before, File.ReadAllText(LabelFile("en-US")));
        }
        finally { Environment.SetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES", saved); }
    }
}
