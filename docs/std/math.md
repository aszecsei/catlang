# Math Functions

The mathematical functions are methods of the numeric types, and `min`, `max`, and `clamp` work with everything that can be compared. Vectors, matrices, and colors are in the separate [math library](../math.md).

```
import std.{clamp, lerp, max, print}

fn main() {
    print(2.0.sqrt())
    print(180.0.to_radians().cos())
    print(max(3, 7))
    print(clamp(120, 0, 100))
    print(lerp(10.0, 20.0, 0.25))
}
```

```text
1.4142135
-1.0
7
100
12.5
```

## Functions of numbers

These are methods of `f32` and `f64`, as in `x.sqrt()`:

| Functions | Purpose |
| --- | --- |
| `sqrt`, `cbrt`, `x.pow(y)` | roots and powers |
| `exp`, `ln`, `log2`, `log10` | the exponential function, and logarithms |
| `sin`, `cos`, `tan`, `asin`, `acos`, `atan` | trigonometry |
| `y.atan2(x)` | the angle of the point (`x`, `y`) |
| `to_radians`, `to_degrees` | conversion of angles |
| `floor`, `ceil`, `trunc`, `round` | rounding: down, up, toward zero, and to the nearest whole number |
| `abs` | the value without its sign |

Angles are always in radians. `round` rounds a half away from zero, so `(2.5).round()` is `3.0` and `(-2.5).round()` is `-3.0`.

The signed integers have `abs` too. The smallest value of a type has no positive equivalent, so its `abs` [overflows](../spec.md#integer-overflow).

[Constants](../spec.md#numeric-types) such as `f32.PI` are part of the language.

## Comparing and blending

```
fn min<T: Comparable>(a: T, b: T) -> T
fn max<T: Comparable>(a: T, b: T) -> T
fn clamp<T: Comparable>(value: T, low: T, high: T) -> T

fn lerp(a: f32, b: f32, t: f32) -> f32
fn lerp(a: f64, b: f64, t: f64) -> f64
```

`min` and `max` give the smaller and the larger value, and `a` if both are equal. `clamp` gives `low` if the value is less than `low`, `high` if it is greater than `high`, and otherwise the value itself. `low` must not be greater than `high`, which is not checked.

`lerp` gives `a` when `t` is 0, and `b` when `t` is 1. It does not limit `t` to that range.

## OrderedFloat

`OrderedFloat<T>` holds an `f32` or an `f64`, and implements `Equal`, `Comparable`, `Hash`, and `Display`. It is written as `OrderedFloat { value: 1.5 }`, and `value` gives the number back. It can therefore be a key of a `HashMap`. NaN is equal to itself and comes after every other value, and `0.0` is equal to `-0.0`.
