# Getting Started

This page installs CatLang, and builds a small game: first in one file, and then as a project with a test.

## Install

You need [Clang](https://llvm.org), which `catc` uses to build your programs. On Windows, Clang needs the C++ build tools of Visual Studio.

Download the archive for your computer from the [releases](https://github.com/aszecsei/catlang/releases):

| Archive | Computer |
| --- | --- |
| `catlang-windows-x64.zip` | Windows |
| `catlang-linux-x64.tar.gz` | Linux |
| `catlang-macos-arm64.tar.gz` | macOS with an Apple processor |

The release `nightly` is the newest state of the language, and changes almost every day.

Unpack the archive, and add its folder `catlang` to your PATH. It contains the compiler `catc`, the package tool `purr`, and the libraries `std` and `math`, which have to stay together. To remove CatLang, delete the folder.

The programs are not signed, so the system can refuse to start them. On macOS, this command allows it:

```text
xattr -dr com.apple.quarantine catlang
```

On Windows, open the properties of the archive before you unpack it, and choose "Unblock".

For VS Code, download `catlang.vsix` too, and install it:

```text
code --install-extension catlang.vsix
```

Open a new terminal, and check the result:

```text
catc --version
```

There is no archive for other computers, such as Linux with an ARM processor. The [README](https://github.com/aszecsei/catlang#from-this-repository) describes how to install CatLang from its repository.

## The first program

Put this in a file `hello.cat`:

```
import std.{print}

fn main() {
    let name = "Tom"
    print(f"Hello, {name}!")
}
```

```text
Hello, Tom!
```

`catc run` compiles the program and runs it:

```text
catc run hello.cat
```

| Command | Effect |
| --- | --- |
| `catc run hello.cat` | compiles the program and runs it |
| `catc check hello.cat` | only reports mistakes |
| `catc build hello.cat` | makes a program with extra checks for mistakes with memory, and with its lines for a debugger |
| `catc build hello.cat --release` | makes an optimized program |

## A project

`purr` manages everything that is larger than one file:

```text
purr new guess
cd guess
purr run
```

The new folder contains the manifest `catlang.toml` and the code in `src/main.cat`. Replace `src/main.cat` with a game in which the player guesses a number:

```
import hints.{hint}
import std.{IoError, Random, StringBuilder, print, print_part, read_line}

fn main() -> Result<(), IoError> {
    var rng = Random.from_system()
    let secret = rng.range(1..=100)

    var line = StringBuilder.init()
    defer line.free()

    print("I think of a number from 1 to 100.")
    while true {
        print_part("Your guess: ")
        let text = read_line(&line)?
        if text == .None { return .Ok(()) }  // the input has ended

        if let guess = i32.parse(text!.trim()) {
            print(hint(guess, secret))
            if guess == secret { return .Ok(()) }
        } else {
            print("That is not a number.")
        }
    }
}
```

- `Random.from_system()` gives other numbers each time, and `range(1..=100)` picks one of them.
- `StringBuilder` owns the memory for the line. `defer` frees it when `main` ends, in whatever way that happens.
- `read_line` can fail, so it gives a `Result`. The `?` passes a failure on to the caller, which is why `main` returns a `Result` too.
- `i32.parse` gives an option, which is missing if the text is not a number. `if let` runs its first block only if there is a number.

Each file is a module. The function `hint` comes from the module `hints`, so put it in the file `src/hints.cat`, with a test:

```
fn hint(guess: i32, secret: i32) -> string {
    if guess < secret { "Too low." } else if guess > secret { "Too high." } else { "You got it!" }
}

module tests {
    import std.testing.{equal}

    @test
    fn compares_with_the_secret() {
        equal(hint(10, 50), "Too low.")
        equal(hint(90, 50), "Too high.")
        equal(hint(50, 50), "You got it!")
    }
}
```

Now `purr run` starts the game, and `purr test` runs the test. [Packages](packages.md) describes how to add libraries from Git and C libraries such as raylib.

## The editor

Open the folder in VS Code. The extension shows mistakes while you type, and offers completion, find references, and rename. It finds the libraries of a project on its own.

## Larger examples

The folder [`examples`](https://github.com/aszecsei/catlang/tree/main/examples) of the repository contains complete programs, each of which is a package. `snake`, `paint`, and `prompt` run in a terminal:

```text
cd examples/snake
purr run
```

`mouse_hunt` and `wave_survival` open a window, and need [raylib](https://www.raylib.com). They share the package `examples/raylib`, which declares its functions.

On Windows, `purr` compiles raylib as a part of the game. Its C code is a submodule of the repository, which this downloads:

```text
git submodule update --init
cd examples/mouse_hunt
purr run
```

On Linux and macOS, install raylib first, so that the linker finds it. Then `purr run` is enough.

The [Tour of the Language](tour.md) goes through the features that these programs use.
