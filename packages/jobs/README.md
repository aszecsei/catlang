# jobs

Runs many small jobs on all processors, written in CatLang. Each thread has a queue of its own, and steals from the others when it has nothing to do.

```
import jobs.{JobSystem}
import std.{print}

fn main() {
    let system = JobSystem.init()
    defer system.free()
    let jobs = &system

    var squares: [1000]usize = uninit
    jobs.parallel_for(0..1000, [&squares] i => { squares[i] = i * i })
    print(squares[999])

    let (first, second) = jobs.join(() => squares[1], () => squares[2])
    print(first + second)

    jobs.scope(s => {
        for i in 0..3 { s.spawn(() => print(f"job {i}")) }
    })
    print("all jobs are finished")
}
```

The three jobs can print in any order, but always before the last line.

| Function | Effect |
| --- | --- |
| `JobSystem.init(threads, a, stack_size)` | starts the threads. `threads` includes the one that calls the job system. Without it, there is one for each processor. `stack_size` is for the new threads, in bytes |
| `jobs.parallel_for(range, body)` | calls `body` for every number in the range |
| `jobs.parallel_for(range, grain, body)` | the same, but a thread takes at most `grain` numbers at once |
| `jobs.join(first, second)` | runs two closures, and gives both results |
| `jobs.scope(body)` | calls `body` with a `Scope`, and gives its result when all jobs in the scope are finished |
| `scope.spawn(body)` | adds a job to the scope. Jobs can add more jobs |
| `jobs.wait_for(event)` | returns after `jobs.signal(event)`, and runs other jobs until then |
| `jobs.signal(event)` | reports that an `Event` has happened, once. Any thread can do this |
| `jobs.free()` | ends the threads |

- Every function returns only when its jobs are finished, so closures can capture local variables by reference.
- Jobs can call all of these functions too. While a thread waits, it runs other jobs.
- **A job must not hold a `Mutex` while it calls the job system.** The thread can run another job that locks the same `Mutex`, and then waits forever.
- **Jobs should not wait for each other**, except through these functions. With too few threads, the other job may never start.
- **A job that calls `wait_for` can get stuck below another one.** While it waits, its thread runs other jobs on top of it, and it cannot go on before they end. If one of them needs a result of the job below, both wait forever. This cannot happen if the jobs that signal events never wait themselves. A program with longer chains has to find such a circle, and then compute the result a second time.
- **Use one job system for the whole program.** A thread from outside waits until no other one uses the job system, so two systems whose jobs call each other can wait forever.
- If several threads from outside use one job system, they take turns.
- `parallel_for` and `join` allocate no memory. `spawn` allocates memory for its closure, and any thread can free it. The allocator of the job system therefore has to be safe for several threads.

`LockedAllocator` makes any allocator safe for several threads. This lets jobs put their results in one arena:

```
var arena = GrowingArena.init()
defer arena.free_all()
var locked = LockedAllocator.init(&arena)
let jobs = JobSystem.init(4, &locked)
defer jobs.free()
```

`PieceAllocator` is for many threads that need many small pieces of memory. Each thread cuts them from a block of its own, so the threads do not wait for each other. All blocks stay until the allocator is freed.

## Speed

A program in `catlang-experiments` measured a picture of the Mandelbrot set, and the cost of a job. These are the results on one computer with 32 logical processors and Windows, before the package was copied into this repository:

| Threads | Picture | Speedup | `join` | `spawn` | Loop with one number for each thread |
| --- | --- | --- | --- | --- | --- |
| 1 | 230.7 ms | 1.0 | 10 ns | 27 ns | 0.2 µs |
| 2 | 116.0 ms | 2.0 | 5 ns | 142 ns | 3.4 µs |
| 4 | 58.2 ms | 3.9 | 2 ns | 230 ns | 5.2 µs |
| 8 | 29.9 ms | 7.6 | 1 ns | 543 ns | 15.5 µs |
| 16 | 15.9 ms | 14.4 | 1 ns | 611 ns | 30.2 µs |
| 32 | 9.6 ms | 24.0 | 7 ns | 561 ns | 18.2 µs |

The times of `join` and `spawn` are the whole time divided by the number of calls, so several threads share it. The threads sleep before the last measurement, so it includes waking them.

## How it works

- `src/deque.cat` is the queue: a Chase-Lev deque without a lock. Its owner takes the newest job, and thieves take the oldest, which is usually the largest. If the queue is full, a new job runs at once.
- `parallel_for` halves its range with `join` until the parts are small enough. A job of `join` is in the variables of the function that waits for it.
- `src/latch.cat` counts unfinished jobs. It also remembers whether a thread sleeps until they are finished, so that most jobs wake nobody.
- `src/pool.cat` has the threads. One that finds no job looks a few more times, and then sleeps with a `Condition`.
- Each thread knows its worker from a `global thread var`.

## Tests

The tests run with 1, 2, 4, and 16 threads, also on a computer with fewer processors. A wrong memory order may show up only sometimes, or only on another kind of processor. CI runs them on Windows and Linux with x86-64, and on macOS with ARM.
