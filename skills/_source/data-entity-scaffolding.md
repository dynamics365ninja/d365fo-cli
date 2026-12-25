---
id: data-entity-scaffolding
description: Scaffold an AxDataEntityView (data entity) in D365 Finance & Operations for OData / DMF (Data Management Framework) integration. Use when the user asks to "create a data entity", "expose a table to OData", or "scaffold an entity for DMF".
covers: Data entity (`AxDataEntityView`) patterns, OData exposure
applyTo:
  - "**/AxDataEntityView/**"
  - "**/*Entity.xml"
appliesWhen: User intent mentions data entity, AxDataEntityView, OData, DMF, public entity name, public collection name, or exposing tables to integrations.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema (`<AxClass>`, `<AxTable>`, `<AxForm>`, `<Methods>`, `<SourceCode>`) is proprietary — LLMs have not been trained on it reliably. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Authoring AxDataEntityView XML

> Data entities are the supported integration surface for D365FO — OData v4,
> Power Platform, DMF imports/exports, and inbound/outbound async services
> all consume them. `d365fo generate entity` emits a minimal but
> compile-clean `AxDataEntityView` XML.

## Pre-flight

```sh
d365fo search entity <Name>     --output json    # collision check
d365fo get table   <Table>      --output json    # field list to expose
d365fo search edt  <Edt>        --output json    # for any EDT mappings
```

## Scaffolding

Before changing an existing entity, inspect `d365fo get entity <Name> --output json`.
Alongside the indexed entity header and fields, source-backed reads expose `keys`,
`isPublic`, `dataManagementEnabled`, `stagingTable`, `methods` and field `allowEdit`.
`IsMandatory=Yes` and `Mandatory=Yes` both imply `isMandatory`; either `AllowEdit=No`
or `IsReadOnly=Yes` implies `isReadOnly`. Use `get privilege <Name>` to inspect
`dataEntityPermissions` alongside the existing `entryPoints`.

Index-only reads return their original payload with a `METADATA_SOURCE_UNAVAILABLE`
warning. Missing rich properties do not establish that an entity has no keys or
that a privilege has no entity grants. An enabled bridge failure or malformed XML
is an error; do not authorize an integration change from incomplete metadata.
Generic/batch CLI reads and the MCP `get_object_info`, `batch_get_info` and
`security_info` routes use the same entity/privilege projections.

```sh
# Minimal — without --public-entity/--public-collection, PublicEntityName
# defaults to the literal ENTITY argument and PublicCollectionName to
# ENTITY + "s" (naive pluralization, e.g. FmVehicleEntity / FmVehicleEntitys) —
# always pass both explicitly for clean OData names.
d365fo generate entity FmVehicleEntity \
    --table FmVehicle \
    --all-fields \
    --install-to FleetManagement

# Explicit OData names + per-field selection
d365fo generate entity FmVehicleEntity \
    --table FmVehicle \
    --field VIN --field Make --field Year \
    --public-entity FleetVehicle \
    --public-collection FleetVehicles \
    --install-to FleetManagement
```

The CLI returns `{kind, name, table, path, bytes, fieldCount, fieldsFromTable}`
(plus `backup` when `--overwrite` replaces an existing file). Never request
the full XML back.

### Composite entities (header + lines in one import)

An `AxCompositeDataEntityView` bundles **existing** entities for Data
management: one or more root references, each with entities embedded under it,
every embedded one bound to its parent through a **relation on the child
entity**. It has no fields of its own; its X++ declaration carries
`[CompositeDataEntityView]` and does not extend `common`.

```sh
d365fo generate composite-entity FmRentalCompositeEntity \
    --root FmCustomerEntity \
    --embedded FmRentalEntity:FmCustomer \
    --label "@Fleet:CustomerRentals" --install-to FleetManagement
```

`--embedded <entity>:<relation>[:<parentReference>]` nests under the first root
unless a parent is named. Every referenced entity must exist — generate them
first. For analytical shapes over an aggregate measurement see
`AxAggregateDataEntity` in `d365fo knowledge get analytics-and-er`.

## Changing an existing entity

Never regenerate an entity to change it: `generate entity --overwrite` rewrites
the whole file and drops what the generator does not know (label,
`SubscriberAccessLevel`, relations, methods). Edit the live entity through the
bridge instead. `entity` is accepted as the kind for `dataentityview`.

```sh
# A field mapped to a data source of the entity's query (nested ones included).
# --data-field defaults to the field's own name; the type comes from that field.
d365fo modify add-field FmVehicleEntity Mileage --data-source FmVehicle --data-field Odometer

# A virtual (unmapped) field, typed by its EDT. It is empty until postLoad sets it.
d365fo modify add-field FmVehicleEntity OwnerName --virtual --edt Name

# A table joined into the entity's query (under the root unless --join-source),
# then its fields mapped. --link is <join source field>=<new data source field>.
d365fo modify add-data-source FmVehicleEntity FmDriver --table FmDriver \
  --link DriverId=DriverId --join-mode OuterJoin --read-only
d365fo modify add-field FmVehicleEntity DriverName --data-source FmDriver --data-field Name

# OData exposure and other entity properties
d365fo modify property entity FmVehicleEntity PublicCollectionName --value FmVehicles

# A property of one entity field
d365fo modify field-property FmVehicleEntity Mileage AllowEdit --value No

# postLoad, mapEntityToDataSource: the whole method as source
d365fo modify add-method entity FmVehicleEntity postLoad --source-file postLoad.xpp

# An OData action: the public method without OData attributes, the command writes them
d365fo modify add-odata-action FmVehicleEntity ResetCounter --source-file resetCounter.xpp
```

- A table field with `AllowEditOnCreate=No` cannot be set by an OData or DMF
  create, whatever the entity field says; `generate entity` warns
  `FIELD_NOT_EDITABLE_ON_CREATE`. Set the value in the entity's code instead.
- A data source the entity's query does not have fails `DATA_SOURCE_NOT_FOUND`,
  and a field its table does not have fails `FIELD_NOT_FOUND`.
- When the entity has a DMF staging table, the result warns
  `STAGING_FIELD_MISSING`: add a field of the same name there with
  `modify add-field <Staging> <Field> --edt <EDT>`, because DMF matches staging
  columns to entity fields by name.
- An entity in a model outside `D365FO_CUSTOM_MODELS` gets fields through an
  `AxDataEntityViewExtension`. `modify add-field` adds to the one that exists and
  creates it only when there is none (`created` in the result says which). For an
  existing extension, dry-run first with `modify batch … --dry-run`, stop if it
  says `created: true`, and check `git diff` after the write. Methods cannot be
  added there; they go on an extension class of the entity.
- OData actions added through an extension are not supported by the platform
  (Microsoft Learn, OData page). That includes a `SysODataActionAttribute` method
  on an extension class of the entity. An action for a Microsoft entity needs an
  entity in your own model: plan that before the design, not after.

## OData naming conventions (D365FO)

| AOT property | Convention | Used for |
|---|---|---|
| `Name` | `<Domain><Concept>Entity` | Internal AOT identifier |
| `PublicEntityName` | `<Domain><Concept>` (singular) | OData entity type |
| `PublicCollectionName` | `<Domain><Concept>s` (plural) | OData collection (`/data/<Plural>`) |

If the singular ends in `s`, set the plural explicitly (`FleetStatus` →
`FleetStatuses`).

## Add an OData action

`modify add-odata-action <ENTITY> <ACTION> --source-file <file>.xpp` adds the method and writes
`SysODataActionAttribute`. Do not write the attribute yourself.

- An instance method is bound to one record and works on `this`. A `static` method is bound to
  the entity collection. The command takes this from the signature.
- The method must be `public`.
- A `List`, `Set` or `Array` parameter or return value needs its element type:
  `--collection return=String --collection _lines=Record:FmVehicleEntity`.
  `Record` takes the AOT name of the entity, not its public name; `Enum` takes the enum name.
- An entity extension is refused: the platform does not support actions there. Put the action on
  an entity in your own model.

## What an OData action looks like

An OData action is an entity method with `[SysODataActionAttribute("<ActionName>", <true|false>)]`.
`modify add-odata-action` writes the attributes below; this is what to expect in the code, and
what to check in an action that already exists. The attribute's constructor names the second argument `_isInstanceMethod`:

- `true`: the action is bound to one entity record. Use it on an instance method that works on
  `this` (for example `StartCopyJob` on `BpstConfigurationEntity`).
- `false`: the action is static and bound to the entity set. Use it on a `static` method (for
  example `HoldAllJobs` on `BatchGroupEntity`).

Learn describes the argument as "whether this action is always available"; the attribute's own
source, and nearly all shipped actions, follow the meaning above.

```xpp
[SysODataActionAttribute("ResetCounter", true)]
public str resetCounter(int _start)
{
    FmVehicle vehicle;

    ttsbegin;
    vehicle = FmVehicle::find(this.VehicleId, true);
    vehicle.Counter = _start;
    vehicle.update();
    ttscommit;

    return strFmt("%1", vehicle.Counter);
}
```

- Learn: an action "can return any primitive type or another public updatable
  view". Shipped actions return `str` (217), `void` (84), `boolean` (21) and
  `List` (18) most often.
- A `List` parameter or return value needs its element type:
  `[SysODataCollectionAttribute("<parameter>", Types::String)]`, with `"return"` as
  the name for the return value. For a list of records, the third argument is the
  **AOT name** of the entity: `("return", Types::Record, "MssLeaveRequestDateEntity")`. Learn
  calls it the public name, but the attribute's constructor looks it up with `tableName2Id()`
  and throws when it finds nothing, and shipped entities pass the AOT name even where
  `PublicEntityName` differs. For a list of enum values, the third argument is the name of the enum.
- The action name in the attribute is the OData name, and the method name is the
  X++ name. The Invoke grant below names the method.
- Callers find the action and how it is bound in `/data/$metadata`. Check it
  there after the build, before you write the client call.

## OData actions need an Invoke grant

An entity method with `[SysODataActionAttribute]` is an OData action. The privilege that grants
the entity does NOT let a caller invoke its actions. Each action needs its own
`AxSecurityDataEntityMethodPermission` with `Invoke` = Allow, under the privilege's grant of the
entity. Without it the build is clean and the call fails at run time with a permission error.

```sh
# New privilege: grant the entity and its actions ('*' = every action in the entity file).
d365fo generate privilege FmVehicleEntityMaintain --data-entity FmVehicleEntity     --data-entity-access maintain --data-entity-method resetCounter --install-to FleetManagement

# Action added later (also for the View/Maintain privileges `generate entity` writes):
d365fo modify add-entity-method-grant FmVehicleEntityMaintain FmVehicleEntity resetCounter

# An action that changes data needs Read + Update on the entity. Give exactly that, not maintain:
d365fo generate privilege FmVehicleEntityUpdate --data-entity FmVehicleEntity --data-entity-access Read,Update --data-entity-method resetCounter --install-to FleetManagement
# Change the entity grant of an existing privilege (method grants are kept):
d365fo modify add-entity-permission FmVehicleEntityMaintain FmVehicleEntity --access Read,Update

# Check: actions that no privilege of the entity grants.
d365fo lint --category entity-action-not-granted
```

- The grant names the X++ METHOD, not the OData action name in the attribute.
- `generate privilege --data-entity` warns `ENTITY_ACTION_NOT_GRANTED` for each action it leaves out.
  Decide per privilege: a view privilege usually should not invoke an action that writes.
- After you add an action to an entity, add its grant in the same change.

## Hard rules

- Never expose a table without confirming `IsPublic = Yes` on the entity (the
  scaffold emits this — preserve it).
- Never hardcode label captions for entity fields — they inherit from the
  underlying EDT or table field.
- Never duplicate an existing public entity / collection name across models —
  OData names are global. `d365fo search entity` first.
- Run `d365fo build` (and the OData metadata refresh) only on user request.
