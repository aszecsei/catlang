# RFC 0001: Member Type Parameters

**Status:** Implemented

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
    fn empty() -> Self
    fn add(self: *Self, value: T)
    fn size(self: *const Self) -> usize
    fn release(self: *Self)
}
implement<T> Bag<T> for List<T> {
    fn empty() -> List<T> { List.init() }
    fn add(self: *Self, value: T) { self.push(value) }
    fn size(self: *const Self) -> usize { self.len() }
    fn release(self: *Self) { self.free() }
}

interface Storage<T> {
    type Of: Bag<T>
}
struct Lists {}
implement<T> Storage<T> for Lists {
    type Of = List<T>
}

struct World<N: Storage<string>, H: Storage<i32>> { names: N.Of, health: H.Of }
implement<N: Storage<string>, H: Storage<i32>> World<N, H> {
    fn init() -> World<N, H> { World { names: N.Of.empty(), health: H.Of.empty() } }
    fn spawn(self: *Self, name: string, health: i32) {
        self.names.add(name)
        self.health.add(health)
    }
    fn free(self: *Self) {
        self.names.release()
        self.health.release()
    }
}

fn main() {
    var world = World<Lists, Lists>.init()
    defer world.free()
    world.spawn("Tom", 9)
    print(world.health.size())
}
```

```text
1
```

This has three problems:

- **It grows with every use.** A field with a third element type changes `World`, its `implement` block, and every function that names `World`.
- **It says less than it should.** Nothing requires `N` and `H` to be the same storage.
- **One parameter for both does not work.** With `S: Storage<string> + Storage<i32>`, `S.Of` is a compile error, because `S` then has two member types `Of`.

A generic function also cannot use the storage for a type parameter of its own unless its signature lists that use as a requirement. What a function does inside becomes a part of its signature.

## Proposal

With the rules below, the same program needs one type parameter, and `Storage` contains nothing but the family:

```catlang
interface Bag<T> {
    fn empty() -> Self
    fn add(self: *Self, value: T)
    fn size(self: *const Self) -> usize
    fn release(self: *Self)
}
implement<T> Bag<T> for List<T> {
    fn empty() -> List<T> { List.init() }
    ...
}

interface Storage { type Of<T>: Bag<T> }
struct Lists {}
implement Storage for Lists { type Of<T> = List<T> }

struct World<S: Storage> { names: S.Of<string>, health: S.Of<i32> }
implement<S: Storage> World<S> {
    fn init() -> World<S> {
        World { names: S.Of<string>.empty(), health: S.Of<i32>.empty() }
    }
    fn spawn(self: *Self, name: string, health: i32) {
        self.names.add(name)
        self.health.add(health)
    }
    fn free(self: *Self) {
        self.names.release()
        self.health.release()
    }
}

fn main() {
    var world = World<Lists>.init()
    defer world.free()
    world.spawn("Tom", 9)
    print(world.health.size())
}
```

### Declaration

A member type can have type parameters after its name. They are written like the ones of a [type alias](../spec.md#type-aliases), and can have requirements:

```catlang
interface Storage {
    type Of<T>: Bag<T>
}

interface Tables {
    type Table<K: Hash + Equal, V>
}
```

What the member type itself has to implement, here `Bag<T>`, can mention its parameters. The parameters are only known in this declaration, and cannot have the name of a type parameter of the interface.

The requirements of a parameter can mention `Self`, the type parameters of the interface, the other parameters, and the other member types. They cannot mention the member type that they belong to, as in `type Of<T: Bag<Self.Of<T>>>`.

One member type can mention another one. A storage whose bags work in a `for` loop needs this:

```catlang
interface Storage {
    type Iter<T>: Iterator<Item = T>
    type Of<T>: Bag<T> + Iterable<Iter = Self.Iter<T>>
}
```

Requirements on the parameters are a part of the first version. Without them, no member type could be a `HashMap`, and adding a requirement to a published interface later would break the code that uses it.

In the [grammar](../grammar.md), `member-type` gets the `type-params` that other declarations have. The [use](#use) of a member type and a [requirement](#requirements-for-one-use) that states one change too:

```text
member-type = 'type' NAME type-params? requirements? ('=' type)?
type-primary = function-type
             / '(' (type (',' type)* ','?)? ')'
             / 'Self' member-name*
             / path type-args? member-name*
member-name = '.' NAME type-args?
type-arg = NAME type-args? '=' type / type
```

### Implementation

An implementation states the type for all arguments at once:

```catlang
implement Storage for Lists { type Of<T> = List<T> }

struct Maps {}
implement Tables for Maps { type Table<K: Hash + Equal, V> = HashMap<K, V> }
```

- The number of parameters must be the same as in the interface. Their names can be different.
- A parameter cannot have the name of a parameter of the block, as for functions today: `there are two type parameters 'T'`.
- A parameter cannot require more than it does in the interface, which is also the rule for functions.
- A parameter without a requirement has none. It does not take the one of the interface, so `type Table<K, V> = HashMap<K, V>` is an error, because `HashMap` needs a `K` that implements `Hash` and `Equal`. This is the rule for functions too.
- A parameter can require less than in the interface. A use must still meet the requirements of the interface, even if the implementation is known.
- The type can mention other member types of the same implementation, as in `type Elem<T> = ?T` and `type Of<T> = List<Self.Elem<T>>`. Only a [circle](#types-without-end) is an error.
- The type must implement what the interface requires for every possible argument, not only for the ones that the program uses. The compiler checks this once, at the implementation.
- The type does not have to mention every parameter. `type Of<T> = Empty` is allowed if `Empty` implements what is required.

The type can fix some of the arguments of a generic type, as in `type Of<T> = HashMap<string, T>`.

An interface can have overloads that differ only in the arguments of a member type, such as `f(self, x: Self.Of<i32>)` and `f(self, x: Self.Of<string>)`. With `type Of<T> = Empty`, both would need the same function, so this implementation is an error. The interface is allowed, because other implementations keep the overloads apart:

```text
error: two functions `f` of `Storage` have the same parameters here, because `Self.Of<i32>` and `Self.Of<string>` are both Empty
```

### Use

The type arguments follow the name: `S.Of<i32>` in generic code, and `Self.Of<i32>` in the interface. They can also be type parameters:

```catlang
fn move_all<S: Storage, T>(from: *S.Of<T>, to: *S.Of<T>) { ... }
```

- All arguments must be written. `S.Of` alone is a compile error, because it is not a type. For the same reason it cannot be a type argument.
- An argument must meet the requirements of its parameter.
- An argument cannot have a name, as in `S.Of<T = i32>`, and cannot be `const`. Both are the rules for other type arguments.
- The owner can be any type, also a known one: `Lists.Of<i32>` is `List<i32>`, and `Tagged<i32>.Of<T>` works too. This also applies to member types without parameters, for which `Numbers.Out` is refused today.
- A member type can follow another one, as in `S.Of<i32>.Iter`, if the first one is known to implement an interface that has the second one.
- If `S` requires two interfaces that both have a member type `Of`, `S.Of<i32>` is an error, even if only one of them has a single parameter.
- A [type alias](../spec.md#type-aliases) accepts what its meaning accepts, as today. `type AnyTable<L: Tables, K, V> = L.Table<K, V>` is allowed, and each use of it must meet the requirements of `Table`.

[`Never`](../spec.md#never) can stand for every type parameter, so it can also stand for `S`. `Never.Of<T>` is `Never`, for every `T` and every interface. `World<Never>` therefore has no values, and `S.Of<i32>.empty()` stops the program. As an argument, `Never` meets every requirement, and `Lists.Of<Never>` is `List<Never>`.

### Calling functions on a member type

`S.Of<i32>.empty()` calls a function of an interface that the member type is known to implement, as `T.empty()` does for a type parameter `T: Bag<i32>`. For member types without parameters, this works already, as in `M.Out.default()`.

The syntax needs no new rule. A `<` in an expression starts a list of type arguments if a `.` follows the `>` (see [Generics](../spec.md#generics)), so the parser already reads `S.Of<i32>.empty()` in this way. `S.Of<i32>.empty` without a call is allowed where `T.empty` is.

### Requirements for one use

`type Of<T>: Bag<T>` can only promise what is true for every `T`. A container is often comparable only if its elements are, and generic code may need `S.Of<i32>` to implement `Equal` without demanding it for every storage and every `T`.

A requirement can therefore state the member type for certain arguments, and give it a name. This extends what works for ordinary member types, as in `S: Storage<Of = B>, B: Equal`:

```catlang
implement<S: Storage<Of<string> = N, Of<i32> = H>, N: Equal, H: Equal> Equal for World<S> {
    fn equal(self: *const Self, other: *const Self) -> bool {
        self.names == other.names && self.health == other.health
    }
}
```

`World<Lists>` implements `Equal` if `List<string>` and `List<i32>` do. The additional type parameters belong only to the block. `World` keeps its one parameter, and so does every function that names it.

- Inside the block, `S.Of<i32>` and `H` are the same type. `S.Of<bool>` is not affected.
- The arguments can be type parameters, as in `implement<S: Storage<Of<T> = B>, T, B: Equal> Equal for Pair<S, T>`.
- The type after `=` can be any type, as in `Of<i32> = List<i32>`.
- The same member type can be stated several times with different arguments. Stating it twice with the same arguments is an error.
- If `S` and the arguments are known, the requirement decides `H`. It never decides `S`.
- Stating a member type for some arguments does not make the interface usable with [`dyn`](#other-features), which would have to know it for all of them.

### When two types are the same

If `S` is a type parameter, `S.Of<A>` and `S.Of<B>` are known to be the same type only if `A` and `B` are the same type. Otherwise they are *not known to be the same*, which is less than being different: an implementation with `type Of<T> = Empty` makes them equal. The compiler therefore accepts neither code that needs them to be the same nor code that needs them to be different.

The compiler compares the types as they are written, after it has replaced every member type whose meaning is known. It does not search for other reasons why two types are always equal. With `implement<T> Tag for T { type Out = i32 }`, a `T.Out` in generic code is therefore not known to be `i32`, as today. Two member types with parameters are the same "for all arguments" if their meanings are the same type when both use the same new type parameters.

If the type is known, the member type is replaced by its meaning. For `S = Lists`, `S.Of<i32>` is `List<i32>`, in messages too.

This is how type parameters and member types already behave, so the consequences are the same:

| Place | Consequence |
| --- | --- |
| A value of type `S.Of<A>` where `S.Of<B>` is needed | a compile error in the generic definition, even if every implementation would make them equal |
| Arms of a `match` on `S.Of<A> \| S.Of<B>` | both arms are allowed. If the types turn out to be the same, the first arm is used, and the join has only one type |
| Overloads `f(x: S.Of<A>)` and `f(x: S.Of<B>)` | both can be declared. If a call fits both equally well, the call is a compile error, as every tie is |
| `implement<S: Storage, T> X for S.Of<T>` | a compile error, see below |

An `implement` block for `S.Of<T>` could never be used. From a value of type `List<i32>`, the compiler cannot find out which `S` was meant, because many types can have it as their `Of<i32>`. The existing rule for blocks covers this case: every type parameter of a block must follow from the type or from the arguments of the interface. A parameter that occurs only inside a member type counts as missing, as it does today in `implement<M: Make> X for M.Out`:

```text
error: `S` appears only in the member type `S.Of<T>`, so a use could not tell what it is
```

The arguments of a member type are hidden in the same way. `implement<S: Storage, T> Convert<S.Of<T>> for S` is an error because of `T`, although `S` is known: with `type Of<T> = Empty`, nothing could tell what `T` is. `implement<S: Storage> Convert<S.Of<i32>> for S` is allowed.

### Inference

A member type never decides the type that it belongs to, for the same reason. If something else decides `S`, the member type is replaced first, and its arguments are then inferred as usual:

```catlang
fn total<S: Storage, T>(storage: S, items: *const S.Of<T>) -> usize { items.size() }

total(Lists {}, &scores)    // S is Lists, so `S.Of<T>` is `List<T>`, and T is i32
```

This follows the rule for [interfaces with type parameters](../spec.md#generics): what a member type depends on has to be known first.

The order of the arguments does not matter, so `total(&scores, Lists {})` would work too if the parameters were declared in this order. Whenever the compiler has found a type parameter, it replaces it in the types of all parameters, in the expected result, and in the requirements, and learns from them again. It stops when nothing new follows. `S` can therefore decide `T`, and `T` another type parameter. Literals and closures, whose types depend on the context, still come last.

If nothing decides `S`, the call has to state it. This will be the most common mistake with this feature, so the message has to explain it. The one for ordinary member types today suggests `size_of_bag<i32>`, which cannot be right:

```catlang
fn size_of_bag<S: Storage>(items: *const S.Of<i32>) -> usize { items.size() }

size_of_bag(&scores)
```

```text
error: the type `S` of `size_of_bag` is not known here, because `S.Of<i32>` does not decide it.
       Write the type arguments, as in `size_of_bag<Lists>`
```

The message names a type only if there is exactly one that the code could write here: it has no type parameters, its name is known in this module, it implements `Storage`, and its `Of<i32>` is the type of the argument. The compiler does not consider other requirements for this. Otherwise, the message leaves out `, as in ...`.

A function that needs only the bag does not need `S` at all, and has no such problem: `fn size_of_bag<B: Bag<i32>>(items: *const B)`.

### Types without end

There are three cases, and the compiler finds them in different places.

**A member type that mentions itself** is an error at the implementation, even if nothing uses it. This is so today:

```catlang
implement Storage for Lists { type Of<T> = Self.Of<?T> }
```

```text
error: a member type depends on itself
```

The same applies to a circle through several member types, also of different implementations, such as `A.Of<T>` that means `B.Of<T>`, which means `A.Of<T>`. The compiler follows each member type on its own. `type B = List<Self.A>` next to `type A = ?i32` is therefore correct.

**A member type that reaches itself through its parameters** looks harmless in the implementation, and only some arguments cause the problem:

```catlang
interface Apply { type To<F: Apply> }

struct Itself {}
implement Apply for Itself { type To<F: Apply> = F.To<F> }

fn none<F: Apply>() -> ?F.To<F> { .None }

none<Itself>()    // Itself.To<Itself> is Itself.To<Itself>, and so on
```

```text
error: the member type `Itself.To<Itself>` has no end, because its meaning always leads to another member type
```

**A struct or an enum that contains itself through a member type** has no size, although each member type has a meaning after one step:

```catlang
interface Wrapper { type Of<T> }

struct Id {}
implement Wrapper for Id { type Of<T> = T }
struct Pointers {}
implement Wrapper for Pointers { type Of<T> = ?*T }

struct Node<W: Wrapper, T> { head: T, tail: W.Of<Node<W, ?T>> }
```

`Node<Pointers, i32>` is fine. `Node<Id, i32>` contains a `Node<Id, ?i32>`, which contains a `Node<Id, ??i32>`, and so on. The declaration of `Node` is therefore correct, and the use is the error:

```text
error: `Node<Id, i32>` contains itself, so it would have no fixed size. Store a pointer to it instead
```

The compiler already reports this for member types [without parameters](https://github.com/aszecsei/catlang/issues/178).

#### Limits

The compiler cannot decide in general whether a type ends, so it has limits. A limit for the depth alone is not enough: `type To<F: Apply> = (F.To<F>, F.To<F>)` doubles the work with each step, and `type To<F: Apply, T> = F.To<F, (T, T)>` doubles the type.

| What | Limit |
| --- | --- |
| member types that lead to each other, to find the meaning of one | 64 |
| member types that are replaced in total, to find the meaning of one | 10000 |
| parts of a type, for a meaning and for the type arguments of a copy | 10000 |
| depth of the type arguments of a copy, as today | 64 |
| versions of one struct or enum with different type arguments that contain each other without a pointer, and do not become smaller | 64 |
| types that are visited in total, to find the size of one | 10000 |
| versions of one struct or enum that point to each other and do not become smaller, to find member types without an end behind pointers | 8 |

The number of parts is the limit that the search for an implementation already has. That search keeps its own rules: with `implement<F: App<F>> App<F> for W`, a use that needs `W` to implement `App<W>` is an error, because the answer depends on itself.

#### Where the error appears

If all types are written in code without type parameters, the compiler reports the error there, also in a function that nothing calls.

If the type arguments of a generic function cause it, the error appears at the call outside of the generic code that leads to it. The compiler finds it when it makes the copy, or the table for a [shared copy](#shared-copies). It does so before it generates any code, also for a type that occurs only in the body of a `@shared` function.

The compiler makes copies only for code that the program can reach. A call of `none<Itself>` in a function that nothing calls is therefore accepted if the type occurs only in the body of `none`. This is an exception to the rule that [unused code](../spec.md#unused-code) is checked, and the specification has to name it. It exists today for functions that call themselves with ever larger types.

### Shared copies

A function with [`@shared`](../spec.md#generics) can use such member types. "Shared" applies to the code of the function. The compiler still knows each combination of type arguments that the program uses, and makes a table for each one.

In the table for `S = Lists` and `T = i32`, `S.Of<T>` is `List<i32>`. The table then contains what the function needs to know about it: its size, its alignment, and the functions of `Bag<i32>` that the function calls. Member types without parameters already work like this. No table is made while the program runs.

The number of tables is therefore finite unless the function calls itself with ever larger types, for example `grow<S, S.Of<T>>` inside of `grow<S, T>`. Then there would be a table for `List<i32>`, `List<List<i32>>`, and so on. That is a compile error, with `@shared` and without it:

```text
error: `grow` calls itself with ever larger type arguments, so it would need copies without end
```

If `Of<T>` is `Empty` for every `T`, the types stop growing, and the same function compiles. The error depends on the implementation, so it appears [where the program uses the function with it](#where-the-error-appears).

### Owned types

An owned type can be neither an argument nor the meaning of a member type. The first rule is the one for type arguments, and the second one already applies to member types: `Out needs a type that can be copied, but Sound is owned`.

This limits the example of this RFC. `List` and `HashMap` can be a storage, because they are ordinary structs that the program frees by hand. A container that is declared as an `owned struct`, so that the compiler checks that it is freed, cannot. `World` then cannot rely on this check either, and has to call `release` itself.

Allowing it would need `maybe_owned` in the declaration of a member type, because generic code must then follow the rules for owned values. Today, only the language itself can use [`maybe_owned`](../spec.md#owned-type-arguments). [RFC 0007](0007-owned-type-arguments.md#member-types) proposes it for programs. Both RFCs together allow `type Of<T: maybe_owned>: maybe_owned + Bag<T>`, and a `World` that is owned only if one of its fields is. Neither RFC needs the other one.

### Other features

| Feature | Rule |
| --- | --- |
| [`dyn`](../spec.md#interface-values) | an interface with such a member type cannot be used with `dyn`. A `dyn` type must state every member type, and this one stands for any number of types |
| [Required interfaces](../spec.md#required-interfaces) | the rule of today applies to an interface that requires `Storage`. It can be used with `dyn` only if `Storage` has a function that cannot be called through a `dyn` value. The `dyn` type then does not implement `Storage`, so nothing needs the member type |
| [Specialization](../spec.md#specialization) | the specific implementation must have the same member type as the general one, for all arguments |
| [Type joins](../spec.md#type-joins) | a join implements the interface only if the member type is the same for all of its types, for all arguments. As today, every function of the interface must also be one that can be called through a `dyn` value. This is a condition for the functions, so it does not matter that the interface has no `dyn` type |
| `via` | uses the member type of the embedded field. A function whose parameters or result mention `Self` in the arguments of a member type, such as `Self.Of<Self>`, cannot be passed on, because `Self` is another type for the field. For the same reason, everything that the interface requires with `Self`, of a member type or of its type parameters, must be true for both types |

For `via`, this includes functions with type parameters, as [today](https://github.com/aszecsei/catlang/issues/182).

Existing programs keep their meaning. The declaration `type Of<T>` is a syntax error today, and the use `S.Of<i32>` is refused as a type that the compiler does not support yet.

### No addition to `std`

`Storage` and `Bag` are only examples here. An interface belongs in `std` if a function of `std` needs it, or if libraries that do not know each other have to agree on it.

- **`Storage` meets neither condition.** Nothing in `std` is generic over its containers, and which functions a storage needs depends on the program: an entity system wants to remove by index, and a cache by key. A library can declare its own.
- **An interface like `Bag` could**, to build any collection from an iterator. It has no member type with parameters, so it does not depend on this RFC. [#109](https://github.com/aszecsei/catlang/issues/109) proposes it.
- **Functors and monads** become possible, because an interface can declare `type Of<T>` and a function from `Self.Of<A>` to `Self.Of<B>`. They are not a goal. Each call would have to name the implementation, as in `Options.then(x, next)`, because a member type [does not decide](#inference) the type that it belongs to. A library can show whether they are useful in CatLang. They are still a good test for this feature.

### In the compiler

`MemberOf` in `Typed.fs` contains a type, an interface, and a name. It gets a list of type arguments, and everything that substitutes, compares, or prints types has to include it. The code that `catc` generates does not change, because every member type is known at that point. For a `@shared` function, `EmitC.fs` replaces the types of a table itself today. This has to happen before, so that an error is still a normal message.

Other parts change too:

- **Syntax and names.** `PathType` and `SelfType` contain only names, and need type arguments after each one. `Modules.fs` has to look into them, and has to know the parameters of a member type in its declaration.
- **`Self.Of<T>` in a block.** The checker stores the meaning of `Self.Item` as a finished type. For a member type with parameters, it needs the parameters and the meaning.
- **Expressions.** `TypeNamed` and `TypePath` have to accept type arguments after a member type, as in `S.Of<i32>.empty()`.
- **Inference.** `Solve` learns from each argument once. It has to [repeat this](#inference).

The meaning of a member type in an implementation depends on two sets of parameters: the ones of the block, and the ones of the member type. Both have to be replaced in one step, because the arguments can contain the parameters of the block itself. Doing this in two steps caused [#87](https://github.com/aszecsei/catlang/issues/87) and [#89](https://github.com/aszecsei/catlang/issues/89). The tests therefore need at least these cases:

- **The same name in two roles.** The interface declares `type Of<T>`, and the block has a `T` of its own: `implement<T> Storage for Tagged<T> { type Of<U> = (T, U) }`. Code inside of the block uses `Tagged<i32>.Of<T>`, where the argument is the parameter of the block. The meaning is `(i32, T)`.
- **Swapped arguments.** With `implement<A, B> Family for Both<A, B> { type Of<X, Y> = (A, B, X, Y) }`, code inside of the block uses the member type of `Both<B, A>` with the arguments `<B, A>`. The meaning is `(B, A, B, A)`. Replacing one parameter after the other gives a wrong type, such as `(A, A, B, A)`.
- **A name that is used twice.** `implement<T> Storage for Tagged<T> { type Of<T> = T }` is an error.

## Costs

- **One more idea to learn.** An interface with a member type that has parameters describes a family of types, which is more abstract than anything else in an interface. Most programs do not need it, but its readers have to know it.
- **Types without values.** `Lists` exists only to name a family. It is an empty struct that no program stores.
- **More type arguments to write.** Inference does not go from `List<i32>` back to `Lists`.
- **Some errors appear late.** Whether a type has no end can depend on the arguments, so a library can be correct on its own, and fail for one use.
- **Requirements for one use can be long.** A block that needs `Equal` for five element types names five member types.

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

### Other ways to require something for one use

- **A list of requirements after the parameters**, such as `S.Of<i32>: Equal`, needs no names. But such a list does not exist in CatLang yet, and would be useful for much more than this. It can be added later.
- **Leaving it out of the first version.** A function that needs only one container can take it as `B: Bag<i32> + Equal`, without `S`. But `World` could then not implement `Equal`, `Hash`, or `Display`.

### Other languages

**Rust** has this feature since version 1.65, as [generic associated types](https://blog.rust-lang.org/2022/10/28/gats-stabilization/). Their parameters can have requirements, and a trait with one cannot be used with `dyn`, as proposed here. Most of the limits that Rust announced with the feature concern lifetimes, which CatLang does not have. One important use of the feature in Rust, an iterator that lends its items for a limited time, does not exist in CatLang for the same reason. What remains is the family of types.

**Swift** has associated types. Its [generics manifesto](https://github.com/swiftlang/swift/blob/main/docs/GenericsManifesto.md), a plan from 2016, describes parameters for them as a possible addition. It also compares them with generic types as type arguments, and says that they "address many use cases also addressed by higher-kinded types but with lower implementation complexity". This is the choice that this RFC makes too.

## Open questions

None.

## Later additions

**A condition in the interface**, such as "`Of<T>` implements `Equal` if `T` does", would cover every `T` at once. [Requirements for one use](#requirements-for-one-use) cover one application each. It is a large addition, and does not change the meaning of a program.
