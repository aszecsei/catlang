# C Types

The module `std.c` has a name for each type of C, for declarations of [C functions](../spec.md#the-c-interface).

```
import std.c

extern "C" { fn abs(x: c.int) -> c.int }
```

The size of some C types depends on the platform:

| Names | Type |
| --- | --- |
| `c.char`, `c.uchar`, `c.schar` | `u8`, `u8`, `i8` |
| `c.short`, `c.ushort` | `i16`, `u16` |
| `c.int`, `c.uint` | `i32`, `u32` |
| `c.long`, `c.ulong` | `i32` and `u32` on Windows and on platforms with 32-bit addresses, `i64` and `u64` elsewhere |
| `c.longlong`, `c.ulonglong` | `i64`, `u64` |
| `c.size_t`, `c.ptrdiff_t` | `usize`, `isize` |
| `c.uintptr_t`, `c.intptr_t` | `usize`, `isize` |
| `c.ssize_t` | `isize` |
| `c.float`, `c.double` | `f32`, `f64` |

These are [aliases](../spec.md#type-aliases), so a `c.int` is an `i32`. `c.char` is always `u8`, although C has a signed `char` on some platforms, because C strings in CatLang contain `u8`. `c.ssize_t` is from POSIX and not from standard C. Windows calls it `SSIZE_T`.
