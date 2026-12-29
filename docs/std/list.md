# List and Sorting

`List<T>` is a sequence that can grow. Slices, and so also the contents of a list, can be sorted in place.

```
import std.{List, print}

fn main() {
    var scores = List<i32>.init()
    defer scores.free()

    scores.push(30)
    scores.push(10)
    scores.insert(1, 20)
    print(scores.items())

    scores.items().sort()
    print(scores[0])
    print(scores.pop() ?? 0)
    print(scores.len())
}
```

```text
[30, 20, 10]
10
30
2
```

## List

The elements of a list are next to each other in memory. Adding an element can move all of them, and pointers and slices to them then dangle.

```
struct List<T> {
    private storage: []T
    private count: usize
    private allocator: dyn Allocator
}

implement<T> Free for List<T>
implement<T> List<T> {
    fn init(a: dyn Allocator = default()) -> List<T>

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

| Function | Effect |
| --- | --- |
| `List.init(a)` | creates an empty list that takes its memory from `a` |
| `free()` | frees the memory of the list, but nothing that the elements refer to |
| `len()` | the number of elements |
| `items()` | a slice of all elements |
| `list[i]` | the element at `i`, which can be assigned. Stops the program if `i` is not less than `len()` |
| `push(value)` | adds an element at the end |
| `pop()` | removes the last element and gives it, or `.None` if the list is empty |
| `insert(index, value)` | adds an element at `index`, and moves the later ones back by one. `index` can be `len()`. Stops the program if it is larger |
| `remove(index)` | removes an element and gives it, and moves the later ones forward by one. Stops the program if `index` is not less than `len()` |
| `swap_remove(index)` | the same, but moves the last element into the gap. This is faster and changes the order |
| `keep_if(keep)` | removes every element for which `keep` gives `false`. The others stay in order |
| `clear()` | removes every element, and keeps the memory for new ones |

`push`, `pop`, and `swap_remove` take the same time for a list of any length, except when `push` has to move the list to a larger block. `insert`, `remove`, and `keep_if` take longer for a longer list.

A list works in a `for` loop, and `&` gives pointers to the elements. It uses the same iterators as a slice, which are part of the language:

```
for e in enemies { total += e.health }
for &e in enemies { e.health -= 10 }
```

`items` has two versions. A list that can be changed gives a slice that can be changed, because `*Self` is more specific than `*const Self`.

## Sorting

```
implement<T: Comparable> []T {
    fn sort(self)
}
implement<T> []T {
    fn sort_by<K: Comparable, F: fn(T) -> K>(self, key: F)
}
```

`sort` puts the elements in order, from the smallest to the largest. `sort_by` orders them by a value that `key` gives for each one. Neither allocates memory. The order of elements that are equal is not defined. `key` is called many times for each element, so it should be fast.

Both are functions of slices, so a `List` is sorted through `items()`:

```
enemies.items().sort_by(e => e.health)      // lowest health first
enemies.items().sort_by(e => -e.health)     // highest health first
```
