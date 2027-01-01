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
RELEASE, DEBUG = ["--release"], ["--check-overflow", "-g"]
# The exit code of a debug build of the compiler that has leaks. Every suite takes it for a failure, also where it expects a mistake.
LEAKED = 99
# The two ways in which a program ends: `exit`, which does not look for leaks, and the end of `main`, which only reports them.
ENDS = [("void cat_sys_exit(int32_t code) { exit(code); }",
         f"void cat_sys_exit(int32_t code) {{ exit(cat_report_leaks() ? {LEAKED} : code); }}"),
        ("\n    cat_report_leaks();\n", f"\n    if (cat_report_leaks()) return {LEAKED};\n")]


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


def fail_on_leaks(code):
    """Changes the C code of a debug build, so that the program ends with LEAKED if it has not freed everything at its end. All commands
    of `catc` have freed everything by then."""
    text = code.decode()
    for old, new in ENDS:
        if text.count(old) != 1:
            sys.exit(f"the C code no longer contains {old!r} once, which bootstrap.py replaces")
        text = text.replace(old, new)
    return text.encode()


def build_stage_1(version, purr=PURR, *options):
    run(*compilers.command(purr), "build", "--release", *options, cwd=PACKAGE, stdout=subprocess.DEVNULL)
    compilers.add_files(STAGE_1.parent, version)


def build_stage_2(version, is_debug=False, purr=PURR):
    """Needs stage 1. A debug build finds overflow, wrong uses of memory, and leaks, also when it ends with a mistake in a program. The C
    code stays next to the program, for test_bootstrap.py."""
    program, options = (CATLANG_DEBUG, DEBUG) if is_debug else (CATLANG, RELEASE)
    program.parent.mkdir(parents=True, exist_ok=True)
    code = program.with_suffix(".c")
    run(STAGE_1, "emit-c", *source(purr), *options, "-o", code)
    if is_debug:
        code.write_bytes(fail_on_leaks(code.read_bytes()))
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


def build(version, is_debug=False):
    """Builds both stages, so stage 2 is never the work of an old stage 1."""
    build_stage_1(version)
    return build_stage_2(version, is_debug)
