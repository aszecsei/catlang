# RFC 0003: Const Expressions

**Status:** Accepted

`const` before an expression computes its value during compilation. The value can decide which code belongs to the program:

```catlang
fn load_levels() {
    if const !is_platform("gba") { load_from("levels.txt") } else { load_built_in() }
}
```

## Problem

If the condition of an `if` is [known](../spec.md#known-conditions), the branch that never runs is not part of the program. Only literals, fixed global variables, and operators are known. This function does the same as the one above, but it is an error for a platform without an operating system, because its condition calls a function:

```
import std.{read_file}
import std.platform.{is_platform}

fn load_levels() {
    if !is_platform("gba") { _ = read_file("levels.txt") }
}
```

The compiler can compute this condition, but it does not use the result. The rule is strict on purpose: otherwise a small change to a function could decide whether a program needs a library, and nothing at the `if` would show it.

The solution today is a global variable:

```
let HAS_FILES = !is_platform("gba")

fn load_levels() {
    if HAS_FILES { _ = read_file("levels.txt") }
}
```

It works, but a programmer has to know the rule to find it. It also needs a name in the whole module for a value that one line uses.

## Proposal

### Meaning

`const e` means the same as the name of a fixed global variable whose starting value is `e`. These two functions are equal:

```catlang
let TABLE = build_table()
fn first(i: usize) -> f32 { TABLE[i] }

fn second(i: usize) -> f32 { (const build_table())[i] }
```

The rules for [global variables](../spec.md#global-variables) and for [evaluation during compilation](../spec.md#compile-time-evaluation) therefore apply:

- `e` can call every function that is possible during compilation. The functions need no marker.
- `e` cannot use parameters, `self`, or local variables of the function around it. A block in `e` can declare its own.
- `return`, `break`, `continue`, and `?` cannot leave `e`.
- A value that cannot be computed is an error at the `const`. The program never computes it later instead.
- The value is computed even if the program does not use the code around it, and also in a branch that is left out. Whether a program has a mistake does not depend on what it uses.
- The result is a fixed place that exists as long as the program runs. `&const e` is a `*const T` to it, and reading an element does not copy the whole value. An owned value cannot be moved out of it.
- The type that the code around it expects also applies to `e`, so `let x: u8 = const 3` works.

```catlang
fn area(size: i32) -> i32 {
    let a = const size * 2          // error: `size` is a parameter
    let b = const read_file("a")    // error: this calls a C function
    let c = const { let n = 3; n * n }
    c
}
```

### Known conditions

A condition is known if it consists only of literals, fixed global variables, `const` expressions, and operators. Nothing else changes, so a call without `const` is still not known:

```catlang
if const has_feature("sound") && is_ready { start_sound() }
```

If `has_feature("sound")` is `false`, `start_sound` is not part of the program because of this line. Otherwise, `is_ready` decides while the program runs. As before, the compiler checks both branches. [`@only`](../spec.md#declarations-for-some-platforms) is still the way to leave out code that does not compile.

### Syntax

`const` is a unary operator with the same precedence as `!` and `-`:

```ebnf
unary = ('-' / '!' / '~' / '*' / '&' / 'const') unary / postfix
```

| Code | Meaning |
| --- | --- |
| `const a() && b` | `(const a()) && b` |
| `const a() + b` | `(const a()) + b` |
| `const a().b[0]` | `const (a().b[0])` |
| `const !a()` | `const (!a())` |

`const` is a keyword already, so no program has to rename anything. Until now, it appears only in types, and no expression begins with it. Both are possible only after a `<`, where the compiler already tries type arguments first. Every program therefore keeps its meaning.

### Where it is not possible

- **With type parameters, in the first version.** `const size_of<T>()` is an error, as is `Self` in a generic block or in an interface. [Type parameters](#type-parameters) describes the second version.
- **In the condition of `@only`.** These conditions are computed before the compiler knows the functions of the program.
- **In a pattern.** A pattern can already contain a constant of another module.

Where a value is computed during compilation anyway, such as the length of an array, `const` is allowed and changes nothing.

### Type parameters

A later version allows type parameters in `e`, so that a generic function can choose another algorithm for large values:

```catlang
fn sort<T: Comparable>(items: []T) {
    if const size_of<T>() > 16 { sort_by_moving_pointers(items) } else { sort_in_place(items) }
}
```

Each copy of the function has its own value, which is computed for every copy that the program uses. This is the one difference from a global variable, which cannot depend on a type parameter. In a function with `@shared`, it stays an error, because one body serves all type arguments.

This is a separate step, because the first version is useful without it. Allowing it later changes no program that compiles before.

### The message about a missing operating system

If a call needs an operating system and the platform has none, the message suggests `const`, if that would leave the call out:

```text
error: `read_file` needs an operating system, and the platform `gba` has none. Write `if const !is_platform("gba")` to leave out this call
```

The compiler suggests it only if it can compute the condition of an `if` around the call, and the call is in the branch that never runs.

## Costs

- `const` has two meanings. In a type, it says that something cannot be changed there. Before an expression, it says when the value is computed. `let p: *const u8 = const first_byte()` contains both.
- There are two ways to write a constant. A global variable is better for a value that has a meaning of its own, or that is used more than once.
- A change to a function can decide whether a program needs a library. This is already possible through a global variable, and here the `const` shows it at the condition.
- Large values make the program larger, and long computations make compiling slower, without a declaration that stands out.

## Alternatives

- **Changing nothing.** The global variable works. A better message could suggest it, but the shorter form would still be the one that people write first.
- **Treating `is_platform` as known.** The most common case would work without new syntax. It would be an exception for one function, and the functions of a program would still not work.
- **Treating every condition as known that the compiler can compute.** This needs no syntax either. The `if` would not show that it decides about a library, and a change somewhere else could undo it without an error.
- **An annotation for functions, as `constexpr` in C++.** It would [spread to every function that they call](../spec.md#compile-time-evaluation-without-a-marker). What matters is that a certain use is computed during compilation, and not that a function can be.
- **`if const` as a form of its own.** It would cover conditions, but not tables and other values, and it could not be combined with `&&`.
- **Only `const { ... }` with a block, as in Rust.** It shows clearly where the expression ends, but `if const { is_platform("gba") } { ... }` is hard to read. The proposal allows a block for longer computations.
- **Another word or a symbol.** `comptime` in Zig has only one meaning, but it is longer and a new keyword. A symbol such as `#` is short, but it explains nothing and is hard to search for.
