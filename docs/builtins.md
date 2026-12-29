# Built-in Names

These types, interfaces, and functions are part of the language, and are in scope in every module without an import. This page is for looking them up. The [specification](spec.md) explains them, and everything else is in a library such as [`std`](std/index.md).

## Types

| Type | Meaning |
| --- | --- |
| `i8` `i16` `i32` `i64` | [signed integers](spec.md#numeric-types) |
| `u8` `u16` `u32` `u64` | unsigned integers |
| `usize` | [indexes and lengths](spec.md#indexes-and-lengths) |
| `isize` | [a signed integer with the size of a `usize`](spec.md#indexes-and-lengths) |
| `f32` `f64` | floating-point numbers |
| `bool` | `true` or `false` |
| `char` | one Unicode code point |
| `string` | [a view of UTF-8 text](spec.md#strings) |
| `()` | [unit](spec.md#unit), the type of something without a useful value |
| `Never` | [the type of an expression that never finishes](spec.md#never) |
| `Option<T>`, written `?T` | [a value that might be missing](spec.md#option): `Some(T)` or `None` |
| `Result<T, E>` | [an operation that can fail](spec.md#result): `Ok(T)` or `Err(E)` |
| `Ordering` | the result of a comparison: `Less`, `Equal`, or `Greater` |
| `Range<T>`, written `a..b` or `a..=b` | [the numbers between two ends](spec.md#arrays-slices-and-ranges), with the fields `start`, `end`, and `includes_end` |
| `SliceIter<T>` `SliceRefIter<T>` `SliceConstRefIter<T>` | [the iterators of arrays and slices](spec.md#iterators) |
| `Atomic<T>` | [a value that several threads can use](spec.md#atomic-operations) |
| `MemoryOrder` | the order of an atomic operation: `Relaxed`, `Acquire`, `Release`, `AcquireRelease`, or `Sequential` |
| `OutOfMemory` | the error of functions such as `try_create` |

## Functions

| Function | Effect |
| --- | --- |
| `panic(message)` | [stops the program](spec.md#stopping-the-program) with an error message, which is any value that implements `Display` |
| `assert(condition, message)` | stops the program if the condition is false, and only then evaluates the message |
| `debug_assert(condition, message)` | the same, but only in debug builds |
| `default()` | gives the [default value](spec.md#default-values) of the type that the context expects |
| `replace(place, value)` | [stores a value behind a pointer](spec.md#replacing-a-value), and gives the old one |
| `forget(value)` | [ends an owned value](spec.md#the-end-of-an-owned-value) without running any code |
| `size_of<T>()` | the size of a `T` in bytes |
| `align_of<T>()` | the alignment of a `T` in bytes |
| `slice_from(p, count)` | [a slice of `count` elements](spec.md#working-with-addresses) that starts at the pointer `p`. Not checked |

## Functions of built-in types

Here `x` is a value of the type.

| Type | Function | Result |
| --- | --- | --- |
| slices, arrays | `x.len()` | the number of elements, as a `usize` |
| slices | `x.ptr()` | a pointer to the first element |
| slices, arrays | `x.iter()` `x.iter_ref()` | an iterator of the elements, or of pointers to them |
| `string` | `x.bytes()` | the text as a `[]const u8` |
| `string` | `x.chars()` | an iterator of the characters |
| `Option`, `Result` | `x.map(change)` | [the same with a changed value](spec.md#changing-the-value-inside), if there is one |
| `Option` | `x.then(next)` | the `Option` that `next` gives for the value, or `.None` |
| `Result` | `x.map_error(change)` | the same with a changed error, if there is one |
| pointers | `x.offset(n)` | a pointer `n` elements further. Not checked |
| pointers | `x.address()` | the address as a `usize` |
| integers | `u8.wrap(x)` | the low bits of any integer, for every integer type |
| integers | `x.count_ones()` | [the number of bits that are 1](spec.md#bits-of-integers) |
| integers | `x.leading_zeros()` `x.trailing_zeros()` | the number of 0 bits above the highest 1, or below the lowest 1 |
| integers | `x.swap_bytes()` | the number with its bytes in the opposite order |
| integers | `x.rotate_left(n)` `x.rotate_right(n)` | the bits moved by `n` places, where the ones that leave come back on the other side |
| numbers | `i32.MAX` `i32.MIN` | the largest and the smallest value, for every numeric type |
| `f32`, `f64` | `f32.PI` `f32.TAU` `f32.INFINITY` | [constants](spec.md#numeric-types) |

The standard library adds [more functions](std/index.md#all-names) to these types.

### Atomic

Every function except `init` accepts a [`MemoryOrder`](spec.md#atomic-operations) as an optional last argument.

| Function | Effect |
| --- | --- |
| `Atomic<T>.init(value)` | creates an atomic value |
| `load()` | gives the value |
| `store(value)` | replaces the value |
| `swap(value)` | replaces the value, and gives the old one |
| `compare_swap(expected, value)` | replaces the value only if it is `expected`, and gives `true` if it was |
| `add(amount)` `sub(amount)` | changes an integer, and gives the old value |

## Interfaces for values

For the first six, the compiler can [write the implementation](spec.md#automatic-implementations).

```
interface Equal { fn equal(self: *const Self, other: *const Self) -> bool }
interface Comparable { fn compare(self: *const Self, other: *const Self) -> Ordering }
interface Hash { fn hash(self: *const Self, hasher: dyn Hasher) }
interface Display { fn display(self: *const Self, out: dyn Writer) }
interface Default { fn default() -> Self }
interface Free { fn free(self) }

interface Hasher { fn write_bytes(self: *Self, bytes: []const u8) }
interface Writer { fn write(self: *Self, text: string) }
```

| Interface | A type implements it for |
| --- | --- |
| `Equal` | `==` and `!=` |
| `Comparable` | `<`, `<=`, `>`, `>=`, and sorting |
| `Hash` | being a key in a hash map |
| `Display` | being printed, and being used in `f"{x}"` |
| `Default` | `default()` |
| `Free` | [being given back](spec.md#freeing-values), as a list does with its memory |
| `Hasher` | receiving the bytes that are hashed |
| `Writer` | receiving text, as a file or a `StringBuilder` does |

## Interfaces for operators

| Interface | Function | Operator |
| --- | --- | --- |
| `Add<Other>` | `fn add(self, other: Other) -> Self.Result` | `a + b` |
| `Sub<Other>` | `fn sub(self, other: Other) -> Self.Result` | `a - b` |
| `Mul<Other>` | `fn mul(self, other: Other) -> Self.Result` | `a * b` |
| `Div<Other>` | `fn div(self, other: Other) -> Self.Result` | `a / b` |
| `Rem<Other>` | `fn rem(self, other: Other) -> Self.Result` | `a % b` |
| `Neg` | `fn neg(self) -> Self.Result` | `-a` |

Each has the member type `Result`. [Operators](spec.md#operators) describes how one is chosen.

| Interface | Function | Code |
| --- | --- | --- |
| `Index<Key>` | `fn index(self: *Self, key: Key) -> *Self.Element` | `x[key]`, also for assignment |
| `IndexConst<Key>` | `fn index_const(self: *const Self, key: Key) -> *const Self.Element` | `x[key]` for a constant |
| `Lookup<Key>` | `fn lookup(self: *const Self, key: Key) -> ?Self.Element` | `x[key]` that can be missing |
| `Store<Key>` | `fn set(self: *Self, key: Key, value: Self.Element)` | `x[key] = value` |

Each has the member type `Element`. [Indexing](spec.md#indexing) describes when to implement which.

## Interfaces for loops

```
interface Iterator {
    type Item
    fn next(self: *Self) -> ?Self.Item
}
interface Iterable {
    type Iter: Iterator
    fn iter(self: *const Self) -> Self.Iter
}
interface IterableRef {
    type RefIter: Iterator
    fn iter_ref(self: *Self) -> Self.RefIter
}
interface IterableConstRef {
    type ConstRefIter: Iterator
    fn iter_const_ref(self: *const Self) -> Self.ConstRefIter
}
```

`for e in x` needs `Iterable`, and `for &e in x` needs `IterableRef` or `IterableConstRef`. Every `Iterator` is also `Iterable`. [Iterators](spec.md#iterators) explains the loop.

## Allocator

```
interface Allocator {
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)

    fn create<T: Default>(self: *Self) -> *T { ... }
    fn create<T>(self: *Self, value: T) -> *T { ... }
    fn create_uninit<T>(self: *Self) -> *T { ... }
    fn create_slice<T>(self: *Self, count: usize, value: T) -> []T { ... }
    fn create_slice_uninit<T>(self: *Self, count: usize) -> []T { ... }

    fn try_create<T: Default>(self: *Self) -> Result<*T, OutOfMemory> { ... }
    fn try_create<T>(self: *Self, value: T) -> Result<*T, OutOfMemory> { ... }
    fn try_create_uninit<T>(self: *Self) -> Result<*T, OutOfMemory> { ... }
    fn try_create_slice<T>(self: *Self, count: usize, value: T) -> Result<[]T, OutOfMemory> { ... }
    fn try_create_slice_uninit<T>(self: *Self, count: usize) -> Result<[]T, OutOfMemory> { ... }

    fn take<T>(self: *Self, ptr: *T) -> T { ... }
    fn free<T>(self: *Self, ptr: *const T) { ... }
    fn free_slice<T>(self: *Self, items: []const T) { ... }
}
```

An allocator implements the first two functions, and the interface provides the others. If there is no memory left, the functions that start with `create` stop the program, and the ones that start with `try_` return `OutOfMemory`. Memory from a function with `slice` in its name is freed with `free_slice`, and other memory with `free` or `take`.

`create(value)` and `take` also accept [owned values](spec.md#owned-values-on-the-heap). The default value of `dyn Allocator` is the heap. [Memory Management](spec.md#memory-management) describes the rules, and `std` has [more allocators](std/memory.md).
