# platforms

What `catc` and `purr` have to know about the platform of a program: its names, the sizes that depend on it, and the options of Clang. This package does not start Clang, and does not know the manifest of a package.

| Name | What it is |
| --- | --- |
| `Platform` | the names of a platform, its target for Clang, and whether it has an operating system |
| `this_computer()` | the platform that the compiler runs on |
| `platform.is(name)` | whether this is the name of the platform or of its base |
| `platform.sizes()`, `sizes_of(target)` | the bits of an address and of `long` in C, and the alignment of a number with 64 bits |
| `is_windows(target)`, `is_mingw(target)` | what kind of Windows a target is |
| `compiler_options`, `linker_options`, `line_options`, `no_console_options` | add the options of Clang for a platform to a list |

The platform is always a parameter, and nothing here remembers one. The compiler can therefore check programs for several platforms at the same time.
