"""The compiler that the suites test. Each suite starts it as a program, so it can be any one with the command line of `catc`."""
import atexit
import os
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
FSHARP = ROOT / "compiler/bin/Release/net10.0/catc.dll"
NAME = "catc.exe" if os.name == "nt" else "catc"
# The compiler in CatLang, built by the one in F#. It only builds the next two, which bootstrap.py describes.
STAGE_1 = ROOT / "packages/catc/build/release" / NAME
CATLANG = ROOT / "packages/catc/build/stage2/release" / NAME
CATLANG_DEBUG = ROOT / "packages/catc/build/stage2/debug" / NAME
# `tools/dev.py --compiler` sets this. Without it, a suite tests the compiler in F#.
VARIABLE = "CATLANG_CATC"

CATC = Path(os.environ.get(VARIABLE) or FSHARP)
IS_CATLANG = CATC.suffix != ".dll"
# The compiler that the suites compare with the one in F#.
TESTED = CATC if IS_CATLANG else CATLANG
# The compiler in F# also exists next to `purr`. Its language server then knows packages.
CATC_WITH_PURR = ROOT / "purr/bin/Release/net10.0/catc.dll" if CATC == FSHARP else CATC


# The suites do not use the cache of the user, and leave nothing in it. All programs that one of them starts share this one.
if "CATC_CACHE" not in os.environ:
    os.environ["CATC_CACHE"] = tempfile.mkdtemp(prefix="catc-cache-")
    atexit.register(shutil.rmtree, os.environ["CATC_CACHE"], ignore_errors=True)


def own_version():
    return xml.parse(ROOT / "Directory.Build.props").findtext(".//Version")


def add_files(folder, version, parts=("std", "math", "core")):
    """Puts everything into the folder of the compiler in CatLang that it looks for next to itself."""
    sources = {"std": ROOT / "std", "math": ROOT / "math", "core": ROOT / "compiler/runtime"}
    for name in parts:
        shutil.rmtree(folder / name, ignore_errors=True)
        # A program needs the C files of the runtime as well.
        shutil.copytree(sources[name], folder / name,
                        ignore=lambda _, names: [n for n in names if "." in n and not n.endswith((".cat", ".c", ".h"))])
    done = subprocess.run(["git", "rev-parse", "--short=7", "HEAD"], cwd=ROOT, capture_output=True, text=True)
    commit = f" ({done.stdout.strip()})" if done.returncode == 0 else ""
    (folder / "version.txt").write_text(f"{version}{commit}\n", encoding="utf-8")


def command(program=CATC):
    """How to start a compiler."""
    return ["dotnet", str(program)] if Path(program).suffix == ".dll" else [str(program)]
