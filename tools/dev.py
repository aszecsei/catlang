"""Work on `catc` and `purr`. Every command first builds both from this repository. The installed `catc` stays as it is.

Usage: python tools/dev.py test [--all]        runs every suite. --all also runs the long versions, which take over 20 minutes
       python tools/dev.py test --docs         runs only the suites that read docs/
       python tools/dev.py test loops ...      runs the test programs with "loops" in their path
       python tools/dev.py run <arguments>     is the same as `catc run <arguments>`
       python tools/dev.py catc <arguments>    is the same as `catc <arguments>`
       python tools/dev.py purr <arguments>    is the same as `purr <arguments>`, for the package around the current folder
       python tools/dev.py code [folder]       opens VS Code with the extension and the compiler of this repository
       python tools/dev.py measure             measures how fast the compiler is, in a minute and a half

`--compiler cat` before the command uses the compiler in CatLang, from packages/catc, instead of the one in F#. It is built by itself,
as tools/bootstrap.py describes. `test` then runs only the suites that this compiler has to pass. `--compiler cat-debug` is the same with
a debug build, which takes about twice as long, and reports overflow, wrong uses of memory, and leaks in the compiler.
"""
import os
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

import bootstrap
import compilers
from bootstrap import PURR
from compilers import ROOT

EXTENSION = ROOT / "editors/vscode"

# The suites that a change in docs/ can break. For a pull request that changes nothing else, CI runs only these.
DOCUMENT_SUITES = {"grammar", "documents"}

# What the compiler in CatLang has to pass, in the form of `suites`. This list only grows, until it has everything that `suites` gives.
# The server for editors, and `purr` with its packages, still have the compiler in F#. "syntax", "names", and "messages"
# compare the two compilers, and only this one compiles itself and has an interpreter, so they are only here. `test_purr.py` checks the examples with the other one.
CATLANG_SUITES = [("self-hosting", ["test_bootstrap.py"]), ("grammar", ["check_grammar.py"]), ("documents", ["check_docs.py"]), ("syntax", ["test_syntax.py"]),
                  ("names", ["test_names.py"]), ("messages", ["test_messages.py"]), ("test programs", ["run_tests.py", "--no-build"]),
                  ("interpreter", ["run_tests.py", "--no-build", "--interpret"]), ("cache", ["test_cache.py"]), ("tools", ["test_tools.py"]),
                  ("examples", ["test_examples.py"]), *([("terminal", ["test_terminal.py"])] if sys.platform != "darwin" else [])]

# These run after the others, one at a time. The first one needs several GB of memory, and the second one sends keys that have to
# arrive in time, and neither works well beside other suites.
ALONE = {"self-hosting", "terminal"}


def suites(is_all):
    """The name of each suite, with its script and its options."""
    size = "--all" if is_all else "--quick"
    found = [("test programs", ["run_tests.py", "--no-build"]), ("grammar", ["check_grammar.py"]),
             ("documents", ["check_docs.py"]),
             ("language server", ["test_lsp.py", size]), ("references", ["test_references.py", size]),
             ("purr", ["test_purr.py"]), ("packages", ["test_packages.py"]),
             ("tools", ["test_tools.py", *(["--all"] if is_all else [])])]
    if sys.platform != "darwin":
        found.append(("terminal", ["test_terminal.py"]))
    if shutil.which("code"):
        found.append(("highlighting", ["check_highlighting.py"]))
    return found


def build():
    """Builds the chosen compiler. The one in CatLang needs the one in F#."""
    # This also builds the compiler, because `purr` refers to it.
    done = subprocess.run(["dotnet", "build", str(ROOT / "purr/purr.fsproj"), "-c", "Release", "-v", "q", "--nologo"],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")
    if done.returncode:
        sys.exit(done.stdout + done.stderr)
    if is_catlang():
        bootstrap.build(compilers.own_version(), is_debug=is_debug())


def is_catlang():
    return os.environ.get(compilers.VARIABLE) in (str(compilers.CATLANG), str(compilers.CATLANG_DEBUG))


def is_debug():
    return os.environ.get(compilers.VARIABLE) == str(compilers.CATLANG_DEBUG)


def test(args):
    build()
    parts = [arg for arg in args if arg not in ("--all", "--docs")]
    if parts:
        return subprocess.run([sys.executable, str(ROOT / "tools/run_tests.py"), "--no-build", *parts]).returncode

    def start(name, script, *options):
        started = time.monotonic()
        done = subprocess.run([sys.executable, str(ROOT / "tools" / script), *options], stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        return name, done.returncode, done.stdout.decode("utf-8", "replace").strip(), time.monotonic() - started

    failed = []
    all = CATLANG_SUITES if is_catlang() else suites("--all" in args)
    if is_debug():
        # With a debug build, the whole suite takes over half an hour on four processors. The nightly run does all of it.
        all = [(name, [*command, "--part", "8"] if name == "cache" else command) for name, command in all]
    left_out = set() if is_catlang() else {"terminal", "highlighting"} - {name for name, _ in all}
    if "--docs" in args:
        all, left_out = [suite for suite in all if suite[0] in DOCUMENT_SUITES], set()
    # Most suites use several processors themselves. On a small computer, all of them at once would exceed their time limits.
    at_once = max(1, min(len(all), max(2, (os.cpu_count() or 2) // 2)))
    for workers, is_alone in [(at_once, False), (1, True)]:
        with ThreadPoolExecutor(workers) as pool:
            for job in as_completed([pool.submit(start, name, *command) for name, command in all if (name in ALONE) == is_alone]):
                name, code, text, seconds = job.result()
                print(f"{'FAILED' if code else 'ok    '} {name} ({seconds:.0f} s)", flush=True)
                if code:
                    failed.append(name)
                    print("    " + text.replace("\n", "\n    "), flush=True)
    for name in sorted(left_out):
        print(f"not run: {name}, which this computer has no program for")
    print(f"{len(failed)} of {len(all)} suites failed: {', '.join(failed)}" if failed else f"all {len(all)} suites passed")
    return 1 if failed else 0


def measure(args):
    build()
    return subprocess.run([sys.executable, str(ROOT / "tools/measure.py"), *args]).returncode


def start(args, program=None):
    build()
    try:
        return subprocess.run([*compilers.command(program or os.environ[compilers.VARIABLE]), *args]).returncode
    except KeyboardInterrupt:
        return 130


def catc(args):
    return start(args)


def purr(args):
    return start(args, PURR)


def code(args):
    program, npm = shutil.which("code"), shutil.which("npm")
    if not program:
        sys.exit("VS Code was not found. Its command `code` must be on the path")
    build()
    if not (EXTENSION / "node_modules").exists():
        if not npm:
            sys.exit("the extension needs Node.js, whose command `npm` was not found")
        subprocess.run([npm, "ci"], cwd=EXTENSION, check=True)
    return subprocess.run([program, f"--extensionDevelopmentPath={EXTENSION}", *(args or [str(ROOT)])]).returncode


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    commands = {"test": test, "run": lambda args: catc(["run", *args]), "catc": catc, "purr": purr, "code": code,
                "measure": measure}
    args = sys.argv[1:]
    programs = {"fsharp": compilers.FSHARP, "cat": compilers.CATLANG, "cat-debug": compilers.CATLANG_DEBUG}
    choice = "fsharp"
    if args[:1] == ["--compiler"] and len(args) > 1:
        choice, args = args[1], args[2:]
    if choice not in programs or not args or args[0] not in commands:
        print(__doc__.strip())
        return 0 if args in (["--help"], ["-h"]) else 1
    # The suites read this, too.
    os.environ[compilers.VARIABLE] = str(programs[choice])
    return commands[args[0]](args[1:])


if __name__ == "__main__":
    sys.exit(main())
