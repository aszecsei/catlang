"""The compiler that the suites test. Each suite starts it as a program, so it can be any one with the command line of `catc`."""
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
FSHARP = ROOT / "compiler/bin/Release/net10.0/catc.dll"
CATLANG = ROOT / "packages/catc/build/release" / ("catc.exe" if os.name == "nt" else "catc")
# `tools/dev.py --compiler` sets this. Without it, a suite tests the compiler in F#.
VARIABLE = "CATLANG_CATC"

CATC = Path(os.environ.get(VARIABLE) or FSHARP)
# The compiler in F# also exists next to `purr`. Its language server then knows packages.
CATC_WITH_PURR = ROOT / "purr/bin/Release/net10.0/catc.dll" if CATC == FSHARP else CATC


def command(program=CATC):
    """How to start a compiler."""
    return ["dotnet", str(program)] if Path(program).suffix == ".dll" else [str(program)]
