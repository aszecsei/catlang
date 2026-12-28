# Builds

The module `std.build` tells for which platform the program is compiled, and whether it is a debug build.

```
fn is_platform(name: string) -> bool

let WINDOWS = is_platform("windows")
let LINUX = is_platform("linux")
let MACOS = is_platform("macos")

let DEBUG = true  // false with --release
```

The values are known during compilation, so they can be used in the [condition of an `@link`](../spec.md#the-c-interface). The platform is the computer that compiles the program, unless the compiler is given the name of another one.

## Platforms

The constants for platforms are not special. A port to another platform chooses a name, and declares a constant in the same way:

```
import std.build.{is_platform}

let SWITCH = is_platform("switch")

@link("switch_graphics", if: SWITCH)
extern "C" { fn present_frame() }
```

A platform can be [based on another one](../packages.md#platforms). For a platform `steam_deck` with the base `linux`, both `is_platform("steam_deck")` and `LINUX` are true.

For a single condition, `const` is shorter than a constant. The program then does not contain the call on other platforms:

```
if const is_platform("switch") { present_frame() }
```

It is a [`const` expression](../spec.md#const-expressions). Without the `const`, the condition is an ordinary call, and the program contains both branches.

## Debug Builds

`DEBUG` is true in a debug build, and false with `--release`. Like the other constants, it is known during compilation, so a release build does not contain the code that only debug builds use:

```
import std.{print}
import std.build.{DEBUG}

fn spawn(count: i32) {
    if DEBUG { print(f"spawned {count} enemies") }
}

@only(if: DEBUG)
fn draw_hitboxes() {}
```

The editor and `purr check` check the program as a debug build. They do not find mistakes in a declaration with `@only(if: !DEBUG)`, but `purr build --release` does. An `if` has no such gap, because the compiler checks both branches in every build.

For a check that only debug builds need, there is [`debug_assert`](../spec.md#stopping-the-program).

## Platform-Specific Code

The specification describes how to write [code for some platforms](../spec.md#platform-specific-code), with an `if`, with `@only`, or with separate files.
