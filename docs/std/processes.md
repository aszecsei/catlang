# Programs and Their Environment

These functions give a program its arguments and environment variables, start other programs, and end this one.

```
import std.{args, print}

fn main() {
    for argument in args() { print(argument) }
}
```

After `--`, `catc run` and `purr run` pass everything on to the program, as in `catc run main.cat -- --level 3`.

## Command-line arguments

```
fn args() -> Args              // an iterator of string
fn program_path() -> string
```

`args` does not include the path of the program. `program_path` gives that path as the system reports it. The strings stay valid until the program ends.

## Environment variables

```
fn environment_variable(name: string, a: dyn Allocator = default()) -> ?string
```

The result is `.None` if there is no variable with this name. The caller frees `text.bytes()`.

## Other programs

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
