"""Test the command line of `catc`, and `install.py` in a temporary folder.

The path of the user and the extensions of VS Code stay as they are: the tests use another key of the registry, and another
profile of VS Code.

Usage: python tools/test_tools.py [--all]
    --all also installs the extension, which downloads parts of it, and needs VS Code and Node.js
"""
import contextlib
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import traceback
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import install
import make_program
from compilers import IS_CATLANG, ROOT, command
from lsp_client import Client
from test_packages import hidden_imports

IS_WINDOWS = os.name == "nt"
SUFFIX = ".exe" if IS_WINDOWS else ""
failures, count = [], 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}\n    found:  {found}\n    wanted: {wanted}")


def contains(what, text, part):
    check(what, part if part in text else text, part)


def in_c(module, name):
    """What matches the name that a function or a global variable gets in C. Both compilers give it a number that differs between programs."""
    return rf"{module}_?{name}(?:_[0-9a-f]{{10}})?\b"


def catc(*args, folder, program=command(), **more):
    done = subprocess.run([*program, *args], cwd=folder, capture_output=True, text=True, encoding="utf-8", **more)
    return done.returncode, done.stdout, done.stderr


def test_command_line(folder):
    game = folder / "my.game"
    game.mkdir()
    (game / "main.cat").write_text('import std.{print}\nfn main() { print("meow") }\n', encoding="utf-8")

    for option in ("--help", "-h"):
        code, out, _ = catc(option, folder=game)
        check(f"catc {option}", (code, out.startswith("usage: catc")), (0, True))
    check("catc without arguments", catc(folder=game)[:2], (1, ""))
    code, out, _ = catc("--version", folder=game)
    check("catc --version", (code, out.startswith("catc 0.")), (0, True))
    check("run .", catc("run", ".", folder=game), (0, "meow\n", ""))

    names = lambda place: {p.name for p in place.iterdir() if p.is_file()} - {"main.cat"}
    # On Windows, the lines for a debugger are in a file of their own.
    made = lambda name: {name + SUFFIX, *([name + ".pdb"] if IS_WINDOWS else [])}
    check("build . --release", (catc("build", ".", "--release", folder=game)[0], names(game)), (0, {"my.game" + SUFFIX}))
    check("build .", (catc("build", ".", folder=game)[0], names(game)), (0, made("my.game")))
    check("build main.cat", (catc("build", "main.cat", folder=game)[0], names(game)), (0, made("my.game") | made("main")))
    if IS_WINDOWS:
        check("build a folder", (catc("build", "my.game", folder=folder)[0], names(folder)), (0, made("my.game")))

    catc("emit-c", "main.cat", "-o", "main.c", folder=game)
    check("link", (catc("link", "main.c", "-o", "linked" + SUFFIX, folder=game), catc(folder=game, program=(str(game / ("linked" + SUFFIX)),))),
          ((0, "", ""), (0, "meow\n", "")))
    check("link something else", catc("link", "main.cat", folder=game), (1, "", "main.cat does not begin like the C code of `emit-c`\n"))

    message = "the program needs the C library `missing_cat`, which was not found"
    (game / "main.cat").write_text('@link("missing_cat")\nextern "C" { fn missing_cat() }\nfn main() { missing_cat() }\n', encoding="utf-8")
    code, _, err = catc("build", ".", folder=game)
    check("a missing library", (code, err.count(message)), (1, 1))
    # Its function is missing, but this is no reason to look for a library.
    (game / "main.cat").write_text('@link("missing_cat", if: false)\nextern "C" { fn missing_cat() }\nfn main() { missing_cat() }\n', encoding="utf-8")
    code, _, err = catc("build", ".", folder=game)
    check("a missing function", (code, err.count(message)), (1, 0))


def test_lines(folder):
    """The C code says which line of the program each part comes from, and a debugger finds the lines."""
    place = folder / "für Tom"
    place.mkdir()
    lines = ["import std.{print}", "", "fn add(a: i32, b: i32) -> i32 {", "    let sum = a + b", "    sum * 2", "}", "",
             "@shared", "fn same<T>(value: T) -> T {", "    value", "}", "",
             "fn main() {", "    let x = add(", "        1,", "        add(2, 3))", "    print(same(x))", "}", ""]
    (place / "lines.cat").write_text("\n".join(lines), encoding="utf-8")

    emit = lambda *options: catc("emit-c", "lines.cat", *options, folder=place)[1]
    plain, code = emit(), emit("-g")
    check("no directives without -g", "#line" in plain or folder.parent.name in plain, False)
    rest = re.sub(r"(?m)^#(line|pragma clang attribute) .*\n", "", code).replace("__attribute__((nodebug)) ", "")
    check("the same code with -g", rest.split("\n"), plain.split("\n"))

    # The line that Clang gives to each line of C.
    found, file, number = {}, "", 0
    for line in code.splitlines():
        if m := re.match(r'#line (\d+)(?: "(.*)")?$', line):
            file, number = m[2] or file, int(m[1])
        else:
            if line and file.endswith("/lines.cat"):
                found.setdefault(number, []).append(line.strip())
            number += 1
    check("only lines with code", set(found) - {3, 4, 5, 6, 9, 10, 11, 13, 14, 16, 17}, set())
    add = in_c("lines", "add")
    for number, part in ((3, rf"{add}\(int32_t"), (4, r"sum\w* = "), (5, "return "), (14, rf"{add}\("), (16, rf"{add}\("),
                         (17, in_c("std_?output", "print") + r"\(")):
        text = "\n".join(found.get(number, []))
        check(f"line {number}", part if re.search(part, text) else text, part)
    check("the C function main has no line", any(" main(int" in line for lines in found.values() for line in lines), False)

    check("run -g", catc("run", "lines.cat", "-g", folder=place)[::2],
          (1, "`run` deletes the program when it has ended, so it does not take `-g`. `build` makes a program for a debugger\n"))
    (place / "lines.c").write_text(code, encoding="utf-8")
    programs = {"debug": ("build", "lines.cat"), "release": ("build", "lines.cat", "--release", "-g"), "linked": ("link", "lines.c", "-g")}
    for name, command in programs.items():
        check(name, catc(*command, "-o", name + SUFFIX, folder=place), (0, "", ""))
        check(f"run {name}", catc(folder=place, program=(str(place / (name + SUFFIX)),)), (0, "22\n", ""))

    try:
        has_debugger = subprocess.run(["lldb", "--version"], capture_output=True).returncode == 0
    except FileNotFoundError:
        has_debugger = False
    if has_debugger:
        for name in ("debug", "linked"):
            _, out, err = catc("-b", *(part for n in (4, 5, 17) for part in ("-o", f"breakpoint set --file lines.cat --line {n}")),
                               name + SUFFIX, folder=place, program=("lldb",))
            places = re.findall(r"where = .*?`\w*?lines_?(add|main)(?:_\w+)?\b.* at lines\.cat:(\d+)", out)
            check(f"breakpoints in {name}\n{out}{err}", places, [("add", "4"), ("add", "5"), ("main", "17")])


def last_window(program, title):
    """Starts a program whose output leads nowhere, closes the window with this title, and gives its text and the exit code."""
    import ctypes
    from ctypes import wintypes
    user = ctypes.WinDLL("user32")
    user.FindWindowW.restype = user.GetDlgItem.restype = wintypes.HWND
    user.FindWindowW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR]
    user.GetDlgItem.argtypes = [wintypes.HWND, ctypes.c_int]
    user.SendMessageW.argtypes = user.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, ctypes.c_void_p]
    running = subprocess.Popen([program], creationflags=subprocess.DETACHED_PROCESS)
    try:
        end = time.monotonic() + 30
        while running.poll() is None and time.monotonic() < end:
            window = user.FindWindowW("#32770", title)
            label = user.GetDlgItem(window, 0xFFFF) if window else None
            if label:
                text = ctypes.create_unicode_buffer(4000)
                user.SendMessageW(label, 0x000D, len(text), text)  # WM_GETTEXT
                user.PostMessageW(window, 0x0010, 0, None)  # WM_CLOSE
                return running.wait(30), text.value
            time.sleep(0.05)
        return running.poll(), "no window"
    finally:
        if running.poll() is None:
            running.kill()


def debugger_output(program, title):
    """Starts a program as its debugger, closes the window with this title, and gives the texts that it sends and the exit code."""
    import ctypes
    from ctypes import wintypes
    kernel, user = ctypes.WinDLL("kernel32"), ctypes.WinDLL("user32")
    user.FindWindowW.restype = wintypes.HWND
    user.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
    kernel.ReadProcessMemory.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    number = lambda event, at, size: int.from_bytes(event.raw[at:at + size], "little")
    running = subprocess.Popen([program], creationflags=subprocess.DETACHED_PROCESS | 2)  # DEBUG_ONLY_THIS_PROCESS
    texts, end = [], time.monotonic() + 30
    try:
        while time.monotonic() < end:
            event = ctypes.create_string_buffer(176)  # DEBUG_EVENT, whose details start at 16
            if not kernel.WaitForDebugEventEx(event, 50):
                if window := user.FindWindowW("#32770", title):
                    user.PostMessageW(window, 0x0010, 0, 0)  # WM_CLOSE
                continue
            kind, answer = number(event, 0, 4), 0x00010002  # DBG_CONTINUE
            if kind == 1 and number(event, 16, 4) != 0x80000003:  # an exception that is no breakpoint
                answer = 0x80010001  # DBG_EXCEPTION_NOT_HANDLED
            elif kind in (3, 6) and number(event, 16, 8):  # a new process or DLL, with a handle of its file
                kernel.CloseHandle(number(event, 16, 8))
            elif kind == 8 and number(event, 24, 2):  # a text in UTF-16
                text = ctypes.create_string_buffer(number(event, 26, 2))  # its size in bytes
                kernel.ReadProcessMemory(int(running._handle), number(event, 16, 8), text, len(text), None)
                texts.append(text.raw.decode("utf-16-le").split("\0")[0])
            kernel.ContinueDebugEvent(number(event, 4, 4), number(event, 8, 4), answer)
            if kind == 5:  # the end of the process
                return running.wait(30), texts
        return None, texts
    finally:
        if running.poll() is None:
            running.kill()


def test_no_console(folder):
    """Output of a program without a console goes to the debugger, and its last message to a window, unless something reads them."""
    long = "ü" * 1500
    programs = {
        "fine": ('import std.{print}\nfn main() { print("meow") }\n', 0, "meow\n", ""),
        "stops": ('import std.{print, print_error}\nfn main() {\n    print("a")\n    print_error("b")\n    panic("no fish für Tom")\n}\n',
                  2, "a\n", "b\nstops.cat:5: stopped: no fish für Tom\n"),
        "fails": ('fn main() -> Result<(), string> { .Err("no milk") }\n', 1, "", "no milk\n"),
        "parts": (f'import std.{{print, print_part}}\nfn main() {{\n    print_part("a")\n    print("b")\n    print("x{long}")\n    print_part("end")\n}}\n',
                  0, f"ab\nx{long}\nend", ""),
        "leaks": ('fn main() {\n    let a: dyn Allocator = default()\n    let _ = a.alloc(5, 1)\n}\n',
                  0, "", "leaks.cat:3: leaked: 1 allocation, 5 bytes in total\n"),
        "thread": ('import std.{Thread}\nfn main() {\n    let t = Thread.start(() => { panic("in a thread") })\n    t.join()\n}\n',
                   2, "", "thread.cat:3: stopped: in a thread\n"),
        "displayed": ('fn main() {\n    let fish = "für Tom"\n    panic(f"no fish {fish}, {1}")\n}\n',
                      2, "", "displayed.cat:3: stopped: no fish für Tom, 1\n"),
        # Displaying the message stops the program too.
        "nested": ('struct Bad { items: []const i32 }\nimplement Display for Bad {\n    fn display(self: *const Self, out: dyn Writer) {\n'
                   '        out.write("bad ")\n        f"{self.items[5]}".display(out)\n    }\n}\n'
                   'fn main() {\n    panic(Bad { items: [1, 2] })\n}\n',
                   2, "", "nested.cat:9: stopped: bad \nnested.cat:5: stopped: index 5 is out of bounds for the length 2\n"),
        "endless": ('struct Bad {}\nimplement Display for Bad {\n    fn display(self: *const Self, out: dyn Writer) { panic(self) }\n}\n'
                    'fn main() { panic(Bad {}) }\n',
                    2, "", "endless.cat:5: stopped: \nendless.cat:3: stopped: \n"
                           "endless.cat:3: stopped: the message could not be displayed\n"),
    }
    if IS_WINDOWS:
        # A program can declare the function that the runtime uses in its own way.
        programs["own"] = ('@link("user32")\nextern "C" { fn MessageBoxW(a: usize, b: usize, c: usize, d: i32) -> i32 }\n'
                           'fn main() {\n    if size_of<usize>() == 1 { let _ = MessageBoxW(0, 0, 0, 0) }\n    panic("x")\n}\n',
                           2, "", "own.cat:5: stopped: x\n")
    for name, (code, *_) in programs.items():
        (folder / f"{name}.cat").write_text(code, encoding="utf-8")

    def run_case(name, options):
        wanted = programs[name][1:]
        program = f"catlang_{name}{len(options)}{SUFFIX}"
        # Both ways to make a program.
        if options:
            made = catc("build", f"{name}.cat", "--no-console", *options, "-o", program, folder=folder)
        else:
            catc("emit-c", f"{name}.cat", "-o", f"{name}.c", folder=folder)
            made = catc("link", f"{name}.c", "--no-console", "-o", program, folder=folder)
        check(f"make {program}", made, (0, "", ""))
        check(f"output of {program}", catc(folder=folder, program=(str(folder / program),)), wanted)
        if IS_WINDOWS:
            message = wanted[2].splitlines()[-1] if wanted[0] else "no window"
            found, text = last_window(str(folder / program), program)
            check(f"window of {program}", (found, text.strip()), (wanted[0], message))
            found, texts = debugger_output(str(folder / program), program)
            check(f"debugger output of {program}", (found, "".join(texts)), (wanted[0], wanted[1] + wanted[2]))
            if name == "parts":
                check("a text for each line", (texts[0], texts[-1]), ("ab\n", "end"))

    with ThreadPoolExecutor(4) as pool:
        list(pool.map(lambda job: run_case(*job), [(name, options) for name in programs for options in ([], ["--release"])
                                                    if name != "leaks" or not options]))


def test_debug(folder):
    """`DEBUG` depends on `--release`, in a program and in the condition of a declaration."""
    (folder / "main.cat").write_text("""import std.{print}
import std.build.{DEBUG}
extern "C" { fn no_such_function() }
@only(if: DEBUG)
fn name() -> string { "debug" }
@only(if: !DEBUG)
fn name() -> string { "release" }
@link("no_such_library", if: !DEBUG && DEBUG)
extern "C" { fn abs(n: i32) -> i32 }
fn main() {
    if DEBUG && !DEBUG { no_such_function() }
    print(f"{name()} {DEBUG} {abs(-1)}")
}
""", encoding="utf-8")
    check("DEBUG in a debug build", catc("run", "main.cat", folder=folder), (0, "debug true 1\n", ""))
    check("DEBUG in a release build", catc("run", "main.cat", "--release", folder=folder), (0, "release false 1\n", ""))
    (folder / "main.cat").write_text("import std.build\n@only(if: !build.DEBUG)\nfn f() {}\nfn main() { f() }\n", encoding="utf-8")
    code, _, err = catc("check", "main.cat", folder=folder)
    check("a declaration for release builds", (code, "`@only` leaves it out in a debug build" in err), (1, True))
    check("the same in a release build", catc("check", "main.cat", "--release", folder=folder), (0, "", ""))
    # A release build leaves out the call, so it needs no such function.
    (folder / "main.cat").write_text('import std.build.{DEBUG}\nextern "C" { fn no_such_function() }\nfn main() { if DEBUG { no_such_function() } }\n', encoding="utf-8")
    check("code for debug builds", [catc("build", "main.cat", *options, folder=folder)[0] for options in ([], ["--release"])], [1, 0])


def test_platforms(folder):
    has = lambda name, text: (folder / name).write_text(text, encoding="utf-8")
    has("sizes.cat", """import std.c
import std.build.{is_platform}
import other.{WHERE}

struct Player { id: u8, name: string, score: i64 }

let SIZES = [size_of<usize>(), size_of<*u8>(), size_of<string>(), size_of<c.long>(), size_of<c.ptrdiff_t>(), size_of<Player>()]
let LAST = usize.MAX
let SIGNED = [usize.wrap(isize.MAX), usize.wrap(isize.MIN), size_of<isize>()]
let ANSWER = if is_platform("toy") && is_platform("linux") && !is_platform("windows") { WHERE } else { 0 }
fn main() { panic(if SIZES[0] == LAST || SIGNED[0] == 0 { "x" } else if ANSWER == 1 { "y" } else { "z" }) }
""")
    has("other.cat", "let WHERE = 1\n")
    has("other.linux.cat", "let WHERE = 2\n")

    def values(*options):
        code, out, err = catc("emit-c", "sizes.cat", *options, folder=folder)
        numbers = lambda name: [int(n) for n in re.findall(r"\)(\d+)U?LL", re.search(rf"^.*\b\w*{in_c('sizes', name)} = (.*);$", out, re.M)[1])]
        last = numbers("LAST")[0]
        check(f"isize {options}", numbers("SIGNED"), [last // 2, last // 2 + 1, numbers("SIZES")[0]])
        return numbers("SIZES"), last, numbers("ANSWER")[0]

    toy = ("--platform", "toy", "--base-platform", "linux", "--target")
    small, large = 2 ** 32 - 1, 2 ** 64 - 1
    check("sizes for ARM", values(*toy, "thumbv4t-none-eabi"), ([4, 4, 8, 4, 4, 24], small, 2))
    check("sizes for a 32-bit PC", values(*toy, "i686-linux-gnu"), ([4, 4, 8, 4, 4, 20], small, 2))
    check("sizes for a 64-bit system", values(*toy, "aarch64-linux-musl"), ([8, 8, 16, 8, 8, 32], large, 2))
    check("sizes for Windows", values("--platform", "windows"), ([8, 8, 16, 4, 8, 32], large, 0))
    check("sizes for MinGW", values(*toy, "x86_64-w64-mingw32"), ([8, 8, 16, 4, 8, 32], large, 2))
    check("sizes for MinGW with 32 bits", values(*toy, "i686-w64-mingw32"), ([4, 4, 8, 4, 4, 24], small, 2))
    has("other.toy.cat", "let WHERE = 3\n")
    check("a file for the platform itself", values(*toy, "wasm32-unknown-unknown")[2], 3)

    check("an unknown processor", catc("check", "sizes.cat", "--target", "z80-none", folder=folder), (1, "", "the processor of the target `z80-none` is not known\n"))
    for name in ("armebv7", "armv7eb", "thumbv7eb"):
        check(f"{name} has another order of bytes", catc("check", "sizes.cat", "--target", f"{name}-none-eabi", folder=folder)[0], 1)
    code, _, err = catc("build", "sizes.cat", "--platform", "toy", folder=folder)
    check("build for a platform without a target", (code, "it also needs `--target`" in err), (1, True))
    code, _, err = catc("run", "sizes.cat", "--platform", "toy", folder=folder)
    check("run for another platform", (code, "`run` starts a program on this computer" in err), (1, True))

    has("files.cat", 'import std.{read_file}\nfn main() { if let .Ok(_) = read_file("a") {} }\n')
    check("files without an operating system", catc("emit-c", "files.cat", "--platform", "toy", "--no-system", folder=folder),
          (1, "", "files.cat:2:29: error: `read_file` needs an operating system, and the platform `toy` has none\n"
                  '    fn main() { if let .Ok(_) = read_file("a") {} }\n' + " " * 32 + "^\n"))
    check("tests without an operating system", catc("emit-c", "files.cat", "--platform", "toy", "--no-system", "--tests", folder=folder),
          (1, "", "the platform `toy` has no operating system, and tests need one to start\n"))
    check("check tests without an operating system", catc("check", "files.cat", "--platform", "toy", "--no-system", "--tests", folder=folder), (0, "", ""))

    has("links.cat", '@link("cat_system", if: false)\nextern "C" { fn abs(x: i32) -> i32 }\n'
                     '@link("cat_system", if: true)\nextern "C" { fn labs(x: i32) -> i32 }\nfn main() { _ = abs(-1) + labs(-1) }\n')
    check("a library whose condition is false", catc("check", "links.cat", "--platform", "toy", "--no-system", folder=folder),
          (1, "", "links.cat:5:27: error: `labs` needs an operating system, and the platform `toy` has none\n"
                  "    fn main() { _ = abs(-1) + labs(-1) }\n" + " " * 30 + "^\n"))

    # The mistake is at the call that leaves the user's code, however the program gets there. Code without a use does not count.
    has("uses.cat", """import std.{Instant, args, print, read_file}
import std.build.{is_platform}
import helper

interface Clock { fn ticks(self: *const Self) }
struct Real {}
struct Fake {}
implement Clock for Real {
    fn ticks(self: *const Self) { let _ = Instant.now() } // here
}
implement Clock for Fake { fn ticks(self: *const Self) {} }
struct Tag {}
implement Display for Tag {
    fn display(self: *const Self, out: dyn Writer) { let _ = Instant.now() } // here
}

let HAS_FILES = !is_platform("toy")
fn unused() { let _ = read_file("a") }
fn tick<T: Clock>(clock: *const T) { clock.ticks() }
fn call<F: fn()>(f: F) { f() }

fn main() {
    tick(&Fake {})
    tick(&Real {})
    let clock: dyn const Clock = &Real {}
    clock.ticks()
    call(() => {
        let _ = read_file("b") // here
    })
    let now = Instant.now
    let _ = now() // here
    for a in args() { print(a) } // here
    print(f"{Tag {}}")
    helper.load()
    if HAS_FILES { let _ = read_file("c") }
}
""")
    has("helper.cat", 'import std.{read_file}\nfn load() { let _ = read_file("d") } // here\nfn unused() { let _ = read_file("e") }\n')
    marked = [(name, i) for name in ("helper.cat", "uses.cat")
              for i, line in enumerate((folder / name).read_text(encoding="utf-8").splitlines(), 1) if line.endswith("// here")]
    code, _, err = catc("check", "uses.cat", "--platform", "toy", "--no-system", folder=folder)
    found = re.findall(r"^(?:.*[/\\])?(\w+\.cat):(\d+):\d+: error: `\w+` needs an operating system", err, re.M)
    check("uses of an operating system", (code, sorted((name, int(line)) for name, line in found)), (1, marked))
    check("the same with an operating system", catc("check", "uses.cat", "--platform", "toy", folder=folder), (0, "", ""))

    # The message suggests `const` only where that would leave the call out.
    has("conditions.cat", """import std.{read_file}
import std.build.{is_platform}

fn is_large(size: usize) -> bool { size > 4 }
global var is_ready = false

fn generic<T>(a: T) {
    if !is_platform("toy") { _ = read_file("a") } // const !is_platform("toy")
    if is_large(size_of<T>()) { _ = read_file("a") } // none
}

fn main() {
    let count: usize = 2
    if !is_platform("toy") { _ = read_file("a") } // const !is_platform("toy")
    if is_platform("toy") { } else { _ = read_file("a") } // const is_platform("toy")
    if is_platform("toy") { _ = read_file("a") } // none
    if is_platform("{") && is_large(8) { _ = read_file("a") } // const (is_platform("{") && is_large(8))
    if is_platform("gba") && is_ready { _ = read_file("a") } // none
    if is_large(count) { _ = read_file("a") } // none
    if { is_large(count - count) } { _ = read_file("a") } // none
    if { is_large(2) } { _ = read_file("a") } // const { is_large(2) }
    if is_large(9) { if is_large(3) { _ = read_file("a") } } // const is_large(3)
    if const is_platform("gba") { _ = read_file("a") }
    if const !is_platform("toy") { _ = read_file("a") } else if is_large(1) { _ = read_file("a") } // const is_large(1)
    if(!is_platform("toy")) { _ = read_file("a") } // const (!is_platform("toy"))
    if { var i = 0; while i < 5 { i += 1; if i == 3 { break } }; i == 0 } { _ = read_file("a") } // const { var i = 0; while i < 5 { i += 1; if i == 3 { break } }; i == 0 }
    if !is_platform("toy") //{
        && is_large(1) { _ = read_file("a") } // none
    while true { if { if count == 1 { break }; false } { _ = read_file("a") } } // none
    let f = () => { if is_large(1) { _ = read_file("a") } } // const is_large(1)
    f()
    generic(3)
}
""")
    lines = (folder / "conditions.cat").read_text(encoding="utf-8").splitlines()
    wanted = [(i, "" if hint == "none" else f". Write `if {hint}` to leave out this call")
              for i, line in enumerate(lines, 1) if " // " in line for hint in [line.split(" // ")[1]]]
    _, _, err = catc("check", "conditions.cat", "--platform", "toy", "--no-system", folder=folder)
    found = re.findall(r"^conditions\.cat:(\d+):\d+: error: `read_file` needs an operating system, and the platform `toy` has none(.*)$", err, re.M)
    # Computing a condition does not make what it leaves out a part of the program, even if the function calls itself.
    has("circle.cat", """import std.{print, read_file}
import std.build.{is_platform}
fn circle(n: i32) -> i32 { if n == 0 { 1 } else if const (circle(0) == 1) { 2 } else { _ = read_file("a"); 3 } }
fn size(n: usize) -> usize { if n == 0 { _ = read_file("a"); 0 } else { n } }
let IS_ONE = even(0) == 1
fn even(n: i32) -> i32 { if n == 0 { 1 } else if IS_ONE { odd(n - 1) } else { _ = read_file("a"); 3 } }
fn odd(n: i32) -> i32 { if IS_ONE { 2 } else { _ = read_file("a"); even(n - 1) } }
fn main() {
    let a: [size(2)]u8 = uninit
    _ = a
    _ = circle(3) + even(3) + odd(3)
}
""")
    check("code that computed conditions leave out", catc("check", "circle.cat", "--platform", "toy", "--no-system", folder=folder), (0, "", ""))
    check("the hint about `const`", sorted((int(line), hint) for line, hint in found), wanted)


def test_known_conditions(folder):
    """Code that a known condition excludes needs no libraries. A condition is known only as a whole, also if its left side decides it."""
    uses = {"changes": "false && flag", "inner": "false && (flag && true)", "either": "!(true || flag)", "nested": "true && (false && flag)",
            "twice": "(false && flag) && FIXED", "fixed": "false && FIXED", "known": "!(true || FIXED)", "right": "flag && false"}
    code = "global var flag = false\nlet FIXED = true\n"
    code += "".join(f'@link("lib_{name}")\nextern "C" {{ fn {name}() }}\n' for name in [*uses, "operand"])
    code += "fn main() {\n" + "".join(f"    if {condition} {{ {name}() }}\n" for name, condition in uses.items())
    # The right side is code that the left side excludes, also if the whole condition is not known.
    code += "    if false && is_zero() { }\n}\nfn is_zero() -> bool {\n    operand()\n    true\n}\n"
    (folder / "conditions.cat").write_text(code, encoding="utf-8")
    _, out, err = catc("emit-c", "conditions.cat", folder=folder)
    libraries = re.findall(r"lib_(\w+)", out.splitlines()[0]) if out else err
    check("libraries of excluded code", libraries, ["changes", "inner", "either", "nested", "twice", "right"])


def test_without_system(folder):
    """Runs programs with the runtime for platforms without an operating system. C code provides what such a platform has to."""
    (folder / "platform.c").write_text("""#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
void cat_platform_write(const uint8_t *text, size_t size, bool is_error) { fwrite(text, 1, size, is_error ? stderr : stdout); }
_Noreturn void cat_platform_stop(void) { exit(2); }
void *cat_platform_allocate(size_t size, size_t align) { return align <= 16 ? malloc(size) : NULL; }
void cat_platform_free(void *memory, size_t size) { free(memory); }
""", encoding="utf-8")
    system = {"win32": "windows", "darwin": "macos"}.get(sys.platform, "linux")
    programs = ["1-basics/floats.cat", "1-basics/floats_as_text.cat", "5-interfaces/formatted.cat", "7-library/iterators.cat", "7-library/maps.cat"]

    def run(program, *options):
        name = Path(program).stem + "".join(options)
        code, _, err = catc("emit-c", str(ROOT / "tests" / program), "--platform", "toy", "--base-platform", system, "--no-system", "-o", f"{name}.c", *options,
                            folder=folder)
        check(f"C code of {name}", (code, err), (0, ""))
        subprocess.run(["clang", "-w", f"{name}.c", "platform.c", "-o", name + SUFFIX], cwd=folder, check=True)
        return catc(folder=folder, program=(str(folder / (name + SUFFIX)),))

    for program in programs:
        wanted = re.findall(r"//> ?(.*)$", (ROOT / "tests" / program).read_text(encoding="utf-8"), re.M)
        for options in ([], ["--release"]):
            code, out, err = run(program, *options)
            check(f"{program} without a system {options}", (code, out.splitlines(), err), (0, [line.rstrip() for line in wanted], ""))

    # There is only one thread, so these are ordinary variables, but the rules are the same.
    (folder / "copies.cat").write_text("""import std.{print}
global var score = 1
global thread var place = &score
global thread var counts = [1, 2]
fn main() {
    *place += 1
    counts[0] += score
    print(counts[0])
}
""", encoding="utf-8")
    check("a `global thread var` without a system", run(folder / "copies.cat"), (0, "3\n", ""))
    # In one file, `CAT_DEFINE` means `static`.
    check("its C code", [line.replace("CAT_DEFINE", "static").split()[:2] for line in (folder / "copies.c").read_text(encoding="utf-8").splitlines() if re.search(in_c("copies", "counts") + " = ", line)],
          [["static", "CAT_EACH_THREAD"]])
    (folder / "shared.cat").write_text("global thread var shared: []i32 = [0]\nfn main() {}\n", encoding="utf-8")
    code, _, err = catc("check", "shared.cat", "--platform", "toy", "--no-system", folder=folder)
    check("a mistake in a `global thread var` without a system", (code, "all threads would change the same array through `shared`" in err), (1, True))

    (folder / "stop.cat").write_text("fn main() {\n    let items = [1, 2, 3]\n    var i: usize = 12\n    let x = items[i]\n}\n", encoding="utf-8")
    check("a check without a system", run(folder / "stop.cat"), (2, "", "stop.cat:4: stopped: index 12 is out of bounds for the length 3\n"))
    (folder / "slice.cat").write_text("fn main() {\n    let items = [1, 2, 3]\n    var i: usize = 10\n    let x = items[i..1000]\n}\n", encoding="utf-8")
    check("a range without a system", run(folder / "slice.cat"),
          (2, "", "slice.cat:4: stopped: the range from 10 to 1000 is out of bounds for the length 3\n"))

    # On some platforms, the linker expects another name for a C function.
    (folder / "names.cat").write_text('extern "C" { fn native_total() -> i32 }\nfn main() { if native_total() == 0 { panic("empty") } }\n', encoding="utf-8")
    for target, name in (("i686-pc-windows-msvc", b"_native_total"), ("x86_64-pc-windows-msvc", b"native_total")):
        code, _, err = catc("emit-c", "names.cat", "--platform", "toy", "--no-system", "--target", target, "-o", "names.c", folder=folder)
        check(f"C code for {target}", (code, err), (0, ""))
        subprocess.run(["clang", "-w", "-ffreestanding", f"--target={target}", "-c", "names.c", "-o", "names.o"], cwd=folder, check=True)
        check(f"the name of a C function for {target}", b"\0" + name + b"\0" in (folder / "names.o").read_bytes(), True)


def test_vectorized(folder):
    """Checks that Clang vectorizes loops that write to a slice from a parameter. x64 Windows passes every slice as the address of a copy."""
    (folder / "loops.cat").write_text("""struct Scaled { items: []f32, factor: f32 }
struct Large { items: []f32, a: f64, b: f64, c: f64, d: f64, e: f64, factor: f32 }

@noinline
fn add_scaled(a: f32, x: []const f32, y: []f32) { for i in 0..x.len() { y[i] = a * x[i] + y[i] } }
@noinline
fn copy_text(text: string, to: []u8) { for i in 0..text.bytes().len() { to[i] = text.bytes()[i] } }
@noinline
fn scale(s: Scaled) { for i in 0..s.items.len() { s.items[i] = s.items[i] * s.factor } }
@noinline
fn scale_large(s: Large) { for i in 0..s.items.len() { s.items[i] = s.items[i] * s.factor } }

global var x: [100]f32 = uninit
global var y: [100]f32 = uninit
global var bytes: [100]u8 = uninit

fn main() {
    add_scaled(0.5, x[..], y[..])
    copy_text("meow", bytes[..])
    scale(Scaled { items: y[..], factor: 2.0 })
    scale_large(Large { items: y[..], a: 0.0, b: 0.0, c: 0.0, d: 0.0, e: 0.0, factor: 2.0 })
}
""", encoding="utf-8")
    target = "x86_64-pc-windows-msvc"
    code, _, err = catc("emit-c", "loops.cat", "--platform", "toy", "--no-system", "--target", target, "--release", "-o", "loops.c", folder=folder)
    check("C code of loops", (code, err), (0, ""))
    done = subprocess.run(["clang", "-w", "-ffreestanding", "-O2", "-ffp-contract=off", "-fno-strict-aliasing", "-Rpass=loop-vectorize",
                           f"--target={target}", "-c", "loops.c", "-o", "loops.o"], cwd=folder, capture_output=True, text=True, check=True)

    lines, found = (folder / "loops.c").read_text(encoding="utf-8").splitlines(), set()
    for number in re.findall(r"^loops\.c:(\d+):\d+: remark: vectorized loop", done.stderr, re.M):
        # The function that contains this line.
        start = next(line for line in reversed(lines[:int(number)]) if line.endswith(") {") and not line.startswith(" "))
        found.update(re.findall(r"\bf?\d*_?loops_?(\w+?)(?:_[0-9a-f]{10})?\(", start))
    check("vectorized loops", sorted(found), ["add_scaled", "copy_text", "scale", "scale_large"])


def test_tests(folder):
    """What a program of tests says, and its exit codes. Tools that run tests depend on both."""
    (folder / "caves.cat").write_text("""
@test
fn leaks() {
    let a: dyn Allocator = default()
    let _ = a.create(5)
}
@test
fn stops() { panic("a stone fell") }
@test
fn fails() -> Result<(), string> { return .Err("too dark") }
@test
fn passes() {}
@test
fn höhle() {}
""", encoding="utf-8")
    code, out, err = catc("build", "caves.cat", "--tests", "-o", "caves" + SUFFIX, folder=folder)
    check("build tests", (code, out, err), (0, "", ""))
    run = lambda *args: catc(*args, folder=folder, program=(str(folder / ("caves" + SUFFIX)),))
    check("the list of tests", run(), (0, "".join(f"caves.{name}\n" for name in ("leaks", "stops", "fails", "passes", "höhle")), ""))
    check("a test that passes", run("caves.passes"), (0, "", ""))
    check("a test with a letter outside ASCII", run("caves.höhle"), (0, "", ""))
    check("a test that fails", run("caves.fails"), (1, "", "too dark\n"))
    code, _, err = run("caves.stops")
    check("a test that stops", (code, "stopped: a stone fell" in err), (2, True))
    code, _, err = run("caves.leaks")
    check("a test that leaks", (code, "caves.cat:5: leaked: 1 allocation" in err), (1, True))
    check("a missing test", run("caves.none"), (1, "", "there is no test caves.none\n"))

    # A failure of a function around the test. The first module has a setup that fails, and the second one a teardown.
    (folder / "around.cat").write_text("""import std.{print}
@teardown
fn outside() { print("outside") }
module first {
    @setup
    fn prepare() -> Result<(), string> { .Err("no window") }
    @teardown
    fn clean_up() { print("not reached") }
    @test
    fn a() { print("not reached") }
}
module second {
    @teardown
    fn clean_up() -> Result<(), string> { .Err("still in use") }
    @test
    fn b() -> Result<(), string> { .Err("too dark") }
    @test
    fn c() { print("c") }
}
""", encoding="utf-8")
    run = lambda name: catc("run", "around.cat", "--tests", "--", f"around.{name}", folder=folder)
    check("a setup that fails", run("first.a"), (1, "outside\n", "no window\n`around.first.prepare` failed, so the test did not run\n"))
    check("a teardown that fails", run("second.c"), (1, "c\noutside\n", "still in use\n`around.second.clean_up` failed\n"))
    check("both fail", run("second.b"), (1, "outside\n", "too dark\nstill in use\n`around.second.clean_up` failed\n"))


def test_libraries(folder):
    (folder / "main.cat").write_text("fn main() {}\n", encoding="utf-8")
    (folder / "noise").mkdir()
    noise = '"noise": {"folder": "noise"}'

    for what, text, message in (
        ("text that is not JSON", "{", "does not describe libraries in the way that compiler/README.md shows"),
        ("a list", "[]", "does not describe libraries in the way that compiler/README.md shows"),
        ("no libraries", "{}", "does not describe libraries in the way that compiler/README.md shows"),
        ("no folder", '{"libraries": {"a": {}}}', "does not describe libraries in the way that compiler/README.md shows"),
        ("a missing folder", '{"libraries": {"a": {"folder": "none"}}}', "for the library a"),
        ("an unknown library", '{"program": {"a": "b"}, "libraries": {%s}}' % noise, "there is no library b"),
        ("std", '{"program": {"std": "noise"}, "libraries": {%s}}' % noise, "`std` cannot be another library"),
        ("math", '{"libraries": {"math": {"folder": "noise"}}}', "`math` is the name of a library of the compiler"),
    ):
        (folder / "libraries.json").write_text(text, encoding="utf-8")
        code, _, err = catc("check", "main.cat", "--libraries", "libraries.json", folder=folder)
        check(f"--libraries with {what}", (code, message in err and err.count("\n") == 1 or err), (1, True))

    (folder / "libraries.json").write_text('{"program": {"sound": "noise"}, "libraries": {%s}}' % noise, encoding="utf-8")
    check("--libraries", catc("check", "main.cat", "--libraries", "libraries.json", folder=folder), (0, "", ""))
    code, _, err = catc("check", "main.cat", "--libraries", "libraries.json", "--lib", "a=noise", folder=folder)
    check("--libraries and --lib", (code, "cannot be used twice or with --lib" in err), (1, True))
    check("--tests-of", catc("check", "main.cat", "--tests-of", "a", folder=folder), (1, "", "there is no library a for --tests-of\n"))

    # Only the compiler in F# has the language server.
    if IS_CATLANG:
        return
    # The editor offers the name that the program uses, and not the one of the library.
    (folder / "noise" / "index.cat").write_text("fn hiss() {}\n", encoding="utf-8")
    text = "fn main() { his }\n"
    (folder / "main.cat").write_text(text, encoding="utf-8")
    client = Client(folder, "--libraries", str(folder / "libraries.json"))
    uri = (folder / "main.cat").as_uri()
    client.notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "catlang", "version": 1, "text": text}})
    answer = client.request("textDocument/completion", {"textDocument": {"uri": uri}, "position": {"line": 0, "character": 15}})
    offers = [json.dumps(item) for item in (answer["items"] if isinstance(answer, dict) else answer) if item["label"].startswith("hiss")]
    check("completion with a name of its own", (len(offers), any("sound" in o and "noise" not in o for o in offers) or offers), (1, True))
    client.process.kill()
    client.process.wait()


def test_readme(folder):
    """The example at the start prints what is below it."""
    program, output = re.findall(r"```(?:catlang|text)\n(.*?)```", (ROOT / "README.md").read_text(encoding="utf-8"), re.S)[:2]
    (folder / "cats.cat").write_text(program, encoding="utf-8")
    check("the example in README.md", catc("run", "cats.cat", folder=folder), (0, output, ""))


def call_install(*args):
    """Calls the script, with its exit code and what it prints."""
    out = io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
        code = install.main([str(arg) for arg in args])
    return code, out.getvalue()


def test_install(folder, with_vscode):
    place, options = folder / "a place" / "catlang", [] if with_vscode else ["--no-vscode"]
    options += ["--to", place]
    program = str(place / install.PROGRAM)

    # Something of somebody else.
    place.mkdir(parents=True)
    (place / "photo.png").write_text("cat")
    for more in ([], ["--remove"]):
        code, out = call_install("--yes", *more, *options)
        contains(f"another folder {more}", out, "contains something else than `catc`")
        check(f"another folder stays {more}", (code, [p.name for p in place.iterdir()]), (1, ["photo.png"]))
    (place / "photo.png").unlink()

    code, out = call_install("--yes", *options)
    check("install", (code, "" if code == 0 else out), (0, ""))
    contains("the message", out, f"in {place}")
    check("on the path", install.is_on_path(place), True)
    if IS_WINDOWS:
        check("the whole path", install.read_windows_path(), (f"%USERPROFILE%\\tools;C:\\cats;{place}", 2))
    (folder / "main.cat").write_text('import std.{print}\nimport math.{Vec2f}\nfn main() { print(Vec2f { x: 1.0, y: 2.0 }.x) }\n', encoding="utf-8")
    check("the installed compiler", catc("run", "main.cat", folder=folder, program=[program]), (0, "1.0\n", ""))
    purr = [str(place / install.PROGRAMS[1])]
    check("the installed purr", (catc("new", "cats", folder=folder, program=purr)[0], catc("run", folder=folder / "cats", program=purr)),
          (0, (0, "Hello from cats\n", "")))
    contains("the message about purr", out, " and purr 0.")
    check("nothing else is left", [p.name for p in place.parent.iterdir()], ["catlang"])

    # Windows does not replace programs that are running.
    if IS_WINDOWS:
        busy = subprocess.Popen([program, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        code, out = call_install("--yes", "--no-vscode", "--to", place)
        contains("while it runs", out, "is in use")
        check("it is still there", (code, [p.name for p in place.parent.iterdir()]), (1, ["catlang"]))
        busy.communicate()
        check("it still works", catc("--version", folder=folder, program=[program])[0], 0)

    (place / "std" / "old.cat").write_text("")
    code, out = call_install("--yes", "--no-vscode", "--to", place)
    check("install again", (code, (place / "std" / "old.cat").exists()), (0, False))
    if IS_WINDOWS:
        check("the path has it once", install.read_windows_path()[0].count(str(place)), 1)

    if with_vscode:
        listed = install.run("", "code", *install.VSCODE_OPTIONS, "--list-extensions")
        check("the extension", install.EXTENSION in listed.split(), True)

    code, out = call_install("--remove", "--yes", *options)
    check("remove", (code, list(place.parent.iterdir()), install.is_on_path(place)), (0, [], False))
    if IS_WINDOWS:
        check("the path is as before", install.read_windows_path(), ("%USERPROFILE%\\tools;C:\\cats", 2))
    if with_vscode:
        listed = install.run("", "code", *install.VSCODE_OPTIONS, "--list-extensions")
        check("no extension", install.EXTENSION in listed.split(), False)
    check("remove again", call_install("--remove", "--yes", *options)[0], 1)


@contextlib.contextmanager
def stand_ins(folder):
    """Another path, another folder for links, and another profile of VS Code."""
    install.LINKS = folder / "bin"
    install.VSCODE_OPTIONS = ["--user-data-dir", str(folder / "user"), "--extensions-dir", str(folder / "extensions")]
    if not IS_WINDOWS:
        yield
        return
    import winreg
    install.ENVIRONMENT = f"Software\\catlang-test-{os.getpid()}"
    with winreg.CreateKey(winreg.HKEY_CURRENT_USER, install.ENVIRONMENT) as key:
        winreg.SetValueEx(key, "Path", 0, winreg.REG_EXPAND_SZ, "%USERPROFILE%\\tools;C:\\cats")
    try:
        yield
    finally:
        winreg.DeleteKey(winreg.HKEY_CURRENT_USER, install.ENVIRONMENT)


def test_generated_program(folder):
    """The program of make_program.py does the same in both kinds of builds, and is the same every time."""
    lines = make_program.make(folder / "program", 3000)
    check("the lines of the generated program", 2900 <= lines <= 3100, True)
    make_program.make(folder / "again", 3000)
    texts = [{path.name: path.read_text(encoding="utf-8") for path in (folder / name).iterdir()} for name in ("program", "again")]
    check("the generated program again", texts[0] == texts[1], True)
    debug, release = (catc("run", "program", *options, folder=folder) for options in (["--check-overflow"], ["--release"]))
    check("the generated program", (debug[0], debug[1].strip().isdigit(), debug[2]), (0, True, ""))
    check("the generated program, release build", release, debug)


def test_hidden_imports(folder):
    """Only the root of another package can be imported."""
    files = {"names/src/index.cat": "export import scopes.{Scope}\n", "names/src/scopes.cat": "", "names/src/parts/tree.cat": "",
             "names/tests/all.cat": "import names.{Scope}\nimport names.scopes\n",
             "check/src/index.cat": "import names\nimport names.{Scope}\nimport names.Scope\nimport std.text\nimport own.scopes\n",
             "check/src/own.cat": "import names.scopes.{Scope}\n    export import names.parts.tree\n// import names.scopes\n"}
    for name, text in files.items():
        (folder / "packages" / name).parent.mkdir(parents=True, exist_ok=True)
        (folder / "packages" / name).write_text(text, encoding="utf-8")
    names = {name: folder / "packages" / name for name in ("names", "check")}
    names["own"] = names["names"]
    found = [problem.split(": ")[0] for problem in hidden_imports([names["names"], names["check"]], names)]
    check("imports of hidden modules", found, ["packages/names/tests/all.cat:2", "packages/check/src/own.cat:1", "packages/check/src/own.cat:2"])


def main():
    with tempfile.TemporaryDirectory(prefix="catlang-tools-", ignore_cleanup_errors=True) as temporary:
        first, second, third, fourth, fifth, sixth, seventh, eighth, ninth, tenth, eleventh, twelfth, thirteenth, last = (Path(temporary).resolve() / name for name in "abcdefghijklmn")
        for folder in (first, second, third, fourth, fifth, sixth, seventh, eighth, ninth, tenth, eleventh, twelfth, thirteenth, last):
            folder.mkdir()
        with stand_ins(second), ThreadPoolExecutor() as pool:
            jobs = [pool.submit(test_command_line, first), pool.submit(test_readme, third), pool.submit(test_tests, fourth), pool.submit(test_libraries, fifth),
                    pool.submit(test_platforms, sixth), pool.submit(test_without_system, seventh), pool.submit(test_no_console, eighth), pool.submit(test_debug, ninth),
                    pool.submit(test_vectorized, tenth), pool.submit(test_lines, eleventh), pool.submit(test_generated_program, twelfth), pool.submit(test_known_conditions, thirteenth),
                    pool.submit(test_hidden_imports, last),
                    pool.submit(test_install, second, "--all" in sys.argv)]
            for job in jobs:
                if problem := job.exception():
                    failures.append("".join(traceback.format_exception(problem)))
    print("\n".join(failures))
    print(f"{count} checks of the tools, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
