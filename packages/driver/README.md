# driver

Makes one compiler out of the packages that answer its queries, and programs out of C code. This package does not know the command line, which is in [`catc`](../catc), and it prints nothing about the mistakes in a program.

```
let code = open("game.cat", &options, program => {
    let findings = program.names()
    if program.mistakes(findings.mistakes).len() > 0 { return 1 }
    print(program.code())
    0
})
```

| Name | What it is |
| --- | --- |
| `Options` | everything that somebody can choose for a program |
| `open(path, options, body)` | calls `body` with an `Opened` program. `.None` if there is no such program |
| `Opened` | answers questions about the program: `names()`, `mistakes(...)`, `code()`, `libraries()`. `interpret(...)` runs it without C. `reading` can ask every query |
| `link(linking, names, source, output, a)` | starts Clang for a file in C, and gives the exit code |
| `linked_libraries`, `libraries_line`, `libraries_of` | the C libraries of a program, and the first line of `emit-c` that names them |
| `read_libraries` | the file of `--libraries`, which `purr` writes |

`names()` comes first. `mistakes(...)` takes the mistakes in the names, and gives all of them. The other functions are only for a program without mistakes.

The folders `std`, `math`, and `core` are next to the program that runs. `core` also contains the part of every program that is written in C.

`CATC_CLANG` names another Clang, as for the compiler in F#.
