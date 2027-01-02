# base

What every part of the CatLang compiler needs. This package knows nothing about CatLang: a declaration, a file, or a type of the language belongs in a package above it.

| Name | What it is |
| --- | --- |
| `IdList<K, T>`, `Id<K>` | a list whose indexes have a type, so that an index of one list cannot be used for another |
| `Interner`, `Name` | gives equal texts the same small number. Several threads can use it at the same time |
| `Table<K, V>` | a hash table in which many threads can search without a lock while one adds something |
| `BigInt` | an integer of any size |
| `parse_f64(text)`, `parse_f32(text)` | the nearest number, on every platform, or `.None` if the text is not a number or the number is too large |
| `bits_of(value)`, `float_of(bits)` | the bits of an `f64`, and the reverse |
| `Fingerprint`, `fingerprint_of(bytes)`, `Fingerprinter` | a hash with 128 bits, which stays the same between runs and platforms |
| `Encoder`, `Decoder` | write values as bytes, and read them again |
| `seal(encoder)`, `unseal(bytes)`, `crc32(bytes)` | add a checksum to the bytes, and check it |

- **A `Name` has a meaning only in one run**, because its number depends on the order in which the texts came. Write the text to a file, not the number.
- A `Decoder` gives `.None` for bytes that no `Encoder` wrote, and never reads outside of them. `is_complete()` tells at the end whether everything fit.
- The `Fingerprint` finds changes, but does not protect against somebody who looks for two texts with the same one.
- Each function of `BigInt` that gives a new number takes an allocator. With an arena, nothing has to be freed. Numbers with up to 64 bits need no memory.
- `parse_f64` and `parse_f32` read literals as CatLang writes them, with a `_` between two digits. The sign can only be a `-`.

`fast_text` decides almost all floats, and `floats.cat` calculates the others exactly. The files in `tests/data` have the results for numbers that are hard to round, and for calculations with large integers. `python tools/make_test_data.py` writes them, with the exact numbers of Python.
