# check

Finds the type of every expression, and all mistakes that depend on types. The result is code in which every type is known and every conversion is written out, so what comes after this package makes no decision about the language.

```
add_queries(&engine)
...
let mistakes = context.ask<ProgramCheck>(())?.mistakes
let body = context.ask<BodyOf>(id)?
```

The engine also needs the queries of [`names`](../names), [`lower`](../lower), [`instances`](../instances), and [`evaluate`](../evaluate), because a type can contain a number that has to be computed, as in `[size()]i32`.

The queries in [`model`](../model) are what other packages can ask:

| Query | Its answer |
| --- | --- |
| `ProgramCheck` | all mistakes in the files that the user has written |
| `BodyOf` | the checked code of a declaration, with the mistakes in it |
| `SignatureOf`, `ContentsOf` | what others see of a function, and what a value of a type is made of |
| `ImplementationOf`, `SlotsOf`, `KnownType` | which function runs for known types, what the table of a `dyn` type has, and what a member type means |
| `ResultOf`, `MainBody` | a result type that the program leaves out, and the code around `main` |

`queries.cat` has the ones that only this package asks.

## The modules

| Modules | What they do |
| --- | --- |
| `declarations`, `signatures`, `contents`, `resolving` | what a declaration says, without the code in it |
| `implementing`, `blocks`, `methods` | what types implement, and which function that leads to |
| `checking`, `using`, `programs` | everything that can be wrong outside of bodies |
| `bodies`, `expressions`, `statements`, and the modules for each kind of expression | the code |
| `calls`, `solver` | the function of a call, and its type arguments |
| `patterns`, `matching`, `coverage` | what patterns match, and whether the arms of a `match` cover every value |
| `globals`, `numbers` | the values that have to be known during compilation |
| `work` | the `Checker`, which every query starts for itself |

## Rules

- **Nobody checks a body to learn something about a declaration.** An edit in a body therefore checks only this body again. The one exception is a function without a stated result type.
- **`.None` means that there was a mistake, or that the query has to stop.** `is_stopped` tells which. The code after it gets the type `UNKNOWN`, about which there are no further messages.
- **Declarations that need each other are no failure of the engine.** Each query that can be in such a circle has an `in_circle`. `check` then goes through the circle in the order of the program, so the message does not depend on which thread came first.
- **The messages are those of the compiler in F#**, at the same places. `tests/` at the top of the repository has most of them.

## What is missing

The message is "… is not supported by this compiler yet" for packs, `params`, `via`, and `embed`. These have no message at all:

- The rules for owned values. A program that uses one after giving it away is accepted.
- Warnings.
- The sizes of types that contain themselves only through their type arguments, and member types without an end.

Other packages cannot compile two things yet, and the C compiler or the interpreter stops with a message about them: a `dyn` value made from another `dyn` value, and some conversions of values whose type contains `Never`.

The tests check programs that are only in memory, with the real `core.cat` and `std`.
