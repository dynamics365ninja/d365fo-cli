---
id: form-pattern-scaffolding
description: Scaffold an AxForm in D365 Finance & Operations using one of the ten canonical patterns (SimpleList, SimpleListDetails, DetailsMaster, DetailsTransaction, TaskParentChild, Dialog, TableOfContents, Lookup, ListPage, Workspace), or create a Display / Action / Output menu item. Invoke whenever the user asks to "create a form", "scaffold a list page", "make a dialog", "build a workspace", "create a menu item", "add a Display menu item", or "add an Action menu item".
covers: FormRun lifecycle, 10 form patterns, Display/Action/Output menu items
applyTo:
  - "**/AxForm/**"
  - "**/*Form.xml"
  - "**/AxMenuItemDisplay/**"
  - "**/AxMenuItemAction/**"
  - "**/AxMenuItemOutput/**"
appliesWhen: User intent mentions creating an AxForm, choosing a form pattern, list pages, master records, dialogs, lookups, workspaces, details/transaction (header+lines) forms, or creating a Display / Action / Output menu item.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Authoring AxForm XML — pattern-correct

> The CLI's `d365fo generate form` mirrors `d365fo-mcp-server`'s
> `generate_object` (`objectType=form`). The ten D365FO patterns are validated against real
> AOT forms (`CustGroup`, `PaymTerm`, `CustTable`, `SalesTable`, …). Hand-rolled
> XML loses ActionPane, QuickFilter, FastTabs, the right `PatternVersion`,
> and the design-time hooks Visual Studio expects — **never hand-roll**.

## ⛔ Anti-pattern: escalating workarounds

```
WRONG SPIRAL (each step is more wrong):
 1. "I'll write the AxForm XML by hand"
 2. "It's only 3 elements, I'll skip ActionPane / QuickFilter"
 3. "PatternVersion 1.0 is fine instead of 1.1"
 4. "I'll add SimpleList without grid columns"

CORRECT — always:
 d365fo generate form <Name> --pattern <P> --table <T> --field <F1> --field <F2> --install-to <Model>
```

## Pre-flight

```sh
d365fo search form <Name> --output json          # collision check (runs `search any <Name> --kind form`)
d365fo get table <PrimaryTable> --output json    # field list for the grid

# Pattern spec — required structure, versions, when-to-use, reference forms
d365fo form-pattern spec --output json                  # list all known patterns + sub-patterns
d365fo form-pattern spec DetailsMaster --output json    # full structural spec for one pattern

# Pattern reconnaissance — what do peers use for THIS table / similar entities?
d365fo find form-patterns --table <PrimaryTable> --output json
d365fo find form-patterns --similar-to <ReferenceForm> --output json
d365fo find form-patterns --pattern SimpleList --output json   # pattern catalogue
```

The analyzer (`d365fo find form-patterns`) reads `<Design><Pattern>` from
every indexed AxForm. Use it instead of guessing — pass the most-common peer
pattern straight into `--pattern` on the next step. With no flags it returns
a histogram so you can see what shapes exist before drilling in.

When the user provides an existing form as an example, treat it as a pattern
contract, not as optional inspiration:

```sh
d365fo get form <ExampleForm> --output json
d365fo find form-patterns --similar-to <ExampleForm> --output json
```

Use the same pattern family unless the user explicitly requests a different
one. After generation, verify that the new form still contains the pattern's
required scaffolding: datasource(s), design pattern/version metadata, required
ActionPane/Body/Tab/FastTab/grid/QuickFilter controls, and required line/header
datasources for transaction forms. Missing pattern elements are a failed
generation even if the XML is well-formed.

## Pattern catalog

| Pattern | When to use | Required |
|---|---|---|
| `SimpleList`         | Setup / config list (read-mostly grid) | `--table` |
| `SimpleListDetails`  | List + detail panel on the right | `--table`, `--section Name:Caption` |
| `DetailsMaster`      | Full master record (CustTable shape) | `--table`, FastTabs via `--section` |
| `DetailsTransaction` | Header + lines (SalesTable / SalesLine) | `--table`, `--lines-table` |
| `TaskParentChild`    | Header grid above a lines grid, both on one page | `--table`, `--lines-table` |
| `Dialog`             | Popup parameter dialog | (datasource optional) |
| `TableOfContents`    | Tabbed settings page (parameters form) | `--section` per tab |
| `Lookup`             | Dropdown lookup form | `--table` |
| `ListPage`           | Top-level navigation list page | `--table` |
| `Workspace`          | Operational workspace with KPI tiles + panorama sections | `--section` per panorama section |

Aliases recognised: `master`, `transaction`, `toc`, `panorama`,
`drop-dialog`, `dropdialog`, `simplelist-details`, etc.

`TaskParentChild` is the pattern of AX 2012 header-and-lines forms, and shipped setup and
inquiry forms still use it. For a new order or journal, take `DetailsTransaction`. Its lines
follow the selected header through the relation between the two tables: without one the command
warns, and the lines grid shows the same rows whichever header is selected.

Beyond the ten templates, catalog patterns without a hand-written template
(`Wizard`, `DropDialog`, `TaskSingle`, `FormPartSectionList`,
`FormPartFactboxCard`, `FormPartFactboxGrid`, …) are **expanded from the same
pattern spec the validator enforces**: the required skeleton comes out
structurally pattern-correct by construction and self-tests before writing. A
pattern the expander cannot faithfully build (a required wildcard slot, or
sibling slots sharing a control type) is refused with the
reason; author those by hand from `d365fo get form-pattern <NAME>`. Expanded
forms carry the required containers only — content and sub-patterns are yours
to add.

## Scaffolding examples

```sh
# Master form for a vehicle table
d365fo generate form FmVehicle \
    --pattern master \
    --table FmVehicle \
    --field VIN --field Make --field Year \
    --section General:"@SYS:General" \
    --section Notes:"@SYS:Notes" \
    --install-to FleetManagement

# Order header + lines (DetailsTransaction)
d365fo generate form FmOrder \
    --pattern transaction \
    --table FmOrderHeader \
    --lines-table FmOrderLine \
    --field OrderId --field CustAccount --field DeliveryDate \
    --install-to FleetManagement

# Header grid above a lines grid (TaskParentChild)
d365fo generate form FmServicePlan \
    --pattern TaskParentChild \
    --table FmServicePlan \
    --lines-table FmServicePlanLine \
    --field PlanId --field Description \
    --lines-field LineNum --lines-field TaskId \
    --install-to FleetManagement

# Dialog (no primary datasource needed)
d365fo generate form FmRunImport --pattern dialog --install-to FleetManagement

# Workspace with two panorama sections
d365fo generate form FmFleetWorkspace \
    --pattern workspace \
    --section Recent:"@Fleet:Recent" \
    --section Pending:"@Fleet:Pending" \
    --install-to FleetManagement
```

`--field <F>` is repeatable — these become grid / detail columns; `--lines-field <F>` does the
same for the lines grid of `DetailsTransaction` and `TaskParentChild`. The
section template is `--section Name:Caption` (split on the first `:`).

## Changing an existing form

```sh
# Control with its properties in one call; --project lists the form (or its extension) in the VS project
d365fo modify add-control ForecastParameters TransportDaysGroup --type Group --parent TabPageTransport \
    --caption "@FAB:TransportDays" --pattern FieldsFieldGroups --pattern-version 1.1 --project FAB.rnrproj
# Any property of an existing control, checked against its control type
d365fo modify control-property ForecastParameters NewButton NeedsRecord --value No
# A control of a standard form, from your extension of it
d365fo modify control-property CustGroup ButtonGroup Visible --value No --extension Contoso --extension-model MyModel
# A data source property (AllowCreate, AllowDelete, InsertIfEmpty, LinkType, …)
d365fo modify datasource-property ForecastParameters ForecastParameters InsertIfEmpty --value No
# Rename a control; its methods, quick filter targets and formControlStr follow
d365fo modify rename-control ForecastParameters CopiedToolbar --new-name TransportBar
# Repair only the subtree you changed, never the whole form
d365fo form-pattern repair ForecastParameters.xml --control TabPageTransport --apply
```

- Every `modify` form write returns the pattern rules it newly breaks in `warnings`
  (FP003 "missing a child required by pattern …"). xppc does not check patterns —
  Visual Studio does — so treat those warnings as build errors. `d365fo build`
  reports them as `FormPattern` warnings (errors with `D365FO_FORM_PATTERN_ENFORCE=true`,
  which also refuses the write).
- A TabPage of a TableOfContents form holds a title group and one body (a Group or a
  Tab) and nothing else: put new controls — a Grid included — inside the body, never
  beside it; anything beside it is FP004 in xppc and Visual Studio. A Group with
  sub-pattern FieldsFieldGroups needs `ColumnsMode=Fill` (FP011). Read `d365fo form-pattern spec TableOfContents` first.
- From a form extension, `control-property` changes a control of the base form only where
  the platform merges it: Visible, Enabled, AllowEdit, Label, Caption, Text, HelpText,
  CountryRegionCodes, NeededPermission, EnableFormRef, Pattern, PatternVersion, Style (plus DataGroup of a grid,
  NeedsRecord and SaveRecord of a plain button). Anything else (Mandatory, Width, MenuItemName, …)
  is refused; set it at run time in X++, in an extension class of the form. Never write such a
  modification by hand: it loads and builds, and the platform ignores it.
- `modify batch` steps refuse unknown keys; an `add-control` step takes
  `"properties": {"Caption": "@X"}`, and `control-property` is a step operation.
- A datasource for a parameter table does not create its record: the form's `init`
  (or the table's `find()`, which `generate table --pattern parameter` writes) must
  call `<Table>::find()`, which creates the row on first use.
- `generate datasource-method` / `control-method` write the method indented as
  Visual Studio does for a nested class (declaration in column 9, body in 13).
  An older method in column 5 fails BPIndentationError: `--overwrite` rewrites it.
- `Custom` as a pattern or sub-pattern is a warning (VS: `BPWarningFormDesignOrControlsWithCustomPattern`), not an error.

## The deprecated alias

`d365fo generate simple-list <Name> --table <T>` still exists and produces exactly
what `generate form <Name> --pattern SimpleList --table <T>` produces — it is a
kept-for-compatibility alias, not a second scaffolder. Prefer the `--pattern` form:
the alias reaches one of the ten patterns and cannot express any of the other
nine, so a workflow built on it has to be rewritten the moment the form turns
out to want SimpleListDetails or ListPage.

## Hard rules

- Never hand-roll AxForm XML — always use `--pattern`.
- `generate form` runs a structural pattern self-test (FP001–FP011) before
  writing; structural violations (unknown pattern, missing required controls,
  wrong order, disallowed children, misapplied sub-patterns) **block the write**
  while `D365FO_FORM_PATTERN_ENFORCE=true` (the default). Don't bypass the gate —
  fix the structure (`d365fo form-pattern spec <P>` shows the required tree).
- After editing form XML by hand or via an example, validate it:
  `d365fo form-pattern validate <file> --output json` (exit 2 = structural errors).
- Never skip the primary datasource for SimpleList / Lookup / ListPage / Master / Transaction patterns.
- Never drop required pattern controls or metadata from a generated form copied
  from an example. Validate against the example's pattern before finishing.
- Never rewrite an existing AxForm or AxFormExtension XML file wholesale.
  Preserve unrelated `<Controls>`, `<DataSourceModifications>`,
  `<DataSourceReferences>`, `<DataSources>`, methods, extension properties,
  and pattern metadata exactly.
- After changing form XML, validate XML well-formedness, run
  `d365fo validate xpp <file> --code-type xml-any --output json` (file is a
  positional argument, not `--file`), run
  `d365fo index refresh --model <Model>`, and re-read with
  `d365fo get form <Form> --output json`.
- Never use `Dialog` or `TableOfContents` patterns for transactional grids.
- Pre-flight `search form <Name>` (the same as `search any <Name> --kind form`) before scaffolding to avoid collisions.
- Caption strings must be labels (BP `BPErrorLabelIsText`) — never raw text.
- After scaffolding, run `d365fo build` only on user request.

## FormRun lifecycle & extension points

Forms follow a strict initialization order. Extension code must respect it.

**Initialization sequence:**
1. `form.init()` — form structure loaded; data sources NOT yet active.
2. `FormDataSource.init()` — each data source initializes (link types resolved).
3. `form.run()` — form becomes visible.
4. `FormDataSource.executeQuery()` — initial data load.

**Common extension points (via CoC or event handlers):**

| Method | When to use |
|---|---|
| `FormDataSource.init()` | Add ranges, modify query before first execution |
| `FormDataSource.executeQuery()` | Modify query dynamically on each refresh |
| `FormDataSource.active()` | Cursor moves to a new record — update dependent UI |
| `FormDataSource.validateWrite()` | Checks only this form needs; data validation goes in the table's `validateWrite()` |
| `FormDataSource.write()` | Post-save logic |
| `FormControl.clicked()` / `modified()` | Button/field interaction |

Validation and defaults that belong to the data (`validateWrite`,
`validateDelete`, `validateField`, `initValue`) go on the **table**, so that other
forms and data entities apply them too and X++ code can call them:
`d365fo knowledge get table-scaffolding --section "Validation and defaulting on the table"`.

**Key form interaction APIs:**
- `FormDataSource.research(retainPosition: true)` — refresh grid, keep cursor position.
- `element.args()` — access caller context (menu item, record, enum parameter).
- `FormDataSource.queryBuildDataSource()` — underlying `QueryBuildDataSource` for runtime range manipulation.
- `FormDataSource.filter(fieldNum, value)` / `removeFilter(fieldNum)` — programmatic quick-filter.
- `element.design().controlName(formControlStr(MyForm, MyControl))` — access control by name at runtime.

**Rules:**
- Use `d365fo get form <Name> --output json` to find exact control names before wrapping.
- NEVER guess control names — they differ from field names and are often prefixed.
- Cannot add new methods via CoC on `formdatasourcestr`/`formdatafieldstr`/`formControlStr` — only wrap methods that already exist.

## Menu items

Menu items are the AOT entry points that open a form, call a class action, or trigger a report. Always scaffold the menu item alongside or after the target form.

```sh
# Display menu item — opens a form (most common)
d365fo generate menu-item FmCustomersMenuItem \
  --kind Display --object FmCustomers --object-type Form \
  --label "@Fleet:Customers" \
  --install-to FleetManagement

# Action menu item — calls a class runnable (batch/service)
d365fo generate menu-item FmPostOrdersAction \
  --kind Action --object FmPostOrdersService --object-type Class \
  --label "@Fleet:PostOrders" \
  --install-to FleetManagement

# Output menu item — triggers a report
d365fo generate menu-item FmOrdersReportMenuItem \
  --kind Output --object FmOrdersReport --object-type Report \
  --label "@Fleet:OrdersReport" \
  --install-to FleetManagement
```

**Hard rules:**
- One menu item per AOT type (`AxMenuItemDisplay`, `AxMenuItemAction`, `AxMenuItemOutput`) — naming convention `<ObjectName>MenuItem` or `<ObjectName>Action`.
- Do not create an `Action` menu item pointing to a form — use `Display`.
- After creating a menu item, it must be added to a menu or a security privilege to be reachable.
- Generated menu items always include `<Image><ImageType>Symbol</ImageType></Image>` — this avoids `BPErrorMissingOrUnsupportedImage` (an omitted or `File`-typed image fails best-practice checks; `Symbol` inherits the icon from the target object and is always valid).
