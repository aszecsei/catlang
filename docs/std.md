# CatLang Standard Library

The standard library is the library `std`. It is written in CatLang, and has no abilities that other libraries do not have. The [specification](spec.md) defines the language, and the types that are always in scope.

This document is a draft. Every part of it can still change. Functions are shown without their bodies.

## Scope

The library covers what programs of any kind need:

| Area | Contents |
| --- | --- |
| Iterators | functions for every iterator |
| Collections | `List`, a hash map, a hash set |
| Memory | `Arena`, and a pool for values of one size |
| Text | parsing, splitting, and `StringBuilder` |
| System | files, printing, command-line arguments, time |
| Threads | threads and locks |
| Numbers | math functions, random numbers, `OrderedFloat` |

Vectors, matrices, quaternions, and colors are not part of `std`. A second library that is provided with the language contains them, so that game libraries can share these types, and programs that do not need them do not depend on them. It has its own document.

Windows, graphics, sound, and input are left to other libraries, because they change quickly and differ between platforms.

## Conventions

- A type that allocates takes an allocator when it is created, stores it, and has a function `free`. The allocator parameter defaults to `default()`.
- A function that returns allocated memory takes an allocator, and its caller frees the memory.
- A failure that a caller can handle is a `Result`. A bug, such as an index out of bounds, stops the program.
- A type that gives access to its contents has two versions of the function, one for a value that can be changed and one for a constant.

## Iterators

`Iterator` is part of the language. The library adds these functions to every type that implements it:

```
implement<I: Iterator> I {
    // these return another iterator
    fn filter<F: fn(I.Item) -> bool>(self, keep: F) -> Filter<I, F>
    fn map<U, F: fn(I.Item) -> U>(self, change: F) -> Map<I, U, F>
    fn enumerate(self) -> Enumerate<I>
    fn zip<J: Iterator>(self, other: J) -> Zip<I, J>
    fn take(self, count: usize) -> Take<I>
    fn skip(self, count: usize) -> Skip<I>

    // these run the iterator to its end, or until the result is known
    fn fold<A, F: fn(A, I.Item) -> A>(self, start: A, combine: F) -> A
    fn for_each<F: fn(I.Item)>(self, action: F)
    fn find<F: fn(I.Item) -> bool>(self, matches: F) -> ?I.Item
    fn any<F: fn(I.Item) -> bool>(self, matches: F) -> bool
    fn all<F: fn(I.Item) -> bool>(self, matches: F) -> bool
    fn count(self) -> usize
    fn to_list(self, a: dyn Allocator = default()) -> List<I.Item>
}
```

Only `to_list` allocates. The functions in the first group do no work until an element is requested. `enumerate` gives pairs of an index and an element, and `zip` gives pairs of elements until one of the two iterators ends.

Each function in the first group returns a struct that holds the original iterator. For example, `filter` is implemented like this:

```
struct Filter<I: Iterator, F: fn(I.Item) -> bool> { source: I, keep: F }

implement<I: Iterator, F: fn(I.Item) -> bool> Iterator for Filter<I, F> {
    type Item = I.Item

    fn next(self: *Self) -> ?I.Item {
        while let item = self.source.next() {
            if (self.keep)(item) { return item }
        }
        return .None
    }
}
```

## Collections

### List

`List<T>` is a sequence that can grow. Its elements are next to each other in memory. Adding an element can move all of them, and pointers and slices to them then dangle.

```
struct List<T> {
    private storage: []T
    private count: usize
    private allocator: dyn Allocator
}

implement<T> List<T> {
    fn init(a: dyn Allocator = default()) -> List<T>
    fn free(self: *Self)

    fn len(self: *const Self) -> usize
    fn items(self: *Self) -> []T
    fn items(self: *const Self) -> []const T

    fn push(self: *Self, value: T)
    fn pop(self: *Self) -> ?T
    fn insert(self: *Self, index: usize, value: T)
    fn remove(self: *Self, index: usize) -> T
    fn swap_remove(self: *Self, index: usize) -> T
    fn keep_if<F: fn(T) -> bool>(self: *Self, keep: F)
    fn clear(self: *Self)
}

implement<T> Index<usize> for List<T> {
    type Element = T
    fn index(self: *Self, key: usize) -> *T
}
implement<T> IndexConst<usize> for List<T> {
    type Element = T
    fn index_const(self: *const Self, key: usize) -> *const T
}

implement<T> Iterable for List<T> {
    type Iter = SliceIter<T>
    fn iter(self: *const Self) -> SliceIter<T>
}
implement<T> IterableRef for List<T> {
    type RefIter = SliceRefIter<T>
    fn iter_ref(self: *Self) -> SliceRefIter<T>
}
implement<T> IterableConstRef for List<T> {
    type ConstRefIter = SliceConstRefIter<T>
    fn iter_const_ref(self: *const Self) -> SliceConstRefIter<T>
}
```

An index that is not less than `len` stops the program. A list uses the same iterators as a slice, which are part of the language.

`remove` keeps the order of the elements. `swap_remove` moves the last element into the gap, which is faster. `clear` removes every element and keeps the memory. `free` does not free anything that the elements refer to.

`items` has two versions. A list that can be changed gives a slice that can be changed, because `*Self` is more specific than `*const Self`.

### HashMap

`HashMap<K, V>` stores values by key. `[]` gives an option, which is `.None` if the key is missing. Assignment to `[]` adds the key or replaces its value.

```
struct HashMap<K: Hash + Equal, V> { ... }

implement<K: Hash + Equal, V> HashMap<K, V> {
    fn init(a: dyn Allocator = default()) -> HashMap<K, V>
    fn free(self: *Self)

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, key: K) -> bool
    fn get_ref(self: *Self, key: K) -> ?*V
    fn get_ref(self: *const Self, key: K) -> ?*const V

    fn get_or_add(self: *Self, key: K, value: V) -> *V
    fn remove(self: *Self, key: K) -> ?V
    fn clear(self: *Self)
}

implement<K: Hash + Equal, V> Lookup<K> for HashMap<K, V> {
    type Element = V
    fn lookup(self: *const Self, key: K) -> ?V
}
implement<K: Hash + Equal, V> Store<K> for HashMap<K, V> {
    type Element = V
    fn set(self: *Self, key: K, value: V)
}
```

`get_ref` gives a pointer to a value, so that it can be changed in place. `get_or_add` adds the key with the given value if it is missing, and gives a pointer to the value in either case:

```
var scores = HashMap<string, i32>.init()
defer scores.free()

scores["Tom"] = 3
*scores.get_or_add("Tom", 0) += 1
print(scores["Tom"] ?? 0)          // 4
```

Adding a key can move every value, and pointers to them then dangle. A key that is a `string` or a slice is not copied, so its text must stay alive as long as the key is in the map.

`for (key, value) in scores` goes through the entries. Their order is not defined.

### HashSet

`HashSet<T>` stores each value at most once. It has the functions `init`, `free`, `len`, `contains`, `add`, `remove`, and `clear`, and `T` must implement `Hash` and `Equal`.

## Memory

### Arena

An `Arena` allocates from one block of memory, and frees everything at once.

```
struct Arena {
    private memory: []u8
    private used: usize
    private backing: dyn Allocator
}

implement Arena {
    fn init(size: usize, backing: dyn Allocator = default()) -> Arena
    fn reset(self: *Self)
    fn free_all(self: *Self)
}

implement Allocator for Arena {
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)
}
```

`free_bytes` does nothing. `reset` makes the whole block available again, and `free_all` returns the block to the backing allocator. An arena does not grow: when it is full, `alloc` returns `.None`.

## Text

These functions belong to built-in types, and are in scope when `std` is imported.

```
implement string {
    fn from_utf8(bytes: []const u8) -> ?string
    fn trim(self) -> string
    fn lines(self) -> Lines
    fn split(self, separator: char) -> Split
}

implement f32 { fn parse(text: string) -> ?f32 }
implement i32 { fn parse(text: string) -> ?i32 }
```

None of these allocate. The strings that they return are parts of the original text, and dangle when it is freed. The other numeric types have `parse` too.

### StringBuilder

A `string` refers to text that is stored somewhere else. A `StringBuilder` owns its memory, and builds text piece by piece:

```
struct StringBuilder { ... }

implement StringBuilder {
    fn init(a: dyn Allocator = default()) -> StringBuilder
    fn free(self: *Self)

    fn len(self: *const Self) -> usize
    fn text(self: *const Self) -> string
    fn clear(self: *Self)
}

implement Writer for StringBuilder {
    fn write(self: *Self, text: string)
}
```

`write` adds text to the end. Because `StringBuilder` implements `Writer`, any value that implements `Display` can be written to it, including an f-string:

```
var line = StringBuilder.init()
defer line.free()

line.write("Score: ")
f"{score}, lives: {lives}".display(&line)
draw_text(line.text())
```

`len` is the length in bytes. `text` does not copy: the `string` that it returns dangles when more text is written, or when the builder is cleared or freed. `clear` removes the text and keeps the memory, so one builder can be used again in every frame.

Functions take a `string`, and not a `StringBuilder`. There is no automatic conversion between them, so `text()` shows where a reference to the builder's memory is made.

## Files

```
enum IoError {
    NotFound
    AccessDenied
    Other(i32)
}

implement Display for IoError

fn read_file(path: string, a: dyn Allocator = default()) -> Result<[]u8, IoError>
fn write_file(path: string, bytes: []const u8) -> Result<(), IoError>
```

`Other` carries the error code of the operating system. The caller frees the result of `read_file` with `free_slice`.
