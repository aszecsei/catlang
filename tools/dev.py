"""Work on `catc` and `purr`. Every command first builds both from this repository. The installed `catc` stays as it is.

Usage: python tools/dev.py test [--all]        runs every suite. --all also runs the long versions, which take over 20 minutes
       python tools/dev.py test --docs         runs only the suites that read docs/
       python tools/dev.py test loops ...      runs the test programs with "loops" in their path
       python tools/dev.py run <arguments>     is the same as `catc run <arguments>`
       python tools/dev.py catc <arguments>    is the same as `catc <arguments>`
       python tools/dev.py purr <arguments>    is the same as `purr <arguments>`, for the package around the current folder
       python tools/dev.py code [folder]       opens VS Code with the extension and the compiler of this repository
"""
import os
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATC = ROOT / "compiler/bin/Release/net10.0/catc.dll"
PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
EXTENSION = ROOT / "editors/vscode"


# The suites that a change in docs/ can break. For a pull request that changes nothing else, CI runs only these.
DOCUMENT_SUITES = {"grammar", "documents"}


def suites(is_all):
    """The name of each suite, with its script and its options."""
    size = "--all" if is_all else "--quick"
    found = [("test programs", ["run_tests.py", "--no-build"]), ("grammar", ["check_grammar.py"]),
             ("documents", ["check_docs.py"]),
             ("language server", ["test_lsp.py", size]), ("references", ["test_references.py", size]),
             ("purr", ["test_purr.py"]), ("tools", ["test_tools.py", *(["--all"] if is_all else [])])]
    if sys.platform != "darwin":
        found.append(("terminal", ["test_terminal.py"]))
    if shutil.which("code"):
        found.append(("highlighting", ["check_highlighting.py"]))
    return found


def build():
    # This also builds the compiler, because `purr` refers to it.
    done = subprocess.run(["dotnet", "build", str(ROOT / "purr/purr.fsproj"), "-c", "Release", "-v", "q", "--nologo"],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")
    if done.returncode:
        sys.exit(done.stdout + done.stderr)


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
    all = suites("--all" in args)
    left_out = {"terminal", "highlighting"} - {name for name, _ in all}
    if "--docs" in args:
        all, left_out = [suite for suite in all if suite[0] in DOCUMENT_SUITES], set()
    # Most suites use several processors themselves. On a small computer, all of them at once would exceed their time limits.
    at_once = min(len(all), max(2, (os.cpu_count() or 2) // 2))
    with ThreadPoolExecutor(at_once) as pool:
        for job in as_completed([pool.submit(start, name, *command) for name, command in all]):
            name, code, text, seconds = job.result()
            print(f"{'FAILED' if code else 'ok    '} {name} ({seconds:.0f} s)", flush=True)
            if code:
                failed.append(name)
                print("    " + text.replace("\n", "\n    "), flush=True)
    for name in sorted(left_out):
        print(f"not run: {name}, which this computer has no program for")
    print(f"{len(failed)} of {len(all)} suites failed: {', '.join(failed)}" if failed else f"all {len(all)} suites passed")
    return 1 if failed else 0


def start(program, args):
    build()
    try:
        return subprocess.run(["dotnet", str(program), *args]).returncode
    except KeyboardInterrupt:
        return 130


def catc(args):
    return start(CATC, args)


def purr(args):
    return start(PURR, args)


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
    commands = {"test": test, "run": lambda args: catc(["run", *args]), "catc": catc, "purr": purr, "code": code}
    if len(sys.argv) < 2 or sys.argv[1] not in commands:
        print(__doc__.strip())
        return 0 if sys.argv[1:] in (["--help"], ["-h"]) else 1
    return commands[sys.argv[1]](sys.argv[2:])


if __name__ == "__main__":
    sys.exit(main())
