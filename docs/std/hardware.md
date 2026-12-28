# Hardware

The module `std.hardware` is for memory that is not only memory. On many small computers, reading or writing certain addresses controls the screen, the buttons, or the sound.

```
fn read_volatile<T>(place: *const T) -> T
fn write_volatile<T>(place: *T, value: T)
```

`T` is a number, a `bool`, a [`bits` type](../spec.md#bits), or a pointer. The compiler never leaves out one of these reads and writes, and keeps their order. An ordinary read could be left out, because the compiler assumes that only the program changes its memory.

This waits until the screen of a Game Boy Advance has shown a picture:

```
import std.hardware.{read_volatile}

fn wait_for_frame() {
    let line = (0x04000006 as! usize as *u16)!
    while read_volatile(line) >= 160 {}
    while read_volatile(line) < 160 {}
}
```

A register often holds several values. A `bits` type gives them names. This shows the second page, and keeps everything else as it is:

```
import std.hardware.{read_volatile, write_volatile}

bits DisplayControl: u16 { mode: u8 at 0..=2, second_page: bool at 4 }

fn show_second_page() {
    let register = (0x04000000 as! usize as *DisplayControl)!
    var control = read_volatile(register)
    control.second_page = true
    write_volatile(register, control)
}
```

The functions do not work [during compilation](../spec.md#compile-time-evaluation). They are not for threads, which use [`Atomic`](../spec.md#atomic-operations) instead.

[`@section`](../spec.md#annotations) places a function or a global variable in a certain part of memory, and [packages](../packages.md#platforms) describe the platforms that need this.
