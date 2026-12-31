# fast_text

Fast parts for libraries that read and write text formats, written in CatLang. [`json`](../json), [`toml`](../toml), and [`base`](../base) use them.

**Most of these functions work on pointers, and check nothing.** The caller makes sure that there is enough memory. A reader can do this with a copy of the text that has eight more zero bytes at its end.

| Function | Effect |
| --- | --- |
| `load(p)`, `store(p, word)` | read and write eight bytes as a `u64`, at any address. The lowest byte comes first |
| `load_short(p, size)` | reads one to seven bytes, with zero bytes above them |
| `require_little_endian()` | stops the program on a platform where the highest byte of a number comes first. A library that uses these functions calls it once, before anything else |
| `copy_bytes(to, from, size)` | copies bytes that do not overlap |
| `text_from(p, size)` | the `string` in some bytes, which have to be valid UTF-8 |
| `mark_byte(word, b)` | marks the bytes of a word that are equal to `b` |
| `mark_below_space(word)` | marks the control characters below a space |
| `first_mark(marks)` | the index of the first byte with a mark. Only this one is exact |
| `find_invalid_utf8(bytes)` | the place of the first character that is not valid, or `.None` |
| `write_utf8(p, code)` | writes a code point, and gives the place after it |
| `to_double(digits, exponent)` | the `f64` that is nearest to digits * 10^exponent, or `.None` in the rare cases that need a slower method |
| `shortest(value)` | the shortest digits that lead back to an `f32` or `f64`, as a `Decimal` |

Marks can be combined, so this finds the end of a string, eight bytes at a time:

```
let marks = mark_byte(load(p), 34) | mark_byte(load(p), 92) | mark_below_space(load(p))
if marks != 0 { p = p.offset(first_mark(marks)) }
```

`to_double` uses the algorithm of Eisel and Lemire, and `shortest` uses Schubfach. Their powers of ten are in `src/powers.cat`, which `python tools/make_powers.py` writes.
