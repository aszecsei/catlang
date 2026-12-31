# RFC 0010: Thread Variables

**Status:** Implemented

`global thread var` declares a global variable of which every thread has its own copy:

```catlang
private global thread var current: ?*Worker = .None

fn run_worker(worker: *Worker) {
    current = worker  // changes only the copy of this thread
    while let job = worker.next() { job.run() }
}
```

This RFC answers [issue 174](https://github.com/aszecsei/catlang/issues/174).

## Problem

All threads share a `global var`. Code that any thread can call therefore cannot remember anything about the current thread, unless every caller passes it along.

A job system needs this. Each of its threads has a queue of its own, and a job that starts more jobs has to find the queue of the thread that it runs on:

```
jobs.parallel_for(0..rows, y => {
    jobs.parallel_for(0..columns, x => { draw(x, y) })  // on which thread is this?
})
```

There are two ways to do this today:

- **Each closure receives the worker.** This is easy to get wrong. If the inner closure uses the worker that it captured from the outer one, two threads change the same queue, and nothing reports it.
- **The program asks the system for the number of the thread**, and searches for it in a list of workers. This needs an `extern` function for each platform, and a search on every call.

With a variable for each thread, the function that runs a worker stores a pointer to it once, and every function that the thread calls can find it. The worker can also contain a random number generator, an arena, and counters. The program owns the workers, so it can free them and add up their counters after the threads have ended.

The second use is a small value that a thread can compute when it first needs it, such as [its number](#the-number-of-a-thread). This works without any help from the code that started the thread.

This RFC does not solve a third case: a library that wants to allocate memory for each thread, without the threads knowing about it. Nothing would free this memory [when a thread ends](#the-end-of-a-thread).

## Proposal

### Meaning

A `global thread var` is a [global variable](../spec.md#global-variables) that can change, with one difference: each thread has its own copy. A name always refers to the copy of the thread that runs the code.

```catlang
global thread var draw_calls = 0

fn main() {
    draw_calls = 5
    let thread = Thread.start(() => {
        draw_calls += 1
        draw_calls
    })
    print(f"{thread.join()} {draw_calls}")  // 1 5
}
```

- The starting value is computed during compilation. The copy of every thread starts with it, including the one of the thread that runs `main`. A new thread does not take over the value of the thread that started it.
- This also applies to threads that a C library starts.
- A closure does not capture the variable, as with every global variable. It uses the copy of the thread that runs it. To pass on a value, a program copies it into a local variable first.

Everything else follows the rules for `global var`. The declaration can be `private`, can have a type or a [pattern](../spec.md#destructuring), and can use `@only`. The variable can have an [owned type](../spec.md#owned-structs), and its value is then not tracked. It cannot be read or changed during compilation, and its name is an error as a [constant in a pattern](../spec.md#constants-in-patterns).

There is no `global thread let`. A value that never changes can be shared, so `let` is enough.

### Addresses

`&current` is the address of the copy of the current thread. Another thread can use this address, under the [usual rules for shared memory](../spec.md#concurrency). It dangles when the thread that it belongs to ends, and debug builds do not detect that, because the memory is not from the heap.

The address is different in each thread, so nothing can use it during compilation. The evaluation stops at the place that needs the address, even if the result would not contain it. This applies to every form that refers to the variable or a part of it: `&x`, `&x.field`, `x[..]`, and a call of a method that takes `self` as a pointer.

```catlang
global var score = 0
global thread var draw_calls = 0
global thread var buffer: [64]u8 = uninit

global thread var a = &score            // allowed: the pointers of all threads refer to the same `score`
let b = &draw_calls                     // error
global thread var c = &draw_calls       // error, also from one `global thread var` to another
global thread var d: []u8 = buffer[..]  // error
let e = &draw_calls == &draw_calls      // error
```

The declaration of `c` could mean that each thread starts with the address of its own `draw_calls`. C cannot express this, so code would have to run at the start of each thread, also of the ones that a C library starts. A function can assign the address instead.

```text
error: this value cannot be computed during compilation: each thread has its own `draw_calls`, so its address is not known
```

### Starting values

The starting value is computed once, and every thread receives a copy of the result. Two kinds of values must not be copied like this. Both rules are about the computed value, so they also apply to what a function returns. They look into every part that has a value: fields, elements, and the contents of options, results, enums, and type joins.

#### Owned values

The starting value must not contain an owned value. Otherwise each thread would own the same one, and it would be freed several times:

```catlang
global thread var music: ?Sound = .None                   // allowed: there is no `Sound` yet
global thread var click: ?Sound = .Some(Sound { id: 1 })  // error: every thread would own the same `Sound`
```

A `global var` can start with an owned value, because there is only one copy.

#### Memory that can change

A starting value can refer to memory that has no name, such as the array behind a slice, or a local variable of a function that ran during compilation. This memory exists once, so the copies of all threads refer to it. If the program can change it, the variable looks separate for each thread, although its contents are shared. This is an error:

```catlang
global thread var primes: []const i32 = [2, 3, 5]   // allowed: nothing can change the array
global thread var counts: [3]i32 = [0, 0, 0]        // allowed: each thread has its own array
global thread var shared: []i32 = [0, 0, 0]         // error: all threads would change the same array
global thread var rows: []const []i32 = [[0], [0]]  // error: the inner arrays can change
global thread var bytes: []u8 = []                  // allowed: there is no memory to share
```

Precisely, the compiler follows every pointer, slice, and `dyn` value in the starting value, including the values that a closure captured. It also follows the ones that are `const`, because what they lead to can contain others that are not. A `dyn fn` is [always `const`](../spec.md#function-types), so only a reference in its captures can be a problem. It is an error if a pointer, a slice, or a `dyn` value without `const` leads to memory that does not belong to a `global var`. Two cases end the search:

- **Memory of a `global var`.** `&score` names what is shared, so it is allowed.
- **Memory without any bytes**, such as an empty slice or a `[]()`.

A fixed global variable does not make sharing visible, because its name suggests that nothing changes. The following is therefore an error too. The program can declare the array itself as a `global var`, and refer to that:

```catlang
let SHARED: []i32 = [0, 0, 0]
global thread var mine = SHARED  // error

global var numbers = [0, 0, 0]
global thread var ours: []i32 = numbers[..]  // allowed
```

The message names the way to the memory, and suggests an array only if the starting value is an array literal:

```text
error: all threads would change the same array through `shared`. Write `[3]i32` to give each thread its own
error: all threads would change the same memory through `mine`. Refer to a `global var` if this is intended
```

For a pattern, as in `global thread var (a, b) = make()`, both rules apply to the value of each variable. A slice in `b` that refers to the array in `a` is an error, because it would not refer to the copy of the thread.

### The end of a thread

When a thread ends, its copies are gone. No code runs for them, so a `List` or an owned value in a `global thread var` is not freed. This matches `global var`, and the rule that [the compiler never calls `free`](../spec.md#freeing-values) unless the program asks for it. But a program can start many threads, so the same mistake can leak more memory. Debug builds report memory from the heap as a leak when the program ends.

The documentation should therefore recommend that the function of the thread owns the value, and that the variable only refers to it:

```catlang
private global thread var scratch: ?*Arena = .None

fn load_in_background(path: string) {
    var arena = Arena.init(1024 * 1024)
    defer arena.free_all()
    scratch = &arena
    defer scratch = .None
    load_level(path)  // everything that it calls can use `scratch`
}
```

This also keeps the variable small, and the compiler still checks an owned value in the local variable.

The price is that each thread has to be prepared. If `scratch` belongs to a library, the library needs a function that does this and then runs a closure, and a thread that does not call it finds `.None`. A thread that a C library starts can only do this inside of each callback.

### Platforms without threads

On a platform with [`system = false`](../packages.md#platforms-without-an-operating-system), the runtime already assumes that there is only one thread. A `global thread var` is an ordinary global variable there, so a library with one works everywhere. An interrupt or a second processor core then uses the same copy as the rest of the program, as with a `global var`. The rules above stay the same, so that code that compiles for one platform does not fail on another because of them.

### Annotations

`@section` on a `global thread var` is an error. The variable has no single place in memory, but one for each thread, and the system decides where. A type with `@align` works as in any other variable.

### Tests

[Each test runs in its own process](../packages.md#tests), so no test sees the copies of another one. `@setup` runs on the same thread as the test, and changes only the copy of that thread. Threads that the test starts begin with the starting value.

### Syntax

One rule of the [grammar](../grammar.md#declarations) changes:

```ebnf
global = 'global' 'thread'? 'var' binding (':' type)? '=' expr
       / 'let' binding (':' type)? '=' expr
```

`thread` has a meaning only between `global` and `var`. It is an ordinary name everywhere else, like `bits`, so `let thread = Thread.start(...)` keeps working. Only `var` can follow `global` today, so every program keeps its meaning.

Like a `global var`, a `global thread var` can only be declared outside of functions. The parser also recognizes it inside of them, and `global thread let`, but only to report them:

```text
error: a `global thread var` must be outside of functions. Move it to the module, with `private` if only this file needs it
error: `global thread let` is not possible. A fixed variable never changes, so all threads can share it. Write `let`
```

A capture list cannot name a global variable. Today, `[&current]` gives the message that there is no local variable `current`. For a `global thread var`, the message has to explain more, because the program may want the copy of the thread that creates the closure:

```text
error: a closure does not capture `current`, but uses the copy of the thread that runs it. To pass on this copy, store it in a local variable first
```

### In C

The variable becomes a `static _Thread_local` variable. The runtime already uses these through the macro `CAT_EACH_THREAD`, which is empty on platforms without an operating system. C also forbids the address of such a variable in a starting value.

`uninit` means the same as for a `global var`. A large array that starts with it, or with zeros, needs no space in the file of the program.

### The number of a thread

This RFC does not add `current_thread_id()`. It is a new function in `std`, so it only needs an issue. With `global thread var`, it needs no code for each platform either:

```catlang
private global var last_id = Atomic<u64>.init(0)
private global thread var id: u64 = 0

fn current_thread_id() -> u64 {
    if id == 0 { id = last_id.add(1, .Relaxed) + 1 }
    id
}
```

### Changes to the specification

Besides a section about `global thread var`, these parts have to change:

- [Compile-time evaluation](../spec.md#compile-time-evaluation) says that the address of a changing global variable is known.
- [Temporary storage](../spec.md#temporary-storage) has a new place where it is an error.
- [Annotations](../spec.md#annotations) allows `@section` for every global variable.
- [Constants in patterns](../spec.md#constants-in-patterns) names only `global var` as an error.

## Costs

- **There is a second kind of global variable.** `global` marks state that a function uses without receiving it, and that is also true here. But the word can sound as if all threads shared the variable, so a reader has to notice `thread`.
- **A dependency is hidden.** The signature of a function does not show that its result depends on the thread. A closure that moves to another thread can behave differently, without a message.
- **Equal starting values can surprise.** With `global thread var rng = Random.from_seed(1)`, every thread gets the same random numbers. A thread has to choose its own seed when it starts.
- **Each thread needs the memory.** A large array in a `global thread var` exists once for each thread, also for those that never use it. On Linux, the C library takes this memory from the stack of the thread. A large variable can therefore break a thread with a small stack, even one that a C library starts and that never uses the variable. Variables that the program does not use take no memory.
- **Access can be slower.** The program has to find the memory of the current thread first. Code in a tight loop can keep a pointer in a local variable. On macOS, the first access on a thread allocates memory, which is not suitable for a callback that must finish in time, such as one that plays sound.
- **There are more errors for starting values.** The compiler has to follow all pointers in the computed value, which can also form a circle. A program rarely meets these errors, but they need an explanation.
- **Fibers are dangerous.** If a C library pauses a function and continues it on another thread, the function can keep using the copy of the old thread. Clang does this in release builds for Windows and macOS: it looks up the address once, and keeps it across the call that pauses. A debug build can hide the mistake. A program with such fibers must not use a `global thread var` in a function that can be paused. Coroutines are [not part of the language](../spec.md#coroutines), but if they are added, they need a rule for this.

## Alternatives

- **Changing nothing.** Passing the worker to every function works, and shows the dependency. But closures can capture the wrong worker, and a library cannot change the signatures of the code between its functions.
- **Only `current_thread_id()`.** This is a smaller change, and removes the code for each platform. The program would still have to search for the data of the thread on every call, and protect the list of threads with a lock.
- **An annotation, as in `@thread_local global var`.** The specification says that an annotation does [not change what the users of a declaration need to know](../spec.md#annotations). This one would.
- **`thread var`, without `global`.** It is shorter. But the [rationale](../spec.md#permitting-error-prone-constructs) promises that a search for `global` finds every global variable that can change, and this would no longer be true. A search for `thread` also finds much else.
- **`thread_local var`.** The word is known from C and C++, and is easy to search for. But a search for `global` would still miss it.
- **A type `ThreadLocal<T>` in `std`.** The language would not change. But each access would need a call and a search, or a function of the system, and the value would have to be allocated for each thread.
- **Disallowing owned types completely.** One rule would be simpler than looking at the value. But `?Sound = .None` is safe, and works for a `global var` too.
- **Rejecting every `[]T` and `*T` without `const` in the type.** The compiler would not have to follow pointers. But `?*Worker = .None` and `[]u8 = []` would be errors, and these are the most useful ones.
- **Freeing the values when a thread ends, as in C++ and Rust.** This would solve the third case of the [problem](#problem), also for threads that a C library starts. But code would run that the program does not show, in an order that is hard to know, and one value could use another one that is gone already. A function in `std` that runs a closure when the current thread ends could do the same visibly. It can be added later, and does not change this proposal.
- **An error on platforms without threads.** It would be stricter, but every library with a `global thread var` would need a second version with `@only`, which does the same with a `global var`.
- **Allowing starting values that share an array.** The compiler would need no check, but the mistake would be a data race that nothing reports.

## Open questions

None.
