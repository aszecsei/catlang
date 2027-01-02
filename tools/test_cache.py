"""Check that the cache of the compiler in CatLang changes nothing but the time.

Each test compares runs that use a cache with one that has none: the messages, the exit code, and the C code byte by byte.

    programs   every program in tests/, with an empty cache, a full one, one that is checked, and one thread
    edits      changes to a generated program, one after the other, and how many results each one runs again
    random     small random changes to the programs in examples/, most of which are mistakes
    damage     files in the cache that are cut off, changed, or gone, also while a program is compiled
    together   many runs with the same cache at the same time
    built      `build` and `run`, the C units of a program, and the objects in the cache
    kept       when a run can give the last answer again, and when something has changed that is easy to miss
    cleaning   what is deleted from the cache, and that nothing else is

Usage: python tools/test_cache.py [--minutes N] [--part N] [--seed N] [name of a test ...]

`--minutes` is how long the random changes go on, instead of for a fixed number of changes. `--part 8` does an eighth of the work in
`programs`, `random`, and `damage`, which take the longest. This is for a debug build of the compiler, which is several times as slow.
"""
import argparse
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import compilers
from test_names import ROOT, test_programs

SECONDS = 120
WORKERS = max(2, (os.cpu_count() or 2) // 2)
RANDOM_CHANGES = 12  # for each program
COUNTS = re.compile(r"^(.*?)\s+ran +(\d+), reused +(\d+), loaded +(\d+)")


def run(words, cache, env=None, given=b"", folder=None):
    """The exit code, the output, and the messages. `cache` is a folder, or `None` for a run without one."""
    command = [*compilers.command(compilers.TESTED), *map(str, words)]
    options = ["--no-cache"] if cache is None else ["--cache", str(cache / "program")]
    # What follows `--` is for the program.
    at = command.index("--") if "--" in command else len(command)
    done = subprocess.run(command[:at] + options + command[at:], capture_output=True, input=given, timeout=SECONDS, cwd=folder,
                          env={**os.environ, "CATC_CACHE": str((cache or Path(tempfile.gettempdir())) / "user"), **(env or {})})
    return done.returncode, done.stdout, done.stderr


def answers(path, options, cache):
    """What `check` and `emit-c` say about a program."""
    return run(["check", path, *options], cache), run(["emit-c", path, *options], cache)


def compare(name, expected, found):
    if expected == found:
        return
    for (code, out, text), (other_code, other_out, other_text) in zip(expected, found):
        if (code, text) != (other_code, other_text):
            raise AssertionError(f"{name}: without a cache, this ended with {code}:\n{text.decode('utf-8', 'replace')[:1500]}\n"
                                 f"but now with {other_code}:\n{other_text.decode('utf-8', 'replace')[:1500]}")
        if out != other_out:
            lines = zip(out.split(b"\n"), other_out.split(b"\n"))
            number, a, b = next(((i, a, b) for i, (a, b) in enumerate(lines, 1) if a != b), (0, b"", b""))
            raise AssertionError(f"{name}: the C code is another one in line {number}\n    {a[:200]!r}\n    {b[:200]!r}")


def same_as_clean(name, path, options, cache):
    clean = answers(path, options, None)
    compare(name, clean, answers(path, options, cache))
    return clean


# --- The tests. Each one gets a folder of its own ---

def check_program(program, folder):
    name, (path, *options) = program
    with tempfile.TemporaryDirectory(dir=folder) as place:
        cache = Path(place) / "cache"
        options = [word.replace("{temp}", place) for word in options]
        clean = same_as_clean(f"{name}, empty cache", path, options, cache)
        # A release build finds most results of the debug build, and has to change the others.
        same_as_clean(f"{name}, release build", path, [*options, "--release"], cache)
        compare(f"{name}, full cache", clean, answers(path, options, cache))
        compare(f"{name}, checked cache", clean, answers(path, [*options, "--verify-cache"], cache))
        compare(f"{name}, one thread", clean, answers(path, [*options, "--threads", "1"], None))


def test_programs_of_suite(folder, args):
    failures = []
    with ThreadPoolExecutor(WORKERS) as pool:
        def one(path):
            try:
                check_program(path, folder)
            except AssertionError as error:
                failures.append(str(error))
        all = list(test_programs())[::args.part]
        list(pool.map(one, all))
    if failures:
        raise AssertionError("\n".join(failures[:5]) + f"\n{len(failures)} programs have another result")
    return f"{len(all)} programs"


def generated(folder, lines=3000):
    program = folder / "program"
    subprocess.run([sys.executable, str(ROOT / "tools/make_program.py"), str(program), "--lines", str(lines)], check=True, capture_output=True)
    return program


def counts(path, cache, command="check"):
    """How often each query ran."""
    code, _, text = run([command, path, "--stats"], cache)
    found = {}
    for line in text.decode("utf-8", "replace").splitlines():
        if m := COUNTS.match(line):
            found[m[1]] = int(m[2])
    return code, found


def test_edits(folder, args):
    program, cache = generated(folder), folder / "cache"
    parts = sorted(program.glob("part_*.cat"), key=lambda p: int(p.stem[5:]))
    part = parts[len(parts) // 2]
    number, original = part.stem[5:], part.read_text(encoding="utf-8")

    def edit(pattern, text, name, most=None):
        old = part.read_text(encoding="utf-8")
        new, count = re.subn(pattern, text, old, count=1)
        assert count == 1 and new != old, f"{name}: this changes nothing"
        part.write_text(new, encoding="utf-8", newline="\n")
        ran = {}
        for command in ["check", "emit-c"]:
            for query, times in counts(program, cache, command)[1].items():
                ran[query] = ran.get(query, 0) + times
        for query, limit in (most or {}).items():
            assert ran.get(query, 0) <= limit, f"{name}: `{query}` ran {ran[query]} times, and {limit} are enough"
        same_as_clean(name, program, [], cache)

    same_as_clean("the first run", program, [], cache)
    _, ran = counts(program, cache)
    assert not any(ran.values()), f"nothing has changed, but this ran: {[name for name, times in ran.items() if times]}"
    one = {"syntax": 1, "body": 1, "signature": 1, "lowered": 1, "code": 1, "unit in C": 1, "check": 1}
    edit(r"case \.Empty => \d+\n", "case .Empty => 4711\n", "another number in a body", one)
    edit(r"case \.Empty => 4711\n", "case .Empty => 4711 // why\n", "a comment in a body", one)
    # The copies of generic functions in a module have up to four units of their own.
    edit(r"\A", "// A new first line.\n\n", "every line has moved", {"syntax": 1, "body": 0, "lowered": 0, "unit in C": 5})
    edit(rf"fn mix_{number}\(value: u64\) -> u64", f"fn mix_{number}(value: u64, extra: u64 = 3) -> u64", "another signature")
    edit(r"case \.Empty => 4711", "case .Empty => missing", "a name that nothing has")
    edit(r"case \.Empty => missing", "case .Empty => \"text\"", "a wrong type")
    edit(r"case \.Empty => \"text\"", "case .Empty => (", "wrong syntax")
    part.write_text(original, encoding="utf-8", newline="\n")
    same_as_clean("everything as it was", program, [], cache)
    part.rename(program / "renamed.cat")
    same_as_clean("a file with another name", program, [], cache)
    (program / "renamed.cat").rename(part)
    (program / "extra.cat").write_text("fn unused() -> i32 { 1 }\n", encoding="utf-8")
    same_as_clean("one more file", program, [], cache)
    (program / "extra.cat").unlink()
    same_as_clean("the file is gone again", program, [], cache)
    return "14 changes"


WORDS = re.compile(r"[A-Za-z_]\w*|\d+|\S|\s+")


def change(text, chance):
    """One small change, as somebody makes it who types or moves code."""
    lines = text.split("\n")
    at = chance.randrange(len(lines))
    kind = chance.choice(["delete", "twice", "swap", "word", "word", "word", "number", "number", "remove word"])
    if kind == "delete":
        del lines[at]
    elif kind == "twice":
        lines.insert(at, lines[at])
    elif kind == "swap":
        other = chance.randrange(len(lines))
        lines[at], lines[other] = lines[other], lines[at]
    else:
        words = WORDS.findall(text)
        wanted = [i for i, word in enumerate(words) if (word.isdigit() if kind == "number" else word[0].isalpha())]
        if not wanted:
            return text
        i = chance.choice(wanted)
        words[i] = str(chance.randrange(300)) if kind == "number" else "" if kind == "remove word" else words[chance.choice(wanted)]
        return "".join(words)
    return "\n".join(lines)


def random_changes(name, folder, seed, until, most):
    chance = random.Random(f"{seed} {name}")
    program, cache = folder / name, folder / f"cache-{name}"
    shutil.copytree(ROOT / "tests" / name, program)
    files = sorted(program.rglob("*.cat"))
    saved = {file: file.read_text(encoding="utf-8") for file in files}
    count = 0
    while time.monotonic() < until if until else count < most:
        file = chance.choice(files)
        file.write_text(change(file.read_text(encoding="utf-8"), chance), encoding="utf-8", newline="\n")
        count += 1
        options = [*chance.choice([[], [], ["--release"]]), *(["--verify-cache"] if chance.random() < 0.1 else [])]
        same_as_clean(f"random change {count} of {name} with --seed {seed}, which is in {program}", program, options, cache)
        # Most changes are mistakes. Without a program that is right again and again, the later steps would never run.
        if chance.random() < 0.4:
            for other, text in saved.items():
                other.write_text(text, encoding="utf-8", newline="\n")
    return count


def test_random(folder, args):
    # Programs with several files and without options.
    names = sorted(p.parent.relative_to(ROOT / "tests").as_posix() for p in (ROOT / "tests").rglob("main.cat")
                   if len(list(p.parent.rglob("*.cat"))) > 1 and "options:" not in p.read_text(encoding="utf-8").split("\n", 1)[0])
    until = time.monotonic() + args.minutes * 60 if args.minutes else 0
    most = max(1, RANDOM_CHANGES // args.part)
    with ThreadPoolExecutor(WORKERS) as pool:
        if until:
            chosen = random.Random(args.seed).sample(names, min(len(names), WORKERS))
        else:
            chosen = names
        total = sum(pool.map(lambda name: random_changes(name, folder, args.seed, until, most), chosen))
    return f"{total} changes with --seed {args.seed}"


def damage(cache, chance):
    """Makes one file in the cache wrong, in a way that a disk or another program could."""
    files = [file for file in sorted(cache.rglob("*")) if file.is_file() and file.name not in ("lock", "catc-lock", "catc-cleaned")]
    if not files:
        return "nothing"
    file = chance.choice(files)
    kind = chance.choice(["gone", "cut off", "empty", "changed", "longer"])
    try:
        if kind == "gone":
            file.unlink()
            return f"{file.name} is gone"
        content = bytearray(file.read_bytes())
        if kind == "cut off":
            content = content[:chance.randrange(len(content) + 1)]
        elif kind == "empty":
            content = bytearray()
        elif kind == "changed" and content:
            for _ in range(3):
                content[chance.randrange(len(content))] ^= 1 << chance.randrange(8)
        else:
            content += bytes(20)
        file.write_bytes(content)
    except OSError:
        return f"{file.name} is in use"
    return f"{file.name} is {kind}"


def test_damage(folder, args):
    chance = random.Random(args.seed)
    program, cache = generated(folder, 1500), folder / "cache"
    clean = answers(program, [], None)
    times, during = max(1, 60 // args.part), max(1, 20 // args.part)
    for number in range(times):
        compare("before the damage", clean, answers(program, [], cache))
        # With the last answer, the run would not look at the other files.
        for last in cache.glob("program/last-*"):
            last.unlink()
        what = ", ".join(damage(cache, chance) for _ in range(chance.randrange(1, 4)))
        compare(f"damage {number} with --seed {args.seed}: {what}", clean, answers(program, [], cache))

    # Another program deletes files all the time, such as one that cleans the disk.
    is_over = threading.Event()

    def destroy():
        while not is_over.is_set():
            damage(cache, chance)
            time.sleep(0.002)
    thread = threading.Thread(target=destroy)
    thread.start()
    try:
        for number in range(during):
            compare(f"damage while the program is compiled, run {number}", clean, answers(program, [], cache))
    finally:
        is_over.set()
        thread.join()
    return f"{times} times, and {during} runs during the damage"


def test_together(folder, args):
    program, cache = generated(folder, 1500), folder / "cache"
    part = sorted(program.glob("part_*.cat"))[0]
    for text in ["", "fn added() -> i32 { 1 }\n", "fn added() -> i32 { \"\" }\n"]:
        part.write_text(part.read_text(encoding="utf-8") + text, encoding="utf-8", newline="\n")
        clean = answers(program, [], None)
        with ThreadPoolExecutor(8) as pool:
            for found in pool.map(lambda _: answers(program, [], cache), range(16)):
                compare("many runs at the same time", clean, found)
    return "3 programs, 16 runs each"


SMALL = """import std.{List, args, exit, print}
import other.{double}
fn main() {
    var list = List<i32>.init()
    defer list.free()
    for i in 0..3 { list.push(double(i)) }
    for word in args() { print(word) }
    print(f"{list[2]}")
    exit(3)
}
"""


def test_built(folder, args):
    program, cache, output = folder / "small", folder / "cache", folder / "made.exe"
    program.mkdir()
    (program / "main.cat").write_text(SMALL, encoding="utf-8")
    other = program / "other.cat"

    def write(body):
        other.write_text(f"fn double(value: i32) -> i32 {{ {body} }}\n", encoding="utf-8")

    def check(name, number, cache=cache):
        expected = (3, f"word\n{number}\n".encode(), b"")
        for options in [[], ["--release"]]:
            for _ in range(2):
                found = run(["run", program, *options, "--", "word"], cache)
                assert found == expected, f"{name}: `run` gave {found}"
                found = run(["build", program, *options, "-o", output], cache)
                assert found == (0, b"", b""), f"{name}: `build` gave {found}"
                done = subprocess.run([str(output), "word"], capture_output=True, timeout=SECONDS)
                assert (done.returncode, done.stdout, done.stderr) == expected, f"{name}: the program gave {done}"

    write("value * 2")
    check("without a cache", 4, None)
    check("an empty cache", 4)
    write("value * 3")
    check("after a change", 6)
    output.unlink()
    check("the program is gone", 6)
    objects = list(cache.glob("user/objects/*.o"))
    assert objects, "a debug build keeps its objects"
    for object in objects:
        object.write_bytes(object.read_bytes()[:100])
    write("value * 4")
    check("damaged objects", 8)

    # A mistake of the linker is there again in the next run.
    write("value * 5 + missing(1)")
    other.write_text("extern \"C\" { fn missing_function(value: i32) -> i32 }\nfn double(value: i32) -> i32 { unchecked { missing_function(value) } }\n",
                     encoding="utf-8")
    for _ in range(2):
        code, out, text = run(["build", program, "-o", output], cache)
        assert code == 1 and b"missing_function" in text, f"the linker should miss a function, but gave {(code, out, text)}"

    # An object with other contents that the linker accepts as well.
    other.write_text('import std.{print}\nfn double(value: i32) -> i32 {\n    print("hello")\n    value\n}\n', encoding="utf-8")
    expected = (3, b"word\nhello\nhello\nhello\n2\n", b"")
    for step in ["new", "damaged", "again"]:
        if step == "damaged":
            objects = [file for file in cache.glob("user/objects/*.o") if b"hello" in file.read_bytes()]
            assert objects, "an object has the text of the program"
            for object in objects:
                object.write_bytes(object.read_bytes().replace(b"hello", b"world"))
            for last in cache.glob("program/last-*"):
                last.unlink()
        found = run(["run", program, "--", "word"], cache)
        assert sorted(found[1].split()) == sorted(expected[1].split()) and found[0] == 3, f"an object with another text, {step}: `run` gave {found}"

    # C code in a file. The answer has to notice when the C code is gone.
    write("value * 5")
    written = folder / "made.c"
    clean = run(["emit-c", program], None)
    for step in ["new", "again", "changed", "gone", "again"]:
        if step == "changed":
            written.write_text("int other;\n", encoding="utf-8")
        elif step == "gone":
            written.unlink()
        found = run(["emit-c", program, "-o", written], cache)
        assert found == (0, b"", b"") and written.read_bytes() == clean[1], f"`emit-c -o`, {step}: gave {found}, or another C file"
    assert (cache / "program/last-emit-c").exists(), "`emit-c -o` should keep its answer"

    # The program as several C files.
    write("value * 6")
    units = folder / "units"
    for options in [None, cache]:
        found = run(["emit-c", program, "--units", units], options)
        assert found == (0, b"", b""), f"`emit-c --units` gave {found}"
        done = subprocess.run([*compilers.command(compilers.TESTED), "link", str(units), "-o", str(output)], capture_output=True, timeout=SECONDS)
        assert (done.returncode, done.stdout, done.stderr) == (0, b"", b""), f"`link` of the units gave {done}"
        done = subprocess.run([str(output), "word"], capture_output=True, timeout=SECONDS)
        assert (done.returncode, done.stdout) == (3, b"word\n12\n"), f"the program from several C files gave {done}"

    # Old entries go, and the others stay.
    env = {"CATC_CACHE": str(cache / "user")}
    days = 24 * 60 * 60
    old, new = sorted(cache.glob("user/objects/*.o"))[:2]
    for file, age in [(old, 31 * days), (new, 2 * days), (cache / "user/catc-cleaned", 2 * days)]:
        os.utime(file, (time.time() - age, time.time() - age))
    run(["check", program], cache)
    assert not old.exists() and new.exists(), "only the object that nothing has used for 31 days should go"

    def manage(word):
        done = subprocess.run([*compilers.command(compilers.TESTED), "cache", word], capture_output=True, timeout=SECONDS, env={**os.environ, **env})
        assert done.returncode == 0 and not done.stderr, f"`cache {word}` gave {done}"
        return done.stdout.decode("utf-8", "replace")
    assert "compiled C files" in manage("show"), "`cache show` should say what there is"
    manage("clean")
    # What another run could still need stays for a day, such as C code that Clang was reading when it should have been deleted.
    assert not list(cache.glob("user/objects/*.o")), "`cache clean` should delete the objects"
    check("after everything was deleted", 12)
    return "programs that are built"


def test_kept(folder, args):
    cache = folder / "cache"

    def program(name, **files):
        (folder / name).mkdir()
        for file, text in files.items():
            source = folder / name / f"{file}.cat"
            source.write_text(text, encoding="utf-8")
            # A compiler could decide not to trust files that are new.
            os.utime(source, (time.time() - 1000, time.time() - 1000))
        return folder / name

    def both(name, words, place=None):
        """Two runs with the cache have to say the same as one without."""
        clean = run(words, None, folder=place)
        for number in (1, 2):
            found = run(words, cache, folder=place)
            assert found == clean, f"{name}, run {number}: without a cache, this gave {clean}, but now {found}"
        return clean

    # Another text with the same length and the same date.
    source = program("dates", main="import std.{print}\nfn main() { print(1) }\n") / "main.cat"
    times = source.stat()
    assert both("a program", ["check", source.parent])[0] == 0
    assert (cache / "program/last-check").exists(), "`check` should keep its answer"
    source.write_text(source.read_text(encoding="utf-8").replace("print(1)", "pront(1)"), encoding="utf-8")
    os.utime(source, ns=(times.st_atime_ns, times.st_mtime_ns))
    assert both("a change that leaves the date alone", ["check", source.parent])[0] == 1

    # A file that appears while Clang compiles what the compiler has read before.
    for attempt in range(5):
        place, own = program(f"late{attempt}", main="fn main() {}\n"), folder / f"late-cache{attempt}"
        words = ["build", place, "-o", folder / "late.exe"]
        command = [*compilers.command(compilers.TESTED), *map(str, words), "--cache", str(own / "program")]
        first = subprocess.Popen(command, env={**os.environ, "CATC_CACHE": str(own / "user")}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        while first.poll() is None and not list(own.glob("user/objects/*.c")):
            time.sleep(0.001)
        (place / "broken.cat").write_text("fn broken() { missing() }\n", encoding="utf-8")
        is_during = first.poll() is None
        first.wait(SECONDS)
        found = run(words, own)
        assert found[0] == 1 and b"missing" in found[2], f"a file that was added during a build: the next one gave {found}"
        if is_during:
            break
    else:
        raise AssertionError("every build was over before the file was there")

    # What a run could not write, the next one can.
    small = program("small", main="fn main() {}\n")
    target = folder / "new/small.c"
    for name, words in [("emit-c", ["-o", target]), ("--units", ["--units", folder / "file/units"])]:
        (folder / "file").write_text("", encoding="utf-8")
        assert both(f"{name} into a folder that is missing", ["emit-c", small, *words])[0] == 1
    target.parent.mkdir()
    (folder / "file").unlink()
    (folder / "file").mkdir()
    assert run(["emit-c", small, "-o", target], cache) == (0, b"", b"") and target.exists(), "`emit-c -o` should work after the folder is there"
    assert run(["emit-c", small, "--units", folder / "file/units"], cache) == (0, b"", b""), "`emit-c --units` should work after the folder is there"
    # One file and several are other questions, also with the same name.
    assert both("a file with the name of a folder", ["emit-c", small, "-o", folder / "file/units"])[0] == 1
    both("tests without an operating system", ["emit-c", small, "--tests", "--platform", "toy", "--no-system", "-o", folder / "tests.c"])

    # A target without `.exe`, also on Windows.
    options = [] if os.name != "nt" else ["--platform", "toy", "--no-system", "--target", "x86_64-unknown-linux-gnu"]
    if os.name != "nt" or shutil.which("ld.lld"):
        assert run(["emit-c", small, "--units", folder / "parts", *options], cache) == (0, b"", b"")
        command = [*compilers.command(compilers.TESTED), "link", "parts", *options]
        done = subprocess.run(command, capture_output=True, timeout=SECONDS, cwd=folder)
        assert done.returncode == 0 and (folder / "parts.out").is_file(), f"`link` of a folder without `-o` gave {done}"

    if shutil.which("ld.lld"):
        # The linker warns that the program has no start.
        words = ["build", small, "--platform", "toy", "--no-system", "--target", "x86_64-unknown-linux-gnu", "-o", folder / "bare.elf"]
        code, _, text = both("a warning of the linker", words)
        assert code == 0 and b"_start" in text, f"the linker should warn, but gave {code}: {text}"
        # Its script, which can include others.
        script = folder / "game.ld"
        words = ["build", small, "--platform", "toy", "--no-system", "--target", "x86_64-unknown-linux-gnu", "--script", script, "-o", folder / "game.elf"]
        script.write_text("SECTIONS { .text 0x100000 : { *(.text*) } }\n", encoding="utf-8")
        assert both("a script of the linker", words)[0] == 0
        script.write_text("nonsense;\n", encoding="utf-8")
        # Not after a run without a cache, which deletes the program.
        found = run(words, cache)
        assert found[0] == 1 and b"nonsense" in found[2], f"a wrong script of the linker gave {found}"

    # A cache that cannot be written. The program runs as without one.
    (folder / "no-folder").write_text("", encoding="utf-8")
    speaking = program("speaking", main='import std.{print}\nfn main() { print("here") }\n')
    for words, expected in [(["check", speaking], b""), (["build", speaking, "-o", folder / "speaking.exe"], b""), (["run", speaking], b"here\n")]:
        for _ in range(2):
            found = subprocess.run([*compilers.command(compilers.TESTED), *map(str, words)], capture_output=True, timeout=SECONDS,
                                   env={**os.environ, "CATC_CACHE": str(folder / "no-folder")})
            assert (found.returncode, found.stdout, found.stderr) == (0, expected, b""), f"`{words[0]}` with a cache that cannot be written gave {found}"
    return "the last answers"


def test_cleaning(folder, args):
    user, program = folder / "user", folder / "main.cat"
    program.write_text("fn main() {}\n", encoding="utf-8")
    days = 24 * 60 * 60

    def catc(*words):
        done = subprocess.run([*compilers.command(compilers.TESTED), *map(str, words)], capture_output=True, timeout=SECONDS,
                              env={**os.environ, "CATC_CACHE": str(user)})
        assert done.returncode == 0 and not done.stderr, f"{words} gave {done}"

    def foreign(*, is_old):
        """Files of somebody else, in places and with names that are almost those of a cache."""
        number = "0123456789abcdef" * 2
        files = [user / "packages/other_project/notes.txt", user / "programs/other/graph", user / f"packages/{number}/notes.txt",
                 user / f"programs/{number}/used", user / "objects/mine.o", user / "objects/mine.c", user / f"objects/{number}.txt",
                 user / "cleaned", user / "lock", folder / "elsewhere/graph", folder / "elsewhere/used"]
        for file in files:
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_text("mine\n", encoding="utf-8")
        # A link to a folder that looks like one of the compiler.
        link = user / f"programs/{number[::-1]}"
        (folder / "elsewhere/used").write_text("a folder of the cache of catc\n", encoding="utf-8")
        if os.name == "nt":
            import _winapi
            _winapi.CreateJunction(str(folder / "elsewhere"), str(link))
        else:
            link.symlink_to(folder / "elsewhere")
        if is_old:
            for file in files:
                os.utime(file, (time.time() - 100 * days, time.time() - 100 * days))
        return files

    for way in ["by hand", "after a run"]:
        catc("build", program, "-o", folder / "made.exe")
        own = [path for path in [*user.glob("programs/*"), *user.glob("packages/*"), *user.glob("objects/*.o")]]
        assert len(own) >= 3, f"a build should leave something in each part of the cache, but there is only {own}"
        # A file of somebody else stays in a folder of the compiler too.
        mine = next(iter(user.glob("packages/*"))) / "notes.txt"
        mine.write_text("mine\n", encoding="utf-8")
        theirs = [mine, *foreign(is_old=True)]
        if way == "by hand":
            subprocess.run([*compilers.command(compilers.TESTED), "cache", "clean"], capture_output=True, timeout=SECONDS,
                           env={**os.environ, "CATC_CACHE": str(user)})
        else:
            for file in [*user.rglob("*")]:
                if file.is_file():
                    os.utime(file, (time.time() - 100 * days, time.time() - 100 * days))
            # This run uses only the entry of its own program, which is another one.
            (folder / "second.cat").write_text("fn main() {}\n", encoding="utf-8")
            catc("check", folder / "second.cat", "--cache", folder / "second")
        lost = [str(file) for file in theirs if not file.exists()]
        assert not lost, f"cleaning {way} deleted files that are not in the cache: {lost}"
        left = [str(path) for path in own if path.is_file() or path.is_dir() and {file.name for file in path.iterdir()} - {"notes.txt"}]
        if way == "after a run":
            # The results for the libraries are in use again.
            left = [path for path in left if "packages" not in path]
        assert not left, f"cleaning {way} should delete what the compiler has made, but left {left}"
        (user / "programs" / ("0123456789abcdef" * 2)[::-1]).rename(folder / f"link {way}")
        shutil.rmtree(user)
    return "by hand and after a run"


TESTS = {"programs": test_programs_of_suite, "edits": test_edits, "random": test_random, "damage": test_damage, "together": test_together,
         "built": test_built, "kept": test_kept, "cleaning": test_cleaning}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--minutes", type=float)
    parser.add_argument("--part", type=int, default=1)
    parser.add_argument("--seed", type=int, default=int(time.time()))
    parser.add_argument("tests", nargs="*", choices=[*TESTS, []])
    args = parser.parse_args()
    if not compilers.TESTED.exists():
        sys.exit("only the compiler in CatLang has a cache. `python tools/dev.py --compiler cat` builds it")

    def one(name):
        started = time.monotonic()
        folder = Path(tempfile.mkdtemp(prefix=f"catc-cache-{name}-"))
        try:
            what = TESTS[name](folder, args)
        except AssertionError as error:
            # The folder stays, so that somebody can look at it.
            return f"FAIL {name}, in {folder}: {error}"
        shutil.rmtree(folder, ignore_errors=True)
        print(f"ok {name}: {what} ({time.monotonic() - started:.0f} s)", flush=True)

    names = args.tests or list(TESTS)
    # The programs use all processors themselves, and the others need only a few.
    with ThreadPoolExecutor(len(names)) as pool:
        failures = [failure for failure in pool.map(one, names) if failure]
    print("\n".join(failures) or f"all {len(names)} tests passed")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
