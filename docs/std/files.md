# Files and Folders

These functions read and write whole files, go through folders, and work with paths. Each one that uses the disk returns a `Result`, except for the two that only ask whether something exists.

```
import std.{IoError, print, read_file, write_file, delete_file}

fn main() -> Result<(), IoError> {
    let a: dyn Allocator = default()
    write_file("save.txt", "level 3".bytes())?
    defer { _ = delete_file("save.txt") }

    let bytes = read_file("save.txt", a)?
    defer a.free_slice(bytes)
    print(string.from_utf8(bytes) ?? "not text")
}
```

```text
level 3
```

## Reading and writing files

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

owned struct FileReader { ... }

implement FileReader {
    fn open(path: string) -> Result<FileReader, IoError>
    fn read_at(self: *Self, position: u64, buffer: []u8) -> Result<usize, IoError>
}
implement Free for FileReader
```

`read_file` gives the whole contents of a file, and the caller frees them with `free_slice`. `write_file` creates the file, or replaces its contents. The folder must exist.

A `FileReader` reads parts of a large file. `read_at` fills `buffer` with the bytes from `position`, and gives their number. The number is smaller than the buffer only if the file ends before. Only one thread at a time can use a `FileReader`:

```
var file = FileReader.open("sounds.pack")?
defer file.free()
var header: [16]u8 = uninit
let count = file.read_at(0, header[..])?
```

| `IoError` | Meaning |
| --- | --- |
| `NotFound` | the file or folder does not exist |
| `AccessDenied` | the system does not allow it |
| `NotATerminal`, `InputEnded` | only for the [terminal](terminal.md) |
| `Other(code)` | any other failure, with the error code of the operating system |

## Asking, creating, and deleting

```
fn file_exists(path: string) -> bool
fn folder_exists(path: string) -> bool
fn delete_file(path: string) -> Result<(), IoError>
fn create_folder(path: string) -> Result<(), IoError>
fn delete_folder(path: string) -> Result<(), IoError>
```

`file_exists` is false for a folder, and `folder_exists` is false for a file. Both follow links, and are also false if the program cannot find out. A file can disappear right after the question, so a program that wants to read a file opens it and handles `NotFound`.

`create_folder` also creates the folders around it, and does nothing if the folder exists. `delete_folder` deletes only an empty folder, so that a wrong path cannot delete much.

## Moving and replacing files

```
fn move_file(from: string, to: string) -> Result<(), IoError>
fn replace_file(path: string, bytes: []const u8) -> Result<(), IoError>
```

`move_file` gives a file a new name, which can be in another folder. **It replaces an existing file at `to`.** If it fails, both files stay as they were. The folder of `to` must exist.

It fails if `to` is on another disk, because it never copies the contents. It also fails if one of the two paths is a folder. On Windows, it can fail with `AccessDenied` while a program has one of the files open. `read_file` does not cause this on a disk with NTFS.

`write_file` empties an existing file before it writes the new contents. If the program is stopped at that moment, or the disk is full, both the old and the new contents are lost. For a file that matters, use `replace_file`:

```
replace_file("saved_game.txt", text.bytes())?
```

It writes a second file in the same folder, and then moves it to the place of the first one. `saved_game.txt` then has either the old contents or the new ones, even if the program is stopped, and another program that reads it at the same time never finds a part of them. If several programs replace the file at once, the last one wins.

- If the program is stopped, the second file can stay behind. Its name is the one of the first file with a number and `.new`.
- On Windows, opening the file can very rarely fail while it is replaced, with `NotFound` or `AccessDenied`. This usually lasts less than a millisecond. A program that knows that the file exists has to try again. `replace_file` itself waits up to 0.13 seconds if another program is in the way.
- This does not protect against a power failure, because the system can write the new contents to the disk later than the new name.

## Information about a file

```
struct FileInfo { size: u64, changed: i64 }
implement Equal for FileInfo

fn file_info(path: string) -> Result<FileInfo, IoError>
```

`size` is in bytes. `changed` is the time of the last change, in nanoseconds since the start of 1970 in UTC, so `changed / 1000000000` compares with [`unix_time`](time.md). `file_info` follows links, and fails for a folder.

If both numbers are the same as before, the file has probably not changed, and a program can skip reading it. This is not certain: many disks store the time less exactly, and a program can set it to any value.

## Locks

```
owned struct FileLock { ... }

implement FileLock {
    fn acquire(path: string) -> Result<FileLock, IoError>
    fn try_acquire(path: string) -> Result<?FileLock, IoError>
}
implement Free for FileLock
```

A `FileLock` is a lock that only one program at a time can hold. The file at `path` stands for whatever the lock protects. It is created if it does not exist, and stays when the lock is freed:

```
let lock = FileLock.acquire("cache/lock")?
defer lock.free()
update_cache("cache")?
```

`acquire` waits until nobody else holds the lock. `try_acquire` does not wait, and gives `.None` if somebody does. The system frees the lock when the program ends, also after a crash. Two threads of a program exclude each other too, but a thread that acquires a lock that it already holds waits forever. For threads alone, a [`Mutex`](threads.md#mutex) is much faster.

The lock does not stop a program that ignores it. Use a file that has no other purpose, because Windows does not let other programs read the first byte of a locked file. On a network drive, a lock may not work between computers.

## Folders

```
struct FolderEntry {
    name: string
    is_folder: bool
    is_link: bool
}
struct FolderEntries { ... }

implement Free for FolderEntries
implement FolderEntries {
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

## Paths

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

`/` separates names on every platform, and `\` also does on Windows. `is_full_path` tells whether a path starts at the root of the file system, so that it does not depend on the current folder. These functions only look at the text, and never at the disk.

`join_paths` puts a separator between the two parts where one is needed. If `path` is a full path, the result is `path`. `full_path` starts at the current folder and removes `.` and `..`, without following links. The file does not have to exist. `full_path(".")` is the current folder. `temp_folder` is the folder of the system for files that are needed only for a short time.

The caller frees the text of these three functions with `free_slice(path.bytes())`.
