# Platforms

The module `std.platform` tells for which platform the program is compiled.

```
fn is_platform(name: string) -> bool

let WINDOWS = is_platform("windows")
let LINUX = is_platform("linux")
let MACOS = is_platform("macos")
```

The values are known during compilation, so they can be used in the [condition of an `@link`](../spec.md#the-c-interface). The platform is the computer that compiles the program, unless the compiler is given the name of another one.

These constants are not special. A port to another platform chooses a name, and declares a constant in the same way:

```
import std.platform.{is_platform}

let SWITCH = is_platform("switch")

@link("switch_graphics", if: SWITCH)
extern "C" { fn present_frame() }
```

The specification describes how to write [code for some platforms](../spec.md#platform-specific-code), with an `if`, with `@only`, or with separate files.
