---
id: xpp-database-queries
description: Authoritative rules for X++ select / while-select queries in D365 Finance & Operations. Invoke whenever the user asks to write a "select", "while select", "query", joins, aggregates, cross-company, set-based ops, or any data-access X++.
covers: `select` grammar, `crossCompany`, `in`, joins, aggregates
applyTo:
  - "**/*.xpp"
  - "**/AxClass/**"
  - "**/AxTable/**"
  - "**/AxQuery/**"
appliesWhen: User intent involves X++ data access — select / while select / joins / aggregates / cross-company / validTimeState / set-based operations.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# X++ database queries — `select` / `while select`

> **Source of truth:** [learn:xpp-select-statement](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-select-statement), with [while select](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-while-select), [select expressions](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-select-expression), [insert](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-insert), [delete](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-delete), [data performance](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-data-perf) and the [data overview](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data/xpp-data-home-page). Compile facts verified with xppc 7.0.8358.21 (platform 10.0.2919.42), 2026-12-12.
> **Pre-flight:** confirm the target table / field with `d365fo get table <Name> --output json` before writing the query.

## Statement order (grammar-enforced)

```
select [FindOption…] [FieldList from] tableBuffer [index…]
       [order by | group by] [where …] [join … [where …]]
```

`FindOption` keywords (`crossCompany`, `firstOnly`, `forUpdate`, `forceNestedLoop`, `forceSelectOrder`, `forcePlaceholders`, `pessimisticLock`, `optimisticLock`, `repeatableRead`, `validTimeState`, `noFetch`, `reverse`, `firstFast`) sit **between `select` and the buffer / field list** — never on a joined buffer (sole exception: `forUpdate` may target a specific buffer in a join).

The order is fixed **within each select or join clause**: `order by` / `group by` come **before** that clause's `where`. Written after it, xppc answers `'join' expected` (validator rule `SEL008`). Each `join` clause may carry its own `order by` and its own `where`, and the main table's `where` may come before the first `join`:

```xpp
select custTable
    order by AccountNum
    where custTable.CustGroup == custGroup
    join custInvoiceJour
        order by InvoiceDate
        where custInvoiceJour.OrderAccount == custTable.AccountNum;
```

## `crossCompany` belongs on the OUTER buffer

```xpp
// ✅ CORRECT
select crossCompany custTable
    join custInvoiceJour
    where custInvoiceJour.OrderAccount == custTable.AccountNum;

// ❌ WRONG — cross-company on the joined buffer
select custTable
    join crossCompany custInvoiceJour
    where …;
```

Optional company filter: `select crossCompany : myContainer custTable …` — the **colon is required**, and the operand may be a container variable, an inline literal (`['dat', 'dmo']`) or an expression. Empty container = scan all authorised companies.

## `in` operator — ENUM fields with a container VARIABLE

Grammar: `where EnumField in containerVariable`. Two limits xppc enforces (both
verified against the compiler):

- The **left side must be an enum field**. A `str`/`int64`/`real`/`date` field
  (`RecId` included) answers `Types 'str(CustAccount)' and 'container' are not
  compatible with operator 'in'` — for those, write an OR chain of `==`, or join
  / `exists join` a table (temp table) that holds the values.
- The right side must be a **container variable**, never an inline literal:
  `where t.Status in [MyStatus::A, MyStatus::B]` answers `Container literals in
  'in' expression are not supported. Declare container variable instead.`
  (validator rule `SEL009`).

```xpp
container postingTypes = [LedgerPostingType::PurchStdProfit, LedgerPostingType::PurchStdLoss];
select sum(CostAmountAdjustment) from inventSettlement
    where inventSettlement.OperationsPosting in postingTypes;
```

## Other Learn-confirmed rules

- **Field list before table** when you don't need the full row — `select FieldA, FieldB from myTable where …`. Never `select * from`.
- **`firstOnly`** when at most one row is expected. Never follow it with `next`: xppc accepts `next` after `select firstOnly`, but the result is wrong. `d365fo validate xpp` warns **SEL012** (`firstOnly10/100/1000` keep a cursor and are fine).
- **`while select` evaluates its `where` once.** A condition on a local variable is bound when the loop starts: changing the variable inside the loop does not stop it (runtime-verified: `while select tmp where n < 1` ran all 3 rows although `n` became 1 after the first). Use `break`, or test the variable in the body. A `where` that tests only local variables is reported as **SEL016**.
- **`forUpdate`** required before any `.update()` / `.delete()`; pair with `ttsbegin` / `ttscommit`. Without it the call compiles and throws at run time ("the record was not selected for update"); `d365fo validate xpp` warns **SEL011** when a buffer is selected in the same method without `forUpdate`, `pessimisticLock` or `optimisticLock` and then updated or deleted. Select and update in the **same** `ttsbegin` / `ttscommit` block: a buffer selected in one block and updated in a later one is a stale write (**SEL017**). Runtime-verified on 10.0.2919.42: with `forUpdate` or `optimisticLock` the later update is accepted, and throws `UpdateConflict` when the record changed in between; with `pessimisticLock` it is always rejected. The Learn page says the ttsLevel check rejects every case.
- **`exists join` / `notExists join`** instead of nested `while select` for filter-only joins.
- **Outer join** — only LEFT outer; no RIGHT outer, no `left` keyword. Default values fill non-matching rows (never null); distinguish "no match" vs "real zero" by checking the joined buffer's `RecId`. The outer-joined clause's `where` acts like a SQL `ON` condition: it filters the joined rows, never the parent rows, which are all kept.
- **Join criteria use `where`, not `on`.** X++ has no `on` keyword.
- **`index hint`** requires `myTable.allowIndexHint(true)` *before* the select; otherwise silently ignored. Only when measured.
- **Aggregates** (`sum`, `avg`, `count`, `minof`, `maxof`):
  - `sum` / `avg` / `count` work only on integer/real fields.
  - When `sum` / `avg` would return null (no rows), X++ returns NO row: the buffer is empty (`RecId` 0, `if (buffer)` false) — guard with `if (buffer)` after. A `while select count(RecId)` over no rows does not enter its loop either (runtime-verified).
  - `sum` on a `str` field is a compile error (`The aggregate function 'Sum(AccountNum)' returns a numeric result...`).
  - Non-aggregated fields in the select list must be in `group by`.
- **`forceLiterals`** reveals the where-clause values to the optimiser — avoid it, and never use it with values that come from user input (SQL injection). It is not *forbidden*: xppc accepts it and standard code uses it where the plan measurably needs the literal. The force* options are exactly `forceLiterals`, `forcePlaceholders`, `forceNestedLoop`, `forceSelectOrder` — "forceLaterals" is not a keyword. Placeholders are the default for joins too (runtime-verified with `getSQLStatement()`), so `forcePlaceholders` is rarely needed.
- **`validTimeState(dateFrom, dateTo)`** for date-effective tables (`ValidTimeStateFieldType ≠ None`). Don't query without it unless you specifically want all historical rows.
- **Set-based ops** (`RecordInsertList`, `insert_recordset`, `update_recordset`, `delete_from`) over row-by-row loops for performance. They fall back to row-by-row only when an overridden table method, DB log, or alerts subscription forces it. An `update_recordset` or `delete_from` with no `where` touches every row; `d365fo validate xpp` warns **SET001** (say so in a comment when it is meant, for a temp or staging table).
  - `delete_from` accepts only `exists join` / `notExists join`; a plain join answers `Only exists or notexists joins are allowed in this context.` `d365fo validate xpp` reports **SEL013**.
  - `insert_recordset` maps target fields to source fields **by position**, and its source `select` takes no literals (`Invalid token`) — put constants in local variables and select those. The validator reports a literal there as **SEL014**.
  - A duplicate key raised by a set-based insert cannot be caught as `Exception::DuplicateKeyException` and retried the way a row insert can.
- **Select expressions** — `(select firstOnly CustTable where CustTable.AccountNum == id).Name`: name the **table**, not a buffer variable (`Table 'ct' is not found`, validator rule `SEL010`); no joins (`Data lookup statements cannot contain joins.`); qualify every field in its `where` with the table name (`The qualifier 'AccountNum' is not valid in this context`). The validator reports a join or an unqualified field there as **SEL015**.
- **SQL injection mitigation** — `executeQueryWithParameters` / `executeUpdateWithParameters` for direct SQL; never concatenate values into the statement text. `d365fo validate xpp` warns **SEL018** when the text passed to `executeQuery` / `executeUpdate` is built with `+` or `strFmt` from anything but literals.
- **Timeouts** — a SQL statement times out after 30 min interactive, 3 h in batch, services and OData. Override via `queryTimeout`. `Exception::Timeout` can be caught (outside a transaction) and retried.

## SysDa Framework — fluent query API

SysDa is the modern X++ query API — fluent and object-oriented. Use it when query shape depends on runtime conditions or when building reusable framework logic.

**Core classes:**
- `SysDaQueryObject` — root query builder; set table buffer via constructor.
- `SysDaSearchObject` — wraps a `SysDaQueryObject` for iteration; pass this (not the raw query object) to `SysDaSearchStatement`/`SysDaFindStatement`.
- `SysDaSearchStatement` — execute + iterate; `SysDaFindStatement` — `firstOnly` equivalent.
- `SysDaUpdateStatement` / `SysDaInsertStatement` / `SysDaDeleteStatement` — set-based ops.

```xpp
CustTable custTable;
var qe = new SysDaQueryObject(custTable);
qe.whereClause(new SysDaEqualsExpression(
    new SysDaFieldExpression(custTable, fieldStr(CustTable, AccountNum)),
    new SysDaValueExpression('US-001')));
var so = new SysDaSearchObject(qe);       // wraps the query object for iteration
var search = new SysDaSearchStatement();
while (search.nextRecord(so))
{
    info(custTable.AccountNum);
}
```

**Joins:** `qe.joinClause(SysDaJoinKind::InnerJoin, joinQe)` — supports `InnerJoin`, `OuterJoin`, `ExistsJoin`, `NotExistsJoin`. ⚠️ This `SysDaJoinKind` spelling (**with** "t") is specific to the `SysDa` builder framework — the native AOT `AxQuerySimpleEmbeddedDataSource.JoinMode` property (and the `d365fo generate query --join` flag) uses the differently-spelled `NoExistsJoin` (**no** "t"). Confirmed against both enums as shipped on the platform; mixing them up produces an invalid enum literal.

**SysDa vs `select` — decision:**

| Situation | Preferred |
|---|---|
| Static, compile-time query | `select` / `while select` — cleaner, compile-time field validation |
| Query shape depends on runtime conditions | SysDa |
| Building reusable framework / query logic | SysDa |
| Dynamically selecting fields or aggregates | SysDa |

## Query Object Model — `Query` / `QueryRun`

Use `Query` / `QueryRun` when forms/reports bind to a shared query or the user can modify filters dynamically (e.g. `SysQueryForm`).

```xpp
Query query = new Query();
QueryBuildDataSource qbds = query.addDataSource(tableNum(CustTable));
qbds.addRange(fieldNum(CustTable, CustGroup)).value(queryValue('10'));
qbds.addSortField(fieldNum(CustTable, AccountNum));
QueryRun qr = new QueryRun(query);
while (qr.next())
{
    CustTable ct = qr.get(tableNum(CustTable));
    info(ct.AccountNum);
}
```

**Key APIs:**
- `SysQuery::findOrCreateRange(qbds, fieldNum)` — idempotent range addition.
- `QueryBuildDataSource::addDataSource()` — nested join (child data source).
- `qbds.joinMode(JoinMode::ExistsJoin)` — set join type at runtime.
- `query.allowCrossCompany(true)` + `query.addCompanyRange('dat')` — cross-company at Query level.

## Hard "never" list

- **Never** call functions in `where` (e.g. `where strFmt(...) == 'X'`) — assign to a local first; the optimizer can't index function expressions.
- **Never** use `today()` (BP `BPUpgradeCodeToday`) — use `DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone())`.
- **Never** nest `while select` loops (BP `BPCheckNestedLoopinCode`) — joins, `exists join`, or pre-load to `Map` / temp table.
- **Never** keep a row from a `while select` by assigning the loop buffer (`best = custTable;`). A table buffer is a reference: `best` and `custTable` are then one buffer, the next fetch overwrites it, so after the loop `best` does not hold the row you kept. Copy the record: `best.data(custTable);` or `buf2Buf(custTable, best);` (Learn recommends `buf2Buf` where table inheritance is involved). `best = custTable.data();` is a copy too: `data()` with no argument returns a new buffer, as shipped code uses it to keep an old version (`oldImplementation = implementation.data();`). `d365fo validate xpp` warns **SEL019**. An alias with a `break` or `return` right after it is safe, because no fetch follows.

  ```xpp
  // Wrong: best is the loop buffer
  while select custTable where custTable.CustGroup == _group
  {
      if (custTable.CreditMax > best.CreditMax) { best = custTable; }
  }
  // Right: best is a copy
  while select custTable where custTable.CustGroup == _group
  {
      if (custTable.CreditMax > best.CreditMax) { best.data(custTable); }
  }
  ```
- **Never** call `doInsert` / `doUpdate` / `doDelete` for normal business logic — they skip the table's `insert` / `update` / `delete` override, every Chain of Command wrapper on it, and the `onInserting` / `onInserted`-style data events. Reserved for data-fix / migration scripts only.

## Pre-flight commands

```sh
d365fo get table <Table> --output json                 # field list, indexes, relations
d365fo find relations <Table> --output json            # FK relations to model joins
d365fo find usages <field|method> --output json        # caller risk before refactor
```


## Rule canon — `select` grammar

<!-- canon:queries -->
**Order:** `select [FindOption…] [FieldList from] tableBuffer [index…] [order/group by] [where …] [join … [where …]]`.
`FindOption` keywords sit between `select` and the buffer (sole exception:
`forUpdate` may target a specific buffer in a join). Within EACH select or join
clause, `order by`/`group by` come BEFORE that clause's `where` (else xppc:
`'join' expected`). Each join clause may carry its own `where`; the main
table's `where` may precede the join.

**`crossCompany` belongs on the OUTER buffer** — query-level, not per-table.
Optional company filter: `select crossCompany : myContainer custTable …` —
the colon is required; the operand is any container expression (variable,
literal `['dat', 'dmo']`, or expression).

**`in`** works only on an ENUM field, with a container VARIABLE on the right:
`container s = [MyStatus::A, MyStatus::B]; … where t.Status in s`. An inline
literal or a non-enum field (`str`, `int64`, `RecId`, …) is a compile error;
for those use an OR chain of `==` or an (exists) join.

**Other rules:**
- Field list before table; never `select * from`.
- `firstOnly` when ≤1 row; `next` after it compiles but is wrong.
- `while select` evaluates its `where` once: changing a local variable it
  tests does not stop the loop.
- `forUpdate` before any `.update()`/`.delete()`; pair with `ttsbegin`/`ttscommit`.
- `exists join` / `notExists join` over nested `while select`.
- Outer join is LEFT only; no `on` keyword (use `where`). The outer-joined
  clause's `where` acts as an ON condition: parent rows are kept, unmatched
  joined fields hold default values (never null).
- `index hint` requires `myTable.allowIndexHint(true)` first.
- Aggregates: int/real fields only; `sum`/`avg` over no rows returns no row
  (check the buffer).
- `forceLiterals` never with user-derived values (SQL injection); prefer
  `forcePlaceholders` unless the plan measurably needs the literal.
- `validTimeState(dateFrom, dateTo)` for date-effective tables.
- Set-based ops over loops (`RecordInsertList`, `insert_recordset`,
  `update_recordset`, `delete_from`). `delete_from` joins only with
  `exists`/`notExists join`. `insert_recordset` maps fields by position and
  takes no literals in its source select (use local variables).
- Select expression `(select … Table where Table.Field …).Field`: table name,
  not a buffer; no join; table-qualified fields in its `where`.
- `doInsert`/`doUpdate`/`doDelete` skip the method override, CoC and the
  data events — data fixes only.
- Dynamic queries: `executeQueryWithParameters` — never string concat.
- Timeouts: 30 min interactive, 3 h batch/services/OData. Override
  `queryTimeout`. `Exception::Timeout` can be caught and retried.
<!-- /canon -->
