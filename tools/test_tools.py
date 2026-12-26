"""Test the command line of `catc`, and `install.py` in a temporary folder.

The path of the user and the extensions of VS Code stay as they are: the tests use another key of the registry, and another
profile of VS Code.

Usage: python tools/test_tools.py [--all]
    --all also installs the extension, which downloads parts of it, and needs VS Code and Node.js
"""
import contextlib
import io
import os
import re
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import install
from lsp_client import CATC, ROOT

IS_WINDOWS = os.name == "nt"
SUFFIX = ".exe" if IS_WINDOWS else ""
failures, count = [], 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}\n    found:  {found}\n    wanted: {wanted}")


def contains(what, text, part):
    check(what, part if part in text else text, part)


def catc(*args, folder, program=("dotnet", str(CATC)), **more):
    done = subprocess.run([*program, *args], cwd=folder, capture_output=True, text=True, encoding="utf-8", **more)
    return done.returncode, done.stdout, done.stderr


def test_command_line(folder):
    game = folder / "my.game"
    game.mkdir()
    (game / "main.cat").write_text('import std.{print}\nfn main() { print("meow") }\n', encoding="utf-8")

    for option in ("--help", "-h"):
        code, out, _ = catc(option, folder=game)
        check(f"catc {option}", (code, out.startswith("usage: catc")), (0, True))
    check("catc without arguments", catc(folder=game)[:2], (1, ""))
    code, out, _ = catc("--version", folder=game)
    check("catc --version", (code, out.startswith("catc 0.")), (0, True))
    check("run .", catc("run", ".", folder=game), (0, "meow\n", ""))

    names = lambda place: {p.name for p in place.iterdir()} - {"main.cat", "my.game"}
    check("build .", (catc("build", ".", folder=game)[0], names(game)), (0, {"my.game" + SUFFIX}))
    check("build main.cat", (catc("build", "main.cat", folder=game)[0], names(game)), (0, {"my.game" + SUFFIX, "main" + SUFFIX}))
    if IS_WINDOWS:
        check("build a folder", (catc("build", "my.game", folder=folder)[0], names(folder)), (0, {"my.game.exe"}))

    message = "the program needs the C library `missing_cat`, which was not found"
    (game / "main.cat").write_text('@link("missing_cat")\nextern "C" { fn missing_cat() }\nfn main() { missing_cat() }\n', encoding="utf-8")
    code, _, err = catc("build", ".", folder=game)
    check("a missing library", (code, err.count(message)), (1, 1))
    # Its function is missing, but this is no reason to look for a library.
    (game / "main.cat").write_text('@link("missing_cat", if: false)\nextern "C" { fn missing_cat() }\nfn main() { missing_cat() }\n', encoding="utf-8")
    code, _, err = catc("build", ".", folder=game)
    check("a missing function", (code, err.count(message)), (1, 0))


def test_readme(folder):
    """The example at the start prints what is below it."""
    program, output = re.findall(r"```(?:catlang|text)\n(.*?)```", (ROOT / "README.md").read_text(encoding="utf-8"), re.S)[:2]
    (folder / "cats.cat").write_text(program, encoding="utf-8")
    check("the example in README.md", catc("run", "cats.cat", folder=folder), (0, output, ""))


def call_install(*args):
    """Calls the script, with its exit code and what it prints."""
    out = io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
        code = install.main([str(arg) for arg in args])
    return code, out.getvalue()


def test_install(folder, with_vscode):
    place, options = folder / "a place" / "catlang", [] if with_vscode else ["--no-vscode"]
    options += ["--to", place]
    program = str(place / install.PROGRAM)

    # Something of somebody else.
    place.mkdir(parents=True)
    (place / "photo.png").write_text("cat")
    for more in ([], ["--remove"]):
        code, out = call_install("--yes", *more, *options)
        contains(f"another folder {more}", out, "contains something else than `catc`")
        check(f"another folder stays {more}", (code, [p.name for p in place.iterdir()]), (1, ["photo.png"]))
    (place / "photo.png").unlink()

    code, out = call_install("--yes", *options)
    check("install", (code, "" if code == 0 else out), (0, ""))
    contains("the message", out, f"in {place}")
    check("on the path", install.is_on_path(place), True)
    if IS_WINDOWS:
        check("the whole path", install.read_windows_path(), (f"%USERPROFILE%\\tools;C:\\cats;{place}", 2))
    (folder / "main.cat").write_text('import std.{print}\nimport math.{Vec2f}\nfn main() { print(Vec2f { x: 1.0, y: 2.0 }.x) }\n', encoding="utf-8")
    check("the installed compiler", catc("run", "main.cat", folder=folder, program=[program]), (0, "1.0\n", ""))
    check("nothing else is left", [p.name for p in place.parent.iterdir()], ["catlang"])

    # Windows does not replace programs that are running.
    if IS_WINDOWS:
        busy = subprocess.Popen([program, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        code, out = call_install("--yes", "--no-vscode", "--to", place)
        contains("while it runs", out, "is in use")
        check("it is still there", (code, [p.name for p in place.parent.iterdir()]), (1, ["catlang"]))
        busy.communicate()
        check("it still works", catc("--version", folder=folder, program=[program])[0], 0)

    (place / "std" / "old.cat").write_text("")
    code, out = call_install("--yes", "--no-vscode", "--to", place)
    check("install again", (code, (place / "std" / "old.cat").exists()), (0, False))
    if IS_WINDOWS:
        check("the path has it once", install.read_windows_path()[0].count(str(place)), 1)

    if with_vscode:
        listed = install.run("", "code", *install.VSCODE_OPTIONS, "--list-extensions")
        check("the extension", install.EXTENSION in listed.split(), True)

    code, out = call_install("--remove", "--yes", *options)
    check("remove", (code, list(place.parent.iterdir()), install.is_on_path(place)), (0, [], False))
    if IS_WINDOWS:
        check("the path is as before", install.read_windows_path(), ("%USERPROFILE%\\tools;C:\\cats", 2))
    if with_vscode:
        listed = install.run("", "code", *install.VSCODE_OPTIONS, "--list-extensions")
        check("no extension", install.EXTENSION in listed.split(), False)
    check("remove again", call_install("--remove", "--yes", *options)[0], 1)


@contextlib.contextmanager
def stand_ins(folder):
    """Another path, another folder for links, and another profile of VS Code."""
    install.LINKS = folder / "bin"
    install.VSCODE_OPTIONS = ["--user-data-dir", str(folder / "user"), "--extensions-dir", str(folder / "extensions")]
    if not IS_WINDOWS:
        yield
        return
    import winreg
    install.ENVIRONMENT = f"Software\\catlang-test-{os.getpid()}"
    with winreg.CreateKey(winreg.HKEY_CURRENT_USER, install.ENVIRONMENT) as key:
        winreg.SetValueEx(key, "Path", 0, winreg.REG_EXPAND_SZ, "%USERPROFILE%\\tools;C:\\cats")
    try:
        yield
    finally:
        winreg.DeleteKey(winreg.HKEY_CURRENT_USER, install.ENVIRONMENT)


def main():
    with tempfile.TemporaryDirectory(prefix="catlang-tools-", ignore_cleanup_errors=True) as temporary:
        first, second, third = (Path(temporary).resolve() / name for name in "abc")
        for folder in (first, second, third):
            folder.mkdir()
        with stand_ins(second), ThreadPoolExecutor() as pool:
            jobs = [pool.submit(test_command_line, first), pool.submit(test_readme, third), pool.submit(test_install, second, "--all" in sys.argv)]
            for job in jobs:
                job.result()
    print("\n".join(failures))
    print(f"{count} checks of the tools, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
