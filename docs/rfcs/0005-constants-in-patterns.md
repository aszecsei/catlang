# RFC 0005: Constants in Patterns

**Status:** Implemented

A bare name in a pattern compares with a constant, if the name refers to one:

```
let WM_SIZE: u32 = 5

fn describe(message: u32) -> string {
    match message {
        case WM_SIZE => "size"
        default => "something else"
    }
}
```

Constants can also be the ends of a range, as in `case LOW..=HIGH`. In this document, a constant is a fixed global variable or a constant of a numeric type, such as `u8.MAX`.

## Problem

Today, a bare name in a pattern is always a new variable. This program prints `size`, although 16 is not 5:

```
import std.{print}

let WM_SIZE: u32 = 5

fn describe(message: u32) -> string {
    match message {
        case WM_SIZE => "size"
    }
}

fn main() { print(describe(16)) }
```

Nothing tells the reader that the constant is not used. With a second arm, the message is that this arm "can never be used", which does not name the cause. A constant that is imported by its name, as in `import user32.{WM_SIZE}`, has the same problem.

`case user32.WM_SIZE` does compare with the constant. This form is not always possible for a constant of the same module. A module can import itself, but not if it also declares something with its own name. The file `main.cat` with a function `main` is such a module.

A range accepts only literals, so `case user32.LOW..=9` is a syntax error. A [constant of a numeric type](../spec.md#numeric-types) is not possible in a pattern at all: `case u8.MAX` is an error.

## Proposal

### Bare names

A bare name in a pattern is looked up like a name in an expression:

- If it refers to a constant, the pattern matches the values that are equal to the constant. It means the same as the form with the module, and declares nothing.
- If it refers to a `global var`, it is an error, because the value can change. The form with the module already has this rule.
- Otherwise, it is a new variable, as today. This includes a name that a local variable already has, even if there is also a constant with this name, because the local variable shadows the constant.

```
let LIMIT = 8
global var score = 0

fn check(n: i32) {
    match n {
        case LIMIT => {}  // compares with 8
        case score => {}  // error: `score` can change
        case other => {}  // a new variable
    }
}
```

This applies at every depth, as in `case .Some(LIMIT)`, and to each alternative, as in `case LOW | HIGH`.

The names of functions, types, and modules do not count. `case length` still declares a variable if there is a function `length`. The compiler also does not suggest an import for a name such as `min`, as it does in an expression.

#### Names in the same pattern

The names that a pattern declares are visible in the guard and in the body of its arm, but not in the pattern itself. Every name is looked up in the scope around the pattern:

```
let health = 100

match (enemy, limit) {
    // The first `health` is a new variable, and the second one is the constant.
    case (Enemy { health }, health) => print(health)  // prints the health of the enemy
    default => {}
}
```

`case Enemy { health } | Enemy { health: health }` is therefore an error here. Only the first alternative declares `health`, and all alternatives must declare the same names.

#### Names that `@only` leaves out

If [`@only`](../spec.md#declarations-for-some-platforms) leaves out a global variable, a bare name in a pattern that would refer to it is an error, as in an expression:

```
@only(if: build.WINDOWS)
let WM_SIZE: u32 = 5

fn is_size(message: u32) -> bool {
    match message {
        case WM_SIZE => true  // error on other platforms: `@only` leaves out `WM_SIZE`
        default => false
    }
}
```

Otherwise, the arm would compare on Windows, and match every value elsewhere. The same applies to a name from an import that is left out, such as `import user32.{WM_SIZE}`. The compiler does not know what such a name refers to, because the module can be missing too, so it is an error even if it is the name of a function.

### Names that always declare a variable

Some places cannot be mistaken for a comparison. A name there is a new variable, even if a constant or a `global var` has the same name:

| Place | Example |
| --- | --- |
| `let`, `var`, `for`, and the parameters of a closure | `let (WIDTH, y) = size` |
| the short form of a field | `case Enemy { health }` |
| a name with `&` | `case .Some(&value)` |
| a name with a type | `case value: Sword` |
| the whole pattern of `if let` or `while let` | `if let config = config` |

`case Enemy { health: MAX_HEALTH }` compares, because the pattern after the `:` is a bare name.

The last row keeps the usual way to unwrap an option. A `global var` that gets its value while the program runs [often has an option type](../spec.md#global-variables), and this code would otherwise be an error, because `target` can change:

```
global var target: ?*Enemy = .None

fn tick() {
    if let target = target { attack(target) }
}
```

Only the whole pattern has this exception. `if let .Some(LIMIT) = n` and `if let (x, LIMIT) = pair` compare. Parentheses around a single pattern change nothing, so `if let (target) = target` declares a variable too.

If `n` is not an option or a result, `if let LIMIT = n` stays an error, because the pattern always matches.

### Ranges

Each end of a range is a literal or a constant, with or without its module:

```
match message {
    case WM_MOUSEFIRST..=WM_MOUSELAST => handle_mouse()
    case user32.WM_KEYFIRST..=0x0109 => handle_key()
    default => {}
}
```

A bare name at an end never declares a variable. If it does not refer to a constant, it is an error. The other rules for ranges stay the same: the ends are integers or characters, and an empty range is an error.

A `-` is possible only before a literal, as today. `case -LIMIT..=LIMIT` is a syntax error, and needs a second constant with the value `-LIMIT`.

### Syntax

Only ranges change the [grammar](../grammar.md#patterns). They come first, because `LOW` in `LOW..=HIGH` would otherwise be read as a whole pattern:

```ebnf
single-pattern = range-pattern
               / literal
               / '(' pattern (',' pattern)* ','? ')'
               / '.' NAME payload?
               / path payload
               / '&'? NAME !'.' (':' type-unary)?
               / path
range-pattern = range-end ('..=' / '..') range-end
range-end = literal / path
```

### Types

A constant in a pattern can be a number or a string today. This proposal adds `char` and `bool`, whose literals can already be patterns. It also adds the constants of the numeric types, as in `case u8.MAX` and `case i32.MIN..0`. A constant of another type, such as a struct, is still an error in a pattern. This now applies to a bare name too.

A constant has a type of its own, and [converts](../spec.md#conversions) to the type of the matched value as in any other place. In this way it differs from a literal, which takes the type that it needs:

```
let LIMIT = 5        // an i32
let SMALL: u8 = 5

match count {        // count is a u32
    case 5 => {}
    case SMALL => {} // allowed: every u8 fits in a u32
    case LIMIT => {} // error: an i32 does not convert to a u32 automatically
    default => {}
}
```

Neither a constant nor a literal can be compared directly with a value whose type is a join, such as `i32 | string`. This is an error today, and stays one.

Constants of an `enum` or a `bits` type could be allowed later. They are an error until then, so this would not change any program.

### Complete matches

A constant counts like a literal with the same value when the compiler checks that a `match` is [exhaustive](../spec.md#match), and that every arm can be used. This includes strings and floating-point numbers, for which the compiler compares only the names of constants today:

```
let NAME = "cat"

match text {
    case NAME => {}
    case "cat" => {}  // error: this arm can never be used
    default => {}
}
```

Two floating-point values count as the same if they are equal, so `0.0` and `-0.0` do. A constant that is not a number (NaN) is an error in a pattern, because it is not equal to any value and would never match.

### Messages

A programmer who wanted a variable has to learn from the message that the name is a constant. This matters most for names in lower case. There are two cases:

- **The `match` is not exhaustive.** The message names a constant if a variable in its place would match the missing example. The constant can be at any depth:

  ```text
  error: this `match` does not handle every value, for example `.Bow(0)`. `power` is a constant, so `.Bow(power)` matches only one value
  ```

  If no single constant explains the example, the message names the constants of one pattern that do so together:

  ```text
  error: this `match` does not handle every value, for example `(-2147483648..=639, _)`. `width` and `height` are constants, so they match only one value each
  ```

- **The name cannot be a pattern.** The constant has a type that does not fit, or the name is a `global var`. The message says what the name refers to, and what to do if a variable was wanted:

  ```text
  error: `config` is a global variable that can change, so it cannot be a pattern. Use another name to declare a variable
  ```

## Costs

- **The meaning of existing code changes.** If a variable in a pattern has the same name as a constant or a `global var`, the program can now fail to compile, or do something else.
- **A new constant can change a pattern in the same module.** Often, the `match` is then not exhaustive, which is an error. The change is silent if another arm handles the remaining values, if the arm has a guard, or in `if let` and `while let`:

  ```
  let power = 10  // new

  fn damage(weapon: Weapon) -> i32 {
      match weapon {
          case .Bow(power) => power + 1  // now only for a bow with the power 10
          default => 1
      }
  }
  ```

- **`if let` and `case` differ.** `if let LIMIT = n` unwraps `n`, while `case LIMIT` compares. `if let .Some(LIMIT) = n` compares.
- **A misspelled constant is still a new variable.** `case .Key(KEY_PU)` matches every key.
- **A pattern can no longer be read alone.** The reader has to know the constants of the module. Names in upper case help, as does an editor that shows what a name refers to. The compiler does not require upper case, but a linter could later warn about a constant without it.

## Alternatives

- **An error for the bare name of a constant.** No pattern would change its meaning silently. But the code that people write first would be an error, and a constant of the same module would still need another form.
- **`case const WM_SIZE`.** The pattern would show that it compares, and a misspelled name would be an error. But `const` already has two meanings, in types and [before expressions](0003-const-expressions.md), and a third would be too many.
- **A guard, as in `case m if m == WM_SIZE`.** It works today, but it is longer, and an arm with a guard does not count when the compiler checks that a `match` is exhaustive.
- **Only names in upper case are constants.** A pattern could be read alone, and a misspelled constant could be an error. But the case of a name has no meaning anywhere else in the language.
- **No exception for `if let` and `while let`.** A bare name would mean the same in every pattern that can fail. But `if let target = target` would be an error for every `global var`, although it is the usual way to unwrap one.
- **Changing nothing, and describing the form with the module better.** The mistake would stay easy to make and hard to see.

## Open questions

None.
