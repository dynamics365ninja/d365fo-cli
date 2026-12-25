---
id: system-objects
description: The kernel (system) types X++ has that no AOT file declares — xRecord, Common, xSession, xApplication, Args, ClassFactory, the collection and reflection classes — why the metadata index cannot see them, and what that means for validation. Invoke when a type resolves at compile time but not in the index, when `validate references` warns about a declared type, or when reasoning about what every table buffer or object inherits.
covers: kernel types, xRecord/Common members, system fields, kernel names in intrinsics (tableNum/fieldNum on UserInfo), why the index cannot carry them, casting table buffers (`is`/`as`)
applyTo:
  - "**/*.xpp"
appliesWhen: User intent involves a type with no AOT file (xRecord, Common, xSession, Args, Map, List, DictTable, Query…), an unknown-declared-type warning, the methods and fields every table buffer already has, or casting a Common buffer to a table type.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema is proprietary. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# System (kernel) objects

## The thing to understand first

X++ has two populations of types, and only one of them is in the AOT.

**Application types** — every `AxClass`, `AxTable`, `AxEnum`, `AxEdt` — live as
XML under `PackagesLocalDirectory`. The metadata index reads those files, so
`d365fo get class CustTable`, `search`, and the anti-hallucination gate in
`validate references` all work by looking them up.

**Kernel types** live in the AOS binaries. There is no file for them anywhere
in `PackagesLocalDirectory`, so the index cannot carry them, and an
index-only existence check is in no position to judge them. Checked against a
real installation: `xRecord`, `Common`, `xSession`, `xApplication`, `xGlobal`,
`Args` and `ClassFactory` have **no AOT file at all**, while `xUserInfo` — which
looks like it belongs to the same family — is an ordinary `AxClass`. The
spelling does not tell you which is which.

This is why `d365fo validate references` treats an unknown DECLARED type as a
**warning** rather than an error: the list of kernel names is known-incomplete
by construction, and failing a write because a name is absent from the index
would refuse correct code.

## The families

- **Record and object roots** — `Object`, `xRecord`, `Common`, `xSession`,
  `xInfo`, `xGlobal`, `xApplication`, `xVersion`, `Args`, `ClassFactory`
- **Forms at run time** — `FormRun`, `FormDataSource`, `FormControl` and every
  `Form*Control` subtype
- **Query object model** — `Query`, `QueryRun`, `QueryBuildDataSource`,
  `QueryBuildRange`, `QueryBuildLink`, `QueryFilter`
- **Collections** — `Map`, `Set`, `List`, `Array`, `Struct`, their enumerators,
  `RecordInsertList`, `RecordSortedList`
- **Reflection** — `DictTable`, `DictField`, `DictClass`, `DictEnum`,
  `DictType`, `DictIndex`, `TreeNode`
- **IO and interop** — `TextBuffer`, `Binary`, the `Xml*` family, `TextIo`,
  `CommaIo`, `Connection`, `Statement`, `ResultSet`, `CLRInterop`
- **Kernel enums** — `NoYes`, `Exception`, `JoinMode`, `MenuItemType`,
  `AccessType`, `TableGroup`, `UtilElementType`, `SortOrder` and others. These
  are the ones most often mistaken for hallucinations: `d365fo search any NoYes`
  offers `NoYesBlank`, `NoYesCombo` and `DefaultNoYes`, which are different
  types with real AOT files.

## What every table buffer already has

`xRecord`/`Common` give every buffer methods the table itself never declares —
which is exactly why the index has no row for them:

`insert`, `doInsert`, `update`, `doUpdate`, `delete`, `doDelete`, `write`,
`validateWrite`, `validateDelete`, `validateField`, `initValue`,
`modifiedField`, `clear`, `selectForUpdate`, `reread`, `orig`, `data`,
`setTmp`, `isTmp`, `skipDataMethods`, `skipEvents`, `skipDeleteActions`,
`recordLevelSecurity`, `canSubmitToWorkflow`, `renamePrimaryKey`.

`d365fo prepare test CustTable.validateWrite` lists these with their real
signatures for exactly this reason: the method has no AOT row, so an
index-only answer would say it does not exist.

**System fields**, likewise present on every table and declared by none:
`RecId`, `TableId`, `DataAreaId`, `RecVersion`, `Partition`,
`createdDateTime`, `createdBy`, `modifiedDateTime`, `modifiedBy`,
`createdTransactionId`, `modifiedTransactionId`.

## Casting table buffers: test with `is` before `as`

Every table inherits from `Common` unless it inherits from another table, and
`Common` sits on `xRecord` in a way the `is` / `as` operators do not treat as
ordinary class inheritance. The reference is wrong about what an invalid `as`
between table types returns:

- [learn:xpp-operators](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-operators#expression-operators):
  an invalid downcast among tables with `as` leaves the target referring to an
  **unusable non-null** buffer, and any use of it stops the program with an error.
- A probe in a UDE (`as` between two unrelated table types, empty buffer) got
  **null**. A [published comparison with the compiler](https://www.linkedin.com/pulse/x-advanced-coding-beyond-documentation-denis-trunin-pok5c/)
  found the same, and that using the buffer does not stop the program: its
  fields read as empty.

A null check after `as` still does not prove that the cast failed, because a
table buffer is also null when its `RecId` is 0, for example a record that is
not inserted yet. Test the type with `is` first and cast only when it is true:

```xpp
public static void touch(Common _record)
{
    if (_record is CustTable)
    {
        CustTable custTable = _record as CustTable;
        // safe to use custTable here
    }
}
```

For a buffer typed `Common`, `_record.TableId == tableNum(CustTable)` is the
other reliable test.

## What every object has

`Object` gives every class instance `new`, `finalize`, `toString`, `handle`,
`notify`, `wait`, `usageCount`, `owner`, `equal`. A class that "overrides
`toString()`" is overriding a kernel method, not one its own hierarchy
declares.

## Intrinsics on kernel names

`tableNum(UserInfo)`, `fieldNum(UserInfo, id)`, `extendedTypeNum(UserId)` and
`methodStr(FormStringControl, lookup)` are valid X++ even though no AOT file
declares the target. `d365fo validate references` resolves an intrinsic target
from a local declaration first, then the index — **an index hit always wins**, so
an application object keeps strict checking. Only on a miss does it fall back to
what it knows about the kernel:

- kernel classes (`methodStr(FormStringControl, lookup)`) and kernel EDTs
  (`extendedTypeNum(UserId)`);
- kernel tables (`UserInfo`) with their complete field list, for `tableNum`,
  `tableStr`, `fieldNum` and `fieldStr`. Because the list is complete,
  `fieldNum(UserInfo, idd)` is an `unknown-field` **error**.

The kind must still fit the intrinsic: `extendedTypeNum(UserInfo)` and
`tableNum(UserId)` are errors, and so is a misspelled kernel name such as
`tableNum(UserInfoo)`.

## Checks

- A type that compiles but `d365fo search any <Name>` cannot find is very
  likely kernel. Confirm before concluding the code is wrong — that conclusion,
  drawn from an index miss, is the failure this topic exists to prevent.
- `d365fo validate references` reports unknown declared types as warnings.
  Treat a warning on a name from the families above as expected, and a warning
  on an application-looking name as worth chasing.
