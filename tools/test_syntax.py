"""Compare the parser in CatLang with the one in F#, and check that a syntax tree contains the whole text.

Both compilers read every .cat file of the repository, the code blocks in docs/, and changed copies of the .cat files. They have to
report the same mistakes at the same places. A changed copy has tokens and lines that are deleted, repeated, moved, or taken from
another file, so most of them have a mistake. Some also have bytes that are not UTF-8. A crash and a compiler that does not answer
are failures too.

The nightly run looks for new failures for hours, with a debug build that also finds overflow and wrong uses of memory. Every
failure leaves its file in build/syntax-failures, and the message names the seed that makes it again.

Usage: python tools/test_syntax.py [--minutes <n>] [--seed <n>] [--debug]
"""
import argparse
import os
import random
import re
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import compilers
from compilers import ROOT

PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
FAILURES = ROOT / "build/syntax-failures"
SECONDS = 60
# Starting the compiler in F# takes longer than reading a file, so it reads many at once.
FILES_AT_ONCE = 250
# Without `--minutes`: this many times FILES_AT_ONCE files.
QUICK_ROUNDS = 12
LONGEST_PIECE = 120
TOKEN = re.compile(r"\w+|\s+|//.*|\"(?:\\.|[^\"\\\n])*\"|[^\w\s]")
# What is most likely to confuse a parser, in addition to the tokens of other files.
SPECIAL = ["(", ")", "[", "]", "{", "}", "<", ">", ">>", ">=", "..", "..=", "...", "??", "?", "!", "|", "&", "=>", "->", ".", ",", ";",
           ":", "=", "\n", "\"", "f\"", "{{", "'", "\\", "/*", "*/", "//", "@", "as!", "0x", "1.5", "1_000", "x.0.1", "f\"{x:.2}\"",
           "f\"{f\"{y}\"}\"", "\u00e9", "\u0663", "\U0001f431", "\u00a0", "if", "else", "match", "case", "default", "for", "in", "while",
           "let", "global", "thread", "var", "private", "fn", "type", "extern", "implement", "via", "const", "Self", "bits", "at"]


def text_of(path):
    """What a compiler has to read."""
    return path.read_bytes().decode("utf-8-sig", "replace").replace("\r\n", "\n")


def readable(output):
    """The messages in a form that does not depend on the compiler. On Windows, the one in F# writes in the encoding of the console."""
    # The compilers end their lines differently, and a line of a program can end with a \r of its own.
    text = re.sub(rb"\r+\n", b"\n", output).decode("utf-8", "replace")
    # A character that the console does not have becomes one or more `?`, also next to those of the program.
    text = re.sub(r"(?:[^\x00-\x7f]|\?)+", "?", text)
    # The compiler in F# leaves this out of every message, because only core.cat has such names.
    return re.sub(r"\bcore_(?=\w)", "", text)


def by_file(output, files):
    """The lines about each file."""
    found = {str(path): "" for path in files}
    parts = re.split(r"^(.*?)(?=:\d+:\d+: error: )", readable(output), flags=re.M)
    for name, text in zip(parts[1::2], parts[2::2]):
        found[name] = found.get(name, "") + text
    return found


def parse(program, files, *options):
    return subprocess.run([*compilers.command(program), "parse", *map(str, files), *options], stdin=subprocess.DEVNULL,
                          capture_output=True, timeout=SECONDS)


def is_printed(output, files):
    """Whether the texts of the trees are those of the files."""
    # Python would also find a line end where a file has one more \\r before it.
    return output.replace(b"\r\n", b"\n") == "".join(map(text_of, files)).encode().replace(b"\r\n", b"\n")


def differences(program, files):
    """The files for which the compilers disagree, and what is wrong."""
    try:
        new = parse(program, files, "--dump", "text")
    except subprocess.TimeoutExpired:
        new = None
    if new is None or new.returncode not in (0, 1):
        if len(files) > 1:
            middle = len(files) // 2
            return differences(program, files[:middle]) + differences(program, files[middle:])
        return [(files[0], f"took longer than {SECONDS} seconds" if new is None else
                 f"ended with {new.returncode}: {new.stderr.decode('utf-8', 'replace')[-500:]}")]
    try:
        old = parse(compilers.FSHARP, files)
    except subprocess.TimeoutExpired:
        # Its time doubles with each level of some expressions, which are rare in changed files.
        return []
    problems = []
    # The tree of a document has only its code blocks.
    if any(path.suffix != ".md" for path in files) and not is_printed(new.stdout, files):
        wrong = [path for path in files if not is_printed(parse(program, [path], "--dump", "text").stdout, [path])]
        problems += [(path, "the tree does not contain the text") for path in wrong]
    expected, found = by_file(old.stderr, files), by_file(new.stderr, files)
    for path in files:
        a, b = expected[str(path)], found[str(path)]
        # Only the new compiler has a limit for the depth.
        if a != b and "this is nested too deeply" not in b:
            problems.append((path, f"the compiler in F# says:\n{a or 'nothing'}\nbut the one in CatLang says:\n{b or 'nothing'}"))
    return problems


def changed(random, texts):
    """A piece of a file with a few changes."""
    lines = random.choice(texts).split("\n")
    if len(lines) > LONGEST_PIECE:
        start = random.randrange(len(lines) - LONGEST_PIECE)
        lines = lines[start:start + LONGEST_PIECE]
    tokens = TOKEN.findall("\n".join(lines)) or ["fn"]
    for _ in range(random.choice([1, 1, 1, 2, 3, 6])):
        i = random.randrange(len(tokens))
        j = min(len(tokens), i + random.choice([1, 1, 2, 5, 20]))
        kind = random.randrange(8)
        if kind == 0:
            del tokens[i:j]
        elif kind == 1:
            tokens[i:i] = tokens[i:j]
        elif kind == 2:
            tokens[i], tokens[-1 - i] = tokens[-1 - i], tokens[i]
        elif kind == 3:
            tokens[i:i] = [random.choice(SPECIAL)]
        elif kind == 4:
            tokens[i] = random.choice(SPECIAL)
        elif kind == 5:
            other = TOKEN.findall(random.choice(texts))
            start = random.randrange(len(other) or 1)
            tokens[i:i] = other[start:start + random.choice([1, 3, 10, 30])]
        elif kind == 6:
            tokens[i] = tokens[i][:len(tokens[i]) // 2]
        else:
            del tokens[i:]
        tokens = tokens or ["}"]
    return "".join(tokens)


def damaged(random, text):
    """The bytes of a changed file. A few of them have other line ends, a byte order mark, or bytes that are not UTF-8."""
    data = text.encode()
    kind = random.randrange(16)
    if kind == 0:
        data = data.replace(b"\n", b"\r\n")
    elif kind == 1:
        data = b"\xef\xbb\xbf" + data
    elif kind == 2:
        data = bytearray(data)
        for _ in range(random.choice([1, 2, 5])):
            place = random.randrange(len(data) + 1)
            data[place:place + random.randrange(2)] = random.choice([random.randbytes(1), random.randbytes(3), b"\xf0\x9f\x90"])
    # The compiler in F# uses this character in its own names, and takes it out of the messages.
    return bytes(data).replace(b"\1", b"\2")


def fuzz(program, seed, texts):
    """Compares the compilers for new files. The same seed always gives the same files."""
    generator = random.Random(seed)
    with tempfile.TemporaryDirectory() as folder:
        files = [Path(folder) / f"{i}.cat" for i in range(FILES_AT_ONCE)]
        for path in files:
            path.write_bytes(damaged(generator, changed(generator, texts)))
        found = []
        for path, problem in differences(program, files):
            FAILURES.mkdir(parents=True, exist_ok=True)
            copy = FAILURES / f"{seed}-{path.name}"
            copy.write_bytes(path.read_bytes())
            found.append((copy, problem.replace(folder, "")))
        return found


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--minutes", type=float, help="how long to look for new failures")
    parser.add_argument("--seed", type=int, help="the seed of the first changed files. The default is always the same one, or a "
                                                 "random one with --minutes")
    parser.add_argument("--debug", action="store_true", help="build and test a debug build of the compiler in CatLang")
    args = parser.parse_args()

    program = compilers.CATLANG
    if args.debug:
        program = program.parent.parent / "debug" / program.name
        subprocess.run(["dotnet", str(PURR), "build", "--check-overflow"], cwd=ROOT / "packages/catc", check=True)

    listed = subprocess.run(["git", "ls-files", "--cached", "--others", "--exclude-standard", "*.cat", "docs/*.md"], cwd=ROOT,
                            capture_output=True, text=True, encoding="utf-8", check=True).stdout.splitlines()
    files = [ROOT / name for name in sorted(listed) if (ROOT / name).exists()]
    programs = [path for path in files if path.suffix == ".cat"]
    documents = [path for path in files if path.suffix == ".md"]
    groups = [programs[i:i + FILES_AT_ONCE] for i in range(0, len(programs), FILES_AT_ONCE)] + [documents]
    texts = [text_of(path) for path in programs]
    # Each file in F# has a warm compiler only after many others, so more processes than this would only wait for each other.
    workers = max(2, (os.cpu_count() or 2) // 4)

    first = args.seed if args.seed is not None else random.randrange(10**9) if args.minutes else 0
    problems, rounds = [], 0
    end = time.monotonic() + args.minutes * 60 if args.minutes else None
    with ThreadPoolExecutor(workers) as pool:
        for found in pool.map(lambda group: differences(program, group), groups):
            problems += found
        while (time.monotonic() < end and len(problems) < 20) if end else rounds < QUICK_ROUNDS:
            count = workers if end else min(workers, QUICK_ROUNDS - rounds)
            for found in pool.map(lambda seed: fuzz(program, seed, texts), range(first + rounds, first + rounds + count)):
                problems += found
            rounds += count

    for path, problem in problems[:20]:
        print(f"FAIL {path.relative_to(ROOT).as_posix()}: " + problem.replace("\n", "\n    "))
    print(f"{len(programs)} programs, {len(documents)} documents, {rounds * FILES_AT_ONCE} changed programs from seed {first}, "
          f"{len(problems)} failures")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
