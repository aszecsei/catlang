"""Make the files that people download from the releases on GitHub.

Usage: python tools/package.py [--version VERSION] [--next] [--to FOLDER]
       python tools/package.py --extension [--to FOLDER]
       python tools/package.py --show-version
    Without --extension, this makes an archive with `catc`, `purr`, `std`, and `math` for this computer, such as
    catlang-linux-x64.tar.gz, and tries it. The archive contains .NET, so its programs only need Clang
    --next adds the compiler in CatLang as `catc-next`, for people who want to try it
    --extension makes catlang.vsix, the extension for VS Code. It needs Node.js
    --version replaces the version in Directory.Build.props
    --to chooses the folder. The default is dist
    --show-version prints the version in Directory.Build.props
"""
import argparse
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from bootstrap import build_stage_1, build_stage_2
from compilers import add_files, own_version
from install import PROGRAMS, ROOT, Problem, package_extension, run

SYSTEMS = {"win32": ("windows", "win"), "linux": ("linux", "linux"), "darwin": ("macos", "osx")}
PROCESSORS = {"amd64": "x64", "x86_64": "x64", "arm64": "arm64", "aarch64": "arm64"}


def add_licenses(folder, runtime):
    """The licenses of everything in the archive. The one of .NET is in the package that the build got it from."""
    shutil.copy(ROOT / "LICENSE", folder / "LICENSE.txt")
    shutil.copytree(ROOT / "licenses", folder / "licenses")
    settings = json.loads((folder / "catc.runtimeconfig.json").read_text(encoding="utf-8"))["runtimeOptions"]
    version = next(f["version"] for f in settings["includedFrameworks"] if f["name"] == "Microsoft.NETCore.App")
    packages = run("finding the packages", "dotnet", "nuget", "locals", "global-packages", "--list").split(":", 1)[1].strip()
    source = Path(packages) / f"microsoft.netcore.app.runtime.{runtime}" / version
    shutil.copy(source / "LICENSE.TXT", folder / "licenses/dotnet.txt")
    shutil.copy(source / "THIRD-PARTY-NOTICES.TXT", folder / "licenses/dotnet-third-party.txt")


def add_next(folder, version):
    """Builds the compiler in CatLang with itself, starting with the programs in the folder, and adds it to them. It shares `std` and
    `math` with them."""
    suffix = ".exe" if os.name == "nt" else ""
    made = folder / f"catc-next{suffix}"
    purr = folder / f"purr{suffix}"
    build_stage_1(version, purr, "--locked")
    shutil.copy(build_stage_2(version, purr=purr), made)
    add_files(folder, version, ["core"])


def try_archive(archive, version, has_next):
    """Unpacks the archive, and makes a program with it, as somebody without .NET would."""
    with tempfile.TemporaryDirectory(prefix="catlang try ", ignore_cleanup_errors=True) as temporary:
        folder = Path(temporary).resolve()
        shutil.unpack_archive(archive, folder, **({} if archive.suffix == ".zip" else {"filter": "tar"}))
        catc, purr = (folder / "catlang" / name for name in PROGRAMS)
        environment = {**os.environ, "DOTNET_ROOT": str(folder / "no .NET")}

        def expect(wanted, *command, place=folder):
            done = subprocess.run([str(part) for part in command], cwd=place, env=environment, capture_output=True, text=True,
                                  encoding="utf-8", errors="replace", stdin=subprocess.DEVNULL)
            if done.returncode or wanted not in done.stdout:
                raise Problem(f"`{Path(command[0]).stem} {' '.join(command[1:])}` in the archive ended with {done.returncode}, "
                              f"and should print {wanted!r}:\n{done.stdout}{done.stderr}")

        expect(f"catc {version} (", catc, "--version")
        expect(f"purr {version} (", purr, "--version")
        expect("", purr, "new", "cats")
        expect("Hello from cats\n", purr, "run", place=folder / "cats")
        expect("", purr, "test", place=folder / "cats")
        if has_next:
            new = folder / "catlang/catc-next"
            expect(f"catc {version} (", new, "--version")
            expect("Hello from cats\n", new, "run", folder / "cats/src/main.cat")


def package(version, target, has_next):
    system, short = SYSTEMS[sys.platform]
    processor = PROCESSORS[platform.machine().lower()]
    runtime = f"{short}-{processor}"
    with tempfile.TemporaryDirectory(prefix="catlang-package-", ignore_cleanup_errors=True) as temporary:
        folder = Path(temporary) / "catlang"
        run("building the compiler", "dotnet", "publish", ROOT / "purr/purr.fsproj", "-c", "Release", "-r", runtime, "--self-contained",
            "-p:PublishReadyToRun=true", f"-p:Version={version}", "--artifacts-path", Path(temporary) / "build", "-o", folder)
        add_licenses(folder, runtime)
        if has_next:
            add_next(folder, version)
        kind = "zip" if system == "windows" else "gztar"
        archive = Path(shutil.make_archive(str(target / f"catlang-{system}-{processor}"), kind, temporary, "catlang"))
    try_archive(archive, version, has_next)
    return archive


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter, usage=argparse.SUPPRESS)
    parser.add_argument("--version", help=argparse.SUPPRESS)
    parser.add_argument("--next", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--to", type=Path, default=ROOT / "dist", help=argparse.SUPPRESS)
    parser.add_argument("--extension", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--show-version", action="store_true", help=argparse.SUPPRESS)
    given = parser.parse_args()
    if given.show_version:
        print(own_version())
        return 0
    target = given.to.resolve()
    target.mkdir(parents=True, exist_ok=True)
    try:
        if given.extension:
            made = target / "catlang.vsix"
            package_extension(made)
        else:
            made = package(given.version or own_version(), target, given.next)
        print(f"{made} ({made.stat().st_size / 1e6:.0f} MB)")
        return 0
    except Problem as problem:
        print(problem, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
