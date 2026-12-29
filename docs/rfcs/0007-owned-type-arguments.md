# RFC 0007: Owned Type Arguments

**Status:** Draft

Generic code can accept owned types, so that a list, a map, or a pool can hold them. A list of owned values is owned itself, and the compiler checks that it is freed:

```catlang
var sounds = List<Sound>.init()
defer sounds.free()
sounds.push(Sound.load("jump.wav")?)
sounds.push(Sound.load("land.wav")?)
for &s in sounds { s.play(1.0) }
// both sounds and the list are freed here, also if the second sound cannot be loaded
```

This RFC builds on [RFC 0006](0006-free.md), which describes `Free`. An owned value has the same meaning as in the [specification](../spec.md#owned-structs), and a type that is not owned is called copyable.

## Problem

`List<Sound>` is an error today, because `List` needs a type that can be copied. A program with several sounds has to use a list of pointers:

```
var sounds = List<*Sound>.init()
sounds.push(a.create(Sound.load("jump.wav")?))

for sound in sounds { a.take(sound).free() }
sounds.free()
```

Nothing checks the loop at the end. If it is missing, the sounds are never given back, and a debug build reports only the memory of the pointers. Each sound also needs an allocation of its own. A struct therefore loses the checks of its owned type as soon as a program needs more than a fixed number of them.

The specification [names what is missing](../spec.md#owned-type-arguments): `maybe_owned` for programs, and two operations that move values into and out of memory without checks. This is not enough. Three more questions need an answer:

- **When is a generic struct owned?** A copy of a `List<Sound>` would have the same sounds, so the list must not be copied. A `Handle<Sound>` contains no sound, and must stay copyable.
- **When does `free` free the elements?** `List<List<i32>>.free()` must keep freeing only the outer list, because programs free the inner ones themselves.
- **Which functions remain?** `iter`, `keep_if`, and `sort_by` copy elements.

## Proposal

### Requirements

A type parameter can have one of two new requirements:

| Requirement | Accepted types |
| --- | --- |
| none | copyable types, as today |
| `maybe_owned` | all types |
| `owned` | only owned types |

Both can be combined with interfaces, as in `T: maybe_owned + Display`, but not with each other. They are possible for the type parameters of functions, structs, enums, interfaces, and `implement` blocks. A [member type](#member-types) can have only `maybe_owned`. Neither is an interface, so `dyn maybe_owned` and `interface Release: owned` are errors.

`Never` counts as copyable. It [can stand for every type parameter](../spec.md#never), except for one with `owned`. Otherwise, two implementations for different cases would both apply to it.

A [type alias](../spec.md#type-aliases) accepts what its meaning accepts, as today. `type Bag<T> = List<T>` therefore accepts `Bag<Sound>`, and `type OwnedBag<T: owned> = List<T>` accepts fewer types.

In the body, a value of a type `T` with one of these requirements follows the [rules for owned values](../spec.md#owned-structs). It is moved and never copied, and it has to end exactly once. The body is checked once, and not again for each type argument:

```catlang
fn choose<T: maybe_owned>(is_first: bool, a: T, b: T) -> T {
    if is_first { a } else { b }  // error: the value that is not chosen would be lost
}

fn show_and_free<T: maybe_owned + Display + Free>(value: T) {
    print(f"{&value}")
    value.free()
}
```

These rules are also correct for a copyable type, so `show_and_free` accepts a `StringBuilder` too.

### Structs that can be owned

`maybe_owned` before `struct` declares a struct that is owned if the argument of one of its `maybe_owned` type parameters is owned:

```catlang
maybe_owned struct List<T: maybe_owned> {
    private storage: []T
    private count: usize
    private allocator: dyn Allocator
}

struct Handle<T: maybe_owned> { private index: u32, private uses: u32 }
```

| Declaration | With `i32` | With `Sound` |
| --- | --- | --- |
| `maybe_owned struct List<T: maybe_owned>` | copyable | owned |
| `struct Handle<T: maybe_owned>` | copyable | copyable |
| `owned struct Box<T: maybe_owned>` | owned | owned |

`Option`, `Result`, and tuples already behave like the first row. The declaration has to say it, because the fields cannot: a `[]T` is copyable, and only the author of `List` knows that the list owns what the slice refers to.

A `maybe_owned struct` is owned in two cases: if the argument of a `maybe_owned` type parameter is owned, or if one of its fields is. The second case matters only for [member types](#member-types), because every other field that can be owned depends on a type parameter.

A `maybe_owned struct` therefore needs at least one type parameter with `maybe_owned`, or a field whose type can be owned because of a member type. A type parameter with `owned` is an error, because the struct would always be owned and needs `owned struct`.

The compiler also checks that no field is owned while the struct is copyable:

| Type of a field | Declaration that it needs |
| --- | --- |
| always copyable, such as `u32`, `[]T`, or `Handle<T>` | any |
| owned only if a `maybe_owned` type parameter of the struct or a member type with `maybe_owned` is, such as `T`, `?T`, `List<T>`, or `C.Element` | `maybe_owned struct` or `owned struct` |
| always owned, such as `Sound` | `owned struct` |

The type arguments alone do not decide this for a member type, because a copyable type can have an owned one. The compiler looks at the field then:

```catlang
struct SoundView { items: []Sound }  // copyable
implement IndexConst<usize> for SoundView { type Element = Sound ... }

struct Holder<C: IndexConst<usize>> { item: C.Element }              // error: `item` can be owned
maybe_owned struct Holder<C: IndexConst<usize>> { item: C.Element }  // allowed
```

`Holder<SoundView>` is owned, although `SoundView` is copyable. `Holder<List<i32>>` is copyable.

Inside generic code, a `List<T>` with `T: maybe_owned` follows the rules for owned values, like `T` itself. So does a `Holder<C>`, for every `C` that is a type parameter, unless a requirement states a copyable type for `C.Element`. A function such as `free(self)` therefore has to take the list apart, or pass it on.

An enum cannot be declared with `maybe_owned` or `owned`. A type parameter of an enum can have the requirement, but a variant cannot hold a value that can be owned. `Option` and `Result` stay the only exceptions.

### Different code for owned types

Without a requirement, a type parameter does not accept owned types. An implementation for `T` and one for `T: owned` therefore never apply to the same type, and can exist next to each other:

```catlang
implement<T> Free for List<T> {
    fn free(self) { self.allocator.free_slice(self.storage) }
}

implement<T: owned + Free> Free for List<T> {
    fn free(self) { self.free_with(e => e.free()) }
}
```

[`free_with`](#freeing-with-a-closure) passes each element to a closure and then frees the memory of the list.

This answers when `free` frees the elements:

| Type | `free` frees |
| --- | --- |
| `List<i32>` | the memory of the list |
| `List<List<i32>>` | the memory of the outer list, as today |
| `List<Sound>` | the sounds, the last one first, and the memory of the list |
| `List<List<Sound>>` | the sounds, the inner lists, and the memory of the outer list |

If `Texture` is owned but does not implement `Free`, neither does `List<Texture>`. The program uses `free_with` itself then.

#### Generic code that uses both

Code with `T: maybe_owned` can use an implementation of an interface if there is one for either case: one that applies if `T` is copyable, and one that applies if `T` is owned. Which one is used depends on the actual type, as for any [specialization](../spec.md#specialization):

```catlang
maybe_owned struct Cache<T: maybe_owned> { items: List<T>, hits: u32 }

implement<T: maybe_owned + Free> Free for Cache<T>  // allowed: `List<T>` implements `Free` in both cases
```

These rules make it precise:

- The compiler tries both cases for each type parameter and each member type with `maybe_owned` that the type contains, such as `C.Element` in `List<C.Element>`. A `maybe_owned struct` also contains the member types that can make one of its fields owned, such as `C.Element` in `Holder<C>`.
- In each case, exactly one implementation must be the most specific one. A tie in one case is an error, as anywhere else.
- If the interface has member types, all of the implementations must give them the same meaning.
- This applies only to interfaces with a name. Two anonymous blocks declare two different interfaces, so generic code with `T: maybe_owned` cannot call a method that is declared separately for each case.

`Cache<i32>` does not implement `Free` here, because `i32` does not. To behave like a `List`, `Cache` needs two implementations as well.

### Moving values in memory

Two new functions move values where the compiler does not follow them. They are part of the language and need no import, like [`replace` and `forget`](../spec.md#replacing-a-value):

| Function | Effect |
| --- | --- |
| `fn move_in<T: maybe_owned>(place: *T, value: T)` | stores a value in memory that is `uninit`. If there is a value already, it is lost |
| `fn move_out<T: maybe_owned>(place: *T) -> T` | gives the value, and leaves the memory `uninit` |

```catlang
fn swap<T: maybe_owned>(items: []T, i: usize, j: usize) {
    if i == j { return }
    let old = move_out(&items[i])
    move_in(&items[i], move_out(&items[j]))
    move_in(&items[j], old)
}
```

The caller is responsible for knowing which memory holds a value. Reading memory after `move_out` is undefined, as for any memory that is `uninit`. A debug build fills this memory with the pattern for `uninit`, so that using a value twice is easier to find. It does this for every type, because the memory of a copyable value is `uninit` too, and because a function with `@shared` does not know whether `T` is owned.

Most programs do not need these functions. Assigning to `items[0]` and moving out of it stay errors for owned elements, and `replace` stays the safe way to exchange one.

### Allocators and slices

These functions accept owned types too:

- `create_uninit`, `create_slice_uninit`, their `try_` versions, and `free_slice` of `Allocator`
- `iter_ref` and `iter_const_ref` of slices, whose iterators give pointers
- `Equal`, `Hash`, and `Display` of slices, which only look at the elements
- `sort` of slices, which can compare pointers and swap the elements. `sort_by` passes copies to its closure, so it does not change
- `Atomic` for a pointer to an owned value, as in `Atomic<*Sound>`

`size_of`, `align_of`, and `slice_from` accept them already.

`free_slice` does not know whether the slice still holds values, so it can lose them. `free` of a pointer to an owned value stays an error, because `take` is always the better choice there. `create_slice` stays limited to copyable types, because it copies its value. `try_create(value)` does too, because the value would be lost if there is no memory. `create<T>()` and `try_create<T>()`, which use the `Default` of the type, accept owned types. `try_create` must then allocate the memory before it makes the value.

An array still cannot hold owned values. The compiler could not follow which elements were moved if the index is known only at runtime.

### Member types

A member type can have the requirement `maybe_owned`, and then accepts owned types. `Index` and `IndexConst` get it, so that `sounds[0].play(1.0)` works:

```catlang
interface Index<Key> {
    type Element: maybe_owned
    fn index(self: *Self, key: Key) -> *Self.Element
}
```

Generic code must follow the rules for owned values for `C.Element` then. Code that copies the elements says so with a type parameter of its own, which accepts only copyable types:

```catlang
fn first<C: Index<usize>>(items: *C) -> C.Element { (*items)[0] }                 // error: `C.Element` can be owned
fn first<T, C: Index<usize, Element = T>>(items: *C) -> T { (*items)[0] }  // allowed
```

`Lookup`, `Store`, and `Iterator` do not change. `Lookup` copies the element, and `Store` loses the old one. An `Iterator` with owned items is a [possible later addition](#alternatives).

[RFC 0001](0001-member-type-parameters.md) proposes type parameters for member types. They can have the same requirements as other type parameters, so one family of containers can hold both kinds of elements:

```catlang
interface Storage { type Of<T: maybe_owned>: maybe_owned + Bag<T> }
implement Storage for Lists { type Of<T: maybe_owned> = List<T> }

maybe_owned struct World<S: Storage> { names: S.Of<string>, health: S.Of<i32> }
maybe_owned struct Jukebox<S: Storage> { sounds: S.Of<Sound> }
```

`Bag` needs `T: maybe_owned` here too. `World<Lists>` is copyable, because `List<string>` and `List<i32>` are. `Jukebox<Lists>` is owned. This part applies only if both RFCs are implemented.

### Options and results

`map`, `then`, and `map_error` accept owned types. They move the value into the closure, so nothing is copied:

```catlang
let level = Sound.load("menu.wav").map(music => Level { music })?
```

Today, these methods are not available if the value is owned. `Default` for `?T`, which is `.None`, accepts owned types too.

### The standard library

`List`, `Pool`, and the values of `HashMap` accept owned types. The functions that move elements use `move_in` and `move_out`, and are written once for all types. The ones that copy elements stay in an `implement<T>` block, so they exist only for copyable types.

#### List

```catlang
implement<T: maybe_owned> List<T> {
    fn push(self: *Self, value: T) {
        if self.count == self.storage.len() { self.grow(self.count + 1) }
        move_in(&self.storage[self.count], value)
        self.count += 1
    }
    fn pop(self: *Self) -> ?T {
        if self.count == 0 { return .None }
        self.count -= 1
        move_out(&self.storage[self.count])
    }
    fn clear_with<F: fn(T)>(self: *Self, end: F) {
        while let item = self.pop() { end(item) }
    }
    fn free_with<F: fn(T)>(self, end: F) {
        var list = self
        list.clear_with(end)
        let List { storage, count: _, allocator } = list
        allocator.free_slice(storage)
    }
    // ...
}
```

| Functions | For owned elements |
| --- | --- |
| `init`, `len`, `items`, `push`, `pop`, `insert`, `remove`, `swap_remove`, `list[i]`, `for &e in list` | available |
| `free_with`, `clear_with` | available, and [new](#freeing-with-a-closure) |
| `free`, `clear` | available if the elements implement `Free`, which they call for each element |
| `iter`, `for e in list`, `keep_if`, `collect` | not available, because they copy elements or need an iterator that gives owned items |

`clear` follows the same rule as `free`. It cannot leave owned elements where they are, because the next `push` would overwrite them. For a copyable `T`, both do the same as today.

#### Pool

A `Pool<Sound>` has the same functions as today, except `pool[handle]` and `for e in pool`, which copy. `get_ref` and `for &e in pool` take their place. `Handle<Sound>` is copyable. `free` and `clear` follow the same rule as for a list. `Equal` and `Hash` of `Handle<T>` accept owned types, so a `Handle<Sound>` can still be a key.

#### HashMap

Only the values can be owned. Keys are compared and passed by value in nearly every function, so `K` stays copyable, and `HashSet` does not change.

`map[key]`, `map[key] = value`, `get_or_add`, `for (k, v) in map`, and `collect` are not available for owned values, because they would copy or lose one. A new function stores a value without losing one. It exists for copyable values too:

```catlang
fn put(self: *Self, key: K, value: V) -> ?V  // stores the value, and gives the one that it replaces
```

`get_ref`, `remove`, and `entries` stay available, and `free` and `clear` follow the same rule as for a list.

#### Freeing with a closure

Some elements do not implement `Free`, for example because they need an argument. `List`, `Pool`, and `HashMap` therefore have two new functions, which pass each element to a closure:

| Function | Effect |
| --- | --- |
| `free_with(end)` | passes each element to `end`, and frees the memory of the container |
| `clear_with(end)` | passes each element to `end`, and leaves the container empty |

```catlang
textures.free_with([&gpu] t => t.destroy(&gpu))
```

The closure receives the value, so the compiler checks that it ends it. For a `HashMap`, the closure receives the key and the value. A `List` starts with the last element, and the others have no fixed order. Both functions exist for copyable elements too, as in `names.free_with(n => a.free_slice(n.bytes()))`.

A `HashMap` needs these functions most. A loop over `entries` that removes each key does not empty the map, because `remove` moves later entries back into places that the loop has passed already.

### Messages

The message for a type that is not accepted stays the same. If a method exists only for copyable types, the message says so, and names an alternative if there is one:

```text
error: List<Sound> has no method `keep_if`, because Sound is owned. This method needs elements that can be copied
error: `for s in sounds` would copy the elements, but Sound is owned. Write `for &s in sounds`
error: `value` still holds its value at the end of its block. T can be owned, because it is declared with `maybe_owned`
```

### Syntax

```ebnf
struct = ('owned' / 'maybe_owned')? 'struct' NAME type-params? fields
requirements = ':' requirement ('+' requirement)*
requirement = 'owned' / type-unary
```

The rule `requirements` also belongs to interfaces and member types. The compiler reports `owned` and `maybe_owned` where they are [not possible](#requirements), and if one is written twice.

`owned` is a keyword already. `maybe_owned` has a meaning only directly before `struct` and as a requirement. It can still be the name of a variable or a function, but no longer of a type or an interface, because `T: maybe_owned` could then mean either one.

### Existing programs

A type parameter without a requirement means the same as today, and so does a `List` of a copyable type. Three changes can still cause errors in a program:

- `move_in` and `move_out` are part of the language, so a program cannot declare functions with these names. Methods can still have them.
- Generic code that requires `Index` and copies a `C.Element` has to add [a type parameter](#member-types) or use the pointer. Nothing in `std` or in the examples requires `Index`.
- A type or an interface cannot have the name `maybe_owned`.

### Order of the work

RFC 0006 has to be implemented first. This RFC can then be built in three steps, each of which is useful alone:

1. the requirements, `maybe_owned struct`, and the methods of `Option` and `Result`
2. `move_in`, `move_out`, and the functions of `Allocator`, with which programs can write their own containers
3. the member types and the containers of `std`

## Costs

- **The type arguments do not always show whether a struct is owned.** `Holder<SoundView>` is owned because of a member type of `SoundView`. The message for a copy has to name the field.
- **There are more kinds of type parameters.** The author of a generic function has to decide whether it accepts owned types. A program that uses no owned types never sees the difference.
- **`maybe_owned` spreads.** A function that calls another one with its `T` can accept owned types only if the other one does. A library without `maybe_owned` cannot be used with owned types until its author adds it.
- **Containers are harder to write.** `self.storage[i] = value` becomes `move_in(&self.storage[i], value)`, and a mistake with these functions loses a value or ends it twice. The compiler checks the code around a container, but not the container.
- **`free` has two meanings for a list.** Whether it frees the elements depends on whether they are owned, and not on whether they implement `Free`. If a struct becomes `owned`, the lists of it start to free their elements. Code that copied or forgot such a list is then an error, but a loop that frees each element through `items()` before is an error too, so no element is freed twice without a message.
- **The API of a container depends on its elements.** `keep_if` exists for `List<i32>`, but not for `List<Sound>`.
- **`clear` can call `free`.** The name does not say so. But a list that kept its owned elements would lose them.
- **Pointers into a container are still not checked.** A `&sounds[0]` dangles after `push`, `pop`, or `free`, as today.
- **The compiler has to try two cases** when generic code uses an interface of a type with `maybe_owned`, and more if there are several such parameters.

## Alternatives

- **Changing nothing.** Lists of pointers and pools of handles work, but owned structs then help only with values that have a variable or a field of their own.
- **Accepting owned types everywhere, and marking code that copies, as in Rust.** New generic code would work with owned types by default. But almost all generic code today copies its values, so it would need a new requirement, and every author would have to learn the rules for owned values first.
- **A struct is owned whenever a type argument is.** `maybe_owned struct` would not be necessary. But `Handle<Sound>` could then not be copied, and neither could an iterator over pointers, which a `for` loop copies.
- **A struct is owned if a field could be.** This is right for a pair, but wrong for `List`, whose `[]T` is copyable. `List<Sound>` could be copied without a message. This RFC uses the fields only in addition to the type parameters.
- **Requiring `owned struct` for a field with a `maybe_owned` member type.** The type arguments alone would then decide whether a `maybe_owned struct` is owned. But a `World<Lists>` that holds only strings and numbers would always be owned.
- **Declaring `List` as an `owned struct`.** Every list would be checked, also a `List<i32>`. But every program with a list would have to change, and lists in an arena would need `forget`.
- **A separate type `OwnedList<T>`.** `List` would stay simple, but maps and pools would need a second version too, and all of them would still need most of this RFC.
- **A function `is_owned<T>()` instead of the requirement `owned`.** `free` could be written once, with a condition. But inside the condition, the compiler would have to know that `T` implements `Free`, and `List<Texture>` would implement `Free` although its elements cannot be freed.
- **Only `replace` and `forget`, without `move_in`.** `forget(replace(place, value))` stores a value, but it reads memory that is `uninit`. Nothing similar exists for `move_out`, because `replace` needs another value.
- **`free_empty`, which stops the program if elements remain.** A program would empty the container first, with a loop over `pop`. But a forgotten element would be found only while the program runs, and a `HashMap` has no `pop`. `free_with` cannot forget one.
- **Trying both cases for anonymous blocks too.** Generic code could then call `clear`. But the compiler would have to treat two unrelated interfaces as one because their functions look the same. `clear_with` works in such code.
- **`move_in` and `move_out` only inside `unchecked`.** The word would mark dangerous code. But `unchecked` leaves out runtime checks, and there is none here. `slice_from` and casts of pointers are as dangerous, and need no mark either.
- **Iterators with owned items.** `for sound in sounds.drain() { ... }` would be possible, and `collect` could build a `List<Sound>`. But if the loop ends early, the iterator still holds sounds, so it would have to be owned too, and `for` would have to end it. `while let sound = sounds.pop()` does the same today. This can be added later.

## Open questions

None.
