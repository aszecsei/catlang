"""Test the packages of the compiler in `packages/`.

A package uses only what another one gives in its `index.cat`. The language cannot hide the other modules, so this script looks for
imports of them. It then runs `purr test` for every package, in a debug build and in a release build.

Usage: python tools/test_packages.py [package ...]
"""
import os
import re
import subprocess
import sys
import tomllib
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PACKAGES = ROOT / "packages"
PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
SECONDS = 300
IMPORT = re.compile(r"^\s*(?:export\s+)?import\s+(\w+)\.(\w+)")


def hidden_imports(packages, names):
    """The imports of a module inside another package. The tests in `tests/` are outside of their package, too."""
    for package in packages:
        for folder in ("src", "tests"):
            for path in sorted((package / folder).rglob("*.cat")):
                # A module of the package itself comes before a package with the same name.
                own = {p.stem for p in (package / "src").glob("*")} if folder == "src" else set()
                for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
                    if not (m := IMPORT.match(line)) or m[1] in own or m[1] not in names:
                        continue
                    source = names[m[1]] / "src"
                    if (source / f"{m[2]}.cat").exists() or (source / m[2]).is_dir():
                        yield f"{path.relative_to(package.parent.parent).as_posix()}:{number}: `{m[1]}.{m[2]}` is a module inside another package. " \
                              f"Import from `{m[1]}`, whose index.cat has to export the name"


def test(package, *options):
    try:
        done = subprocess.run(["dotnet", str(PURR), "test", "--locked", *options], cwd=package, stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=SECONDS)
        return done.returncode, done.stdout.decode("utf-8", "replace")
    except subprocess.TimeoutExpired as late:
        return 1, f"{(late.stdout or b'').decode('utf-8', 'replace')}took longer than {SECONDS} seconds"


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    packages = sorted(path.parent for path in PACKAGES.glob("*/catlang.toml"))
    names = {tomllib.loads((package / "catlang.toml").read_text(encoding="utf-8"))["name"]: package for package in packages}
    if wrong := set(sys.argv[1:]) - set(names):
        sys.exit(f"there is no package {', '.join(sorted(wrong))}")
    chosen = [package for name, package in names.items() if name in sys.argv[1:] or not sys.argv[1:]]

    problems = list(hidden_imports(chosen, names))
    print("\n".join(problems), end="\n" if problems else "")
    failures, count = len(problems), 0
    # `purr` cannot build a package twice at the same time.
    def test_builds(package):
        return [(package, option, *test(package, option)) for option in ("--check-overflow", "--release")]

    # Every test is a process, and `purr` runs many of them at once.
    with ThreadPoolExecutor(max(2, (os.cpu_count() or 2) // 4)) as pool:
        for package, option, code, output in (run for runs in pool.map(test_builds, chosen) for run in runs):
            count += len(re.findall(r"^ok ", output, re.M))
            if code:
                failures += 1
                print(f"FAIL {package.name} {option}\n  " + "\n  ".join(line for line in output.splitlines() if not line.startswith("ok ")))
    print(f"{len(chosen)} packages, {count} tests passed, {failures} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
