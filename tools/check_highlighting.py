"""Check the highlighting of the VS Code extension with the engine of an installed VS Code.

Every token in the .cat files of the project must get a color of its kind, and every keyword must have one. The tokens come
from check_grammar.py.

Usage: python tools/check_highlighting.py [the folder resources/app of VS Code]
"""
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

from check_grammar import KEYWORDS, ROOT, Lexer

KINDS = {
    "STRING": ("string.quoted.double",), "CSTRING": ("string.quoted.double",), "WSTRING": ("string.quoted.double",),
    "FSTRING": ("string.quoted.double.format",), "CHAR": ("string.quoted.single",),
    "INT": ("constant.numeric.integer", "constant.numeric.hex", "constant.numeric.binary"),
    "FLOAT": ("constant.numeric.float",),
    "NAME": ("variable.other", "entity.name", "support.type.primitive", "storage.modifier.annotation"),
    "symbol": ("keyword.operator", "punctuation"),
    "keyword": ("keyword.control", "keyword.operator.cast", "storage.type", "storage.modifier.catlang",
                "constant.language", "variable.language", "support.type.catlang"),
}

# Names that are keywords in some places.
CONTEXTUAL = {"default": ("keyword.control",), "bits": ("storage.type",), "at": ("keyword.other.position",),
              "thread": ("storage.modifier.catlang",)}

# Texts with the last scope that a part of them must have.
SAMPLES = [
    ('f"{score:08}!"', "score", "variable.other"), ('f"{score:08}!"', ":08", "constant.other.format"),
    ('f"{score:08}!"', "!", "string.quoted.double.format"), ('f"{{a}}"', "a", "string.quoted.double.format"),
    ('f"{P { x: 1 }.x} b"', "b", "string.quoted.double.format"), ('f"{m["a}"]} b"', "a}", "string.quoted.double"),
    ('f"{m["a}"]} b"', " b", "string.quoted.double.format"),
    ('w"Cat"', "w", "storage.type.string"), ('w"Cat"', "Cat", "string.quoted.double"),
    ("/* a /* b */ c */ d", "c", "comment.block"), ("/* a /* b */ c */ d", "d", "variable.other"),
    ('let a = "open\nlet b', "\nlet", "storage.type"), (r'"\u{1F431}"', r"\u{1F431}", "constant.character.escape"),
    (r'"\q"', r"\q", "invalid.illegal.escape"), ("/// about", "about", "comment.line.documentation"),
    ("case .A => 1\ndefault => 2", "default", "keyword.control"), ("fn default() {}", "default", "entity.name.function"),
    ("0..5", "..", "keyword.operator"), ("pair.0.1", "0", "constant.numeric.integer"),
    ("f(x)", "f", "entity.name.function.call"), ("@inline fn f()", "inline", "storage.modifier.annotation"),
    ("bits Flags: u8 {", "bits", "storage.type"), ("bits flags: u8 {", "flags", "entity.name.type"),
    ("a: List<u8> at 0..=2", "at", "keyword.other.position"), ("a: u8 at FIRST", "at", "keyword.other.position"),
    ("let bits = at + 1", "bits", "variable.other"), ("let bits = at + 1", "at", "variable.other"),
    ("case at if x", "at", "variable.other"), ("bits: i32", "bits", "variable.other"),
    ("global thread var a = 1", "global", "storage.modifier"), ("global thread var a = 1", "thread", "storage.modifier"),
    ("global thread var a = 1", "var", "storage.type"), ("let thread = 1", "thread", "variable.other"),
    ("global var thread = 1", "thread", "variable.other"),
]


def vscode_folder():
    if len(sys.argv) > 1:
        return Path(sys.argv[1])
    code = shutil.which("code")
    start = Path(code).resolve().parent.parent if code else ROOT
    found = [start / "resources/app", *start.glob("*/resources/app"), start / "app"]
    folder = next((f for f in found if (f / "product.json").exists()), None)
    if not folder:
        sys.exit("VS Code was not found. Pass its folder resources/app as an argument.")
    return folder


def scopes_of(texts):
    """How the engine divides each text. VS Code runs as Node, because Node itself cannot read its archives."""
    app = vscode_folder()
    names = ["Code.exe", "code", "Electron"]
    places = [app.parent.parent, app.parent.parent.parent, app.parent.parent / "MacOS"]
    program = next((p / n for p in places for n in names if (p / n).is_file()), None)
    if not program:
        sys.exit(f"the program of VS Code was not found near {app}")
    done = subprocess.run([program, ROOT / "tools/scopes.js", app], input=json.dumps(texts).encode(), capture_output=True,
                          env={**os.environ, "ELECTRON_RUN_AS_NODE": "1"}, timeout=60)
    if done.returncode:
        sys.exit(done.stderr.decode("utf-8", "replace"))
    return json.loads(done.stdout)


def main():
    files = sorted(p for p in ROOT.rglob("*.cat") if not {"bin", "obj", "build"} & set(p.relative_to(ROOT).parts))
    sources, tokens, skipped = [], [], 0
    for path in files:
        text = path.read_text(encoding="utf-8")
        try:
            toks = Lexer(text).run()
        except (SyntaxError, AttributeError, TypeError):
            skipped += 1  # a test of a mistake in the text
            continue
        sources.append((path.relative_to(ROOT).as_posix(), text))
        tokens.append(toks)

    keywords = sorted(KEYWORDS)
    # The engine counts in UTF-16 units, so characters outside of the first plane become one that has one unit.
    plain = ["".join(c if ord(c) < 0x10000 else "\uffff" for c in text) for _, text in sources]
    results = scopes_of(plain + keywords + [text for text, _, _ in SAMPLES])
    failures, count = [], 0

    for (name, text), toks, parts in zip(sources, tokens, results):
        at = {}
        for start, end, scopes in parts:
            for i in range(start, end):
                at[i] = scopes.split(" ")
        for kind, word, pos in toks:
            if kind in ("NL", "END"):
                continue
            count += 1
            # The first character of a literal is enough for its start, and the last one shows that it ends there.
            for i in {pos, pos + len(word) - 1}:
                scopes = at.get(i, [""])
                expected = KINDS[kind]
                if word in CONTEXTUAL and kind == "NAME":
                    expected += CONTEXTUAL[word]
                outer = scopes if kind.endswith("STRING") else scopes[-1:]
                if not any(s.startswith(expected) for s in outer):
                    failures.append(f"{name}:{text.count(chr(10), 0, pos) + 1}: {kind} {word!r} is {' '.join(scopes) or 'plain'}")
                    break
            else:
                # Nothing after a literal may still belong to it.
                after = at.get(pos + len(word), [""])
                if kind.endswith("STRING") and len(after) >= len(at[pos + len(word) - 1]) and after[-1].startswith("string"):
                    failures.append(f"{name}:{text.count(chr(10), 0, pos) + 1}: {word!r} does not end")

    for word, parts in zip(keywords, results[len(sources):]):
        if not parts[0][2].startswith(KINDS["keyword"]):
            failures.append(f"the keyword {word} is {parts[0][2] or 'plain'}")

    for (text, part, expected), parts in zip(SAMPLES, results[len(sources) + len(keywords):]):
        pos = text.index(part) + len(part) - 1
        scopes = next(s for start, end, s in parts if start <= pos < end).split(" ")
        if not scopes[-1].startswith(expected):
            failures.append(f"{part!r} in {text!r} is {' '.join(scopes)}, not {expected}")

    print("\n".join(failures[:40]))
    print(f"{len(sources)} files with {count} tokens, {len(keywords)} keywords, {len(SAMPLES)} samples "
          f"({skipped} files left out because their text has mistakes): {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
