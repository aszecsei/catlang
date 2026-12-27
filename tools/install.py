"""Install `catc` and `purr`, and the extension for VS Code if VS Code is there.

This builds both programs from this repository, and copies them with `std` and `math` to a folder of its own. Run it again to
replace the installed programs with the current state of the repository.

Usage: python tools/install.py [--yes] [--no-vscode] [--to FOLDER]
       python tools/install.py --remove [--yes] [--to FOLDER]
    --yes answers every question with yes
    --no-vscode leaves out the extension
    --to chooses the folder. The default is %LOCALAPPDATA%\\catlang on Windows, and ~/.local/share/catlang elsewhere
    --remove deletes the folder, takes it off the path, and removes the extension

It needs the .NET SDK, and Node.js for the extension. The programs that `catc` builds need Clang.
"""
import argparse
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
IS_WINDOWS = os.name == "nt"
PROGRAMS = ["catc.exe", "purr.exe"] if IS_WINDOWS else ["catc", "purr"]
PROGRAM = PROGRAMS[0]
EXTENSION = "catlang.catlang"

# The key of the registry that contains the path of the user, and the folder for links to programs on other systems. The
# tests replace both.
ENVIRONMENT = "Environment"
LINKS = Path.home() / ".local/bin"

# More options for the command line of VS Code, for the tests.
VSCODE_OPTIONS = []


class Problem(Exception):
    """A reason to stop that the user should read."""


def default_folder():
    if IS_WINDOWS:
        return Path(os.environ["LOCALAPPDATA"]) / "catlang"
    return Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local/share") / "catlang"


def run(what, *command, folder=ROOT):
    """Runs a program without its messages, unless it fails."""
    found = shutil.which(command[0])
    if not found:
        raise Problem(f"{what} needs `{command[0]}`, which was not found")
    done = subprocess.run([found, *map(str, command[1:])], cwd=folder, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", stdin=subprocess.DEVNULL)
    if done.returncode:
        raise Problem(f"{what} failed:\n{done.stdout}{done.stderr}")
    return done.stdout


# --- The path ---

def is_same(a, b):
    return os.path.normcase(os.path.normpath(os.path.expandvars(a))) == os.path.normcase(os.path.normpath(b))


def read_windows_path():
    """The path of the user, with the type of the value. Variables such as %USERPROFILE% stay as they are."""
    import winreg
    with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, ENVIRONMENT, 0, winreg.KEY_READ) as key:
        try:
            return winreg.QueryValueEx(key, "Path")
        except FileNotFoundError:
            return "", winreg.REG_EXPAND_SZ


def write_windows_path(text, kind):
    import ctypes
    import winreg
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, ENVIRONMENT, 0, winreg.KEY_SET_VALUE) as key:
        winreg.SetValueEx(key, "Path", 0, kind, text)
    # Programs that start from now on get the new path, but terminals that are open do not.
    everyone, setting_change, abort_if_hung = 0xFFFF, 0x1A, 2
    ctypes.windll.user32.SendMessageTimeoutW(everyone, setting_change, 0, "Environment", abort_if_hung, 1000, None)


def is_on_path(folder):
    if IS_WINDOWS:
        return any(part and is_same(part, folder) for part in read_windows_path()[0].split(";"))
    return all(is_link_to(folder, name) for name in PROGRAMS)


def is_link_to(folder, name):
    link = LINKS / name
    return link.is_symlink() and link.resolve() == (folder / name).resolve()


def add_to_path(folder):
    if IS_WINDOWS:
        text, kind = read_windows_path()
        write_windows_path(f"{text.rstrip(';')};{folder}" if text.strip(";") else str(folder), kind)
        return
    # An older installation has only the link to `catc`.
    missing = [name for name in PROGRAMS if not is_link_to(folder, name)]
    for name in missing:
        if (LINKS / name).exists() or (LINKS / name).is_symlink():
            raise Problem(f"{LINKS / name} exists already, and is not a link to this compiler")
    LINKS.mkdir(parents=True, exist_ok=True)
    for name in missing:
        (LINKS / name).symlink_to(folder / name)


def remove_from_path(folder):
    if IS_WINDOWS:
        text, kind = read_windows_path()
        write_windows_path(";".join(part for part in text.split(";") if not (part and is_same(part, folder))), kind)
    else:
        for name in PROGRAMS:
            if is_link_to(folder, name):
                (LINKS / name).unlink()


# --- The compiler ---

def check_folder(folder):
    """Only a folder that this script made can be replaced or deleted."""
    if folder.exists() and not (folder / "catc.dll").is_file() and (not folder.is_dir() or any(folder.iterdir())):
        raise Problem(f"{folder} contains something else than `catc`. Choose another folder with --to")


def move_away(folder):
    """Gives the folder another name, which Windows only allows if no program in it is running."""
    old = folder.with_name(folder.name + ".old")
    if old.exists():
        check_folder(old)
        shutil.rmtree(old)
    try:
        folder.rename(old)
    except PermissionError:
        raise Problem(f"{folder} is in use. Close the programs that `catc run` started, and terminals in this folder, "
                      "and try again. Nothing has changed") from None
    return old


def install_compiler(folder):
    folder.parent.mkdir(parents=True, exist_ok=True)
    # Beside the final folder, so that it only needs another name at the end. A build that fails changes nothing.
    with tempfile.TemporaryDirectory(prefix=folder.name + ".new-", dir=folder.parent) as temporary:
        new = Path(temporary) / "catlang"
        run("building the compiler", "dotnet", "publish", ROOT / "purr/purr.fsproj", "-c", "Release", "--use-current-runtime",
            "--no-self-contained", "-p:PublishReadyToRun=true", "--artifacts-path", Path(temporary) / "build", "-o", new)
        version = " and ".join(run(f"starting `{name}`", str(new / name), "--version").strip() for name in PROGRAMS)
        old = move_away(folder) if folder.exists() else None
        try:
            new.rename(folder)
        except OSError:
            if old:
                old.rename(folder)
            raise
    if old:
        shutil.rmtree(old)
    return version


# --- VS Code ---

def package_extension(package):
    """Makes the file that VS Code installs."""
    with tempfile.TemporaryDirectory(prefix="catlang-extension-") as temporary:
        source = Path(temporary) / "extension"
        shutil.copytree(ROOT / "editors/vscode", source, ignore=shutil.ignore_patterns("node_modules"))
        shutil.copy(ROOT / "LICENSE", source / "LICENSE.txt")
        run("getting the parts of the extension", "npm", "ci", "--omit=dev", folder=source)
        run("packaging the extension", "npx", "--yes", "@vscode/vsce@4", "package", "--out", package,
            "--allow-missing-repository", folder=source)


def install_extension():
    with tempfile.TemporaryDirectory(prefix="catlang-extension-") as temporary:
        package = Path(temporary) / "catlang.vsix"
        package_extension(package)
        run("installing the extension", "code", *VSCODE_OPTIONS, "--install-extension", package, "--force")


def remove_extension():
    if EXTENSION in run("listing the extensions", "code", *VSCODE_OPTIONS, "--list-extensions").split():
        run("removing the extension", "code", *VSCODE_OPTIONS, "--uninstall-extension", EXTENSION)
        print("Removed the extension for VS Code")


# --- The command line ---

def ask(question, is_yes):
    if is_yes:
        return True
    try:
        return input(f"{question} [Y/n] ").strip().lower() in ("", "y", "yes")
    except EOFError:
        print()
        return False


def install(folder, is_yes, with_vscode):
    check_folder(folder)
    print("Building `catc` and `purr`...", flush=True)
    print(f"Installed {install_compiler(folder)} in {folder}")

    place = "your PATH" if IS_WINDOWS else str(LINKS)
    if not is_on_path(folder):
        if ask(f"Add `catc` and `purr` to {place}?", is_yes):
            add_to_path(folder)
            print(f"Added them to {place}. Open a new terminal to use them")
        else:
            print(f"Without this, start the programs in {folder}, and give the path of `catc` to the setting `catlang.compiler` in VS Code")
    if not IS_WINDOWS and not any(part and is_same(part, LINKS) for part in os.environ["PATH"].split(os.pathsep)):
        print(f"{LINKS} is not on your PATH. Add it in the settings of your shell")
    for name in PROGRAMS:
        other = shutil.which(name)
        if other and Path(other).resolve() != (folder / name).resolve():
            print(f"There is another `{Path(name).stem}` in {other}, which can come first")

    problem = None
    if with_vscode and shutil.which("code"):
        print("Installing the extension for VS Code...", flush=True)
        try:
            install_extension()
            print("Installed the extension. Restart VS Code if it is open")
        except Problem as reason:
            problem = reason
    elif with_vscode:
        print("VS Code was not found, so its extension is not installed")

    if not shutil.which(os.environ.get("CATC_CLANG") or "clang"):
        print("Clang was not found. `catc check` and editors work, but `catc run` and `catc build` need it: https://llvm.org")
    if problem:
        raise Problem(f"`catc` is installed, but the extension is not: {problem}")


def remove(folder, is_yes, with_vscode):
    if not folder.exists() and not is_on_path(folder):
        raise Problem(f"there is no `catc` in {folder}")
    check_folder(folder)
    if not ask(f"Delete {folder}, and take it off the path?", is_yes):
        return
    if folder.exists():
        shutil.rmtree(move_away(folder))
        print(f"Deleted {folder}")
    # An older installation has only the link to `catc`.
    if is_on_path(folder) or (not IS_WINDOWS and any(is_link_to(folder, name) for name in PROGRAMS)):
        remove_from_path(folder)
        print("Took `catc` and `purr` off the path")
    if with_vscode and shutil.which("code"):
        remove_extension()


def main(args=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter,
                                     usage=argparse.SUPPRESS, add_help=True)
    parser.add_argument("--yes", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--no-vscode", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--remove", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--to", type=Path, default=default_folder(), help=argparse.SUPPRESS)
    given = parser.parse_args(args)
    try:
        (remove if given.remove else install)(given.to.resolve(), given.yes, not given.no_vscode)
        return 0
    except Problem as problem:
        print(problem, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
