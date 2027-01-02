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
| `TestsOfProgram`, `TestBody` | the tests of a program with what runs around them, and the code around one test |
| `WhyMissing`, `WhyEndless` | the reason why there is no function or no size, for a message |

`queries.cat` has the ones that only this package asks. `prepare_check` checks the declarations of a program on all processors, before `ProgramCheck` asks for them one by one.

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
| `owning`, `ownership` | which types are owned, and where a function uses such a value after giving it away, or loses it |
| `endless` | types that contain themselves without an end |
| `tests` | the functions with `@test`, `@setup`, and `@teardown` |
| `work` | the `Checker`, which every query starts for itself |

## Rules

- **Nobody checks a body to learn something about a declaration.** An edit in a body therefore checks only this body again. The one exception is a function without a stated result type.
- **`.None` means that there was a mistake, or that the query has to stop.** `is_stopped` tells which. The code after it gets the type `UNKNOWN`, about which there are no further messages.
- **Declarations that need each other are no failure of the engine.** Each query that can be in such a circle has an `in_circle`. `check` then goes through the circle in the order of the program, so the message does not depend on which thread came first.
- **The messages are those of the compiler in F#**, at the same places. `tests/` at the top of the repository has most of them.

- **`ownership` reads the checked code, and not the syntax.** It looks at a generic function once, and not at every copy.

The tests check programs that are only in memory, with the real `core.cat` and `std`.
