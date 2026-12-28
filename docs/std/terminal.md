# Terminal

The module `std.terminal` is for programs that react to single keys and draw on the whole screen of a terminal, such as a menu, an editor, or a game without a window. The programs [`snake`](https://github.com/aszecsei/catlang/blob/main/examples/snake/src/main.cat), [`paint`](https://github.com/aszecsei/catlang/blob/main/examples/paint/src/main.cat), and [`prompt`](https://github.com/aszecsei/catlang/blob/main/examples/prompt/src/main.cat) use it.

## Opening the terminal

```
struct Terminal { ... }

enum TerminalError<E> {
    NotOpened(IoError)
    Failed(E)  // the closure failed
}

implement<E: Display> Display for TerminalError<E>

implement Terminal {
    fn with<R, E, F: fn(*Terminal) -> Result<R, E>>(body: F) -> Result<R, TerminalError<E>>
    fn open() -> Result<Terminal, IoError>
    fn close(self: *Self)
}
```

While a terminal is open, its settings are different: each key arrives at once, and does not appear on the screen. `with` opens the terminal, runs a closure, and restores the settings afterwards:

```
Terminal.with(terminal => {
    while let event = terminal.read_key()? { menu.handle(event) }
})?
```

If the closure succeeds, `with` gives its value. A `TerminalError` shows whether the terminal could not be opened or the closure failed, even if both errors are an `IoError`. A single `?` passes on both. If nothing in the closure can fail, `NotOpened` is the only possible error. The text of a `TerminalError` is the text of the error in it. As in every closure, `return` and `?` inside it leave only the closure.

`open` and `close` do the same in two steps, for a program that keeps the terminal in a variable or a struct, or that returns from the function while the terminal is open:

```
var terminal = Terminal.open()?
defer terminal.close()
```

- Opening fails with `IoError.NotATerminal` if the input or the output is not a terminal, for example because it is a file.
- Only one `Terminal` can be open at a time. Opening a second one is a bug, and stops the program.
- Ctrl+C still ends the program. Other combinations, such as Ctrl+Z, are ordinary keys.

The settings belong to the terminal and not to the program, so they would stay changed after the program has ended. The same is true of the style, the cursor, and the text that was on the screen before. `close` restores all of them. The library also does so when the program ends without `close`, such as after a failed check or Ctrl+C. It cannot do so if the system ends the program by force.

## Reading keys

```
struct KeyEvent {
    key: Key
    ctrl: bool = false, alt: bool = false, shift: bool = false, super: bool = false
    kind: KeyKind = .Pressed
}

enum Key {
    Char(char)
    Enter, Escape, Backspace, Tab
    Up, Down, Left, Right
    Home, End, PageUp, PageDown, Insert, Delete
    Function(u8)  // F1 is Function(1)
}

enum KeyKind { Pressed, Repeated, Released }

implement Equal for KeyEvent
implement Equal for Key
implement Equal for KeyKind

implement Terminal {
    fn read_key(self: *Self) -> Result<?KeyEvent, IoError>
    fn try_read_key(self: *Self) -> Result<?KeyEvent, IoError>
    fn report_releases(self: *Self) -> bool
}
```

`read_key` waits for the next key. As in `read_line` and `read_char`, `.None` is the end of the input. A program that does not need Ctrl, Alt, and Shift looks only at the key:

```
while let event = terminal.read_key()? {
    match event.key {
        case .Up => { selected -= 1 }
        case .Down => { selected += 1 }
        case .Enter => { break }
        default => {}
    }
}
```

A pattern names only the fields that matter:

```
match event {
    case KeyEvent { key: .Char('s'), ctrl: true } => { save() }
    case KeyEvent { key: .Left, ctrl: true } => { previous_word() }
    case KeyEvent { key: .Left } => { previous_character() }
    case KeyEvent { key: .Char(c), ctrl: false, alt: false, super: false } => { insert(c) }
    default => {}
}
```

`try_read_key` does not wait, and `.None` means that no key is waiting. A game can handle every key that has arrived, and then continue:

```
while let event = terminal.try_read_key()? { snake.turn(event.key) }
```

At the end of the input, `try_read_key` fails with `IoError.InputEnded`. A game whose terminal was closed therefore stops, instead of running forever without a player.

### Characters

Without Ctrl, Alt, and Super, a `Char` is the character that the user typed. Shift is part of it, so Shift+A is `Char('A')`, and `shift` is `false`.

With one of these keys, a `Char` is the character that the key has without Shift, and `shift` tells whether Shift was held. Ctrl+S is `Char('s')` with `ctrl`, and Ctrl+Shift+S also has `shift`.

`super` is the Windows key, or the Command key of a Mac. The keys of a number pad are the same as the other keys with their meaning.

### What terminals report

Many terminals cannot report every combination. The library uses the [keyboard protocol of kitty](https://sw.kovidgoyal.net/kitty/keyboard-protocol/) in a terminal that supports it, without any work in the program. In other terminals, some information is missing:

- Some combinations arrive as a different key. Ctrl+I is Tab, and Ctrl+M is Enter.
- Some keys that are held are not reported. Ctrl+Shift+S is often just Ctrl+S, and Super is usually missing.

A program that should work in every terminal therefore offers another key for such a combination. Keys that the library does not know are left out.

### Released keys

While a key is held, a terminal reports it again and again. Unless a program asks for more, every event has the kind `.Pressed`, and nothing reports that the key was released. This is the same in every terminal, so a program can ignore `kind`.

`report_releases` asks for it. If the terminal can do it, the result is `true`, and from then on until the terminal is closed, `kind` tells whether a key was pressed, is still held, or was released. Otherwise the result is `false`, and nothing changes. A game can then use other controls:

```
let has_releases = terminal.report_releases()

while let event = terminal.try_read_key()? {
    match event {
        case KeyEvent { key: .Right, kind: .Released } => { player.speed = 0.0 }
        case KeyEvent { key: .Right } if has_releases => { player.speed = 1.0 }
        case KeyEvent { key: .Right } => { player.step_right() }
        default => {}
    }
}
```

If the user changes to another window while a key is held, its release might never arrive.

## Other events

```
enum TerminalEvent { Key(KeyEvent), Mouse(MouseEvent), Paste(string), Resized }

implement Terminal {
    fn read_event(self: *Self) -> Result<?TerminalEvent, IoError>
    fn try_read_event(self: *Self) -> Result<?TerminalEvent, IoError>
}
```

These functions are like `read_key` and `try_read_key`, but they also report what is not a key. [`Mouse`](#the-mouse) and [`Paste`](#pasted-text) arrive only if the program asks for them. `Resized` means that the size of the window has changed, so a program that waits can draw again:

```
while let event = terminal.read_event()? {
    match event {
        case .Resized => { draw(terminal)? }
        case .Key(KeyEvent { key: .Escape }) => { break }
        case .Key(key) => { handle(key) }
        case .Mouse(_) | .Paste(_) => {}
    }
}
```

`Resized` does not contain the new size, which `size` gives. Several changes that follow each other can arrive as one event.

`read_key` and `try_read_key` skip these events. Later versions can add other events. A `match` with an arm for every event, as above, is then a compile error that shows where the new event is missing. One that handles only some events and has a `default` arm is not affected.

### The mouse

```
struct MouseEvent {
    kind: MouseKind
    column: usize, row: usize
    ctrl: bool = false, alt: bool = false, shift: bool = false
}

enum MouseKind {
    Pressed(MouseButton)
    Released(MouseButton)
    Moved(?MouseButton)  // the button that is held
    Scrolled(ScrollDirection)
}

enum MouseButton { Left, Middle, Right, Back, Forward }
enum ScrollDirection { Up, Down, Left, Right }

implement Equal for MouseEvent
implement Equal for MouseKind
implement Equal for MouseButton
implement Equal for ScrollDirection
implement Equal for MouseReports
```

The column and the row are those of the character under the mouse, counted as in [`move_to`](#drawing). `Moved` arrives when the mouse reaches another character, and movements that follow each other quickly can arrive as one event, so a program that draws a line connects the places. If several buttons are held, `Moved` names only one of them. A pattern names only what matters:

```
match event {
    case .Mouse(MouseEvent { kind: .Pressed(.Left), column, row }) => select(column, row)
    case .Mouse(MouseEvent { kind: .Moved(.Some(.Left)), column, row }) => drag_to(column, row)
    case .Mouse(MouseEvent { kind: .Scrolled(.Up) }) => { top -= 3 }
    default => {}
}
```

Terminals do not report double clicks. A program that needs them measures the time between two clicks. Many terminals keep some combinations for themselves, such as Shift with a button to select text, so a program should not depend on them.

A program does not get these events unless it asks for them, because the user cannot select text as usual while it does:

```
enum MouseReports {
    Nothing
    Buttons     // buttons and the wheel
    Drags       // also movement while a button is held
    Everything  // also movement without a button
}

implement Terminal {
    fn report_mouse(self: *Self, reports: MouseReports)
}
```

A menu needs only `.Buttons`, and an editor `.Drags`. `.Everything` sends an event for every character that the mouse crosses, so it is for programs that show what is under the mouse. Each call replaces the choice of the one before, and `.Nothing` lets the user select text again. Closing the terminal turns the reports off, as does every other end of the program that restores the terminal.

The mouse is best as a convenience, next to keys that can do everything important:

- Some terminals have no mouse support, and `report_mouse` cannot tell, because a terminal does not always say so.
- Over a slow connection, the code for a mouse event can arrive in parts. The library then does not recognize it, and the rest of it can appear as typed characters.

### Pasted text

```
implement Terminal {
    fn report_pastes(self: *Self, is_on: bool)
}
```

Pasted text usually arrives as single keys, and a line break in it looks like Enter. After `report_pastes(true)`, it arrives as one event with the whole text, so a program can tell it from typed keys:

```
terminal.report_pastes(true)

while let event = terminal.read_event()? {
    match event {
        case .Paste(text) => document.insert(cursor, text)
        case .Key(key) => { handle(key) }
        default => {}
    }
}
```

A program has to ask for this event, because `read_key` skips it like every other event that is not a key. A program that reads only keys would otherwise lose the text. `report_pastes(false)` and closing the terminal turn the event off again.

`report_pastes` does not tell whether it worked, because a terminal does not always say whether it marks pasted text. If it does not, the text still arrives as keys.

On Windows, a program can use only one of `report_pastes` and [`report_releases`](#released-keys). The first call wins: after `report_releases` has returned `true`, pasted text still arrives as keys, and while pastes are reported, `report_releases` returns `false`. Some combinations are also missing while pastes are reported, as in other terminals without the protocol of kitty.

The text belongs to the terminal, and is valid until the next call that reads an event or closes the terminal. A program that needs it for longer makes a copy. Nothing has to be freed, so a program can ignore the event.

Every line break in the text is a single `'\n'`, and bytes that are not valid text become `'\u{FFFD}'`. The text can contain other control characters, and even codes that change the terminal, so a program does not `write` it without removing them.

The event arrives when the text is complete, however long that takes. If the end of the text never arrives, everything that follows belongs to it, but Ctrl+C still ends the program.

## Drawing

```
struct Style { ... }  // see Styles

implement Terminal {
    fn size(self: *const Self) -> Result<(usize, usize), IoError>  // columns and rows

    fn clear(self: *Self)
    fn move_to(self: *Self, column: usize, row: usize)
    fn set_style(self: *Self, style: Style)
    fn show_cursor(self: *Self, is_visible: bool)
    fn write(self: *Self, value: dyn const Display)

    fn flush(self: *Self) -> Result<(), IoError>
}
```

The column and the row of the top left corner are 0. `write` starts at the cursor, uses the style that was set last, and moves the cursor to the end of the text. A `'\n'` moves it to the start of the next row. `clear` moves it to the top left corner, and most terminals fill the screen with the background of the current style.

These functions only collect what they do. `flush` sends all of it to the terminal at once, so the user never sees a half-drawn screen:

```
terminal.clear()
terminal.move_to(10, 5)
terminal.set_style(Style { color: .Red, is_bold: true })
terminal.write(f"Score {score}")
terminal.flush()?
```

`read_key` and `read_event` call `flush` before they wait, so a program that waits after drawing does not need to. `try_read_key` and `try_read_event` do not.

`print` does not know about the collected output, so its text can appear in the wrong place. While a terminal is open, a program uses `write` instead.

The library does not remember what is on the screen. One that does, and that sends only the changes, can be built on these functions.

### Styles

```
struct Style {
    color: TextColor = .Default, background: TextColor = .Default
    is_bold: bool = false, is_underlined: bool = false, is_reversed: bool = false
}

enum TextColor {
    Default
    Black, Red, Green, Yellow, Blue, Magenta, Cyan, White
    BrightBlack, BrightRed, BrightGreen, BrightYellow, BrightBlue, BrightMagenta, BrightCyan, BrightWhite
    Palette(u8)
    Rgb(u8, u8, u8)
}

implement Equal for Style
implement Equal for TextColor
```

`set_style` replaces the whole style, so `Style {}` is ordinary text again. A reversed style exchanges the color of the text and the one of the background.

`Default` and the 16 colors with names follow the theme that the user has chosen, so they usually fit its background. `Palette` is one of the 256 numbered colors, and `Rgb` is an exact color. Both can be hard to read on a background that the program did not choose, so a program that uses them for text also sets the background.

`std` does not know the [`Color` of the math library](../math.md#colors), but its parts can be used:

```
terminal.set_style(Style { color: .Rgb(paint.r, paint.g, paint.b) })
```

If a terminal does not support a color, the library uses the closest one that it does support. A terminal does not always tell what it supports, so the library can choose wrongly.
