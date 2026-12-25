using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// The access a privilege grants on a data entity. Only view and maintain were accepted, and an
/// entity whose OData action changes data needs Read and Update.
/// </summary>
public class EntityAccessTests
{
    [Theory]
    [InlineData("view", "Read")]
    [InlineData("maintain", "Correct,Create,Delete,Read,Update")]
    [InlineData("Read", "Read")]
    [InlineData("update", "Read,Update")]
    [InlineData("Create", "Create,Read,Update")]
    [InlineData("Read,Update", "Read,Update")]
    [InlineData("update, read", "Read,Update")]
    [InlineData("Read;Update;Read", "Read,Update")]
    [InlineData("Delete,Read", "Delete,Read")]
    public void An_access_gives_its_permissions_in_contract_order(string access, string expected)
    {
        Assert.True(EntityAccess.TryParse(access, out var permissions, out var error), error);
        Assert.Equal(expected, EntityAccess.Describe(permissions));
    }

    [Theory]
    [InlineData("")]
    [InlineData("edit-ish")]
    [InlineData("Read,Write")]
    [InlineData("Invoke")]
    [InlineData("Read,Invoke")]
    public void A_wrong_access_is_refused_with_a_reason(string access)
    {
        Assert.False(EntityAccess.TryParse(access, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Generate_privilege_writes_a_permission_list()
    {
        var doc = XppScaffolder.Privilege("FmVehicleEntityUpdate", null, null,
            dataEntity: "FmVehicleEntity", dataEntityAccess: "Read,Update");

        var grant = doc.Descendants("AxSecurityDataEntityPermission").Single().Element("Grant")!;
        Assert.Equal(new[] { "Read", "Update" }, grant.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.All(grant.Elements(), e => Assert.Equal("Allow", e.Value));
    }
}
