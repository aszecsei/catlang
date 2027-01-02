# instances

Finds what a program consists of: each function once for all type arguments that it gets, and the size of every type. This package does not know C, source code, or how a type argument was found.

`add_queries(&engine)` connects these queries of [`model`](../model):

| Query | Its answer | Module |
| --- | --- | --- |
| `CodeOf` | the steps of a function with known types. Every call names the function that runs, or a place in a table | `calls`, `replacing` |
| `TableFor` | the functions in the table of a type for a `dyn` type | `calls` |
| `SizeOfType` | the size and the alignment, which are the same as in C | `sizes` |
| `PartsOfProgram` | all functions, variables, constants, tables, and libraries that the program needs | `parts` |

`NeedsOf` in `needs` says what one function needs. The search reads only this, so a change in one function does not make it read the code of the others. `prepare_functions` finds the code of all functions on all processors, before the search goes through them in its order.

They ask for `LoweredOf`, `KeptCodeOf`, `SignatureOf`, `ContentsOf`, `ImplementationOf`, `SlotsOf`, `KnownType`, `ValueOf`, `BodyOf`, and others, which other packages answer.

`PartsOfProgram` also finds the mistakes that only a finished program can have. `systems` finds what needs an operating system on a platform that has none, and `hints` the place where a `const` would help. `fitting` changes the steps of a copy for `Never`, whose member types are `Never` even where the generic code knows another type.

## Rules

- **The search begins with `main` and with what C can find**: functions for C, and functions and variables in a section. What nothing uses is not in the program.
- **Code that a known condition excludes is not in the program**, and neither is what only this code needs. [`evaluate`](../evaluate) decides this.
- **A program of tests begins with its tests**, and not with `main`.
- **The order depends only on the code.** A function comes directly before the ones that it needs first, so the same program always becomes the same C code.
- **A join is made again after type arguments have replaced its members.** `T | i32` with `i32` for `T` is `i32`, and two joins with the same members are one type.
- **A call of a function that `Never` does not have becomes a step that stops the program.** `Never` fits every type parameter, also one that requires an interface. The functions that an interface provides do not count either.
- **A function whose type arguments grow with each call is a mistake**, because it would need copies without end. `measures` has the sizes of types for this.
- **The mistakes in a function of a library count only if the program uses it.** `PartsOfProgram` has them, from `BodyOf`.
- A type that is still unknown here is a mistake in the compiler, and `PartsOfProgram` says so. No C code is written then.

The tests make the steps of small programs by hand. Those of [`c_output`](../c_output) use this package as well, and run the result.
