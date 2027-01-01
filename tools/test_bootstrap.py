"""Check that the compiler in CatLang compiles itself to the same C code.

Stage 1, which the compiler in F# built, makes the C code of stage 2. The tested compiler is stage 2, and the C code that it makes for
the same source is stage 3. A difference means that the compiler behaves differently after it was compiled with itself, or that its
output changes from run to run.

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
from compilers import ROOT, STAGE_1, TESTED

PLATFORMS = {"win32": "windows", "linux": "linux", "darwin": "macos"}
SUMS = ROOT / "build/self-hosting.txt"
SECONDS = 600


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
    SUMS.parent.mkdir(exist_ok=True)
    SUMS.write_text("".join(sums), encoding="utf-8", newline="\n")
    print(f"the C code of the compiler for {len(PLATFORMS)} platforms, {failures} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
