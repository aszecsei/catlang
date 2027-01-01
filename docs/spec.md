# CatLang Specification

## Introduction

CatLang is a statically typed systems programming language for game development. It compiles to native code and does not use garbage collection.

This document defines the language. It is written so that a programmer can learn all of CatLang by reading it. The [grammar](grammar.md) defines the syntax exactly.

## Design Goals

1. **Type safety with inference.** Every program is statically type-checked. The compiler infers types wherever it can, so that safety does not depend on verbose annotations.
2. **Functional style without functional restrictions.** Functions are first-class values, and the syntax supports a functional style where it improves readability. CatLang is not a purely functional language: mutation and side effects are ordinary parts of it.
3. **Footguns are possible, but not promoted.** The language does not forbid a useful construct because it is error-prone. It does make the safer alternative the one a programmer reaches for first.
4. **Simplicity.** The language is small enough to understand from its specification, and its behavior is never surprising. One general rule is preferred over several special cases.

## Syntax

### Comments

`//` starts a comment that continues to the end of the line. `/*` starts a comment that continues to the matching `*/`. Comments of the second kind can be nested, so code that already contains comments can be commented out.

`///` starts a documentation comment, which describes the declaration that follows it.

### Keywords

The following words are reserved, and cannot be used as names:

```text
as break case const continue defer dyn else embed enum errdefer export
extern false fn for global if implement import in interface let match module
owned params private return self Self struct true type unchecked uninit union
var via while
```

`default` is a keyword at the start of a `match` arm, and the name of a function everywhere else (see [Default Values](#default-values)). `bits` and `at` have a meaning only in a [`bits` declaration](#bits), and are ordinary names everywhere else. So is `thread`, except between `global` and `var` (see [Thread Variables](#thread-variables)).

### Statement Endings

A statement ends at the end of its line. A semicolon is not needed.

A statement continues on the next line if either of these is true:

- The statement is incomplete at the end of the line. For example, a `(` or `[` is still open, or the line ends with a binary operator other than `>`, which can also end a type.
- The next line starts with something that cannot begin a statement, such as `.`, `&&`, `/`, or `else`.

`case` and `default` are different: at the start of a line in a `match`, they always end the arm above and start a new one.

The innermost open bracket decides whether the end of a line matters. Inside `(` or `[` it does not, but inside a `{` that is nested in them, statements end at the end of the line as usual.

```
let nearby = enemies.iter()
    .filter(e => e.is_alive())  // continues: "." cannot begin a statement
    .map(e => e.position)

let total = base -
    bonus                       // continues: the line above is incomplete

let wrong = base
    - bonus                     // error: a new statement whose value is unused
```

`+`, `-`, `*`, `&`, `(`, and `[` can begin a statement, so a line that starts with one of them is a new statement unless the previous line is incomplete. The spacing around an operator never changes the meaning of a program.

A line that starts with the short form of a variant, such as `.North`, continues the previous statement. To end a block with a variant, write `Direction.North` or `return .North`.

A semicolon can separate two statements on the same line.

### Unused Values

If a statement produces a value and the program does not use it, the statement is a compile error. This does not apply to the last expression in a block, because it is the value of the block, unless the block ends with an implicit `()` (see [Blocks](#blocks)).

This rule applies to every type except [`()`](#unit), which has no useful value. In particular, a program cannot ignore a returned `Result` by accident.

To discard a value on purpose, assign it to `_`:

```
_ = save_settings(config)
```

`_` stands for a value that is not needed. It can be used wherever a program would otherwise give a new name to a value, including in patterns, closure parameters, and loops. It is not a variable, so it cannot be read.

```
case .Bow(_) => 1
(_, e) => e.health
for _ in 0..3 { spawn_enemy() }
```

## Module System

### Program Start

A program starts at the function `main`. It can be declared in any file that is directly in the root folder of the program (see [Finding Modules](#finding-modules)). A program must have exactly one, and a second one in another of these files is a compile error. A `main` in a folder inside the root folder, or in a library, is not the start of the program.

`main` takes no parameters. It returns either nothing or a `Result<(), E>`, where `E` implements `Display`:

```
fn main() -> Result<(), LoadError> {
    let level = load_level("intro.lvl")?
    run(level)
}
```

If `main` returns a failure, the program prints the error and ends with the exit code 1. Command-line arguments are available through the standard library.

### Modules and Files

Each source file is a module, named after the file. Source files have the extension `.cat`. A module uses the contents of another module by importing it.

```
import physics         // use as physics.raycast
import math.{Vector3}  // use as Vector3

let hit = physics.raycast(origin, Vector3.up())
```

Modules can import each other in a circle.

The methods that are declared in an anonymous block in the same module as their type are always available, wherever a value of the type is used. Importing a module also brings the methods that it adds to types of other modules into scope (see [Extending Types](#extending-types)). Implementations of named interfaces do not have to be imported, because they apply in the whole program. To call the function of a named interface with dot notation, a module must contain the interface or import something from the module that does. A function that a type parameter requires, or that belongs to the interface of a `dyn` value, can always be called.

An import gives names only to the module that contains it. Other modules cannot reach them through that module, unless it exports them.

#### Exported Imports

`export` before an import also makes the names part of the module, as if it declared them itself. The files of a library can then be arranged in any way, while its users import everything from one place:

```
// in the file index of the library physics
export import shapes.{Circle, Box}
export import units

// in a program
import physics.{Circle}
let speed = 3.0 * physics.units.METER
```

An export also passes on the methods that the named module adds to types, so a module that imports `physics` can use the methods in `shapes`.

An exported name is still the same declaration. A module can therefore import it through several paths without a conflict. A private declaration cannot be exported, and an export cannot be `private`.

A module cannot import a name that it also declares, or import two different declarations with the same name. Either is a compile error, even if both are functions with different parameters. A program can import the module instead, and write its name before the dot.

### Unused Code

The program that the compiler produces contains only what it needs: `main`, the functions that C can call (see [Callbacks](#callbacks)), and everything that these use, directly or through others. A library that `@link` names is needed only if the program uses a function of the `extern` block.

The compiler still checks all the code of a program, so unused code can cause a compile error. The exceptions are mistakes that only certain type arguments of a generic function cause: a type that [contains itself](#structs), a [member type without an end](#member-types-with-type-parameters), and a function that calls itself with ever larger types. The compiler finds them only in calls that the program needs.

### Platform-Specific Code

A program can have parts that are only for some platforms. The module [`std.build`](std/build.md) tells for which platform the program is compiled. There are three ways to use it, for small, medium, and large differences.

#### Known Conditions

If the condition of an `if` consists only of literals, fixed global variables, [`const` expressions](#const-expressions), and operators, its value is known during compilation. The branch that never runs is then not part of the program:

```
import std.build

fn ticks() -> u32 {
    if build.WINDOWS { GetTickCount() } else { clock_ticks() }
}
```

The program does not need what only that branch uses, such as `clock_ticks` and its library on Windows. The compiler still checks both branches on every platform, as it does for [unused code](#unused-code).

The same applies to the right side of `&&` and `||`, if the left side is known and decides the result.

A condition that calls a function is not known, even if the compiler could compute it. `const` before the call makes it known:

```
import std.build.{is_platform}

fn load_levels() {
    if const !is_platform("gba") { load_from("levels.txt") } else { load_built_in() }
}
```

#### Declarations for Some Platforms

`@only` before a declaration in a module keeps the declaration only if a condition is true. Otherwise the program is compiled as if the declaration were not written:

```
import std.build

@only(if: build.WINDOWS)
struct Socket { handle: usize }

@only(if: !build.WINDOWS)
struct Socket { file: i32 }

@only(if: build.WINDOWS)
import win32.{closesocket}
```

It works for every kind of declaration, including imports, `implement` blocks, and nested modules. It does not work for a function inside an `implement` block, or for a field. A block can be written twice instead.

The compiler checks only the syntax of a declaration that is left out, because what the declaration uses can be missing too. To check the code for another platform, a program is compiled for that platform.

The conditions decide which names a program has, so they are computed before anything else. A condition can use:

- `true`, `false`, and strings
- the operators `!`, `&&`, `||`, `==`, and `!=`
- `is_platform` from `std.build`
- fixed global variables whose starting values are made of the same things, such as `build.WINDOWS` and `build.DEBUG`

A condition cannot use a name whose own declaration or import has `@only`.

A bare name in a [pattern](#constants-in-patterns) cannot refer to a global variable or an import that is left out. Otherwise the pattern would compare with a constant on one platform, and match every value on another.

#### Files for One Platform

A file or a folder whose name ends with `.` and the name of a platform is used only for that platform, and replaces the one without that ending:

| Files | On Windows, the module `window` is | Elsewhere |
| --- | --- | --- |
| `window.cat`, `window.windows.cat` | `window.windows.cat` | `window.cat` |
| `window.windows.cat` | `window.windows.cat` | missing |
| `window/index.cat`, `window.windows/index.cat` | `window.windows/index.cat` | `window/index.cat` |

A platform can be [based on another one](packages.md#platforms). It then uses the files for its base too, unless there is one for the platform itself.

Other modules import `window` in every case. A folder for a platform replaces the whole general folder, and not only the files that both contain. The compiler does not read files for other platforms.

A port can also be a [library](#finding-modules), so that it can be kept apart from the program. The build then chooses which folder provides the library.

### Names That Are Always in Scope

Every type, interface, and function that this document defines is in scope in every module without an import, such as `Option`, `Display`, `Allocator`, and `panic`. Everything that a library provides must be imported, including the standard library, whose name is `std`.

A program cannot use one of these names for a type, interface, or function of its own. A type named `Store` is therefore a compile error, because `Store` is the interface for [assignment to an element](#indexing).

### Folders

A file inside a folder is a module whose path includes the folder: the file `enemies/boss` is the module `enemies.boss`. A file named `index` takes the name of its folder: the file `enemies/index` is the module `enemies`. If a folder has no `index` file, the modules inside it can be imported, but the folder itself cannot.

### Nested Modules

A file can declare modules inside itself, to group names.

```
// in the file physics
module units {
    let gravity = 9.81
}

// in another file, after importing physics
physics.units.gravity
```

### Visibility

Every declaration is visible to other modules unless it is marked `private`. A private declaration is visible only in the module that declares it and in the modules nested inside that module, at any depth. This rule applies to functions, types, fields, methods, global variables, and nested modules.

```
struct Player {
    position: Vec2
    health: i32
    private respawn_timer: f32  // visible only in this module
}

private fn update_timer(p: *Player) { ... }
```

A nested module can therefore use the private declarations of the module that contains it, but not the other way around:

```
module physics {
    private fn step() { ... }

    module debug {
        private fn draw() { ... }
        fn trace() { step() }  // allowed: debug is inside physics
    }

    fn run() { debug.draw() }  // error: draw is private to debug
}
```

If a field without a default value is private, only the modules that can see the field can write a value of the struct. A pattern in another module cannot name a private field either. A type with such a field therefore needs a function that creates its values.

The functions of an interface cannot be private.

### Module Conflicts

Two modules with the same path are a compile error. For example, the files `random` and `random/index` both define the module `random`. In the same way, a nested module `boss` declared in `enemies/index` conflicts with the file `enemies/boss`.

### Finding Modules

The compiler is given a folder or a file. A folder is a program that consists of all the modules in it, at any depth. A file is a program that consists of that file and the modules that it imports, directly or through other modules. Its root folder is the folder that contains the file.

A program has one root folder. The path in an `import` always starts at the root, wherever the import is written. For example, `import enemies.boss` refers to the file `enemies/boss.cat` in the root folder, or to a module `boss` nested in the module `enemies`.

A library is another root folder with a name. The compiler flag `--lib` provides one that the program and all libraries can import:

```text
--lib physics=path/to/physics
```

A tool can instead tell the compiler which libraries each library can import, and under which names. The same name can then mean different libraries in different places. Importing any other library is a compile error.

The modules of the library are then imported through its name, as in `import physics.shapes`. The file `index` in the root folder of the library is the module `physics` itself. Inside the library, paths start at the root folder of the library.

If a library and a module in the root folder of the program have the same name, it is a compile error, as for any other [module conflict](#module-conflicts). Inside a library, its own modules come first, so a library does not depend on the names of the others.

Two libraries are provided with the compiler and need no flag: `std`, the [standard library](std/index.md), and `math`, the [math library](math.md). A program can replace `math`: if it has a module with this name, or gets a library with this name from `--lib`, that one is used instead. If only a library gets another `math`, the replacement applies only inside that library. The name `std` cannot be used for anything else.

Projects, dependencies, and the versions of libraries are not part of this specification. The tool `purr` manages them, and has its [own document](packages.md).

## Type System

CatLang is statically typed. Types are inferred where possible:

- The type of a local variable is inferred from its starting value.
- The parameter and return types of a closure are inferred from its body and from the place where it is used.
- The parameter types of a named function must be written. Its return type is inferred from its body if it is not written.

A type can be written wherever it could be inferred. If the compiler cannot infer a type, the program must state it. A function declared in an interface has no body, so it must state its return type.

A function that calls itself, directly or through other functions, must state its return type, unless the form of its body shows that it returns nothing. This is the case if the body contains no `?`, and one of these is true:

- It contains a `return` without a value.
- It can reach its end without a value, for example because its last statement is a loop, an assignment, or an `if` without `else`. If the body ends with an `if` or a `match`, one branch of this kind is enough.

```
fn countdown(n: i32) {
    if n == 0 { return }
    countdown(n - 1)
}

fn factorial(n: u64) -> u64 { if n <= 1 { 1 } else { n * factorial(n - 1) } }  // `-> u64` is needed
```

A `return` or `?` in a closure or in a function inside the body does not count. If such a function turns out to return something else, such as a `Result<(), E>`, its return type must be written.

Functions are first-class values: they can be stored in variables, passed as arguments, and returned from functions. See [Closures](#closures).

### Numeric Types

Integer types are written `i` (signed) or `u` (unsigned) followed by a size in bits. `isize` and `usize` have the size of a memory address, and are described in [Indexes and Lengths](#indexes-and-lengths). Floating-point types are written `f` followed by a size in bits. The numeric types are `i8`, `i16`, `i32`, `i64`, `isize`, `u8`, `u16`, `u32`, `u64`, `usize`, `f32`, and `f64`.

Every numeric type has constants, which are written after its name, such as `i32.MAX`:

| Constant | Types | Value |
| --- | --- | --- |
| `MAX` | all | the largest value. For `f32` and `f64`, this is the largest one that is not infinite |
| `MIN` | all | the smallest value. For `f32` and `f64`, this is `-MAX`, and not the smallest positive number |
| `PI` | `f32`, `f64` | half a turn in radians |
| `TAU` | `f32`, `f64` | a full turn in radians, which is twice `PI` |
| `INFINITY` | `f32`, `f64` | infinity |

#### Conversions

A number converts to another numeric type automatically if the other type can represent every value of the original type exactly. Every other numeric conversion must be written explicitly.

```
let small: u8 = 200
let big: i32 = small       // allowed: every u8 fits in an i32
let exact: f64 = big       // allowed: an f64 represents every i32 exactly

let back: u8 = big         // error: might not fit
let ratio: f32 = big       // error: might lose precision
let ratio2 = f32(big)      // allowed: explicit
```

If the operands of an arithmetic operator have different types, one operand converts to the type of the other by the same rule. If neither type can represent every value of the other, as with `i32` and `u32`, the operation is a compile error.

An operation is performed in the type of its operands, before any conversion of the result:

```
// a and b are u8
let sum: i32 = a + b       // the addition can wrap, because it is a u8 addition
let sum2: i32 = i32(a) + b // the addition is an i32 addition
```

The form `T(x)` converts `x` to the numeric type `T`. It is allowed only if the conversion works for every value of the type of `x`. This includes conversions to a floating-point type, which can round the value.

A conversion that does not work for every value is written in one of these ways, and `T(x)` is a compile error:

```
// x is an i32
u8(x)         // error: an i32 might not fit
x as u8       // a ?u8, which is .None if x does not fit
x as! u8      // stops the program if x does not fit
u8.wrap(x)    // keeps the low bits: 300 gives 44
```

A [cast](#casts) from a floating-point type to an integer type drops the fraction. It is not possible if the result does not fit, or if the value is not a number. Every integer type has a `wrap` function, which converts from any integer type.

The same forms convert between [characters](#strings) and integers. The number of a character is its code point:

```
// c is a char, and n is an i32
u32(c)        // the code point of c: 65 for 'A'
u8(c)         // error: the code point might not fit
c as u8       // a ?u8, which is .None if the code point does not fit
n as char     // a ?char, which is .None if n is not a valid character
n as! char    // stops the program if n is not a valid character
```

`T(c)` works for every integer type that can hold all code points: `i32`, `u32`, `i64`, `u64`, `isize`, and `usize`. In the other direction, `char(x)` works only for a `u8`, because each of its values is a valid character. An integer is not a valid character if it is negative, greater than `0x10FFFF`, or from `0xD800` to `0xDFFF`. Unicode reserves that last range for surrogates, which are not characters.

A character never converts to an integer automatically, or an integer to a character. `'A' + 1` is therefore a compile error. There is no conversion between characters and floating-point types.

A numeric literal takes the type that its context requires. A literal that the type cannot represent, such as `300` for a `u8`, is a compile error.

An integer literal can also stand for a floating-point value, if the type represents it exactly:

```
let x: f32 = 1            // 1.0
let y: f32 = 16777217     // error: the nearest f32 is 16777216
```

If the context does not require a type, an integer literal has the type `i32` and a floating-point literal has the type `f32`:

```
let count = 10         // i32
let big: u64 = 10      // u64
let speed = 1.5        // f32
let exact: f64 = 0.1   // f64, with the full precision of an f64
```

In an array literal and in the branches of an `if` or a `match`, the other elements or branches can [decide the type](#types-from-other-elements) of a literal.

#### Indexes and Lengths

Indexes and lengths have the type `usize`, an unsigned integer with the size of a memory address. It has at least 32 bits, so `u8`, `u16`, and `u32` convert to `usize` automatically on every platform. A `usize` converts to a `u64` automatically. Every other conversion to or from `usize` must be written explicitly, even if it could not lose information on a particular platform:

```
let i: i32 = 3
items[i]            // error: an i32 can be negative
items[i as! usize]  // allowed: stops the program if i is negative
```

A subtraction from a length can wrap around. If `items` is empty, `items.len() - 1` is the largest `usize`. The compiler flag [`--check-overflow`](#integer-overflow) reports this.

`isize` is the signed integer with the same size. It is for [C functions](#the-c-interface) whose types have this size, such as `ptrdiff_t` and `intptr_t`, and for differences between indexes. The same rules apply to it: `i8`, `i16`, `i32`, `u8`, and `u16` convert to `isize` automatically, and an `isize` converts to an `i64`. Every other conversion must be written explicitly, also between `isize` and `usize`:

```
let step: isize = -1
let next = i as! isize + step  // i is a usize
items[next as! usize]          // stops the program if next is negative
```

#### Bits of Integers

Every integer type has methods for its bits:

| Method | Result |
| --- | --- |
| `x.count_ones()` | the number of bits that are 1 |
| `x.leading_zeros()` | the number of 0 bits above the highest 1 |
| `x.trailing_zeros()` | the number of 0 bits below the lowest 1 |
| `x.swap_bytes()` | the number with its bytes in the opposite order |
| `x.rotate_left(count)` | the bits moved to the left. The ones that leave the number come back on the right |
| `x.rotate_right(count)` | the same in the other direction |

The first three give a `u32`, and the others give the type of `x`. For 0, `leading_zeros` and `trailing_zeros` give the number of bits of the type. A negative number has the bits of its two's complement, so `i8(-1).count_ones()` is 8.

`count` is a `u32`. A rotation by the number of bits of the type changes nothing, so only the remainder of a larger `count` matters.

```
let squares: u64 = 0x8100
squares.count_ones()             // 2
squares.trailing_zeros()         // 8
u16(0x1234).swap_bytes()         // 0x3412
u8(0b1000_0001).rotate_left(1)   // 0b0000_0011
```

A [`bits` type](#bits) does not have these methods, but its integer does, as in `u32(flags).count_ones()`.

A more specific method of the same name [is used instead](#method-selection), such as one from a block `implement u64`.

### Tuples

A tuple groups a fixed number of values, which can have different types. Its type is written as the types of its elements in parentheses:

```
fn min_max(items: []const f32) -> (f32, f32) { ... }

let range = min_max(scores)
range.0                          // the first element
let (low, high) = min_max(scores)
```

Parentheses around one type or value only group it, so `(f32)` is the same type as `f32`. There is no tuple with one element.

A tuple implements `Equal`, `Comparable`, `Hash`, `Display`, or `Default` if all of its elements do. [`Free`](#freeing-values) has a rule of its own.

### Unit

The type `()`, called unit, is the tuple with no elements. It has exactly one value, which is also written `()`. Unit is the type of something that has no useful value, such as an assignment, a loop, or a call to a function that returns nothing. A value of type `()` takes no memory.

Because unit is an ordinary type, it can be used wherever a type is expected:

```
fn save(path: string) -> Result<(), IoError> { ... }
```

`fn(Event)` is a short form of `fn(Event) -> ()`.

### Never

`Never` is the type of an expression that never finishes, because control goes somewhere else. `return`, `break`, `continue`, and a call to `panic` have this type. `Never` has no values, and converts to every type, so such an expression can be used where any type is expected:

```
let level = match find_level(id) {
    case .Ok(l) => l
    case .Err(_) => return .None
}
```

A function that never returns can declare `Never` as its return type.

`Never` can stand for every type parameter, whatever the requirements. It has no implementations of its own: code that needs a value of the type cannot run, and calling any other function of an interface for `Never` stops the program. Its [member types](#member-types) are `Never` too, unless an implementation for every type says something else. A requirement such as `I: Iterator<Item = i32>` does not change this: if `I` is `Never`, giving an `i32` to a function or a field that expects an `I.Item` stops the program.

### Structs

A struct is a type made up of named fields. A struct definition contains only data. Functions that belong to the type are declared separately (see [Methods](#methods)). Types share data by composition: a struct can contain other structs as fields. Types share behavior through [interfaces](#interfaces). There is no inheritance, and no struct type is a subtype of another.

A value of a struct type is written as the name of the type, followed by its fields. A field can have a default value, which is used if the field is left out. Leaving out a field that has no default value is a compile error.

```
struct Enemy {
    position: Vec2
    health: i32 = 100
    target: ?*Player = .None
}

let a = Enemy { position: spawn_point }  // health and target use their defaults
let b = Enemy { health: 50 }             // error: position has no value
```

The fields of a struct definition, the variants of an enum, and the fields of a struct value are separated by commas or by the end of a line. A comma after the last one is allowed.

If a variable has the same name as the field, the value can be left out: `Enemy { position }` means `Enemy { position: position }`. The same short form works in a [pattern](#match), where it declares a variable with the name of the field.

The default value of a field is evaluated each time a struct value is created without that field. The values that are written are evaluated first, in the order in which they are written, and then the default values, in the order in which the fields are declared.

A struct or an enum cannot contain itself, directly or through other types, because it would have no fixed size. It can contain a pointer to a value of its own type, also with other type arguments: a `struct Nested<T>` can have a field of type `?*Nested<?T>`.

If only some type arguments make a type contain itself, for example through a [member type](#member-types), the declaration is correct, and the use with these type arguments is an error. The same is true for a [member type without an end](#member-types-with-type-parameters). If the type arguments of a generic function cause this, the error is at the call outside of generic code that leads to it, and only if the program needs the function.

#### Embedding

A struct can mark a field of struct type as embedded. The fields and methods of the embedded struct can then be used as if they belonged to the outer struct.

```
struct Entity { position: Vec2, health: i32 }
implement Entity {
    fn heal(self: *Self, amount: i32) { self.health += amount }
}

struct Player { embed entity: Entity, score: i32 }

player.position         // equivalent to player.entity.position
player.entity.position  // also valid
player.heal(10)         // equivalent to player.entity.heal(10)
```

The `self` of an embedded method is the embedded struct. In the example, `heal` receives the `Entity`, and has no access to `score`.

Embedding is only a shorthand for access through the field. It does not change the memory layout of the outer struct, and it does not make the outer type usable in place of the embedded type. To pass the `Entity` of a `Player` to a function, write `player.entity`.

If embedding would give a struct two fields with the same name, the struct definition is a compile error. This applies to a conflict between the embedded struct and the outer struct, and to a conflict between two embedded structs. Methods are not part of the struct definition, so two methods with the same name are not an error there. Instead, a call that could mean either one is an error (see [Method Selection](#method-selection)).

#### Embedding and Interfaces

Embedding shares the methods of anonymous interfaces, such as `heal` above, but not those of named interfaces. If `Entity` implements `Damageable`, `Player` does not implement it, and the functions of `Damageable` cannot be called on a `Player` through embedding.

A struct can declare that it implements an interface through an embedded field. Each function of the interface then calls the same function on that field:

```
implement Damageable for Player via entity

// is equivalent to
implement Damageable for Player {
    fn damage(self: *Self, amount: i32) { self.entity.damage(amount) }
}
```

If a function cannot be passed on in this way, for example because it returns a `Self` or has a type parameter such as `F: fn(Self)`, the short form is a compile error. So is passing on a function that takes `self: *Self` to a field whose type is `const`, because the function could change it.

### Methods

An `implement` block declares functions that belong to a type. It is separate from the definition of the type, and works for structs and enums. A function that takes a `self` parameter is a method, and is called on a value of the type. A function without a `self` parameter is called on the type itself.

```
struct Vector3 { x: f32, y: f32, z: f32 }

implement Vector3 {
    fn dot(self, other: Vector3) -> f32 { ... }
    fn scale(self: *Self, factor: f32) { ... }
    fn lerp(a: Vector3, b: Vector3, t: f32) -> Vector3 { ... }
}

a.dot(b)                 // method
Vector3.lerp(a, b, 0.5)  // function of the type
```

Inside the block, `Self` means the type that the block belongs to.

#### Pointers and the Dot

The value before a `.` is converted between a value and a pointer as needed:

- If a method expects a pointer and `x` is a variable that holds a value, `x.f()` means `(&x).f()`.
- If `p` is a pointer, `p.field` and `p.f()` use the value that `p` points to.
- If a method expects a `*const Self` and `x` is a value that has no variable of its own, the method receives a pointer to a copy in [temporary storage](#temporary-storage).

```
var player = Player { health: 50 }
let p = &player

player.heal(10)  // heal takes a *Self, so this means (&player).heal(10)
p.health         // the health field of player
```

The last rule allows a call such as `f"line {n}".display(out)`. It does not apply to a method that expects a `*Self`, because the change would be lost with the temporary copy. Such a value needs a variable first:

```
args().next()       // error: next changes the iterator

var words = args()
words.next()        // allowed
```

The rules for `const` still apply. If `player` is declared with `let`, its address is a `*const Player`, and calling a method that expects a `*Player` is a compile error.

This conversion covers one level. A pointer to a pointer must be followed explicitly first. It applies only to the value before the `.`, so an ordinary argument still needs `&`, as in `heal_all(&player)`.

#### Method Selection

A block without an interface name, as above, implements an anonymous interface (see [Extending Types](#extending-types)). Every method therefore comes from an implementation of some interface, and all of them follow the same rules.

`x.f()` can match methods from several implementations. The most specific one is used, as for any [overloaded function](#function-overloading), and a tie is a compile error at the call. For example, `Player` can implement `Damageable` even if it embeds a struct that has its own method `damage`:

```
implement Entity { fn damage(self: *Self, amount: i32) { ... } }
implement Damageable for Player { fn damage(self: *Self, amount: i32) { ... } }

player.damage(5)         // error: could mean either one
player.entity.damage(5)  // the method of Entity
```

A tie between methods of different modules is not always an error. A method that is declared in the module of the call wins, and otherwise one from the nearest module around it. The compiler then gives a warning, which names the modules of the other methods:

```
import std.{print}

implement<I: Iterator> I { fn count(self) -> usize { ... } }

enemies.iter().count()  // warning: std.iterators has a method count too; this uses the one above
```

If all the methods are imported, the tie remains a compile error.

#### Qualified Calls

A method can also be called through the name of its type or of its interface. `self` is then an ordinary first argument:

```
Vector3.dot(a, b)              // the same as a.dot(b)
Damageable.damage(&player, 5)  // the function of Damageable
```

A call through the name of an interface selects the function of that interface, so it resolves a tie. The first argument follows the rules for ordinary arguments, so `&` must be written if the method expects a pointer.

In the same way, a method can be used as a function value, as in `vectors.iter().map(Vector3.length)`.

#### Limits

A function declared outside an `implement` block is not a method, and cannot be called with dot notation on its first argument. `x.f(y)` is not another way to write `f(x, y)`.

A type can have a field and a method with the same name. If the field holds a value that can be called, `x.f()` could mean either one, and is a compile error. `(x.f)()` calls the value in the field. In a module that cannot see the field because it is [private](#visibility), `x.f()` always calls the method.

### Pointers and Constants

`*` and `const` are unary type operators. Each applies to the type on its right:

- `*T` is a pointer to a `T`.
- `const T` is a `T` that cannot be changed. If `T` is a struct, its fields cannot be changed either.

A pointer is a single memory address. A pointer is never null. A pointer that might be missing has the type `?*T` (see [Option](#option)). A pointer can still dangle, because the compiler does not check that the memory it points to is live (see [Memory Management](#memory-management)).

The operators combine without further rules:

| Type | Meaning | Can change the pointer | Can change the `Player` |
| --- | --- | --- | --- |
| `*Player` | pointer to a `Player` | yes | yes |
| `*const Player` | pointer to a constant `Player` | yes | no |
| `const *Player` | constant pointer to a `Player` | no | yes |
| `const *const Player` | constant pointer to a constant `Player` | no | no |

`const` can appear anywhere in a type, except as a [type argument](#generics). A field, an element of an array, or a part of a tuple with a `const` type is fixed, even in a variable that can change:

```
struct Enemy { id: const i32, health: i32 }

var e = Enemy { id: 1, health: 100 }
e.health = 50                     // allowed
e.id = 2                          // error: id is const
let p = &e.id                     // p is a *const i32
e = Enemy { id: 2, health: 100 }  // allowed: replaces the whole value

var row: [3]const i32 = [1, 2, 3]
row[0] = 5                        // error: the elements are const
row = [4, 5, 6]                   // allowed
```

A constant part prevents only a change of that part. The value that contains it can still be replaced, as long as that value is not constant itself.

A copy of a `const T` is an ordinary `T`, so the outer `const` of a type has no effect on a value that is only passed on. After `var n = e.id`, `n` can change. For the same reason, a function that returns a `const i32` returns an `i32`, and `f(x: i32)` and `f(x: const i32)` have the same parameter types, so declaring both is a [redefinition](#function-overloading).

A constant pointer does not make the value it points to constant. A function parameter `p: *Player` is fixed, so the function cannot make `p` point elsewhere, but it can change the `Player`.

The `&` operator takes the address of a variable. If the variable has type `T`, the result has type `*T`. A `let` variable has a `const` type, so its address is a pointer to a constant:

```
fn heal(p: *Player) { p.health += 10 }

var a = Player { health: 100 }
let b = Player { health: 100 }

heal(&a)  // allowed: &a is a *Player
heal(&b)  // error: &b is a *const Player
```

A value that has no variable, such as the result of a call, has no address of its own. In an argument or the starting value of a variable, `&` can be used on it anyway. The result is a pointer to a constant, which refers to [temporary storage](#temporary-storage).

The `*` operator before an expression follows a pointer. If `p` has type `*T`, `*p` is the `T` that it points to. It can be read, and it can be replaced unless `p` is a pointer to a constant:

```
let p = &a
let copy = *p                // reads the whole Player
*p = Player { health: 100 }  // replaces the whole Player
```

Fields and methods do not need `*`, because the `.` already works through a pointer (see [Pointers and the Dot](#pointers-and-the-dot)). Nothing else does, so indexing and loops need it: `(*p)[i]` and `for e in *p`. `*p.target` follows the pointer in the field `target`.

A `*T` can be used where a `*const T` is expected, and a `?*T` where a `?*const T` is expected. The same applies to `[]T` and `[]const T`. The reverse is an error.

A [cast](#casts) can remove `const` from a pointer.

### Arrays, Slices, and Ranges

Arrays, slices, and ranges are built into the language.

- `[N]T` is an array of `N` elements of type `T`. `N` is known during compilation. The array stores its elements directly, so copying an array copies its elements.
- `[]T` is a slice, which refers to a sequence of elements stored somewhere else. It consists of a pointer to the first element and a length, so copying a slice does not copy the elements. `len()` gives the length, and `ptr()` gives the pointer.
- A range is a sequence of numbers between two ends. It can be used in a `for` loop, and to take a part of an array or a slice.

```
let primes = [2, 3, 5, 7]          // an array of 4 elements
let grid: [64]u8 = load_grid()
let part: []const u8 = grid[0..8]
for i in 0..grid.len() { print(grid[i]) }
```

If the context does not expect a type, there must be one element of an array literal whose type all of the others convert to. That is the type of the elements, so `[u8(1), u64(2)]` is a `[2]u64`.

#### Types From Other Elements

If the context does not expect a type, the elements that have a type of their own decide the type of an array literal. Number literals, short forms of variants, and other values that depend on their context are then checked as if this type had been written. The order of the elements does not matter:

```
for side in [Side.White, .Black] { ... }
let sizes = [1, u64(2)]  // a [2]u64
let bytes = [u8(1), 300] // error: 300 does not fit in u8
```

A tuple depends on its context if one of its parts does. If every element is such a tuple, each position is decided by itself:

```
for (letter, count) in [('a', u64(1)), ('b', 2)] { ... }  // count is a u64
let moves = [(1, Side.White), (u64(2), .Black)]           // a [2](u64, Side)
```

If no element decides, literals have their usual type, and the short form of a variant is an error:

```
let primes = [2, 3]           // a [2]i32
let sides = [.White, .Black]  // error: the type of .White is not known
```

The branches of an `if` and the arms of a `match` follow the same rules (see [Conversion of Branches](#conversion-of-branches)).

`a..b` is a range that starts at `a` and does not include `b`. `a..=b` is a range that starts at `a` and includes `b`:

```
for i in 0..count { ... }  // 0, 1, ..., count - 1
for i in 1..=5 { ... }     // 1, 2, 3, 4, 5
```

The numbers of a range have one integer type. A range is a value of the type `Range<T>`, which can be stored and passed like any other:

```
struct Range<T> { start: T, end: T, includes_end: bool }

let levels = 1..=3
for level in levels { ... }

let part: Range<usize> = 2..5
print(items[part].len())  // 3
```

`Range<T>` implements `Iterable`, `Equal`, `Hash`, and `Display`. A range whose start is after its end has no numbers.

When a range takes a part of an array or a slice, either end can be left out. `items[..8]` is the first eight elements, and `items[8..]` is every element after them. If both are left out, the result is the whole sequence, so `items[..]` turns an array into a slice. A range without both ends is not a value, and can only be written inside `[]`.

`[N]` and `[]` are unary type operators, and combine with `*`, `const`, and `?` in the same way. For example, `[]const Enemy` is a slice of enemies that cannot be changed through the slice, and `[]*Enemy` is a slice of pointers to enemies.

An index or range that is outside the bounds of an array or slice is a failed [runtime check](#runtime-checks). A slice can dangle in the same way as a pointer. For example, a slice of a growable list dangles after the list moves its elements to a larger block of memory.

An array literal converts to a slice automatically in the places described in [Temporary Storage](#temporary-storage). The slice is valid until the enclosing block ends:

```
fn largest(values: []const i32) -> i32 { ... }

largest([3, 9, 4])
```

An empty array literal converts to a slice wherever a slice is expected, for example in a `return`, in an assignment, or as the default value of a field. It refers to no elements, so it cannot dangle:

```
struct Entry {
    name: string
    conditions: []const Condition = []
}
```

Growable lists and other collections that allocate memory are not part of the language. They are provided by a standard library, as ordinary types that take an allocator.

### Strings

`string` is a built-in type. It is a read-only view of UTF-8 text that is stored somewhere else. Like a slice, it consists of a pointer and a length, so copying a string does not copy the text, and a string can dangle. A string literal has the type `string`.

A character in UTF-8 can take several bytes, so a string cannot be indexed directly. A program states whether it means bytes or characters:

```
let name = "Mittens"

name[0]                        // error
name.bytes()[0]                // the first byte
for c in name.chars() { ... }  // each character in turn
```

Strings are ordered by their bytes, which is also the order of their code points. This is not the alphabetical order of any language.

String types that can be changed or that allocate memory are not part of the language. They are provided by a standard library.

For the same reason, a range cannot take part of a string directly. `name.bytes()[0..4]` gives the first four bytes.

A character has the type `char`, which holds one Unicode code point. A character literal is written in single quotes, as in `'w'`. A character can be [converted](#conversions) to and from its number.

String and character literals can contain these escape sequences:

| Escape | Meaning |
| --- | --- |
| `\n` | new line |
| `\t` | tab |
| `\"` | double quote |
| `\'` | single quote |
| `\\` | backslash |
| `\u{1F431}` | the Unicode code point with this hexadecimal number |

#### Formatted Literals

A literal with the prefix `f` can contain expressions in braces:

```
print(f"Score: {score}, lives: {lives}")
let title = f"Level {n}".to_string(a)  // a is an allocator
```

A formatted literal is not a `string`. It is a value that holds the text and a copy of the value of each expression, in the same way that a [closure](#closures) holds its captures. Creating one does not allocate memory. It implements `Display`, the [interface for conversion to text](#automatic-implementations), and the text is produced only when the value is printed or converted.

The type of each expression must implement `Display`. If the expression starts with `&`, the literal holds only a pointer, and shows the value behind it. This avoids the copy of a large value, and is the only way to show an [owned value](#owned-structs):

```
print(f"Playing {&sound}")
```

The literal then shows the value as it is when the text is produced, and must not be used after the value is gone. The value after the `&` needs a variable. Any other pointer is an error, because a pointer does not implement `Display`.

In a formatted literal, `{{` and `}}` stand for single braces. In an ordinary string, braces have no special meaning.

A function that takes a `string` does not accept a formatted literal. The literal must be converted first, with a function that takes an allocator.

A format can follow the expression after a colon:

| Format | Effect | Example | Result |
| --- | --- | --- | --- |
| `.2` | number of decimal places | `f"{1.5:.2}"` | `1.50` |
| `x` | hexadecimal | `f"{255:x}"` | `ff` |
| `b` | binary | `f"{5:b}"` | `101` |
| `8` | minimum width | `f"{42:8}"` | 42, filled with spaces to 8 characters |
| `08` | minimum width, filled with zeros | `f"{42:08}"` | `00000042` |
| `<8` `>8` `^8` | minimum width, aligned left, right, or centered | `f"{name:<8}"` | the name, followed by spaces |

A width and an alignment apply to every type that implements `Display`. Decimal places are only for floating-point numbers, `x` and `b` only for integers, and zeros only for numbers.

The parts of a format can be combined, in this order: the alignment or `0`, the width, and then the decimal places, `x`, or `b`. For example, `08.2` fills a number with two decimal places to 8 characters. Without an alignment, numbers are aligned right, and everything else left. In generic code, this depends on the actual type. The width counts characters, not bytes. The largest width is 10000, and the largest number of decimal places is 100. A negative number in hexadecimal or binary is written with a `-`, as in `-ff`.

### Discriminated Unions

A discriminated union is a type whose values each hold exactly one of a fixed set of variants. The value records which variant it holds. A variant can carry data.

`enum` declares a discriminated union. A variant can carry named fields, unnamed values, or nothing:

```
enum Weapon {
    Sword { sharpness: i32, length: f32 }
    Bow(i32)
    Unarmed
}

enum Direction { North, South, East, West }
```

A program inspects a union with [`match`](#match), which must handle every variant.

The name of a variant is always written with its type, as in `Direction.North`. The type can be left out, but not the `.`, where the compiler can infer it from the context:

```
let a = Direction.North
let b: Direction = .North
let c: Weapon = .Bow(5)
```

This applies both when a program creates a value and in patterns.

If the context expects a [type join](#type-joins), the short form can be used if exactly one enum in the join has a variant with that name. Otherwise the type must be written.

#### Enums With Numbers

Hardware, file formats, and C libraries use numbers for a choice between several things. An enum can give a number to each variant. The type of the numbers follows the name, and can be any integer type:

```
enum Mode: u8 { Tiles = 0, Mixed = 1, Bitmap = 3 }
enum Button: u8 { A, B, Select, Start }  // 0, 1, 2, 3
```

A variant without a number has the number of the variant before it plus 1, and the first one has 0. A number can be any expression that is [known during compilation](#compile-time-evaluation). It is a compile error if two variants have the same number, or if a number does not fit in the type. The variants cannot carry data, and the enum has no type parameters.

An enum with numbers is still a type of its own, so it never converts to an integer automatically. The [conversions between numbers](#conversions) work for it, with the type of its numbers:

```
// m is a Mode, and n is an i32
u8(m)        // the number of the variant
u32(m)       // allowed: every u8 fits in a u32
n as Mode    // a ?Mode, which is .None if no variant has this number
n as! Mode   // stops the program if no variant has this number
```

A value has the size of its number and is stored as the number. A pointer cast does not check whether a variant has this number, so use a cast of the number for data from outside of the program.

#### Type Joins

`A | B` is the type of a value that is either an `A` or a `B`. It works like an anonymous enum with one variant for each type, except that the variants have no names. The value records which type it holds.

```
struct Sword { sharpness: i32, length: f32 }
struct Bow { power: i32 }

type Loadout = Sword | Bow
```

A pattern selects a type in a join with a name, a `:`, and the type. If the value is not needed, the name is `_`:

```
match weapon {
    case s: Sword => swing(s)
    case _: Bow => shoot()
}
```

The short form with a `.` is only for the variants of a declared `enum`. If a join includes an enum, a pattern can select the variants of that enum directly:

```
enum Weapon { Sword(i32), Mace(i32) }

let target: *Player | List<Enemy> | Weapon = ...

match target {
    case p: *Player => follow(p)
    case list: List<Enemy> => scatter(list)
    case .Sword(sharpness) => parry(sharpness)
    case .Mace(weight) => dodge(weight)
}
```

Arms that cover every variant of the enum cover the enum. `case w: Weapon` also covers it, and holds the whole enum value. If two enums in the join have a variant with the same name, the pattern must include the name of the enum, as in `Weapon.Sword(sharpness)`.

A pattern can also select several of the types, as in `case x: (Sword | Bow)`. The value is then a copy, because a smaller join can be stored in a different way. `&` before the name is therefore a compile error. It is also an error before a name whose type is a type parameter or a [member type](#member-types), because that type can be a join.

Two joins of the same types are the same type, wherever they are written and whatever the order of the types. `A | B` and `B | A` are one type. A type that appears more than once in a join counts once, so `A | A` is the same type as `A`. `Never` has no values and does not count, so `A | Never` is `A` too. Both can happen when the types are type parameters.

In a generic definition, different type parameters count as different types when the compiler decides whether an arm of a `match` can be used. The type arguments can still be the same type, or joins that have a type in common. The first arm that matches is then used, as in every `match`, and it is not an error if this leaves an arm that can never be used:

```
fn pick<A, B>(x: A | B) -> i32 {
    match x {
        case _: A => 1
        case _: B => 2
    }
}

pick<i32, string>("a")  // 2
pick<i32, i32>(5)       // 1
```

A join records the type of a value, but not where the value came from. If that matters, use an `enum`, whose variants stay different even if they carry the same type.

A join is compared with other types by its contents. A declared `enum` is not: it is a different type from every other enum, even if the variants are the same.

A value converts to a join automatically in these cases:

- A value of type `A` converts to any join that includes `A`.
- A value of a join converts to any join that includes all of its types.

A `Result<T, E>` also converts to a `Result<T, F>` automatically if `E` converts to the join `F` by these rules.

```
let w: Sword | Bow = Sword { sharpness: 5, length: 1.2 }
let x: Sword | Bow | Staff = w
let y: Sword | Bow = x  // error: x might hold a Staff
```

`|` is a binary type operator, and its operands can be any types, such as `*Player | List<Enemy>`. The unary type operators apply before it, so `*A | B` means `(*A) | B`. A join of joins is one join: `(A | B) | C` is the same type as `A | B | C`.

### Bits

Hardware registers, flags, and compact file formats put several values into one integer. A `bits` declaration gives names to the parts of an integer:

```
bits Control: u16 {
    mode: u8 at 0..=2
    second_page: bool at 4
    background_2: bool at 10
}

var control = Control { mode: 3, background_2: true }  // 0x0403
control.mode = 4     // changes only these three bits
control.mode = 9     // error: 9 does not fit in 3 bits
```

The integer type is `u8`, `u16`, `u32`, or `u64`. The declaration needs at least one field, and has no type parameters. After `at`, each field states its bits, as an integer or a range of integers that is [known during compilation](#compile-time-evaluation). Bit 0 is the lowest bit, which has the value 1. It is a compile error if a range is empty, if two fields share a bit, or if a bit is outside of the integer. Bits that belong to no field are allowed. They are called unnamed bits.

`bits` and `at` are ordinary names everywhere else. `at` must be on the same line as the end of the type and the start of the position.

| Type of a field | Bits | Value |
| --- | --- | --- |
| `bool` | exactly 1 | `true` if the bit is 1 |
| an unsigned integer | at most as many as the type has | the number in the bits |
| a signed integer | at least 2, and at most as many as the type has | the number in the bits, in two's complement: from -4 to 3 for 3 bits |
| an [enum with numbers](#enums-with-numbers) | as for the type of its numbers | the variant with this number |
| another `bits` type | at most as many as its integer has, and enough for its highest field | a value of this type, whose bit 0 is the lowest bit of the field |

The variants of an enum must have exactly the numbers that an integer field with these bits can hold. For any other enum, use an integer field and [cast](#enums-with-numbers) its value.

A field can be [private](#visibility), and can have a `const` type, as in a struct. `private` hides only the name of the field. Every module can still use the whole integer.

#### Values of Bits

A value is written like a struct, but a field can always be left out. Its bits are then 0, as are the unnamed bits. Fields are read, assigned, and used in [patterns](#match) like the fields of a struct. An assignment keeps all other bits, including the unnamed ones.

A number literal that does not fit in the bits of its field is a compile error. For any other expression, a [runtime check](#runtime-checks) stops the program if the value does not fit. In `unchecked` code, the bits that do not fit are dropped, so they never change another field.

In a pattern, only the numbers that the bits can hold count. Arms for `mode: 0..=2` and `mode: 3..=7` therefore cover every value, and a pattern with `mode: 9` is a compile error.

No pointer can refer to a field, because an address refers to a whole byte. The rules are the same as for a misaligned field of a [packed struct](#packed-structs), and a pointer to the whole value is possible.

#### Conversions of Bits

A `bits` type never converts to another type automatically. The [conversions between numbers](#conversions) work for it, with its integer:

```
// c is a Control, and n is an i32
u16(c)             // the integer
u32(c)             // allowed: every u16 fits in a u32
c as u8            // a ?u8, which is .None if the integer does not fit
Control(0x0403)    // the literal is a u16
Control(n)         // error: an i32 might not fit
n as Control       // a ?Control, which is .None if n does not fit in a u16
n as! Control      // stops the program if n does not fit in a u16
```

`wrap` and a conversion to another `bits` type need the integer, as in `u8.wrap(u16(c))`. A conversion keeps every bit, including the unnamed ones. A program that controls hardware can therefore read a register, change a field, and write the other bits back as they were.

#### Flags

If every field is a `bool`, including the private ones, the operators `|`, `&`, `^`, and `~` work for the type, as do `|=`, `&=`, and `^=`. They combine two values of the same type, and use all bits of the integer:

```
bits InitFlags: u32 { audio: bool at 4, video: bool at 5 }

let wanted = InitFlags { audio: true, video: true }
let without_audio = flags & ~InitFlags { audio: true }  // keeps the unnamed bits of flags
```

The unnamed bits in the result of `~` alone are 1. `~InitFlags { audio: true }` is therefore not equal to `InitFlags { video: true }`. To change every flag, use `^` with a value that contains all of them.

#### Bits in Memory

A value has the size, the alignment, and the byte order of its integer. Reading a field reads the whole integer, and assigning a field also writes the whole integer. Two threads can therefore not change two fields of the same value at once.

C functions and structs with `@layout(c)` can use a `bits` type. For C, it is the integer. It does not follow the bit fields of a C compiler, whose positions depend on the compiler. To use a C struct with bit fields, declare the positions that the compiler for the platform chooses.

`@layout` and `@align` do not work for a `bits` type, because the integer decides both. A `bits` type cannot be [embedded](#embedding), and cannot embed another type.

### Generics

Types and functions can take type parameters, which are written in angle brackets after the name.

```
struct List<T> { ... }
fn sort<T: Comparable>(items: []T) { ... }

let names: List<string> = ...
```

A call to a generic function can omit the type arguments if the compiler can infer them. Otherwise the call must state them:

```
sort(enemies)         // T is inferred from enemies
sort<Enemy>(enemies)  // T is stated
```

The compiler infers type arguments in this order:

1. from the arguments whose type does not depend on the context, such as variables and calls
2. from the type that the context expects
3. from the other arguments, such as literals
4. from closures

A range, an array, or a value of a generic type counts as a literal if nothing in it has a type of its own:

```
let i: usize = rng.range(0..52)     // T is usize
let n: i32 = 52
let j: i64 = rng.range(0..n)        // T is i32, and the result converts
```

If the result of a function is just a type parameter, the result can also convert to the type that the context expects. That type is therefore used only if the literals and the requirements of the type parameter allow it. For an `Option` or a `Result`, the type of the value that it carries is tried next. If neither is possible, the literals decide:

```
let a: ?usize = rng.range(0..52)    // T is usize, because a range needs integers
let b: f64 = rng.range(0..52)       // T is i32
```

A call without arguments can be such an argument too, if only its result can decide its type arguments. It then waits for the other arguments:

```
fn from_axis_angle<T>(axis: Vec3<T>, angle: T) -> Quat<T> { ... }

from_axis_angle(Vec3.up(), 1.5)  // Vec3<f32>.up(), because the angle is an f32
let up = Vec3.up()               // error: nothing decides T
```

Closures come last, so that the other arguments can decide the types of their parameters. In `items.map(e => e.name)`, the type of `e` is known from `items`.

```
let x: f64 = max(1, 2)  // T is f64
let y = max(1, 2)       // T is i32
```

What a type parameter requires can decide other type parameters, through the [member types](#member-types) of the interface. If the interface has type parameters itself, its type arguments have to be known first, because each of them can lead to another member type:

```
fn largest<T: Comparable, I: Iterator<Item = T>>(it: I) -> ?T { ... }
fn half<O, V: Mul<f32, Result = O>>(value: V) -> O { value * 0.5 }

largest(names.iter())   // T is string, the `Item` of the iterator
half(velocity)          // O is Vec2f, the `Result` of Mul<f32> for Vec2f
```

A member type never decides the type that it belongs to. If something else decides that type, the compiler replaces the member type, and it can then decide other type parameters, as if its meaning were written there. The order of the parameters does not matter:

```
interface Storage { type Of<T> }
fn total<S: Storage, T>(storage: S, items: *const S.Of<T>) -> usize { ... }
fn count<S: Storage>(items: *const S.Of<i32>) -> usize { ... }

total(Lists {}, &scores)  // S is Lists, so S.Of<T> is List<T>, and T is i32
count<Lists>(&scores)     // S must be stated, because S.Of<i32> does not decide it
```

If a type parameter is the whole type of several parameters, it becomes the type that all of their arguments convert to, as for the [branches](#conversion-of-branches) of an `if`. With an `i32` in `a` and an `i64` in `b`, both `max(a, b)` and `max(b, a)` use `i64`.

A type argument cannot be `const`, so `List<const i32>` is a compile error. A generic definition can write `const T` itself, as in `[]const T`.

In an expression, `<` can start a list of type arguments or be a comparison operator. It starts a list of type arguments if both of these are true:

- The text between `<` and the matching `>` can be read as a list of types.
- The `>` is followed by something that can follow a type argument list, as listed below.

Otherwise it is a comparison. Parentheses select the other meaning:

```
f(a < b, c > (d))    // one argument: a call to a<b, c>
f((a < b), c > (d))  // two arguments: two comparisons
```

The following can come after a type argument list: `(` `)` `[` `]` `{` `}` `.` `,` `;` `:` `?` `==` `!=` `|` `^` `&&` `||` `&`, and the end of a line or file.

A generic definition states what it requires of a type parameter by naming the interfaces that the type must implement (see [Interfaces](#interfaces)). Several interfaces are joined with `+`:

```
fn count_unique<T: Hash + Equal>(items: []const T) -> usize { ... }
```

An `implement` block can also have type parameters, which are declared after `implement`:

```
implement<T: Copy> Copy for List<T> { ... }
implement<T> List<T> { ... }
```

A block with requirements applies only to types that meet them. If the answer depends on itself, or if each requirement leads to another one without end, the block does not apply:

```
interface App<F> {}
struct W {}
implement<F: App<F>> App<F> for W {}

fn run<X: App<W>>(x: X) {}

run(W {})  // error: W implements App<W> only if W implements App<W>
```

Every type parameter is declared in this way. Any other name in a type refers to an existing type, so a misspelled name is a compile error.

Except for a [type alias](#type-aliases), the compiler checks a generic definition once, on its own, using only the requirements it declares. A use of the definition with a type that does not meet those requirements is an error at the point of use.

The compiler makes a separate copy of a generic function for each combination of type arguments that the program uses. Functions that the copy calls through its interface requirements are therefore known during compilation, and can be inlined.

The [`@shared` annotation](#annotations) on a generic function requests one shared copy instead, which looks up those functions at runtime. This changes how the function is compiled, but not its signature or how it is called.

A shared copy finds the functions of an interface in a table, as a `dyn` value does. The compiler makes one table for each combination of type arguments that the program uses, with exactly the functions that the shared copy calls. A shared function can therefore call every function of an interface, including the ones that a `dyn` value does not have: those that take another `Self`, such as `Comparable.compare`, and those with type parameters of their own.

```
@shared
fn largest<T: Comparable>(items: []const T) -> ?T { ... }
```

Closures and functions inside a shared function are shared too, unless they have an annotation of their own. The functions that it calls are not: each of them has separate copies, unless it is marked with `@shared` itself.

### Type Parameter Packs

A type parameter with `...` before its name is a pack, which stands for any number of types. A parameter whose type starts with `...` is a value pack, which takes any number of arguments. Each argument keeps its own type:

```
fn print_all<...Ts: Display>(values: ...Ts) { _ = (...print(values)) }

print_all(1, "two", 3.5)
```

The requirements of a pack apply to each of its types. A function or an `implement` block can have several packs, in any position. A struct, an enum, or a type alias can have one, as its last type parameter. Interfaces and member types cannot have packs.

A value pack must be the last parameter, and its type must mention a pack. The type can be more than the name of the pack, as in `places: ...*Ts`. A value pack cannot have a default value or `params`.

#### Expansions

A pack is not a type, and a value pack is not a value. Both are used in an expansion: `...` before a type or an expression repeats it once for each element. In each copy, the name of a pack stands for one element:

| Written | With `Ts` = `f32, string` and `xs` = `a, b` |
| --- | --- |
| `(...Ts)` | `(f32, string)` |
| `(usize, ...?Ts)` | `(usize, ?f32, ?string)` |
| `Query<R, ...*const Ts>` | `Query<R, *const f32, *const string>` |
| `(...xs)` | `(a, b)` |
| `(...f(xs)?)` | `(f(a)?, f(b)?)` |
| `show(1, ...xs)` | `show(1, a, b)` |
| `(...Ts.default())` | `(f32.default(), string.default())` |

An expansion can only be the last element of a tuple or a tuple type, the last type argument in the place of a pack, or the last argument in the place of a value pack. It must mention a pack, and cannot contain another expansion.

The copies are evaluated from left to right. If one of them leaves the function, for example with `?`, the later ones are not evaluated. A closure in an expansion is created once for each element, and captures that element. It cannot capture a whole pack.

An expansion can use an [owned](#owned-structs) variable from outside, but not move it, because the next copy would find it empty. An owned value that a copy creates must end in the same copy, and a copy cannot give an owned value. As after a [loop](#where-paths-join), the code after an expansion counts as reachable. The types in a pack cannot be owned, and neither can the type that an expansion repeats, as in `...(Sound, Ts)`.

#### Storing a Pack

A struct stores a pack in a tuple. A `let` or `var` declaration with `...` turns the end of such a tuple into a value pack again:

```
struct Group<...Ts> { values: (...Ts) }

implement<...Ts: Display> Group<...Ts> {
    fn print_all(self) {
        let (...values) = self.values
        _ = (...print(values))
    }
}
```

The names before `...` must match the elements before the expansion, as in `let (id, ...values) = row` for a `(usize, ...Ts)`. This is possible only in the outermost tuple of the declaration.

#### Zero Elements and One Element

There is no [tuple](#tuples) with one element. An expansion with few elements can therefore give another type:

| Elements in `Ts` | `(...Ts)` | `(usize, ...Ts)` |
| --- | --- | --- |
| none | `()` | `usize` |
| `f32` | `f32` | `(usize, f32)` |
| `f32, string` | `(f32, string)` | `(usize, f32, string)` |

Generic code does not have to treat these cases differently. With `row: (usize, ...Ts)`, `row.0` is the `usize` also if `Ts` is empty, and `&row.0`, an assignment to `row.0`, and `let (id, ...values) = row` work too. Only the elements before the expansion have a position.

The number of elements comes from the pack, and not from the shape of the type. If `Ts` is the single type `(i32, i32)`, then `let (...values) = tuple` gives one element.

#### Packs That Belong Together

In a requirement of a pack, the name of another pack stands for the element at the same position:

```
fn query<R, ...Ts, ...Fs: fn(*const R) -> ?Ts>(rows: []const R, selectors: ...Fs) -> Query<R, ...Fs> {
    Query { rows, next_row: 0, selectors: (...selectors) }
}

for (id, (place, health)) in query(rows, position, row => row.health) { ... }
```

Here, each function in `Fs` returns an option of the type at the same position in `Ts`. Such packs always have the same number of elements, so one expansion can mention both. It can also mention two value packs whose types mention the same pack:

```
fn assign_all<...Ts>(values: (...Ts), places: ...*Ts) {
    let (...news) = values
    _ = (...replace(places, news))
}
```

An expansion with packs that can have different numbers of elements is a compile error.

#### Type Arguments of Packs

A call is checked as if the function had a separate parameter and a separate type parameter for each argument in the value pack. These rules are specific to packs:

- A tuple type never decides a pack, because `(f32, string)` could mean two types or one that is a tuple. The pack must follow from a value pack, from the type arguments of a type, or from the requirement of another pack.
- A call can state a pack only if it is the only one of the function and its last type parameter, as in `defaults<i32, string>()`. The type arguments of other functions with packs are always inferred. A call that ends with an expansion cannot state the pack either, because the number of elements is not known.
- An empty pack is written by leaving it out, as in `Query<Row>`. If there is no other type argument, the list is empty: `Group<>`.
- A call without arguments for a value pack makes it empty, and also the packs that belong together with it. If only the requirements of the pack mention another type parameter, something else must decide that one, such as the type that the context expects.

A function with a value pack accepts any number of arguments, so in [overloading](#function-overloading), one with a fixed number of parameters or with [`params`](#variable-numbers-of-arguments) is more specific if the pack accepts everything that it accepts. A call with an expansion can only select a function with a value pack in that place, because the number of arguments is not known.

A function with a pack cannot be [`@shared`](#annotations). A function with a value pack cannot be used as a value, but a closure can call it.

If a function calls itself with a longer and longer pack, it would need copies without end, which is a compile error.

### Type Aliases

`type` gives a type another name:

```
type Position = (f32, f32)
type Counts<T> = HashMap<T, u32>
```

An alias is not a new type. A `Position` is a `(f32, f32)`, so each can be used where the other is expected. An alias cannot refer to itself.

An alias with type parameters accepts any type arguments that its meaning accepts. Unlike other [generic definitions](#generics), it does not have to state what it requires of them. An alias can still state requirements, for its readers or to accept fewer types. A type argument that does not fit is an error where the program uses the alias:

```
let a = Counts<string>.init()
let b = Counts<f32>.init()  // error: f32 does not implement Hash
```

A function or a struct that uses an alias has to state its own requirements, as in `fn total<T: Hash + Equal>(counts: *const Counts<T>)`.

If the meaning is wrong for every type argument, such as `HashMap<f32, T>`, the declaration of the alias is an error.

### Interfaces

An interface declares a set of functions that a type can implement. A declared type implements an interface only through an explicit declaration. Having functions with matching names and signatures is not enough.

```
interface Comparable {
    fn compare(self: *const Self, other: *const Self) -> Ordering
}

implement Comparable for Enemy {
    fn compare(self: *const Self, other: *const Enemy) -> Ordering { ... }
}

fn sort<T: Comparable>(items: []T) { ... }
```

#### Provided Functions

A function in an interface can have a body. An implementation then does not have to declare the function, and uses the body from the interface if it does not:

```
interface Allocator {
    // must be implemented
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)

    // provided: these call the functions above
    fn create<T: Default>(self: *Self) -> *T { ... }
    fn create<T>(self: *Self, value: T) -> *T { ... }
    fn free<T>(self: *Self, ptr: *const T) { ... }
    ...
}
```

An implementation can replace a provided function with its own version, unless the function has type parameters. A `dyn` value finds functions in a fixed table, which cannot hold a version for every type argument, so a call through `dyn` would miss the replacement.

A provided function with type parameters can be called through a `dyn` value, because its body is known. A function with type parameters but no body cannot.

#### Required Interfaces

An interface can require others, which are written after its name and joined with `+`:

```
interface Widget: Named + Display {
    fn width(self: *const Self) -> i32
    fn describe(self: *const Self) { print(f"{self.name()}: {*self}") }
}
```

A type can implement `Widget` only if it also implements `Named` and `Display`. Each has its own `implement` declaration. Otherwise the implementation of `Widget` is a compile error.

A type parameter that requires `Widget` therefore has everything that `Widget` requires, directly or through other interfaces. The functions with a body in `Widget` can use it too. This gives a short name to a long list of requirements:

```
interface Number: Default + Comparable + Add<Self, Result = Self> + Mul<Self, Result = Self> {}
implement Number for f32 {}

fn sum_of_squares<T: Number>(items: []const T) -> T {
    var total: T = default()
    for x in items { total += x * x }
    total
}
```

Even an interface without functions of its own must be implemented by a declaration, as here for `f32`.

An interface cannot require itself, directly or through others, and it cannot require a [function type](#function-types).

#### Member Types

An interface can declare types as well as functions. Each implementation then states which type it uses:

```
interface Iterator {
    type Item
    fn next(self: *Self) -> ?Self.Item
}

implement Iterator for Countdown {
    type Item = i32
    fn next(self: *Self) -> ?i32 { ... }
}
```

A member type is decided by the implementation, while a type parameter is chosen by the code that uses the interface. A type can therefore implement `Mul<f32>` and `Mul<Vec2>`, but can implement `Iterator` only once, with one `Item`.

Inside the interface and its implementations, a member type is written `Self.Item`. A member type of an implementation can mention others of the same implementation, in any order, but cannot depend on itself. In generic code, it is written with the name of the type parameter. A requirement can state what the member type must be, or what it must implement:

```
fn first<I: Iterator>(it: *I) -> ?I.Item { it.next() }
fn total_health<I: Iterator<Item = Enemy>>(it: I) -> i32 { ... }

interface Iterable {
    type Iter: Iterator
    fn iter(self: *const Self) -> Self.Iter
}
```

The functions of an interface can be called on a member type that is known to implement it, as on a type parameter:

```
interface Loader {
    type Settings: Default
}

fn settings<L: Loader>() -> L.Settings { L.Settings.default() }
```

These rules follow for other features:

- If a type parameter requires two interfaces that both have a member type `Item`, `T.Item` is a compile error. So is `A.Item` if a block such as `implement<T> Family<T> for A` gives `A` the interface for many types.
- A more [specific implementation](#specialization) must use the same member types as the general one that it replaces, so that code that uses the general one stays correct.
- A `dyn` type must state every member type, as in `dyn Iterator<Item = Enemy>`.
- A [type join](#type-joins) implements an interface with member types only if they are the same for all of its types. In generic code, they must be known to be the same.
- An implementation with `via` uses the member types of the embedded field.
- With `via` and in a type join, `Self` is another type than for the field or for the types of the join. If the interface requires something with `Self`, as in `type Item: Partner<Self>`, it must be true for both.
- A member type does not tell which type it belongs to, because many types can have the same one. `implement<I: Iterator> Display for I.Item` is therefore a compile error: from an `i32`, the compiler could not find `I`.

In front of a member type, a known type can stand as well: `Countdown.Item` is `i32`.

#### Member Types with Type Parameters

A member type can have type parameters of its own. An implementation then chooses a whole family of types, and one type parameter is enough to pass it on:

```
interface Bag<T> {
    fn empty() -> Self
    fn add(self: *Self, value: T)
}

interface Storage { type Of<T>: Bag<T> }

struct Lists {}
implement Storage for Lists { type Of<T> = List<T> }

struct World<S: Storage> { names: S.Of<string>, health: S.Of<i32> }

fn new_world<S: Storage>() -> World<S> {
    World { names: S.Of<string>.empty(), health: S.Of<i32>.empty() }
}
```

`World<Lists>` keeps everything in lists. The type parameters can have requirements, as in `type Table<K: Hash + Equal, V>`. These can mention `Self`, the type parameters of the interface, and other member types, but not the member type itself. What a member type requires cannot depend on itself either, as in `type Of<T>: Iterator<Item = Self.Of<T>.Item>`.

An implementation follows these rules:

- It has the same number of type parameters. Their names can be different, but not the ones of the type parameters of the block.
- A type parameter cannot require more than in the interface. It has only the requirements that are written, so a `HashMap<K, V>` needs `type Table<K: Hash + Equal, V>` here too.
- The type must implement what the interface requires for every possible argument, not only for the ones that the program uses.
- If two functions of the interface differ only in the arguments of a member type, as in `Self.Of<i32>` and `Self.Of<string>`, the implementation must keep them different.

A use states all type arguments, and they must meet the requirements of the interface. `S.Of` alone is not a type. In generic code, `S.Of<A>` and `S.Of<B>` are known to be the same type only if `A` and `B` are. The compiler also does not assume that they are different, because an implementation can make them equal.

A requirement can state the member type for certain arguments, and give it a name. The arguments must meet what the interface requires. If that mentions `Self`, the compiler checks it where it knows the type. The generic code itself can rely on it, so `S.Of<i32>` is allowed there. Here, `World<S>` can be compared if both of its containers can:

```
implement<S: Storage<Of<string> = N, Of<i32> = H>, N: Equal, H: Equal> Equal for World<S> {
    fn equal(self: *const Self, other: *const Self) -> bool {
        self.names == other.names && self.health == other.health
    }
}
```

The rules for other member types apply here too, with these additions:

- An interface with such a member type cannot be used with `dyn`.
- A more specific implementation, and every type of a type join, must have the same member type for all arguments.
- `via` cannot pass on a function that mentions `Self` in the arguments of a member type, as in `Self.Of<Self>`.
- Neither an argument nor the type itself can be [owned](#owned-structs).

The meaning of a member type can lead to another one. With `type To<F: Apply> = F.To<F>` for a type `Itself`, `Itself.To<Itself>` always leads to itself, so it is a compile error. The compiler gives up after 64 member types that lead to each other, after 10000 in total, or if the type has more than 10000 parts. The error is at the same place as for a type that [contains itself](#structs). It does not matter whether the member type is behind a pointer, also in a field of another type. If a type points to larger and larger versions of itself, the compiler looks at 8 of them.

#### Extending Types

Code adds methods to a type only by implementing an interface for it. The type can be defined in the same module or elsewhere. The functions of the interface can then be called on a value of the type with dot notation, wherever the interface is in scope.

The interface can be anonymous. An implementation without an interface name declares an interface and implements it in one step:

```
implement Vector3 {
    fn to_screen(self, camera: *const Camera) -> Vec2 { ... }
}

// is equivalent to
interface <unnamed> {
    fn to_screen(self, camera: *const Camera) -> Vec2
}
implement <unnamed> for Vector3 {
    fn to_screen(self, camera: *const Camera) -> Vec2 { ... }
}

position.to_screen(camera)
```

A block can also add methods to every type that implements an interface, by using a type parameter as the type:

```
implement<I: Iterator> I {
    fn count(self) -> usize { ... }
}
```

An anonymous interface has no name, so it cannot be used as a requirement on a type parameter or with `dyn`. In every other way it follows the same rules as a named interface.

If an anonymous block is in the same module as the type, its methods are always in scope. Otherwise they come into scope when the module that declares the block is imported.

#### Automatic Implementations

For the interfaces in this table, the compiler can write the implementation. A program requests it with an `implement` declaration that has no body:

```
implement Equal for Vec2      // compares every field

implement Equal for Entity {  // written by hand
    fn equal(self: *const Self, other: *const Self) -> bool { self.id == other.id }
}
```

| Interface | Used for | Automatic implementation |
| --- | --- | --- |
| `Equal` | `==` and `!=` | every field is equal |
| `Comparable` | `<`, `<=`, `>`, `>=` | compares the fields in the order in which they are declared |
| `Hash` | hashing | combines the hashes of every field |
| `Display` | conversion to text | the name of the type and every field; for an enum, the name of the variant and its contents, if it has any |
| `Default` | `default()` | the default value of each field, or the `Default` of its type if the field has none |
| `Free` | giving a value back | frees the fields, as described in [Freeing Values](#freeing-values) |

`Free` has rules of its own. For the other interfaces, the type of every field must implement the interface, except that `Default` does not require this of a field that has a default value. Otherwise the request is a compile error. For an enum, the automatic `Default` is the first variant that is declared. If that variant carries data, the type of each value in it must implement `Default`, or have a default value if it is a named field. For an enum, two values are equal if they hold the same variant and its contents are equal. A variant that is declared earlier is ordered before one that is declared later, unless the enum has [numbers](#enums-with-numbers). Then the numbers decide the order.

For a [`bits` type](#bits), most automatic implementations use the integer and not the fields, so the types of the fields do not have to implement the interface:

- `Equal` and `Hash` use the whole integer, including the unnamed bits.
- `Default` is a value whose bits are all 0, even if the `Default` of a field's type is another one.
- `Display` writes every field, whose type must implement `Display`. If an unnamed bit is 1, the unnamed bits follow, as in `InitFlags { audio: true, video: false, _: 0x100 }`.
- `Comparable` has no automatic implementation, because the order of the bits rarely means anything.
- `Free` has none either, because the fields are only parts of an integer.

`Display` and `Hash` pass their result on piece by piece, so an implementation does not allocate memory:

```
interface Display { fn display(self: *const Self, out: dyn Writer) }
interface Writer { fn write(self: *Self, text: string) }

interface Hash { fn hash(self: *const Self, hasher: dyn Hasher) }
interface Hasher { fn write_bytes(self: *Self, bytes: []const u8) }
```

The automatic `Display` writes a value in the same form as in a program, except that strings and characters have no quotes:

| Value | Text |
| --- | --- |
| a struct | `Vec2 { x: 1.0, y: 2.0 }` |
| a variant | `Empty`, `Coin(5)`, `Some(4)` |
| a tuple | `(1, true)` |
| an array or slice | `[1, 2]` |
| unit | `()` |

A floating-point number is written with the fewest digits that identify it among the values of its type, and always with a `.`. Very large and very small numbers have an exponent: `1.0`, `0.1`, `1.0e20`.

For example, an implementation of `Display` can use a formatted literal:

```
implement Display for LevelError {
    fn display(self: *const Self, out: dyn Writer) {
        match *self {
            case .NoCat => out.write("the level has no cat")
            case .BadLine(n) => f"line {n} is not valid".display(out)
        }
    }
}
```

`compare` returns an `Ordering`, which is declared as `enum Ordering { Less, Equal, Greater }`.

A type that does not implement `Equal` cannot be compared with `==`, and a type that does not implement `Comparable` cannot be ordered. `a != b` always means the opposite of `a == b`.

Comparing an `Option` with `.None` only checks whether there is a value. It is therefore allowed even if the type of the value does not implement `Equal`.

`equal` and `compare` take pointers, so comparing two variables normally copies neither. An operator passes the addresses itself, and keeps an operand that has no variable in [temporary storage](#temporary-storage). A direct call needs a `&`, as in `a.compare(&b)`. If evaluating the right operand could change the left one, the operator compares a copy that was made before.

The built-in types implement these interfaces. A type that contains others, such as `[]T` or `?T`, implements an interface only if they do.

| Type | `Equal` | `Comparable` | `Hash` | `Display` | `Default` |
| --- | --- | --- | --- | --- | --- |
| integers | yes | yes | yes | yes | 0 |
| `f32`, `f64` | yes | yes | no | yes | 0.0 |
| `bool` | yes | no | yes | yes | `false` |
| `char` | yes | yes | yes | yes | no |
| `string` | yes | yes | yes | yes | `""` |
| pointers | yes | no | yes | no | no |
| slices | yes | no | yes | yes | no |
| arrays | yes | no | yes | yes | the default value of each element |
| `Option` | yes | no | yes | yes | `.None` |
| `Result` | yes | no | yes | yes | no |

Numbers are compared by value, strings by their text, and pointers by address. Slices are compared by their contents, so the time that a comparison takes depends on their length.

The operators `==` and `<` on floating-point types follow the IEEE 754 standard. In particular, a value that is not a number (NaN) is not equal to itself. `Comparable.compare` orders NaN after every other value, so that sorting always has a defined result.

Floating-point types do not implement `Hash`, so a struct with a floating-point field cannot request it. The standard library provides `OrderedFloat`, a type that holds a floating-point value and can be compared and hashed consistently.

#### Implementations Without a Declaration

The compiler provides some implementations for types that have no declaration of their own:

- Functions and closures implement the [function type](#function-types) that matches them.
- A [tuple](#tuples) implements the interfaces listed there, if all of its elements do.
- Options, tuples, and arrays implement `Free` as described in [Freeing Values](#freeing-values-with-parts).
- A [type join](#type-joins) implements an interface if all of its types do, and if every function of the interface can be called through a `dyn` value. For `Equal` and `Free`, the first condition is enough. A call uses the implementation of the type that the value holds.
- A [`dyn` value](#interface-values) implements its own interface under the condition given there.

Every other implementation must be declared.

#### Where Implementations Are Declared

An implementation can be declared in any module, including one that defines neither the interface nor the type. A program can therefore connect two libraries that do not know about each other.

A program can contain only one implementation of a named interface for a given type. If the interface has type parameters, each combination of type arguments counts separately, so `Mul<f32>` and `Mul<Vec2>` can both be implemented for `Vec2`. A second implementation is a compile error, even if it is in a different module. The implementation applies in the whole program, so a type implements an interface in the same way everywhere.

Implementations that apply to different sets of types are not duplicates, even if the sets overlap (see [Specialization](#specialization)). Two anonymous blocks for the same type are not duplicates either, because each one implements an interface of its own.

#### Default Values

A type that has a natural default value can implement `Default`:

```
interface Default {
    fn default() -> Self
}
```

A call to `default()` without the name of a type gives the default value of the type that the context expects:

```
fn load_level(path: string, a: dyn Allocator = default()) -> Result<Level, LoadError> { ... }

let a: dyn Allocator = default()  // the heap
```

If the context does not determine a type, the call is a compile error. The default value of `dyn Allocator` is the general-purpose heap allocator.

`default` is a keyword only at the start of a `match` arm, so it does not conflict with this function.

#### Specialization

More than one implementation of an interface can apply to the same type. The most specific one is used, and a tie is a compile error. This is the same rule that selects between overloaded functions (see [Function Overloading](#function-overloading)).

```
implement<T: Copy> Copy for List<T> { ... }  // general
implement Copy for List<u8> { ... }          // used for List<u8>
```

The choice depends on the actual type, including inside generic code. A generic function that requires `T: Copy` uses the second implementation when `T` is `List<u8>`.

#### Interface Values

An interface value holds a value whose type is known only at runtime. Its type is written `dyn` followed by the name of the interface.

```
fn draw_all(widgets: []dyn Widget) { ... }    // elements can have different types
fn draw_all<T: Widget>(widgets: []T) { ... }  // all elements have the same type
```

A `dyn` value consists of two pointers: one to the underlying value, and one to a table of the functions that implement the interface for its type. A call through a `dyn` value looks up the function in that table at runtime.

Creating a `dyn` value does not allocate memory and does not copy the underlying value. As with any reference, the programmer is responsible for keeping the underlying value alive.

A pointer converts to a `dyn` value automatically. If `Arena` implements `Allocator`, a `*Arena` can be used where a `dyn Allocator` is expected:

```
fn load_level(path: string, a: dyn Allocator = default()) -> Result<Level, LoadError> { ... }

load_level("intro.lvl", &level_arena)
```

The `&` shows that the function receives a reference. A value that is not a pointer converts only to a `dyn const` type, and only in the places described in [Temporary Storage](#temporary-storage).

`dyn const Widget` is an interface value that cannot change its underlying value. A `*const T` converts to `dyn const Widget` but not to `dyn Widget`, and a `dyn Widget` converts to `dyn const Widget`. Only functions that do not need a writable `self` can be called through it.

A function that takes another `Self` or returns one, such as `Comparable.compare`, cannot be called through a `dyn` value, because the type of the other value is not known during compilation. [`Free.free`](#freeing-values) cannot either, because a `dyn` value refers to something that something else owns. The other functions of the interface can still be called.

`dyn Widget` implements `Widget` if every function of `Widget` can be called through a `dyn` value. It can then be used as the type argument of generic code that requires `Widget`.

A `dyn` value can also call the functions of every interface that its interface [requires](#required-interfaces), and implements these interfaces under the same condition. `dyn Widget` implements `Widget` only if this condition is true for everything that `Widget` requires. The type must know every member type, so an interface such as `interface Reader: Iterator` cannot be used with `dyn`, but `interface Reader: Iterator<Item = u8>` can.

A `dyn` value does not convert directly to the `dyn` type of a required interface, because its table is for its own interface. A reference to the `dyn` value converts, since the value implements the required interface. The new value then refers to the variable that holds the first one, so that variable must stay alive:

```
let widget: dyn Widget = &button
let named: dyn Named = widget   // error
let named: dyn Named = &widget  // allowed: each call goes through both tables
```

An interface name without `dyn` is not the type of a value. It can only state a requirement on a type parameter.

### Option

`Option<T>` is the type of a value that might be missing. It is an ordinary generic discriminated union with two variants: `Some`, which carries a `T`, and `None`, which carries nothing. The unary type operator `?` is shorthand for it: `?T` means `Option<T>`.

A program must check that the value is present before it can use the `T` (see [Unwrapping](#unwrapping)).

```
fn find_target(e: *Enemy) -> ?*Player { ... }

if let target = find_target(enemy) {
    attack(target)  // target is a *Player
}
```

A `T` converts to a `?T` automatically, and becomes the value that `Some` carries:

```
var target: ?*Player = player  // the same as .Some(player)
target = .None
```

The short form of a variant can also name a variant of the `T`, as in `let color: ?Color = .Red`. This works wherever a value would convert automatically: for an `Option`, for the success of a `Result`, and for an enum in a [type join](#type-joins). If several types in a join have the variant, the name of the enum must be written.

`?*T` has the same size as `*T`. The missing case is represented as a null pointer.

### Closures

A closure is a function value that uses local variables from an enclosing scope. It is said to capture those variables.

```
let range = 10.0
let nearby = enemies.iter().filter(e => distance(e, player) < range)  // captures range and player
```

A closure is written as its parameters, followed by `=>` and its body. The body is an expression, which can be a block. Parentheses around the parameters are optional if there is exactly one parameter and its type is not written.

```
e => e.is_alive()
(sum, e) => sum + e.health
(e: Enemy) => e.is_alive()
() => { score_changed() }
```

A parameter can be a pattern, as in a [declaration](#destructuring). A tuple pattern has its own parentheses, inside those of the parameter list:

```
(a, b) => a + b     // two parameters
((a, b)) => a + b   // one parameter, which is a tuple
```

A closure stores its captures in the closure value itself, in the same way that a struct stores its fields. Creating a closure does not allocate memory.

Each closure has its own type, because different closures store different captures. Code that accepts a closure uses the same two mechanisms as for any interface:

- **A type parameter.** The function to call is known at compile time, and the call can be inlined.
- **A `dyn` value.** Closures with different types can be used interchangeably, for example in a list of event handlers. The programmer chooses where each closure is stored, and keeps it alive while it is in use.

#### Function Types

`fn(A, B) -> R` is an interface. It is implemented by every function and closure that takes parameters of types `A` and `B` and returns an `R`. If the function returns nothing, `-> R` can be left out.

```
fn filter<T, F: fn(T) -> bool>(items: []T, keep: F) { ... }  // chosen at compile time
var handlers: List<dyn fn(Event)> = ...                      // chosen at runtime
```

As with any interface, a function type can state a requirement on a type parameter or be used with `dyn`, and it is not the type of a value on its own.

Calling a function never changes the function value itself, because its captures are fixed. `dyn fn` is therefore always `const`, and `dyn const fn` means the same. A function, a closure, or any pointer to one converts to it, in the same way as for other `dyn const` types:

```
struct Button { on_click: dyn fn(i32) }

let start = (level: i32) => load(level)
let button = Button { on_click: &start }
button.on_click(3)  // calls the function in the field
```

A call such as `button.on_click(3)` calls the value of a field if the type has no method with that name. If it has both, and the module can see the field, the call is a compile error, and `(button.on_click)(3)` calls the value of the field.

A function value implements only the function type that has exactly its parameter types and return type. Automatic conversions do not apply to them, with two exceptions.

The first one is a function that only reads. If a function type has a parameter `*T`, a function that takes a `*const T` implements it too, because the caller gives it a pointer that can do more than the function needs. The same applies to `[]T` and `[]const T`, and to `dyn fn`:

```
struct Row { speed: i32 }

fn speed(row: *const Row) -> ?i32 { row.speed }
fn select<T, F: fn(*Row) -> ?T>(row: *Row, f: F) -> ?T { f(row) }

select(&row, speed)  // the same as select(&row, r => speed(r))
```

The reverse is a compile error, because a function that takes a `*T` could change what the caller only wants to show. The exception is only for the parameter itself, and not for a pointer inside of another type, such as `?*T` or `**T`, or for the return type. If several functions have the name, one with exactly the needed parameters is chosen before one that only reads.

The second one is [`Never`](#never), which converts to every type. A function that takes an `i32` can therefore be used where a `fn(Never)` is needed. This also applies to a `Never` inside a tuple, an option, or a `Result`, and behind a pointer if nothing can be there. If a parameter has no values, nothing can call the function, so a `Never` in the return type can be another type too. Generic code needs this: in a function with `I: Iterator<Item = i32>`, the closure in `it.map(v => v + 1)` takes an `i32`, but `map` expects one that takes an `I.Item`, which is `Never` if `I` is.

A closure gets its type from the place where it is used, so its body is checked against the return type that is needed there, like the body of a named function. If that type is a `Result` or an option, the body can give just the value, even if the type arguments are not known yet. An error type that nothing decides is `Never`, because the closure cannot fail. A closure that always leaves in another way, such as with `panic`, has no result, so a result type that nothing decides is `Never` too:

```
enum RetryError<E> { TooManyTries(E), Cancelled }

fn retry<R, E, F: fn() -> Result<R, E>>(body: F) -> Result<R, RetryError<E>> { ... }

retry(() => load(path)?)  // E is the error type of load
retry(() => 5)            // E is Never, so the only possible error is Cancelled
retry(() => { panic("not written yet") })  // R and E are Never
```

`retry` adds an error of its own to the errors of the closure. With the enum, a caller can tell them apart even if the closure calls `retry` too. A [type join](#type-joins) such as `E | Cancelled` is simpler, but it cannot show whether `retry` or the closure was cancelled.

The compiler provides the implementations of function types (see [Implementations Without a Declaration](#implementations-without-a-declaration)).

#### Capture Mode

A closure captures a variable by copy unless the closure lists it as a reference. A copy is made when the closure is created, so later changes to the original variable do not affect it.

```
var total = 0
enemies.iter().for_each([&total] e => { total += e.health })
print(total)  // the sum
```

Inside the closure, a variable captured by reference refers to the original variable. The programmer is responsible for making sure that the closure is not used after the variable's scope ends. The compiler does not reject a closure because a captured reference might dangle.

A variable captured by copy is fixed inside the closure, even if the original was declared with `var`. If the closure above did not list `&total`, the assignment to `total` would be a compile error.

### Result

`Result<T, E>` is the type of an operation that can fail. It is an ordinary generic discriminated union with two variants: `Ok`, which carries a `T` and means success, and `Err`, which carries an `E` and means failure.

A function reports a failure that its caller is expected to handle by returning a `Result`. CatLang has no exceptions. See [Error Propagation](#error-propagation).

A `T` converts to a `Result<T, E>` automatically, and becomes the value that `Ok` carries. A failure must be written with its variant:

```
fn find_level(id: usize) -> Result<Level, LoadError> {
    if id >= levels.len() { return .Err(.BadId) }
    levels[id]  // the same as Result.Ok(levels[id])
}
```

A call that ignores a returned `Result` is a compile error (see [Unused Values](#unused-values)). A bug, such as an out-of-bounds index, is not reported with a `Result` (see [Runtime Checks](#runtime-checks)).

## Memory and Concurrency

### Memory Management

Memory management is explicit: a program allocates and frees memory through allocators, and nothing else reclaims memory on its behalf.

An allocator is an ordinary value of a type that implements the `Allocator` interface, and a function receives one as an ordinary parameter. The parameter's type is normally `dyn Allocator`, so that the function does not have to be generic. The language has no special rule for passing allocators.

A general-purpose heap allocator is globally available. It is the [default value](#default-values) of the type `dyn Allocator`, so `default()` gives the heap wherever a `dyn Allocator` is expected. A function definition can also make it the default value of an allocator parameter (see [Default Parameter Values](#default-parameter-values)). A call that omits the argument then uses the heap. If the definition gives no default, the caller must pass an allocator.

A program defines its own allocators, such as arenas and pools, by implementing `Allocator`.

Allocated memory needs a starting value, as a variable does:

```
let a1 = a.create(Level { ... })      // the given value
let a2 = a.create<Level>()            // the default value: Level must implement Default
let a3 = a.create_uninit<Level>()     // no defined value, as with uninit
```

If an allocator cannot provide the memory that a program asks for, the program stops with an error message. An `unchecked` block does not change this. Code that expects to run out of memory, for example when it uses a pool of a fixed size, can call a version that returns a `Result` instead:

```
let level = a.create<Level>()              // stops the program on failure
let level = a.try_create<Level>()?         // returns the failure to the caller
```

An implementation of `Allocator` must declare two functions:

| Function | Effect |
| --- | --- |
| `alloc(size, align)` | allocates `size` bytes with the given alignment, or returns `.None` |
| `free_bytes(ptr, size)` | frees memory that `alloc` returned |

The interface provides the others:

| Function | Effect |
| --- | --- |
| `create<T>()` | allocates a `T` with its default value |
| `create(value)` | allocates a value |
| `create_uninit<T>()` | allocates a `T` without a defined value |
| `take(ptr)` | gives the value, and frees its memory |
| `create_slice(count, value)` | allocates a slice of `count` copies of a value |
| `create_slice_uninit<T>(count)` | allocates a slice of `count` elements without defined values |
| `free(ptr)` | frees one value |
| `free_slice(slice)` | frees a slice |

Each provided function that allocates has a version that starts with `try_`, such as `try_create`. It returns a `Result` with the error type `OutOfMemory`.

`free` and `free_slice` work out the number of bytes from the type and the length. Memory from `create_slice` or `create_slice_uninit` must therefore be freed with `free_slice`, and must be the whole slice that was allocated.

The programmer is responsible for the validity of references. The compiler does not prove that a reference points to live memory, and it does not reject a program because a reference might outlive its memory.

Debug builds detect use-after-free and memory leaks at runtime. Release builds do not perform these checks. A debug build stops the program when it detects a use-after-free, in the same way as a failed [runtime check](#runtime-checks). It also stops the program if memory is freed twice, if the number of bytes that are freed is not the number that was allocated, or if the memory does not come from the heap. When the program ends, a debug build reports memory leaks, which do not change the exit code. The checks apply to memory from the heap, and not to the parts of it that another allocator gives out. A platform without an operating system does not perform them. In a release build, the behavior of a program after a use-after-free is undefined.

### Copying

Assigning a value, passing it as an argument, or capturing it in a closure copies it. A copy of a struct copies its fields and does nothing else. No other code runs, and memory that the fields point to is not copied.

Two copies of a value that contains a pointer therefore refer to the same memory. For example, two copies of a `List` share the same elements, and freeing both is a bug.

A struct that is declared with `owned` cannot be copied.

### Owned Structs

A value of an `owned struct` always has exactly one owner, and the program must say what happens to it in the end. Such a struct suits something that has to be given back exactly once, such as memory, a file, or a sound:

```
owned struct Sound { private id: u32 }

implement Sound {
    fn load(path: string) -> Result<Sound, IoError> { ... }
    fn play(self: *Self, volume: f32) { ... }
}
implement Free for Sound {
    fn free(self) {
        let Sound { id } = self  // takes the sound apart, so there is no sound any more
        mixer.release(id)
    }
}
```

`owned` is part of the declaration of the type. Where the type is used, nothing marks it. In this section, an owned value is a value of an owned struct, or an `Option`, a `Result`, or a tuple that contains one.

The rules are checked during compilation and have no cost at runtime. They apply to local variables, which include parameters and `self`. Global variables and memory that is reached through a pointer are not tracked.

#### Moving

Where another value would be copied, an owned value is moved. The variable that held it is then empty, and using it is a compile error:

```
let jump = Sound.load("jump.wav")?
let effect = jump    // moves the sound
jump.free()          // error: jump was moved to effect
effect.free()        // allowed: free takes self, so this moves the sound into free
```

Assigning a value, passing it as an argument, storing it in a field, and returning it all move it. A method that takes `self` receives the value, so calling it moves the value too. A method that takes a pointer, such as `play`, only uses it. A value can be moved out of a `let` variable, because this does not change the value.

An empty `var` variable can be assigned a new value, and can then be used again. Assigning to a variable that is not empty is a compile error, because the old value would be lost:

```
var music = Sound.load("menu.wav")?
music = Sound.load("level.wav")?  // error: music still holds a sound
```

Only a whole variable can be moved. Moving a value out of a field, out of a global variable, or from behind a pointer is a compile error, and so is assigning an owned value to one of these places. [`replace`](#replacing-a-value) does both at once.

#### Unfinished Expressions

While an expression holds an owned value that has not reached its destination, no later part of the expression can leave it, for example through `?` or `return`. Nothing would own the value then:

```
let pair = (Sound.load("a.wav")?, Sound.load("b.wav")?)  // error: the second ? would lose the first sound
play_both(jump, Sound.load("b.wav")?)                    // error: jump was moved already
```

Each value needs a variable first, so that an [`errdefer`](#owned-values-and-defer) can free it:

```
let a = Sound.load("a.wav")?
errdefer a.free()
let b = Sound.load("b.wav")?
let pair = (a, b)
```

#### Replacing a Value

`replace(place, value)` stores a new value behind a pointer, and gives the old one. Nothing is lost or left empty, so it works where moving and assigning do not:

```
fn change_music(game: *Game, path: string) -> Result<(), IoError> {
    let next = Sound.load(path)?
    let old = replace(&game.music, next)
    old.free()
}
```

If the field is an `Option`, `.None` can take the place of the value:

```
if let music = replace(&game.boss_music, .None) { music.free() }
```

`replace` works for every type, owned or not. Like [`forget`](#the-end-of-an-owned-value), it is part of the language and needs no import, so a program cannot declare another function with this name.

#### The End of an Owned Value

When control leaves the block of a variable, the variable must be empty. This applies to every way of leaving it, including `return`, `break`, `continue`, and [error propagation](#error-propagation):

```
fn preview_file(path: string) -> Result<(), IoError> {
    var sound = Sound.load(path)?
    sound.play(1.0)
    wait_for_key()?  // error: if this fails, sound is never moved
    sound.free()
}
```

It does not apply when the program stops, for example through `panic`.

A value can be moved any number of times, but it ends exactly once. There are two ways to end it:

- **Taking it apart.** A [pattern](#destructuring) with the fields of the struct gives a variable for each field, and the struct no longer exists. An owned field is moved into its variable, which must then be emptied as well. Only code that can see all the fields can do this. If a struct has a private field, other modules therefore have to call a function of its own module, such as `free`.
- **Forgetting it.** `forget(sound)` ends the value without running any code. Every module can do this with every owned value. It says that nothing needs to be given back, for example because the memory belongs to an arena.

`_` never ends an owned value. Wherever it would lose one, as in `_ = sound`, it is a compile error.

#### Where Paths Join

Wherever two paths through a function join, each variable must be empty on all of them or on none:

```
if is_muted { sound.free() }  // error: sound is empty only if is_muted is true
sound.play(1.0)
```

Paths join after an `if` or a `match`, after the right side of `&&`, `||`, or `??`, and after a loop, where every `break` meets the normal end. They also join at the start of a loop, where every further step meets the first one. The body of a loop therefore cannot move a variable from outside the loop, unless it then assigns a new value to it or leaves the loop.

A path that ends, for example with `return`, does not join the others.

#### Owned Values and Defer

A [deferred statement](#defer) that moves a variable does so when the block ends. The variable can be used until then, but it cannot be moved by anything else. A deferred statement cannot assign an owned value to an empty variable, because nothing could end the value after that.

```
var sound = Sound.load(path)?
defer sound.free()
sound.play(1.0)      // allowed
wait_for_key()?      // allowed: sound is also freed if this fails
```

An [`errdefer`](#errdefer) moves the variable only if the function returns a failure. On every other path, something else must move it:

```
fn load_sounds() -> Result<(Sound, Sound), IoError> {
    let jump = Sound.load("jump.wav")?
    errdefer jump.free()
    let land = Sound.load("land.wav")?  // on failure, jump is freed
    (jump, land)                        // on success, the caller owns both
}
```

After that move, the function must not return a failure while the `errdefer` is active, because the `errdefer` would then use an empty variable. This includes a `Result` that comes from somewhere else, because it could be a failure:

```
errdefer jump.free()
return register(jump)  // error: if register fails, jump is already empty
```

A function that takes an owned value is responsible for it, even if the function fails. A block limits the `errdefer` to the part before the call:

```
let jump = {
    let sound = Sound.load("jump.wav")?
    errdefer sound.free()
    check(&sound)?
    sound
}
return register(jump)  // allowed: no errdefer is active any more
```

#### Patterns

A `match` moves the matched value if one of its patterns gives a name to an owned part without `&`. Otherwise it only looks at the value, and the variable keeps it:

```
match sound {  // sound is a ?Sound, and keeps its value
    case .Some(&s) => s.play(1.0)
    case .None => {}
}

match sound {  // moves the value, so sound is empty after this
    case .Some(s) => s.free()
    case .None => {}
}
```

The same rule applies to `if let` and `while let`.

A `match` that only looks can also be used on a field, a global variable, or a value behind a pointer. One that moves cannot, because only a whole variable can be moved:

```
match game.boss_music {
    case .Some(&s) => s.play(1.0)  // allowed
    case .None => {}
}
```

A `match` that moves the value must not lose an owned part of it. The following are compile errors:

- `_` in place of an owned part
- a `default` arm, or an `if let` whose pattern does not match, if the value could then still contain an owned part
- a name with `&` for an owned part
- a guard that moves a name from its pattern

An owned value that has no variable, such as the result of a call, has no other owner. A `match` on it therefore always counts as one that moves it:

```
match Sound.load(path) {
    case .Ok(_) => print("loaded")  // error: this would lose the sound
    case .Err(e) => print(e)
}
```

The operators `?`, `!`, and `??` move the value that they are applied to. `??` is a compile error if the failure that it drops is owned. The methods of `Option` and `Result` are not available if the value is owned.

#### Owned Values Without a Variable

An owned value cannot be kept in [temporary storage](#temporary-storage), because nothing could move it out again before the block ends. Every use that needs this storage is a compile error:

```
play_once(&Sound.load(path)?)     // error: nothing could free this sound

let sound = Sound.load(path)?
defer sound.free()
play_once(&sound)                 // allowed
```

This applies to `&`, to a method that takes a pointer, and to the conversion to a `dyn const` type. To convert an owned value in a variable, write the `&`, so that the result refers to the variable and not to a copy.

#### Comparing Owned Values

The operators `==`, `!=`, `<`, `<=`, `>`, and `>=` only look at their operands, so they do not move an owned value. For example, if `Sound` implements `Comparable` by duration:

```
if jump < land { print("jump is shorter") }
jump.free()                       // allowed: jump still holds its sound
```

The type must implement `Equal` or `Comparable`, as any other type must. Two more rules follow from the ones above:

- An operand must be a variable or a part of one. `jump == Sound.load(path)?` is a compile error. `.None` is allowed, as in `sound == .None`, because it contains nothing that could be lost.
- If evaluating the right operand could change the left one, the operator would need a [copy](#automatic-implementations) of the left one. `jump == change(&jump)` is therefore a compile error. Store the right operand in a variable first.

#### Where Owned Values Can Be Stored

A struct with an owned field must be declared with `owned` too:

```
struct Level { music: Sound }        // error: Level must be declared with `owned`
owned struct Level { music: Sound }  // allowed
```

Apart from that, `Option`, `Result`, and tuples are the only types that can contain an owned value. The following are compile errors:

- a type argument that is an owned type, such as `List<Sound>`, except where [`maybe_owned`](#owned-type-arguments) allows it. This includes the type arguments and member types of interfaces
- an array, a variant of any other enum, or a [type join](#type-joins) that contains an owned value
- a closure that captures an owned value by copy, or that moves one that it captured by reference
- an owned value in a [formatted literal](#formatted-literals), which copies its values. `{&sound}` shows the value without a copy
- `uninit` as an owned value

A pointer to an owned value is an ordinary value, so `List<*Sound>` is allowed.

A global variable can hold an owned value. Because it is not tracked, nothing has to end the value before the program ends. It usually starts as `.None`:

```
global var game: ?Game = .None

fn start(next: Game) {
    if let old = replace(&game, .Some(next)) { old.free() }
}
```

The [starting value](#starting-values-for-each-thread) of a `global thread var` cannot contain an owned value, because every thread would own the same one.

#### Owned Values on the Heap

An allocator can store an owned value and give it back:

```
let level = a.create(Level { music })  // moves the value to the heap. level is a *Level
level.music.play(1.0)

let last = a.take(level)               // moves the value out, and frees its memory
last.free()
```

`a.free(level)` is a compile error, because it would free the memory and lose the value. `try_create` does not accept an owned value, because the value would be lost if there is no memory for it.

The pointer is an ordinary value, so the compiler does not check that `take` is called, or that it is called only once. An [`Owned<*Level>`](#owning-any-value) adds both checks, as long as the program does not copy the pointer out of it.

#### Owned Type Arguments

A type parameter stands only for types that can be copied, unless it is declared with `maybe_owned`. It then also accepts owned types:

| Function | Effect |
| --- | --- |
| `fn replace<T: maybe_owned>(place: *T, value: T) -> T` | stores a value, and gives the old one |
| `fn forget<T: maybe_owned>(value: T)` | ends a value without running any code |
| `fn create<T: maybe_owned>(self: *Self, value: T) -> *T` | of `Allocator`: moves a value to new memory |
| `fn take<T: maybe_owned>(self: *Self, ptr: *T) -> T` | of `Allocator`: moves a value out, and frees its memory |

`maybe_owned` is not an interface. Other requirements limit which types are accepted, but this one accepts more. In return, the body must follow the rules for owned values in every use of `T`. This is also correct for a type that can be copied.

The implementations of `Equal`, `Hash`, and `Display` for `Option` and `Result` use it as well, because they only look at the value. The one of `Free` for `Option` uses it too, and moves the value out.

For now, only the language itself uses `maybe_owned`, and a program cannot write it. Allowing it everywhere is a possible later addition, which would make `List<Sound>` and the methods of `Option` possible. Containers would then also need two operations that are not checked: one that moves a value into memory that is `uninit`, and one that moves a value out of memory and leaves it `uninit`.

#### Owned Structs and Interfaces

An owned struct can implement any interface, including one whose functions take `self`:

```
interface Release { fn release(self) }
implement Release for Sound { fn release(self) { self.free() } }
```

There are three limits:

- A provided function can be written for values that can be copied. If its body does not follow the rules for an owned `Self`, for example because it contains `let copy = *self`, calling it is a compile error. The implementation then needs its own version.
- An implementation with `via` cannot forward a function that takes `self`, because it would pass on only one field and lose the others.
- A pointer to the struct does not convert to a `dyn` type of an interface with a function that takes `self`. The call would move the value from behind the pointer, and could be repeated. This does not apply to [`Free`](#freeing-values), because `free` cannot be called through a `dyn` value.

#### Owning Any Value

Most types, such as pointers, slices, and `List`, are not owned. A generic owned struct can add an owner to a value of any of them. The standard library contains [such a struct](std/memory.md#owned):

```
owned struct Owned<T> { private value: T }

implement<T> Owned<T> {
    fn init(value: T) -> Owned<T> { Owned { value } }
    fn get(self: *Self) -> *T { &self.value }
    fn get(self: *const Self) -> *const T { &self.value }
    fn take(self) -> T {
        let Owned { value } = self
        value
    }
}
implement<T: Free> Free for Owned<T> { fn free(self) { self.take().free() } }
```

A function that returns an `Owned<[]u8>` shows in its signature that the caller has to free the bytes, and the compiler checks that the caller does not forget them:

```
let bytes = read_level_file(path, a)?
defer a.free_slice(bytes.take())
```

#### What Is Not Checked

The compiler checks that an owned value in a local variable ends exactly once. It does not check the following:

- After `take` of an `Owned`, the value is an ordinary one, which can be copied, forgotten, or freed twice. `*bytes.get()` makes such a copy without `take`.
- A pointer or a slice that refers to an owned value, or to memory that it owns, can still dangle after the value is moved.
- An owned value in a global variable or on the heap can be left there.

The programmer remains responsible for these, as described in [Memory Management](#memory-management). Debug builds detect the same mistakes with heap memory as they do elsewhere.

### Freeing Values

`Free` is the interface of values that have to be given back. Any type can implement it, [owned](#owned-structs) or not:

```
interface Free { fn free(self) }
```

`free` has no result and no other parameters. A type that needs an argument to be freed, or that can fail to be freed, has a function of its own instead.

The compiler never calls `free` unless the program asks for it, with a call or with an automatic implementation.

#### Freeing Every Field

`implement Free for World`, without a body, is an [automatic implementation](#automatic-implementations). It is possible for a struct and for an enum:

```
struct World {
    player: Player
    enemies: Pool<Enemy>
    waves: List<Wave>
}
implement Free for World  // frees waves, then enemies
```

The fields are freed in reverse order of their declaration, so a later field can refer to an earlier one. For an enum, the contents of the variant that the value holds are freed.

The type of each field decides what happens to it:

| Type of the field | Effect |
| --- | --- |
| implements `Free`, such as `List<i32>` or `?Sound` | the field is freed |
| does not implement `Free`, but contains something that may have to be freed | compile error |
| any other type, such as `string`, `u32`, `*Enemy`, or `[]T` | the field is ignored |

The second row applies to these types:

- an owned type
- a type parameter or a member type, unless it requires `Free`, because it can stand for a `List`
- a struct or an enum with type arguments, if a block for this struct or enum implements `Free` for other type arguments, but none does for these. A block for every type, such as `implement<T: Resource> Free for T`, does not count
- an option, a result, a tuple, an array, or a type join with a part that implements `Free`, or to which this row applies

`const` makes no difference to a field.

The compiler does not look into any other struct or enum. If `Hud` contains a `List` but does not implement `Free`, a field `hud: Hud` is ignored, and the list leaks. A field `[]T` is ignored as well, so a type that allocates a slice needs an implementation by hand. A field `List<List<i32>>` is freed, but the inner lists are not.

The request is a compile error in these cases:

- No field would be freed. For an enum, one variant with such a field is enough.
- A field of the struct is private to another module. The types of the fields can have private fields of their own.
- The type is a [`bits` type](#bits) or an `extern union`.

#### Freeing Values With Parts

| Type | Implements `Free` if | Effect |
| --- | --- | --- |
| `?T` | `T` does | frees the value, if there is one |
| a tuple | a struct with the same fields could have an automatic implementation | frees the last part first |
| an array | its elements do | frees the last element first |
| a type join | all of its types do | frees the value that it holds |

`Result` does not implement `Free`, because a program that frees the result of `Sound.load(path)` has probably forgotten a `?`.

#### Freeing and Interface Values

`free` cannot be called through a [`dyn` value](#interface-values), because such a value refers to something that something else owns. The other functions of an interface that requires `Free` can still be called:

```
interface Widget: Free { fn draw(self: *const Self) }

fn show(widget: dyn const Widget) {
    widget.draw()
    widget.free()  // error: free cannot be called through a dyn value
}
```

`dyn Free` therefore does not implement `Free`, and `dyn Widget` implements neither `Free` nor `Widget`. A declaration that implements `Free` for a `dyn` type is a compile error.

### Temporary Storage

Three forms produce a reference to a value that has no variable of its own:

- A value of type `T` converts to `dyn const I`, if `T` implements the interface `I`. The result refers to a copy of the value.
- An array literal with elements converts to a slice. The result refers to the array.
- `&` before a value that has no address gives a `*const T`. The result refers to the value.

The copy, the array, or the value is kept in temporary storage until the enclosing block ends. For a global variable, it is kept until the program ends. A method call on a value without a variable uses the same storage (see [Pointers and the Dot](#pointers-and-the-dot)). The three forms are allowed in only two places:

- an argument of a function call
- the starting value of a variable, local or global

They also apply inside a literal that is itself in one of these places: to the elements of an array literal that is converted, and to the fields of a struct value. Anywhere else, they are a compile error, because the reference could outlive the storage:

```
draw(button)                      // allowed
let w: dyn const Widget = button  // allowed
let ids: []const i32 = [1, 2, 3]  // allowed, also outside a function
let bag = Bag { items: [1, 2] }   // allowed
a.compare(&find_enemy())          // allowed

self.current = button             // error: write &button
return [1, 2, 3]                  // error, if the function returns a slice
return &find_enemy()              // error: the value is gone when the function returns
```

An array literal cannot become a `[]T` in the starting value of a `global thread var`, because [all threads would change the same array](#starting-values-for-each-thread). It can become a `[]const T`.

`[]` needs no storage, so it converts to a slice [everywhere](#arrays-slices-and-ranges). After [`const`](#const-expressions), an array literal converts to a slice everywhere, and a value converts to `dyn const I`, because the storage is kept until the program ends.

`&` on a value without a variable is also an error in two cases where it would hide a mistake. If a `*T` is expected, a change through the pointer would be lost. If the value is an element that [`lookup`](#indexing) gives, as in `&pool[handle]`, the pointer would refer to a copy and not to the element.

Because the result refers to a copy, a later change to `button` does not affect `w`. To refer to `button` itself, write `&button`.

The compiler checks only where the reference is written. A function that stores a reference that it received as an argument can still leave it dangling.

### Concurrency

The language defines how threads share memory, and provides atomic operations. Threads, locks, and job systems are not part of the language. They are provided by a standard library or by the program.

The programmer is responsible for making sure that threads share data safely. If two threads access the same memory at the same time, at least one of them writes to it, and the accesses are not atomic, the behavior of the program is undefined. The compiler does not check for this.

#### Atomic Operations

An `Atomic<T>` holds a value that several threads can use at the same time. `T` can be an integer type, `bool`, a [`bits` type](#bits), a pointer, or an option of a pointer. Any other type is a compile error, because a processor cannot change it in one step.

```
global var loaded = Atomic<i32>.init(0)

_ = loaded.add(1)
if loaded.load() == LEVEL_COUNT { start() }
```

| Function | Effect |
| --- | --- |
| `Atomic<T>.init(value)` | creates an atomic value |
| `load()` | gives the value |
| `store(value)` | replaces the value |
| `swap(value)` | replaces the value, and gives the old one |
| `compare_swap(expected, value)` | replaces the value only if it is `expected`, and gives `true` if it was |
| `add(amount)` `sub(amount)` | changes an integer, and gives the old value |

`add` and `sub` wrap around if the result does not fit, in every build.

By default, the operations are sequentially consistent, which means that all threads see them in the same order. Each one except `init` accepts a weaker order as an optional last argument, which can be faster:

```
enum MemoryOrder { Relaxed, Acquire, Release, AcquireRelease, Sequential }

level.name = "Garden"
is_ready.store(true, .Release)

// in another thread
while !is_ready.load(.Acquire) {}
print(level.name)  // Garden
```

| Order | Guarantee |
| --- | --- |
| `.Relaxed` | the operation is atomic, but says nothing about other memory |
| `.Release` | a thread that reads the value with `.Acquire` also sees everything that this thread wrote before |
| `.Acquire` | the other half of `.Release` |
| `.AcquireRelease` | both, for an operation that reads and writes |
| `.Sequential` | also one order of all such operations, which every thread sees |

The order must be known during compilation. `load` does not accept `.Release` or `.AcquireRelease`, and `store` does not accept `.Acquire` or `.AcquireRelease`. If `compare_swap` does not replace the value, it only reads, so the part of the order that applies to writing has no effect.

An `Atomic` is copied like any other value, and a copy is separate from the original. Threads that share one use it through a pointer or a global variable. Atomic operations are not possible during compilation, except for `init`.

#### Coroutines

Coroutines and generators, which are functions that can pause and resume later, are not part of the language. They are a possible later addition. Until then, logic that runs over many frames can be written as a state machine with `enum` and `match`.

## Declarations

### Variables

`let` declares a fixed variable, which cannot be reassigned. `var` declares a variable that can be reassigned.

```
let speed = 5.0
var health = 100

health -= 10  // allowed
speed = 6.0   // error: speed is fixed
```

Function parameters are fixed.

Every variable needs a starting value. To leave a variable or a field without one, write `uninit` as its value:

```
var a: [4096]u8           // error: no starting value
var b: [4096]u8 = uninit  // allowed: the contents are not defined
```

If a program reads memory that is still `uninit`, its behavior is undefined. Debug builds fill such memory with a recognizable pattern, so that a mistake is easier to find.

`let` fixes the whole value, including the fields of a struct. In terms of types, a `let` variable that holds a `T` has the type `const T` (see [Pointers and Constants](#pointers-and-constants)).

```
let player = Player { health: 100 }
player.health = 50  // error: player is fixed
```

#### Shadowing

A variable that is declared in a block can have the same name as a variable that is already visible, including one that is declared earlier in the same block. The new variable shadows the earlier one: from its declaration to the end of the block, the name refers to the new variable.

```
let input = read_line()
let input = input.trim()                   // the starting value uses the earlier input

if let target = target { attack(target) }  // the outer target is visible again after the block
```

Shadowing does not change the earlier variable. A closure or a deferred statement that was written before the new declaration still refers to the earlier one.

Declarations outside a function cannot be shadowed by each other. Two global variables with the same name in the same module are a compile error:

```
let LIMIT = 8
let LIMIT = 10  // error: LIMIT is already declared
```

The types, interfaces, functions, global variables, and nested modules of a module share one set of names. A struct and a function, for example, cannot have the same name. Several functions can (see [Function Overloading](#function-overloading)).

A variable in a block can shadow a global variable. In the pattern of a `match`, however, the name of a global variable can [mean the constant](#constants-in-patterns) instead of declaring a variable.

#### Destructuring

`let`, `var`, and `for` accept a pattern in place of a name, and declare each name in the pattern:

```
let (low, high) = min_max(scores)
let Enemy { position: p } = enemy
for (i, e) in enemies.iter().enumerate() { ... }
```

The patterns are the same as in [`match`](#match). The pattern must match every value of the type. A pattern that can fail, such as `.Bow(b)`, is a compile error here, and needs `match` or `if let`.

### Global Variables

A variable that is declared outside a function is a global variable. A global variable that can change is declared with `global var`. A fixed global variable is declared with `let`, and needs no marker, because a value that never changes causes none of the usual problems of global state.

```
let MAX_ENEMIES = 256
global var score = 0
private global var spawn_timer = 0.0  // visible only in this module

var lives = 3                         // error outside a function: needs global
```

The starting value of a global variable is computed during compilation. A starting value that cannot be computed then is a compile error.

```
global var frame_count = 0
global var config = load_config("game.cfg")  // error: reads a file
```

No code runs before `main`. Every global variable has its starting value when the program starts, so the order of declarations and imports has no effect. If the starting values of two global variables depend on each other, neither can be computed, and the program does not compile.

A global variable can be declared with a pattern, like a [local one](#destructuring). All the variables of a `global var` can change:

```
let (WIDTH, HEIGHT) = window_size()
global var (score, lives) = (0, 3)
```

A global variable that needs a value from runtime can have an [option](#option) type, start as missing, and be assigned later.

### Thread Variables

`global thread var` declares a global variable of which every thread has its own copy. A name always refers to the copy of the thread that runs the code:

```
global thread var draw_calls = 0

fn main() {
    draw_calls = 5
    let thread = Thread.start(() => {
        draw_calls += 1
        draw_calls
    })
    print(f"{thread.join()} {draw_calls}")  // 1 5
}
```

The copy of every thread begins with the starting value, including the one of the thread that runs `main` and those of threads that a C library starts. A new thread does not take over the value of the thread that started it. Because the starting values are equal, `global thread var random = Random.from_seed(1)` gives every thread the same random numbers.

A closure does not capture the variable, and uses the copy of the thread that runs it. To pass on a value, store it in a local variable first.

Everything else follows the rules for `global var`. The declaration can be `private`, and can have a type or a pattern. It must be outside of functions. There is no `global thread let`, because threads can share a value that never changes.

Each thread needs memory for its copies, also for those that it never uses. On some platforms, this memory is a part of the thread's stack, so a large variable does not suit a thread with a small stack. On a platform without an operating system, there is only one copy, but all rules stay the same.

#### Addresses of Copies

`&draw_calls` is the address of the copy of the current thread. Other threads can use it under the usual rules for [shared memory](#concurrency). It dangles when the thread that it belongs to ends, and debug builds do not detect that.

The address is different in each thread, so nothing can use it [during compilation](#compile-time-evaluation). This applies to every way to refer to the variable or a part of it, also to a slice and to a method that takes `self` as a pointer:

```
global var score = 0
global thread var buffer: [64]u8 = uninit

global thread var a = &score            // allowed: all threads refer to the same `score`
let b = &buffer[0]                      // error
global thread var c: []u8 = buffer[..]  // error, also from one `global thread var` to another
```

#### Starting Values for Each Thread

The starting value is computed once, and every thread gets a copy. The compiler refuses two kinds of values that threads cannot copy. It looks at the computed value, so the result of a function counts too.

An [owned value](#owned-structs) would have several owners:

```
global thread var music: ?Sound = .None                   // allowed: there is no `Sound` yet
global thread var click: ?Sound = .Some(Sound { id: 1 })  // error: every thread would own the same `Sound`
```

Memory that the program can change would look separate for each thread, although all copies refer to the same memory. It is therefore an error if a pointer, a slice, or a `dyn` value without `const` leads to memory that does not belong to a `global var`. The compiler follows every reference in the value, including those behind a `const` and those that a closure captured:

```
global var numbers = [0, 0, 0]
let SHARED: []i32 = [0, 0, 0]

global thread var counts: [3]i32 = [0, 0, 0]        // allowed: each thread has its own array
global thread var primes: []const i32 = [2, 3, 5]   // allowed: nothing can change the array
global thread var ours: []i32 = numbers[..]         // allowed: `numbers` is a `global var`
global thread var bytes: []u8 = []                  // allowed: there is nothing to change
global thread var shared: []i32 = [0, 0, 0]         // error: all threads would change the same array
global thread var rows: []const []i32 = [[0], [0]]  // error: the inner arrays can change
global thread var mine = SHARED                     // error
```

#### The End of a Thread

When a thread ends, its copies are gone. No code runs for them, so a `List` or an owned value in a `global thread var` is not freed. The function of the thread should therefore own such a value, and the variable should only refer to it:

```
private global thread var scratch: ?*Arena = .None

fn load_in_background(path: string) {
    var arena = Arena.init(1024 * 1024)
    defer arena.free_all()
    scratch = &arena
    defer scratch = .None
    load_level(path)  // everything that it calls can use `scratch`
}
```

If a C library pauses a function and continues it on another thread, the function can keep using the copy of the old thread. A function that can be paused in this way must not use a `global thread var`.

### Annotations

An annotation tells the compiler how to compile a declaration. It is written as `@` and a name before the declaration, and can take arguments:

```
@inline
fn dot(a: Vec3, b: Vec3) -> f32 { ... }

@layout(c) @align(16)
struct Vertex { ... }
```

| Annotation | Applies to | Effect |
| --- | --- | --- |
| `@inline` | functions | every call is inlined |
| `@noinline` | functions | no call is inlined |
| `@shared` | generic functions | one copy is shared by all type arguments (see [Generics](#generics)) |
| `@layout(c)` | structs | the struct has the memory layout that C uses |
| `@layout(c, pack: n)` | structs | the same, but with less space between the fields (see [Packed Structs](#packed-structs)) |
| `@align(n)` | structs | the address of the struct is a multiple of `n` bytes |
| `@section("name")` | functions, global variables except `global thread var` | the linker places it in the section with this name |
| `@only(if: condition)` | declarations in a module | the declaration exists only if the condition is true (see [Platform-Specific Code](#platform-specific-code)) |
| `@test` | functions in a module | the function is a test (see [Tests](#tests)) |
| `@setup` | functions in a module | the function runs before each test of the module |
| `@teardown` | functions in a module | the function runs after each test of the module |
| `@link("name")` | `extern` blocks | the functions are in the library with this name (see [The C Interface](#the-c-interface)) |
| `@link("name", if: condition)` | `extern` blocks | the same, but only if the condition is true |

An annotation is a requirement. If the compiler cannot do what it asks, the program does not compile. For example, `@inline` on a function that calls itself is an error.

`@inline` covers the calls whose function is known during compilation. A call through a [`dyn` value](#interface-values) or a C function pointer, or from a [`@shared`](#generics) function that looks the function up, is not inlined. The annotation therefore does not limit how a function can be used.

The name in `@section` has no meaning for the language. The script for the linker says where the section belongs, for example in faster memory. A function with `@section` is not inlined, and cannot have `@inline` or `@shared`. A global variable with `@section` stays in the program even if nothing uses it. A [`global thread var`](#thread-variables) cannot have the annotation, because it has a place in memory for each thread, and the system decides where. A function stays only if the program uses it or if it is `extern "C"`, which a function that only assembly code or the script refers to has to be. The object files of macOS name a section together with its segment, as in `__DATA,maps`.

A function has at most one of `@inline`, `@noinline`, and `@shared`. `@shared` on a function without type parameters is a compile error. The type parameters of the block or the interface around a function count too.

Except for `@only`, an annotation does not change what the callers of a function or the users of a struct need to know. Anything that they need to know is part of the declaration itself, and is written with a keyword or a type.

Only the annotations that this document defines are available. A program cannot define its own.

### Tests

A function with the annotation `@test` is a test:

```
private fn enemies_in(wave: i32) -> i32 { 3 + wave * 2 }

module tests {
    @test
    fn later_waves_are_larger() {
        assert(enemies_in(5) > enemies_in(4), "wave 5 should be larger")
    }
}
```

A test has no parameters and no type parameters. Like `main`, it returns either nothing or a `Result<(), E>`, where `E` implements `Display`. It fails if it returns a failure, or if it stops the program. In a debug build, a memory leak is also a failure.

The compiler can make a program that runs tests instead of `main`. Such a program does not need a `main`. In any other program, a test is an ordinary function that nothing calls, so it is checked, but it is [not part of the result](#unused-code).

A function with the annotation `@setup` runs before each test, and one with `@teardown` runs after it:

```
global var random: Random = uninit
global var scores: List<i32> = uninit

module tests {
    @setup
    fn prepare() {
        random = Random.from_seed(1)
        scores = List.init()
    }

    @teardown
    fn clean_up() { scores.free() }

    @test
    fn a_score_is_kept() {
        scores.push(random.range(1..=6))
        assert(scores.len() == 1, "there should be one score")
    }
}
```

- They apply to the tests in the same module, and in the modules nested in it. They do not apply to other files.
- A module has at most one of each. If several modules around a test have them, the outer `@setup` runs first, and the outer `@teardown` last.
- They follow the same rules as a test for parameters and results. If one returns a failure, the test fails.
- If a `@setup` fails, the test does not run, and neither does the `@teardown` of the same module. The ones of the modules around it still run.
- A `@teardown` also runs if the test returns a failure. If a check stops the program, it does not run, as with [deferred statements](#stopping-the-program). It therefore suits memory, but it cannot reliably delete a file.
- The search for memory leaks comes after the last `@teardown`.

A function has only one of `@test`, `@setup`, and `@teardown`.

The library [`std.testing`](std/testing.md) compares values and shows both if they differ. The tool [`purr`](packages.md#tests) finds and runs the tests of a package.

### Compile-Time Evaluation

Some values must be known during compilation, such as the starting value of a global variable and the length of an array. The expression for such a value can call any function, as long as everything that the call does is possible during compilation. A function needs no marker for this.

```
let TILE_COUNT = 64 * 64
let sine_table: [360]f32 = build_sine_table()
global var tiles: [TILE_COUNT]Tile = uninit
```

The following are not possible during compilation:

- calling a C function
- allocating or freeing memory
- reading or changing a global variable that is declared with `global var` (its address is known, so `let p = &score` is allowed)
- reading or changing a `global thread var`, or using [its address](#addresses-of-copies), which is different in each thread
- an operation that fails a [runtime check](#runtime-checks)

If an evaluation reaches one of these, it is a compile error. The error is reported at the expression that needs the value, and names the line that caused it. If a `panic` or `assert` stops the evaluation, the error shows its message.

The compiler limits how long an evaluation can run, so that a loop that never ends does not stop compilation from finishing. The limit is a number of steps, and a compiler flag can raise it.

#### Const Expressions

`const` before an expression computes its value during compilation. It means the same as the name of a fixed [global variable](#global-variables) with the expression as its starting value, so these two functions are equal:

```
let TABLE = build_table()
fn first(i: usize) -> f32 { TABLE[i] }

fn second(i: usize) -> f32 { (const build_table())[i] }
```

The value is a fixed place that exists as long as the program runs. `&const x` is therefore a `*const T`, reading an element does not copy the whole value, and an [owned value](#owned-structs) cannot be moved out of it. The type that the context expects also applies to the expression, as in `let x: u8 = const 3`.

If the context expects a slice or a `dyn const` type, the global variable has this type. The expression is then a starting value, so it can use [temporary storage](#temporary-storage), which is kept until the program ends. An array literal after `const` therefore converts to a slice wherever a slice is expected, and a value after `const` converts to a `dyn const` type in the same way:

```
struct Entry {
    name: string
    conditions: []const Condition = const [.Hurt]
}

fn small_primes() -> []const i32 { const [2, 3, 5] }
fn default_widget() -> dyn const Widget { const Button { label: "OK" } }
```

The expression cannot use parameters, `self`, or local variables of the function around it. A block can declare its own:

```
fn area(size: i32) -> i32 {
    let a = const size * 2      // error: size is a parameter
    let b = const { let n = 3; n * n }
    b
}
```

`return`, `break`, `continue`, and `?` cannot leave the expression. It also cannot use a type parameter of the code around it, or `Self` if that depends on one.

A value that cannot be computed is a compile error at the `const`, and is never computed at runtime instead. The compiler computes the value even if the program does not use the code around it, and also in a branch that is left out because of a [known condition](#known-conditions).

`const` has the same precedence as the other [unary operators](#precedence): `const a() + b` means `(const a()) + b`, and `const a().b[0]` means `const (a().b[0])`. It is not possible in a pattern, or in the condition of [`@only`](#declarations-for-some-platforms). Where a value is computed during compilation anyway, such as the length of an array, it is allowed and changes nothing.

### Function Overloading

Several functions in the same scope can have the same name if their parameter lists differ in the number or types of parameters. Defining two functions with the same name and the same parameter types is a redefinition, which is a compile error. Return types and parameter names do not distinguish functions.

A call uses the most specific function that accepts its arguments. Function A is more specific than function B if B accepts every argument list that A accepts, but A does not accept every argument list that B accepts. If no applicable function is more specific than all the others, the call is a compile error.

```
fn blend<T>(a: T, b: Color) { ... }
fn blend<T>(a: Color, b: T) { ... }

blend(red, blue)  // error: both apply, and neither is more specific
```

Defining `blend(a: Color, b: Color)` resolves the error, because it is more specific than both.

A literal has its usual type, `i32` or `f32`, if some function accepts that. It takes another type only if no function does:

```
fn show(x: i32) { ... }
fn show(x: u8) { ... }
fn set_volume(x: u8) { ... }
fn set_volume(x: bool) { ... }

show(1)        // the i32 version
set_volume(1)  // the u8 version
```

An array literal can be an array or, as an argument, a slice. A function that takes an array accepts only literals of that length, so it is more specific than one that takes a slice of the same elements:

```
fn sum(values: [2]f32) -> f32 { ... }
fn sum(values: []const f32) -> f32 { ... }

sum([1.5, 2.5])       // the [2]f32 version
sum([1.5, 2.5, 3.5])  // the []const f32 version
```

When the name of an overloaded function is used as a value instead of being called, the type that the context expects selects the function. If that does not select exactly one, it is a compile error.

### Functions Inside Functions

A function can be declared inside a block. It is visible only in that block, including before its declaration:

```
fn sort_enemies(enemies: []Enemy) {
    fn is_closer(a: *const Enemy, b: *const Enemy) -> bool { ... }
    ...
}
```

Such a function cannot use the variables of the enclosing function. A [closure](#closures) can. It can use the type parameters of the enclosing function, because these are known during compilation.

### Default Parameter Values

A function definition can give a parameter a default value. A call can omit the argument for that parameter, and the parameter then takes the default value. This rule applies to parameters of any type.

```
fn load_level(path: string, a: dyn Allocator = default()) -> Result<Level, LoadError> { ... }

load_level("intro.lvl")                // uses the heap
load_level("intro.lvl", &level_arena)  // uses level_arena
```

A definition with a default value is equivalent to two overloaded functions: one that takes the parameter, and one that supplies its value.

```
fn f(x: i32, a: i32 = 10) { ... }

// is equivalent to
fn f(x: i32, a: i32) { ... }
fn f(x: i32) { f(x, 10) }
```

The other rules for default values follow from this equivalence:

- The default value is evaluated on each call that omits the argument.
- Defining both `f(x: i32, a: i32 = 10)` and `f(x: i32)` is a redefinition, and so a compile error, even if `f` is never called.

Parameters with default values must come after those without.

### Variable Numbers of Arguments

The last parameter of a function can be declared with `params` before a slice type. A call can then list the elements of the slice as separate arguments:

```
fn largest(values: params []const i32) -> i32 { ... }

largest(3, 9, 4)  // the same as largest([3, 9, 4])
largest(scores)   // scores is already a []const i32
```

This is shorthand for passing an array literal, and does not allocate memory. The slice is valid only until the block that contains the call ends, so a function must not store it.

A function with a fixed number of parameters is more specific than one with `params`, so it is selected if both accept a call.

All elements of a slice have the same type. A [value pack](#type-parameter-packs) keeps the type of each argument, but needs a separate copy of the function for each combination of types.

If the elements have a `dyn const` type, an argument can be a value, by the usual rule for [temporary storage](#temporary-storage):

```
fn log(format: string, args: params []dyn const Display) { ... }

log("{} has {} lives", name, 9)  // refers to copies of name and 9
log("{} is loaded", &level)      // refers to level itself, without a copy
```

This does not apply to elements with a `dyn` type that is not `const`. The function could then change only the copy, and the change would be lost. The caller must pass pointers instead.

## Statements

### Loops

`for` runs its body once for each element of a sequence. `while` runs its body as long as a condition is true.

```
for e in enemies { total += e.health }
while queue.has_items() { process(queue.next()) }
```

`break` ends the innermost loop. `continue` skips to its next step.

The variable of a `for` loop is a fixed copy of the element. With `&` before its name, the variable is a pointer to the element instead:

```
for e in enemies { e.health -= 10 }   // error: e is fixed
for &e in enemies { e.health -= 10 }  // e is a *Enemy, so this changes the element
```

The usual rules for [pointers and constants](#pointers-and-constants) apply. If the elements are constant, `&e` gives a `*const Enemy`.

A loop can have a label, which `break` and `continue` can name to refer to an outer loop:

```
outer: for e in enemies {
    for p in players {
        if e.sees(p) { break outer }
    }
}
```

The value of a loop is `()`.

#### Iterators

An iterator is a value that implements `Iterator`. Its function `next` returns the next element, or `.None` when there are no more:

```
interface Iterator {
    type Item
    fn next(self: *Self) -> ?Self.Item
}
```

A type works with `for` if it can provide an iterator. The two forms of the loop are shorthand for `while let`:

```
for e in enemies { ... }
// is equivalent to
var it = enemies.iter()
while let e = it.next() { ... }

for &e in enemies { ... }
// is equivalent to
var it = enemies.iter_ref()
while let e = it.next() { ... }
```

`iter` provides the elements, and `iter_ref` provides pointers to them. A type that cannot provide pointers, for example because it computes its elements, does not implement `iter_ref`, and `for &e` is then a compile error. Arrays and slices provide both. Ranges provide only `iter`. The iterators of arrays and slices are `SliceIter<T>`, `SliceRefIter<T>`, and `SliceConstRefIter<T>`, for code that has to name them.

An iterator can be used in a loop directly, as in `for name in enemies.iter().map(e => e.name)`. Every type that implements `Iterator` also implements `Iterable`, and its `iter` returns a copy of the iterator. The loop therefore does not advance the original.

These interfaces declare the functions that `for` uses:

```
interface Iterable {
    type Iter: Iterator
    fn iter(self: *const Self) -> Self.Iter
}
interface IterableRef {
    type RefIter: Iterator
    fn iter_ref(self: *Self) -> Self.RefIter
}
interface IterableConstRef {
    type ConstRefIter: Iterator
    fn iter_const_ref(self: *const Self) -> Self.ConstRefIter
}
```

Functions that work on every iterator, such as `filter` and `map`, are not part of the language. The standard library adds them (see [Extending Types](#extending-types)).

`for &e` uses `iter_ref` if the sequence can be changed and its type implements `IterableRef`. Otherwise it uses `iter_const_ref`.

A slice is a reference, so a fixed variable of type `[]T` still gives access to elements that can be changed. The `iter_const_ref` of a `[]T` therefore gives pointers of type `*T`, and that of a `[]const T` gives `*const T`.

### Defer

A `defer` statement schedules a statement to run when control leaves the enclosing block. It lets cleanup code appear next to the code that makes it necessary.

```
for path in paths {
    let file = open(path)
    defer file.close()
    process(file)
}  // file is closed here, in every step of the loop
```

A deferred statement runs however control leaves the block: at its end, or through `return`, `break`, `continue`, or [error propagation](#error-propagation). A deferred statement does not run if control leaves the block before it reaches the `defer`.

If a block has several deferred statements, they run in reverse order, so that the last one scheduled runs first.

The value of the block is computed before its deferred statements run.

A deferred statement cannot transfer control out of itself. A `return`, `break`, `continue`, or `?` that would do so is a compile error.

### Errdefer

An `errdefer` statement is a `defer` that runs only if control leaves the enclosing block because the function is returning a failure. It cleans up what the function would otherwise have passed to its caller.

```
fn load_level(path: string, a: dyn Allocator) -> Result<*Level, LoadError> {
    let level = a.create<Level>()
    errdefer a.free(level)

    level.tiles = load_tiles(path, a)?  // on failure, level is freed
    level.music = load_music(path, a)?  // on failure, level is freed
    level                               // on success, the caller owns level
}
```

A function returns a failure when it returns the failure variant of a `Result`, whether through error propagation, `return`, or the value of its body. This includes a block inside the body whose value is the value of the function:

```
fn load(path: string, a: dyn Allocator) -> Result<*Level, LoadError> {
    if is_packed(path) {
        let level = a.create<Level>()
        errdefer a.free(level)
        unpack(path, level)  // on failure, level is freed
    } else {
        load_level(path, a)
    }
}
```

`errdefer` and `defer` statements in the same block share one reverse order. If a block ends without the function returning, its `errdefer` statements do not run.

## Expressions

### Blocks

A block is an expression. Its value is the value of the last expression in it. This rule applies to every block, including function bodies and the branches of `if` and `match`.

```
fn double(x: i32) -> i32 { x * 2 }
```

`return` leaves the enclosing function early with a value. It is not needed at the end of a function body.

If the last thing in a block is a statement that has no useful value, such as an assignment or a loop, the value of the block is `()`. The value of an empty block is also `()`.

The body of a loop, and the block of an `if` without an `else`, end with an implicit `()`. The last expression in such a block is therefore an ordinary statement, and the rule for [unused values](#unused-values) applies to it:

```
for p in paths { save(p) }      // error: the Result of save is not used
for p in paths { _ = save(p) }  // allowed
```

#### Conversion of Branches

If the context expects a type, the value of each branch of an `if` and each arm of a `match` converts to that type separately. The branches do not have to have the same type before the conversion:

```
fn finish(cat: ?Cat) -> Result<Level, LevelError> {
    match cat {
        case .Some(c) => Level { cat: c }  // converts to .Ok
        case .None => .Err(.NoCat)
    }
}
```

If the context does not expect a type, there must be one branch whose type all of the others convert to, and that is the type of the expression. As for the [elements of an array](#types-from-other-elements), literals and short forms of variants take the type that the other branches decide. A branch that leaves the expression, for example with `return`, decides nothing:

```
let count = if is_empty { 0 } else { items.len() }       // a usize
let side = if is_first { Side.White } else { .Black }
```

### If

`if` is an expression. Its value is the value of the branch that runs, and the branches convert to one type (see [Conversion of Branches](#conversion-of-branches)). The value of an `if` without an `else` is `()`. Its block ends with an implicit `()` (see [Blocks](#blocks)).

#### Braces After a Condition

The condition of an `if` is written without parentheses. The first `{` after it that is not inside parentheses or brackets starts the block, not a struct value. A struct value in a condition must therefore be in parentheses:

```
if a == (Enemy { health: 0 }) { ... }
if is_same(a, Enemy { health: 0 }) { ... }  // already inside parentheses
```

The same rule applies to the expression after `while`, `match`, and `in`, and to the value in `if let` and `while let`.

```
let speed = if sprinting { 10.0 } else { 5.0 }
```

### Match

`match` compares a value with a series of patterns, and evaluates the arm whose pattern matches. It is an expression, and its value is the value of that arm. The arms convert to one type (see [Conversion of Branches](#conversion-of-branches)).

```
let damage = match weapon {
    case .Sword { sharpness: s } => s * 2
    case .Bow(power) => power + arrow_bonus
    default => 1
}
```

Each arm starts with `case` and a pattern, or is a `default` arm.

In a pattern, a variant is written with its type or with a leading `.`. A bare name is a new variable, which matches any value and holds a fixed copy of it, unless the name refers to a [constant](#constants-in-patterns).

With `&` before the name, the variable is a pointer to the matched value instead, as in a [`for` loop](#loops). This makes it possible to change a value inside an enum:

```
match mouse.state {
    case .Wandering { remaining: &left } => { *left -= dt }
    default => {}
}
```

The matched expression must then be something that has an address, such as a variable or a field. If it cannot be changed, `&left` gives a pointer to a constant.

If the program stores a different variant in the matched value, the pointer must not be used any more. It then points to memory that holds something else:

```
match mouse.state {
    case .Wandering { remaining: &left } => {
        mouse.state = .Fleeing
        *left -= dt  // wrong: `mouse.state` has no `remaining` any more
    }
    default => {}
}
```

The change can also happen inside a function that the arm calls. The compiler does not report such a use, and a debug build does not detect it, because the memory is still live. Finish using the pointer before changing the variant, or leave out the `&` to work with a copy.

A range is a pattern that matches every value in the range:

```
let grade: Grade = match score {
    case 0..50 => .Fail
    case 50..=100 => .Pass
    default => .Invalid
}
```

Each end of a range is an integer, a character, or a [constant](#constants-in-patterns) with such a value. An empty range is a compile error.

Patterns can be nested to any depth, so that one arm can test the contents of a variant as well as the variant itself:

```
match event {
    case .KeyPressed(.Letter('w')) => move_forward()
    case .KeyPressed(.Escape) => pause()
    case .KeyPressed(_) => {}
    case .MouseMoved(delta) => look(delta)
}
```

A `match` must be exhaustive: every possible value must be handled by some arm, including the values nested inside variants. A `match` that is not exhaustive is a compile error. `default` matches any value. It is always a whole arm, and cannot be part of a pattern. Inside a pattern, `_` matches any value.

Arms are tested from top to bottom, and the first arm that matches is used. An arm that can never be used, because the arms above it match every value that it matches, is a compile error.

```
match event {
    case .KeyPressed(.Escape) => pause()
    case .KeyPressed(key) => handle(key)  // every other key
    default => {}
}
```

If the first two arms were in the opposite order, the `.Escape` arm could never be used, and the `match` would not compile. For the same reason, a `default` arm is always the last arm.

A part of the type [`Never`](#never) has no values, so a `match` does not need an arm for it. Such an arm is allowed, although it cannot run. A program can therefore handle the result of code that is not written yet:

```
match load(() => { panic("not written yet") }) {
    case .Ok(level) => start(level)  // optional, because the level is a Never
    case .Err(error) => print(error)
}
```

`if let .Err(error) = ...` is allowed for the same reason, although it always matches such a result.

An arm can have an additional condition, written with `if` after the pattern. The arm is used only if the pattern matches and the condition is true:

```
match weapon {
    case .Bow(power) if power > 10 => heavy_shot(power)
    case .Bow(power) => shot(power)
    default => {}
}
```

An arm with a condition does not count toward covering every value, because the condition can be false.

A pattern can also match the fields of a struct, and can list alternatives with `|`:

```
match enemy {
    case Enemy { health: 0 } => remove(enemy)
    default => update(enemy)
}

match direction {
    case .North | .South => move_vertically()
    case .East | .West => move_horizontally()
}
```

If an alternative declares names, every alternative must declare the same names, with the same types:

```
match weapon {
    case .Sword(weight) | .Mace(weight) => swing(weight)
    default => {}
}
```

A pattern for a variant that carries data must have a part for the data, even if the data is not needed, as in `.Bow(_)`. The pattern `.Bow` is then a compile error.

A struct pattern does not have to list every field. A variant with named fields is matched in the same way, as in `.Sword { sharpness: s }`.

#### Constants in Patterns

A constant in a pattern matches the values that are equal to it. It is a fixed [global variable](#global-variables), or a constant of a [numeric type](#numeric-types), such as `u8.MAX`. It can also be an end of a range:

```
let WM_SIZE: u32 = 5
let WM_KEYFIRST: u32 = 0x0100

fn describe(message: u32) -> string {
    match message {
        case WM_SIZE => "size"
        case WM_KEYFIRST..=user32.WM_KEYLAST => "key"
        case u32.MAX => "none"
        default => "something else"
    }
}
```

A bare name in a pattern is looked up like a name in an expression:

- If it refers to a fixed global variable, it is a constant, and declares nothing.
- If it refers to a `global var` or a `global thread var`, it is a compile error, because the value can change.
- Otherwise, it is a new variable. This includes a name that a local variable already has, even if there is also a constant with this name.

The names of functions, types, and modules do not count, so `case length` declares a variable even if there is a function `length`. If [`@only`](#declarations-for-some-platforms) leaves out the global variable or the import that a bare name would refer to, the name is a compile error.

The names that a pattern declares are visible in the condition and in the body of its arm, but not in the pattern itself:

```
let health = 100

match (enemy, limit) {
    // The first `health` is a new variable, and the second one is the constant.
    case (Enemy { health }, health) => print(health)  // prints the health of the enemy
    default => {}
}
```

In some places, a name is always a new variable, even if a global variable has the same name:

| Place | Example |
| --- | --- |
| `let`, `var`, `for`, and the parameters of a closure | `let (WIDTH, y) = size` |
| the short form of a field | `case Enemy { health }` |
| a name with `&` | `case .Some(&value)` |
| a name with a type | `case value: Sword` |
| the whole pattern of `if let` or `while let` | `if let config = config` |

At an end of a range, a name is never a new variable. It is a compile error if it does not refer to a constant.

A constant in a pattern must be a number, a string, a `char`, or a `bool`. It has a type of its own, which [converts](#conversions) to the type of the matched value as in any other place. In this way it differs from a literal, which takes the type that it needs:

```
let LIMIT = 5        // an i32
let SMALL: u8 = 5

match count {        // count is a u32
    case 5 => {}
    case SMALL => {} // allowed: every u8 fits in a u32
    case LIMIT => {} // error: an i32 does not convert to a u32 automatically
    default => {}
}
```

When the compiler checks that a `match` is exhaustive, and that every arm can be used, a constant counts like a literal with the same value. Two floating-point values count as the same if they are equal, so `0.0` and `-0.0` do. A constant that is not a number (NaN) is a compile error in a pattern, because it is not equal to any value.

### Unwrapping

Four shorthands get the value out of an `Option` or a `Result`. Each is equivalent to a `match`.

| Form | If there is a value (`Some` or `Ok`) | If there is no value (`None` or `Err`) |
| --- | --- | --- |
| `if let t = x { ... }` | runs the block, with the value in `t` | runs the `else` block, if there is one |
| `x ?? y` | gives the value | gives `y` |
| `x!` | gives the value | stops the program |
| `x?` | gives the value | returns from the enclosing function (see [Error Propagation](#error-propagation)) |

```
let target = find_target(enemy)

if let t = target { attack(t) }
let a = target ?? default_target
let b = target!
```

In `x ?? y`, `y` is evaluated only if it is needed. For example, `x ?? y` is equivalent to:

```
match x {
    case .Some(t) => t
    case .None => y
}
```

`x!` is a [runtime check](#runtime-checks). It is performed in every build, and an `unchecked` block skips it.

`if let` also accepts a pattern, and runs its block if the pattern matches. If `x` is an `Option` or a `Result`, a name or a pattern for a tuple applies to the value in it, so `if let (a, b) = x` is short for `if let .Some((a, b)) = x`. `while let` works in the same way, and runs its body for as long as there is a value or the pattern matches:

```
if let .Bow(b) = weapon { draw_string(b) }
while let event = events.next() { handle(event) }
```

If the whole pattern is a name, it is always a new variable. A [constant](#constants-in-patterns) in a larger pattern is compared, as in `if let .Some(LIMIT) = n`.

#### Changing the Value Inside

These functions give a new `Option` or `Result`, and do not leave the enclosing function as `?` does:

| Function | If there is a value (`Some` or `Ok`) | If there is no value (`None` or `Err`) |
| --- | --- | --- |
| `x.map(change)` | gives a `Some` or an `Ok` with the result of `change(value)` | gives the same `None` or `Err` |
| `x.then(next)`, only for an `Option` | gives `next(value)`, which is an `Option` itself | gives `.None` |
| `x.map_error(change)`, only for a `Result` | gives the same `Ok` | gives an `Err` with the result of `change(error)` |

```
let name = find_player(id).map(p => p.name)                // a ?string
let weapon = find_player(id).then(p => p.find_weapon())    // a ?Weapon, and not a ??Weapon
let level = read_file(path).map_error(e => LoadError.File(e))?
```

The function that is passed runs only if there is something to change. These functions are not available if the `Option` or `Result` holds an [owned value](#owned-structs).

### Error Propagation

The propagation operator `?` is written after an expression of type `Result` or `Option`. If there is a value, the operator yields it. Otherwise the enclosing function returns the failure, or `.None`, to its caller. Because this leaves the enclosing scope, deferred statements run as they do for any other return.

```
fn load_level(path: string, a: dyn Allocator = default()) -> Result<Level, LoadError> {
    let bytes = read_file(path, a)?
    defer a.free_slice(bytes)
    parse_level(bytes, a)
}
```

With a [type join](#type-joins), a function can propagate errors of several types:

```
fn read_level(path: string) -> Result<Level, IoError | ParseError> {
    let bytes = read_file(path)?  // can fail with an IoError
    parse(bytes)                  // can fail with a ParseError
}
```

The operator is equivalent to a `match` that returns early:

```
// x? on an Option
match x {
    case .Some(t) => t
    case .None => return .None
}

// x? on a Result
match x {
    case .Ok(t) => t
    case .Err(e) => return .Err(e)
}
```

The returned value converts to the return type of the function by the usual rules for automatic conversion. If it cannot convert, the expression is a compile error. No other rule limits where `?` can be used. For example, `?` on an `Option` works in a function that returns a `Result<?T, E>`, because `.None` is a `?T`, and a `?T` converts to a success:

```
fn target_health(e: *Enemy) -> Result<?i32, NetError> {
    let target = find_target(e)?      // if missing, returns .Ok(.None)
    let stats = fetch_stats(target)?  // on failure, returns the NetError
    stats.health                      // returns .Ok(.Some(stats.health))
}
```

In a function that returns a `Result<i32, NetError>`, the first line would be a compile error, because `.None` does not convert to an `i32`.

Returning `.Ok(.None)` is a success, so it does not run [`errdefer`](#errdefer) statements.

#### Inferred Errors

If the return type of a function is not written, its error type is the join of every error type that the function can return. If there is only one, it is that type.

```
fn load(path: string) {
    let bytes = read_file(path)?  // can fail with an IoError
    let raw = unpack(bytes)?      // can fail with a ZipError
    parse(raw)                    // Result<Level, ParseError>
}
// the return type is Result<Level, IoError | ZipError | ParseError>
```

If a function uses `?` on both an `Option` and a `Result`, its inferred return type is `Result<?T, E>`.

### Casts

A cast converts a value to a type that it does not convert to automatically. It has two forms:

- `x as T` has the type `?T`. It is `.None` if the conversion is not possible.
- `x as! T` has the type `T`. It is equivalent to `(x as T)!`, so a conversion that is not possible is a failed [runtime check](#runtime-checks).

A type join after `as` must be in parentheses, because `|` is otherwise the bitwise operator.

#### Casts to a More Specific Type

A cast can get one type out of a [type join](#type-joins), or the original type out of a [`dyn` value](#interface-values):

```
target as Sword    // a ?Sword: .None if target holds another type
widget as *Button  // a ?*Button: .None if widget does not refer to a Button
```

A join can also be cast to a smaller join. A `dyn const` value can be cast only to a `*const` pointer.

Casts between numeric types, and between integers and characters, are described in [Conversions](#conversions), casts of enums in [Enums With Numbers](#enums-with-numbers), and casts of `bits` types in [Conversions of Bits](#conversions-of-bits).

#### Pointer Casts

| Cast | `.None` if |
| --- | --- |
| from `*A` to `*B` | the address is not correctly aligned for a `B` |
| from `usize` to `*T` | the address is 0, or is not correctly aligned for a `T` |
| from `*const T` to `*T` | never |
| from `*()` to a [C function pointer](#callbacks) | never |
| from a C function pointer to `*()` | never |

```
let level = bytes as! *Level  // bytes is a *u8
```

A pointer cast checks only what the table shows. It cannot check that the memory holds a valid value of the new type, or that the memory may be changed. The programmer is responsible for both:

- A program can read memory as a different type than the one that was written, if the bytes are a valid value of the new type. Otherwise the behavior is undefined.
- If a program removes `const` and changes a value that was declared with `let`, the behavior is undefined.
- If a program calls a C function pointer whose type is not the type of the function at that address, the behavior is undefined.

In the casts with a C function pointer, the other type can also be `*const ()`.

#### Working With Addresses

| Function | Result |
| --- | --- |
| `p.offset(n)` | a pointer that is `n` elements after `p`, or before it if `n` is negative |
| `p.address()` | the address as a `usize` |
| `slice_from(p, count)` | a slice of `count` elements that starts at `p` |
| `size_of<T>()` | the size of a `T` in bytes |
| `align_of<T>()` | the alignment of a `T` in bytes |

`offset` accepts any integer type. If the type that `p` points to has a method `offset` or `address` of its own, `p.offset(n)` could mean either one, and is a compile error. `(*p).offset(n)` calls the method.

`offset` and `slice_from` are not checked. The arithmetic operators do not work on pointers.

### Evaluation Order

The parts of an expression are evaluated from left to right: the left operand of an operator before the right one, and the arguments of a call in the order in which they are written.

```
draw(next_id(), next_id())  // the first argument gets the first id
```

`&&`, `||`, and `??` evaluate their right operand only if it is needed.

An assignment follows the same order: it finds the place that it changes first, and then evaluates the value. A compound assignment finds the place only once:

```
scores[next_id()] += bonus()  // next_id runs once, before bonus
```

### Operators

An arithmetic operator on a type that is not a built-in numeric type is shorthand for a method call. Each such operator has an interface, and a type supports the operator by implementing that interface. The interfaces are `Add` (`+`), `Sub` (`-`), `Mul` (`*`), `Div` (`/`), and `Rem` (`%`). The type parameter of each is the type of the other operand, and its member type `Result` is the type of the result. `Neg` is the interface of the unary operator `-`. It has no type parameter, and its function is `neg`.

```
implement Add<Vec2> for Vec2 {
    type Result = Vec2
    fn add(self, other: Vec2) -> Vec2 { ... }
}
implement Mul<f32> for Vec2 {
    type Result = Vec2
    fn mul(self, factor: f32) -> Vec2 { ... }
}

let next = position + velocity * dt
// is equivalent to
let next = position.add(velocity.mul(dt))
```

A type can implement the interface of an operator several times, for different types of the other operand. The operand types select the implementation, as they do for any [overloaded function](#function-overloading).

The left operand can be a built-in type if the right one is not. For example, `2.0 * velocity` needs `implement Mul<Vec2> for f32`. A literal on the left has its usual type if that type implements the operator for the right operand. Otherwise it takes the only numeric type that does, so `2 * velocity` works as well.

Every built-in numeric type implements these interfaces for its own type, except that the unsigned types do not implement `Neg`. Generic code can therefore use the operators with numbers and with other types:

```
fn cube<T: Mul<T, Result = T>>(x: T) -> T { x * x * x }

cube(3)    // 27
cube(1.5)  // 3.375
```

The operators `|`, `&`, `^`, and `~` have no interfaces. They work for integers, and for [`bits` types with only flags](#flags).

A program cannot define new operators, or change what an operator does for the built-in numeric types. The operators `&&`, `||`, `??`, and assignment have no interfaces, because they control what is evaluated or stored. The one exception is assignment to an element, such as `x[key] = value` (see [Indexing](#indexing)). `a += b` means `a = a + b`, except that `a` is evaluated only once (see [Evaluation Order](#evaluation-order)). The other compound assignments follow the same pattern.

#### Negation and Shifts

For an integer, `-x` is a compile error if the type of `x` is unsigned, because the result could not be negative.

The right operand of `<<` and `>>` can have any integer type, and the result has the type of the left operand. A shift by at least as many bits as the type has moves every bit out. The result is then 0, or -1 if a negative number is shifted to the right:

```
let one: u32 = 1
one << 31    // 2147483648
one << 32    // 0
-8 >> 40     // -1
```

A negative number as the right operand counts as a shift by more bits than the type has.

#### Precedence

Operators in a higher row of this table apply before operators in a lower row:

| Operators | Meaning |
| --- | --- |
| `x.f` `x()` `x[]` `x?` `x!` | access, call, index, unwrapping |
| `-x` `!x` `~x` `*x` `&x` `const x` | unary operators |
| `as` `as!` | casts |
| `*` `/` `%` `*%` | multiplication and division |
| `+` `-` `+%` `-%` | addition and subtraction |
| `<<` `>>` | bit shifts |
| `&` | bitwise and |
| `^` | bitwise exclusive or |
| `\|` | bitwise or |
| `==` `!=` `<` `<=` `>` `>=` | comparison |
| `&&` | logical and |
| `\|\|` | logical or |
| `..` `..=` | ranges |
| `??` | fallback value |

Bitwise operators apply before comparisons, so `flags & MASK == 0` means `(flags & MASK) == 0`. This differs from C.

#### Indexing

A type supports `[]` in one of two ways, which depend on whether an element that is not there is a mistake or an ordinary result.

If it is a mistake, as in a grid or a list, the type implements one or both of these interfaces:

```
interface Index<Key> {
    type Element
    fn index(self: *Self, key: Key) -> *Self.Element
}
interface IndexConst<Key> {
    type Element
    fn index_const(self: *const Self, key: Key) -> *const Self.Element
}
```

`grid[key]` means `*grid.index(key)` if `grid` can be changed and its type implements `Index`. Otherwise it means `*grid.index_const(key)`. Because the functions return a pointer, `grid[key]` can be read, and through `Index` it can also be assigned.

The type parameter `Key` allows a type to have several kinds of index. For example, a grid can implement `Index<(usize, usize)>` and be used as `grid[(x, y)]`. The implementation is responsible for checking that the key is valid.

If a missing element is an ordinary result, as in a hash map, the type implements `Lookup`:

```
interface Lookup<Key> {
    type Element
    fn lookup(self: *const Self, key: Key) -> ?Self.Element
}
```

`scores[key]` then means `scores.lookup(key)`. The result is an option that holds a copy of the element, so the usual [shorthands](#unwrapping) apply:

```
let a = scores["Tom"] ?? 0
let b = scores["Tom"]!
scores["Tom"] += 1          // error: a ?i32 and an i32 cannot be added
```

A type that supports `Lookup` can also implement `Store`, which gives a meaning to assignment:

```
interface Store<Key> {
    type Element
    fn set(self: *Self, key: Key, value: Self.Element)
}
```

`scores[key] = value` then means `scores.set(key, value)`. For a hash map, this adds the key or replaces its value. `scores["Tom"] += 1` is still an error, because it means `scores["Tom"] = scores["Tom"] + 1`.

A type can implement several of these interfaces. The type of the key selects the function, as it does for any [overloaded function](#function-overloading). A read chooses between `lookup` and `index` (or `index_const`), and an assignment chooses between `set` and `index`. Only the type of the key decides, not whether the function can change the value. A tie is a compile error where `[]` is used, and the program can call the function by name instead:

```
implement<K, V> Lookup<K> for OrderedMap<K, V> { ... }      // by key
implement<K, V> Index<usize> for OrderedMap<K, V> { ... }   // by position

names["Tom"]    // names is an OrderedMap<string, i32>: uses lookup
names[0]        // uses index

ids[0]          // error: ids is an OrderedMap<usize, i32>, so both match
ids.lookup(0)   // allowed
*ids.index(0)   // allowed
```

Indexing of arrays and slices is built in.

### Integer Overflow

If the result of an integer operation does not fit in its type, the result wraps around. This applies to signed and unsigned integers, in every build.

```
var ammo: u8 = 0
ammo -= 1  // ammo is 255
```

The compiler flag `--check-overflow` turns an overflow into a failed [runtime check](#runtime-checks). The flag is off by default.

Code that wraps on purpose uses the operators `+%`, `-%`, and `*%`, which always wrap and are never checked. The function `wrap` is not checked either (see [Conversions](#conversions)).

```
hash = (hash ^ byte) *% PRIME
let low = u8.wrap(hash)
```

### Runtime Checks

Some operations are valid only for certain values. For example, an index must be within the bounds of the array. Using such an operation with an invalid value is a bug in the program, not a failure that a caller is expected to handle.

These operations are checked at runtime in every build, including release builds. If a check fails, the program stops with an error message.

Code inside an `unchecked` block skips these checks:

```
unchecked {
    for i in 0..weights.len() { total += weights[i] }
}
```

If an operation inside an `unchecked` block would have failed its check, the behavior of the program is undefined. The one exception is a value that does not fit in the bits of a [`bits` field](#values-of-bits), which loses the bits that do not fit.

`unchecked` covers only the code that is written inside the block. It does not affect the functions that the code calls.

Use-after-free and memory leaks are detected only in debug builds (see [Memory Management](#memory-management)).

The checked operations are:

- an index or range that is outside the bounds of an array or slice
- `x!` when there is no value, and `x as! T` when the conversion is not possible
- a value for a field of a [`bits` type](#values-of-bits) that does not fit in its bits
- integer division by zero
- integer overflow, only if the program is compiled with `--check-overflow` (see [Integer Overflow](#integer-overflow))

A program that is stopped in this way ends with the exit code 2. When a failed check stops the program, deferred statements do not run, because the state of the program can no longer be trusted.

#### Stopping the Program

`panic(message)` stops the program with an error message, in the same way as a failed check. Deferred statements do not run. The message is any value that implements `Display`, as for `print`. A [formatted literal](#formatted-literals) can therefore show the values that caused the failure. Its text goes directly to the error output, so this allocates nothing.

`assert(condition, message)` stops the program in the same way if the condition is false. It runs in every build. `debug_assert` is the same, but runs only in debug builds. Other code can ask for the kind of build with the constant [`DEBUG`](std/build.md#debug-builds).

```
for seed in 0..300 {
    let size = level_size(seed)
    assert(size > 0, f"the level is empty with the seed {seed}")
}
```

`assert` evaluates its message only if the condition is false, as if it were written `if !condition { panic(message) }`. A condition that is true therefore costs no more than the test, and the message can use what exists only after a failure. In a release build, `debug_assert` evaluates neither the condition nor the message.

If displaying a message stops the program too, the second message follows on a line of its own. The third one in a row is not displayed, so the program always ends.

An `unchecked` block does not affect these functions.

## Foreign Interfaces

### The C Interface

A program declares the C functions that it uses in an `extern "C"` block. The functions are then called like any others.

```
@link("SDL3")
extern "C" {
    fn SDL_Init(flags: u32) -> i32
    fn SDL_GetError() -> ?*const u8
}

let status = SDL_Init(0)
```

A function in an `extern` block has no body, so it must state its return type if it returns a value. The compiler cannot check that a declaration matches the C function. If it does not match, the behavior of a call is undefined.

A struct that is shared with C is declared with the [`@layout(c)` annotation](#annotations). If the C struct is packed, it needs [`pack`](#packed-structs) too.

A C pointer can be null, so a pointer that comes from C has the type `?*T`.

The [`@link` annotation](#annotations) names the library that contains the functions. It can be repeated, if the functions need several libraries. The C standard library, including its mathematical functions, is always available and needs no `@link`. Only a platform without an operating system does not have it.

A library that is needed only on some platforms has a condition after `if:`. If the condition is false, the annotation has no effect:

```
import std.build

@link("raylib")
@link("winmm", if: build.WINDOWS)
extern "C" { fn CloseWindow() }
```

The condition is any `bool` that is [known during compilation](#compile-time-evaluation), so it can use operators, functions, and the constants of the program. An `@link` has at most one condition. The compiler computes every condition, even if the program does not use the functions of the block.

The standard library has a constant for each common platform. A program can declare constants for [other platforms](std/build.md#platforms) in the same way.

An `extern` declaration can end its parameter list with `...`, for a C function that takes a variable number of arguments. This is not possible in any other declaration. It differs from [`params`](#variable-numbers-of-arguments), which passes a slice, because C passes each argument separately and does not pass their number or types.

```
extern "C" { fn printf(format: *const u8, ...) -> c.int }
```

#### C Types

A function that C provides or calls can use only types that have an equivalent in C:

- the numeric types and `bool`
- a [`bits` type](#bits), which is its integer in C
- a pointer to any type, and an option of a pointer, which is a null pointer if it is missing
- a struct with `@layout(c)`, whose fields must have an equivalent in C too
- an array of such a type, but only as a field
- an `extern union`
- a C function pointer, and an option of one

Any other type is a compile error in the declaration, such as `string`, a slice, or `char`. This includes an [enum with numbers](#enums-with-numbers), because C could provide a number that no variant has. Use the type of the numbers instead, and cast the value.

The size of some C types depends on the platform. The module [`std.c`](std/c.md) provides a name for each, such as `c.int`, `c.long`, and `c.size_t`.

An `extern union` is a C union. All of its fields share the same memory, and the program can read any of them. The compiler does not check that the field was the last one written.

```
extern union Value { i: i32, f: f32 }
```

A value of a union is written with exactly one field, as in `Value { f: 1.0 }`. A union has no automatic implementations, and its fields cannot be read during compilation.

This is different from a discriminated union, which is declared with [`enum`](#discriminated-unions).

#### Packed Structs

C puts space between the fields of a struct, so that the address of each one is a multiple of its alignment. Some C libraries, file formats, and network protocols use structs with less space or none. `pack: n` limits the alignment of every field to `n` bytes, like `#pragma pack(n)` in C. The number is 1, 2, 4, 8, or 16:

```
@layout(c)
struct Loose { kind: u8, size: u32 }  // 8 bytes

@layout(c, pack: 1)
struct Packed { kind: u8, size: u32 }  // 5 bytes
```

`pack` applies only to the fields of the struct itself. If the type of a field is another struct, the space inside that one stays the same. `@align(n)` can still give the whole struct a larger alignment.

The address of a field in a packed struct may not be a multiple of the alignment of its type. No pointer can refer to such a field, because a `*T` always has an aligned address:

```
var p = Packed { kind: 1, size: 20 }
p.size += 1             // reading and changing a field works as usual
let kind = &p.kind      // a u8 can be at any address
let size = &p.size      // error: the address may not be aligned for u32
let whole = &p          // a pointer to the struct is always possible
```

The same rule applies to everything inside such a field, and to everything else that needs a pointer to it:

- a slice of an array
- `&` before a name in a pattern or in a `for` loop
- a method whose `self` is a pointer, and `[]` of a type that implements an interface for it

Copy the field to a variable first. Operators such as `==`, a `for` loop without `&`, and the [automatic implementations](#automatic-implementations) make this copy themselves.

A packed struct has no type parameters. It cannot contain a struct with `@align`, because C compilers place such a field in different ways. An [embedded](#embedding) struct must have an alignment of at most `n`, because its methods need a pointer to it.

There are no bit fields as in C, because their layout depends on the C compiler. Use a field with a [`bits` type](#bits), which states the positions.

#### C Strings

C expects a string to end with a zero byte, but a `string` does not have to. A literal with the prefix `c` has the type `*const u8` and ends with a zero byte. Other strings must be copied, with an allocator:

```
load_texture(c"assets/cat.png")

let c_path = path.to_c_string(a)  // a []u8 that includes the zero byte
defer a.free_slice(c_path)
load_texture(c_path.ptr())
```

Most functions of Windows expect text in UTF-16 instead. A literal with the prefix `w` has the type `*const u16`. It is converted to UTF-16 during compilation, and ends with a zero:

```
extern "C" { fn SetWindowTextW(window: *(), text: *const u16) -> i32 }

SetWindowTextW(window, w"Cat")
```

The text is UTF-16 on every platform. It is therefore not a `wchar_t` string on Linux and macOS, where a `wchar_t` has 32 bits. A character after U+FFFF takes two `u16`.

Neither kind of literal can contain a zero, as in `c"a\u{0}b"`, because C would ignore the text after it.

#### Callbacks

A function that is declared with `extern "C"` and has a body can be called from C. It must state its return type, even if that is `()`. C functions cannot be overloaded. The type of a C function pointer is written in the same way, without a name:

```
extern "C" fn on_event(code: i32) -> i32 { ... }

extern "C" { fn set_handler(handler: extern "C" fn(i32) -> i32) }

set_handler(on_event)
```

A C function pointer is one address, with no place to store captures. A closure converts to one only if it captures nothing. Otherwise the conversion is a compile error. Many C libraries pass a pointer to data of the program's choice to the callback, which can be used in place of captures.

Some C functions, such as `dlsym` and `GetProcAddress`, find another function by its name and return its address. A [pointer cast](#pointer-casts) turns this address into a C function pointer:

```
extern "C" { fn dlsym(library: ?*(), name: *const u8) -> ?*() }

let address = dlsym(library, c"get_version") ?? return
let get_version = address as! extern "C" fn() -> u32
print(get_version())
```

The compiler cannot check that the function has this type.

#### Importing Headers

Importing a C header directly is not part of the language. It is a possible later addition, defined as shorthand for generating the `extern` declarations of the header and importing them as a module. Until then, a separate tool can generate the declarations.

## Style Guide

### Tuples

Use a tuple for two or three values whose meaning is clear from the context. Use a struct for more values, or when the type is part of a function that other modules use, because the fields of a struct have names.

### Implementations in libraries

In a library, implement an interface only for types that the library defines, or implement only interfaces that the library defines. This avoids conflicts with other libraries.

### Method calls

Use the dot form, as in `player.heal(10)`, unless the qualified form reads better. An operation that treats its arguments equally can read better in the qualified form, as in `Vector3.dot(a, b)`.

### Functions that free

A type that has to be given back implements [`Free`](#freeing-values), so that generic code and automatic implementations can free it. Any other function that ends a value also takes `self` and not a pointer. This shows that the value cannot be used afterwards, and lets an owned struct have the same function. Take a pointer only if the value must stay where it is, as a lock does, or if it can be used again.

### Operators

Implement an operator only if its meaning is what a reader expects from arithmetic. Use a named method for anything else, and for an operation that is slow or allocates memory.

### Return types of functions used by other modules

Write the return type of a function that other modules use, particularly if the function can fail. An inferred error type changes when the body of the function changes, and the change can cause errors in other modules.

### Tests

Put the tests of a file in a nested module `tests` in the same file. They can then use the private declarations of the file, while their helper functions and names stay separate from it. Put tests that use a package from outside in its [`tests` folder](packages.md#tests).

Use `@setup` for global variables that every test of a module needs. If only some tests need a value, create it in a helper function that returns it.

### Loops over large structs

Use `for &e in items` when the elements are large structs, even if the loop only reads them. Without the `&`, each step copies an element.

## Rationale

### No garbage collection

CatLang omits garbage collection for two reasons:

- **Performance.** Games must produce each frame within a fixed time budget, and garbage collection makes the time and cost of memory reclamation harder to control.
- **Simplicity.** A garbage collector is a hidden mechanism whose behavior can be challenging to reason about. Explicit memory management makes that reasoning visible in the code.

### No compile-time lifetime checking

Proving at compile time that references are valid requires lifetime rules, and ownership rules for every type. Those rules would be the largest part of the language, and they would affect function signatures, data structures, and closures. They also make common game patterns, such as arenas and objects that refer to each other, harder to write.

CatLang leaves reference validity to the programmer to keep the language small. The cost is that use-after-free and leaks are not compile errors. Runtime checks in debug builds reduce that cost.

### Owned structs on request

Forgetting to give something back, or doing it twice, can be found without lifetimes: it is enough to follow each variable through one function. An owned struct therefore needs no annotations in signatures, and says nothing about pointers.

Only structs that ask for it are owned. If every type that refers to memory were owned, arenas would need exceptions, and generic code would have to work without copying its values. The cost is that the compiler does not report a `List` that is never freed, unless it is in an owned struct.

`owned` is a keyword and not an annotation, because it changes what the users of the type can do. The compiler does not call `free` on its own, because that would be code that runs without being visible. `defer` does the same in one line.

Ending a value without giving anything back is rare, and often a mistake. `forget` is therefore a word that a reader notices and can search for. `_` is written out of habit, so it would hide such a mistake.

Generic code that accepts owned types has to work without copying, which needs a different version of every container. Owned structs are useful before that exists, so only a few functions accept them at first. The cost is that a `List` of owned values is not possible yet, and a program has to use pointers or handles instead, which are not checked.

### Allocators as parameters

An allocator passed as a parameter shows in the function's signature that the function may allocate, and it needs no language rule beyond ordinary parameter passing. An implicit context would make calls shorter, but it would be a hidden mechanism. The cost of the explicit form is that allocators are sometimes passed through several layers of calls.

The global heap allocator exists so that a program does not have to set up an allocator before it can allocate. The author of a function chooses whether callers can omit the allocator, by giving the parameter a default value or not. This uses the general rule for default parameter values, not a special rule for allocators. The cost is that a call that omits the allocator does not show that it may allocate; only the signature does.

A function can also use the global heap allocator directly, without taking a parameter. This is permitted, but it hides the allocation from callers.

### Errors as values

A function that can fail says so in its return type, and each point where a failure can end the function early is marked in the code. Exceptions would hide both. A result is also a value that can be stored, transformed, and passed to functions, which suits a functional style.

The propagation operator keeps the common case short. The cost is that every function between a failure and the code that handles it must include the failure in its return type.

`Result` is declared like any other type, because discriminated unions and generics are both useful features in their own right.

### Declared interfaces

Declared requirements let the compiler check generic code on its own, report a mismatch at the call instead of inside the generic code, and use the requirements for inference. An explicit implementation also means that a type never satisfies an interface by accident. The cost is that interfaces need more rules than unchecked substitution, and implementations must be written out.

### Marked interface values

A call through an interface value goes through a pointer, which is slower than a direct call and usually prevents inlining. The `dyn` marker keeps that cost visible. Generic code, which selects functions at compile time, is the default, and a programmer asks for runtime selection by name.

### Closures as values

Functional code relies on functions that use the variables around them. Storing captures in the closure value allows this without a hidden allocation. It also reuses the behavior of structs, interfaces, and `dyn`, instead of adding a separate mechanism. The cost is that storing closures for later use requires `dyn` and a decision about where each closure is stored.

Capture by copy is the default because it is safe when a closure outlives the scope that created it. Capture by reference is useful but can leave a dangling reference, so it is available and must be written out.

### Composition instead of inheritance

Inheritance brings in subtyping, virtual methods, and either object slicing or hidden pointers. Subtyping also complicates type inference and overload selection. Composition avoids these, and keeps memory layout predictable, which matters for performance in games.

Embedding removes the repetition of naming the inner struct at each access. It does not share named interfaces, because a type would then implement an interface that nobody declared for it. The short form for implementing an interface through an embedded field keeps the declaration without the repetition.

Because embedding is only a shorthand, it adds no new relationship between types. Name conflicts are errors, so there is no precedence rule to remember. The cost is that adding a field to an embedded struct can cause a conflict in a struct that embeds it.

### Specialization

Specialization lets generic code use a faster implementation for particular types without the caller asking for it. "The most specific definition wins" is also the rule a programmer would expect from function overloading, so CatLang uses one rule for both. A tie is an error in both cases. Breaking ties by declaration order would let more programs compile, but moving code could then change what a program does.

The cost is that reading a general implementation does not show whether a more specific one replaces it for a given type.

### Default values as overloads

Defining default values in terms of overloading means they need no rules of their own. For example, a conflict between a default value and another definition is an ordinary redefinition, reported where the functions are defined instead of where they are called.

### Fixed variables by default

Marking the variables that change shows a reader where state changes, and lets the compiler catch accidental reassignment. `let` and `var` are equally short because mutation is an ordinary part of CatLang, not something to penalize.

Captured copies are fixed because assigning to one would change only the closure's copy. Forgetting to list a reference is therefore a compile error, not a change that is silently lost.

### No null pointers

If any pointer can be null, a forgotten check is a crash at runtime. Giving a possibly missing pointer a different type makes the forgotten check a compile error, without any lifetime rules. `Option` is an ordinary type, so the same mechanism works for values that are not pointers. The cost is that a struct that needs a pointer before its target exists must use `?*T` and check it at each use.

### Writable pointers by default

Changing a value is the typical reason to pass a pointer to it, so `*T` allows writing, and a read-only pointer is marked with `const`. Making `*` and `const` ordinary unary operators means that every combination can be read from left to right, with no special cases. The cost is that a function that only reads through a pointer, but omits `const`, cannot accept the address of a `let` variable.

### Blocks as expressions

One rule for the value of a block covers functions, `if`, and `match`. It also works well with `let`: a value can be computed through branches without declaring a variable that changes. The cost is that the last line of a block is significant, so adding a line at the end can change the block's value. Type checking catches most such mistakes.

### Exhaustive matching

Because a `match` must cover every value, adding a variant to a union produces a compile error at each `match` that needs to be updated. A `match` with a `default` arm does not have this benefit, because `default` also covers the new variant.

### Methods belong to types

Dot notation says that an operation belongs to a particular type or value. Only functions in an `implement` block can be called with it. `Vector3.lerp(a, b, t)` and `a.dot(b)` read differently, and the difference carries meaning: the first is an operation that the type provides, and the second is something done with `a`. If any function could be called with a dot, the notation would no longer say where the operation belongs. The cost is that methods and other functions are separate concepts.

### A module's own methods win

A module brings the methods of every module that it imports into scope, and a library can gain a method in a later version. If that caused an error, adding a method to a library could stop programs that already have one with the same name. The nearer method wins, as a name in an inner module hides one in an outer module. The cost is that the same call can mean different things in two modules, so the compiler gives a warning. Giving the method another name removes it.

### Exports are written

If every import were passed on, a module would offer names that it only uses itself, and removing an import could break other modules. If nothing could be passed on, a library would have to be one file, or its users would depend on how its files are arranged. The word `export` shows which names are meant for others. The cost is a file that lists them.

### Extension through interfaces

Every method comes from an implementation of an interface, so there is only one way to add methods to a type, wherever the type is defined. Anonymous interfaces give this the convenience of an extension block without adding a separate feature.

### Files as modules

When each file is a module, every name can be traced to one file, and there is no separate module structure to declare or keep in sync. Circular imports are allowed because game types often refer to each other: a player refers to a weapon, and the weapon refers to its owner. An `index` file lets a module grow from one file into a folder without changing the code that imports it.

### Public by default

Most data in a game is shared between modules, so making declarations visible by default keeps ordinary code short. One rule covers every kind of declaration. The cost is that internal details are easy to expose by accident, and hard to make private once other modules use them.

### Global values computed during compilation

Running code before `main` would hide work that is hard to see, time, or handle errors from. Computing starting values on first use would hide a check in each access, and could cause a pause in the middle of a frame. With values computed during compilation, there is no startup order to reason about, even when modules import each other in a circle, and `main` shows how the program starts.

### Inference stops at parameters

Overloaded functions are selected by the types of their parameters, so the compiler must know those types before it can check a call. This is why parameter types are written and return types do not have to be. The cost of an inferred return type is that a change to a function's body can change its return type, and the resulting errors then appear in its callers.

### Checks in release builds

A failed check stops the program at the bug, instead of letting it corrupt memory and fail somewhere unrelated. The cost is a small amount of speed, mostly in tight loops. An `unchecked` block removes that cost where it matters, and marks the code that has taken on the risk.

Use-after-free is treated differently because of its cost: a bounds check is a comparison, while detecting use-after-free requires tracking every allocation.

### Wrapping integers

Integer arithmetic is everywhere in a program, and checking all of it costs speed and can prevent the compiler from processing several values at once. Wrapping is fast, and it gives the same result in debug and release builds. The cost is that an accidental overflow is not reported, so a compiler flag is available to find such bugs.

### Lossless conversions

An automatic conversion that cannot change a value has no surprising result, so writing it out would add noise without adding safety. A conversion that might change the value is written explicitly, so that the possible loss is visible. If the value might not fit at all, the program must also say what happens then, so no conversion silently gives a different number. The rule also fits overload selection: `u8` is more specific than `i32`, because an `i32` parameter accepts every `u8`.

### Statements end at the end of the line

Continuation follows one rule: a statement continues when it could not have ended, or when the next line could not begin a new one. An alternative is to decide by the spacing around an operator, but then `- bonus` and `-bonus` would mean different things.

A language with this rule can silently drop a line that starts with `-`, because the line is a valid statement on its own. Making unused values an error closes that trap in most cases. It remains when such a line is the last one in a block, because the line is then the block's value. Type checking catches many of those cases, but not all.

### Angle brackets for type arguments

Angle brackets are the most familiar notation for generics, but they are also comparison operators. Deciding by what follows the `>` means that type arguments are written the same way everywhere, and that a file can be parsed without looking up names in other files. The cost is that two comparisons side by side can be read as type arguments. This is rare, and it normally causes a compile error instead of a wrong result.

### One enum feature

`enum` covers both a plain list of names and variants that carry data, so there is no separate feature for each. The word `union` stays free for the unchecked unions of C. Type joins are convenient when the variants already exist as types, and `match` and exhaustiveness apply to them as they do to enums. A join is matched by type, because its variants are types and have no names of their own. A leading `.` therefore always means a variant that an `enum` declares.

### Numbers for enums on request

An enum has numbers only if its declaration says so. Without them, the order of the variants is not visible outside of the program, so moving one cannot break a file or a protocol. A cast from an integer checks that the variant exists, because a value without a variant would make every `match` on it wrong. This is also why C functions cannot use these enums directly.

### Bits state their positions

A `bits` field says where its bits are, and not only how many it has. Hardware manuals and C headers state positions, and a new field cannot silently move the others. The compiler knows the range of each field, so it finds a number that is too large before it changes the field next to it.

The bits of a field that is left out are 0, although a struct reports a missing value. A type with sixteen flags would otherwise need sixteen default values. `unchecked` code drops the bits that do not fit, instead of leaving the behavior undefined. This costs one operation, and a wrong neighbor in a register is hard to find.

### Joins convert automatically

A conversion to a larger join cannot lose information, so it is automatic, as it is for numbers. This lets a function call others that fail in different ways and combine their errors without conversion code. There are two costs. Joins are compared by their contents, while declared enums are compared by name. Converting a smaller join to a larger one can also take a small amount of work at runtime, because the stored variant can have a different number in the larger join.

### Joins of equal type parameters

`A | A` is `A`, so a generic function cannot always tell which of its type parameters a value belongs to. A join that kept them apart would need a name or a position for each type, and would then be an enum. The order of the types could matter, and an `A` could not convert to `A | A` automatically, because either place would fit.

An arm that the type arguments make useless is not an error, because a generic definition is checked once, without knowing them. A requirement that two type parameters have no type in common would have to be repeated by every generic function that calls such a function. It would also forbid harmless uses, such as a closure that fails with the same type as the function that runs it.

### Variants written with their type

A leading `.` marks a name as a variant, so a pattern can always be read without knowing which variants exist. A misspelled variant is an error, not a new variable. The short form avoids repeating the name of the type in every arm.

### Collections in a library

A built-in growable list would mean that the language itself allocates memory, and it would then need a rule for which allocator to use. Keeping such types in a library preserves the rule that an allocator is an ordinary parameter. Slices are built in so that a function can work with arrays, lists, and parts of either without depending on a particular collection.

### Deferred statements belong to a block

A variable and its cleanup both end with the block that contains them. If cleanup waited for the end of the function, a loop would keep every resource until the function returned, and the program would need a hidden list of pending cleanup. Reverse order means that something created later, which can depend on earlier things, is cleaned up before them. The cost is that a `defer` inside an `if` runs when the `if` ends, so conditional cleanup for a whole function needs a different form.

### A separate form for cleanup on failure

Lifetimes are not checked by the compiler, so a leak on a failure path is hard to notice: such paths rarely run during testing. `errdefer` places that cleanup next to the code that makes it necessary, and covers every later point of failure. The alternative, a flag that the function sets when it succeeds, is easy to forget. The cost is that the language must know which variant of `Result` is a failure. Error propagation already requires this.

### Automatic success

A present value or a success is the ordinary case, and converting to it cannot lose information, so the conversion is automatic. A failure is always written out, so it stands out in the code. The cost is that `Option` and `Result` have a conversion that other enums do not have.

### Inferred error types

The errors that a function can return are already determined by its body, so the compiler can list them more accurately than a programmer. The cost is that a new `?` can widen the error type without a visible change to the signature. A caller that handles the errors with an exhaustive `match` then gets a compile error, which shows where the new error must be handled.

### Closures that cannot fail

A function that runs a closure and passes on its errors needs a type parameter for them. Without a rule for closures that cannot fail, such a function would need a second version, or the closure would have to name an error type that it does not use. `Never` already says that something does not happen, and leaving it out of joins makes the result as simple as if the closure had no error type.

### Shorthands for missing values

Missing values and failures are common, so each frequent way to handle them has a short form, and `match` covers the rest. An alternative is for a check such as `target != .None` to change the type of `target`. That requires the compiler to track what is known at each point in a function, and it does not work for values that other code can change.

### Starting values are required

Requiring a starting value works for every type. The alternative of using zero does not: a pointer is never null, so it has no zero value, and a forgotten field would silently be zero. `uninit` avoids the cost of filling memory that is about to be overwritten, and makes the risk visible. The cost is that adding a field without a default value causes an error at each place that creates the struct, although each of those places needs a decision about the new field.

### Checking unused code

Leaving unused functions and libraries out keeps a program small, and lets a program contain bindings for a library that only some of its uses need. The code is still checked, because an unused function would otherwise break without notice when something that it depends on changes. The cost is that a broken file in the folder of a program stops compilation, even if nothing imports it.

### Operators as interfaces

Vector math is a large part of game code, and it is hard to read as method calls. Defining operators as interfaces makes them available to every type, and lets generic code require them, without a new mechanism. The numeric types implement the same interfaces, so one generic function works for numbers and vectors. The cost is that an operator can hide a function call, and that a type can give an operator an unexpected meaning.

### C declarations before C headers

`extern` declarations need few rules, and they show every C function that a program uses. Importing headers directly would require each CatLang compiler to include a C compiler, and this document to define how each feature of C, including macros, maps to CatLang. Because header imports can be defined in terms of `extern` declarations, they can be added later without changing anything that exists. The cost is that large C libraries need generated declarations.

### Three forms of platform-specific code

A known condition keeps both branches checked, so a change that breaks the code for another platform is an error at once. It is the best choice where it is possible, but it cannot give a type different fields, or leave out an import. `@only` can, and files suit a part of a program that has little in common between platforms. The cost of the last two is that mistakes in the code for another platform are found only when the program is compiled for it.

Which conditions count as known is a fixed rule, and not whatever the compiler can work out. Otherwise a small change to a function could decide whether a program needs a library, and nothing at the `if` would show it. With `const`, the condition itself shows that its value is computed during compilation.

The ending of a file name is the name of a platform, and there is no list of these names. The cost is that a misspelled ending is not an error. The file is then treated as one for another platform.

### Conditions instead of platform names

If the compiler had a fixed list of platforms, a port to a new one would need a change to the compiler. In C, a program tests names that the build defines, and a misspelled name counts as undefined, so the mistake goes unnoticed. A condition in CatLang is an ordinary value, so a misspelled constant is a compile error, and conditions need no rules of their own. The cost is that a platform's name is still a string in one place, where its constant is declared, and the compiler cannot tell whether that string is misspelled.

### Concurrency in libraries

Most game engines have their own job system, so the language provides only what a library cannot: rules for shared memory, and atomic operations. Checking at compile time that threads share data safely would need rules like those for lifetimes, which CatLang leaves out for the same reasons. Coroutines suit scripted sequences, but they need rules for where their state is stored and how they interact with `defer`. They can be added later without changing existing programs.

### The order of an atomic operation

Most programs never need a weaker order, so it is an optional argument, and leaving it out gives the safest one. The argument is at the operation because one value is often used with several orders. The cost is that some combinations have no meaning. The order must be known during compilation so that the compiler can reject them.

### Automatic implementations on request

If every type had `==` automatically, the result would be wrong without warning for types where some fields should not count, such as a cached value. If every implementation were written by hand, it would be repetitive, and a new field would be easy to forget. A request takes one line, and it records the decision that comparing every field is correct for the type.

The automatic `Comparable` and `Default` of an enum depend on the order of its variants, unless it has numbers, which then decide `Comparable`. The cost is that moving a variant can change what a program does.

### Freed fields

An automatic `Free` ignores fields that have nothing to free, because most fields of most structs are like that, and naming each of them would hide the few that matter. If a field may contain something to free, but the compiler does not know how, the request is an error. The cost is that some leaks have no message, such as a field with a slice, or with a struct that does not implement `Free`. An error for those would depend on private fields of other modules, so a change in a library could stop the programs that use it.

### Compile-time evaluation without a marker

A marker for functions that can run during compilation would spread to every function that they call. Without one, there is a single rule: a function can run during compilation if everything that it does is possible then. The cost is that a change to the body of a function can cause an error at a global variable that depends on it. CatLang does not use compile-time evaluation to work with types, because generics and interfaces already do that.

### `const` before an expression

A global variable can hold every value that is computed during compilation, but it needs a name in the whole module, even if only one line uses the value. `const` is shorter, and shows at the place of use when the value is computed. A global variable is still better for a value that has a meaning of its own, or that is used more than once. The cost is that `const` has two meanings: in a type, it says that something cannot be changed there.

### Running out of memory

On most systems, running out of memory is rare, and a game can do little about it except stop. If every allocation returned a `Result`, that failure would be part of the error type of nearly every function that allocates. Stopping by default keeps ordinary code short, and `try_create` serves programs that work within a fixed amount of memory.

### The dot works through pointers

Whether a program has a value or a pointer to it seldom matters to a reader who looks at a field access or a method call, so both are written the same way. The cost is that `player.heal(10)` does not show that `player` can change. It can change only if it was declared with `var`, so the possibility is still marked in the code.

### One name for unneeded values

`_` has the same meaning in every place where a value can be named, so discarding a result needs no keyword of its own. A function cannot declare that its result may be ignored, because a call that ignores a value would then look the same as a call that has none.

### A copy of generic code for each type

Separate copies give the fastest code, and make the cost of generic code predictable. If the compiler chose between separate and shared copies on its own, performance would depend on a decision that is not visible in the code. The cost is larger programs and longer compile times, so a function can request a shared copy with an annotation.

This differs from `dyn`, which allows values of different types to be used together. A shared copy still works with one type at a time. It is slower, because it reads the sizes of its values from a table and calls even the smallest functions of an interface, so it suits large functions that are used with many types and do not run often.

### No tuple with one element for packs

A query with one selector gives `(id, place)`, as code that is written by hand would. If an expansion always gave a tuple, this would be `(id, (place,))`, and the language would need a type that is useful only for packs. The cost is that a result can lose its tuple, so a program that changes from two selectors to one also changes its pattern.

### Aliases without requirements

The body of a function is hidden from its callers, so the signature has to state what the function needs. Otherwise, a change in the body could cause errors in other modules. The fields of a struct are visible, but its `implement` blocks can be in other places, and they need to know what its type parameters can do. An alias has neither problem. It defines nothing new, and its meaning is in the same line, so a requirement would only repeat it. The cost is an exception to the rule for generic definitions.

### Annotations and keywords

One question decides whether something is an annotation: does the caller need to know about it? If so, it is part of the signature. If not, it is an annotation. A reader who wants to know what a program does can therefore ignore every annotation. Annotations are requirements because a programmer who depends on one, usually for performance, needs to know when it has no effect.

### Tests as annotated functions

A test is a function that something outside the program calls, so nothing else about it needs to be new. It can be next to private code, and does not have to be listed anywhere. An annotation fits, because the callers of a function do not need to know that it is a test. The cost is that a mistake in a test stops the compilation of the program, as for any other unused code.

`@setup` exists because a forgotten call of a helper function often goes unnoticed: a global variable that starts as `uninit` can contain anything. `@teardown` frees what `@setup` allocated. A single function that receives the test and calls it could use `defer` for both, but it would be longer in the common case, and could forget the call. The cost is that a test does not show everything that runs before it. This is why they do not apply to other files.

### No structure-of-arrays layout

Storing each field of an array's elements in its own array can be much faster, and it is tedious to write by hand. CatLang has no support for it, because a pointer to an element would then need more than one address. Either every pointer would become more complex, or pointers would come in several kinds. A pointer that is always one address is simpler to understand.

### Data and functions are separate

A struct definition lists only data, and `implement` blocks add functions to a type. Every method then comes from an implementation of an interface, which can be anonymous. This gives one rule for the methods of structs and enums, for extensions, and for interfaces. Methods with the same name can exist side by side, and only a call that is ambiguous is an error.

### Implementations anywhere

Connecting libraries is ordinary work in a game, so the program that uses two libraries can implement the interface of one for a type of the other. If each module could use a different implementation for the same type, the type would behave differently in different places. For example, a hash table that is filled in one module could fail to find its entries in another. The cost is that two libraries can both declare the same implementation, and the program then cannot use both without a change to one of them.

### Pointers convert to interface values

A `dyn` value is a pointer that also knows its functions, so converting a pointer to one loses nothing that the receiver asks for. The `dyn` in the signature already shows where runtime lookup begins. The `&` is still written, as in closures and loops, because the receiver gets a reference that must stay valid.

### Interfaces that require others

Generic code for numbers needs many operators, and a function that calls another one must repeat its requirements. A required interface states the list once. It reuses the form of the requirements on a type parameter. The cost is that adding a requirement to an interface can stop existing types from implementing it.

A type does not implement such an interface automatically when it has everything that is required, because an implementation is always a declaration. The interface can stand for a promise that its requirements do not show.

### Function bodies in interfaces

A new allocator needs to implement only the basic operations, and every allocator then has the same convenient functions. A type can replace a provided function when it can do the work faster. The cost is that a reader must check the implementation to know which version is used.

### Unsigned indexes

An index or a length can never be negative, so its type is unsigned and reflects the range of values that it can have. The cost is that subtracting from a length can wrap around to a very large number, and that a signed number must be converted before it is used as an index. `--check-overflow` finds the first kind of mistake.

### 32-bit numbers by default

Games mostly use `f32`, and an `f64` does not convert to an `f32` automatically. If literals were `f64` by default, ordinary code would need many type annotations. The cost is that code that needs more precision, such as a simulation that adds up time for hours, must ask for `f64`.

### Formatted literals without allocation

Producing a `string` from a formatted literal would need memory, and so an allocator. A formatted literal is instead a value that knows how to produce its text, so that printing one allocates nothing, and the allocation is visible when a program does need a `string`. The prefix shows that the literal has a different type.

### A literal for UTF-16

A function that is evaluated during compilation could convert a `string` to UTF-16. It would have to return an array, whose length depends on the text, and the program would then need a variable for the array and a pointer to its first element. `w"..."` is as short as `c"..."`, and a fixed text needs no memory from an allocator. The prefix is the one that Windows programmers know from `LPCWSTR` and the `W` at the end of function names. The cost is that it can be mistaken for the `wchar_t` of other platforms.

### Loops use iterators

Because `for` is shorthand for calls to `next`, it works with lists, trees, hash tables, and sequences without an end, and `break` and `return` need no special treatment. A library can add functions such as `filter` and `map` to every iterator, and generators could use it if they are added.

### Tuples for small groups

A function that returns two values, or a loop that needs an index with each element, would otherwise need a struct for each combination. Tuples cover these cases, and unit is then the tuple with no elements instead of a special type. The cost is that the elements have no names, so a tuple can be used where a struct would be clearer.

### Method calls on temporary values

A formatted literal is often displayed at once, and a variable for it would only add a line. A method that takes a `*const Self` cannot change the value, so it makes no difference that it receives a copy. A method that takes a `*Self` could change it, and the change would be lost without warning, so that call is an error. The cost is that a method can return a pointer into the temporary copy, which dangles after the block ends.

### Tuples are not split into parameters

`(a, b) => ...` always has two parameters, and `((a, b)) => ...` always has one. If a tuple were split automatically, the meaning of a closure would depend on the function that it is passed to. The cost is a second pair of parentheses.

### Unit as an ordinary type

If "no value" were a special case, generic code and types such as `Result` would each need a separate form for functions that return nothing. With `()`, the same rules cover them.

### Widths for every type

A table can contain any type that has a text, such as the variants of an enum, so a width does not depend on the type. The text of a value that is not a number, a string, or a character is produced twice, once to measure it and once to write it. The alternatives are to allocate memory for the text, or to pass the format to every implementation of `Display`, which would then have to handle it.

### A default value for allocators

`Default` is an ordinary interface, so the heap allocator needs no special name, and other types can use the same mechanism. A parameter that is declared with `= default()` says that the function has no particular requirement.

### `params` as shorthand

A variable number of arguments makes some calls easier to read, such as joining the parts of a path, and lets programs write their own formatting functions. As shorthand for an array literal, it needs no new way of passing arguments. The cost is that a call does not show that the function receives a slice of temporary storage.

### Temporary storage in two places

A value often serves only as one argument, and a variable for it would add a line without adding a name that helps the reader. Writing `draw(button)` without `&` is convenient, and safe while the copy lasts as long as the reference. In an assignment to a field or in a `return`, the same conversion, or a `&` before the result of a call, would leave a dangling reference with nothing in the code to suggest one. Limiting them to arguments and the starting values of variables prevents this without any rules for lifetimes.

### One root for imports

A module has the same path in every file, so a reader always knows which file an import refers to, and moving a file does not change its own imports. Projects and packages change at a different pace from the language, so they have a [separate document](packages.md).

### Shadowing in blocks

Shadowing lets a value keep one name while it goes through several steps, or while it is unwrapped from an `Option`, instead of needing a new name for each step. The cost is that one name can mean different things in different parts of a block. Declarations outside a function have no order, so a second one with the same name has no clear meaning and is an error.

### Conditions without parentheses

Parentheses around every condition would remove the need for a rule about braces, but they would add noise to every `if` and every loop. A struct value written directly in a condition is rare, so only that case needs parentheses.

### One form for casts

Every cast that can fail gives an option, so the usual ways to handle a missing value apply to it, and `as!` is short for the most common one. Pointer casts use the same form. The cost is that a pointer cast can succeed and still be wrong, because the program cannot check what the memory holds. Pointer arithmetic uses named functions, so that it does not look like ordinary arithmetic, and slices remain the easier choice.

### A program can replace `math`

`math` is a common name for a file. If the library reserved it, a program with such a file would stop compiling, even if it never used the library. The cost is that a program with its own `math` cannot import the library under this name. `std` has no such exception, because the other libraries depend on it.

### Characters are not numbers

A character has a number, but arithmetic on it is usually a mistake outside a few ranges such as `'a'` to `'z'`, and the result might not be a character. A program therefore writes the conversion in both directions, with the same forms as for numbers. The cost is that code such as `(u32(c) - u32('0'))` for a digit is longer than in C.

### Pointers in patterns

Captured variables, loop variables, and names in patterns follow one rule: they are copies, and `&` gives a reference. Without it, changing one value inside an enum would require building the whole value again. The cost is that the pointer becomes invalid when the enum changes to another variant, which the programmer has to avoid, as with any other pointer to memory that is used for something else.

### Methods travel with their type

A value can reach a module that never imports the module of its type, for example as a field of another struct. Its own methods are always available, so that the program does not need an import only to call them. Methods that another module adds still need an import, because the program must choose to use them.

### Declared type parameters

If `implement Copy for List<T>` introduced `T` without a declaration, a misspelled type name would silently become a type parameter. Declaring every parameter after `implement` turns that mistake into an error, and uses the same notation as functions and types.

### Types inside interfaces

If the element type of an iterator were a type parameter, one type could implement `Iterator` for two element types, and a `for` loop could not know which one to use. The result of an operator has the same problem. A member type is decided once by the implementation. It also keeps signatures short, because generic code names it only when it needs to.

### Two versions for access

A type that gives out pointers to its contents declares one function for changing them and one for reading them. A single function that covers both would need a new kind of type in its signature. The cost is some repetition, mostly in libraries that define collections.

### Two meanings of indexing

An index outside a list is almost always a bug, while a key that is missing from a hash map is an ordinary case. `[]` therefore gives an element of a list, and an option for a hash map. The type of the result makes the program handle a missing key, and nothing is added to a hash map by reading it. The cost is that the meaning of `[]` depends on the type.

Assignment to a missing key adds it, because the program has asked for the value to be stored. The cost is that `=` after `[]` can be a function call, which can allocate memory.

A type that supports both meanings follows the rule for overloaded functions. A ban on such types would be a separate rule, and would reject a generic type such as `OrderedMap<K, V>` because of the one key type that is ambiguous. The cost is that the conflict is found where `[]` is used, not where the type is defined.

### Evaluation from left to right

A fixed order means that a program does the same thing with every compiler and in every build. C leaves the order open so that compilers can choose a faster one, but this seldom matters for speed, and the resulting bugs are hard to find.

### Shifts by too many bits

Processors disagree about a shift by more bits than the type has, and C leaves it undefined. In CatLang, one large shift gives the same result as several small ones. The cost is a check for a shift by an amount that is not known during compilation.

### An exit code for stopped programs

A failure that `main` returns is an ordinary result, and a failed check is a bug. The exit codes 1 and 2 let a script tell them apart.

### Literals in overloaded calls

A `u8` is more specific than an `i32`, so the rule for overloaded functions alone would choose the `u8` version for `show(1)` and the `i32` version for `show(300)`. The value of a literal would then select the function. Because a literal keeps its usual type where possible, both calls use the same function.

### Constant parts can be replaced

`const` in a field states that nothing changes that field on its own, such as an id that stays the same after the value is created. If it also prevented the replacement of the whole value, an array of such structs could not be sorted, and a pool could not reuse a slot. One constant field would pass that limit on to every type that contains it, as it does in C. The cost is that a constant field can still change along with the rest of its value.

### Type arguments without `const`

A generic definition is checked once, without knowing its type arguments. If `T` could be `const i32`, a definition that assigns to a `T` would be correct for some arguments and wrong for others, and the mistake would appear only where the definition is used. The cost is an exception to the rule that `const` can appear anywhere, and a function that should accept constant elements must say so with `[]const T`.

### Only the dot works through a pointer

`p.health` could not mean anything else, because a pointer has no fields. Indexing a pointer means something different in C, where it is unchecked pointer arithmetic. Writing `(*p)[i]` keeps the two apart. The cost is a longer form for a pointer to an array, which is rare because a slice usually takes its place.

### Strings as views

Strings follow the same division as slices and lists: the view is part of the language, and the types that allocate are in a library. `string` is a separate type from `[]const u8` so that a function can treat text differently from other bytes. Indexing is an error because its result would be part of a character for some text and a whole character for other text.

### Ranges exclude the end by default

Indexes start at 0, so the most common range is `0..count`, which gives exactly the valid indexes of a sequence of `count` elements. The shorter form is the common one. The cost is that a programmer must know the default, because other languages use `..` for a range that includes its end.

### Ranges are ordinary values

A range can be stored, passed, and used for any purpose that has a start and an end, such as the limits of a random number. It has one type for both `..` and `..=`, so a function that takes a range accepts both. The cost is a field that records which one was written, and a check of it when the range is used. A range that is written in a loop or inside `[]` has no such cost.

### Loop variables are copies

Closures and loops follow the same rule: a value is copied by default, and a reference is marked with `&`. A forgotten `&` is a compile error when the loop changes the element, because the copy is fixed. The cost is that a loop over large structs copies each one unless it uses `&`. The language accepts such a loop without a warning. A linter could report it.

### Function values are always constant

The captures of a closure are fixed, so a call has nothing in the closure to change. A `dyn fn` that could be written to would mean the same as one that could not, and `&` of a closure in a `let` would not convert to it for no visible reason. The cost is that `dyn` followed by `fn` differs from other interfaces, where `const` must be written.

### Arrow closures

`=>` has one meaning in closures and in `match` arms: it is followed by the result. Function types look like function declarations without the names. Because they are interfaces, closures follow the existing rules for generics and `dyn`.

### Arms in order

Overloads and interface implementations are selected by the most specific match, but `match` arms are selected by order. The difference is deliberate. Overloads can be declared in different places, where order has no meaning, while the arms of a `match` are together and are read from top to bottom. The error for unreachable arms catches arms that are in the wrong order, and most cases where the `.` before a variant is missing.

### `case` before each arm

Without a keyword, an arm that starts with `.` would continue the line above it. Starting each arm with `case` avoids an exception to the rule for statement endings, and makes arms easy to find when their bodies are long.

### Not purely functional

Functional syntax often makes code easier to read, but a purely functional language is too rigid when performance is critical. CatLang takes the syntax and first-class functions, and leaves out the purity requirement.

### Variables for each thread

A function that any thread can call sometimes has to know something about the current one, such as the queue of its worker in a job system. Without a `global thread var`, every function in between has to pass this along, and a closure can easily capture the worker of another thread.

The word `global` stays, so a search for it still finds every global variable that can change. `thread` is not an annotation, because the code that uses the variable has to know about it. The cost is that the signature of a function does not show that its result depends on the thread.

Nothing is freed when a thread ends. Code that runs at this point would be hidden, in an order that is hard to know.

### Permitting error-prone constructs

Global variables are the model case. They are prone to errors, but they are also very useful for a single piece of state that lasts for the lifetime of the program. A global variable should not be a programmer's default tool, and the compiler should not prevent its use when the situation calls for it.

CatLang requires the word `global` for a global variable that can change. It cannot be created by accident, it stands out to a reader, and every one in a program can be found with a search. Nothing else about its use is restricted.
