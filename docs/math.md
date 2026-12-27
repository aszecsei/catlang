# CatLang Math Library

The library `math` contains the types that games use to describe space and color: vectors, matrices, quaternions, and colors. It is provided with the language, but it is separate from the [standard library](std/index.md). Game libraries can share these types, and programs that do not need them do not depend on them.

The compiler provides the library, so a program only has to import it:

```
import math.{Vec2, Vec3, Mat4}
```

A program can [replace it](spec.md#finding-modules) with a module or a library of its own that is also called `math`.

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

Vectors implement these interfaces of the language:

| Interface | Meaning |
| --- | --- |
| `Equal` | two vectors are equal if all their components are equal |
| `Default` | `default()` is the zero vector |
| `Display` | a vector can be printed |
| `Hash` | only for vectors of integers, so a `Vec2i` can be a key in a [`HashMap`](std/hash-map.md#hashmap) |

Vectors do not implement `Comparable`, because points have no obvious order.

### Creating and converting

| Function | Result |
| --- | --- |
| `Vec2.splat(k)` | a vector with the value `k` in every component. `Vec3` and `Vec4` have the same function |
| `v.extend(k)` | a `Vec3` made of a `Vec2` and `k`, or a `Vec4` made of a `Vec3` and `k` |
| `v.xy()` | the first two components of a `Vec3` or a `Vec4`, as a `Vec2` |
| `v.xyz()` | the first three components of a `Vec4`, as a `Vec3` |
| `v.to_f32()` `v.to_f64()` | each component as an `f32` or an `f64`, which can round it |
| `v.to_i32()` | each component as an `i32`, without its fraction |

`to_i32` works like [`as! i32`](spec.md#conversions) for each component, so a component that does not fit stops the program. It rounds towards zero, which gives -0.5 and 0.5 the same result. To find the tile that contains a point, round down first:

```
let tile = (position / TILE_SIZE).floor().to_i32()
```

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

Here `a`, `b`, and `v` are vectors. Functions whose result needs a floating-point type exist only for vectors of `f32` and `f64`.

These functions work for every type of number, except that `abs` needs a type with negative numbers:

| Function | Result |
| --- | --- |
| `a.dot(b)` | the dot product |
| `v.length_squared()` | the square of the length, which is faster to compute than the length |
| `a.distance_squared(b)` | the square of the distance |
| `a.min(b)` `a.max(b)` | the smaller or the larger value of each component |
| `v.clamp(low, high)` | each component, limited to the range between the components of `low` and `high` |
| `v.abs()` | each component without its sign |

These functions need `f32` or `f64`:

| Function | Result |
| --- | --- |
| `v.length()` | the length of the vector |
| `v.normalize()` | the vector with the same direction and the length 1, or the zero vector if the length of `v` is 0 |
| `v.try_normalize()` | the same as an [option](spec.md#option), which is `.None` if the length of `v` is 0 |
| `v.limit_length(max)` | `v`, or a vector with the same direction and the length `max` if `v` is longer |
| `a.distance(b)` | the distance between two points |
| `a.lerp(b, t)` | the point between `a` and `b`, which is `a` if `t` is 0 and `b` if `t` is 1 |
| `v.reflect(normal)` | the direction of `v` after it bounces off a surface. `normal` is the direction that the surface faces, and must have the length 1 |
| `v.floor()` `v.ceil()` `v.round()` | each component, rounded |

`lerp` does not limit `t`, so other values give points on the same line outside `a` and `b`.

`normalize` suits movement, where no direction means no movement:

```
self.position += direction.normalize() * speed * dt
```

Use `try_normalize` if the program needs a direction:

```
let aim = (target - position).try_normalize() ?? Vec2 { x: 1.0, y: 0.0 }
```

A `Vec3` also has the function `a.cross(b)`, which gives the cross product: a vector at a right angle to both. It works for every type with negative numbers.

### Angles

A `Vec2` of `f32` or `f64` converts to and from an angle:

| Function | Result |
| --- | --- |
| `v.angle()` | the angle from the x axis to `v`, from `-PI` to `PI`. It is 0 for the zero vector |
| `Vec2.from_angle(angle)` | the vector of length 1 with this angle |
| `v.rotate(angle)` | `v`, turned by an angle |

Angles are in radians, as in the [math functions](std/math.md#functions-of-numbers) of `std`. A positive angle turns from the x axis towards the y axis. This looks counterclockwise if y points up, and clockwise if y points down, as it does on most screens.

```
let aim = Vec2.from_angle(90.0.to_radians())  // points along the y axis
```

### Directions in 3D

In 3D, the x axis points right, the y axis points up, and the z axis points backward, so forward is `-z`. These axes are right-handed. `Vec3` has a function for each direction:

| Function | Result |
| --- | --- |
| `Vec3.right()` `Vec3.left()` | `(1, 0, 0)` and `(-1, 0, 0)` |
| `Vec3.up()` `Vec3.down()` | `(0, 1, 0)` and `(0, -1, 0)` |
| `Vec3.back()` `Vec3.forward()` | `(0, 0, 1)` and `(0, 0, -1)` |

They exist for every type with negative numbers. The type usually comes from the context. If there is none, name it, as in `let up = Vec3f.up()`.

Multiplied by the rotation of an object, they give the directions as seen from the object:

```
self.position += self.rotation * Vec3.forward() * speed * dt
```

Only these functions and the ones for cameras depend on this choice of axes. A `Vec2` has no such functions, because y points down on most screens, but up in many 2D worlds.

A model in the glTF format faces `+z`, which is backward here. A program can turn it by half a turn around the y axis when it loads the model. Then the model faces the direction in which `Vec3.forward()` moves it.

## Matrices

A matrix describes how to move, turn, and scale points:

```
@layout(c) struct Mat3<T> { x: Vec3<T>, y: Vec3<T>, z: Vec3<T> }
@layout(c) struct Mat4<T> { x: Vec4<T>, y: Vec4<T>, z: Vec4<T>, w: Vec4<T> }
```

| Type | Short name for `f32` | Used for |
| --- | --- | --- |
| `Mat3` | `Mat3f` | moving, turning, and scaling in 2D. Turning and scaling in 3D |
| `Mat4` | `Mat4f` | moving, turning, and scaling in 3D. Projections |

Each field is a column. The last column of a matrix that moves points is the result for the origin, and the other columns are the results for the axes.

Matrices implement `Equal` and `Display`, as vectors do. They also implement `Default`, but `default()` is the identity matrix, which changes nothing.

### Creating matrices

These functions exist for both sizes. The vector `v` is a `Vec2` for a `Mat3`, and a `Vec3` for a `Mat4`:

| Function | Result |
| --- | --- |
| `Mat4.identity()` | the matrix that changes nothing |
| `Mat4.from_translation(v)` | a matrix that moves points by `v` |
| `Mat4.from_scale(v)` | a matrix that scales each axis by a component of `v` |

`Mat3.from_angle(angle)` gives a matrix that turns in 2D, in the same direction as [`rotate`](#angles). It needs `f32` or `f64`.

```
// turns the sprite, and then moves it to its position
let sprite = Mat3.from_translation(position) * Mat3.from_angle(angle)
```

### Multiplication

Here `m` and `n` are matrices of the same size, and `v` is a vector with as many components as `m` has columns:

| Expression | Result |
| --- | --- |
| `m * v` | the vector `v`, changed by `m` |
| `m * n` | the matrix that does the same as `n` followed by `m` |

The vector is always on the right, and `v * m` is a compile error. A product of several matrices is therefore read from right to left:

```
let clip = projection * view * model * point  // model is applied first
```

Unlike for vectors, `*` does not work on each component.

### Points and directions

A matrix that moves points has one column more than the points have components. These functions apply a `Mat4` to a `Vec3`, or a `Mat3` to a `Vec2`. The result has the same type as the argument:

| Function | Meaning |
| --- | --- |
| `m.transform_point(p)` | moves, turns, and scales a point, such as a position |
| `m.transform_direction(d)` | turns and scales a direction, such as a velocity, but does not move it |
| `m.project_point(p)` | the same as `transform_point`, and then divides by the fourth component. Only for a `Mat4` |

```
let muzzle = model.transform_point(Vec3 { x: 0.0, y: 0.0, z: 2.0 })
let aim = model.transform_direction(Vec3 { x: 0.0, y: 0.0, z: 1.0 }).normalize()
```

Use `project_point` for a matrix with a perspective projection. Other matrices do not change the fourth component of a point, which is 1. A point at the same depth as the camera has the fourth component 0, so its result is not a usable position.

A `Mat4` multiplied by a `Vec3` is a compile error, and so is a `Mat3` multiplied by a `Vec2`, because `*` does not say which of these is meant. A program that needs all components of the result can add the last one itself, as 1 for a point and 0 for a direction:

```
let clip = projection * view * position.extend(1.0)
```

### Functions of matrices

| Function | Result |
| --- | --- |
| `m.transpose()` | the matrix with rows and columns swapped |
| `m.determinant()` | a number that is 0 if nothing can undo `m` |
| `m.inverse()` | an [option](spec.md#option) with the matrix that undoes `m`, which is `.None` if the determinant is 0. It needs `f32` or `f64` |

A matrix has no inverse if it makes everything flat, such as one that scales an axis by 0. A program that is sure that there is an inverse can use `!`:

```
let view = camera.inverse()!
```

### Matrices in shaders

A matrix is stored column by column. GLSL and HLSL read matrices in this order by default, so a program can give them a `Mat4f` without changing it:

| Language | `m * v` in a shader |
| --- | --- |
| GLSL | `m * v` |
| HLSL | `mul(m, v)` |

An HLSL shader that uses `mul(v, m)` needs the transposed matrix. The same is true of a C library that stores its matrices row by row.

A `Mat3f` has no space between its columns. In uniform and constant buffers, GLSL and HLSL usually start each column at a multiple of 16 bytes, so a program should put a `Mat4f` there instead.

## Quaternions

A quaternion describes a rotation in 3D. It takes less memory than a matrix, and two of them can be blended smoothly:

```
@layout(c) struct Quat<T> { x: T, y: T, z: T, w: T }
```

The components are `f32` or `f64`, and `Quatf` is the short name for a `Quat<f32>`. A program rarely needs the components themselves. A quaternion is a rotation only if its length is 1, which is true for every result of the functions below, apart from small rounding errors.

`Quat` implements `Equal` and `Display`, as vectors do. It also implements `Default`, and `default()` is the rotation that changes nothing. A quaternion and the one with the opposite sign in every component describe the same rotation, but they are not equal.

### Creating rotations

| Function | Result |
| --- | --- |
| `Quat.identity()` | the rotation that changes nothing |
| `Quat.from_axis_angle(axis, angle)` | turns around a `Vec3`, which must have the length 1 |
| `Quat.from_to(a, b)` | the shortest rotation from the direction `a` to the direction `b`. Both must have the length 1. If they are opposite, it turns around any axis at a right angle to them |

Angles are in radians. A positive angle around the z axis turns from the x axis towards the y axis, as [`rotate`](#angles) and `Mat3.from_angle` do. Around the x axis it turns from y towards z, and around the y axis from z towards x.

### Using rotations

Here `q` and `r` are quaternions, and `v` is a `Vec3`:

| Code | Result |
| --- | --- |
| `q * v` | the vector `v`, turned by `q` |
| `q * r` | the rotation that does the same as `r` followed by `q` |
| `q.inverse()` | the opposite rotation |
| `q.slerp(r, t)` | a rotation between `q` and `r`, which is `q` if `t` is 0 and `r` if `t` is 1. It turns the shorter way at a constant speed |
| `q.normalize()` | `q` with the length 1 |
| `Mat3.from_quat(q)` `Mat4.from_quat(q)` | the matrix with the same rotation |

```
let turn = Quat.from_axis_angle(Vec3 { x: 0.0, y: 1.0, z: 0.0 }, speed * dt)
self.rotation = (turn * self.rotation).normalize()

let model = Mat4.from_translation(self.position) * Mat4.from_quat(self.rotation)
```

Rounding errors grow if a rotation is multiplied again and again, as in this example. `normalize` removes them. It gives the identity if the length is 0.

### Yaw, pitch, and roll

A rotation can also be made from three angles, which suits a camera that the player turns:

| Function | Result |
| --- | --- |
| `Quat.from_angles(yaw, pitch, roll)` | the rotation with these angles, in radians |
| `q.to_angles()` | the angles of a rotation, as the tuple `(yaw, pitch, roll)` |

| Angle | Axis | A positive angle |
| --- | --- | --- |
| yaw | y | turns to the left |
| pitch | x | looks up |
| roll | z | tilts to the left |

The roll is applied first, then the pitch, and then the yaw. The horizon therefore stays level as long as the roll is 0.

```
self.yaw -= mouse.x * sensitivity
self.pitch = clamp(self.pitch - mouse.y * sensitivity, -1.5, 1.5)
let rotation = Quat.from_angles(self.yaw, self.pitch, 0.0)
```

`to_angles` gives a pitch from `-PI / 2` to `PI / 2`, and a yaw and a roll from `-PI` to `PI`. These can differ from the angles that made the rotation, because several combinations give the same one. If the rotation looks straight up or down, yaw and roll turn around the same line. `to_angles` then gives a roll of 0. A program should therefore store either the angles or the quaternion, and not convert in both directions again and again.

## Cameras

These functions create the matrices of a camera. They need `f32` or `f64`:

| Function | Result |
| --- | --- |
| `Mat4.look_at(eye, target, up)` | the view matrix of a camera at the point `eye` that looks at the point `target` |
| `Mat4.perspective(fov, aspect, near, far)` | a projection that makes distant things smaller. `fov` is the vertical angle that the camera sees, in radians, and `aspect` is the width of the picture divided by its height |
| `Mat4.orthographic(left, right, bottom, top, near, far)` | a projection that keeps the size of distant things, for 2D and user interfaces |
| `Mat4.perspective_gl(...)` `Mat4.orthographic_gl(...)` | the same projections for OpenGL |

A view matrix changes positions in the world to positions as seen from the camera, which looks along `-z`. In `look_at`, `eye` and `target` must be different points, and `up` must not be parallel to the line between them. `up` is usually `Vec3.up()`.

```
let view = Mat4.look_at(camera, player, Vec3.up())
let projection = Mat4.perspective(60.0.to_radians(), width / height, 0.1, 1000.0)
let clip = projection * view * position.extend(1.0)
```

`near` and `far` are distances in front of the camera. A perspective projection needs a `near` greater than 0. Nothing closer than `near` or farther than `far` is visible.

### Choosing a projection

A projection turns the distance from `near` to `far` into a depth. Graphics libraries expect different ranges:

| Functions | Depth | Graphics libraries |
| --- | --- | --- |
| `perspective` `orthographic` | from 0 to 1 | Direct3D, Vulkan, Metal, WebGPU |
| `perspective_gl` `orthographic_gl` | from -1 to 1 | OpenGL, and libraries that use it, such as raylib |

The wrong range does not cause an error. Things near the camera can disappear, or the depth is less precise.

In the result of every projection, y points up. Vulkan expects it to point down, so a Vulkan program must also turn the picture over, for example with a viewport of negative height.

## Colors

There are two types of color. `Color` is for storing and drawing, and `LinearColor` is for calculations:

```
@layout(c) struct Color { r: u8, g: u8, b: u8, a: u8 = 255 }
@layout(c) struct LinearColor { r: f32, g: f32, b: f32, a: f32 = 1.0 }
```

The fields are red, green, blue, and alpha. An alpha of 0 is transparent, and the default is opaque.

A `Color` uses sRGB, as most image files and color pickers do. sRGB uses more of its values for dark tones, so a value of 128 is much less than half as bright as 255. Calculations with such values give wrong results: a blend of two colors is usually too dark. The values of a `LinearColor` are proportional to the amount of light. They can be greater than 1, for light that is brighter than the screen can show.

Both types implement `Equal` and `Display`. `Color` also implements `Hash`.

| Function | Result |
| --- | --- |
| `color.to_linear()` | the same color as a `LinearColor` |
| `linear.to_srgb()` | the nearest `Color`. Values below 0 become 0, and values above 1 become 255 |

Alpha is not a brightness, so both functions only change its range, from 0 to 255 or from 0 to 1.

### Calculating with colors

Only `LinearColor` has operators. Here `a` and `b` are linear colors, and `k` is an `f32`:

| Code | Result |
| --- | --- |
| `a + b` | adds each component |
| `a * b` | multiplies each component, for example to apply a light or a tint |
| `a * k` `k * a` | multiplies each component by `k` |
| `a.lerp(b, t)` | the blend between `a` and `b`, which is `a` if `t` is 0 and `b` if `t` is 1 |

```
let paint = Color { r: 230, g: 41, b: 55 }
let light = LinearColor { r: 1.5, g: 1.5, b: 1.2 }

let lit = paint.to_linear() * light  // still opaque, because both alphas are 1
let shown = lit.to_srgb()
```

The operators include alpha, as they include every component of a vector. `lit * 0.5` is therefore darker and also half transparent. To change only the brightness, multiply by a color with an alpha of 1, such as a light.

## Rationale

### One generic type for each size

A game uses vectors of floating-point numbers for positions, and vectors of integers for tiles and pixels. With one generic type, each operation is written once, and a function can accept vectors of every type of number. The short names keep the common cases easy to write. The cost is that error messages are longer, and that functions such as the length need a requirement on the type of the components.

### `*` works on each component

Scaling by a different amount in each direction is common in games, and shader languages such as GLSL and HLSL give `*` this meaning. All four operators then follow one rule. The cost is that a reader can expect a dot product. The types usually show this mistake, because a dot product is a number and not a vector.

### `normalize` accepts the zero vector

A zero vector has no direction, but it is common: a player who presses no keys gives one. A plain division would give components that are not numbers, and these would spread to every position that is computed from them. An option for every call would add a step to the most common use, and stopping the program would be too strict for a normal state of a game. The cost is that `normalize` can hide a mistake if a direction is required, so `try_normalize` exists for that case.

### Matrices are on the left of vectors

OpenGL, GLSL, and most texts about mathematics write `m * v`, so formulas can be copied without reversing them. Other libraries, such as DirectXMath, write `v * m`, which puts the steps in the order in which they happen. If both were allowed, a wrong order would give a wrong picture instead of an error. The cost is that the last step is written first.

`*` is the matrix product, although it works on each component of a vector. The product of the components of two matrices is rarely useful, while the matrix product is the main operation on matrices.

### Points and directions have their own functions

A matrix moves points but not directions, and a vector can be either. If `m * p` always treated a `Vec3` as a point, a direction would silently get a wrong result that depends on the position of the object. The cost is that the functions have longer names than an operator.

### No `Mat2`

A `Mat2` can turn and scale in 2D, but not move. The operators and `rotate` of `Vec2` cover most of these uses, and a `Mat3` covers the rest. It can be added later without changing existing programs.

### The default matrix is the identity

A matrix of zeros moves every point to the origin, so an object with a forgotten matrix would disappear. The identity leaves the object as it is, which is the useful starting value. The cost is that a matrix differs from a vector, whose default value is zero.

### `inverse` gives an option

`normalize` can replace a missing direction with the zero vector, because that means no movement. A missing inverse has no such replacement: any other matrix would put objects in wrong places. The cost is a `!` in code that knows that its matrix has an inverse.

### Quaternions apply to vectors directly

`q * v` is allowed for a `Vec3`, although a `Mat4` does not allow it. A rotation does not move anything, so points and directions have the same result and nothing can be confused.

`inverse` gives a quaternion instead of an option, because every rotation can be undone.

### Forward is `-z`

OpenGL, Godot, and the usual cameras of raylib have the same axes, so positions and cameras need no conversion between them. x points right and y points up, as on paper. Models in the glTF format are right-handed too, so they are never mirrored.

The cost is that forward is negative, and that glTF models face backward until they are turned. With `+z` as forward, one of two other problems would appear. If x still pointed right, the axes would be left-handed, and every glTF model would have to be mirrored. If the axes stayed right-handed, x would point left.

### Two names for each projection

A wrong depth range is hard to notice, so the name of the function shows which one it uses. Most graphics libraries use the range from 0 to 1, so it has the shorter name. The cost is that a program for OpenGL can use the shorter name by mistake.

### Yaw is applied last

The same three angles in another order give another rotation. With this order, yaw always turns around the vertical axis of the world, so a camera without roll stays level. Godot and Unity use the same order by default.

### Two types of color

Bytes in sRGB are small, and they are what files and graphics libraries use, but calculations with them are wrong. With two types, the compiler reports a calculation that mixes them up or that forgets the conversion. A single generic type could not show whether its values are linear. The cost is a conversion before and after each calculation.
