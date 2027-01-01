"""Build the compiler in CatLang with itself.

The compiler in F# builds stage 1, which contains C code from the compiler in F#. Stage 1 then builds stage 2 from the same source.
Stage 2 is the one that the suites test, and that the nightly release has as `catc-next`. `test_bootstrap.py` checks that it gives the
same C code for its own source again.

`tools/dev.py --compiler cat` calls this. Only one stage at a time compiles the source, because that takes over 2 GB of memory, and
twice as much in a debug build.
"""
import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

import compilers
from compilers import CATLANG, CATLANG_DEBUG, ROOT, STAGE_1

PACKAGE = ROOT / "packages/catc"
PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
DEBUG = ["--check-overflow", "-g"]
# How a program ends before `main` returns. This leaves out the search for leaks.
EXIT = "void cat_sys_exit(int32_t code) { exit(code); }"
EXIT_WITH_LEAKS = "void cat_sys_exit(int32_t code) { cat_report_leaks(); exit(code); }"


def run(*command, **more):
    done = subprocess.run([str(part) for part in command], **more)
    if done.returncode:
        sys.exit(f"`{' '.join(str(part) for part in command)}` ended with {done.returncode}")
    return done


def source(purr=PURR):
    """The source of the compiler with its libraries, as arguments for `catc`."""
    done = run(*compilers.command(purr), "describe", cwd=PACKAGE, stdout=subprocess.PIPE)
    package = json.loads(done.stdout)
    libraries = PACKAGE / "build/stage2/libraries.json"
    libraries.parent.mkdir(parents=True, exist_ok=True)
    libraries.write_text(json.dumps(package["forProgram"]), encoding="utf-8")
    return [package["source"], "--libraries", str(libraries)]


def build_stage_1(version, purr=PURR, *options):
    run(*compilers.command(purr), "build", "--release", *options, cwd=PACKAGE, stdout=subprocess.DEVNULL)
    compilers.add_files(STAGE_1.parent, version)


def build_stage_2(version, is_debug=False, purr=PURR):
    """Needs stage 1. A debug build finds overflow, wrong uses of memory, and leaks, also when it ends with a mistake in a program."""
    program, options = (CATLANG_DEBUG, DEBUG) if is_debug else (CATLANG, ["--release"])
    program.parent.mkdir(parents=True, exist_ok=True)
    code = program.with_suffix(".c")
    run(STAGE_1, "emit-c", *source(purr), *options, "-o", code)
    if is_debug:
        text = code.read_bytes().decode()
        # All commands of `catc` have freed everything when they end, so what is left then is a leak.
        if text.count(EXIT) != 1:
            sys.exit(f"system.c no longer contains `{EXIT}`, which bootstrap.py replaces")
        code.write_bytes(text.replace(EXIT, EXIT_WITH_LEAKS).encode())
    # Clang needs most of the time, and the C code contains everything that it reads.
    clang = run(os.environ.get("CATC_CLANG", "clang"), "--version", stdout=subprocess.PIPE).stdout
    key = hashlib.sha256(code.read_bytes() + clang + " ".join(options).encode()).hexdigest()
    made_from = program.parent / "made_from.txt"
    if not program.exists() or not made_from.exists() or made_from.read_text() != key:
        made_from.unlink(missing_ok=True)
        run(STAGE_1, "link", code, *options, "-o", program)
        made_from.write_text(key)
    compilers.add_files(program.parent, version)
    return program
