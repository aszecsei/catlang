"""Run the complete programs in README.md and docs/, and compare what they print.

A program is a code block of CatLang that declares `main`, and that a ```text block follows directly. It must print exactly the
contents of that block. Other code blocks are often incomplete, so only check_grammar.py reads them.

Usage: python tools/check_docs.py [part of a path ...]
"""
import os
import re
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATC = ROOT / "compiler/bin/Release/net10.0/catc.dll"
SECONDS = 60
# Two blocks with nothing but empty lines between them. The code cannot contain the end of a block.
PROGRAM = re.compile(r"^```(?:catlang)?\n((?:(?!```).*\n)*)```\n\s*^```text\n((?:(?!```).*\n)*)```$", re.M)


def programs(path):
    text = path.read_text(encoding="utf-8")
    for m in PROGRAM.finditer(text):
        if re.search(r"^fn main\(", m[1], re.M):
            yield f"{path.relative_to(ROOT).as_posix()}:{text.count(chr(10), 0, m.start()) + 1}", m[1], m[2]


def problem(program):
    _, code, expected = program
    with tempfile.TemporaryDirectory() as folder:
        file = Path(folder) / "program.cat"
        file.write_text(code, encoding="utf-8")
        done = subprocess.run(["dotnet", str(CATC), "run", str(file)], cwd=folder, stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=SECONDS)
    output, errors = (s.decode("utf-8", "replace").replace("\r\n", "\n") for s in (done.stdout, done.stderr))
    if done.returncode or errors:
        return f"exit code {done.returncode}\n{output}{errors}"
    return None if output == expected else f"expected:\n{expected}but got:\n{output}"


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    files = [ROOT / "README.md", *sorted((ROOT / "docs").rglob("*.md"))]
    parts = sys.argv[1:]
    found = [p for f in files for p in programs(f) if not parts or any(part in p[0] for part in parts)]
    with ThreadPoolExecutor(min(8, os.cpu_count() or 1)) as pool:
        results = list(pool.map(problem, found))
    for (place, _, _), text in zip(found, results):
        if text:
            print(f"FAIL {place}: {text}")
    failures = sum(1 for text in results if text)
    print(f"{len(found)} programs, {failures} failures")
    return 1 if failures or not found else 0


if __name__ == "__main__":
    sys.exit(main())
