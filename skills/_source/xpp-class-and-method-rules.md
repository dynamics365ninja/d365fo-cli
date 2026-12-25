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

> **Source of truth:** [learn:xpp-classes-methods](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-classes-methods), with [events and delegates](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-events) and [Chain of Command](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/method-wrapping-coc). Compile facts verified with xppc 7.0.8358.21 (platform 10.0.2919.42), 2026-12-12. Where the reference and the compiler disagree, this topic follows the compiler and says so.
> **Pre-flight:** `d365fo get class <Name> --output json` for the base class signatures and `d365fo find usages` before any refactor.

## Class-level rules

- **Default class access = `public`.** Removing `public` does not make a class non-public. Use:
  - `internal` to scope to the same model.
  - `final` to prevent extension by inheritance. Chain of Command does not depend on it: CoC can wrap methods of final and non-final classes alike.
  - `abstract` for base-only types (cannot mix with `final` / `static`).
- **Instance fields default = `protected`.** **NEVER make instance fields `public`.** Expose state via `parmFoo` accessors. Public fields tightly couple consumers to internal layout and break encapsulation.
- **Interface methods have an empty body**, `public void run(str _a) { }`, never the C# `;`. With a `;` xppc stops with *"'{' expected"* and the errors it reports on implementing classes and callers point away from the cause. `d365fo validate xpp` reports **INT001** before the write; `d365fo lint --category interface-method-no-body` finds the ones already on disk.
- **Constructor pattern:** one `new()` per class (compiler generates an empty default if absent). Convention:
  - `protected void new()` — internal use only.
  - `public static MyClass construct()` — factory entry point.
  - `protected void init(...)` — post-construction setup.
- **Extension class (`[ExtensionOf]`) constructor:** only a parameterless `new()` — `private` or `public` both compile; `new(int _x)` answers `An extension class can only have a parameterless constructor.`
- **Attributes:** on a **method**, put several attributes in ONE bracket separated by commas (`[SysObsolete('…', false), Hookable(false)]`). Two bracket lines on one method are a parse error that is also FATAL — it stops the build of the whole model (validator rule `ATTR003`). On a **class**, separate bracket lines compile.

## Method modifier order

```
[edit | display] [public | protected | private | internal] [static | abstract | final]
```

- `static final` is permitted; `abstract` cannot mix with `final` / `static`.
- `display` / `edit` cannot mix with `static` — xppc: *"Conflicting modifiers 'static display'"*.
- `protected internal` **compiles**; `private protected` does **not** (*"Conflicting modifiers"*). X++ has no `override` / `virtual` keywords — redeclaring the signature overrides, `final` forbids further overriding.
- No method or constructor **overloading**, no generics of your own, no lambdas — one method per name; optional parameters are the overloading substitute. Two methods with the same name cannot even be stored: the AOT XML fails to deserialize and the model build stops.
- **Override visibility rule:** an override must be at least as accessible as the base method. `public` → `public` only; `protected` → `public` or `protected`; `private` → not overridable.

## Parameters

- **Optional parameters** must come after all required parameters (`Non-default parameter '_b' cannot follow default parameters.`). Callers cannot skip — every preceding parameter must be supplied; an empty slot (`m(1, , 3)`) is a compile error.
- Use `prmIsDefault(_x)` inside a `parmX(_x = x)` accessor to detect "was this caller-supplied?".
- **X++ to X++, all parameters are pass-by-value.** `byref` exists only for calling a .NET method's `ref`/`out` parameter (`netObj.TryGet(key, byref value)`); an X++ method cannot declare a by-reference parameter. *Reassigning* a parameter to a different value/object inside the method does NOT affect the caller's variable. But for reference types (table buffers, class instances), the value being copied is the reference itself — so *mutating fields on the object the parameter refers to* (e.g. `_custTable.CreditMax = 5000;` on a passed `CustTable` buffer) **does** persist back to the caller, because both point at the same underlying object. Don't rely on in-place field mutation through a parameter to look "safe" just because parameters are pass-by-value — only reassignment is isolated.

## `this` rules

- Required (or a variable) for instance method calls — a bare `m()` answers `The name 'm' does not denote a predefined function, a static method on the Global class nor a previously defined local function.`
- Class-declaration member variables are normally written bare; `this.x` also compiles (the reference says it cannot be used).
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

## Delegates and event handlers

- A delegate is `void` with an **empty body**: a return type or any code in the body is a fatal parse error (stops the model build). Return values travel through an `EventHandlerResult` parameter.
- Subscribe in code with `this.myDelegate += eventhandler(this.instanceHandler);` — an instance method compiles, as does `Class::staticHandler`.
- Attribute-based handlers (`[SubscribesTo]`, `[PreHandlerFor]`, `[PostHandlerFor]`, `[DataEventHandler]`, …) are `public static` methods.

## Constants & locals

- **Constants over macros.** `public const str FOO = 'bar';` at class scope (cross-referenced, scoped, IntelliSense-aware) instead of `#define.FOO('bar')`. Reference via `ClassName::FOO`.
- **`var` keyword** for type-inferred locals when the type is obvious from the right-hand side (`var sum = decimal + amount;`). Skip `var` when the RHS is non-obvious — readability beats brevity.
- **Declare locals in the smallest scope** — in the block that covers every use, just before the first use. Do not copy the top-of-method style of older X++, even in a method written that way: that was a pre-D365FO language limit. `d365fo validate xpp` (and `modify add-method` / `modify method`) reports **BP007** when a local is declared in an outer block but used only in one inner block. Keep a variable outside a loop when its value is carried from one iteration to the next, and in the enclosing block when it is read after the inner block. The compiler rejects declaring a name an enclosing block of the same method already declared (*"would give a different meaning to 'i'"*); sibling blocks may reuse a name, a `for (int k …)` variable belongs to its loop, and a local may shadow a class member. `var x;` needs a value (`var x = …;`), and a `const` needs a compile-time value, not a call. `d365fo validate xpp` reports all three as **VAR001**.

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
- **Reading it back is reflection:** `DictClass` (classes and interfaces) and `DictMethod` (methods on classes, interfaces and tables) offer `getAttribute`, `getAttributes` and `getAllAttributes`. `getAttribute` returns an `Object`: test it with `is` before the `as`.
- **Classes carrying an attribute:** `DictClass::getAttributedClasses(classStr(MyAttribute))` returns an `Array` of their class ids (Microsoft's `BusinessEventsCatalogHelper` uses it). The reference says X++ cannot do this. For **methods** there is no such call (`DictMethod` has no `getAttributedClasses`): use the cross-reference (`d365fo find references <Attribute>`).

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

- A `static class` is meant to hold only static members. The reference says it cannot be instantiated, but `new MyStaticClass()` compiles and returns an object (run on xppc 7.0.8358.21), so do not rely on `static` to block it.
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
- **Never** skip the doc comment on a class or method, private ones included: `/// <summary>`, a `/// <param>` per parameter, `/// <returns>` when not `void` (BP `BPXmlDocNoDocumentationComments`, `BPXmlDocParameterNotDescribed`, `BPXmlDocNoReturns`).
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
- Parameters pass by value between X++ methods; `byref` exists only for
  .NET `ref`/`out` parameters. Reassigning a parameter never reaches the
  caller, but mutating the object it refers to does.
- `this` (or a variable) required for instance calls (compile error without);
  `this.member` compiles; never in static methods; static calls use
  `ClassName::method()`.
- No overloading (two methods of one name are a fatal metadata error); no
  empty argument slots; required params before optional ones.
- `[ExtensionOf]` class: only a parameterless `new()` (private or public).
- Several attributes on one METHOD go in ONE bracket, comma-separated; two
  bracket lines on a method are a fatal parse error that stops the model build.
- Delegates: `void`, empty body. `+= eventhandler(this.instanceMethod)` is
  fine; `SubscribesTo`/`PreHandlerFor`/`PostHandlerFor` handlers are
  `public static`.
- Extension methods: `static class _Extension`; methods `public static`;
  first param is target type (caller omits).
- `public const str FOO = 'bar';` over `#define.FOO('bar')`.
- `var` for type-inferred locals when RHS is obvious.
<!-- /canon -->
