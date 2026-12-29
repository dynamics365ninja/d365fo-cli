---
id: security-modeling
description: Model D365FO security — the role → duty → privilege → entry-point chain, XDS policies, runtime access checks, and configuration keys as the compile-time counterpart. Invoke when the user asks to create or extend a privilege, duty or role, restrict access to a form or table, add an XDS policy, or gate functionality with a configuration key.
covers: Privilege/duty/role chain, XDS policies, configuration keys
applyTo:
  - "**/AxSecurityPrivilege/**"
  - "**/AxSecurityDuty/**"
  - "**/AxSecurityRole/**"
  - "**/AxSecurityPolicy/**"
  - "**/AxConfigurationKey/**"
appliesWhen: User intent mentions security role, duty, privilege, entry point, access level, XDS, extensible data security, table permissions, field permissions, configuration key, or license code.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema is proprietary. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Security modelling

> Security in D365FO is a four-level chain. Each level has its own AOT folder, and
> mixing them up produces XML that deploys but grants nothing.

```
Role      (job function, assigned to a user)
  └── Duty        (business function)
        └── Privilege   (one operation)
              └── Entry point   (menu item / service operation / form)
```

## 1. Privileges — always in pairs

Every object worth protecting gets **two** privileges: a read-only *View* variant
and a *Maintain* variant with create/update/delete.

- Entry point = the menu item name, plus its type
  (`MenuItemDisplay` / `MenuItemAction` / `MenuItemOutput`) and an access level:
  `Read | Create | Update | Delete | Correct | View | NoAccess`.
- Table permissions on the privilege give column-level access; field permissions
  handle column masking.

```sh
# View + Maintain pair over a form menu item
d365fo generate privilege FmVehicleView \
  --entry-point FmVehicleListPage --entry-kind MenuItemDisplay \
  --access Read --label "@Fleet:ViewVehicle" --install-to FleetManagement

d365fo generate privilege FmVehicleMaintain \
  --entry-point FmVehicleListPage --entry-kind MenuItemDisplay \
  --access Delete --label "@Fleet:MaintainVehicle" --install-to FleetManagement
```

### Service operations

A custom service operation is an entry point of its own: one per operation, not
one per service. Name the service in `--entry-point` and the operation in
`--entry-method` (Method Name in Visual Studio, `ObjectChildName` in the XML):

```sh
d365fo generate privilege FmRentalServiceProcess \
  --entry-point FmRentalService --entry-kind ServiceOperation \
  --entry-method closeRental \
  --label "@Fleet:RentalServiceProcess" --install-to FleetManagement

# a second operation on the same privilege
d365fo modify add-entry-point FmRentalServiceProcess FmRentalService \
  --type ServiceOperation --entry-method getRental
```

- `--entry-method` is required for `ServiceOperation`. Without it the privilege
  does not say what it grants. The value is the **operation** name on the
  `AxService`, not the X++ method behind it when the two differ.
- `--access` defaults to `Invoke` here, which grants all six permissions,
  `<Invoke>Allow</Invoke>` included. `Read` to `Delete` leave Invoke unset, and
  the command warns `SERVICE_INVOKE_NOT_GRANTED`.
- One privilege per operation, or one for the whole service, both work. There is
  no View/Maintain pair, because an operation is either invoked or not.

## 2. Duties and roles

- A duty groups privileges for one business task ("Maintain vehicle master").
- A role groups duties for one job function ("Fleet clerk") and is what an
  administrator assigns.
- Extending Microsoft's roles/duties: generate a `SecurityRoleExtension` /
  `SecurityDutyExtension` rather than modifying the standard element.

```sh
d365fo generate duty FmVehicleMaintenanceDuty \
  --privilege FmVehicleMaintain --privilege FmVehicleView \
  --install-to FleetManagement

d365fo generate role FmFleetClerk --duty FmVehicleMaintenanceDuty --install-to FleetManagement
```

Extending a Microsoft duty or role goes through the same `generate extension`
command as every other extension — kind first, target second:

```sh
d365fo generate extension SecurityDuty MaintainFA_RU   --suffix Fleet --install-to FleetManagement

d365fo generate extension SecurityRole BudgetBudgetClerk   --suffix Fleet --install-to FleetManagement
```

The scaffolds are `AxSecurityDutyExtension` and `AxSecurityRoleExtension` —
root element and AOT folder in both cases — named `<Target>.<Suffix>`. Add the
privilege (duty extension) or the duty (role extension) to the scaffold; the
standard element itself stays untouched, which is what keeps the customisation
upgradeable and what `d365fo security role <Role>` will read back as the merged
result.

To change the grants of a duty or role that already exists, use `modify`. It
edits a duty or role of your own model in place, and writes into its extension
when the duty or role belongs to another model:

```sh
d365fo modify add-privilege MaintainFA_RU FmVehicleMaintain          # privilege in a duty
d365fo modify add-privilege FmFleetClerk FmVehicleView --role        # privilege straight in a role
d365fo modify add-duty BudgetBudgetClerk FmVehicleMaintenanceDuty    # duty in a role
d365fo modify remove-duty FmFleetClerk FmVehicleMaintenanceDuty
```

An extension only adds. It cannot take away a privilege or duty that the
standard element grants, so `remove-privilege` and `remove-duty` on another
model's duty or role refuse what the extension did not add itself.

## 3. Tracing what a user can actually reach

The chain is only as good as its weakest link, and reading it from XML is
error-prone. Ask the index instead:

```sh
d365fo security role FmFleetClerk --output json          # role → duties → privileges
d365fo security coverage FmVehicleListPage --type Menuitem --output json   # who can reach this?
```

## 4. Runtime checks in X++

```xpp
if (SecurityRights::hasMenuItemAccess(menuItemStr(FmVehicleListPage), MenuItemType::Display))
{
    element.design().visible(true);
}

if (SecurityRights::hasTableAccess(tableNum(FmVehicle), AccessType::Read))
{
    // at least read access to the table
}
```

Use these to **hide** UI the user cannot use — never as the only line of defence.
The privilege is the enforcement point; the check is a courtesy.

## 5. XDS — row-level security

Extensible Data Security policies (`AxSecurityPolicy`) restrict *rows*, not
operations. A policy names a primary table, a query that constrains it, and the
constrained tables the restriction propagates to.

```sh
d365fo generate security-policy FmVehiclePolicy \
  --primary-table FmVehicle --query FmVehicleByDealerQuery \
  --install-to FleetManagement
```

`PrimaryTable` carries the table name; `ConstrainedTable` is a `NoYes` flag, not
a place to put a second table name. Getting that backwards produces a policy the
provider cannot read.

**Inspecting a policy.** Use the CLI, never raw XML:

```sh
d365fo get security-policy FmVehiclePolicy --output json
d365fo security coverage FmVehicle --type Table --output json
```

- `get security-policy` returns `primaryTable` (the table name), `constrainedTable`
  (the `Yes`/`No` flag), `operation` (`Select` or `AllOperations`), `enabled`,
  `contextType` with its `roleName` or `contextString`, and the full
  constrained-table tree. `source` says whether it came from the `bridge` (the
  provider's effective values) or the `index`.
- `evidence` is `Complete`, `Partial` or `Legacy`. `unspecified` lists members the
  source did not state (the provider omits default-valued properties). A missing
  `operation` or `enabled` means **undetermined**, never "not enforced" — do not
  assume a default.
- `security coverage` reports the row-level state for a table: `Constrained`,
  `NotConstrained`, `Unknown` or `NotApplicable`. Each policy carries `appliesAs`
  (`Primary`, `Constrained`, `Traversed` or `Referenced`) and `inForce`. A child
  table is `Constrained` only when its own node has `Constrained = Yes`; a
  `Traversed` node is used only to join. `NotConstrained` is returned only when
  the index is complete; if indexed policies predate this shape (`Legacy`) or a
  flag is unstated, the answer is `Unknown` — run `d365fo index refresh`.

## 6. Configuration keys — the compile-time toggle

Configuration keys and Feature Management solve different problems:

| | Configuration key | Feature Management |
|---|---|---|
| When it takes effect | Compile/deploy time | Runtime |
| Scope | Tables, fields, menu items, security | Code paths |
| Cost of flipping | Recompilation + DB sync | None |

- Tables and fields under a disabled key are **excluded from the database
  schema**, from DMF, and from OData.
- Check at runtime with `isConfigurationKeyEnabled(configurationKeyNum(MyKey))`.
- Keys nest: disabling a parent disables every child.
- License codes gate which keys are available at all (ISV licensing).
- Always compile with your keys **disabled** at least once — code referencing a
  disabled field will not build.
- After changing keys, refresh the entity list in the Data management workspace.
- **For a new feature, prefer Feature Management** — see
  `d365fo knowledge get runtime-frameworks`.

The key itself is an `AxConfigurationKey`: `<Name>`, `<Label>` (463 of 472
shipped keys carry one), an optional `<ParentKey>` (349 do) and, on ISV keys, a
`<LicenseCode>`. `EnabledByDefault` is written only as the opt-out `No`.

```sh
d365fo generate configuration-key FmFleetTrial --label "@Fleet:TrialFeatures" \
  --parent-key Bank --install-to FleetManagement
```

An ISV solution puts its keys under its own license code (Microsoft Learn, ISV
licensing): add the certificate's public key (`.cer`) as a resource, create an
`AxLicenseCode` whose `Certificate` names that resource, then set each key's
`LicenseCode`.

```sh
d365fo generate resource FmFleetCert --file-name FmFleetCert.cer --source ./FmFleetCert.cer \
  --type Certificate --model FleetManagement --install-to FleetManagement
d365fo generate license-code FmFleetLicense --certificate FmFleetCert \
  --label "@Fleet:License" --group Module --install-to FleetManagement
d365fo generate configuration-key FmFleetTrial --license-code FmFleetLicense \
  --label "@Fleet:TrialFeatures" --install-to FleetManagement
```

`Group` (System), `Type` (Boolean) and `Package` (AdditionalModules) are written
only when they differ from those defaults. `--prerequisite` names up to five
license codes that must be enabled first. The shipped license codes carry a
numeric `PublicKey` instead of a certificate (`--public-key`).

```xpp
if (isConfigurationKeyEnabled(configurationKeyNum(WHSAdvanced)))
{
    this.processAdvancedWarehouse();
}
else
{
    this.processBasicWarehouse();
}
```

## Hard rules

- Each level is its own AOT folder: `AxSecurityPrivilege`, `AxSecurityDuty`,
  `AxSecurityRole`, `AxSecurityPolicy`. `d365fo generate {privilege|duty|role}`
  picks the right one — never point one kind at another's folder.
- Never grant an entry point directly on a role. Roles hold duties; duties hold
  privileges; privileges hold entry points.
- Label every privilege, duty and role — the label is what an administrator sees
  in the security configuration form.
- Never widen a Microsoft privilege in place. Add your own and put it in a duty.
