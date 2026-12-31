"""Check the CatLang grammar against the sample programs and the documentation.

Runs the rules in docs/grammar.md directly, and parses every .cat file in
examples/ and every code block in docs/ that has no language tag. In a code
block, `...` stands for any omitted code. Only syntax is checked.

`tools/dev.py test` chooses a compiler. Its parser then has to make the same
decision about each case that is easy to get wrong.

Usage: python tools/check_grammar.py
"""
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

import compilers

sys.setrecursionlimit(20000)
ROOT = Path(__file__).resolve().parent.parent

# Code blocks that are not meant to parse, by their first line.
NOT_PROGRAMS = {
    "case .Bow(_) => 1",
    "var a: [4096]u8           // error: no starting value",
}


def read(path):
    return (ROOT / path).read_text(encoding="utf-8")


# --- Grammar -------------------------------------------------------------

TOKEN_CLASSES = {"NAME", "INT", "FLOAT", "STRING", "CSTRING", "WSTRING", "FSTRING", "CHAR", "NL", "END"}
# Rules that grammar.md defines in prose.
PROSE_RULES = {"head", "shift-right", "shift-right-assign"}


class GrammarReader:
    def __init__(self, text):
        self.toks = re.findall(r"'[^']+'|[A-Za-z][A-Za-z-]*|[=/()?*+&!]", text)
        self.i = 0

    def peek(self, offset=0):
        j = self.i + offset
        return self.toks[j] if j < len(self.toks) else None

    def rules(self):
        rules = {}
        while self.peek():
            name = self.peek()
            assert self.peek(1) == "=", f"expected a rule at {self.toks[self.i:self.i + 5]}"
            assert name not in rules, f"rule {name} is defined twice"
            self.i += 2
            rules[name] = self.choice()
        return rules

    def choice(self):
        options = [self.sequence()]
        while self.peek() == "/":
            self.i += 1
            options.append(self.sequence())
        return options[0] if len(options) == 1 else ("choice", options)

    def sequence(self):
        parts = []
        while self.peek() not in (None, "/", ")") and self.peek(1) != "=":
            parts.append(self.part())
        return ("seq", parts)

    def part(self):
        tok = self.peek()
        self.i += 1
        if tok in "&!":
            return (tok, self.part())
        if tok == "(":
            node = self.choice()
            assert self.peek() == ")", "missing ) in the grammar"
            self.i += 1
        elif tok[0] == "'":
            node = ("lit", tok[1:-1])
        else:
            node = ("rule", tok)
        while self.peek() in ("?", "*", "+"):
            node = (self.peek(), node)
            self.i += 1
        return node


def references(node):
    if node[0] == "rule":
        yield node[1]
    elif node[0] in ("choice", "seq"):
        for child in node[1]:
            yield from references(child)
    elif node[0] != "lit":
        yield from references(node[1])


RULES = GrammarReader("\n".join(re.findall(r"```ebnf\n(.*?)```", read("docs/grammar.md"), re.S))).rules()
KEYWORDS = set(re.search(r"### Keywords.*?```text\n(.*?)```", read("docs/spec.md"), re.S)[1].split())

# --- Tokens --------------------------------------------------------------

ASSIGN = set("= += -= *= /= %= &= |= ^= <<= +%= -%= *%=".split())
BINARY = set("+ - * / % & | ^ << == != < <= >= > && || ?? .. ..= +% -% *%".split())
OTHER = set("... => -> ~ ! ? . , : ; @ ( ) [ ] { }".split())
SYMBOLS = sorted(ASSIGN | BINARY | OTHER, key=len, reverse=True)
CANNOT_END = (BINARY - {">"}) | ASSIGN | set("( [ { , . : ; => -> as as! @".split())
CANNOT_BEGIN = (BINARY - set("+ - * &".split())) | ASSIGN | set(". , : ) ] => -> ? as as! else via".split())

CHAR = re.compile(r"'(\\u\{\w+\}|\\.|[^'\\\n])'")
INTEGER = re.compile(r"0x[\da-fA-F_]+|0b[01_]+|\d[\d_]*")
FLOAT = re.compile(r"\d[\d_]*\.\d[\d_]*([eE][+-]?\d+)?")
WORD = re.compile(r"as!|[^\W\d]\w*")


class Lexer:
    def __init__(self, src):
        self.src, self.pos = src, 0
        self.toks, self.brackets, self.newline = [], [], False

    def error(self, message):
        raise SyntaxError(f"line {self.src.count(chr(10), 0, self.pos) + 1}: {message}")

    def add(self, kind, text):
        if (self.newline and self.toks and self.brackets[-1:] not in (["("], ["["])
                and self.toks[-1][1] not in CANNOT_END and text not in CANNOT_BEGIN):
            self.toks.append(("NL", "end of line", self.pos))
        self.newline = False
        if kind == "symbol" and text in "([{":
            self.brackets.append(text)
        elif kind == "symbol" and text in ")]}" and self.brackets:
            self.brackets.pop()
        self.toks.append((kind, text, self.pos))
        self.pos += len(text)

    def run(self):
        src = self.src
        while self.pos < len(src):
            c = src[self.pos]
            if c.isspace():
                self.newline |= c == "\n"
                self.pos += 1
            elif src.startswith("//", self.pos):
                end = src.find("\n", self.pos)
                self.pos = len(src) if end < 0 else end
            elif src.startswith("/*", self.pos):
                self.block_comment()
            elif c == '"' or src[self.pos:self.pos + 2] in ('c"', 'w"', 'f"'):
                self.string()
            elif m := CHAR.match(src, self.pos):
                self.add("CHAR", m[0])
            elif c.isdigit():
                after_dot = bool(self.toks) and self.toks[-1][1] == "."
                m = None if after_dot else FLOAT.match(src, self.pos)
                self.add("FLOAT" if m else "INT", (m or INTEGER.match(src, self.pos))[0])
            elif m := WORD.match(src, self.pos):
                self.add("keyword" if m[0] in KEYWORDS or m[0] == "as!" else "NAME", m[0])
            else:
                symbol = next((s for s in SYMBOLS if src.startswith(s, self.pos)), None)
                if not symbol:
                    self.error(f"unexpected character {c!r}")
                self.add("symbol", symbol)
        self.toks.append(("END", "end of file", len(src)))
        return self.toks

    def block_comment(self):
        depth = 0
        while True:
            two = self.src[self.pos:self.pos + 2]
            if len(two) < 2:
                self.error("comment does not end")
            depth += (two == "/*") - (two == "*/")
            self.pos += 2 if two in ("/*", "*/") else 1
            if depth == 0:
                return

    def string(self):
        src, start = self.src, self.pos
        prefix = src[start] if src[start] in "cwf" else ""
        q, depth, expr_start = start + len(prefix) + 1, 0, 0
        while True:
            if q >= len(src):
                self.error("string does not end")
            c = src[q]
            if prefix == "f" and depth == 0 and src[q:q + 2] in ("{{", "}}"):
                q += 1
            elif prefix == "f" and c == "{":
                depth += 1
                if depth == 1:
                    expr_start = q + 1
            elif prefix == "f" and c == "}":
                depth -= 1
                if depth == 0:
                    parse(re.sub(r":[^:]*$", "", src[expr_start:q]), "expr")
            elif c == "\\":
                q += 1
            elif c == '"' and depth == 0:
                break
            q += 1
        self.add({"": "STRING", "c": "CSTRING", "w": "WSTRING", "f": "FSTRING"}[prefix], src[start:q + 1])


# --- Parser --------------------------------------------------------------

ELIDABLE = {"expr", "value-field", "statement", "item", "member", "field", "arm"}


class Parser:
    def __init__(self, src, elide):
        self.src, self.elide = src, elide
        self.toks, self.memo, self.furthest = Lexer(src).run(), {}, 0

    def rule(self, name, p, head):
        if name in TOKEN_CLASSES:
            self.furthest = max(self.furthest, p)
            return p + 1 if self.toks[p][0] == name else None
        if name == "head":
            return self.rule("expr", p, True)
        if name in PROSE_RULES:
            second = ">" if name == "shift-right" else ">="
            a, b = self.toks[p], self.toks[min(p + 1, len(self.toks) - 1)]
            return p + 2 if a[1] == ">" and b[1] == second and b[2] == a[2] + 1 else None
        if head and name in ("closure", "struct-value"):
            return None
        if name in ("block", "args"):
            head = False
        key = (name, p, head)
        if key not in self.memo:
            self.memo[key] = None
            end = self.match(RULES[name], p, head)
            if end is None and self.elide and name in ELIDABLE and self.toks[p][1] == "...":
                end = p + 1
            self.memo[key] = end
        return self.memo[key]

    def match(self, node, p, head):
        op, arg = node
        if op == "lit":
            self.furthest = max(self.furthest, p)
            kind, text, _ = self.toks[p]
            return p + 1 if text == arg and kind in ("symbol", "keyword", "NAME") else None
        if op == "rule":
            return self.rule(arg, p, head)
        if op == "seq":
            for child in arg:
                p = self.match(child, p, head)
                if p is None:
                    return None
            return p
        if op == "choice":
            return next((q for c in arg if (q := self.match(c, p, head)) is not None), None)
        if op == "&":
            return p if self.match(arg, p, head) is not None else None
        if op == "!":
            return p if self.match(arg, p, head) is None else None
        count = 0
        while (q := self.match(arg, p, head)) is not None and q != p:
            p, count = q, count + 1
            if op == "?":
                break
        return None if op == "+" and count == 0 else p


def parse(src, start="file", elide=False):
    parser = Parser(src, elide)
    end = parser.rule(start, 0, False)
    if end is None or parser.toks[end][0] != "END":
        _, text, pos = parser.toks[parser.furthest]
        raise SyntaxError(f"line {src.count(chr(10), 0, pos) + 1}: unexpected {text!r}")


def parses(src, start="file", elide=False):
    try:
        parse(src, start, elide)
        return True
    except SyntaxError:
        return False


# A documentation snippet can mix declarations and statements.
RULES["snippet"] = GrammarReader("x = seps? snippet-part (seps snippet-part)* seps?").rules()["x"]
RULES["snippet-part"] = GrammarReader("x = item / statement").rules()["x"]


def snippet_parses(code):
    code = code.replace("<unnamed>", "Unnamed")
    return parses(code, "snippet", True) or parses("match x {\n" + code + "}", "expr", True)


# --- Cases that are easy to get wrong ------------------------------------

ACCEPT = [
    "if a == Enemy { go() }",
    "if a == Enemy { health }",
    "if a == (Enemy { health: 0 }) { go() }",
    "match x {\n case y if ready => go(y)\n default => {}\n}",
    "match e { case Enemy { health, target: t } => go(health) }",
    "let Enemy { position } = enemy",
    "let a: List<List<i32>> = x >> 2",
    "x >>= 2",
    "let a = value<u8> & c",
    "let a = (b < c, d > e)",
    "let a = pair.0.1",
    "f(a < b, c > (d))",
    "let b = i as usize < n && c > d",
    "outer: while true { break outer }",
    "let x = a\n    || b",
    "xs.each(e => {\n let y = e\n go(y)\n})",
    "let x: ??i32 = .None",
    "let n = x! + y?\n go()",
    "if x! != y { }",
    "let s = items[..8]; let t = items[8..]; let u = items[..=n]",
    "fn inner() { }",
    "let a = xs.min_by(((_, e)) => e.health)?",
    "if const !is_platform(\"gba\") && ready { go() }",
    "if const { let n = 3; n > 2 } { go() }",
    "let p: *const u8 = &const first()[0]",
    "let a = -const f() + const -g() as u8",
    "f(a < const b, c > (d))",
    "match x {\n case LOW..=HIGH => a\n case 0..user32.LAST | u8.MIN..'z' => b\n case (LOW, .Some(-1..HIGH)) => c\n}",
    "if let LOW..HIGH = n { go() }",
]
REJECT = [
    "match x { case .A => y = 1 }",
    "let x = 1 let y = 2",
    "let a = b < c < d",
    "let a = b > > 2",
    "x > >= 2",
    "var a: i32",
    "if (a) go()",
    "let fn = 1",
    "let const = 1",
    "let a = b const c",
    "match x { case -LOW..=HIGH => y }",
    "match x { case LOW.. => y }",
    "match x { case .A..=.B => y }",
]
ACCEPT_FILES = [
    "interface I {\n fn a() -> List<i32>\n fn b()\n}",
    "implement Damageable for Player via entity",
    "implement<T: Hash + Equal> Hash for List<T> { }",
    "extern union V { i: i32, f: f32 }",
    "private bits B: u8 { private a: bool at 0, b: List<u8> at 1..=2\n c: u8 at A + 1 }",
    "fn at(bits: i32) -> i32 { let at = bits\n at }",
    "private global thread var (a, b): (i32, i32) = (1, 2)\nglobal var thread = 1",
    "fn thread(thread: i32) -> i32 { let thread = thread\n thread.thread(thread) }",
    # The checker refuses this one, with a better message.
    "bits B: u8 {}",
]
REJECT_FILES = ["var a = 1", "fn f()\n{ }", "bits B { a: u8 at 0 }", "bits B: u8 { a: u8\n at 0 }",
                "global thread let a = 1", "global thread a = 1", "thread var a = 1", "thread global var a = 1",
                "fn f() { global thread var a = 1 }"]


def accepted_by_compiler(sources):
    """For each text, whether the compiler that is tested finds no mistake in its syntax."""
    with tempfile.TemporaryDirectory() as folder:
        files = [Path(folder) / f"{i}.cat" for i in range(len(sources))]
        for file, source in zip(files, sources):
            file.write_text(source, encoding="utf-8", newline="\n")
        done = subprocess.run([*compilers.command(), "parse", *map(str, files)], stdin=subprocess.DEVNULL, capture_output=True,
                              timeout=60)
    errors = done.stderr.decode("utf-8", "replace")
    if done.returncode not in (0, 1):
        sys.exit(f"catc parse ended with {done.returncode}: {errors}")
    return [f"{file}:" not in errors for file in files]


def main():
    failures = []

    def check(ok, message):
        if not ok:
            failures.append(message)

    used = {name for node in RULES.values() for name in references(node)}
    undefined = used - set(RULES) - TOKEN_CLASSES - PROSE_RULES
    unused = set(RULES) - used - {"file", "snippet"}
    check(not undefined, f"grammar.md: undefined rules {sorted(undefined)}")
    check(not unused, f"grammar.md: unused rules {sorted(unused)}")

    samples = sorted((ROOT / "examples").rglob("*.cat"))
    for path in samples:
        try:
            parse(path.read_text(encoding="utf-8"))
        except SyntaxError as e:
            failures.append(f"{path.relative_to(ROOT).as_posix()}: {e}")

    snippets = 0
    for path in sorted((ROOT / "docs").rglob("*.md")):
        text = path.read_text(encoding="utf-8")
        for m in re.finditer(r"^```(\w*)\n(.*?)^```", text, re.S | re.M):
            if m[1] or m[2].split("\n")[0] in NOT_PROGRAMS:
                continue
            snippets += 1
            line = text.count("\n", 0, m.start()) + 1
            check(snippet_parses(m[2]), f"{path.relative_to(ROOT).as_posix()}:{line}: code block does not parse")

    cases = [("fn t() {\n" + body + "\n}", True) for body in ACCEPT] + [("fn t() {\n" + body + "\n}", False) for body in REJECT]
    cases += [(src, True) for src in ACCEPT_FILES] + [(src, False) for src in REJECT_FILES]
    for src, is_valid in cases:
        check(parses(src) == is_valid, f"should {'' if is_valid else 'not '}parse: {src!r}")
    if os.environ.get(compilers.VARIABLE):
        for (src, is_valid), is_accepted in zip(cases, accepted_by_compiler([src for src, _ in cases])):
            check(is_accepted == is_valid, f"the compiler should {'accept' if is_valid else 'refuse'}: {src!r}")

    for failure in failures:
        print("FAIL", failure)
    print(f"{len(samples)} sample files, {snippets} code blocks, {len(cases)} cases, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
