"""Check the examples with the compiler in CatLang, and play those that run in a terminal.

`purr` still has the compiler in F#, and `test_purr.py` checks the examples with that one. Here, `purr` only says what each example
consists of. The games with raylib need its C code, which is a Git submodule, so this only compiles their own C code. The game for
the Game Boy Advance is compiled for its processor.

Usage: python tools/test_examples.py
"""
import subprocess
import sys
import tempfile
import traceback
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import command
from test_names import packages
from test_terminal import Session, expect, wait_for

ESCAPE = b"\x1b"
SECONDS = 120


def run(*args):
    done = subprocess.run([str(a) for a in args], capture_output=True, stdin=subprocess.DEVNULL, timeout=SECONDS)
    return done.returncode, (done.stdout + done.stderr).decode("utf-8", "replace")


def snake(session):
    wait_for(session, b"Score 0")
    # The snake starts in the middle, and the wall is at most 8 steps above it.
    session.send(b"w")
    wait_for(session, b"Game over")
    session.send(b"q")
    # The console of Windows can write the space after it as a move of the cursor.
    return b"Your score:"


def prompt(session):
    wait_for(session, b"> ")
    session.send(b"hello\r")
    wait_for(session, b"You entered:")
    session.send(ESCAPE)


def paint(session):
    wait_for(session, b"Q: quit")
    session.send(b"3")
    session.send(b"q")


# What a player does in each example that needs only a terminal. The result is what the program prints at the end.
PLAYERS = {"examples/snake": snake, "examples/prompt": prompt, "examples/paint": paint}


def play(name, options, folder, *more):
    program = folder / f"{name.replace('/', '-')}{'-'.join(more)}.exe"
    expect("the build", run(*command(), "build", *options, *more, "-o", program), (0, ""))
    # Like test_terminal.py, which says how to control a terminal only for the others.
    if sys.platform == "darwin":
        return
    session = Session([program])
    last = PLAYERS[name](session) or b""
    expect("the exit code", session.finish(), 0)
    if last not in session.seen:
        raise AssertionError(f"`{last}` is missing in {session.seen!r}")


def compile_c(name, options, folder, *more):
    code = folder / f"{name.replace('/', '-')}{'-'.join(more)}.c"
    expect("the C code", run(*command(), "emit-c", *options, *more, "-o", code), (0, ""))
    target = [f"--target={options[options.index('--target') + 1]}", "-ffreestanding"] if "--target" in options else []
    expect("Clang", run("clang", "-std=c17", "-w", "-c", *target, code, "-o", code.with_suffix(".o")), (0, ""))


def test(name, options, folder):
    expect("the check", run(*command(), "check", *options), (0, ""))
    for more in ([], ["--release"]):
        (play if name in PLAYERS else compile_c)(name, options, folder, *more)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="examples-", ignore_cleanup_errors=True) as temporary:
        folder = Path(temporary).resolve()
        # A package without `main` is a library of another example.
        programs = [(name, options) for name, options in packages(folder)
                    if name.startswith("examples/") and (Path(options[0]) / "main.cat").exists()]
        failures = [f"there is no {name}" for name in PLAYERS.keys() - {name for name, _ in programs}]
        with ThreadPoolExecutor(4) as pool:
            jobs = [(name, pool.submit(test, name, options, folder)) for name, options in programs]
            for name, job in jobs:
                if problem := job.exception():
                    text = str(problem) if isinstance(problem, AssertionError) else "".join(traceback.format_exception(problem))
                    failures.append(f"FAIL {name}\n{text}")
    print("\n".join(failures), end="\n" if failures else "")
    print(f"{len(programs)} examples, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
