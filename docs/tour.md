# Tour of the Language

This tour shows the important parts of CatLang with short programs. It is for people who know another programming language, preferably one with types. Each program is complete, so you can put it in a file and run it with `catc run`. The [specification](spec.md) has all the details.

## Variables and functions

`let` declares a variable that never changes, and `var` one that can. Types are inferred, except for the parameters of functions:

```
import std.{print}

fn area(width: f32, height: f32) -> f32 { width * height }

fn main() {
    let size = area(4.0, 2.5)
    var count = 0
    count += 1
    let small: u8 = 200
    print(f"{count}: {size}, {small}")
}
```

```text
1: 10.0, 200
```

A block gives the value of its last expression, so most functions need no `return`. A whole number is an `i32` and a number with a point is an `f32`, unless the context needs another type. A number converts to another type by itself only if [nothing can be lost](spec.md#conversions).

## Conditions and loops

Conditions have no parentheses. `if` has a value too:

```
import std.{print}

fn main() {
    for i in 1..=3 {
        let kind = if i % 2 == 0 { "even" } else { "odd" }
        print(f"{i} is {kind}")
    }

    var fuel = 3
    while fuel > 0 { fuel -= 2 }
    print(fuel)
}
```

```text
1 is odd
2 is even
3 is odd
-1
```

`1..=3` includes the 3, and `1..3` does not.

## Structs and methods

A struct contains only data. Its functions are in an `implement` block:

```
import std.{print}

struct Player { name: string, health: i32 = 100 }

implement Player {
    fn hurt(self: *Self, amount: i32) { self.health -= amount }
    fn is_alive(self: *const Self) -> bool { self.health > 0 }
}

fn main() {
    var player = Player { name: "Mia" }
    player.hurt(30)
    print(f"{player.name}: {player.health}, {player.is_alive()}")
}
```

```text
Mia: 70, true
```

`*Self` is a pointer through which the method can change the value, and `*const Self` one through which it can only read. A value is copied when it is assigned or passed to a function, so a function that changes the original takes a pointer.

## Enums and match

A variant of an enum can carry data. `match` must handle every variant, so a new one gives a compile error wherever it is missing:

```
import std.{print}

enum Shape {
    Circle(f32)
    Rectangle { width: f32, height: f32 }
    Empty
}

fn area(shape: Shape) -> f32 {
    match shape {
        case .Circle(radius) => f32.PI * radius * radius
        case .Rectangle { width, height } => width * height
        case .Empty => 0.0
    }
}

fn main() {
    print(area(.Rectangle { width: 2.0, height: 3.0 }))
    print(area(.Empty))
}
```

```text
6.0
0.0
```

`.Empty` is short for `Shape.Empty` where the type is known.

## Missing values

There is no null. A value that can be missing has an option type, written `?T`, and the program has to check it before it can use the value:

```
import std.{print}

fn find(names: []const string, wanted: string) -> ?usize {
    for (i, name) in names.iter().enumerate() {
        if name == wanted { return i }
    }
    return .None
}

fn main() {
    let names: []const string = ["Tom", "Mia"]
    if let i = find(names, "Mia") { print(f"found at {i}") }
    print(find(names, "Ben") ?? 99)
}
```

```text
found at 1
99
```

`x!` gives the value too, and stops the program if there is none. `x.map(i => i + 1)` changes the value if there is one, and [gives another `?usize`](spec.md#changing-the-value-inside). `[]const string` is a slice, which refers to elements that are stored somewhere else.

## Failures

A function that can fail returns a `Result`. There are no exceptions, and ignoring a `Result` is a compile error. `?` gives the value, or returns the failure to the caller:

```
import std.{print}

enum ConfigError { MissingValue, BadNumber }
implement Display for ConfigError

fn parse_setting(line: string) -> Result<i32, ConfigError> {
    var parts = line.split('=')
    _ = parts.next()
    match parts.next() {
        case .None => .Err(.MissingValue)
        case .Some(text) => {
            if let value = i32.parse(text) { value } else { .Err(.BadNumber) }
        }
    }
}

fn sum(a: string, b: string) -> Result<i32, ConfigError> {
    parse_setting(a)? + parse_setting(b)?
}

fn main() {
    for (a, b) in [("x=1", "y=2"), ("x=1", "y"), ("x=one", "y=2")] {
        match sum(a, b) {
            case .Ok(total) => print(total)
            case .Err(error) => print(f"failed: {error}")
        }
    }
}
```

```text
3
failed: MissingValue
failed: BadNumber
```

A bug, such as an index out of bounds, is not a `Result`. It [stops the program](spec.md#runtime-checks), in release builds too.

## Interfaces and generics

An interface names the functions that a type must have. A type implements it with a declaration:

```
import std.{print}

interface Animal {
    fn name(self: *const Self) -> string
    fn greet(self: *const Self) { print(f"I am a {self.name()}") }
}

struct Cat {}
struct Dog {}
implement Animal for Cat { fn name(self: *const Self) -> string { "cat" } }
implement Animal for Dog { fn name(self: *const Self) -> string { "dog" } }

fn introduce<A: Animal>(animal: A) { animal.greet() }

fn main() {
    introduce(Cat {})

    let (cat, dog) = (Cat {}, Dog {})
    let animals: [2]dyn const Animal = [&cat, &dog]
    for animal in animals { animal.greet() }
}
```

```text
I am a cat
I am a cat
I am a dog
```

`introduce` is compiled once for each type, so its calls are as fast as direct ones. A `dyn` value can refer to any type with the interface, and finds the function while the program runs. The compiler can [write some implementations](spec.md#automatic-implementations) itself, such as `implement Equal for Cat`.

## Closures and iterators

A closure is written as its parameters, `=>`, and its body:

```
import std.{List, print}

struct Enemy { name: string, health: i32 }

fn main() {
    let enemies = [
        Enemy { name: "Rat", health: 4 },
        Enemy { name: "Dog", health: 20 },
        Enemy { name: "Owl", health: 9 }
    ]
    let limit = 5

    let strong = enemies.iter().filter(e => e.health > limit).map(e => e.name).to_list()
    defer strong.free()
    print(strong.items())
}
```

```text
[Dog, Owl]
```

A closure copies the variables that it uses. To change one, list it as in [`[&total] e => { total += e.health }`](spec.md#capture-mode). The standard library has [more functions for iterators](std/iterators.md).

## Memory

Nothing is freed automatically. A type that needs memory implements [`Free`](spec.md#freeing-values). `defer` runs its function `free` when the block ends:

```
import std.{GrowingArena, List, print}

struct Level { name: string, enemies: List<i32> }

fn load_level(a: dyn Allocator) -> *Level {
    let level = a.create(Level { name: "Cave", enemies: List.init(a) })
    level.enemies.push(3)
    level.enemies.push(5)
    level
}

fn main() {
    let heap: dyn Allocator = default()
    let numbers = heap.create_slice(4, 0)
    defer heap.free_slice(numbers)
    print(numbers)

    var arena = GrowingArena.init()
    defer arena.free_all()
    let level = load_level(&arena)
    print(f"{level.name}: {level.enemies.items()}")
}
```

```text
[0, 0, 0, 0]
Cave: [3, 5]
```

A function that allocates takes an allocator, so its caller decides where the memory comes from. Here, the arena frees the whole level at once.

The compiler does not prove that a pointer is still valid. Debug builds stop at the first use of memory that was freed, and report memory that was never freed. For something that must be given back exactly once, an [`owned struct`](spec.md#owned-structs) lets the compiler check it.

## Modules

Each file is a module, and everything in it is visible to other modules unless it is `private`. The path in an `import` starts at the folder of the program:

```
import enemies.boss            // the file enemies/boss.cat, used as boss.spawn()
import physics.{Body, step}    // the file physics.cat, used as Body and step
```

A module from a library looks the same, as in `import std.{print}`. [Packages](packages.md) describes how to add libraries.

## C libraries

An `extern "C"` block declares the functions of a C library, which are then called like any others:

```
import std.{print}
import std.c

extern "C" { fn abs(x: c.int) -> c.int }

fn main() { print(abs(-5)) }
```

```text
5
```

`@link("raylib")` before the block [names the library](spec.md#the-c-interface) that contains them. The functions of the C standard library need no `@link`.

## Where to go next

- [Standard Library](std/index.md): collections, text, files, the terminal, threads, and more
- [Math Library](math.md): vectors, matrices, quaternions, and colors
- [Specification](spec.md): the whole language, including what this tour leaves out, such as [type joins](spec.md#type-joins), [embedding](spec.md#embedding), [operators for your own types](spec.md#operators), and [compile-time evaluation](spec.md#compile-time-evaluation)
