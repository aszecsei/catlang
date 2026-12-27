# Testing

The module `std.testing` compares values in [tests](../spec.md#tests), and shows both if they differ. [`purr test`](../packages.md#tests) runs the tests of a package.

```
import std.testing.{equal, shows}

fn double(x: i32) -> i32 { x * 2 }

module tests {
    @test
    fn doubles_a_number() {
        equal(double(4), 8)
        shows(double(4), "8")
    }
}
```

## Functions

```
fn equal<T: Equal + Display>(actual: T, expected: T)
```

`equal` stops the program if the values differ, and shows both. A test fails if this happens. For other conditions, `assert` is enough.

```
equal(waves.len(), 3)
```

```text
expected 3, but got 2
```

```
fn shows<T: Display>(value: T, expected: string)
```

`shows` compares the text of a value with a string, and stops the program in the same way if they differ. The value can be anything that implements `Display`, including an f-string:

```
shows(card, "Ace of Spades")
shows(f"{ratio:.2}", "0.50")
```
