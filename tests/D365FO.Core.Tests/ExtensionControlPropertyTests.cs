using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Metadata;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>modify control-property</c> on a control of the base form, written to a form extension as a
/// control modification. Exercised against a fake in-process bridge.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class ExtensionControlPropertyTests : IDisposable
{
    private const string Ns = "Microsoft.Dynamics.AX.Metadata.V6";
    private const string Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private const string BaseForm =
        "<AxForm xmlns=\"" + Ns + "\" xmlns:i=\"" + Xsi + "\"><Name>FmVehicleList</Name>" +
        "<Design><Caption xmlns=\"\">@Fleet:Vehicles</Caption><Controls xmlns=\"\">" +
        "<AxFormControl i:type=\"AxFormGroupControl\"><Name>General</Name><Type>Group</Type><DataGroup>General</DataGroup><Controls>" +
        "<AxFormControl i:type=\"AxFormStringControl\"><Name>General_VIN</Name><Label>@Fleet:VIN</Label><Type>String</Type></AxFormControl>" +
        "</Controls></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormButtonControl\"><Name>Post</Name><Type>Button</Type></AxFormControl>" +
        "<AxFormControl i:type=\"AxFormMenuFunctionButtonControl\"><Name>Open</Name><Type>MenuFunctionButton</Type></AxFormControl>" +
        "</Controls></Design></AxForm>";

    private const string Extension =
        "<AxFormExtension xmlns=\"" + Ns + "\" xmlns:i=\"" + Xsi + "\"><Name>FmVehicleList.Fleet</Name>" +
        "<ControlModifications><AxExtensionModification xmlns=\"\"><Name>General</Name><PropertyModifications>" +
        "<AxPropertyModification><Name>Visible</Name><Value>No</Value></AxPropertyModification>" +
        "</PropertyModifications></AxExtensionModification></ControlModifications>" +
        "<Controls><AxFormExtensionControl xmlns=\"\"><Name>Wrapper</Name><FormControl i:type=\"AxFormStringControl\"><Name>Mine</Name><Type>String</Type></FormControl><Parent>General</Parent></AxFormExtensionControl></Controls>" +
        "</AxFormExtension>";

    private const string SiblingExtension =
        "<AxFormExtension xmlns=\"" + Ns + "\" xmlns:i=\"" + Xsi + "\"><Name>FmVehicleList.Other</Name>" +
        "<Controls><AxFormExtensionControl xmlns=\"\"><Name>W</Name><FormControl i:type=\"AxFormStringControl\"><Name>Theirs</Name><Type>String</Type></FormControl></AxFormExtensionControl></Controls>" +
        "</AxFormExtension>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ctlmod-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;
    private readonly string? _prevCustomModels;

    public ExtensionControlPropertyTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "meta.sqlite");
        _prevCustomModels = Environment.GetEnvironmentVariable("D365FO_CUSTOM_MODELS");
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "MyModel");

        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("Fleet") with
        {
            Forms = new[] { new ExtractedForm("FmVehicleList", "x", Array.Empty<ExtractedFormDataSource>()) },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("MyModel") with
        {
            IsCustom = true,
            Extensions = new[]
            {
                new ExtractedObjectExtension("Form", "FmVehicleList", "FmVehicleList.Fleet", null),
                new ExtractedObjectExtension("Form", "FmVehicleList", "FmVehicleList.Other", null),
            },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", _prevCustomModels);
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static ObjectModifyEngine.ModifyRequest Set(string control, string property, string value, string suffix = "Fleet") => new()
    {
        Operation = ObjectModifyEngine.Operation.SetControlProperty,
        Kind = "form",
        ObjectName = "FmVehicleList",
        Member = control,
        Property = property,
        Value = value,
        ExtensionSuffix = suffix,
        ExtensionModel = "MyModel",
    };

    private (ToolResult<object> Result, string? Verb, XElement? Written) Run(ObjectModifyEngine.ModifyRequest request)
    {
        string? verb = null;
        JsonObject? written = null;
        using var bridge = ObjectModifyEngineTests.FakeBridge.Create(message =>
        {
            var method = (string?)message["method"];
            var args = message["params"];
            var result = new JsonObject { ["ok"] = true };
            if (method == "readObjectXml")
            {
                var xml = (string?)args?["name"] switch
                {
                    "FmVehicleList" => BaseForm,
                    "FmVehicleList.Fleet" => Extension,
                    "FmVehicleList.Other" => SiblingExtension,
                    _ => null,
                };
                result = xml is null
                    ? new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND", ["message"] = "not found" }
                    : new JsonObject { ["ok"] = true, ["xml"] = xml };
            }
            else if (method is "createObject" or "updateObject")
            {
                verb = method;
                written = (JsonObject?)args?.DeepClone();
            }
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]?.DeepClone(), ["result"] = result };
        });

        var outcome = ObjectModifyEngine.ModifyCore(request, _repo, bridge.Client, Path.Combine(_root, "journal.sqlite"));
        return (outcome, verb, written is null ? null : XDocument.Parse((string)written["xml"]!).Root);
    }

    private static JsonElement Applied(ToolResult<object> result)
        => JsonSerializer.SerializeToElement(result.Data).GetProperty("applied");

    /// <summary>The modifications as <c>control.property=value</c>; a missing Value reads as &lt;none&gt;.</summary>
    private static string[] Modifications(XElement root)
        => root.Elements(XName.Get("ControlModifications", Ns)).Elements("AxExtensionModification")
            .SelectMany(m => m.Elements("PropertyModifications").Elements("AxPropertyModification")
                .Select(p => $"{m.Element("Name")!.Value}.{p.Element("Name")!.Value}={p.Element("Value")?.Value ?? "<none>"}"))
            .ToArray();

    [Fact]
    public void A_new_extension_gets_the_modification_in_the_shipped_shape()
    {
        var (result, verb, written) = Run(Set("general_vin", "visible", "false", suffix: "Contoso"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("createObject", verb);
        var expected = XElement.Parse(
            "<ControlModifications xmlns=\"" + Ns + "\"><AxExtensionModification xmlns=\"\"><Name>General_VIN</Name><PropertyModifications>" +
            "<AxPropertyModification><Name>Visible</Name><Value>No</Value></AxPropertyModification>" +
            "</PropertyModifications></AxExtensionModification></ControlModifications>");
        var actual = written!.Element(XName.Get("ControlModifications", Ns));
        Assert.True(XNode.DeepEquals(expected, XElement.Parse(actual!.ToString(SaveOptions.DisableFormatting))), actual.ToString());
        Assert.Equal("added", Applied(result).GetProperty("modification").GetString());
    }

    [Fact]
    public void Another_control_is_added_beside_the_modifications_already_there()
    {
        var (result, verb, written) = Run(Set("General_VIN", "Label", "@My:Vin"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("updateObject", verb);
        Assert.Equal(new[] { "General.Visible=No", "General_VIN.Label=@My:Vin" }, Modifications(written!));
        Assert.Equal("@Fleet:VIN", Applied(result).GetProperty("baseValue").GetString());
        Assert.Single(written!.Element(XName.Get("Controls", Ns))!.Elements());
    }

    [Fact]
    public void Another_property_joins_the_modification_of_the_same_control()
    {
        var (result, _, written) = Run(Set("General", "Caption", "@My:General"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "General.Visible=No", "General.Caption=@My:General" }, Modifications(written!));
        Assert.Single(written!.Descendants("AxExtensionModification"));
    }

    [Fact]
    public void A_modification_the_extension_holds_is_updated_not_added_again()
    {
        var (result, _, written) = Run(Set("GENERAL", "Visible", "Yes"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "General.Visible=Yes" }, Modifications(written!));
        Assert.Equal("No", Applied(result).GetProperty("oldValue").GetString());
        Assert.Equal("updated", Applied(result).GetProperty("modification").GetString());
    }

    [Fact]
    public void An_emptied_property_is_written_without_a_value()
    {
        var (result, _, written) = Run(Set("General_VIN", "Label", ""));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("General_VIN.Label=<none>", Modifications(written!));
    }

    [Fact]
    public void A_control_the_extension_adds_is_still_changed_in_place()
    {
        // Mandatory does not merge as a modification, and the extension's own control does not need it to.
        var (result, _, written) = Run(Set("Mine", "Mandatory", "Yes"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "General.Visible=No" }, Modifications(written!));
        Assert.Equal("Yes", written!.Descendants("FormControl").Single().Element("Mandatory")!.Value);
    }

    [Theory]
    [InlineData("General_VIN", "Mandatory", "Yes")]
    [InlineData("General", "DataGroup", "Other")]    // merges on a grid only
    [InlineData("Open", "NeedsRecord", "Yes")]       // merges on a plain button only
    [InlineData("Open", "Style", "Auto")]            // merges everywhere but here
    public void A_property_the_platform_ignores_is_refused_with_the_ones_it_merges(string control, string property, string value)
    {
        var (result, verb, _) = Run(Set(control, property, value));

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.BadInput, result.Error!.Code);
        Assert.Contains("cannot be changed from a form extension", result.Error.Message);
        Assert.Contains("Visible", result.Error.Hint);
        Assert.Null(verb);
    }

    [Theory]
    [InlineData("General", "Label", "@X", "has no property")] // a group has a Caption
    [InlineData("General", "Name", "Other", "has no property")]
    [InlineData("General", "Visible", "maybe", "is not a value of NoYes")]
    public void What_the_control_type_does_not_take_is_refused(string control, string property, string value, string message)
    {
        var (result, verb, _) = Run(Set(control, property, value));

        Assert.False(result.Ok);
        Assert.Contains(message, result.Error!.Message);
        Assert.Null(verb);
    }

    [Theory]
    [InlineData("Nowhere", "get form FmVehicleList")]
    [InlineData("Theirs", "order the extensions are applied")]
    [InlineData("General_Added", "field group of 'General'")]
    public void A_control_the_base_form_does_not_have_is_refused(string control, string hint)
    {
        var (result, verb, _) = Run(Set(control, "Visible", "No"));

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ControlNotFound, result.Error!.Code);
        Assert.Contains(hint, result.Error.Hint);
        Assert.Null(verb);
    }

    [Fact]
    public void A_batch_writes_its_modifications_in_one_go_and_a_refused_step_writes_none()
    {
        const string good = "[{\"operation\":\"control-property\",\"control\":\"Post\",\"property\":\"NeedsRecord\",\"value\":\"Yes\"}," +
                            "{\"operation\":\"control-property\",\"control\":\"Post\",\"property\":\"Visible\",\"value\":\"No\"}," +
                            "{\"operation\":\"control-property\",\"control\":\"Post\",\"property\":\"Visible\",\"value\":\"Yes\"}]";
        var header = Set("batch", "x", "x");

        var (result, _, written) = Run(header with { Batch = BatchStepParser.Parse(good, "form", "FmVehicleList", null) });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new[] { "General.Visible=No", "Post.NeedsRecord=Yes", "Post.Visible=Yes" }, Modifications(written!));

        var bad = good.Replace("\"Visible\",\"value\":\"Yes\"", "\"Width\",\"value\":\"10\"");
        var (refused, verb, _) = Run(header with { Batch = BatchStepParser.Parse(bad, "form", "FmVehicleList", null) });

        Assert.False(refused.Ok);
        Assert.Null(verb);
    }

    [Fact]
    public void A_dry_run_reports_the_modification_and_writes_nothing()
    {
        var (result, verb, _) = Run(Set("General_VIN", "Enabled", "No") with { DryRun = true });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("No", Applied(result).GetProperty("newValue").GetString());
        Assert.Null(verb);
    }

    [Fact]
    public void Every_mergeable_property_is_one_the_control_contracts_declare()
    {
        var button = MetadataContracts.Find("AxFormButtonControl")!;
        Assert.Contains("SaveRecord", FormControlModifications.For(button));
        Assert.DoesNotContain("Width", FormControlModifications.For(button));

        var grid = MetadataContracts.Find("AxFormGridControl")!;
        Assert.Contains("DataGroup", FormControlModifications.For(grid));

        var menuButton = MetadataContracts.Find("AxFormMenuFunctionButtonControl")!;
        Assert.DoesNotContain("Style", FormControlModifications.For(menuButton));
        Assert.Contains("Text", FormControlModifications.For(menuButton));
    }
}
