"""Measure how fast the compiler is, with the program that make_program.py writes and with a small one.

The table of the generated program has the cases of the speed budgets. The compiler in F# keeps nothing between two runs, so an
unchanged program takes as long as a new one. The one in CatLang has a cache, and is measured with and without it. It has no server
for editors. Clang and the linker are measured on their own, because a budget is only for `catc` itself. Nothing else
should run at the same time. It takes about a minute and a half.

Usage: python tools/dev.py [--compiler cat] measure [--lines 30000] [--repeat 3]
"""
import argparse
import os
import platform
import re
import statistics
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import make_program
from compilers import IS_CATLANG, ROOT, command
from lsp_client import Client

IS_WINDOWS = os.name == "nt"
SMALL = ROOT / "examples/snake/src"
# For a run that starts from nothing.
COLD = ["--no-cache"] if IS_CATLANG else []


def largest_memory(process):
    """The largest amount of memory that a finished process had, in MB."""
    if not IS_WINDOWS:
        _, status, usage = os.wait4(process.pid, 0)
        process.returncode = os.waitstatus_to_exitcode(status)
        # Linux counts in KB, and macOS in bytes.
        return usage.ru_maxrss / (1024 * 1024 if sys.platform == "darwin" else 1024)
    import ctypes
    from ctypes import wintypes

    class Counters(ctypes.Structure):
        _fields_ = [("size", wintypes.DWORD), ("faults", wintypes.DWORD), *((f"n{i}", ctypes.c_size_t) for i in range(8))]

    process.wait()
    counters = Counters(size=ctypes.sizeof(Counters))
    ask = ctypes.WinDLL("psapi").GetProcessMemoryInfo
    ask.argtypes = [wintypes.HANDLE, ctypes.POINTER(Counters), wintypes.DWORD]
    # The first of the eight numbers is the peak of the working set.
    return counters.n0 / 1024 / 1024 if ask(int(process._handle), counters, counters.size) else 0


def run(*args):
    """The seconds and the memory of a program, which has to succeed."""
    started = time.perf_counter()
    process = subprocess.Popen([str(arg) for arg in args], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    # A program that waits for its messages to be read would never end.
    messages = process.stderr.read()
    memory = largest_memory(process)
    seconds = time.perf_counter() - started
    if process.returncode:
        sys.exit(f"{' '.join(map(str, args))}\nended with {process.returncode}: {messages.decode('utf-8', 'replace')[:2000]}")
    return seconds, memory


def first_message(*args):
    """The seconds until a compiler reports the first mistake, and its memory."""
    started = time.perf_counter()
    process = subprocess.Popen([str(arg) for arg in args], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    message = process.stderr.readline()
    seconds = time.perf_counter() - started
    process.stderr.read()
    memory = largest_memory(process)
    if b": error: " not in message:
        sys.exit(f"{' '.join(map(str, args))}\ndid not report a mistake first: {message!r}")
    return seconds, memory


def replace(path, pattern, text):
    """Replaces the one place that a pattern describes."""
    code, count = re.subn(pattern, text, path.read_text(encoding="utf-8"))
    assert count == 1, f"{path} has {count} places like {pattern}"
    path.write_text(code, encoding="utf-8", newline="\n")


def show(title, rows):
    width = max(len(name) for name, *_ in rows)
    print(f"\n{title}")
    for name, seconds, memory in rows:
        unit = f"{statistics.median(seconds) * 1000:8.0f} ms   from {min(seconds) * 1000:.0f} to {max(seconds) * 1000:.0f}"
        print(f"  {name:<{width}} {unit}" + (f", {memory:.0f} MB" if memory else ""), flush=True)


def measure(program, folder, repeat):
    """The cases of a cold run, and of one after a change in a module in the middle."""
    part = sorted(program.glob("part_*.cat"), key=lambda path: int(path.stem[5:]))
    part = part[len(part) // 2]
    n = part.stem[5:]
    output = folder / "program.c"
    rows = {}

    def add(name, *args, start=run):
        seconds, memory = start(*args)
        times, most = rows.get(name, ([], 0))
        rows[name] = [*times, seconds], max(most, memory)

    catc = command()
    run(*catc, "check", program)
    for i in range(repeat):
        if IS_CATLANG:
            add("without a cache, check", *catc, "check", program, *COLD)
            add("without a cache, C code", *catc, "emit-c", program, "-g", "-o", output, *COLD)
            add("without a cache, C code, one thread", *catc, "emit-c", program, "-g", "-o", output, *COLD, "--threads", 1)
            # The compiler keeps no answer about files that were changed a moment ago.
            time.sleep(2.1)
            run(*catc, "check", program)
        add("nothing changed, check", *catc, "check", program)
        if IS_CATLANG:
            run(*catc, "emit-c", program, "-g", "-o", output)
        add("nothing changed, C code", *catc, "emit-c", program, "-g", "-o", output)
        replace(part, r"case \.Empty => \d+\n", f"case .Empty => {i}\n")
        add("one body changed, check", *catc, "check", program)
        add("one body changed, C code", *catc, "emit-c", program, "-g", "-o", output)
        replace(part, r"case \.Empty => \d+\n", f'case .Empty => "{i}"\n')
        add("mistake in one body, first message", *catc, "check", program, start=first_message)
        replace(part, r'case \.Empty => "\d+"\n', f"case .Empty => {i}\n")
        replace(part, rf"fn mix_{n}\(value: u64.*?\) -> u64", f"fn mix_{n}(value: u64, extra: u64 = {i}) -> u64")
        add("one signature changed, check", *catc, "check", program)
    return [(name, *row) for name, row in rows.items()], output


def measure_clang(source, folder, repeat):
    """What Clang does with the C code of a build with lines for a debugger, and of a release build."""
    options = ["-std=c17", "-w", "-ffp-contract=off", "-fno-strict-aliasing"]
    release = folder / "release.c"
    run(*command(), "emit-c", folder / "program", "--release", "-o", release, *COLD)
    debug = [run("clang", *options, "-O0", "-g", "-c", source, "-o", folder / "debug.o")[0] for _ in range(repeat)]
    libraries = [] if IS_WINDOWS else ["-lm", "-pthread"]
    link = [run("clang", "-g", folder / "debug.o", "-o", folder / "debug.exe", *libraries)[0] for _ in range(repeat)]
    # This one takes long, and once is enough to compare it with the others.
    return [("Clang, debug build", debug, 0), ("linker, debug build", link, 0),
            ("Clang, release build", [run("clang", *options, "-O2", "-c", release, "-o", folder / "release.o")[0]], 0)]


def measure_editor(program, repeat):
    """The time from a key to the list of names, and to the colors, which need a finished check. The file has 2,000 lines."""
    client = Client(program)
    path = program / "part_0.cat"
    text = path.read_text(encoding="utf-8")
    client.open(path, text)
    client.mistakes(path)
    lines = text.split("\n")
    at = next(i for i, line in enumerate(lines) if line.startswith("    defer tree.free()"))
    names, checks = [], []
    for i in range(repeat):
        started = time.perf_counter()
        client.change(path, "\n".join([*lines[:at], "    tree.", *lines[at:]]))
        offered = client.offers(path, (at, 9))
        names.append(time.perf_counter() - started)
        assert "value" in offered, "the list has to contain the methods of the tree"
        started = time.perf_counter()
        client.change(path, "\n".join([*lines[:at], f"    let number = {i}", *lines[at:]]))
        client.mistakes(path)
        checks.append(time.perf_counter() - started)
    client.stop()
    return [("completion after a key", names, 0), ("messages after a key", checks, 0)]


def alias_programs():
    """Programs with aliases that lead to very large types, in which the same parts occur again and again."""
    box, pair = "struct Box<T> { value: ?*T }", "struct Pair<A, B> { first: ?*A, second: ?*B }"
    for name, count, struct, first, other, args in [
            ("512 aliases, each in a struct", 512, box, "Box<T>", "Box<{0}<T>>", "<T>"),
            ("11 aliases, each twice in itself", 12, box, "Box<T>", "{0}<{0}<T>>", "<T>"),
            ("16 aliases, each twice side by side", 17, pair, "Pair<T, T>", "Pair<{0}<T>, {0}<T>>", "<T>"),
            ("1,536 aliases of the same type", 1536, "", "i32", "{0}", "")]:
        aliases = [f"type A{i}{args} = {other.format(f'A{i - 1}') if i else first}" for i in range(count)]
        last = f"A{count - 1}{args.replace('T', 'i32')}"
        yield name, "\n".join([struct, *aliases, "fn main() {", f"    let x: ?*{last} = .None", "    _ = x", "}", ""])


def measure_aliases(folder, repeat):
    rows = []
    for name, text in alias_programs():
        path = folder / "aliases.cat"
        path.write_text(text, encoding="utf-8", newline="\n")
        runs = [run(*command(), "check", path, *COLD) for _ in range(repeat)]
        rows.append((name, [seconds for seconds, _ in runs], max(memory for _, memory in runs)))
    return rows


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="Measure how fast the compiler is.")
    parser.add_argument("--lines", type=int, default=30000)
    parser.add_argument("--repeat", type=int, default=3)
    args = parser.parse_args()
    # Windows gives the folder a short name for some users, which a file in a message does not have.
    with tempfile.TemporaryDirectory() as name:
        folder = Path(name).resolve()
        lines = make_program.make(folder / "program", args.lines)
        print(f"{platform.system()} {platform.machine()}, {os.cpu_count()} processors, {command()[-1]}")
        # The first run of a program also reads it from the disk.
        run(*command(), "check", SMALL)
        small = [run(*command(), "check", SMALL, *COLD) for _ in range(args.repeat)]
        show(f"{SMALL.relative_to(ROOT).as_posix()}, {sum(p.read_text(encoding='utf-8').count(chr(10)) for p in SMALL.rglob('*.cat'))} lines",
             [("check", [seconds for seconds, _ in small], max(memory for _, memory in small))])
        show("types that are nested deeply through aliases, check", measure_aliases(folder, args.repeat))
        rows, source = measure(folder / "program", folder, args.repeat)
        show(f"the generated program, {lines} lines", rows)
        show("Clang and the linker, for the generated program", measure_clang(source, folder, args.repeat))
        if IS_CATLANG:
            return
        show("the editor, with a file of 2,000 lines in the generated program", measure_editor(folder / "program", args.repeat))
        make_program.make(folder / "one", make_program.LARGE)
        show("the editor, with a program of only this file", measure_editor(folder / "one", args.repeat))


if __name__ == "__main__":
    main()
