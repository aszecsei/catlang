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
- the [.NET 10 SDK](https://dotnet.microsoft.com/download), which builds the compiler and the package tool
- [Clang](https://llvm.org), which `catc` uses to build your programs. On Windows, Clang needs the C++ build tools of Visual Studio
- [Node.js](https://nodejs.org) 22 or newer, only for the extension for VS Code

Then run this in the folder of this repository, and open a new terminal:

```text
python tools/install.py
```

The script copies the compiler `catc`, the package tool `purr`, `std`, and `math` to a folder of their own, adds both programs to your PATH after asking, and installs the extension if you have VS Code. Later changes in the repository do not affect the installed programs. Run the script again to replace it, or with `--remove` to remove everything. `--help` lists its other options.

So far, CatLang was only installed in this way on Windows. The script supports Linux and macOS too, but nobody has tried it there.

## First steps

Put the example above in `cats.cat`, and run it:

```text
catc run cats.cat                    compiles the program and runs it
catc build cats.cat --release        makes an optimized program, here cats.exe
catc check cats.cat                  only reports mistakes
```

For a project with several files, tests, or libraries, use `purr`:

```text
purr new my_game                     creates a folder with a manifest and a first program
cd my_game
purr run                             builds the program and runs it
purr test                            runs its tests
```

The manifest `catlang.toml` lists the packages and C libraries that the program needs. [docs/packages.md](docs/packages.md) describes it.

`catc` can also build a folder with a `main.cat` and other modules without a manifest. `--lib` provides a library in CatLang, and `-L` names a folder with C libraries such as raylib:

```text
catc run my-game --lib physics=../physics -L path/to/raylib/lib
```

In VS Code, open the folder of your game. The extension shows mistakes while you type, and offers completion, find references, and rename. It finds the libraries of a package on its own. Without a manifest, put options such as `--lib` in the setting `catlang.arguments`.

`examples/snake`, `examples/paint`, and `examples/prompt` run in a terminal, and need no other library. `examples/mouse_hunt` and `examples/wave_survival` need [raylib](https://www.raylib.com).

## Documents

The documents are also a website: <https://aszecsei.github.io/catlang/>. The folder [`website`](website/README.md) builds it from `docs/`.

| Document | Contents |
| --- | --- |
| [docs/getting-started.md](docs/getting-started.md) | installing CatLang, and a first project |
| [docs/tour.md](docs/tour.md) | the important features, for people who know another language |
| [docs/spec.md](docs/spec.md) | the language, for reading from start to end |
| [docs/builtins.md](docs/builtins.md) | the names that need no import |
| [docs/std](docs/std/index.md) | the reference of the standard library `std` |
| [docs/math.md](docs/math.md) | the math library `math` |
| [docs/grammar.md](docs/grammar.md) | the exact syntax |
| [docs/packages.md](docs/packages.md) | `purr`, the tool for projects and packages |
| [docs/rfcs](docs/rfcs/index.md) | proposals for changes to the language |
| [compiler/README.md](compiler/README.md) | how the compiler works, and how to change and test it |
