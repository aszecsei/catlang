# Text

`std` adds functions to `string` and to the numeric types, and provides `StringBuilder` for building text. The type `string`, its characters, and formatted literals are [part of the language](../spec.md#strings).

```
import std.{print}

fn main() {
    let line = "  health = 42 "
    var parts = line.trim().split('=')
    let name = (parts.next() ?? "").trim()
    let value = i32.parse((parts.next() ?? "").trim())
    print(f"{name}: {value ?? 0}")
}
```

```text
health: 42
```

## Splitting and converting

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
- `string.from_utf8` gives the text in some bytes without copying them, or `.None` if they are not valid UTF-8.

## Parsing numbers

Every numeric type has `parse`. The whole text must be a decimal number, without spaces, a `+` in front, or `_` between digits. A number with a decimal point needs digits on both sides of it, and can have an exponent, as in `1.5e3`. The result is `.None` for any other text, and for a number that is too large for the type.

## StringBuilder

A `string` refers to text that is stored somewhere else. A `StringBuilder` owns its memory, and builds text piece by piece:

```
struct StringBuilder { ... }

implement Free for StringBuilder
implement StringBuilder {
    fn init(a: dyn Allocator = default()) -> StringBuilder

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
