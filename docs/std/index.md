# Standard Library

The standard library is the library `std`. It is written in CatLang, and has no abilities that other libraries do not have. A program can import everything from `std`:

```
import std.{List, Random, print}
```

Some names need no import at all, such as `Option`, `Allocator`, and `panic`. They are part of the language, and [Built-in Names](../builtins.md) lists them.

The library is a draft. Every part of it can still change.

## Contents

| Page | Contents |
| --- | --- |
| [Iterators](iterators.md) | `filter`, `map`, `fold`, and other functions for every iterator |
| [List and Sorting](list.md) | `List`, and sorting slices |
| [HashMap and HashSet](hash-map.md) | storing values by key, and sets |
| [Memory](memory.md) | `Arena`, `GrowingArena`, `Pool`, `Owned` |
| [Text](text.md) | splitting, parsing numbers, and `StringBuilder` |
| [Input and Output](input-output.md) | `print`, and reading lines and characters |
| [Files and Folders](files.md) | reading and writing files, folders, and paths |
| [Programs and Their Environment](processes.md) | arguments, environment variables, and starting other programs |
| [Time](time.md) | measuring time, and waiting |
| [Builds](build.md) | for which platform a program is compiled, and whether it is a debug build |
| [Hardware](hardware.md) | addresses that control the hardware of small computers |
| [Terminal](terminal.md) | single keys, the mouse, and drawing on the whole screen |
| [Math Functions](math.md) | `sqrt`, `sin`, `min`, `clamp`, and others |
| [Random Numbers](random.md) | `Random`, and `SecureRandom` for secrets |
| [Threads](threads.md) | `Thread`, `Mutex`, `Condition` |
| [C Types](c.md) | names for the types of C |
| [Testing](testing.md) | comparing values in tests |

Vectors, matrices, quaternions, and colors are in a second library that is provided with the language, the [math library](../math.md). Game libraries can share its types, and programs that do not need them do not depend on them.

Windows, graphics, sound, and input are left to other libraries, because they change quickly and differ between platforms.

## Conventions

- A type that allocates takes an allocator when it is created, stores it, and implements [`Free`](../spec.md#freeing-values). The allocator parameter defaults to `default()`.
- An `Arena`, a `Thread`, and a `Terminal` do not implement `Free`, because they must stay where they are, or can be used again. Each has a function of its own.
- `free` takes `self` and not a pointer, because the value cannot be used afterwards. These types are not [owned](../spec.md#owned-structs), so the compiler does not check this. [`Owned`](memory.md#owned) adds that check.
- A function that returns allocated memory takes an allocator, and its caller frees the memory.
- A failure that a caller can handle is a `Result`. A bug, such as an index out of bounds, stops the program.
- A type that gives access to its contents has two versions of the function, one for a value that can be changed and one for a constant.

These pages show functions without their bodies.

## All names

| Module | Names |
| --- | --- |
| `std` | [`Arena`](memory.md#arena) [`Args`](processes.md#command-line-arguments) [`args`](processes.md#command-line-arguments) [`clamp`](math.md#comparing-and-blending) [`Collect`](iterators.md#collections) [`Condition`](threads.md#condition) [`cpu_count`](threads.md#thread) [`create_folder`](files.md#asking-creating-and-deleting) [`delete_file`](files.md#asking-creating-and-deleting) [`delete_folder`](files.md#asking-creating-and-deleting) [`Duration`](time.md) [`Enumerate`](iterators.md#the-types-behind-them) [`environment_variable`](processes.md#environment-variables) [`exit`](processes.md#other-programs) [`file_exists`](files.md#asking-creating-and-deleting) [`file_extension`](files.md#paths) [`file_info`](files.md#information-about-a-file) [`file_name`](files.md#paths) [`file_stem`](files.md#paths) [`FileInfo`](files.md#information-about-a-file) [`FileLock`](files.md#locks) [`FileReader`](files.md#reading-and-writing-files) [`Filter`](iterators.md#the-types-behind-them) [`folder_exists`](files.md#asking-creating-and-deleting) [`FolderEntries`](files.md#folders) [`FolderEntry`](files.md#folders) [`full_path`](files.md#paths) [`GrowingArena`](memory.md#growingarena) [`Handle`](memory.md#pool) [`HashMap`](hash-map.md#hashmap) [`HashSet`](hash-map.md#hashset) [`Instant`](time.md) [`IoError`](files.md#reading-and-writing-files) [`is_full_path`](files.md#paths) [`join_paths`](files.md#paths) [`lerp`](math.md#comparing-and-blending) [`Lines`](text.md#splitting-and-converting) [`List`](list.md#list) [`Map`](iterators.md#the-types-behind-them) [`MapConstEntries`](hash-map.md#hashmap) [`MapEntries`](hash-map.md#hashmap) [`MapIter`](hash-map.md#hashmap) [`max`](math.md#comparing-and-blending) [`min`](math.md#comparing-and-blending) [`move_file`](files.md#moving-and-replacing-files) [`Mutex`](threads.md#mutex) [`OrderedFloat`](math.md#orderedfloat) [`Owned`](memory.md#owned) [`parent_folder`](files.md#paths) [`Pool`](memory.md#pool) [`PoolConstEntries`](memory.md#pool) [`PoolConstRefIter`](memory.md#pool) [`PoolEntries`](memory.md#pool) [`PoolIter`](memory.md#pool) [`PoolRefIter`](memory.md#pool) [`print`](input-output.md#printing) [`print_error`](input-output.md#printing) [`print_part`](input-output.md#printing) [`ProcessOutput`](processes.md#other-programs) [`program_path`](processes.md#command-line-arguments) [`Random`](random.md#random) [`RandomNumber`](random.md#other-generators) [`RandomSource`](random.md#other-generators) [`read_char`](input-output.md#reading-input) [`read_file`](files.md#reading-and-writing-files) [`read_folder`](files.md#folders) [`read_input`](input-output.md#reading-input) [`read_line`](input-output.md#reading-input) [`read_process`](processes.md#other-programs) [`replace_file`](files.md#moving-and-replacing-files) [`run_process`](processes.md#other-programs) [`SetIter`](hash-map.md#hashset) [`Skip`](iterators.md#the-types-behind-them) [`sleep`](time.md) [`Split`](text.md#splitting-and-converting) [`stderr`](input-output.md#printing) [`stdout`](input-output.md#printing) [`StringBuilder`](text.md#stringbuilder) [`Take`](iterators.md#the-types-behind-them) [`temp_folder`](files.md#paths) [`Thread`](threads.md#thread) [`ThreadError`](threads.md#thread) [`unix_time`](time.md) [`write_file`](files.md#reading-and-writing-files) [`Zip`](iterators.md#the-types-behind-them) |
| `std.build` | [`is_platform` `DEBUG` `LINUX` `MACOS` `WINDOWS`](build.md) |
| `std.c` | [the types of C](c.md) |
| `std.crypto` | [`SecureRandom`](random.md#secure-random-numbers) |
| `std.hardware` | [`read_volatile` `write_volatile`](hardware.md) |
| `std.terminal` | [`Key`](terminal.md#reading-keys) [`KeyEvent`](terminal.md#reading-keys) [`KeyKind`](terminal.md#reading-keys) [`MouseButton`](terminal.md#the-mouse) [`MouseEvent`](terminal.md#the-mouse) [`MouseKind`](terminal.md#the-mouse) [`MouseReports`](terminal.md#the-mouse) [`ScrollDirection`](terminal.md#the-mouse) [`Style`](terminal.md#styles) [`Terminal`](terminal.md#opening-the-terminal) [`TerminalError`](terminal.md#opening-the-terminal) [`TerminalEvent`](terminal.md#other-events) [`TextColor`](terminal.md#styles) |
| `std.testing` | [`equal`](testing.md#functions) [`shows`](testing.md#functions) |

The library also adds methods to types of the language:

| Type | Methods |
| --- | --- |
| iterators | [`filter`, `map`, `fold`, `collect`, and others](iterators.md) |
| slices | [`sort`, `sort_by`](list.md#sorting) |
| `string` | [`trim`, `lines`, `split`, `to_c_string`, `string.from_utf8`](text.md#splitting-and-converting) |
| every type with `Display` | [`to_string`](text.md#splitting-and-converting) |
| numbers | [`i32.parse` and the same for the others](text.md#parsing-numbers), [`abs`, `sqrt`, `round`, and others](math.md#functions-of-numbers) |
