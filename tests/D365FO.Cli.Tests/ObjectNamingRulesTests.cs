using D365FO.Core;
using Xunit;

namespace D365FO.Cli.Tests;

public class ObjectNamingRulesTests
{
    [Fact]
    public void Valid_pascal_case_name_passes_with_no_errors()
    {
        var v = ObjectNamingRules.Validate("Table", "CustTable");
        Assert.DoesNotContain(v, x => x.Severity == "error");
    }

    [Fact]
    public void Empty_name_produces_error()
    {
        var v = ObjectNamingRules.Validate("Table", "");
        Assert.Contains(v, x => x.Code == "EMPTY_NAME" && x.Severity == "error");
    }

    [Fact]
    public void Name_with_space_produces_invalid_chars()
    {
        var v = ObjectNamingRules.Validate("Class", "Bad Name");
        Assert.Contains(v, x => x.Code == "INVALID_CHARS");
    }

    [Fact]
    public void Name_starting_with_digit_is_rejected()
    {
        var v = ObjectNamingRules.Validate("Class", "1Foo");
        Assert.Contains(v, x => x.Code == "LEADS_WITH_DIGIT" && x.Severity == "error");
    }

    [Fact]
    public void Missing_publisher_prefix_emits_warning()
    {
        var v = ObjectNamingRules.Validate("Table", "CustTable", prefix: "Contoso_");
        Assert.Contains(v, x => x.Code == "MISSING_PUBLISHER_PREFIX" && x.Severity == "warn");
    }

    // The kind arrives as the user typed it on the shell. Compared case-sensitively, every
    // spelling but the exact PascalCase one skipped the kind rules and reported no violations.
    [Theory]
    [InlineData("coc")]
    [InlineData("COC")]
    [InlineData("CocClass")]
    [InlineData(" coc ")]
    public void Coc_kind_is_recognised_in_any_spelling(string kind)
    {
        var v = ObjectNamingRules.Validate(kind, "ContosoCustTableHelper");
        Assert.Contains(v, x => x.Code == "COC_SUFFIX");
    }

    [Theory]
    [InlineData("TableExtension")]
    [InlineData("tableextension")]
    [InlineData("table-extension")]
    [InlineData("AxTableExtension")]
    [InlineData("ViewExtension")]
    [InlineData("data-entity-extension")]
    [InlineData("SecurityRoleExtension")]
    public void Extension_kind_without_suffix_is_flagged_in_any_spelling(string kind)
    {
        var v = ObjectNamingRules.Validate(kind, "ContosoCustTable");
        Assert.Contains(v, x => x.Code == "EXTENSION_SUFFIX");
    }

    [Theory]
    [InlineData("tableextension")]
    [InlineData("AxFormExtension")]
    [InlineData("viewextension")]
    public void Dotted_extension_name_passes_in_any_kind_spelling(string kind)
    {
        var v = ObjectNamingRules.Validate(kind, "CustTable.ContosoExtension");
        Assert.DoesNotContain(v, x => x.Code is "INVALID_CHARS" or "EXTENSION_SUFFIX");
    }

    [Theory]
    [InlineData("enum", "Enum")]
    [InlineData("AxEnum", "Enum")]
    [InlineData("extended-data-type", "Edt")]
    [InlineData("data-entity", "Entity")]
    [InlineData("menu-item-display", "MenuItemDisplay")]
    [InlineData("Widget", "Widget")]
    public void NormalizeKind_maps_spellings_to_the_canonical_kind(string given, string expected)
        => Assert.Equal(expected, ObjectNamingRules.NormalizeKind(given));

    [Fact]
    public void Lowercase_enum_kind_still_gets_the_enum_rule()
    {
        var v = ObjectNamingRules.Validate("enum", "EnumContosoStatus");
        Assert.Contains(v, x => x.Code == "ENUM_PREFIX_REDUNDANT");
    }

    [Fact]
    public void Coc_class_without_extension_suffix_is_flagged()
    {
        var v = ObjectNamingRules.Validate("Coc", "CustTableHelper");
        Assert.Contains(v, x => x.Code == "COC_SUFFIX");
    }

    [Fact]
    public void Coc_class_with_proper_extension_suffix_passes()
    {
        var v = ObjectNamingRules.Validate("Coc", "CustTable_Extension");
        Assert.DoesNotContain(v, x => x.Code == "COC_SUFFIX");
    }

    // A target spelled as the extension itself must be rewritten to its base rather than
    // suffixed twice (upstream: SalesFormLetter_CtsoExtensionCtso_Extension), and a dotted
    // target must never survive into a class name — a dot is not legal in an AOT class.

    [Fact]
    public void NormalizeExtensionTarget_strips_a_dotted_extension_suffix()
    {
        var result = ObjectNamingRules.NormalizeExtensionTarget("SalesFormLetter.Ctso", out var note);
        Assert.Equal("SalesFormLetter", result);
        Assert.NotNull(note);
    }

    [Fact]
    public void NormalizeExtensionTarget_strips_an_existing_extension_class_suffix()
    {
        var result = ObjectNamingRules.NormalizeExtensionTarget("SalesFormLetter_Extension", out var note);
        Assert.Equal("SalesFormLetter", result);
        Assert.NotNull(note);
    }

    [Fact]
    public void NormalizeExtensionTarget_is_idempotent_on_a_plain_base_name()
    {
        var result = ObjectNamingRules.NormalizeExtensionTarget("SalesFormLetter", out var note);
        Assert.Equal("SalesFormLetter", result);
        Assert.Null(note);
    }

    // The AOT folders of query and menu item extensions are not spelled like their base kind:
    // AxQuerySimpleExtension, AxMenuItemActionExtension. Unmapped, the dot every shipped one
    // carries was INVALID_CHARS.
    [Theory]
    [InlineData("AxQuerySimpleExtension")]
    [InlineData("AxMenuItemActionExtension")]
    [InlineData("menu-item-display-extension")]
    [InlineData("MenuItemOutputExtension")]
    public void An_extension_kind_named_after_its_AOT_folder_takes_the_dotted_name(string kind)
    {
        Assert.Empty(ObjectNamingRules.Validate(kind, "FmVehicle.FleetExtension"));
        Assert.Contains(ObjectNamingRules.Validate(kind, "FmVehicleFleet"), x => x.Code == "EXTENSION_SUFFIX");
    }
}
