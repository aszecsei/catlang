"""Test `purr` with packages in a temporary folder.

Usage: python tools/test_purr.py
"""
import os
import re
import shutil
import subprocess
import sys
import tempfile
import traceback
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import CATC_WITH_PURR, ROOT
from lsp_client import Client

PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
SUFFIX = ".exe" if os.name == "nt" else ""
MAIN = 'import std.{print}\nfn main() { print("meow") }\n'
failures, count = [], 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}\n    found:  {found}\n    wanted: {wanted}")


def purr(folder, *args, **variables):
    done = subprocess.run(["dotnet", str(PURR), *args], cwd=folder, capture_output=True, text=True, encoding="utf-8", timeout=60,
                          stdin=subprocess.DEVNULL, env={**os.environ, **variables})
    return done.returncode, done.stdout, done.stderr


def write(folder, files):
    for name, text in files.items():
        path = folder / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")


def fails(what, folder, message, *args):
    """The command fails, its output has the message, and it is not a crash."""
    code, out, err = purr(folder, *args)
    is_right = code == 1 and message in err and "   at " not in err
    check(what, True if is_right else (code, out, err), True)


def test_new(folder):
    check("new", purr(folder, "new", "my_game")[0], 0)
    check("its files", sorted(p.relative_to(folder).as_posix() for p in folder.rglob("*") if p.is_file()),
          ["my_game/.gitignore", "my_game/catlang.toml", "my_game/src/main.cat"])
    game = folder / "my_game"
    check("run", purr(game / "src", "run"), (0, "Hello from my_game\n", ""))
    check("the program", (game / "build/debug" / ("my_game" + SUFFIX)).is_file(), True)
    check("build --release", (purr(game, "build", "--release")[0], (game / "build/release" / ("my_game" + SUFFIX)).is_file()), (0, True))
    check("no tests", purr(game, "test"), (0, "there are no tests\n", ""))
    check("new --library", purr(folder, "new", "--library", "physics")[0], 0)
    check("its test", purr(folder / "physics", "test"), (0, "ok      tests.doubles_a_number\n\n1 test passed\n", ""))
    code, out, err = purr(folder / "physics", "build")
    check("build a library", (code, out.startswith("checked physics, which is a library"), err), (0, True, ""))
    fails("run a library", folder / "physics", "physics is a library, so there is nothing to run", "run")
    fails("an existing folder", folder, "there is already a file or a folder my_game", "new", "my_game")
    for name in ("my-game", "3d", "struct", "a b", "../up", ""):
        fails(f"new {name!r}", folder, "cannot be used in an `import`", "new", name)
    fails("new std", folder, "`std` is the name of the standard library", "new", "std")


def test_command_line(folder):
    code, out, _ = purr(folder, "--help")
    check("--help", (code, out.startswith("usage: purr")), (0, True))
    code, out, _ = purr(folder, "--version")
    check("--version", (code, out.startswith("purr 0.")), (0, True))
    fails("no command", folder, "usage: purr")
    fails("an unknown command", folder, "usage: purr", "paint")
    fails("an unknown option", folder, "`purr check` has no option --release", "check", "--release")
    fails("a wrong --jobs", folder, "--jobs needs a number", "test", "--jobs", "0")
    fails("arguments without --", folder, "come after `--`", "run", "a")
    fails("-- after build", folder, "only `purr run`", "build", "--", "a")
    fails("no package", folder, "there is no catlang.toml in this folder", "run")


def test_program(folder):
    """Dependencies that use the same name for different packages, and a program with arguments and an exit code."""
    write(folder, {
        "game/catlang.toml": 'name = "game"\ndependencies = [\n    { path = "../physics" },\n'
                             '    { path = "../bob/noise", as = "bobs" }, # another one\n]\n',
        "game/src/main.cat": """import std.{args, print}
import physics
import bobs
fn main() -> Result<(), string> {
    print(physics.describe())
    print(bobs.name())
    for arg in args() { print(arg) }
    return .Err("the end")
}
""",
        "physics/catlang.toml": 'name = "physics"\nsource = "code"\ndependencies = [{ path = "../ann/noise" }]\n',
        "physics/code/index.cat": "import noise\nfn describe() -> string { noise.name() }\n",
        "ann/noise/catlang.toml": 'name = "noise"\n',
        "ann/noise/src/index.cat": 'fn name() -> string { "Ann" }\n',
        "bob/noise/catlang.toml": 'name = "noise"\n',
        "bob/noise/src/index.cat": 'fn name() -> string { "Bob" }\n',
        # The code of a small package can be next to its manifest.
        "flat/catlang.toml": 'name = "flat"\nsource = "."\n',
        "flat/main.cat": MAIN,
    })
    game = folder / "game"
    check("a program with packages", purr(game, "run", "--", "a", "b c"), (1, "Ann\nBob\na\nb c\n", "the end\n"))
    check("check", purr(game, "check"), (0, "", ""))
    check("a flat package", purr(folder / "flat", "run"), (0, "meow\n", ""))
    check("a flat package again", purr(folder / "flat", "check"), (0, "", ""))

    write(game, {"src/other.cat": "import noise\n"})
    fails("a package that is not listed", game, "There is a library `noise`, but the program does not list it", "build")
    write(game, {"src/other.cat": "fn number() -> i32 { true }\nfn text() -> string { 1 }\n", "tests/a.cat": "import game.other\n"})
    code, _, err = purr(game / "src", "check")
    check("each mistake once, from the current folder", (code, err.count("error: "), err.count("\nother.cat:2:") + err.startswith("other.cat:1:")), (1, 2, 2))
    write(game, {"src/other.cat": "", "tests/a.cat": "fn number() -> i32 { true }\n"})
    check("a mistake in a test", (purr(game, "check")[0], purr(game, "build")[0]), (1, 0))


def test_tests(folder):
    write(folder, {
        "game/catlang.toml": 'name = "game"\ndependencies = [{ path = "../physics" }]\ntest_dependencies = [{ path = "../helper" }]\n',
        "game/data.txt": "7",
        "game/src/main.cat": MAIN,
        "game/src/waves.cat": """private fn enemies() -> i32 { 3 }
fn wave() -> i32 { enemies() }
module tests {
    @test
    fn private_one() { assert(enemies() == 3, "3") }
}
""",
        "game/tests/outside.cat": """import game.waves.{wave}
import helper
import physics
import std.testing.{equal}
global var changed = 0
@test
fn uses_all() {
    equal(wave() + physics.one(), helper.four())
    changed += 1
}
@test
fn starts_new() {
    equal(changed, 0)
    changed += 1
}
""",
        # Files are read with an allocator, whose memory a test has to free.
        "game/tests/files.cat": """import std.{read_file}
@test
fn reads_from_the_package() -> Result<(), string> {
    let a: dyn Allocator = default()
    match read_file("data.txt", a) {
        case .Ok(text) => { a.free_slice(text) }
        case .Err(_) => { return .Err("no file") }
    }
}
""",
        "physics/catlang.toml": 'name = "physics"\n',
        "physics/src/index.cat": 'fn one() -> i32 { 1 }\n@test\nfn not_ours() { panic("a test of a dependency") }\n',
        "helper/catlang.toml": 'name = "helper"\ntest_dependencies = [{ path = "../missing" }]\n',
        "helper/src/index.cat": "fn four() -> i32 { 4 }\n",
    })
    game = folder / "game"
    names = ["tests.files.reads_from_the_package", "tests.outside.uses_all", "tests.outside.starts_new", "waves.tests.private_one"]
    code, out, err = purr(game / "src", "test")
    check("test", (code, sorted(out.splitlines()), err), (0, sorted([*(f"ok      {name}" for name in names), "", "4 tests passed"]), ""))
    check("test with a part", purr(game, "test", "waves", "--jobs", "1", "--release"), (0, "ok      waves.tests.private_one\n\n1 test passed\n", ""))
    fails("test with a wrong part", game, "no test has `wolves` in its name", "test", "wolves")

    write(game, {"tests/files.cat": """import std.{print}
@test
fn returns() -> Result<(), string> {
    print("one line")
    return .Err("too dark")
}
@test
fn stops() { panic("a stone fell") }
@test
fn leaks() {
    let a: dyn Allocator = default()
    let _ = a.create(5)
}
"""})
    code, out, _ = purr(game, "test", "files")
    check("tests that fail", (code, [part in out for part in ("FAILED  tests.files.returns\n        one line\n        too dark\n", "stopped: a stone fell",
                                                              "leaked: 1 allocation", "\n3 of 3 tests failed\n")]), (1, [True] * 4))
    write(folder, {"physics/src/index.cat": 'fn one() -> i32 { 1 }\nfn fall() { panic("too heavy") }\n',
                   "game/src/falls.cat": 'import physics\nmodule tests {\n    @test\n    fn here() { panic("in the code") }\n    @test\n    fn there() { physics.fall() }\n}\n'})
    places = lambda out: sorted(re.findall(r"^ *(\S+:\d+): stopped", out, re.M))
    # A path is the same in every folder, because it is part of the program.
    for at in (game, game / "src"):
        check(f"the paths in failures, from {at.name}", places(purr(at, "test", "stops")[1]) + places(purr(at, "test", "falls")[1]),
              ["tests/files.cat:8", "../physics/src/index.cat:2", "src/falls.cat:4"])
    write(game, {"src/main.cat": MAIN + "import helper\n"})
    code, _, err = purr(game, "check")
    check("a test dependency in the code", (code, err.count("error: "), "There is a library `helper`, but the library `game` does not list it" in err), (1, 1, True))


def test_console(folder):
    """`console` says which builds have a console on Windows. It counts only in the package that is built."""
    write(folder, {"game/catlang.toml": 'name = "game"\nconsole = false\n', "game/src/main.cat": MAIN,
                   "game/tests/a.cat": "@test\nfn passes() {}\n",
                   "tool/catlang.toml": 'name = "tool"\ndependencies = [{ path = "../game" }]\n', "tool/src/main.cat": MAIN,
                   "late/catlang.toml": 'name = "late"\nconsole = "debug"\n', "late/src/main.cat": MAIN})

    def subsystem(path):
        data = path.read_bytes()
        return int.from_bytes(data[int.from_bytes(data[60:64], "little") + 92:][:2], "little")

    for name, option, kind, wanted in (("game", [], "debug", 2), ("game", ["--release"], "release", 2), ("tool", [], "debug", 3),
                                       ("late", [], "debug", 3), ("late", ["--release"], "release", 2)):
        check(f"build {name} {option}", purr(folder / name, "build", *option)[0], 0)
        program = folder / name / "build" / kind / (name + SUFFIX)
        done = subprocess.run([program], capture_output=True, text=True, timeout=60)
        check(f"output of {name} {option}", (done.returncode, done.stdout, done.stderr), (0, "meow\n", ""))
        if os.name == "nt":
            check(f"console of {name} {option}", subsystem(program), wanted)
    check("tests keep the console", purr(folder / "game", "test", "--release")[:2], (0, "ok      tests.a.passes\n\n1 test passed\n"))


def test_manifests(folder):
    write(folder, {"other/catlang.toml": 'name = "other"\n', "other/src/index.cat": "", "bare/src/index.cat": "",
                   "a/catlang.toml": 'name = "a"\ndependencies = [{ path = "../b" }]\n', "a/src/main.cat": MAIN,
                   "b/catlang.toml": 'name = "b"\ndependencies = [{ path = "../a" }]\n', "b/src/index.cat": ""})
    fails("a circle", folder / "a", "in a circle: a -> b -> a", "check")
    name = 'name = "game"\n'

    cases = {
        "a syntax error": ("name = \n", "catlang.toml:1:"),
        "no name": ("", "the package needs a name"),
        "a name that is no text": ("name = 3\n", "catlang.toml:1:8: error: the name must be a text in quotes"),
        "a wrong name": ('name = "my-game"\n', "cannot be used in an `import`"),
        "a setting twice": (name + name, "catlang.toml:2:1: error: The key `name` is already defined"),
        "an unknown setting": (name + "nmae = 3\n", "catlang.toml:2:1: error: a package has no setting `nmae`"),
        "an old header": ('[package]\nname = "game"\n', "a package has no setting `package`"),
        "a missing source": (name + 'source = "code"\n', "there is no folder `code`"),
        "a source outside": (name + 'source = "../other/src"\n', "must be a folder in the package"),
        "a source with packages": (name + 'source = "."\n', "contains another package, `vendor/lib`"),
        "a source with the tests": (name + 'source = "src"\ntests = "src/inner"\n', "cannot contain each other"),
        "a backslash": (name + "source = 'src\\inner'\n", "write `/` instead of `\\`"),
        "a C library without files": (name + '[c.raylib]\n', "the C library `raylib` needs `folder` for ready-made files, or `sources`"),
        "a C library with both": (name + '[c.a]\nfolder = "src"\nsources = ["a.c"]\n', "has both `folder` and `sources`"),
        "an unknown setting of a C library": (name + '[c.a]\nsorces = ["a.c"]\n', "a C library has no setting `sorces`"),
        "an unknown setting for a platform": (name + '[c.a.linux]\nsorces = ["a.c"]\n', "a C library has no setting `sorces`"),
        "sources without a list": (name + '[c.a]\nsources = "a.c"\n', "`sources` is a list"),
        "a wrong macro": (name + '[c.a]\nsources = ["a.c"]\ndefines = { "A=1 -x" = "1" }\n', "cannot be the name of a macro"),
        "a C library with a wrong name": (name + '[c."../a"]\nsources = ["a.c"]\n', "cannot be the name of a C library"),
        "no table for a C library": (name + 'c = { a = "lib" }\n', "is a table, as in [c.a]"),
        "no list": (name + 'dependencies = "../other"\n', "`dependencies` is a list"),
        "an empty dependency": (name + "dependencies = [{ }]\n", "needs `git` or `path`"),
        "an unknown setting of a dependency": (name + 'dependencies = [{ pth = "../other" }]\n', "a dependency has no setting `pth`"),
        "a missing folder": (name + 'dependencies = [{ path = "../none" }]\n', "there is no folder"),
        "a folder without a manifest": (name + 'dependencies = [{ path = "../bare" }]\n', "has no catlang.toml"),
        "the same name twice": (name + 'dependencies = [{ path = "../other" }, { path = "vendor/lib" }]\n', "`other` is already the name of another dependency"),
        "its own name": (name + 'dependencies = [{ path = "../other", as = "game" }]\n', "`game` is already the name of the package itself"),
        "the same name in tests": (name + 'dependencies = [{ path = "../other" }]\ntest_dependencies = [{ path = "vendor/lib" }]\n',
                                   "`other` is already the name of another dependency"),
        "a wrong as": (name + 'dependencies = [{ path = "../other", as = "std" }]\n', "`std` is the name of the standard library"),
        "a tag without git": (name + 'dependencies = [{ path = "../other", tag = "v1" }]\n', "so it needs `git`"),
        "two versions": (name + 'dependencies = [{ git = "https://example.com/a", tag = "v1", branch = "main" }]\n', "at most one of"),
        "a relative address": (name + 'dependencies = [{ git = "../other" }]\n', "`git` is the whole address of a repository"),
        "an address that is an option": (name + 'dependencies = [{ git = "--upload-pack=x:" }]\n', "`git` is the whole address of a repository"),
        "a wrong commit": (name + 'dependencies = [{ git = "https://example.com/a", commit = "main" }]\n', "a commit has at least 4 characters"),
        "a folder outside the repository": (name + 'dependencies = [{ git = "https://example.com/a", folder = "../b" }]\n', "must be a folder in the repository"),
        "an unknown console": (name + 'console = "no"\n', "catlang.toml:2:11: error: `console` is `true`, `false`, or \"debug\""),
        "a table that is no list": (name + "[[name]]\n", "catlang.toml:2:1: error: The key `name` is already defined"),
    }

    def run_case(number, what, text, message):
        game = folder / f"game{number}"
        write(game, {"catlang.toml": text, "src/main.cat": MAIN, "src/inner/x.cat": "", "vendor/lib/catlang.toml": 'name = "other"\n',
                     "vendor/lib/src/index.cat": ""})
        fails(what, game, message, "check")

    with ThreadPoolExecutor(4) as pool:
        list(pool.map(lambda job: run_case(job[0], job[1][0], *job[1][1]), enumerate(cases.items())))

    write(folder, {"local/catlang.toml": name + 'dependencies = [{ git = "https://example.com/other", path = "../other" }]\n', "local/src/main.cat": MAIN})
    check("a local folder instead of a repository", purr(folder / "local", "run"), (0, "meow\n", ""))


class Repository:
    """A repository in a folder. `purr` gets its address with file://, so the tests need no network."""

    def __init__(self, folder):
        self.folder, self.address = folder, folder.as_uri()
        folder.mkdir(parents=True)
        self.git("init", "--quiet", "--initial-branch=main")

    def git(self, *args):
        settings = ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false",
                    "-c", "core.autocrlf=false", "-c", "protocol.file.allow=always"]
        return subprocess.run(["git", *settings, *args], cwd=self.folder, check=True, capture_output=True, text=True).stdout.strip()

    def commit(self, files, tag=None):
        """Commits the files, and gives the commit."""
        write(self.folder, files)
        self.git("add", "--all")
        self.git("commit", "--quiet", "--allow-empty", "-m", "a change")
        if tag:
            self.git("tag", "--force", tag)
        return self.git("rev-parse", "HEAD")


def package(name, text, dependencies=()):
    """The files of a library with one function `text`."""
    return {"catlang.toml": f'name = "{name}"\ndependencies = [{", ".join(dependencies)}]\n',
            "src/index.cat": f'fn text() -> string {{ "{text}" }}\n'}


def test_git(folder):
    """Versions, `catlang.lock`, `update`, and `tree`."""
    downloads = {"PURR_DOWNLOADS": str(folder / "downloads")}
    run = lambda *args, at="game": purr(folder / at, *args, **downloads)
    noise = Repository(folder / "noise")
    first = noise.commit(package("noise", "one"), "v1")
    second = noise.commit(package("noise", "two"), "v2")
    a, b = first[:7], second[:7]
    lock = folder / "game/catlang.lock"
    main = 'import std.{print}\nimport noise\nfn main() { print(noise.text()) }\n'

    def game(*dependencies, code=main, at="game"):
        write(folder / at, {"catlang.toml": f'name = "game"\ndependencies = [{", ".join(dependencies)}]\n', "src/main.cat": code})

    of = lambda address, more="": f'{{ git = "{address}"{more} }}'
    game(of(noise.address, ', tag = "v1"'))
    code, out, err = run("run")
    check("a tag", (code, out, err), (0, "one\n", f"downloading {noise.address}\nadded noise {a} (v1)\n"))
    check("catlang.lock", lock.read_text(encoding="utf-8"), f"""# Generated from catlang.toml. Commit this file, but don't edit it.

[[package]]
name = "noise"
git = "{noise.address}"
commit = "{first}"
versions = ["tag v1"]
used_by = ["game"]
""")
    noise.git("tag", "--force", "v1", second)
    check("a tag that moved", run("run"), (0, "one\n", ""))
    text = lock.read_bytes()
    lock.write_bytes(text.replace(b"\n", b"\r\n"))
    check("line ends of Windows", run("build", "--locked")[0], 0)
    code, out, err = run("update")
    check("update to a tag that moved", (code, out, err.splitlines()[1:]), (0, "", [f"changed noise {a} -> {b} (v1). Somebody moved this tag"]))
    check("update again", run("update")[:2], (0, "nothing to update\n"))
    noise.git("tag", "--force", "v1", first)

    game(of(noise.address, ', branch = "main"'))
    code, _, err = run("build", "--locked")
    check("--locked with a new version", (code, "catlang.lock has no commit for branch main, and `--locked`" in err), (1, True))
    check("a branch", run("run")[:2], (0, "two\n"))
    third = noise.commit(package("noise", "three"))
    check("a newer commit on the branch", run("run"), (0, "two\n", ""))
    game(of(noise.address))
    check("no version any more", run("run"), (0, "two\n", ""))
    check("update to the default branch", run("update", "noise")[2].splitlines()[1:], [f"changed noise {b} -> {third[:7]} (default branch)"])
    game(of(noise.address + "/"))
    check("another form of the address", (run("update")[:2], run("run")[1]), ((0, "nothing to update\n"), "three\n"))
    game(of(noise.address, f', commit = "{first[:10]}"'))
    check("the start of a commit", run("run")[1], "one\n")
    game(of(noise.address, ', tag = "v9"'))
    fails_here = lambda what, message, *args: check(what, (lambda r: r[0] == 1 and message in r[2] and "   at " not in r[2] or r)(run(*args)), True)
    fails_here("a missing tag", "error: the repository has no tag `v9`", "check")
    game(of(noise.address, ', branch = "wild"'))
    fails_here("a missing branch", "error: the repository has no branch `wild`", "check")
    bare = Repository(folder / "bare")
    commit = bare.commit({"a.txt": ""})[:7]
    game(of(bare.address))
    fails_here("a repository without a package", f"error: the repository {bare.address} at {commit} has no catlang.toml", "check")
    game(of(bare.address, ', folder = "a/b"'))
    fails_here("a folder that a repository does not have", f"error: there is no folder a/b in the repository {bare.address} at {commit}", "check")
    game(of((folder / "nowhere").as_uri()))
    fails_here("a missing repository", "could not download file://", "check")

    # The path of a download would show the folder of the user to everybody who has the program.
    stone = Repository(folder / "stone")
    stone.commit({"catlang.toml": 'name = "stone"\n', "src/index.cat": 'fn fall() {\n    panic("a stone fell")\n}\n'})
    game(of(stone.address), code="import stone\nfn main() { stone.fall() }\n", at="falling")
    code, _, err = run("run", at="falling")
    check("the path of a downloaded file", (code, "\nstone/src/index.cat:2: stopped: a stone fell" in err or err), (2, True))

    # Another computer has only the files of the game, and the recorded commit is on no branch any more.
    lonely = Repository(folder / "lonely")
    lost = lonely.commit(package("lonely", "lost"))
    alone = 'import std.{print}\nimport lonely\nfn main() { print(lonely.text()) }\n'
    game(of(lonely.address), code=alone, at="shared")
    check("a repository", run("run", at="shared")[1], "lost\n")
    lonely.git("commit", "--quiet", "--amend", "--allow-empty", "-m", "another")
    lonely.git("config", "uploadpack.allowAnySHA1InWant", "true")
    code, out, err = purr(folder / "shared", "run", "--locked", PURR_DOWNLOADS=str(folder / "other computer"))
    check("another computer", (code, out, lost != lonely.git("rev-parse", "HEAD")), (0, "lost\n", True))

    # A local folder instead of the repository, for every package.
    physics = Repository(folder / "physics")
    physics.commit({**package("physics", "", [of(noise.address, ', tag = "v1"')]), "src/index.cat": "import noise\nfn text() -> string { noise.text() }\n"})
    write(folder / "mine", package("noise", "my copy"))
    both = 'import std.{print}\nimport physics\nfn main() { print(physics.text()) }\n'
    game(of(physics.address), of(noise.address, ', path = "../mine"'), code=both)
    code, out, err = run("run")
    check("a local folder for every package", (code, out, f"removed noise {first[:7]}" in err), (0, "my copy\n", True))
    check("its record", 'path = "../mine"\nused_by = ["game", "physics"]' in lock.read_text(encoding="utf-8"), True)
    fails_here("update a local folder", "noise is a local folder", "update", "noise")
    fails_here("update something unknown", "no dependency has the name wind", "update", "wind")
    lock.write_text("[[package]]\nname = 3\n", encoding="utf-8")
    fails_here("a broken catlang.lock", "this is not what `purr` writes", "check")


def test_platforms(folder):
    """Platforms that packages describe, for which `purr` builds, and commands that start programs for them."""
    this = {"win32": "windows", "darwin": "macos"}.get(sys.platform, "linux")
    toy = '[platforms.toy]\ntarget = "thumbv4t-none-eabi"\n'
    game = folder / "game"
    write(folder, {
        "game/src/main.cat": "import std.{print}\nimport place\nfn main() { print(place.NAME) }\n",
        "game/src/place.cat": 'let NAME = "here"\n',
        "game/tests/place.cat": 'import std.testing.{equal}\nimport game.place\n@test\nfn is_here() { equal(place.NAME, "here") }\n',
        "one/catlang.toml": 'name = "one"\n' + toy, "one/src/index.cat": "",
        "two/catlang.toml": 'name = "two"\n' + toy, "two/src/index.cat": "",
    })

    def manifest(text, name="game"):
        write(folder, {f"{name}/catlang.toml": f'name = "{name}"\n{text}'})

    mistakes = {
        "a platform that nobody describes": ('platform = "moon"\n', "catlang.toml:2:12: error: no package describes the platform `moon`"),
        "a description as `platform`": ('[platform.toy]\ntarget = "x"\n', "`platform` is the name of the platform to build for"),
        "no target": ("[platforms.toy]\n", "the platform `toy` needs a `target`"),
        "an unknown processor": ('[platforms.toy]\ntarget = "z80-none"\n', "the processor of the target `z80-none` is not known"),
        "an unknown setting": (toy + "flags = []\n", "a platform has no setting `flags`"),
        "a system that is no bool": (toy + 'system = "no"\n', "`system` is `true` or `false`, without quotes"),
        "a binary with a system": (toy + 'output = "binary"\n', "so it needs `system = false`"),
        "an unknown output": (toy + 'output = "rom"\n', '`output` is "program" or "binary", and not "rom"'),
        "a platform that is its own base": (toy + 'base = "toy"\n', "the platform `toy` cannot be its own `base`"),
        "a wrong extension": (toy + 'extension = "../x"\n', "`../x` cannot be the `extension` of a platform"),
        "the extension of the program": (toy + 'system = false\noutput = "binary"\nextension = ".elf"\n', "needs another `extension`"),
        "a wrong processor name": (toy + 'cpu = "-x"\n', "`-x` cannot be the `cpu` of a platform"),
        "a name that `build` uses": ('[platforms.release]\ntarget = "x"\n', "`release` cannot be the name of a platform"),
        "a command that is a text": ('[run]\ntoy = "x"\n', "the command is a list of a program and its arguments"),
        "a command for an unknown computer": ('[run.toy]\namiga = ["{program}"]\n', "`amiga` is not a computer that `purr` runs on"),
        "a mistake for another computer": ('[run.toy]\nwindows = ["{program}"]\nmacos = ["{program}"]\nlinux = "x"\n', "the command is a list of a program and its arguments"),
        "a command without the program": ('[run]\ntoy = ["x"]\n', "the command does not contain `{program}`"),
    }
    for what, (text, message) in mistakes.items():
        manifest(text)
        fails(what, game, message, "check")

    both = 'dependencies = [{ path = "../one" }, { path = "../two" }]\n'
    manifest('platform = "toy"\n' + both)
    fails("two descriptions", game, "the packages one and two both describe the platform `toy`", "check")
    manifest('platform = "toy"\n' + both + toy + 'base = "linux"\n')
    check("the description of the package itself", purr(game, "check"), (0, "", ""))
    manifest(both)
    check("a platform that is not used", purr(game, "run"), (0, "here\n", ""))
    fails("no name of a platform", game, "--platform needs the name of a platform", "check", "--platform")
    outside = Repository(folder / "outside")
    outside.commit({"catlang.toml": 'name = "outside"\n' + toy + 'script = "../a.ld"\n', "src/index.cat": ""})
    manifest(f'platform = "toy"\ndependencies = [{{ git = "{outside.address}" }}]\n')
    code, _, err = purr(game, "check", PURR_DOWNLOADS=str(folder / "downloads"))
    check("a script outside of the repository", (code, "cannot use a folder outside of it" in err), (1, True))
    (game / "catlang.lock").unlink()  # Without this, the next command reports that `outside` is removed.

    # Files for the platform, and for its base.
    manifest('platform = "toy"\n' + toy + 'base = "linux"\nsystem = false\n')
    write(game, {"src/place.linux.cat": 'let NAME = 3\n'})
    if this != "linux":
        fails("a file for the base", game, "place.cat:4:34: error: expected i32, but this is string", "check", "--platform", "toy")
    write(game, {"src/place.toy.cat": 'let NAME = "toy"\n'})
    check("a file for the platform", purr(game, "check", "--platform", "toy"), (0, "", ""))
    (game / "src/place.linux.cat").unlink()
    # `check` uses the platform of `test` for the `tests` folder, and the one of the manifest for the package.
    library = folder / "library"
    answer = lambda name: ('import library\nimport std.build.{is_platform}\nimport std.testing.{equal}\n'
                           f'@only(if: is_platform("{name}"))\nfn answer() -> i32 {{ 42 }}\n@test\nfn doubles() {{ equal(library.double(21), answer()) }}\n')
    manifest('platform = "toy"\n' + toy + "system = false\n", "library")
    write(library, {"src/index.cat": "fn double(n: i32) -> i32 { n * 2 }\n", "src/own.toy.cat": "fn one() -> i32 { 1 }\n", "tests/numbers.cat": answer(this)})
    check("a test for this computer", [purr(library, command)[0] for command in ("check", "test", "build")], [0, 0, 0])
    fails("the same test for the other platform", library, "there is no `answer` here", "check", "--platform", "toy")
    write(library, {"tests/numbers.cat": answer("toy")})
    for command in ("check", "test"):
        fails(f"a test for the other platform, with {command}", library, "there is no `answer` here", command)
    write(library, {"tests/numbers.cat": answer(this), "src/own.toy.cat": "fn one() -> i32 { true }\n"})
    fails("a mistake for the platform of a library", library, "own.toy.cat:1:19: error: expected i32", "check")
    check("the tests do not contain it", purr(library, "test")[0], 0)
    shutil.rmtree(library / "tests")
    fails("the same mistake without tests", library, "own.toy.cat:1:19: error: expected i32", "check")
    check("tests are for this computer", purr(game, "test")[:2], (0, "ok      tests.place.is_here\n\n1 test passed\n"))
    fails("tests on the platform", game, "the platform `toy` has no operating system, and tests need one to start", "test", "--platform", "toy")
    check("this computer instead", purr(game, "run", "--platform", this), (0, "here\n", ""))

    found = subprocess.run(["clang", "--print-prog-name=ld.lld"], capture_output=True, text=True, encoding="utf-8").stdout.strip()
    if not (os.path.isabs(found) or shutil.which("ld.lld")):
        print("not run: programs for other platforms, because Clang has no lld on this computer")
        return

    # Another name for this computer.
    target = subprocess.run(["clang", "-dumpmachine"], capture_output=True, text=True, encoding="utf-8").stdout.strip()
    write(game, {"src/place.mine.cat": '@link("adding")\nextern "C" { fn total() -> i32 }\nlet NAME = "mine"\nfn sum() -> i32 { total() }\n',
                 "src/main.cat": "import std.{print}\nimport place\nfn main() { print(f\"{place.NAME} {place.sum()}\") }\n",
                 "c/platform.c": "int platform_part(void) { return PART; }\n", "c/include/adding.h": "int platform_part(void);\n",
                 "c/adding.c": '#include <adding.h>\nint total(void) { return platform_part() + BASE + OWN; }\n'})
    mine = f"""platform = "mine"
[platforms.mine]
base = "{this}"
target = "{target}"
sources = ["c/platform.c"]
include = ["c/include"]
defines = {{ PART = "100" }}
[c.adding]
sources = ["c/adding.c"]
[c.adding.{this}]
defines = {{ BASE = "20" }}
[c.adding.mine]
defines = {{ OWN = "3" }}
"""
    manifest(mine)
    fails("no command for the platform", game, "The table [run] in catlang.toml names a program that can", "run")
    manifest(mine + '[run]\nmine = ["{program}"]\n')
    check("a platform with a base", purr(game, "run"), (0, "mine 123\n", ""))
    check("its folder", (game / f"build/mine/debug/game{SUFFIX}").is_file(), True)
    other = "linux" if this == "windows" else "windows"
    manifest(mine + f'[run.mine]\n{other} = ["no_such_emulator", "{{program}}"]\n{this} = ["{{program}}"]\n')
    check("a command for each computer", purr(game, "run"), (0, "mine 123\n", ""))
    manifest(mine + f'[run.mine]\n{other} = ["{{program}}"]\n')
    fails("no command for this computer", game, f"has no command for this computer, which would be `{this}`", "run")
    manifest(mine + '[run]\nmine = ["no_such_emulator", "{program}"]\n')
    fails("a command that does not exist", game, "error: could not start `no_such_emulator`", "run")

    manifest(mine.replace("[c.adding]", 'sysroot = "none"\n[c.adding]', 1))
    fails("a missing sysroot", game, "error: there is no folder none", "build")
    manifest(mine.replace("[c.adding]", 'script = "none.ld"\n[c.adding]', 1))
    fails("a missing script", game, "error: there is no file none.ld", "build")
    write(folder, {"broken.py": "import sys\nsys.exit('no such machine')\n"})
    manifest(mine + f"[run]\nmine = ['{sys.executable}', '{folder / 'broken.py'}', '{{program}}']\n")
    fails("tests that cannot start", game, "could not list them, and ended with the exit code 1:\nno such machine", "test", "--platform", "mine")

    # Ready-made files of the base are not for this platform. `#` starts a comment in assembly code for a PC, but only `.S`
    # has the macros.
    write(game, {"lib/base.dll": "base", "lib/own.dll": "own", "c/empty.s": "# if this were for the preprocessor, it would be a mistake\n" if "x86_64" in target else "",
                 "c/more.S": "#ifndef OWN\n#error no macros\n#endif\n"})
    ready = mine.replace('[c.adding]\nsources = ["c/adding.c"]\n', "").replace('{ BASE = "20" }', '{ BASE = "20" }\nfolder = "lib"\ncopy = ["lib/base.dll"]')
    ready = ready.replace('{ OWN = "3" }', '{ OWN = "3" }\nsources = ["c/adding.c", "c/empty.s", "c/more.S"]\ncopy = ["lib/own.dll"]')
    manifest(ready + '[run]\nmine = ["{program}"]\n')
    check("C code instead of the files of the base", purr(game, "run"), (0, "mine 123\n", ""))
    check("only its own files", sorted(p.name for p in (game / "build/mine/debug").glob("*.dll")), ["own.dll"])
    times = lambda: {p.name.split("-")[0]: p.stat().st_mtime_ns for p in (game / "build/mine/c/adding").glob("*.o")}
    before = times()
    check("assembly code is compiled once", (purr(game, "build")[0], times() == before, "empty" in before), (0, True, True))

    # The example for the Game Boy Advance.
    shutil.copytree(ROOT / "examples/gba", folder / "gba", ignore=shutil.ignore_patterns("build"))
    chase = folder / "gba/chase"
    text = (chase / "catlang.toml").read_text(encoding="utf-8")
    show = "import sys; print(sys.argv[1].replace(chr(92), '/').rsplit('/', 2)[1:], sys.argv[2:])"
    write(chase, {"catlang.toml": text[:text.index("[run")] + f"[run]\ngba = ['{sys.executable}', \"-c\", \"{show}\", \"{{program}}\"]\n"})
    check("a command with arguments", purr(chase, "run", "--release", "--", "a b"), (0, "['release', 'chase.gba'] ['a b']\n", ""))
    rom = (chase / "build/gba/release/chase.gba").read_bytes()
    header = rom[0xA0:0xC0]
    check("the header", (header[:5], header[12:16], header[18], (sum(header[:30]) + 0x19) % 256), (b"CHASE", b"CCHE", 0x96, 0))
    check("the size of the ROM", 2000 < len(rom) < 20000, True)
    if shutil.which("llvm-objcopy"):
        subprocess.run(["llvm-objcopy", "-O", "binary", "build/gba/release/chase.elf", "other.gba"], cwd=chase, check=True)
        check("the same as llvm-objcopy", (chase / "other.gba").read_bytes() == rom, True)
    parts = lambda: {p.name.split("-")[0] + p.suffix: p.stat().st_mtime_ns for p in (chase / "build/gba/platform").glob("start*.o")}
    before = parts()
    start = folder / "gba/platform/c/start.s"
    start.write_text(start.read_text(encoding="utf-8").replace("    .space 156\n", '    .incbin "logo.bin"\n'), encoding="utf-8")
    logo = folder / "gba/platform/c/logo.bin"
    logo.write_bytes(b"\1" * 156)
    check("a file in assembly code", (purr(chase, "build", "--release")[0], (chase / "build/gba/release/chase.gba").read_bytes()[4:160]), (0, b"\1" * 156))
    logo.write_bytes(b"\2" * 156)
    check("the file changed", (purr(chase, "build", "--release")[0], (chase / "build/gba/release/chase.gba").read_bytes()[4:160]), (0, b"\2" * 156))
    check("it was compiled again", parts() != before, True)
    script = folder / "gba/platform/c/gba.ld"
    script.write_text(script.read_text(encoding="utf-8").replace("> iwram AT > rom", "> iwram"), encoding="utf-8")
    write(chase, {"src/main.cat": (chase / "src/main.cat").read_text(encoding="utf-8").replace("fn main() {", "global var steps = 5\nfn main() {\n    steps += 1\n    print(steps)", 1)})
    fails("a hole in the binary", chase, "MB of nothing between", "build", "--release")


def test_c_libraries(folder):
    """C code and ready-made files, for the libraries that a program uses."""
    platform = {"win32": "windows", "darwin": "macos"}.get(sys.platform, "linux")
    write(folder, {
        "game/catlang.toml": 'name = "game"\ndependencies = [{ path = "../native" }]\n',
        "game/src/main.cat": "import std.{print}\nimport native\nfn main() { print(native.total()) }\n",
        "native/catlang.toml": f"""name = "native"
[c.adding]
sources = ["c code/a*.c", "c code/other.c"]
include = ["c code/include"]
defines = {{ FIRST = "1" }}
[c.adding.{platform}]
defines = {{ SECOND = "20" }}
[c.adding.switch]
sources = ["missing.c"]
[c.unused]
sources = ["c code/broken.c"]
[c.elsewhere.switch]
folder = "missing"
""",
        "native/src/index.cat": """@link("adding")
extern "C" { fn native_total(more: i32) -> i32 }
@link("unused")
extern "C" { fn native_unused() }
fn total() -> i32 { native_total(300) }
fn never() { native_unused() }
@test
fn adds() { assert(total() == 4321, "total") }
""",
        "native/c code/adding.c": '#include "parts.h"\nint native_total(int more) { return FIRST + SECOND + more + PART + other(); }\n',
        "native/c code/other.c": "int other(void) { return 0; }\n",
        "native/c code/include/parts.h": "int other(void);\n#define PART 4000\n",
        "native/c code/broken.c": "this is not C\n",
    })
    game, native = folder / "game", folder / "native"
    check("C code of a package", purr(game, "run"), (0, "4321\n", ""))
    check("C code in tests", purr(native, "test")[0], 0)
    built = game / "build/c/adding"
    check("a library that nothing uses", (game / "build/c/unused").exists(), False)
    times = lambda: {p.name.split("-")[0]: p.stat().st_mtime_ns for p in built.glob("*.o")}
    before = times()
    check("again", (purr(game, "run", "--release"), times() == before), ((0, "4321\n", ""), True))
    write(native, {"c code/include/parts.h": "int other(void);\n#define PART 5000\n"})
    check("a header that changed", purr(game, "run"), (0, "5321\n", ""))
    after = times()
    check("only what depends on it", (after["adding"] != before["adding"], after["other"] == before["other"]), (True, True))
    write(native, {"c code/another.c": "int another;\n"})
    check("a new file", (purr(game, "run")[1], sorted(times())), ("5321\n", ["adding", "another", "other"]))
    write(native, {"c code/other.c": "int other(void) { return }\n"})
    fails("a mistake in C code", game, "could not compile the C library `adding`:\n", "build")
    write(native, {"c code/other.c": "int other(void) { return 0; }\n"})
    check("the mistake is gone", purr(game, "run")[1], "5321\n")

    # The same library as ready-made files, which the game chooses for every package.
    ready = game / "lib"
    ready.mkdir()
    library = ("adding.lib" if platform == "windows" else "libadding.a")
    (ready / library).write_bytes((built / library).read_bytes())
    text = (game / "catlang.toml").read_text(encoding="utf-8")
    write(game, {"data/sound.dll": "one", "data/readme.txt": "", "catlang.toml": text + '[c.adding]\nfolder = "lib"\ncopy = ["data/*.dll"]\n'})
    write(native, {"c code/adding.c": "this would not compile\n"})
    check("ready-made files", purr(game, "run"), (0, "5321\n", ""))
    check("files next to the program", [(game / f"build/debug/{name}").exists() for name in ("sound.dll", "readme.txt")], [True, False])
    write(game, {"data/sound.dll": "two"})
    check("a new version of the file", (purr(game, "build")[0], (game / "build/debug/sound.dll").read_text()), (0, "two"))
    (ready / library).unlink()
    fails("a missing library", game, "needs the C library `adding`, which was not found. No package describes", "build")
    write(game, {"catlang.toml": text + '[c.adding]\nfolder = "none"\n'})
    fails("a missing folder", game, "error: there is no folder none", "build")
    write(game, {"catlang.toml": text + '[c.adding]\nsources = ["none/*.c"]\n'})
    fails("missing files", game, "error: there is no file ", "build")
    write(game, {"a.cpp": "", "catlang.toml": text + '[c.adding]\nsources = ["a.cpp"]\n'})
    fails("C++", game, "a.cpp is not C code", "build")

    write(folder / "second", {"catlang.toml": 'name = "second"\n[c.adding]\nsources = ["a.c"]\n', "src/index.cat": ""})
    write(game, {"catlang.toml": 'name = "game"\ndependencies = [{ path = "../native" }, { path = "../second" }]\n'})
    fails("two descriptions", game, "the packages native and second both describe the C library `adding`", "build")
    outside = Repository(folder / "outside")
    outside.commit({"catlang.toml": 'name = "outside"\n[c.a]\nsources = ["../a.c"]\n', "src/index.cat": ""})
    write(game, {"catlang.toml": f'name = "game"\ndependencies = [{{ git = "{outside.address}" }}]\n', "src/main.cat": MAIN})
    code, _, err = purr(game, "build", PURR_DOWNLOADS=str(folder / "downloads"))
    check("files outside the repository", (code, "cannot use a folder outside of it" in err), (1, True))


def test_editor(folder):
    """`catc lsp` asks `purr` for the packages of a file."""
    noise = Repository(folder / "noise")
    commit = noise.commit({"catlang.toml": 'name = "noise"\ndependencies = [{ path = "waves" }]\n',
                           "src/index.cat": "import waves\nfn hiss() -> i32 { waves.height() }\n",
                           "waves/catlang.toml": 'name = "waves"\n', "waves/src/index.cat": "fn height() -> i32 { 3 }\n"})
    write(folder, {
        "work/game/catlang.toml": 'name = "game"\ndependencies = [{ path = "../physics", as = "motion" }]\ntest_dependencies = [{ path = "../helper" }]\n',
        "work/game/src/main.cat": "import motion\nimport waves\nfn main() { let _ = motion.fall(waves.first()) }\n",
        "work/game/src/waves.cat": "fn first() -> i32 { 1 }\n",
        "work/game/tests/a.cat": "import game.waves.{first}\nimport helper\n@test\nfn works() { helper.same(first(), 1) }\n",
        "work/helper/catlang.toml": 'name = "helper"\n',
        "work/helper/src/index.cat": 'fn same(a: i32, b: i32) { assert(a == b, "same") }\n',
        "work/physics/catlang.toml": 'name = "physics"\n',
        # `index` is the module of the library itself, and it has no tests folder.
        "work/physics/src/index.cat": "import inner\n/// Falls.\nfn fall(n: i32) -> i32 { inner.twice(n) }\n",
        "work/physics/src/inner.cat": "fn twice(n: i32) -> i32 { n * 2 }\n",
    })
    work = folder / "work"
    game, physics = work / "game", work / "physics"
    main, tests, manifest = game / "src/main.cat", game / "tests/a.cat", game / "catlang.toml"
    client = Client(work, compiler=CATC_WITH_PURR, environment={**os.environ, "PURR_DOWNLOADS": str(folder / "downloads")})
    for path in (main, tests, physics / "src/index.cat", physics / "src/inner.cat"):
        client.open(path)
        check(f"no mistakes in {path.name}", client.mistakes(path), [])
    check("hover over a dependency", "Falls." in (client.hover(main, (2, 28)) or ""), True)
    check("completion", "motion" in client.offers(main, (2, 26)), True)

    client.open(game / "src/waves.cat")
    found = client.about("references", game / "src/waves.cat", (0, 3))
    check("references in the tests", sorted({use["uri"].rsplit("/", 1)[1] for use in found}), ["a.cat", "main.cat", "waves.cat"])
    check("nothing is written", (game / "catlang.lock").exists() or (game / "build").exists(), False)

    def saved(path, text):
        path.write_text(text, encoding="utf-8")
        client.notify("workspace/didChangeWatchedFiles", {"changes": [{"uri": path.as_uri(), "type": 2}]})
        client.about("semanticTokens/full", main)

    text = manifest.read_text(encoding="utf-8")
    messages = lambda path: [d["message"] for d in client.diagnostics.get(path.as_uri(), [])]
    saved(manifest, text.replace("motion", "movement"))
    check("a name that changed", (["there is no module `motion`" in m for m in messages(main)][:1], messages(manifest)), ([True], []))
    saved(manifest, text + "nmae = 3\n")
    check("a mistake in the manifest", ([m[:33] for m in messages(manifest)], client.diagnostics[manifest.as_uri()][0]["range"]["start"]),
          (["a package has no setting `nmae`. "], {"line": 3, "character": 0}))
    saved(manifest, text)
    check("the mistake is gone", (messages(main), messages(manifest)), ([], []))

    # A dependency that is not downloaded yet.
    write(game, {"src/main.cat": "import motion\nimport noise\nimport waves\nfn main() { let _ = motion.fall(waves.first() + noise.hiss()) }\n"})
    client.change(main, main.read_text(encoding="utf-8"))
    saved(manifest, text.replace("dependencies = [", f'dependencies = [{{ git = "{noise.address}" }}, ', 1))
    check("a missing download", ["`purr build` downloads it" in m for m in messages(manifest)], [True])
    check("it is still missing", (folder / "downloads").exists(), False)
    code, _, err = purr(game, "build", PURR_DOWNLOADS=str(folder / "downloads"))
    check("build", (code, f"added noise {commit[:7]}" in err), (0, True))
    saved(game / "catlang.lock", (game / "catlang.lock").read_text(encoding="utf-8"))
    check("after the download", (messages(main), messages(manifest)), ([], []))
    target = client.about("definition", main, (3, 55))
    downloaded = next(p for p in (folder / "downloads").rglob("src/index.cat") if "hiss" in p.read_text(encoding="utf-8"))
    check("definition in a download", target and target["uri"].rsplit("/", 3)[1:], [commit, "src", "index.cat"])
    client.open(downloaded)
    check("a file in a download", (client.mistakes(downloaded), "height" in (client.hover(downloaded, (1, 28)) or "")), ([], True))

    # The manifest names the platform.
    write(folder, {"toy/catlang.toml": 'name = "toy"\nplatform = "toy"\n[platforms.toy]\ntarget = "thumbv4t-none-eabi"\nbase = "linux"\nsystem = false\n',
                   "toy/src/main.cat": "import part\nfn main() { part.start(size_of<usize>()) }\n", "toy/src/part.toy.cat": "fn start(size: usize) {}\n"})
    path = folder / "toy/src/main.cat"
    client.open(path)
    check("a file for the platform of the package", (client.mistakes(path), "usize" in (client.hover(path, (1, 18)) or "")), ([], True))
    client.change(path, 'import std.{read_file}\nfn main() {\n    if let .Ok(_) = read_file("levels.txt") {}\n}\n')
    check("a function that needs an operating system", [(d["message"], d["range"]["start"]) for d in client.mistakes(path)],
          [("`read_file` needs an operating system, and the platform `toy` has none", {"line": 2, "character": 20})])

    # A library is checked for its platform, and its tests for this computer.
    write(folder, {"work/parts/catlang.toml": 'name = "parts"\nplatform = "toy"\n[platforms.toy]\ntarget = "thumbv4t-none-eabi"\nsystem = false\n',
                   "work/parts/src/index.cat": "import own\nfn double(n: i32) -> i32 { n * 2 }\n",
                   "work/parts/src/own.toy.cat": "fn bits() -> i32 { 32 }\n", "work/parts/src/own.cat": "fn bits() -> i32 { 64 }\n",
                   "work/parts/tests/a.cat": 'import parts\nimport std.build.{is_platform}\nimport std.testing.{equal}\n@only(if: !is_platform("toy"))\nfn answer() -> i32 { 42 }\n'
                                             "@test\nfn doubles() { equal(parts.double(21), answer()) }\n"})
    source, own, tests = (work / "parts" / name for name in ("src/index.cat", "src/own.toy.cat", "tests/a.cat"))
    for path in (source, own, tests):
        client.open(path)
    for path in (source, own, tests):
        check(f"no mistakes for the platform of {path.name}", client.mistakes(path), [])
    client.change(own, "fn bits() -> i32 { true }\n")
    check("a mistake for the platform of a library", len(client.mistakes(own)), 1)
    found = client.about("references", source, (1, 3))
    check("references in tests for this computer", sorted({use["uri"].rsplit("/", 1)[1] for use in found}), ["a.cat", "index.cat"])
    client.stop()


def test_versions(folder):
    """Packages that need different versions of the same one."""
    downloads = {"PURR_DOWNLOADS": str(folder / "downloads")}
    run = lambda *args: purr(folder / "game", *args, **downloads)
    of = lambda repository, more="": f'{{ git = "{repository.address}"{more} }}'
    noise, terrain, physics = (Repository(folder / name) for name in ("noise", "terrain", "physics"))
    first = noise.commit(package("noise", "one"), "v1")[:7]
    second = noise.commit(package("noise", "two"), "v2")[:7]
    use = lambda name, version: {**package(name, "", [of(noise, version)]), "src/index.cat": "import noise\nfn text() -> string { noise.text() }\n"}
    terrain_first = terrain.commit(use("terrain", ', tag = "v2"'), "v1")[:7]
    physics_first = physics.commit(use("physics", ""), "v1")[:7]
    main = 'import std.{print_part}\nimport physics\nimport terrain\nfn main() { print_part(physics.text()) print_part(terrain.text()) }\n'
    main = main.replace(") print_part", ")\n    print_part")

    def game(*dependencies, code=main, more=""):
        write(folder / "game", {"catlang.toml": f'name = "game"\ndependencies = [{", ".join(dependencies)}]\n{more}', "src/main.cat": code})

    game(of(physics), code="import physics\nfn main() { let _ = physics.text() }\n")
    code, _, err = run("build")
    check("no version, for another package", (code, f"added noise {second} (default branch, for physics)" in err), (0, True))
    noise.commit(package("noise", "three"))
    check("a newer one is recorded", run("update")[0], 0)
    game(of(physics), of(terrain))
    code, out, err = run("run")
    check("a new package asks for a version", (code, out, f"-> {second} (v2, for terrain)" in err, f"added terrain {terrain_first} (default branch)" in err),
          (0, "twotwo", True, True))

    physics_second = physics.commit(use("physics", ', tag = "v1"'), "v2")
    game(of(physics, ', tag = "v2"'), of(terrain))
    code, _, err = run("run")
    check("a conflict", (code, "physics needs noise v1, and terrain needs noise v2\nadd noise to the dependencies of game to choose the version for all packages\n" in err), (1, True))
    game(of(physics, ', tag = "v2"'), of(terrain), of(noise))
    check("a conflict that a version solves", "give noise a version in the manifest of game" in run("run")[2], True)
    game(of(physics, ', tag = "v2"'), of(terrain), of(noise, ', tag = "v1"'))
    code, out, err = run("run")
    check("the game decides", (code, out, f"changed noise {second} -> {first} (v1)" in err), (0, "oneone", True))
    code, out, _ = run("tree")
    check("tree", (code, out), (0, f"game\n  physics ({physics_second[:7]})\n    noise ({first})\n  terrain ({terrain_first})\n    noise ({first})\n  noise ({first})\n"))
    game(of(noise, ', tag = "v1", as = "a"'), of(noise, ', tag = "v2", as = "b"'))
    check("the game asks for two versions", "game asks for different versions of noise: v1 and v2" in run("check")[2], True)
    terrain.commit(use("terrain", f', commit = "{first}"'), "v2")
    game(of(physics, ', tag = "v2"'), of(terrain, ', tag = "v2"'))
    check("a tag and a commit that are the same", run("run")[:2], (0, "oneone"))

    # A package that only the tests need, and the packages of a repository that use each other.
    tools = Repository(folder / "tools")
    version = tools.commit({**{f"packages/paths/{name}": text for name, text in package("paths", "", ['{ path = "../base" }']).items()},
                            "packages/paths/src/index.cat": "import base\nfn text() -> string { base.text() }\n",
                            **{f"packages/base/{name}": text for name, text in package("base", "base").items()}})[:7]
    game(code=MAIN, more=f'test_dependencies = [{of(tools, ", folder = " + chr(34) + "packages/paths" + chr(34))}]\n')
    write(folder / "game", {"tests/a.cat": 'import paths\nimport std.testing.{equal}\n@test\nfn works() { equal(paths.text(), "base") }\n'})
    code, out, err = run("test")
    check("a folder in a repository", (code, out, f"added base {version}" in err), (0, "ok      tests.a.works\n\n1 test passed\n", True))
    check("tree with tests", run("tree")[1], f"game\nonly for tests\n  paths ({version})\n    base ({version})\n")
    tools.commit({"packages/paths/catlang.toml": 'name = "paths"\ndependencies = [{ path = "../../../../outside" }]\n'})
    check("a folder outside the repository", "a package in a repository cannot use a folder outside of it" in run("update")[2], True)

    # A repository with a submodule.
    outer = Repository(folder / "outer")
    outer.git("submodule", "--quiet", "add", noise.address, "inner")
    outer.commit({"catlang.toml": 'name = "outer"\nsource = "inner/src"\n'})
    game(of(outer), code='import std.{print}\nimport outer\nfn main() { print(outer.text()) }\n')
    # Git does not allow a submodule in a local folder without this.
    allow = {"GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "protocol.file.allow", "GIT_CONFIG_VALUE_0": "always"}
    check("a submodule", purr(folder / "game", "run", **downloads, **allow)[:2], (0, "three\n"))
    left = [p.relative_to(folder).as_posix() for p in (folder / "downloads/packages").rglob(".git")]
    check("no repositories in the downloads", left, [])

    # Several builds at once download the same repository.
    with ThreadPoolExecutor(4) as pool:
        again = {"PURR_DOWNLOADS": str(folder / "again"), **allow}
        for i in range(4):
            write(folder / f"game{i}", {"catlang.toml": f'name = "game"\ndependencies = [{of(noise)}]\n', "src/main.cat": MAIN})
        check("four at once", list(pool.map(lambda i: purr(folder / f"game{i}", "check", **again)[0], range(4))), [0] * 4)


def test_examples(_):
    """The examples of the project have no mistakes, and their recorded versions are current."""
    for manifest in sorted((ROOT / "examples").rglob("catlang.toml")):
        check(f"the example {manifest.parent.name}", purr(manifest.parent, "check", "--locked"), (0, "", ""))


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="purr-", ignore_cleanup_errors=True) as temporary:
        parts = [test_new, test_command_line, test_program, test_console, test_tests, test_manifests, test_git, test_versions, test_c_libraries, test_platforms,
                 test_editor, test_examples]
        folders = [Path(temporary).resolve() / part.__name__ for part in parts]
        for folder in folders:
            folder.mkdir()
        with ThreadPoolExecutor() as pool:
            for job in [pool.submit(part, folder) for part, folder in zip(parts, folders)]:
                if problem := job.exception():
                    failures.append("".join(traceback.format_exception(problem)))
    print("\n".join(failures))
    print(f"{count} checks of purr, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
