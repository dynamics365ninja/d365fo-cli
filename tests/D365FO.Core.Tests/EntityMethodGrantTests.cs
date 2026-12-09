using System.Xml.Linq;
using D365FO.Core.Analysis;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Grants on data entity methods (OData actions). A privilege that grants an entity does not let a
/// caller invoke the entity's <c>[SysODataActionAttribute]</c> methods: each needs an
/// <c>AxSecurityDataEntityMethodPermission</c> with Invoke. The scaffolder wrote an empty
/// <c>&lt;Methods/&gt;</c> every time and nothing warned, so the gap reached code review.
/// </summary>
public sealed class EntityMethodGrantTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-method-grant-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string EntityXml(string name, params (string Method, string Source)[] methods) =>
        $$"""
        <AxDataEntityView xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <Name>{{name}}</Name>
          <SourceCode>
            <Declaration><![CDATA[public class {{name}} extends common { }]]></Declaration>
            <Methods>
              {{string.Concat(methods.Select(m => $"<Method><Name>{m.Method}</Name><Source><![CDATA[{m.Source}]]></Source></Method>"))}}
            </Methods>
          </SourceCode>
        </AxDataEntityView>
        """;

    private static readonly (string, string)[] FleetMethods =
    [
        ("resetCounter", "    [SysODataActionAttribute('ResetCounter', true)]\n    public void resetCounter()\n    {\n    }\n"),
        ("closeAll", "    [SysODataAction(\"closeAll\", false), Hookable(false)]\n    public static void closeAll()\n    {\n    }\n"),
        // Commented out: not an action.
        ("oldAction", "    //[SysODataActionAttribute('oldAction', true)]\n    public void oldAction()\n    {\n    }\n"),
        // The attribute name in a body is not an attribute.
        ("helper", "    public str helper()\n    {\n        return 'SysODataActionAttribute(x)';\n    }\n"),
    ];

    // ── finding the actions ────────────────────────────────────────────────

    [Fact]
    public void Find_reads_only_attributed_methods_and_keeps_the_method_name_apart_from_the_action_name()
    {
        var actions = EntityMethodGrants.Find(XElement.Parse(EntityXml("FleetVehicleEntity", FleetMethods)));

        Assert.Equal(new[] { "resetCounter", "closeAll" }, actions.Select(a => a.Method).ToArray());
        Assert.Equal("ResetCounter", actions[0].ActionName);
        Assert.Equal("closeAll", actions[1].ActionName);
    }

    [Fact]
    public void Star_expands_to_every_action_and_named_methods_stay_as_given()
    {
        var actions = EntityMethodGrants.Find(XElement.Parse(EntityXml("FleetVehicleEntity", FleetMethods)));

        Assert.Equal(new[] { "resetCounter", "closeAll" }, EntityMethodGrants.Expand(["*"], actions).ToArray());
        Assert.Equal(new[] { "closeAll", "resetCounter" }, EntityMethodGrants.Expand(["closeAll,resetCounter", "closeall"], actions).ToArray());
    }

    // ── generate privilege ─────────────────────────────────────────────────

    [Fact]
    public void Privilege_writes_an_invoke_grant_per_method_in_contract_order()
    {
        var doc = XppScaffolder.Privilege("FleetVehicleEntityMaintain", null, null,
            dataEntity: "FleetVehicleEntity", dataEntityAccess: "maintain", dataEntityMethods: ["resetCounter", "closeAll"]);

        var permission = doc.Root!.Element("DataEntityPermissions")!.Element("AxSecurityDataEntityPermission")!;
        var methods = permission.Element("Methods")!.Elements("AxSecurityDataEntityMethodPermission").ToList();
        Assert.Equal(2, methods.Count);
        foreach (var m in methods)
        {
            // Grant FIRST, then Name — the serializer's order, as on the entity permission.
            Assert.Equal(new[] { "Grant", "Name" }, m.Elements().Select(e => e.Name.LocalName).ToArray());
            Assert.Equal("Allow", m.Element("Grant")!.Element("Invoke")!.Value);
        }
        Assert.Equal(new[] { "resetCounter", "closeAll" }, methods.Select(m => m.Element("Name")!.Value).ToArray());

        var granted = EntityMethodGrants.InvokeGranted(doc.Root, "FleetVehicleEntity")!;
        Assert.True(granted.SetEquals(["resetCounter", "closeAll"]));
    }

    [Fact]
    public void Plan_names_the_actions_left_out_and_a_method_that_is_not_an_action()
    {
        var actions = EntityMethodGrants.Find(XElement.Parse(EntityXml("FleetVehicleEntity", FleetMethods)));

        var (methods, warnings) = EntityMethodGrants.Plan("FleetVehicleEntity", ["ResetCounter"], actions);

        Assert.Equal(new[] { "ResetCounter" }, methods.ToArray());
        // The grant matches the method without case, so resetCounter is granted; closeAll is not.
        var notGranted = Assert.Single(warnings, w => w.StartsWith("ENTITY_ACTION_NOT_GRANTED"));
        Assert.Contains("closeAll", notGranted);
        Assert.DoesNotContain("resetCounter", notGranted);
        Assert.DoesNotContain(warnings, w => w.StartsWith("ENTITY_METHOD_NOT_ACTION"));

        (_, warnings) = EntityMethodGrants.Plan("FleetVehicleEntity", ["helper"], actions);
        Assert.Contains(warnings, w => w.StartsWith("ENTITY_METHOD_NOT_ACTION") && w.Contains("helper"));
    }

    [Fact]
    public void Plan_with_an_unknown_entity_writes_named_grants_and_says_star_granted_nothing()
    {
        var (methods, warnings) = EntityMethodGrants.Plan("NotIndexedEntity", ["*", "doIt"], null);

        Assert.Equal(new[] { "doIt" }, methods.ToArray());
        Assert.Contains(warnings, w => w.StartsWith("ENTITY_ACTIONS_UNKNOWN"));
    }

    // ── lint ───────────────────────────────────────────────────────────────

    [Fact]
    public void Lint_reports_an_action_no_granting_privilege_invokes_and_skips_an_entity_no_privilege_grants()
    {
        var model = Path.Combine(_root, "Fleet", "Fleet");
        Directory.CreateDirectory(Path.Combine(model, "AxDataEntityView"));
        Directory.CreateDirectory(Path.Combine(model, "AxSecurityPrivilege"));
        File.WriteAllText(Path.Combine(model, "AxDataEntityView", "FleetVehicleEntity.xml"), EntityXml("FleetVehicleEntity", FleetMethods));
        File.WriteAllText(Path.Combine(model, "AxDataEntityView", "FleetTripEntity.xml"), EntityXml("FleetTripEntity", FleetMethods));

        // View grants the entity and no method; Maintain grants one of the two actions.
        XppScaffolder.Privilege("FleetVehicleEntityView", null, null, dataEntity: "FleetVehicleEntity")
            .Save(Path.Combine(model, "AxSecurityPrivilege", "FleetVehicleEntityView.xml"));
        XppScaffolder.Privilege("FleetVehicleEntityMaintain", null, null, dataEntity: "FleetVehicleEntity",
                dataEntityAccess: "maintain", dataEntityMethods: ["resetCounter"])
            .Save(Path.Combine(model, "AxSecurityPrivilege", "FleetVehicleEntityMaintain.xml"));

        var result = AotFileLint.DataEntities([("Fleet", model)], _ => new Dictionary<string, IReadOnlyList<string[]>>());

        var hit = Assert.Single(result.Hits[AotFileLint.EntityActionNotGranted]);
        Assert.Equal("FleetVehicleEntity::closeAll", hit.TargetName);
        Assert.Equal("Fleet", hit.Model);
        Assert.Contains("FleetVehicleEntityView", hit.Detail);
        Assert.Contains("modify add-entity-method-grant", hit.Detail);
        Assert.Contains(AotFileLint.EntityActionNotGranted, LintRules.All);
    }

    // ── batch step ─────────────────────────────────────────────────────────

    [Fact]
    public void A_batch_step_carries_the_entity_of_a_method_grant()
    {
        var steps = BatchStepParser.Parse(
            """[{"operation":"add-entity-method-grant","dataEntity":"FleetVehicleEntity","member":"closeAll","entityAccess":"view"}]""",
            "securityprivilege", "FleetVehicleEntityMaintain", "Fleet");

        var step = Assert.Single(steps);
        Assert.Equal(ObjectModifyEngine.Operation.AddEntityMethodGrant, step.Operation);
        Assert.Equal("FleetVehicleEntity", step.DataEntity);
        Assert.Equal("closeAll", step.Member);
        Assert.Equal("view", step.Access);
    }
}
