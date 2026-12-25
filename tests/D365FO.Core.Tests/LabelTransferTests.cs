using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Labels;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>labels export</c> and <c>labels import</c>: CSV and XLIFF 1.2 round trips over a model's
/// label files, conflicts left alone, and no new language file invented.
/// </summary>
public sealed class LabelTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"labeltransfer-{Guid.NewGuid():N}");
    private readonly string _model;

    public LabelTransferTests()
    {
        _model = Path.Combine(_root, "FleetManagement", "FleetManagement");
        Write("en-US", "Vehicle=Vehicle\n ;The vehicle a rental is for\nRental=Rental, daily\nNote=Say \"hello\"\nFleetOnly=Fleet\n");
        Write("de", "Vehicle=Fahrzeug\nRental=Vermietung\n");
        Directory.CreateDirectory(Path.Combine(_root, "out"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string language, string content)
    {
        var path = LabelFile(language);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string LabelFile(string language) =>
        Path.Combine(_model, "AxLabelFile", "LabelResources", language, $"FleetManagement.{language}.label.txt");

    private string Out(string name) => Path.Combine(_root, "out", name);

    private static JsonElement Data(ToolResult<object> result)
    {
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data);
    }

    private JsonElement Export(string file, LabelTransfer.Format format, string? target = null, bool untranslatedOnly = false, string[]? languages = null) =>
        Data(LabelTransfer.Export(_model, "FleetManagement", file, format, null, languages, null, target, untranslatedOnly, force: false));

    private JsonElement Import(string file, bool overwrite = false, bool dryRun = false) =>
        Data(LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, overwrite, dryRun, 50));

    [Fact]
    public void Csv_export_has_a_row_per_key_a_column_per_language_and_quotes_commas_and_quotes()
    {
        var file = Out("fleet.csv");
        var data = Export(file, LabelTransfer.Format.Csv);

        Assert.Equal(4, data.GetProperty("keys").GetInt32());
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        var lines = File.ReadAllText(file).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("File,Key,Comment,de,en-US", lines[0]);
        Assert.Contains("FleetManagement,Note,,,\"Say \"\"hello\"\"\"", lines);
        Assert.Contains("FleetManagement,Rental,,Vermietung,\"Rental, daily\"", lines);
        Assert.Contains("FleetManagement,Vehicle,The vehicle a rental is for,Fahrzeug,Vehicle", lines);
    }

    [Fact]
    public void Csv_export_untranslated_only_keeps_the_keys_a_language_misses()
    {
        var file = Out("missing.csv");
        Assert.Equal(2, Export(file, LabelTransfer.Format.Csv, untranslatedOnly: true).GetProperty("keys").GetInt32());
        var text = File.ReadAllText(file);
        Assert.Contains("FleetOnly", text);
        Assert.DoesNotContain("Vehicle,", text);
    }

    [Fact]
    public void Xliff_export_marks_missing_targets_and_carries_the_comment_as_a_note()
    {
        var file = Out("fleet.de.xlf");
        Assert.Equal(4, Export(file, LabelTransfer.Format.Xliff, target: "de").GetProperty("keys").GetInt32());

        var doc = XDocument.Load(file);
        XNamespace ns = "urn:oasis:names:tc:xliff:document:1.2";
        var fileEl = doc.Root!.Element(ns + "file")!;
        Assert.Equal("en-US", (string?)fileEl.Attribute("source-language"));
        Assert.Equal("de", (string?)fileEl.Attribute("target-language"));
        var units = fileEl.Descendants(ns + "trans-unit").ToDictionary(u => (string)u.Attribute("id")!);
        Assert.Equal("needs-translation", (string?)units["FleetManagement:FleetOnly"].Element(ns + "target")!.Attribute("state"));
        Assert.Equal("Fahrzeug", units["FleetManagement:Vehicle"].Element(ns + "target")!.Value);
        Assert.Equal("The vehicle a rental is for", units["FleetManagement:Vehicle"].Element(ns + "note")!.Value);
    }

    [Fact]
    public void Xliff_without_a_target_language_is_refused()
    {
        var result = LabelTransfer.Export(_model, "FleetManagement", Out("x.xlf"), LabelTransfer.Format.Xliff, null, null, null, null, false, false);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error?.Code);
        Assert.Contains("de, en-US", result.Error!.Hint);
    }

    [Fact]
    public void An_existing_out_file_is_not_replaced_without_force()
    {
        var file = Out("exists.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "keep me");

        var result = LabelTransfer.Export(_model, "FleetManagement", file, LabelTransfer.Format.Csv, null, null, null, null, false, false);

        Assert.Equal("FILE_EXISTS", result.Error?.Code);
        Assert.Equal("keep me", File.ReadAllText(file));
    }

    [Fact]
    public void A_translated_xliff_imports_the_new_targets_and_keeps_the_rest()
    {
        var file = Out("fleet.de.xlf");
        Export(file, LabelTransfer.Format.Xliff, target: "de", untranslatedOnly: true);
        var doc = XDocument.Load(file);
        XNamespace ns = "urn:oasis:names:tc:xliff:document:1.2";
        foreach (var unit in doc.Descendants(ns + "trans-unit"))
        {
            var id = (string)unit.Attribute("id")!;
            unit.Element(ns + "target")!.Value = id.EndsWith(":FleetOnly", StringComparison.Ordinal) ? "Flotte" : "";
        }
        doc.Save(file);

        var data = Import(file);

        Assert.Equal(1, data.GetProperty("counts").GetProperty("created").GetInt32());
        var de = File.ReadAllText(LabelFile("de"));
        Assert.Contains("FleetOnly=Flotte", de);
        Assert.Contains("Vehicle=Fahrzeug", de);
        Assert.DoesNotContain("Note=", de);
        Assert.Equal("d365fo undo --steps 1", data.GetProperty("undo").GetString());
    }

    [Fact]
    public void A_different_current_text_is_a_conflict_unless_overwrite()
    {
        var file = Out("edit.csv");
        File.WriteAllText(file, "File,Key,de\r\nFleetManagement,Vehicle,Kraftfahrzeug\r\n", new UTF8Encoding(true));

        var conflict = Import(file);
        Assert.Equal(1, conflict.GetProperty("counts").GetProperty("conflicts").GetInt32());
        Assert.Contains("Vehicle=Fahrzeug", File.ReadAllText(LabelFile("de")));

        var written = Import(file, overwrite: true);
        Assert.Equal(1, written.GetProperty("counts").GetProperty("updated").GetInt32());
        Assert.Contains("Vehicle=Kraftfahrzeug", File.ReadAllText(LabelFile("de")));
    }

    [Fact]
    public void More_texts_than_the_undo_journal_keeps_are_warned_about()
    {
        var file = Out("many.csv");
        File.WriteAllText(file, "File,Key,de\r\nFleetManagement,Note,Notiz\r\nFleetManagement,FleetOnly,Flotte\r\n");
        var saved = Environment.GetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES");
        Environment.SetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES", "1");
        try
        {
            var planned = LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, false, true, 50);
            Assert.Contains(planned.Warnings!, w => w.Contains("undo journal keeps 1"));

            var written = LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, false, false, 50);
            Assert.Contains(written.Warnings!, w => w.Contains("undo journal keeps 1"));
            Assert.Equal("d365fo undo --steps 1", Data(written).GetProperty("undo").GetString());
        }
        finally { Environment.SetEnvironmentVariable("D365FO_JOURNAL_MAX_ENTRIES", saved); }
    }

    [Fact]
    public void A_dry_run_reports_and_writes_nothing()
    {
        var file = Out("dry.csv");
        File.WriteAllText(file, "File,Key,de\r\nFleetManagement,Note,\"Sag \"\"hallo\"\"\"\r\n");
        var before = File.ReadAllText(LabelFile("de"));

        var data = Import(file, dryRun: true);

        Assert.Equal(1, data.GetProperty("counts").GetProperty("created").GetInt32());
        Assert.Equal("Sag \"hallo\"", data.GetProperty("created")[0].GetProperty("text").GetString());
        Assert.Equal(before, File.ReadAllText(LabelFile("de")));
    }

    [Fact]
    public void A_language_without_a_label_file_is_skipped_not_created()
    {
        var file = Out("fr.csv");
        File.WriteAllText(file, "File,Key,fr\r\nFleetManagement,Vehicle,Véhicule\r\n");

        var result = LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, false, false, 50);

        Assert.True(result.Ok);
        Assert.False(Directory.Exists(Path.Combine(_model, "AxLabelFile", "LabelResources", "fr")));
        Assert.Contains(result.Warnings!, w => w.Contains("FleetManagement.fr", StringComparison.Ordinal) && w.Contains("generate label-file", StringComparison.Ordinal));
    }

    [Fact]
    public void A_csv_round_trip_changes_nothing()
    {
        var file = Out("round.csv");
        Export(file, LabelTransfer.Format.Csv);
        var before = File.ReadAllText(LabelFile("en-US"));

        var data = Import(file);

        Assert.Equal(6, data.GetProperty("counts").GetProperty("unchanged").GetInt32());
        Assert.Equal(0, data.GetProperty("counts").GetProperty("created").GetInt32());
        Assert.Equal(before, File.ReadAllText(LabelFile("en-US")));
    }

    [Fact]
    public void A_csv_without_a_key_column_is_refused()
    {
        var file = Out("bad.csv");
        File.WriteAllText(file, "Name,de\r\nVehicle,Fahrzeug\r\n");

        var result = LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, false, false, 50);

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error?.Code);
        Assert.Contains("Key column", result.Error!.Message);
    }

    [Fact]
    public void Xliff_2_is_refused_with_the_version_named()
    {
        var file = Out("v2.xlf");
        File.WriteAllText(file, "<xliff xmlns=\"urn:oasis:names:tc:xliff:document:2.0\" version=\"2.0\" srcLang=\"en-US\" trgLang=\"de\"/>");

        var result = LabelTransfer.Import(_model, "FleetManagement", file, null, null, null, false, false, 50);

        Assert.Equal(D365FoErrorCodes.BadInput, result.Error?.Code);
        Assert.Contains("1.2", result.Error!.Message);
    }

    [Fact]
    public void Csv_parser_keeps_a_line_break_inside_a_quoted_field()
    {
        var rows = LabelTransfer.ParseCsv("a,\"b\r\nc\",d\r\ne,f,g\r\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal("b\r\nc", rows[0][1]);
        Assert.Equal(new[] { "e", "f", "g" }, rows[1]);
    }
}
