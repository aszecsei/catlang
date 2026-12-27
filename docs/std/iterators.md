# Iterators

`std` adds functions such as `filter`, `map`, and `to_list` to every type that implements [`Iterator`](../spec.md#iterators). They are in scope in every module that imports from `std`.

```
import std.{print}

struct Enemy { name: string, health: i32 }

fn main() {
    let enemies = [
        Enemy { name: "Rat", health: 4 },
        Enemy { name: "Dog", health: 0 },
        Enemy { name: "Owl", health: 9 }
    ]

    let alive = enemies.iter().filter(e => e.health > 0)
    for (i, e) in alive.enumerate() { print(f"{i}: {e.name}") }

    print(alive.fold(0, (sum, e) => sum + e.health))
}
```

```text
0: Rat
1: Owl
13
```

The loop does not use up `alive`, because it goes through a copy of the iterator.

## All functions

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
    fn min_by<K: Comparable, F: fn(I.Item) -> K>(self, key: F) -> ?I.Item
    fn max_by<K: Comparable, F: fn(I.Item) -> K>(self, key: F) -> ?I.Item
    fn to_list(self, a: dyn Allocator = default()) -> List<I.Item>
}
```

Only `to_list` allocates.

## Functions that return an iterator

These do no work until an element is requested, so a chain of them goes through the elements once.

| Function | Elements of the result |
| --- | --- |
| `filter(keep)` | the elements for which `keep` gives `true` |
| `map(change)` | what `change` gives for each element |
| `enumerate()` | pairs of an index, which starts at 0, and an element |
| `zip(other)` | pairs of an element from each iterator, until one of the two ends |
| `take(count)` | the first `count` elements, or all of them if there are fewer |
| `skip(count)` | the elements after the first `count`, or none if there are fewer |

## Functions that give a value

These run the iterator to its end, or until the result is known.

| Function | Result |
| --- | --- |
| `fold(start, combine)` | `start`, combined with each element in turn. With no elements, it is `start` |
| `for_each(action)` | nothing; it calls `action` with each element |
| `find(matches)` | the first element for which `matches` gives `true`, or `.None` |
| `any(matches)` | whether `matches` gives `true` for at least one element. With no elements, it is `false` |
| `all(matches)` | whether `matches` gives `true` for every element. With no elements, it is `true` |
| `count()` | the number of elements |
| `min_by(key)` | the element with the smallest `key`, or `.None` if there are no elements |
| `max_by(key)` | the element with the largest `key`, or `.None` if there are no elements |
| `to_list(a)` | a [`List`](list.md#list) with every element. The caller frees it |

If several elements have the same smallest or largest key, `min_by` and `max_by` give the first one:

```
let nearest = enemies.iter().min_by(e => distance(e, player))
```

A closure that changes a variable has to [list it with `&`](../spec.md#capture-mode):

```
var total = 0
enemies.iter().for_each([&total] e => { total += e.health })
```

## The types behind them

Each function that returns an iterator gives a struct that holds the original one: `Filter`, `Map`, `Enumerate`, `Zip`, `Take`, or `Skip`. A program names them only to store such an iterator in a field. For example, `filter` is implemented like this:

```
struct Filter<I: Iterator, F: fn(I.Item) -> bool> { private source: I, private keep: F }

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
