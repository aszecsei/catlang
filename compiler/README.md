# The CatLang Compiler

`catc` turns a CatLang program into C, and Clang turns that into an executable. It is written in F#, and needs the .NET 10 SDK and Clang. The [README](../README.md) of the repository describes how to install and use it. This one is for working on it.

`tools/dev.py` is the one command for that. It always builds the compiler first, so it never uses an old one:

```text
python tools/dev.py test                     runs every suite at the same time, in about a minute
python tools/dev.py test --docs              runs only the suites that read `docs/`
python tools/dev.py test loops               runs the test programs with "loops" in their path
python tools/dev.py test --all               also runs the long versions of the suites, which take over 20 minutes
python tools/dev.py run examples/snake/src   runs a program
python tools/dev.py catc emit-c game         does the same for every other command of `catc`
python tools/dev.py purr test                runs `purr` for the package around the current folder
python tools/dev.py code my-game             opens VS Code with the extension from this repository
python tools/dev.py measure                  measures how fast the compiler is
python tools/dev.py --compiler cat test      the same for the compiler in CatLang, which the option also chooses for the other commands
python tools/dev.py --compiler cat-debug test    the same with a debug build of that compiler, which also finds mistakes in how it uses memory
```

The installed `catc` is a separate copy, so a change that is not finished does not break your games. `python tools/install.py` replaces it.

A program can also be a folder, which stands for all the modules in it. A file stands for that file and the modules that it imports. `--lib physics=path/to/physics` provides a library, and `-L path` names a folder that contains C libraries. What follows `--` are arguments for the program that `run` starts.

`run` makes programs for the computer that it runs on. `build` and `link` can also make programs for other platforms, with Clang and its linker `lld`:

```text
catc build game --platform handheld --base-platform linux --target aarch64-linux-musl --sysroot path/to/sysroot
```

`purr` gives these options to `catc` for a [platform that a package describes](../docs/packages.md#platforms). For a platform that Clang does not know, `emit-c` writes the C code, and the C compiler of that platform does the rest:

```text
catc emit-c game --platform switch -o game.c
```

`catc link game.c -o game` makes a program from this C code. Compiled files after `game.c` become a part of it. `purr` builds every program in these two steps, because the first line of the C code says which C libraries it has to provide.

`--no-console` makes a program for Windows that opens no console window. It is an option of `build` and `link`. `emit-c` does not need it, because the C code is the same. `link` defines the macro `CAT_NO_CONSOLE`, with which `runtime.c` handles output that leads nowhere: it goes to the debugger with `OutputDebugStringW`, and the last message of the program also appears in a window. The program still starts with `main`.

`check --platform linux` finds mistakes in code that is only for another platform.

The first line of the C code names the libraries to link. `--platform` takes any name, which `is_platform` in `std.build` compares with. With `--target`, `usize`, `isize`, and the C types in `std.c` have the sizes of that processor. Without it, addresses have 64 bits, and `c.long` has the size of Windows for `windows`, and that of Linux for every other name. Files, folders, other programs, time, arguments, threads, and the terminal use `runtime/system.c`, which supports only Windows, Linux, and macOS.

A debug build, which is the default, detects memory that is used after it was freed, and memory that is never freed. Its messages name the lines that allocated and freed the memory. `--release` leaves these checks out.

### Debuggers

`build` without `--release` makes a program for a debugger such as LLDB, with breakpoints, steps, and stack traces in the lines of the `.cat` files:

```text
catc build game.cat
lldb game.exe
(lldb) breakpoint set --file game.cat --line 9
(lldb) run
```

The names and values are those of the C code. A variable `x` is called something like `v12_x`, and a function `add` in `game.cat` something like `f34_gameadd`.

The option `-g` controls this. `build --release -g` makes an optimized program with lines, for a profiler. `run` does not take the option, because it deletes the program afterwards. If the program is built in two steps, both need it: `emit-c -g` writes `#line` directives, and `link -g` keeps the lines in the program. `purr` does this for debug builds.

The directives contain the full paths of the files, because a debugger has to find them. The output of `emit-c` without `-g` contains no directives, and does not depend on the folder of the program.

The files of `std` and `core.cat` have lines too. The functions of the runtime, the C function `main`, and the automatic implementations have none, so a debugger steps over them.

With the directives, Clang reports a mistake in the generated C with a line of the `.cat` file. To see the line of the C code, use `emit-c` and `link` without `-g`.

`catc --help` lists its other commands and options, and `catc --version` shows its version with the commit that it was built from. Projects and packages are not its job: the separate program [`purr`](../docs/packages.md) handles them. It is in the folder `purr`, and calls `catc`, so `catc` gets everything on its command line. The environment variable `CATC_CLANG` selects a different Clang.

### Platforms without an operating system

With `--no-system`, the C code of a program needs only the headers `stdbool.h`, `stddef.h`, and `stdint.h`. The platform provides these functions:

```c
/* Shows text to the programmer, for example in an emulator. */
void cat_platform_write(const uint8_t *text, size_t size, bool is_error);
/* Called after a failed check, whose message was written before. */
_Noreturn void cat_platform_stop(void);
/* Gives memory at a multiple of `align`, or NULL if there is not enough. */
void *cat_platform_allocate(size_t size, size_t align);
/* `size` is the one that the memory was allocated with. */
void cat_platform_free(void *memory, size_t size);
```

It also provides the code that starts the program and calls `int main(void)`, and the functions that Clang calls: `memcpy`, `memmove`, `memset`, `memcmp`, and the ones for what the processor cannot do. An ARM7 cannot divide, for example, so Clang calls `__aeabi_uidivmod`. For `leading_zeros`, it calls `__clzsi2`. The library compiler-rt of LLVM contains the ones that calculate. The linker leaves out what a program does not use, and names what is missing.

A call that needs an operating system, such as `read_file`, is an error. If an `if` around the call could leave it out, the message suggests a [`const` expression](../docs/spec.md#const-expressions):

```text
error: `read_file` needs an operating system, and the platform `gba` has none. Write `if const !is_platform("gba")` to leave out this call
```

[`examples/gba`](../examples/gba/platform) contains all of this for the Game Boy Advance, except for calculations with `f32` and `f64`.

### Tests in a program

`--tests` makes a program that runs the functions with `@test` instead of `main`:

```text
catc run waves.cat --tests                                  lists the tests, one in each line
catc run waves.cat --tests -- waves.later_waves_are_larger  runs one test
```

Each start runs one test, so that a test cannot affect the others. The exit code is 0 if the test passed, 2 if a failed check stopped it, and 1 if it returned a failure or leaked memory. `--tests-of physics` adds the tests in all modules of the library `physics`, also of those that nothing imports.

### Libraries with separate names

A library from `--lib` can be imported everywhere, under one name. `--libraries file.json` provides all libraries and says which ones each of them can import:

```json
{
    "program": { "physics": "physics", "bob_noise": "noise_2" },
    "libraries": {
        "physics": { "folder": "path/to/physics", "imports": { "noise": "noise" } },
        "noise": { "folder": "path/to/ann/noise" },
        "noise_2": { "folder": "path/to/bob/noise" }
    }
}
```

`program` and `imports` contain the name in an `import`, and the name of the library in this file. The second one is also the name in messages. It cannot be `std` or `math`, but a name in an `import` can be `math`. Folders are relative to the file. `std` and `math` can always be imported.

Messages of a running program show a file with its path in the folder of the program, or with the name of its library in front. `"shown_folder": "vendor/physics/src"` in a library replaces the name, and next to `program` it goes in front of the program's own files. `purr` uses this to show paths from the folder of the package.

## Stages

The compiler grows in stages. Each one ends with programs that run. The parser accepts the whole language already, and the type checker reports a feature of a later stage as "not supported yet".

| Stage | Features | Done when |
| --- | --- | --- |
| 1. Basics (done) | functions, numbers, `bool`, `string` literals, `let` and `var`, blocks, `if`, `while`, `for` over ranges, conversions, runtime checks, `print` | small programs that compute and print run |
| 2. Data (done) | structs, tuples, enums, `match`, `if let`, `char`, automatic `Equal`, overloading, default values of parameters, global variables, evaluation during compilation | a program can model a game's state |
| 3. Memory (done) | pointers, `const`, methods, embedding, arrays, slices, `bytes()`, `defer`, `uninit` | a program can change data in place |
| 4. Generics (done) | type parameters, type aliases, `Option`, `Result`, `?` `!` `??`, `errdefer`, `as`, casts of pointers, `offset`, `slice_from`, `size_of`, `params`, type joins | errors work as specified |
| 5. Interfaces (done) | named interfaces, what a type parameter requires, a `main` that fails with any `Display` type, operators, the other automatic implementations, functions inside functions, closures, iterators, `chars()`, `dyn`, formatted literals, specialization | `for` works over any type |
| 6. Whole programs (done) | modules, `private`, libraries, `extern "C"`, annotations, allocators | a program can open a raylib window |
| 7. Standard library (done) | `std`, written in CatLang, with threads and `Atomic` | the programs in `examples/` run |

## Source files

They are listed in the order in which they are compiled, so each one uses only the ones above it.

| File | Purpose |
| --- | --- |
| `Platforms.fs` | the platforms: their names, the sizes that depend on them, and the options that Clang needs for them. `purr` uses this too |
| `Syntax.fs` | the syntax tree |
| `Symbols.fs` | what each name in a program refers to, for editors. `Modules.fs` and `Checker.fs` fill it in |
| `Lexer.fs` | text to tokens, including the rules for line ends |
| `Combinators.fs` | parser combinators that work on tokens, and recovery after a mistake |
| `Parser.fs` | tokens to the syntax tree, with the rules of [grammar.md](../docs/grammar.md) |
| `Modules.fs` | finds the files of a program, and replaces every name with the full name of what it refers to |
| `Typed.fs` | the checked program |
| `Instances.fs` | copies generic functions for the type arguments that a program uses, and finds the implementation that each call of an interface needs. For a `@shared` function, it lists what depends on the type arguments. At the end, it checks that no unknown types are left, which would be a mistake in the compiler |
| `Derive.fs` | writes the automatic implementations, and those of the built-in types |
| `Coverage.fs` | whether the arms of a `match` cover every value, which the checker uses |
| `Evaluate.fs` | runs parts of the checked program to compute global variables, and the lengths of arrays for the checker |
| `ThreadCopies.fs` | whether every thread can start with a copy of the value that was computed for a `global thread var` |
| `Solver.fs` | finds the types that type parameters stand for |
| `Checker.fs` | the syntax tree to the checked program |
| `EmitC.fs` | the checked program to C. A `@shared` function becomes one C function, which finds sizes, offsets, and functions in a table for each combination of type arguments |
| `Analysis.fs` | checks a program without building it, for the command line and for editors |
| `Packages.fs` | reads the libraries that `purr` describes, and asks `purr` about the package of a file, for editors |
| `Cursor.fs` | finds out where the cursor is in a text that somebody is still writing |
| `References.fs` | finds the uses of a name in several programs, and changes them |
| `Server.fs` | the language server |
| `Program.fs` | the command line |
| `runtime/core.cat` | the part of the language that is written in CatLang: `Option`, `Result`, the interfaces, the iterators of slices, conversion to text, and `Allocator` |
| `runtime/runtime.c` | C code that is part of every program, including the heap |
| `runtime/system.c` | files, folders, other programs, time, arguments, threads, and the terminal, for programs that use these parts of the standard library |
| `../std/` | the standard library, which the build copies next to the compiler. `index.cat` exports what the other files declare |
| `../math/` | the math library, which the build copies in the same way |

## Type inference

`Solver.fs` is the only place that finds type arguments. The checker says what must be true, and does not look for types itself:

| Condition | Meaning | Used for |
| --- | --- | --- |
| `Same` | two types are equal | an `implement` block and the type that it could belong to |
| `Converts` | a value converts to a type | the arguments of a call, and the result of a closure |
| `Expected` | the context needs a type | the type that a call has to give, and the parameters of a function value |
| `Chosen` | a type parameter stands for this function | an argument that is a function or a closure |
| `NeverRemains` | nothing else will follow | type parameters that only had a `Never` |

What the type parameters require, as in `I: Iterator<Item = T>`, always counts, so nobody has to add it. `Solve` repeats all of this until nothing new follows. `Unmet` lists the requirements that the types do not meet.

These rules keep the result independent of the order of the steps:

- **Groups:** conditions that are added together have no order. A later group cannot change what an earlier one has decided, except with `Chosen`. A call uses this: first come the arguments with a type of their own, then the context, then literals, and closures last.
- **Member types:** an `i32` can decide `T` before the solver knows that `S.Of<T>` is `[2]T`. When the owner of a member type becomes known, the solver starts again with all conditions, because an earlier one could now decide something else.
- **Common types:** several values for one type parameter decide their common type, but only if nothing else in the group decides it.
- **New type parameters:** a function that calls itself has the same type parameters inside and outside of the call. `Opened` therefore gives every call new ones to find, and `StandIn` does this for a block. In a condition, the first type contains the ones to find, and the second one belongs to the code around it.

To try something, `Save` and `Restore` go back to an earlier state. Each of several functions with the same name has a solver of its own.

The checker still decides when to check an argument, because the type of a literal or a closure depends on what is known by then. It also writes the messages, with `Missing` and `Unmet`.

## Editors

`catc lsp` is a language server. It answers an editor through standard input and output, with the Language Server Protocol. It shows mistakes and warnings while somebody types, the declaration and the `///` comment of a name, the place of its declaration, the outline of a file, and colors for what a name means. It also completes names, shows the parameters of a call, and finds and renames the uses of a name.

`editors/vscode` is an extension for VS Code that uses it. `tools/install.py` installs it, and `tools/dev.py code` opens VS Code with the one in this repository instead. It needs Node.js once, for the library that connects them.

The extension from the repository runs a copy of the compiler that was built there together with `purr`, in `purr/bin`, and the installed one runs a copy of the installed compiler. Windows locks the files of a running program, so without the copy an open editor would prevent a new build. The command "CatLang: Restart the Language Server" then uses the new one. The setting `catlang.compiler` selects another compiler, and `catlang.arguments` gives options such as `--lib` and `--platform` to `catc lsp`.

An editor opens files, and the server finds the program that a file belongs to:

- A folder with one function `main` directly in it is a program of all the modules in it.
- If a folder has several, each file with a `main` is a program of its own.
- Without a `main`, the modules in a folder are a library with the name of the folder.

In a package, the manifest decides instead. The server runs `purr describe` from the folder of the compiler, and asks again when `catlang.toml` or `catlang.lock` changes. After a problem, such as a missing download, it also asks again when at least 5 seconds have passed. A file of a dependency belongs to the open program that uses it.

A file with a mistake in the syntax or in an import still has symbols, but no other mistakes, because most of them would only be consequences.

### Completion

The list contains the names that work at the cursor, so it depends on the place:

| The cursor is after | The list contains |
| --- | --- |
| `player.` | fields, and methods that can be called on this value. A `let` value has no methods that would change it |
| `Player.` or `Direction.` | functions of the type without `self`, and variants. If a function is expected, also methods |
| `.` without a value | variants of the expected type |
| `terminal.` | what the module exports |
| `import`, `import std.` or `import std.{` | modules, or the names in one |
| `Player { ` | fields that have no value yet |
| `:` or `->` | types |
| `@` | annotations |
| anything else | local variables, declarations, imported names, keywords, and names that need an import |

Names whose type fits come first, then local variables, then other names, and names that need an import come last. These show their module, and choosing one adds the import. Methods only appear if their module is imported, because an import for a method would be a surprise. After an unknown value the list is empty, because a guess could be wrong.

A function gets its parentheses, and the editor shows its parameters. If it has none, the cursor goes behind the parentheses. There are no parentheses if one already follows, or where a function itself is expected. Overloaded functions are one entry with their number, and the hint shows all of them.

To find the names, the server puts the name `cat_cursor` at the cursor in a copy of the text, adds what is missing around it, and checks the program. `Modules.fs` and `Checker.fs` note what would fit when they meet this name. In this way the list follows the same rules as the compiler. The text and its mistakes in the editor do not change.

Another editor can choose the command that shows the parameters after a name was inserted. It gives the name of this command in `initializationOptions.hintCommand`.

### References

A list of references shows every place that uses a name. For a function, this is every place that can run it:

| The cursor is on | The list contains |
| --- | --- |
| a function of one implementation, or a call that always runs it, such as `cat.noise()` | the function in the interface, this implementation, its calls, and calls such as `x.noise()` with `T: Noisy` that can reach it |
| a function in an interface, or a call such as `x.noise()` with `T: Noisy` | all implementations and all calls |
| one of several functions with the same name | only the calls that run this one |
| an import that means several functions | the uses of all of them |

- What a call can reach follows from the types. `x.noise()` counts for `Cat` even if nobody calls it with a `Cat`, because somebody could do so tomorrow.
- If a type uses the function that the interface provides, its calls belong to the interface.
- Some uses have no written name. The list shows the operator for `add`, `for` for `next`, `[` for `index`, and the value in `f"{cat}"` for `display`.
- The short form `Cat { name }` counts for the field and for the variable.

### New names

A new name changes one thing: one of several functions with the same name, or a field without the variables that are called the same. `Cat { name }` becomes `Cat { title: name }` where this is needed, and in a short form the cursor means the variable. An import gets the new name, and keeps the old one if the file still uses it. Two groups change as a whole, because a program would be wrong otherwise:

- a function or a type of an interface, with all implementations
- declarations that replace each other on different platforms

Comments and strings stay as they are.

The server first makes the change in a copy, and checks the programs again. If any name would mean something else, or there would be a new mistake, it changes nothing and gives the reason. This needs no list of special cases for hidden names, imports, and overloaded functions, because the compiler decides. The server also refuses in these cases:

| Case | Reason |
| --- | --- |
| it is unknown what the old name means somewhere, for example after a mistake | this place could need the new name too |
| the declaration is a part of the language, or outside the open folder | other programs could use it. This includes your own `equal`, whose name comes from `Equal` |
| a module | its name is the one of a file or a folder |
| `main`, and functions in `extern "C"` | something outside the program knows them by their name |
| a file in `std/` or `math/` of this repository | programs use the copies next to the compiler, so their uses would keep the old name |

### Which programs a search reads

A search for references or for a new name reads every program in the open folder, also those without an open file. A list without them would look complete, and somebody could delete a function because of it. It skips programs in which the name does not occur. Local variables only need their own program. In a large folder this can take a minute for a name such as `print`, so the editor shows the progress, and the search can be cancelled.

- Files that Git ignores do not count, because they are products. Without Git, folders that start with `.` and `node_modules` do not count.
- If the name occurs in code that `@only` or a file name such as `save.linux.cat` leaves out, the server also checks the programs for the other platforms.
- If the meaning is still unknown somewhere, the list does not contain this place, and a message says so.

### Colors

The first colors come from patterns in `syntaxes/catlang.tmLanguage.json`, which know nothing about what a name refers to. The server then adds its own.

## Tests

`python tools/dev.py test` runs all of these suites, in their quick versions. Each one can also run on its own, but only `run_tests.py` builds the compiler first:

```text
python tools/run_tests.py            all test programs
python tools/run_tests.py loops      the test programs with "loops" in their path
python tools/check_grammar.py        the grammar, against the documents and the examples
python tools/check_docs.py           the code blocks in the documents, and what the complete programs print; --syntax only parses them
python tools/test_terminal.py        the tests of std.terminal
python tools/test_lsp.py             the language server; --quick leaves out the part that takes minutes, and --all tries every name
python tools/test_references.py      references and new names; --quick and --all are similar
python tools/check_highlighting.py   the colors of the VS Code extension; needs VS Code
python tools/test_purr.py            `purr`, with packages in a temporary folder
python tools/test_packages.py        the tests of the packages in `packages/`, in debug and release builds, and their imports
python tools/test_tools.py           the command line, and install.py in a temporary folder; --all also installs the extension
python tools/test_bootstrap.py       whether the compiler in CatLang compiles itself to the same C code again; also only with `--compiler cat`
python tools/test_syntax.py          the parser in CatLang, against the one in F#; runs only with `--compiler cat`
python tools/test_names.py           what names mean for the compiler in CatLang, against the one in F#; also only with `--compiler cat`
python tools/test_messages.py        every whole message of the compiler in CatLang, against the one in F#; also only with `--compiler cat`
python tools/test_examples.py        the programs in `examples/`, with the compiler in CatLang; some are played in a terminal
```

GitHub runs the quick versions for every pull request, on Windows, Linux, and macOS, with a job for each of the two compilers, and on Linux one for the debug build of the one in CatLang. It leaves out the colors, which need VS Code, and on macOS also `std.terminal`. The [nightly release](#every-night) runs the rest. If a pull request changes only `docs/`, `website/`, and `compiler/README.md`, GitHub runs only `test --docs`, on Linux.

A test is a CatLang program in `tests/`, in the folder of the stage that it belongs to. Its comments say what must happen:

| Comment | Meaning |
| --- | --- |
| `//> 42` | the program prints this line |
| `//< 42` | the program receives this line as input. It can contain escapes such as `\xC3`, and has no line end if it ends with `\` |
| `// error: is fixed` | the compiler reports a mistake on this line, with this text in the message |
| `// warning: could also be` | the compiler reports a warning on this line, with this text in the message |
| `// stops: division by zero` | the program stops on this line, with this text in the message |
| `// debug stops: already freed` | the same, but only a debug build detects the mistake, so the release build does not run |
| `// leaks: 1 allocation` | a debug build reports memory from this line that is never freed |
| `// fails: not found` | `main` returns this failure |
| `// options: --check-overflow` | extra options for the compiler, on the first line of the file |

A folder with a file `main.cat` is one program. `{dir}` in its options stands for the folder. `{temp}` in the options of any program stands for a new folder that is deleted afterwards. If it contains C files, the program can use them with `@link("native")`.

A program with mistakes or warnings must have exactly the ones in its comments. Every other program runs in a debug build and in a release build. The tests also parse `examples/`, and `check_docs.py` parses the code blocks in `docs/`.

`std.terminal` needs a terminal, which these tests do not have. `test_terminal.py` therefore starts `tools/terminal/program.cat` in a pseudo-terminal, sends keys to it, and checks what it received and whether it restored the terminal. It runs on Windows and Linux.

### Packages

`packages/` has parts of a new compiler, which is written in CatLang. The compiler in F# still makes every release, and `purr` and the editors use it. Each part is a package for `purr`, with tests and a README of its own. A package imports only from the root of another one, as in `import base.{Interner}`. The language does not hide the other modules, so `test_packages.py` reports imports of them.

[`packages/catc`](../packages/catc) is the new compiler. It knows the whole language, and passes the same test programs. A rule or a message changes in both compilers at once. The [nightly release](#every-night) has it as `catc-next`, for those who want to try it. A program goes through these packages:

| Package | What it does |
| --- | --- |
| [`syntax`](../packages/syntax) | reads the text |
| [`names`](../packages/names) | finds what names mean |
| [`check`](../packages/check) | finds the type of every expression, and the mistakes |
| [`lower`](../packages/lower) | writes the code as simple steps |
| [`evaluate`](../packages/evaluate) | runs the steps, for values that have to be known during compilation and for `catc interpret` |
| [`instances`](../packages/instances) | finds each function with its type arguments, and the sizes of types |
| [`c_output`](../packages/c_output) | writes C |
| [`driver`](../packages/driver) | connects all of them, and starts Clang |

[`model`](../packages/model) has the data that they give each other, and [`query`](../packages/query) the engine that computes each answer once.

#### The compiler compiles itself

`--compiler cat` builds this compiler in two steps, with `tools/bootstrap.py`:

| Stage | Built by | Purpose |
| --- | --- | --- |
| 1 | the compiler in F# | it only builds stage 2 |
| 2 | stage 1, from the same source | the suites test this one, and it becomes `catc-next` |
| 3 | stage 2, from the same source | only its C code is made, and compared with the one of stage 2 |

`test_bootstrap.py` makes stage 3. The C code has to be the same, byte for byte, in release and debug builds, and the same that stage 2 was built from. The script also writes checksums of the C code for Windows, Linux, and macOS to `build/self-hosting.txt`. In CI, the three runners must get the same ones.

`--compiler cat-debug` uses a debug build of stage 2 with `--check-overflow`. It stops at an overflow or a wrong use of memory in the compiler, and reports the memory that the compiler never freed, also after a mistake in a program. After a leak, its exit code is 99, so the test fails, whatever it expects. The suites take about twice as long with it, so CI runs them only on Linux.

A run of the compiler on its own source needs over 2 GB of memory, and a debug build needs over 4 GB. The scripts therefore never start two of them at once, and `test` runs this suite after the others.

#### Suites for both compilers

Each suite that starts `catc` can also test this one. `CATLANG_SUITES` in `tools/dev.py` has the ones that it must pass, and `python tools/dev.py --compiler cat test` runs them.

With `--interpret`, `run_tests.py` runs the test programs without compiling them. Only the new compiler can do this, so it is the suite "interpreter" of `--compiler cat`. It cannot run the programs that call functions of C or start threads, and the programs of tests. `NOT_INTERPRETED` in the script must list exactly these.

`test_syntax.py` lets both compilers read every `.cat` file and every document, and thousands of files with random changes. They have to report the same mistakes, and a tree has to contain the whole text of its file. `--minutes 60` looks for new failures for an hour, and `--debug` uses a debug build, which finds more mistakes. The nightly run does both.

`test_names.py` lets both compilers check the test programs, the packages, and all of `std` and `math`. Each name has to mean the same declaration for both. `catc check --dump names` prints these meanings, and `--dump all-names` also those inside of `std` and `math`. The comparison is the reason why the compiler in F# has this option. If a program has mistakes, those about names have to be the same. With `--changed 1000`, the script compares copies of the test programs with wrong names. A few of them can still differ, because this command of the compiler in CatLang does not look at types.

If the two compilers disagree about the syntax, [the grammar](../docs/grammar.md) decides. If it says nothing, the answer of the compiler in F# becomes a part of it, with a test. A changed message has to change in both.

#### The cache

Only the compiler in CatLang keeps its results for the next run. [`packages/driver`](../packages/driver#the-cache) describes the folders, and [`packages/query`](../packages/query) how it knows which results are still right.

`test_cache.py` checks that a cache changes nothing but the time. It compares runs with a cache and runs without one, for all test programs, for edits, for random changes, for damaged files, and for many runs at once. It also checks how many results each edit computes again, because these numbers do not depend on the computer. `--minutes 60` tries new random changes for an hour, and the nightly run does this too. With a debug build of the compiler, `dev.py` runs an eighth of the longest tests, and the nightly run does all of them. A failure shows its seed. Run `catc check --verify-cache` to see which query gave a wrong result.

The suites give the compiler a temporary cache, and not the one of the user. `CATC_CACHE` names another folder.

### Speed

`python tools/dev.py measure` measures the compiler with a program of 30,000 lines, which `tools/make_program.py` writes. These are the times of the compiler in F#, on a computer with Windows and 32 processors:

| Case | Time |
| --- | --- |
| check a program of 144 lines | 0.74 s |
| check the large program, also if nothing has changed | 2.6 s |
| write its C code | 3.1 s |
| Clang, for a debug build and for a release build | 3.4 s and 16.5 s |
| linker | 0.2 s |
| completion in a file of 2,000 lines, alone and in the large program | 0.36 s and 1.4 s |

The compiler in F# keeps nothing between two runs, so a small change takes as long as a new program.

The compiler in CatLang has a cache. `python tools/dev.py --compiler cat measure` measures it with the same program:

| Case | Time |
| --- | --- |
| check without a cache | 0.26 s |
| write the C code without a cache, and with only one thread | 0.33 s and 0.83 s |
| check, or write the C code into a file, if nothing has changed | 0.02 s |
| check after a change in one function, and until the first message about a mistake in it | 0.11 s and 0.05 s |
| write the C code after a change in one function | 0.15 s |
| check after a change of one signature | 0.12 s |

On one processor, and without a cache, it checks its own source in 1.7 s, and writes the C code for it in 2.2 s. The compiler in F# needs 4.9 s and 6.2 s.

A release build is one C file, because Clang then sees the whole program. These are the times for the source of this compiler, with all processors for several files. The last column is how long the result needs to write its own C code with one thread:

| Release build | Clang and linker | Result |
| --- | --- | --- |
| one file | 32 s | 2.13 s |
| several files | 3 s | 3.94 s |
| several files, `-flto=thin` | 7 s | 2.24 s |
| several files, `-flto` | 20 s | 2.31 s |

`-flto=thin` would save most of the time for almost the same result. On Windows, it needs the linker of LLVM, `lld`, which a computer with Clang does not always have. So the compiler does not use it. With `emit-c --release --units <folder>`, a build system can.

The script also checks four small programs whose aliases lead to very large types, and shows the time and the memory. No suite has a limit for them, so run it before and after a change to how the compiler in CatLang handles types or aliases. There, each of them takes less than half a second. A value in the cache has each large type only once, because the same types would otherwise fill hundreds of MB.

## Releases

`tools/package.py` makes the files that people download, and tries them. The archives contain .NET, so `catc` and `purr` run without it:

```text
python tools/package.py                  the archive for this computer, in dist/
python tools/package.py --extension      catlang.vsix, the extension for VS Code
```

GitHub makes them for every pull request that changes more than documents too, so a change that breaks them is noticed early. They are in the artifact `release` of the run.

### A version

1. Set the version in `Directory.Build.props`, and merge that into `main`.
2. Push a tag with this version from `main`: `git tag v0.2.0` and `git push origin v0.2.0`.
3. GitHub runs the tests and makes a draft of the release. Improve its notes, and publish it.
4. Set the next version in `Directory.Build.props`. The nightly releases use it, and come before that version.

The workflow stops if the tag and `Directory.Build.props` have different versions, or if `main` does not contain the commit. A version with a `-`, such as `0.2.0-beta.1`, becomes a prerelease.

The extension has its own version, in `editors/vscode/package.json`. Raise it when the extension changes.

### Every night

If `main` has changed, GitHub runs all tests, also the long ones and the colors, and replaces the release `nightly`. Its version is the next one with the date, such as `0.2.0-nightly.20270105`. If a test fails, the last nightly release stays. The workflow `Nightly` can also be started by hand.

Only this release also has `catc-next`, the compiler in CatLang, with the folder `core` next to it. `tools/package.py --next` adds them to an archive.

`SHA256SUMS.txt` contains the checksums of a release. `gh attestation verify <file> --repo aszecsei/catlang` checks that GitHub made a file from this repository.
