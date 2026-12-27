# Random Numbers

`Random` gives numbers for games, which are the same for the same seed. `SecureRandom` gives numbers that nobody can predict.

```
import std.{Random, print}

fn main() {
    var rng = Random.from_seed(7)
    var again = Random.from_seed(7)
    print(rng.range(1..=6) == again.range(1..=6))
}
```

```text
true
```

## Random

A `Random` is an ordinary value, and there is no hidden global one:

```
var rng = Random.from_seed(level_seed)

let damage = rng.range(5..=10)
if rng.chance(0.1) { spawn_bonus() }
if let enemy = rng.pick(enemies.items()) { taunt(enemy) }
```

| Function | Result |
| --- | --- |
| `Random.from_seed(seed)` | a generator that always gives the same numbers for the same seed |
| `Random.from_system()` | a generator that starts differently each time |
| `rng.range(values)` | an integer from a range |
| `rng.float()` | an `f32` that is at least 0 and less than 1 |
| `rng.chance(p)` | `true` with the probability `p` |
| `rng.pick(items)` | a copy of one element, or `.None` if there are no elements |
| `rng.shuffle(items)` | nothing; it changes the order of the elements |
| `rng.fill(bytes)` | nothing; it replaces every byte with a random one |

`range` works for every type that implements the interface `RandomNumber`, which are the integers. A range without any numbers, such as `5..5`, stops the program.

The numbers for a seed are the same on every platform and in every version of the library, so replays and generated levels stay the same. The algorithm, xoshiro256**, therefore cannot change. A better one would need a new name.

A copy of a `Random` gives the same numbers as the original, so a function that uses one takes a `*Random`.

`Random` is not suitable for passwords, keys, or anything else that must not be guessed. [`SecureRandom`](#secure-random-numbers) is for that.

### Other generators

A generator only has to provide random bits. Every type that does so has the functions above, except for `from_seed` and `from_system`:

```
interface RandomSource {
    fn next_bits(self: *Self) -> u64
}

implement<R: RandomSource> R {
    fn range<T: RandomNumber>(self: *Self, values: Range<T>) -> T
    fn float(self: *Self) -> f32
    fn chance(self: *Self, p: f32) -> bool
    fn pick<T>(self: *Self, items: []const T) -> ?T
    fn shuffle<T>(self: *Self, items: []T)
    fn fill(self: *Self, bytes: []u8)
}

implement RandomSource for Random

interface RandomNumber {
    fn between<R: RandomSource>(rng: *R, low: Self, high: Self, includes_end: bool) -> Self
}
```

All 64 bits of `next_bits` must be random. `fill` replaces every byte of a slice with a random one. Each result of `next_bits` gives eight bytes, starting with the lowest, so that the bytes for a seed are the same on every platform.

A game can add its own generator, such as one that gives the same numbers as another engine. A function that should work with every generator has a type parameter:

```
fn deal<R: RandomSource>(rng: *R, deck: *List<Card>) { rng.shuffle(deck.items()) }
```

## Secure random numbers

The module `std.crypto` contains a generator whose numbers nobody can predict, for keys, passwords, invitation codes, or a fair card game:

```
struct SecureRandom {}

implement RandomSource for SecureRandom
```

It is a [`RandomSource`](#other-generators), so it has the same functions as `Random`:

```
import std.crypto.{SecureRandom}

var secure = SecureRandom {}

var token: [16]u8 = default()
secure.fill(token[..])

let digit = secure.range(0..10)
secure.shuffle(deck.items())
```

The numbers come from the operating system, so `SecureRandom` has no seed and stores nothing. A copy of it does not repeat the numbers of the original.

If the operating system cannot provide secure numbers, the program stops. It never continues with numbers that could be guessed.

`SecureRandom` is slower than `Random`, and its numbers cannot be repeated for a replay. A game therefore uses `Random` for everything that does not have to be secret.
