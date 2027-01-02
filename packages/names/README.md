# names

Finds the files of a program and what every name in them means. This package does not know any types. What needs one belongs in the packages above it: which function with a name a call means, which field or method follows a `.`, and whether other modules can use these.

```
add_queries(&engine, load_text, load_folder)
...
let findings = find_names(&reading, a)!
for mistake in findings.mistakes { print(mistake.message) }
```

| Name | What it is |
| --- | --- |
| `add_queries(engine, read_text, read_folder)` | connects the queries of [`model`](../model) to the functions of this package. The two functions give the contents of files and folders, or why nobody can read them, so that tests need no disk |
| `find_names(reading, a)` | gives the `Findings` in the whole program: its files, its mistakes, and what each name means, with positions in the files |
| `place_mistakes(reading, known, mistakes, a)` | adds the mistakes of another package to the ones in `Findings`, with their positions in the files. Only those that no others hide are left |
| `prepare_files`, `prepare_library` | ask many questions at the same time, before others need the answers |
| `short_path`, `is_provided`, `path_inside` | how messages write the path of a file, and whether it belongs to the compiler |

## The steps

| Module | What it answers |
| --- | --- |
| `roots`, `files` | which folders the program and its libraries have, what each can import, and which file is for a platform |
| `parsing` | the tree and the outline of a file |
| `tables`, `conditions` | what a file declares, without what `@only` leaves out |
| `modules` | the file of a module, and all files of the program |
| `imports`, `scopes` | what an import leads to, and what a name means in a module |
| `sources`, `resolver` | one declaration cut out of its file, and what the names inside of it mean |
| `findings` | all of this for the whole program |
| `lines` | the file of a declaration and its lines, for the messages of a program that stops |

- **Everything before `sources` reads only outlines.** A change in a body therefore computes nothing again but this one declaration.
- **The imports are found for each file, and each name only when somebody asks for it.** An `export import` can lead back to the same module, and that is only a mistake if a name goes around in the circle. A list of everything that a module gives could not be made without such a circle.
- **A condition of `@only` sees a table without anything that has an `@only`**, in the query `PlainTable`. Otherwise, a table would need itself. The table still has the inside of a module with an `@only`, for the conditions there, but nothing outside of the module leads to it.

## Mistakes

The messages are those of the compiler in F#. It finds mistakes in several steps, and does not begin the next one if there are any. `Step` has these steps, and `find_names` gives only the mistakes of the first one. Inside of a statement, only the first mistake counts, because the others are often its consequences.

A file that nobody can read has a mistake in its syntax, and a folder has one in the program as a whole. Neither counts as empty.

If only a type can tell whether a name is right, there is no mistake here, and a part of the resolved tree says what is not known. A name in a pattern is an example, because it can be a variant.

## Tests

`tests/programs.cat` makes programs whose files are only in memory. `python tools/test_names.py` compares this package with the compiler in F#: every name in the test programs, in the packages, and in `std` has to mean the same for both. `--changed 1000` also puts wrong names into copies of the test programs. `DIFFERENCES` in the script lists each place where the two are not the same, and why.
