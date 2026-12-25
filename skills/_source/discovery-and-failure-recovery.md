---
id: discovery-and-failure-recovery
description: How to discover D365FO objects, methods and CLI options before using them, and what to do when a read-only discovery call fails (METHOD_NOT_FOUND, an object-not-found code, BAD_INPUT) versus a genuine configuration, validation, bridge or write failure. Invoke when a `d365fo` call returned `ok:false`, when about to call a method or option you have not seen in a CLI result, or when deciding whether to stop and report or to keep investigating.
covers: discover before use, recovering from METHOD_NOT_FOUND / *_NOT_FOUND / BAD_INPUT, which failures genuinely block
applyTo:
  - "**/*.xpp"
appliesWhen: User intent involves a failed `d365fo` call, an `ok:false` result, METHOD_NOT_FOUND, an object that "does not exist", a rejected option or argument, or a method name or signature that has not been confirmed through the CLI.
---

> ⛔ **NEVER write X++ AOT XML files directly** via PowerShell, terminal file commands (`Set-Content`, `Out-File`, `New-Item`), editor write tools, or any raw text approach. The XML schema is proprietary. **ALWAYS use `d365fo generate …` commands** to produce correct AOT XML. If `d365fo` is unavailable in PATH, stop and ask the user to install it.

# Discovery and failure recovery

Two things pull in opposite directions, and both are rules:

- Nothing is used before the CLI has shown it exists. Names and signatures
  come from CLI results, never from memory.
- A failed *read-only discovery* call is information, not a stop sign. The
  fix for a wrong guess is another read, not a question to the user.

What does stop work is a failure of the operation you were about to perform
(configuration, validation, the bridge, a write) — and even then only that
operation stops.

## Discover before use

| You are about to… | Look it up first |
|---|---|
| Run a command or pass an option you have not used | `d365fo schema --output json`, or `d365fo <command> --help` |
| Call a method on a class | `d365fo get class <Name> --output json` — `methods` are declared on the class, `inheritedMethods` come from its base classes |
| Use a table field, index or relation | `d365fo get table <Name> --output json` |
| Use a form control or data source | `d365fo get form <Name> --output json` |
| Rely on what a method does or returns | `d365fo read class <Name> --method <M>` (declaration and source) |
| Refer to an object you only half remember | `d365fo search any <fragment> --output json` |
| Change a method and need what it calls and who calls it | `d365fo analyze calls <METHOD> --output json` (the class and method joined by `::`) — callees read from the X++ and resolved to the declaring class, callers found by source search |

Never invent a method name or a signature. If it is not in a CLI result, it
is a guess, and `d365fo validate references` will say so.

Long search and find answers repeat the packages root in every hit's
`sourcePath`. Add `--relative-paths` (MCP `relativePaths: true`) to get each
path relative to its root and the roots once in `data.sourceRoots`. The file
is `sourceRoots[sourceRoot ?? 0]` joined with `sourcePath`.

## Recover from read-only discovery failures

Report the failed probe in one line, then continue with a grounded
alternative. Correcting a read-only discovery command needs no permission
from the user. Do not repeat a call unchanged — if the second attempt is the
same as the first, nothing was learned.

| Result | Next probe |
|---|---|
| `METHOD_NOT_FOUND` | `d365fo get class <Name> --output json` and read both `methods` and `inheritedMethods`; follow `class.extends` and `get class` each base. The method may be inherited, may live on a different class, or may be spelled differently. |
| An object-not-found code (`CLASS_NOT_FOUND`, `TABLE_NOT_FOUND`, `EDT_NOT_FOUND`, …) | Check the kind and the spelling with `d365fo search any <fragment>`; check `d365fo index status` and `d365fo index refresh` when the index is stale; check whether it is a kernel type with no AOT file (see [system-objects](system-objects.md)). Only then conclude it is missing. |
| `BAD_INPUT`, `INVALID_ARGS` | Read `d365fo schema --output json` or `d365fo <command> --help` for that command, correct the invocation, run it once. |
| Any other code | Read `error.message` and `error.hint` and investigate. An unfamiliar error is not automatically recoverable — and not automatically fatal either. |

## What genuinely blocks

These stop the **affected operation**. Relay `error.message` and `error.hint`
to the user and wait; independent, supported read-only investigation may
continue meanwhile.

| Failure | Examples |
|---|---|
| Configuration | `d365fo doctor` reports a problem, `PACKAGES_PATH_MISSING`, `NO_INDEX` that `index extract` cannot fix, `d365fo` not on PATH |
| Validation | `VALIDATION_FAILED`, `validate references` / `validate xpp` exit 2, form-pattern violations |
| Grounding | `GROUNDING_REQUIRED` — run `prepare` and pass its token |
| Bridge | `BRIDGE_REQUIRED` |
| Write | `WRITE_FAILED`, `INSTALL_FAILED` |

## What never changes

- Never bypass a validation or write gate, and never treat an error as
  success.
- Never read, search or edit AOT XML on disk to work around a failed
  discovery call, and never use generated `XppSource` as a metadata source.
  CLI-returned metadata and CLI-returned X++ source are the permitted sources.
- Never fall back to PowerShell or Python scripts.

## Worked example

```sh
d365fo read class <Class> --method <GuessedName>
# → ok:false, METHOD_NOT_FOUND, hint: "Available methods: …"
```

The probe failed; the guess was wrong, not the situation. `read class` reads
only the source of the class it is given, and its hint lists only methods that
class itself declares — an inherited method will not be there. One line to the
user ("`<GuessedName>` is not declared on `<Class>`"), then:

```sh
d365fo get class <Class> --output json        # read `methods` and `inheritedMethods`; note class.extends
d365fo get class <BaseClass> --output json    # follow the chain if the name is still missing
d365fo read class <DeclaringClass> --method <ActualName>   # read it where it is declared
```

Stopping at the first `METHOD_NOT_FOUND` — or asking the user which method
was meant — would waste a round the CLI can answer itself.

<!-- canon:failure-handling -->
- Discover before use: inspect commands and options with `d365fo schema` or `--help`;
  inspect an object's methods, fields and signatures with `d365fo get class|table|form`;
  read declarations and method source with `d365fo read`. Never invent a method name or signature.
- A failed read-only discovery or usage call is a probe, not a stop: report it in one line, then
  continue with a grounded alternative. Never repeat an unchanged call, and never ask the user's
  permission just to correct a read-only discovery command.
- `METHOD_NOT_FOUND` — read the method list and the base classes (`get class`: `methods`,
  `inheritedMethods`, `class.extends`). An object-not-found code — verify kind and spelling
  (`search any`), index freshness (`index status` / `index refresh`) and whether it is a kernel
  type before concluding it is missing. `BAD_INPUT` — read `schema` or `--help`, correct the call.
  An unknown error code needs investigation (`error.message`, `error.hint`), not a guess.
- Configuration, validation, bridge and write failures block the affected operation: relay
  `error.message` and `error.hint` to the user. Independent supported read-only investigation
  may continue. Never bypass a validation or write gate, never treat an error as success.
- Never read, search or edit AOT XML directly, and never use generated `XppSource` as a
  metadata-discovery workaround — only CLI-returned metadata and X++ source. Never fall back to
  scripts.
<!-- /canon -->
