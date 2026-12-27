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
    fn release(self: *Self)
}
implement<T> Bag<T> for List<T> {
    fn add(self: *Self, value: T) { self.push(value) }
    fn size(self: *const Self) -> usize { self.len() }
    fn release(self: *Self) { self.free() }
}

interface Storage<T> {
    type Of: Bag<T>
    fn make() -> Self.Of
}
struct Lists {}
implement<T> Storage<T> for Lists {
    type Of = List<T>
    fn make() -> List<T> { List.init() }
}

struct World<N: Storage<string>, H: Storage<i32>> { names: N.Of, health: H.Of }
implement<N: Storage<string>, H: Storage<i32>> World<N, H> {
    fn init() -> World<N, H> { World { names: N.make(), health: H.make() } }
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

This has four problems:

- **It grows with every use.** A field with a third element type changes `World`, its `implement` block, and every function that names `World`.
- **It says less than it should.** Nothing requires `N` and `H` to be the same storage.
- **One parameter for both does not work.** With `S: Storage<string> + Storage<i32>`, `S.Of` is a compile error, because `S` then has two member types `Of`.
- **A function cannot be called on a member type.** `N.Of.empty()` is a compile error even if `Bag` declares `empty`, so `Storage` needs the function `make`.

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

interface Lookup {
    type Table<K: Hash + Equal, V>
}
```

What the member type itself has to implement, here `Bag<T>`, can mention its parameters. The parameters are only known in this declaration.

Requirements on the parameters are a part of the first version. Without them, no member type could be a `HashMap`, and adding a requirement to a published interface later would break the code that uses it.

In the grammar, `member-type` gets the `type-params` that other declarations have:

```text
member-type = 'type' NAME type-params? requirements? ('=' type)?
```

### Implementation

An implementation states the type for all arguments at once:

```catlang
implement Storage for Lists { type Of<T> = List<T> }

struct Maps {}
implement Lookup for Maps { type Table<K: Hash + Equal, V> = HashMap<K, V> }
```

- The number of parameters must be the same as in the interface. Their names can be different.
- A parameter cannot have the name of a parameter of the block, as for functions today: `there are two type parameters 'T'`.
- A parameter cannot require more than it does in the interface, which is also the rule for functions.
- The type must implement what the interface requires for every possible argument, not only for the ones that the program uses. The compiler checks this once, at the implementation.
- The type does not have to mention every parameter. `type Of<T> = Empty` is allowed if `Empty` implements what is required.

The type can fix some of the arguments of a generic type, as in `type Of<T> = HashMap<string, T>`.

### Use

The type arguments follow the name: `S.Of<i32>` in generic code, and `Self.Of<i32>` in the interface. They can also be type parameters:

```catlang
fn move_all<S: Storage, T>(from: *S.Of<T>, to: *S.Of<T>) { ... }
```

- All arguments must be written. `S.Of` alone is a compile error, because it is not a type. For the same reason it cannot be a type argument.
- An argument must meet the requirements of its parameter.

### Calling functions on a member type

`S.Of<i32>.empty()` calls a function of an interface that the member type is known to implement, as `T.empty()` does for a type parameter `T: Bag<i32>`. This has to work for member types without parameters too, where it is a compile error today: `M.Out.default()` fails with ``M has no function `Out` ``.

The syntax needs no new rule. A `<` in an expression starts a list of type arguments if a `.` follows the `>` (see [Generics](../spec.md#generics)), so the parser already reads `S.Of<i32>.empty()` in this way.

This part is useful without the rest of the RFC, and can be implemented first.

### When two types are the same

If `S` is a type parameter, `S.Of<A>` and `S.Of<B>` are known to be the same type only if `A` and `B` are the same type. Otherwise they are *not known to be the same*, which is less than being different: an implementation with `type Of<T> = Empty` makes them equal. The compiler therefore accepts neither code that needs them to be the same nor code that needs them to be different.

If the type is known, the member type is replaced by its meaning. For `S = Lists`, `S.Of<i32>` is `List<i32>`, in messages too.

This is how type parameters and member types already behave, so the consequences are the same:

| Place | Consequence |
| --- | --- |
| A value of type `S.Of<A>` where `S.Of<B>` is needed | a compile error in the generic definition, even if every implementation would make them equal |
| Arms of a `match` on `S.Of<A> \| S.Of<B>` | both arms are allowed. If the types turn out to be the same, the first arm is used, and the join has only one type |
| Overloads `f(x: S.Of<A>)` and `f(x: S.Of<B>)` | both can be declared. If a call fits both equally well, the call is a compile error, as every tie is |
| `implement<S: Storage, T> X for S.Of<T>` | a compile error, see below |

An `implement` block for `S.Of<T>` could never be used. From a value of type `List<i32>`, the compiler cannot find out which `S` was meant, because many types can have it as their `Of<i32>`. The existing rule for blocks covers this case: every type parameter of a block must follow from the type or from the arguments of the interface. Today, `catc` applies this rule to `implement<A> X for i32`, but accepts `implement<M: Make> X for M.Out`, which is then never found. A parameter that occurs only inside a member type has to count as missing in both cases:

```text
error: `S` appears only in the member type `S.Of<T>`, so a use could not tell what it is
```

### Inference

A member type never decides the type that it belongs to, for the same reason. If something else decides `S`, the member type is replaced first, and its arguments are then inferred as usual:

```catlang
fn total<S: Storage, T>(storage: S, items: *const S.Of<T>) -> usize { items.size() }

total(Lists {}, &scores)    // S is Lists, so `S.Of<T>` is `List<T>`, and T is i32
```

This follows the rule for [interfaces with type parameters](../spec.md#generics): what a member type depends on has to be known first.

If nothing decides `S`, the call has to state it. This will be the most common mistake with this feature, so the message has to explain it. The one for ordinary member types today suggests `size_of_bag<i32>`, which cannot be right:

```catlang
fn size_of_bag<S: Storage>(items: *const S.Of<i32>) -> usize { items.size() }

size_of_bag(&scores)
```

```text
error: the type `S` of `size_of_bag` is not known here, because `S.Of<i32>` does not decide it.
       Write the type arguments, as in `size_of_bag<Lists>`
```

The example in the message uses a type that implements `Storage` and fits the arguments. If there is none, the message says so instead.

A function that needs only the bag does not need `S` at all, and has no such problem: `fn size_of_bag<B: Bag<i32>>(items: *const B)`.

### Types without end

There are two cases, and the compiler finds them in different places.

**A member type that mentions itself** is an error at the implementation, even if nothing uses it. This is so today:

```catlang
implement Storage for Lists { type Of<T> = Self.Of<?T> }
```

```text
error: a member type depends on itself
```

**A member type that reaches itself through its parameters** looks harmless in the implementation, and only some arguments cause the problem:

```catlang
interface Apply { type To<F: Apply> }

struct Itself {}
implement Apply for Itself { type To<F: Apply> = F.To<F> }

fn none<F: Apply>() -> ?F.To<F> { .None }

none<Itself>()    // Itself.To<Itself> is Itself.To<Itself>, and so on
```

The compiler follows at most 64 member types to find the meaning of one, which is also the limit for the depth of type arguments in endless calls. After that, the use is an error:

```text
error: the member type `Itself.To<Itself>` has no end, because its meaning always leads to another member type
```

The same limit covers types that grow with each step, such as `F.To<Wrap<F>>`. It has to be checked while types are replaced, before any code is generated. A related search has no limit yet: with `implement<F: App<F>> App<F> for W`, a use that needs `W` to implement `App<W>` makes `catc` run forever, because the answer depends on itself. Both should end with an error.

### Shared copies

A function with [`@shared`](../spec.md#generics) can use such member types. "Shared" applies to the code of the function. The compiler still knows each combination of type arguments that the program uses, and makes a table for each one.

In the table for `S = Lists` and `T = i32`, `S.Of<T>` is `List<i32>`. The table then contains what the function needs to know about it: its size, its alignment, and the functions of `Bag<i32>` that the function calls. Member types without parameters already work like this. No table is made while the program runs.

The number of tables is therefore finite unless the function calls itself with ever larger types, for example `grow<S, S.Of<T>>` inside of `grow<S, T>`. Then there would be a table for `List<i32>`, `List<List<i32>>`, and so on. That is a compile error, with `@shared` and without it:

```text
error: `grow` calls itself with ever larger type arguments, so it would need copies without end
```

If `Of<T>` is `Empty` for every `T`, the types stop growing, and the same function compiles. The error depends on the implementation, so it appears where the program uses the function with it.

### Owned types

An owned type can be neither an argument nor the meaning of a member type. The first rule is the one for type arguments, and the second one already applies to member types: `Out needs a type that can be copied, but Sound is owned`.

This limits the example of this RFC. `List` and `HashMap` can be a storage, because they are ordinary structs that the program frees by hand. A container that is declared as an `owned struct`, so that the compiler checks that it is freed, cannot. `World` then cannot rely on this check either, and has to call `release` itself.

Allowing it would need `maybe_owned` in the declaration of a member type, because generic code must then follow the rules for owned values. Today, only the language itself can use [`maybe_owned`](../spec.md#owned-type-arguments). If programs can use it one day, `type Of<T>: maybe_owned + Bag<T>` would be the natural form. That is a separate proposal.

### Other features

| Feature | Rule |
| --- | --- |
| [`dyn`](../spec.md#interface-values) | an interface with such a member type cannot be used with `dyn`. A `dyn` type must state every member type, and this one stands for any number of types |
| [Specialization](../spec.md#specialization) | the specific implementation must have the same member type as the general one, for all arguments |
| [Type joins](../spec.md#type-joins) | a join implements the interface only if the member type is the same for all of its types, for all arguments |
| `via` | uses the member type of the embedded field |

Existing programs keep their meaning, with one exception: the blocks for a member type that can never be used, which become errors. The declaration `type Of<T>` is a syntax error today, and the use `S.Of<i32>` is refused as a type that the compiler does not support yet.

### In the compiler

`MemberOf` in `Typed.fs` contains a type, an interface, and a name. It gets a list of type arguments, and everything that substitutes, compares, or prints types has to include it. The code that `catc` generates does not change, because every member type is known at that point.

The meaning of a member type in an implementation depends on two sets of parameters: the ones of the block, and the ones of the member type. Both have to be replaced in one step, because the arguments can contain the parameters of the block itself. Doing this in two steps caused [#87](https://github.com/aszecsei/catlang/issues/87) and [#89](https://github.com/aszecsei/catlang/issues/89). The tests therefore need at least these cases:

- **The same name in two roles.** The interface declares `type Of<T>`, and the block has a `T` of its own: `implement<T> Storage for Tagged<T> { type Of<U> = (T, U) }`. Code inside of the block uses `Tagged<i32>.Of<T>`, where the argument is the parameter of the block. The meaning is `(i32, T)`.
- **Swapped arguments.** With `implement<A, B> Family for Both<A, B> { type Of<X, Y> = (A, B, X, Y) }`, code inside of the block uses the member type of `Both<B, A>` with the arguments `<B, A>`. The meaning is `(B, A, B, A)`. Replacing one parameter after the other gives a wrong type, such as `(A, A, B, A)`.
- **A name that is used twice.** `implement<T> Storage for Tagged<T> { type Of<T> = T }` is an error.

## Costs

- **One more idea to learn.** An interface with a member type that has parameters describes a family of types, which is more abstract than anything else in an interface. Most programs do not need it, but its readers have to know it.
- **Types without values.** `Lists` exists only to name a family. It is an empty struct that no program stores.
- **More type arguments to write.** Inference does not go from `List<i32>` back to `Lists`.
- **Some errors appear late.** Whether a type has no end can depend on the arguments, so a library can be correct on its own, and fail for one use.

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

### Other languages

**Rust** has this feature since version 1.65, as [generic associated types](https://blog.rust-lang.org/2022/10/28/gats-stabilization/). Their parameters can have requirements, and a trait with one cannot be used with `dyn`, as proposed here. Most of the limits that Rust announced with the feature concern lifetimes, which CatLang does not have. One important use of the feature in Rust, an iterator that lends its items for a limited time, does not exist in CatLang for the same reason. What remains is the family of types.

**Swift** has associated types. Its [generics manifesto](https://github.com/swiftlang/swift/blob/main/docs/GenericsManifesto.md), a plan from 2016, describes parameters for them as a possible addition. It also compares them with generic types as type arguments, and says that they "address many use cases also addressed by higher-kinded types but with lower implementation complexity". This is the choice that this RFC makes too.

## Open questions

### Requirements for one use

`type Of<T>: Bag<T>` can only promise what is true for every `T`. A container is often comparable only if its elements are, and generic code may need `S.Of<i32>` to implement `Equal` without demanding it for every storage and every `T`.

For an ordinary member type, this is possible today by naming it with a type parameter:

```
fn same<S: Storage<i32, Of = B>, B: Equal>(storage: S, a: B, b: B) -> bool { a == b }
```

The options are:

1. **The same for one application:** `S: Storage<Of<i32> = B>, B: Equal`. It adds no new idea, and also allows a fixed type, as in `Of<i32> = List<i32>`. It gives a name to every member type that needs a requirement.
2. **A requirement on the member type itself**, such as `S.Of<i32>: Equal`, in a list after the parameters. It is direct, but such a list does not exist in CatLang yet, and would be useful for much more than this.
3. **A condition in the interface**, such as "`Of<T>` implements `Equal` if `T` does". Only this one covers every `T`, and it is the largest addition.
4. **Nothing in the first version.** A function that needs only one container can take it as `B: Bag<i32> + Equal`, without `S`. A struct such as `World` has no such way out.

Options 1 and 2 can be added later without changing the meaning of a program.

### An interface in `std`

`Storage` and `Bag` are only examples here. An interface belongs in `std` if a function of `std` needs it, or if libraries that do not know each other have to agree on it.

- **`Storage` meets neither condition.** Nothing in `std` is generic over its containers, and which functions a storage needs depends on the program: an entity system wants to remove by index, and a cache by key. A library can declare its own.
- **An interface like `Bag` could.** Iterators have `to_list`, and nothing similar for `HashSet` or for the containers of a program. An interface for types that start empty and accept items would allow `items.collect<HashSet<string>>()`. It has no member type with parameters, so it does not depend on this RFC, and deserves its own proposal.

The draft therefore adds nothing to `std`.

## Later additions

**Stating a member type for one application**, as in `S: Storage<Of<i32> = List<i32>>`, is not a part of this RFC. To state only a fixed type is of little use, because it covers one argument at a time, and programs may want it for all of them. If option 1 above is chosen, it comes with it.
