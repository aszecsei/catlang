# RFC 0002: Platforms

**Status:** Implemented

A package can describe a platform, so that `purr` builds programs for it. This also works for small computers without an operating system, whose programs are the bytes of a cartridge:

```toml
name = "chase"
platform = "gba"
dependencies = [{ path = "../platform" }]

[run]
gba = ["mgba-qt", "{program}"]
```

`purr build` then makes `build/gba/debug/chase.gba`, and `purr run` starts it in an emulator.

## Problem

`purr` could only build programs for the computer that it runs on. For another platform, `catc emit-c` wrote the C code, and everything else was left to scripts: compiling the code that starts the program, choosing the options of the C compiler, and turning the result into a ROM.

The C code also did not work on small computers. The compiler assumed addresses with 64 bits. The runtime needed `printf` and files. Global variables that never change took space in memory that can change, of which a Game Boy Advance has 288 KB.

## Proposal

### Who describes what

A platform is described once, in the package that also contains its code and its CatLang functions. A game only names it. Nothing about a platform is built into `purr`, because a port would then need a new version of `purr`.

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

[Packages](../packages.md#platforms) lists the settings. The table is called `platforms`, because TOML does not allow `platform = "gba"` and a table `[platform.gba]` in the same file.

- `platform` counts only in the package that is built, and `--platform` replaces it. Without both, the program is for this computer.
- If two packages describe the same platform, it is an error, unless the package that is built describes it as well. C libraries follow the same rule.
- Tests run on this computer, unless `purr test` has the option `--platform`. A game can test its rules without an emulator.
- `[run]` counts only in the package that is built. A dependency cannot start programs.

### Platforms that are like another one

`base = "linux"` says that code for Linux is for this platform too:

- `is_platform("linux")` is true.
- `window.linux.cat` is used, unless there is a file for the platform itself.
- The settings in `[c.raylib.linux]` apply, and come before the ones for the platform itself.

Only the name of the base matters, and not its description. A base has no base of its own.

### Programs without an operating system

With `system = false`, the runtime uses no library of C. The platform provides four functions in C: one that writes text, one that stops, and two for memory. A program that uses files, threads, or something else that needs an operating system is an error at the call that needs it.

`output = "binary"` writes the bytes that belong in memory to a file. `purr` does this itself, so it needs no other program such as `objcopy`.

### Changes to the language

- `@section("name")` says which part of memory a function or a global variable belongs to. The script for the linker gives the name its meaning.
- `std.hardware` has `read_volatile` and `write_volatile`, for addresses that control the hardware.
- A `usize` has the size of an address on the platform that a program is compiled for.

A ROM often starts with a header that contains a checksum. It needs nothing new, because a function can compute it [during compilation](../spec.md#compile-time-evaluation):

```
@section(".header")
let HEADER = gba.header("CHASE", "CCHE")
```

## Costs

- `purr` has more settings, most of which only the author of a platform needs.
- The runtime has a second form that has to be tested.
- Clang needs its linker `lld` for other platforms. The one of Apple and some packages of Linux do not contain it.
- A platform has to bring the functions that Clang calls for what the processor cannot do, such as dividing. Clang does not always contain them for other processors.

## Alternatives

- **Options for the compiler as text.** `flags = ["-mthumb"]` could do everything. Some options of Clang load code and run it while a program is built, and a [package cannot do that](../packages.md#no-build-scripts). Each setting therefore has a meaning that `purr` knows.
- **Scripts that run after a build.** They could write headers and checksums, with the same problem. Evaluation during compilation does this without running anything outside of the compiler.
- **Several platforms in a manifest.** A list could build all of them at once. One name is enough for most games, and `--platform` builds the others one after another.
- **The programs of devkitPro.** They work well for the consoles of Nintendo, but everybody who builds a game would have to install them. Clang alone knows all these processors.
- **Changing nothing.** `emit-c` still exists for other build systems.

## Open questions

These are left for later:

- A platform cannot refer to files outside of its package, such as an SDK that everybody has to install separately. An environment variable in `sysroot` could allow this.
- `isize` is missing on every platform, which matters more when the size of an address changes.
