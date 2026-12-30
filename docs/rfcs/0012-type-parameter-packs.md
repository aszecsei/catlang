# RFC 0012: Type Parameter Packs

**Status:** Implemented

A type parameter with `...` before its name is a pack: it stands for any number of types. A function can then take any number of arguments, keep the type of each one, and build a tuple from them:

```catlang
fn query<...Ts, ...Fs: fn(*const R) -> ?Ts>(self: *const Self, selectors: ...Fs) -> Query<R, ...Fs> { ... }

for (id, (place, speed, hp)) in world.query(position, velocity, health) { ... }
```

[#194](https://github.com/aszecsei/catlang/issues/194) asks for this. The number of arguments and their types are known during compilation, so nothing is looked up at runtime.

## Problem

An entity component system has rows, and selectors that each read one component of a row. A query visits the rows for which every selector finds something. Each selector gives a type of its own, and today a library can combine these types only one at a time:

```
import std.{print}

interface Projection<R> {
    type Value
    fn read(self: *const Self, row: *const R) -> ?Self.Value
}

struct One<F> { select: F }
implement<R, T, F: fn(*const R) -> ?T> Projection<R> for One<F> {
    type Value = T
    fn read(self: *const Self, row: *const R) -> ?T { (self.select)(row) }
}

struct Both<P, F> { first: P, select: F }
implement<R, T, P: Projection<R>, F: fn(*const R) -> ?T> Projection<R> for Both<P, F> {
    type Value = (P.Value, T)
    fn read(self: *const Self, row: *const R) -> ?(P.Value, T) { (self.first.read(row)?, (self.select)(row)?) }
}

struct Query<R, P> { rows: []const R, next_row: usize, projection: P }
implement<R, P: Projection<R>> Query<R, P> {
    fn with<T, F: fn(*const R) -> ?T>(self, select: F) -> Query<R, Both<P, F>> {
        Query { rows: self.rows, next_row: 0, projection: Both { first: self.projection, select } }
    }
}
implement<R, P: Projection<R>> Iterator for Query<R, P> {
    type Item = (usize, P.Value)
    fn next(self: *Self) -> ?(usize, P.Value) {
        while self.next_row < self.rows.len() {
            let id = self.next_row
            self.next_row += 1
            if let value = self.projection.read(&self.rows[id]) { return (id, value) }
        }
        return .None
    }
}

fn query<R, T, F: fn(*const R) -> ?T>(rows: []const R, select: F) -> Query<R, One<F>> {
    Query { rows, next_row: 0, projection: One { select } }
}

struct Row { place: ?f32, speed: ?f32, health: ?i32 }
fn position(row: *const Row) -> ?f32 { row.place }
fn velocity(row: *const Row) -> ?f32 { row.speed }
fn health(row: *const Row) -> ?i32 { row.health }

fn main() {
    let rows: []const Row = [
        Row { place: 1.5, speed: 2.0, health: 9 },
        Row { place: 4.0, speed: .None, health: 3 },
    ]
    for (id, ((place, speed), hp)) in query(rows, position).with(velocity).with(health) {
        print(f"{id}: {place} {speed} {hp}")
    }
}
```

```text
0: 1.5 2.0 9
```

This has three problems:

- **The tuple is nested.** Each `with` adds a level, so the loop needs `((place, speed), hp)`, and a fourth component changes the pattern of the first three.
- **The library needs types only for the nesting.** `One`, `Both`, and `Projection` do nothing else.
- **The alternatives do not scale.** The library can declare `query` once for each number of selectors, but then it also needs a `Query` struct and an `Iterator` implementation for each number. Or the program writes one selector that returns a flat tuple, for each combination of components.

[`params`](../spec.md#variable-numbers-of-arguments) does not help. It passes a slice, and all elements of a slice have the same type. With `dyn`, the result type of each selector would be lost.

## Proposal

With packs, the library needs one struct. This is the whole query:

```catlang
struct Query<R, ...Fs> { rows: []const R, next_row: usize, selectors: (...Fs) }

implement<R, ...Ts, ...Fs: fn(*const R) -> ?Ts> Query<R, ...Fs> {
    private fn read(self: *const Self, row: *const R) -> ?(...Ts) {
        let (...selectors) = self.selectors
        (...selectors(row)?)
    }
}

implement<R, ...Ts, ...Fs: fn(*const R) -> ?Ts> Iterator for Query<R, ...Fs> {
    type Item = (usize, (...Ts))
    fn next(self: *Self) -> ?(usize, (...Ts)) {
        while self.next_row < self.rows.len() {
            let id = self.next_row
            self.next_row += 1
            if let values = self.read(&self.rows[id]) { return (id, values) }
        }
        return .None
    }
}

fn query<R, ...Ts, ...Fs: fn(*const R) -> ?Ts>(rows: []const R, selectors: ...Fs) -> Query<R, ...Fs> {
    Query { rows, next_row: 0, selectors: (...selectors) }
}

for (id, (place, speed, hp)) in query(rows, position, velocity, health) {
    print(f"{id}: {place} {speed} {hp}")
}
```

`read` is a function of its own because `?` leaves the enclosing function. In `next`, a missing component would end the whole iteration instead of skipping one row.

### Declaring a pack

`...` before the name of a type parameter declares a pack. Its requirements apply to each of its types:

```catlang
fn print_all<...Ts: Display>(values: ...Ts) { _ = (...print(values)) }
```

| Declaration | Packs |
| --- | --- |
| function, `implement` block | any number, in any position |
| struct, enum, type alias | one, as the last type parameter |
| interface, member type | none |

A type has only one pack because its type arguments are written in a single list, as in `Query<Row, F, G>`. With two packs, nothing would show where the first one ends.

`...` before the type of a parameter declares a value pack, which takes any number of arguments. The type must contain a type pack. It can be more than its name, as in `places: ...*Ts`, which takes a pointer to each type. A value pack must be the last parameter. It cannot have a default value or `params`, and `self` cannot be one.

A pack is not a type, and a value pack is not a value. Both can be used only in an [expansion](#expansion), and a type pack also in a [requirement](#packs-that-belong-together). `let x: Ts` and `let x = selectors` are errors.

### Expansion

`...` before a type or an expression repeats it once for each element of the packs that it mentions. In each copy, the name of a pack stands for one element:

| Written | With `Ts` = `f32, string` and `xs` = `a, b` |
| --- | --- |
| `(...Ts)` | `(f32, string)` |
| `(usize, ...?Ts)` | `(usize, ?f32, ?string)` |
| `Query<R, ...*const Ts>` | `Query<R, *const f32, *const string>` |
| `(...xs)` | `(a, b)` |
| `(...f(xs)?)` | `(f(a)?, f(b)?)` |
| `show(1, ...xs)` | `show(1, a, b)` |
| `(...Ts.default())` | `(f32.default(), string.default())` |

`...` applies to everything up to the next `,` or the closing bracket. An expansion can be the last element of these lists, and is an error anywhere else:

- the elements of a tuple type or a tuple
- the type arguments of a type with a pack, in the place of the pack
- the arguments of a call, in the place of a value pack

The copies are evaluated from left to right, like the elements of any tuple. In `(...selectors(row)?)`, a missing component therefore returns from the function before the next selector is called.

An expansion has to mention at least one pack, and cannot contain another expansion. Its elements can have a type without a pack: `(...print(values))` is a tuple with one `()` for each element of `values`. Such a type cannot be written, but the compiler still knows which pack decides the number of elements. It cannot be passed to a `params` parameter, which needs elements of one type.

To call a function for its effects only, a program discards the tuple, as in `_ = (...print(values))`. A tuple of units is a value like any other, so [it has to be discarded](../spec.md#unused-values). In generic code, this applies whatever the number of elements is.

### Owned values in an expansion

The types in a pack can be copied, but an expansion can still use an owned variable from outside. It may be repeated any number of times, also zero, so it follows the [rule for loops](../spec.md#where-paths-join): each owned variable from outside must be in the same state after a copy as before it.

```catlang
fn consume<T>(sound: Sound, value: T) { sound.free() }
fn play_for<T>(sound: *Sound, value: T) { ... }

fn example<...Ts>(sound: Sound, values: ...Ts) {
    _ = (...consume(sound, values))    // error: moves `sound`, which is from outside the expansion
    _ = (...play_for(&sound, values))  // allowed: only uses it
    sound.free()
}
```

```text
error: the expansion moves `sound`, which is from outside the expansion, so the next copy would find it empty
```

With an empty pack, the first line would never free the sound. With two elements, it would free it twice. The compiler reports the error in the definition, whatever the program passes.

An owned value that is created in a copy must also end in that copy, as in `(...consume(make_sound(values), values))`. A copy cannot give an owned value. `(...Sound.load(paths)?)` is an error, because a failure would lose the sounds that are loaded already.

For the same reason as after a loop, the code after an expansion counts as reachable, even if each copy would leave the function.

### Storing a pack

A struct stores a pack in a tuple, as in `selectors: (...Fs)`. A declaration with `...` turns the tuple into a value pack again:

```catlang
let (...selectors) = self.selectors
let (id, ...values) = row             // row is a (usize, ...Ts)
```

The type of the tuple must end with an expansion, and the names before `...` must match the elements before it. A tuple with a known number of elements is an error here, because its elements already have positions. `...` is possible only in a `let` or `var` declaration, and only as the last part of its outermost tuple.

The program has to name the pack before it can expand it. `(...self.selectors)` is an error, because `self.selectors` is a tuple and not a pack:

```text
error: this expansion mentions no pack. `self.selectors` is a tuple, so write `let (...selectors) = self.selectors` first
```

### Packs that belong together

In a requirement of a pack, the name of another pack stands for the element at the same position. `...Fs: fn(*const R) -> ?Ts` therefore says that the first function returns an option of the first type in `Ts`, the second function one of the second type, and so on. All of them take the same `R`, because `R` is not a pack.

Such packs always have the same number of elements. An expansion can mention several packs only if this is known, either from a requirement or because two value packs have types that mention the same pack:

```catlang
fn assign_all<...Ts>(values: (...Ts), places: ...*Ts) {
    let (...news) = values
    _ = (...replace(places, news))  // allowed: both mention Ts
}

fn both<...As, ...Bs>(a: Group<...As>, b: Group<...Bs>) -> (...(As, Bs)) { ... }
// error: `As` and `Bs` can have different numbers of elements
```

A pack of types that implement an interface with a [member type](../spec.md#member-types) needs no second pack. The member type can be used in the expansion, because `Ps` stands for one type there:

```catlang
fn read_all<R, ...Ps: Projection<R>>(row: *const R, projections: ...Ps) -> ?(...Ps.Value) {
    (...projections.read(row)?)
}
```

A function type has no member type for its result, so selectors that are plain functions need the second pack. Both forms follow from the same rules, and a library can choose.

### Zero elements and one element

An expansion adds its elements to a list, and the list then has its ordinary meaning:

| Elements in `Ts` | `(...Ts)` | `(usize, ...Ts)` |
| --- | --- | --- |
| none | `()` | `usize` |
| `f32` | `f32` | `(usize, f32)` |
| `f32, string` | `(f32, string)` | `(usize, f32, string)` |

There is [no tuple with one element](../spec.md#tuples), and parentheses around one type only group it. A query with one selector therefore gives `(id, place)`, as a library that is written by hand does. A query without selectors visits every row, and gives `(id, ())`.

A function that needs at least one argument declares the first one separately:

```catlang
fn query<R, T, F: fn(*const R) -> ?T, ...Ts, ...Fs: fn(*const R) -> ?Ts>(
    rows: []const R, first: F, rest: ...Fs) -> Query<R, F, ...Fs> { ... }
```

#### Using a tuple that became its only element

Generic code does not have to treat one element differently. If `Ts` is empty, a `(usize, ...Ts)` is a `usize`, and its first element is the whole value. If a tuple type with an expansion becomes its only element, these operations in the generic definition therefore mean:

| In the definition, with `row: (usize, ...Ts)` | If `Ts` is empty |
| --- | --- |
| `row.0` | `row` |
| `&row.0` | `&row`, with the same type: a `*usize` if `row` can be changed, and a `*const usize` otherwise |
| `row.0 = 5` | `row = 5` |
| `p.0`, where `p` is a `*(usize, ...Ts)` | `*p`, which is a place that can be changed, and not a copy |
| `let (id, ...values) = row` | `let id = row`, and `values` is an empty pack |
| `(id, ...values)` | `id` |

`.0` is the only position that can occur here, because a tuple with two elements before the expansion never has fewer than two. The same applies to `let (...xs) = value`, if `value` is a `(...Ts)` and `Ts` has one element: `xs` then has one element, which is the whole `value`. If `Ts` is empty, `value` is a `()`, and `xs` is an empty pack.

This depends on the type in the definition, and not on the type that it becomes. In code without packs, `.0` on a `usize` stays an error. The compiler expands `(...Ts)` by the number of elements in `Ts`, and not by the shape of the finished type. If `Ts` is the single type `(i32, i32)`, `let (...xs) = value` gives one element, which is a tuple.

### Type arguments

A call with `n` arguments for a value pack is checked as if the function had `n` separate parameters, with a separate type parameter for each element. `query(rows, position, health)` is checked like a call to this function:

```catlang
fn query<R, T1, T2, F1: fn(*const R) -> ?T1, F2: fn(*const R) -> ?T2>(
    rows: []const R, a: F1, b: F2) -> Query<R, F1, F2>
```

Written by hand for two selectors in this way, the whole query compiles today. The compiler finds `T1` and `T2` from the requirements of `F1` and `F2` alone, so `Query` does not need them as type parameters.

The [order of inference](../spec.md#generics) does not change. Closures come last, so in `query(rows, position, row => row.health)`, the type of `row` is known from `rows`. A message about one argument names that argument.

These rules are specific to packs:

- **A tuple type never decides a pack.** From a value of type `(f32, string)`, `(...Ts)` could mean two types, or one type that is a tuple. The pack must follow from a value pack, from the type arguments of a type, or from the requirement of another pack. `assign_all` above works because `places` decides `Ts`. The compiler has to compare `values` with `(...Ts)` after that, although it comes first. `implement<...Ts> Show for (...Ts)` is an error, because nothing decides `Ts`.
- **A call can state a pack** by listing its types after the other type arguments, as in `defaults<i32, string>()`. This is possible only if the function has one pack, and it is the last type parameter. The type arguments of all other functions with packs have to be inferred.
- **An empty pack is written by leaving it out**, as in `Query<Row>`. If a type has no other type parameters, the list is empty: `Group<>`. `Group` alone means that the type arguments are inferred, as today.

#### Empty packs

A call without arguments for a value pack decides that the pack is empty, and so is every pack that [belongs together](#packs-that-belong-together) with it. It decides nothing else. An ordinary type parameter that occurs only in the requirements of the pack is still unknown, because no element is there to decide it:

```catlang
fn collect<R, ...Fs: fn() -> R>(makers: ...Fs) -> List<R> { ... }

let values: List<i32> = collect()  // R is i32, from the type that the context expects
let values = collect<i32>()        // R is i32, because it is stated. The pack is empty
let values = collect()             // error
```

The context decides `R` by the usual [order of inference](../spec.md#generics), which does not depend on the pack. If nothing decides it, the message says why:

```text
error: the type `R` of `collect` is not known here, because the pack `Fs` is empty, and only its elements would decide `R`.
       Write the type arguments, as in `collect<i32>`, or the type of the result
```

The message proposes only what is possible. `collect<i32>` is left out if the function has several packs, because its type arguments [cannot be stated](#type-arguments), and the type of the result is left out if it does not mention `R`. If neither is possible, the function cannot be called without arguments. Its author can then [declare the first argument separately](#zero-elements-and-one-element), or take a parameter that decides `R`, as `query` does with `rows`.

### Checking generic code

A definition with packs is [checked once](../spec.md#generics), like all generic code, and not again for each number of elements. In an expansion, the compiler treats the name of a pack as an ordinary type parameter with the requirements of the pack. If `selectors(row)?` is correct for one such type, it is correct for all of them. A mistake is therefore reported in the library, and not in the program that calls it.

- `(...Ts)` is the same type as another expansion only if both repeat the same type for the same pack. It is not known to be the same as `T` or as any tuple without an expansion.
- `(...Ts)` implements `Equal`, `Comparable`, `Hash`, `Display`, or `Default` if the requirements of `Ts` include it. It does not implement `Free` in generic code, because the [rule for tuples](../spec.md#freeing-values-with-parts) differs from the one for a single value. With `...Ts: Free`, a program writes `_ = (...values.free())`.
- `value.0` is allowed for an element before an expansion, also if the tuple [becomes that element](#using-a-tuple-that-became-its-only-element). It is an error for the elements in the expansion.

### Overloading

The [existing rule](../spec.md#function-overloading) decides. A function with a value pack accepts any number of arguments, so a function with a fixed number is more specific if the pack accepts everything that it accepts. The same applies to `params`:

```catlang
fn show(value: i32) { ... }
fn show(values: params []const i32) { ... }
fn show<...Ts: Display>(values: ...Ts) { ... }

show(1)       // the first one
show(1, 2)    // the second one, because the third one accepts everything that it accepts
show(1, "a")  // the third one
```

A function for exactly one argument of any type is also more specific than one with a pack:

```catlang
fn put<T>(self: *const Self, element: T) { ... }
fn put<...Ts>(self: *const Self, elements: ...Ts) { ... }

world.put(1)       // the first one
world.put(1, "a")  // the second one, as for a call without arguments
```

This needs a pack that accepts everything that `T` accepts. With `...Ts: Display` in the second function, neither would be more specific, and `world.put(1)` would be an error.

In generic code, a call with an expansion can select only a function with a value pack in that place, because the number of arguments is not known. This has two consequences:

- `world.put(...values)` uses the second function, even if `values` has one element. `world.put(1)` uses the first one, so two such functions should give the same result for one argument.
- A function cannot take a pack apart by calling an overload with one argument less, as in C++.

### Other features

| Feature | Rule |
| --- | --- |
| [`params`](../spec.md#variable-numbers-of-arguments) | does not change. It stays the right choice if all arguments are used in the same way, because it needs only one copy of the function |
| [Closures](../spec.md#closures) | a closure in an expansion is created once for each element, and captures that element. A closure cannot capture a whole pack. It can capture a tuple, and take it apart inside |
| [`@shared`](../spec.md#annotations) | an error for a function with a pack, because the number of parameters differs between its copies |
| [`dyn`](../spec.md#interface-values) | a function with a pack has type parameters, so it cannot be called through a `dyn` value, as today |
| [Function types](../spec.md#function-types) | an expansion cannot be a parameter list, as in `fn(...Ts) -> R` |
| [Owned types](../spec.md#owned-type-arguments) | a pack accepts only types that can be copied. [RFC 0007](0007-owned-type-arguments.md) could allow `...Ts: maybe_owned`, but the rules for moving a pack are not part of this RFC |
| [`Never`](../spec.md#never) | can be an element of a pack, as it can stand for any type parameter |
| [`extern`](../spec.md#the-c-interface) | `...` without a type stays the form for C functions, and is allowed only there |

The limit of 10000 parts for the type arguments of a copy also applies to packs.

### Syntax

These rules of the [grammar](../grammar.md) change:

```text
type-param = '...'? NAME requirements?
param = '...' / 'self' (':' type)? / NAME ':' '...' type / NAME ':' 'params'? type ('=' expr)?

type-primary = function-type
             / '(' (element-type (',' element-type)* ','?)? ')'
             / 'Self' ('.' NAME)*
             / path type-args?
element-type = '...'? type
type-args = '<' (type-arg (',' type-arg)* ','?)? '>'
type-arg = NAME '=' type / element-type

args = arg (',' arg)* ','?
arg = '...'? expr
binding = '(' '...' NAME ','? ')'
        / '(' binding (',' binding)* (',' '...' NAME)? ','? ')'
        / path '{' NL* (binding-field (comma-or-nl binding-field)* comma-or-nl?)? '}'
        / NAME
```

`args` is also used for array literals. An expansion there is an error, which the compiler reports with a message of its own.

`...` is a token already, and no program can contain it outside of an `extern` block. Existing programs therefore keep their meaning.

### In the compiler

- **Types.** `TupleOf` and the type arguments in `Typed.fs` are lists of types. They need a new form for an expansion, and everything that substitutes, compares, or prints types has to include it.
- **Substitution.** Replacing a pack changes the length of a list. A tuple type that has one element afterwards has to become that element. The expressions and declarations that use such a tuple have to [change with it](#using-a-tuple-that-became-its-only-element), in the same step and from the type in the definition. No later step can do it, because it would see only a `.0` on a `usize`.
- **Copies.** When the compiler makes a copy of a function, it replaces each value pack by separate parameters or variables, and each expansion by its elements. The generated C code then contains only ordinary parameters and tuples.
- **Documentation.** In code samples, the parser accepts `...` for omitted code. It has to try an expansion first, so that `(...Ts)` is one and `f(...)` is not.

The tests need at least these cases:

- packs with zero, one, and several elements
- a single element that is itself a tuple, and one that is an option, for which `?(...Ts)` is a `??T`
- `row.0`, `&row.0`, an assignment to `row.0`, `p.0` through a pointer, and `let (id, ...values) = row`, each with an empty pack, for a `var` and for a `let`
- an expansion that moves an owned variable from outside, one that only uses it, and one that creates and ends an owned value in each copy
- an empty pack whose requirement mentions an ordinary type parameter, [with and without](#empty-packs) something else that decides it
- a call of `assign_all`, where a later argument decides the type of an earlier one

## Costs

- **A new kind of type parameter.** Most programs only call functions with packs. Their readers still meet `...Fs: fn(*const R) -> ?Ts` in signatures, which takes more knowledge to read than an ordinary requirement.
- **`...` has three meanings.** It declares a pack, repeats a type or an expression, and ends the parameters of a C function.
- **More copies.** Each combination of selectors gets its own copy of `query`, `read`, and `next`. The chain of `with` calls has the same cost, and more functions.
- **The tuple has no names.** With many components, `(place, speed, hp, armor, team)` depends on the order. The [style guide](../spec.md#style-guide) recommends a struct for more than three values.
- **A result can lose its tuple.** `(...Ts)` is not always a tuple, so a program that changes from two selectors to one also has to change its pattern. In the compiler, `.0`, declarations, and pointers to elements need [rules of their own](#using-a-tuple-that-became-its-only-element) for this case.
- **Much of the compiler is affected.** Parsing, names, inference, overloading, and the language server all have to know packs.

## Alternatives

### No change

The program under [Problem](#problem) works, and its selectors are known during compilation too. The cost is a nested pattern in each loop and helper types in each such library.

Queries are the only use that has been asked for, and packs affect much of the compiler. This one use is still enough to accept the proposal, because every library with such queries has these costs, and so does each program that uses one.

### Flat tuples without packs

A type such as `(...P.Value, T)`, which adds an element to a known tuple, would remove the nesting from `query(position).with(velocity).with(health)`. It needs no value packs. But `Both` and `Projection` would remain, and generic code would need rules for tuples of unknown length anyway, which are the larger part of this RFC.

### Mapping a member type as the only way

If packs could not mention each other in requirements, a library would write `(...Ps.Value)` over a pack of projections. This is one rule less. But a plain function has no `Value`, so each selector would need a wrapper, as in `world.query(One { select: position }, One { select: velocity })`. An implementation of `Projection` for every function type could avoid this, but each library would have to write it.

### `params` for packs

`selectors: params Fs` would reuse a known word. But `params []const T` passes one slice, and `params Fs` would pass separate arguments, so the same word would have two meanings that depend on the declaration of `Fs`. Expansion would still need a syntax of its own.

### `...` after the name

C++ writes `Ts...` at the use. In CatLang, `f(xs)?...` would put the mark at the end of a long expression, after the reader has already taken it for a single call. With the mark in front, a declaration and a use also look the same.

### A tuple with one element

With a form such as `(T,)`, `(...Ts)` would always be a tuple, and `row.0` would need no special rule. A library would also have the same shape for every number of selectors. But a query with one selector would then give `(id, (place,))`, and the language would need a type that is useful only for packs. `(f32,)` also means `f32` today. One element is therefore the element itself, which follows from the rules for tuples.

### Checking each copy instead of the definition

C++ checks a template again for each use. Packs would then need fewer rules, and a function could call itself with the rest of a pack. But mistakes in a library would appear in the programs that use it, which CatLang avoids for all other generic code.

## Open questions

None.

## Later additions

These do not change the meaning of a program that is correct under this RFC:

- **Combining the elements of a pack** into one value, such as a sum, or `true` if all elements are equal. The rules above can only make a tuple.
- **`fn(...Ts) -> R`** as a function type, for a function that passes its arguments on.
- **Packs in interfaces and member types**, and packs with owned types.
