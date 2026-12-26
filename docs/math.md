# CatLang Math Library

The library `math` contains the types that games use to describe space and color: vectors, matrices, quaternions, and colors. It is provided with the language, but it is separate from the [standard library](std.md). Game libraries can share these types, and programs that do not need them do not depend on them.

This document is a draft. Every part of it can still change. Functions are shown without their bodies.

## Vectors

```
@layout(c) struct Vec2<T> { x: T, y: T }
@layout(c) struct Vec3<T> { x: T, y: T, z: T }
@layout(c) struct Vec4<T> { x: T, y: T, z: T, w: T }
```

The type parameter is the type of the components. The common cases have short names:

| Components | Names |
| --- | --- |
| `f32` | `Vec2f` `Vec3f` `Vec4f` |
| `i32` | `Vec2i` `Vec3i` `Vec4i` |

These are [aliases](spec.md#type-aliases), so a `Vec2f` is a `Vec2<f32>`. Other types of number have no short name. For example, a large world can use `Vec3<f64>` for its positions.

The type of the components can usually be left out:

```
import math.{Vec2, Vec2f}

let position = Vec2 { x: 1.5, y: 2.0 }  // a Vec2<f32>
let tile = Vec2 { x: 3, y: 4 }          // a Vec2<i32>
let speed: Vec2f = Vec2 { x: 3.0, y: 4.0 }
```

A vector has the same layout as a C struct with the same fields, so it can be passed to a [C function](spec.md#the-c-interface).

### Operators

Here `a` and `b` are vectors of the same type, and `k` is a number of the type of their components:

| Expression | Result |
| --- | --- |
| `a + b` `a - b` | adds or subtracts each component |
| `a * b` `a / b` | multiplies or divides each component |
| `a * k` `k * a` `a / k` | multiplies or divides each component by `k` |
| `-a` | changes the sign of each component |

```
let size = Vec2 { x: 4.0, y: 3.0 }
let stretch = Vec2 { x: 2.0, y: 1.0 }

size * stretch     // Vec2 { x: 8.0, y: 3.0 }
size * 0.5         // Vec2 { x: 2.0, y: 1.5 }
size.dot(stretch)  // 11.0
```

The dot product is the method `dot`. It adds the products of the components, so its result is a number.

Each component follows the rules for [its type of number](spec.md#numeric-types). For example, a division of integers drops the fraction, and `-a` needs a type with negative numbers.

### Functions

Functions whose result needs a floating-point type, such as the length of a vector, exist only for vectors of `f32` and `f64`.

## Rationale

### One generic type for each size

A game uses vectors of floating-point numbers for positions, and vectors of integers for tiles and pixels. With one generic type, each operation is written once, and a function can accept vectors of every type of number. The short names keep the common cases easy to write. The cost is that error messages are longer, and that functions such as the length need a requirement on the type of the components.

### `*` works on each component

Scaling by a different amount in each direction is common in games, and shader languages such as GLSL and HLSL give `*` this meaning. All four operators then follow one rule. The cost is that a reader can expect a dot product. The types usually show this mistake, because a dot product is a number and not a vector.
