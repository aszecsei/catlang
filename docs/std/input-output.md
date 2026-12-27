# Input and Output

`print` writes a line, and `read_line` reads one. For single keys, colors, and drawing on the whole screen, use the [terminal](terminal.md).

## Printing

```
fn print(value: dyn const Display)
fn print_part(value: dyn const Display)
fn print_error(value: dyn const Display)

fn stdout() -> dyn Writer
fn stderr() -> dyn Writer
```

`print` writes a value and ends the line. The value can have every type that implements `Display`, including a [formatted literal](../spec.md#formatted-literals), so printing does not allocate memory. `print_part` does not end the line. `print_error` writes a line to the error output. `stdout` and `stderr` are for code that can write to any `Writer`.

These functions ignore a failure to write, because almost no program can do anything about one. A program that must know whether its output arrived writes to a file instead.

## Reading input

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

`read_char` gives the next character. Both kinds of line end are a single `'\n'`. A terminal usually passes on the input only after the user has pressed Enter, so this function cannot react to single keys. The module [`std.terminal`](terminal.md) is for that.

A `string` and a `char` hold only valid Unicode, so both functions replace invalid bytes with `U+FFFD`. `read_input` gives everything that is left as bytes, without any change. The caller frees the result with `free_slice`.

The functions can be mixed, and each continues where the last one stopped. Several threads can use them, and each line goes to one thread. Text that was printed before is visible before the program waits, so `print_part` can ask a question.
