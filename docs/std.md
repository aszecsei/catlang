# CatLang Standard Library

The standard library is the library `std`. It is written in CatLang, and has no abilities that other libraries do not have. Its file `index` exports what the other files declare, so a program can import everything from `std`. The [specification](spec.md) defines the language, and the types that are always in scope.

This document is a draft. Every part of it can still change. Functions are shown without their bodies.

## Scope

The library covers what programs of any kind need:

| Area | Contents |
| --- | --- |
| Iterators | functions for every iterator |
| Collections | `List`, a hash map, a hash set |
| Memory | `Arena`, `GrowingArena`, `Pool`, `Owned` |
| Text | parsing, splitting, and `StringBuilder` |
| System | files, folders, paths, other programs, printing, reading input, command-line arguments, environment variables, time, the platform |
| Terminal | reading single keys without waiting for Enter, and drawing on the whole screen |
| Threads | threads and locks |
| Numbers | math functions, random numbers, secure random numbers, `OrderedFloat` |
| C | names for the types of C |
| Testing | comparing values in tests |

Vectors, matrices, quaternions, and colors are not part of `std`. A second library that is provided with the language contains them, so that game libraries can share these types, and programs that do not need them do not depend on them. It has its [own document](math.md).

Windows, graphics, sound, and input are left to other libraries, because they change quickly and differ between platforms.

## Conventions

- A type that allocates takes an allocator when it is created, stores it, and has a function `free`. The allocator parameter defaults to `default()`.
- `free` takes `self` and not a pointer, because the value cannot be used afterwards. These types are not [owned](spec.md#owned-structs), so the compiler does not check this. [`Owned`](#owned) adds that check.
- A function that returns allocated memory takes an allocator, and its caller frees the memory.
- A failure that a caller can handle is a `Result`. A bug, such as an index out of bounds, stops the program.
- A type that gives access to its contents has two versions of the function, one for a value that can be changed and one for a constant.

## Iterators

`Iterator` is part of the language. The library adds these functions to every type that implements it:

```
implement<I: Iterator> I {
    // these return another iterator
    fn filter<F: fn(I.Item) -> bool>(self, keep: F) -> Filter<I, F>
    fn map<U, F: fn(I.Item) -> U>(self, change: F) -> Map<I, U, F>
    fn enumerate(self) -> Enumerate<I>
    fn zip<J: Iterator>(self, other: J) -> Zip<I, J>
    fn take(self, count: usize) -> Take<I>
    fn skip(self, count: usize) -> Skip<I>

    // these run the iterator to its end, or until the result is known
    fn fold<A, F: fn(A, I.Item) -> A>(self, start: A, combine: F) -> A
    fn for_each<F: fn(I.Item)>(self, action: F)
    fn find<F: fn(I.Item) -> bool>(self, matches: F) -> ?I.Item
    fn any<F: fn(I.Item) -> bool>(self, matches: F) -> bool
    fn all<F: fn(I.Item) -> bool>(self, matches: F) -> bool
    fn count(self) -> usize
    fn min_by<K: Comparable, F: fn(I.Item) -> K>(self, key: F) -> ?I.Item
    fn max_by<K: Comparable, F: fn(I.Item) -> K>(self, key: F) -> ?I.Item
    fn to_list(self, a: dyn Allocator = default()) -> List<I.Item>
}
```

Only `to_list` allocates. The functions in the first group do no work until an element is requested. `enumerate` gives pairs of an index and an element, and `zip` gives pairs of elements until one of the two iterators ends.

`min_by` gives the element for which `key` gives the smallest value, and `max_by` the one for which it gives the largest. If several are equal, the first is used. If there are no elements, the result is `.None`:

```
let nearest = enemies.iter().min_by(e => distance(e, player))
```

Each function in the first group returns a struct that holds the original iterator. For example, `filter` is implemented like this:

```
struct Filter<I: Iterator, F: fn(I.Item) -> bool> { private source: I, private keep: F }

implement<I: Iterator, F: fn(I.Item) -> bool> Iterator for Filter<I, F> {
    type Item = I.Item

    fn next(self: *Self) -> ?I.Item {
        while let item = self.source.next() {
            if (self.keep)(item) { return item }
        }
        return .None
    }
}
```

## Collections

### Sorting

```
implement<T: Comparable> []T {
    fn sort(self)
}
implement<T> []T {
    fn sort_by<K: Comparable, F: fn(T) -> K>(self, key: F)
}
```

`sort` puts the elements in order, from the smallest to the largest. `sort_by` orders them by a value that `key` gives for each one. Neither allocates memory. The order of elements that are equal is not defined.

```
enemies.items().sort_by(e => e.health)      // lowest health first
enemies.items().sort_by(e => -e.health)     // highest health first
```

### List

`List<T>` is a sequence that can grow. Its elements are next to each other in memory. Adding an element can move all of them, and pointers and slices to them then dangle.

```
struct List<T> {
    private storage: []T
    private count: usize
    private allocator: dyn Allocator
}

implement<T> List<T> {
    fn init(a: dyn Allocator = default()) -> List<T>
    fn free(self)

    fn len(self: *const Self) -> usize
    fn items(self: *Self) -> []T
    fn items(self: *const Self) -> []const T

    fn push(self: *Self, value: T)
    fn pop(self: *Self) -> ?T
    fn insert(self: *Self, index: usize, value: T)
    fn remove(self: *Self, index: usize) -> T
    fn swap_remove(self: *Self, index: usize) -> T
    fn keep_if<F: fn(T) -> bool>(self: *Self, keep: F)
    fn clear(self: *Self)
}

implement<T> Index<usize> for List<T> {
    type Element = T
    fn index(self: *Self, key: usize) -> *T
}
implement<T> IndexConst<usize> for List<T> {
    type Element = T
    fn index_const(self: *const Self, key: usize) -> *const T
}

implement<T> Iterable for List<T> {
    type Iter = SliceIter<T>
    fn iter(self: *const Self) -> SliceIter<T>
}
implement<T> IterableRef for List<T> {
    type RefIter = SliceRefIter<T>
    fn iter_ref(self: *Self) -> SliceRefIter<T>
}
implement<T> IterableConstRef for List<T> {
    type ConstRefIter = SliceConstRefIter<T>
    fn iter_const_ref(self: *const Self) -> SliceConstRefIter<T>
}
```

An index that is not less than `len` stops the program. A list uses the same iterators as a slice, which are part of the language.

`remove` keeps the order of the elements. `swap_remove` moves the last element into the gap, which is faster. `clear` removes every element and keeps the memory. `free` does not free anything that the elements refer to.

`items` has two versions. A list that can be changed gives a slice that can be changed, because `*Self` is more specific than `*const Self`.

### HashMap

`HashMap<K, V>` stores values by key. `[]` gives an option, which is `.None` if the key is missing. Assignment to `[]` adds the key or replaces its value.

```
struct HashMap<K: Hash + Equal, V> { ... }

implement<K: Hash + Equal, V> HashMap<K, V> {
    fn init(a: dyn Allocator = default()) -> HashMap<K, V>
    fn free(self)

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, key: K) -> bool
    fn get_ref(self: *Self, key: K) -> ?*V
    fn get_ref(self: *const Self, key: K) -> ?*const V

    fn get_or_add(self: *Self, key: K, value: V) -> *V
    fn remove(self: *Self, key: K) -> ?V
    fn clear(self: *Self)

    fn entries(self: *Self) -> MapEntries<K, V>              // pairs (K, *V)
    fn entries(self: *const Self) -> MapConstEntries<K, V>   // pairs (K, *const V)
}

implement<K: Hash + Equal, V> Lookup<K> for HashMap<K, V> {
    type Element = V
    fn lookup(self: *const Self, key: K) -> ?V
}
implement<K: Hash + Equal, V> Store<K> for HashMap<K, V> {
    type Element = V
    fn set(self: *Self, key: K, value: V)
}
```

`get_ref` gives a pointer to a value, so that it can be changed in place. `get_or_add` adds the key with the given value if it is missing, and gives a pointer to the value in either case:

```
var scores = HashMap<string, i32>.init()
defer scores.free()

scores["Tom"] = 3
*scores.get_or_add("Tom", 0) += 1
print(scores["Tom"] ?? 0)          // 4
```

Adding a key can move every value, and pointers to them then dangle. A key that is a `string` or a slice is not copied, so its text must stay alive as long as the key is in the map.

`for (key, value) in scores` goes through copies of the entries. `entries` gives a pointer to each value instead, so that the loop can change it. The order is not defined.

```
for (name, score) in scores.entries() { *score += 10 }
```

### HashSet

`HashSet<T>` stores each value at most once.

```
struct HashSet<T: Hash + Equal> { ... }

implement<T: Hash + Equal> HashSet<T> {
    fn init(a: dyn Allocator = default()) -> HashSet<T>
    fn free(self)

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, value: T) -> bool
    fn add(self: *Self, value: T)
    fn remove(self: *Self, value: T) -> bool
    fn clear(self: *Self)
}
```

`add` does nothing if the set has the value already. `remove` tells whether the set had the value. `for value in set` goes through copies of the values, and the order is not defined.

## Memory

### Arena

An `Arena` allocates from one block of memory, and frees everything at once.

```
struct Arena {
    private memory: []u8
    private used: usize
    private backing: dyn Allocator
}

implement Arena {
    fn init(size: usize, backing: dyn Allocator = default()) -> Arena
    fn reset(self: *Self)
    fn free_all(self: *Self)
}

implement Allocator for Arena {
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)
}
```

`free_bytes` does nothing. `reset` makes the whole block available again, and `free_all` returns the block to the backing allocator. An arena does not grow: when it is full, `alloc` returns `.None`.

### GrowingArena

A `GrowingArena` is an arena for work whose size is not known in advance, such as reading a level or compiling a program. When its block is full, it takes another one from the backing allocator.

```
struct GrowingArena { ... }

implement GrowingArena {
    fn init(block_size: usize = 65536, backing: dyn Allocator = default()) -> GrowingArena
    fn reset(self: *Self)
    fn free_all(self: *Self)
}

implement Allocator for GrowingArena {
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)
}
```

Values never move when the arena grows, so pointers to them stay valid. A value that is larger than `block_size` gets a block of its own size. `init` does not allocate.

`free_bytes` does nothing. `reset` makes all memory available again and keeps the blocks, so repeating the same work needs no more memory. `free_all` returns the blocks to the backing allocator, and the arena can be used again afterwards. `alloc` returns `.None` only if the backing allocator has no memory left.

### Pool

A `Pool<T>` holds objects of one type that are added and removed often, such as enemies or bullets. Other code refers to an object by a `Handle<T>`, and the pool can tell whether that object still exists.

```
struct Pool<T> { ... }
struct Handle<T> { ... }

implement<T> Pool<T> {
    fn init(a: dyn Allocator = default()) -> Pool<T>
    fn free(self)

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, handle: Handle<T>) -> bool
    fn get_ref(self: *Self, handle: Handle<T>) -> ?*T
    fn get_ref(self: *const Self, handle: Handle<T>) -> ?*const T

    fn add(self: *Self, value: T) -> Handle<T>
    fn remove(self: *Self, handle: Handle<T>) -> ?T
    fn clear(self: *Self)

    fn entries(self: *Self) -> PoolEntries<T>              // pairs (Handle<T>, *T)
    fn entries(self: *const Self) -> PoolConstEntries<T>   // pairs (Handle<T>, *const T)
}

implement<T> Lookup<Handle<T>> for Pool<T> {
    type Element = T
    fn lookup(self: *const Self, key: Handle<T>) -> ?T
}
```

A handle can be stored for any length of time:

```
let target = enemies.add(enemy)

if let e = enemies.get_ref(target) {
    e.health -= 1
} else {
    find_new_target()    // the enemy was removed
}
```

A handle holds the number of a slot, and a count of how often that slot has been used. If the object is removed and its slot is used again, the counts differ, so an old handle never gives the new object. `Handle<T>` implements `Equal` and `Hash`.

A pool grows when it is full, but an object does not move while it is in the pool. A pointer from `get_ref` therefore stays valid until that object is removed, or the pool is cleared or freed.

`for e in enemies` and `for &e in enemies` go through the objects. Their order is not defined. `entries` gives the handle of each object and a pointer to it, and the loop can remove the current object:

```
for (h, enemy) in enemies.entries() {
    if enemy.health <= 0 { _ = enemies.remove(h) }
}
```

A pool does not detect a handle that belongs to another pool of the same type.

### Owned

An `Owned<T>` holds a value that somebody has to give back, such as a list or a slice. It is an [owned struct](spec.md#owned-structs), so the compiler checks that the program calls `take` exactly once:

```
owned struct Owned<T> { ... }

implement<T> Owned<T> {
    fn init(value: T) -> Owned<T>
    fn get(self: *Self) -> *T
    fn get(self: *const Self) -> *const T
    fn take(self) -> T
}
```

A function that returns an `Owned` shows in its signature that the caller is responsible for the value:

```
fn read_level(path: string, a: dyn Allocator) -> Result<Owned<[]u8>, IoError> { ... }

let bytes = read_level("cave.lvl", a)?
defer a.free_slice(bytes.take())
```

`get` gives a pointer for using the value. After `take`, the value is an ordinary one, and nothing checks what happens to it. `T` cannot be an owned type, because that needs no second owner. It can be a pointer to one.

## Text

These functions belong to built-in types, and are in scope when `std` is imported.

```
implement string {
    fn from_utf8(bytes: []const u8) -> ?string
    fn trim(self) -> string
    fn lines(self) -> Lines
    fn split(self, separator: char) -> Split

    fn to_c_string(self, a: dyn Allocator = default()) -> []u8
}
implement<T: Display> T {
    fn to_string(self: *const Self, a: dyn Allocator = default()) -> string
}

implement f32 { fn parse(text: string) -> ?f32 }
implement i32 { fn parse(text: string) -> ?i32 }
```

Only `to_c_string` and `to_string` allocate. The strings that the other functions return are parts of the original text, and dangle when it is freed.

- `trim` removes spaces, tabs, line ends, and the other white space of ASCII from both ends. Other Unicode spaces stay.
- `lines` accepts `\n` and the line ends of Windows. A line end at the end of the text does not start another line.
- `split` keeps empty parts, so `",a,".split(',')` gives three strings: an empty one, `a`, and an empty one.
- `to_c_string` gives the text and a zero byte. The caller frees the slice.
- `to_string` gives the text of any value that can be displayed, in memory of its own. The caller frees `text.bytes()`.

Every numeric type has `parse`. The whole text must be a decimal number, without spaces, a `+` in front, or `_` between digits. A number with a decimal point needs digits on both sides of it, and can have an exponent, as in `1.5e3`. The result is `.None` for any other text, and for a number that is too large for the type.

### StringBuilder

A `string` refers to text that is stored somewhere else. A `StringBuilder` owns its memory, and builds text piece by piece:

```
struct StringBuilder { ... }

implement StringBuilder {
    fn init(a: dyn Allocator = default()) -> StringBuilder
    fn free(self)

    fn len(self: *const Self) -> usize
    fn text(self: *const Self) -> string
    fn c_text(self: *const Self) -> *const u8
    fn clear(self: *Self)
}

implement Writer for StringBuilder {
    fn write(self: *Self, text: string)
}
```

`write` adds text to the end. Because `StringBuilder` implements `Writer`, any value that implements `Display` can be written to it, including an f-string:

```
var line = StringBuilder.init()
defer line.free()

line.write("Score: ")
f"{score}, lives: {lives}".display(&line)
draw_text(line.text())
```

`len` is the length in bytes, without the zero byte that `c_text` uses. `text` gives the text as a `string`, and `c_text` gives it as a C string that ends with a zero byte. Neither copies the text. Their results dangle when more text is written, or when the builder is cleared or freed. `clear` removes the text and keeps the memory, so one builder can be used again in every frame.

Functions take a `string`, and not a `StringBuilder`. There is no automatic conversion between them, so `text()` shows where a reference to the builder's memory is made.

## Files

```
enum IoError {
    NotFound
    AccessDenied
    NotATerminal
    InputEnded
    Other(i32)
}

implement Display for IoError

fn read_file(path: string, a: dyn Allocator = default()) -> Result<[]u8, IoError>
fn write_file(path: string, bytes: []const u8) -> Result<(), IoError>
```

Only the [terminal](#terminal) reports `NotATerminal` and `InputEnded`. `Other` carries the error code of the operating system. The caller frees the result of `read_file` with `free_slice`.

```
fn file_exists(path: string) -> bool
fn folder_exists(path: string) -> bool
fn delete_file(path: string) -> Result<(), IoError>
fn create_folder(path: string) -> Result<(), IoError>
fn delete_folder(path: string) -> Result<(), IoError>
```

`file_exists` is false for a folder, and `folder_exists` is false for a file. Both follow links, and are also false if the program cannot find out. A file can disappear right after the question, so a program that wants to read a file opens it and handles `NotFound`.

`create_folder` also creates the folders around it, and does nothing if the folder exists. `delete_folder` deletes only an empty folder, so that a wrong path cannot delete much.

### Folders

```
struct FolderEntry {
    name: string
    is_folder: bool
    is_link: bool
}
struct FolderEntries { ... }

implement FolderEntries {
    fn free(self)
    fn items(self: *const Self) -> []const FolderEntry
}

fn read_folder(path: string, a: dyn Allocator = default()) -> Result<FolderEntries, IoError>
```

`read_folder` gives the files and folders that are directly in a folder. They are sorted by the bytes of their names, so the order is the same on every computer:

```
var entries = read_folder("levels")?
defer entries.free()

for entry in entries.items() {
    if file_extension(entry.name) == ".level" { print(entry.name) }
}
```

`name` is only the name, without the folder. The names dangle after `free`. `is_folder` is also true for a link to a folder. A program that goes through folders inside folders should skip links, because a link can lead back to a folder around it.

A `string` holds only valid Unicode, so invalid parts of a name are replaced with `U+FFFD`. Such a file cannot be opened by this name.

### Paths

```
fn file_name(path: string) -> string
fn file_stem(path: string) -> string
fn file_extension(path: string) -> string
fn parent_folder(path: string) -> string
fn is_full_path(path: string) -> bool

fn join_paths(folder: string, path: string, a: dyn Allocator = default()) -> string
fn full_path(path: string, a: dyn Allocator = default()) -> Result<string, IoError>
fn temp_folder(a: dyn Allocator = default()) -> Result<string, IoError>
```

A path is an ordinary `string`. The first four functions give parts of it, which dangle when the path is freed:

| Path | `parent_folder` | `file_name` | `file_stem` | `file_extension` |
| --- | --- | --- | --- | --- |
| `src/game.linux.cat` | `src` | `game.linux.cat` | `game.linux` | `.cat` |
| `src/enemies/` | `src` | `enemies` | `enemies` | |
| `.gitignore` | | `.gitignore` | `.gitignore` | |

`/` separates names on every platform, and `\` also does on Windows.

`join_paths` puts a separator between the two parts where one is needed. If `path` is a full path, the result is `path`. `full_path` starts at the current folder and removes `.` and `..`, without following links. The file does not have to exist. `full_path(".")` is the current folder. `temp_folder` is the folder of the system for files that are needed only for a short time.

The caller frees the text of these three functions with `free_slice(path.bytes())`.

## System

### Printing

```
fn print(value: dyn const Display)
fn print_part(value: dyn const Display)
fn print_error(value: dyn const Display)

fn stdout() -> dyn Writer
fn stderr() -> dyn Writer
```

`print` writes a value and ends the line. `print_part` does not end the line. `print_error` writes a line to the error output. `stdout` and `stderr` are for code that can write to any `Writer`.

These functions ignore a failure to write, because almost no program can do anything about one. A program that must know whether its output arrived writes to a file instead.

### Reading input

```
fn read_line(line: *StringBuilder) -> Result<?string, IoError>
fn read_char() -> Result<?char, IoError>
fn read_input(a: dyn Allocator = default()) -> Result<[]u8, IoError>
```

These read the standard input, which is usually the keyboard or the output of another program. They wait until there is something to read.

`read_line` clears the builder, puts the next line into it, and gives its text. The result is `.None` at the end of the input. One builder can be used for every line:

```
var line = StringBuilder.init()
defer line.free()

while let text = read_line(&line)? {
    print(f"You wrote {text}")
}
```

The text does not contain the line end, which can be `\n` or the one of Windows. The text dangles when the builder changes, so the next `read_line` with the same builder replaces it.

`read_char` gives the next character. Both kinds of line end are a single `'\n'`. A terminal usually passes on the input only after the user has pressed Enter, so this function cannot react to single keys. The module [`std.terminal`](#terminal) is for that.

A `string` and a `char` hold only valid Unicode, so both functions replace invalid bytes with `U+FFFD`. `read_input` gives everything that is left as bytes, without any change. The caller frees the result with `free_slice`.

The functions can be mixed, and each continues where the last one stopped. Several threads can use them, and each line goes to one thread. Text that was printed before is visible before the program waits, so `print_part` can ask a question.

### Command-line arguments

```
fn args() -> Args              // an iterator of string
fn program_path() -> string
```

`args` does not include the path of the program. The strings stay valid until the program ends.

### Environment variables

```
fn environment_variable(name: string, a: dyn Allocator = default()) -> ?string
```

The result is `.None` if there is no variable with this name. The caller frees `text.bytes()`.

### Other programs

```
struct ProcessOutput {
    exit_code: i32
    output: []u8
    errors: []u8
    ...
}
implement ProcessOutput { fn free(self) }

fn run_process(program: string, arguments: []const string, folder: string = "") -> Result<i32, IoError>
fn read_process(
    program: string, arguments: []const string, folder: string = "", a: dyn Allocator = default()
) -> Result<ProcessOutput, IoError>

fn exit(code: i32) -> Never
```

Both functions start a program and wait until it ends. With `run_process`, the program uses the input and the output of this one, and the result is its exit code. With `read_process`, it gets no input, and the result contains what it wrote:

```
var git = read_process("git", ["rev-parse", "HEAD"])?
defer git.free()

if git.exit_code == 0 { print(string.from_utf8(git.output) ?? "") }
```

An exit code other than 0 is not an `IoError`, because its meaning depends on the program. `NotFound` means that the program or `folder` does not exist.

The program starts in `folder`, or in the current folder if it is empty. A name without a folder, such as `git`, is looked up in the folders of the variable `PATH`. It is never looked up in the current folder, where a file from somebody else could have the same name. A path such as `./tool` starts at the current folder of this program, even with another `folder`.

Each argument arrives exactly as it is written. No shell is involved, so spaces, quotes, `*`, and `$HOME` have no special meaning. On Windows, `.bat` and `.cmd` files are rejected, because they would interpret their arguments as commands. On other systems, the exit code of a program that was ended by a signal is 128 plus the number of the signal.

`exit` ends this program at once. Deferred statements do not run, and a debug build does not report memory that was never freed. A `main` that can return is therefore the better choice, unless the program needs a certain exit code.

### Time

```
struct Instant { ... }
struct Duration { ... }

implement Instant { fn now() -> Instant }
implement Sub<Instant> for Instant {
    type Result = Duration
    fn sub(self, other: Instant) -> Duration
}

implement Duration {
    fn from_seconds(seconds: f32) -> Duration
    fn seconds(self) -> f32
}
implement Equal for Duration
implement Comparable for Duration
implement Add<Duration> for Duration {
    type Result = Duration
    fn add(self, other: Duration) -> Duration
}
implement Sub<Duration> for Duration {
    type Result = Duration
    fn sub(self, other: Duration) -> Duration
}

fn sleep(duration: Duration)
fn unix_time() -> i64
```

An `Instant` is for measuring time. It never goes backwards, even if the clock of the computer is changed:

```
var last = Instant.now()
while running {
    let now = Instant.now()
    let dt = (now - last).seconds()
    last = now
    update(dt)
}
```

`Duration` is a separate type, so `sleep(500)` is a compile error, and a reader does not have to know whether a number is in seconds or milliseconds. For the same reason, it cannot be displayed. A program displays `duration.seconds()`.

`unix_time` gives the number of seconds since the start of 1970 (UTC), from the clock of the computer. Calendars and time zones are left to other libraries.

### Platforms

The module `std.platform` tells for which platform the program is compiled:

```
fn is_platform(name: string) -> bool

let WINDOWS = is_platform("windows")
let LINUX = is_platform("linux")
let MACOS = is_platform("macos")
```

The values are known during compilation, so they can be used in the [condition of an `@link`](spec.md#the-c-interface). The platform is the computer that compiles the program, unless the compiler is given the name of another one.

These constants are not special. A port to another platform chooses a name, and declares a constant in the same way:

```
import std.platform.{is_platform}

let SWITCH = is_platform("switch")

@link("switch_graphics", if: SWITCH)
extern "C" { fn present_frame() }
```

The specification describes how to write [code for some platforms](spec.md#platform-specific-code), with an `if`, with `@only`, or with separate files.

## Terminal

The module `std.terminal` is for programs that react to single keys and draw on the whole screen of a terminal, such as a menu, an editor, or a game without a window. The programs `examples/snake`, `examples/paint`, and `examples/prompt` use it.

### Opening the terminal

```
struct Terminal { ... }

enum TerminalError<E> {
    NotOpened(IoError)
    Failed(E)  // the closure failed
}

implement<E: Display> Display for TerminalError<E>

implement Terminal {
    fn with<R, E, F: fn(*Terminal) -> Result<R, E>>(body: F) -> Result<R, TerminalError<E>>
    fn open() -> Result<Terminal, IoError>
    fn close(self: *Self)
}
```

While a terminal is open, its settings are different: each key arrives at once, and does not appear on the screen. `with` opens the terminal, runs a closure, and restores the settings afterwards:

```
Terminal.with(terminal => {
    while let event = terminal.read_key()? { menu.handle(event) }
})?
```

If the closure succeeds, `with` gives its value. A `TerminalError` shows whether the terminal could not be opened or the closure failed, even if both errors are an `IoError`. A single `?` passes on both. If nothing in the closure can fail, `NotOpened` is the only possible error. The text of a `TerminalError` is the text of the error in it. As in every closure, `return` and `?` inside it leave only the closure.

`open` and `close` do the same in two steps, for a program that keeps the terminal in a variable or a struct, or that returns from the function while the terminal is open:

```
var terminal = Terminal.open()?
defer terminal.close()
```

- Opening fails with `IoError.NotATerminal` if the input or the output is not a terminal, for example because it is a file.
- Only one `Terminal` can be open at a time. Opening a second one is a bug, and stops the program.
- Ctrl+C still ends the program. Other combinations, such as Ctrl+Z, are ordinary keys.

The settings belong to the terminal and not to the program, so they would stay changed after the program has ended. The same is true of the style, the cursor, and the text that was on the screen before. `close` restores all of them. The library also does so when the program ends without `close`, such as after a failed check or Ctrl+C. It cannot do so if the system ends the program by force.

### Reading keys

```
struct KeyEvent {
    key: Key
    ctrl: bool = false, alt: bool = false, shift: bool = false, super: bool = false
    kind: KeyKind = .Pressed
}

enum Key {
    Char(char)
    Enter, Escape, Backspace, Tab
    Up, Down, Left, Right
    Home, End, PageUp, PageDown, Insert, Delete
    Function(u8)  // F1 is Function(1)
}

enum KeyKind { Pressed, Repeated, Released }

implement Equal for KeyEvent
implement Equal for Key
implement Equal for KeyKind

implement Terminal {
    fn read_key(self: *Self) -> Result<?KeyEvent, IoError>
    fn try_read_key(self: *Self) -> Result<?KeyEvent, IoError>
    fn report_releases(self: *Self) -> bool
}
```

`read_key` waits for the next key. As in `read_line` and `read_char`, `.None` is the end of the input. A program that does not need Ctrl, Alt, and Shift looks only at the key:

```
while let event = terminal.read_key()? {
    match event.key {
        case .Up => { selected -= 1 }
        case .Down => { selected += 1 }
        case .Enter => { break }
        default => {}
    }
}
```

A pattern names only the fields that matter:

```
match event {
    case KeyEvent { key: .Char('s'), ctrl: true } => { save() }
    case KeyEvent { key: .Left, ctrl: true } => { previous_word() }
    case KeyEvent { key: .Left } => { previous_character() }
    case KeyEvent { key: .Char(c), ctrl: false, alt: false, super: false } => { insert(c) }
    default => {}
}
```

`try_read_key` does not wait, and `.None` means that no key is waiting. A game can handle every key that has arrived, and then continue:

```
while let event = terminal.try_read_key()? { snake.turn(event.key) }
```

At the end of the input, `try_read_key` fails with `IoError.InputEnded`. A game whose terminal was closed therefore stops, instead of running forever without a player.

#### Characters

Without Ctrl, Alt, and Super, a `Char` is the character that the user typed. Shift is part of it, so Shift+A is `Char('A')`, and `shift` is `false`.

With one of these keys, a `Char` is the character that the key has without Shift, and `shift` tells whether Shift was held. Ctrl+S is `Char('s')` with `ctrl`, and Ctrl+Shift+S also has `shift`.

`super` is the Windows key, or the Command key of a Mac. The keys of a number pad are the same as the other keys with their meaning.

#### What terminals report

Many terminals cannot report every combination. The library uses the [keyboard protocol of kitty](https://sw.kovidgoyal.net/kitty/keyboard-protocol/) in a terminal that supports it, without any work in the program. In other terminals, some information is missing:

- Some combinations arrive as a different key. Ctrl+I is Tab, and Ctrl+M is Enter.
- Some keys that are held are not reported. Ctrl+Shift+S is often just Ctrl+S, and Super is usually missing.

A program that should work in every terminal therefore offers another key for such a combination. Keys that the library does not know are left out.

#### Released keys

While a key is held, a terminal reports it again and again. Unless a program asks for more, every event has the kind `.Pressed`, and nothing reports that the key was released. This is the same in every terminal, so a program can ignore `kind`.

`report_releases` asks for it. If the terminal can do it, the result is `true`, and from then on until the terminal is closed, `kind` tells whether a key was pressed, is still held, or was released. Otherwise the result is `false`, and nothing changes. A game can then use other controls:

```
let has_releases = terminal.report_releases()

while let event = terminal.try_read_key()? {
    match event {
        case KeyEvent { key: .Right, kind: .Released } => { player.speed = 0.0 }
        case KeyEvent { key: .Right } if has_releases => { player.speed = 1.0 }
        case KeyEvent { key: .Right } => { player.step_right() }
        default => {}
    }
}
```

If the user changes to another window while a key is held, its release might never arrive.

### Other events

```
enum TerminalEvent { Key(KeyEvent), Mouse(MouseEvent), Paste(string), Resized }

implement Terminal {
    fn read_event(self: *Self) -> Result<?TerminalEvent, IoError>
    fn try_read_event(self: *Self) -> Result<?TerminalEvent, IoError>
}
```

These functions are like `read_key` and `try_read_key`, but they also report what is not a key. [`Mouse`](#the-mouse) and [`Paste`](#pasted-text) arrive only if the program asks for them. `Resized` means that the size of the window has changed, so a program that waits can draw again:

```
while let event = terminal.read_event()? {
    match event {
        case .Resized => { draw(terminal)? }
        case .Key(KeyEvent { key: .Escape }) => { break }
        case .Key(key) => { handle(key) }
        case .Mouse(_) | .Paste(_) => {}
    }
}
```

`Resized` does not contain the new size, which `size` gives. Several changes that follow each other can arrive as one event.

`read_key` and `try_read_key` skip these events. Later versions can add other events. A `match` with an arm for every event, as above, is then a compile error that shows where the new event is missing. One that handles only some events and has a `default` arm is not affected.

#### The mouse

```
struct MouseEvent {
    kind: MouseKind
    column: usize, row: usize
    ctrl: bool = false, alt: bool = false, shift: bool = false
}

enum MouseKind {
    Pressed(MouseButton)
    Released(MouseButton)
    Moved(?MouseButton)  // the button that is held
    Scrolled(ScrollDirection)
}

enum MouseButton { Left, Middle, Right, Back, Forward }
enum ScrollDirection { Up, Down, Left, Right }

implement Equal for MouseEvent
implement Equal for MouseKind
implement Equal for MouseButton
implement Equal for ScrollDirection
implement Equal for MouseReports
```

The column and the row are those of the character under the mouse, counted as in [`move_to`](#drawing). `Moved` arrives when the mouse reaches another character, and movements that follow each other quickly can arrive as one event, so a program that draws a line connects the places. If several buttons are held, `Moved` names only one of them. A pattern names only what matters:

```
match event {
    case .Mouse(MouseEvent { kind: .Pressed(.Left), column, row }) => select(column, row)
    case .Mouse(MouseEvent { kind: .Moved(.Some(.Left)), column, row }) => drag_to(column, row)
    case .Mouse(MouseEvent { kind: .Scrolled(.Up) }) => { top -= 3 }
    default => {}
}
```

Terminals do not report double clicks. A program that needs them measures the time between two clicks. Many terminals keep some combinations for themselves, such as Shift with a button to select text, so a program should not depend on them.

A program does not get these events unless it asks for them, because the user cannot select text as usual while it does:

```
enum MouseReports {
    Nothing
    Buttons     // buttons and the wheel
    Drags       // also movement while a button is held
    Everything  // also movement without a button
}

implement Terminal {
    fn report_mouse(self: *Self, reports: MouseReports)
}
```

A menu needs only `.Buttons`, and an editor `.Drags`. `.Everything` sends an event for every character that the mouse crosses, so it is for programs that show what is under the mouse. Each call replaces the choice of the one before, and `.Nothing` lets the user select text again. Closing the terminal turns the reports off, as does every other end of the program that restores the terminal.

The mouse is best as a convenience, next to keys that can do everything important:

- Some terminals have no mouse support, and `report_mouse` cannot tell, because a terminal does not always say so.
- Over a slow connection, the code for a mouse event can arrive in parts. The library then does not recognize it, and the rest of it can appear as typed characters.

#### Pasted text

```
implement Terminal {
    fn report_pastes(self: *Self, is_on: bool)
}
```

Pasted text usually arrives as single keys, and a line break in it looks like Enter. After `report_pastes(true)`, it arrives as one event with the whole text, so a program can tell it from typed keys:

```
terminal.report_pastes(true)

while let event = terminal.read_event()? {
    match event {
        case .Paste(text) => document.insert(cursor, text)
        case .Key(key) => { handle(key) }
        default => {}
    }
}
```

A program has to ask for this event, because `read_key` skips it like every other event that is not a key. A program that reads only keys would otherwise lose the text. `report_pastes(false)` and closing the terminal turn the event off again.

`report_pastes` does not tell whether it worked, because a terminal does not always say whether it marks pasted text. If it does not, the text still arrives as keys.

On Windows, a program can use only one of `report_pastes` and [`report_releases`](#released-keys). The first call wins: after `report_releases` has returned `true`, pasted text still arrives as keys, and while pastes are reported, `report_releases` returns `false`. Some combinations are also missing while pastes are reported, as in other terminals without the protocol of kitty.

The text belongs to the terminal, and is valid until the next call that reads an event or closes the terminal. A program that needs it for longer makes a copy. Nothing has to be freed, so a program can ignore the event.

Every line break in the text is a single `'\n'`, and bytes that are not valid text become `'\u{FFFD}'`. The text can contain other control characters, and even codes that change the terminal, so a program does not `write` it without removing them.

The event arrives when the text is complete, however long that takes. If the end of the text never arrives, everything that follows belongs to it, but Ctrl+C still ends the program.

### Drawing

```
struct Style { ... }  // see Styles

implement Terminal {
    fn size(self: *const Self) -> Result<(usize, usize), IoError>  // columns and rows

    fn clear(self: *Self)
    fn move_to(self: *Self, column: usize, row: usize)
    fn set_style(self: *Self, style: Style)
    fn show_cursor(self: *Self, is_visible: bool)
    fn write(self: *Self, value: dyn const Display)

    fn flush(self: *Self) -> Result<(), IoError>
}
```

The column and the row of the top left corner are 0. `write` starts at the cursor, uses the style that was set last, and moves the cursor to the end of the text. A `'\n'` moves it to the start of the next row. `clear` moves it to the top left corner, and most terminals fill the screen with the background of the current style.

These functions only collect what they do. `flush` sends all of it to the terminal at once, so the user never sees a half-drawn screen:

```
terminal.clear()
terminal.move_to(10, 5)
terminal.set_style(Style { color: .Red, is_bold: true })
terminal.write(f"Score {score}")
terminal.flush()?
```

`read_key` and `read_event` call `flush` before they wait, so a program that waits after drawing does not need to. `try_read_key` and `try_read_event` do not.

`print` does not know about the collected output, so its text can appear in the wrong place. While a terminal is open, a program uses `write` instead.

The library does not remember what is on the screen. One that does, and that sends only the changes, can be built on these functions.

#### Styles

```
struct Style {
    color: TextColor = .Default, background: TextColor = .Default
    is_bold: bool = false, is_underlined: bool = false, is_reversed: bool = false
}

enum TextColor {
    Default
    Black, Red, Green, Yellow, Blue, Magenta, Cyan, White
    BrightBlack, BrightRed, BrightGreen, BrightYellow, BrightBlue, BrightMagenta, BrightCyan, BrightWhite
    Palette(u8)
    Rgb(u8, u8, u8)
}

implement Equal for Style
implement Equal for TextColor
```

`set_style` replaces the whole style, so `Style {}` is ordinary text again. A reversed style exchanges the color of the text and the one of the background.

`Default` and the 16 colors with names follow the theme that the user has chosen, so they usually fit its background. `Palette` is one of the 256 numbered colors, and `Rgb` is an exact color. Both can be hard to read on a background that the program did not choose, so a program that uses them for text also sets the background.

`std` does not know the [`Color` of the math library](math.md#colors), but its parts can be used:

```
terminal.set_style(Style { color: .Rgb(paint.r, paint.g, paint.b) })
```

If a terminal does not support a color, the library uses the closest one that it does support. A terminal does not always tell what it supports, so the library can choose wrongly.

## Numbers

### Math functions

The mathematical functions are methods of `f32` and `f64`, as in `x.sqrt()`:

| Functions | Purpose |
| --- | --- |
| `sqrt`, `cbrt`, `x.pow(y)` | roots and powers |
| `exp`, `ln`, `log2`, `log10` | the exponential function, and logarithms |
| `sin`, `cos`, `tan`, `asin`, `acos`, `atan` | trigonometry |
| `y.atan2(x)` | the angle of the point (`x`, `y`) |
| `to_radians`, `to_degrees` | conversion of angles |
| `floor`, `ceil`, `trunc`, `round` | rounding: down, up, toward zero, and to the nearest whole number |
| `abs` | the value without its sign |

Angles are always in radians. `round` rounds a half away from zero, so `(2.5).round()` is `3.0` and `(-2.5).round()` is `-3.0`.

The signed integers have `abs` too. The smallest value of a type has no positive equivalent, so its `abs` [overflows](spec.md#integer-overflow).

[Constants](spec.md#numeric-types) such as `f32.PI` are part of the language.

```
fn min<T: Comparable>(a: T, b: T) -> T
fn max<T: Comparable>(a: T, b: T) -> T
fn clamp<T: Comparable>(value: T, low: T, high: T) -> T

fn lerp(a: f32, b: f32, t: f32) -> f32
fn lerp(a: f64, b: f64, t: f64) -> f64
```

`lerp` gives `a` when `t` is 0, and `b` when `t` is 1. It does not limit `t` to that range.

### Random

`Random` produces random numbers. It is an ordinary value, and there is no hidden global one:

```
var rng = Random.from_seed(level_seed)

let damage = rng.range(5..=10)
if rng.chance(0.1) { spawn_bonus() }
if let enemy = rng.pick(enemies.items()) { taunt(enemy) }
```

| Function | Result |
| --- | --- |
| `Random.from_seed(seed)` | a generator that always gives the same numbers for the same seed |
| `Random.from_system()` | a generator that starts differently each time |
| `rng.range(values)` | an integer from a range |
| `rng.float()` | an `f32` that is at least 0 and less than 1 |
| `rng.chance(p)` | `true` with the probability `p` |
| `rng.pick(items)` | a copy of one element, or `.None` if there are no elements |
| `rng.shuffle(items)` | nothing; it changes the order of the elements |
| `rng.fill(bytes)` | nothing; it replaces every byte with a random one |

`range` works for every type that implements the interface `RandomNumber`, which are the integers. A range without any numbers, such as `5..5`, stops the program.

The numbers for a seed are the same on every platform and in every version of the library, so replays and generated levels stay the same. The algorithm, xoshiro256**, therefore cannot change. A better one would need a new name.

A copy of a `Random` gives the same numbers as the original, so a function that uses one takes a `*Random`.

`Random` is not suitable for passwords, keys, or anything else that must not be guessed. [`SecureRandom`](#secure-random-numbers) is for that.

#### Other generators

A generator only has to provide random bits. Every type that does so has the functions above, except for `from_seed` and `from_system`:

```
interface RandomSource {
    fn next_bits(self: *Self) -> u64
}

implement<R: RandomSource> R {
    fn range<T: RandomNumber>(self: *Self, values: Range<T>) -> T
    fn float(self: *Self) -> f32
    fn chance(self: *Self, p: f32) -> bool
    fn pick<T>(self: *Self, items: []const T) -> ?T
    fn shuffle<T>(self: *Self, items: []T)
    fn fill(self: *Self, bytes: []u8)
}

implement RandomSource for Random

interface RandomNumber {
    fn between<R: RandomSource>(rng: *R, low: Self, high: Self, includes_end: bool) -> Self
}
```

All 64 bits of `next_bits` must be random. `fill` replaces every byte of a slice with a random one. Each result of `next_bits` gives eight bytes, starting with the lowest, so that the bytes for a seed are the same on every platform.

A game can add its own generator, such as one that gives the same numbers as another engine. A function that should work with every generator has a type parameter:

```
fn deal<R: RandomSource>(rng: *R, deck: *List<Card>) { rng.shuffle(deck.items()) }
```

### Secure random numbers

The module `std.crypto` contains a generator whose numbers nobody can predict, for keys, passwords, invitation codes, or a fair card game:

```
struct SecureRandom {}

implement RandomSource for SecureRandom
```

It is a [`RandomSource`](#other-generators), so it has the same functions as `Random`:

```
import std.crypto.{SecureRandom}

var secure = SecureRandom {}

var token: [16]u8 = default()
secure.fill(token[..])

let digit = secure.range(0..10)
secure.shuffle(deck.items())
```

The numbers come from the operating system, so `SecureRandom` has no seed and stores nothing. A copy of it does not repeat the numbers of the original.

If the operating system cannot provide secure numbers, the program stops. It never continues with numbers that could be guessed.

`SecureRandom` is slower than `Random`, and its numbers cannot be repeated for a replay. A game therefore uses `Random` for everything that does not have to be secret.

### OrderedFloat

`OrderedFloat<T>` holds an `f32` or an `f64`, and implements `Equal`, `Comparable`, `Hash`, and `Display`. It is written as `OrderedFloat { value: 1.5 }`, and `value` gives the number back. It can therefore be a key of a `HashMap`. NaN is equal to itself and comes after every other value, and `0.0` is equal to `-0.0`.

## Threads

The language defines how threads share memory, and provides `Atomic<T>`. The library provides the rest. The compiler does not check that threads share data safely.

### Mutex

A `Mutex` is a lock that one thread at a time can hold. It is separate from the data that it protects, so one lock can protect several things. The program decides which lock belongs to which data.

```
struct Mutex { ... }

implement Mutex {
    fn init() -> Mutex
    fn lock(self: *Self)
    fn try_lock(self: *Self) -> bool
    fn unlock(self: *Self)
    fn with<R, F: fn() -> R>(self: *Self, body: F) -> R
}
```

`lock` waits until no other thread holds the lock. `try_lock` does not wait, and returns `false` if the lock is held.

```
scores_lock.lock()
defer scores_lock.unlock()
scores.push(10)
```

`with` holds the lock while it runs a closure, and gives the result of the closure:

```
scores_lock.with([&scores] () => { scores.push(10) })
```

It follows the ordinary rules for closures. Data that the closure changes is listed with `&`, and `return` and `?` leave only the closure.

A copy of a `Mutex` is a different lock, so threads that share a lock must use the same `Mutex`, through a global variable or a pointer.

A thread that locks a `Mutex` that it already holds waits forever. Debug builds stop the program with an error message instead. They also stop it if a thread unlocks a `Mutex` that it does not hold.

### Thread

```
struct Thread<R> { ... }

implement<R> Thread<R> {
    fn start<F: fn() -> R>(body: F, a: dyn Allocator = default()) -> Thread<R>
    fn try_start<F: fn() -> R>(body: F, a: dyn Allocator = default()) -> Result<Thread<R>, ThreadError>
    fn join(self) -> R
    fn detach(self)
    fn is_finished(self: *const Self) -> bool
}

struct ThreadError {}
implement Display for ThreadError

fn cpu_count() -> usize
```

`start` runs a closure on a new thread. The closure is copied into memory from the allocator, so values that it captured by copy stay valid. Anything that it captured by reference must stay valid until the thread ends. The allocator must be safe to use from several threads, as the default one is.

`join` waits for the thread to end, and gives the result of the closure:

```
let loader = Thread.start(() => load_level(path))
draw_loading_screen()
let level = loader.join()?
```

`is_finished` does not wait. After it returns `true`, `join` returns at once.

`detach` lets the thread run without anything waiting for it. A program must call either `join` or `detach` once for each thread. Otherwise the memory of the thread is never freed, and debug builds report it as a [leak](spec.md#memory-management) at the line that started the thread.

If the system cannot start a thread, `start` stops the program, and `try_start` returns the failure.

When `main` ends, the program ends, even if other threads are still running. A thread that must finish its work, such as writing a file, has to be joined. A failed runtime check on any thread stops the whole program.

`cpu_count` gives the number of threads that the computer can run at the same time.

### Condition

A `Condition` lets a thread wait until another thread wakes it.

```
struct Condition { ... }

implement Condition {
    fn init() -> Condition
    fn wait(self: *Self, lock: *Mutex)
    fn wake_one(self: *Self)
    fn wake_all(self: *Self)
}
```

The thread that calls `wait` must hold the lock. `wait` releases the lock while it waits, and holds it again when it returns. It can return early, so it belongs in a loop that checks for the reason to wait:

```
jobs_lock.lock()
defer jobs_lock.unlock()
while jobs.len() == 0 { jobs_ready.wait(&jobs_lock) }
```

Job systems are left to other libraries.

## C Types

The size of some C types depends on the platform. The module `std.c` has a name for each type:

| Names | Type |
| --- | --- |
| `c.char`, `c.uchar`, `c.schar` | `u8`, `u8`, `i8` |
| `c.short`, `c.ushort` | `i16`, `u16` |
| `c.int`, `c.uint` | `i32`, `u32` |
| `c.long`, `c.ulong` | `i32` and `u32` on Windows, `i64` and `u64` elsewhere |
| `c.longlong`, `c.ulonglong` | `i64`, `u64` |
| `c.size_t`, `c.ptrdiff_t` | `usize`, `i64` |
| `c.float`, `c.double` | `f32`, `f64` |

These are [aliases](spec.md#type-aliases), so a `c.int` is an `i32`. `c.char` is always `u8`, although C has a signed `char` on some platforms, because C strings in CatLang contain `u8`.

## Testing

The module `std.testing` is for [tests](spec.md#tests).

```
fn equal<T: Equal + Display>(actual: T, expected: T)
```

`equal` stops the program if the values differ, and shows both. A test fails if this happens. For other conditions, `assert` is enough.

```
equal(waves.len(), 3)
```

```text
expected 3, but got 2
```

```
fn shows<T: Display>(value: T, expected: string)
```

`shows` compares the text of a value with a string, and stops the program in the same way if they differ. The value can be anything that implements `Display`, including an f-string:

```
shows(card, "Ace of Spades")
shows(f"{ratio:.2}", "0.50")
```
