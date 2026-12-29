# Changelog

All notable changes to `d365fo-cli` are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## Versioning

Releases follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html); the policy, the
tag format and the release steps are in [docs/RELEASING.md](docs/RELEASING.md). `d365fo --version`
reports the version and the commit it was built from. The first tagged release is `0.2.0`; the
dated sections at the end are older history, grouped by the date the work landed on `main`.

Upstream references of the form "upstream 1.15.0" point at the sibling
[`d365fo-mcp-server`](https://github.com/dynamics365ninja/d365fo-mcp-server) release the work
was ported from.

---

## [Unreleased]

### Fixed — a label file is listed in a project with its text file

- `project add <rnrproj> labelfile MyModel_nl` wrote only the label file's own entry. Visual Studio
  writes a second one for the text file that holds the labels (`MyModel.nl.label.txt`,
  `DependentUpon` the first), so the project was left with half of it. Both are now written, by every
  command that lists a label file: `project add`, `generate label-file --project` and `verify --fix`.
  Running `project add` again on a project that lists only the first adds the second.
- `project remove`, `delete --project` and `undo` take out, or put back, both entries.
- `verify` reports a label file listed without its text file entry as `INCOMPLETE_ENTRY`, per project,
  and `--fix` adds it. **A project an earlier version wrote now makes `verify` exit 2 until it is fixed.**

### Fixed — a resource is listed in a project with the file it ships

- `project add <rnrproj> resource MyTemplate` wrote only the resource's own entry, where Visual Studio
  writes a second one for the file (`MyTemplate.xlsx`, `DependentUpon` the first). Every command that
  lists a resource now writes both, and adds the second where only the first is listed. `project remove`,
  `delete --project`, `undo` and `verify` (`INCOMPLETE_ENTRY`, `--fix`) treat it as they do a label file.
- The name comes from `<FileName>` in the resource's XML, because most resources ship a file with another
  name than their own. `project add` looks for that XML beside the project and then, by the project's
  `<Model>`, under the configured packages paths. When it is not found the resource is listed alone and
  the answer says so. An extension is never guessed.

## [0.7.0] - 2026-12-25

About fifty new commands: `analyze unused`, `obsolete`, `calls` and `extension-health`, `review branch`,
`axdb query`, `ude status` and `ude deploy`, label export, import and prune, generators for KPIs,
aggregates, license codes, macro dictionaries and business skills, and `modify` for security, queries,
services and form data sources. `bp check` returns its findings, `lint` and `bp check` take a baseline,
and teams can add their own lint rules. `validate xpp` gains rules for code xppc rejects or that fails
at run time, and many lint and reference checks no longer report correct code. **Index schema v32: run
`d365fo index refresh` after upgrading. It reads every model again once.** Several commands now answer
differently; see Compatibility below.

### Added — `bp check --object`, `--changed`, `--baseline` and SARIF

- `bp check --object <NAME>` (repeatable) and `--changed <REF>` report only the findings on those
  objects, or on the model's objects changed against a git ref (untracked included). With nothing
  changed xppbp is not run, which saves the minutes it takes.
- `--write-baseline <PATH>` saves the findings in scope, and `--baseline <PATH>` reports only the
  new ones, matched on moniker, path and message so a line shift does not make a finding new. A bad
  ref or baseline is refused before xppbp runs. The file names the tool that wrote it
  (`tool: "bp check"`), so a baseline of another command is refused.
- `--format sarif` writes SARIF 2.1.0 for CI code scanning: a rule per moniker, the levels, the
  dynamics:// path and the object's file. xppbp's line counts the object's X++ source and not its
  XML file, so it is in the result's `properties` (`sourceLine`, `sourceColumn`).
- MCP `sdlc` (`action: bp-check`) takes `objects`, `changed`, `baseline` and `writeBaseline`.

### Added — a profile per working folder

- A `.d365fo/settings.json` found from the working folder upwards can set `D365FO_PROFILE`. It ranks
  after the `--profile` flag and the environment variable, and before `d365fo config use`. The walk
  stops below the home folder. On an installation with several custom repositories, each repository
  can now pick its own environment without a shell variable.
- Every JSON envelope from the CLI and the MCP server carries `profile` (`name` and `from`), so the
  caller sees which environment answered. No reindex is needed.

### Fixed — `modify add-relation` refuses a field the table does not have

- A relation on a field the table lacks was written and failed only at the next compile ("Field
  'X' does not exist"). `<FIELD>`, `--constraint` and `--fixed` now fail `FIELD_NOT_FOUND` before
  anything is written. The fields of the base table and of its extensions, inherited fields,
  system fields including `TableId`, and an element of an array field (`Dim[1]`) are accepted. When
  the fields cannot be determined, nothing is checked. No reindex is needed.
- The sample form `FmVehicleList` held its data source field methods under `<DataField>` instead of
  `<Field>`, so a write through the real bridge dropped them. Shipped forms were not affected.

### Fixed — generated X++ classes say what they are for

- Many classes `d365fo generate` wrote had no `/// <summary>` on the class declaration, so xppbp
  reported `BPXmlDocNoDocumentationComments` on fresh output. Business events and their contracts,
  custom services, event handlers, number sequence classes, RunBase jobs, SysOperation contracts,
  services and controllers, test classes, workflow documents and submit checks, and report data
  providers, contracts and controllers now carry one, above the attributes.
- `generate class` without `--summary` (MCP: `summary`) still writes no comment, because only the
  caller knows the purpose, but it now warns instead of staying silent.
- Forms, tables, views, maps, queries and data entities keep a bare class declaration: that is how
  Microsoft ships nearly all of them.

### Fixed — `find coc` tells wrappers from added methods, and lists a class with no methods

- Every method of an `[ExtensionOf]` class was a CoC row, so a method the extension adds read as a
  wrapper. Each row now carries `wraps`: true when the method calls `next`, false when the
  extension adds it.
- An `[ExtensionOf]` class with no method had no row, so `find coc` left it out while
  `find extensions` listed it. It now has one row with no method (`targetMethod: null`).
- **Index schema v30** (`CocExtensions.Wraps`, `TargetMethod` nullable). The upgrade rebuilds the
  table and keeps its rows with `wraps` unknown, and clears the source fingerprint of every model
  with CoC rows, so the next `d365fo index refresh` re-extracts them. Builds on v29 (#427).

### Fixed — CoC rows keep the target kind and element (schema v29)

- A CoC row kept only the first identifier of `[ExtensionOf(…Str(…))]`. A wrapper of the form
  data source `formDataSourceStr(VendTrans, VendTrans)` and a wrapper of the table
  `tableStr(VendTrans)` were the same row: `find coc VendTrans` mixed them with nothing to tell
  them apart, and `validate references` accepted a method the form wrapper adds when it was
  called on a `VendTrans` table buffer. `CocExtensions` now stores `TargetKind` (`class`,
  `table`, `form`, `formdatasource`, `formdatafield`, `formcontrol`, …) and `TargetElement` (the
  data source or control, or `DataSource.Field`). `find coc` and the MCP `find` tool (`coc`) return both.
- Method lookup for a class or a table buffer counts only CoC rows of the matching kind. A row
  inferred from the class name (no `[ExtensionOf]`), or not yet re-extracted, has no kind and
  still counts.
- Schema v29. The upgrade adds the columns and clears the fingerprint of every model with CoC
  rows, so the next `index refresh` re-extracts those models. Until then their rows have no kind.

### Fixed — `test run` skipped `Class.method` tests without a message

- `test run --test Class.method` (MCP `sdlc` `action=test`) runs that one test. The method went into
  the runner's `/test:` option, which takes class names only: the runner dropped it and exited 0.
  Methods now go into `/tst:`, an option its help text does not list. When a request has classes and
  methods, the runner starts one time for each group, and the results are put together, also in the
  document at `--results`.
- Each requested class or method is compared with the result document. One that is not there is in
  `results.notRun`, `clean` is `false` and the exit code is 2. With `--granularity` it is a warning only.
- `test run` gives a verdict without `--results` too, from a temporary document. A relative
  `--results` path starts at the current folder, not at the folder of the runner.

### Added — KPIs, aggregates, license codes, macros and resources in the index

- The extractor reads `AxKPI`, `AxAggregateMeasurement`, `AxAggregateDimension`, `AxLicenseCode`,
  `AxMacroDictionary` and `AxResource` into a new `AotObjects` table. `get` by name (`find object`),
  `models objects --kind Kpi|AggregateMeasurement|AggregateDimension|LicenseCode|MacroDictionary|Resource`
  and `search any` (also with `--kind kpi`, `licensecode`, `macro` and the rest) now find them. Until
  now an agent that looked for an existing KPI or macro dictionary got no answer and wrote a duplicate.
- A model with only these folders is now recognised as a model.
- **Reindex needed.** Schema v31 clears the fingerprint of every model whose folder holds one of
  these kinds, so the next `index refresh` reads it again. A model with no class or table has no
  path to check: run `index extract --force` for it.

### Fixed — `search any` finds security objects and extensions, and an empty answer says where else to look

- `search any` (and the MCP `search` without a type) also reads security roles, duties and
  privileges (`SecurityRole`, `SecurityDuty`, `SecurityPrivilege`) and object extensions by the
  extension's name (`TableExtension`, `FormExtension`, …). The exact name of a duty or a table
  extension used to answer 0.
- `--kind` takes `role`, `duty`, `privilege` (also `securityrole`, …) and `extension`.
- An answer with no hit carries a warning that names `security <name>`, `find extensions`,
  `find refs` and `labels search`. No reindex is needed.

### Fixed — name search ranks exact and prefix matches first, and `*` and `?` are wildcards

- `search class|table|edt|enum|query|view|entity|report|service|…` sorted by custom model first
  and then by name, so a short exact name lost the page to every longer name containing it:
  `search class SalesLineType --limit 3` did not return `SalesLineType`. A name equal to the query
  (case-insensitive) now comes first. After it custom models still come first, and within each
  a name that starts with the query comes before one that merely contains it. `search any` and
  `find usages` (no model order) rank exact, then prefix, then the rest.
- `*` and `?` in a per-kind name search are wildcards (any run of characters, one character).
  They were literal before, so `search class Sales*Type` matched nothing. `%` and `_` stay
  literal.

### Fixed — the last case-sensitive name lookups

- A table's methods, indexes and delete actions (`find related tablemethods`,
  `tableindexes`, `tabledeleteactions`, MCP `get_object_info` with `methods`, `indexes` or
  `deleteActions`), `find coc`, `find extensions`, `find handlers`, `security coverage`,
  `get business-event`, `get security-policy` and the coverage side of `get security` now match
  the name in any casing, like the other `get` lookups. The exact spelling still wins. No reindex
  is needed.

### Added — `generate form --pattern TaskParentChild`

- `generate form` and MCP `generate_object(objectType=form)` write a `TaskParentChild` 1.2 form: a
  header grid with a quick filter, a splitter, and a lines grid with Add and Remove buttons. The
  lines datasource is joined to the header. `--lines-table` is required, and `--section` is refused.
- New option `--lines-field` (MCP `linesFields`): columns of the lines grid, for `TaskParentChild`
  and `DetailsTransaction`. Each column gets its control type from the lines table.
- A form with header and lines warns when the index has no relation between the two tables, because
  the lines grid then does not follow the selected header.

### Fixed — false form-pattern errors on shipped forms

- The catalog entry for `TaskParentChild` now takes its versions and structure from the AOT registry.
  It listed 1.1 and 1.0, so all 184 shipped forms of the pattern (all 1.2) got an FP002 warning.
- The validator finds the right slot when an optional control is absent: a control with the style of
  a later slot, or placed after the next required control, is no longer taken for the absent one.
- A sub-pattern that is in the registry but not in the catalog (`TabPageTabularFields`) is no longer
  an FP007 error; the FP001 warning stays. Over the 9,558 shipped forms these changes remove 17 false
  errors and add none.

### Added — index lookups that find what the AOT has

- `get map <NAME>`, and the kind `map` in `get object`, `get batch` and MCP
  `get_object_info(objectType=map)`. The answer has the map's fields with their base types, the
  tables it is mapped onto, and its methods, read from the map's XML. The index has kept maps
  since schema v11, but no `get` route read them.
- A kernel type (`RecId`, `CreatedDateTime`, `DataAreaId`, `NoYes`, `DialogButton`, `Common`,
  `xSession`, `DateTimeUtil`) is answered with `kernel: true` and its base type where known. Before,
  `get edt RecId` said `EDT_NOT_FOUND`, the same as for a name that does not exist. The kernel
  lists are the ones `validate` already uses. A name that is kernel only for another kind
  (`get class RecId`) is still not found.
- `get table --brief --include methods` (MCP `detail=brief` with `methods=true`) adds each
  method's name, `static`, return type, and the return type's kind and base type.
- `D365FO_INDEX_FORM_ADAPTORS=1` puts the `*FormAdaptor` packages in the index, so `search` and
  `get` find the form adaptor classes that UI tests use (`SalesTableFormAdaptor`). Off by default.

### Changed — index lookups

- `get` matches names case-insensitively and answers with the AOT casing: `get batch class:dirparty`
  finds `DirParty`. Only `get edt` did this before. A data entity's public names are matched the
  same way.
- `search` puts a name that equals the whole query (in any casing) first, so a common name is no
  longer pushed past `--limit` by the names that only contain it.
- Each table field in `get batch` / `get object` answers carries `baseType` (`String`, `Real`,
  `Enum`, …) next to its EDT. `get edt` gives `BaseType` when the bridge answers too.

### Fixed — method return types and map field types in the index

- The extractor took `internal`, `display` and `edit` for a method's return type. On a full AOT,
  about 45,000 class methods were indexed with return type `internal` and about 8,800 table
  methods with `display` or `edit`. Modifiers are now skipped in any casing. Run
  `d365fo index refresh --force` to correct an existing index: a plain refresh skips the models
  whose files did not change.
- A map field was indexed by its element name, `AxMapBaseField`, which is the same for every
  field. It is now indexed by its concrete type (`AxMapFieldEnum`, …). `get map` reads the type
  from the XML until the model is extracted again.

### Added — the index reads data entity, query, menu item and workflow extensions

- The extractor now reads `AxDataEntityViewExtension`, `AxQuerySimpleExtension`,
  `AxMenuItemDisplayExtension`, `AxMenuItemActionExtension`, `AxMenuItemOutputExtension`,
  `AxWorkflowTemplateExtension`, `AxWorkflowApprovalExtension` and `AxWorkflowTaskExtension`
  into `ObjectExtensions`. Before, `find extensions`, `extension_info mode=points`, the
  structural where-used and `find object` answered "none" for all of them (341 shipped files
  on a current platform). The stored kind is the base object's registry kind
  (`DataEntityView`, `Query`, `MenuItemDisplay`, …), so `find object` reports
  `dataentityviewextension` and the like.
- `find extensions --kind` ignores case.
- `modify` decides whether the extension it writes into already exists by name and kind, so a
  menu item extension `CustTable.Fleet` no longer counts as the table extension of that name.
- No schema change: an existing index picks the new rows up when a model is re-extracted. Run
  `d365fo index refresh --force` once to read them for every model.

### Added — a default extension suffix (`D365FO_EXTENSION_SUFFIX`)

- `D365FO_EXTENSION_SUFFIX` (environment, profile or `settings.json`; `config set` / `config show`)
  names the suffix of a new extension when the call gives none. `generate extension`,
  `generate report-extension` and `modify` use it, in the CLI and over MCP. An explicit suffix wins (#407).
- Without the setting the fallback is as before (the model name or `Extension`), but the CLI and
  `modify` warn when most extensions of the target model use another suffix.

### Fixed — extension names

- `modify` on a standard object named a new extension after the first extension the index listed for
  that name, of any model and any kind: a new table extension of `CustTable` could take the suffix of
  a Microsoft form extension. Only the target model's own extension of the same kind counts now. A
  form extension with the same name is no longer taken for an existing table extension.
- A bare `modify … --extension` always used `Extension`; it now takes the default suffix as documented.
- A suffix with a leading dot (`.CNT`) no longer gives `CustTable..CNT`.

### Fixed — custom flags follow `D365FO_CUSTOM_MODELS`

- A model added to `D365FO_CUSTOM_MODELS` stayed standard in the index until
  `index refresh --model <M> --force` read it again, because a refresh skips a model whose files
  did not change. So the lint checks and the read-through freshness check left it out. Now each
  command that opens the index (CLI, MCP) compares every model's custom flag with the setting and
  corrects the flags that differ, with no re-extract. `index status` reports the corrected models
  (`custom-flags-updated`). An empty setting changes nothing.

### Fixed — `find handlers` reads every handler attribute

- `[PreHandlerFor]` and `[PostHandlerFor]` are indexed as `Method` handlers: the object is the
  class or table, the member is the method the `*MethodStr` names, and the event type is `Pre` or
  `Post`. `find handlers SalesFormLetter` used to answer 0 for a class with two post-handlers.
- `[FormDataFieldEventHandler]` is indexed as `FormDataField`, with `DataSource.Field` as the member.
- Handler attribute names and the `*Str` intrinsics in them match without case, as X++ does, and
  arguments spread over several lines are read.
- A handler in an attribute list (`[Hookable(false), PostHandlerFor(...)]`) and one written with the
  `Attribute` suffix (`[DataEventHandlerAttribute(...)]`) are read too. Shipped code uses both.
- The event type is read from `FormEventType::Initialized`, the form X++ writes. Only
  `FormEventType.Initialized` was read, so most rows had no event type. `FormDataFieldEventType`
  joins the list.
- `[SubscribesTo(classStr(X), delegateStr(X, d))]` records `d` as the member. It recorded `X`.
- The attribute list is `MetadataExtractor.HandlerKinds`, the same list the MCP server reads.
- **Re-extract needed**: `d365fo index refresh --model <Model> --force`. No schema change.

### Fixed — `missing-delete-action` reads the parent's delete action and the relation's OnDelete

- A delete action belongs to the parent table: `CustTable` lists the child tables to cascade to
  or restrict on. The rule looked for it on the child, the table that declares the relation, so
  almost every relation was reported. It now reports a relation when the relation sets no
  `OnDelete` and the parent table declares no delete action for the child. `OnDelete` was
  never extracted before, though 3,652 shipped relations set it. A
  relation whose target is not a table (a staging table's relation to its data entity, for
  example) is not reported, and two relations to the same parent give one finding.
- **Index schema v32** (`Relations.OnDelete`). The migration clears the fingerprint of every
  model, so the next `d365fo index refresh` re-extracts them all, once, and takes longer than
  usual. That also corrects rows stored by an older extractor (method signatures, lint flags,
  event handlers), which a plain refresh would keep. Until then the rule sees no `OnDelete`.

### Fixed — statements a runtime check disproved, and enum value 255

- **SEL017** and the database-queries skill no longer say that every update in a later transaction is
  rejected. Checked in a UDE on platform 10.0.2919.42: after `forUpdate` or `optimisticLock` the
  update is accepted, and throws `UpdateConflict` when the record changed in between. After
  `pessimisticLock` it is rejected. The rule still warns, with the corrected reason.
- **SEL002** no longer calls placeholders "the default for non-join selects". Joins use them too.
- `modify add-enum-value`, `generate enum` and MCP `generate_object` no longer write enum value 255,
  which xppc reserves. Automatic numbering steps over it, an explicit 255 is refused.

### Added — bp check returns the findings

- `bp check` reads xppbp's XML log and returns `counts` (per severity), `byMoniker` and
  `diagnostics` (severity, moniker, object, path, line, column, message), with the log path in
  `xmlLog`. `--project <rnrproj>` keeps the findings on that project's objects; `--moniker`,
  `--severity` and `--limit` (default 100) narrow the list. MCP `sdlc` (`action: bp-check`) takes
  `project`, `monikers`, `severity` and `limit`.

### Fixed — small CLI gaps

- `bp check` passes `-packagesRoot` with `-metadata`. Without it xppbp needs the source of every
  referenced module, and a model that references a binary-only package failed with "The source for
  referenced module '<M>' is missing from the model store".
- `modify add-menu-element` writes the element in no XML namespace (`<AxMenuElement xmlns="">`), as
  Visual Studio does. In the menu's namespace the provider skipped it, and every call on a real menu
  failed with `CHANGE_NOT_APPLIED` ("not present in the loaded object").
- The reference check reads a class member with modifiers (`private const InventSizeId x = '17';`).
  It took `private` as the type and so never checked the member's type. An unknown type that is a
  table field name now names the EDT such fields use. This covers `generate class --member` and
  `modify declaration`.
- `label update --text <VALUE>` works with one language, as `label create` does. With several
  languages each `--text` still names its language.
- A failure found before a command runs (an unknown command or option, a profile or config error)
  is written to stdout, like a command's own `{ ok: false }`. On stderr, PowerShell's `2>&1` wrapped
  it in an error record and `ConvertFrom-Json` failed.

### Fixed — `table-no-index` skips InMemory tables

- An InMemory table lives in the AOS memory and is never synchronised to the database, so the
  reason for the rule (the sync clusters a table without an index on a synthetic key) does not
  apply to it. 558 of the 1,529 shipped tables the rule reported were InMemory buffers. The index
  keeps no `TableType`, so the rule reads it from the file of each table without an index, as
  `cache-lookup-mismatch` reads `TableGroup`. A TempDB table is still reported, and so is a table
  whose file cannot be read. No re-extract is needed.

### Changed — the unused method flags HasEmptyLoop and HasForUpdateWithoutUpdate are dropped

- The extractor computed both flags for every class method, with two more scans of each body,
  and stored them in `Methods`, but no lint rule, command or MCP tool read them. Both were weak
  substring heuristics (`forUpdate` with no `.update(` anywhere in the method, a regex for
  `while (…) { }`), so exposing them as rules would have added noise. Empty loops are already
  reported at build time by the platform's `BPCheckEmptyLoop`.
- A new index has no such columns. An existing index keeps them, unused, with their default of
  0, and accepts extracts as before. The schema version is unchanged and no re-extract is needed.

### Fixed — `doc-comment-missing` checks only public and protected methods

- The rule is documented as "public/protected methods without `/// <summary>`", but the query
  returned every method without one, private helpers included. It now reads the access modifier
  from the stored declaration and leaves out `private` and `internal` methods. A method without
  a modifier is public, as X++ makes it. No re-extract is needed for this part.
- A `///<summary>` comment written without the space was not recognised as a doc comment. That
  flag is set at extract time: run `d365fo index refresh --force` (or re-extract the model) to
  replace the flags an older build stored. No schema change.

### Fixed — `tts-try-catch` reads keywords and nesting, not the substring "try"

- The rule reported any method that contained `ttsbegin` and the letters `try` anywhere, so
  `Country`, `retry`, `entry` and the recommended `try { ttsbegin; … ttscommit; } catch
  (Exception::UpdateConflict) { retry; }` were all errors (3,975 shipped methods, for example
  `RetailCloudStorageSecurityHelper::getSasKeyFromClx`). It now counts the transaction level in
  text order and reports a `try` opened while a `ttsbegin` is open, when one of its `catch`
  clauses is not `Exception::UpdateConflict` or `Exception::DuplicateKeyException`. Those two are
  the only exceptions a catch inside a transaction gets, so any other catch there never runs.
  Comments and string literals (`//`, `/* */`, `"…"`, `'…'`) are blanked first.
- The flag is set at extract time: run `d365fo index refresh --force` (or re-extract the model)
  to replace the flags an older build stored. No schema change.

### Added — form edits for cloned forms

- `modify datasource-property <FORM> <DS> <PROPERTY> --value` sets `AllowCreate`, `AllowDelete`,
  `AllowEdit`, `InsertIfEmpty`, `LinkType` and the other `AxFormDataSource` properties, checked
  against the contract. Also a batch step and an MCP `modify_object` action.
- `modify rename-control <FORM> <CONTROL> --new-name <NAME>` renames a control. Its override methods,
  `DefaultAction` / `NewRecordAction` / `LabelAction`, the quick filter `targetControlName` /
  `defaultColumnName` and `formControlStr(<Form>, <Control>)` follow. Other X++ mentions are listed
  in `xppMentions`.
- `generate form-clone --remove-stale-controls` removes the controls bound to a field the rebound
  table does not have, and their override methods (MCP: `removeStaleControls`).
- `generate form-clone` checks the quick filters: a default column the clone does not have moves to
  the first field column of the target grid, and a missing target is reported (`quickFilters`).

### Fixed — form data source and control methods are indented as Visual Studio writes them

- `generate datasource-method` and `generate control-method` wrote the method in column 5 with
  the body in column 9, which xppbp reports as BPIndentationError. They now use columns 9 and 13,
  as shipped forms do for these nested-class methods. `--overwrite` corrects an older method.
- `generate form-clone` no longer warns "property-honesty" for `--from` and `--rebind`: they name what
  the clone is copied from, which is not in the clone by design.

### Fixed — `today-usage` matches calls to `today()`, not names that end in `Today()`

- The rule searched for the text `today()`, so `userToday()` (for example
  `TrvExpRecurringDates.userToday`), `this.today()` and `MyDates::today()` were reported, and a
  call written `today ()` or inside a `/* */` block or a single-quoted string was judged wrongly.
  It now matches the name `today` on its own, not after a letter, digit, `.` or `::`, with
  comments and string literals blanked first.
- The flag is set at extract time: run `d365fo index refresh --force` (or re-extract the model)
  to replace the flags an older build stored. No schema change.

### Fixed — `batch-no-cango` reports an override that returns false

- `RunBaseBatch.canGoBatch()` returns `true`, so a subclass that does not override it can be
  scheduled in batch. The rule reported every subclass without an override containing
  `return true`: 896 of the 993 shipped `RunBaseBatch` subclasses. It now reports a subclass
  whose `canGoBatch()` returns `false` and never `true`, the one case where the job cannot go to
  batch. An override that returns an expression is not judged.
- The docs and the `xpp-class-authoring` skill said `canGoBatch()` must return `true` for a
  batch-capable job. They now say the inherited method already does.
- The flag is set at extract time: run `d365fo index refresh --force` (or re-extract the model)
  to replace the flags an older build stored. No schema change.

### Fixed — `insert-in-loop` and `nested-select` read the loop structure

- `insert-in-loop` fired on any method with an `.insert(` and a loop keyword anywhere, so a
  `Map.insert(key, value)` (for example `ReflectionHelper::getPropertyValuesOnObject`) or a
  record insert after the loop was reported: 6,643 shipped methods. It now reports a record
  `insert()` (no arguments, which tells it from `Map.insert`) inside the body of a `while`,
  `while select`, `for` or `do` loop, single-statement bodies included.
- `nested-select` fired on any method with two `while select` loops, so two loops one after the
  other were reported: 3,316 shipped methods. It now reports a `while select` inside the body of
  another loop, as the docs describe.
- Both read the source with comments and string literals blanked, so a commented-out insert
  no longer counts.
- The flags are set at extract time: run `d365fo index refresh --force` (or re-extract the
  model) to replace the flags an older build stored. No schema change.

### Fixed — `empty-table-method` skips delegates and reads past doc comments

- The rule took the first non-empty line of a table method as its declaration. With a
  `/// <summary>` comment that line was the comment, the declaration became part of the "body"
  and an empty override was never reported. Without one, every delegate was reported: 131 of
  the 151 shipped hits were delegates such as `CategoryTable.deleteChildCategory`, whose body is
  always empty. The body is now the block after the declaration, found with comments and
  strings blanked. Delegates and static methods (which cannot override anything) are skipped,
  and a body that holds only a comment (it says why it is empty) is not reported. On the shipped
  metadata the rule goes from 151 table methods to 70.
- The flag is set at extract time: run `d365fo index refresh --force` (or re-extract the model)
  to replace the flags an older build stored. No schema change.

### Fixed — four X++ skill statements that repeated errors in the Microsoft reference

- The `u` literal suffix does not make an int64. It is a 32-bit unsigned literal, so
  `3000000000u` silently becomes `-1294967296`.
- An invalid `as` between table types returns null, not an unusable non-null buffer.
- `new` on a `static class` compiles and returns an object.
- `DictClass::getAttributedClasses` lists the classes that carry an attribute.

### Added — knowledge: OData actions on data entities

- The data-entity skill has a section on OData actions: the `SysODataActionAttribute` shape, what
  its second argument means (instance or static method), return types, and
  `SysODataCollectionAttribute` for list parameters and return values. The extension rule now says
  that an action on an extension class of the entity is not supported either.

### Added — SEL019: a row kept from a while select by reference

- `validate xpp` warns **SEL019** when, inside a `while select` loop, the loop buffer is assigned to
  another buffer of the same type (`best = custTable;`). Both names are then one buffer, so the next
  fetch overwrites the row. The fix names `best.data(custTable);` and `buf2Buf(custTable, best);`;
  `best = custTable.data();` is a copy as well and is not reported. The queries skill has the rule
  in its "never" list. An assignment followed at once by
  `return` or by a `break` out of the loop, and a variable the loop body declares, are safe and
  not reported. Over the ApplicationSuite Foundation classes the rule gives 13 warnings in
  94,558 methods.

### Fixed — X++ checks

- `validate xpp` on table XML no longer reports **OP002** on an XML comment (`<!--`). XML comments
  are blanked before the X++ rules run, and line numbers do not change.
- `modify add-method` / `modify method` accept a .NET type named by its namespace, such as
  `System.Text.RegularExpressions.Regex::Escape(…)`, in place of failing `[unknown-type] Regex`.
- The `methodStr()` finding for a method a class does not have now says to add that method first.
  It said "refresh the index", but a write through d365fo refreshes the index itself, so the real
  cause is usually the order of the calls.

### Added — method access, whole signatures and flights

- `get method` (MCP `get_method`) gives the method's whole `signature`, its `access`, `static`,
  `returnType`, `parameters` (with defaults), and the `flights` and `features` its body checks.
  The full `get class` answer gives each method's `access` (through the bridge, read from the
  method's source: the bridge's own `Visibility` says `Private` for public methods).
- `validate references` warns `internal-member` for a call to an `internal` method of a standard
  model. Custom code is in another model, so the compiler rejects the call unless that model
  grants `InternalsVisibleTo`. A class may still call its own internal members; an extension
  class may not, and is warned.

### Added — joins, relations and computed columns in `get view` and `get query`

- `get query` and `get view` (MCP `get_object_info`) show the data source tree in `sources`: `table`,
  `parent`, `joinMode`, `relations`, `ranges`, `groupBy`, `having`, `sortFields`, and disabled or derived
  data sources. A union has `queryType`, a composite query its `baseQuery` and `addedRanges`.
- `get view` marks a computed column with `computed` and `viewMethod`, gives the `aggregation` of a field
  and lists the methods of the view. A view on a query shows the data sources of that query
  (`sourcesFrom`).
- New `read view`, `read query` and `read entity`: the X++ in the object, for example the method of a
  computed column. `get method`, `get <kind> --source` and the MCP tool `get_method` take the same kinds.
- `get view` now reads the AOT file, as `get query` does. Without it, the answer has the indexed parts and
  the warning `METADATA_SOURCE_UNAVAILABLE`.

### Fixed — signatures that span several lines

- `get class --brief` gave only the first line of a declaration written over several lines, for
  example `TaxAmountCur taxCalcWithoutSource(TaxGroup              _taxGroup,` for a method with
  12 parameters. The brief now reads each method from its source: the whole declaration on one
  line, with `access`, `static`, `returnType` and `parameters` (`type`, `name`, `default`).
- The index keeps the whole declaration as a method's signature, so arity checks and the CoC
  planner see every parameter. Run `d365fo index refresh --force` to update an existing index:
  a plain refresh skips models whose files did not change.

### Fixed — kernel enums and table-buffer methods in reference checks

- `validate references` and `modify add-method` refused `SelectionField::Sum` with
  `unknown-type`, because no AxEnum file holds the kernel enum. `SelectionField`, `TableType`,
  `DialogBoxType` and `UtilEntryLevel` are now known kernel enums, and so are 58 more that shipped
  X++ uses and no AxEnum file holds, for example `ValidTimeStateUpdate`, `DbBackend`,
  `FormControlType` and `DateFlags`. With the bridge, a value is
  checked against the enum (`UtilEntryLevel::cus`); when the bridge cannot read the values
  (`SelectionField`), the call is a warning (`unverified-enum-member`), as for other kernel enums.
- Calls to kernel table-buffer methods such as `linkPhysicalTableInstance`,
  `takeOwnershipOfTempDBTable`, `getPhysicalTableName`, `readPast`, `concurrencyModel`,
  `disableCache` and `validTimeStateUpdateMode` no longer warn `unknown-method`.

### Added — the reference check follows a chain of calls, and STM001

- `validate references` and the checks of `modify` and `generate` read the return type of each call and
  check the next member on it. `data.invent().modelGroups().nonStocked().record()` passed before;
  now it is an error (`unknown-method`), because `nonStocked()` returns the table
  `InventModelGroup`, which has no method `record`. A chain can start at a typed variable, at `this`
  or at a static call. New finding: `method-on-value`, a method call on a primitive, an EDT or an enum.
  A type the index cannot answer for (kernel, .NET, `anytype`, a base class that is not indexed) stops
  the check without a finding.
- `validate xpp` reports **STM001** (error) for a statement that calls a method on a field or
  property: `order.Items.Add(item);`, `this.list.addEnd(1);`. The compiler answers *"Invalid token '('"*
  (compile probes, xppc 7.0.8199.32, December 2026). The same call in an expression compiles and is not
  reported. The fix is a local variable.
- The check no longer reports valid code: `buffer.SomeMap::method()` (a map, was `unknown-field`), the
  kernel table methods it did not know (`isFieldSet`, `setLink`, `isNewRecord`, …), and a part of a
  namespace with the name of a variable (`System.Data.DataSet` with a variable `data`).

### Fixed — .NET statics and class constants in the reference check

- The reference check of `modify method`, `modify add-method`, `modify declaration`, the `generate`
  gate and `validate references` blocked valid X++ (#406):
  - `System.IO.Path::Combine(…)`: a type named by its namespace is a .NET type and is not judged.
  - `Regex::IsMatch(…)` with a `using` import, also one in the object's declaration: a warning
    (`unverified-type`), not an error. An alias (`using Rx = …`) is known.
  - `MyClass::MyConst`: constants and static fields are now looked up in the declaration of the
    class or table, its base types and their extension classes. One that is missing there is still an
    error; when a declaration cannot be read it is a warning.

### Fixed — false `arity-mismatch` errors in the reference check

- The check counts the parameters only when the indexed signature holds the complete parameter list of
  the method. A macro line (`#define.maxCol(256)`), a cut declaration or a comment after the
  declaration no longer gives an error that blocks `modify method` and `modify add-method`.
- `<` in an argument (`a < b ? c : d, e`) is no longer always read as the start of a generic type.

### Added — `modify add-relation` writes multi-field relations

- `--constraint <FIELD>=<RELATED-FIELD>` (repeatable; `<FIELD>` alone when the names match) adds more
  field pairs after `<FIELD>`, so a relation can use a key of two or more fields. A field given twice,
  or a pair with an empty side, is refused.
- `--name` names the relation (the default is still `<FIELD>`), `--on-delete` writes `OnDelete`
  (checked against its enum), and `--foreign-key` writes an `AxTableRelationForeignKey`.
- MCP `modify_object` and `modify batch` take the same options as `constraints`, `relationName`,
  `onDelete` and `foreignKey`.

### Fixed — `generate table-relation` writes migrated EDT relations, right, without reformatting the table

- **The relation did not clear `BPErrorEDTNotMigrated`.** It had no `EDTRelation=Yes` and no
  `SourceEDT`, so BP still reported the field. It is now written the way Visual Studio migrates an
  EDT relation (measured over the 7,709 shipped migrated relations): an
  `AxTableRelationForeignKey` named after the related table (numbered for a second one),
  `EDTRelation=Yes`, the field's EDT as `SourceEDT`, `RelatedTableCardinality=ZeroOne` and the
  related table's index.
- **Wrong or missing relations.** The reference is now found on the EDT or an EDT it extends (827
  shipped relations take it from a parent, such as `QMSExternalCalibratingVendor → VendAccount`).
  The related field is the table reference's, else `RecId` for a RecId-based EDT (it used to be a
  field named after the EDT, such as `HcmWorker.HcmApprover`, which does not exist), else the
  related table's one-field key. A related field the related table does not have is reported, not
  written.
- **Fields that need no relation** are skipped: `IgnoreEDTRelation=Yes` (13,180 shipped fields, read
  from the table file), and a field that is the key the EDT itself names (`CustTable.AccountNum`).
- **Existing relations.** A field that already has a relation to the table is not related again.
  If that relation lacks the marks, the output lists it under `notMigrated`, and the new
  `--migrate` (with `--apply-to`) adds `EDTRelation` and `SourceEDT` to it.
- **`--apply-to` rewrote the whole file** with two-space indentation (one relation showed as
  +524 / -547 lines in TFVC). It now inserts only the new lines, in the file's own indentation and
  line endings. The output shows each relation's field, EDT, related field and index.
- The `BPErrorEDTNotMigrated` rule in the skills said to use the EDT's own `Relations` element. It
  now says what clears the error: a marked table relation, or `IgnoreEDTRelation=Yes` on a field
  whose relation the table does not need.

### Added — clear and set the properties of fields, relations, delete actions and field groups

- `modify field-property … --clear` and `modify relation-property … --clear` remove a property, so
  it takes its default again (for example a field `Label` that only repeats the EDT's). `--clear`
  and `--value` together are refused. MCP `modify_object` takes `clear: true` for both.
- `modify relation-property` also changes a data entity relation (`--kind entity`, or found from the
  index): `Role`, `RelatedDataEntityRole`, …. It checks the property against the relation's own
  `i:type`, so `EDTRelation` and `SourceEDT` on a foreign key relation are accepted.
- New `modify delete-action-property <TABLE> <DELETE-ACTION> <PROPERTY>` sets or clears
  `Relation`, `DeleteAction` or `Table` of a delete action. `Relation` is what
  `BPUpgradeMetadataDeleteAction` asks for.
- `modify add-field-group <TABLE> <GROUP> --label <LABEL>` with no `--field` sets or replaces the
  label of a group the table has (`BPErrorLabelNotDefined` on `Overview` or `General`).

### Added — entity privileges with any set of permissions

- `generate privilege --data-entity-access` takes `view`, `maintain`, one level (cumulative, as for
  entry points: `Update` is Read and Update) or a list of permissions (`Read,Update`). Before, only
  `view` and `maintain` were accepted, and an entity whose OData action changes data, which needs
  Read and Update, had to be granted by hand. `modify add-entity-method-grant --entity-access` and
  MCP `dataEntityAccess` / `entityAccess` take the same values.
- `modify add-entity-permission <PRIVILEGE> <ENTITY> --access <ACCESS>` grants a data entity in an
  existing privilege, or replaces the permissions of its grant and keeps its field and method
  grants. The result gives `previousAccess`. MCP `modify_object` and `modify batch` take it as
  `add-entity-permission` with `dataEntity` and `access`.

### Added — privileges in duties and roles, duties in roles

- `d365fo modify add-privilege <DUTY_OR_ROLE> <PRIVILEGE> [--role]` puts a privilege in a
  security duty or role, and `modify add-duty <ROLE> <DUTY>` puts a duty in a role.
  `remove-privilege` and `remove-duty` take one out. A duty or role of another model gets the
  reference in its extension, and an extension cannot remove a grant of the object it extends.
  A name the index does not have is written as given, with a warning. Every write is journaled,
  and `d365fo undo` reverts it. MCP: `modify_object` with the same action names.

### Added — service operations and service group members

- `d365fo modify add-service-operation <SERVICE> <OPERATION> [--method <METHOD>]` adds an
  operation to a custom service, and `remove-service-operation` removes one. A method the
  indexed service class lacks is written with a `SERVICE_METHOD_NOT_FOUND` warning.
- `d365fo modify add-group-service <GROUP> <SERVICE>` adds a service to a service group, and
  `remove-group-service` removes one. Both are journaled and undoable like every `modify`
  write. MCP: `modify_object` with the same action names, and `method`.

### Added — query data sources and fields

- `d365fo modify add-query-data-source <QUERY> <NAME> --table <T>` adds a data source to an AOT
  query, as its root or joined under `--parent` at any depth, with `--join-mode` and
  `--link <ParentField>=<Field>` relations. `remove-query-data-source` removes one with what
  joins under it.
- `d365fo modify add-query-field` and `remove-query-field` change the field list of a data
  source, and switch `DynamicFields` so the query keeps compiling. Writes are journaled and
  undoable. MCP: `modify_object` with the same action names.

### Added — full-text indexes and table-to-map mappings

- `d365fo modify add-full-text-index <TABLE> <NAME> --field <F>` adds a full-text index to a
  table, or to its extension, and `remove-full-text-index` removes it. A table can have only one.
- `d365fo modify add-mapping <TABLE> <MAP> --connect <MapField>=<TableField>` maps a table to a
  map from the table side, and `remove-mapping` removes the mapping. Fields are checked against
  the indexed map and table. Writes are journaled and undoable. MCP: `modify_object` with the
  same action names.

### Added — index and enum value properties

- `d365fo modify index-property <TABLE> <INDEX> <PROPERTY> --value <V>` and
  `d365fo modify enum-value-property <ENUM> <VALUE> <PROPERTY> --value <V>` set one property of a
  table index or of an enum value, checked against the `AxTableIndex` and `AxEnumValue`
  contracts. `--clear` removes the property. An enum value's `Name` and `Value` are refused.
  Writes are journaled and undoable. MCP: `modify_object` with the same action names.

### Added — method steps in `modify batch`

- `modify batch` (MCP `modify_object` `operations`) takes the steps `add-method`, `method` and
  `remove-method`. The X++ is in `source` / `body`, or for the CLI in the file that `sourceFile` /
  `bodyFile` names. All methods of one object are one read, one write and one `undo` step.
- The reference check knows every method the batch adds, in any order and on every object in it, so new
  methods can call each other. An object that calls a method of a refused object is refused too, and
  not written.

### Added — `modify add-odata-action`

- `modify add-odata-action <ENTITY> <ACTION> --source-file <PATH>` (MCP `modify_method`
  `action=odata-action`) adds an OData action to a data entity in a custom model. It writes
  `SysODataActionAttribute`, bound to a record for an instance method and to the collection for a
  static one, and `SysODataCollectionAttribute` for each `--collection`. A `List`, `Set` or `Array`
  without its element type, a method that is not public, a second action with the same name and an
  entity extension are refused.

### Fixed — label edits keep the file's line endings

- `LabelFileWriter` ended every line with `Environment.NewLine`, so adding, updating, renaming or
  deleting one label on Linux rewrote a CRLF label file (as Visual Studio writes it) as LF, and a
  one-line change became a whole-file diff (the reverse on Windows for a file kept with LF). An
  edit now keeps the line ending the file already uses, and a missing final newline stays
  missing. A new label file is written with CRLF on every OS.

### Fixed — label search matches free text, and a fallback is a warning

- `search label` (and the MCP `labels` search) handed the query to FTS5 `MATCH` as written, so
  ordinary label text was read as FTS5 syntax: `price-list`, `50%` or `No.` were syntax errors,
  and the search fell back to `LIKE`. Free text is now quoted word by word before it reaches
  FTS5 (`price-list` matches the phrase "price list"), and a trailing `*` stays a prefix search.
  A query that uses FTS5 syntax on purpose (double quotes, parentheses, `AND`/`OR`/`NOT`/`NEAR`,
  a `Key:` or `Value:` column filter) is passed through unchanged.
- When the search does fall back to `LIKE`, that is reported in `warnings`. It used to be
  inserted as a first result row (`__warning__` / `FTS_FALLBACK`), which was counted, rendered
  and disk-checked as if it were a label.

### Fixed — automatic `.rnrproj` registration writes the Visual Studio item shape

- When a `generate` or delete found a `.rnrproj` next to the model folder, it appended a bare
  `<Compile Include="AxClass\Name.xml"/>` to the project's first item group (in a Visual Studio
  project, the folder list) and re-saved the whole document, so every self-closing tag in the
  file changed in the same diff. It now goes through the same writer as `--project`: the item
  lands beside the other objects in the shape the project uses (Visual Studio's
  `<Content Include="AxClass\Name">` with `SubType`, `Name` and `Link`, or the `Compile` shape
  when the project already lists objects that way), and only the item's lines change. A delete
  and its undo work the same way, and undo of a delete puts the item back in its own shape.

### Added — typed tiles and tile/form-part bindings in form edits

- `modify add-control --type TileButtonControl` writes a tile as the platform does: an
  `AxFormMenuFunctionButtonControl` (`<Type>MenuFunctionButton</Type>`) carrying the
  `TileButtonControl` extension, instead of an untyped control whose type the metadata provider
  resets to `None`. `--type FormPartControl` is written as an `AxFormContainerControl` for the same
  reason, the shape of every shipped form part. The pattern validator and `form-pattern repair` read
  these two by their extension name, the name the patterns use; every other typed control keeps its
  kernel type.
- `modify control-property` writes `tile` (TileButtonControl) and `targetName` (FormPartControl)
  as entries of the control's extension properties, and refuses them on a control without that
  extension. Setting a previously unset binding preserves the existing entry's metadata.
- CLI `generate form` and `validate form-pattern` resolve `D365FO_FORM_PATTERN_ENFORCE` from the
  environment, profile or settings file, as the MCP form tools and `modify` do. Previously these CLI commands read only the environment.

### Added — read-only metadata roots

- `D365FO_ADDITIONAL_METADATA_PATHS` lists metadata roots to read and never write, for a repo that
  builds on other teams' repos. They are indexed, read by the bridge and passed to xppc like
  `D365FO_CUSTOM_PACKAGES_PATH`, which until now made every root writable. Writes and builds aimed
  at them are refused, also through a junction, and `modify` uses an extension in your own model.
- With read-only roots configured, the bridge reads through a provider in read-only mode and writes
  through one without those roots. The provider creates empty `Ax*` and `XppMetadata` folders in
  every package it opens for writing, so a plain `get table` left them in repos nobody changed.
- A failed `build` names referenced packages that have source and no compiled assembly. xppc only
  reports the types it misses.

### Added — `generate skill` writes built-in business skills (AxSkill)

- `d365fo generate skill <Name> --instructions-file <SKILL.md> [--resource <relativePath>=<file>]…
  [--feature-class <IFeature class>]` writes the `AxSkill` element, `AxSkill\<Name>\SKILL.md` (UTF-8
  without a BOM, CRLF) and the resources beside it. `Instructions` is set to the SKILL.md path from the
  packages root. `AxSkill` needs a recent platform: the metadata assembly of 7.0.7996 does not have the type.
  With `--out` outside `<package>/<model>/AxSkill/`, `--model` and `--package` supply it.
  Ported from the sibling MCP server's `d365fo_file(objectType="skill")`.
- A SKILL.md the platform's skill sync would refuse is refused before anything is written (`SKILL_REFUSED`):
  no front matter, a `name` that is not lowercase letters, digits and hyphens (64 at most), no
  `description` or one over 1,000 characters, a `metadata.version` that is not MAJOR.MINOR.PATCH, an
  `fno-is-listed` that is not true or false, a resource path that leaves the skill folder.
- The element and its files are one journaled write. A journal entry can now carry the files written
  beside an object (`JournalEntry.Companions`, with their exact earlier bytes), so one `d365fo undo` step
  removes the skill folder with the element (a file added to it since stays), or puts the previous SKILL.md back after an `--overwrite`.
  `d365fo delete --kind skill --path …` takes the folder too, and undo restores it byte for byte.
- MCP: `generate_object(objectType="skill")` writes the same files (`instructions` or `instructionsFile`,
  `resources[{relativePath, content}]`, `featureClass`, `installTo` or `out`).
- Visual Studio projects file skills under "Skills". The contract catalog gained `AxSkill`,
  `AxSkillExtension` and `AxSkillResource`, taken from a fresh `emit-metadata-contracts.ps1` run (only
  those three types were merged in, since the newer assembly no longer has the `AxPage*` types older
  platforms still read). Eval case `L1-skill-basic` covers the element, SKILL.md and resource.

### Fixed — `validate name` reads the kind in any spelling

- `validate name` (and the MCP `validate_object_naming`) compared the kind case-sensitively, so
  `validate name coc ContosoHelper` or `validate name tableextension CustTable` skipped the kind
  rules and reported no violations. The kind is now normalised first: case, dashes, an `Ax`
  prefix and the common aliases (`extended-data-type`, `data-entity`, `base-enum`) all map to the
  canonical kind. `ObjectNamingRules.NormalizeKind` exposes the mapping.
- `EXTENSION_SUFFIX` now applies to every element extension kind (view, map, query, menu, menu
  item, data entity and security extensions), not only table, form, EDT and enum extensions, the
  same set that already accepts the dot in the name.

### Fixed — `validate xpp` checks the X++ inside AOT XML

- `validate xpp` on an AxClass, AxForm, AxMap, AxView, AxDataEntityView or any other AOT
  document (`--code-type xml-any`, the auto-detected type for them) checked only the XML around
  the code, so a class whose methods break the X++ rules came back "No violations found". The
  X++ in the document's `Declaration` and `Source` blocks is now checked as well, with each line
  number mapped back to the line in the file. The MCP `validate` tool gets the same. The oracle
  sweep, which checks those blocks on its own, opts out with `includeEmbeddedXpp: false`.

### Added — `labels audit --check duplicates` and `labels prune --unused`

- `labels audit` has a fourth check, `duplicates`: keys of one label file with the same text in the
  same language (a translator translates the text twice and the copies drift apart), and
  `duplicateKeys`, a key defined twice in one file where only one text is ever shown. Texts that
  differ in case count as two labels. It runs by default with the other three. MCP:
  `labels (action=audit, checks=duplicates)`.
- `labels prune --model <M> --unused` removes the keys no indexed model uses, from every language.
  It is a dry run unless `--apply` is passed. It needs the index, because a label file is shared by
  every model that references it. A key mentioned anywhere in the files of the model or of a model
  on disk that references it, or that an id built at run time could name, is kept and listed. It
  refuses to remove more entries than the undo journal keeps. Label file extensions and Microsoft models are left alone, and every
  removed entry is journaled, so `d365fo undo --steps N` restores them. MCP:
  `labels (action=prune)`, a dry run unless `dryRun=false`.

### Added — `labels export` and `labels import` for translation

- `labels export --model <M> --out <file>` writes the model's label texts as CSV (`File,Key,Comment`
  and a column per language, UTF-8 with a byte order mark) or as XLIFF 1.2 (one source and one
  target language, the comment under a key as a `note`, `needs-translation` on a missing target).
  `--untranslated-only` exports only what a translator still has to do.
- `labels import --model <M> --in <file>` reads the translations back into the model's existing
  label files, journaled for undo. A language without a label file is skipped rather than created
  (it also needs its descriptor, from `generate label-file`), and a key whose current text differs
  is a conflict unless `--overwrite`, so a stale export never undoes a newer edit. `--dry-run`
  writes nothing. Both commands are CLI-only: they move a local file between a model and a
  translator.

### Added — menu item extensions

- `generate extension MenuItemDisplay|MenuItemAction|MenuItemOutput <MENU_ITEM> --set-property
  <Member>=<Value>` writes `AxMenuItemDisplayExtension`, `AxMenuItemActionExtension` and
  `AxMenuItemOutputExtension`, the shape of the shipped `ReqCalcExplode.MasterPlanningService`. A
  menu item of another model could only be changed by overlaying it. Each override is checked
  against the base menu item type, because the reader drops a member the type does not have and
  the change silently does nothing. `Name`, a member that holds child elements, an enum value the
  member does not take and an extension with no override are refused. MCP `generate_object`
  (`objectType=extension`) takes the same overrides as `propertyModifications`.
- `modify property` on an object that is changed through its extension writes the value as an
  `AxPropertyModification` of that extension, checked against the base type. It used to write the
  property as an element on the extension's root, which the provider drops, and a menu item of
  another model was edited in place because its type had no extension.

### Added — `ude deploy`

- `ude deploy --package <zip> | --solution-root <dir>` deploys X++ packages to a unified developer
  environment through `pac package deploy --package-type erp`. It deploys only when `--confirm`
  names the target environment (its host, the host's first label, its URL or its id), so a deploy to
  the wrong environment takes a deliberate wrong name, not a missing flag. `--dry-run` shows the
  target, the database sync and the exact pac command line. The target is always passed to pac
  explicitly, database sync is `None` unless asked for (`Full`, or `Module` with `--modules`), and a
  failure names where the environment keeps its operation logs. CLI-only.

### Added — `ude status`

- `ude status` shows the environment the Power Platform CLI is connected to (`pac env who`), this
  machine's newest XPP config, whether the two are the same environment, and whether the
  environment's Web API endpoint answers an unauthenticated request (a 401 with its tenant is
  reachable). A deploy goes to pac's environment, which need not be the one the code was compiled
  for, and this is the one command that says so before it happens. It reads only, `--no-network`
  skips the probe, and `pac` is found through `--pac`, `D365FO_PAC_PATH` or PATH.

### Added — `axdb query`, read-only SQL on the development database

- `axdb query "SELECT …"` (or `--file x.sql`) runs one SELECT against the business database of a
  development machine with the caller's Windows identity, taking the server and database from the
  AOS `web.config`, else `localhost` / `AxDB`. It stays read-only three ways: the statement is
  checked before connecting (one statement, `SELECT` or `WITH`, no word that writes, changes the
  schema or session, runs code or ends a transaction, outside literals, comments and quoted names),
  the connection is `ApplicationIntent=ReadOnly`, and the statement runs in a transaction that is
  always rolled back. Rows are capped by `--limit` (default 100). CLI-only.

### Added — `analyze obsolete`: the `[SysObsolete]` classes and methods a model still uses

- `d365fo analyze obsolete --model <MODEL>` (MCP `analyze mode=obsolete`) reads the model's method
  bodies, comments and strings blanked, and reports every use of a class or class method marked
  `[SysObsolete]` in any model: grouped by member, with the attribute's message, `error` when the
  use is a compile error, the use count and the lines. `declared` lists what the model retires
  itself. On a current platform, ApplicationFoundation still makes 190 uses of 70 obsolete members.
- A method is resolved up the extends chain, so a call through a subclass counts and an override
  that is not obsolete hides the obsolete base method. Methods of data entities, views, maps and
  queries are read too. A warning names the referenced models the index does not hold.
- `x.method()` is pinned exactly when `x` is `this`, an X++ global or a variable whose type the code
  declares. `--include-name-only` adds unknown receivers when every indexed method of that name is
  obsolete, off by default because kernel classes are not indexed.
- A class-level row whose `[SysObsolete]` really sits on a constant or field of the declaration
  block (the index records those against the class) is checked against the class file and dropped.
  `Global` and `FormRunConfigurationClass` were reported as obsolete classes before this check.
- `ModelCodeCorpus` reads a model's method bodies from the files the index names and reports the
  files it could not read, so an empty answer from an unread corpus says so.

### Added — `analyze unused`: the classes and methods of a model that nothing names

- `d365fo analyze unused --model <MODEL>` (MCP `analyze mode=unused`) reads the X++ of the model and
  of the indexed models that depend on it, comments and strings blanked, and lists the classes and
  methods whose name appears nowhere but in their own declaration. Report only, it never deletes.
- Kept, and counted in `summary.excluded`: classes that metadata references, chain-of-command,
  event-handler and test classes, attribute classes named without the suffix, framework entry
  points, methods with an attribute, and overrides or implementations of an ancestor's or
  interface's method. A dead class's methods are not listed again.
- `confidence: low` marks candidates reached by name (a class extending or implementing another
  model's type, carrying an attribute or declaring a static `main`, a method of a class with an
  unknown ancestor or interface), shown only with `--include-low`. Methods of data entities, views,
  maps and queries count as uses. Dependent models are read from the packages' descriptors, since
  `index extract` records no model dependencies. Warnings say when the searched code is short.

### Added — `analyze calls`: a tree of one method's callers and callees

- `d365fo analyze calls <Owner::method>` (MCP `analyze mode=calls`) reads the method's X++ and
  resolves each call to the class that declares it: static calls, `new`, `super()`, `this.`
  calls up the extends chain, and calls on locals, parameters, members and X++ globals whose
  type the code names. It follows callees `--depth` levels (1 to 5, default 2).
- Callers come from the same source search as `find references`, `--caller-depth` levels
  (1 to 3, default 1), each with its matching lines. `--model` and `--all-models` set the scope.
- Calls on a receiver of unknown type (`resolved: false`) and methods the index does not declare
  (`declared: false`, kernel) are shown and not followed. Recursion is marked. `--limit` caps the
  nodes (default 200).

### Added — TST001, TST002, TST003 and RPT103 from the MCP server

- `validate xpp` reports the SysTest shapes that build cleanly and test nothing: a call to
  `assertExpectedException`, which X++ does not have (**TST001**, error), a class with
  `[SysTestMethod]` methods that extends nothing, so the runner finds no test (**TST002**, error),
  and a `[SysTestMethod]` method with no `assert…()`, `fail()` or `parmExceptionExpected`
  (**TST003**, warning). TST002 asks for any `extends`, because most test classes reach
  `SysTestCase` through a base of their own. Names inside strings and comments fire nothing.
- `validate xpp` warns **RPT103** on a report parameter whose `UserVisibility`
  is not `Visible` (the default), `Hidden` or `Internal` (AxReport XML). The report does not load with
  any other value, which **XML008** reports as an error too.
- Ported from the upstream MCP server's `validate_code` rules of the same ids. The four are on
  the `XppRuleSources` pending list.

### Added — `lint --category label-is-text`

- A new file-based lint category, **`label-is-text`** (error): a `Label`, `HelpText` or `Caption`
  property, or a form control's `Text`, whose value is plain text and not a label id. xppbp
  reports it as `BPErrorLabelIsText` or `BPErrorHelpIsText`, and users of another language see
  the text untranslated. It reads every AOT file of the models in scope except reports (their
  values are RDL expressions such as `=Labels!@SYS123`), label files and resources. A finding on
  a field or control is named `Object.Element`, so `--object` keeps it with its object.
- Measured on three shipped models (ApplicationFoundation, ApplicationPlatform, FleetManagement):
  about 2% of field labels and 12% of enum value labels there are text. xppbp reports the field
  labels, but it does not read the labels of enum values, submenus and menu items, so a finding there names
  no moniker. Lint runs on custom models by default.
- `lint --object` and `--changed` keep the findings on the fields and controls of an extension
  object (`CustTable.Fleet.Field`), whose own name has a dot.
- The rule counts are gone from the lint headings in `ARCHITECTURE.md`, `CAPABILITIES.md` and the
  best-practice skill. Each new rule had to change them, and they had drifted apart.

### Added — lint the pipeline's OperationalDomain and SubscriberAccessLevel rules

- Two file-based lint categories, **`operational-domain-property`** and
  **`subscriber-access-level-property`** (warning), reproduce the eight `BPCheckTable…` and
  `BPCheckMenuItem…` `OperationalDomainProperty` / `SubscriberAccessLevelProperty` rules. The BP
  extensions of the newer build packages an Azure DevOps build pipeline restores report them. The
  xppbp of a development environment on an older platform has no such rule, so a clean local
  `bp check` met them first in the pull request build. Each finding names the moniker, the
  pipeline's message and the `modify property` call that sets the value.
- Tables: both properties set, `OperationalDomain` Local for TempDB, InMemory and Staging tables
  (with No Access). A missing domain names the expected one, Company or Shared from
  `SaveDataPerCompany`. A regular table that states another domain is not judged: about 220
  shipped framework and DMF tables state Local on purpose. A table that extends another is skipped.
- Menu items: both set, an Action item on a class No Access, a Display item on a class
  some right, and a Display item on a form whose data source tables are all Local (read through
  the index) Local with No Access.
- The BP moniker catalog knows the eight monikers when the captured install lacks them, so
  `bp-moniker` lookups and suppressions of them are not refused. An empty catalog stays empty.
- Ported from the upstream MCP server's `bpPipelineParity` rules.

### Added — `lint --baseline`, new findings only

- `lint --write-baseline <PATH>` writes every finding of the run to a baseline file. `lint
  --baseline <PATH>` then reports only the findings the file does not hold, in the sections and
  in SARIF output, so a gate can run on a model that already has findings. A finding is matched by
  category, target and text with line numbers left out, and matching counts, so a second identical
  finding is new. The answer's `baseline` block gives `known` and `notFound` (fixed or moved).
- A missing file, a file that is not a baseline and a baseline of another command are refused
  with `BAD_INPUT`. Read as empty, they would report every finding as new.
- The file format lives in Core (`FindingBaseline`), so other commands can keep their baselines the same way.

### Added — rule packs set built-in severities, and `validate xpp` reads them

- A rule pack's `overrides` set the severity of a built-in lint category or a `validate xpp` rule
  id (`note`, `warning` or `error`), so a team can treat `today-usage` or SEL001 as an error. Lint
  sections, `--list-rules` and SARIF report the team's level and name the pack in
  `severitySetIn`. An unknown rule, a pack rule id and a rule set in two packs are refused.
- `validate xpp` (CLI and the MCP `validate` tool, mode `xpp`) loads the packs as lint does. The
  overrides set its violations' severity, and the pack rules of the document's kind run: an AOT
  document by its root kind, each method with its line, and plain X++ by the `source` rules of
  kind `AxClass`. A bad pack is refused with `BAD_INPUT`, as in lint. Before, a team rule ran
  only in lint, after the file was written.

### Added — `modify add-bp-suppression`, `remove-bp-suppression` and stale suppressions

- `modify add-bp-suppression <MODEL> <MONIKER> --path <URI> --justification <TEXT>` writes the
  `<Diagnostic>` that `bp-moniker suppress` only rendered, into the custom model's
  `AxIgnoreDiagnosticList/<Model>_BPSuppressions.xml`. It creates the file in the shipped shape
  when there is none and leaves the rest of an existing file byte for byte. An unknown moniker,
  a missing justification, a standard model and a second copy are refused. The write is
  journaled for `undo`. `modify remove-bp-suppression` takes one out.
- `bp-moniker suppressions <MODEL> [--stale]` (MCP `get_knowledge` `kind=bp-moniker`
  `action=suppressions`) lists a model's suppressions and marks the stale ones: the object or
  method is in no model any more, no rule set declares the best-practice moniker, the path is not
  a `dynamics://` URI, or the same moniker, path and message come twice. On a recent install it
  finds 0 of 19 in FleetManagement, 55 of 2,046 in ApplicationPlatform and 418 of 3,725 in
  ApplicationFoundation, objects and methods that were removed and kept their suppressions.

### Added — `find menu-placement`: where a menu item sits in the navigation

- `d365fo find menu-placement <NAME>` (MCP `search type=menu-placement`) reads every `AxMenu` and
  `AxMenuExtension` under the metadata roots, merges the extensions, and reports each menu that
  holds the menu item: the sub-menu path, whether a chain of menu references reaches it from
  `MainMenu`, and the labelled navigation routes (`Accounts receivable > Customers > ...`).
- An object name places every menu item that opens it. An empty answer carries a hint, since the
  item may be reached from a tile, a button or code.
- An extension that will not merge is left out and named in a warning. The rest are added back in
  rounds, so an extension placed after an element a sibling extension adds still merges.
- `AotMetadataReader.ListMetadataFiles` lists the files of one `Ax*` folder across the metadata
  roots, the first root winning.

### Added — `analyze extension-health`: a model's extensions checked after an update

- `d365fo analyze extension-health --model <MODEL>` (MCP `analyze mode=extension-health`) checks
  the model's chain-of-command wrappers, event handlers and object extensions against the objects
  they extend: target, data source, method or delegate gone, now `[Hookable(false)]`,
  `[Wrappable(false)]`, private, final or `[SysObsolete]`, signature changed, and table extension
  fields the base table now declares. Errors sort first.
- A wrapper is a method that calls `next` on its own name, so new methods in an extension class are
  not checked. Rules follow Microsoft's "Method wrapping and Chain of Command" page.
- Names match without case, kernel types are never reported missing, and missing targets are
  warnings when the model depends on a model the index does not hold, or when its references cannot
  be read. They come from the package's descriptor, since `index extract` records no model
  dependencies. What cannot be judged is listed under `unverified`. On a current platform,
  ApplicationPlatform, ApplicationFoundation and ApplicationCommon report no findings.
- Delegate subscriptions are read from the `[SubscribesTo]` attribute, because the index's
  `EventSubscribers.SourceMember` holds the class name for `delegateStr(Class, name)`.

### Added — generate KPI

- `d365fo generate kpi <NAME> --measurement <M> --measure-group <G> --measure <X>` with
  `--goal <number>` or `--goal-measure <Y>` writes an `AxKPI` in the shape the shipped KPIs have:
  value and goal ranges (`<Dimension>:<Attribute>=<value>` or `:<offset>`), trends, scoring
  pattern, thresholds and refresh frequency, checked against the `AxKPI` contract. The kind is
  registered (`AxKPI`, provider collection `KPIs`). MCP: `generate_object` with `objectType=kpi`.
  Eval case `L2-kpi-basic`.
- The analytics knowledge named a `CloserIsBetter` scoring pattern. The enum value is
  `CloserToGoalIsBetter`.

### Added — generate aggregate measurement and aggregate dimension

- `d365fo generate aggregate-measurement <NAME> --measure-group <Group>:<Table> --measure
  <Group>:<Measure>:<Field>[:<Aggregate>] --dimension
  <Group>:<Dimension>:<AggregateDimension>:<Attribute>:<DimensionField>=<GroupField>` writes an
  `AxAggregateMeasurement` in the shape the shipped measurements have.
- `d365fo generate aggregate-dimension <NAME> --table <T> --attribute <Name>:<Field>[:key]` writes
  an `AxAggregateDimension` with one key attribute.
- Both kinds are registered (V2 contract namespace). MCP: `generate_object` with
  `objectType=aggregate-measurement` or `aggregate-dimension`. Eval cases
  `L2-aggregate-measurement-basic` and `L2-aggregate-dimension-basic`.
- The analytics knowledge said a measure without `DefaultAggregate` is a `Sum`. It is a `Count`,
  the default the metadata assembly declares.

### Added — generate license code and macro dictionary

- `d365fo generate license-code <NAME> --certificate <Resource>` (or `--public-key <number>`)
  writes an `AxLicenseCode` with `--label`, `--group`, `--package`, `--type` and up to five
  `--prerequisite` codes, checked against the contract enums. The security-modeling topic shows
  the ISV chain: certificate resource, license code, configuration key.
- `d365fo generate macro-dictionary <NAME> --define <Name>=<Value>` writes an
  `AxMacroDictionary` whose `Source` holds the `#define` lines.
- Both kinds are registered. MCP: `generate_object` with `objectType=license-code` or
  `macro-dictionary`. Eval cases `L1-license-code-basic` and `L1-macro-dictionary-basic`.

### Fixed — `find refs` says when it cut the answer, and `-l 0` returns everything

- The method-body search read at most 1,000 rows from `MethodSourceFts` and then answered
  `truncated: false`, because the hits never reached the limit. On a large installation standard
  methods filled those rows, and an answer with a fraction of the custom callers looked complete.
  The search now reads the index page by page until the limit is met, and `truncated` is true only
  when more hits were there.
- Custom models (`Models.IsCustom` or `D365FO_CUSTOM_MODELS`) are searched first, from the index
  and from disk, so a cut answer keeps the code you own.
- `find refs -l 0` and `find_references` with `limit: 0` return every hit. They used to fall back
  to the default of 200.
- A cut answer carries a warning that names `--limit 0`. `analyze`, the rename reference list and
  the MCP `find_references` share the search and get the same fix. No reindex is needed.

### Added — `find refs` reads data entity, view and map methods

- Method bodies of data entities, views and maps go into `MethodSourceFts` with
  `index extract --index-source`, and the disk scan reads those files too. An entity that writes
  or sends the searched field used to be missing from the answer.
- `find refs --kind` and `find_references` `kind` accept `dataentity`, `view` and `map`. A hit's
  `kind` is `DataEntity`, `View` or `Map`.
- **Re-extract needed** to answer these kinds from the index:
  `d365fo index refresh --model <Model> --force --index-source`. Until then a source-indexed model
  is read from the index for classes, tables and forms and from disk for its data entities, views
  and maps (the new `SourceIndexLevel.WithEntitiesAndViews`, 3, tells the two apart). No schema change.

### Fixed — `modify` keeps what an existing extension holds

- `modify add-field --kind entity` into a data entity extension that already existed replaced the
  file: its data sources, field mappings and field modifications were gone, a second call dropped the
  field the first one added, and both answered `ok: true`. Whether an extension exists was read from
  the index, which did not hold data entity extensions and lagged every write
  until the next refresh. Every `modify` that writes to an extension now reads it from the metadata
  provider first and creates one only when the provider has none.
- A file on disk that the provider cannot read is refused (`ALREADY_EXISTS`) instead of written over.
- An extension of that name in another model is refused, or changed where it is when that model is
  a custom one and no `--extension-model` was given. It used to be copied into the target model.
- The default suffix no longer comes from an extension in a Microsoft or ISV model.
- `find extensions --kind` accepts `entity`.

### Fixed — scaffolds that compiled wrong or not at all

- `generate event-handler` wrote `XppPrePostArgs` for every source. A handler now takes what its event
  passes: `(Common, DataEventArgs)` for a table, `(xFormRun, FormEventArgs)` for a form,
  `(FormDataSource, FormDataSourceEventArgs)` for a form data source, and the delegate's own parameters
  for a class. `DELEGATE_SIGNATURE_UNKNOWN` warns when the delegate cannot be read. An unknown
  `--source-kind` is refused; it used to produce an attribute that does not exist.
- `modify add-field` writes `EnumType` next to an enum EDT, as Visual Studio and `generate table` do.
  Without it the next save in the designer changed the file.

### Changed — `generate table` does not guess a unique key without a pattern

- Without `--pattern` and `--primary-key` the mandatory fields, or the first field, became the unique
  alternate key. For the lines of something that is the header's id, and the second line failed with a
  duplicate key. No unique index and no `find()`/`exist()` are written now, and `NO_ALTERNATE_KEY` says
  how to name the key. With `--pattern` nothing changes.

### Changed — clearer refusals, one set of kind names, methods in search

- `modify add-delete-action` and `remove-delete-action` refuse a table extension at once and name the
  alternatives. The platform's table extension has no delete actions, so the command failed later, with
  "table not found" or after an empty extension had been made for it.
- `data-entity-extension`, `privilege`, `duty`, `role` and their `-extension` forms are accepted wherever
  a kind is, in `delete`, `project add`/`remove` and `modify` alike.
- `d365fo delete <NAME> --kind …` works; only `--name` did, and the error did not say so.
- `search method <NAME>` (`search any --kind method`, MCP `type=method`) finds class and table methods. A
  search over every kind that finds nothing says when a method has the name.

### Changed — the doc-comment rule covers every method and every tag

- Rule 7 of the rule canon asked for a `/// <summary>` on public and protected members only, so agents
  wrote methods without `<param>` and `<returns>`, and private methods without any comment. It now asks
  for a `<summary>`, a `<param>` per parameter and a `<returns>` on every non-void method, private ones
  included, in the layout of the surrounding code. `BPXmlDocParameterNotDescribed` and
  `BPXmlDocNoReturns` are named next to it, and the documented methods in the skill examples follow it.
- `lint --category doc-comment-missing` is unchanged: it reports public and protected methods, and
  checks for the `<summary>` only.

### Fixed — generated X++ methods document their parameters and return value

- `d365fo generate` wrote methods with a `/// <summary>` at most, and most of them with no comment
  at all, so xppbp reported `BPXmlDocNoDocumentationComments`, `BPXmlDocParameterNotDescribed` and
  `BPXmlDocNoReturns` on code the tool had just written, and an agent that followed the scaffold
  left the same gap in its own methods. Every generated method, private ones included, now has a
  summary, a `<param>` for each parameter and a `<returns>` unless it is `void`: Chain of Command
  wrappers, `find`/`exist`/`findRecId`, event handlers, form data source and control methods,
  business events, custom services, SysOperation, RunBase, SysTest, reports and report
  extensions, number sequences, workflows and migration scripts.
- A test runs every scaffolder that writes X++ and reads every eval golden, and fails when a method
  misses one of these tags or carries one it should not.

### Added — `modify data-source-field-property`

- `modify data-source-field-property <FORM> <DATASOURCE> <FIELD> <PROPERTY> --value <V>` sets
  `AllowEdit`, `Enabled`, `Mandatory`, `Visible`, `Skip` or `AllowAdd` on one field of a form
  datasource. No `modify` operation reached these, so an agent asked for such a property wrote X++ in
  `init()` instead. Also a `modify batch` step and `modify_object` `action=data-source-field-property`.
- In a form extension it works for a datasource the extension adds. A field of a base-form datasource
  is refused with the alternative: the platform matches an extension's `DataSourceModifications` by
  datasource name and has none for a field, so writing one would fail the build.
- The form and extension skills now say to set a requested property as metadata, and to ask before
  replacing it with X++ when no command can set it.

### Added — `modify control-property` changes a base form's control from a form extension

- Hiding or relabelling a standard control is the most common form extension change, and
  `control-property` refused it: only controls the extension itself added could be changed, and the
  hint sent the user to Visual Studio. It now writes an `AxExtensionModification` to the extension's
  `ControlModifications`, in the shape of the extensions Microsoft ships, and updates a
  modification that is already there instead of adding a second one. The CLI, `modify batch` and
  MCP `modify_object` all do it.
- The control has to be on the base form. The property has to be one the platform merges
  (`Visible`, `Enabled`, `AllowEdit`, `Label`, `Caption`, `Text`, …): it ignores a modification of
  any other property without an error, so the change would build and do nothing. Such a property is
  refused with the list for that control type.

### Added — a recorded source for each validator rule

- `XppRuleSources` names the evidence each `validate xpp` rule rests on: a Microsoft Learn page, an
  xppbp moniker (checked against the shipped `bp-monikers.json`), the compiler catalog in
  `compiler-facts.json`, or a compile probe with its compiler version and date. This first step
  records SEL001, SEL004, BP001, BP003, ATTR002 and XML001 (BP monikers) and FN001, FN002 and KW001
  (compiler catalog). The other rules are on an explicit pending list, to be filled one rule
  family at a time.
- A test fails when a rule id appears in the validation sources with neither a source nor a
  place on the pending list, so a new rule has to say where it comes from.

### Changed — `labels audit` reads the model's label uses from the index

- `labels audit --model` read and parsed every XML file of the model on each run (1,600+ files on a
  large ISV model). A source-indexed model's extract now records the label tokens each file uses,
  with the file's size and write time, and the audit opens only the files that changed since. The
  findings are the same as a full read, checked on the fixture model and on a 1,800-file model.
  `scanned.usesFrom` says how many files came from the index and how many from disk, and why.
  `--base` and `--all-models` are unchanged.
- **Index schema v28** (tables `LabelUseFiles`, `LabelUses`). The migration marks every
  source-indexed model for re-extract, so the next `d365fo index refresh` records its uses. Until
  then the audit reads the files from disk, as before.

### Added — relative source paths in list answers, opt-in

- `--relative-paths` on the search and find commands whose hits carry a file (`search class`,
  `table`, `query`, `view`, `entity`, `report`, `service`, `workflow`, `business-event`,
  `security-policy`, `tile`, `workspace`, `find extensions`, `find refs` / `find references`,
  `find batch-jobs`, `find object`) makes each hit's `sourcePath` (or file `path`) relative to its
  packages root and lists the root(s) once in `data.sourceRoots`. With more than one root, each
  hit says which in `sourceRoot`. Every hit used to repeat the same 60 to 80 character root: on a
  real index a 50-hit `search query` shrinks from 12.9 KB to 8.3 KB, and a `search class` that
  spans the packages folder and a custom metadata folder from 16.2 KB to 12.6 KB.
- MCP `search`, `find_references` and `extension_info` take `relativePaths`, and
  `D365FO_RELATIVE_PATHS=1` makes it the default for those tools and commands, so an MCP host
  turns it on once in its config. `relativePaths: false` asks for absolute paths in one call.
- Off by default, so no existing consumer sees a change. `get` answers stay absolute. A path
  that does not have the `<root>\<Package>\<Model>\<AxFolder>\…` shape is left absolute.

### Changed — `generate_object` and `modify_object` parameters are fetched, not injected

- The two descriptions carried every objectType's and every action's options, value formats and
  caveats: 12 427 characters a host injects on every turn, whether the turn writes anything or not.
  They now name every objectType and action and point at
  `get_knowledge(kind=tool, topic=generate_object|modify_object, section=<objectType|action>)`, which
  returns that kind's parameters plus the rules every call shares. The full `tools/list` dropped from
  58 727 to 48 721 characters. With the types, actions and options this release adds it is 57 900
  (about 16 100 tokens at the 3.6 divisor TOKEN_ECONOMICS uses). Nothing was dropped on the way: the reference also explains the schema properties the old
  descriptions never mentioned (`datasetAccessor`, `keys`, `existName`, `extensionModel`, …), and
  `ToolReferenceTests` fails if an objectType, an action or a schema property stops being reachable.
- `MCP_TOOLSETS` that includes either tool now also enables `get_knowledge`, so `author` alone is
  not a server whose write tools point at a reference it does not serve.

### Added — `modify rename` takes tables, EDTs and base enums

- `d365fo modify rename <class|table|edt|enum> <Old> <New>` renames an object of a custom model
  through the metadata provider: it is created under the new name and the old one is deleted.
  Before, only a class could be renamed and every other kind was sent to Visual Studio. The
  object's own references go with it: its `<Name>`, every use of the old name in its X++ outside
  strings and comments (a table's `find()` and `exist()`, `select ... from Old`, `Old::`), and
  for a table the relations and cascading delete actions that point at itself. Field groups and
  indexes name fields, not the table, so they stay as they are.
- Other objects are not changed. They are listed: `references` (relations, data sources, field
  EDTs and enums, menu items, extensions, everything the structural where-used reads) and, new
  for classes too, `codeReferences` (the methods whose X++ names the old object, first 50,
  `codeReferencesTruncated` when cut). A table rename warns that the next database
  synchronization creates the new table empty.
- `--project` now goes into the journal: the old entry is replaced by the new one, and
  `undo --steps 2` puts the object and the project entry back.
- Refused before anything is written: an object of a model outside `D365FO_CUSTOM_MODELS` (the
  hint says how to add one you own), a new name the index or the provider already has, an
  extension (its name says which object it extends: create a new extension instead), and every
  other kind. Forms, data entities, views, queries, menu items and security objects are also
  named by data sources, staging tables, public names and privileges, which a rename of the one
  object cannot follow. MCP: `modify_method` `action=rename` takes the same four kinds.

### Changed — `docs/BACKLOG.md` reviewed against 0.6.0

- The first section listed ten AOT families with no generator. All ten have one now
  (`configuration-key`, `workflow-category`, `menu`, `tile`, `form-part`, `resource`,
  `label-file`, `extension Map`, `aggregate-entity`, `composite-entity`), and `eval coverage`
  reports 84 of 84 leaves complete. The section says so and names the command for each family.
- The L4 section quoted 60 of 60 compiled goldens. The committed build record has 71 of 71, and the
  corpus holds 72: the newest case has not been through `eval verify-build`. It also notes that
  `test run` now drives the runner, which the eval loop still does not call.
- The `oracle sweep` warning count is marked as the last recorded run, older than BP007 and XML015.
- The "Not planned" rows were checked against the code and stand unchanged.

### Fixed — the Claude installer script removes the topics it no longer ships

- `scripts/Install-D365FoClaudeSkills.ps1` now keeps the same record as `d365fo skills install`
  (`.claude/skills/.d365fo-cli-skills.json`, `{ Version, Files }`) and, on the next run, removes the
  recorded `SKILL.md` files of topics this version no longer has, with their folders when empty.
  A renamed topic no longer stays behind as a second, outdated skill. Skills it never recorded are
  never touched, and a record entry that points outside `.claude/skills` is ignored. Either
  installer can take over from the other. Works in Windows PowerShell 5.1 and PowerShell 7.

### Added — X++ language knowledge from the refreshed language reference

New sections in existing topics, each citing its Microsoft Learn page. Where the reference and a
run-time probe in a UDE disagree, the topic follows the probe and states both.

- `xpp-class-and-method-rules`: **attribute classes** (extend `SysAttribute`, literal-only
  constructor arguments, the constructor runs only on reflection, the optional `Attribute`
  suffix, reading attributes through `DictClass` / `DictMethod`, no API lists attributed
  elements) and **static members** (static fields are per session, `static void TypeNew()` runs
  once per session, a static singleton is not an AOS-wide cache).
- `event-handler-authoring`: **declaring and raising a delegate** (void, empty body, raised only
  by its own class, `+=` subscribers run in the order added, `[SubscribesTo]` order is not
  defined, `-=` cannot remove an attribute subscription).
- `transactions-and-concurrency`: **throwing, rethrowing, retry and time-outs** (`throw
  error()` versus a bare `throw Exception::Error` that writes nothing to the Infolog, `throw;`
  rethrow, CLR exceptions, `retry` needs a guard and erases the Infolog messages since the `try`
  began, which catches run inside a transaction, SQL time-outs and retrying
  `Exception::Timeout`).
- `xpp-runtime-types`: **.NET generics and index bases** (generic types usable but not
  declarable, `List<real>` works at run time although the reference says it does not, no
  generic method calls, X++ arrays and containers 1-based against 0-based .NET arrays,
  `conPeek(c, 0)` returns an empty value silently, `a[0] = x` clears the array).
- `system-objects`: **casting table buffers** (test with `is` before `as`, because the reference
  and the probe disagree on what an invalid `as` between table types returns).
- `performance-and-caching`: a static field is not a cross-session cache.

### Added — `review branch`: is this branch complete?

- `d365fo review branch --base <rev> [--model M] [--projects <dir|sln>] [--limit n]` (MCP
  `get_workspace_info` with `review=branch`) answers in one envelope what took five commands:
  `analyze impact --git`, `security coverage --changed`, `labels audit --base`, `verify --projects`
  and `lint` on the changed objects, each over what the branch changed since its merge base with
  `base`, working tree and untracked files included. One section per check with its own `ok`,
  counts and warnings, and an overall `ready` with the `blocking` items.
- What blocks: an added menu item or public entity no privilege grants, a changed entry point no
  role reaches, a label key added or removed in some languages only, a label a changed object uses
  that no file defines (with an index), a project entry whose file is gone, and a changed object no
  project lists. The sync level, dependents, tests, new BP suppressions, old label debt and lint
  findings are reported and do not block. A check that cannot run (no index, no project found) is
  listed in `skipped` rather than passed, and the exit code is 2 when the branch is not ready.

### Added — `review diff --metadata` round-trips the changed files through the metadata provider

- `d365fo review diff --metadata` (MCP `get_workspace_info` with `changes=true, metadata=true`)
  hands every changed AOT file of the diff to the same check as `validate metadata` and reports,
  per file, the members the provider dropped on read as `METADATA_ROUNDTRIP` errors. Microsoft's
  metadata reader is forward-only: a member written after one it reads later is silently lost and
  the build stays clean. XML015 can only cover a late AxTable `OperationalDomain` offline, because
  shipped files write other members late, so a late table `Label` passed the review unnoticed.
  The check needs the bridge. Without it the output carries `metadata.skipped: true` with the
  reason and the fix, never a silent pass. A file the provider read back is no longer listed in
  `notInspected`.

### Added — `suppress-unknown-label`: a method suppression that hides missing labels

- **`lint --category suppress-unknown-label`** (warning, also in the MCP `lint` tool) reports a
  method-level `[SuppressBPWarning('BPErrorUnknownLabel', …)]` or
  `[SuppressBPWarning('BPUnusedStrFmtArgument', …)]` on a method that also uses a label that does
  not resolve in the index, or a label of the model's own label file. The attribute is right for a
  label of another package, which xppbp cannot read, but it hides every unknown label of the method,
  so a label of the model's own that was never created builds clean and users see the raw label id.
- A method whose labels all come from another label file and resolve is the intended use and is
  not reported. The model's own label files are read from its `AxLabelFile` folder.
- The finding lists the labels that do not resolve, those of the model's own label file and those
  of another, and gives the fix: create the label, or suppress only the other package's label in
  the model's best practice suppressions (Edit Best Practice Suppressions in Visual Studio).
- Over the standard models 17 methods carry such an attribute and one is reported, a method that
  uses a label the index does not have. The other 16 use labels of other packages that resolve.
- `lint` without `--category` (and the MCP `lint` tool without `categories`) runs it, reading the
  model's `AxClass`, `AxTable`, `AxForm`, `AxMap`, `AxView` and `AxDataEntityView` files.

### Added — `jobject-add-anytype`: anytype values passed to a Newtonsoft `JObject`

- **`lint --category jobject-add-anytype`** (warning, also in the MCP `lint` tool) reports an
  anytype value passed straight to `JObject.Add(name, value)`, or to `set_Item` on a `JObject` or
  `JArray`, such as `obj.Add('id', conPeek(ids, i))`. Those parameters are typed `JToken`. The
  compiler converts a typed `str` or `int` to a `JValue` but passes an anytype through, so the call
  builds clean and fails at run time with "Unable to cast object of type 'System.String' to type
  'Newtonsoft.Json.Linq.JToken'". The fix is a typed local: `str id = conPeek(ids, i); obj.Add('id', id);`.
- Anytype here means the whole argument is `conPeek(…)`, `current()`, `currentKey()` or
  `currentValue()` on a declared `SetEnumerator`, `MapEnumerator` or `ListEnumerator`, `value()` or
  `key()` on a declared iterator, or a local declared `anytype`. The receiver must be declared
  `JObject` or `JArray` in the method or its class, so `Set.add(conPeek(…))` stays silent.
- `JArray.Add(value)` is not reported: it also takes `object` and wraps the value. Three shipped
  methods pass an enumerator's `current()` to it. Over the 319 standard files that name `JObject`
  or `JArray` the rule reports nothing.
- `lint` without `--category` (and the MCP `lint` tool without `categories`) runs it, reading the
  model's `AxClass`, `AxTable`, `AxForm`, `AxMap`, `AxView` and `AxDataEntityView` files.

### Added — team rule packs for `lint`

- `lint` and the MCP `lint` tool load extra rules from `.d365fo/rules/*.json` (the nearest such
  folder above the current folder and above `D365FO_WORKSPACE_PATH`) and from the files or
  folders in the new setting `D365FO_LINT_RULES_PATH` (#382). Teams kept their own checks as
  scripts beside the CLI, so they were missing from lint, SARIF and the MCP tool, and agents never
  saw them.
- Two declarative shapes, so a pack runs no code: an `element` path of an AOT kind that is
  required, forbidden, or equal or not equal to a value, and a `source` regular expression over
  method source (comments removed) with an optional `requires` expression for the same method.
  Every match has a 1 second timeout, and a method it times out on is named in `warnings`.
  The format is in `docs/lint-rule-pack.schema.json`.
- A rule id is `<team-prefix>/<name>`. A prefix that is `d365fo` or a built-in category, and an id
  two packs share, are refused. A pack that is not valid JSON, has an unknown property, an unknown
  kind or a regular expression that does not compile fails the run with `BAD_INPUT` naming the file,
  rather than being skipped and read as clean.
- Pack rules run where lint runs (custom models by default, `--model`, `--object`, `--changed`,
  `--limit`), after the built-in categories. Their sections name the `pack` file, `severity` and
  `fix`, and SARIF output carries them with `properties.pack`.
- `lint --list-rules` (MCP `listRules: true`) lists the built-in and pack rules with their origin.

### Changed — `generate table` no longer clusters on the primary key

- `generate table` wrote `<ClusteredIndex>PrimaryIdx</ClusteredIndex>` on every table with an
  index, so `--primary-key` also made the key the clustered index, without a word. The comment
  said standard models do this; 69% of the 18,535 shipped tables leave `ClusteredIndex` unset
  and are clustered on RecId. Now it is left unset unless you pass `--clustered-index <Index>`
  (`PrimaryIdx` or an `--index` name; an unknown name is refused with the table's indexes).
- The output has an `indexes` block: the alternate key and its fields, and what the table is
  clustered on, its primary index and its replacement key.
- `validate` warns **TBL002** when `ClusteredIndex` names an index whose first field is a GUID:
  rows land at random places, so inserts split pages. 37 shipped tables do this.

### Added — COL002: changing a collection while enumerating it

- `validate xpp` warns **COL002** when a loop `while (en.moveNext())` calls `add` or `remove` on
  the collection `en` enumerates (`en = coll.getEnumerator()` or `new SetEnumerator(coll)` and its
  siblings, in the same method). The enumerator then skips or repeats elements, or `moveNext()`
  fails. Collect the changes and apply them after the loop.
- Narrow on purpose: `Map.insert` (replacing the current key's value) and `List.addEnd` /
  `addStart` are not reported, because shipped code does both on purpose. A loop that assigns
  the collection variable again, and iterators (`more()` / `next()`), are left alone.
- The runtime-types skill names the rule.

### Added — SEL018: direct SQL built from values

- `validate xpp` warns **SEL018** when the SQL text passed to `executeQuery` / `executeUpdate`
  is built with `+` or `strFmt` from anything but literals and macros: inline, or in a local the
  same method assigns (`=`, `+=`) before the call. The statement runs as written, so a value that
  can come from a user is a SQL injection. Pass values with `executeQueryWithParameters` /
  `executeUpdateWithParameters`.
- A warning: shipped code builds statements from AOT names (`tableId2Name`, `SqlDictionary`),
  which the rule cannot tell from user input. A call with no argument (a form data source's
  `executeQuery()`), the `…WithParameters` methods and a call that passes its parameters as a
  second argument (`SysRunSQLManager.executeUpdate(sql, params)`) are not this pattern. SEL002
  (`forceLiterals`) covers the select-statement side.
- The database-queries skill names the rule.

### Added — OP002: C operators X++ does not have

- `validate xpp` reports **OP002** (error) for two operator habits from C that do not compile
  (compile probes, xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
  - `a % b` and `x %= y` (xppc: *"Invalid token '%'"*). The remainder is `mod`, integer division
    `div`; both compile.
  - `++` / `--` used as a value: `x = i++`, `f(i--)`, `a[i++]`, `while (i++ < n)`. They are
    statements (`i++;`) and the iterator of a `for` header, which are not reported.
- Macro bodies, `#` directive lines, comments and string literals are not read.
- The statement and type rules skill names the rule.

### Added — VAR001: local declarations xppc rejects

- `validate xpp` reports **VAR001** (error) for three declarations that do not compile (compile
  probes, xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
  - `var x;` with no value: `var` takes its type from the value.
  - a `const` initialised by a method call (`this.f()`, `X::f()`). Predefined functions are not
    reported (shipped code initialises a const with `conNull()`), nor are the compile-time
    intrinsics (`tableNum`, `classStr`, …).
  - a name declared again in a nested block of the same method when an enclosing block declared
    it before (xppc: *"would give a different meaning to 'i'"*). Sibling blocks, a `for (int k …)`
    loop variable and a local that shadows a class member are not reported.
- BP007 says where a local belongs; VAR001 says whether the declaration compiles. The class and
  method rules skill names it.

### Added — TYP001, TYP003: type mistakes xppc rejects

- `validate xpp` reports two type mistakes that do not compile (compile probes, xppc
  7.0.8358.21, platform 10.0.2919.42, December 2026). Both judge only locals and parameters the
  method itself declares, and skip a name declared twice with different types:
  - **TYP001** (error): `utcdatetime + int` or `utcdatetime - int` (use `DateTimeUtil::addDays`
    and its siblings), and `date + date`. `date + int` and `date - date` compile and are not
    reported. An EDT is not resolved, so `TransDateTime t; t + 1` is left alone.
  - **TYP003** (error): an object in a container literal or in `conIns`. Reported only for a local
    declared as a kernel class (`List`, `Map`, `Set`, `Query`, `QueryRun`, the Dict* classes, …):
    shipped code puts an instance of an application class into a container literal and compiles.
- The runtime-types skill names the rules.

### Added — SEL013, SEL014, SEL015: select shapes xppc rejects

- `validate xpp` reports three select shapes that read naturally and do not compile (compile
  probes, xppc 7.0.8358.21, platform 10.0.2919.42, December 2026):
  - **SEL013** (error): `delete_from` whose join onto the deleted table is not `exists join` /
    `notexists join` (xppc: *"Only exists or notexists joins are allowed"*). A plain join after an
    exists join belongs to that subquery and compiles, so it is not reported.
  - **SEL014** (error): a string or number literal standing alone in the field list of the select
    that feeds `insert_recordset`. Assign it to a local first.
  - **SEL015** (error): a `join` inside a select expression, `(select … T).Field`.
- The probes also rejected a select expression on a buffer variable (SEL010 already reports it)
  and one whose `where` names a field without its table. The second is not checked: a bare name
  can as well be an inherited member, and every such name in shipped code was one.
- The database-queries skill names the rules.

### Added — SEL012, SEL016, SEL017, EXC001, EXC002, TYP002, COL001, EVT003 (runtime-only defects)

- `validate xpp` gains the eight rules the upstream MCP server added for X++ that compiles cleanly
  and is wrong at run time, with the same ids, severities and detection. Upstream confirmed each
  shape twice: xppc 7.0.8358.21 accepts it, and a 10.0.2919.42 runtime misbehaves. Every finding
  ends with the Learn page that documents the rule.
  - **SEL012** (warning): `next buf` where every select of `buf` before it was `firstOnly`, which
    closes the cursor, so the loop runs once. Only a buffer declared in the same method counts.
  - **SEL016** (warning): a `while select` whose `where` tests no field of a buffer it selects. The
    condition is sent to the database once, so changing the variable inside the loop does not end
    it. Quiet on `buf.(fieldId)`, an unqualified field name, macros and nested selects.
  - **SEL017** (warning): a buffer selected `forUpdate` in one `ttsbegin`/`ttscommit` block and
    updated or deleted in a later one, which the ttsLevel check rejects. A reselect, `reread()`,
    `selectForUpdate()` or an assignment in between clears it.
  - **EXC001** (warning): `throw Exception::Error;` (or `::Info`, `::Warning`) with nothing written
    to the Infolog. Quiet inside a try or catch, after an `error(...)`/`checkFailed(...)` or a
    validate/check call, and under an `if` whose condition calls a method.
  - **EXC002** (warning): an empty catch block. A catch that holds only a comment is left alone.
  - **TYP002** (warning): `conPeek(c, 0)`. Containers are 1-based.
  - **COL001** (error): a `Map` constructed with one type. `Types::AnyType` as an element type is
    not reported (shipped code uses it hundreds of times).
  - **EVT003** (error): a delegate that is not `void`, or whose body holds code.
- `oracle sweep --warnings` over a full installation (244 756 files, 109 908 X++ blocks): the
  eight rules add no error-severity finding, and 233 warnings (EXC002 122, EXC001 105, SEL012 2,
  SEL016 2, TYP002 2, SEL017 0), the same counts the upstream sweep reports.
- The X++ skills name the rules where the trap is described (database queries, transactions and
  concurrency, event handlers, runtime types).

### Added — INT001, DOC001, SET001, OP001, SEL011 (upstream 1.16.0, 1.22.0, 1.26.0)

- `validate xpp` (and every write path that runs the same rules) gains the five static rules the
  upstream MCP server added after the 1.15.0 wave, with the same ids, severities and detection:
  - **INT001** (error): an interface method ending in `;` instead of an empty body `{ }`. xppc
    stops with *"'{' expected"* and reports misleading errors on implementors and callers. The
    existing `lint --category interface-method-no-body` finds the same mistake in AxClass files
    already on disk; INT001 catches it before the write.
  - **DOC001** (warning): a bare `&` or `<` in a `///` doc comment, which xppbp reports as
    `BPXmlDocMalformed`. A `///` inside a string literal is not read as a doc comment.
  - **SET001** (warning): `update_recordset` or `delete_from` with no `where`, which touches every
    row. A `where` after `setting` or on a joined table counts. A buffer the source shows to be
    temporary is skipped: `setTmp()`, `linkPhysicalTableInstance()`, or a type or table named with `Tmp` /
    `Temp` as a word (`TmpCustTable`, `InventSumDeltaTmp`, not `SalesQuotationTemplate`).
  - **OP001** (warning): `a || b && c` unparenthesised. `&&` and `||` have equal precedence in X++
    and evaluate left to right, so it means `(a || b) && c`, not what C# reads. `a && b || c`
    groups the same in both and is not reported. A condition written over several lines is read as
    one expression with its parenthesis depth, so an `||` inside a group opened on an earlier line
    is not paired with an `&&` outside it. A comma, `?` / `:`, and a select's `where` / `join`
    start the reading over.
  - **SEL011** (warning): `buf.update()` / `buf.delete()` on a buffer selected in the same scope
    without `forupdate`, `pessimisticlock` or `optimisticlock`, which throws at run time. Quiet on
    `selectForUpdate()`, a buffer re-assigned or inserted after the select, temp tables, buffer
    copies, `this`, and a buffer whose select it cannot see.
- The X++ skills name the rules where the trap is described (statement rules, database queries,
  best-practice rules, class and method rules).

### Fixed — X++ language rules in the knowledge corpus and rule canon

The `xpp-database-queries`, `xpp-statement-and-type-rules` and `xpp-class-and-method-rules`
topics (and their canon blocks in the agent prompt and MCP server instructions) contradicted
the compiler, the validator and the refreshed X++ reference. Corrected against xppc
7.0.8358.21 (platform 10.0.2919.42) and run-time checks:

- `in` works only on an enum field with a container variable (the canon said any primitive and
  a container literal). `order by` / `group by` precede `where` within each select or join
  clause (the canon said after the last join). New facts: outer-join `where` acts as an ON
  condition, a `while select` condition is evaluated once, `delete_from` joins only with
  exists/notexists, `insert_recordset` takes no literals, select-expression rules, what
  `doInsert`/`doUpdate`/`doDelete` skip, SQL timeouts.
- real→int and int64→int compile with a warning and truncate (not an error). Ternary may mix
  `int` and `real`. No C-style cast. Local functions can assign enclosing locals. The switch
  example used `mod(year, 4)` with case values it could never match. New: scope/shadowing,
  `default` last, fall-through without warning, `anytype` retyping, `utcdatetime` arithmetic,
  containers and objects, reserved and removed keywords, statement-level exception rules.
- `byref` exists for .NET `ref`/`out` parameters. `final` is unrelated to CoC. `this.member`
  compiles. `[ExtensionOf]` constructors, attributes on methods in one bracket (two bracket lines
  stop the model build), no same-name methods, no empty argument slots, delegate and handler
  shapes.

### Compatibility

- **Index schema v32.** The first command after the upgrade changes the index in place. Every model
  is then read again once by the next `d365fo index refresh`, which takes longer than usual. That one
  refresh covers every "reindex", "re-extract" and `index refresh --force` note in the entries above,
  for an index built by 0.6.0 or older. Until it has run, the new columns and object kinds are empty
  and lint flags are the old ones. A model indexed with `--index-source` keeps that choice.
- **The CLI and the bridge must come from the same release**, as before. Release archives, npm and
  the installers keep them together. If `D365FO_BRIDGE_PATH` points at a build of an older checkout,
  rebuild it or remove the setting.
- **No command, option, MCP tool or MCP parameter was removed.**
- **Every JSON answer carries `profile`** (`name`, `from`). A `.d365fo/settings.json` in the working
  folder or above it can now select the profile, ahead of `d365fo config use`.
- **A failure found before a command runs** (unknown command or option, profile or config error) is
  written to stdout. It was on stderr.
- **`generate table` without `--pattern` and `--primary-key`** writes no unique index and no
  `find()`/`exist()`, and warns `NO_ALTERNATE_KEY`. `ClusteredIndex` is left unset unless
  `--clustered-index` names one.
- **`find coc` rows** carry `wraps`, `targetKind` and `targetElement`, and `targetMethod` is `null`
  for an `[ExtensionOf]` class with no method.
- **`search label`** reports the fallback to `LIKE` in `warnings`, not as a first result row.
- **`test run` exits 2** when a requested class or method is not in the results.
- **Checks report more, and can stop a write or a pipeline that passed before.** `validate xpp` has
  new rules, errors among them, and now reads the X++ inside every AOT document. The reference check
  follows chains of calls. `validate name` applies the kind rules to any spelling of the kind.
  `lint` without `--category` also runs `label-is-text`, `operational-domain-property`,
  `subscriber-access-level-property`, `suppress-unknown-label` and `jobject-add-anytype`, and
  `labels audit` also runs `duplicates`. `lint --baseline` accepts the findings a model already has.
- **Several older lint rules report less**, because they were wrong: `missing-delete-action`,
  `tts-try-catch`, `insert-in-loop`, `nested-select`, `batch-no-cango`, `empty-table-method`,
  `today-usage`, `table-no-index` and `doc-comment-missing`.
- **`modify` refuses what it used to write**: a relation on a field the table does not have, an
  extension file the provider cannot read, an extension of that name in a model that is not custom,
  and enum value 255. `generate event-handler` refuses an unknown `--source-kind`.
- **The parameters of the MCP tools `generate_object` and `modify_object`** are described by
  `get_knowledge` (`kind=tool`), not in the tool descriptions. An `MCP_TOOLSETS` selection with
  either tool also enables `get_knowledge`.

## [0.6.0] - 2026-12-12

Data entities that can be built the way a model's own are (data sources, label, company context,
set-based, staging name, key handling), `find()` and `exist()` on every generated table, honest
row-level security (XDS) inspection, an index that reports what it has not indexed, a `test run`
that works on a OneBox, `skills install --personal`, BP007, and the compiler-warning backlog
cleared (101 to 0). **Index schema v27: run `d365fo index refresh` after upgrading, and rebuild the
bridge from the same revision as the CLI.** Several commands now answer differently; see
Compatibility below.

### Changed — `doctor` says how to fix a bridge pinned to an old build

- When `D365FO_BRIDGE_PATH` points at a bridge of another build than the CLI, `bridge.version` now
  names the way out: remove the setting, or rebuild that bridge from the CLI's checkout
  (`dotnet build src\D365FO.Bridge -c Release`). TROUBLESHOOTING has a row for it (#371).

### Added — `skills install --personal`

- `d365fo skills install --personal --for copilot|claude|all` writes the skills to your user
  profile (`%USERPROFILE%\.copilot\skills\d365fo-cli\`, `~/.claude/skills/`) instead of a
  repository. Copilot in Visual Studio reads the personal folder for every solution, whichever
  folder it takes as the repository root — with a D365FO solution, whose project items live
  under `PackagesLocalDirectory`, that is often not the solution folder, and a copy next to the
  `.sln` was not loaded (#345). The same manifest keeps your own personal skills untouched.
  SETUP.md and TROUBLESHOOTING.md recommend it in place of the hand-run `Copy-Item`.

### Changed — the warning gate no longer fails on NuGet advisories

- `scripts/check-build-warnings.ps1` gates on compiler and analyzer warnings only. `NU*` warnings
  (a vulnerability advisory published overnight, a restore problem) are printed in their own
  section and as a workflow annotation, but do not fail the run: they arrive with no change in
  the repository and would block unrelated pull requests.

### Added — BP007: locals in the smallest scope

- `validate xpp` warns **BP007** when a local is declared in an outer block but used only inside
  one inner block, and names that block. `modify add-method` / `modify method` and the generate
  gate report it too, because they run the same rules. Generated X++ kept declaring every local
  at the top of the method, the pre-D365FO style. The check never suggests a loop body (a value
  carried between iterations would be lost) or a `switch` body, skips a declaration whose
  initializer calls something, and counts a use in a block's header (`if (x)`) as a use outside
  the block. On 3,000 standard Foundation classes it found 4,554 such locals; every sample we
  read was a real one.
- The rule canon (`Non-negotiable X++ rules`) gains rule 14, and `xpp-class-and-method-rules`
  replaces "declare-anywhere encouraged" with the rule and a before/after example.

### Added — `generate table` writes `find()` and `exist()`

- A regular table gets static `find()` and `exist()` keyed on its alternate key (the
  `--primary-key` fields, else its mandatory fields), in the shape `generate find-methods`
  writes. Before, they took a separate `generate find-methods --apply-to` step, which was
  usually skipped, so new tables came out without them. `--no-find-methods` skips them. A
  parameter table keeps its own `find()`, and a TempDB or InMemory table gets none. MCP
  `generate_object objectType=table` writes them too. The payload lists them in `findMethods`.

### Added — data sources and field properties on data entities

- `modify add-data-source` works on a data entity: it joins `--table` into the entity's query
  under `--join-source` (default: the root data source), with `--link <field>=<relatedField>`
  (repeatable, required, each field checked against its table), `--join-mode`
  (InnerJoin by default, OuterJoin, ExistsJoin, NoExistsJoin) and `--read-only`. The kind comes
  from `--kind entity`, or from the index when an entity has the name. MCP: `modify_object`
  `action=add-data-source` with `kind` entity, `fields` for the links and `linkType` for the
  join mode.
- `modify field-property` sets properties of data entity fields (`--kind entity`, or found from the
  index). True/false is also accepted for `AutoNoYes` properties such as an entity field's
  `AllowEditOnCreate`.
- `generate entity` warns `FIELD_NOT_EDITABLE_ON_CREATE` when a mapped table field has
  `AllowEditOnCreate=No`: an OData or DMF create cannot set it through the entity.

### Added — `generate entity` fills in what a model's entities have

- `--label`. A `@File:Key` token also labels the View and Maintain privileges with
  `@File:KeyView` / `@File:KeyMaintain` when those labels exist; otherwise the privilege has no
  label and `PRIVILEGE_LABEL_MISSING` says which label to create.
- `PrimaryCompanyContext=DataAreaId` is written when the root table saves data per company (read
  from the index). `--primary-company-context <FIELD>` sets another value, `none` leaves it out,
  and `COMPANY_CONTEXT_UNKNOWN` is given when the table is not indexed.
- `--set-based` writes `SupportsSetBasedSqlOperations=Yes`.
- Without `--staging-table`, the staging table is named `<X>Staging` for `<X>Entity` when the
  `--install-to` model's entities clearly name theirs that way; otherwise `<ENTITY>Staging` as
  before. The payload says which (`stagingTable.nameSource`).
- `--overwrite` warns `OVERWRITE_DROPS` with the properties and methods the old file had and the
  new one does not, such as a `Label` set later with `modify property`.

### Fixed — `generate entity` keys, fields and relations; `modify` on entities and privileges

- `--key A,B` wrote one key field named "A B", and the build failed. Comma-separated keys are
  split, and every key is checked against the entity's fields before anything is written. A
  key derived from the table's alternate key names the entity fields, not the table fields.
- `--field` replaced `--all-fields`; it now adds to the table's fields (a field of the same name
  replaces the table's). New `--key-recid` adds `RecId1` (data field `RecId`) and keys on it, for
  a table with no unique index.
- `--relation` takes the related entity's cardinality as a sixth part
  (`…:ZeroMore:Association:ExactlyOne`), written to `RelatedDataEntityCardinality`; the help says
  which side each value is for.
- `modify property` accepts `privilege`, `duty`, `role` and `data-entity` for the security and
  entity kinds, and finds the model of an object the index does not know yet (written a moment
  ago, or a privilege) from its file, so `--model` is not needed. The help lists more kinds.
- `modify add-field` on an entity checked nothing before warning `STAGING_FIELD_MISSING`; it now
  reads the staging table (its file, else the index, case ignored) and warns only when the field
  is missing, or `STAGING_FIELD_UNCHECKED` when the table is not found.
- The property-honesty check of the `generate` commands no longer reports options left at their
  defaults, such as `--data-entity-access view` on `generate privilege` without `--data-entity`.

### Fixed — index completeness was invisible and `index cross-check` could report a misleading clean

`index cross-check` only compared its own catalogs, so a partial index still reported
`clean: true`. It now also reports an `index-coverage` gap for models on disk that were never
extracted, plus `inspected` / `notInspected` / `partial` so a limited check says what it did not
look at. `index status` gains `coverage`, a `partial-index` warning and an explanation that
`staleness.truncated` only refers to the modification-time scan cap. `index extract --model`
accepts a package name and fails with `MODEL_NOT_FOUND` when nothing matches. Staleness checks
now locate configured custom models at `<package>\<model>` depth instead of falling back to a
capped scan of the whole packages root.

### Fixed — XDS policy inspection and row-level coverage

- **`get security-policy` no longer reports the `ConstrainedTable` NoYes flag as a table name.**
  The extractor stored the flag (`Yes`) in the table column and read non-existent members
  (`IsEnabled`, `IsMandatory`). It now captures `PrimaryTable`, the flag, `Operation`
  (`Select`/`AllOperations`), `Enabled`, `ContextType` with `RoleName`/`ContextString`,
  `UseNotExistJoin` and the recursive constrained-table/relation tree.
- **The read prefers the bridge** (`readSecurityPolicy`, provider-effective values), like class/table/form
  inspection, and falls back to the index. The result carries `source` (`bridge`/`index`),
  `evidence` (`Complete`/`Partial`/`Legacy`) and an `unspecified` list; a member the source did not
  state is reported as undetermined, never defaulted to "not enforced".
- **`security coverage` finds constrained primary and child tables.** Each policy reports
  `appliesAs` (`Primary`/`Constrained`/`Traversed`/`Referenced`) and `inForce`. `NotConstrained` is
  returned only when the index evidence is complete; legacy rows or unstated flags give `Unknown`.
- **Schema v27** adds the policy columns and the `SecurityPolicyConstrainedTables` table, and clears the
  fingerprint of models that own legacy policy rows so the next `index refresh` re-extracts them.

### Fixed — `generate … --overwrite` leaves no `.bak` in the model folder

- Regenerating three entities with `--overwrite` left `<file>.xml.bak` beside each entity and
  privilege (nine files) in the version-controlled model folder, where they show up as
  candidate adds. The shared scaffold writer already journals the pre-image, so the `.bak`
  (the swap's rollback copy) is now deleted once the journal entry is written; `d365fo undo`
  is the way back. When the journal cannot be written, the `.bak` stays and the result names
  it. The review skill no longer says that `.bak` files are kept.

### Fixed — `test run` finds and drives the SysTest runner on a OneBox

- `test run` started a bare `SysTestConsole.exe`, which is not on a OneBox: the runner there is
  `PackagesLocalDirectory\bin\SysTestConsole.17.0.exe`. It is now found from `--runner`,
  `D365FO_SYSTESTCONSOLE_PATH`, the packages and OneBox bin folders (also by its versioned
  name), then PATH.
- Every run failed: without `/unattended` the runner prints "Press any key to continue" and
  calls `Console.ReadKey`, which throws when its input is redirected. `/unattended` is now
  always passed (and dropped again for a runner that does not know it).
- The shipped runner `.config` does not work as it is. A missing `System.ValueTuple.dll` and
  the placeholder SQL credentials are found before the run and reported with the fix
  (`TEST_RUNNER_NOT_READY`), and a login failure in the output gets a hint.
- A run in which no test ran gives a warning.

### Fixed — Compiler warning backlog

- Correct optional registry nullability for both Core and the .NET Framework bridge,
  declare the form-pattern lazy initializer after its input, and use nullable-safe test
  assertions. Complete and correct XML API documentation without suppressing diagnostics.
- Lower the warning-count gate from 101 to zero so new compiler or NuGet warnings fail CI.

### Fixed — `index extract` / `index refresh` read a linked model twice

- On a developer VM the packages root often holds links to the custom models' source
  (`PackagesLocalDirectory\Model` → `C:\Repos\…\metadata\Model`), and that source root is also
  configured in `D365FO_CUSTOM_PACKAGES_PATH`. The duplicate check compared path text, so the
  model was extracted twice and reported twice (`modelsProcessed: 2` and two `perModel`
  entries for one `--model`). Model folders are now compared by their resolved path, and the
  first path stays, as before.

### Changed — `modify add-control` works out `--type` from the bound field

- `add-control --datasource X --datafield F` still asked for `--type`, although the type
  follows from the field. Without `--type`, the control now takes the type `generate form`
  writes for that field: from its EDT or enum in the index, through a table it extends and
  the fields table extensions add (CheckBox for NoYes, ComboBox for another enum, Date, Real,
  …). The result's `typeFrom` names the field. A field the index does not have, or a
  datasource that cannot be found, is refused with the hint to pass `--type`. The MCP
  `modify_object` tool and `modify batch` steps work the same way.

### Fixed — `generate form` gives NoYes fields a CheckBox

- A field typed by an enum EDT such as `NoYesId` got a `ComboBox`: the EDT's base type is
  `Enum`, and the enum behind it was not read. Now the enum at the end of the EDT's `Extends`
  chain decides (`NoYesId` → `NoYes` → `CheckBox`), as on every shipped form.
- A field typed directly by an enum (`<EnumType>NoYes</EnumType>`, no EDT) got a `String`
  control: the index has recorded the field's enum since schema v25, but `get table` did not
  return it. `TableFieldInfo` now carries `EnumType`, so `get table` shows it and the form
  generator uses it.
- The MCP `generate_object(objectType=form)` used no field → control mapping at all, so every
  field was a `String` control. It now uses the same mapping as the CLI
  (`FieldControlTypes.Resolver`).

### Added — `--after` / `--before` and `modify move-control`

- `add-control`, `add-field` and `add-field-group` always appended, so a grid column that
  replaced another ended up last. They now take `--after <NAME>` or `--before <NAME>`. For an
  existing field group the anchor is a field of the group; for a new group, another group. In
  a form extension, a control added under a container of the base form gets `PositionType`
  and `PreviousSibling`, the way the platform writes it. A missing anchor is refused, with the
  names that are there.
- `modify move-control <FORM> <CONTROL> --after|--before <SIBLING> [--parent <CONTAINER>]`
  moves a control of a form in a custom model, with everything under it.
- The MCP `modify_object` tool takes `after`, `before` and `action=move-control`, and so do
  `modify batch` steps.

### Added — `modify add-menu-element`

- `generate menu` creates a new menu, and `generate extension Menu` adds to another model's
  menu, but nothing added a submenu or menu item to an existing menu of a custom model, so
  that needed a hand-edit of the XML. `modify add-menu-element <MENU> <NAME>` adds a
  submenu, menu item, tile or menu reference, inside a submenu (`--parent`) and after a
  sibling (`--after`) when asked. It writes the element as `generate menu` does, and is
  journaled like the other `modify` operations. The MCP `modify_object` tool
  (`action=add-menu-element`) and `modify batch` steps take it too.

### Fixed

- **`modify method` refuses an object of a model that is not custom.** It replaced the method
  source in place and wrote it to the owning model, so it could change a method of a Microsoft
  or ISV class, table, form or data entity. `modify add-method`, `modify declaration`,
  `modify remove-method` and `modify rename` already refused such an object. Now `modify method`
  fails with `BAD_INPUT` before it reads the object, and tells you to use a Chain of Command
  extension class (`d365fo generate coc`). A model you own must be in `D365FO_CUSTOM_MODELS`.
  `--model` does not open a way round: when the index knows the object's own model, that model
  must be custom too, for `modify method` and `modify add-method` alike.

- **`generate find-methods --apply-to` repairs the table the way `modify` method edits do.** A
  `<SourceCode>` without its class declaration gets one, and `<Methods>` at the root move into
  `<SourceCode>`, so an existing `find`/`exist`/`findRecId` there is seen and not duplicated.
  Repairs are saved even when no methods are added. Conflicting definitions stop the command
  without writing the table.

### Fixed — the declarations Visual Studio writes on tables and data entities

0.5.0 gave generated tables and entities their class declaration (#329, #331). Three parts were
still missing. An entity over two generated tables, with no declaration on the tables, on the
entity or on its `ViewMetadata` query, built clean and failed every OData insert with "Write
returned RecId 0"; no `INSERT` reached SQL.

- `generate entity` writes the `classDeclaration` of the entity's `ViewMetadata` query
  (`[Query] public class Metadata extends QueryRun { }`), as Visual Studio does. Every shipped
  entity but one has it.
- `validate` reports `ENT003` (warning) for an entity whose `ViewMetadata` has no
  `classDeclaration`, and `TBL001` (warning) for a table with no declaration. `TBL001` skips
  staging tables: 3,058 shipped staging tables have none. The lint categories
  `entity-no-query-declaration` and `table-no-declaration` run the same checks over model folders.
- `modify declaration entity <Entity>` sets the declaration of a data entity. An entity without
  a declaration, or without the `classDeclaration` of its query, gets both. Every method edit of
  an entity (`modify method`, `add-method`, `remove-method`) adds them too and warns that it did,
  as it already did for tables.

### Fixed — portable file names, and no guidance may tell an agent to text-edit AOT XML

- **The X++ class-authoring topic was named `x++-class-authoring`,** and the id doubles as a
  physical file and directory name (`skills/_source/`, `skills/copilot/`, `skills/anthropic/`,
  `skills/d365fo-cli/references/`). `+` is not safe in every shell, URL, archive or file system.
  The topic is now `xpp-class-authoring`; every reference (docs, `XppcFixHints`, the eval
  coverage table, the knowledge-audit snapshot, the emit-skills test) follows.
  `PortableFileNameTests` fails the build if any tracked path segment leaves `[A-Za-z0-9._-]`,
  is a Windows reserved device name, ends in a dot or differs from another path only by case,
  or if a knowledge topic id is not lowercase `[a-z0-9-]`.
- **`docs/CAPABILITIES.md` and `object-extension-authoring` still allowed editing AOT XML as
  text** ("allowed for method bodies only", "hand-edit the XML to add `<Fields>`"), which
  contradicted the ban on direct AOT XML access. They now route a method body through
  `d365fo modify method <kind> <Object> <Method> --body …` and structure through
  `d365fo modify add-field|add-enum-value|property …` or `d365fo generate … --overwrite`.
  Editing non-AOT files (scripts, docs, JSON) with text tools is unchanged.
  `FailureHandlingGuidanceTests` pins this across all generated variants.

### Fixed — contradictory failure-handling guidance halted agents at the first `METHOD_NOT_FOUND`

- **The guidance contradicted itself.** `SKILL.md` said "If `d365fo` fails, stop and report", the
  agent prompt and MCP server instructions said a `*_NOT_FOUND` means "stop and ask", and the
  README / `docs/CAPABILITIES.md` said "report the error to the user and stop" — while the workflow
  itself depends on discovering methods and recovering from a wrong guess. Agents stopped after a
  harmless `METHOD_NOT_FOUND` instead of reading the method list and continuing.
- **One source, one policy.** New topic `discovery-and-failure-recovery` carries a
  `failure-handling` canon block, emitted into `SKILL.md`, composed into `d365fo agent-prompt` and
  the MCP `initialize` instructions: discover before use (`schema` / `--help`, `get`, `read`; never
  invent a method name or signature); treat a failed read-only call as a probe (`METHOD_NOT_FOUND` →
  methods and base classes; an object-not-found code → kind, spelling, index freshness, kernel
  type; `BAD_INPUT` → schema / help); only configuration, validation, bridge and write failures
  block the affected operation, and independent read-only investigation may continue.
- **Unchanged boundaries.** No direct AOT XML access and no `XppSource` as a metadata workaround,
  no script fallback, no bypassing validation or write gates, unknown errors are investigated
  rather than assumed recoverable.
- `xpp-class-authoring`'s "on `ok:false`, stop the task" rule and the README / CAPABILITIES notes
  were reworded to match. `FailureHandlingGuidanceTests` and the canon tests fail if a surface
  drifts or the blanket-stop wording returns.

### Fixed — `validate references` checks kernel enum members against the provider catalog

Kernel enums (`NoYes`, `SortOrder`, `DialogButton`, …) are not in the metadata XML, so the
allow-list from #230 accepted any member on them: `NoYes::NotAValue` passed as verified. They are
now kept apart from the kernel classes, and `Enum::member` on one is checked against the enum's
members as the metadata provider reads them (the same `readEnum` that `get enum` uses, including
its CLR fallback for enums compiled into the X++ runtime). AOT enums are unchanged: membership is
not checked against the indexed values, so values added by enum extensions still pass.

- **A member the catalog does not list is an `unknown-enum-member` error.** An enum the catalog
  knows with no members rejects every member. This holds for an enum read as an AxEnum. For a
  kernel enum the provider gives only the CLR fallback, and the CLR field names are not always
  the X++ names: shipped, compiled X++ writes `ConcurrencyModel::Optimistic`, the CLR enum has
  `OptimisticLock`. A member missing from a CLR list is therefore an `unverified-enum-member`
  warning that lists the CLR names, so `NoYes::NotAValue` is a warning (it used to pass as
  verified), and shipped code raises no error.
- **When the catalog cannot answer, the member is an `unverified-enum-member` warning**, not an
  error and not a verified reference: bridge off or missing, startup or transport failure, a
  timeout, the metadata provider unavailable, `READ_FAILED`, or the enum not found. A name that
  is neither indexed, allow-listed nor known to the catalog is still an `unknown-type` error.
- **One bridge per validation run.** Every kernel enum in the code is read through the same bridge
  client, under one 90 s budget for the run; once the bridge proves unavailable, the remaining
  names are not tried. A client per name could wait out a cold start for each.
- **The CLR fallback in the bridge ignores case**, as X++ does, so `noyes::Yes` resolves like
  `NoYes::Yes`. A found member list answers for every spelling of the name within a run; a miss
  answers only for the spelling that missed.
- **Indexed label keys stored as full tokens** (`@File:Key`, `File:Key`) or with an `@` prefix are
  recognised, so a label that exists is no longer reported as `unknown-label`.
- **`SysGuid` and `RefRecId` in the name heuristic.** When the index has no base type for a
  field's EDT (#233 types fields from the indexed base type when it is there), the last-resort
  guess now gives `Guid` and `Int64` for these two standard EDTs instead of `String`. The
  `EDT_BASETYPE_UNRESOLVED` warning is still raised for the guess.

### Fixed — kernel tables in `validate references` intrinsics

- `validate references` no longer rejects `tableNum(UserInfo)`, `tableStr(UserInfo)`,
  `fieldNum(UserInfo, id)` or a declared `UserInfo` buffer. `UserInfo` lives in the platform
  binaries, so the AOT index has no row for it and the intrinsic branch reported
  `unknown-intrinsic-target`. A new `KernelTableCatalog` carries kernel tables with their
  complete field lists; it is consulted only on an index miss and only where the intrinsic
  expects a table, so `extendedTypeNum(UserInfo)` stays an error and the index still wins for
  application tables.
- A misspelled field on a kernel table (`fieldNum(UserInfo, idd)`) is a blocking `unknown-field`
  error, because the field list is complete.

### Added — `generate class --access internal` and `--abstract`

- `generate class` always wrote `public final class` or `public class`. A class that
  extends an internal class must be internal, so such a class needed a hand-edit of
  its declaration. `--access public|internal` and `--abstract` now set the header
  (`internal abstract class X extends Y`). The MCP `generate_object` tool takes
  `access` and `abstract` for `objectType=class`.
- When the `--extends` base class is final, internal (in another model, or with a
  public new class) or `[InternalUseOnly]`, `generate class` returns a warning,
  because the new class does not compile as it is.

### Fixed — `generate form-clone --rebind` keeps the old table's datasource fields

- A clone with `--rebind Old=New` kept every `AxFormDataSourceField` of the old table, and
  only warned about `<DataField>` on controls. In one case that was 24 fields on a header
  datasource and 23 on its lines that the new tables did not have. Now the rebound
  datasource loses the entries its new table does not have (checked through the index,
  inherited and extension fields included; `droppedFields` in the result), and the controls
  still bound to such a field are listed (`staleControls`) with the commands that fix them.
  A table that is not in the index is reported, and its fields are left as they are.
- New `--caption` sets the clone's design caption. Before, the clone kept the source form's
  caption, and no command could change it. The MCP `generate_object` tool takes `caption`
  for `objectType=form-clone`.

### Added — `models objects`

- Nothing listed the objects of a model: `search` needs a substring and `models` showed only
  descriptors and dependencies. `models objects <MODEL>` lists every indexed object of the
  model (classes, tables, forms, EDTs, enums, menu items, entities, security objects,
  extensions and more), by kind then name. `--kind` keeps one kind. `--with-methods` reads
  each class's XML for its access modifier and its methods with line counts; a class whose
  file cannot be read is marked `sourceUnavailable`. The MCP `models` tool takes
  `action=objects` with `name`, `kind` and `withMethods`.

### Added — `find <NAME>` / `find object <NAME>`

- `d365fo find CustTable` failed with "Unknown command": `find` had no plain lookup by
  name. `find object <NAME>`, also run by a bare `find <NAME>`, gives the kind, model and
  file of every indexed object with that exact name (case ignored), across classes, tables,
  forms, EDTs, enums, menu items, entities, views, queries, maps, reports, services, security
  objects, configuration keys, tiles and extensions (by the extension's own name). The file
  is the one the index records, or `Ax<Kind>\<NAME>.xml` in the model folder. A name with no
  match points at `search`. `find field DealId` (a mistyped sub-command and a name) still
  gets the "did you mean `find fields`" hint.
  The MCP `search` tool takes `type=object`.

### Added — `move <KIND> <NAME> --to-model <M>`

- Moving test classes to a new test model was a hand move of the files, a hand-edit of
  each `<Name>` and declaration, and then a repair of the TFVC pending changes, which showed
  an add and a delete instead of a rename. `move` moves the file with `git mv` or
  `tf rename` (found automatically, or `--vcs`), keeps the file's layout, and with
  `--rename` gives a class a new name in its `<Name>`, declaration and self-references.
  `--dry-run` shows the move and the metadata references to the object first.

### Added — `modify property --clear`

- There was no way to put a property back to its default. Setting it to an empty value
  failed on Windows PowerShell 5.1, which drops an empty `--value ""` argument, so the
  command said "--value is required". Through `cmd /c` the empty value reached the CLI,
  but it left an empty element (`<ClusteredIndex></ClusteredIndex>`) instead of removing it.
  `modify property <KIND> <OBJECT> <PROPERTY> --clear` now removes the element, and a parent
  it leaves empty (`SubscriberAccessLevel`). A property that is not set is reported unchanged,
  and a property with child elements or items is refused, as is `--clear` on an object of a
  model that is not custom (an extension cannot put a base property back). The MCP `modify_object` tool
  (`action=property`) and `modify batch` steps take `clear: true`.

### Added — relation options on `add-relation`, and `modify relation-property`

- `modify add-relation` always wrote one field constraint, `RelatedTableCardinality`
  ExactlyOne and no `Validate`. A relation with a fixed value (`ModuleType ==
  MarkupModuleType::Vend`), a relation for an optional field, or an import-table relation
  that must not reject unknown codes needed a hand-edit of the XML. New options:
  `--fixed <Field>=<Value>`, `--related-fixed <RelatedField>=<Value>` (repeatable; an integer
  or `<Enum>::<Value>`), `--cardinality`, `--related-cardinality`, `--relationship-type` and
  `--no-validate`. When `--related-cardinality` is not given, an optional field now gets
  `ZeroOne`, as Visual Studio's relations have; a mandatory field keeps `ExactlyOne`.
- `modify relation-property <TABLE> <RELATION> <PROPERTY> --value <V>` changes a property
  of an existing relation, checked against the `AxTableRelation` contract.
- The MCP `modify_object` tool and `modify batch` steps take the same options
  (`fixed`, `relatedFixed`, `cardinality`, `relatedCardinality`, `relationshipType`,
  `noValidate`, and `action=relation-property`).

### Added — `models create`, `models descriptor`, `config set`

- A new test model needed a hand-written descriptor, a hand-edit of the main model's
  descriptor for `InternalsVisibleTo`, a hand-made link into PackagesLocalDirectory and a
  hand-edit of settings.json. Now:
  - `models create <NAME> --publisher <P>` writes the package folder, the model folder and
    a descriptor in the layout Visual Studio writes (members in contract order, layer as its
    ordinal, tabs and CRLF, a model id no other descriptor uses). ApplicationPlatform,
    ApplicationFoundation and ApplicationSuite are always referenced; `--reference` adds
    more. `--link` makes a junction in D365FO_PACKAGES_PATH, `--add-to-custom-models` adds
    the model to D365FO_CUSTOM_MODELS.
  - `models descriptor <MODEL>` adds and removes module references and InternalsVisibleTo
    entries in a custom model's descriptor, and reports what was already there.
  - `config set <KEY> <VALUE>` (or `--add`/`--remove` for the list settings, or `--unset`)
    changes one setting in settings.json or a profile, and warns when an environment variable
    or the active profile still decides the value.

### Compatibility

- **Index schema v27.** Security policies are stored with their real shape (primary table, enabled
  flag, context, the `ConstrainedTables` tree). Models that own policies are re-extracted by
  `d365fo index refresh`; until then row-level coverage answers `Unknown` rather than
  `NotConstrained`.
- **`get security-policy` (CLI and MCP) has a new shape.** `constrainedTable` is the Yes/No flag it
  always was in the file, not a table name; the table is `primaryTable`. `isEnabled` and
  `isMandatory` are gone, replaced by `enabled` (Yes/No/absent) and the `constrainedTables` tree.
  With the bridge enabled the read goes through it first, and says which source answered.
- **The bridge gets a new method (`readSecurityPolicy`).** The CLI and the bridge must be the same
  revision; `d365fo doctor` warns on `bridge.version` when they are not. If `D365FO_BRIDGE_PATH`
  points at a build of an older checkout, rebuild it or remove the setting.
- **`generate table` writes `find()` and `exist()` by default** (`--no-find-methods` skips them),
  keyed on the table's alternate key; a temporary or parameter table gets none. The MCP
  `generate_object` table path does the same.
- **`generate entity`** adds `--field` to `--all-fields` instead of replacing it, splits
  `--key A,B` on the comma and refuses a key that is not an entity field, and sets
  `PrimaryCompanyContext` to `DataAreaId` for a company table (`--primary-company-context none`
  leaves it out). `--overwrite` names what the new file drops.
- **`generate … --overwrite` leaves no `.bak`** in the model folder; the previous file is in the
  journal (`d365fo undo`). A `.bak` stays only when the journal cannot be written.
- **`index extract --model X` that matches nothing fails** with `MODEL_NOT_FOUND` (it used to
  succeed with zero models), and also takes a package name.
- **`index cross-check` can fail on an incomplete index** (`index-coverage` gap, exit 2), and says
  when part of the check could not run. `index status` reports `coverage` and a `partial-index`
  warning.
- **`test run` always passes `/unattended`** and refuses a runner that cannot start
  (`TEST_RUNNER_NOT_READY`) with the change to make.
- **`validate xpp` can report one new warning, BP007** (a local declared in an outer block and
  used in one inner block). It is a warning and never an error.
- **`skills install`**: `<REPOSITORY>` is optional when `--personal` is given.

## [0.5.0] - 2026-12-09

Grants on data entity OData actions, `modify` for existing data entities, `lint --model`,
`security coverage`, `verify --projects`, `analyze impact --git`, a cross-reference check in
`doctor`, reads that re-sync a changed custom model, richer `get` reads, a `sync` that finds
`SyncEngine.exe` on a OneBox, and a batch of fixes for gaps an agent hit building a feature end
to end. **Index schema v26: run `d365fo index refresh` after upgrading.** Several commands now
refuse or warn where they used to write something unbuildable; see Compatibility below.

### Added — grants on data entity methods (OData actions)

A custom entity got an OData action (a `[SysODataActionAttribute]` method). Its privilege was made
with `generate privilege --data-entity … --data-entity-access view`, and Update was added by hand.
Nobody added the Invoke grant on the action, and the CLI gave no warning: code review found it.
The entity grant does not cover an action, so the call fails at run time with a permission error
and the build is clean. The scaffolder always wrote an empty `<Methods/>`, and no `modify`
operation could add a method grant.

- `generate privilege --data-entity <E> --data-entity-method <NAME>` (repeatable) writes an
  `AxSecurityDataEntityMethodPermission` with `Invoke` = Allow, in contract order (Grant, then
  Name). `*` grants every `[SysODataActionAttribute]` method in the entity file (found through
  the index). The result lists `dataEntityMethods`, and warns `ENTITY_ACTION_NOT_GRANTED` with each
  action of the entity that the privilege does not grant, and `ENTITY_METHOD_NOT_ACTION` for a
  name that is not an action. Actions are not granted by default: a view privilege that invokes
  every action is wider than it looks, so the warning makes the choice visible instead. MCP
  `generate_object` (objectType=privilege) takes `dataEntityMethods` and now also `dataEntityAccess`.
- The grant names the X++ method, not the OData action name. Of 400 shipped method grants
  sampled, 147 are on a method whose action name is different, and all of them name the method.
  `modify add-entity-method-grant` says which method to grant when it is given an action name.
- `modify add-entity-method-grant <PRIVILEGE> <ENTITY> <METHOD>` and
  `modify remove-entity-method-grant`: add or remove a method grant on an existing privilege, for
  example on the View/Maintain privileges that `generate entity` writes when an action is added
  later. A privilege that does not grant the entity is refused unless `--entity-access view|maintain`
  says which entity grant to add. Also MCP `modify_object` actions and batch steps
  (`dataEntity`, `member`, `entityAccess`).
- `lint` category `entity-action-not-granted`: an entity OData action with no Invoke grant in any
  privilege (in the models in scope) that grants the entity. SARIF rule
  `DataEntityActionWithoutInvokeGrant`.
- Knowledge topic `data-entity-scaffolding`: an OData action needs an Invoke grant.

### Fixed — `sync` finds `SyncEngine.exe` on a OneBox and passes the arguments it needs

`d365fo sync` started a bare `SyncEngine.exe` with only `-syncmode`. On a OneBox it always failed
with "The system cannot find the file specified": the exe is in
`PackagesLocalDirectory\bin`, which is not on `PATH`. If it had started, SyncEngine would have
stopped with "Metadata binary path is not specified", because no `-metadatabinaries` or
`-connect` was passed, and the default partial sync had no `-synclist`.

- **Lookup.** `--tool`, then the new `D365FO_SYNCENGINE_PATH` setting, then
  `<D365FO_PACKAGES_PATH>\bin`, then `C:`, `K:` and `J:\AosService\PackagesLocalDirectory\bin`,
  then `PATH`. A miss is `SYNC_ENGINE_NOT_FOUND`, which lists every path tried and how to set the
  path. An explicit path that does not exist is an error, not a fallback. `d365fo doctor` reports
  the same resolution.
- **Arguments.** `-metadatabinaries=<packages root>` and
  `-connect=Data Source=<server>;Initial Catalog=<database>;Integrated Security=True;…`, as Visual
  Studio passes them. Server and database come from `DataAccess.DbServer` / `DataAccess.Database`
  in the AOS `web.config`, else `localhost` / `AxDB`. New options `--packages`, `--server`,
  `--database` (MCP `packagesPath`, `server`, `database`).
- **Partial sync.** New `--table <NAME>` (repeatable or comma separated; MCP `tables`) sends
  `-synclist`. A sync with neither `--table` nor `--full` is refused with `NOTHING_TO_SYNC`, and
  both together with `BAD_INPUT`.
- A failed sync names the exe and the database, and when SyncEngine wrote nothing to stderr, the
  hint carries the end of its log.

### Fixed / Added — gaps an agent hit building a feature end to end on a D365 F&O VM

A customer feature built entirely through the CLI on a development VM (custom model with 258
extension classes) hit the same walls over and over. Each item below is one of them.

**Chain of Command and class declarations**

- `generate coc` writes the **target's own signature**: access modifier, `static`, return type and
  parameters (defaults dropped), read from the indexed AOT file, and `ret = next m(…); return ret;`
  for a non-void method. It wrote `public void m() { next m(); }` for every method, the reference
  gate said "the wrapper declares 0 parameter(s), the target 6" as a warning, and the file was
  written anyway. A declaration it cannot read now fails `COC_SIGNATURE_UNRESOLVED`
  (`--allow-stub` keeps the old stub on request).
- `generate coc` refuses what cannot be extended with `COC_TARGET_NOT_EXTENSIBLE`: an `internal`
  class of another model (the build error was `ExtensionTargetClassCannotBeInternal`), private,
  internal, final-without-`[Wrappable(true)]`, `[Hookable(false)]`, `[Wrappable(false)]` and
  `[InternalUseOnly]` methods. `get class --brief` reports `visibility`/`isInternal`.
- `generate coc` on a data entity wraps an inherited data method the entity does not declare
  (`CustCustomerV3Entity.validateWrite`, `insert`, …) with the platform's signature, as on a table,
  and refuses `aosValidate*` there too; it failed `COC_SIGNATURE_UNRESOLVED`. On a view or a map
  no signature is assumed: Microsoft documents wrapping an undeclared system method for tables and
  data entities only, so it stays `COC_SIGNATURE_UNRESOLVED` and the message names the kernel
  signature; `insert`/`update`/`delete` on a view fail `COC_TARGET_NOT_EXTENSIBLE` (a view is
  read-only).
- `generate coc --allow-stub` types the stub when the signature is known: from the index's
  signature line (an index built where the AOT files are not), the kernel's for an inherited data
  method, or at least the return type the index has, so a non-void method gets
  `ret = next m(…); return ret;`. It wrote `public void m() { next m(); }` whatever the method
  returned. Only when nothing is known is the stub `public void m()`, and its warning says the
  signature is a guess.
- `generate coc --name <Class>` / `--suffix <S>` (`<Target>_<S>_Class_Extension`); with
  `--install-to` and neither, a warning names the suffix the model's extension classes use. MCP
  `generate_object` coc takes `name`, `suffix`, `allowStub`, and now uses `tableStr`/`formStr` for
  tables and forms (it always wrote `classStr`).
- `generate coc` picks the target's kind as class, then table, then form, and prefers the kind that
  declares every `--method`. It took the alphabetically first kind the index listed, so `SalesLine`
  (a form, a query, a menu item and a table) was extended as a form and failed
  `COC_SIGNATURE_UNRESOLVED`, and `CustTable` silently got a form extension. A name with more than
  one kind warns which one was chosen; `--kind` (MCP `targetKind`) picks another.
- The CoC class carries a `/// <summary>` and its methods are indented as Visual Studio stores
  them (declaration in column 5, body in column 9): Visual Studio reported
  `BPXmlDocNoDocumentationComments` and `BPIndentationError` on every generated extension.
- `modify declaration <class|table|form> <Object>` replaces a declaration (doc comment, attributes,
  header, members) behind the method gate; `generate class --summary/--attribute/--member`.
  `modify remove-method` and `modify rename class <Old> <New>` (self-references rewritten,
  remaining references listed, journaled as create + delete). MCP: `modify_method`
  `action=declaration|remove|rename`.

**The `modify method` / `add-method` gate**

- A static call on a view, data entity or map is an unverified warning, not `unknown-static-member`:
  the index holds no methods for those kinds and could not prove one missing.
- The method being added and the object's existing methods are known to the gate, so recursion and
  a sibling added in an earlier call (not yet indexed) no longer fail.
- A reference the old source already made does not block the edit; it is listed as pre-existing.
- Kernel EDTs (`DataAreaId`, `FieldId`, `ClassId`, …) are known declared types.

**Forms**

- `modify control-property <Form> <Control> <Property> --value` (batch operation and MCP action
  too), checked against the control type's AOT contract. `modify add-control` takes `--caption`,
  `--text`, `--style`, `--pattern`/`--pattern-version`, `--command`, `--data-group`,
  `--property NAME=VALUE`; a batch step's `properties` object is written, and an unknown step key
  is refused instead of dropped.
- Every form write reports the form-pattern rules it newly breaks in `warnings` (xppc never checks
  patterns; Visual Studio fails the build on them). `D365FO_FORM_PATTERN_ENFORCE=true`, set
  explicitly, refuses the write.
- The pattern validator follows Visual Studio's pattern registry where a model's build showed the
  two apart: a pattern the registry has and the catalog does not model
  (`SimpleDetails-FastTabsContainer`) is an FP001 warning, not an error; Guid fields are allowed in
  Fields and Field Groups; a Dimension Entry Control container may hold groups; a Dialog may carry
  an action pane and a `Custom` body; `TaskParentChild` in registry order is no FP005. A
  table-of-contents page takes its title group and one body (Tab or Group) and nothing else: a
  Grid, a second Group or any other control beside them is FP004, as xppc and Visual Studio report
  it ("has child 'X' which is not allowed at its current location").
- New rule FP011: a Fields and Field Groups container needs `ColumnsMode=Fill` (Visual Studio:
  "must have value 'Fill' per pattern 'Fields and Field Groups'"). `modify add-control --pattern
  FieldsFieldGroups` sets it unless told otherwise, and `form-pattern repair` fixes it.
- `modify add-method` and `modify method --source` store a source written flush left four columns
  in, as Visual Studio does (declaration in column 5, body in column 9); it failed
  `BPIndentationError`. Indented sources, and sources with a verbatim `@"…"` string, are kept as given.
  A source mixing LF and CRLF line endings is shifted on every line (only its first line was), and
  `add-method` answers with the source it stored, not the one it was given.
- `generate coc` on a form method no longer reports it `unknown-method`: the index holds no form
  methods, and the planner has read the declaration from the form itself.
- `form-pattern repair --control <Name>` repairs one subtree and nothing outside it.
- `Custom` pattern/sub-pattern is an FP001 warning, as in Visual Studio; ToolbarList (and
  ToolbarListDouble) list version 1.2.

**Tables and EDTs**

- `generate table --pattern parameter` has a non-editable, invisible `Key` field keying
  `PrimaryIdx`, `CacheLookup=Found`, `PrimaryIndex`/`ReplacementKey`, keeps `Key` out of
  General/Overview, and writes a `find()` that creates the row with `Company::createParameter`.
  `--pattern group` sets `CacheLookup=Found`, `TitleField1/2`, `PrimaryIndex`/`ReplacementKey` and
  `AllowEdit=No` on its key (`BPErrorTablePrimaryKeyEditable`). A caller
  `--field-group General:…` replaces the built-in group instead of being dropped.
- A table field typed by an enum EDT (`--field Active:NoYesId`) carries the EDT's `<EnumType>` as
  Visual Studio writes it (`BPErrorTableFieldNotDefinedUsingType`).
- Every generated table carries its class declaration (`public class <T> extends common { }`) in
  `<SourceCode>` right after `<Name>`; only parameter tables had one. Without it the table compiles
  and syncs, but a form using it as a data source could not save. `generate entity` writes the
  same declaration on the `AxDataEntityView`, which had no `<SourceCode>` at all.
- `generate entity` writes `<Entity>View` (read) and `<Entity>Maintain` (full) privileges beside a
  public entity (one with a key), as Visual Studio's wizard does: the build failed on a public
  entity no privilege grants. `--no-privileges` skips them.
- The staging table of `generate entity --data-management` has its run key (`DefinitionGroup`,
  `ExecutionId`) mandatory and read-only, and its `TitleField1`/`TitleField2` are the entity fields
  that map the root table's own title fields, as Visual Studio's wizard writes them
  (`BPErrorTablePrimaryKeyNotMandatory`, `…Editable`, `BPErrorTableTitleField1NotDeclared`).
- `modify add-method` on a table without `<SourceCode>` wrote `<Methods>` at the root, which is not
  part of `AxTable`, so Visual Studio dropped the method. Every method edit of a table (`modify
  method`, `add-method`, `remove-method`, `declaration`) now puts a missing declaration and stray
  root methods into `<SourceCode>` and warns that it did; `modify declaration table` sets the
  declaration of a table that has none instead of failing `MEMBER_NOT_FOUND`.
- `lint` `cache-lookup-mismatch` judges `CacheLookup` against the table's `TableGroup`; it flagged
  every table with any cache.
- `generate edt --base-type Integer` (and `Boolean`) no longer reports a property-honesty gap.

**Visual Studio projects**

- `verify --changed` (MCP `changed`) judges only the model's objects changed in git, so a repository
  with one project per ticket can check that the ticket's project (`--projects <its folder>`) lists
  everything the ticket changed; `--projects` alone judged the whole model (3 117 objects on the VM).
- `verify --projects` no longer reports a label file as `IN_SEVERAL_PROJECTS`: Visual Studio adds the
  model's label file to every project that edits labels.
- `project add <rnrproj> <kind> <name>` / `project remove`; `--project` on every `modify` command
  and on `delete`. `delete` without `--install-to`/`--path` says so in those option names.
- `delete --kind data-entity` (or `entity`, `composite-entity`, `aggregate-entity`) deletes the
  entity; only `dataentityview` worked, the rest failed "Could not read … via the bridge". A kind the
  bridge cannot delete fails `BAD_INPUT` listing the kinds it can.
- Deleting a data entity also deletes its own staging table (named by `DataManagementStagingTable` and
  pointing back through its DataEntity relation), journaled so `undo --steps 2` restores both;
  `--keep-staging` (MCP `keepStaging`) keeps it. Left behind, the table's relation named a missing
  table and the Visual Studio build failed.
  The entity's `<Entity>View` / `<Entity>Maintain` privileges are kept, with a warning naming each
  one that still grants the entity and the command that deletes it.

**Labels, build, lint, review, read**

- `label create/update/delete --lang` is repeatable as well as comma-separated, and label writes
  leave no `*.label.txt.bak` in the model folder.
- `build` (xppc) validates the built forms against their patterns and reports the findings as
  warnings, with a promoted warning that Visual Studio may reject them; with
  `D365FO_FORM_PATTERN_ENFORCE=true` they are build errors (`--no-pattern-check` skips the check).
  It lists the Visual Studio checks it still does not run, and answers `BUILD_LOG_LOCKED` when
  another build holds `BuildModelResult.log` instead of `buildSucceeded:false` with 0 errors, even
  when the built forms have pattern findings.
- `lint --model`, `--object`, `--changed` (MCP: `model`, `objects`).
- `review diff` reviews untracked files and names the changed files it did not inspect.
- `read table --method` names the extension class that adds a method missing from the table's file.
- A table operation on a data entity fails `NOT_SUPPORTED_FOR_ENTITY` and says where the field goes,
  instead of `TABLE_NOT_FOUND`.

### Compatibility

- **`generate coc` refuses instead of writing a stub** when it cannot read the target's declaration
  (`--allow-stub` writes the stub) or the target cannot be wrapped. A table's or data entity's
  inherited data methods (`validateWrite`, `insert`, …) are written with the platform's signature;
  a view's `insert`/`update`/`delete` is refused. A name that is
  both a table and a form now extends the table (`--kind form` for the form).
- **A batch step with an unknown key is refused.**
- **Deleting a data entity also deletes its own staging table** (`--keep-staging` keeps it), and
  `generate entity` writes two privileges beside a public entity (`--no-privileges` skips them).
- **`review diff` includes untracked files**, and an xppc `build` reports form-pattern findings as
  warnings.
- **The MCP `lint` tool lists at most 20 findings per category.** Each section still counts every
  finding, and a cut one carries `shown` and `truncated: true`. `limit: 0` lists them all. The CLI
  is unchanged and lists every finding unless `--limit` is given.
- **An MCP read can now take seconds** when a custom model changed on disk since its last sync:
  the server re-syncs that model before it answers. A read with nothing to sync costs one check
  of 50 to 120 ms every 10 s. Turn it off with `D365FO_READ_FRESHNESS_TTL=0` or
  `D365FO_AUTO_REFRESH=0`.
- The answer envelope can carry a new top-level `freshness` object. It is absent unless a model
  was synced.
- `doctor` gains one row, `platform.xppConfig`, on a machine that has XPP configs. On this kind of
  machine a profile on an older platform now reports a warning where it reported none.
- `index refresh` answers can carry a `warnings` array (`platform-changed: ...`).
- `validate xpp` and the MCP `validate` tool can report one new error, XML015, on an `AxTable`
  file. Nothing else changes in their answers.
- `analyze impact` takes its object as optional now. Without an object and without `--git` it is
  refused as before, now with a hint.
- `doctor` has two more checks. A stopped LocalDB instance is LocalDB's normal idle state, so it
  is reported as ok ("not opened", "not checked") and does not add a warning.
- The `XREF_UNAVAILABLE` hint for a LocalDB startup failure now names `--repair-localdb`.
- **`verify` matches the item shape Visual Studio writes.** A project beside the model that lists
  `<Content Include="AxClass\Name">` (no `.xml`) used to report every object twice, as
  `MISSING_FILE` and as `UNREGISTERED`. `<Folder>` entries no longer count as items, so
  `registeredItems` can be lower than before.
- `verify` lists `issues` sorted by finding, folder and name.
- **Index schema v26.** The next `d365fo index refresh` reads again every model that owns a role,
  duty, privilege or service (127 of 186 models on a UDE). Until then `security coverage
  --model` leaves data entities out and says so.
- **`security privilege` and `security <name>` now list data entity grants** as entry points of
  type `DataEntity`. They were not indexed before, so an entity read as granted by nothing.
- **`get service` and MCP `get_object_info` for a service now list its operations.** The
  extractor read `<Operations>`, which no AxService file has, so no operation was ever indexed.
- **MCP `security_info(mode=coverage)` with no `object`** runs the new check, and fails with
  `BAD_INPUT` when it names no `model` and no `changed` either. It used to answer an empty route
  list.
- **`lint` without `--category` (and the MCP `lint` tool without `categories`) runs three more
  categories** and reads the model's `AxDataEntityView` files to do so.
- **`validate xpp` on a data entity can report `ENT001` and `ENT002`**, which it did not before.
- The `warnings` line for models whose folder cannot be found now names every file-based category
  that ran, not only the first.
- **`generate entity` (and the MCP entity generator) now writes `<SourceCode>` with a
  `<Declaration>`.** It wrote none, which is the `ENT001` shape. The `L2-virtual-entity-basic`
  golden carries it.

### Added — `modify` changes an existing data entity

An existing entity could not be changed at all: the bridge reads and writes `dataentityview`, but
the `modify` engines resolved the owning model for five kinds only and admitted methods and fields
on classes, tables and forms. Adding a field or `postLoad` to an entity meant regenerating it,
which drops what the generator does not know, or editing the XML by hand.

- **`modify add-field` on a data entity.** `--data-source <DS> [--data-field <F>]` adds a mapped
  field. `--virtual --edt <EDT>` adds an unmapped one, typed `AxDataEntityViewUnmappedField*`
  from the EDT as the designer writes it. `--kind entity` names the kind, and `--data-source` or
  `--virtual` imply it. A data source the entity's query lacks (nested ones count) fails
  `DATA_SOURCE_NOT_FOUND`; a field its indexed table lacks fails `FIELD_NOT_FOUND`, counting the
  fields of the tables it inherits from and of their table extensions. An entity with
  a DMF staging table warns `STAGING_FIELD_MISSING`. MCP: `modify_object` `action=add-field` with
  `kind` `entity`, `dataSource`, `dataField` or `virtual`.
- **`modify add-method`, `modify method` and `modify property` take an entity.** `entity` is
  accepted for `dataentityview`, and its model is resolved from the index by AOT name only. The
  index also matches public entity and collection names, which would send the write to an object
  of another name. A new entity method goes into the entity's own `SourceCode`; it used to land
  in the embedded query's under `ViewMetadata` when the entity's had no `Methods` yet.
- `--data-source`, `--data-field` or `--virtual` on a table field are refused rather than
  dropped, and so is `--edt` on a mapped entity field, which takes the mapped field's type.
- **`modify method --source-file <PATH>`** reads the whole method from a file, as `add-method`
  already could. Passed inline from Windows PowerShell 5.1, a method lost the double quotes
  inside it on the way to the CLI: `str result = "";` arrived as `str result = ";`, and the
  validation gate let it through.

### Added — `lint --model`, and a per-category limit

- **`--model <NAME>`** (MCP `model`) lints one model, custom or not, so a standard model no longer
  needs `--all-models` and a sweep of every model. An unknown name is refused with
  `MODEL_NOT_FOUND`, instead of answering zero findings.
- **`--limit <N>`** (MCP `limit`) lists the first N findings of each category. Since 0.4.0 the
  MCP tool runs every category by default. On a UDE index (186 models, three custom), its default
  answer was 102 KB with 975 findings. It is now 17.5 KB with the same counts.

### Added — `labels audit --base` says which label changes a branch left untranslated

- **`--base <ref>`** (MCP `labels` `action=audit`, `base`) adds `parity`: the label changes since
  the merge base of the ref and `HEAD` that were made in some languages and not in the others.
  The untranslated check also reports keys that were missing long before the branch, so a pull
  request could not tell its own gaps from old ones.
  - `added`: a key added in some languages and missing in others.
  - `changed`: a key whose text changed in some languages while the others kept the old text, so
    their translation may no longer match. Comment changes do not count.
  - `removed`: a key removed from some languages and kept in others.
- The branch side is read from the working tree, so uncommitted edits count. A model folder outside
  git or a ref that does not resolve is refused with `GIT_FAILED`.
- Over the last 30 commits of an ISV model with English and Japanese label files, it found 29 keys
  whose English text had changed while the Japanese text had not. The untranslated check reports
  none of them, because every key exists in both languages.

### Added — reads re-sync a custom model that changed on disk

A write the CLI makes re-indexes its model, and the daemon's watchers follow the disk while it
runs. Any other write did not reach the index: an object saved in Visual Studio, written by another
MCP server or brought in by `git checkout` stayed invisible until someone ran `index sync`, and
reads answered from the old rows.

- **Before a read tool answers, the MCP server compares each custom model's folder with the
  fingerprint of its last sync** and re-syncs the models that differ, through the same per-model
  sync a write uses. The fingerprint counts files, their newest time and their names, so a deleted
  or renamed file is noticed too.
- **At most once per `D365FO_READ_FRESHNESS_TTL` seconds** (default 10) per index. Standard models
  are never scanned. Measured on a UDE with three custom models (1,938 files): 50 to 120 ms per check
  with nothing changed, 1.4 to 3.2 s when one model of 1,800 files changed.
- **`freshness: { synced, ms }`** is added to the envelope only when a model was synced.
- **A busy index never fails a read.** When another process holds the index write lock, or a sync
  fails, the read answers from the current index with an `index-busy` or `index-refresh-failed`
  warning.
- A sync empties the duplicate-call cache, so a repeated read gets the new answer.
- `index_status`, `index_history`, `get_workspace_info`, `get_knowledge`, `explain_build_error` and
  `journal_list` skip the check.
- **One-shot CLI reads run the same check only with `D365FO_READ_FRESHNESS_CLI=1`.** A CLI process
  has no earlier call to share the TTL with, so every read would pay for the walk.

Not covered: a file copied in with an older timestamp over a file of the same name, and writes
into a standard model.

### Added — `platform status` and `platform bind` for a UDE's platform updates

- **`d365fo platform status`** compares the newest XPP config of the unified developer environment
  (`%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig\<environment>___<version>.json`, or
  `D365FO_XPP_CONFIG_DIR`) with the platform the active profile points at, and names the XRef
  database. It reads only.
- **`d365fo platform bind [--xpp-config <name>] [--dry-run]`** writes `D365FO_PACKAGES_PATH`,
  `D365FO_BIN_PATH`, the model store (custom packages and workspace path) and
  `D365FO_XREF_CONNECTIONSTRING` of that config into the active profile, plus the stamp
  `D365FO_PLATFORM_VERSION` / `D365FO_PLATFORM_XPP_CONFIG`. It shows the diff, keeps every other key,
  writes only into a named profile, and refuses when the config cannot be read.
- **`doctor`** warns `profile on 10.0.x, newer config 10.0.y exists`. No row on a machine without XPP configs.
- **`index refresh`** warns `platform-changed` when the standard models in the index came from another
  platform version than the one it reads, and names `index refresh --force --prune`. It does not
  rebuild by itself.
- Not in this tool: downloading a platform and creating its cross-reference database.

### Added — `XML015`: a table property written where the reader no longer looks

- **`validate xpp` and the MCP `validate` tool (`xpp` and `metadata-shape`) now report
  `<OperationalDomain>` written after a member the `AxTable` contract reads later**, for example
  after `</CacheLookup>`. The metadata reader walks the members forward and does not go back, so
  the value is dropped while build and best-practice checks stay clean. `validate metadata`
  confirms it (`OperationalDomain = Company (object has NotSpecified)`). XML015 is the offline
  form, for machines and CI agents without the bridge.
- **Narrow on purpose.** Other table and form-control members are dropped the same way, but
  shipped Microsoft files already write some of them late. The rule names only members no shipped
  file writes late, so it flags none of the 18,858 shipped `AxTable` files. Empty and `i:nil`
  elements are not reported. Privilege `<Grant>` flags are not a finding: the reader keeps them in
  any order.

### Added — `analyze impact --git` classifies a change set

Before a pull request an agent asks what changed, which database sync the deploy needs, what
depends on it, whether new entry points are secured, which BP suppressions were added and which
tests to run. It answered with several CLI calls, `git diff` and team scripts.
`d365fo analyze impact --git <base>[..<head>]` (MCP `analyze` with `mode=impact` and `gitBase`)
answers in one call.

- **Changed AOT objects** by kind, model and change, from `git diff --name-status` from the merge
  base. Without a head: the working tree, untracked files included.
- **`dbSync`**: None, Module or Full, with the reason per object. Module for tables, table
  extensions, views, data entities, EDTs, enums, configuration keys, security objects, and queries
  a view or entity is built on. Full for an added or removed model.
- **`dependents`**: the structural where-used of what changed, from the index in one query.
- **`newEntryPoints`**: added menu items and public data entities that no privilege grants, in
  the repository or in the index. Service operations are not checked.
- **`newSuppressions`**: added suppression-list entries and `SuppressBPWarning` attributes.
- **`tests`**: `SysTestCase` classes that name a changed object.

Measured on a UDE index (186 models) over an ISV repository: the last 20 commits (128 objects)
in 2.0 s, the last 150 commits (522 objects) in 4.2 s. Looking up the dependents name by name took
14 s for the 20 commits, so they are read in one query.

### Added — `doctor` checks the cross-reference database, and `find refs --xref` can restart a wedged LocalDB

`find refs --xref` reads a cross-reference database that `doctor` never looked at. Two states
failed every query with nothing to warn ahead: a LocalDB instance wedged after an idle stop
("SQL Server process failed to start" after about 19 s), and the empty database a UDE platform
update attaches until the custom models are built with `--xref`.

- **`xref.reachable`**: whether `D365FO_XREF_CONNECTIONSTRING` opens, with the LocalDB state from
  `SqlLocalDB info`. A stopped LocalDB instance is reported as ok and not opened, since a
  connection would start it. Another state that is not Running warns. Unset, the check says "not configured" and probes nothing.
- **`xref.populated`**: whether the database has rows for each custom model's module, with
  `d365fo build --model <Model> --xref` for each model that has none. A model the index records no
  package folder for is named as not checked.
- Both warn at most and never fail `doctor`. The probe has an 8 s ceiling and a connect timeout of at
  most 5 s. Measured: `SqlLocalDB info` 0.2 s, an unreachable server 5.2 s.
- **`find refs --xref --repair-localdb`**: when the connection fails with "LocalDB instance
  startup", run `SqlLocalDB stop` and `SqlLocalDB start` on the instance and ask once more. The
  answer carries `recovered: true`, `recoveryMs` and a warning. A retry that fails too is reported
  with what was tried. Off by default, because it stops the instance for every other tool on it.
  `D365FO_XREF_LOCALDB_RECOVER=1` turns it on for every xref query, the MCP `find_references`
  included. No other error and no other server is restarted.

### Added — `verify --projects` for projects kept apart from the model folder

`verify` looked for one `.rnrproj` beside the model. A repository that keeps its projects in
`Projects\X\*.rnrproj` and its metadata in `Metadata\X\X` got `registeredItems: 0` and a warning,
so an object in no project went unreported.

- **`--projects <dir|sln>`** reads every `.rnrproj` under the folder (or the `.sln` folder plus
  what the solution lists) whose `<Model>` is this model. `bin`, `obj`, `.git`, `.vs` and
  `node_modules` are skipped.
- **New findings**: `IN_SEVERAL_PROJECTS` (an object listed by more than one project) and
  `NOT_IN_SOLUTION` (a project of the model the `.sln` does not list). `UNREGISTERED` and
  `MISSING_FILE` work across all the projects. Each issue names the projects concerned.
- A `<Reference>` counts as listing the model's `AxReference` object. Label resource files and
  folders are not objects.
- **Refused, not answered with zero**: a path that is neither a folder nor a `.sln`, and a folder
  where no project builds the model (the hint names the models it found). Without a `.sln` the
  answer says the solution was not checked.
- **`--fix --project <p>`** adds every `UNREGISTERED` object to `p` and checks again. It changes
  nothing else: a missing file or a double listing is left for a person. The project must be one
  of those found. `fixed.added` lists what was added. `undo` does not revert it (the project file
  is in source control).
- MCP `verify_project` takes `projects`. It stays read-only, so `--fix` is CLI only.

### Added — `security coverage --model` and `--changed`: entry points no role reaches

A new menu item, data entity or service operation that no role reaches is a bug a build does not
catch. Finding it took one `security coverage` call per object and a walk up the hierarchy by
hand.

- `d365fo security coverage --model <M>` checks every menu item, data entity and service
  operation of a model. Each must sit in a privilege, the privilege in a duty or directly in a
  role, and the duty in a role.
- Each gap names `missingLink`, the first link the index cannot prove: `privilege`, `duty` or
  `role`, with the privileges and duties it did find. Counts per link cover every gap. `--limit`
  (default 100, `0` for all) caps the list and sets `truncated`.
- `--changed [--base <REV>] [--repo <PATH>]` checks only the menu items, data entities and
  services changed in git since the merge base of `<REV>` and `HEAD`, untracked files included. Every operation of a changed service is
  checked. `--model` with `--changed` keeps one model's changes.
- Role and duty extensions count. The index now holds what each `AxSecurityRoleExtension` and
  `AxSecurityDutyExtension` adds (`SecurityExtensionGrants`), and a privilege's data entity
  grants.
- `warnings` says what is not seen: roles and assignments made in the database, licence and
  configuration keys, changed objects of a model that is not indexed, and an index built before
  v26.
- An unknown `--model` fails with `MODEL_NOT_FOUND`. An object together with `--model` or
  `--changed`, or `--type` without an object, fails with `BAD_INPUT`.
- MCP: `security_info(mode=coverage)` with `model`, or `changed` with `base` and `repo`, and no
  `object`. Same answer as the CLI.

Measured on a UDE index (186 models): CCTPM 235 entry points, no gap. Foundation 15,594 entry
points, 811 gaps (609 with no privilege, 77 with no duty, 125 with no role).
ApplicationFoundation 970, 256 gaps. Each run takes about a second. Three gaps checked against the
files were real.

The `routes[]` of `security coverage <OBJECT>` (and of `security any`) are read from the same
grants as the check, so role and duty extensions are routes too. Two routes that were missing are
listed as well: through a duty or privilege of a model indexed after the role's, and where the
reference differs from the name only in case.

### Added — data entity and DMF staging rules in `validate` and `lint`

Three data entity mistakes build clean and show only when data is written. Each rule was swept over
the standard models of a UDE (6,064 `AxDataEntityView` files) and kept only where every remaining
hit is explained.

- **`ENT001` / `entity-no-declaration`** (error): an entity whose `<SourceCode>` has no
  `<Declaration>`. Reads work, but the compiled insert, update and delete never persist, so every
  DMF row fails with "Error(s) occurred while writing entity record". No shipped entity has it.
- **`ENT002` / `entity-relation-not-written`** (warning): a joined data source with
  `UseRelations=Yes` and an empty `<Relations/>` on an entity that writes it. The generated
  persister leaves it out of `saveDataSources()`, so an import reports success and writes only the
  other tables. It fires only when the entity and the data source are writable and a field mapped
  to it can be edited. Six shipped data sources match, and the shipped generated persister of each
  one maps the data source but never saves it.
- **`staging-index-shape`** (lint only, warning): the staging table of a DMF-enabled entity has no
  index that starts with `DefinitionGroup, ExecutionId`, so the rows of one execution collide
  ("The record already exists"). It does not ask that the index also carries the entity key, since
  146 shipped staging indexes leave a key field out. One shipped staging table matches
  (`ElectronicTaxDeclarationServerStaging`, indexed only on `InternetAddress`). A staging table
  that the index does not have is named in `warnings`, not counted as clean.
- The three lint categories share one read of the entity files: 12 s over the 186 models of a UDE.
- **`generate entity` wrote an entity with no `<SourceCode>`**, so every generated entity had the
  `ENT001` shape. It now writes `public class <Entity> extends common { }` and an empty `<Methods />`.
- Not added, because shipped code does them on purpose or the rule could not be made exact: a
  set-based entity whose joined table's unique index is not fully mapped (338 shipped hits), a public
  entity over a per-company root with an empty `PrimaryCompanyContext` (144, a documented design),
  and `postLoad` with `AllowRowVersionChangeTracking=Yes` (a shipped entity has both).

### Changed — project registration keeps the file's layout

`generate --project` and `verify --fix` write a new project item with the file's own indentation
(tabs or spaces), self-closing style and line endings, and put it in sorted position when the
group is already sorted. A new `<Folder>` entry copies the existing ones, with or without a
trailing backslash. Taking the added lines out gives the original file back.

### Fixed

- `build`: a clean label compile on platform 10.0.2919 no longer fails the build. Its LabelC
  never writes "Completed label compilation in … with exit code 0", it ends with
  "Completed with 0 error(s) and 0 warning(s)" and "Exit code: 0", and that report now counts.
  A LabelC that prints only its usage still fails the build.

### Fixed — `eval run` no longer hangs when a replayed command writes more than a pipe holds

The replay started `d365fo` with standard output and error redirected, then waited for it to exit
without reading either stream. Once a command writes more than the pipe buffer (4 KB on Windows),
the child blocks on that write and `eval run` waits forever. No current case crosses that line,
but `L1-report-parameters` already writes 3.5 KB, so the next richer scaffold would. Both streams
are now drained while the child runs. A new test replays `schema` (about 17 KB) through the same
path under a 30-second deadline; without the fix it times out.

The published-CLI smoke script also uses each build's scratch directory as its workspace, so a
custom `-WorkDir` outside the system temp directory works without relaxing the write guard.

### Fixed — `schema --output json` is accepted

`schema` had no `--output` option, so an agent that passes `--output json` to every query
command got an unknown-option error from it. `schema` now accepts
`-o|--output` like every other command (its output is always JSON) and lists the option in its
own manifest entry.

### Fixed — `find where-used` sees table extension relations, entity data sources and enum fields

`find where-used <NAME>` (also `find refs --structural` and MCP `find_references` with
`structural=true`) missed three kinds of metadata reference, because extraction never stored
them:

- **A relation declared in a table extension.** Only an `AxTable`'s own relations were indexed,
  so a table related to only through an extension did not list that extension. It is now
  `TableExtension <Name> Relations/<Relation>` with via `RelatedTable`.
- **A data entity's data sources.** An entity whose `ViewMetadata` data source is table X did not
  show up for X. Every data source is indexed now, nested ones too, as
  `DataEntityView <Name> DataSources/<DataSource>` with via `Table`.
- **A field typed on an enum.** An `AxTableFieldEnum` with `EnumType` E did not show up for E. It
  is now `Table` or `TableExtension <Name> Fields/<Field>` with via `EnumType`. The AOT writes
  `EnumType` on an enum field that also has an EDT, so those fields are listed too.

`notCovered` no longer names entity data sources and enum fields. Index schema v25: the next
`d365fo index refresh` re-extracts every model that has tables, table extensions or data
entities. Until then those rows are missing, as before.

### Added — `get` reads expose rich AOT metadata: form designs, menus, tiles, query ranges and sorts, entity keys, privilege grants

Most `get` readers returned only what the index stores, so an agent that needed a form's control
tree, a query's ranges or an entity's keys opened the XML itself. The readers now project those
details from the object's source, through the CLI and MCP alike. Query, entity and privilege
reads fall back to the indexed object with a `METADATA_SOURCE_UNAVAILABLE` warning when no
source is found.

- **`get form --design`** returns the design and control tree with data bindings. It does not
  combine with `--brief` (`BAD_INPUT`); MCP rejects `design` with `detail=brief` the same way.
- **`get menu` and `get tile`** are new. `get menu --merged` applies extension additions and
  property modifications; unsupported non-empty `Customizations` return an error. Menu items
  report `menuItemName` and `menuItemType`, menu references report `menuName`.
- **`get query`** adds ranges and sorts per data source; a sort reports the data source named
  on its order-by field, which may be a nested source.
- **`get entity`** adds keys, staging table and methods, and still reports `matchedOn`. A public
  or entity-set name reads the source of the entity it resolved to, not the name typed.
- **`get privilege`** adds entity grants.
- **Sources are found in every model folder of a package,** including models not named after
  their package, so merged menus do not lose extensions that live there.

### Fixed — agent guidance names one way to change a method, and Claude skill names load

The router, the MCP instructions, `agent-prompt` and the topics disagreed: some told the agent to
patch method CDATA with a text editor and refresh the index, others to use `modify method`. A
text edit skips validation and leaves the index stale for the next read.

- **One rule everywhere:** change methods with `d365fo modify method` (or `add-method`), never by
  editing AOT XML or its CDATA; validate standalone X++ before writing.
- **Claude skill names are valid.** A skill `name` allows only lowercase letters, digits and
  hyphens, so `x++-class-authoring` did not load. Generated Anthropic skills and their directories
  write `++` as `pp`; topic ids and the other targets are unchanged.
  `Install-D365FoClaudeSkills.ps1` warns about the old folder for manual review and no longer
  deletes other skills based on their contents. `check-skill-frontmatter.py` now checks the name
  format and that it matches its directory.
- **Legacy instruction files are reviewed, not deleted.** The installer and `docs/SETUP.md` no
  longer tell users to delete `.github/copilot-instructions.md`, which often holds project policy.

## [0.4.0] - 2026-11-30

Shorter CoC and event-handler lists, the whole of `lint` over MCP, `index refresh` that says why
it read a model, a working `find refs --xref` in the published Windows build, and no more macOS
builds.

```sh
d365fo update               # an npm installation
```

### Compatibility

- No index change: schema v24, no re-extract.
- CLI and bridge must come from the same release; the npm Windows package carries both.
- **macOS has no build after 0.3.1.**
- **`find coc`, `find handlers` and their MCP modes (`extension_info` `coc` and `events`) now
  return 100 rows at most.** So do the `find related` relations that used to ignore `--limit`. A
  cut answer carries `truncated: true` and `total`; `--limit 0` (MCP `limit: 0`) returns
  every row.
- **`lint` refuses an unknown category** with `BAD_INPUT`, instead of reporting zero findings.
- **The MCP `lint` tool runs every category by default**, not three, so its answer can be much
  longer. Pass `categories` to narrow it.

### Added — `index refresh` says why it read each model

A refresh with nothing to do skips every model in seconds. When it instead reads a hundred models
for minutes, nothing in the answer said why. An index upgrade that clears fingerprints on purpose
(v21 and v23 do) looked exactly like a refresh that had stopped recognising unchanged models, and a
scheduled task or an agent without a terminal saw only the elapsed time. Measured on a UDE: the
first refresh after the v22 to v24 upgrade read 123 of 186 models in 483 s.

- Each `perModel` row carries `reason`: `changed`, `new-model`, `no-fingerprint`, `forced`,
  `newer-than-since` or `extract`.
- The answer carries `reasons`, the count per reason, and `note` when models were read because
  their fingerprint was missing, which says that this happens once after an upgrade.
- The table output prints the same as "read because: …".

No index change.

### Added — `lint` finds interface methods declared without a body, and the MCP tool runs every category

- **`interface-method-no-body`**: an X++ interface method written C#-style, `void m(str _a);`.
  xppc stops with "'{' expected", and the errors that follow on the implementors ("declared
  private on the base class") and the callers ("expects 0 argument(s)") point away from the
  cause. The rule reads the model's `AxClass` files, since the index does not keep interface
  declarations. Over the standard models of a UDE (61k classes) it reports nothing. A model whose
  folder is under no configured packages root is named in `warnings`, not reported clean.
- **The MCP `lint` tool runs the same categories as `d365fo lint`.** It kept its own list of
  three and answered an empty section for the other thirteen, the same as a clean result. Both
  now share `LintRules`, and the tool's default is every category, like the CLI's.
- **An unknown category is refused** (`BAD_INPUT`, with the list of categories) by both, instead of
  being reported with zero findings.

### Changed — CoC and event-handler lists stop at a limit

`find coc` and `find handlers` (MCP `extension_info` modes `coc` and `events`) returned every row.
A heavily extended standard class answers with hundreds: `find coc SalesLine` was 151 rows and
22 KB on a UDE, when the caller usually wanted to know whether a wrapper exists and what the first
few are.

- Both take `--limit` (MCP `limit`), default 100, `0` for all rows.
- An answer within the limit keeps its shape. A cut answer adds `total`, `truncated: true` and a
  `hint` on how to narrow it (name the method, filter the kind).
- `find related` accepted `--limit` and dropped it for every relation but `name-search` and
  `refs`. It now applies to `coc`, `handlers`, `extensions`, `table-relations`, `table-methods`,
  `table-indexes` and `table-delete-actions` too. Its default was already 100, so those lists now
  stop there: a large standard table has more methods than that, and the answer says so.

### Removed

- **macOS builds.** Releases publish `win-x64` and `linux-x64` only; the `osx-x64` and
  `osx-arm64` archives and the npm packages `@dynamics365ninja/d365fo-cli-darwin-x64` and
  `-darwin-arm64` end with 0.3.1, and CI no longer runs on macOS. D365FO development runs on
  Windows, and `linux-x64` covers containers and CI. On a Mac, `d365fo` from npm now says that
  0.3.1 was the last macOS build, and `install.sh` stops with the same advice; run the Linux
  build in a container, or stay on `npm install -g d365fo-cli@0.3.1`.

### Fixed — `find refs --xref` works in the published CLI on Windows

Against a SQL Server that answered, the xref query failed with `XREF_UNAVAILABLE` and a bare
`TypeLoadException`. The CLI is published trimmed, which switches built-in COM interop off, and
SqlClient's native transport needs it to start TLS. It affected the release archives and the npm
Windows package up to 0.3.1 and builds from `install.ps1`. An ordinary `dotnet build` and the MCP
server of a release were not affected. The published-build check in CI now answers the SQL prelogin,
so the query gets as far as the part that failed.

### Fixed — `install.ps1` updates an installation that is running

A running `d365fo`, daemon, bridge or MCP session holds the installed files. Re-running the
installer then failed to publish over them (or, for the bridge, stopped with "close any sessions
and re-run"), so an update meant closing every editor first.

- The installer publishes to a temporary folder and then copies into
  `%LOCALAPPDATA%\d365fo-cli\bin` and `D365FO.Bridge`. A build that fails leaves the installation
  as it was.
- Before the copy it renames each file in use that the new build brings to `<name>.old-<time>`.
  Windows allows renaming a running image, so the new build takes the name. A file the copy did
  not replace gets its name back.
- **Restart what was running.** A running `d365fo.exe` is a single-file bundle that loads code
  from its path as it needs it, so after the swap a daemon can answer `FileNotFoundException`
  until it is restarted. The installer says so when it replaced a file in use.
- A later run removes the `*.old-*` copies that nothing holds any more.
- The npm path (`d365fo update`) is unchanged.

## [0.3.1] - 2026-11-28

The first release published to npm:

```sh
npm install -g d365fo-cli
```

### Compatibility

- No index change: schema v24, no re-extract.
- CLI and bridge must come from the same release; the npm Windows package carries both.
- The binaries are in `@dynamics365ninja/d365fo-cli-<platform>`. An npm installation is
  recognised by that folder; there was no earlier one, since 0.3.0 never reached the registry.

### Changed

- **The npm platform packages are scoped**: `@dynamics365ninja/d365fo-cli-win32-x64`,
  `-linux-x64`, `-darwin-x64`, `-darwin-arm64`. npm's spam detection refused to publish the first
  unscoped one, so 0.3.0 never reached the registry. The install is unchanged,
  `npm install -g d365fo-cli`, and npm adds the platform package by itself.

## [0.3.0] - 2026-11-27

`d365fo` can be installed and updated with npm:

```sh
npm install -g d365fo-cli
d365fo update
```

### Compatibility

- No index change: schema v24, no re-extract.
- CLI and bridge must come from the same release; the npm Windows package carries both.
- The npm packages need Node.js 18 or later; the binaries need no .NET installation. They are
  published to the registry after this release.
- Moving from an `install.ps1` / `install.sh` installation to npm: remove the old
  `d365fo-cli\bin` folder from `PATH` (`d365fo doctor` warns while both are there). Configuration
  and index are shared and stay.
- `doctor` has two new checks, `install` and `install.path`; the second can add a warning.

### Added — `d365fo update` and `d365fo skills install`

- `update` in an npm installation moves it to the latest release, or with `--to` to a chosen one;
  `--check` only reports. It verifies that the platform binaries arrived, which npm does not, and
  warns when a running process still holds the previous version. Any other installation is told
  the step that updates it.
- `skills install <repository> --for claude|copilot|all` writes the skills embedded in the CLI,
  so they match its version without a checkout. It removes only files it recorded writing, and
  refuses to overwrite a same-named skill it did not write (`--force`).
- `doctor` reports how the CLI is installed, warns when `PATH` holds another `d365fo` that a
  shell could run instead, and says when `D365FO_BRIDGE_PATH` is why the bridge does not match.

### Added — npm packages

A release now builds `d365fo-cli` and one binary package per platform
(`d365fo-cli-win32-x64`, `-linux-x64`, `-darwin-x64`, `-darwin-arm64`), so that
`npm install -g d365fo-cli` installs the CLI, the MCP server and, on Windows, the bridge without
a .NET SDK. Node.js 18 or later runs the launcher. See
[docs/RELEASING.md](https://github.com/dynamics365ninja/d365fo-cli/blob/v0.3.0/docs/RELEASING.md#npm-packages).

### Changed — documentation and license

- The README and the documentation follow the layout of the sibling `d365fo-mcp-server`: a map in
  [docs/README.md](https://github.com/dynamics365ninja/d365fo-cli/blob/v0.3.0/docs/README.md), npm as
  the first install path, and corrected setup facts (the settings file, the MCP tool count).
- The repository has its [MIT license file](https://github.com/dynamics365ninja/d365fo-cli/blob/v0.3.0/LICENSE),
  and the archives and npm packages carry it.

## [0.2.0] - 2026-11-27

The first tagged release of `d365fo-cli`. Until now an installation was identified only by the
commit it was built from; `v0.2.0` can be installed, pinned and cited.

### What is in it

- **`d365fo`**: search and read an indexed D365 F&O codebase, cross-references and structural
  where-used, grounded scaffolding (`generate`), in-place edits (`modify`, `labels`, `delete`,
  `undo`), validators for X++, references and form patterns, and build, sync, test and best
  practice runs on a D365FO VM.
- **`d365fo-cli-mcp`**: the same index and commands for MCP-only hosts, over stdio or HTTP.
- **`D365FO.Bridge`** (Windows): reads and writes through Microsoft's metadata provider.
- **Archives** for `win-x64`, `linux-x64`, `osx-x64` and `osx-arm64` with `SHA256SUMS`. The
  binaries are self-contained and not code-signed. The bridge is in the Windows archive only and
  uses the .NET Framework 4.8 that a D365FO VM already has.
- **Linux without libicu**: set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`; `find refs --xref` is
  then unavailable.
- **Installers**: `D365FO_CLI_VERSION=v0.2.0` makes `install.ps1` / `install.sh` build this tag.
  Building from source needs the .NET 10 SDK.

### Compatibility

- **CLI and bridge** must come from this release together; the protocol between them has no
  version negotiation. `d365fo doctor` warns on a mismatch.
- While the major version is `0`, a minor release may break compatibility
  ([versioning policy](https://github.com/dynamics365ninja/d365fo-cli/blob/v0.2.0/docs/RELEASING.md#versioning-policy)).

### Upgrading from a `main` build made before this release

How much of this applies depends on how old that build is.

**Index** (schema v24):

- An index older than v21 is re-extracted in full by the next `d365fo index refresh` (13 minutes
  for 177 models on a UDE).
- From v21 or v22, the next `index refresh` re-extracts the models that have EDTs.
- The first command after the update builds the new lookup indexes in place (about 15 seconds on
  a full index, which grows by about 115 MB).

**Behaviour that callers may depend on:**

- The MCP adapter is now `d365fo-cli-mcp`. Update `"command": "d365fo-mcp"` in editor
  configuration that means this adapter, and the startup command of an HTTP deployment.
- `find refs` and MCP `find_references` return one row per referencing object. Callers that read
  `items[].method` / `matches` / `path` must pass `--lines` (`lines`).
- A `settings.json` or profile file that does not parse stops the run with `CONFIG_UNREADABLE`
  instead of being read as empty.
- `labels delete` refuses to remove the last definition of a label the owning model still
  references (`--force` overrides), and refuses label file extensions without
  `--allow-extension-label-file`.
- `labels update` changes only the languages it is given text for, and refuses a positional value
  together with several languages.
- `D365FO_BRIDGE_ENABLED=0` now switches the bridge off for writes as well.
- `MCP_SERVER_MODE=read-only` no longer lists or runs `delete_object` (`MODE_NOT_ALLOWED`).
- Writes re-index the model they touched; `--no-refresh` or `D365FO_AUTO_REFRESH=0` opts out.

Every change is described under "0.2.0 change by change" in
[CHANGELOG.md](https://github.com/dynamics365ninja/d365fo-cli/blob/v0.2.0/CHANGELOG.md).

---

## 0.2.0 change by change

The entries behind the release notes above, newest first, for the work since 2026-09-01.

### Fixed — name and label lookups seek the index instead of scanning it

Names are matched case-insensitively and no index served that comparison, so on a full
installation each symbol, method or label check walked a whole table: `validate references`
took over four minutes on one large platform class, and 5 seconds with this change. Where-used
answers for a bare name are faster too.

Index schema v24: the first command after the update builds the indexes in place (about
15 seconds on a full index, which grows by about 115 MB). No re-extract.

### Fixed — `find refs --xref` asks for a member where the compiler writes it (upstream 1.19.0)

`Owner.member` queried the code shape of fields and methods only, and answered an authoritative
zero for the rest.

- Both shapes are queried: `/Tables/T/Fields/f` and the metadata one
  (`Table/T/TableFieldString/f` …) that holds form bindings, relations and entity mappings.
- Enum values (`NoYes.Yes`, `NoYes::Yes`), fields and values a table or enum extension adds,
  methods an `[ExtensionOf]` class adds, and `Form.DataSource.method` are found.
- A name that is no field, method or value is tried as an index or field group, flagged `matched`.
- An empty answer for a name the database does not hold carries `resolved: false`, `scoped: false`
  and a warning instead of reading as "no callers".
- Prefix patterns are resolved one index seek at a time. A bare name the index knows went from
  4.8 s to 2.3 s on a 19M-reference database.
- A metadata source keeps its shape (`Form/SalesTable`, no leading slash).

### Fixed — the text scan does not report a declaration as a reference (upstream 1.19.0)

`find refs <method>` listed every method of that name for its own declaration line. Only a call
further down its body counts now. A table's answer says that metadata uses need `--structural`
or `--xref`.

### Added — `validate references` checks what a name binds to (upstream 1.24.0)

It proved that names exist and never read the declaration behind them.

- **Intrinsic members**: `methodStr`, `staticMethodStr`, `tableMethodStr`, `tableStaticMethodStr`,
  `delegateStr` and `staticDelegateStr` need the member on the named type itself (extension classes
  count, inherited and un-overridden kernel methods do not), of the matching kind
  (`unknown-method`, `wrong-member-kind`). Only the first two were checked, through the whole
  inheritance chain.
- **`coc-target`**: the wrapped method is missing, private, `final` without `[Wrappable]`,
  `[Hookable(false)]`, or the wrapper differs in parameters, static or return type.
- **`handler-target`**: parameters that differ from the delegate's, or a pre/post handler on a
  method that is not hookable.
- **`obsolete-method`**: a call to a `[SysObsolete]` method, an error when its `isError` is true.

The declaration is read from the indexed AOT file, so nothing needs re-indexing.

### Added — ATTR003: attributes stacked on a class method (upstream 1.17.0)

Two attribute lines in a row above a class method are a parse error: xppc answers "Invalid token
'['" and abandons the file. `validate xpp` now reports it and says to merge them into one bracket.
A stack above a class declaration, or on a table or form method, compiles and stays silent. A
bare method whose owner is unknown is a warning.

### Fixed — COC004 accepts `next` in `try`, `finally` and `using` (upstream 1.22.0)

Any block deeper than the method body counted as conditional, so `validate xpp` refused shipped
extensions that compile. Only a block whose header branches or loops does now (`if`, `else`,
`while`, `for`, `do`, `switch`, `case`, `default`, `catch`), including a header that spans lines.
`else { next … }` and a `next` on the line under a braceless `if`, which used to pass, are
reported.

### Fixed — guidance puts data validation and defaults on the table (#293)

The form references and `form-pattern spec` presented the data source `initValue` /
`validateWrite` as the place for validation and defaults, so a rule written that way was
bypassed by every writer but that form.

- `forms-and-navigation` and `form-pattern-scaffolding` send data rules to the table and keep
  data source overrides for form-specific behaviour.
- `table-scaffolding` gains a section on `validateWrite` / `validateDelete` / `validateField` /
  `initValue` with `modify add-method table`.
- `prepare` no longer says `validateWrite` runs for X++ writes: plain `insert()` / `update()`
  do not call it.

### Fixed — `install.ps1` runs on a machine without a K: drive

Looking for an existing checkout ended the installer with `Cannot find drive. A drive with the
name 'K' does not exist.`, because the probe built its path with `Join-Path`, which resolves the
drive. A candidate on a missing drive, `D365FO_CLI_DIR` included, is now just not a checkout.

### Fixed — relations derived from an EDT join on the right field (upstream 1.24.0)

`generate table-relation` joined on a field named after the EDT. An EDT's `<TableReferences>`
(or `<Relations>`) names the field, often `RecId`; it is now indexed, and an EDT with a table
reference but no `<ReferenceTable>` is recognised too. Index schema v23: the next
`d365fo index refresh` re-extracts every model that has EDTs; until then the old name is assumed.

### Fixed — the DMF staging table is typed and keyed like its entity (upstream 1.24.0)

- Every business column was a string. Each is now typed like the table column it stages, read
  from the table's file. A field whose type cannot be read is left out and named in a
  `STAGING_FIELDS_LEFT_OUT` warning, never guessed.
- `StagingIdx` keyed on the first field; it now keys on the entity key, which is mandatory and
  not editable, and the `DataEntity` relation to the entity is written.
- `IsSelected` named `DMFIsSelected` as a base enum, which does not exist: it is the EDT over
  `NoYes`.

A generated entity and its staging table compile with `xppc`.

### Added — the rest of the inherited table data methods (upstream 1.17.0 to 1.22.0)

`prepare` knew 8 of the methods every table inherits. It now knows `modifiedFieldValue` (whose
signature is `(FieldName, int)`, not `modifiedField`'s), `postLoad`, `defaultRow`,
`defaultField`, `toolTipField`, `helpField` and `caption`, and the four `aosValidate*` methods,
reported as not eligible for Chain of Command: a wrapper compiles with a warning and never runs.
All signatures were compiled with `xppc`.

### Fixed — kernel EDTs are known (upstream 1.22.0)

`RecId`, `UserId`, `ValidFromDateTime`, `FieldId` and 79 others are defined by the X++ runtime
and have no AOT file, so every lookup missed them.

- `extendedTypeNum(UserId)` and `--extends UserId` were reported as unknown types, which blocked
  `modify method`. They resolve now.
- Fields on `FieldId`, `TableId`, `RelationType`, `MoneyMST`, `Sha1HashCode` and similar were
  scaffolded as strings. They get the base type shipped metadata uses, also through a custom EDT
  that extends one.

### Fixed — a menu item used twice no longer breaks the menu (upstream 1.23.0)

`generate menu` and `menu-extension` named each element after its target, so one menu item under
two submenus produced two elements of one name and xppc refused the menu ("is not unique"). The
later one is now prefixed with its submenu's name; what it opens is unchanged. The generated menu
compiles.

### Fixed — `add-control --type ReferenceGroup` binds the control (upstream 1.24.0)

`--datafield` was written as `<DataField>`, which a reference group does not have, so the control
was saved bound to nothing. It is now `<ReferenceField>`, with the `<Controls />` collection the
platform writes.

### Fixed — table edits that left the table unbuildable (upstream 1.22.0, 1.24.0)

- `remove-field` left the field in its field groups, and the build failed on a group naming a
  field that is gone. It now removes those entries, and warns which indexes, relations, mappings
  and title fields still use the field; those are not rewritten.
- `add-delete-action` did not see an existing action for the same table and wrote a second one.
- `add-field-group` on a group that exists puts the missing fields into it instead of refusing.
  On a table extension a group of the base table is extended through `FieldGroupExtensions`; it
  used to be declared a second time. `remove-field-group` removes such an extension too. The base
  table is read through the bridge, except for the `Auto*` groups every table has.

### Fixed — `modify add-enum-value` numbers the member when the enum stores values (upstream 1.22.0)

The new member was always written without a `<Value>`. In an enum that stores values it reads
as 0, the first member's, and the next build failed "Duplicate value '0' detected". It now gets
one past the highest value. An enum with `UseEnumValue=No` and an enum extension still get none,
which the platform numbers.

### Fixed — `build --incremental` runs a full build when an incremental one would be wrong (upstream 1.24.0)

`xppc -incremental` recompiles only what changed. A table field moved to an EDT of another base
type built with 0 errors and the next full build failed, and a recompiled data entity lost its
OData actions.

- A model whose tables, EDTs, enums or their extensions changed since the last build, or where an
  element declaring `SysODataActionAttribute` would be recompiled, is built in full. So is one
  whose `ODataExtends.runtime` already lacks actions an entity declares, which is what an earlier
  incremental build leaves behind. `models[].fullBuildReason` and a warning say so.
- "Since the last build" is the compiler metadata of the element, or the last successful build run
  through `d365fo` (remembered beside the configuration), whichever is later. After a Visual
  Studio build the first such build may be promoted once more than needed.

### Fixed — `test run` reports which tests failed (upstream 1.22.0)

SysTestConsole exits non-zero when a test fails, and that run was answered `TESTS_FAILED` with the
last lines of stderr: the result document with the failures was never read. It is now reported
with its counts and failed tests (exit code 2). A `--results` file left by an earlier run is no
longer read as this run's result.

### Fixed — `build` fails when LabelC compiled nothing (upstream 1.22.0)

LabelC can exit 0 without compiling (given arguments it does not take, it prints its usage), and
the build went on to report success with stale label assemblies. The label step now succeeds only
when this run's `-OutLog` says it completed the label compilation with exit code 0; the reason is
in `models[].labels.failure`.

### Fixed — `--install-to` does not write a document the metadata provider refused (upstream 1.22.0)

Any failure of the provider create fell back to writing the scaffold, including one where the
provider had read the document and rejected a value in it. The invalid object reached the model
with only a warning.

- `XML_PARSE_FAILED` and `XML_DESERIALIZE_FAILED` now fail `OBJECT_REJECTED` and write nothing.
- A provider that is unavailable, does not know the model or cannot build the type still falls
  back, as before. All 95 eval goldens deserialize in the provider, so no generator relies on
  the old behaviour.

### Fixed — `modify` no longer reports a change the metadata model drops (upstream 1.24.0)

`modify property` on a Microsoft object writes to its extension, and appended the property to the
extension's root: `Label` or `StringSize` is no member of `AxEdtExtension` or `AxTableExtension`,
the provider skipped it, and the call reported success.

- Before writing, the bridge is asked what it would not store. An element or value the edit added
  that would vanish fails `CHANGE_NOT_APPLIED` and writes nothing, also under `--dry-run`.
- A value the provider only spells differently is written and reported as a warning. What the
  object already carried before the edit is ignored.

### Fixed — an unreadable settings or profile file stops the run (upstream, after 1.25.1)

A `settings.json` or profile file that did not parse (a trailing comma, a `true` where a string
belongs) was read as empty: the run used defaults without saying so, and the next `init` or
`config` save replaced the file with only the keys it was saving.

- Commands and the MCP adapter now fail `CONFIG_UNREADABLE`, naming the file. `doctor` reports
  it, and help, `version` and `config` still run.
- Saving into such a file is refused. A missing or blank file is still an empty one.

### Fixed — `labels delete` removes the whole label, and not one that is still used (upstream 1.25.0)

- The label's ` ;comment` line stayed behind and attached itself to the label above. It now goes
  with the label (also when `rename --overwrite` drops the target), and `undo` restores it.
- `--install-to <MODEL>` deletes from every language of the label file (`--lang` narrows it).
- Removing the last definition of a label the owning model still references fails
  `LABEL_IN_USE`; `--force` overrides. Other models are not scanned, and the reply says so.
- `--dry-run` reports files and references without writing.
- A label file extension is refused without `--allow-extension-label-file`; a Microsoft model,
  or one outside `D365FO_CUSTOM_MODELS`, is refused (`FOREIGN_MODEL`).
- MCP `labels` `action=delete` applies the same checks and takes `installTo`, `dryRun`, `force`.

### Fixed — MCP `labels` `action=create` takes a comma-separated `lang`

`lang: "en-us,cs"` created a folder and a file literally named `en-us,cs` and reported success.
Each language now gets its own file, an existing folder's casing is reused, and a key that
already exists in one of them writes none.

### Fixed — `--install-to` writes into the folder the model has (upstream 1.21.0, 1.24.0)

Label writes (CLI and MCP) and MCP `generate_object` assumed `<root>/<model>/<model>`. For a
package named differently from its model, or a package name passed as the model, they created a
second folder the compiler never reads and reported success.

- The model is now looked up by its own folder or its `Descriptor/<Model>.xml`. A name that is
  no model fails `INSTALL_FAILED` and writes nothing.
- `prepare` `mode=test` reads the TestEssentials reference from the model's own descriptor,
  also under `D365FO_CUSTOM_PACKAGES_PATH`.

### Fixed — `labels update` no longer rewrites languages it was given no text for (upstream 1.21.0)

- `--lang en-us,cs --text en-us=X` wrote the (empty) positional value into `cs`. A language
  without a `--text` now keeps its text, and the reply lists it in a warning.
- A positional `<VALUE>` together with several languages is refused.
- `--file` takes the `--text` of the language in the file name; with none, nothing is written.
- MCP `labels` `action=update` refuses several languages in one call: it takes one text.

### Fixed — `add-control` refuses a control its parent cannot take (#290)

`modify add-control FmForm Grid_Choice --type RadioButton --parent Grid` reported success, and
the form then failed the build with "Child form control of type … is not allowed for parent
control of type …". Nesting a control under a field control reported success too, and the control
was dropped on write.

- Such a request now fails **`CONTROL_NOT_ALLOWED`** and writes nothing. The hint names the
  parent types that accept the control. This covers forms, form extensions (including a parent
  inherited from the base form), `modify batch` and MCP `modify_object`.
- The rule is the compiler's own table, read from
  `Microsoft.Dynamics.AX.Metadata.Validation.dll` by `scripts/emit-metadata-contracts.ps1`. It
  judges the direct parent only: a Group inside a Grid still takes a RadioButton.
- Other pairings now refused include a ListBox or StaticText under a Grid, anything but a TabPage
  under a Tab, and a TabPage at the Design root or inside a Group.

### Added — Form datasources and display-method controls (#283)

An existing form could get new controls but no new datasource, and no control could show a
display method, so a child-datasource grid could not be built from the CLI.

- **`d365fo modify add-data-source <FORM> <NAME> --table <TABLE>`**, with `--join-source` and
  `--link-type` (MCP: `modify_object` `action=add-data-source`, also a `modify batch` step).
  Works on forms and form extensions and only appends. A duplicate name, an unknown table or an
  unknown parent datasource is refused.
- **`modify add-control --data-method <METHOD>`** (MCP: `dataMethod`) binds a control to a
  `display`/`edit` method of a datasource, including `<Class>.<method>` for one an extension
  class adds.
- `modify add-control --datasource` is now checked: a datasource the form does not have fails
  `DATA_SOURCE_NOT_FOUND` instead of being written. Given without a field, it is written onto a
  container such as a Grid, where it used to be dropped silently.

### Added — Structural where-used from the index, no build needed (#249)

"Where is this table bound" had two answers. The X++ text scan sees code only. The compiler's
cross-reference sees everything, but needs `build --xref` first, and on a UDE that build is the
expensive part. The index already holds what answers it: form and query data sources, relations,
field EDTs, menu item targets, privilege entry points, extensions, CoC and event handlers.

- **`d365fo find where-used <NAME>`**, also `find refs <NAME> --structural` (MCP: `find_references`
  with `structural=true`), returns every object that references the name in metadata. Each item has
  `kind`, `name`, `model`, `element` (`DataSources/CustTable`, `Fields/AccountNum`) and `via` (`Table`,
  `RelatedTable`, `ExtendedDataType`, `EntryPoint (Read)` …).
- `byVia` and `byKind` counts come first and are complete; `items` stop at `--limit`. `--kind` and
  `--model` filter the referencing side.
- **No schema change and no re-index.** It is one query over the tables extraction already fills,
  so it follows every refresh. It takes 0.2 s on a 203-model installation (`CustTable`: 1 260
  references), and about 3 s on a cold cache.
- What the index does not hold is named in `notCovered`: X++ code, form control data fields, data
  entity data sources, and fields typed directly on an enum.

### Added — MCP toolsets: advertise only the tools a client needs (#249)

A host injects every advertised tool's schema into every turn: 48 569 characters for the 32 tools.
A client that only reads metadata paid for `generate_object` (9.5k) and `modify_object` on each
message.

- **`MCP_TOOLSETS`** (env var or `settings.json`) and **`d365fo-cli-mcp --toolsets`** take a
  comma-separated list of toolsets and tool names. The toolsets are `read`, `knowledge`, `author`,
  `check`, `index` and `sdlc`, and every tool is in exactly one. `read` is 10 tools and 11 159
  characters, 23 % of the full list.
- Both transports filter `tools/list` and refuse a call outside the selection, naming the toolset
  it belongs to. The selection intersects with `MCP_SERVER_MODE`.
- The `initialize` instructions name the tools the server does not offer, so the model does not
  reach for one. An unknown toolset stops the server at startup.

### Fixed — `modify add-control` writes control types the metadata model declares (#282)

- `modify add-control --type Integer` (or `Int`) wrote `AxFormIntControl`, a type that does not
  exist; it writes `AxFormIntegerControl`. `RadioButton` (`AxFormRadioButtonControl`),
  `MultilineText` (a `String` control with `MultiLine=Yes`) and the `UtcDateTime` / `Radio`
  spellings are corrected the same way, in generated and repaired forms too (#282).

### Added — `labels audit`: labels used but defined nowhere, missing translations, labels nobody uses (#272)

Labels are where an ISV release most often ships a visible mistake: a token used in code or
metadata that no label file defines shows the raw `@ContosoExt:OrderNotFound` to the user, a key
added in one language only is found by a user of another, and unused labels pile up because nobody
can tell they are unused. xppbp reports labels in code as unknown unless it runs with
`-compilerMetadata` after `labelc`, and cannot read other packages' labels at all.

- **`d365fo labels audit --model <M>`** (MCP: `labels` with `action=audit`) runs three checks:
  - `undefined`: tokens used in any metadata property or X++ string literal with no definition.
    Each finding has the object, the element path or method, and the property.
  - `untranslated`: keys missing in some of their file's languages.
  - `unused`: keys nothing in the model uses. With `--all-models`, nothing in the index uses them
    either.
- **Sized for an agent:** `counts` come first and are complete, and each list stops at `--limit`.
  `--check` runs a subset.
- **Where the answers come from:** the model's XML and label files are read from disk (every
  property, every language). Other models' labels come from the index, one query per label file:
  1.5 s for a model on a full installation, against 1 min 40 s when it resolved token by token.
### Fixed — `index optimize` no longer fails on every database (#285)

- `index optimize` failed with "The CommandType 'StoredProcedure' is not supported", and once
  past that would have reported no space reclaimed (#285).

### Added — `modify batch` over many objects in one call, and `--dry-run` (#268)

A clean-up such as setting `OperationalDomain` on every new table was one process per object: about
20 tables took 113 s, a failure halfway left the rest to be sorted out by hand, and agents fell back
to Python scripts that edited the AOT XML around every check.

- **Steps can name their object:** `{"kind":"table","object":"ContosoOrderTable","op":"property",
  "member":"OperationalDomain","value":"Company"}`. With such steps, `modify batch` takes
  `[KIND] [OBJECT]` as optional defaults and applies every object in one process, with one index
  connection and one bridge. Steps are grouped by object, and each object is one read-edit-write.
- **A refused object does not stop the others.** Each object is all-or-nothing. `data.results` has
  one entry per object (steps, ok, data or error). The batch fails `BATCH_PARTIAL` when some objects
  were written and some refused, and `data.undo` names the `d365fo undo --steps N` that reverts it.
- **`--dry-run`** reads each object and applies the steps in memory, then reports what would change.
  Nothing is journaled or written. It works on a one-object batch too.
- `--operations-file -` reads the steps from stdin. `op` is accepted for `operation`.
- **MCP:** `modify_object` takes the same steps in `operations`, and `dryRun`. `kind` and `name`
  are no longer required when the steps name their objects.
### Added — Versioned releases (#284)

- One version in `Directory.Build.props` (`0.2.0-dev`) for the CLI, `d365fo-cli-mcp` and the bridge.
  `d365fo --version`, `d365fo version` (now with `commit` and `informationalVersion`),
  `d365fo schema`, MCP `serverInfo`, the bridge ping and SARIF output report it, in place of
  four different hard-coded or default values.
- `d365fo doctor` adds `bridge.version`: a warning when the bridge is a different build.
- `D365FO_CLI_VERSION=v<version>` makes `install.ps1` / `install.sh` install that release tag.
- A tag `v<version>` publishes a GitHub release with self-contained archives and checksums.
  Policy and steps: `docs/RELEASING.md`.

### Added — `modify add-method` adds an instance or static method to an existing object (#256)

`modify method` only changes a method that exists, and a new name failed `METHOD_NOT_FOUND`, so
adding a method meant a trip to Visual Studio or rewriting the class.

- **`d365fo modify add-method <class|table|form> <OBJECT> <METHOD> --source <XPP>`** (or
  `--source-file <PATH>`) appends one `<Method>` through the bridge. The declaration and every other
  member stay as they were. The source is the whole method and is stored as given, so `static` in
  its signature makes a class method. The result reports `isStatic`.
- **Refused, with nothing written:** a name the object already has (`ALREADY_EXISTS`, pointing at
  `modify method`), a source that declares no method, several methods, another name or unbalanced
  braces, a kind without callable members, an object the index does not know, and an object of a
  model outside `D365FO_CUSTOM_MODELS`. A method added to an extension would be a member of the
  extension class instead, so the command says to add it there rather than redirecting.
- **Same gate as `modify method`:** reference and BP validation block on errors, the pre-image is
  journaled for `undo`, and the model is re-indexed after the write.
- **MCP:** `modify_method` takes `add=true` with `source`.

### Fixed — a method declared `static void main(…)` is indexed as static

The extractor looked for ` static ` in the trimmed signature line, so a declaration that starts with
the modifier was stored with `IsStatic = 0`. It now matches the word in the part before the
parameter list. Schema v22 fixes the flag of rows already in the index from their stored
signature, with no re-extract.
### Fixed — the Copilot skill names the path of each topic file (#264)

The topic table of `skills/d365fo-cli/SKILL.md` listed bare ids (`table-scaffolding`), and
Copilot in Visual Studio looked for `.github/table-scaffolding.md`, which does not exist. Each
row now links `references/<id>.md`. The section also says where the folder sits in an installed
repo, and that `d365fo knowledge get <id>` returns the same text when the file tool cannot open
files outside the solution.

### Changed — the MCP adapter is `d365fo-cli-mcp`

The sibling project `d365fo-mcp-server` is published on npm as `d365fo-mcp` and installs a command
of that name. This repository's adapter had the same one, so neither a PATH nor an editor config
said which of the two it meant.

- The adapter binary and its MCP `serverInfo.name` are now **`d365fo-cli-mcp`**. Change
  `"command": "d365fo-mcp"` in editor configs that mean this adapter, and the startup command of an
  HTTP deployment. The npm command `d365fo-mcp` is unaffected.
- `GET /health` reports `service: "d365fo-cli-mcp"`, and `d365fo connect` warns when the server it
  is pointed at is `d365fo-mcp-server`.

### Added — the commands agents guess now run, and an unknown sub-command names the real ones

In a sample of real agent sessions, 15 of 43 failed CLI calls were commands the agent guessed
and the CLI did not have. The error said only "Run the command with --help", so the next call
was a retry, a `--help` lookup or a fall-back to grep. The guesses came from the MCP tool
names (`get_method`, `find_tables_by_field`) and from the shapes of neighbouring commands.

- **`get method <Owner> <method>` and `get method <Owner>.<method>`** read one method's source
  without naming the owner's kind. The kind (class, table or form) comes from the index, and the
  answer is the one `read <kind> <Owner> --method <method>` gives, `--lines` and `--around`
  included. A name that is both a table and a form resolves to the kind that declares the
  method. When both declare it the call is refused with the `--kind` choices in the hint.
- **`find tables-by-field <Field>`** is an alias of `find fields`, named like the MCP tool.
- **`search form|menu-item|map <Name>`** runs `search any <Name> --kind form|menuitem|map`.
  It used to become `search any form <Name>` and fail on the stray second word.
- **`get class|table|form <Name> --source`** runs `read class|table|form <Name>`. Every other
  option is passed on, so one `read` does not take fails instead of being dropped.
- **An unknown sub-command lists the valid ones inline in `error.hint`**, with "Did you mean"
  for the closest one by edit distance (`find field` → `find fields`). An unknown top-level
  command lists the commands the same way.
- **`labels resolve` (and `resolve label`) take several tokens** and answer one result per
  token, in order, with `found`, `items` and a `notResolved` list. One token answers exactly
  as before. The call fails only when none of the tokens resolves.

### Fixed — `modify batch --help` no longer crashes

`--help` died with `UNHANDLED … Encountered malformed markup tag`: the `--operations`
description holds a JSON example, and Spectre.Console reads `[…]` in a description as markup.
The brackets are escaped. A new test renders `--help` of every registered command and branch,
where before only the `generate` sub-commands had one.
### Fixed — `find references @Label` finds the label, in code and in metadata

`find references "@SYS340678"` turned the needle into `\b@SYS340678\b`. `@` is not a word
character, so the `\b` before it matched only after a letter or digit, never after the quote or
space a label follows, and every disk scan for a label answered zero. And labels are mostly used
in metadata properties (a field's Label, a control's Text), which the search never read. With
`--all-models` it scanned method bodies of every standard model for five minutes, timed out, and
could not have found anything.

- **A label token is matched as a whole token**, on the disk scan and in the source index:
  `@SYS12` does not match `@SYS123`, nor `@File:Key` match `@File:Key2`. A source-index hit is
  checked against the method body, because the FTS tokenizer reads `@File:Key` as the words
  `File Key`.
- **The answer has a `properties` list**: each metadata property that holds the label, with
  `kind`, `name`, `model`, `element` (`Fields/AccountNum`, `Design/TabGeneral/OkButton`) and
  `property` (`Label`, `HelpText`, `Text`, `Caption`, …). The index's `Label` columns answer
  every model in well under a second (`via: index`). The XML is read, for every property, for
  the default scope (custom and source-indexed models) or the model `--model` names
  (`via: disk`). `coverage.properties` says which models were answered which way.
- **`--all-models` widens only the X++ code scan.** The XML of standard models is not read
  for properties, since the index answers their Label properties: reading tens of thousands of
  files for the rest would turn a one-second answer into minutes. Name the model with `--model`
  to read its XML.
- **The disk scan of method bodies reads each file as text first** and parses it only when the
  needle occurs in it. On a test set of 8,000 files this halved the scan (1.7 s to 0.9 s). Every
  needle benefits, not only labels.
- An unknown label gets a `hint`, as an unknown symbol does.
### Added — `get entity` takes the OData entity set, and `find menu-items` says which menu items open a form

Two lookups agents needed and did not find in the index, so they asked a live environment
instead, where 15 of 22 menu-item lookups timed out at 60 s.

- **`get entity <Name>` resolves the `PublicCollectionName` too**, the entity set an
  integration error or a `/data/CustomersV3` URL names. It matched only the AOT name and the
  `PublicEntityName`, while `search entity` matched all three. The AOT name still wins over a
  public name, and the answer's `matchedOn` (`name`, `publicEntityName`,
  `publicCollectionName`) says which one matched. MCP: `get_object_info(objectType=entity)`.
- **`find menu-items <Object>`** lists the Display, Action and Output menu items whose Object is
  exactly that name (case-insensitive), custom models first, with kind, object type, label and
  model. Before, the only route was `search any <X> --kind menuitem`, a substring match over
  names and objects that nobody reached for. An empty answer for a name the index does not know
  says so. MCP: `search(type=menu-items, query=<Object>)`.
- **`get menu-item` states what the item opens.** A menu item's XML omits `<ObjectType>` when it
  is `Form`, which is most display menu items, so `objectType` came back null. It now reads
  `Form` with `objectTypeIsDefault: true`. A `MENU_ITEM_NOT_FOUND` hint points at
  `find menu-items` for a name that is an object rather than a menu item.
### Fixed — `modify property` sets one child of a property such as `SubscriberAccessLevel`

`SubscriberAccessLevel` is not a value but an `AccessGrant` with six children (Correct, Create,
Delete, Invoke, Read, Update). `modify property table <T> SubscriberAccessLevel --value …` replaced
those children with text, and the bridge refused the result with `XML_DESERIALIZE_FAILED …
Expecting state 'Element'.. Encountered 'Text'`. Nothing was written, but there was no way to make
the change with the CLI, so agents fell back to editing the XML by hand. The property name was not
checked either, so a misspelled one was written as an element the AOT reader drops.

- **A dotted name sets one child**: `modify property table <T> SubscriberAccessLevel.Read --value
  Allow` (MCP `modify_object` `action=property`, `member=SubscriberAccessLevel.Read`). The parent
  and the child are created when missing and land in contract order. Existing siblings are kept.
- **A plain value for a property with child elements is refused before any write**, with
  `error.hint` naming the dotted form, the child names and the values they take.
- **Every name on the path is checked against the object's AOT contract**, the way
  `field-property` already checks a field's, and an enum-typed value against its enum. A
  misspelled property or child, a collection (`Fields.Name`) or a value (`Label.Text`) is refused
  with `BAD_INPUT` and the object is untouched. Properties written to an extension are not checked,
  as before, because an extension's root has members of its own.
### Fixed — `review diff` works in a linked worktree and from a subfolder (#255)

`review diff` and MCP `get_workspace_info(changes=true)` refused to run with `NOT_A_GIT_REPO`
unless the directory they were given held a `.git` folder. In a linked worktree (`git worktree
add`) `.git` is a file, and in any subfolder of a repository there is no `.git` at all, so both
were refused although `git diff` itself works there.

- **The work tree is resolved with `git rev-parse --show-toplevel`.** `--repo` (MCP `repo`) and
  the current directory may now be the repository root, any folder inside it, or a linked
  worktree. Changed files are read from the resolved root, which is where `git diff --name-only`
  paths are relative to, so the rule pass also runs from a subfolder. The diff still covers the
  whole work tree.
- **The result names the root it reviewed** in a new `repo` field.
- **A path that is not inside a work tree is still `NOT_A_GIT_REPO`**, and a missing `git` is now
  `GIT_NOT_FOUND` with a hint instead of an unhandled exception.
### Added — `get class --brief` and `get form --brief`

Through the bridge, `get class` returns every method's full source and `get form` returns the
whole AxForm. Measured on a real installation: a 15-method custom class came back as 23.7k
characters (20.6k of them method bodies), a 300-method standard class as 238k, a custom
details-transaction form as 200k and `SalesTable` as 760k. That is the right answer before an edit
and far too much for "what does this class offer" or "which tables does this form show".

`--brief` returns a summary, from the bridge when it answers, else from the index:

- class: properties, and each method's name and signature (from the index) without its body.
  Without a signature, the return type and the flags that are set. From the index, inherited
  methods are counted, not listed.
- form: properties, the design's pattern, style and caption, each data source with its table,
  join source, link type, field count and method names, the top-level controls with how many
  controls each holds, and the form's method names.

On the same objects: 2.1k, 23k, 5.8k and 20k characters. The default output is unchanged. MCP:
`get_object_info(objectType=class|form, detail=brief)`, from the index. The router skills now
point at `--brief` first for classes and forms, as they already did for tables.
### Fixed — the grounding gate no longer flags objects the same command writes

The gate proves the generated X++ against the index, and a command that writes several objects
writes its companions in the same run, so they are not in the index yet. `generate workflow`
warned on every scaffold that the query its WorkflowDocument returns (`queryStr(XQuery)`) was
unknown, although the command writes `XQuery` itself. `sysoperation` did the same with its
contract class, `business-event` with its contract, and `number-sequence` with the EDT it
creates. Under `D365FO_GROUNDING_ENFORCE=true` the same finding refused the write, so these four
commands could not run at all with enforcement on.

`GroundingGate.Check` takes the names the command writes (`generatedObjects`). An unknown-type or
unknown-intrinsic-target finding about one of those names, or a required symbol that is one of
them, counts as verified. Every other finding stays: a misspelt name the command does not write
is still reported. The four commands pass their companions.
### Fixed — `find refs --xref` labels and filters reference kinds by the compiler's enum

The cross-reference database stores `[References].Kind` as the compiler's
`Microsoft.Dynamics.AX.Framework.Xlnt.XReference.CrossReferenceKind` (XReferenceProviders.dll):
0 Any, 1 MethodCall, 2 TypeReference, 3 InterfaceImplementation, 4 ClassExtended, 5 TestCall,
6 Property, 7 Attribute, 8 TestHelperCall, 9 Tag, 10 MethodOverride. The CLI read the ids as
Declaration, Set, Read, Call, Reference, Type, Extends, Implements, so a method call was reported as
`Set`, and `--kind Call` filtered on id 3, interface implementations, and found no callers.

- **Labels follow the enum:** `Any`, `Call`, `Type`, `Implements`, `Extends`, `TestCall`,
  `Property`, `Attribute`, `TestHelperCall`, `Tag`, `Override`.
- **`--kind` (MCP `kind`) also takes the enum's own names**, such as `MethodCall` or
  `ClassExtended`. The old labels `Declaration`, `Set`, `Read` and `Reference` named no kind the
  database stores; they are now refused with `BAD_INPUT` and the list of kinds.
- Help texts, the MCP tool description and the tests use the new labels.
### Fixed — `d365fo build` on a UDE writes compiled metadata next to the model, not into the platform

`d365fo build` passed xppc `-compilermetadata=<FrameworkDirectory>`. xppc writes a package's
compiled metadata there, so every custom package built on a UDE left a copy of itself in the
FrameworkDirectory (`<Package>\XppMetadata` only, no `Descriptor` or `bin`). Visual Studio's "Build
models" writes it into the ModelStoreFolder, next to the source. The stale copy can shadow the
source on the next build: an object that the copy lacks fails with
`CompilerMetadataWriteBackFailure` ("Failed to write metadata back to the file … This is often due
to the file being read-only"), although the file is writable and Visual Studio builds the model.

- **`-compilermetadata` is the model's own root**, as in Visual Studio. On a VM, where the model
  and the platform share `PackagesLocalDirectory`, the arguments are unchanged.
- **Copies left by an earlier build stay** until removed by hand: in the FrameworkDirectory, delete
  the folders of your own packages that hold nothing but `XppMetadata`. The platform's packages
  all have `Descriptor` and `bin`.
### Fixed — `index sync <Model>` works from a folder that has a subfolder of that name

`d365fo index sync MyModel` failed with `BAD_INPUT` ("Could not tell which model 'MyModel'
belongs to") when the current folder had a subfolder named `MyModel`. That is the usual case
in a repository that keeps the model's metadata in a folder of the same name, and
`index sync <Model>` is the command `doctor` recommends for a stale model. The bare target was
read as a path because a folder of that name existed. A bare target is now a model name unless
it contains a path separator or is an existing file (`Foo.xml` typed from inside an `Ax*`
folder). The decision moved to `IndexSync.SplitTarget`, with tests.
### Fixed — an unreachable cross-reference server is reported after one timeout, not three

When the direct `--xref` query could not reach the server (not found, not started, connect timeout),
the bridge fallback connected to the same server again, and so did the coverage probe. All of them
read `D365FO_XREF_CONNECTIONSTRING`, so each waited out the same connect timeout: about 74 s before
the error against a stopped or wedged LocalDB on a UDE.

- **No fallback for an unreachable server.** The direct query opens the connection first and marks
  a failure where no server answered (SQL error -2, -1, 2, 26, 40, 53, 258, or any severity-20 transport failure before the handshake, which is how LocalDB reports a missing or wedged instance). The bridge fallback
  and the coverage probe are then skipped, and the message says so. A failure a server answered
  (login, certificate, missing database) still falls back. The bridge's other SQL client can get
  past a certificate check that Microsoft.Data.SqlClient refuses.
- **A LocalDB hint.** For a `(LocalDB)\<instance>` connection string the hint names
  `SqlLocalDB info`, and `SqlLocalDB stop` for an instance that stays `Stopped` while `start` fails.
- The connect timeout is left as it is. LocalDB starts on the first connection, and on a UDE that
  took 15 s or more. A shorter timeout would turn a slow start into a failure.

### Fixed — EDT base types are in the index, so generated fields get their real type (#233)

Every EDT in the index had an empty `BaseType`: the extractor read it off the root element
name, which is always the abstract `<AxEdt>`, while the type is in the `i:type` discriminator.
Every scaffolder that types a field from the index then fell back to a name guess that defaults
to String, so `generate table --field Amt:AmountCur` wrote an `AxTableFieldString` (NVARCHAR) for
a Real, and `RefRecId` and `Counter` fared the same. A field's base type cannot be changed after
creation, so the fix was delete and recreate.

- **The extractor reads `i:type`** (`AxEdtReal` → `Real`, `AxEdtInt64` → `Int64`, `AxEdtEnum` →
  `Enum` with its `EnumType`, and so on). Schema v21 clears every model's fingerprint, so the
  next `index refresh` re-extracts everything once (13 minutes for 177 models on a UDE).
- **`generate table`, `generate map`, table `generate extension` and `modify add-field`**, and
  MCP `generate_object` for tables and maps, type each field from its EDT's base type, walking
  `Extends` when the EDT row has none. A field whose type is a base enum rather than an EDT is
  written as `AxTableFieldEnum` with `<EnumType>` and no `<ExtendedDataType>`.
- **`generate edt --extends X`** without `--base-type` takes the concrete `AxEdt*` type of `X`.
- **The name heuristic is the last resort and says so**: a type the index knows neither as EDT
  nor as base enum is still guessed, with an `EDT_BASETYPE_UNRESOLVED` warning naming each guess.
- **`get table --brief`** (and MCP `detail=brief`) reports an EDT field's base type (`Real`,
  `Int64`, …) instead of `ExtendedDataType`.
### Fixed — `modify method --body` no longer deletes the method's signature (#231)

`--body` is documented as "statements only — no signature/braces", but the engine wrote it as
the whole `<Source>`. A caller who followed the help got `ok: true` and a method reduced to its
statements: the doc comment, the attributes, the signature and the braces were gone, and the
class no longer compiled. The MCP `modify_method` tool did the same with `body`.

- **`--body` (MCP `body`) now replaces only what sits between the method's outer braces.** The
  doc comment, attributes, signature and braces are kept, and the statements are indented one
  level inside the method in the method's own style (tabs or spaces, CRLF or LF). The brace
  pair is found on the lexer-masked source, so a brace in a string, a comment or a doc comment
  does not count.
- **A full declaration passed as a body is refused** with `BAD_INPUT` before the bridge is
  touched: text that starts with a `///` doc comment, an attribute, or a signature followed by
  its block. Statements that open a block (`if`, `while select … where`, a container
  assignment, a local function followed by more statements) still pass.
- **A method with no body is refused** rather than given one: no braces (`METHOD_BODY_NOT_FOUND`),
  an `abstract` method or a `delegate`, an interface method, or a macro-declared method.
- **`--source` (MCP `source`) replaces the whole method**, signature included, for the callers
  who passed the full method as `--body` to work around this. It must declare exactly one
  method, named like the one being replaced. Exactly one of `--body` and `--source` is
  required. The result reports `mode: body | source`, and `newBody` is now the `<Source>` as
  written.

### Added — table field properties, `exist()` naming and smaller fixes from a skill rewrite (#232)

- **`modify field-property <TABLE> <FIELD> <PROPERTY> --value <V>`** (MCP `modify_object`
  `action=field-property`, `property`, `value`; also a `modify batch` step) sets one property of an
  existing table field: `AllowEdit`, `AllowEditOnCreate`, `Mandatory`, `Visible`, `HelpText`,
  `IgnoreEDTRelation`, `StringSize`, …. The name and, for an enum-typed property, the value are
  checked against the field type's AOT contract (`AxTableFieldReal` has no `StringSize`; NoYes takes
  `Yes`/`No`, `true`/`false` accepted), so a typo is refused instead of written as an element the
  reader drops. `Name` is refused with a pointer to `rename-field`. Through an extension, only a
  field the extension adds can be changed. Journaled for `undo` like every `modify`.
- **`modify add-field --no-edit --no-edit-on-create`** (MCP `noEdit`, `noEditOnCreate`) write
  `AllowEdit=No` / `AllowEditOnCreate=No` with the new field, the usual shape of a key field.
- **`generate find-methods` writes `exist()`**, the standard application's spelling
  (`CustTable::exist`), instead of `exists()`. `--exist-name exists` (MCP `existName`) keeps the old
  name. The local buffer is camelCase with a leading prefix lowered as a whole (`XYZPilotTable` →
  `xyzPilotTable`, was `xYZPilotTable`); `--var <name>` (MCP `var`) sets it.
- **`--apply-to` leaves no `<Table>.xml.bak` in the model folder** (`find-methods`,
  `table-relation`). The previous file is journaled, so `d365fo undo` restores it, and the sibling
  no longer ends up in source control.
- **The first bridge request after the process starts gets 60 s** instead of the 10 s per-request
  budget, since it also loads the metadata assemblies. A cold `generate … --install-to` no longer
  times out on `createObject` and falls back to the raw scaffold.

### Fixed — `validate references` no longer fails valid code on kernel enums and types (#230)

`RangeStatus::Hidden`, `DialogButton::No` and similar kernel enums live in the AOS binaries, not
in the metadata XML, so the index cannot prove them. A `Type::member` access on a name outside the
kernel allow-list is an error (that is how a hallucinated class is caught), so valid code exited 2.

- **The kernel allow-list knows more names**, each checked absent from a full 10.0.2790 index:
  `RangeStatus`, `DialogButton`, `FormReferenceControl`, the remaining kernel form controls
  (`FormTimeControl`, `FormGuidControl`, `FormContainerControl`, `FormRadioControl`,
  `FormHtmlControl`, `FormImageControl`), `FormBuildDataSource`, `QueryBuildDynalink`,
  `QueryOrderByField`, `DictMethod`, `DictFieldGroup`, and the event-handler argument classes
  (`XppPrePostArgs`, `FormControlEventArgs`, `DataEventArgs`, `ValidateEventArgs`,
  `ValidateFieldValueEventArgs`).
- **Kernel members of `Args`** (`dataset`, `openMode`, `copyCallerQuery`, `lookupRecord`) are
  accepted. The indexed `Args` carries only part of its members, so `_args.dataset()` was
  reported as unknown.
- **`D365FO_KERNEL_TYPES`** adds names to the allow-list (comma or semicolon separated, env,
  profile or `settings.json`), so a kernel type the list does not know yet no longer needs a new
  release. It applies wherever the allow-list does: `validate references`, MCP
  `validate_code`, `modify method` and the `generate` grounding gate. The `unknown-type` message
  names it.
- A hallucinated `Type::member` on a name that is neither indexed nor allow-listed is still an
  error.

### Performance — `find refs <Name> --xref` seeks a bare name of a known kind

A bare name was matched as a node anywhere in a path: `%/X` and `%/X/%`, ORed into the query. A
leading wildcard cannot use the `Names.Path` index, so SQL Server scanned every name. On a UDE
cross-reference database (6.1M names, 28.5M references) that took about 60 s, past the 30 s command
timeout, and `find refs DynTpmDealTable --xref` never answered. Member, label and AOT-path queries were
already exact and fast.

- **The local index names the kind.** The owner lookup the coverage check already makes now reports
  every kind the name is (`table`, `class`, `form`, `edt`, `enum`; a table and its form often share
  a name). The query then matches the object and its children in both path forms the compiler writes,
  `/Tables/X` for code and `Table/X` for metadata such as a form control bound to a field group. Every
  term is an exact path or a prefix, so it seeks. Measured on that database: 62 s before, 0.15 s
  after, for 2,268 of the 2,388 references the old match found.
- **What is no longer pooled in.** The other 120 references point at a different symbol that only
  shares the name, such as a form data source called `DynTpmDealTable`
  (`/Forms/X/DataSources/DynTpmDealTable/Methods/active`). That is the same kind of false match the
  `%/X%` → `%/X` change removed for prefixes. On a 10.0 xref database `CustTable` (table and form)
  likewise stops pooling in member variables named `custTable`, query/entity data sources named
  `CustTable` (their own reference to the table is still found) and the `CustTable` menu item. Ask
  for such a node by its AOT path, e.g. `find refs /MenuItemDisplays/CustTable --xref`.
- **A name the index does not know is asked of the database.** Before falling back, one exact `IN`
  over every known root (`/Enums/NoYes`, `Enum/NoYes`, `/DataEntityViews/X`, …) tells which kinds
  the name is in the cross-reference database itself, so a platform name outside the local index
  (`NoYes`: timeout before, 6 s after on a 4.9M-name database) or a view, map, data entity or
  query seeks too. A kind the index knows is never widened by the probe. Only a name with no object
  of those kinds in either place keeps the old match and scans. The answer lists the kinds it
  matched as (`objectKinds`).
- **Unknown kinds keep the old match.** A name the index does not know and the probe does not find
  is still matched anywhere. An older bridge ignores the new `objectKinds` argument and does the
  same.
- **The answer says how it matched**: `match: "object"`, `"anywhere"` or `"exact"`.

### Fixed — `generate` writes multi-object scaffolds into the right folders of a separate model store

Seen on a unified developer environment, whose model store is not `PackagesLocalDirectory`. Three
calls of `generate workflow` needed three manual steps.

- **`--install-to` finds a model under `D365FO_CUSTOM_PACKAGES_PATH`.** The model folder came from
  the metadata bridge alone, and its provider only knows `D365FO_PACKAGES_PATH`, so every install
  into a custom model failed `INSTALL_FAILED` until the standard packages path was pointed at the
  model store by hand. The lookup is now one shared resolver (custom roots on disk, then the
  bridge, then the standard root on disk), the same one `index sync` and `verify project` use, and
  the refusal names the roots it searched.
- **Each object goes to its own `Ax*` folder when `--out` is inside a model.** Multi-object
  commands put every companion next to the first file, so `generate workflow --out
  …\AxWorkflowTemplate\X.xml` left the document class, the query, the approval and the CoC class
  in `AxWorkflowTemplate\`, where neither Visual Studio nor the compiler looks. The same bug was
  in `custom-service`, `number-sequence`, `report` and the entity staging table. An `--out` in a
  plain staging directory still keeps everything together.
- **New `--project <rnrproj>` on every `generate` command** lists each written object in that
  Visual Studio project, in the `<Content>` shape Visual Studio writes, and journals the entry so
  `undo` removes it. The automatic registration only looks next to the model folder, which a repo
  with `Projects\` and `Metadata\` side by side never matches. The project file is edited as text,
  so the rest of it stays byte-for-byte as it was.
- **A write refused by the path guard says which setting admits the root**
  (`D365FO_CUSTOM_PACKAGES_PATH` or `D365FO_WORKSPACE_PATH`), and the write roots are one list on
  `D365FoSettings` instead of four copies.

### Changed — leaner output where it cost tokens and told nothing

Measured on a real installation: `get table` for one 60-field custom table returned 42.7k
characters (fields 24k, field groups 12k, relations 7k), captured `--help` carried colour
escapes, and the default MCP server sent no instructions at all.

- **`get table --brief`** (MCP `get_object_info(objectType=table, detail=brief)`) returns the
  table's properties, each field's name, type and EDT, index names with their fields, and the
  relations the table declares with their related table, plus `methodCount`. The default
  output is unchanged. `--brief` with `--include` or `--merged`, and `detail=brief` for another
  object type or with a slice flag, are refused rather than ignored.
- **No ANSI escapes when stdout is redirected, or when `NO_COLOR` / `TERM=dumb` is set.**
  Spectre picks ANSI support from the terminal type, so under Git Bash `d365fo search --help >
  help.txt` wrote escapes into the file. An interactive terminal is unchanged.
- **The SDK stdio MCP server sends `instructions`** in `initialize`: about 980 characters of
  routing guidance (which tool first, prepare then generate then validate, `get_knowledge` for
  the rules), restated from the `d365fo-cli` skill's tool mapping. Clients without the skill,
  such as Claude Desktop, had 32 tool schemas and no word on which to use. `--legacy` and
  `--http` keep sending the full rule canon.

### Changed — the argument shapes agents try first now work

Measured over a month of agent sessions on a real installation: 16 of 46 `d365fo` invocations
were `--help` lookups, most after one of these three shapes failed with a usage error.

- **`d365fo search <QUERY>` runs `search any <QUERY>`.** It failed with "Unknown command
  '<QUERY>'". The rewrite happens only when the word after `search` is not an option and not a
  sub-command, so every strict form parses exactly as before and `search class X` is still
  `search class`. (Spectre cannot do this with a branch default command: it only runs one when
  nothing follows the branch.)
- **`d365fo security <NAME>` runs the new `security any <NAME>`** (MCP `security_info(mode=any)`).
  It returns the role, duty or privilege of that name, in that order, and otherwise the coverage
  of the object it names under every entry-point type, menu item and table that secures it, so a
  caller no longer has to know the literal entry-point type `security coverage --type` wants.
  `resolvedAs` says which, `alsoMatched` lists the other kinds. A name nothing knows fails
  `SECURITY_NOT_FOUND` rather than answering an empty coverage that reads as "nobody has access".
- **`validate references` and `validate xpp` accept `--file <PATH>`** as well as the positional
  `FILE`. The agent prompt and four skill topics already documented `--file`, which neither
  command accepted. Two different paths are refused with `BAD_INPUT`.
- An unknown sub-command (`d365fo get ContosoDealTable`) now says that the branch takes a
  sub-command before the name and points at `d365fo get --help`, instead of the generic hint.

### Added — writes re-index the model they touched

No write refreshed the index. An agent created a table, then `generate entity --table` answered
`TABLE_NOT_FOUND`. The workaround, `index refresh --model` after every write, was easy to forget and
without `--index-source` cleared the model's method-body index, so `find references` lost its hits.

- **Every journaled write re-syncs its model before the result is returned.** `generate` (with
  `--install-to`, or `--out` into a model under a configured root), `modify`, `delete`, `undo` and
  the label writers, on the CLI and through MCP. The result carries
  `data.indexRefreshed: { model, elapsedMs }`, and the stale "Index not auto-refreshed" warning is
  dropped once the refresh succeeded. A failed refresh is a warning, never a failed write.
- **The method-source index survives.** Whether the model had method bodies in `MethodSourceFts` is
  read before the sync and passed on.
- **Only writes under a configured packages root.** A scaffold written with `--out` to a scratch folder
  is not part of the index, so it is not refreshed (and a test model sharing a standard model's
  name cannot trigger a re-extract of the real one).
- **Opt out** with the global `--no-refresh` or `D365FO_AUTO_REFRESH=0`.
- **The daemon watcher covers the custom roots.** It watched `D365FO_PACKAGES_PATH` only, so an
  edit to a custom model on a UDE was never seen, and it re-read a model through a bare extract that
  found no custom root and dropped the method-source index. It now watches every configured root,
  includes `*.label.txt`, and re-syncs through the same per-model path a write uses.

### Added — `build --xref` fills the cross-reference database, and `find refs --xref` says when it is empty

`find refs --xref` on a custom symbol failed `XREF_UNAVAILABLE … did not respond within 10s`. Two causes:
nothing writes DYNAMICSXREFDB for a custom model on a developer machine (the CLI's own xppc call passed
no cross-reference switches, and UDE and `pac` deployments do not either), and the bridge gave a query
over the whole standard application 10 s while the database itself allows 15 s to connect and 30 s to run.

- **`d365fo build --xref`** (MCP `sdlc action=build xref=true`) passes xppc's documented switches
  (`-xref`, `-xrefSqlServer=`, `-xrefDbName=`, from `xppc.exe -?`) with the server and database read
  from `D365FO_XREF_CONNECTIONSTRING`, so the build writes where the reader looks. In a multi-model
  build every model but the last gets `-norecreatecrossrefindexes`, as xppc's help asks; when the build
  stops before its last model, an `-xrefonly` run of the last model that compiled recreates the
  indexes anyway (payload `xrefIndexes`). A SQL login
  in the connection string, or `--engine msbuild`, is refused rather than dropped.
- **An empty xref answer over a module with no rows is refused**, with the build that fills it:
  "DYNAMICSXREFDB has 0 rows for module CCTPM … `d365fo build --model CCTPM --xref`". An answer with
  rows from other modules is kept with a warning, and a failed query over such a module names that
  cause next to the transport error. Both the direct query and the bridge fallback, and both CLI
  `find refs --xref` and MCP `find_references xref:true`, are judged alike. The coverage probe is one
  parameterised existence query per module over the same direct connection, with a new bridge method
  `xrefCoverage` as its fallback. When the index records no package folder for the symbol's model,
  coverage is unknown: an empty answer stays an answer, with a warning naming the build, rather than
  a guess from the model name.
- **Cross-reference bridge calls (the fallback) get a 60 s budget** instead of the 10 s metadata one,
  so a slow query ends with the database's own error.

### Changed — `find refs` answers "who uses X" by name, and `--xref` no longer needs the bridge

Follow-up to the outside CLI vs XRef DB vs grep benchmark, which measured `find refs` at 3–30×
the tokens of the cheapest route and put the cheapest, most complete route — the XRef DB —
behind the most setup.

- **Names-only by default.** `find refs` (and MCP `find_references`) returns one row per
  referencing object with its matching methods — no sample lines, no paths — and on the FTS
  path opens no source file at all. `--lines N` (`lines: N`) restores one row per method with up
  to N sample lines and the path. `--limit` caps objects; more method hits are read underneath,
  so the object list is not cut short by objects with many matches. `find related refs` uses the
  same answer. **Breaking:** callers that read `items[].method` / `matches` / `path` must pass
  `--lines`.
- **`--xref` queries `DYNAMICSXREFDB` directly** through `Microsoft.Data.SqlClient`
  (`D365FO_XREF_CONNECTIONSTRING`, default local SQL with integrated auth; `Encrypt` defaults to
  `Optional` when unset, as the bridge's client always did). The bridge is the fallback when
  `D365FO_BRIDGE_ENABLED=1`; both run one shared query (`D365FO.Core/Xref/XrefQuery.cs`,
  compiled into the net48 bridge as shared source). The names-only answer is one row per
  object with its module, reference kinds and members; `--lines 1` returns the per-reference
  rows with line and column. MCP `find_references` gains `xref: true`. The names-only query
  aggregates in SQL (one row per source path and kind, with a count), so a method that reads a
  field 300 times does not use up the row budget before the next object is reached.
- **Proven against SQL Server.** `XrefLiveSqlTests` (opt-in, `D365FO_TEST_SQLSERVER`) runs the
  real query, connection-string default included, on a seeded throwaway database; run against
  SQL Server 2022 in Docker, together with the trimmed single-file binary.
- **Fixed — `--xref --kind Call` undercounted.** The reference-kind filter ran on the rows
  `TOP` had already cut, i.e. "the Calls among the first N references of any kind". It is now
  in the `WHERE` clause.
- **Fixed — a bare name pooled its prefixes.** The XRef match for `SalesLine` included
  `%/SalesLine%`, so `SalesLineType`, `SalesLine_IN` and every other object whose name merely
  starts with the symbol counted as callers. It now matches the name as a whole path node, and
  `LIKE` wildcards in the name (`_`, `%`, `[`) match literally — `SalesLine_IN` no longer
  matches `SalesLineXIN`.
- **Fixed — an unknown text-scan `--kind` matched nothing.** `--kind clas` passed through and
  returned an empty answer; it is now `BAD_INPUT`.
- **Globalization is no longer invariant.** `Microsoft.Data.SqlClient` refuses to connect in
  invariant mode, so the CLI now loads ICU/NLS and pins its culture to `InvariantCulture` at
  startup — formatting and parsing are unchanged on any OS locale (verified byte-identical on a
  `cs_CZ` locale). Default string sorting is now linguistic rather than ordinal, as it already
  was under the test suite. Linux without libicu: set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`
  (xref is then unavailable). `smoke-published-cli.ps1` asserts the trimmed build reaches
  SqlClient's connect.
- **Dependencies:** `Microsoft.Data.SqlClient` 7.1.1 (no Azure.Identity);
  `Microsoft.Extensions.Logging.Abstractions` 8.0.2 → 10.0.11 (SqlClient needs ≥ 9.0.18);
  `System.Security.Cryptography.Pkcs` pinned to 10.0.13 — SqlClient's transitive 9.0.18 is
  vulnerable to CVE-2026-84008 / CVE-2026-70162.

### Fixed — `find refs` says what it searched, and stops scanning what it was not asked to

- **Each model is answered from where its source is.** The search switched to the method-body
  index as soon as ANY model had rows in it, so without `--model` the class and table callers in
  every other model were silently missing, while every form of every model was still opened from
  disk (104 s on a UDE). `--model` naming a model without a source index answered zero from an
  index that held nothing for it. Now a model with source indexed is read from the index, any
  other model from disk.
- **Without `--model` the scope is the source-indexed models plus the custom models**
  (`D365FO_CUSTOM_MODELS`). `--all-models` (MCP `find_references(allModels=true)`) also scans every
  other model from disk. With nothing indexed and nothing custom, every model is scanned, as before.
  `--all-models` with `--model` or `--xref` is `BAD_INPUT`.
- **The answer carries `scope` and `coverage`** (`fromIndex`, `fromDisk`, `notSearched`, each
  `{count, models}` with the names left out past 20). An empty answer with models left out says
  so in `warnings`. The items are unchanged.
- **`Owner.member` without `--xref` no longer returns a silent `count: 0`.** The text has no
  `Owner.member` in it (X++ writes `Owner::member()` or `obj.member()`), so the literal search found
  nothing. The member is searched and a method kept when it also mentions Owner or belongs to it,
  flagged `match.kind: "member-text"`. `Owner::member` works the same way.
- **A needle the index does not know gets a `hint`** (not an error): the search still runs, since
  kernel functions and macros are not in the index.

### Added — form methods in the method-body index

- **`index extract|refresh|sync --index-source` now indexes form method bodies** (Kind `Form` in
  `MethodSourceFts`): the form's own methods, its data sources', their fields' and its
  controls'. Only class and table bodies went in before, so every `find refs` call opened every
  form file of the searched models from disk — all 9,556 forms on a full UDE — even with the
  index built. Forms of a source-indexed model are now answered from the index. A model indexed
  by an older build keeps its forms on the disk scan until its next re-extract
  (`Models.SourceIndexed` is a level: 1 classes and tables, 2 with forms).
- **A form hit names the member that owns the method,** on the index and the disk path alike:
  `init` (form), `CustTable.init` (data source), `CustTable.AccountNum.modified` (data source
  field), `OkButton.clicked` (control). The bare name sent the reader to whichever `init` came
  first, and sample lines were read from it. Form-level methods keep their bare name.
  `read form <Form> --method CustTable.init` and MCP `get_method(objectType=form, method=…)`
  accept the qualified name, so a hit can be read back by the name it was reported under.

### Fixed — the post-write refresh no longer drops a model from the method-body index

- **`index refresh --model X` and `index sync X` keep X's method bodies in `MethodSourceFts`.**
  Every re-extract cleared the model's FTS rows and only refilled them when `--index-source` was
  repeated, so the refresh the docs prescribe after a write took the model out of `find refs` —
  which then answered from the other models as if X had no callers. Whether a model's source is
  indexed is now stored per model (`Models.SourceIndexed`, schema v20) and a re-extract that
  passes neither flag keeps it. The same holds for `index extract` and the daemon's watcher.
- **`--no-index-source`** on `index extract|refresh|sync` (MCP `index_sync(noIndexSource=true)`)
  drops a model's method bodies on purpose. Passing it with `--index-source` is `BAD_INPUT`.
- Upgrading marks every model that already has FTS rows as indexed, so the first refresh after
  the upgrade keeps them. `index sync` and the per-model extract output report `sourceIndexed`.

### Fixed — MCP tools that write were flagged, cached and exposed as reads

The write list was kept by hand and had fallen behind the catalog. `delete_object` was advertised
`readOnlyHint: true` / `destructiveHint: false`, so clients that confirm before a destructive call
ran it without asking. Its result went into the duplicate-call cache, and `MCP_SERVER_MODE=read-only`
still listed it and ran it on a shared server. `index_sync` and `sdlc` were missing from the write
list too.

- **Every MCP tool declares its effect.** `ToolCatalog.Descriptor` takes a `ToolEffect` (`Read`,
  `Write`, `Destructive`) next to the name, so a new tool cannot be added without deciding.
  `WriteTools` is derived from it instead of kept by hand. `delete_object`, `undo_last_modification`
  and `sdlc` (a database sync can drop columns) are destructive. `index_sync` is a write that is not
  destructive: it rebuilds the index, which the server derives.
- **`delete_object` is local.** `MCP_SERVER_MODE=read-only` no longer lists it, and a call fails
  `MODE_NOT_ALLOWED`.
- **A write flushes the duplicate-call cache.** `get_object_info` → `modify_object` →
  `get_object_info` inside 60 s returned the pre-write object with "you already have this answer".
  Any write-tool call now clears the cache, on stdio, `--http` and the daemon, whether or not it
  reported success, because a refused batch or a half-failed build can still have changed disk.
- **The invariant test reads the catalog.** It checks that every declared writer is in `WriteTools`
  and `LocalTools` and is hidden in read-only mode, and that no tool declared `Read` takes a writer's
  argument (`installTo`, `overwrite`, `dryRun`, `out`).

### Fixed — `D365FO_BRIDGE_ENABLED=0` now switches the bridge off for writes too

The write, delete, verify and model-folder helpers in `BridgeGate` only asked whether the bridge
executable existed. With the flag set to `0`, `doctor` reported the bridge disabled while
`generate --install-to` still created the object through the live metadata provider, which also
writes its compiled copy under the runtime PackagesLocalDirectory. Found in a live test that
pointed a throwaway profile at a scratch model store.

- An explicit `0` / `false` is now honoured by every `BridgeGate` helper. An unset flag keeps the
  old behaviour, so an installation that relies on finding the executable is not broken.
- `modify` / `modify method` and `undo` of a bridge-made change, which spawned the bridge
  directly rather than through `BridgeGate`, honour the switch-off too and say so; `--verify`
  reports the bridge as switched off rather than missing.

### Fixed — two writers on one index, and in-place edits that could lose the file

Claude Desktop's MCP server and a shell often share one index. Nothing serialised their writes,
connections had no busy timeout, and the daemon's pipe and pid file were the same for every
profile.

- **Index writers take a per-database lock.** `index extract`, `index refresh`, `index sync` and
  the MCP `index_sync` hold a cross-process named mutex for the index file they write. A second
  writer waits up to 30 s, then fails `INDEX_BUSY` with nothing written, instead of meeting the
  first one's model transaction in SQLite and failing half way with "database is locked". The OS
  releases the lock if the holder dies. The lock is per user; on Linux/macOS it is not limited to
  one shell session, so an editor-launched MCP server and a terminal share it.
- **Every connection sets `busy_timeout`.** A short collision (a checkpoint meeting a reader, a
  journal write meeting a sync) now waits instead of failing on the first try.
- **`wal_autocheckpoint = 0` is limited to the bulk extract writes.** It was set on every
  connection and survived in the connection pool, so the WAL a small write left behind was never
  checkpointed automatically. The extract pipeline keeps its own checkpoint schedule.
- **The daemon's pipe, socket and pid file carry the profile name** (`d365fo-cli-<profile>`). A
  daemon for one profile answered another profile's clients from the wrong index, and the second
  profile's `daemon start` was refused. No profile keeps the old name.
- **In-place edits write through the shared atomic writer.** `generate datasource-method` /
  `control-method`, `generate role --add-to` and `generate duty` / `privilege --into-role`
  staged through a fixed `<file>.tmp` and moved twice with no rollback, the pattern #158 fixed in
  the scaffolder. `ScaffoldFileWriter.SaveInPlace` gives them the per-call staging name and the
  restore-on-failure.

### Added — `index refresh --prune` for models that left the configured roots

Refresh only re-reads models it finds under a configured root, so a model whose folder moved away
kept its rows forever. After a repository move, 80 classes of a test model still pointed at the old
clone: `search` returned them, and `find references --model` scanned zero files and answered zero.

- **`index status` and `doctor` report departed models.** A model is departed when no configured
  root holds a folder of that name and the folder it was indexed from is outside every root or gone.
  `index status` lists them under `departedModels` with a `departed-models` warning, `doctor` adds
  an `index departed models` warning. Both name the fix.
- **`index refresh --prune` deletes their rows**, and so does `index sync --prune` (which needs no
  model) and the MCP `index_sync` tool with `prune: true`. A model's rows go through the same
  model-scoped replace a re-extract uses, plus its method-body FTS rows, its label files and the
  `Models` row.
- **Never by default, and never under a missing root.** A default refresh only reports. A model
  whose indexed folder sits under a configured root that does not exist right now (an unmounted
  drive) is kept, so a standard model cannot be pruned because a disk was briefly away. While any
  configured root is missing (it may be a mistyped spelling of a model's real root), no model is
  judged outside the roots at all. A prune with no reachable root, or with no packages root
  configured, is refused, and each model's rows go in one transaction. A model present under
  another root is reported as
  relocated, for `index sync`, not deleted.

### Changed — `index refresh` walks each model once, and staleness is judged per model

A refresh that changed nothing took 45 s on a 178-model UDE, and `doctor` could call the index
fresh while a model was behind.

- **One directory walk per model.** The fingerprint and the `--since` mtime came from two separate
  recursive walks, each asking the file system for every file's mtime again. Both now come from a
  single `DirectoryInfo.EnumerateFiles` pass, whose `FileInfo` already carries the mtime.
- **A rename re-extracts the model.** The fingerprint was `count:newestMtime:langs`, and a rename
  moves neither, so the index kept the old object name until a `--force`. It now carries an
  order-independent hash of the relative file names. Fingerprints stored by an older build simply
  differ, so each model re-extracts once on the first refresh and is skipped after that.
- **The DB-mtime threshold no longer overrides the fingerprint.** `index refresh` seeded `--since`
  from the index file's mtime even when it had fingerprints to compare, so a model whose only
  change was a rename or a delete looked older than the threshold and was skipped. The threshold is
  now only the fallback for an index without fingerprints. An explicit `--since` is honoured as before.
- **Staleness per model.** `index status` and `doctor` compared the newest custom file with the
  newest extract of ANY model, so syncing one model marked every other model fresh. Each custom
  model is now held to its own `LastExtractedUtc`, and `staleness.staleModels` names the ones behind.
- `index sync` takes the fingerprint before reading the model rather than after, so a file saved
  during the extract is picked up by the next refresh instead of being stamped as indexed.

### Performance — model folders found with one listing each, not a probe per marker

Every walk of a packages root asked each package subfolder about every marker folder (`AxClass`,
`AxTable`, … about 70 of them) with its own `Directory.Exists`. Most subfolders of a real
PackagesLocalDirectory are not models (`bin`, `Descriptor`, `Resources`), so each one failed every
probe: about 100,000 file-system calls and 14 s per walk on a UDE. `index refresh`, `index sync`, and
anything that locates a model folder paid it.

- `ObjectTypeRegistry.IsModelDirectory` lists the folder once and checks the names against the
  marker set. `IndexSync.EnumerateModelDirs` and the extractor both use it, so they still agree on
  what a model is.
- `EnumerateModelDirs(root, model)` compares the name before it lists anything, so a one-model
  lookup touches one folder per package.

### Fixed — lookups that answered nothing, or a different question, without saying so

Found by an outside benchmark of CLI vs the XRef DB vs grep for D365 lookups, where 3 of 24 runs
came back empty or short with no error.

- **An unknown `--model` fails `MODEL_NOT_FOUND` instead of returning a successful zero.** Every
  model filter is `m.Name = @model`, so the package folder (`ApplicationSuite`) where the model
  (`Foundation`) was meant scanned nothing and answered `count: 0`. The name is now resolved
  first: a case-only difference is corrected to the indexed spelling, a package name names the
  models in it, and anything else gets the nearest models. Applies to `find refs|fields|
  form-patterns|batch-jobs`, `search class|table`, `analyze patterns|implementations|api-usage|integration`,
  `report integrations`, and the matching MCP tools (`find_references`, `search` with `model`,
  `analyze`, form-pattern `analyze`).
- **`find refs --xref` fails `XREF_UNAVAILABLE` with the reason instead of falling back.** With
  the bridge off, unavailable or the database unreachable, it used to run the text scan — on an
  installation without the source index, a scan of every file on disk (measured: 88,000 files,
  12.5 minutes) — and return its narrower answer (42 callers where the XRef DB has 72) as if it
  were the compiler's. Drop `--xref` to ask for the text scan.
- **`find refs --xref` no longer drops `--model` or misreads `--kind`.** The XRef query is keyed
  by module and takes no model, so `--model` with `--xref` is now `BAD_INPUT`; `--kind` with
  `--xref` must be a reference kind (`Call`, `Read`, `Set`, …) — `--kind class` used to filter on
  a reference kind that does not exist and return an empty list.
- **`get table --include` works, and methods are opt-in.** The option was declared and never
  read, so every call returned every method signature (~44k tokens for `SalesLine`, most of it
  methods). Parts are `fields,indexes,relations,deleteActions,fieldGroups,methods` or `all`; the
  default is every part but methods, with `methodCount` and a warning saying how to list them. An
  unknown part is `BAD_INPUT`. Applies to the bridge path as well as the index. The index records
  no field groups, so naming `fieldGroups` there warns and points at `--merged`.
- **`get table --merged` honours `--include` too.** It ignored the option and always returned the
  whole merge. The merged view folds `fields`, `indexes`, `relations` and `fieldGroups`, and
  `--include` now picks among them (default and `all`: every one). Naming `methods` or
  `deleteActions` with `--merged` is `BAD_INPUT` — the merge does not fold them — instead of an
  answer with the part quietly missing. The MCP `extension_info(mode=table-merge)` is unchanged.

### Added — `d365fo-cli` router for Claude and for the legacy Copilot layout

- **`skills/anthropic/d365fo-cli/SKILL.md`** is the Claude counterpart of the Copilot
  `skills/d365fo-cli/SKILL.md`. It holds the mandatory first steps, the `d365fo` tool mapping
  (prefer `d365fo search`/`get`/`find` over Grep/Glob), the CLI rules and the X++ rule canon,
  plus a table linking every topic skill. Before this, the Claude install shipped only the
  per-topic skills: nothing told Claude to reach for `d365fo` first, and each canon block
  reached it only if the one topic that owns the block happened to load.
- `Install-D365FoClaudeSkills.ps1` deploys it to `.claude/skills/d365fo-cli/` with no change
  to how you run it. `emit-skills.py` refreshes its canon and topic-table regions; both
  emitters keep the folder instead of wiping it, and `RuleCanonTests` checks it for drift.
- **`skills/copilot/d365fo-cli.instructions.md`** (`applyTo: '**'`) restores the always-on
  canon to the legacy `.github/instructions/` layout for Copilot builds without skill discovery.
  It was lost when `.github/copilot-instructions.md` became the skill, leaving only glob-scoped
  topic files that never fire on read-only or investigation tasks. Same generated regions,
  same drift test. Deploy it instead of the `d365fo-cli` skill, not alongside it.

### Added — named configuration profiles, one per D365FO environment/UDE (#210)

- **Profiles are files, `%LOCALAPPDATA%\d365fo-cli\profiles\<name>.json`,** in the same flat
  format as `settings.json`. `d365fo --profile <name> init …` creates one (persisting is implied,
  and the shell-profile block is skipped because env vars would override every profile).
- **Selection, highest first:** the global `--profile <name>` option (stripped before Spectre
  parses the command line, so it works in any position and is exported as `D365FO_PROFILE` to
  child processes), the `D365FO_PROFILE` env var, then `D365FO_PROFILE` in `settings.json`,
  written by `d365fo config use <name>`. With nothing selected, resolution is unchanged.
- **Resolution with a profile active:** env var → profile → `settings.json` → default. The
  deprecated `D365FO_EXTRA_PACKAGES_PATH` alias keeps working in both files, and env vars still
  outrank both. Each profile gets its own default index,
  `profiles\<name>\d365fo-index.sqlite`, and does not inherit a `D365FO_INDEX_DB` from
  `settings.json`, so two environments never share one index. For the same reason,
  `init --profile` does not copy the packages, workspace or custom-packages paths from
  `settings.json` into the new profile.
- **Guardrail:** a profile that is selected but missing, or has an invalid name
  (`^[A-Za-z0-9][A-Za-z0-9._-]*$`), fails with `PROFILE_NOT_FOUND` / `INVALID_PROFILE_NAME`.
  It never silently falls back to the global settings. `init`, `config`, `doctor`, `version`
  and `--help` still run.
- **New `config` branch:** `config list`, `config show [name]` (each setting with its source;
  secret-looking keys are masked), `config use <name>` (`--create` makes an empty profile,
  `--clear` unsets the default, and the output shows the `$env:D365FO_PROFILE='<name>'`
  per-shell alternative) and `config current`. All four accept `--output json`.
- **`doctor`** now lists the active profile, its source and its file as its first check. It
  also warns when process env vars (e.g. an old `$PROFILE` block) override keys the profile sets.
- **`d365fo-mcp`** reads the same profile setting, from `D365FO_PROFILE` in the client's env
  block or from `--profile <name>`. If the selected profile is missing, it exits at start-up.
- **`D365FO_CONFIG_DIR`** moves the whole config root. Windows ignores a changed
  `LOCALAPPDATA` env var, so before this there was no way to point the CLI at a throw-away config.
- Possible follow-up, not included: per-repository `.d365fo/settings.json` found from the
  working directory.

### Fixed — `modify add-index` on table extensions, and non-unique indexes coming out unique

- **An index on a table extension may name the base table's fields.** `add-index` checked the
  index fields against the `<Fields>` of the document it was editing, which for an
  `AxTableExtension` holds only the fields that extension adds. An extension that adds one
  field therefore refused every base-table field (`VendInvoiceInfoTable.Num` came back
  `FIELD_NOT_FOUND` although `get table` lists it), and one that adds none skipped the check
  altogether. The known fields are now the base table's (from the index), the extension's own
  and those of the table's other extensions; when the base table is not in the index the check
  is skipped as before.
- **`add-index --allow-duplicates` writes `AllowDuplicates=Yes`.** It wrote nothing, on the
  assumption that the serializer's default is Yes. It is No — the standard application omits
  the element on its unique indexes and spells out Yes on the others, and the extractor already
  reads it that way — so the index was created UNIQUE while the response said `unique:false`.
- **`generate table --index Name:Fields` (no `unique` flag) writes `AllowDuplicates=Yes`** for
  the same reason. A `valid-time-state` key stays unique, which it had only been by accident.

### Fixed — `d365fo build` builds X++ projects without MSB4062 (#211)

- **No command-line MSBuild can build an `.rnrproj`**, Visual Studio's included. Measured on a
  D365FO VM against the VS 2022 and VS 2026 MSBuilds (x86 and amd64): the targets load
  `Microsoft.Dynamics.Framework.Tools.BuildTasks.17.0` by strong name, and its dependencies
  (`Microsoft.VisualStudio.Shell.15.0`, `Microsoft.VisualStudio.Interop`, …) resolve only inside
  `devenv` — hence `MSB4062`. Supplying that probing context gets the task loaded, and it then
  throws in `BuildTask.ValidateAndGetModel`, because it reads the model store through
  `AxServiceProvider` services that only the Visual Studio package registers.
- **`d365fo build` now compiles X++ projects the way *Build models* does**: `LabelC.exe`, then
  `xppc.exe`, from `<packages>in`, with the argument lists Visual Studio logs for its own builds
  and the same output folders (`bin`, `Resources`, `BuildModelResult.*`). It takes an
  `.rnrproj`, a solution (its X++ projects, in order), a folder, or `--model A,B`; the model is
  found by its descriptor under `D365FO_CUSTOM_PACKAGES_PATH`, then `D365FO_PACKAGES_PATH`, so a
  UDE layout passes both roots as reference folders. `--incremental` maps to xppc's own flag,
  `--packages` overrides the platform root, and `--engine msbuild` keeps the old route for
  anything that wants it. Non-X++ projects still go to MSBuild. The payload names the route in
  `data.engine` and lists each model's compiler run; MCP `sdlc action=build` takes the same
  `model` / `engine` / `incremental` / `packagesPath`. Verified end to end on the VM: a broken
  class surfaces as a structured `NotDeclared` error, a clean model with a label file produces
  its assembly and label resources.
- **The Visual Studio MSBuild is chosen from the install that has the dev tools**, not from
  whatever vswhere lists first — which was SQL Server Management Studio 22's on the reporting
  host. `build.msbuild` says when the resolved one is SSMS's or lacks the dev tools.
- **`doctor` tells the three failure modes apart**: `build.msbuild` (unsuitable host),
  `build.dynamicsTools` (the dev tools extension and its build-task assembly), and
  `build.xppProject` (whether an `.rnrproj` can be built from the CLI here). `LabelC.exe` joins
  `build.tooling`. The `MSB4062`/`MSB4019` fix hints and the `build-error-triage` topic no longer
  send the reader looking for a different MSBuild, and the topic's `d365fo build --full` (an
  option that never existed) is now "without `--incremental`".

### Fixed — `install.ps1` installs the metadata bridge (#212)

- **The Windows installer published only the CLI.** `D365FO.Bridge` is a separate .NET Framework
  4.8 project, so `generate --install-to`, `find --xref` and every live-metadata operation stayed
  unavailable after a normal install, and `doctor` reported `bridge.executable` missing.
  `install.ps1` now publishes the bridge into `%LOCALAPPDATA%\d365fo-cli\D365FO.Bridge\` — the
  `..\D365FO.Bridge\` folder the CLI already probes next to `d365fo.exe`, so no
  `D365FO_BRIDGE_PATH` is needed. A bridge that does not build, or whose files are locked by a
  running session, is reported with the manual command and does not fail the install.
  `D365FO_CLI_NO_BRIDGE=1` skips it. Enabling the bridge stays an explicit
  `D365FO_BRIDGE_ENABLED="1"`, and the installer says so when it is not set.
- `doctor`'s `bridge.executable` failure now names both places it looked and how to get the
  executable there.

### Fixed — links in the installed skills resolve (#216)

- `xpp-best-practice-rules` linked `d365fo bp check` to `../../docs/EXAMPLES.md`, a path that
  was wrong even inside this repository and does not exist once the skill is installed into a
  customer repository. It now links to the page on GitHub.
- Links from one topic to another (`global-class-statics` → `system-objects`, …) only resolved
  in `skills/d365fo-cli/references/`. The emitters now rename them per target —
  `<id>.instructions.md` for Copilot, `../<id>/SKILL.md` for Claude — and
  `scripts/emit-skills.py` fails when any relative link in the emitted files points at a file
  that is not emitted, so CI catches the next one.

### Changed — the `d365fo-cli` skill covers GitHub Copilot CLI and read-only tasks

- The skill's `description` now names reading, searching, reviewing and debugging existing AOT
  objects, not only authoring, and tells the agent to prefer `d365fo search`/`get`/`find` over
  generic file search. `compatibility` and the environment table list GitHub Copilot CLI
  (terminal-only sessions), with where it looks for the skill. Contributed by @RollPatrol.

### Added — `XML014`: an AxClass method's source must declare that method (#213)

- **`validate xpp` now catches what xppc reports as "The method name in the source code, 'x',
  does not match the name in the XML file, 'y'".** The provider raises it for a renamed method
  and for a second method pasted into the same `<Method>` node; both used to surface only at
  compile time. XML014 reports either shape as an error, with the fix.
- Only method headers are read (attributes and comments skipped, bodies skipped by brace
  matching), so statements such as `throw error(…)` or `else if (…)` and local functions are
  never taken for declarations. Names compare case-insensitively, as xppc does, and a method
  written as a macro invocation (`#ParmMethod(JobId)`) is skipped. Checked against all 67,403
  shipped `AxClass` files: none is flagged. Contributed by @ptuerk5057.

### Fixed — `D365FO_EXTRA_PACKAGES_PATH` in the environment lost to `settings.json`

- **The deprecated alias only fell back after the whole env → JSON chain of the new name.** A
  `D365FO_EXTRA_PACKAGES_PATH` set in the process environment was ignored whenever
  `settings.json` held `D365FO_CUSTOM_PACKAGES_PATH`, so an explicit override silently lost to
  the file. Both names are now read from the environment first, then from `settings.json`; the
  new name still wins within each source. The custom-packages tests now run against a temp
  `settings.json`, so a real one on the test host can no longer change their outcome.

### Fixed — build tooling is probed instead of assumed (#207)

- **`d365fo build` picked its MSBuild off `PATH`.** On a developer VM that is
  `C:\Windows\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe`, which cannot host
  `Microsoft.Dynamics.Framework.Tools.BuildTasks` — the build then fails with `MSB4062`, which
  reads like a compiler error and is not one. `BuildTooling.ResolveMsBuild` now prefers the
  Visual Studio MSBuild (`vswhere`, then the known install roots) over `PATH`, honours
  `D365FO_MSBUILD_PATH`, and reports the executable it used in `data.msbuild` — with the reason
  when the resolved one cannot build X++.
- **`explain-error` had nothing to say about environment failures.** `MSB4062`,
  `MSB4019`/`MSB4066` and `MSB1003`/`MSB1009` now match four `ENV-…` rules that name the cause
  and point at `build-error-triage`; the topic itself gained an "is it your code at all?"
  section. MSBuild's own diagnostics carry those hints in the build payload too.
- **`doctor` answered "is build tooling functional here?" with an OS check.** It now reports
  `build.msbuild` (which executable, found how), `build.dynamicsTargets` (the
  `BuildTasksDirectory` default an `.rnrproj` imports) and `build.tooling` for `xppc.exe`,
  `xppbp.exe` and `SyncEngine.exe` under `<packages>\bin`.
- **A build that never started reported zero errors.** MSBuild's position-less form
  (`MSBUILD : error MSB1009: …`) matched neither diagnostic parser, and `stderr` was not scanned
  at all. Both are parsed now, de-duplicated against the positional form.

### Fixed — Copilot skill setup docs (#205)

- SETUP.md, README and the installer header claimed VS "searches upward from the `.sln`", so one
  copy in a parent folder covers every solution beneath it. It does not: VS discovers solution
  skills next to the `.sln` only. The docs now say where the folder has to be and offer the
  personal-skill folder (`%USERPROFILE%\.copilot\skills\`) when several solutions share a parent.
  TROUBLESHOOTING.md still carried the "walks upward" claim in two places and was missed by the
  first pass; it is corrected and now ends with a verification step per host.
- The same pass then claimed Agent Skills need VS 2026 18.5+ and that VS 2022 ignores
  `.github/skills/`. That was wrong — it came from Microsoft's Agent Skills page, which is not
  published for the VS 2022 moniker, while the agent-mode page gates only on 17.14.
  `.github/skills/` is read on VS 2022 17.14+ with a current Copilot extension; what is
  VS 2026-only is the skills *panel*, so the docs now give the VS 2022 way to verify (Copilot
  names the skill in its reply).
- Added the answer to "skill, instructions, or both?": the skill alone is the default, the
  `.instructions.md` layout is the deterministic-by-glob fallback, and
  `.github/copilot-instructions.md` is retired.

### Added — `generate extension Menu`, and menu items as symbols

- **`AxMenuExtension`** — the most common ISV navigation task, adding to a menu Microsoft owns,
  had no path at all: not in the registry, not extracted, not generatable. Now
  `generate extension Menu <BaseMenu> --suffix <S>` takes the same spellings as `generate menu`;
  a path prefix names a sub-menu the extension adds (nested inline) or an existing element of the
  base menu (written as `<Parent>`), and `--after <element>` / `--position Begin` place the
  additions. Shape measured over the 248 shipped menu extensions (`Parent` on 154,
  `PositionType` on 98, the two modification collections present and empty on 216). An extension
  that adds nothing is refused. Menu extensions are now extracted into the index like the other
  extension kinds, and reachable over MCP (`generate_object`, `extensionKind=menu`).
- **Menu items are symbols.** `SymbolKinds` answers `menu-item`, so `generate tile`, `generate menu`
  and `generate extension Menu` hand the menu items they reference to the grounding gate instead of
  a private warning: an unknown one is `[unknown-type]` in `grounding`, and a refusal under
  `D365FO_GROUNDING_ENFORCE=true`. `prepare create` sees the collision too.
- One parser for the menu spellings (`MenuSpecs`), shared by both CLI commands and both MCP routes,
  so a spelling cannot parse differently on two surfaces.
- The two AOT census tests sample only packages whose descriptor names Microsoft as publisher.
  A developer VM's package root also holds other tools' working models, and one of them carried
  a report design with a member the contract does not have — a defect in that tool, which the
  census reported as a rule being wrong about "a file Microsoft ships". It was not one.
- Eval corpus 70 → 71 (`L2-menu-extension`, golden compiled by xppc); coverage 84 of 84 leaves, `AxMenuExtension` having joined the family table.

### Added — the ten `generate` subcommands the coverage report was waiting on

The K∧E∧T report had ten AOT families with no generator, and each was marked "surface work,
not corpus work". This is the surface work: **43 `generate` subcommands** (was 33), every new
shape measured on a live installation with `d365fo oracle census` before it was written, and
every golden compiled by the real `xppc`.

- **`generate configuration-key`** — `AxConfigurationKey` with label, parent key, license code;
  `EnabledByDefault` is written only as the opt-out `No`, as 472 shipped keys do.
- **`generate form-part`** — `AxFormPart` (`Name`, `Caption`, `Form`: the three members all 222
  shipped parts carry). The hosted form is a required symbol.
- **`generate label-file`** — `AxLabelFile` manifest for one language plus the `.label.txt` it
  points at under `LabelResources/<lang>/`; `--entry Key=Text` seeds the content. The file id
  is refused when no `@File:Id` token could name it.
- **`generate menu`** — `AxMenu` with sub-menus (`--submenu`), menu items placed by path
  (`--item Vehicles/FMVehicle[:Action|Output]`), tiles and menu references. Element names are
  the collection's keys, so a duplicate in one container is refused rather than silently halved.
- **`generate resource`** — `AxResource` manifest; `--source` copies the file into
  `ResourceContent/<Type>/`. A manifest whose content is missing is a **Metadata Error** at
  compile time ("Resource content file 'X.png' not found"), which the first L3 run proved.
- **`generate tile`** — `AxTile` bound to whatever its `Type` opens: `--menu-item` for
  `Standard` and `Count`, `--kpi` for `KPI`, `--url` for `Link`. `Type` is written only when it
  is not `Standard`. The menu item is checked against the index and reported in
  `unknownMenuItems` rather than refused.
- **`generate workflow-category`** — `AxWorkflowCategory` (V2 namespace) whose `--module` is
  validated against `ModuleAxapta` in the index; the contract types it as a string and the
  platform does not.
- **`generate composite-entity`** — `AxCompositeDataEntityView`: root references with embedded
  entities bound by a relation on the child; `[CompositeDataEntityView]` on a declaration that
  does not extend `common`.
- **`generate aggregate-entity`** — `AxAggregateDataEntity` over a measurement: read-only, the
  five automatic field groups, and mapped fields whose members are written in the
  `Microsoft.Dynamics.AX.Metadata.V2` namespace with the `d3p1:` prefix every shipped file
  carries — unprefixed, the reader keeps the field and drops every mapping on it.
- **`generate extension Map`** — `AxMapExtension`, the shell the contract declares (`Name`
  only; the installation ships no instance).

Around them:

- **Eval corpus 60 → 70 cases**, coverage **83 of 83 leaves** (was 64 of 74; nine new
  capability rows joined the table). Goldens captured on this VM through the real CLI; all 70
  compile clean under `eval verify-build`.
- **Content companions.** A golden's `_companions/` may now hold non-XML files under
  sub-folders mirroring their place beside the artefact (`LabelResources/en-US/*.label.txt`,
  `ResourceContent/Images/*.png`); the L3 provisioner copies them into the artefact's AOT
  folder, because the compiler checks that the content a manifest names exists.
- The eval replay's child process now runs from the repository root, so canonical args may
  name files the repository ships (`--source eval/seeds/ConFmLogo.png`).
- `PropertyHonesty` skips `--entry`: its value lands in the `.label.txt`, and the manifest
  cannot carry it.
- Every new subcommand is also a `generate_object` objectType over MCP (XML-only, like the rest
  of that surface); `label-file` and `resource` hand back the content file's path — and, for
  labels, its text — because the manifest is one file of two. `docs/MCP_TOOLS.md` regenerated:
  187 command routes.

### Fixed — what the census said about menus

`forms-and-navigation` taught that a sub-menu is nested through a `<SubMenu>` member and that
`AxMenuElementMenuReference` was "a different, legacy concept". Counted on the installation:
of 80 shipped menus, 59 nest sub-menus **inline** — `AxMenuElementSubMenu` carries its own
`<Elements>` — one references another menu through `AxMenuElementMenuReference/<MenuName>`,
and **no file carries a `<SubMenu>` member**; the contract declares none. The topic now says
what the files say. The tile size list lost its `Small` (the `TileSize` enum has none) and
`object-extension-authoring` no longer claims there is no Map extension kind.

### Fixed — the review of the ten new subcommands

Reviewing `feat/generate-the-ten-missing-kinds` against the installation rather than against
its own commit message. Every gate it claimed reproduces; these are what the review found
underneath them.

- **`generate label-file --overwrite` destroyed the labels it was not asked about.** With no
  `--entry`, the content write ran anyway and put an empty string over an existing
  `.label.txt` — a 35-byte file became a 3-byte byte-order mark, and since the content file
  goes to disk outside `ScaffoldFileWriter` there was no `.bak` and no journal entry to
  recover from. Re-running the command to refresh a manifest silently emptied the label file
  beside it. Now: no `--entry` and a file already there means the file is left alone (with a
  warning); `--entry` with `--overwrite` keeps the previous content as `.bak` and reports it
  as `contentBackup`.
- **A KPI or Link tile could not be written at all.** `--menu-item` was required of every
  tile, justified as "every shipped tile has one". Counted here: of 770 tiles, 762 carry
  `<MenuItemName>` and every one of those is `Standard` or `Count`. The eight that do not are
  the other two types — a KPI tile binds `<KPI>` (`QMSCAPAAvgDaysToCloseAllCases`), a Link
  tile binds `<URL>` (`CTPTechDocumentation`) — so the command offered `--type KPI` and
  `--type Link` while refusing to produce either shape, and had no `--url` option to begin
  with. The requirement now follows the type, `--url` exists, and both new shapes compile
  clean under the real `xppc`.
- **A tile's `size` was unreachable over MCP.** One flat `generate_object` schema with
  `additionalProperties: false` declared `size` as an integer for `edt`, while the tile branch
  read the same key as a string: a validating client could not send `"Wide"`, and one that
  obeyed the declared type crashed the handler on `JsonElement.GetString()`. Tiles now take
  `tileSize` (with `size` still accepted), and `Str` renders a number instead of throwing.
- **A cyclic `--embedded` chain was reported as bundled and written as nothing.**
  `generate composite-entity --embedded A:relA:B --embedded B:relB:A` passed every check — each
  parent name resolves — and produced an empty `<EmbeddedDataEntities />` while the payload
  and `requiredSymbols` listed both entities. Both surfaces now walk each parent chain to a
  root and refuse the ones that loop.
- **Content companions were never scored.** `eval run` diffed `_companions/*.xml`
  non-recursively, so the `.label.txt` and `.png` added with the ten subcommands were
  invisible: `L1-label-file-basic` and `L1-resource-basic` would both have stayed green with
  the truncation bug above in place. The scorer now walks companions recursively and compares
  non-XML ones as content (BOM and line endings normalised, since git owns both), and the
  replay writes its artefacts into a directory of its own so the temp index and the write
  journal are not mistaken for output.
- **`generate resource --source` failed a command that had half succeeded.** An existing
  content file without `--overwrite` threw out of `File.Copy` *after* the manifest was on
  disk, reporting `WRITE_FAILED` for a write that happened. It warns now, as the label-file
  path already did.
- Property honesty no longer reports a contract default as a dropped value: `--type Standard`,
  `--menu-item-type Display` and `--display Auto` are omitted from the XML by design.
- The L3 provisioner no longer copies a golden's content companions into the throwaway model
  when the golden itself is skipped, and two comments in `ObjectTypeRegistry` that the feature
  commit made false — "the null is the truth here" over a row whose null it had just filled in,
  "nothing generates" over nine rows that all name a command — say what the rows say.

### Fixed — the two 1.16.0 ports the parity audit found still missing

Auditing the repository against the gap analysis, with each of its twelve upstream fixes probed
on the live index rather than ticked off the list, found two that no wave had ported:

- **A multi-word search answered nothing.** `search class "ProcessGuide AdjustIn"` returned
  `count: 0` while `InventProcessGuideAdjustInController` sat in the index and the exact-name
  search found it (upstream c43bf51). No AOT name contains a space, so a multi-word query never
  meant one verbatim string; it means "a name carrying every token", in any order. Every
  name-search method — classes, tables, EDTs, enums, queries, views, data entities, reports,
  services, workflow types, maps, business events, security policies, configuration keys, tiles,
  workspaces — now goes through one `NameFilter`, one `LIKE` per token ANDed; where a method
  matches several columns (a data entity's public names) every token must land in the same
  column. Label search is deliberately untouched: label text has spaces, and a multi-word label
  query is verbatim.
- **An extension's name was invisible to the collision check.** `prepare create
  NumberSeqModule.Kitting --type enum` answered "No collision — does not exist in the index"
  for an enum extension the installation ships, immediately before a write, and in the same
  answer listed 25 sibling extensions spelled exactly that way while flagging the dot as
  `INVALID_CHARS` (upstream 0b363e5). An extension row records the object it *extends*, so it
  lived in none of the tables `SymbolKinds` consulted. It now reports as `<kind>-extension`, the
  collision verdict says to modify the existing extension or pick another suffix, and a dotted
  name under a base type is judged by the naming rules as the extension it is.

Also brought back in line with the code: the README's token-economics section still carried the
~1 800-tokens-per-turn estimate wave 06 had measured to be off by six times, and its adapter
tool count (28) and `generate` command list (29 of 33) had drifted.

### Added — wave 06: the ten missing documents, and two of them generated

The documentation set upstream has and this repository did not. Two are not written but
**generated**, because a document that restates what the code does is a document that will
disagree with it:

- **`docs/MCP_TOOLS.md`** — the map between the adapter's tools and the commands behind them,
  emitted by `scripts/emit-mcp-tools.py` from two live sources: the command manifest
  (`d365fo schema --full`) and the adapter's own `tools/list`. The generator **refuses** to write a
  mapping where one side names something the other does not have, so it is a parity gate as much
  as a docs gate; CI runs it with `--check`. Upstream's version of this file was a copy, and a copy
  cannot notice.
- **`docs/TOKEN_ECONOMICS.md`** — rewritten around measurements from
  `scripts/measure-context-cost.py` instead of estimates. The estimate it replaces was wrong by six
  times: the document claimed ~1 800 tokens/turn for a 20-tool MCP surface; the adapter actually
  advertises **32 tools** whose minified schemas are **40 132 characters** — ~11 100 tokens — in
  context on every turn, against the CLI one-skill layout's **366**. Characters are measured;
  tokens are stated as approximate with the divisor named, because this repository cannot honestly
  measure another model's tokenizer.

The other eight, each grounded in commands run against a live installation while writing:

- **`QUICK_START.md`** — five minutes to the first answer, with `SETUP.md` for the branches.
- **`USAGE_EXAMPLES.md`** — whole tasks end to end, where `EXAMPLES.md` is one call per command.
  Every sequence was executed; where the output taught something it is quoted, including the two
  traps worth knowing: `prepare change CustTable` resolves the *form* unless you pass `--type`,
  and `CustTable` already carries 98 CoC extensions.
- **`TESTING.md`** — the four layers (unit, eval replay, build oracle, oracles), what each catches
  that the one below cannot, and every gate in the order CI runs it.
- **`NEW_TOOL_CHECKLIST.md`** — what a new command must satisfy, with the defect behind each rule.
- **`KNOWLEDGE_AUTHORING.md`** — one source, three emitted layouts, and the audit that proves the
  corpus names nothing that does not exist.
- **`CUSTOM_EXTENSIONS.md`** — declaring which models are yours, and what that answer changes; the
  two-package-tree (UDE) setup.
- **`MCP_CONFIG.md`** — client configuration, the three transports, and the `indexReachable: false`
  failure that accounts for most MCP-only trouble.
- **`SETUP_AZURE.md`** — the shared read-only deployment, which `src/D365FO.Mcp/Program.cs` has
  been pointing at since before it existed.

### Fixed

- Two documents linked to `SETUP.md#ude-unified-developer-experience-setup`, a heading that is not
  there; both now point at the section of `CUSTOM_EXTENSIONS.md` that covers it.
- `AGENT_EVAL_LOOP.md` still described a 51-case catalog. It is 60, and all 60 goldens compile.

### Added — wave 05: oracles, and what the first one found

Five `oracle` commands that measure this tool against the installation it claims to understand,
plus the corpus work that the measurement made possible. None is published over MCP: they are a
measurement of `d365fo-cli`, not an operation on anyone's X++.

- **`oracle sweep`** — every rule over every AOT file in a PackagesLocalDirectory. The bar is
  **zero errors on Microsoft's own X++**, not "few": a rule that fires on shipped code teaches a
  caller to ignore findings. `--dry` sweeps the checked-in fixtures so CI without an installation
  can still run it; findings are tallied per rule with a few samples each, because an
  installation is a quarter of a million files and keeping every finding to group at the end
  costs gigabytes and says nothing the counters do not.
- **`oracle census` / `oracle members`** — what shipped XML actually carries, member by member,
  against what the metadata contract declares. This is where compiler and metadata facts come
  from instead of from guessing.
- **`oracle probe`** — compiles one artefact (or a handful) with the real `xppc.exe` in a
  throwaway model. An xppc that rejects its argument list prints usage, which parses as "no
  diagnostics", so that case is reported as a failure of the probe rather than as a pass.
- **`oracle runtime`** — whether `SysTestConsole.exe` is wired to a database (its keys are in the
  AOS `web.config`, so the answer is derivable rather than guessable, and `--configure` copies
  only the missing ones, keeping a `.bak`), and `--negative-control`, a test class whose three
  methods pass, fail and throw on purpose. "All tests passed" is also what a runner prints when
  it ran nothing.

### Fixed — every rule that fired on Microsoft's own code

The first full sweep of a live installation (242 858 files, 107 241 X++ blocks) reported
**4 674 errors**. Every one was the validator being wrong. `SweepFalsePositiveTests` pins each
with the count it accounted for, alongside the code the rule exists for — so a "fix" that
silences a rule fails there rather than passing quietly.

- **XML007, 4 574 findings.** A member name that is also a type name was read as the type. The
  catalog has exactly two such collisions; one of them is `DataSource`, declared by
  `AxQueryExtensionEmbeddedDataSource` as an `AxQuerySimpleEmbeddedDataSource` while an unrelated
  three-member type of that name exists — so every real data-source property under it was
  reported as unknown. What the parent declares now beats what the name coincides with.
- **XML007 again, 1 463 in one model.** The rule descended into documents whose root it did not
  recognise, which is how the BP suppression list every model ships got judged against the
  metadata contracts. It now stops at an unknown root, as its own documentation always claimed,
  and skips `IgnoreDiagnostics` explicitly: those entries really do carry members
  `AxIgnoreDiagnosticItem` does not declare (reflected off the assembly — it has seven), and the
  file is read by the best-practice tooling rather than by the metadata serializer.
- **XML002 / XML003, 229 in one model, downgraded to warnings.** Both are majority conventions
  mined from standard models, and the minority is Microsoft's own. A convention most artefacts
  follow is not a defect in the ones that do not.
- **ATTR001, 72 findings.** Masking blanks a comment's content *and* its closing delimiter, so
  `[SysSetupConfig(true /*ContinueOnError*/, 600)]` reached the literal test as the argument
  `true /*`.
- **SEL010, 15 findings.** `validTimeState` is also a method on the query classes and a parameter
  name on their declarations; the rule is about the select clause and now only looks there.
- **FN001, 7 findings.** `new Info()` constructs the class of that name — a predefined function
  is never reached through `new`.
- **CS001, 3 findings.** A file may alias a CLR type into scope (`using string = System.String;`),
  which is what the platform's Commerce pricing classes do; `string groupKey` is then a
  declaration of that alias, not the C# keyword.
- **SEL008, 1 finding.** A select inside a `#localmacro` has no terminating semicolon, so the
  statement scan ran into the next macro and paired one macro's `where` with the next one's
  `order by`.
- **COC003, 1 finding.** The `_Extension` suffix is now matched case-insensitively, as X++
  identifiers are — the platform ships `JournalCheckPostIV_extension`.
- **FN001 again, 2 findings.** X++ allows a function to be declared inside a method body, and it
  takes precedence over the predefined name of the same spelling — which the compiler's own
  message says ("nor a previously defined local function"). `BatchRun.runJob` declares
  `void info()` and calls it twice.
- **RPT001, 1 finding.** An abstract data provider is a base for concrete ones and carries no
  contract of its own; `CustVendAdvanceInvoiceDP` reads `parmDataContract()` and declares none,
  because `CustAdvanceInvoiceDP` and `VendAdvanceInvoiceDP` each declare their own.

Re-swept end to end after the last fix: **242 858 files, 107 241 X++ blocks, zero errors** —
the bar holds on Microsoft's own X++, in 48 minutes. The 41 473 warnings are counted and left
alone; they are style rules that shipped code legitimately breaks, and the bar was never about
them.

### Added — the eval corpus reaches the artefacts nothing was checking

- **Companions are scored.** A report is a report plus a TempDB table, a DP, a controller and an
  output menu item; only the main artefact used to be diffed, so companions were captured once
  and never checked again. Turning it on immediately found ten companions across the two report
  cases that no golden had pinned. A companion the golden names and the run did not produce is
  missing; one the run produced and the golden does not name is extra.
- **Cases can start from an artefact.** `generate table-relation` and `generate find-methods`
  augment a table that already exists and refuse `--out` outright, so neither was reachable by a
  replay. A case may now name an `apply_to_seed` under `eval/seeds/`, which the replay copies in
  as its output file and merges into.
- **Eight new cases**, goldens captured on this VM through the real CLI, taking the corpus from
  52 to 60: the workflow approval/task elements, the service group, the deprecated `simple-list`
  alias, a report dataset extension, view/query/data-entity extensions, and the two table
  augmenters above.
- **Three families gained the command that builds them.** `AxViewExtension`,
  `AxQuerySimpleExtension` and `AxDataEntityViewExtension` were reported as having no generator
  while `generate extension` was building all three.
- **Knowledge for twelve leaves the corpus taught nothing about**: the remaining extension kinds
  and their root elements, security duty/role extensions, `AxView` and `AxMap` with the commands
  that build them, the plain `generate class`, the two form-method scaffolders and `form-clone`.

Coverage: **64 of 74 leaves** are now K ∧ E ∧ T, up from 42. The remaining ten
(`AxAggregateDataEntity`, `AxCompositeDataEntityView`, `AxConfigurationKey`, `AxFormPart`,
`AxLabelFile`, `AxMapExtension`, `AxMenu`, `AxResource`, `AxTile`, `AxWorkflowCategory`) are
blocked on a `generate` subcommand that does not exist yet — surface work, not corpus work.

### Fixed — the rest of the 1.16.0 ports
The remainder of the upstream fixes the gap analysis lists under wave 04, each checked against
this codebase before being ported: a fix for a defect we do not have is a change with no reason.

- **A rule could read the document's root out of a comment.** The XML rules asked whether the
  TEXT contained `<AxTable`, so `<!-- this was an <AxTable> before it was rewritten -->` above an
  `AxClass` made every table rule fire on it — a finding naming a rule the document cannot break.
  `XmlScan` reads the root by scanning tokens, skipping the prolog, comments, CDATA and
  processing instructions; the six rules that guessed from text now ask it. Deleting the comments
  first and re-scanning is the other tempting shape and is worse: it mutates the document being
  judged, and a `-->` inside CDATA takes the deletion with it.
- **`prepare create` on an extension asked about the wrong object.** Preparing
  `CustTable.FleetExtension` reported "no collision, nothing similar" — true of a name that by
  definition does not exist yet, and useless. It now grounds in the object being extended: does
  it exist, which model owns it, what already extends it. A base that is not in the index is a
  note rather than a veto — the index is a mirror of what was extracted, and the metadata
  provider may well see the object.
- **`get form` says when the file holds members the reader drops.** The reading half of the
  silent-drop defect class: a form that reads as missing a datasource is indistinguishable from
  one that never had it, and the caller goes looking for the wrong bug.

### Not ported, and why
- **Multi-line attribute blocks dropped on create** — this repository has no path that splits a
  supplied X++ class body into methods, and `ExtractSignatureLine` already tracks bracket depth.
- **Member list printing the signature instead of the name** — names and signatures are separate
  columns here; verified against a real class, not assumed.
- **The scaffold writing controls the platform cannot see** — the write path canonicalises member
  order before writing; checked by generating all five form patterns and validating each.
- **A form-order validation rule** was written and then **withdrawn**. Run against the
  installation it flagged files Microsoft ships: an `AxEnum` with `ConfigurationKey` after
  `UseEnumValue`, an `AccessGrant` with `Create` after `Update`, an `AxTableFieldString` with
  `Label` after `StringSize` — all shipped, all loading. The contract's member list is
  declaration order and the deserializer is more tolerant than that, so ordering what we write
  stays and calling a document broken for its order does not. `MetadataContractsAotTests`, the
  repository's own census over 10 028 shipped files, is what caught it; the reasoning is recorded
  on `ContractOrderCanonicalizer` so the rule is not rediscovered and re-added.

### Fixed — what the wave-04 audit found
Auditing the wave against the gap analysis turned up four defects, one of them in the wave's own
new code.

- **`labels update` wrote one language's text into every language file.** Targeting `en-us,cs`
  with a single value replaced the Czech translation with the English string and reported
  success — data loss dressed as a correction. A correction *is* a translation, so several
  languages now need one `--text <LANG>=<VALUE>` each, and a single text for several languages is
  refused with the arguments to pass instead.
- **A search that read nothing reported a clean zero.** `find refs` on an index built elsewhere
  (no source index, no source paths on this machine) answered `count: 0` — indistinguishable from
  a codebase where the symbol is genuinely unused, which is how "no callers" becomes "safe to
  delete". `SourceRefResult` now carries `searched` and a caveat, so `find refs`, the
  `find_references` tool and the three `analyze` modes all say the same thing.
- **`validate name` called the only extension-name shape Microsoft ships illegal.** The character
  rule rejected the dot in `CustTable.FleetExtension` as an invalid character while the kind rule
  in the same run recommended exactly that form. Counted on this host: of the **1 093**
  `AxTableExtension` objects in the installation, **1 093** use `Base.Suffix` and none uses
  `Base_Extension`. Extension kinds now accept one dot separating base from suffix; a second dot,
  a space, or a dot on a non-extension kind still fail.
- **A label file could be created under an id nothing can reference.** `--label-file "Con Fleet"`
  wrote `Con Fleet.en-us.label.txt` and reported success, but no `@File:Id` token can name it, so
  every use of the label resolves to nothing. Both surfaces now refuse an id that is not a
  referenceable identifier.
- Documentation the wave had left behind: `labels update` and `verify` were absent from
  CAPABILITIES, and none of the five new commands had an entry in EXAMPLES.

### Added — wave 04: the rest of the surface
The gap analysis's fourth wave: the MCP tools that had no CLI counterpart, plus the two write
verbs whose absence forced a workaround.

- **`analyze patterns` / `analyze implementations` / `analyze api-usage`** — learn from the
  installation rather than from training data. `patterns` takes a scenario in the words the code
  would use and returns the APIs that code reaches for, ranked by how many DISTINCT objects use
  each (one verbose class must not make its own habits look like the codebase's); it reads whole
  method bodies, because the line that mentions "number sequence" is a comment and the
  `NumberSeqGlobal` call that answers the question is three lines below it. `implementations`
  answers "who else declares this, and with what signature" — the question before writing an
  override or a CoC wrapper. `api-usage` separates construction from static calls from
  declarations, and says so when an API is never constructed, which means a `new` is the wrong
  shape.
  All three report **what they could actually read** in `coverage`: a search over method bodies
  returns nothing when nothing matches, and also when the corpus was unreadable — no source
  index, no source paths on this machine — and reporting the second as an empty result is how
  "no callers" comes to mean "unused" for something used everywhere.
- **`labels update` / `labels (action=update)`** — correct the text of a label that already
  exists. Distinct from `create --overwrite` on purpose: create writes a new entry when the key
  is absent, so a mistyped key in a correction produces a *second* label and reports success.
  Correcting a typo used to mean delete plus create, which loses the entry's position in the file
  and the comment block attached to it.
- **`verify` / `verify_project`** — do the model on disk and its `.rnrproj` agree? An object the
  project does not list is never compiled: the AOT does not see it and nothing anywhere reports
  that. A project entry whose file is gone fails the build with a path rather than a reason.
  A project with no explicit item list is not judged, because some project shapes glob and
  calling every file unregistered there would be a wall of false findings.
- `MetadataRepository.FindMethodDeclarations` — the inverse of `FindMethod`: every object that
  declares a method of this name. Read through a raw reader, because for a literal column on an
  EMPTY result set Dapper infers `byte[]` and refuses to materialise the record — the same trap
  `SearchMethodSource` documents for the FTS columns, and one that fails only when there are no
  rows.

### Fixed — the CLI and the MCP server had drifted apart
- **`modify_object` reached four of the engine's twenty operations, and mis-applied the rest.**
  An unknown `action` fell back to `SetProperty`, so `action="add-index"` did not fail — it set a
  property named after the index and reported `ok: true`. The whole structural write surface the
  CLI gained (`add-index`, `add-relation`, `add-field-group`, `add-delete-action`, `rename-field`,
  the seven `remove-*` forms, the query ranges and the privilege entry points) was unreachable over
  MCP, and asking for it did something else. The tool now resolves the action through
  `ObjectModifyEngine.TryParseOperation` — the same map the sub-commands use — and refuses what it
  cannot resolve, naming the twenty alternatives. It also gained `operations[]`, the batched form:
  one bridge round trip, one journal entry, and no intermediate state published to disk.
- **`d365fo schema` published 130 of the 200 commands the app registers.** The manifest is what an
  agent reads to find the tool, so `modify`, `knowledge`, `bp-moniker`, the table/report/mobile
  pattern catalogs and eleven `generate` sub-commands were, for that reader, not shipped. It was
  also wrong in both directions: it claimed `object_patterns (action=analyze)`, which no tool
  dispatched, and denied that `validate xpp` is `validate(mode=xpp)`, which it is.
- **`modify batch` refused the operation its own error message recommends.** The batch parser
  derived the enum spelling from the step name, which works for every operation whose command name
  matches its enum name and fails for the one that does not — `property` is `SetProperty`.

### Added — the index can be refreshed from either surface
- **`d365fo index sync <TARGET>` / `index_sync`** — re-index ONE model, named directly or by a
  path to any file inside it. This was the gap the previous wave recorded rather than closed: a
  write this tool makes refreshes the index itself, but an edit made in Visual Studio, by a git
  pull or by a colleague left the index quietly lying about that model, and the only repair was a
  full walk of every package — minutes, and not the shape of a call anyone waits on.
  A model is the unit and not a file on purpose: `ApplyExtract` replaces a model's rows
  atomically, which is what makes re-extraction idempotent, so handing it a single object would
  not add that object — it would delete every other object of that model. Measured on this
  repository's own host: `ApplicationCommon` (302 classes, 39 tables, 2 070 labels) re-indexes in
  12 s cold and under a second warm, and a second sync leaves the row counts unchanged.
  `EnumerateModelDirs` and `ComputeFingerprint` moved to Core with it, so `index refresh` and
  `index sync` cannot disagree about what a model is or whether one has changed.

### Added — the work an agent does after a write
- **`sdlc`** — build, sync, run SysTest and run xppbp over MCP. The CLI could answer "does what I
  just wrote compile?" and the MCP server could not, which leaves the one surface a remote agent
  uses able to generate code and unable to find out whether it is right. The build returns
  per-diagnostic X++ compiler findings (object, member, line, column, message, fix hint) rather
  than a log tail, and says when xppc reports stale symbols — which needs a Full Build, not a
  retry. The test action reads its verdict from the runner's XML result document, because a run
  that dies half way still exits 0 with its remaining cases marked pending. Local-only: the tool
  is in `LocalTools`, so a shared read-only deployment neither advertises nor accepts it.
- **`delete_object`** — remove an AOT object through the provider or from disk, journaled so
  `undo_last_modification` can put it back. The pre-image is captured before the delete and a
  delete that cannot capture one is refused.
- **`validate(mode=metadata)`** — the metadata provider's own verdict on a document: what it
  deserialises to, and every member it drops on the way in. MCP had only the offline half
  (`metadata-shape`), which cannot see a property the type does not declare.
- **`get_workspace_info(changes=true)`** — the uncommitted X++ diff plus the cheap rule pass over
  it, mirroring upstream. `d365fo review diff` was shell-only.
- `BridgeGate` moved into Core, where it always belonged: two Core engines had been *copying* its
  bridge-option builder rather than depending upwards, so the bridge could be configured
  differently depending on which entry point reached it. Three copies became one.
- The parity harness now requires a published command with no MCP route to say **why** in
  `CliMcpParityTests.CliOnly`. An empty route list read as "nothing to say" rather than
  "decided" — which is how the whole `modify` surface came to be shell-only without anyone
  choosing it. The remaining honest gap is recorded there: `index extract`/`refresh` walk the
  package tree for minutes, and the MCP-appropriate form is a per-file upsert that does not exist
  yet.

### Fixed — grounding was enforced on one surface of two
- **`D365FO_GROUNDING_ENFORCE=true` did nothing over MCP.** The gate that proves every generated
  identifier against the index, runs the offline BP validator and demands an object-bound
  `prepare` token lived beside the CLI's generate commands, so it ran on every CLI write and on
  no MCP write at all. A deployment that turned enforcement on had turned it on for one of its
  two front doors — and the difference was invisible, because an ungated write looks exactly
  like a successful one. `GroundingGate` moved to Core; `generate_object` now takes a
  `groundingToken`, returns what the gate saw in `grounding`, and refuses the write when
  enforcement is on and the token is missing or bound to a different object.

### Added — the sixteen scaffolds MCP could not produce
- **`generate_object` covers all thirty-three `generate` sub-commands.** It had seventeen object
  types; the CLI has thirty-three, so an agent that had picked the MCP surface could not scaffold
  a report, a workflow, a view, a map, a SysTest, a custom service, a number sequence, a
  migration script, an event handler, a form clone, a report extension, the table augmenters or a
  form method — and the only sign of it was `Unknown objectType` for something the tool does.
  Added: `view`, `map`, `systest`, `migration-script`, `custom-service`, `number-sequence`,
  `workflow`, `report` (the whole SSRS stack — AxReport + DP + contract + TmpTable + controller,
  with `preProcess`, `controllerType=print-mgmt` and `uiBuilder`), `report-extension` (the three
  compiler-checked ways to extend a shipped report), `event-handler`, `find-methods`,
  `table-relation`, `form-clone`, `datasource-method` and `control-method`. They are XML-only —
  each document comes back by name, which is the shape the existing multi-document handlers use
  and the one that works off a D365FO VM.
- `CliMcpParityTests` gained the matching invariant: a `generate` sub-command with no
  `generate_object` objectType fails the build.

### Added — what the MCP server was missing
- **`analyze(mode=completeness)`** — the one analysis that reads the developer's working tree
  rather than the index, previously CLI-only.
- **`object_patterns` gained three domains and an action**: `domain=table`, `domain=report` and
  `domain=mobile-app` (list + spec), and `domain=form, action=analyze` — the mined half of the
  form toolkit. The tool used to answer these with "not backed here, use the CLI", for catalogs
  that are pure in-process data.
- **`get_knowledge(kind=bp-moniker)`** — validate, search and render a `_BPSuppressions.xml`
  block against names extracted from a real installation.
- **`get_object_info(objectType=security-policy)`**.

### Added — what the CLI was missing
- **`d365fo find extensions --merged`** — the effective merged table schema (base fields, indexes,
  relations and field groups with every extension folded in, each member labelled with the object
  that contributes it). It was reachable over MCP and from nowhere on the CLI, which is the wrong
  way round for a repository whose CLI is the primary surface.

### Added — the check that keeps them together
- **`CliMcpParityTests`** walks Spectre's own registration tree and the MCP tool catalog and fails
  the build when a command is published in neither the manifest nor a declared exclusion, when a
  manifest entry names a command or an MCP route that does not exist, when an MCP tool is reachable
  from no command, or when an `ObjectModifyEngine.Operation` is missing from either surface. Both
  inventories were hand-written and both had gone stale; deriving the ground truth from the
  registration itself is the only thing that has ever kept them honest.
- Six implementations moved into Core so the two surfaces share them rather than agreeing by
  inspection: `CompletenessAnalyzer`, `FormPatternMiner`, `ExtensionAnswers`, `BpMonikerAnswers`,
  `PatternCatalogAnswers`, `BatchStepParser`.

### Added — grounded knowledge catalogs
- **`d365fo bp-moniker`** — `validate`, `search`, `suppress`, `extract`. Every Best-Practice
  moniker has been guessed wrong at least once, and nothing about the spelling separates the real
  `BPErrorPrivilegeNotCoveredByDuty` from the entirely plausible `BPCheckNamingConventions`; a
  suppression naming a moniker that does not exist suppresses nothing while looking deliberate.
  So the catalog never infers — a name is real because an installation declared it.
  Two sources, extracted from `PackagesLocalDirectory` and shipped as a snapshot so the answer
  works with no install: canonical names from every model's `AxRuleSet/*.xml`, and message text
  from the resx resources embedded in `bin/BPExtensions/*.dll`. Measured on this repo's own host:
  144 rule sets, **409 canonical monikers**, 17 rule assemblies, 726 entries of which 724 carry
  real message text. The 317 non-canonical entries are resource strings belonging to the upgrade
  and form-conversion tooling — kept, because their text is searchable, but flagged
  `canonical: false`, since presence in the catalog is not what makes something a rule.
  Lookup is deliberately **case-sensitive** (xppbp and the suppression reader match exactly), and
  a case-only miss is answered with the right casing rather than a flat "no".
  `D365FO_BP_CATALOG_PATH` points at a snapshot matching an instance's own D365FO version.
  The resources are read through `PEReader` rather than by loading the assemblies — loading a
  D365FO rule assembly drags in its dependency graph for the sake of a string table.
- **Five knowledge topics**, taking the corpus from 38 to 43. Each claim was checked against
  this installation before it was written, and the ones worth stating are the ones a plausible
  guess gets wrong:
  - `document-attachments` — `DocumentManagement::attachFile` takes **nine** arguments, the last
    optional. The eight-argument call therefore COMPILES, and a value meant as notes lands in
    `_attachmentName`: the attachment is stored under the note text, nothing fails, and it only
    shows when someone opens the attachment list. `DocuRef`/`DocuValue`/`DocuType` are **tables**
    while `DocumentManagement`/`DocuAction` are classes; the link is `RefTableId`/`RefRecId`/
    `RefCompanyId` (verified field names — `RefDataArea` also exists and is not the one).
  - `global-class-statics` — `Global` declares **375** static methods, of which only **34** are
    also compiler predefined functions and therefore callable bare; the other 341 need `Global::`.
    In the other direction `strFmt`, `today`, `setPrefix`, `curUserId`, `conPeek`, `funcName` and
    `fieldId2Name` are predefined functions that `Global` does NOT declare, so `Global::strFmt(…)`
    does not compile however natural it reads.
  - `system-objects` — the kernel types no AOT file declares, why the index cannot carry them, and
    why `validate references` degrades an unknown declared type to a warning. Checked: `xRecord`,
    `Common`, `xSession`, `xApplication`, `xGlobal`, `Args` and `ClassFactory` have no AOT file at
    all, while `xUserInfo` — which looks like the same family — is an ordinary `AxClass`.
  - `report-print-destinations` — `SRSPrintDestinationSettings` (68 methods) with plain accessors:
    `printMediumType()`, `fileFormat()`, `fileName()`. `parmPrintMediumType()`, `toFile()`,
    `toScreen()` and `lockDestinationProperties()` read like the API and do not exist.
    `SRSPrintMediumType` has six values and `PDF` is not one of them — PDF is an
    `SRSReportFileFormat`. Set the destination BEFORE `startOperation()`, with
    `parmShowDialog(false)`, or the run has already resolved it.
  - `rdl-design-expressions` — the `=Fields!`/`Parameters!` language, aggregate SCOPE (a total
    with no scope argument is correct in every single-group test and wrong in a page footer), and
    that `IIf` evaluates both branches, so guarding a division in the result still divides by zero.
- **`d365fo mobile-pattern list|spec`** — warehouse scanner screens, seven recipes across the two
  frameworks. The list leads with the framework DECISION rather than the recipes, because it is
  the one choice that cannot be taken back cheaply: the same screens are built by ProcessGuide
  (controller, step, page builder, data processor, navigation agent, action — each behind an
  abstract factory, each an extension point) and by the legacy `WhsWorkExecuteDisplay` hierarchy
  (all of it in one class with a `displayForm()` per mode). Picking wrong is a rewrite.
  Counted here rather than recalled: the `ProcessGuide` package holds 382 classes, of which
  `ProcessGuidePageBuilder` has 75 subclasses, `ProcessGuideStep` 74,
  `ProcessGuideNavigationAgent` 40, `ProcessGuideController` 25, `ProcessGuideAction` 23; the
  abstract `WhsWorkExecuteDisplay` has 64 subclasses in ApplicationSuite/Foundation alone.
  Two recipes deliberately ask for **no code at all** — a screen's title, icon and menu placement
  are warehouse configuration, and GS1 barcode splitting is barcode configuration. Writing a class
  for the first or a `parseBarcode()` for the second is the mistake those recipes exist to prevent.
  `MobileAppRecipesAotTests` resolves every named class against a real installation.
- **`d365fo report-pattern list|spec`** — the seven SSRS shapes as implementation recipes:
  object roster, base classes, the one `generate report` call that produces the stack, what still
  has to be written by hand, and the checks worth running. `generate report` could already build
  every one; what was missing was the layer that says WHICH — and getting it wrong is expensive in
  a way a form-pattern violation is not, because there is no pattern XML to validate a report
  against. A pre-processed requirement built on `SRSReportDataProviderBase` simply behaves wrong
  in batch with nothing failing anywhere.
  Every base class was **counted in this installation** rather than recalled —
  `SrsReportRunController` 152, `SRSReportDataProviderBase` 95,
  `SrsReportDataProviderPreProcessTempDB` 88, `SrsReportDataContractUIBuilder` 59,
  `SrsPrintMgmtFormLetterController` 6 — and each recipe names shipped reference objects to read
  instead of working from prose. `ReportRecipesAotTests` resolves all 11 of them against a real
  `PackagesLocalDirectory` and asserts each extends the base its recipe claims; it is inert where
  there is no install, rather than passing vacuously.
- **`d365fo table-pattern list|spec`** — the decision layer over `generate table`. The patterns,
  their canonical `TableGroup` and their default fields already existed, but only as a value
  `--pattern` accepted: an agent choosing a shape could not see what the choices were or what each
  implied, so it guessed a name (one wasted round trip on the refusal) or skipped `--pattern` and
  got a table with no `TableGroup` at all.

### Added — the structural half of `modify`
- **Seventeen new `modify` sub-commands**, taking the write surface from 5 operations to 22:
  `add-index`, `add-relation`, `add-field-group`, `add-delete-action`, `rename-field`,
  and the removals `remove-field`, `remove-index`, `remove-relation`, `remove-field-group`,
  `remove-delete-action`, `remove-enum-value`, `remove-control`. Before these, an agent that
  wanted to add an index to an existing table had no path through the CLI at all and fell back
  to editing AOT XML by hand — which walks straight past the grounding, form-pattern and
  reference gates the tool exists to enforce. Each goes through `ObjectModifyEngine`, so each
  inherits the extension fallback (never overwrite a model this installation does not own),
  the journalled pre-image (`d365fo undo` reverts it), and contract-order canonicalisation.
- Guards that cost nothing and save a build cycle: `add-index` refuses a field the table does
  not declare (kernel fields excepted), is unique unless `--allow-duplicates`, and rejects
  `--allow-duplicates` alongside `--alternate-key`; `add-delete-action` accepts only the four
  actions the platform defines; `add-relation` pins the concrete
  `AxTableRelationConstraintField` discriminator, without which the metadata reader throws on
  the abstract base; `rename-field` rewrites the indexes, field groups and relation constraints
  that name the field, and says plainly that X++ `fieldStr()`/`fieldNum()` references are not
  rewritten.
- `D365FoErrorCodes.MemberNotFound` for the collection members the removals address.
- **`modify` reaches every kind the bridge can write, not five.** `SupportedKinds` was a
  hand-written set of `class, table, edt, enum, form` while the bridge resolves its collections
  from `ObjectTypeRegistry.BridgeCollections()`, which names **41** — so `modify property`
  refused a query, a privilege, a menu item, a service group, a view, a report and a tile the
  layer underneath was perfectly able to write, and the refusal named the five as if they were
  the platform's limit. Same drift as the extension-type lookup in #171, same fix: derive it.
  An unknown kind now names the near misses rather than printing all 41.
- **`modify add-query-range` / `remove-query-range`** for AOT queries. The datasource is optional
  when the query has exactly one; with two or more the command refuses and lists them, because a
  range on the wrong datasource returns the wrong rows silently instead of failing.
- **`modify add-entry-point` / `remove-entry-point`** for security privileges, writing the six
  independent permissions the security model actually has — there is no `AccessLevel` member, and
  writing one produces a privilege that grants nothing while reading as deliberate.
- **`modify batch`** — several changes to one object in a single read-edit-write, from
  `--operations` JSON or `--operations-file`. Adding a field, an index over it and a field group
  showing it was three bridge round trips, three journal entries, and two intermediate states
  published to disk (one of them a table carrying a field no index covers). Batched, the object
  moves from one valid state to the next in one write, and a refused step discards the batch with
  **nothing written** — the answer says so, because "step 3 of 5 failed" otherwise reads like a
  half-applied change.
- **`get table --merged`** and `extension_info(mode="table-merge")` now return the effective
  schema: base fields, indexes, relations and field groups with every TableExtension folded in,
  each member labelled with the object contributing it. An extension whose file cannot be read is
  **reported**, not skipped — a merge missing a contributor answers "that field does not exist"
  with the same confidence as a complete one. Verified against the shipped `VendInvoiceInfoTable`:
  126 fields, 11 of them from 4 extensions.

### Added
- **`prepare test` resolves a TABLE, not only a class.** A table method is named the way a
  developer says it — `d365fo prepare test CustTable.validateWrite` — and the dotted form is
  split before resolution. The symbol index stores *declared* members only, so a table that has
  never overridden `validateWrite` has no row for it, which is exactly the method the caller
  came for; the inherited kernel data methods are now listed from `TableDataMethods` beside the
  table's own overrides, each labelled with where it comes from. The answer carries the scaffold
  call already spelled `--table`, and the shape a table test needs that a class test does not:
  arrange a buffer with `initValue()` rather than selecting a row, assert the verdict **and** the
  infolog line the rule writes, and keep the accepting case beside the rejecting one — without it
  a rule that refuses every row passes its own test. Write-path methods (`insert`/`update`/
  `delete`) get a transaction and an assertion against a re-read instead of the buffer.
- `TableDataMethods.All`, `.IsWritePath()` and `.IsVerdictMethod()` — the kernel data-method
  catalog is now enumerable, not only addressable by name.

### Fixed — found by running against the live installation
These five were invisible to a green suite: every one needed a real `IMetadataProvider`, and
three of them were wrong about what Microsoft's own AOT actually writes.

- **The bridge could not read a table at all.** `readObjectXml` serialised with
  `XmlSerializer`, which reflects a type eagerly and refuses anything implementing
  `IEnumerable` without `Add(object)` — Microsoft's `AccessGrant` does exactly that, so every
  artifact transitively holding one (`AxTable`, `AxSecurityPrivilege`, `AxMenuItem*`) failed
  with *"There was an error reflecting type 'AxTable'"*. The write path had the identical
  fault. `modify` therefore never worked against a real installation for the kinds people use
  most. Both now use `DataContractSerializer`, which is what the `validateArtifact` path
  already used and already explained: the MetaModel types are DataContract-annotated and that
  contract is what the on-disk format encodes.
- The read path reported only the outer exception, so *"error reflecting type 'AxTable'"* was
  undiagnosable. It chains the inner exceptions now, as the validate path already did.
- **Every `modify remove-*` command failed on invocation.** `ModifyRemoveSettings` was
  `abstract`, and Spectre.Console.Cli constructs a command's settings by reflection — so all
  seven compiled, registered, and appeared in `--help`, then died with *"Could not resolve type
  'ModifyRemoveSettings'"*. Engine tests could not see it because they call the engine, not the
  command. `CommandSurfaceTests` now walks all 175 registered settings types.
- **A delete action was written naming nothing.** `AxTableDeleteAction` declares
  `Name, DeleteAction, Relation, Table, Tags` — the related table is `<Table>`. The tool wrote
  `<RelatedTable>`, which the contract does not have, so the serializer dropped it and a
  `Cascade` rule with no target reached disk while the write reported `ok`. The extractor read
  the same wrong element, which is worse: measured on this repo's own host, the index held
  **0 delete actions across 214 packages** and `get table` answered `deleteActions: []` for
  every table in the installation.
- **The index held 4,896 queries and zero datasources.** Shipped queries use
  `AxQuerySimpleRootDataSource` and `AxQuerySimpleEmbeddedDataSource`; the extractor matched
  `AxQuerySimpleDataSource` / `AxQueryDataSource`, which occur in no shipped query at all. Only
  the sample fixtures use the shorter name, which is exactly why the suite stayed green. Matching
  now keys on the `DataSource` suffix, which also keeps `…DataSourceField`, `…Range` and
  `…Relation` out — a prefix match would have swept those in.

### Fixed
- **`modify` never canonicalised member order before writing back.** The disk write path has
  always done it (`ScaffoldFileWriter.Finalize`) but the bridge path serialised the edited
  document as-is. `DataContractSerializer` — which is what reads AOT XML — matches children in
  contract order and *skips* anything arriving out of turn: it is not rejected, it is dropped.
  So an edit that had to create a missing collection (`<Fields>` on a table that had none,
  `<EnumValues>`, `<Controls>`) appended it after a later-ordered sibling, the write came back
  `ok`, and the change was silently absent. `modify property` had the mirror problem, inserting
  every property directly after `<Name>` — far too early for most of the AxTable contract. Both
  are covered by tests that assert the written element order.
- **A doc comment was reported as a method's signature.** `ExtractSignatureLine` skipped blank
  lines and attribute blocks but not comments, so any method opening with `/// <summary>` — or a
  `//` note, or a `/* … */` banner — stored that line as its exact declaration. Measured on the
  shipped `SalesTable`: **362 of its 621 methods** had an unusable signature; after the fix, zero.
  This is worse than an empty signature, because `prepare change`, `get table` and `get class`
  present it as the declaration a CoC wrapper has to match exactly, and a green build cannot
  correct it. `IsStatic` and the inferred return type were derived from the same line and were
  wrong with it. Block comments that close on the declaration line are handled.
  **An index built before this fix keeps the bad signatures — re-run `d365fo index extract`.**
- `extension_info(mode="table-merge")` promised an "effective merged schema" and returned the
  extension roster. Returning a list under a contract that says "merged" is worse than returning
  a list, because a caller that trusts it reads a missing field as a field that does not exist.
  The merge is now computed — see `TableMergeAnalyzer` under Added.
- README claimed 310+ tests (1 373), 19 skills (38), 29 `generate` commands (33), 27 adapter
  tools (28), and enumerated 19 of the 38 topic files. The skill listing is now generated from
  `skills/_source`, so it cannot drift again silently.

### Security
- **`Microsoft.Data.Sqlite` 8.0.10 → 10.0.11**, which moves the transitive `SQLitePCLRaw`
  stack from 2.1.6 to 2.1.12 and clears **GHSA-2m69-gcr7-jv3q** (high severity). NuGet had
  been printing `NU1903` on every build and nothing was watching. The bump also aligns the
  package with the `net10.0` target. Verified against the shape people actually install:
  `scripts/smoke-published-cli.ps1 -Rid win-x64` passes, including the bundled native SQLite
  in the trimmed single-file binary that issue #182 was about.

### Changed — CI
- **Warning-count ratchet** (`scripts/check-build-warnings.ps1`, baseline 117). The count may
  fall freely; any rise fails the run with the new warnings grouped by code. A hundred-odd
  standing warnings are exactly how `NU1903` stayed invisible.
- **The test logger no longer collides.** Both assemblies wrote `test-results.trx` into one
  directory, so the second overwrote the first — and when a run went red, the surviving file
  was usually the assembly that PASSED, leaving the failing test unnamed in the CI artifact.
  Now each writes its own default-named file.
- **The test suite wrote into the developer's real index — and pruned their undo history.**
  `ModificationJournal.ForIndex` resolves the journal to `<dirname(D365FO_INDEX_DB)>/journal`,
  and every scaffold-writing test journals. On a machine where `d365fo init` has configured
  `D365FO_INDEX_DB` — the normal state — a full run appended into the real journal, and the
  500-entry cap then evicted the developer's genuine entries oldest-first. Measured on this
  repo's host: exactly 500 entries, the newest a `scaffold-write` naming a test temp directory.
  Both assemblies also ran as concurrent processes appending to and pruning that one directory.
  A `[ModuleInitializer]` now points each test process at its own index; `D365FO_PACKAGES_PATH`
  is deliberately left alone so the AOT-gated tests still run against a real installation.
- **The suite's intermittent failure had a name after all.** Twenty test classes called the
  process-wide `SqliteConnection.ClearAllPools()` in `Dispose` to unlock their temp database.
  That disposes every pooled connection in the process, including one another test is mid-query
  on, so the loser failed with `ObjectDisposedException: 'SQLitePCL.sqlite3'` from somewhere
  unrelated — about one full-suite run in ten, and never reproducible when an assembly ran
  alone. Replaced with `SqlitePool.ReleaseFor(path)`, which clears only that database's pools
  (all three connection-string spellings this codebase opens). **0 failures in 14 consecutive
  full-suite runs**, against 2–3 per 10 before.
- A flaky assertion in `WorkflowScaffolderTests` and `ScaffoldFileWriterAtomicityTests` read
  "which files were written" off a `Directory.GetFiles` listing taken immediately after the
  writes. Under load that listing can miss an entry the rename just created, which surfaced
  as "Expected 3, Actual 2" with no exception anywhere — the writer had already proven the
  file was there by taking `FileInfo.Length` on it. Existence is now queried per path
  (`WrittenFilesAssert`). A real but secondary cause — the `ClearAllPools` entry above is what
  the remaining failures turned out to be.

### Added — documentation
- This file, and `SECURITY.md`.

---

## 2026-09-01 — trimmed publish

### Fixed
- The trimmed, single-file, self-contained build — the shape `install.ps1` / `install.sh`
  actually produce — failed on every SQLite query and on the native SQLite load, and returned an
  empty journal instead of an error, all while the test suite stayed green (#182). CI now
  publishes that shape and diffs it against an ordinary build
  (`scripts/smoke-published-cli.ps1`).

## 2026-08-31 — the upstream 1.15.0 wave

### Added
- **Compiler-oracle validator**: the validator wave ported from upstream, with the compiler as
  the oracle rather than hand-held expectations.
- **`prepare test`** (`mode=test`): everything needed to write a SysTest, before writing it.
- **Kernel table-method catalog** for `prepare`, EDT `StringSize` inheritance, CoC target
  normalization.
- **`generate report-extension`** — the three compiler-checked ways to extend a shipped report.
- **Report scaffold depth**: `--pre-process`, `--controller-type print-mgmt`, `--ui-builder`.
- **`generate table --field-group` / `--index`**, with valid-time-state index properties.
- `generate table-relation` and `generate find-methods` augmenters, and the catalog-driven form
  expander.
- Three knowledge topics — warehouse-app, barcode-scanning, runtime-functions — plus
  language-core additions, taking the corpus from 35 to 38.
- Labels: search/resolve hits are confirmed against the `.label.txt` before being recommended.

### Fixed
- Every pattern `generate form` emits now compiles; the expanded forms are something the AOS
  accepts.
- The `#184` report DP and contract scaffolds now compile.
- Every scaffolder wraps `Source`/`Declaration` in CDATA (#183).
- Labels resolve the `@File:Id` token shape the AOT actually writes.
- Knowledge corrections carried over from the upstream 1.15.0 wave.
- Kernel enums, red-first SysTest, `NumberSeqFormHandler`, form `DataGroup` honesty.

## 2026-08-21 / 2026-08-23 — generate and modify correctness

### Added
- Fields can be added to a table extension offline.

### Fixed
- `--verify` is honoured on every `generate` subcommand, and only a refused artefact fails it.
- `modify` resolves extension kinds from the registry rather than a private table.
- EDT lookup recovers truncated whole-name matches and matches `GetEdt` case-insensitively.
- Skills frontmatter is quoted and parsed in CI (#172 shipped frontmatter no YAML parser
  could read while CI stayed green).

## 2026-08-06 / 2026-08-07 — forms, eval and validation depth

### Added
- Clone a reference form under a new name (#164).
- Cross-check the shipped catalogs against the installation (#164).
- `test run` invokes the real SysTest runner, and its result document is parsed (#160).
- The grounding gate applies uniformly across `generate`, with property honesty (#161).
- Security and data-entity scaffolding depth (#162).
- Per-family root-shape validation rules XML009–XML013 (#163).

### Fixed
- A renamed datasource is followed into the design and the join (#164).
- A bound field's control type is derived from the field (#164).
- The atomic write is actually atomic (#158).

## 2026-04-23 — bootstrap

### Added
- The `d365fo` CLI, the dual Agent Skills layer (Anthropic + Copilot), the extract pipeline and
  the first parity commands.
