# RFC 0001: Member Type Parameters

**Status:** Draft

A [member type](../spec.md#member-types) of an interface can have type parameters of its own. An implementation can then choose a whole family of types, such as `List<T>` for every `T`, instead of a single type:

```catlang
interface Storage {
    type Of<T>: Bag<T>
}

struct Lists {}
implement Storage for Lists { type Of<T> = List<T> }

struct World<S: Storage> { names: S.Of<string>, health: S.Of<i32> }
```

`World<Lists>` keeps everything in lists. Another implementation of `Storage` changes that for the whole struct at once.

## Problem

Generic code can take a type as a parameter, but not a generic type. `World` cannot say "some collection, once for strings and once for numbers".

The closest solution today gives the type parameter to the interface. Then each use needs a type parameter of its own, because a requirement such as `Storage<string>` covers only one element type:

```
import std.{print, List}

interface Bag<T> {
    fn add(self: *Self, value: T)
    fn size(self: *const Self) -> usize
}
implement<T> Bag<T> for List<T> {
    fn add(self: *Self, value: T) { self.push(value) }
    fn size(self: *const Self) -> usize { self.len() }
}

interface Storage<T> { type Of: Bag<T> }
struct Lists {}
implement<T> Storage<T> for Lists { type Of = List<T> }

struct World<N: Storage<string>, H: Storage<i32>> { names: N.Of, health: H.Of }

fn spawn<N: Storage<string>, H: Storage<i32>>(world: *World<N, H>, name: string, health: i32) {
    world.names.add(name)
    world.health.add(health)
}

fn main() {
    var world: World<Lists, Lists> = World { names: List.init(), health: List.init() }
    defer world.names.free()
    defer world.health.free()
    spawn(&world, "Tom", 9)
    print(world.health.size())
}
```

```text
1
```

This has three problems:

- **It grows with every use.** A field with a third element type changes `World`, `spawn`, and every other function that names `World`.
- **It says less than it should.** Nothing requires `N` and `H` to be the same storage.
- **One parameter for both does not work.** With `S: Storage<string> + Storage<i32>`, `S.Of` is a compile error, because `S` then has two member types `Of`.

A generic function also cannot use the storage for a type parameter of its own unless its signature lists that use as a requirement. What a function does inside becomes a part of its signature.

## Proposal

### Declaration

A member type can have type parameters after its name. They are written like the ones of a [type alias](../spec.md#type-aliases), and can have requirements:

```catlang
interface Storage {
    type Of<T>: Bag<T>
}

interface Lookup {
    type Table<K: Hash + Equal, V>
}
```

What the member type itself has to implement, here `Bag<T>`, can mention its parameters. The parameters are only known in this declaration.

In the grammar, `member-type` gets the `type-params` that other declarations have:

```text
member-type = 'type' NAME type-params? requirements? ('=' type)?
```

### Implementation

An implementation states the type for all arguments at once:

```catlang
implement Storage for Lists { type Of<T> = List<T> }

struct Names {}
implement Lookup for Names { type Table<K: Hash + Equal, V> = HashMap<K, V> }
```

- The number of parameters must be the same as in the interface. Their names can be different.
- A parameter cannot require more than it does in the interface, which is also the rule for the type parameters of functions.
- The type must implement what the interface requires for every possible argument, not only for the ones that the program uses. The compiler checks this once, at the implementation.
- The type does not have to mention every parameter. `type Of<T> = Empty` is allowed if `Empty` implements what is required.

The type can fix some of the arguments of a generic type, as in `type Of<T> = HashMap<string, T>`.

### Use

The type arguments follow the name: `S.Of<i32>` in generic code, and `Self.Of<i32>` in the interface. They can be any types that are allowed as type arguments, also type parameters:

```catlang
fn pair<S: Storage, T>(first: *S.Of<T>, second: *S.Of<T>) { ... }
```

- All arguments must be written. `S.Of` alone is a compile error, because it is not a type. For the same reason it cannot be a type argument.
- An argument must meet the requirements of its parameter.
- An owned type cannot be an argument, as for the type arguments of interfaces today.

### When two types are the same

While `S` is a type parameter, `S.Of<A>` and `S.Of<B>` are the same type only if `A` and `B` are the same type. The compiler does not assume anything else about them, except for what the interface requires.

If the type is known, the member type is replaced by its meaning. `Lists.Of<i32>` is `List<i32>`, in messages too.

### Inference

A member type never decides the type that it belongs to: many types can have `List<i32>` as their `Of<i32>`. If something else decides `S`, the member type is replaced first, and its arguments are then inferred as usual:

```catlang
fn total<S: Storage, T>(storage: S, items: *const S.Of<T>) -> usize { items.size() }

total(Lists {}, &scores)    // S is Lists, so `S.Of<T>` is `List<T>`, and T is i32
```

If nothing else decides `S`, the call has to state it, as in `total<Lists, i32>(...)`.

This is the rule that already applies to [interfaces with type parameters](../spec.md#generics): what a member type depends on has to be known first.

### Other features

| Feature | Rule |
| --- | --- |
| [`dyn`](../spec.md#interface-values) | an interface with such a member type cannot be used with `dyn`. A `dyn` type must state every member type, and this one stands for any number of types |
| [Specialization](../spec.md#specialization) | the specific implementation must have the same member type as the general one, for all arguments |
| [Type joins](../spec.md#type-joins) | a join implements the interface only if the member type is the same for all of its types, for all arguments |
| `via` | uses the member type of the embedded field |
| Endless types | a member type that depends on itself, or that needs ever larger arguments, is a compile error, as it is today |

Existing programs keep their meaning. Today, the declaration `type Of<T>` is a syntax error in an interface and in an implementation, and the use `S.Of<i32>` is refused as a type that the compiler does not support yet.

### In the compiler

`MemberOf` in `Typed.fs` contains a type, an interface, and a name. It gets a list of type arguments, and everything that substitutes, compares, or prints types has to include it. The meaning of a member type in an implementation then depends on two sets of parameters: the ones of the block, and the ones of the member type. Both have to be substituted in one step, because the arguments can contain the parameters of the block itself. Doing this in two steps caused [#87](https://github.com/aszecsei/catlang/issues/87) and [#89](https://github.com/aszecsei/catlang/issues/89).

The program that `catc` generates does not change. Each combination of types gets its own copy, and at that point every member type is known.

## Costs

- **One more idea to learn.** An interface with a member type that has parameters describes a family of types, which is more abstract than anything else in an interface. Most programs do not need it, but its readers have to know it.
- **Types without values.** `Lists` exists only to name a family. It is an empty struct that no program stores.
- **More type arguments to write.** Inference does not go from `List<i32>` back to `Lists`.

## Alternatives

### No change

The program under [Problem](#problem) works, and so does writing `World` once for each storage. Both are fine for one or two uses. The cost appears in libraries, where every new use changes public signatures.

### Generic types as type arguments

`World<List>` would be shorter than `World<Lists>`, and need no empty struct:

```catlang
struct World<S<_>> { names: S<string>, health: S<i32> }
```

But every type parameter would then have a kind: a type, or a generic type with a certain number of parameters. `HashMap<string, _>` would need a notation of its own, and so would the requirement that `S<T>` implements `Bag<T>` for every `T`. An interface already has a place for requirements, and `type Of<T> = HashMap<string, T>` needs nothing new.

### Naming the interface at each use

`S.(Storage<i32>).Of` would say which of several member types is meant, so that one type parameter could have several requirements. The signature would still list every use, and a function could still not use the storage for its own type parameters freely.

## Open questions

1. **Can a requirement state such a member type?** `S: Storage<Of<i32> = List<i32>>` could demand one combination, like `Item = i32` does for an iterator. This draft leaves it out, so it would be a compile error. It can be added later without changing the meaning of a program.
2. **Is one parameter list enough for the start?** The draft allows requirements on the parameters, as in `Table<K: Hash + Equal, V>`. Without them, a first version would be smaller, but a storage that is a hash map could not be written.
3. **Does `std` need such an interface?** `Storage` and `Bag` are only examples here. The draft adds nothing to `std` until a program needs it.
