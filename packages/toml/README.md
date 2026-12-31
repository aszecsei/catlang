# toml

Reading and writing TOML 1.1, written in CatLang and made for speed.

```
import std.{print}
import toml
import toml.{Builder, FromToml, ToToml, Value}

struct Server { host: string, port: u16, nickname: ?string }

implement FromToml for Server {
    fn from_toml(value: Value) -> ?Server {
        Server {
            host: value.get<string>("host")?, port: value.get<u16>("port") ?? 80, nickname: value.get<string>("nickname")
        }
    }
}
implement ToToml for Server {
    fn to_toml(self: *const Self, out: *Builder) {
        out.begin_table()
        out.member("host", self.host)
        out.member("port", self.port)
        out.member("nickname", self.nickname)
        out.end_table()
    }
}

fn main() -> Result<(), toml.ParseError> {
    let document = toml.parse("title = 'Cats'\n\n[server]\nhost = 'cats.example'\nport = 8080\n")?
    defer document.free()

    let root = document.root()
    let server = root.get<Server>("server") ?? Server { host: "localhost", port: 80, nickname: .None }
    print(f"{root.get<string>("title") ?? "no title"}: {server.host}")

    let a: dyn Allocator = default()
    let text = toml.write(server, a)
    defer a.free_slice(text.bytes())
    print(text)
}
```

```text
Cats: cats.example
host = "cats.example"
port = 8080

```

The functions have the same names as in [`json`](../json), except that an object is a table.

## Reading

`toml.parse` takes a `string` or bytes, and gives a `Document`. The document has a copy of the text, so the text can be freed. **Every `Value`, and every string in it, dangles after `document.free()`.**

| Function of `Value` | Result |
| --- | --- |
| `value["key"]`, `value[2]` | the member or the element as a `?Value` |
| `value.get<i32>("key")` | the member as another type, or `.None` if it is missing or something else |
| `value.to<i32>()` | the value itself as another type |
| `value.elements()`, `value.members()` | iterators of the values in an array, and of the keys and values in a table |
| `value.kind()`, `value.len()` | what the value is, and how many elements or members it has |
| `value.offset()`, `value.key_offset()` | where the value and its key start in the text, in bytes |

- `value["key"]` takes one key, and compares it with one member after another. For `a.b`, use `value["a"]` and then `"b"`. To look up many keys in a large table, go through `members()` once.
- A number that does not fit gives `.None`. An integer can be read as an `f32` or `f64`, but `1.0` cannot be read as an integer.
- `Date`, `Time`, and `DateTime` are the types for dates and times. The `offset` of a `DateTime` is in minutes, and is `.None` for a local time. Digits after the nanoseconds are dropped.
- A `ParseError` says what is wrong and where, as in `line 3, column 5: the key is already defined`.
- `Position.in_text(text, value.offset())` gives the line and the column for a message about a value. It needs the original text, because the document changes its copy. A table that starts with a header or with a key such as `a.b` has the place at which the text names it first.
- The limits: an integer must fit in an `i64` or a `u64`, a floating-point number in an `f64`, and at most `MAX_DEPTH` (128) arrays and tables can be inside each other. A text can have 4 GB.

## Writing

`toml.write` gives the text of a value in memory of its own. The caller frees `text.bytes()`. The value has to write a table, because every TOML text is one.

A `Builder` writes piece by piece, without a type for the whole. `clear` keeps its memory for the next text:

```
var out = Builder.init()
defer out.free()

out.begin_table()
out.key("window")
out.begin_table()
out.member("width", 1280)
out.end_table()
out.member("title", "Cats")
out.end_table()
save(out.text())
```

```toml
title = "Cats"

[window]
width = 1280
```

- **Members can come in any order.** In TOML, `title` after `[window]` would belong to the window, so the builder moves it before the header.
- A table gets a header `[a]`, and an array of tables gets a header `[[a]]` for each one. `begin_inline_table` and `begin_inline_array` write `{ x = 1 }` and `[{ x = 1 }]` in one line instead. An array that mixes tables with other values has to be inline.
- TOML has no null. A member that is `.None` is left out, and `skip` does the same after `key`. An array cannot have a `.None`.
- A `Value` can be written too. Its inline tables stay inline, but comments, the form of numbers and strings, and keys with dots are lost.
- `print(value)` shows any `Value` in one line.

## Speed

A program in `catlang-experiments` measured files, before the package was copied into this repository and got the places of values. These are megabytes per second on one computer with Windows. The crate `toml` 1.2.3 of Rust, reading into a `toml::Table` and writing it with `to_string`, is there for comparison:

| File | `parse` | with an arena | Rust | `Builder` | Rust |
| --- | --- | --- | --- | --- | --- |
| a `Cargo.lock` with 240 KB | 2160 | 2150 | 100 | 1740 | 670 |
| a list of files and hashes, 415 KB | 2900 | 2920 | 125 | 2500 | 730 |
| settings of 4000 servers, with all kinds of values, 1.2 MB | 380 | 530 | 30 | 720 | 220 |
| `canada.json` as TOML (floating-point numbers), 2.2 MB | 480 | 680 | 50 | 470 | 200 |

A program that parses often can use one `GrowingArena`, and call `reset` instead of `document.free()`.

How it works:

- All values are in one array of nodes with 40 bytes. A header can go back to an earlier table, so each node has the distance to the next one in the same table or array.
- Escape sequences and the `_` in numbers are removed in the copy of the text, so strings need no memory of their own.
- The copy ends with zero bytes, where every loop stops. The parser therefore never compares a position with the end.
- Strings and comments are read eight bytes at a time.
- To find keys that are defined twice, small tables compare all keys. The members of tables with more than 8 are in one hash table, which is freed after parsing.
- The conversions of floating-point numbers and the check of UTF-8 come from [`fast_text`](../fast_text).

## Tests

`purr test` runs the tests of this package. The parser also gave the right result for all files for TOML 1.1 in [`toml-test`](https://github.com/toml-lang/toml-test), which are not in this repository.
