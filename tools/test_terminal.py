"""Test std.terminal in a real terminal, which the ordinary tests do not have.

This starts tools/terminal/program.cat in a pseudo-terminal of the system, sends keys to it, and checks what it received and
whether it restored the terminal.

Usage: python tools/test_terminal.py [--program FILE]

FILE is the finished program. Without it, the script builds one. On Windows, run_tests.py must have built the compiler. For
another platform, `catc emit-c tools/terminal/program.cat --platform linux -o program.c` writes the C code.
"""
import os
import re
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
IS_WINDOWS = os.name == "nt"
LEAVE = b"\x1b[?1049l"

if IS_WINDOWS:
    import ctypes
    import msvcrt
    import threading
    from ctypes import wintypes as w

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)

    class Startup(ctypes.Structure):
        _fields_ = [("cb", w.DWORD), ("a", w.LPWSTR * 3), ("b", w.DWORD * 8), ("c", w.WORD * 2), ("d", ctypes.c_void_p),
                    ("handles", w.HANDLE * 3), ("attributes", ctypes.c_void_p)]

    class Process(ctypes.Structure):
        _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]

    kernel.CreatePseudoConsole.argtypes = [w.DWORD, w.HANDLE, w.HANDLE, w.DWORD, ctypes.POINTER(ctypes.c_void_p)]
    kernel.ResizePseudoConsole.argtypes = [ctypes.c_void_p, w.DWORD]
    kernel.ClosePseudoConsole.argtypes = [ctypes.c_void_p]
    kernel.UpdateProcThreadAttribute.argtypes = [ctypes.c_void_p, w.DWORD, ctypes.c_size_t, ctypes.c_void_p, ctypes.c_size_t,
                                                 ctypes.c_void_p, ctypes.c_void_p]
    kernel.TerminateProcess.argtypes = [w.HANDLE, w.UINT]
    kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
    kernel.GetExitCodeProcess.argtypes = [w.HANDLE, ctypes.POINTER(w.DWORD)]

    class Session:
        def __init__(self, args, size=(80, 24), env=None):
            in_read, in_write = os.pipe()
            out_read, out_write = os.pipe()
            self.console = ctypes.c_void_p()
            handle = msvcrt.get_osfhandle
            if kernel.CreatePseudoConsole(size[1] << 16 | size[0], handle(in_read), handle(out_write), 0, ctypes.byref(self.console)):
                raise OSError("no pseudo-console")
            length = ctypes.c_size_t()
            kernel.InitializeProcThreadAttributeList(None, 1, 0, ctypes.byref(length))
            self.attributes = ctypes.create_string_buffer(length.value)
            kernel.InitializeProcThreadAttributeList(self.attributes, 1, 0, ctypes.byref(length))
            kernel.UpdateProcThreadAttribute(self.attributes, 0, 0x20016, self.console, ctypes.sizeof(ctypes.c_void_p), None, None)
            startup = Startup(cb=ctypes.sizeof(Startup), attributes=ctypes.addressof(self.attributes))
            # Without this, the program would use the output of this script if that is a pipe.
            startup.b[7] = 0x100
            # Whoever started this script may have turned Ctrl+C off, which the program would inherit.
            kernel.SetConsoleCtrlHandler(None, False)
            self.info = Process()
            variables = {k: v for k, v in os.environ.items() if k != "WT_SESSION"} | (env or {})
            block = ctypes.create_unicode_buffer("".join(f"{k}={v}\0" for k, v in variables.items()) + "\0")
            line = ctypes.create_unicode_buffer(subprocess.list2cmdline([str(a) for a in args]))
            if not kernel.CreateProcessW(None, line, None, None, False, 0x80400, block, None, ctypes.byref(startup), ctypes.byref(self.info)):
                raise ctypes.WinError(ctypes.get_last_error())
            os.close(in_read)
            os.close(out_write)
            self.input, self.output, self.seen = in_write, out_read, b""
            self.thread = threading.Thread(target=self.collect, daemon=True)
            self.thread.start()

        def collect(self):
            while True:
                try:
                    data = os.read(self.output, 65536)
                except OSError:
                    return
                if not data:
                    return
                self.seen += data

        def send(self, data):
            os.write(self.input, data)

        def resize(self, columns, rows):
            kernel.ResizePseudoConsole(self.console, rows << 16 | columns)

        def update(self):
            time.sleep(0.01)

        def finish(self):
            """The exit code, or None if the program is still running after 10 seconds."""
            code = w.DWORD()
            if kernel.WaitForSingleObject(self.info.process, 10000) == 0:
                kernel.GetExitCodeProcess(self.info.process, ctypes.byref(code))
                result = code.value
            else:
                kernel.TerminateProcess(self.info.process, 1)
                result = None
            time.sleep(0.2)
            kernel.ClosePseudoConsole(self.console)
            self.thread.join(5)
            return result
else:
    import fcntl
    import pty
    import select
    import signal
    import struct
    import termios

    class Session:
        def __init__(self, args, size=(80, 24), env=None):
            self.master, slave = pty.openpty()
            self.resize(*size)
            self.before = termios.tcgetattr(slave)
            variables = {k: v for k, v in os.environ.items() if k not in ("COLORTERM", "WT_SESSION")} | {"TERM": "xterm-256color"} | (env or {})
            self.process = subprocess.Popen([str(a) for a in args], stdin=slave, stdout=slave, stderr=slave, env=variables,
                                            start_new_session=True, preexec_fn=lambda: fcntl.ioctl(0, termios.TIOCSCTTY, 0))
            self.slave, self.seen = slave, b""

        def send(self, data):
            os.write(self.master, data)

        def resize(self, columns, rows):
            fcntl.ioctl(self.master, termios.TIOCSWINSZ, struct.pack("HHHH", rows, columns, 0, 0))

        def update(self):
            if select.select([self.master], [], [], 0.01)[0]:
                self.seen += os.read(self.master, 65536)

        def finish(self):
            end = time.monotonic() + 10
            while self.process.poll() is None and time.monotonic() < end:
                self.update()
            code = self.process.poll()
            if code is None:
                self.process.kill()
                self.process.wait()
            for _ in range(10):
                self.update()
            self.is_restored = termios.tcgetattr(self.slave) == self.before
            os.close(self.slave)
            os.close(self.master)
            return code


def wait_for(session, text, seconds=10):
    end = time.monotonic() + seconds
    while text not in session.seen:
        if time.monotonic() > end:
            raise AssertionError(f"`{text}` did not appear, only {session.seen!r}")
        session.update()


def expect(what, actual, expected):
    if actual != expected:
        raise AssertionError(f"{what}:\n    expected {expected!r}\n    but got  {actual!r}")


def keys(program, mode, sent, expected, before=None, env=None):
    """Sends parts of the input one after the other, and compares the events that the program saw."""
    with tempfile.TemporaryDirectory() as folder:
        file = Path(folder) / "log"
        session = Session([program, mode, file], env=env)
        if before:
            before(session)
        wait_for(session, b"ready")
        for part in sent:
            if callable(part):
                part(session)
            else:
                session.send(part)
            # Escape is a key of its own only if nothing follows it.
            time.sleep(0.15)
        session.send(b"\x1b[24~" if mode != "kitty" else b"\x1b[57375u")
        expect("exit code", session.finish(), 0)
        log = file.read_text("utf-8").split("\n")[:-1]
        lines = [line.replace(" Pressed", "") for line in log]
        expect("events", lines, expected)
        check_restored(session, b"after")


def check_restored(session, after):
    left = session.seen.rfind(LEAVE)
    if IS_WINDOWS and left < 0:
        # Most versions of the pseudo-console draw the previous screen again instead of passing the code on.
        left = session.seen.rfind(b"before")
        if left < session.seen.find(b"\x1b[?2026"):
            left = -1
    if left < 0:
        raise AssertionError(f"the program did not leave its screen: {session.seen!r}")
    if after not in session.seen[left:]:
        raise AssertionError(f"`{after}` is not visible afterwards: {session.seen!r}")
    if not IS_WINDOWS and not session.is_restored:
        raise AssertionError("the settings of the terminal are not the same as before")


F12 = "Function(12)"
END = [F12, "80 24"]
PLAIN = [
    (b"a", ["Char(a)"]), (b"A", ["Char(A)"]), ("é€😀".encode(), ["Char(é)", "Char(€)", "Char(😀)"]),
    (b"\r\t\x7f", ["Enter", "Tab", "Backspace"]), (b"\x1b", ["Escape"]), (b"\x13", ["Ctrl+Char(s)"]),
    (b"\x1b[A\x1b[B\x1b[C\x1b[D", ["Up", "Down", "Right", "Left"]), (b"\x1b[1;5D", ["Ctrl+Left"]),
    (b"\x1b[1;2A", ["Shift+Up"]), (b"\x1b[H\x1b[F\x1b[5~\x1b[6~\x1b[2~\x1b[3~", ["Home", "End", "PageUp", "PageDown", "Insert", "Delete"]),
    (b"\x1bOP\x1b[15~", ["Function(1)", "Function(5)"]), (b"\x1b[Z", ["Shift+Tab"]), (b"\x1bx", ["Alt+Char(x)"]),
    (b"\x1b[1;3D", ["Alt+Left"]),
]
UNIX = [
    (b"\x00\x1a\x1c", ["Ctrl+Char( )", "Ctrl+Char(z)", "Ctrl+Char(\\)"]), (b"\x1bX", ["Alt+Shift+Char(x)"]), (b"\x1b\x1b[A", ["Alt+Up"]),
    (b"\x1b[", ["Alt+Char([)"]), (b"\x1bO", ["Alt+Shift+Char(o)"]), (b"\x1b\x1b", ["Alt+Escape"]), (b"\xff\xc3(", ["Char(\ufffd)", "Char(\ufffd)", "Char(()"]),
    (b"\x1b[[A\x1b[17;5~", ["Function(1)", "Ctrl+Function(6)"]), (b"\x1b[?25;1$y\x1b[200~z", ["Char(z)"]),
    # A code that arrives in two parts.
    (b"\xe2\x82", []), (b"\xac", ["Char(\ufffd)"] * 3),
    (b"\x1b[27;6;115~", ["Ctrl+Shift+Char(s)"]),
]
KITTY = [
    (b"\x1b[27u\x1b[105;5u\x1b[115;6u", ["Escape", "Ctrl+Char(i)", "Ctrl+Shift+Char(s)"]), (b"\x1b[97;9u", ["Super+Char(a)"]),
    (b"\x1b[57404u\x1b[57414u\x1b[57376u\x1b[57358u", ["Char(5)", "Enter", "Function(13)"]),
    (b"\x1b[1;65C\x1b[1;69C", ["Right", "Ctrl+Right"]),
]
RELEASES = [
    (b"\x1b[97;;97u\x1b[97;1:2;97u\x1b[97;1:3u", ["Char(a)", "Char(a) Repeated", "Char(a) Released"]),
    # Shift is released before the key.
    (b"\x1b[57441;2u\x1b[97:65;2;65u\x1b[57441;1:3u\x1b[97;1:3u", ["Char(A)", "Char(A) Released"]),
    (b"\x1b[1;1:1C\x1b[1;1:2C\x1b[1;1:3C", ["Right", "Right Repeated", "Right Released"]),
    (b"\x1b[13u\x1b[13;1:3u", ["Enter", "Enter Released"]), (b"\x1b[52:36;2;36u", ["Char($)"]),
]


def sent(cases):
    return [part for part, _ in cases], [line for _, lines in cases for line in lines]


def answer(text):
    def reply(session):
        wait_for(session, b"\x1b[c")
        session.send(text)
    return reply


def record(key, is_down, char=0, state=0):
    """A key in the form that Windows Terminal uses, which includes releases."""
    return f"\x1b[{key};0;{char};{int(is_down)};{state};1_".encode()


def test_keys(program):
    parts, expected = sent(PLAIN + ([] if IS_WINDOWS else UNIX))
    keys(program, "keys", parts, expected + END)


def test_poll(program):
    parts, expected = sent(PLAIN + ([] if IS_WINDOWS else UNIX))
    keys(program, "poll", parts, expected + [F12])


def test_resize(program):
    keys(program, "keys", [lambda s: s.resize(100, 30), b"a"], ["Resized", "Char(a)", F12, "100 30"])


def test_kitty(program):
    parts, expected = sent(PLAIN + KITTY)
    keys(program, "keys", parts, expected + END, answer(b"\x1b[?0u\x1b[?62c"))


def test_releases(program):
    parts, expected = sent(RELEASES)
    keys(program, "releases", parts, ["true"] + expected + END, answer(b"\x1b[?0u\x1b[?62c"))


def test_no_releases(program):
    keys(program, "releases", [b"a"], ["false", "Char(a)"] + END, None if IS_WINDOWS else answer(b"\x1b[?62c"))


def test_windows_releases(program):
    parts = [record(65, 1, 97) * 2 + record(65, 0, 97), record(16, 1, 0, 16) + record(65, 1, 65, 16) + record(16, 0) + record(65, 0, 97),
             record(73, 1, 9, 8) + record(73, 0, 9, 8), record(9, 1, 9) + record(9, 0, 9), record(81, 1, 64, 9) + record(81, 0, 64, 9)]
    expected = ["true", "Char(a)", "Char(a) Repeated", "Char(a) Released", "Char(A)", "Char(A) Released",
                "Ctrl+Char(i)", "Ctrl+Char(i) Released", "Tab", "Tab Released", "Char(@)", "Char(@) Released"] + END
    keys(program, "releases", parts, expected, env={"WT_SESSION": "test"})


def test_again(program):
    keys(program, "again", [b"a"], ["Char(a)"] + END)


def test_end(program):
    """The input ends when the terminal hangs up."""
    with tempfile.TemporaryDirectory() as folder:
        session = Session([program, "hang", Path(folder) / "log"])
        wait_for(session, b"ready")
        os.close(session.slave)
        os.close(session.master)
        expect("exit code", session.process.wait(10), -signal.SIGHUP)


def ends(program, mode, code, message, act=lambda session: None):
    session = Session([program, mode])
    # The pseudo-console of Windows does not show a screen that is only there for a moment.
    wait_for(session, b"ready" if mode == "hang" else b"before")
    act(session)
    expect("exit code", session.finish(), code)
    check_restored(session, message)


def test_stop(program):
    ends(program, "stop", 2, b"the reason")


def test_twice(program):
    ends(program, "twice", 2, b"already open")


def test_forget(program):
    ends(program, "forget", 0, b"")


def test_fail(program):
    ends(program, "fail", 1, b"does not exist")


def test_interrupt(program):
    ends(program, "hang", 0xC000013A if IS_WINDOWS else -signal.SIGINT, b"", lambda s: s.send(b"\x03"))


def test_interrupt_kitty(program):
    def interrupt(session):
        session.send(b"\x1b[?0u\x1b[?62c")
        wait_for(session, b"\x1b[>1u")
        session.send(b"\x1b[99;5u")
    ends(program, "hang", -signal.SIGINT, b"", interrupt)


def test_terminate(program):
    ends(program, "hang", -signal.SIGTERM, b"", lambda s: s.process.terminate())


def test_draw(program):
    def drawn(env):
        session = Session([program, "draw"], env=env)
        expect("exit code", session.finish(), 0)
        check_restored(session, b"after")
        return re.search(rb"\x1b\[\?2026h(.*)\x1b\[\?2026l\x1b\[\?2026l", session.seen, re.S)[1].decode()

    def codes(color, background, number):
        return ("\x1b[2J\x1b[H\x1b[3;5H\x1b[0;1;4;7;31mcafé 界" f"\x1b[0;94;{background}m2\x1b[0;{number}m\x1b[?25l")

    expect("exact colors", drawn({"COLORTERM": "truecolor"}), codes(31, "48;2;10;200;30", "38;5;200"))
    expect("256 colors", drawn({}), codes(31, "48;5;40", "38;5;200"))
    expect("16 colors", drawn({"TERM": "xterm"}), codes(31, "42", "95"))


def test_draw_windows(program):
    session = Session([program, "draw", "wait"])
    for part in ["café 界", "48;2;10;200;30"]:
        wait_for(session, part.encode())
    session.send(b"a")
    expect("exit code", session.finish(), 0)
    check_restored(session, b"after")


def test_modes(program):
    """The settings of a console on Windows are the same after every kind of end."""
    script = ("import ctypes,subprocess,sys\nk=ctypes.windll.kernel32\n"
              "def m():\n r=[]\n for h in (-10,-11):\n  n=ctypes.c_ulong(); k.GetConsoleMode(k.GetStdHandle(h),ctypes.byref(n)); r.append(n.value)\n return r\n"
              "a=m()\nfor x in ('draw','forget','stop','fail'):\n subprocess.run([sys.argv[1],x]); print('MODES',x,a==m(),flush=True)\n")
    session = Session([sys.executable, "-c", script, program])
    expect("exit code", session.finish(), 0)
    for mode in ("draw", "forget", "stop", "fail"):
        if f"MODES {mode} True".encode() not in session.seen:
            raise AssertionError(f"the settings are different after `{mode}`: {session.seen!r}")


BOTH = [test_keys, test_poll, test_resize, test_no_releases, test_again, test_stop, test_twice, test_forget, test_fail, test_interrupt]
TESTS = BOTH + ([test_windows_releases, test_draw_windows, test_modes] if IS_WINDOWS else
                [test_kitty, test_releases, test_end, test_interrupt_kitty, test_terminate, test_draw])


def main():
    args = sys.argv[1:]
    with tempfile.TemporaryDirectory() as folder:
        if args[:1] == ["--program"]:
            program = Path(args[1]).resolve()
        else:
            program = Path(folder) / ("program.exe" if IS_WINDOWS else "program")
            catc = ROOT / "compiler/bin/Release/net10.0/catc.dll"
            subprocess.run(["dotnet", catc, "build", ROOT / "tools/terminal/program.cat", "-o", program], check=True)

        def run(test):
            try:
                test(program)
            except (AssertionError, OSError) as problem:
                return f"{type(problem).__name__}: {problem}"

        with ThreadPoolExecutor(4) as pool:
            results = list(pool.map(run, TESTS))
    failures = [(test, problem) for test, problem in zip(TESTS, results) if problem]
    for test, problem in failures:
        print(f"FAIL {test.__name__}\n  {problem}")
    print(f"{len(TESTS)} terminal tests, {len(failures)} failures")
    return bool(failures)


if __name__ == "__main__":
    sys.exit(main())
