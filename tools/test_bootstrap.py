"""Check that the compiler in CatLang compiles itself to the same C code.

Stage 1, which the compiler in F# built, makes the C code of stage 2. The tested compiler is stage 2, and the C code that it makes for
the same source is stage 3. A difference means that the compiler behaves differently after it was compiled with itself, or that its
output changes from run to run. Stage 3 also has to be the C code that stage 2 was really built from, which has other options in a debug
build. If the source has changed since then, `tools/dev.py` has to build stage 2 again first.

This also checks that a debug build of the compiler fails if it has leaks, with a small program that is changed in the same way.

The C code also must not depend on the computer. build/self-hosting.txt gets a checksum of it for each platform, which CI compares
between Windows, Linux, and macOS.

Usage: python tools/test_bootstrap.py
"""
import hashlib
import subprocess
import sys
import tempfile
from pathlib import Path

import bootstrap
from compilers import CATLANG_DEBUG, ROOT, STAGE_1, TESTED

PLATFORMS = {"win32": "windows", "linux": "linux", "darwin": "macos"}
SUMS = ROOT / "build/self-hosting.txt"
SECONDS = 600
ENDINGS = """import std.{List, args, exit}
fn main() {
    var words = args()
    var list = List<i32>.init()
    list.push(1)
    if words.next() != "leak" { list.free() }
    if words.next() == "exit" { exit(1) }
}
"""


def emit(program, options, output):
    done = subprocess.run([str(program), "emit-c", *options, "-o", str(output)], capture_output=True, stdin=subprocess.DEVNULL, timeout=SECONDS)
    # A debug build reports leaks here, although it ends with 0.
    if done.returncode or done.stdout or done.stderr:
        raise AssertionError(f"{program} ended with {done.returncode}: {(done.stdout + done.stderr).decode('utf-8', 'replace').strip()[-2000:]}")
    return output.read_bytes()


def first_difference(stage_2, stage_3):
    for number, (a, b) in enumerate(zip(stage_2.split(b"\n"), stage_3.split(b"\n")), 1):
        if a != b:
            return f"line {number}\n    stage 2: {a.decode()[:300]}\n    stage 3: {b.decode()[:300]}"
    return f"the length, {len(stage_2)} and {len(stage_3)} bytes"


def check_input(source, folder):
    """Compares stage 3 with the file that stage 2 was built from."""
    is_debug = TESTED == CATLANG_DEBUG
    code = emit(TESTED, [*source, *(bootstrap.DEBUG if is_debug else bootstrap.RELEASE)], folder / "stage3.c")
    if is_debug:
        code = bootstrap.fail_on_leaks(code)
    # Debuggers get the full paths of `std` and `core`, which each compiler has next to itself.
    built_from, code = (text.replace(f"{program.parent.as_posix()}/".encode(), b"")
                        for program, text in [(STAGE_1, TESTED.with_suffix(".c").read_bytes()), (TESTED, code)])
    if built_from != code:
        raise AssertionError(f"stage 2 was built from other code. The first difference is {first_difference(built_from, code)}")


def check_leaks(folder):
    """A leak has to change the exit code for both ways to end, and nothing else may."""
    file, code, program = folder / "endings.cat", folder / "endings.c", folder / "endings.exe"
    file.write_text(ENDINGS, encoding="utf-8")
    code.write_bytes(bootstrap.fail_on_leaks(emit(TESTED, [str(file)], code)))
    bootstrap.run(TESTED, "link", code, "-o", program)
    for words, expected in [(["free", "return"], 0), (["free", "exit"], 1), (["leak", "return"], bootstrap.LEAKED),
                            (["leak", "exit"], bootstrap.LEAKED)]:
        found = subprocess.run([str(program), *words], capture_output=True, timeout=SECONDS).returncode
        if found != expected:
            raise AssertionError(f"`{' '.join(words)}` ended with {found}, and should end with {expected}")


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    source, own = bootstrap.source(), PLATFORMS[sys.platform]
    sums, failures = [], 0
    with tempfile.TemporaryDirectory() as temporary:
        folder = Path(temporary)
        # One after the other, because each run needs over 2 GB.
        for platform in sorted(PLATFORMS.values()):
            for kind, options in [("release", ["--release"]), ("debug", ["--check-overflow"])]:
                if platform != own and kind == "debug":
                    continue
                options = [*source, *options, "--platform", platform]
                try:
                    code = emit(TESTED, options, folder / "stage3.c")
                    if platform == own and (expected := emit(STAGE_1, options, folder / "stage2.c")) != code:
                        raise AssertionError(f"stage 3 is different in {first_difference(expected, code)}")
                except (AssertionError, subprocess.TimeoutExpired) as problem:
                    failures += 1
                    print(f"FAIL {platform}, {kind}: {problem}")
                    continue
                if kind == "release":
                    sums.append(f"{platform} {hashlib.sha256(code).hexdigest()}\n")
        for what, check in [("the code of stage 2", lambda: check_input(source, folder)), ("leaks", lambda: check_leaks(folder))]:
            try:
                check()
            except (AssertionError, subprocess.TimeoutExpired) as problem:
                failures += 1
                print(f"FAIL {what}: {problem}")
    SUMS.parent.mkdir(exist_ok=True)
    SUMS.write_text("".join(sums), encoding="utf-8", newline="\n")
    print(f"the C code of the compiler for {len(PLATFORMS)} platforms, {failures} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
