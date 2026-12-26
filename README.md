# CatLang

CatLang is a statically typed systems language for game development. It compiles to native code, infers most types, and has no garbage collection.

```catlang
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

## Install

You need:

- [Python](https://www.python.org) 3.12 or newer, for the script
- the [.NET 10 SDK](https://dotnet.microsoft.com/download), which builds the compiler
- [Clang](https://llvm.org), which `catc` uses to build your programs. On Windows, Clang needs the C++ build tools of Visual Studio
- [Node.js](https://nodejs.org) 22 or newer, only for the extension for VS Code

Then run this in the folder of this repository, and open a new terminal:

```text
python tools/install.py
```

The script copies the compiler, `std`, and `math` to a folder of their own, adds `catc` to your PATH after asking, and installs the extension if you have VS Code. Later changes in the repository do not affect the installed compiler. Run the script again to replace it, or with `--remove` to remove everything. `--help` lists its other options.

So far, CatLang was only installed in this way on Windows. The script supports Linux and macOS too, but nobody has tried it there.

## First steps

Put the example above in `cats.cat`, and run it:

```text
catc run cats.cat                    compiles the program and runs it
catc build cats.cat --release        makes an optimized program, here cats.exe
catc check cats.cat                  only reports mistakes
```

A program can also be a folder with a `main.cat` and other modules. `catc run .` runs the one in the current folder. `--lib` provides a library in CatLang, and `-L` names a folder with C libraries such as raylib:

```text
catc run my-game --lib physics=../physics -L path/to/raylib/lib
```

In VS Code, open the folder of your game. The extension shows mistakes while you type, and offers completion, find references, and rename. If the game uses `--lib`, put the same options in the setting `catlang.arguments`.

`examples/snake`, `examples/paint`, and `examples/prompt` run in a terminal, and need no other library. `examples/mouse_hunt` and `examples/wave_survival` need [raylib](https://www.raylib.com).

## Documents

| Document | Contents |
| --- | --- |
| [docs/spec.md](docs/spec.md) | the language, for reading from start to end |
| [docs/std.md](docs/std.md) | the standard library `std` |
| [docs/math.md](docs/math.md) | the math library `math` |
| [docs/grammar.md](docs/grammar.md) | the exact syntax |
| [docs/packages.md](docs/packages.md) | the design of `purr`, the tool for projects and packages, which does not exist yet |
| [compiler/README.md](compiler/README.md) | how the compiler works, and how to change and test it |
