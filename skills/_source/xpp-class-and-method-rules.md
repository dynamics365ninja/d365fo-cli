---
id: xpp-class-and-method-rules
description: Rules for X++ class declarations, method modifiers, parameter passing, constructors, extension methods (separate from CoC), attribute classes and static members / `TypeNew`. Invoke when authoring new classes, overrides, factory methods, extension methods, a custom attribute, or static state.
covers: Method modifiers, override visibility, optional params, `this`, attribute classes, static members
applyTo:
  - "**/*.xpp"
  - "**/AxClass/**"
appliesWhen: User intent involves declaring an X++ class, choosing access modifiers, designing a constructor, overriding a method, creating extension methods, writing a class that extends SysAttribute, reading attributes by reflection, static fields, a static constructor (TypeNew) or a singleton.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# X++ class & method authoring rules

> **Source of truth:** [learn:xpp-classes-methods](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-classes-methods).
> **Pre-flight:** `d365fo get class <Name> --output json` for the base class signatures and `d365fo find usages` before any refactor.

## Class-level rules

- **Default class access = `public`.** Removing `public` does not make a class non-public. Use:
  - `internal` to scope to the same model.
  - `final` to prevent extension by inheritance (enables CoC instead).
  - `abstract` for base-only types (cannot mix with `final` / `static`).
- **Instance fields default = `protected`.** **NEVER make instance fields `public`.** Expose state via `parmFoo` accessors. Public fields tightly couple consumers to internal layout and break encapsulation.
- **Constructor pattern:** one `new()` per class (compiler generates an empty default if absent). Convention:
  - `protected void new()` — internal use only.
  - `public static MyClass construct()` — factory entry point.
  - `protected void init(...)` — post-construction setup.

## Method modifier order

```
[edit | display] [public | protected | private | internal] [static | abstract | final]
```

- `static final` is permitted; `abstract` cannot mix with `final` / `static`.
- `display` / `edit` cannot mix with `static` — xppc: *"Conflicting modifiers 'static display'"*.
- `protected internal` **compiles**; `private protected` does **not** (*"Conflicting modifiers"*). X++ has no `override` / `virtual` keywords — redeclaring the signature overrides, `final` forbids further overriding.
- No method or constructor **overloading**, no generics of your own, no lambdas — one method per name; optional parameters are the overloading substitute.
- **Override visibility rule:** an override must be at least as accessible as the base method. `public` → `public` only; `protected` → `public` or `protected`; `private` → not overridable.

## Parameters

- **Optional parameters** must come after all required parameters. Callers cannot skip — every preceding parameter must be supplied.
- Use `prmIsDefault(_x)` inside a `parmX(_x = x)` accessor to detect "was this caller-supplied?".
- **All parameters are pass-by-value.** *Reassigning* a parameter to a different value/object inside the method does NOT affect the caller's variable. But for reference types (table buffers, class instances), the value being copied is the reference itself — so *mutating fields on the object the parameter refers to* (e.g. `_custTable.CreditMax = 5000;` on a passed `CustTable` buffer) **does** persist back to the caller, because both point at the same underlying object. Don't rely on in-place field mutation through a parameter to look "safe" just because parameters are pass-by-value — only reassignment is isolated.

## `this` rules

- Required (or qualified) for instance method calls.
- **Cannot** qualify class-declaration member variables — write the bare name.
- **Cannot** be used in a `static` method.
- **Cannot** qualify static methods — use `ClassName::method()`.

## Extension methods (NOT CoC — these are *adders*)

Targets: Class / Table / View / Map.

- Extension class must be `static` (not `final`); name ends with `_Extension`.
- Every extension method is `public static`.
- **First parameter is the target type** — the runtime supplies the receiver; the caller does not pass it.

```xpp
public static class CustTable_Extension
{
    public static AmountMST balanceWithBuffer(CustTable _custTable, AmountMST _buffer)
    {
        return _custTable.balanceMST() + _buffer;
    }
}

// Caller — first param is omitted:
amount = custTable.balanceWithBuffer(1000);
```

## Constants & locals

- **Constants over macros.** `public const str FOO = 'bar';` at class scope (cross-referenced, scoped, IntelliSense-aware) instead of `#define.FOO('bar')`. Reference via `ClassName::FOO`.
- **`var` keyword** for type-inferred locals when the type is obvious from the right-hand side (`var sum = decimal + amount;`). Skip `var` when the RHS is non-obvious — readability beats brevity.
- **Declare locals in the smallest scope** — in the block that covers every use, just before the first use. Do not copy the top-of-method style of older X++, even in a method written that way: that was a pre-D365FO language limit. `d365fo validate xpp` (and `modify add-method` / `modify method`) reports **BP007** when a local is declared in an outer block but used only in one inner block. Keep a variable outside a loop when its value is carried from one iteration to the next, and in the enclosing block when it is read after the inner block. The compiler rejects shadowing of an outer variable with the same name.

```xpp
// Not this:
public void post(boolean _print)
{
    CustInvoiceJour custInvoiceJour;
    Args            args;

    this.postJournal();
    if (_print)
    {
        custInvoiceJour = this.invoice();
        args = new Args();
        args.record(custInvoiceJour);
        new MenuFunction(menuItemOutputStr(SalesInvoiceOriginal), MenuItemType::Output).run(args);
    }
}

// This:
public void post(boolean _print)
{
    this.postJournal();
    if (_print)
    {
        CustInvoiceJour custInvoiceJour = this.invoice();
        Args            args = new Args();

        args.record(custInvoiceJour);
        new MenuFunction(menuItemOutputStr(SalesInvoiceOriginal), MenuItemType::Output).run(args);
    }
}
```

## Attribute classes (authoring side)

> **Source:** [learn:xpp-attribute-classes](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-attribute-classes).

- An attribute is a **non-abstract class that extends `SysAttribute`** (directly or through a descendant). `SysAttribute` itself is abstract and cannot be applied. An attribute can decorate a class, a class field, a method, an interface or a table.
- **Constructor parameters must be literals** of primitive types (`int`, enum, `str`). No expressions, no variables, no method calls, no objects: the compiler does not run the constructor, it stores the attribute class name plus the literal values.
- Because of that, **the constructor runs only when something reflects on the attribute**. An exception in it does not surface where the attribute is applied, it surfaces later in the code that reads the attribute. Keep the constructor to field assignments.
- No parameters → the parentheses are optional when applied (`[MyMarker]`).
- **Naming:** end the class name with `Attribute`. When applying it, the suffix may be omitted: `[MyRetention(30)]` means `[MyRetentionAttribute(30)]`. The suffix is a convention, not a requirement.
- Expose what the constructor stored through `parmX()` accessors. Each attribute defines its own accessor names (`SysEntryPointAttribute` has `parmChecked()`), there is no common getter on `SysAttribute`.
- **Reading it back is reflection:** `DictClass` (classes and interfaces) and `DictMethod` (methods on classes, interfaces and tables) offer `getAttribute`, `getAttributes`, `getAllAttributes` and `getAttributedClasses`. `getAttribute` returns an `Object`: test it with `is` before the `as`.
- X++ has **no API that lists every class or method carrying a given attribute.** That information exists only in the cross-reference (`d365fo find references <Attribute>`).

```xpp
/// <summary>
/// Marks a class with a retention period in days.
/// </summary>
public final class MyRetentionAttribute extends SysAttribute
{
    int retentionDays;

    public void new(int _retentionDays)
    {
        retentionDays = _retentionDays;
    }

    public int parmRetentionDays()
    {
        return retentionDays;
    }
}

[MyRetention(30)]                       // suffix omitted, literal argument only
public final class MyCleanupJob
{
}

// Reading it at run time
DictClass dictClass = new DictClass(classNum(MyCleanupJob));
Object    found     = dictClass.getAttribute(classStr(MyRetentionAttribute));

if (found is MyRetentionAttribute)
{
    MyRetentionAttribute retention = found as MyRetentionAttribute;
    info(int2Str(retention.parmRetentionDays()));
}
```

## Static members and `static void TypeNew()`

> **Source:** [learn:xpp-static-classes](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-static-classes).

- A `static class` holds only static members and cannot be instantiated.
- **Static fields are per user session.** Two sessions never share a static field's value. A static field is therefore **not an AOS-wide cache**: every session fills its own copy. For a value shared across sessions use `SysGlobalObjectCache` (`d365fo knowledge get performance-and-caching`).
- **The static constructor is `static void TypeNew()`**: no parameters, never called explicitly. The runtime runs it **once per session**, before the first static or instance call on the class. Use it to initialise static fields (the singleton pattern below). A singleton built this way is one instance per session, not per AOS.
- Inside its own class, access modifiers never restrict calls: a static method may call a `private new()`. It must construct an instance before it can call an instance method.
- Call a static method as `ClassName::method()`. A static method can read static fields, never instance fields.

```xpp
public final class MySessionSettings
{
    private static MySessionSettings instance;

    private void new()
    {
    }

    static void TypeNew()
    {
        instance = new MySessionSettings();   // runs once per session
    }

    public static MySessionSettings current()
    {
        return MySessionSettings::instance;
    }
}
```

## Hard "never" list

- **Never** make instance fields `public`.
- **Never** call `[SysObsolete]` methods — read the attribute message for the replacement.
- **Never** skip `/// <summary>` doc comments on public/protected members (BP `BPXmlDocNoDocumentationComments`).
- **Never** override a method without `d365fo get class <Base>` to confirm the exact signature.

## Pre-flight commands

```sh
d365fo get class <Class> --output json                 # methods, attributes, signatures
d365fo read class <Class> --method <m> --declaration   # exact return type & params
d365fo find usages <method> --output json              # caller risk
```


## Rule canon — classes and methods

<!-- canon:classes -->
- Default class access = `public`. `internal`/`final`/`abstract` as needed.
- Instance fields default = `protected`. **NEVER `public`.**
- Constructors: `protected new()` + `public static construct()` + `protected init()`.
- Modifier order: `[edit|display] [public|protected|private|internal] [static|abstract|final]`.
- Override visibility ≥ base.
- Optional params last; no skipping; `prmIsDefault(_x)` in `parmX`.
- All parameters pass-by-value.
- `this`: required for instance calls; never on member vars / static methods;
  not in static methods.
- Extension methods: `static class _Extension`; methods `public static`;
  first param is target type (caller omits).
- `public const str FOO = 'bar';` over `#define.FOO('bar')`.
- `var` for type-inferred locals when RHS is obvious.
<!-- /canon -->
