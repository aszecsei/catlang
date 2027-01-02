# driver

Makes one compiler out of the packages that answer its queries, and programs out of C code. This package does not know the command line, which is in [`catc`](../catc), and it prints nothing about the mistakes in a program.

```
let answer = open("game.cat", &options, .None, a, program => {
    let findings = program.names()
    if program.mistakes(findings.mistakes).len() > 0 { return 1 }
    print(program.code())
    0
})
exit(answer.code)
```

| Name | What it is |
| --- | --- |
| `Options` | everything that somebody can choose for a program, and where its cache is |
| `open(path, options, question, a, body)` | calls `body` with an `Opened` program, and gives an `Answer` with the exit code |
| `Question` | what a run is for. The next run with the same question gives the same answer at once if no file has changed |
| `Opened` | answers questions about the program: `names()`, `mistakes(...)`, `code()`, `files()`, `libraries()`. `make(...)` compiles the program from several C files, and `interpret(...)` runs it without C. `reading` can ask every query |
| `Opened.report` | what the next run has to know: the messages, the files that were made, and whether the answer depends on something else |
| `user_cache`, `cache_entries`, `delete_entry`, `clean_if_due` | the folder with the caches of the user, what is in it, and its cleaning |
| `link(linking, names, source, output, a)` | starts Clang for a file in C, and gives the exit code |
| `linked_libraries`, `libraries_line`, `libraries_of` | the C libraries of a program, and the first line of `emit-c` that names them |
| `units_line`, `units_of` | the second line, if the program is in several files. It names the other ones |
| `read_libraries` | the file of `--libraries`, which `purr` writes |

`names()` comes first. `mistakes(...)` takes the mistakes in the names, and gives all of them. The other functions are only for a program without mistakes.

The folders `std`, `math`, and `core` are next to the program that runs. `core` also contains the part of every program that is written in C.

`CATC_CLANG` names another Clang, as for the compiler in F#.

## The cache

Nothing in a cache is needed for a correct answer. What is missing or damaged is found again, and the answer is the same with every cache and without one. `python tools/test_cache.py` checks this.

| Folder in the cache of the user | What it has | Module |
| --- | --- | --- |
| `programs/<fingerprint>` | the results for one program, and the program that `run` has made. `--cache` names another folder | `caches` |
| `packages/<fingerprint>` | the results for `std`, `math`, and `core.cat`, which all programs share | `packages` |
| `objects` | what Clang has made from C files | `objects` |

- **The fingerprint of a folder contains the path, the size, and the date of the compiler.** Another build of the compiler never reads the results of this one.
- **`last-check`, `last-run`, `last-build`, and `last-emit-c` have the last answer**, with the size and the date of each file that it depends on. If nothing has changed, the run reads only this file, so its time does not depend on the size of the program. An answer is not kept if a file is younger than 2 seconds, or if the program has a C library of its own.
- **A program without results starts with those in `packages`.** They come from a program without files. The engine then treats the program like an edit of that one, so the shared results need no rules of their own. The values stay in the shared folder.
- **The name of an object is the fingerprint of everything that it depends on**: the C code, the options, the version of Clang, and the variables that tell Clang where headers are. If the linker fails, the objects of earlier runs are compiled again once, because one of them can be damaged.
- **Only a debug build with a cache is made from several C files.** Clang optimizes a release build better if it sees the whole program, and the script of a linker can name its parts.
- **Once a day, a run cleans the cache of the user after its output.** An entry goes if nothing has used it for 30 days. If the cache is larger than 5 GB, the entries with the oldest use go until it is a fifth smaller. Nothing from the last day goes. `CATC_CACHE_DAYS` and `CATC_CACHE_SIZE`, in MB, change these numbers, and `CATC_CACHE` names another folder.

A release build of the compiler does not free the results at its end. The system does this much faster.
