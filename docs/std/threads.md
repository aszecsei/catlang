# Threads

`Thread` runs a closure at the same time as the rest of the program, `Mutex` protects data that several threads use, and `Condition` lets a thread wait for another one.

```
import std.{Mutex, Thread, print}

global var total = 0
global var total_lock = Mutex.init()

fn add(amount: i32) { total_lock.with(() => { total += amount }) }

fn main() {
    let first = Thread.start(() => add(1))
    let second = Thread.start(() => add(2))
    first.join()
    second.join()
    print(total)
}
```

```text
3
```

The language defines [how threads share memory](../spec.md#concurrency), and provides `Atomic<T>`. The compiler does not check that threads share data safely.

## Mutex

A `Mutex` is a lock that one thread at a time can hold. It is separate from the data that it protects, so one lock can protect several things. The program decides which lock belongs to which data.

```
struct Mutex { ... }

implement Mutex {
    fn init() -> Mutex
    fn lock(self: *Self)
    fn try_lock(self: *Self) -> bool
    fn unlock(self: *Self)
    fn with<R, F: fn() -> R>(self: *Self, body: F) -> R
}
```

`lock` waits until no other thread holds the lock. `try_lock` does not wait, and returns `false` if the lock is held.

```
scores_lock.lock()
defer scores_lock.unlock()
scores.push(10)
```

`with` holds the lock while it runs a closure, and gives the result of the closure:

```
scores_lock.with([&scores] () => { scores.push(10) })
```

It follows the ordinary rules for closures. Data that the closure changes is listed with `&`, and `return` and `?` leave only the closure.

A copy of a `Mutex` is a different lock, so threads that share a lock must use the same `Mutex`, through a global variable or a pointer.

A thread that locks a `Mutex` that it already holds waits forever. Debug builds stop the program with an error message instead. They also stop it if a thread unlocks a `Mutex` that it does not hold.

## Thread

```
struct Thread<R> { ... }

implement<R> Thread<R> {
    fn start<F: fn() -> R>(body: F, a: dyn Allocator = default(), stack_size: usize = 0) -> Thread<R>
    fn try_start<F: fn() -> R>(body: F, a: dyn Allocator = default(), stack_size: usize = 0) -> Result<Thread<R>, ThreadError>
    fn join(self) -> R
    fn detach(self)
    fn is_finished(self: *const Self) -> bool
}

struct ThreadError {}
implement Display for ThreadError

fn cpu_count() -> usize
```

`start` runs a closure on a new thread. The closure is copied into memory from the allocator, so values that it captured by copy stay valid. Anything that it captured by reference must stay valid until the thread ends. The allocator must be safe to use from several threads, as the default one is.

`join` waits for the thread to end, and gives the result of the closure:

```
let loader = Thread.start(() => load_level(path))
draw_loading_screen()
let level = loader.join()?
```

`is_finished` does not wait. After it returns `true`, `join` returns at once.

`detach` lets the thread run without anything waiting for it. A program must call either `join` or `detach` once for each thread. Otherwise the memory of the thread is never freed, and debug builds report it as a [leak](../spec.md#memory-management) at the line that started the thread.

`stack_size` is the size in bytes that the stack of the thread can grow to. A function that calls itself very often can need more than the size that the system chooses, which 0 stands for. The system rounds up a size that it does not support:

```
let parser = Thread.start(() => parse(text), default(), 64 * 1024 * 1024)
```

If the system cannot start a thread, `start` stops the program, and `try_start` returns the failure.

A closure can use a [`global thread var`](../spec.md#thread-variables), of which every thread has its own copy. When the thread ends, nothing frees what is in it.

When `main` ends, the program ends, even if other threads are still running. A thread that must finish its work, such as writing a file, has to be joined. A failed runtime check on any thread stops the whole program.

`cpu_count` gives the number of threads that the computer can run at the same time.

## Condition

A `Condition` lets a thread wait until another thread wakes it.

```
struct Condition { ... }

implement Condition {
    fn init() -> Condition
    fn wait(self: *Self, lock: *Mutex)
    fn wake_one(self: *Self)
    fn wake_all(self: *Self)
}
```

The thread that calls `wait` must hold the lock. `wait` releases the lock while it waits, and holds it again when it returns. It can return early, so it belongs in a loop that checks for the reason to wait:

```
jobs_lock.lock()
defer jobs_lock.unlock()
while jobs.len() == 0 { jobs_ready.wait(&jobs_lock) }
```

`wake_one` wakes one of the threads that wait, and `wake_all` wakes all of them. If no thread waits, both do nothing. A thread that changes the reason to wait does so while it holds the lock, and then wakes the others:

```
jobs_lock.with(() => { jobs.push(job) })
jobs_ready.wake_one()
```

Job systems are left to other libraries.
