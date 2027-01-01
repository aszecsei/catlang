"""Compare every message of the two compilers for the programs in tests/.

The comments in a program contain only a part of each message, and its line. This compares each whole message with its column, the line of
the program below it, and the marker below that.

Usage: python tools/test_messages.py [part of a path ...]
"""
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

import compilers
from test_names import ROOT, test_programs

SECONDS = 60
PLACE = re.compile(r"(\S.*?\.cat):\d+:\d+: ")
LONG_PATH = """tests/3-memory/error_thread_variables_memory.cat:49:26: error: all threads would change the same memory through `long%s.next...`. \
Refer to a `global var` if this is intended
    global thread var long = chain(SHARED)                       // error: next...`. Refer to a `global var` if this is intended
                             ^"""
# The programs with other messages: the ones that only the compiler in CatLang has, and the ones that only the one in F# has.
DIFFERENCES = {
    # test_names.py has the same one. Only the types tell that `.Some(m)` does not continue the line before it.
    "tests/5-interfaces/error_leading_dot.cat": (["""tests/5-interfaces/error_leading_dot.cat:7:11: error: there is no variable `m`
        .Some(m)                   // error: To end a block with a variant, write `return .Some`
              ^"""], []),
    # The path in a message is cut at a length that counts the module in F#.
    "tests/3-memory/error_thread_variables_memory.cat": ([LONG_PATH % (".next!" * 16)], [LONG_PATH % (".next!" * 11)]),
}


def check(compiler, options):
    """How the compiler ends, and its messages for each file, in their order. What comes before the first message has the file `""`."""
    done = subprocess.run([*compilers.command(compiler), "check", *options], capture_output=True, stdin=subprocess.DEVNULL, timeout=SECONDS)
    text = done.stderr.decode("utf-8", "replace").replace("\r", "").replace("\\", "/")
    # The compiler in F# uses the encoding of the terminal, which does not have every character.
    text = re.sub(r"[^\x00-\x7f]+|\?+", "?", text.replace(f"{ROOT.as_posix()}/", ""))
    # The order of the files depends on how the system writes a path, so each file has its own list.
    messages = {"": []}
    own = messages[""]
    for line in text.splitlines():
        if start := PLACE.match(line):
            own = messages.setdefault(start[1], [])
            own.append(line)
        elif own:
            own[-1] += "\n" + line
        else:
            own.append(line)
    return done.returncode, messages


def differences(options, expected=([], [])):
    """What is different in the two compilers, apart from the expected messages."""
    (code, own), (other_code, other) = (check(compiler, options) for compiler in (compilers.CATLANG, compilers.FSHARP))
    found = []
    for compiler, messages, others, known in [("CatLang", own, other, expected[0]), ("F#", other, own, expected[1])]:
        for message in known:
            file = PLACE.match(message)[1]
            if message in messages.get(file, []) and message not in others.get(file, []):
                messages[file].remove(message)
            else:
                found.append(f"not a message of only {compiler}. Change DIFFERENCES: {message}")
    for file in sorted({*own, *other}):
        if (ours := own.get(file, [])) != (theirs := other.get(file, [])):
            only = [("CatLang", message) for message in ours if message not in theirs] + [("F#", message) for message in theirs if message not in ours]
            found += [f"only {compiler}: {message}" for compiler, message in only] or [f"{file}: the same messages in another order or number"]
    return found + ([f"CatLang ends with {code}, and F# with {other_code}"] if code != other_code else [])


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    programs = [(name, options) for name, options in test_programs() if not sys.argv[1:] or any(part in name for part in sys.argv[1:])]
    failures = 0
    with ThreadPoolExecutor() as pool:
        for (name, _), found in zip(programs, pool.map(lambda program: differences(program[1], DIFFERENCES.get(program[0], ([], []))), programs)):
            if found:
                failures += 1
                print(f"FAIL {name}\n  " + "\n  ".join(problem.replace("\n", "\n    ") for problem in found))
    missing = [] if sys.argv[1:] else sorted(DIFFERENCES.keys() - {name for name, _ in programs})
    for name in missing:
        print(f"FAIL {name}: DIFFERENCES has it, but it does not exist")
    failures += len(missing)
    print(f"{len(programs)} programs, {failures} failures")
    return 1 if failures or not programs else 0


if __name__ == "__main__":
    sys.exit(main())
