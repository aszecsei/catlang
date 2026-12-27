# Time

`Instant` and `Duration` measure time, `sleep` waits, and `unix_time` gives the time of the clock.

```
struct Instant { ... }
struct Duration { ... }

implement Instant { fn now() -> Instant }
implement Sub<Instant> for Instant {
    type Result = Duration
    fn sub(self, other: Instant) -> Duration
}

implement Duration {
    fn from_seconds(seconds: f32) -> Duration
    fn seconds(self) -> f32
}
implement Equal for Duration
implement Comparable for Duration
implement Add<Duration> for Duration {
    type Result = Duration
    fn add(self, other: Duration) -> Duration
}
implement Sub<Duration> for Duration {
    type Result = Duration
    fn sub(self, other: Duration) -> Duration
}

fn sleep(duration: Duration)
fn unix_time() -> i64
```

An `Instant` is for measuring time. It never goes backwards, even if the clock of the computer is changed:

```
var last = Instant.now()
while running {
    let now = Instant.now()
    let dt = (now - last).seconds()
    last = now
    update(dt)
}
```

`Duration` is a separate type, so `sleep(500)` is a compile error, and a reader does not have to know whether a number is in seconds or milliseconds. For the same reason, it cannot be displayed. A program displays `duration.seconds()`.

`Instant.now()` gives the current time, and one `Instant` minus another gives a `Duration`. A `Duration` is made by a subtraction or by `Duration.from_seconds`. Two of them can be added, subtracted, and compared. `sleep` stops the current thread for at least about this time.

`unix_time` gives the number of seconds since the start of 1970 (UTC), from the clock of the computer. Calendars and time zones are left to other libraries.
