---
id: object-extension-authoring
description: Create a Table / Form / Edt / Enum extension, a new EDT (Extended Data Type), or a new base enum in D365 Finance & Operations. Use when the user asks to "extend a table", "add a field to standard CustTable", "extend an EDT", "add an enum value", "extend a form via FormExtension", "create an EDT", "create a new EDT", "create an enum", "generate edt", or "generate enum".
covers: Table / Form / EDT / Enum extensions; AOT XML safety
applyTo:
  - "**/AxTableExtension/**"
  - "**/AxFormExtension/**"
  - "**/AxEdtExtension/**"
  - "**/AxEnumExtension/**"
  - "**/AxEdt/**"
  - "**/AxEnum/**"
  - "**/*.Extension.xml"
  - "**/*Edt.xml"
  - "**/*Enum.xml"
appliesWhen: User intent mentions extending a Table / Form / Edt / Enum, adding fields to a standard table, adding controls to a standard form, extending an enum or EDT, creating a new EDT (Extended Data Type), or creating a new base enum.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Authoring object extensions (Table / Form / Edt / Enum)

> Object extensions are the **non-intrusive** way to add fields to standard
> tables, controls to standard forms, members to standard enums, and tighten
> standard EDTs. Unlike CoC class extensions they do not wrap method calls —
> they merge metadata at compile time.

## When to use which

| Standard object you want to change | Use |
|---|---|
| Add a field/index/relation to `CustTable` | `extension Table CustTable --suffix <Suffix>` |
| Add a control / data source / FastTab to a standard form | `extension Form CustTableListPage --suffix <Suffix>` |
| Tighten an EDT (e.g. lengthen a string, adjust label) | `extension Edt CustAccount --suffix <Suffix>` |
| Add new members to a base enum | `extension Enum NoYes --suffix <Suffix>` |
| Add behaviour to a class method | **NOT this** — use `coc-extension-authoring` instead |

## Pre-flight (ONE call)

```sh
d365fo prepare change <Target> --goal "<why>" --output json
```

Returns the resolved object type, existing extensions/CoC, the recommended
strategy, and a **grounding token** for `d365fo generate extension …
--grounding-token <token>`.

Fallback (prepare unavailable):

```sh
# 1) Confirm the target object exists
d365fo get {table|form|edt|enum} <Target> --output json

# 2) Discover existing extensions targeting it (avoid duplicate <Suffix>)
d365fo find extensions <Target> --output json
```

If `count > 0`, list the existing extensions to the user. The naming
convention is `<Target>.<Suffix>` (dot-separated; `Suffix` typically is the
model short-name or the feature name).

## Reuse before creating

`D365FO_CUSTOM_MODELS` constrains the model, not the feature suffix. If the
variable contains multiple models, resolve the active target model first from
the artifact named by the user, the model that already contains the related
extension, or the model currently being edited. If more than one custom model
could own the change, stop and ask. The extension suffix is separate from the
model name: extract `<ExistingSuffix>` from existing related extensions in the
active model, such as `<Target>.<ExistingSuffix>` or
`<Target>_<ExistingSuffix>_Extension`. If no suffix can be derived and the user
did not provide one, stop and ask for the suffix. Do not create a feature-named
extension such as `<Target>.<Feature>` or a class such as
`<Target>_<Feature>_Extension` merely because the request mentions a feature,
ticket, integration, customer name, or model name.

Before scaffolding a new extension, inspect the existing result from
`d365fo find extensions <Target> --output json`. It lists every extension kind the index
reads, so a menu item, a query or a data entity named like the target shows up too: read the
`kind` of each row, or pass `--kind <Kind>`.

- If an extension already exists in the target model and suffix family, modify
  that existing extension.
- If multiple extensions exist, stop and ask which artifact should own the
  change unless the user has named one explicitly.
- Create a new extension only when no existing extension owns that target/model
  concern or when the user explicitly asks for isolation.

## Scaffolding

```sh
# Add fields to standard CustTable in the FleetManagement model
d365fo generate extension Table CustTable --suffix Fleet --install-to FleetManagement

# Form extension targeting CustTableListPage
d365fo generate extension Form CustTableListPage --suffix Fleet --install-to FleetManagement

# Tighten the CustAccount EDT
d365fo generate extension Edt CustAccount --suffix Fleet --install-to FleetManagement

# Add an enum member to NoYes
d365fo generate extension Enum NoYes --suffix Fleet --install-to FleetManagement
```

Five more kinds take the same two positional arguments:

```sh
# Project an extra column through a standard view
d365fo generate extension View CustAccountName --suffix Fleet --install-to FleetManagement

# Add a range or data source to a standard query
d365fo generate extension Query AccountingSourceExplorerQuery --suffix Fleet --install-to FleetManagement

# Expose a model's field through a shipped data entity
d365fo generate extension DataEntityView CustCustomerV3Entity --suffix Fleet --install-to FleetManagement

# Add a privilege to a Microsoft duty / a duty to a Microsoft role
d365fo generate extension SecurityDuty MaintainFA_RU --suffix Fleet --install-to FleetManagement
d365fo generate extension SecurityRole BudgetBudgetClerk --suffix Fleet --install-to FleetManagement

# Extend a shipped map (AxMapExtension) — a shell; the contract declares no
# fields or mappings, and a stock installation ships no instance at all
d365fo generate extension Map AssetTransMap --suffix Fleet --install-to FleetManagement

# Add to a shipped menu (AxMenuExtension): the menu spellings, with a path prefix
# naming a new --submenu or an EXISTING element of the base menu (written as Parent)
d365fo generate extension Menu AccountsReceivable --suffix Fleet \
  --submenu "Fleet:@Fleet:Fleet" --item Fleet/FmVehicleListPageMenuItem \
  --item Customers/FmCustomer --after Customers --install-to FleetManagement
```

A menu extension that adds nothing is refused rather than written as an inert
shell; see `d365fo knowledge get forms-and-navigation` for the element shapes.

A menu item of another model is changed through a menu item extension
(`AxMenuItemDisplayExtension`, `AxMenuItemActionExtension`,
`AxMenuItemOutputExtension`). Its contract holds only `PropertyModifications`,
so the overrides are the whole extension:

```sh
# Point a shipped action menu item at your own class
d365fo generate extension MenuItemAction ReqCalcExplode --suffix Fleet \
  --set-property Object=FmPlanningRunner --install-to FleetManagement
```

Each `--set-property <Member>=<Value>` is checked against the base menu item
type: a member it does not have, `Name`, or an enum value it does not take is
refused, because the reader drops such an override and the change silently does
nothing. One without any override is refused too. `d365fo modify property` on a
menu item, table, EDT, duty or role of another model writes the same
`AxPropertyModification` into its extension.

## What lands on disk

Recognise the root element before editing an extension by hand — the AOT folder
and the root element always agree, and the file name is `<Target>.<Suffix>.xml`:

| Kind | Root element / AOT folder |
|---|---|
| `Table` | `AxTableExtension` |
| `Form` | `AxFormExtension` |
| `Edt` | `AxEdtExtension` |
| `Enum` | `AxEnumExtension` |
| `View` | `AxViewExtension` |
| `Query` | `AxQuerySimpleExtension` |
| `DataEntityView` | `AxDataEntityViewExtension` |
| `SecurityDuty` | `AxSecurityDutyExtension` |
| `SecurityRole` | `AxSecurityRoleExtension` |
| `Map` | `AxMapExtension` |
| `Menu` | `AxMenuExtension` |
| `MenuItemDisplay` / `MenuItemAction` / `MenuItemOutput` | `AxMenuItemDisplayExtension` / `AxMenuItemActionExtension` / `AxMenuItemOutputExtension` |

`AxQuerySimpleExtension` is the one to watch: the folder, the root element and
the metadata provider collection are all `QuerySimpleExtension(s)`. There is no
`AxQueryExtension` type in the platform at all, so an extension written under
that name resolves to nothing.

`AxMapExtension` is the thinnest of them: the contract declares only `Name`,
`IsObsolete`, `Visibility` and `Tags` — no fields, no mappings — and a stock
installation ships **no instance at all** (census over 200+ packages: 0 files).
The scaffold is therefore a shell for later edits; to change what a map maps
onto, extend the tables it is mapped to instead.

`generate extension` takes exactly two positional arguments (`<KIND> <TARGET>`);
the suffix is a named `--suffix <SUFFIX>` option, not a third positional
argument — passing it positionally fails with "Could not match '<value>' with
an argument." If `--suffix` is omitted it defaults to the
`D365FO_EXTENSION_SUFFIX` setting, then to the `--install-to` model name (or
`Extension`). When the team's suffix differs from the model name, set it once:
`d365fo config set D365FO_EXTENSION_SUFFIX <Suffix>`.

The scaffold emits a minimal `<AxXxxExtension>` element with the
`<Name>Target.Suffix</Name>` shape Visual Studio expects. After scaffolding,
add `<Fields>`, `<Controls>`, `<EnumValues>`, etc. with
`d365fo modify add-field|add-enum-value|property …` — never by editing the XML
text. Re-run `d365fo index refresh --model <Model>` so subsequent
`d365fo get` calls reflect the changes.

One property of an index or of an enum value is set the same way, checked
against the `AxTableIndex` and `AxEnumValue` contracts, and `--clear` puts it
back to its default:

```sh
d365fo modify index-property FmVehicle VehicleIdx AlternateKey --value Yes
d365fo modify enum-value-property FmVehicleStatus Rented Label --value @Fleet:Rented
d365fo modify enum-value-property FmVehicleStatus Rented ConfigurationKey --clear
```

In an extension only the indexes and values the extension adds can be changed.
An enum value's `Name` and `Value` are refused, because stored rows keep the
number they were saved with.

## Scaffolding new EDTs and enums

When you need a standalone EDT or enum (not an extension of an existing one), use the generate commands directly:

```sh
# New string EDT — check for an existing one first
d365fo search edt <NamePart> --output json

d365fo generate edt CustCustomId \
  --base-type String --size 20 --label "@MyModel:CustCustomId" \
  --out c:/AOT/MyModel/AxEdt/CustCustomId.xml

# Derive from an existing EDT (inherits base type and format)
d365fo generate edt CustCustomAccount \
  --extends CustAccount \
  --label "@MyModel:CustCustomAccount" \
  --out c:/AOT/MyModel/AxEdt/CustCustomAccount.xml

# New extensible enum — check for existing first
d365fo search enum <NamePart> --output json

d365fo generate enum CustCustomStatus \
  --value "None:0:@SYS000" --value "Active:1:@SYS001" --value "Closed:2:@SYS002" \
  --out c:/AOT/MyModel/AxEnum/CustCustomStatus.xml
```

`--base-type` accepts `String`, `Integer`, `Real`, `Int64`, `Date`, `UtcDateTime`, `Enum`, `Guid`. Enums are `IsExtensible=Yes` by default — pass `--non-extensible` to opt out (`--no-extensible` is not a recognized flag and is silently ignored, leaving the enum extensible).

## XDS Security Policy scaffolding

When adding row-level security via Extensible Data Security (XDS):

```sh
# Check for existing policies on the same table first
d365fo search security-policy <ConstrainedTableName> --output json

d365fo generate security-policy CustCustomSecurityPolicy \
  --constrained-table CustCustomTable \
  --policy-query CustCustomPolicyQuery \
  --operation Select \
  --context-type RoleName --context-value CustCustomRole \
  --out c:/AOT/MyModel/AxSecurityPolicy/CustCustomSecurityPolicy.xml
```

`--operation` accepts only `Select` (default) or `All` — `Insert`/`Update`/`Delete` are rejected with "Unknown --operation '<value>'. Expected Select | All." `--operation All` emits `<Operation>AllOperations</Operation>` in the generated XML (the real `AxSecurityPolicy.Operation` property is the `SecurityPolicyApplicability` enum: `Select | Insert | Update | Delete | InsertUpdateDelete | AllOperations` — confirmed against `Microsoft.Dynamics.AX.Metadata.dll`; this CLI only exposes the two most common values). The policy query (`--policy-query`) is a separate `AxQuery` AOT object that must already exist or be scaffolded with `d365fo generate query`.

After scaffolding, verify with:
```sh
d365fo get security-policy CustCustomSecurityPolicy --output json
```

## Hard rules

- Never have two extensions with the same `<Target>.<Suffix>` in the same
  model — `d365fo find extensions` first.
- Never create a feature-specific extension when a model-level extension for
  the same target already exists and is the natural owner of the change.
- Never rewrite an existing extension XML file wholesale. Preserve unrelated
  nodes and only add the requested structural element(s).
- Before a `modify` that writes to an extension, run it as
  `modify batch … --dry-run`. `created: true` for an extension that already
  exists means the write would replace it: stop and tell the user. After the
  write, read `git diff` of the extension file; only the requested change may
  show.
- After changing extension XML, validate XML well-formedness, run
  `d365fo validate xpp <file> --code-type xml-any --output json` (file is a
  positional argument, not `--file`), run
  `d365fo index refresh --model <Model>`, and re-read the target metadata.
- Prefer a metadata property over code. If the CLI cannot set the property the
  user asked for, tell them and ask; do not replace it with X++ on your own.
- Never use `extension` for class behaviour changes — that is CoC's job
  (`d365fo generate coc <Class>`).
- Never modify the standard object directly (over-layering) — extensions are
  the supported mechanism. Over-layering is reserved for ISVs with explicit
  contractual permission.
- Always pass labels (`@File:Key`) for added fields' captions — never
  hardcoded text (BP `BPErrorLabelIsText`).
- Never guess EDT base types — `d365fo get edt <Name>` first.
- Always check for existing security policies before adding a new one — `d365fo search security-policy` first.
- After scaffolding, run `d365fo build` only on user request.


## Rule canon — AOT XML safety

<!-- canon:aot-xml-safety -->
- Never rewrite an existing AOT XML file wholesale. Preserve unrelated
  `<DataSourceModifications>`, `<DataSourceReferences>`, `<DataSources>`,
  `<Controls>`, methods, extension properties, and pattern metadata.
- Validate every changed XML file: XML parser first, then
  `d365fo validate xpp --file <f> --code-type xml-any --output json`, then
  `d365fo index refresh --model <Model>`, then re-read the object with
  `d365fo get ... --output json`.
- For new forms based on an example, read the example and keep the same pattern
  contract unless the user asked otherwise. Required pattern controls/datasources
  are mandatory, not optional inspiration.
<!-- /canon -->
