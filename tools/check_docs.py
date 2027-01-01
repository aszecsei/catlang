"""Parse every code block in docs/, run the complete programs in README.md and docs/, and compare what they print.

A program is a code block of CatLang that declares `main`, and that a ```text block follows directly. It must print exactly the
contents of that block. Other code blocks are often incomplete, so they must only parse.

Usage: python tools/check_docs.py [part of a path ...]     with a part, it only runs programs
       python tools/check_docs.py --syntax                 only parses the code blocks
"""
import os
import re
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import command

ROOT = Path(__file__).resolve().parent.parent
SECONDS = 60
# The starts of the lines in docs/ that show mistakes which the parser reports.
MISTAKES = ("case .Bow(_) => 1", "var a: [4096]u8 ")
# Two blocks with nothing but empty lines between them. The code cannot contain the end of a block.
PROGRAM = re.compile(r"^```(?:catlang)?\n((?:(?!```).*\n)*)```\n\s*^```text\n((?:(?!```).*\n)*)```$", re.M)


def parse_errors(files):
    """The place and the message of each mistake that the parser finds, except for the ones that the documents show on purpose."""
    done = subprocess.run([*command(), "parse", *map(str, files)], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, timeout=SECONDS)
    errors = done.stderr.decode("utf-8", "replace").replace("\r\n", "\n")
    found = re.findall(r"^(.*?:\d+):\d+: error: (.*)\n    (.*)$", errors, re.M)
    if done.returncode not in (0, 1) or done.returncode and not found:
        return [("catc parse", f"exit code {done.returncode}\n{errors}")]
    return [(place, message) for place, message, line in found if not line.startswith(MISTAKES)]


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
        done = subprocess.run([*command(), "run", str(file)], cwd=folder, stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=SECONDS)
    output, errors = (s.decode("utf-8", "replace").replace("\r\n", "\n") for s in (done.stdout, done.stderr))
    if done.returncode or errors:
        return f"exit code {done.returncode}\n{output}{errors}"
    return None if output == expected else f"expected:\n{expected}but got:\n{output}"


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    documents = sorted((ROOT / "docs").rglob("*.md"))
    files = [ROOT / "README.md", *documents]
    is_syntax = sys.argv[1:] == ["--syntax"]
    parts = [] if is_syntax else sys.argv[1:]
    mistakes = [] if parts else parse_errors(documents)
    for place, message in mistakes:
        print(f"FAIL {place}: {message}")
    if is_syntax:
        print(f"{len(documents)} documents, {len(mistakes)} code blocks that do not parse")
        return 1 if mistakes else 0
    found = [p for f in files for p in programs(f) if not parts or any(part in p[0] for part in parts)]
    with ThreadPoolExecutor(min(8, os.cpu_count() or 1)) as pool:
        results = list(pool.map(problem, found))
    for (place, _, _), text in zip(found, results):
        if text:
            print(f"FAIL {place}: {text}")
    failures = sum(1 for text in results if text)
    print(f"{len(found)} programs, {failures} failures, {len(mistakes)} code blocks that do not parse")
    return 1 if failures or mistakes or not found else 0


if __name__ == "__main__":
    sys.exit(main())
