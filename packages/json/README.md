# json

Reading and writing JSON, written in CatLang and made for speed.

```
import json
import json.{Builder, FromJson, ToJson, Value}
import std.{print}

struct Item { name: string, count: i32 }

implement FromJson for Item {
    fn from_json(value: Value) -> ?Item {
        Item { name: value.get<string>("name")?, count: value.get<i32>("count") ?? 1 }
    }
}
implement ToJson for Item {
    fn to_json(self: *const Self, out: *Builder) {
        out.begin_object()
        out.member("name", self.name)
        out.member("count", self.count)
        out.end_object()
    }
}

fn main() -> Result<(), json.ParseError> {
    let document = json.parse("{\"items\": [{\"name\": \"rope\", \"count\": 3}, {\"name\": \"lamp\"}]}")?
    defer document.free()

    let a: dyn Allocator = default()
    for value in document.root()["items"]!.elements() {
        let item = value.to<Item>() ?? continue
        let text = json.write(item, a)
        defer a.free_slice(text.bytes())
        print(text)
    }
}
```

```text
{"name":"rope","count":3}
{"name":"lamp","count":1}
```

## Reading

`json.parse` takes a `string` or bytes, and gives a `Document`. The document has a copy of the text, so the text can be freed. **Every `Value`, and every string in it, dangles after `document.free()`.**

| Function of `Value` | Result |
| --- | --- |
| `value["key"]`, `value[2]` | the member or the element as a `?Value` |
| `value.get<i32>("key")` | the member as another type, or `.None` if it is missing or something else |
| `value.to<i32>()` | the value itself as another type |
| `value.elements()`, `value.members()` | iterators of the values in an array, and of the keys and values in an object |
| `value.kind()`, `value.is_null()`, `value.len()` | what the value is, and how many elements or members it has |

- `value["key"]` compares one key after another. To look up many keys in a large object, go through `members()` once.
- If an object has a key more than once, `value["key"]` gives the first one.
- A number that does not fit gives `.None`. `1.0` can be read as an integer, and `1.5` cannot.
- A `ParseError` says what is wrong and where, as in `line 3, column 5: expected a value`.
- The parser accepts exactly the JSON of RFC 8259, with three limits: a number must fit in an `f64`, half of a surrogate pair such as `"\uD83D"` is an error, and at most `MAX_DEPTH` (1024) arrays and objects can be inside each other.

## Writing

`json.write` gives the text of a value in memory of its own, and `json.write_pretty` does the same with a line for each element. The caller frees `text.bytes()`.

A `Builder` writes piece by piece, without a type for the whole. It adds the commas and the escape sequences. `clear` keeps its memory for the next text:

```
var out = Builder.init()
defer out.free()

out.begin_object()
out.member("level", 3)
out.key("scores")
out.begin_array()
for score in scores { out.value(score) }
out.end_array()
out.end_object()
send(out.text())
```

A `to_json` cannot call `out.text()` during `json.write`, which has the text in parts until its end.

Floating-point numbers get the fewest digits that lead back to the same number. JSON has no infinity and no NaN, so both become `null`.

## Speed

A program in `catlang-experiments` measured files, before the package was copied into this repository. These are megabytes per second for common test files, on one computer with Windows. `JSON.parse` and `JSON.stringify` of Node 26 are there for comparison:

| File | `parse` | with an arena | Node | `Builder` | Node |
| --- | --- | --- | --- | --- | --- |
| `twitter.json` (text) | 3080 | 3990 | 820 | 3080 | 870 |
| `canada.json` (floating-point numbers) | 970 | 1230 | 560 | 680 | 560 |
| `citm_catalog.json` (small objects) | 2590 | 4070 | 1060 | 1450 | 430 |

A large part of the time goes into getting new memory from the system. A program that parses often can use one `GrowingArena`, and call `reset` instead of `document.free()`:

```
arena.reset()
let document = json.parse(text, &arena)?
```

The `Builder` in the table keeps its memory with `clear`. `json.write` gets new memory for each text, so it is slower, and its speed varies more. A program that writes often can use one `Builder`.

How it works:

- All values are in one array of nodes with 16 bytes, in the order of the text. The node of an array or an object has the number of nodes in it, so that a loop can skip it.
- Escape sequences are replaced in the copy of the text, so strings need no memory of their own.
- The copy ends with zero bytes, where every loop stops. The parser therefore never compares a position with the end.
- Strings are read and written eight bytes at a time.
- A document is written with one loop over its nodes, without recursion. `json.write` sets full parts of the text aside, and copies them once at the end.
- Numbers use the algorithms of Eisel and Lemire (reading) and Schubfach (writing). They are in [`fast_text`](../fast_text), as is the check of UTF-8.
