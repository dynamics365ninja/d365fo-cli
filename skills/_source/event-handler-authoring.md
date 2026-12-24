---
id: event-handler-authoring
description: Subscribe to a D365FO event (data event on a table, form / form-data-source / form-data-field event, custom delegate on a class) by scaffolding an event-handler class. Use when the user asks to "subscribe to an event", "react to inserted/deleted/updated", or "hook a delegate", and when declaring and raising your own delegate.
covers: `[DataEventHandler]`, `[SubscribesTo]`, pre/post handlers, declaring delegates, subscriber order
applyTo:
  - "**/AxClass/**EventHandler*.xml"
  - "**/AxClass/**Handler*.xml"
appliesWhen: User intent mentions event handler, SubscribesTo, DataEventHandler, FormEventHandler, FormDataSourceEventHandler, delegate, eventHandler, += subscription, handler order, or reacting to a D365FO platform event.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Subscribing to D365FO events safely

> Event handlers are the right choice when you need to **react** to a
> platform-emitted event without changing call ordering — choose CoC if you
> need to *modify* a method's behaviour, choose a handler if you need to
> *observe*.

## Pre-flight

```sh
# 1) Discover existing handlers on the target — avoid duplicates
d365fo find event-handlers <TargetObject> --output json

# 2) Search likely handler classes in the target model/prefix
d365fo search class <TargetObject> --output json

# 3) Confirm the target exists (for tables) and which events it emits
d365fo get table <Table> --output json
```

If a suitable handler class already exists in the target custom model, add the
new method to that class instead of creating another handler. `D365FO_CUSTOM_MODELS`
can contain multiple models, so first resolve the active target model from the
artifact named by the user, the model that already contains the related handler,
or the model currently being edited. The handler suffix is separate from the
model name: extract `<ExistingSuffix>` from existing related handler classes in
the active model, such as `<Form>_<ExistingSuffix>_Form_EH` or
`<Form>_<ExistingSuffix>_Form_EventHandler`. If no suffix can be derived and
the user did not provide one, stop and ask for the suffix. If both `_EH` and
`_EventHandler` naming styles exist, follow the existing style in that model.
Do not create `<Form>_<Feature>_EH` or `<Form>_<Feature>_EventHandler` unless
the user explicitly requests a separate class.

## Standard data events on tables → `[DataEventHandler]`

```sh
d365fo generate event-handler MyClass_CustTableHandler \
    --source-kind Table \
    --source-object CustTable \
    --event Inserted \
    --install-to MyModel
```

Generated attribute: `[DataEventHandler(tableStr(CustTable), DataEventType::Inserted)]`,
on a method that takes `(Common _sender, DataEventArgs _e)`. Every `DataEventType`
passes those two, the validating ones included; `XppPrePostArgs` is for pre and
post method handlers only.

Most commonly used `DataEventType` values: `ValidatingFieldValue`, `ValidatedField`,
`ValidatingDelete`, `ValidatedDelete`, `ValidatingWrite`, `ValidatedWrite`,
`Inserting`, `Inserted`, `Updating`, `Updated`, `Deleting`, `Deleted`,
`InitializingRecord`, `InitializedRecord`, `ModifyingField`, `ModifiedField`.
This is **not the full list** — the real `DataEventType` enum ships with 51
members (confirmed against `AxEnum/DataEventType.xml`), including near-miss
siblings that are easy to reach for by mistake (`ValidatingField` vs.
`ValidatingFieldValue`, `ModifyingFieldValue` vs. `ModifyingField`,
`FinalInsertValidation`/`FinalUpdateValidation`/`FinalDeleteValidation`, the
`*EntityDataSource` family, `DefaultingField`/`DefaultingRow`, …). Run
`d365fo get enum DataEventType` to see the exact set before picking one you
don't see above.

## Form / FormDataSource / FormControl events → form-specific attributes

```sh
d365fo generate event-handler MyClass_FormHandler \
    --source-kind Form \
    --source-object CustTable \
    --event Initialized \
    --install-to MyModel

d365fo generate event-handler MyClass_FormDsHandler \
    --source-kind FormDataSource \
    --source-object "CustTable, CustTable" \
    --event QueryExecuting \
    --install-to MyModel
```

`--source-object` for `FormDataSource` is passed through verbatim into
`formDataSourceStr(...)`, so it must already be the two comma-separated
`<Form>, <DataSource>` arguments (e.g. `"CustTable, CustTable"`) — a dotted
`Form.DataSource` value produces invalid X++.

Attribute shapes: `[FormEventHandler(formStr(...), FormEventType::...)]`,
`[FormDataSourceEventHandler(formDataSourceStr(form, ds), FormDataSourceEventType::...)]`.

**Handler signatures the platform actually uses** (from its own shipped handlers;
each verified against xppc by the upstream sibling repo):

- The sender of a `[FormEventHandler]` is **`xFormRun`, not `FormRun`**:
  `public static void MyForm_OnInitialized(xFormRun _sender, FormEventArgs _e)`.
- A control lookup is cancelled by **narrowing the args first** —
  `_e.CancelSuperCall()` on a plain `FormControlEventArgs` is a compile error
  (*"Class 'FormControlEventArgs' does not contain a definition for
  'CancelSuperCall'"*). Cast to `FormControlCancelableSuperEventArgs`, then call
  `CancelSuperCall()` on that.
- A data-source write is cancelled through its own args:
  `FormDataSourceCancelEventArgs.cancel(true)`.

## Custom delegates on classes → `[SubscribesTo + delegateStr]`

`delegateStr` is **only** for *custom* delegates (your own or a Microsoft-
declared delegate on a framework class). It is **NOT** for standard data
events — those are `DataEventHandler`.

```sh
d365fo generate event-handler MyClass_DelegateHandler \
    --source-kind Class \
    --source-object SalesFormLetter \
    --event onPosted \
    --install-to MyModel
```

Attribute: `[SubscribesTo(classStr(SalesFormLetter), delegateStr(SalesFormLetter, onPosted))]`.
The handler's parameters are copied from the delegate's declaration. A
`DELEGATE_SIGNATURE_UNKNOWN` warning means it could not be read: the parameter
list is then a placeholder to replace.

## Declaring and raising your own delegate

> **Sources:** [learn:xpp-events](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-events), [learn:xpp-cs-comparison (events)](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-ref/xpp-cs-comparison#comparison-events), [learn:delegates-migration](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/migration-upgrade/delegates-migration).

- **Shape:** `delegate void myDelegate(<params>) { }`. The return type is always `void` and the braces stay empty. A delegate is the contract, it does nothing itself. A result travels back through a parameter, usually an `EventHandlerResult` the handlers fill.
- A delegate takes no access modifier and is effectively protected: only code in its own class can **raise** it (`this.myDelegate(...)`). Code outside the class can only subscribe or unsubscribe with `+=` / `-=`.
- A delegate is not a type: it cannot be a parameter or be constructed. Pass the object that owns it instead.
- Every subscriber must match the delegate's parameter list exactly.
- **Two ways to subscribe, two ordering rules:**
  - Static subscription, `[SubscribesTo(classStr(X), delegateStr(X, myDelegate))]` on a `public static` method: the binding is metadata, so **the call order between subscribers is not defined**.
  - Run-time subscription, `x.myDelegate += eventHandler(Y::staticHandler)` or `+= eventHandler(y.instanceHandler)`: **subscribers run in the order they were added**, one after the other. The `eventHandler` keyword is required with `+=` and `-=`.
- `-=` removes only a run-time subscription. A handler bound by `[SubscribesTo]` cannot be removed at run time.
- A run-time subscription to an instance method keeps the subscriber object alive as long as the delegate's owner holds it. Unsubscribe with `-=` when the subscriber's work is done.
- Choose a delegate to **notify**. Choose Chain of Command (`d365fo knowledge get coc-extension-authoring`) to change parameters, the return value or the flow.

```xpp
public class MyOrderProcessor
{
    delegate void orderProcessed(SalesId _salesId, EventHandlerResult _result)
    {
    }

    public void process(SalesId _salesId)
    {
        EventHandlerResult result = new EventHandlerResult();

        // ... the work ...
        this.orderProcessed(_salesId, result);   // only this class can raise it
    }
}

public final class MyOrderProcessorHandler
{
    [SubscribesTo(classStr(MyOrderProcessor), delegateStr(MyOrderProcessor, orderProcessed))]
    public static void onOrderProcessed(SalesId _salesId, EventHandlerResult _result)
    {
        _result.result(true);
    }
}
```

## Hard rules

- Standard data events use `[DataEventHandler]`, NEVER `[SubscribesTo + delegateStr]`.
- `delegateStr` is for *custom* delegates only.
- Handlers do NOT chain via `next` — they are notification-only.
- **No firing-order guarantee** between subscribers of the same event — never
  write a handler that depends on another handler having run first.
- A custom delegate is *declared* as `delegate void myDelegate(...) { }` — void
  return, empty body; it is raised with `this.myDelegate(...)` and subscribed
  either with the attribute above or at runtime via `+= eventhandler(...)`.
  A delegate never returns a value (pass an `EventHandlerResult` parameter for
  subscribers to fill) and its body never runs; `d365fo validate xpp` reports
  either mistake as **EVT003** (error).
- Handler methods must be `public static` (the runtime invokes them
  reflectively).
- Never create a parallel handler class when an existing target/model handler
  class already owns the same object/event family.
- Never modify the buffer in a `Validating*` / `*ing` event without intent —
  changes leak into the persisted record.
- Pre-flight `find handlers <Target>` to detect duplicates and ordering risks.
- After scaffolding, run `d365fo build` only on user request.
