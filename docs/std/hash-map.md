# HashMap and HashSet

`HashMap<K, V>` stores values by key, and `HashSet<T>` stores each value at most once.

```
import std.{HashMap, print}

fn main() {
    var scores = HashMap<string, i32>.init()
    defer scores.free()

    scores["Tom"] = 3
    *scores.get_or_add("Tom", 0) += 1
    *scores.get_or_add("Mia", 0) += 1

    print(scores["Tom"] ?? 0)
    print(scores["Ben"] ?? 0)
    print(scores.len())
}
```

```text
4
0
2
```

A key needs `Hash` and `Equal`. For a struct or an enum, the compiler can [write both](../spec.md#automatic-implementations). Floating-point numbers have no `Hash`, but [`OrderedFloat`](math.md#orderedfloat) does.

## HashMap

```
struct HashMap<K: Hash + Equal, V> { ... }

implement<K: Hash + Equal, V> Free for HashMap<K, V>
implement<K: Hash + Equal, V> HashMap<K, V> {
    fn init(a: dyn Allocator = default()) -> HashMap<K, V>

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, key: K) -> bool
    fn get_ref(self: *Self, key: K) -> ?*V
    fn get_ref(self: *const Self, key: K) -> ?*const V

    fn get_or_add(self: *Self, key: K, value: V) -> *V
    fn reserve(self: *Self, count: usize)
    fn remove(self: *Self, key: K) -> ?V
    fn clear(self: *Self)

    fn entries(self: *Self) -> MapEntries<K, V>              // pairs (K, *V)
    fn entries(self: *const Self) -> MapConstEntries<K, V>   // pairs (K, *const V)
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

| Function | Effect |
| --- | --- |
| `HashMap.init(a)` | creates an empty map that takes its memory from `a` |
| `free()` | frees the memory of the map, but nothing that the keys and values refer to |
| `len()` | the number of keys |
| `map[key]` | a copy of the value as an option, which is `.None` if the key is missing |
| `map[key] = value` | adds the key, or replaces its value |
| `contains(key)` | whether the map has the key |
| `get_ref(key)` | a pointer to the value, to change it in place, or `.None` if the key is missing |
| `get_or_add(key, value)` | adds the key with `value` if it is missing, and gives a pointer to the value in either case |
| `reserve(count)` | makes space for this many more keys, which makes adding them faster |
| `remove(key)` | removes the key and gives its value, or `.None` if it was missing |
| `clear()` | removes every key, and keeps the memory for new ones |
| `entries()` | an iterator of pairs of a key and a pointer to its value |

`map[key] += 1` is a compile error, because the value can be missing. `get_or_add` is the usual replacement, as in the example above.

Adding a key can move every value, and pointers to them then dangle. A key that is a `string` or a slice is not copied, so its text must stay alive as long as the key is in the map.

`for (key, value) in scores` goes through copies of the entries, with the iterator `MapIter<K, V>`. `entries` gives a pointer to each value instead, so that the loop can change it. The order is not defined.

```
for (name, score) in scores.entries() { *score += 10 }
```

[`collect`](iterators.md#collections) builds a map from an iterator of pairs `(K, V)`.

## HashSet

```
struct HashSet<T: Hash + Equal> { ... }

implement<T: Hash + Equal> Free for HashSet<T>
implement<T: Hash + Equal> HashSet<T> {
    fn init(a: dyn Allocator = default()) -> HashSet<T>

    fn len(self: *const Self) -> usize
    fn contains(self: *const Self, value: T) -> bool
    fn add(self: *Self, value: T)
    fn remove(self: *Self, value: T) -> bool
    fn clear(self: *Self)
}
```

| Function | Effect |
| --- | --- |
| `HashSet.init(a)` | creates an empty set that takes its memory from `a` |
| `free()` | frees the memory of the set, but nothing that the values refer to |
| `len()` | the number of values |
| `contains(value)` | whether the set has the value |
| `add(value)` | adds the value, or does nothing if the set has it already |
| `remove(value)` | removes the value, and gives `true` if the set had it |
| `clear()` | removes every value, and keeps the memory for new ones |

`for value in set` goes through copies of the values, with the iterator `SetIter<T>`. The order is not defined.

[`collect`](iterators.md#collections) builds a set from an iterator of values.
