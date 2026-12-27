# CatLang

CatLang is a statically typed systems language for game development. It compiles to native code, infers most types, and has no garbage collection.

```
import std.{print}

/// Everything that makes a sound.
interface Noisy {
    fn noise(self: *const Self) -> string
}

struct Cat { name: string, lives: i32 = 9 }

implement Noisy for Cat {
    fn noise(self: *const Self) -> string { "meow" }
}

fn main() {
    let cats = [Cat { name: "Tom" }, Cat { name: "Mia", lives: 7 }]
    for cat in cats {
        print(f"{cat.name} has {cat.lives} lives and says {cat.noise()}")
    }
}
```

```text
Tom has 9 lives and says meow
Mia has 7 lives and says meow
```

The language, its libraries, and its tools are a draft. Every part of them can still change.

## Learning CatLang

1. [Getting Started](getting-started.md) installs the compiler, and goes from one file to a project with tests.
2. The [Tour of the Language](tour.md) shows each important feature with a short program. It is for people who know another programming language.
3. The [specification](spec.md) defines the whole language, and can be read from start to end.

## Looking something up

| Document | Contents |
| --- | --- |
| [Standard Library](std/index.md) | every type and function of `std`: collections, text, files, the terminal, threads, and more |
| [Math Library](math.md) | vectors, matrices, quaternions, and colors |
| [Built-in Names](builtins.md) | what every module can use without an import |
| [Packages](packages.md) | `purr`, the tool for projects, dependencies, C libraries, and tests |
| [Grammar](grammar.md) | the exact syntax |

[The README of the compiler](https://github.com/aszecsei/catlang/blob/main/compiler/README.md) describes how the compiler works, and how to change and test it.
