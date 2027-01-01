# c_output

Writes a program as one file in C. `add_queries(&engine)` connects the query `CodeInC` of [`model`](../model). This package decides nothing about CatLang: which function a call means, what a constant contains, and how large a type is are answers of other queries. It does not start Clang, which [`driver`](../driver) does.

| Module | What it writes |
| --- | --- |
| `program` | the parts of the file in their order, with `runtime.c` and `system.c`, and the `main` of C, which also runs tests |
| `types` | types, and a check in C that each has the size from `SizeOfType` |
| `values` | constants, global variables, and tables of functions |
| `steps` | functions, and the steps that are not calculations |
| `computing`, `places`, `literals` | what a step computes, what it reads or writes, and numbers and texts |

## Rules

- **The name of something in C comes from its path**, with a fingerprint at its end, and never from a counter over the program. A new function therefore changes no other part of the file.
- **A wrong program must stop, and not do what C leaves open.** Sums of integers wrap, shifts by too many bits give what CatLang says, and a check is a step of its own.
- **A debug build says where it stopped**, as `file:line: stopped: message`. `LinesOf` has the line of a declaration, so a change above it changes only these numbers.
- `system.c` is a part of the file only if the program uses `cat_system`.
- `runtime.c` and `system.c` are next to `core.cat`, and both compilers use the same ones.

With `-g`, every part of a function has a `#line` directive, as in the output of the compiler in F#. The names and the order are different, so the two outputs cannot be compared.

The tests write the steps of small programs by hand. Clang has to be there, because each program is compiled and run as a debug build, with lines for a debugger, and as a release build.
