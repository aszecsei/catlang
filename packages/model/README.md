# model

What the parts of the compiler tell each other: ids, the values of queries, and the queries themselves. The package has only data. How an answer is found belongs in the packages above it, which do not know each other.

| Name | What it is |
| --- | --- |
| `Shared` | gives names their texts. All queries of an engine share one |
| `ModuleId`, `GlobalId`, `DeclarationId` | the path of a module, of everything with one name in it, and of one declaration |
| `Session`, `Library`, `Roots` | what the command line decides, and what follows from it for the program and each library |
| `Mistake`, `Place`, `Step` | a message, where it belongs, and which other mistakes it hides |
| `FileContents`, `FolderContents` | what is on disk, or why nobody can read it |
| `FileTable`, `FileScope`, `Meaning`, `Member` | what a file declares, what its imports mean, and what a name means in a module or in another one |
| `DeclarationSource`, `Resolution`, `ResolvedTree` | a declaration alone, what its names mean, and its tree with ids instead of names |
| `Target` | what a name means. `Unknown` stands for a name that means nothing |

`queries.cat` has a declaration for each question, such as `TableOf`, with the types of its key and its value.

## Rules

- **An id is a path.** It never says where something is in a file, so it stays the same when something else changes, and in the next run.
- **A `Place` is no position in a file**, but the number of bytes after the start of a declaration, or an element of an outline. An edit in one declaration therefore does not touch the mistakes in the next one.
- **A `ResolvedTree` has no places at all.** They are in `Resolution.spans`, so a comment changes only them, and nothing that depends on the tree.
- A `Name` is only a number that depends on the run. `storing.cat` writes the texts instead, and the fingerprint of a value comes from these bytes.
- Every value can also say that something is wrong or not known, because a program with mistakes has to go through all steps.

`catc check game.cat --dump resolved` shows the resolved trees of a program.
