---
id: xpp-statement-and-type-rules
description: X++ statement-level and type-system rules — switch / break, ternary, no-DB-null sentinels, casting (`as` / `is`), `using` blocks, embedded function declarations. Invoke when writing any non-trivial X++ control flow or type conversion.
covers: `switch`, ternary, null handling, `using`, casting, `is`/`as`
applyTo:
  - "**/*.xpp"
  - "**/AxClass/**"
  - "**/AxTable/**"
appliesWhen: User intent involves X++ control flow, switch statements, casting, null/empty checks on date/utcDateTime, or IDisposable resource handling.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# X++ statement & type rules

> **Sources of truth:** [learn:xpp-conditional](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-conditional) and [learn:xpp-variables-data-types](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-variables-data-types), with [operators](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-operators), [operator precedence](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-operator-precedence), [primitive types](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data-primitive), [composite types](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-data-composite) and [exceptions](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-exceptions). Compile facts verified with xppc 7.0.8358.21 (platform 10.0.2919.42), 2026-12-12. Where the reference and the compiler or run time disagree, this topic follows the compiler / run time and says so.

## Operators & precedence

- **TRAP: `&&` and `||` have EQUAL precedence** and evaluate left-to-right —
  `a || b && c` means `(a || b) && c`, NOT `a || (b && c)` as in C#. Always
  parenthesize mixed `&&`/`||` chains. Runtime-verified: `true || true && false`
  evaluates to `false` ([operator precedence](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-operator-precedence)). `d365fo validate xpp` warns **OP001**
  on an unparenthesised `||` followed by `&&` (the order that reads differently
  from C#; `a && b || c` groups the same in both and is not reported).
- Precedence (high→low): unary (`-` `~` `!`) → `*` `/` `div` `mod` `<<` `>>`
  `&` `^` → `+` `-` `|` → relational (`<` `<=` `==` `!=` `>` `>=` `like` `as`
  `is`) → `&&` and `||` (equal) → `?:`.
- `div` = integer division, `mod` = remainder — **keywords**, not `/` and `%`
  (`%` and `%=` answer `Invalid token '%'`):
  `7 div 2 == 3`, `7 mod 2 == 1`. Plain `/` always divides as real, even
  between ints.
- `++` and `--` are **statements** with no prefix/postfix value distinction —
  `int y = i++;`, `x = y++;` and `f(y++)` are syntax errors; increment on its
  own line.
  `a % b` and `x %= y` do not compile either (*"Invalid token '%'"*): use `mod`.
  `d365fo validate xpp` reports both as **OP002**.
- A statement cannot call a method on a **field or property**: `order.Items.Add(item);` and
  `this.list.addEnd(1);` fail with *"Invalid token '('"*. Use a local variable:
  `var items = order.Items; items.Add(item);`. In an expression the same call
  compiles (`if (order.Items.Contains(item))`), and so does a call on a call (`this.list().addEnd(1);`).
  `d365fo validate xpp` reports it as **STM001**.
- Assignment operators: `=` `+=` `-=` `*=` `/=` (xppc-verified — `*=` and `/=`
  do compile, contrary to the language reference). There is no `%=`, no `<<=`
  and no `??=`.
- `like` matches SQL-style wildcards (`*` any run, `?` one character) — in
  `where` clauses (translated to SQL) and on `str` values in code.
- String concatenation is `+`; there is **no** string interpolation — use
  `strFmt("%1 / %2", a, b)`.
- Implicit conversions: int→real, int→int64, int↔enum, int↔boolean compile
  cleanly. **real→int and int64→int compile with a WARNING** ("The type
  conversion from 'real' to 'int' loses range and precision.", "... loses
  range.") and truncate — not a compile error, but treat the warning as a bug
  and convert explicitly (`real2int`, `round`). int→str, str→int, date→int,
  enum→str do not convert implicitly: use `int2Str`, `str2Int`, `any2Str`, ….
- **Keywords that bite:** `async` and `await` are reserved (`'async' is an
  invalid name for a variable because it is an X++ keyword.`). `window` and
  `pause` are compile errors (validator rule `BP006`). `print 'x';` compiles
  but does nothing — write to the Infolog instead.

## `switch` / `break`

- **`break` is required** at the end of every `case`. Implicit fall-through from a non-empty `case` compiles **without a warning** — the compiler will not catch a forgotten `break`.
- **`default:` must be the LAST case item** — a `case` after `default` is a compile error (`A default part must be the last case item in the switch statement.`).
- `case` accepts non-constant expressions (variables, calls) — evaluated top to bottom.
- To match multiple values to a single branch use the **comma-list** form — never empty fall-through:

```xpp
// ✅ CORRECT
switch (year mod 4)     // mod is an operator, not a function
{
    case 1, 2, 3:
        result = "ordinary";
        break;
    default:
        result = "leap";
        break;
}
```

## Ternary

`cond ? a : b` — both branches must have compatible types. Mixing `int` and `real` compiles (the `int` widens to `real`).

## ❗ X++ has NO database null

Each primitive has a "null-equivalent" sentinel:

| Type | Null-equivalent value |
|---|---|
| `int` / `int64` | `0` |
| `real` | `0.0` |
| `str` | `""` |
| `date` | `1900-01-01` (`dateNull()`) |
| `utcDateTime` | date-part `1900-01-01` (`utcDateTimeNull()`) |
| `enum` | element with value `0` |
| `boolean` | `false` |
| `RecId` | `0` |

In SQL `where` clauses these compare as **false** (rows with sentinel values are NOT returned by `where field`). In plain expressions they are ordinary values.

```xpp
// ❌ WRONG — there is no null
if (myDate == null) { … }

// ✅ CORRECT
if (!myDate)              { … }   // boolean test on sentinel
if (myDate == dateNull()) { … }   // explicit
```

Same for `utcDateTime` — compare against `utcDateTimeNull()` or use `if (!myUtc)`.

## Casting

- X++ has **no C-style cast**: `(Query)o` is a parse error. Use **`as`** (returns `null` on type mismatch) and **`is`** (boolean test).
- A **plain downcast assignment** (`SysOperationServiceController c = baseController;`, `Query q = obj;`) compiles **without a warning** and fails only at run time when the object is the wrong type — guard it with `is`, or use `as` + a null check.
- Late binding exists for `Object` and `FormRun` only — accept the runtime cost if you use it.

```xpp
common = ledgerJournalTrans;
LedgerJournalTrans trans = common as LedgerJournalTrans;
if (trans) { trans.update(); }
```

## `using` blocks for IDisposable

Equivalent to `try` + `finally { x.Dispose(); }` but shorter and exception-safe.

```xpp
using (var reader = new StreamReader(path))
{
    line = reader.ReadLine();
}
```

## Embedded function declarations

Local functions inside a method **can read and assign** variables declared earlier in the enclosing method (xppc-verified; they are not read-only) but **cannot leak** their own variables out. Prefer them over a private helper method only when the helper truly does not belong to the class API.

## Scope and declarations

- **No shadowing:** redeclaring a name inside a nested block is a compile error (`A local variable named 'i' cannot be declared in this scope because it would give a different meaning to 'i'...`). The same name in two **sibling** blocks is fine.
- `for (int i = 0; i < n; i++)` declares `i` for the loop only — using it after the loop answers `'i' is not declared`.
- `var v;` needs an initializer (`...requires a value to be assigned`). `const` needs a compile-time constant (`const int n = strLen('abc');` fails: `...must be constant`). `int i = null;` is a compile error.

## Type facts

- `utcdatetime` takes **no arithmetic** (`utcdatetime + 1` is a compile error) — use `DateTimeUtil::addDays`, `addSeconds`, …. `date + int` adds days; `date + date` is a compile error.
- **Do not use the `u` literal suffix for a large number.** The reference says it makes an int64. Run on xppc 7.0.8358.21 it is a 32-bit unsigned literal, and the value changes with no error: `int64 i = 3000000000u;` holds `-1294967296`, while `3000000000` without the suffix holds `3000000000`. A number too large for 32 bits (`1234567890123u`) does stay an int64. Write the number without a suffix.
- **anytype** takes its type from its first assignment, but it CAN be assigned a value of another type later: runtime-verified, `anytype a = 1; a = 'x';` leaves `a == 'x'` with `typeOf` String (the reference says the type is fixed).
- **Containers hold values, not objects:** `[new Query()]` is a compile error (`Instances of type 'Query' cannot be added to a container.`) — pack the object first. `conPeek(c, 0)` (or any out-of-range index) silently returns an empty value, no exception.
- `new Map(Types::String)` is a compile error (both key and value types are required); `new Set(Types::AnyType)` compiles. .NET generics work: `System.Collections.Generic.List<real>` (runtime-verified).

## Exceptions (statement level)

Transaction-related behaviour — which `catch` runs inside `ttsbegin`/`ttscommit`, `retry` erasing the Infolog, the `UpdateConflict` retry pattern — is in `d365fo knowledge get transactions-and-concurrency`. The statement-level facts:

- `retry` outside a `catch` is a compile error.
- `catch (System.Exception ex)` is a compile error. Declare the CLR exception variable first (`System.ArgumentException ex;` … `catch (ex)`), or catch `Exception::CLRError`.
- An empty `catch {}` compiles without a warning — never swallow an exception silently.
- Raise errors with `throw error("@Label")` (posts the message and throws `Exception::Error`), not a bare `throw Exception::Error`, which leaves the user no message. `throw Exception::Info;` compiles but means nothing useful.

## Hard "never" list

- **Never** test `myDate == null` — there is no null in X++.
- **Never** rely on switch fall-through — always `break` (or use the comma-list form); the compiler does not warn.
- **Never** down-cast an `Object` without an `is` guard (or an `as` + null check).
- **Never** ignore a real→int / int64→int conversion warning — it truncates.


## Rule canon — statements and types

<!-- canon:statements -->
- `&&` and `||` have EQUAL precedence, left to right: parenthesize mixed chains.
- `mod`/`div`, never `%` (invalid token). `*=` and `/=` compile. `++`/`--` are
  statements only (`x = y++;` fails).
- `switch`: `break` required (fall-through compiles WITHOUT a warning);
  `default` must be last; multi-value `case 1, 2, 3:`.
- Ternary may mix `int` and `real`. int→real is implicit; real→int and
  int64→int compile with a WARNING and truncate — convert explicitly.
- **X++ has NO database null.** Sentinels: `int 0`, `real 0.0`, `str ""`,
  `date 1900-01-01` (`dateNull()`), `utcDateTime` date-part `1900-01-01`,
  `enum 0`. Test `if (!myDate)` or `if (myDate == dateNull())`. NEVER
  `if (myDate == null)`.
- No C-style cast: use `as` (+ `is`). A plain downcast assignment compiles
  without a warning and fails at run time. Late binding only on
  `Object` / `FormRun`.
- No shadowing in nested blocks; `for (int i = 0; …)` scopes `i` to the loop.
- `utcdatetime` has no arithmetic (`DateTimeUtil`); `date + int` ok.
  No objects in containers; `conPeek(c, 0)` returns an empty value silently.
- `async`/`await` reserved; `window`/`pause` are compile errors; `print` does
  nothing.
- `using` blocks for `IDisposable`.
- Embedded functions can read AND assign the enclosing method's locals
  declared before them.
- `retry` only inside `catch`; `catch (System.Exception ex)` is invalid
  (declare the CLR exception variable first); `throw error("@Label")`, not a
  bare `throw Exception::Error`.
<!-- /canon -->
