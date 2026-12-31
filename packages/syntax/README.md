# syntax

Reads the text of a CatLang file, and gives its tree, its outline, and the mistakes in its syntax. This package knows only [the grammar](../../docs/grammar.md). What a name refers to, which type a value has, and where a file comes from belong in the packages above it.

```
import std.{print}
import syntax.{outline_of, parse_file}

fn main() {
    let file = parse_file("fn add(a: i32, b: i32) -> i32 { a + b }\nfn 3() {}")
    defer file.free()
    for item in file.tree.root().children() {
        if let name = item.name() { print(f"{item.kind()} {name.text()}") }
    }
    for mistake in file.mistakes { print(f"{mistake.position}: {mistake.message}") }

    let outline = outline_of(file.tree)
    defer outline.free()
    print(outline.tree.root().text())
}
```

```text
FunctionItem add
43: unexpected 3, expected a name
fnadd(a:i32b:i32)->i32
```

| Name | What it is |
| --- | --- |
| `read_source(bytes, a)` | the text of a file, with `\n` for every end of a line, without a byte order mark, and with `U+FFFD` for bytes that are not UTF-8. `parse_file` needs this form |
| `parse_file(text)` | gives a `ParsedFile`, with the `tree` and the `mistakes` |
| `parse_snippet(text)` | the same for a code block of the documentation, where `...` stands for code that is left out |
| `SyntaxTree` | a text and its elements. `encode` and `decode` keep it on disk, and `write_lines` shows it to people |
| `Node` | an element of a tree, with its `kind`, its `text`, and its `children` |
| `Kind` | what an element is: first all tokens, then all nodes |
| `outline_of(tree)` | gives an `Outline`, which has the declarations without what others cannot see |
| `string_value(literal, a)` | the text that a literal such as `"\u{61}\n"` stands for |
| `MAX_DEPTH` | how many levels can be inside each other. Its comment and that of `parse_file` tell how much stack this needs |

## The tree

- **Every byte of the text is in the tree**, also comments, blank space, and what the parser could not read. The texts of all tokens together are the text of the file.
- An element knows its length, but not its place. `Node` adds the lengths up while it walks. A part of a tree therefore stays the same if something before it changes.
- The elements are in one list, each one directly before those inside of it. `size` leads to the element after it.
- `Node.index_in(tree)` gives the number of an element, and `SyntaxTree.node(index)` the element with a number. Such a number is only right for this one tree.
- `all_children` gives everything, and `children` leaves out comments and blank space. The end of a line has no token of its own, even where it ends a statement.
- `a + b + c + ...` makes one level for each part. A walk with a recursion has to count them.

## Mistakes

There is always a tree. Something that cannot be read becomes a `Mistake`, and the parser continues after the next line end or `;`, so the other declarations and statements are complete. A `}` too many is a `Mistake` of its own, and the file goes on after it.

The messages are exactly those of the compiler in F#. The furthest word that any rule has reached is the place of the mistake. A rule in `parser.cat` therefore also has to mention what it did not find, even if that can be left out: `take` does this, and `skip` does not.

Only the new compiler has a limit for the depth, with the message "this is nested too deeply". The one in F# needs more and more stack instead.

## The outline

An outline must not change if only a body, a comment, or blank space changes. Everything that depends only on it then does not have to be computed again. Its `fingerprint` tells whether this is so.

It has the values of some global variables, because the condition of an `@only` can use them. These are the fixed ones that are made of nothing but the parts that [such a condition can have](../../docs/spec.md#declarations-for-some-platforms).

`origins` has the number in the tree of the file for each element of the outline, so something that was found in the outline still has a place in the file. It changes more often than the outline, and does not count for the `fingerprint`.

## Tests

- `tests/data` has a program with its tree and its outline. After a change on purpose, `catc parse program.txt --dump syntax` and `--dump outline` write them again.
- `python tools/test_syntax.py` compares the mistakes with those of the compiler in F#, for all files of the repository and for thousands of changed ones. The nightly run does this for hours. It cannot see a wrong tree without a mistake, so the shape of a tree needs a test in this package.

`python tools/make_characters.py` writes `src/character_ranges.cat`, the letters and digits of Unicode.
