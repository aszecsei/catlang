# query

Computes results from inputs, remembers them, and after a change computes only what the change can affect. The compiler is built on this package, which itself knows nothing about CatLang.

A query is a question with a key, such as "how long is line 3?". It is declared as a type, and its answer comes from a function that can ask other queries:

```
import jobs.{JobSystem}
import query.{Context, Engine, Query, QueryInfo}
import std.{print}

struct Shared {}

struct Line {}
implement Query<Shared> for Line {
    type Key = u32
    type Value = string
    fn info() -> QueryInfo { QueryInfo { number: 0, name: "line" } }
    fn show_key(key: *const u32, shared: *Shared, out: dyn Writer) { key.display(out) }
}

struct Length {}
implement Query<Shared> for Length {
    type Key = u32
    type Value = u32
    fn info() -> QueryInfo { QueryInfo { number: 1, name: "length" } }
    fn show_key(key: *const u32, shared: *Shared, out: dyn Writer) { key.display(out) }
}
fn find_length(context: *Context<Shared>, line: u32) -> ?u32 {
    context.ask<Line>(line)?.bytes().len() as! u32
}

fn main() {
    let jobs = JobSystem.init()
    defer jobs.free()
    var shared = Shared {}
    var engine = Engine<Shared>.init(&shared, &jobs)
    defer engine.free()
    engine.add_input<Line>()
    engine.add_query<Length>(find_length)

    for text in ["meow", "purr", "hiss!"] {
        let edit = engine.edit()
        edit.set<Line>(3, text)
        edit.free()

        let reading = engine.read()
        defer reading.free()
        print(*reading.ask<Length>(3)!)
    }
    print(engine.counts<Length>().ran)
}
```

```text
4
4
5
3
```

| Name | What it is |
| --- | --- |
| `Query<S>` | the declaration of a query: its key, its value, its number, and its name. `S` is what all queries share, such as an `Interner` |
| `Stored<S>` | how a key or a value is written as bytes and read again. Numbers, texts, slices, options, and pairs have it |
| `Engine<S>` | the results, and the functions that find them |
| `engine.add_input<Q>()`, `engine.add_query<Q>(find)` | connect a declaration to its answers. The function can be in a package that the declaration does not know |
| `engine.add_input_from<Q>(load)` | an input whose values are loaded when a query asks for them, such as a file |
| `engine.edit()` | gives an `Edit`, whose `set` changes inputs. It stops everybody who reads, and waits for them |
| `engine.read()` | gives a `Reading`, whose `ask` gives a pointer to a value. `ask_all` finds many at the same time, `prepare_all` does not read their values, and `prepare_new` asks only for those about which nothing is known |
| `Context<S>` | what a query can use while it runs: `ask`, `shared`, and the `allocator` for its result |
| `Circle` | the queries that need each other, for `Query.in_circle` |
| `engine.open_store(folder, identity, base)`, `engine.save()` | use the results of an earlier run, and write them for the next one. An empty folder starts with the results in `base` |
| `engine.counts<Q>()` | how often a query ran, how often a result was still right, and how often a value came from the disk |
| `EngineOptions` | `verifies` runs every query again whose result seems right, and `mistakes()` has the differences. `measures` adds the times to `counts`. `explains` is a part of a key, and `reasons()` then says why each query with such a key ran again |

## Rules for a query

- **It can use only its key, `context.ask`, and what never changes.** The engine does not see anything else, and would keep an old result. `verifies` finds such a mistake.
- **`context.ask` can give `.None`.** The query then has to return `.None` too, which `?` does. This happens if somebody wants to edit, and if the queries need each other.
- **A value refers only to memory from `context.allocator`**, or to memory that stays valid as long as the engine. Another result can be replaced while this one stays.
- **What a key refers to stays valid as long as the engine.** The engine copies the key itself, but not a text or a slice in it, and keeps it until the engine is freed. A key can therefore not refer to `context.allocator` or to another result. A `Name` or a number is always safe.
- What matters in a value has to be in its bytes, because two values with the same bytes are equal. Nothing that can differ between two runs can be there, such as the number of a `Name`.
- A query must not use the job system. Its thread would run other jobs, and one of them could need the query itself.

A pointer from `Reading.ask` is valid until the reading ends.

## How a result is found

A change to an input starts a new revision. For each result, the engine knows its value, the fingerprint of its value, which queries it asked, the revision in which it was right for the last time, and the one in which its fingerprint changed for the last time.

Nothing happens before somebody asks. The engine then checks the queries that the result depends on, in the order in which they were asked. If none of them has a new fingerprint, the result is still right. Otherwise its query runs again. If its new fingerprint is the old one, nothing that depends on it has to run.

An input can be fixed, such as the source code of a library. Results that depend only on fixed inputs are not checked after a change of others.

An input of `add_input_from` is loaded when a query asks for it for the first time in a run, and also when a result from the disk depends on it. If its fingerprint is not the one of the earlier run, it counts as changed. After that, only an edit changes it.

If queries need each other, each member of the circle gets its answer from `Query.in_circle`. The other results never depend on where the circle was entered, or by which thread. Without this function, a circle stops the program, with a message that names its queries.

A result that is only on disk has no value in memory. Its fingerprint is enough to check everything that depends on it. If a query needs the value, it comes from the disk if `is_kept` is true, and from the query otherwise.

## Threads

A thread that looks for a result takes no lock, and neither does one that looks for a name or a type. `Table` of [`base`](../base) makes this possible. Only something new needs a lock. Give the engine an allocator without one lock for all threads as well, such as `PieceAllocator` of [`jobs`](../jobs). With locks, 32 threads were slower than one.

Only one thread works on a result, and others that need it sleep until it is finished. Before a thread sleeps, it looks whether the other one waits for it, directly or through more threads. If so, their queries need each other. It then computes the result itself, and finds the circle.

A thread that waits could also run other jobs. This was the first design, and it was much slower. The other jobs are above the queries that wait on the stack, and often need one of their results, which then has to be computed a second time.

### The size of the stack

A query that asks another one stays on the stack, and so does the check of a result whose dependencies are checked. The deepest chain of queries therefore decides how large the stack has to be, for the threads that read and for those of the `JobSystem`. On Windows, each query in a chain needs at least this much, and its own variables come on top:

| Build | while it runs | while it is checked |
| --- | --- | --- |
| debug | 4.0 KB | 1.7 KB |
| release | 1.2 KB | 0.6 KB |

A stack of 1 MB, which is usual on Windows, is thus full after about 250 queries in a debug build. If the inputs decide how long a chain is, use a thread with a large stack, and give `JobSystem.init` a `stack_size`.

## The folder on disk

**The folder belongs to the engine.** Give it one that has nothing else in it. The engine replaces `graph`, locks `lock`, and deletes files with the names that it gives to its own.

The file `graph` has everything except the values. The files `<16 digits>.values` have those, and never change. Each `save` with new values adds one of them. When there are too many, all values move to a new one. Thousands of files with one value each would be much slower: on Windows, 10,000 of them took 2.3 seconds to write and 3.6 seconds to read, and one file with the same contents took 2 and 4 milliseconds.

- A damaged or missing file is never a mistake. What it had is computed again.
- The checksum of the graph finds damage, but it is no protection against somebody who writes a wrong graph on purpose. The engine refuses one with impossible numbers, and cannot notice every other lie.
- `identity` stands for everything besides the inputs that results depend on, such as the version of the compiler and its options. A graph with another one counts as missing.
- A folder that starts with the results of a base refers to the values there, and never changes them. If the base is gone later, its values are missing.
- Several programs can use the same folder. The last one that saves wins, and nobody waits to read.
- A result that nobody needed in the last 8 runs that saved something is left out. A file of the engine that the graph does not name is deleted after a day.
- Revisions are numbers with 32 bits. A graph that has reached half of them is not used any more, and the next run starts again at 1.

## Speed

These are the times for 50,000 results with 10 dependencies each and 5.5 MB of values, on a computer with Windows and 32 logical processors:

| Case | `open_store` | asking | `save` |
| --- | --- | --- | --- |
| nothing is known | | 46 ms | 43 ms |
| nothing has changed | 16 ms | 8 ms | 0 ms |
| one input has changed, and 1,100 queries run | 16 ms | 26 ms | 22 ms |

The queries themselves do almost nothing here. If each one takes 30 µs, the first case takes 1.46 s with 1 thread, 0.21 s with 8, and 0.14 s with 16.

## Tests

`tests/sheets.cat` is a small language with sheets, names, and formulas. The tests change random programs in it, and compare every result with that of an engine that knows nothing yet. They do this with 1 to 16 threads, with a save and a new engine between the edits, and with `verifies`. Other tests damage the files on disk, and count which queries run after a change.
