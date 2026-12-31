"""Compare what a name means for the compiler in CatLang and for the one in F#.

Both compilers check every program in tests/, every package of the repository with its tests, and a program that imports all of
`std` and `math`. If the one in F# accepts a program, each name in it has to mean the same declaration for both, also inside of the
libraries. If it does not, the one in CatLang has to report the same mistakes about names, imports, and `private`, and no others.

With `--changed`, the programs in tests/ also get wrong names, and the compilers have to agree about these copies. The message about a
failure names the seed that makes the same copies again.

`--debug` uses a debug build, which also finds overflow and wrong uses of memory.

Usage: python tools/test_names.py [part of a name ...] [--changed <n>] [--seed <n>] [--debug]
"""
import argparse
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import compilers
from compilers import ROOT
from run_tests import marked

PROGRAM = compilers.CATLANG
PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
FAILURES = ROOT / "build/names-failures"
SECONDS = 120
KEYWORDS = """as bits break case const continue defer dyn else embed enum errdefer export extern false fn for global if implement import in
interface let match module owned packed params private return self Self struct true type unchecked union uninit var via while""".split()
MOST_LINES = 12
# The mistakes that the compiler in CatLang has to find already. The others need types.
KNOWN = re.compile(
    r"there is no (variable|local variable|function|type|interface|struct|module|enclosing loop with the label) `[^`]*`"
    r"( here\..*|\. .*)?$"
    r"|is not in scope|the module `.*` has no `|`.*` is a module\b|there are two (modules|parameters|type parameters|fields|variants|member types) `|this pattern declares `|^`\w+` is private to the module"
    r"|is already declared|is part of the language|is a built-in type|so it cannot be used to compute something|`_` is not a variable"
    r"|only exported in a circle|cannot be both private and exported|`@only`|and `\w+` is not a constant"
    r"|can use `maybe_owned`|and declares nothing|which declares nothing")
# These do not hide each other in the same way for both compilers, because the one in F# finds them while it checks the types.
LATE = re.compile(r"there is no [a-z ]+ `[^`]*`$|there are two (parameters|type parameters|fields|variants|member types) `|this pattern declares `|is already declared|so it cannot be used to compute something"
                  r"|`_` is not a variable|can use `maybe_owned`|which declares nothing|and declares nothing|`@only` is for a declaration")
# A program can have mistakes of an earlier kind that the compiler in CatLang does not find yet. This one is only shown without them.
LAST = "the program has no function `main`"
# Exactly what is different for a program, and why. In a changed copy of it, only the pattern says what can be different.
MEMBER = "only the type of a value tells which field or method a name means, and whether it is private"
DIFFERENCES = {
    "tests/5-interfaces/error_leading_dot.cat": (
        "only the types tell that `.Some(m)` does not continue the line before it", r"only CatLang: .*: there is no variable `",
        ["only CatLang: {path}:7:11: there is no variable `m`"]),
    "tests/5-interfaces/never_arms.cat": (
        "the compiler in F# does not look at arms that can never run", r"only CatLang: ",
        [f"only CatLang: never_arms.cat:{line}" for line in [
            "14:19: level = 13:18", "15:19: level = 13:18", "16:19: level = 13:18", "22:55: width = 22:39", "22:74: name = 22:26",
            "30:34: count = 30:18", "45:76: level = 45:12", "46:80: a = 46:13", "46:84: b = 46:16"]]),
    "tests/6-programs/error_private": (
        MEMBER, r"only F#: .* is private to the module `bank`$",
        [f"only F#: {{path}}/main.cat:{place}: `{name}` is private to the module `bank`" for place, name in [
            ("9:7", "balance"), ("10:37", "balance"), ("12:7", "audit"), ("13:26", "balance"), ("19:17", "audit"), ("22:10", "code"),
            ("23:16", "code"), ("24:16", "code")]]),
    "tests/6-programs/error_private_field_method.cat": (
        MEMBER, r"only F#: .* is private to the module `",
        [f"only F#: {{path}}:{place}: `{name}` is private to the module `error_private_field_method.door`" for place, name in [
            ("15:11", "is_open"), ("16:11", "on_ring"), ("17:12", "on_knock")]]),
    "tests/7-library/error_owned_private.cat": (
        MEMBER, r"only F#: .* is private to the module `std\.ownership`$",
        ["only F#: {path}:4:17: `value` is private to the module `std.ownership`"]),
    # Some copies of these have such a mistake as well.
    "tests/5-interfaces/error_free_private": (MEMBER, r"only F#: .* is private to the module `", []),
    "tests/6-programs/private_field_method.cat": (MEMBER, r"only F#: .* is private to the module `", []),
}
# A comment, a text, a name, or anything else.
TOKEN = re.compile(r"//.*|\"(?:\\.|[^\"\\\n])*\"|'(?:\\.|[^'\\\n])*'|\w+|[^\w]")
NAME = re.compile(r"(?!(?:%s)\b)[A-Za-z_]\w*" % "|".join(KEYWORDS))
# The place, the message, and the line in the program.
HEADER = re.compile(r"^(.*?):(\d+):(\d+): error: (.*?)\r?$(?:\n    (.*))?", re.M)


def run(program, options):
    """The exit code, the lines about names, and the mistakes."""
    done = subprocess.run([*compilers.command(program), "check", *options, "--dump", "all-names"], cwd=ROOT, stdin=subprocess.DEVNULL,
                          capture_output=True, timeout=SECONDS)
    # The compiler in F# writes its messages in the encoding of the console.
    text = done.stderr.decode("utf-8", "replace")
    mistakes = set()
    for m in HEADER.finditer(text):
        # For the compiler in F#, a value in parentheses starts at the first one of them.
        around = len(m[5]) - len(m[5][int(m[3]) - 1:].lstrip("( ")) if m[5] else 0
        # The compilers write the paths of files in folders with different slashes.
        mistakes.add((m[1].replace("\\", "/"), int(m[2]), max(int(m[3]), around + 1), re.sub(r"[^ -~]+", "?", m[4])))
    return done.returncode, set(done.stdout.decode("utf-8").splitlines()), mistakes, text


def differences(name, options, is_changed=False):
    try:
        code, names, mistakes, text = run(PROGRAM, options)
        expected_code, expected_names, expected_mistakes, expected_text = run(compilers.FSHARP, options)
    except subprocess.TimeoutExpired as late:
        return [f"{' '.join(late.cmd)} took longer than {SECONDS} seconds"]
    if code not in (0, 1) or code == 1 and not mistakes:
        return [f"the compiler in CatLang ended with {code}: {text.strip()[-600:]}"]
    if expected_code not in (0, 1) or expected_code == 1 and not expected_mistakes:
        return [f"the compiler in F# ended with {expected_code}: {expected_text.strip()[-600:]}"]

    more = {m for m in mistakes - expected_mistakes if m[3] != LAST or not expected_mistakes}
    fewer = {m for m in expected_mistakes - mistakes if KNOWN.search(m[3])}
    lines = lambda found: [f"{file}:{line}:{column}: {message}" for file, line, column, message in sorted(found)]
    if is_changed:
        # Of the late ones, one in a common line is enough. Another mistake can hide them only for the compiler in F#, which also
        # forgets an interface with a mistake.
        late, expected_late = ({m for m in found if LATE.search(m[3])} for found in (mistakes, expected_mistakes))
        others = [m[3] for m in expected_mistakes if not KNOWN.search(m[3])]
        is_common = bool({m[:2] for m in late} & {m[:2] for m in expected_late})
        more -= late if is_common or others else set()
        fewer -= expected_late if is_common or any("a function of an interface cannot be" in message for message in others) else set()
    problems = [f"only CatLang: {line}" for line in lines(more)] + [f"only F#: {line}" for line in lines(fewer)]
    if code == 0 and expected_code == 0:
        # The compiler in F# does not know the module at the start of `import std.text` if nothing else needs that module.
        problems += [f"only CatLang: {line}" for line in sorted(names - expected_names)
                     if not re.search(r": (\w+) = module \1$", line)]
        problems += [f"only F#: {line}" for line in sorted(expected_names - names)]
    if name not in DIFFERENCES:
        return problems
    _, pattern, exact = DIFFERENCES[name]
    if is_changed:
        return [problem for problem in problems if not re.match(pattern, problem)]
    exact = [line.replace("{path}", (ROOT / name).as_posix()) for line in exact]
    return [problem for problem in problems if problem not in exact] + [f"no longer different: {line}" for line in exact if line not in problems]


def close(path, is_closed):
    """Takes away the right to read a file or a folder, or gives it back."""
    if os.name != "nt":
        path.chmod(0 if is_closed else 0o755)
        return
    # Everyone, and only the right to read what is inside.
    rule = ["/deny", "*S-1-1-0:(RD)"] if is_closed else ["/remove:d", "*S-1-1-0"]
    subprocess.run(["icacls", str(path), *rule], capture_output=True, check=True)


def check_unreadable():
    """A file or a folder that nobody can read must be a mistake for both compilers, and not an empty one."""
    if os.name != "nt" and os.geteuid() == 0:
        print("skipped the unreadable files, because root can read everything")
        return []
    problems = []
    with tempfile.TemporaryDirectory() as folder:
        # The name of a folder can be a short one on Windows, but the messages have the full one.
        program = Path(folder).resolve() / "program"
        (program / "inner").mkdir(parents=True)
        (program / "main.cat").write_text("fn main() {}\n", encoding="utf-8")
        (program / "shop.cat").write_text("fn price() -> i32 { missing() }\n", encoding="utf-8")
        (program / "inner/part.cat").write_text("fn part() { missing() }\n", encoding="utf-8")
        for path, message in [
            ("main.cat", "this file cannot be read: access to the file was denied"),
            ("shop.cat", "this file cannot be read: access to the file was denied"),
            ("inner", f"the folder `{(program / 'inner').as_posix()}` cannot be read: access to the file was denied"),
        ]:
            close(program / path, True)
            try:
                results = {"CatLang": run(PROGRAM, [str(program)]), "F#": run(compilers.FSHARP, [str(program)])}
            finally:
                close(program / path, False)
            for compiler, (code, _, mistakes, text) in results.items():
                if code != 1 or [m[3] for m in mistakes] != [message]:
                    problems.append(f"{path} for the compiler in {compiler}: {code}: {text.strip()[-600:]}")
    return problems


def test_programs():
    """The programs in tests/ with their options."""
    paths = {next((folder for folder in p.parents if (folder / "main.cat").exists()), p) for p in (ROOT / "tests").rglob("*.cat")}
    for path in sorted(paths, key=Path.as_posix):
        main = path if path.is_file() else path / "main.cat"
        given = marked([(main.name, main.read_text(encoding="utf-8").splitlines()[:1])], "options:")
        # What follows `--` is for the program.
        options = given[0][1].split("-- ")[0].replace("{dir}", str(path)).split() if given else []
        yield path.relative_to(ROOT).as_posix(), [str(path), *options]


def packages(folder):
    """Each package of the repository, and the program of its tests."""
    for manifest in sorted([*ROOT.glob("packages/*/catlang.toml"), *ROOT.glob("examples/**/catlang.toml")]):
        name = manifest.parent.relative_to(ROOT).as_posix()
        done = subprocess.run(["dotnet", str(PURR), "describe"], cwd=manifest.parent, capture_output=True, check=True)
        package = json.loads(done.stdout)
        platform = package.get("platform") or {}
        for kind, path in [("forProgram", package["source"]), ("forTests", package["tests"])]:
            if not Path(path).exists():
                continue
            libraries = Path(folder) / f"{name.replace('/', '-')}-{kind}.json"
            libraries.write_text(json.dumps(package[kind]), encoding="utf-8")
            options = [path, "--libraries", str(libraries)]
            for option, key in [("--platform", "name"), ("--base-platform", "base"), ("--target", "target")]:
                options += [option, platform[key]] if platform.get(key) else []
            options += [] if platform.get("system", True) else ["--no-system"]
            yield (name, options) if kind == "forProgram" else (f"{name}/tests", [*options, "--tests-of", package["id"]])


def change(generator, text):
    """Replaces a few names of a program by others of the same program, or takes away what makes them visible."""
    tokens = TOKEN.findall(text)
    # The comments say what the program does, and are no part of it.
    places = [i for i, token in enumerate(tokens) if NAME.fullmatch(token)]
    names = [tokens[i] for i in places]
    if not places:
        return text
    for _ in range(generator.choice([1, 1, 2, 3])):
        i = generator.choice(places)
        kind = generator.randrange(8)
        if kind < 5:
            tokens[i] = generator.choice(names)
        elif kind == 5:
            tokens[i] = "missing"
        elif kind == 6:
            tokens[i] = generator.choice(["_", "print", "i32", "Option", "std", "self", "assert", "List", "main", "default"])
        else:
            private = [i for i, token in enumerate(tokens) if token in ("fn", "struct", "type", "let", "import")]
            i = generator.choice(private or places)
            tokens[i] = generator.choice(["private ", "@only(if: false) ", "@only(if: true) ", "export "]) + tokens[i]
    return "".join(tokens)


def check_changed(seed, programs):
    """Compares the compilers for a changed copy of a program. The same seed always gives the same one."""
    generator = random.Random(seed)
    name, path, options = generator.choice(programs)
    with tempfile.TemporaryDirectory() as folder:
        # The compilers do not agree on the short name that this folder can have on Windows.
        copy = Path(folder).resolve() / path.name
        shutil.copytree(path, copy) if path.is_dir() else shutil.copy(path, copy)
        file = generator.choice(sorted(copy.rglob("*.cat"))) if path.is_dir() else copy
        file.write_text(change(generator, file.read_text(encoding="utf-8")), encoding="utf-8", newline="\n")
        options = [option.replace(str(path), str(copy)) for option in options]
        problems = differences(name, options, True)
        if problems:
            FAILURES.mkdir(parents=True, exist_ok=True)
            kept = FAILURES / f"{seed}-{path.name}"
            shutil.rmtree(kept, ignore_errors=True)
            shutil.copytree(copy, kept) if copy.is_dir() else shutil.copy(copy, kept)
            problems.append(f"the program is in {kept.relative_to(ROOT).as_posix()}")
        return problems


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("parts", nargs="*", help="compare only programs with this in their names")
    parser.add_argument("--changed", type=int, default=0, help="how many changed copies to compare, instead of the programs")
    parser.add_argument("--seed", type=int, default=0, help="the seed of the first changed copy")
    parser.add_argument("--debug", action="store_true", help="build and test a debug build of the compiler in CatLang")
    args = parser.parse_args()
    if args.debug:
        global PROGRAM
        subprocess.run(["dotnet", str(PURR), "build", "--check-overflow"], cwd=ROOT / "packages/catc", check=True)
        PROGRAM = PROGRAM.parent.parent / "debug" / PROGRAM.name
        for library in ("std", "math", "core"):
            shutil.copytree(compilers.CATLANG.parent / library, PROGRAM.parent / library, dirs_exist_ok=True)
    parts = args.parts
    with tempfile.TemporaryDirectory() as folder:
        everything = Path(folder) / "everything.cat"
        modules = [f"{path.parent.name}.{path.stem}" for name in ("std", "math") for path in sorted((ROOT / name).glob("*.cat"))]
        lines = [f"import {name}" for name in modules if not name.endswith(".index")]
        everything.write_text("\n".join(["import std", "import math", *lines, "fn main() {}", ""]), encoding="utf-8")
        programs = [("std and math", [str(everything)]), *test_programs(), *packages(folder)]
        programs = [(name, options) for name, options in programs if not parts or any(part in name for part in parts)]
        jobs = [(name, lambda program=(name, options): differences(*program)) for name, options in programs]
        if not parts:
            jobs.append(("unreadable files", check_unreadable))
        if args.changed:
            originals = [(name, ROOT / name, options) for name, options in programs if name.startswith("tests/")]
            jobs = [(f"seed {seed}", lambda seed=seed: check_changed(seed, originals)) for seed in range(args.seed, args.seed + args.changed)]
        failures = 0
        with ThreadPoolExecutor(max(2, (os.cpu_count() or 2) // 2)) as pool:
            for (name, _), problems in zip(jobs, pool.map(lambda job: job[1](), jobs)):
                if problems:
                    failures += 1
                    print(f"FAIL {name}")
                    for problem in problems[:MOST_LINES]:
                        print(f"  {problem}")
                    if len(problems) > MOST_LINES:
                        print(f"  and {len(problems) - MOST_LINES} more")
    print(f"{len(jobs)} programs, {failures} failures")
    return 1 if failures or not jobs else 0


if __name__ == "__main__":
    sys.exit(main())
