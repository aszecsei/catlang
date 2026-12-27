"""Test `purr` with packages in a temporary folder.

Usage: python tools/test_purr.py
"""
import os
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PURR = ROOT / "purr/bin/Release/net10.0/purr.dll"
SUFFIX = ".exe" if os.name == "nt" else ""
MAIN = 'import std.{print}\nfn main() { print("meow") }\n'
failures, count = [], 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}\n    found:  {found}\n    wanted: {wanted}")


def purr(folder, *args):
    done = subprocess.run(["dotnet", str(PURR), *args], cwd=folder, capture_output=True, text=True, encoding="utf-8", timeout=60,
                          stdin=subprocess.DEVNULL)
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
    write(game, {"src/main.cat": MAIN + "import helper\n"})
    code, _, err = purr(game, "check")
    check("a test dependency in the code", (code, err.count("error: "), "There is a library `helper`, but the library `game` does not list it" in err), (1, 1, True))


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
        "C libraries": (name + '[c.raylib]\nfolder = "lib"\n', "cannot provide C libraries yet"),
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
        "git": (name + 'dependencies = [{ git = "https://example.com/a" }]\n', "cannot download dependencies yet"),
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


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="purr-", ignore_cleanup_errors=True) as temporary:
        parts = [test_new, test_command_line, test_program, test_tests, test_manifests]
        folders = [Path(temporary).resolve() / part.__name__ for part in parts]
        for folder in folders:
            folder.mkdir()
        with ThreadPoolExecutor() as pool:
            for job in [pool.submit(part, folder) for part, folder in zip(parts, folders)]:
                job.result()
    print("\n".join(failures))
    print(f"{count} checks of purr, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
