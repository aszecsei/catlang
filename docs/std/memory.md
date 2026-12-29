# Memory

These types decide how long memory lives, and who gives it back. [Memory Management](../spec.md#memory-management) describes allocators in general, and the functions that every one has, such as `create` and `free_slice`.

| Type | Use it for |
| --- | --- |
| [`Arena`](#arena) | many values that end at the same time, if a limit for their size is known |
| [`GrowingArena`](#growingarena) | the same without a known limit, such as the data of a level |
| [`Pool`](#pool) | objects of one type that come and go, and that other code refers to |
| [`Owned`](#owned) | a result that the caller must not forget to free |

An arena is an allocator, so a pointer to it can be passed to every function that takes a `dyn Allocator`:

```
import std.{GrowingArena, List, print}

fn main() {
    var arena = GrowingArena.init()
    defer arena.free_all()

    var names = List<string>.init(&arena)
    for i in 1..=3 { names.push(f"cat {i}".to_string(&arena)) }
    print(names.items())
}  // frees the list and every name at once
```

```text
[cat 1, cat 2, cat 3]
```

## Arena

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

`create` and the other functions that cannot fail therefore stop the program when the arena is full, and `try_create` returns the failure. A copy of an `Arena` does not know what the original gives out, so code that shares one passes a pointer.

## GrowingArena

A `GrowingArena` is an arena for work whose size is not known in advance, such as reading a level or compiling a program. When its block is full, it takes another one from the backing allocator.

```
struct GrowingArena { ... }

implement GrowingArena {
    fn init(block_size: usize = 65536, backing: dyn Allocator = default()) -> GrowingArena
    fn reset(self: *Self)
    fn free_all(self: *Self)
}

implement Allocator for GrowingArena {
    fn alloc(self: *Self, size: usize, align: usize) -> ?*u8
    fn free_bytes(self: *Self, ptr: *u8, size: usize)
}
```

Values never move when the arena grows, so pointers to them stay valid. A value that is larger than `block_size` gets a block of its own size. `init` does not allocate.

`free_bytes` does nothing. `reset` makes all memory available again and keeps the blocks, so repeating the same work needs no more memory. `free_all` returns the blocks to the backing allocator, and the arena can be used again afterwards. `alloc` returns `.None` only if the backing allocator has no memory left.

## Pool

A `Pool<T>` holds objects of one type that are added and removed often, such as enemies or bullets. Other code refers to an object by a `Handle<T>`, and the pool can tell whether that object still exists.

```
struct Pool<T> { ... }
struct Handle<T> { ... }

implement<T> Free for Pool<T>
implement<T> Pool<T> {
    fn init(a: dyn Allocator = default()) -> Pool<T>

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, handle: Handle<T>) -> bool
    fn get_ref(self: *Self, handle: Handle<T>) -> ?*T
    fn get_ref(self: *const Self, handle: Handle<T>) -> ?*const T

    fn add(self: *Self, value: T) -> Handle<T>
    fn remove(self: *Self, handle: Handle<T>) -> ?T
    fn clear(self: *Self)

    fn entries(self: *Self) -> PoolEntries<T>              // pairs (Handle<T>, *T)
    fn entries(self: *const Self) -> PoolConstEntries<T>   // pairs (Handle<T>, *const T)
}

implement<T> Lookup<Handle<T>> for Pool<T> {
    type Element = T
    fn lookup(self: *const Self, key: Handle<T>) -> ?T
}
```

| Function | Effect |
| --- | --- |
| `Pool.init(a)` | creates an empty pool that takes its memory from `a` |
| `free()` | frees the memory of the pool, but nothing that the objects refer to |
| `len()` | the number of objects |
| `add(value)` | adds an object, and gives its handle |
| `contains(handle)` | whether the object still exists |
| `pool[handle]` | a copy of the object as an option, which is `.None` if it does not exist any more |
| `get_ref(handle)` | a pointer to the object, to change it in place, or `.None` |
| `remove(handle)` | removes the object and gives it, or `.None` if it does not exist any more |
| `clear()` | removes every object. The old handles do not refer to later ones |
| `entries()` | an iterator of pairs of a handle and a pointer to its object |

A handle can be stored for any length of time:

```
let target = enemies.add(enemy)

if let e = enemies.get_ref(target) {
    e.health -= 1
} else {
    find_new_target()    // the enemy was removed
}
```

A handle holds the number of a slot, and a count of how often that slot has been used. If the object is removed and its slot is used again, the counts differ, so an old handle never gives the new object. `Handle<T>` implements `Equal` and `Hash`.

A pool grows when it is full, but an object does not move while it is in the pool. A pointer from `get_ref` therefore stays valid until that object is removed, or the pool is cleared or freed.

`for e in enemies` and `for &e in enemies` go through the objects, with the iterators `PoolIter<T>`, `PoolRefIter<T>`, and `PoolConstRefIter<T>`. Their order is not defined. `entries` gives the handle of each object and a pointer to it, and the loop can remove the current object:

```
for (h, enemy) in enemies.entries() {
    if enemy.health <= 0 { _ = enemies.remove(h) }
}
```

A pool does not detect a handle that belongs to another pool of the same type.

## Owned

An `Owned<T>` holds a value that somebody has to give back, such as a list or a slice. It is an [owned struct](../spec.md#owned-structs), so the compiler checks that the program ends it exactly once, with `take` or `free`:

```
owned struct Owned<T> { ... }

implement<T> Owned<T> {
    fn init(value: T) -> Owned<T>
    fn get(self: *Self) -> *T
    fn get(self: *const Self) -> *const T
    fn take(self) -> T
}
implement<T: Free> Free for Owned<T>
```

A function that returns an `Owned` shows in its signature that the caller is responsible for the value:

```
fn read_level(path: string, a: dyn Allocator) -> Result<Owned<[]u8>, IoError> { ... }

let bytes = read_level("cave.lvl", a)?
defer a.free_slice(bytes.take())
```

| Function | Effect |
| --- | --- |
| `Owned.init(value)` | adds an owner to a value |
| `get()` | a pointer for using the value |
| `take()` | ends the `Owned`, and gives the value |
| `free()` | ends the `Owned`, and frees the value, if `T` implements [`Free`](../spec.md#freeing-values) |

An `Owned<List<Enemy>>` can be freed directly. An `Owned<[]u8>` cannot, because a slice does not know its allocator, so `take` is the way to end it.

After `take`, the value is an ordinary one, and nothing checks what happens to it. `T` cannot be an owned type, because that needs no second owner. It can be a pointer to one.
