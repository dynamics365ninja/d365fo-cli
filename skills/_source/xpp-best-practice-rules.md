---
id: xpp-best-practice-rules
description: Best-practice (BP) rules every generated X++ file must satisfy — today/DateTimeUtil, label-typed messages, EDT migration, nested loops, alternate keys, doc comments, label existence. Invoke whenever you scaffold or edit X++ that will eventually be linted by xppbp.exe.
covers: BP rules: `today()`, labels, nested loops, alternate keys, `[SysObsolete]`
applyTo:
  - "**/*.xpp"
  - "**/AxClass/**"
  - "**/AxTable/**"
  - "**/AxForm/**"
appliesWhen: User intent involves authoring X++ that must pass `d365fo bp check` / xppbp.exe — i.e. virtually all D365FO code.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Best-practice rules — generated X++ must be BP-clean

> **Source of truth:** [`d365fo bp check`](https://github.com/dynamics365ninja/d365fo-cli/blob/main/docs/EXAMPLES.md#windows-only-ops-d365fo-vm) — the Windows-VM runner that executes `xppbp.exe`. The list below covers the non-negotiable BP rules every scaffold and hand-edit must satisfy out of the box.

## Per-rule rules

### `BPUpgradeCodeToday` — `today()` is forbidden

`today()` ignores the user's preferred time-zone. Always use:

```xpp
TransDate today = DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone());
```

### `BPErrorLabelIsText` — no hardcoded UI strings

Every string passed to `info()` / `warning()` / `error()` / `Box::yesNo()` etc. must be a label token of the form `@File:Key`. Search before you create:

```sh
d365fo labels search "Vehicle is required" --lang en-us --output json
d365fo labels resolve @SYS12345                          # confirm an existing token
```

If no match → create the label via your model's labels file, then reference it. Never inline.

### `BPErrorEDTNotMigrated` — migrate a field's EDT relation to the table

A table field whose EDT (or an EDT it extends) references a table needs a table relation that is
marked as a migrated EDT relation: `EDTRelation=Yes` on the relation, and the field's EDT as
`SourceEDT` on its constraint. A relation without these marks does not clear the error. Decide per
field:

- **The table needs the relation** (joins, lookups, delete actions, an entity over it):
  `d365fo generate table-relation <Table> --field <F> --apply-to <table-xml>`. When the field
  already has a relation without the marks, the output lists it under `notMigrated`: add
  `--migrate` to mark it.
- **The table does not need it:**
  `d365fo modify field-property <Table> <F> IgnoreEDTRelation --value Yes`. 13,180 shipped fields
  do this (for example `SalesLine.ItemId`).

An EDT with no table reference anywhere in its `Extends` chain has no EDT relation, so this error
does not apply. Use `d365fo modify add-relation` for a relation you want anyway.

### `BPCheckNestedLoopinCode` — no nested data-access loops

Nested `while select` blocks are forbidden:

```xpp
// ❌ WRONG
while select custTable
{
    while select custInvoiceJour where custInvoiceJour.OrderAccount == custTable.AccountNum
    { … }
}

// ✅ CORRECT — single join
while select custTable
    join custInvoiceJour
    where custInvoiceJour.OrderAccount == custTable.AccountNum
{ … }
```

For *filter-only* joins use `exists join` / `notExists join`. For complex correlations pre-load to a `Map` or temp table.

### `BPCheckAlternateKeyAbsent` — every table needs an alternate key

A unique index on the natural key, marked `AlternateKey = Yes`. The CLI's `d365fo generate table` emits a `PrimaryIdx` index with `<AlternateKey>Yes</AlternateKey>` when `--primary-key` names the key or `--pattern` implies it — don't strip it. With neither, it writes no key and warns.

### `BPErrorUnknownLabel` — labels referenced must exist

`@File:Key` tokens must resolve to a real entry in an indexed label file. Confirm with:

```sh
d365fo labels resolve @File:Key --lang en-us,cs --output json
```

If the result is `ok:false` with `LABEL_NOT_FOUND`, **stop** and either pick an existing label (`d365fo labels search …`) or add the entry to the model's labels file before referencing it.

### `BPXmlDocNoDocumentationComments` — meaningful doc comments

Every class and every method, private ones included, needs a non-trivial `/// <summary>`.
A method also needs a `/// <param>` for each parameter and, unless it returns `void`, a `/// <returns>`:

```xpp
/// <summary>Calculates the customer balance in the company currency.</summary>
/// <param name="_includeOpen">Whether open transactions count.</param>
/// <returns>Balance in MST.</returns>
public AmountMST balanceMST(boolean _includeOpen = true) { … }
```

Auto-generated stubs ("This method does foo.") do **not** count. Restate the contract.

- The tags are separate checks: `BPXmlDocParameterNotDescribed` (a parameter without `<param>`),
  `BPXmlDocNoReturns` (a non-void method without `<returns>`), `BPXmlDocReturnsVoid` (`<returns>` on a
  `void` method). A `<summary>` alone satisfies neither of the first two.
- Match the layout of the surrounding code: tags on one line or on several, the same indentation.
- Changing a signature changes its tags: add, rename or remove the `<param>` with the parameter.

A `///` comment is parsed as XML: a bare `&` or `<` in its prose makes xppbp report
`BPXmlDocMalformed` (`d365fo validate xpp` warns **DOC001**). Write the word ("and",
"less than") instead of an entity, because an escaped entity does not survive the write path.

### No dupes on the inheritance chain

Adding a method that already exists on a base class in the same model is rejected by the compiler as an invalid re-declaration (not a specific named BP rule — there is no `BPDuplicateMethod` rule in the shipped Best Practice rule assemblies). Run `d365fo get class <Base>` to confirm before adding.

## Label-on-field exception

When adding a field whose **EDT** already carries a label, do **NOT** set `--label` on the field — it inherits from the EDT. Override only if you deliberately want a different caption in this table:

```sh
d365fo generate table FmVehicle \
    --field VIN:VinEdt:mandatory      \   # ← VinEdt has Label = "VIN" — leave it alone
    --field Make:Name                  \   # ← inherits "Name" from EDT
    --label "@Fleet:Vehicle"
```

## Linting workflow

```sh
# In-process heuristics — fast, runs anywhere, useful for CI:
d365fo lint --format sarif > lint.sarif

# Run specific method-flag categories (detected at index-extract time):
d365fo lint --category today-usage          # BPUpgradeCodeToday: today() calls
d365fo lint --category do-insert-update     # doInsert/doUpdate/doDelete usage
d365fo lint --category doc-comment-missing  # BPXmlDocNoDocumentationComments

# Full BP — only on the Windows VM, only on user request:
d365fo bp check --model MyModel --output json
# Only the objects of the project you changed, errors first:
d365fo bp check --model MyModel --project path/to/MyProject.rnrproj --output json
```

`bp check` returns `counts`, `byMoniker` and `diagnostics` (object, path, line, message). Read
`diagnostics` and fix by moniker; `--moniker <M>` lists one rule's findings.
On a model that already carries findings, report only yours: `--changed <base-branch>` keeps the
findings on the objects the branch changed, and `--baseline <file>` (written once with
`--write-baseline`) leaves only the findings that are new. A new finding is yours to fix.

The built-in categories are: `table-no-index`, `ext-named-not-attributed`, `string-without-edt`, `today-usage`, `do-insert-update`, `doc-comment-missing`, `nested-select`, `insert-in-loop`, `tts-try-catch`, `empty-table-method`, `batch-no-cango`, `force-literals`, `public-instance-field`, `cache-lookup-mismatch`, `missing-delete-action`, `no-alternate-key`, `interface-method-no-body`, `table-no-declaration`, `entity-no-declaration`, `entity-no-query-declaration`, `entity-relation-not-written`, `staging-index-shape`, `entity-action-not-granted`, `jobject-add-anytype`, `suppress-unknown-label`, `label-is-text`, `operational-domain-property`, `subscriber-access-level-property`. `label-is-text` reads every AOT file of the model (reports, label files and resources aside): a `Label`, `HelpText` or `Caption`, or a form control's `Text`, that is plain text instead of a label id fails `BPErrorLabelIsText` or `BPErrorHelpIsText`. `operational-domain-property` and `subscriber-access-level-property` read the `AxTable`, `AxMenuItemAction` and `AxMenuItemDisplay` files: they reproduce the OperationalDomain and SubscriberAccessLevel rules a build pipeline's newer BP extensions report (`BPCheckTableOperationalDomainPropertyNotSpecified` and its seven siblings), which a local `bp check` on an older platform does not. `interface-method-no-body` reads the model's `AxClass` files (an interface method needs an empty `{ }` body, not a `;`) and warns when it cannot find a model's folder. `table-no-declaration` reads the `AxTable` files: a table (not a staging table) without `<Declaration>` misbehaves at run time. The entity categories read the `AxDataEntityView` files: an entity without `<Declaration>` never writes a row, an entity whose `ViewMetadata` has no `classDeclaration` is not in Visual Studio's shape, a written joined data source with `UseRelations=Yes` and no `<Relations>` is skipped by the persister, and a DMF staging table needs an index that starts with `DefinitionGroup, ExecutionId`. `jobject-add-anytype` reads the method sources: an anytype value (`conPeek(…)`, an enumerator's `current()`) passed straight to `JObject.Add(name, value)` or `set_Item` compiles and fails at run time with "Unable to cast object of type 'System.String' to type 'Newtonsoft.Json.Linq.JToken'", so assign it to a typed local first (`str id = conPeek(ids, i); obj.Add('id', id);`). `suppress-unknown-label` reads the method sources: a method-level attribute that suppresses `BPErrorUnknownLabel` (or `BPUnusedStrFmtArgument`) is right for labels of another package, which xppbp cannot read, but it hides every unknown label of the method, so a label of the model's own that was never created builds clean and users see the raw id. It is reported when the method also uses a label that does not resolve or one of its own label file. Suppress only the other package's label in the model's best practice suppressions (Edit Best Practice Suppressions in Visual Studio), naming the label, instead. The method-flag categories are populated at extract time by scanning `<Source>` text — no full body is stored. Re-run `d365fo index refresh` after editing source before linting.

A repository can add its own rules in `.d365fo/rules/*.json` (team rule packs, ids like `fleet/table-needs-label`). They run with the built-in ones and their findings name the pack file. `d365fo lint --list-rules` (MCP `lint` with `listRules: true`) lists every rule with its origin, so you can tell a team rule from a built-in one. A finding from a team rule is that team's convention: fix it the way its `fix` says. A pack can also raise or lower a built-in rule (`overrides`): the severity lint and `validate xpp` report is then the team's, and the section names the pack in `severitySetIn`. `validate xpp` runs the pack rules too, so a team rule can fail it before the file is written. If lint or validate refuses with `BAD_INPUT` naming a pack file, the pack is broken: report it, do not work around it.

**Never** auto-run `bp check`. It blocks the user (slow, Windows-only). Say *"Changes scaffolded. Run `d365fo bp check` when you're ready."*

Suppress a BP finding only when the rule truly does not apply, and say why: `d365fo modify add-bp-suppression <Model> <Moniker> --path <dynamics://…> --justification "<why>"` writes the model's `_BPSuppressions.xml` and refuses a moniker no rule set declares. `d365fo bp-moniker suppressions <Model> --stale` (MCP `get_knowledge` `kind=bp-moniker` `action=suppressions`) lists the suppressions that no longer apply, because the object or method is gone, the moniker is retired or the entry is a second copy. Remove those with `d365fo modify remove-bp-suppression`.

## Hard "never" list

- **Never** call `today()`.
- **Never** hardcode a UI string in `info()` / `warning()` / `error()`.
- **Never** nest `while select` blocks.
- **Never** ship a table without an alternate key.
- **Never** reference a label without verifying it exists.
- **Never** auto-run `d365fo bp check`.

## CLI object-discovery best practices

When the user asks a **functional** question — "which classes print a free invoice", "which classes process sales orders" — translate it into **2–4 English keyword fragments** and run a single targeted batch search. Always add `--kind class` (or the relevant kind) to avoid scanning all 13 object types.

```sh
# ✅ CORRECT — kind-filtered, fast
d365fo search batch FreeTextInvoice PrintFreeTxt FreeInv --kind class --output json

# ❌ WRONG — full scan across Tables/Classes/EDTs/Enums/Forms/… slow and noisy
d365fo search batch FreeTextInvoice PrintFreeTxt FreeInv --output json
```

- Use **at most 4 fragments** per call. More fragments add tokens, not precision.
- Use the **English AOT name** (`FreeTextInvoice`, not `volná faktura`).
- If the result set has >50 hits, refine with a tighter fragment instead of adding more queries.
- After identifying candidate names, resolve details with `d365fo get class <Name> --output json`.


## Rule canon — non-negotiables

<!-- canon:core -->
1. NEVER guess method signatures — `d365fo get class <Name>` first.
2. NEVER use `today()` — use `DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone())`.
3. NEVER call functions in `where` — assign to a local first.
4. NEVER hardcode strings in `info()`/`warning()`/`error()`. Search labels first.
5. NEVER nest `while select` — use `join` / `exists join` / `notExists join`.
6. EDT-label exception: when adding a field whose EDT carries a label, do NOT
   set `--label` on the field — it inherits.
7. ALWAYS document every class and method, including private ones, with a meaningful
   `/// <summary>`, a `/// <param>` for every parameter and a `/// <returns>` for every
   non-void method. Match the layout of the surrounding code.
8. NEVER call `[SysObsolete]` methods. `d365fo analyze obsolete --model <MODEL>` lists the
   classes and methods marked `[SysObsolete]` that a model still uses, each with its message
   (which names the replacement) and `error: true` when the use is a compile error. Fix the
   `error` ones first.
9. NEVER make instance fields `public` — default `protected`; expose via `parmFoo`.
10. NEVER `doInsert`/`doUpdate`/`doDelete` for normal logic — migration only.
11. Standard data events: `[DataEventHandler]`, NOT `[SubscribesTo + delegateStr]`.
    `delegateStr` is for *custom* delegates only.
12. NEVER pass `tableGroup="TempDB"`. `TableGroup` is business role
    (`Main` / `Transaction` / `Parameter` / `WorksheetHeader` / `WorksheetLine`
    / `Reference` / `Framework` / `Group` / `Miscellaneous`). `TableType` is
    storage (`RegularTable` / `TempDB` / `InMemory`). Temp tables:
    `tableType=TempDB`, `tableGroup=Main`.
13. Class member variables go INSIDE the class `{ }`; methods at top level.
14. Declare each local in the smallest block that covers every use, just before
    its first use — NOT at the top of the method (pre-D365FO style, even when
    the surrounding code does it). `d365fo validate xpp` reports BP007.
<!-- /canon -->

## Rule canon — must pass `d365fo bp check`

<!-- canon:bp -->
- `BPUpgradeCodeToday` — never `today()`.
- `BPErrorLabelIsText` — `info`/`warning`/`error` need labels.
- `BPErrorEDTNotMigrated` — a field whose EDT references a table needs a table relation marked `EDTRelation=Yes` with `SourceEDT` (`generate table-relation --apply-to <xml>`, `--migrate` for an existing one), or `IgnoreEDTRelation=Yes` on the field when no relation is wanted.
- `BPCheckNestedLoopinCode` — no nested `while select`.
- `BPCheckAlternateKeyAbsent` — every table needs a unique alternate key.
- `BPErrorUnknownLabel` — referenced labels must exist.
- `BPXmlDocNoDocumentationComments` — meaningful `/// <summary>`.
- `BPXmlDocParameterNotDescribed` — a `/// <param>` for every parameter.
- `BPXmlDocNoReturns` — a `/// <returns>` on every non-void method.
- `BPDuplicateMethod` — no duplicates on the inheritance chain.
<!-- /canon -->
