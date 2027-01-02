# c_output

Writes a program in C, as one file with `program_in_c` or as several with `files_in_c`. Clang can compile several files at the same time, and only those that have changed. `add_queries(&engine)` connects the queries of this package, which has all of them in `units`. It decides nothing about CatLang: which function a call means, what a constant contains, and how large a type is are answers of other queries. It does not start Clang, which [`driver`](../driver) does.

| Module | What it writes |
| --- | --- |
| `units` | which functions, variables, and tables belong to which unit, and how the code of a unit is stored |
| `program` | a unit, the files with `runtime.c` and `system.c`, and the `main` of C, which also runs tests |
| `types` | types, and a check in C that each has the size from `SizeOfType` |
| `values` | constants, global variables, and tables of functions |
| `steps` | functions, and the steps that are not calculations |
| `computing`, `places`, `literals` | what a step computes, what it reads or writes, and numbers and texts |

## Units

A unit is the part of a program that becomes one file. Each module has one for its own code. The copies of its functions with type arguments are in up to four others, which a fingerprint of the arguments chooses. So a new copy does not change the unit of the module. A table belongs to the module of its type. The unit `Main` has the `main` of C and the runtime.

- **A unit declares only what it uses.** A new function in another module therefore does not change it. `UnitCode` keeps the declarations apart, with their names, so that `program_in_c` can write each of them once.
- **Everything in C is visible to the other units if there are several.** The macros `CAT_STATE`, `CAT_DECLARE`, and `CAT_DEFINE` in `runtime.c` decide this. In one file, everything is `static`.
- **A function with `@inline` is in every unit that calls it.**
- `Form` is a part of the key of a unit, because a debugger needs other lines than `run`. A store can then keep the code for both.
- The order of the units comes from their names, and is the same with any number of threads.

## Rules

- **The name of something in C comes from its path**, with a fingerprint at its end, and never from a counter over the program. A new function therefore changes no other part of the file.
- **A wrong program must stop, and not do what C leaves open.** Sums of integers wrap, shifts by too many bits give what CatLang says, and a check is a step of its own.
- **A debug build says where it stopped**, as `file:line: stopped: message`. `LinesOf` has the line of a declaration, so a change above it changes only these numbers.
- `system.c` is a part of the file only if the program uses `cat_system`.
- `runtime.c` and `system.c` are next to `core.cat`, and both compilers use the same ones.

With `-g`, every part of a function has a `#line` directive, as in the output of the compiler in F#. The names and the order are different, so the two outputs cannot be compared.

The tests write the steps of small programs by hand. Clang has to be there, because each program is compiled and run as a debug build, with lines for a debugger, and as a release build.
