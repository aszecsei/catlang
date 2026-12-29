# CatLang Packages

`purr` is the project and package tool of CatLang. It downloads the packages that a program depends on, compiles C libraries, runs tests, and calls the compiler `catc` with everything that it needs. The [specification](spec.md) defines the language itself.

This document is a draft, and every part of it can still change.

## A First Package

```text
purr new my_game
cd my_game
purr run
```

`purr new` creates a folder with these files:

```text
my_game/
  .gitignore       contains build/
  catlang.toml     the manifest
  src/
    main.cat
```

To use a library, add it to the manifest, and import it in the code:

```toml
name = "my_game"

dependencies = [
    { git = "https://example.com/ann/physics", tag = "v1.2" },
]
```

```
import physics.{Body}
```

The next `purr run` downloads `physics`, and records its exact version in the file `catlang.lock`.

## Packages

A package is a folder with a manifest, the file `catlang.toml`. A larger package can look like this:

```text
wave_survival/
  catlang.toml
  catlang.lock     the exact versions of the dependencies
  src/             the code: main.cat, waves.cat, enemies/boss.cat
  tests/           tests that use the package from outside
  vendor/raylib/   another package, with its own catlang.toml
  build/           what purr creates
```

`src` is the [root folder](spec.md#finding-modules) of the package, so `import enemies.boss` refers to `src/enemies/boss.cat`.

If a file directly in the source folder declares `main`, the package is a program. Otherwise it is only a library. The manifest does not say which.

A package contains at most one program. A demo of a library is a package of its own, which depends on the library with `{ path = ".." }`.

A program does not need a package. `catc run cats.cat` still runs a single file.

### The manifest

| Setting | Meaning | Default |
| --- | --- | --- |
| `name` | the name of the package, and of the program that it builds | required |
| `source` | the folder with the code | `"src"` |
| `tests` | the folder with the tests that use the package from outside | `"tests"` |
| `dependencies` | the packages that the code uses | none |
| `test_dependencies` | the packages that only the `tests` folder uses | none |
| `c` | the [C libraries](#c-libraries) that the package provides | none |
| `platform` | the [platform](#platforms) to build the program for | this computer |
| `platforms` | the platforms that the package describes | none |
| `run` | the commands that start a program for another platform | none |
| `console` | whether Windows opens a [console window](#programs-without-a-console) for the program | `true` |

The name must be usable in an `import`, so `wave-survival` is not possible. The name `std` cannot be used.

The folders in a manifest are relative to it, and are written with `/` on every platform. A setting that `purr` does not know is an error, so that a spelling mistake does not go unnoticed.

The source folder cannot contain the folder with the tests, or another package. A small program can still use `source = "."` and keep its code next to the manifest, as long as it has neither of them inside.

## Dependencies

```toml
dependencies = [
    { git = "https://example.com/ann/physics", tag = "v1.2" },
    { git = "https://example.com/bob/noise", as = "bob_noise" },
    { git = "https://example.com/ann/tools", folder = "packages/paths" },
    { path = "vendor/raylib" },
]
```

A dependency comes from a Git repository or from a local folder. There is no registry.

| Setting | Meaning |
| --- | --- |
| `git` | the address of a repository |
| `tag`, `branch`, `commit` | the version, with at most one of the three |
| `folder` | the folder of the package in the repository, if it is not the root |
| `path` | a local folder, relative to the manifest |
| `as` | the name to import, if it is not the name of the package |

A local folder needs a manifest too. Code that was copied from elsewhere without one gets a short `catlang.toml`.

A package in a repository can use `path` for another package in the same repository, but not for a folder outside it.

Packages cannot depend on each other in a circle.

### Names

A package is imported by its own name, or by the name after `as`. That name applies only in the package that lists the dependency. Two packages can therefore use the same name for different dependencies.

A package can import only what it lists, and the libraries `std` and `math`. If `physics` uses `noise`, a game that uses `physics` cannot import `noise` unless it lists it too. It can still use every value that `physics` returns, and `physics` can pass on declarations with [`export import`](spec.md#exported-imports).

It is an error if two dependencies of a package have the same name, or if one has the name of the package itself. `as` gives it another name. If two packages in a build have the same name, messages of the compiler add a number to one of them, as in `noise_2`. A dependency with the name `math` replaces the provided library, but only in the package that lists it.

### One version

A build contains one version of each package. Two dependencies are the same package if they have the same repository and the same `folder`. A `/` or `.git` at the end of the address makes no difference.

If packages ask for different versions, `purr` stops:

```text
physics needs noise v1.2, and terrain needs noise v1.4
add noise to the dependencies of wave_survival to choose the version for all packages
```

The manifest of the package that is built decides. If it asks for a version, that version is used everywhere. In all other packages, the version is only a request.

A dependency without a version accepts whichever version another package asks for. If none does, it keeps the commit that is already [recorded](#recorded-versions), and a new one uses the default branch of the repository. A tag, a branch, and a commit do not conflict if they lead to the same commit.

A library should give a version only if it needs that version. This avoids conflicts in the programs that use it.

### Working on a dependency

With both `git` and `path`, the local folder takes the place of the repository, for every package in the build:

```toml
{ git = "https://example.com/bob/noise", path = "../noise" }
```

This works only in the manifest of the package that is built. In other packages, `path` is ignored if `git` is there too.

## Recorded Versions

`purr` writes the exact commit of each dependency to `catlang.lock`:

```toml
# Generated from catlang.toml. Commit this file, but don't edit it.
[[package]]
name = "noise"
git = "https://example.com/bob/noise"
commit = "9d02e7c41b..."
versions = ["tag v1.4"]
used_by = ["physics", "terrain"]
```

`versions` contains what the packages asked for, so that `purr` notices when a manifest changes. It is empty if none of them asked for a version.

Later builds use these commits, even if a branch has newer ones or somebody moved a tag. Only `purr update` looks for newer commits. It moves all dependencies, or only the one that it is given, and reports each change and each tag that moved.

If a manifest changes, the next build records what is new, removes what is not needed any more, and reports it:

```text
added terrain 77c1e02 (v0.3)
changed noise 9d02e7c -> 51ab03f (v1.2, for terrain)
```

The name after `for` is the package that asks for this version, if it is not the one that is built. The second line shows that a new dependency can also change an older one. Here, `noise` had no version, and `terrain` asks for one.

With `--locked`, a command stops with an error if `catlang.lock` would have to change. This is useful for automated builds.

For a local dependency, the file records the path without a commit. The folder is used as it is.

A library can have a `catlang.lock` for its own development. Programs that use the library ignore it.

### Downloads

All packages of a user share one folder for downloads, which is sorted by repository and commit. It is `%LOCALAPPDATA%\purr` on Windows and `~/.cache/purr` elsewhere, or the folder in the environment variable `PURR_DOWNLOADS`. It can be deleted at any time. `purr` never changes a download after it is complete.

`purr` runs the installed `git`, so private repositories work with the usual login. It also downloads the submodules of a repository.

## C Libraries

[`@link`](spec.md#the-c-interface) in the code names the C library that some functions need. The table `c` in a manifest says where a library with that name comes from.

It can come from ready-made files:

```toml
name = "raylib"

[c.raylib.windows]
folder = "lib/windows"
copy = ["lib/windows/raylib.dll"]

[c.raylib.linux]
folder = "lib/linux"
```

It can also come from C source code, which `purr` compiles with Clang:

```toml
name = "noise"

[c.fastnoise]
sources = ["c/*.c"]
include = ["c/include"]
defines = { NOISE_THREADS = "1" }

[c.fastnoise.windows]
defines = { NOISE_WINDOWS = "1" }
```

| Setting | Meaning |
| --- | --- |
| `folder` | the folder that contains the ready-made library |
| `copy` | files to place next to the finished program, such as a `.dll`. The last part of a path can contain `*` |
| `sources` | the C files to compile, and assembly code in `.s` files, or in `.S` files that use the preprocessor of C. The last part of a path can contain `*` |
| `include` | folders in which the C files find their headers |
| `defines` | macros for the C files |

A library has either `folder` or `sources`. The settings below the name of a [platform](std/build.md#platforms) are added for that platform. If both places have the same setting, lists and `defines` are joined. The settings for the [base](#platforms) of a platform come before its own.

Ready-made files are for one kind of computer, so they are not joined. A `folder` replaces an earlier `folder` or earlier `sources`, and `sources` replace an earlier `folder`. The `copy` next to what is replaced is not used either.

The paths are relative to the manifest. Those of a package in a repository cannot lead outside of it.

If no package describes a library for the platform, the linker looks for it in the system. Libraries of the system, such as `user32`, therefore need only an `@link`.

A library that the program does not use is neither compiled nor linked. The result of compiling C code is kept until the code, a header that it includes, or its settings change. C code is always optimized, also in a debug build.

If two packages describe a library with the same name, it is an error, unless the package that is built describes it as well. Its description then applies everywhere.

raylib, for example, can be compiled as a part of the game. Its repository is in the folder `raylib` here, and the package also contains the `extern` declarations in `src/index.cat`:

```toml
name = "raylib"

[c.raylib]
sources = [
    "raylib/src/rcore.c", "raylib/src/rshapes.c", "raylib/src/rtextures.c", "raylib/src/rtext.c",
    "raylib/src/rmodels.c", "raylib/src/raudio.c", "raylib/src/utils.c", "raylib/src/rglfw.c",
]
include = ["raylib/src", "raylib/src/external/glfw/include"]
defines = { PLATFORM_DESKTOP = "1", GRAPHICS_API_OPENGL_33 = "1" }
```

Limits:

- C++ code cannot be compiled. A C++ library with a C interface works as a ready-made file.
- The name of a platform does not say which processor it has, so a package cannot have separate ready-made files for x64 and ARM. A [platform](#platforms) with a name of its own for each processor can.
- A library with a complicated build, such as one that uses CMake, has to be built beforehand and added as ready-made files.

## Platforms

Without other settings, `purr` builds programs for the computer that it runs on. A package can describe another platform, and a game that depends on the package can choose it:

```toml
name = "chase"
platform = "gba"
dependencies = [{ git = "https://example.com/ann/gba", tag = "v1.0" }]

[run]
gba = ["mgba-qt", "{program}"]
```

`purr build` makes `build/gba/debug/chase.gba`. The option `--platform` chooses another platform, or this computer with its own name, such as `--platform windows`.

`platform` counts only in the package that is built.

### Describing a platform

```toml
name = "gba"

[platforms.gba]
target = "thumbv4t-none-eabi"
cpu = "arm7tdmi"
system = false
sources = ["c/start.s", "c/platform.c"]
script = "c/gba.ld"
output = "binary"
extension = ".gba"
```

| Setting | Meaning | Default |
| --- | --- | --- |
| `target` | what Clang calls the processor and the system | required |
| `cpu` | what Clang calls the exact processor | any with this `target` |
| `base` | another platform whose code this one uses too | none |
| `system` | whether there is an operating system, with a C library | `true` |
| `sysroot` | the folder with the headers and libraries of the system | the one that Clang finds |
| `sources` | C files and assembly code (`.s` or `.S`) that become a part of every program | none |
| `include` | folders for headers, for these files and for all C libraries | none |
| `defines` | macros, for these files and for all C libraries | none |
| `script` | the script that tells the linker where each part of the program belongs in memory | the one of the linker |
| `output` | `"program"`, or `"binary"` for a file with only the bytes that belong in memory | `"program"` |
| `extension` | what the name of the finished file ends with | `.exe`, `.elf`, `.bin`, or nothing |

The paths are relative to the manifest. Those of a package in a repository cannot lead outside of it.

If two packages describe the same platform, it is an error, unless the package that is built describes it as well.

Clang needs its linker `lld` for these platforms. The download from <https://llvm.org> contains it, and some systems have a separate package for it.

### Platforms based on another one

This describes a small computer with Linux, whose C library is in the package:

```toml
[platforms.handheld]
base = "linux"
target = "aarch64-linux-musl"
sysroot = "sysroot"
```

`is_platform("linux")` is true there. Files such as `window.linux.cat` and the settings in `[c.raylib.linux]` are used too, but `window.handheld.cat` replaces `window.linux.cat`. Only the name of the base matters. If another package describes `linux`, its settings are not used.

### Platforms without an operating system

With `system = false`, a program has no C library, and starts with the code in `sources`. This code calls `main`, and contains [the functions that every program needs](https://github.com/aszecsei/catlang/blob/main/compiler/README.md#platforms-without-an-operating-system). Files, threads, time, the terminal, and other programs are not available, and neither are the memory checks of debug builds. `purr check` and the editor report each call that needs one of these, if the program uses the function around it. Functions such as `sqrt` and `sin` in `std.math`, and reading an `f32` or `f64` from text, call the C library. They work only if the platform provides these C functions, and the linker names the missing ones.

With `output = "binary"`, `purr` first makes a program that ends with `.elf`, for debuggers. It then writes the bytes that belong in memory to a second file.

The folder [`examples/gba`](https://github.com/aszecsei/catlang/tree/main/examples/gba) describes the Game Boy Advance, and contains a small game for it.

### Running

`purr run` cannot start a program for another platform by itself. The table `run` contains a command for it, as a list of a program and its arguments. `{program}` stands for the full path of the file that was built, and arguments after `--` are added at the end. The table counts only in the package that is built, so a dependency cannot start programs.

A program can have another name or place on each kind of computer. A table then contains the command for each one:

```toml
[run.gba]
windows = ["C:/Program Files/mGBA/mGBA.exe", "{program}"]
macos = ["/Applications/mGBA.app/Contents/MacOS/mGBA", "{program}"]
linux = ["mgba-qt", "{program}"]
```

A name such as `mgba-qt` is looked up in the folders that the system searches for programs. The installer of mGBA for Windows does not add its folder to them, so the command contains the full path. A path that is not a full one is relative to the manifest.

`purr test` runs the tests on this computer, unless it has the option `--platform`. A platform without an operating system cannot run tests.

`purr check` and the editor check the package for the chosen platform, and the `tests` folder for the platform on which `purr test` runs it. The tests import the package, so a package with a `tests` folder must also have no mistakes on this computer. Tests in the source folder are a part of the package, and are checked together with it.

## Programs without a Console

If a program is started from the Explorer, Windows opens a console window next to its own window. A game does not need it:

```toml
name = "wave_survival"
console = false
```

| Value | Console window |
| --- | --- |
| `true` | in every build |
| `"debug"` | only in debug builds, and not with `--release` |
| `false` | in no build |

Tests always have a console. On other systems, the setting changes nothing. It counts only in the package that is built.

Without a console, `purr run` in a terminal does not show what the program prints. If the output leads nowhere, it goes to the debugger instead, with the Windows function `OutputDebugString`. Visual Studio shows it in the window "Output", and the program DebugView shows it without a debugger. This applies to `print`, `print_error`, and the messages about memory that was never freed, but not to what C libraries write. If another program reads the output, or it goes to a file, nothing changes.

If a failed check or `panic` stops the program, or `main` returns a failure, the message also appears in a window, unless the error output leads somewhere. The exit code stays the same.

## Tests

A [test](spec.md#tests) is a function with the annotation `@test`. It can be in two places:

| Place | Can use | Suits |
| --- | --- | --- |
| the source folder | private declarations of its file | details of one module |
| the `tests` folder | the public declarations of the package, and its dependencies of both kinds | what users of the package rely on |

The `tests` folder is a root folder of its own. It imports the package by its name, as another package would, even if the package is a program:

```
// tests/levels.cat
import std.testing.{equal}
import wave_survival.waves.{WaveError, load_waves}

@test
fn loads_the_first_level() -> Result<(), WaveError> {
    let waves = load_waves("levels/1.txt")?
    equal(waves.len(), 3)
}
```

`purr test` runs the tests of the package, but not those of its dependencies. `purr test waves` runs only the tests that have `waves` in the name of the test or its module. The names of tests in the `tests` folder start with `tests`, as in `tests.levels.loads_the_first_level`. Those in the source folder start with the module, as in `waves.tests.later_waves_are_larger`.

All tests are compiled into one program, and each test runs in its own process. A test that fails cannot stop the others, and no test sees the global variables that another one changed. A test fails if its process does not end normally. This includes a failure that it returns, a failed check, and a memory leak that a debug build finds. Functions with [`@setup` and `@teardown`](spec.md#tests) run in the same process, before and after the test.

Tests run at the same time. If they share something, such as a file or a window, `--jobs 1` runs them one after another.

A test runs in the folder that contains the manifest, wherever `purr` was started.

A failure shows the file with its path from this folder, as in `src/waves.cat:12`. For a file of a downloaded package, the path starts with the name of the package. The same applies to the messages of a program that a check stops.

Test dependencies follow the same rules for versions as other dependencies, and are recorded in the same file. Those of a dependency are ignored.

## Commands

| Command | Effect |
| --- | --- |
| `purr new my_game` | creates a package with a program |
| `purr new --library physics` | creates a package with the file `src/index.cat` instead |
| `purr run` | builds the program and runs it. Arguments after `--` are for the program |
| `purr build` | builds the program. A library is only checked |
| `purr check` | reports mistakes in the code and in the tests |
| `purr test [name]` | runs the tests |
| `purr update [package]` | moves dependencies to newer commits |
| `purr tree` | shows all dependencies, and who needs them |
| `purr describe` | prints the folders and libraries of the package as JSON, for editors. It downloads and changes nothing |

A command works in every folder inside a package. `purr` looks for the nearest `catlang.toml`, from the current folder upward.

| Option | Commands | Effect |
| --- | --- | --- |
| `--release` | `run`, `build`, `test` | an optimized program, without the checks of debug builds |
| `--check-overflow` | `run`, `build`, `test` | [checks for integer overflow](spec.md#integer-overflow) |
| `--platform gba` | `run`, `build`, `check`, `test` | builds for another [platform](#platforms) |
| `--locked` | `run`, `build`, `check`, `test`, `tree` | an error if `catlang.lock` would change |
| `--jobs 4` | `test` | how many tests run at the same time |

Finished programs are in `build/debug` and `build/release`. For a platform that a package describes, these folders are in `build/<platform>`. The folder `build` also contains compiled C code. It can be deleted at any time.

A debugger such as LLDB shows the lines of the `.cat` files for a program in `build/debug`. The names and values in it are those of the C code: a variable `x` is called something like `v12_x`. On Windows, the lines are in the `.pdb` file next to the program.

`purr run` starts the program in the folder that contains the manifest, so a path such as `levels/1.txt` means the same file in the program and in its tests.

### The compiler and the editor

`catc` knows nothing about manifests, Git, or `catlang.lock`. It gets folders and libraries from `purr`, and can still be used alone.

The language server `catc lsp` asks `purr` which packages the open folder uses, so the editor needs no settings for libraries. It never downloads anything. If a package is missing, it suggests `purr build`. Mistakes in the manifest and missing packages are shown in `catlang.toml`.

`tools/install.py` installs `purr` together with `catc`.

## Rationale

### A separate tool

Packages change at a different pace from the language. The compiler stays usable for a single file, and in other build systems. The cost is that the compiler needs a way to receive everything that `purr` knows.

### A folder for the code

The compiler treats every file below the root folder as part of the program. If the code were next to the manifest, tests and copied libraries would become part of the program, or the compiler would need exceptions for them. The cost is one more folder in small programs, which `source` can avoid.

### One program in a package

Each program has its own dependencies, so a demo that needs raylib does not add it to every game that uses the library. The cost is one more manifest for each demo.

### A list of dependencies

In a table, each dependency would need a key, and the key would repeat the name of the package in almost every case. The cost is that the manifest does not always show the name to import, because it is in the manifest of the other package. `purr tree` and `catlang.lock` show it.

### Names belong to the package that uses them

Without a registry, nobody makes sure that names are unique. If names applied everywhere, two packages with the same name could not be used together, even if only other packages use them. A package also cannot use something by accident that only another package lists. The cost is that a package can have different names in different places, so messages use its own name.

### One version of each package

With two versions in one program, two types with the same name would be different types, global variables would exist twice, and C libraries could often not be linked. Choosing the newest version automatically needs version numbers that promise compatibility, and commits and branches do not have those. The cost is that conflicts are resolved by hand, and that some need a change to a package.

### Builds do not look for newer versions

The same files give the same program, today and in a year. A build still adds what the manifest asks for, because a separate command for it would only be an extra step. The cost is that a build can use the network and change `catlang.lock`.

### No build scripts

A package cannot run code on the computer of somebody who only builds it. Builds are also easier to repeat, and their results are easier to keep. The cost is that C libraries with complicated builds need ready-made files. Scripts can be added later without changing anything that exists.

For the same reason, the description of a platform cannot contain options for Clang as text. Some of them load code and run it.

### Packages describe platforms

A list of platforms in `purr` would be easier to use, but a port to another one would need a new version of `purr`. A package can also contain the functions for the screen and the buttons next to the settings. The cost is that nothing works for a new platform until somebody writes its description. [RFC 0002](rfcs/0002-platforms.md) explains the other decisions.

### Each test in its own process

A failed check stops the whole program, because its state can no longer be trusted. A separate process keeps this rule and still lets the other tests run. The cost is the time to start a process for each test.
