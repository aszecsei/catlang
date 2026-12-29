# RFC 0009: Scoped Variables

**Status:** Draft

`scoped` before a local variable frees the variable at the end of its block:

```catlang
fn preview(path: string) -> Result<(), IoError> {
    scoped let sound = Sound.load(path)?
    sound.play(1.0)
    wait_for_key()?
}  // sound is freed here, also if wait_for_key fails
```

This RFC builds on [RFC 0006](0006-free.md), which describes the interface `Free`. An owned value has the same meaning as in the [specification](../spec.md#owned-structs).

## Problem

A value that lives as long as its block needs two statements. The second one is always the same:

```
let sound = Sound.load(path)?
defer sound.free()
```

For an owned value, the compiler reports a missing `defer`. For a `List`, only a debug build finds the leak, and only if the code runs.

## Proposal

### Meaning

`scoped` before a local `let` or `var` frees the variable when control leaves its block:

```catlang
scoped let sound = Sound.load(path)?
scoped var names = List<string>.init()

// means the same as this, if the types have no other method `free`
let sound = Sound.load(path)?
defer sound.free()
var names = List<string>.init()
defer names.free()
```

`scoped` always calls the function of the interface `Free`, even if the type has another method with the name `free`. Everything else follows from this:

- The type of the variable must implement `Free`.
- Scoped variables and [deferred statements](../spec.md#defer) share one reverse order.
- If the starting value leaves the block, for example through `?`, there is nothing to free yet.
- A scoped variable with an owned value can be used, but not [moved](../spec.md#owned-values-and-defer). It therefore cannot be returned.
- A `scoped var` frees the value that it holds at the end. [`replace`](../spec.md#replacing-a-value) can exchange it before.

A message about a scoped variable names `scoped`, and not a `defer` that the program does not contain. This applies to a move, and also to a `defer` or an `errdefer` that empties the variable first:

```text
error: `sound` cannot be moved, because it is `scoped` and will be freed when the block ends
error: `sound` is `scoped`, so it is freed when control leaves here, but a `defer` has already moved it
```

A `defer` or an `errdefer` that calls `free` on a scoped variable is an error for every type, because the value would be freed twice. For a type that is not owned, such as a `List`, nothing else would report a `defer` that was left behind:

```catlang
scoped var names = List<string>.init()
defer names.free()  // error: `names` is `scoped`, so it is freed already when the block ends
```

A direct call of `names.free()` is allowed if the type is not owned, because a program can assign a new list afterwards.

`scoped` needs a single name:

- `scoped let (a, b) = load_sounds()?` is an error, because it would not be clear whether the pair or each part has to implement `Free`.
- `scoped let _ = Sound.load(path)?` is an error, because `_` is not a variable. A name says that the value is kept until the block ends.

A global variable cannot be scoped, because it has no block that ends. `scoped` is also not possible in `if let` and `while let`. The body of the `if` can call `free`, or the whole option can be scoped, as in `scoped let boss = find_boss()`.

### Syntax

Only one rule of the [grammar](../grammar.md#statements) changes, and one is new:

```ebnf
statement = scoped / local / local-function / deferred / assignment / expr
scoped = 'scoped' local
```

The grammar accepts any `binding` after `scoped`, so that the message for a tuple or `_` can say what is wrong.

`scoped` has a meaning only directly before `let` or `var` on the same line, and is an ordinary name everywhere else, like `bits`. No statement can contain a name followed by `let` or `var` today, so every program keeps its meaning.

## Costs

- **There are two ways to write the same thing.** `defer` is still necessary for everything that is not a call of `Free.free`, such as `a.free_slice(bytes)`, so a reader has to know both.
- **`scoped` hides the call.** The [rationale](../spec.md#owned-structs-on-request) says that the compiler does not call `free` on its own, because such code would not be visible. With `scoped`, the declaration shows that something happens at the end of the block, but not what.
- **`scoped` does not make a value owned.** A scoped `List` can still be copied or returned, and the copy then refers to memory that was freed. `defer` has the same problem today. An `Owned<List<T>>` avoids it, but every use then needs `get()`.

## Alternatives

- **Changing nothing.** The language would stay smaller, and `defer` works. `scoped` saves one line, but this line appears after most owned variables, and for a `List` nothing reports that it is missing.
- **`defer let sound = ...`.** It needs no new word, but it reads as if the creation of the variable were deferred. `scoped` says that something happens when the variable goes out of scope.
- **A scoped form of `errdefer`.** It would be useful for a value that the function returns on success. But such a variable does not end with its block, so the word `scoped` would be wrong. `errdefer` stays a separate statement.

## Open questions

**Is the shorter form worth a second way to write it?** RFC 0006 does not need `scoped`, and can be implemented first. Programs that use `Free` will then show how often a `defer` only calls `Free.free`, and how often it is forgotten.
