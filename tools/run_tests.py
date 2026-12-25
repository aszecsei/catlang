"""Build the compiler, and run the CatLang programs in tests/.

Comments in a program say what must happen:

    //> text             the program prints this line; they are compared in order
    // error: text       the compiler reports a mistake on this line that contains the text
    // stops: text       the program stops at this line, with a message that contains the text
    // fails: text       `main` returns this failure
    // options: --x      extra options for the compiler; must be the first line

A program with an `error` comment must have exactly those mistakes. Every other program runs twice: in a debug build and
in a release build.

Usage: python tools/run_tests.py [part of a path ...]
"""
import os
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATC = ROOT / "compiler/bin/Release/net10.0/catc.dll"
SECONDS = 60


def run(*args):
    done = subprocess.run([str(a) for a in args], capture_output=True, timeout=SECONDS, stdin=subprocess.DEVNULL)
    return done.returncode, done.stdout.decode("utf-8"), done.stderr.decode("utf-8", "replace")


def marked(lines, mark):
    """The text after a mark, with its line number."""
    pattern = re.compile(r"//\s?" + re.escape(mark) + r" ?(.*)$")
    return [(i, m[1].rstrip()) for i, line in enumerate(lines, 1) if (m := pattern.search(line))]


def check_errors(path, options, errors):
    code, _, stderr = run("dotnet", CATC, "check", path, *options)
    found = [(int(m[1]), m[2]) for m in re.finditer(r"^.*?:(\d+):\d+: error: (.*)$", stderr, re.M)]
    problems = [f"line {n}: missing error: {text}" for n, text in errors
                if not any(line == n and text in message for line, message in found)]
    lines = {n for n, _ in errors}
    problems += [f"line {n}: unexpected error: {message}" for n, message in found if n not in lines]
    if code != 1:
        problems.append(f"the compiler ended with {code}: {stderr.strip()[:300]}")
    return problems


def check_run(path, options, printed, stops, fails):
    code, stdout, stderr = run("dotnet", CATC, "run", path, *options)
    problems = []
    if stdout != "".join(text + "\n" for _, text in printed):
        problems.append(f"printed:\n{stdout}")
    if stops:
        line, text = stops[0]
        if code != 2 or f"{path.name}:{line}: stopped: " not in stderr or text not in stderr:
            problems.append(f"should stop at line {line} with {text!r}, but ended with {code}: {stderr.strip()[:300]}")
    elif fails:
        if code != 1 or stderr.strip() != fails[0][1]:
            problems.append(f"should fail with {fails[0][1]!r}, but ended with {code}: {stderr.strip()[:300]}")
    elif code != 0 or stderr:
        problems.append(f"ended with {code}: {stderr.strip()[:600]}")
    return problems


def test(path):
    lines = path.read_text(encoding="utf-8").splitlines()
    options = marked(lines[:1], "options:")
    options = options[0][1].split() if options else []
    errors = marked(lines, "error:")
    try:
        if errors:
            return check_errors(path, options, errors)
        printed, stops, fails = marked(lines, ">"), marked(lines, "stops:"), marked(lines, "fails:")
        return [f"{name} build: {problem}"
                for name, extra in (("debug", []), ("release", ["--release"]))
                for problem in check_run(path, options + extra, printed, stops, fails)]
    except subprocess.TimeoutExpired:
        return [f"took longer than {SECONDS} seconds"]


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    build = subprocess.run(["dotnet", "build", str(ROOT / "compiler/catc.fsproj"), "-c", "Release", "-v", "q", "--nologo"],
                           capture_output=True, text=True)
    if build.returncode:
        print(build.stdout)
        return 1

    failures = 0
    filters = sys.argv[1:]

    # Every sample and every code block in the documentation must parse, except for the ones that show mistakes.
    sources = sorted((ROOT / "examples").rglob("*.cat")) + sorted((ROOT / "docs").glob("*.md"))
    if not filters:
        _, _, stderr = run("dotnet", CATC, "parse", *sources)
        found = re.findall(r"^(.*?:\d+):\d+: error: (.*)\n    (.*)$", stderr, re.M)
        allowed = ("case .Bow(_) => 1", "var a: [4096]u8 ")
        for place, message, line in found:
            if not line.startswith(allowed):
                failures += 1
                print(f"FAIL {place}: {message}")

    tests = [p for p in sorted((ROOT / "tests").rglob("*.cat"))
             if not filters or any(f in p.relative_to(ROOT).as_posix() for f in filters)]
    with ThreadPoolExecutor(max(2, (os.cpu_count() or 2) // 2)) as pool:
        for path, problems in zip(tests, pool.map(test, tests)):
            if problems:
                failures += 1
                print(f"FAIL {path.relative_to(ROOT).as_posix()}")
                for problem in problems:
                    print("  " + problem.replace("\n", "\n    "))

    print(f"{len(tests)} test programs, {failures} failures")
    return 1 if failures or not tests else 0


if __name__ == "__main__":
    sys.exit(main())
