# RFC 0011: Big and Fixed-Point Numbers

**Status:** Draft

Two new modules of `std` add kinds of numbers that the language does not have. `std.fixed` has numbers with a fraction that are stored in an integer. `std.bignum` has integers of any size:

```
import std.bignum.{BigInt}
import std.fixed.{F16, Fixed}

type Fix = Fixed<i32, F16>
let GRAVITY = Fix.from_float(0.15)

fn fall(speed: Fix) -> Fix { speed + GRAVITY }

fn factorial(n: u32) -> BigInt {
    var result = BigInt.from_i64(1)
    for i in 2..=n { result.mul(i) }
    result
}
```

The language does not change.

## Problem

**Fractions without floating point.** The Game Boy Advance, one of the [platforms](0002-platforms.md) of the examples, has no hardware for floating-point numbers. Games for it store positions and speeds in integers, and shift them by hand. Nothing then stops a program from adding a number with 8 bits of fraction to one with 16, or from forgetting the shift after a multiplication. Games that run the same simulation on several computers have a related problem: functions such as `sin` come from the C library, so their results can differ between platforms.

**Integers with more than 64 bits.** Exact scores in idle games, exact fractions, and many puzzles need them. An overflow [wraps](../spec.md#integer-overflow), so a program with a `u64` that is too small continues with a wrong number.

## Proposal

The two types look different on purpose. A `Fixed` is a small value that is copied like an `i32`, so it has operators. A `BigInt` owns memory, so it follows the conventions of `List`: it takes an allocator, implements `Free`, and has functions that change it.

Both are modules of their own, like `std.crypto`, so names such as `F16` are not part of `import std.{...}`.

### Fixed

```catlang
struct Fixed<T, F> { private raw: T }

interface Fraction { fn bits() -> u32 }
struct F4 {}
struct F8 {}
struct F12 {}
struct F16 {}
struct F24 {}
struct F32 {}
```

`T` is the integer that stores the number: `i16`, `i32`, or `i64`. Only these three implement the interface `FixedInteger`, which generic code can require. `F` says how many of its bits are the fraction. A type parameter cannot be a number, so each count is a type that implements `Fraction`. A program can add its own:

```
struct F10 {}
implement Fraction for F10 { fn bits() -> u32 { 10 } }
```

The fraction has from 1 to 32 bits, and at least two bits fewer than `T`, so that 1 can be represented. Creating a number with any other format stops the program.

There are no names for complete formats, because no format suits most programs. A game declares its own, as in `type Fix = Fixed<i32, F16>`.

#### Creating and converting

```
implement<T: FixedInteger, F: Fraction> Fixed<T, F> {
    fn from_integer(value: T) -> Self
    fn from_float(value: f64) -> Self
    fn from_raw(raw: T) -> Self
    fn parse(text: string) -> ?Self

    fn to_integer(self) -> T
    fn to_f32(self) -> f32
    fn to_f64(self) -> f64
    fn raw(self) -> T
    fn to_fixed<U: FixedInteger, G: Fraction>(self) -> Fixed<U, G>

    fn largest() -> Self
    fn smallest() -> Self
    fn step() -> Self
    fn pi() -> Self
}
```

- `from_float` gives the nearest number. An `f32` works too, because it converts to an `f64`.
- `from_integer`, `from_float`, and `to_fixed` stop the program if the number does not fit, like `as!`. `parse` gives `.None`, and accepts the same texts as `f64.parse`.
- `to_integer` drops the fraction, like a [cast](../spec.md#conversions).
- `to_fixed` changes the format. The context can decide it, as in `let precise: Fixed<i64, F32> = x.to_fixed()`.
- `raw` and `from_raw` give access to the integer, for hardware registers, files, and random numbers: `Fix.from_raw(rng.range(low.raw()..high.raw()))`.
- `step` is the difference between two neighboring numbers.

`from_float` uses only operators, so it can run during compilation. A constant then needs no floating-point code in the program, and one that does not fit is a compile error:

```
let GRAVITY = Fix.from_float(0.15)
speed = speed * const Fix.from_float(0.9)
let far = const Fix.from_float(40000.0)  // error: with F16, the largest number is less than 32768
```

#### Operators

Here `a` and `b` have the same `Fixed` type, and `n` is an integer of the type `T`:

| Expression | Result |
| --- | --- |
| `a + b` `a - b` `-a` `a % b` | exact |
| `a * b` `a / b` | rounded toward zero |
| `a * n` `n * a` | exact, and faster than a multiplication by a `Fixed` |
| `a / n` | rounded toward zero |

- Everything else is a compile error. Two formats cannot be mixed. `a + 1` is an error, because it could mean the number 1 or one step. `a * 0.5` is an error, because it would hide floating-point code.
- `a * b` and `a / b` use an integer with twice as many bits in between, so only the result has to fit.
- An overflow behaves as for integers: it wraps, and stops the program with `--check-overflow`.
- A division by zero stops the program.

**Rounding toward zero** is what the division of integers does. It also lets things come to rest. If `speed = speed * friction` rounded down, as a plain shift does, a negative speed would never reach 0. With `F16` and a friction of 0.9, it stays at -9 steps, while a positive one reaches 0. Rounding to the nearest number stops at 4 steps in both directions. The cost is about three more instructions for each multiplication.

#### Functions

| Function | Result |
| --- | --- |
| `x.floor()` `x.ceil()` `x.round()` `x.trunc()` | a whole number, rounded as for an [`f32`](../std/math.md#functions-of-numbers) |
| `x.abs()` | the number without its sign |
| `x.sqrt()` | the root, rounded down. A negative number stops the program |
| `x.sin()` `x.cos()` `y.atan2(x)` | trigonometry, with angles in radians |

These functions use only integers, so they give the same result on every platform. `min`, `max`, and `clamp` work through `Comparable`.

`Fixed` implements `Equal`, `Comparable`, `Hash`, `Default`, and `Display`. `Display` writes the shortest decimal number that `parse` turns into the same value, as for floating-point numbers. `Fix.from_float(3.15)` therefore shows `3.15`, although the exact value is 3.149993896484375.

A [format](../spec.md#formatted-literals) such as `:.2` works only for floating-point numbers, so a program writes `f"{x.to_f64():.2}"`.

#### Vectors

The operators of `Vec2<Fix>` already work, because they only need the operators of the components. `math` implements its interface `Number` for `Fixed`, which adds `dot`, `length_squared`, and the conversions. `Signed` and `Float` can follow, and add `length` and `normalize`.

### BigInt

```catlang
struct BigInt { private limbs: List<u32>, private is_negative: bool, private allocator: dyn Allocator }
implement Free for BigInt
```

#### Creating and converting

```
implement BigInt {
    fn init(a: dyn Allocator = default()) -> BigInt
    fn from_i64(value: i64, a: dyn Allocator = default()) -> BigInt
    fn from_u64(value: u64, a: dyn Allocator = default()) -> BigInt
    fn parse(text: string, a: dyn Allocator = default()) -> ?BigInt
    fn parse_base(text: string, base: u32, a: dyn Allocator = default()) -> ?BigInt
    fn copy(self: *const Self, a: dyn Allocator = default()) -> BigInt

    fn set(self: *Self, value: i64)
    fn set(self: *Self, value: *const BigInt)

    fn to_i64(self: *const Self) -> ?i64
    fn to_u64(self: *const Self) -> ?u64
    fn to_f64(self: *const Self) -> f64
    fn to_base(self: *const Self, base: u32, a: dyn Allocator = default()) -> string
}
```

- `init` gives 0.
- `parse` accepts the same texts as `i64.parse`, but of any length. `parse_base` accepts bases from 2 to 36, with small and capital letters. `to_base` writes small ones.
- `set` replaces the value and keeps the memory.
- `to_i64` and `to_u64` give `.None` if the number does not fit. `to_f64` gives the nearest `f64`, or infinity.

As with a `List`, `let y = x` does not copy the digits. Use `copy` for a second number, and [`Owned<BigInt>`](../std/memory.md#owned) to let the compiler check that a number is freed once.

A `BigInt` cannot be a global constant, because allocating is not possible during compilation.

#### Arithmetic

These functions change the number that they are called on:

```
implement BigInt {
    fn add(self: *Self, other: *const BigInt)
    fn sub(self: *Self, other: *const BigInt)
    fn mul(self: *Self, other: *const BigInt)
    fn div(self: *Self, divisor: *const BigInt)
    fn rem(self: *Self, divisor: *const BigInt)
    fn div_rem(self: *Self, divisor: *const BigInt) -> BigInt

    fn add(self: *Self, other: i64)
    fn sub(self: *Self, other: i64)
    fn mul(self: *Self, other: i64)
    fn div(self: *Self, divisor: i64)
    fn rem(self: *Self, divisor: i64)
    fn div_rem(self: *Self, divisor: i64) -> i64

    fn neg(self: *Self)
    fn abs(self: *Self)
    fn pow(self: *Self, exponent: u32)
    fn pow_mod(self: *Self, exponent: *const BigInt, modulus: *const BigInt)
    fn sqrt(self: *Self)
    fn gcd(self: *Self, other: *const BigInt)
    fn shift_left(self: *Self, count: usize)
    fn shift_right(self: *Self, count: usize)
}
```

- Both arguments can be the same number: `x.mul(&x)` squares it.
- A division rounds toward zero, and a remainder has the sign of the dividend, as for integers. A division by zero stops the program.
- `div_rem` leaves the quotient in `self` and returns the remainder. The caller frees a remainder that is a `BigInt`.
- `pow_mod` gives a number from 0 to `modulus - 1`, also for a negative base. The exponent must not be negative, and the modulus must be positive.
- `sqrt` rounds down, and stops the program for a negative number. `gcd` is never negative.
- `shift_right` rounds down, as `>>` does.

New memory comes from the allocator of `self`, also for intermediate results. An `Arena` therefore fills up during a long calculation. If there is no memory, the program stops, as for a `List`.

#### Questions about a number

```
implement BigInt {
    fn is_zero(self: *const Self) -> bool
    fn is_negative(self: *const Self) -> bool
    fn bit_length(self: *const Self) -> usize
    fn bit(self: *const Self, index: usize) -> bool
}
```

`bit_length` is the number of bits without the sign, and 0 for the number 0. `bit` ignores the sign too.

`BigInt` implements `Equal`, `Comparable`, `Hash`, and `Display`, so `a == b` and `a < b` work, and it can be a key of a `HashMap`. It does not implement `Default`, because `default()` would hide which allocator it uses. `Display` needs intermediate memory from the allocator of the number, and takes a time that grows with the square of its length.

#### An example

```
import std.{print}
import std.bignum.{BigInt}

fn digit_sum(number: *const BigInt) -> i64 {
    var rest = number.copy()
    defer rest.free()
    var sum: i64 = 0
    while !rest.is_zero() { sum += rest.div_rem(10) }
    sum
}

fn main() {
    var x = BigInt.from_i64(2)
    defer x.free()
    x.pow(1000)
    print(digit_sum(&x))  // 1366
}
```

### Left out

- **Cryptography.** The time of a `BigInt` function depends on the number, which can reveal a secret. The documentation has to say so.
- **Bits of big numbers.** `|`, `&`, and `^` need a rule for negative numbers, and a program that wants a set of bits needs another type.
- **Unsigned `Fixed` numbers, and saturation.** Both can be added without changing anything here.
- **Big fractions and big decimal numbers.** They can build on `BigInt`.

### Order of work

1. `Fixed` with its operators, conversions, `parse`, and `Display`, for all three integers.
2. `sqrt`, the rounding functions, and `Number` in `math`.
3. `BigInt` without `pow_mod`, `gcd`, and `sqrt`, then these.
4. The trigonometric functions of `Fixed`, after the open question below.

The two modules do not depend on each other.

## Costs

- A formula with a `BigInt` takes one line for each step, and is harder to read than with operators.
- `x.add(&y)` changes `x`, while `add` of the interface `Add` returns the sum. The compiler finds most mix-ups, because the function returns nothing.
- `Fixed<i32, F16>` is long in error messages, which show the meaning of an alias and not its name.
- A `Fixed` is aligned left in `f"{x:8}"`, because only the built-in numbers are aligned right.
- `Fixed<i64, F>` multiplies and divides in several steps, because there is no integer with 128 bits.

## Alternatives

- **Operators for `BigInt`.** In `a * b + c`, nothing would free the product, and the [style guide](../spec.md#operators-1) rules out operators that allocate. They would only be correct with an arena.
- **Functions that return a new `BigInt`.** Each step would need a name and a `defer`, and a loop would allocate in every round. `copy` followed by a change does the same where a new number is wanted.
- **An owned `BigInt`.** The compiler would find a forgotten `free`. But a `List` cannot hold owned values before [RFC 0007](0007-owned-type-arguments.md), and no other container of `std` is owned.
- **Integers with 128 and 256 bits.** They need no memory and could have operators, but they only move the limit. They are a possible later addition.
- **One type for each format, such as `Fixed16`.** The names are shorter, but every function would exist several times, and a program could not add a format.
- **Numbers as type arguments, as in `Fixed<i32, 16>`.** This is the better notation, but a large change to the language for one type. If the language gets it, `F16` can become an alias.
- **A library outside of `std`.** Neither module needs special abilities. But `math` can only support `Fixed` if it knows the type, and libraries can only exchange such numbers if they share one.
- **Changing nothing.** Programs keep shifting by hand, and use C libraries for big integers.

## Open questions

- How exact are `sin`, `cos`, and `atan2`? The results can never change once games rely on them, so the algorithm has to be chosen before the first version.
- Should `Fixed` numbers be aligned right in formatted literals? This needs a public interface instead of the internal one of the compiler.
