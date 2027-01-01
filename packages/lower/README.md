# lower

Writes checked code as simple steps. Every value has a place, everything happens in the order in which it is written, and a check that can stop the program is a step of its own. The evaluation at compile time and the output of C read only these steps, so neither has to know the rules of the language a second time.

```
add_queries(&engine)
...
let code = context.ask<LoweredOf>(.Declared(id))?
```

The query `LoweredOf` in [`model`](../model) gives a `Lowered` for a `FunctionId`. It can contain type parameters, because the package `instances` replaces them for each use. `write_steps` in `model` shows the steps as text.

| Module | What it does |
| --- | --- |
| `functions` | finds the code for each kind of function |
| `expressions` | writes the expressions and statements of a body as steps |
| `steps` | collects steps, and drops what nothing leads to |
| `places` | the places of parts, and the comparisons of numbers |
| `automatic` | the implementations that the compiler writes, such as the `Equal` of a struct |
| `replacing` | puts a type in the place of `Self` |
| `verify` | stops a debug build of the compiler if the steps do not fit together |

- **An operand never changes.** A value that is read from something that can change is copied first, unless the next step uses it.
- **`defer` has no form in the steps.** Its code is written once for each way out of the block, and each copy has slots of its own.
- **Every check is there in all builds.** `Check` is for what the compiler tests, and `Stop` for a `panic` or an `assert` of the program.
- **Nothing is left out because of a known condition.** `LocalSlot.is_known` marks the conditions that [`evaluate`](../evaluate) can look at later.
- **A body with a mistake becomes one step that stops.** Only an evaluation at compile time can come to it, because a program with mistakes is never finished.

This package must not know how large a value is, how C writes anything, or which function a type parameter leads to.
