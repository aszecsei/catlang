"""Compare the parser in CatLang with the one in F#, and check that a syntax tree contains the whole text.

Both compilers read every .cat file of the repository, the code blocks in docs/, and changed copies of all of them. They have to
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
# One of so many groups of changed files has documents.
DOCUMENTS_EVERY = 6
# The exit code of a run that took too long.
LATE = 124
# On Windows, the compiler in F# writes in the encoding of its console, which does not have every character. This starts a program in
# a console of its own with UTF-8.
IN_CONSOLE = f"""
import ctypes, subprocess, sys
ctypes.windll.kernel32.SetConsoleOutputCP(65001)
try:
    sys.exit(subprocess.run(sys.argv[2:], stdin=subprocess.DEVNULL, timeout=int(sys.argv[1])).returncode)
except subprocess.TimeoutExpired:
    sys.exit({LATE})
"""
HEADER = re.compile(r"^(\S.*?):\d+:\d+: error: ")
TOO_SLOW = f"took longer than {SECONDS} seconds"
TOKEN = re.compile(r"\w+|\s+|//.*|\"(?:\\.|[^\"\\\n])*\"|[^\w\s]")
# What is most likely to confuse a parser, in addition to the tokens of other files.
SPECIAL = ["(", ")", "[", "]", "{", "}", "<", ">", ">>", ">=", "..", "..=", "...", "??", "?", "!", "|", "&", "=>", "->", ".", ",", ";",
           ":", "=", "\n", "\"", "f\"", "{{", "'", "\\", "/*", "*/", "//", "@", "as!", "0x", "1.5", "1_000", "x.0.1", "f\"{x:.2}\"",
           "f\"{f\"{y}\"}\"", "\u00e9", "\u0663", "\U0001f431", "\u00a0", "if", "else", "match", "case", "default", "for", "in", "while",
           "\n```\n", "\n```text\n", "\n```c++\n", "\n```\u65e5\n", "let", "global", "thread", "var", "private", "fn", "type", "extern", "implement", "via", "const", "Self", "bits", "at"]


def text_of(path):
    """What a compiler has to read."""
    return path.read_bytes().decode("utf-8-sig", "replace").replace("\r\n", "\n")


def readable(output):
    """Messages in a form that does not depend on the compiler."""
    # The compilers end their lines differently, and a line of a program can end with a \r of its own.
    text = re.sub(rb"\r+\n", b"\n", output).decode()
    # The compiler in F# leaves this out of every message, because only core.cat has such names.
    return re.sub(r"\bcore_(?=\w)", "", text)


def run(program, folder, files, *options):
    """Lets a compiler read files in a folder. Gives nothing if this takes too long."""
    command = [*compilers.command(program), "parse", *map(str, files), *options]
    how = dict(cwd=folder, stdin=subprocess.DEVNULL, capture_output=True)
    if os.name == "nt":
        done = subprocess.run([sys.executable, "-c", IN_CONSOLE, str(SECONDS), *command], creationflags=subprocess.CREATE_NO_WINDOW, **how)
        return None if done.returncode == LATE else done
    try:
        return subprocess.run(command, timeout=SECONDS, **how)
    except subprocess.TimeoutExpired:
        return None


def answers(program, folder, files, *options):
    """Lets a compiler read files in a folder. Gives groups of the files, each with what the compiler did. If it does not end as it
    should, smaller groups find the file that is the reason, and that one has a text about it in place of an answer."""
    done = run(program, folder, files, *options)
    if done and done.returncode in (0, 1):
        return [(files, done)]
    problem = f"ended with {done.returncode}: {done.stderr.decode('utf-8', 'replace')[-500:]}" if done else TOO_SLOW
    if len(files) == 1:
        return [(files, problem)]
    middle = len(files) // 2
    return answers(program, folder, files[:middle], *options) + answers(program, folder, files[middle:], *options)


def by_file(done, files):
    """The messages about each file, without its name. Stops if the output does not make sense, because a message that belongs to no
    file would otherwise look like no message."""
    names = {str(path): path for path in files}
    found = {path: "" for path in files}
    current = None
    for line in readable(done.stderr).removesuffix("\n").split("\n"):
        if m := HEADER.match(line):
            if m[1] not in names:
                sys.exit(f"a message is about a file that nobody asked for: {line}")
            current, line = names[m[1]], line[len(m[1]):]
        elif current is None and line:
            sys.exit(f"this belongs to no file: {line}")
        if current is not None:
            found[current] += line + "\n"
    if done.returncode != (1 if any(found.values()) else 0):
        sys.exit(f"the exit code is {done.returncode}, but {sum(1 for text in found.values() if text)} files have messages")
    return found


def is_printed(output, folder, files):
    """Whether the texts of the trees are those of the files."""
    # Python would also find a line end where a file has one more \\r before it.
    return output.replace(b"\r\n", b"\n") == "".join(text_of(folder / path) for path in files).encode().replace(b"\r\n", b"\n")


def differences(program, folder, files):
    """The files for which the compilers disagree, and what is wrong. Then the files that the one in F# was too slow for."""
    problems, too_slow, expected, found = [], [], {}, {}
    for group, done in answers(program, folder, files, "--dump", "text"):
        if isinstance(done, str):
            problems.append((group[0], f"the compiler in CatLang {done}"))
            continue
        found |= by_file(done, group)
        # The trees of a document have only its code blocks.
        if group[0].suffix != ".md" and not is_printed(done.stdout, folder, group):
            for path in group:
                for _, alone in answers(program, folder, [path], "--dump", "text"):
                    if isinstance(alone, str) or not is_printed(alone.stdout, folder, [path]):
                        problems.append((path, "the tree does not contain the text"))
    if found:
        for group, done in answers(compilers.FSHARP, folder, list(found)):
            if done == TOO_SLOW:
                # Its time doubles with each level of some expressions, which are rare in changed files.
                too_slow += group
            elif isinstance(done, str):
                problems.append((group[0], f"the compiler in F# {done}"))
            else:
                expected |= by_file(done, group)
    for path, a in expected.items():
        b = found[path]
        # Only the new compiler has a limit for the depth.
        if a != b and "this is nested too deeply" not in b:
            problems.append((path, f"the compiler in F# says:\n{a or 'nothing'}\nbut the one in CatLang says:\n{b or 'nothing'}"))
    return problems, too_slow


def check_comparison(program):
    """Makes sure that a difference would be found: both compilers have a message here, also in a folder with an unusual name."""
    with tempfile.TemporaryDirectory(prefix="\u00e9 \u65e5 ") as folder:
        path = Path("\u00e9\u65e5.cat")
        (Path(folder) / path).write_text("fn 3() {} // \u65e5", encoding="utf-8")
        for compiler in (program, compilers.FSHARP):
            [(_, done)] = answers(compiler, Path(folder), [path])
            if isinstance(done, str) or "fn 3() {} // \u65e5\n" not in by_file(done, [path])[path]:
                sys.exit(f"{compiler} did not report a mistake: {done}")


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


def fuzz(program, seed, programs, documents):
    """Compares the compilers for new files. The same seed always gives the same files."""
    generator = random.Random(seed)
    is_document = seed % DOCUMENTS_EVERY == 0
    with tempfile.TemporaryDirectory() as folder:
        files = [Path(f"{i}{'.md' if is_document else '.cat'}") for i in range(FILES_AT_ONCE)]
        for path in files:
            text = changed(generator, documents if is_document else programs)
            (Path(folder) / path).write_bytes(damaged(generator, text))
        problems, too_slow = differences(program, Path(folder), files)
        found = []
        for path, problem in problems:
            FAILURES.mkdir(parents=True, exist_ok=True)
            copy = FAILURES / f"{seed}-{path}"
            copy.write_bytes((Path(folder) / path).read_bytes())
            found.append((copy.relative_to(ROOT), problem))
        return found, len(too_slow)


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
    files = [Path(name) for name in sorted(listed) if (ROOT / name).exists()]
    programs = [path for path in files if path.suffix == ".cat"]
    documents = [path for path in files if path.suffix == ".md"]
    groups = [programs[i:i + FILES_AT_ONCE] for i in range(0, len(programs), FILES_AT_ONCE)] + [documents]
    texts, document_texts = ([text_of(ROOT / path) for path in paths] for paths in (programs, documents))
    # Each file in F# has a warm compiler only after many others, so more processes than this would only wait for each other.
    workers = max(2, (os.cpu_count() or 2) // 4)

    first = args.seed if args.seed is not None else random.randrange(10**9) if args.minutes else 0
    problems, rounds, too_slow = [], 0, 0
    check_comparison(program)
    end = time.monotonic() + args.minutes * 60 if args.minutes else None
    with ThreadPoolExecutor(workers) as pool:
        for found, slow in pool.map(lambda group: differences(program, ROOT, group), groups):
            problems += found
            too_slow += len(slow)
        while (time.monotonic() < end and len(problems) < 20) if end else rounds < QUICK_ROUNDS:
            count = workers if end else min(workers, QUICK_ROUNDS - rounds)
            seeds = range(first + rounds, first + rounds + count)
            for found, slow in pool.map(lambda seed: fuzz(program, seed, texts, document_texts), seeds):
                problems += found
                too_slow += slow
            rounds += count

    for path, problem in problems[:20]:
        print(f"FAIL {path.as_posix()}: " + problem.replace("\n", "\n    "))
    print(f"{len(programs)} programs, {len(documents)} documents, {rounds * FILES_AT_ONCE} changed files from seed {first}, "
          f"{len(problems)} failures, {too_slow} files not compared because the compiler in F# was too slow")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
