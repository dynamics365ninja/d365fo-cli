using D365FO.Core.Knowledge;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A model's <c>_BPSuppressions.xml</c>: an added suppression lands inside the items and leaves
/// the rest of the file as it was, a second copy is refused, a removal takes only its block, and
/// the stale ones are found with a reason.
/// </summary>
public sealed class BpSuppressionFileTests : IDisposable
{
    private const string Shipped =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
        + "<IgnoreDiagnostics xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
        + "\t<Name>FleetModel_BPSuppressions</Name>\r\n"
        + "\t<Items>\r\n"
        + "\t\t<Diagnostic>\r\n"
        + "\t\t\t<DiagnosticType>BestPractices</DiagnosticType>\r\n"
        + "\t\t\t<Severity>Warning</Severity>\r\n"
        + "\t\t\t<Path>dynamics://SecurityPrivilege/FmVehicleView</Path>\r\n"
        + "\t\t\t<Moniker>BPErrorPrivilegeNotCoveredByDuty</Moniker>\r\n"
        + "\t\t\t<Message>BPErrorPrivilegeNotCoveredByDuty: The privilege 'FmVehicleView' is not referenced on any duty.</Message>\r\n"
        + "\t\t\t<Justification>Granted by the fleet role directly.</Justification>\r\n"
        + "\t\t</Diagnostic>\r\n"
        + "\t</Items>\r\n"
        + "</IgnoreDiagnostics>\r\n";

    private readonly string _model = Path.Combine(Path.GetTempPath(), $"d365fo-bp-suppressions-{Guid.NewGuid():N}");

    public BpSuppressionFileTests() => Directory.CreateDirectory(_model);

    public void Dispose()
    {
        try { Directory.Delete(_model, recursive: true); } catch { }
    }

    private static BpSuppression Entry(string moniker = "BPErrorLabelIsText", string path = "dynamics://Table/FmVehicle")
        => new("BestPractices", "Warning", path, moniker, $"{moniker}: text", "Kept as a code for the integration.", null);

    [Fact]
    public void An_added_suppression_goes_at_the_end_of_the_items_and_the_rest_keeps_its_bytes()
    {
        var after = BpSuppressionFile.Add(Shipped, "FleetModel", Entry(), out var refusal)!;

        Assert.Null(refusal);
        var cut = Shipped.IndexOf("\t</Items>", StringComparison.Ordinal);
        Assert.StartsWith(Shipped[..cut], after);
        Assert.EndsWith(Shipped[cut..], after);
        Assert.Contains("\t\t<Diagnostic>\r\n\t\t\t<DiagnosticType>BestPractices</DiagnosticType>\r\n", after[cut..]);
        Assert.DoesNotContain("\r\r", after);
        var all = BpSuppressionFile.Read(after);
        Assert.Equal(["BPErrorPrivilegeNotCoveredByDuty", "BPErrorLabelIsText"], all.Select(s => s.Moniker));
        Assert.Equal("Kept as a code for the integration.", all[1].Justification);
    }

    [Fact]
    public void A_new_file_has_the_shipped_shape()
    {
        var text = BpSuppressionFile.Add(null, "FleetModel", Entry(), out _)!;

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<IgnoreDiagnostics ", text);
        Assert.Contains("\t<Name>FleetModel_BPSuppressions</Name>\r\n\t<Items>\r\n\t\t<Diagnostic>\r\n", text);
        Assert.Equal("dynamics://Table/FmVehicle", Assert.Single(BpSuppressionFile.Read(text)).Path);
    }

    [Fact]
    public void An_empty_items_element_takes_the_suppression()
    {
        var empty = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<IgnoreDiagnostics>\n  <Name>FleetModel_BPSuppressions</Name>\n  <Items />\n</IgnoreDiagnostics>\n";

        var text = BpSuppressionFile.Add(empty, "FleetModel", Entry(), out _)!;

        Assert.Contains("  <Items>\n    <Diagnostic>\n      <DiagnosticType>", text);
        Assert.Single(BpSuppressionFile.Read(text));
    }

    [Fact]
    public void The_same_moniker_path_and_message_is_refused_and_another_message_is_not()
    {
        var again = Entry("BPErrorPrivilegeNotCoveredByDuty", "dynamics://SecurityPrivilege/FmVehicleView") with
        {
            Message = "BPErrorPrivilegeNotCoveredByDuty: The privilege 'FmVehicleView' is not referenced on any duty.",
        };

        Assert.Null(BpSuppressionFile.Add(Shipped, "FleetModel", again, out var refusal));
        Assert.Contains("line 5", refusal);
        Assert.NotNull(BpSuppressionFile.Add(Shipped, "FleetModel", again with { Message = "another finding" }, out _));
    }

    [Fact]
    public void A_removal_takes_only_the_matching_block()
    {
        var two = BpSuppressionFile.Add(Shipped, "FleetModel", Entry(), out _)!;

        var (text, removed) = BpSuppressionFile.Remove(two, "BPErrorLabelIsText", "dynamics://Table/FmVehicle");
        Assert.Equal(1, removed);
        Assert.Equal(Shipped, text);

        var (unchanged, none) = BpSuppressionFile.Remove(Shipped, "BPErrorLabelIsText", "dynamics://Table/FmTrip");
        Assert.Equal(0, none);
        Assert.Equal(Shipped, unchanged);
    }

    [Fact]
    public void Stale_suppressions_are_found_with_their_reason()
    {
        Write("AxTable", "FmVehicle", "<AxTable><Name>FmVehicle</Name><SourceCode><Methods><Method><Name>validateWrite</Name><Source>x</Source></Method></Methods></SourceCode></AxTable>");
        Write("AxEdt", "FmVin", "<AxEdt><Name>FmVin</Name></AxEdt>");
        var all = new[]
        {
            Entry("BPErrorLabelIsText", "dynamics://Table/FmVehicle"),
            Entry("BPErrorLabelIsText", "dynamics://Table/FmVehicle/Method/validateWrite"),
            Entry("BPErrorLabelIsText", "dynamics://EdtString/FmVin"),
            Entry("BPErrorLabelIsText", "dynamics://EdtInt64/FmVin"),
            Entry("BPErrorLabelIsText", "dynamics://Table/FmVehicle/Method/retire"),
            Entry("BPErrorLabelIsText", "dynamics://Table/FmTrip"),
            Entry("BPErrorLabelIsText", "FmVehicle"),
            Entry("BPErrorLabelIsText", "dynamics://Table/FmVehicle"),
        };

        var stale = BpSuppressionFile.Stale(all, BpSuppressionFile.Locator(_model, []));

        Assert.Equal(["method-missing", "object-missing", "bad-path", "duplicate"], stale.Select(s => s.Reason));
        Assert.Same(all[4], stale[0].Suppression);
        Assert.Contains("retire", stale[0].Detail);
    }

    [Fact]
    public void A_moniker_no_rule_set_declares_is_stale_when_the_catalog_is_loaded()
    {
        Assert.True(BpMonikerCatalog.IsPopulated, "The shipped catalog is loaded.");
        Write("AxTable", "FmVehicle", "<AxTable><Name>FmVehicle</Name></AxTable>");

        var stale = Assert.Single(BpSuppressionFile.Stale([Entry("BPCheckNamingConventions")], BpSuppressionFile.Locator(_model, [])));

        Assert.Equal("unknown-moniker", stale.Reason);
    }

    [Fact]
    public void An_object_of_a_referenced_model_another_message_and_another_diagnostic_type_are_not_stale()
    {
        var platform = Path.Combine(_model, "..", "PlatformModel");
        Directory.CreateDirectory(Path.Combine(platform, "AxSecurityPrivilege"));
        File.WriteAllText(Path.Combine(platform, "AxSecurityPrivilege", "FmVehicleView.xml"), "<AxSecurityPrivilege><Name>FmVehicleView</Name></AxSecurityPrivilege>");
        Write("AxClass", "FmVehicleRetire", "<AxClass><Name>FmVehicleRetire</Name><SourceCode><Methods><Method><Name>run</Name></Method></Methods></SourceCode></AxClass>");
        var all = new[]
        {
            Entry("BPErrorPrivilegeNotCoveredByDuty", "dynamics://SecurityPrivilege/FmVehicleView"),
            Entry("BPDeprecatedClassMethod", "dynamics://Class/FmVehicleRetire/Method/run") with { Message = "first call" },
            Entry("BPDeprecatedClassMethod", "dynamics://Class/FmVehicleRetire/Method/run") with { Message = "second call" },
            Entry("XppCodeCompatibilityMethodHookableAttributeChanged", "dynamics://Class/FmVehicleRetire/Method/run") with { DiagnosticType = "XppCodeCompatibility" },
        };

        Assert.Empty(BpSuppressionFile.Stale(all, BpSuppressionFile.Locator(_model, [platform])));
    }

    private void Write(string folder, string name, string xml)
    {
        Directory.CreateDirectory(Path.Combine(_model, folder));
        File.WriteAllText(Path.Combine(_model, folder, name + ".xml"), xml);
    }

    // A shipped suppression reads dynamics://QuerySimple/<Query>/Method/init, and the query is in AxQuery.
    [Theory]
    [InlineData("dynamics://EdtString/FmPlate", "AxEdt")]
    [InlineData("dynamics://EdtExtension/Name.FleetExtension", "AxEdtExtension")]
    [InlineData("dynamics://QuerySimple/FmVehicleQuery/Method/init", "AxQuery")]
    public void A_path_type_that_is_not_its_folder_is_mapped(string path, string folder)
        => Assert.Equal(folder, BpSuppressionFile.Target(path)!.Value.Folder);

    [Fact]
    public void Items_opened_and_closed_on_one_line_do_not_get_a_second_Items()
    {
        const string text = "<IgnoreDiagnostics>\n\t<Name>Fleet_BPSuppressions</Name>\n\t<Items></Items>\n</IgnoreDiagnostics>";
        var entry = new BpSuppression("BestPractices", "Warning", "dynamics://Table/FmVehicle", "BPCheckAlternateKeyAbsent", "m", "j", null);

        var after = BpSuppressionFile.Add(text, "Fleet", entry, out _)!;

        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(after, "<Items>"));
        Assert.Equal("BPCheckAlternateKeyAbsent", Assert.Single(BpSuppressionFile.Read(after)).Moniker);
    }
}
