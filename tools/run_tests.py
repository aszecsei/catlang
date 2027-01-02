"""Build the compiler, and run the CatLang programs in tests/.

Comments in a program say what must happen:

    //> text             the program prints this line; they are compared in order
    //< text             the program receives this line as input. It can contain escapes, such as `\\xC3`, and a line that
                         ends with `\\` has no line end
    // error: text       the compiler reports a mistake on this line that contains the text
    // warning: text     the compiler reports a warning on this line that contains the text
    // stops: text       the program stops at this line, with a message that contains the text
    // debug stops: text the same, but only a debug build detects the mistake, so the release build does not run
    // leaks: text       a debug build reports memory from this line that is never freed
    // fails: text       `main` returns this failure
    // options: --x      extra options for the compiler; must be the first line

A folder with a file `main.cat` is one program, and its other files can have comments too. `{dir}` in the options stands
for the folder, and `{temp}` for a new folder that is deleted afterwards. If the folder contains C files, the program
can use them with `@link("native")`.

A program must have exactly the warnings in its comments. One with an `error` comment must have exactly those mistakes. Every other program runs twice: in a debug build and
in a release build. With `--interpret`, it runs once without being compiled, which only the compiler in CatLang can do. The programs in
NOT_INTERPRETED must be exactly the ones that the interpreter cannot run.

Usage: python tools/run_tests.py [--no-build] [--interpret] [part of a path ...]
"""
import os
import re
import shutil
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import IS_CATLANG, command

ROOT = Path(__file__).resolve().parent.parent
SECONDS = 60
# What `interpret` says about a program that it cannot run.
CANNOT_INTERPRET = re.compile(r"stopped: the interpreter cannot call the function `\w+`$|^`interpret` cannot run tests$", re.M)
# The programs in tests/ for which it says this. They call functions of C or of the system, or are programs of tests.
NOT_INTERPRETED = {
    "3-memory/computed_aliases.cat", "3-memory/thread_variables_memory.cat",
    "6-programs/bits", "6-programs/c_function_inference.cat", "6-programs/c_library", "6-programs/libc.cat", "6-programs/link_condition.cat",
    "6-programs/packed_structs", "6-programs/tests_equal.cat", "6-programs/tests_fail.cat", "6-programs/tests_list.cat",
    "6-programs/tests_of_library", "6-programs/tests_run.cat", "6-programs/tests_setup.cat", "6-programs/tests_shows.cat",
    "6-programs/tests_shows_frees.cat", "6-programs/tests_teardown_after_failure.cat", "6-programs/thread_variables", "6-programs/unused_library.cat",
    "7-library/atomics.cat", "7-library/crypto.cat", "7-library/file_reader.cat", "7-library/files.cat", "7-library/input.cat",
    "7-library/input_last_line.cat", "7-library/move_file.cat", "7-library/numbers.cat", "7-library/processes.cat", "7-library/replace_file.cat", "7-library/system.cat",
    "7-library/terminal_missing.cat", "7-library/thread_not_joined.cat", "7-library/thread_stack.cat", "7-library/thread_variables.cat",
    "7-library/threads.cat",
    "8-math/colors.cat", "8-math/matrices.cat", "8-math/quaternions.cat", "8-math/vectors.cat",
}


def run(*args, given=b""):
    done = subprocess.run([str(a) for a in args], capture_output=True, timeout=SECONDS, input=given)
    return done.returncode, done.stdout.decode("utf-8"), done.stderr.decode("utf-8", "replace")


def marked(files, mark):
    """The text after a mark, with its file and line number."""
    pattern = re.compile(r"//\s?" + re.escape(mark) + r" ?(.*)$")
    return [((name, i), m[1].rstrip())
            for name, lines in files for i, line in enumerate(lines, 1) if (m := pattern.search(line))]


def input_from(lines):
    """The bytes that the `//<` comments stand for."""
    given = b""
    for _, text in marked(lines, "<"):
        has_end = not text.endswith("\\")
        text = text if has_end else text[:-1]
        given += text.encode("utf-8").decode("unicode_escape").encode("latin-1") + (b"\n" if has_end else b"")
    return given


def place(line):
    return f"{line[0]} line {line[1]}"


def build_native(sources, folder):
    """A C library called `native`."""
    objects = []
    for source in sources:
        objects.append(Path(folder) / (source.stem + ".o"))
        subprocess.run(["clang", "-c", "-O1", str(source), "-o", str(objects[-1])], check=True)
    library = Path(folder) / ("native.lib" if os.name == "nt" else "libnative.a")
    # Linux and macOS have `ar`, but not always `llvm-ar`.
    archiver = shutil.which("llvm-ar") or "ar"
    subprocess.run([archiver, "rcs", str(library), *map(str, objects)], check=True)


def compare_reports(kind, stderr, expected):
    """The differences between the errors or warnings of the compiler and the ones in the comments."""
    found = [((Path(m[1]).name, int(m[2])), m[3])
             for m in re.finditer(rf"^(.*?):(\d+):\d+: {kind}: (.*)$", stderr, re.M)]
    problems = [f"{place(n)}: missing {kind}: {text}" for n, text in expected
                if not any(line == n and text in message for line, message in found)]
    lines = {n for n, _ in expected}
    return problems + [f"{place(n)}: unexpected {kind}: {message}" for n, message in found if n not in lines]


def check_errors(path, options, errors, warnings):
    code, _, stderr = run(*command(), "check", path, *options)
    problems = compare_reports("error", stderr, errors) + compare_reports("warning", stderr, warnings)
    if code != 1:
        problems.append(f"the compiler ended with {code}: {stderr.strip()[:300]}")
    return problems


def check_run(path, options, given, printed, stops, fails, warnings, leaks=(), word="run"):
    """The problems of a program, or `None` if the interpreter cannot run it."""
    code, stdout, stderr = run(*command(), word, path, *options, given=given)
    if word == "interpret" and code and CANNOT_INTERPRET.search(stderr):
        return None
    problems = compare_reports("warning", stderr, warnings)
    # The rest of the output is from the program. A warning also shows its line and a marker.
    stderr = re.sub(r"^.*?:\d+:\d+: warning: .*\r?\n.*\r?\n.*\r?\n", "", stderr, flags=re.M)
    if stdout != "".join(text + "\n" for _, text in printed):
        problems.append(f"printed:\n{stdout}")
    if stops:
        line, text = stops[0]
        # A release build does not know which line called a function of core.cat.
        has_place = f"{line[0]}:{line[1]}: stopped: " in stderr or "--release" in options and stderr.startswith("stopped: ")
        if code != 2 or not has_place or text not in stderr:
            problems.append(f"should stop at {place(line)} with {text!r}, but ended with {code}: {stderr.strip()[:300]}")
    elif fails:
        if code != 1 or stderr.strip() != fails[0][1]:
            problems.append(f"should fail with {fails[0][1]!r}, but ended with {code}: {stderr.strip()[:300]}")
    elif leaks:
        wanted = sorted(f"{line[0]}:{line[1]}: leaked: {text}" for line, text in leaks)
        if code != 0 or sorted(Path(m).name for m in stderr.splitlines()) != wanted:
            problems.append(f"should leak {wanted}, but ended with {code}: {stderr.strip()[:300]}")
    elif code != 0 or stderr:
        problems.append(f"ended with {code}: {stderr.strip()[:600]}")
    return problems


def test(path):
    paths = [path] if path.is_file() else [path / "main.cat"] + sorted(p for p in path.rglob("*.cat") if p != path / "main.cat")
    lines = [(p.name, p.read_text(encoding="utf-8").splitlines()) for p in paths]
    options = marked([(name, text[:1]) for name, text in lines[:1]], "options:")
    options = options[0][1].replace("{dir}", str(path)).split() if options else []
    errors = marked(lines, "error:")
    sources = sorted(path.glob("*.c")) if path.is_dir() else []
    # Another program could still use a file there.
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder, tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as cache:
        options = [option.replace("{temp}", folder) for option in options]
        if sources:
            build_native(sources, folder)
            options = ["-L", folder] + options
        if IS_CATLANG:
            # The results of all programs together would need over 1 GB.
            options = ["--cache", cache] + options
        return check(path, lines, options, errors)


def check(path, lines, options, errors):
    try:
        warnings = marked(lines, "warning:")
        if errors:
            return check_errors(path, options, errors, warnings)
        printed, stops, fails = marked(lines, ">"), marked(lines, "stops:"), marked(lines, "fails:")
        debug_stops, leaks = marked(lines, "debug stops:"), marked(lines, "leaks:")
        given = input_from(lines)
        if "--interpret" in sys.argv:
            problems = check_run(path, options, given, printed, stops or debug_stops, fails, warnings, leaks, "interpret")
            is_expected = path.relative_to(ROOT / "tests").as_posix() in NOT_INTERPRETED
            if problems is None and not is_expected:
                return ["the interpreter cannot run this. If that is right, add it to NOT_INTERPRETED"]
            if problems is not None and is_expected:
                return ["the interpreter runs this now. Remove it from NOT_INTERPRETED"] + problems
            return problems
        problems = [f"debug build: {problem}" for problem in check_run(path, options, given, printed, stops or debug_stops, fails, warnings, leaks)]
        # What a release build does after a mistake that only a debug build detects is undefined.
        if not debug_stops:
            problems += [f"release build: {problem}" for problem in check_run(path, ["--release"] + options, given, printed, stops, fails, warnings)]
        return problems
    except subprocess.TimeoutExpired:
        return [f"took longer than {SECONDS} seconds"]


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    if "--no-build" not in sys.argv:
        build = subprocess.run(["dotnet", "build", str(ROOT / "compiler/catc.fsproj"), "-c", "Release", "-v", "q", "--nologo"],
                               capture_output=True, text=True)
        if build.returncode:
            print(build.stdout)
            return 1

    failures = left_out = 0
    filters = [part for part in sys.argv[1:] if part not in ("--no-build", "--interpret")]

    # Every sample must parse. check_docs.py does the same for the documentation.
    if not filters:
        _, _, stderr = run(*command(), "parse", *sorted((ROOT / "examples").rglob("*.cat")))
        for place, message in re.findall(r"^(.*?:\d+):\d+: error: (.*)$", stderr, re.M):
            failures += 1
            print(f"FAIL {place}: {message}")

    programs = {next((folder for folder in p.parents if (folder / "main.cat").exists()), p)
                for p in (ROOT / "tests").rglob("*.cat")}
    tests = [p for p in sorted(programs)
             if not filters or any(f in p.relative_to(ROOT).as_posix() for f in filters)]
    with ThreadPoolExecutor(max(2, (os.cpu_count() or 2) // 2)) as pool:
        if missing := [name for name in sorted(NOT_INTERPRETED) if not (ROOT / "tests" / name).exists()]:
            failures += 1
            print(f"FAIL NOT_INTERPRETED has programs that do not exist: {', '.join(missing)}")
        for path, problems in zip(tests, pool.map(test, tests)):
            left_out += problems is None
            if problems:
                failures += 1
                print(f"FAIL {path.relative_to(ROOT).as_posix()}")
                for problem in problems:
                    print("  " + problem.replace("\n", "\n    "))

    print(f"{len(tests) - left_out} test programs, {failures} failures" + (f", {left_out} not interpreted" if left_out else ""))
    return 1 if failures or not tests else 0


if __name__ == "__main__":
    sys.exit(main())
