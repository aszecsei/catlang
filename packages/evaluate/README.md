# evaluate

Runs the steps of functions without compiling them. It finds the values that have to be known during compilation, such as the starting value of a global variable, and it can run a whole program.

```
add_queries(&engine)
...
let value = context.ask<ValueOf>(use_)?
let exit_code = run_program(&reading, &shared, stdout(), stderr())
```

`ValueOf` in [`model`](../model) gives a `Constant`, or a `Failure` with the reason why nobody can know the value during compilation. Both uses share everything but the rules: a value must not depend on what happens while the program runs, and a whole program can use the heap and write output.

| Module | What it does |
| --- | --- |
| `values`, `programs` | the two uses |
| `translation` | turns the steps of `CodeOf` into the instructions in `code`, when a function is called for the first time |
| `machine` | runs the instructions |
| `natives` | the functions that a finished program has in C, such as `core_heap_alloc` |
| `memory`, `layout` | the blocks of memory, and where the parts of a value are in them |
| `constants` | turns memory into a `Constant`, and back |
| `choosing` | the side of an `if` that stays, if its condition is known |

- **Values are bytes, as in the finished program.** So a pointer to a field or a cast of one needs no special case. The layout is the one of C with addresses of 64 bits, also if the program is for another platform. `size_of` asks `SizeOfType` instead.
- **An address is the number of a block and a place in it.** Every access is checked, and the number of a block is never used again. A program therefore stops if it uses memory that it has freed.
- **During compilation, each byte can be without a defined value.** `Marks` are the instructions for this. A whole program does not have them.
- **The value of another variable is asked for when the code reads it**, and not when a function mentions it. Otherwise, two variables could seem to need each other.
- **An address in a result is a path, and not a number.** `constants` finds it from the types. What the value needs besides itself is in `Evaluated.storage`.

The messages are those of the compiler in F#, and those of `compiler/runtime/runtime.c` for a whole program.

## Known conditions

`KeptCodeOf` gives the steps of a function without the ones that a known condition excludes, as in `if is_platform("windows")`. `choosing` computes the condition like any other value. The finished program has only these steps, so it needs no library that only the other side of the `if` uses. A condition is known only as a whole. With `false && flag`, where `flag` can change, both sides stay, and the program needs their libraries, although the `if` gets the value `false`. An evaluation during compilation has all steps of `CodeOf`, because a condition can need the function that it is in.

## What a whole program cannot do

It cannot call functions of C, except for the one behind `Random.from_system`. It has one thread, and it is never a program of tests. The memory of calls can be 512 MB, and one allocation 1 GB.

This package must not know how the steps come about, or how C writes anything.
