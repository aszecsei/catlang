"""Compare every message of the two compilers for the programs in tests/.

The comments in a program contain only a part of each message, and its line. This compares the whole text with the column.

Usage: python tools/test_messages.py [part of a path ...]
"""
import re
import subprocess
import sys
from collections import Counter
from concurrent.futures import ThreadPoolExecutor

import compilers
from test_names import test_programs

SECONDS = 60
# The programs with other messages, and why.
DIFFERENCES = {
    # test_names.py has the same one. Only the types tell that `.Some(m)` does not continue the line before it.
    "tests/5-interfaces/error_leading_dot.cat",
    # The path in a message is cut at a length that counts the module in F#.
    "tests/3-memory/error_thread_variables_memory.cat",
}


def check(compiler, options):
    done = subprocess.run([*compilers.command(compiler), "check", *options], capture_output=True, stdin=subprocess.DEVNULL, timeout=SECONDS)
    text = done.stderr.decode("utf-8", "replace").replace("\r", "").replace("\\", "/")
    # The compiler in F# uses the encoding of the terminal, which does not have every character.
    return done.returncode, re.sub(r"[^\x00-\x7f]+|\?+", "?", text).splitlines()


def differences(options):
    """The lines that only one of the compilers prints."""
    (code, own), (other_code, other) = (check(compiler, options) for compiler in (compilers.CATLANG, compilers.FSHARP))
    # The order of the files depends on how the system writes a path.
    own, other = Counter(own), Counter(other)
    found = [f"CatLang: {line}" for line in (own - other).elements()] + [f"F#:      {line}" for line in (other - own).elements()]
    return found + ([f"CatLang ends with {code}, and F# with {other_code}"] if code != other_code else [])


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    programs = [(name, options) for name, options in test_programs() if not sys.argv[1:] or any(part in name for part in sys.argv[1:])]
    failures = 0
    with ThreadPoolExecutor() as pool:
        for (name, _), found in zip(programs, pool.map(lambda program: differences(program[1]), programs)):
            if name in DIFFERENCES:
                found = [] if found else ["no longer different. Remove it from DIFFERENCES"]
            if found:
                failures += 1
                print(f"FAIL {name}\n  " + "\n  ".join(found))
    print(f"{len(programs)} programs, {failures} failures")
    return 1 if failures or not programs else 0


if __name__ == "__main__":
    sys.exit(main())
