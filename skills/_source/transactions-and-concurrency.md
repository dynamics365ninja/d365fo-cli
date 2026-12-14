---
id: transactions-and-concurrency
description: Scope transactions and survive concurrency in D365FO — ttsbegin/ttscommit rules, optimistic concurrency and UpdateConflict retry, UnitOfWork, and the error-handling patterns that go with them. Invoke when the user asks about transactions, tts levels, locking, update conflicts, retry, or where to put try/catch.
covers: tts scoping, OCC retry, `UnitOfWork`, error handling, throw/rethrow, retry, time-outs
applyTo:
  - "**/*.xpp"
  - "**/AxClass/**"
  - "**/AxTable/**"
appliesWhen: User intent mentions ttsbegin, ttscommit, ttsabort, transaction, commit, rollback, locking, forUpdate, pessimisticlock, optimisticlock, OCC, RecVersion, UpdateConflict, deadlock, retry, UnitOfWork, try/catch placement, throw, rethrow, Infolog messages lost, CLR exceptions, Exception::Timeout, or query time-outs.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema is proprietary. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Transactions, concurrency and errors

## 1. Transaction scoping

- `ttsbegin` and `ttscommit` are **reference-counted**: nesting is legal, and only
  the outermost `ttscommit` writes.
- **Always pair them.** An unbalanced pair is a runtime crash, not a warning.
- **Inside an open transaction, exactly two exceptions can reach an inner
  `catch`** — `Exception::UpdateConflict` and `Exception::DuplicateKeyException` —
  and **only when named explicitly**; a bare catch-all inside tts does not catch
  even those two. Every other exception aborts the transaction and unwinds to the
  first `catch` **outside** the tts block, so a general handler inside the block
  is dead code (validator rule `TTS002`).
- `Exception::UpdateConflictNotRecovered` and `Exception::Timeout` cannot be
  caught inside a transaction at all.
- `throw` inside an open transaction implicitly aborts it before unwinding;
  `finally` blocks still run on every path.
- `ttsabort` is for unrecoverable situations, never for normal control flow.
- `forUpdate` on the `select` before any `.update()` / `.delete()`.
- Set-based operators run in an implicit transaction when not explicitly scoped.
- Keep the block short: its length is the width of the conflict window.

```xpp
// ✅ handler outside the transaction
try
{
    ttsbegin;
    select forUpdate optimisticlock custTable
        where custTable.AccountNum == _accountNum;
    custTable.CreditMax += 1000;
    custTable.update();
    ttscommit;
}
catch (Exception::UpdateConflict)
{
    // recoverable — see the retry pattern below
}
```

```xpp
// ❌ dead code: Exception::Error never reaches a catch inside an open
// transaction — the exception aborts the tts block and unwinds to the first
// catch OUTSIDE it. Only Exception::UpdateConflict and
// Exception::DuplicateKeyException, named explicitly, reach an inner catch.
ttsbegin;
try
{
    custTable.update();
}
catch (Exception::Error)
{
    // never runs
}
ttscommit;
```

## 2. Optimistic concurrency (OCC)

- OCC is on by default (`OccEnabled = Yes` on the table). A `select` takes no
  update lock; the lock is taken at update time.
- The kernel bumps a hidden `RecVersion` column on every update. If it changed
  between your read and your write, you get `Exception::UpdateConflict`.
- The modern pattern is `select forUpdate optimisticlock` plus a retry: catch the
  conflict, `reread()`, re-apply, retry. When the retries run out the kernel
  throws `Exception::UpdateConflictNotRecovered`.
- `pessimisticlock` takes the lock at select time and blocks other writers. Use it
  only for genuine hotspots where retry churn costs more than blocking.
- **Never disable `OccEnabled` to "avoid" conflicts.** It serialises writers and
  costs throughput; fix the retry instead.

```xpp
#OCCRetryCount

try
{
    ttsbegin;
    select forUpdate optimisticlock custTable
        where custTable.AccountNum == _accountNum;

    custTable.CreditMax += 1000;
    custTable.update();
    ttscommit;
}
catch (Exception::UpdateConflict)
{
    if (appl.ttsLevel() == 0)
    {
        if (xSession::currentRetryCount() >= #RetryNum)
        {
            throw Exception::UpdateConflictNotRecovered;
        }
        retry;   // the kernel re-reads and re-runs the tts block
    }
    throw Exception::UpdateConflict;
}
```

## 3. UnitOfWork — coordinated multi-table writes

`UnitOfWork` batches related inserts, updates and deletes into one transaction and
**orders them by their relations**, so the parent is inserted before the child.
Prefer it over hand-ordered inserts across related tables.

```xpp
UnitOfWork uow = new UnitOfWork();
FmVehicle     vehicle = new FmVehicle();
FmVehicleLine line    = new FmVehicleLine();

// Registered in any order; UnitOfWork commits them in dependency order.
uow.insertOnSaveChanges(vehicle);
uow.insertOnSaveChanges(line);
uow.saveChanges();
```

## 4. Errors

| Call | Behaviour |
|---|---|
| `info` / `warning` / `error` | post to the infolog |
| `checkFailed` | posts an error **and returns `false`** — the `validateWrite` / `validateField` idiom |
| `throw Exception::Error` | aborts the current transaction |

- Every message is a **label token**. A literal fails `BPErrorLabelIsText`.
- Accumulate validation results so the user sees every problem at once:
  `ret = ret && this.checkX();`
- `throw Exception::Error;` on its own writes nothing to the infolog, so the user
  sees the operation fail with no reason. Write the message and throw in one
  step: `throw error("@Model:LabelId")` (`d365fo validate xpp` warns **EXC001**).
- Catch **specific** exceptions. A bare `catch` hides `UpdateConflict` and
  `CLRError`, both of which need different handling. An empty catch block
  swallows the exception and the caller carries on as if the work was done
  (**EXC002**): handle it, rethrow, or say in a comment why ignoring it is right.
- The `Exception` enum's members are: `Error`, `Warning`, `Info`, `Deadlock`,
  `DuplicateKeyException`, `UpdateConflict` (each of the last two also has a
  `…NotRecovered` variant), `CLRError`, `Numeric`, `Internal`, `Break`,
  `Timeout`, `Sequence`. The duplicate-key literal is
  **`Exception::DuplicateKeyException`** — there is no
  `Exception::DuplicateKeyConflict`.
- `retry` is valid only inside a `catch`, jumps back to the **start** of the
  `try`, and **discards infolog messages** logged since try entry — always guard
  it with a counter (`TTS003`).
- `Exception::CLRError` is the only way to catch a .NET failure; pull the detail
  from `CLRInterop::getLastException()`. `Exception::Error` will not catch it.
- **Never swallow an exception silently.** If you opted into batch retry
  (`BatchRetryable`), let the transient exception propagate — catching it defeats
  the retry.

```xpp
public boolean validateWrite()
{
    boolean ret = super();

    if (!this.VehicleId)
    {
        ret = checkFailed("@Fleet:VehicleIdRequired") && ret;
    }

    if (this.Mileage < 0)
    {
        ret = checkFailed("@Fleet:MileageNegative") && ret;
    }

    return ret;
}
```

## 5. Throwing, rethrowing, retry and time-outs

> **Source:** [learn:xpp-exceptions](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-exceptions). The points marked *runtime-confirmed* were also checked by running code in a UDE.

**Throwing**

- `throw error("@Label")` writes the message to the Infolog **and** throws
  `Exception::Error` (`error()` only returns the enum value, `throw` does the
  throwing). A bare `throw Exception::Error;` writes **nothing** to the Infolog:
  the user sees a failure with no reason. The same goes for `warning()` / `info()`.
- An exception no `catch` handles goes to the system exception handler, which
  also writes nothing to the Infolog. The outermost frame (a job, a `main`, a
  service operation) needs a `try` whose last `catch` is unqualified.
- `throw new System.InvalidOperationException("...")` throws a .NET exception
  from X++.

**Rethrowing**

- A bare `throw;` inside a `catch` rethrows the **original** exception with its
  message and call stack, like C# `throw;`. Use it after local handling (logging,
  cleanup) when the caller must still see the failure.

```xpp
try
{
    this.post();
}
catch
{
    this.writeFailureLog();
    throw;                      // the caller still gets the original exception
}
```

**CLR exceptions**

- `catch (Exception::CLRError)` catches a .NET exception, and
  `CLRInterop::getLastException()` returns the `System.Exception`. To catch one
  .NET type, declare the variable first and name it in the `catch`:
  `System.ArgumentException ex; ... catch (ex) { error(ex.Message); }`.
- A `CLRError` (like `UpdateConflictNotRecovered` and other kernel exceptions)
  is **not shown in the Infolog** on its own. Write it with `error(...)` in the
  `catch`, or the reason is lost.
- For an intentionally empty `catch`, call `exceptionTextFallThrough()` in it
  to state the intent. The reference says an empty `catch` draws a compiler
  warning. xppc does not warn, so nothing flags a swallowed exception for you.

**`retry`**

- `retry` jumps back to the first line of the `try`. It is valid only in a
  `catch`.
- **Every `retry` needs a counter guard**: a counter declared outside the
  `try`, or `xSession::currentRetryCount()` inside a transaction retry. An
  unguarded `retry` loops forever.
- **`retry` erases every Infolog message written since the `try` began**
  (*runtime-confirmed*). Messages from earlier attempts disappear, so only the
  last attempt's messages remain. Log what must survive somewhere else before
  retrying.

**Inside `ttsbegin` / `ttscommit`**

- A general `catch` (or `catch (Exception::Error)`) inside an open transaction
  **never runs** (*runtime-confirmed*): the transaction is aborted and the
  exception goes to the first `catch` outside the transaction block. Only
  `catch (Exception::UpdateConflict)` and
  `catch (Exception::DuplicateKeyException)`, named explicitly, are reached
  inside the block. A `finally` inside the block **still runs**
  (*runtime-confirmed*).
- `Exception::UpdateConflictNotRecovered`,
  `Exception::DuplicateKeyExceptionNotRecovered`, `Exception::Timeout` and a SQL
  connection error cannot be caught inside a transaction at all.

**Time-outs**

- A SQL statement times out after **30 minutes** in an interactive session and
  after **3 hours** in batch, services and OData. The query's `queryTimeout`
  overrides it.
- The result is `Exception::Timeout`. It can be caught **outside** a transaction
  and retried with `retry`, with the same counter guard as any retry. Fix the
  query (index, set-based statement) before reaching for a retry.

```xpp
int attempts;

try
{
    this.runLongQuery();
}
catch (Exception::Timeout)
{
    attempts++;
    if (attempts < 3 && appl.ttsLevel() == 0)
    {
        retry;
    }
    throw error("@MyModel:QueryTimedOut");
}
```

## 6. Deprecated APIs still seen in this area

| Legacy | Replacement |
|---|---|
| `today()` | `DateTimeUtil::getToday(DateTimeUtil::getUserPreferredTimeZone())` — `BPUpgradeCodeToday` |
| `RunBase` | SysOperation (`d365fo knowledge get sysoperation-batch-patterns`) |
| AIF services | data entities + OData |

**NOT deprecated** — APIs models most often hallucinate as obsolete:

- `curExt()` — current, and the standard way to read the active company id.
- Form/table `display` and `edit` methods — fully supported. Computed columns
  replace them **on data entities and views only**, where a method body cannot
  run in SQL.
- `infolog.add()` — a real, current API; `info()`/`warning()`/`error()` are the
  ordinary spellings, not replacements for a removed one.
- `fieldNum()` — current; it is `fieldName2Id`-style *string* lookups that are
  the smell, not the intrinsic.

A method carrying `[SysObsolete]` names its replacement in the attribute message —
read it, and **never call the obsolete method**. `d365fo get class <Name> --output json`
shows the attribute before you commit to a call.

## Hard rules

- A general `try`/`catch` goes outside the tts block. Inside one, only
  `Exception::UpdateConflict` and `Exception::DuplicateKeyException` — named
  explicitly — are catchable; everything else unwinds past it.
- `forUpdate` before any write; `optimisticlock` plus retry as the default.
- Never call a function inside a `where` clause — assign to a local first (`SEL005`).
- Never nest `while select` (`SEL004`); use `join` / `exists join`.
- One transaction per logical unit of work — not one per row, and not one per
  batch of 100 000 rows.
