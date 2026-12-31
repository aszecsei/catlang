"""Test the language server `catc lsp`.

The first part asks about small programs and changes them. The second part leaves something out of the project's own files, as
happens while somebody types, and checks that the server still answers. It also removes names, and checks that the list of
names contains them, and it compares the mistakes of the server with the ones of `catc check`.

Usage: python tools/test_lsp.py [--quick | --all]
    --quick leaves out the second part
    --all removes every name once, instead of some of them. This takes about ten minutes
"""
import os
import random
import re
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import CATC, CATC_WITH_PURR, ROOT, command
from lsp_client import Client

MAIN = '''import shapes.{Shape, area_of}
import std.{List}
import std.terminal

/// How fast
/// everything moves.
let SPEED = 2.5
global var total = 0
/// Not shared.
global thread var drawn = 0

/// Something with a name.
struct Pet {
    /// Never empty.
    name: string
    age: i32 = 1
}

implement Pet {
    /// Makes it older.
    @inline
    fn grow(self: *Self, years: i32 = 1) { self.age += years }
    fn next_age(self: *const Self) { self.age + 1 }
}

fn biggest<T: Comparable>(a: T, b: T) -> T { if a.compare(&b) == .Greater { a } else { b } }

fn pick(x: i32) -> i32 { x }
fn pick(x: string) -> string { x }

fn main() {
    var pet = Pet { name: "Tom" }
    pet.grow(2)
    let square = Shape.Square(3.0)
    match square {
        case .Square(side) => print_all(side)
        default => {}
    }
    let area = area_of(square) * SPEED
    let add = (n: i32) => n + pet.age
    total += add(biggest(1, 2)) + pick(3)
    drawn += 1
    _ = pick(pet.name)
    _ = shapes_text(area)
    var list: List<Pet> = List.init()
    defer list.free()
    list.push(pet)
    _ = pet.next_age()
}

fn print_all(value: f32) { _ = value }
fn shapes_text(value: f32) -> bool { value > 1.0 }
'''

SHAPES = '''/// A flat thing.
enum Shape {
    /// All sides are equal.
    Square(f32)
    Box { width: f32, height: f32 }
}

fn area_of(shape: Shape) -> f32 {
    match shape {
        case .Square(side) => side * side
        case .Box { width, height } => width * height
    }
}
'''

failures = []
count = 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}:\n    found  {found!r}\n    wanted {wanted!r}")


def place(text, mark, part=None):
    """The position of a part of a text that occurs only once."""
    assert text.count(mark) == 1, f"{mark!r} occurs {text.count(mark)} times"
    offset = text.index(mark) + (mark.index(part) if part else 0)
    return text.count("\n", 0, offset), offset - (text.rfind("\n", 0, offset) + 1)


def code(text, comment=""):
    return f"```catlang\n{text}\n```" + (f"\n\n{comment}" if comment else "")


def test_answers():
    with tempfile.TemporaryDirectory() as folder:
        folder = Path(folder).resolve()
        main, shapes = folder / "main.cat", folder / "shapes.cat"
        main.write_text(MAIN, encoding="utf-8", newline="\r\n")
        shapes.write_text(SHAPES, encoding="utf-8")
        client = Client(folder)
        client.open(main)
        check("a program without mistakes", client.mistakes(main), [])

        def hover(mark, part=None, text=MAIN, path=main):
            return client.hover(path, place(text, mark, part))

        def definition(mark, part=None):
            found = client.about("definition", main, place(MAIN, mark, part))
            return found and (found["uri"].rsplit("/", 1)[1], found["range"]["start"]["line"], found["range"]["start"]["character"])

        check("a variable", hover("pet.grow(2)"), code("var pet: Pet"))
        check("a declaration", hover("let square", "square"), code("let square: Shape"))
        check("a global constant", hover("* SPEED", "SPEED"), code("let SPEED: f32", "How fast\neverything moves."))
        check("a global variable", hover("total += "), code("global var total: i32"))
        check("a variable for each thread", hover("drawn += "), code("global thread var drawn: i32", "Not shared."))
        check("a method", hover("pet.grow(2)", "grow"), code("fn grow(self: *Self, years: i32 = 1)", "Makes it older."))
        check("an inferred result", hover("pet.next_age()", "next_age"), code("fn next_age(self: *const Self) -> i32"))
        check("an overloaded function", hover("pick(pet.name)"), code("fn pick(x: string) -> string"))
        check("the other overloaded function", hover("+ pick(3)", "pick"), code("fn pick(x: i32) -> i32"))
        check("a type parameter", hover("biggest<T: Comparable>", "T"), code("T: Comparable"))
        check("an interface", hover("T: Comparable", "Comparable"), code("interface Comparable { fn compare(self: *const Self, other: *const Self) -> Ordering }"))
        check("a parameter", hover("self.age += years", "years"), code("years: i32"))
        check("a captured variable", hover("n + pet.age", "pet"), code("var pet: Pet"))
        check("a parameter of a closure", hover("=> n + pet", "n"), code("n: i32"))
        check("a field", hover("pick(pet.name)", "name"), code("name: string", "Never empty."))
        check("a field in a value", hover('Pet { name: "Tom" }', "name"), code("name: string", "Never empty."))
        check("a variant", hover("Shape.Square(3.0)", "Square"), code("Shape.Square(f32)", "All sides are equal."))
        check("a variant in a pattern", hover("case .Square(side)", "Square"), code("Shape.Square(f32)", "All sides are equal."))
        check("a name in a pattern", hover("print_all(side)", "side"), code("let side: f32"))
        check("a struct", hover("List<Pet>", "Pet"),
              code("struct Pet {\n    /// Never empty.\n    name: string\n    age: i32 = 1\n}", "Something with a name."))
        check("an imported name", hover("{Shape, area_of}", "area_of"), code("fn area_of(shape: Shape) -> f32"))
        check("a module", hover("import std.terminal", "terminal"), code("module std.terminal"))
        check("the end of a name", client.hover(main, (lambda p: (p[0], p[1] + 3))(place(MAIN, "pet.grow(2)"))), code("var pet: Pet"))
        check("a keyword", hover("fn main", "fn"), None)

        check("the place of a variable", definition("pet.grow(2)"), ("main.cat", *place(MAIN, "var pet", "pet")))
        check("the place of a variant", definition("Shape.Square(3.0)", "Square"), ("shapes.cat", *place(SHAPES, "Square(f32)")))
        check("the place of a function", definition("area_of(square)"), ("shapes.cat", *place(SHAPES, "area_of")))
        check("the place of a module", definition("import shapes", "shapes"), ("shapes.cat", 0, 0))
        check("a place in std", definition("list.push", "push")[0], "list.cat")
        check("a place in the language", definition("T: Comparable", "Comparable")[0], "core.cat")

        tokens = client.tokens(main)
        for mark, part, kind in [
            ("import std.terminal", "terminal", "namespace"), ("struct Pet", "Pet", "struct declaration"),
            ("age: i32 = 1", None, "property declaration"), ("{ self.age += years }", "years", "parameter"),
            ("var pet", "pet", "variable declaration"), ("let square", "square", "variable declaration readonly"),
            ("== .Greater", "Greater", "enumMember"), ("a.compare(&b)", "compare", "method"), ("(a: T", "T", "typeParameter"),
            ("fn main", "main", "function declaration"), ("T: Comparable", "Comparable", "interface"), ("Shape.Square(3.0)", None, "enum"),
        ]:
            check(f"the color of {part or mark}", tokens.get(place(MAIN, mark, part), (0, "nothing"))[1], kind)

        def names(entries):
            return [(e["name"], names(e["children"])) if e["children"] else e["name"] for e in entries]

        check("the outline", names(client.about("documentSymbol", main)), [
            "SPEED", "total", "drawn", ("Pet", ["name", "age"]), ("Pet", ["grow", "next_age"]), "biggest", "pick", "pick", "main",
            "print_all", "shapes_text"])
        client.open(shapes)
        check("the outline of an enum", names(client.about("documentSymbol", shapes)), [("Shape", ["Square", "Box"]), "area_of"])
        check("a shorthand field", hover("=> width * height", "width", SHAPES, shapes), code("let width: f32"))

        # A mistake in another file that is open, which nobody has saved.
        client.change(shapes, SHAPES.replace("Square(f32)", "Square(bool)"))
        client.mistakes(main)
        check("a mistake because of another file", [d["message"] for d in client.diagnostics[main.as_uri()]][:1], ["expected bool, but this is f32"])
        client.change(shapes, SHAPES)
        check("the mistake is gone", client.mistakes(main), [])

        client.change(main, MAIN.replace("pet.grow(2)", 'pet.grow("two")\n    let unknown = nothing\n    unknown.x()'))
        found = client.mistakes(main)
        check("mistakes", [(d["message"], d["severity"]) for d in found],
              [("expected i32, but this is string", 1), ("there is no variable `nothing`", 1)])
        line, character = place(MAIN, "pet.grow(2)")
        check("the place of a mistake", found[0]["range"],
              {"start": {"line": line, "character": character + 9}, "end": {"line": line, "character": character + 14}})

        # The rest of a file with a mistake in the syntax keeps its symbols, and has no other mistakes.
        broken = MAIN.replace("pet.grow(2)", "pet.").replace("+ pick(3)", '+ pick(3) + "text"')
        client.change(main, broken)
        check("a mistake in the syntax", len(client.mistakes(main)), 1)
        check("a symbol after it", hover("let area = area_of", "area_of", broken), code("fn area_of(shape: Shape) -> f32"))

        # So does one with a mistake in a declaration, which normally ends the check.
        broken = MAIN.replace("age: i32 = 1", "age: i32 = 1, home: House")
        client.change(main, broken)
        check("a mistake in a declaration", [d["message"] for d in client.mistakes(main)], ["there is no type `House`"])
        check("a local variable in spite of it", hover("value > 1.0", "value", broken), code("value: f32"))
        broken = MAIN.replace("import shapes.{Shape, area_of}", "import shapes.{Shape, area_off}")
        client.change(main, broken)
        check("a mistake in an import", len(client.mistakes(main)) > 0, True)
        check("a symbol in spite of it", hover("list.push(pet)", "pet", broken), code("var pet: Pet"))
        client.change(main, MAIN.replace("age: i32 = 1", "age: i32 = 1, other: Pet"))
        check("a type that contains itself", len(client.mistakes(main)), 1)

        # The type parameters of this block need each other, and the server once declared them again without an end.
        client.change(main, "import std.{Nothing}\nimplement<I: Iterator, F: fn(I.Item) -> bool> Iterator for Unknown<I, F> {\n    type Item = I.Item\n"
                      "    fn next(self: *Self) -> ?I.Item { return .None }\n}\nfn main() { }\n")
        check("a block for an unknown type", [d["message"] for d in client.mistakes(main)], ["the module `std` has no `Nothing`"])

        client.change(main, "")
        check("an empty file", (client.mistakes(main), client.about("documentSymbol", main)), ([], []))
        for end in ("'", "'a", "'\\", "'\\u{"):
            client.change(main, "fn main() { let c = " + end)
            check(f"a file that ends with {end}", "a character literal holds exactly one character" in [d["message"] for d in client.mistakes(main)], True)
        client.change(main, 'let text = "\U0001F431" // \U0001F431\nlet n: i32 = "\U0001F431"\nfn main() {}\n')
        check("a wide character", client.mistakes(main)[0]["range"]["end"], {"line": 1, "character": 17})
        client.close(main)
        client.close(shapes)
        try:
            client.request("textDocument/unknown", {})
            check("an unknown request", "an answer", "an error")
        except RuntimeError as error:
            check("an unknown request", str(error), "catc has no method textDocument/unknown")
        check("the end", client.stop(), (0, ""))


PETS = '''import std.{List}
import std.terminal
import shapes.{Shape}

enum Direction { North, South }

/// Something with a name.
struct Pet { name: string, age: i32 = 1 }

implement Pet {
    fn make() -> Pet { Pet { name: "Tom" } }
    /// Makes it older.
    fn grow(self: *Self, years: i32 = 1) { self.age += years }
    fn next_age(self: *const Self) -> i32 { self.age + 1 }
}

fn go(direction: Direction, steps: i32) { }
fn pick(x: i32) -> i32 { x }
fn pick(x: string) -> string { x }

fn main() {
    var pet = Pet.make()
    let fixed = Pet.make()
    let maybe: ?i32 = 3
    HERE
}
'''


def test_offers():
    """Each case is code with a cursor `|`, which replaces the line HERE of a program or is a whole file."""
    with tempfile.TemporaryDirectory() as folder:
        folder = Path(folder).resolve()
        main = folder / "main.cat"
        (folder / "shapes.cat").write_text(SHAPES, encoding="utf-8")
        client = Client(folder)
        main.write_text(PETS, encoding="utf-8")
        client.open(main)

        def go(code, whole=False):
            text = code if whole else PETS.replace("HERE", code)
            offset = text.index("|")
            text = text[:offset] + text[offset + 1:]
            client.change(main, text)
            return text, (text.count("\n", 0, offset), offset - (text.rfind("\n", 0, offset) + 1))

        def offers(code, whole=False):
            text, at = go(code, whole)
            return client.offers(main, at)

        def names(code, whole=False):
            return sorted(offers(code, whole))

        def inserted(code, name):
            return offers(code).get(name, {"textEdit": {"newText": "no offer"}})["textEdit"]["newText"]

        def hint(code):
            found = client.about("signatureHelp", main, go(code)[1])
            if not found:
                return None
            chosen = found["signatures"][found["activeSignature"]]
            first, last = chosen["parameters"][found["activeParameter"]]["label"] if chosen["parameters"] else (0, 0)
            return chosen["label"], chosen["label"][first:last], len(found["signatures"])

        def imported(code, name, whole=False):
            """The text after somebody chose a name that needs an import, without the name itself."""
            text, at = go(code, whole)
            [change] = client.offers(main, at)[name]["additionalTextEdits"]
            line, character = change["range"]["start"].values()
            offset = sum(len(l) for l in text.splitlines(True)[:line]) + character
            return (text[:offset] + change["newText"] + text[offset:]).split("\n\n")[0]

        check("members", names("pet.|"), ["age", "grow", "name", "next_age"])
        check("members of a constant", names("fixed.|"), ["age", "name", "next_age"])
        check("members with a part of a name", names("fixed.ne|"), ["age", "name", "next_age"])
        check("members of an option", names("maybe.|"), ["display", "equal", "hash", "map", "then", "to_string"])
        check("members in a formatted text", names('_ = f"a {fixed.|} b"'), ["age", "name", "next_age"])
        check("members in a call without an end", names("go(.North, fixed.|"), ["age", "name", "next_age"])
        check("members in a call of an unknown function", names("unknown(fixed.|)"), ["age", "name", "next_age"])
        check("members after a mistake", names("unknown()\n    fixed.|"), ["age", "name", "next_age"])
        check("members of an unknown value", names("let a = unknown()\n    a.|"), [])
        check("functions of a type", names("Pet.|"), ["make"])
        check("methods of a type as functions", names("let f: dyn const fn(Pet) -> i32 = Pet.|"), ["grow", "make", "next_age"])
        check("variants", [name for name in ("North", "South") if name in names("let d: Direction = .|")], ["North", "South"])
        check("variants of an argument", names("go(.|)"), ["North", "South"])
        check("variants of an array", names("_ = [.|, Direction.North]"), ["North", "South"])
        check("variants of a branch", names("_ = if true { Direction.North } else { .| }"), ["North", "South"])
        check("variants in a pattern", names("match Direction.North {\n        case .|\n    }"), ["North", "South"])
        limits = PETS.replace("fn main()", "let LIMIT = 3\nglobal var changing = 1\n\nfn main()")
        in_match = lambda arm: names(limits.replace("HERE", "let hidden = 1\n    match 5 {\n        " + arm + "\n    }"), True)
        wanted = ("Direction", "LIMIT", "changing", "hidden", "pick")
        check("constants in a pattern", [name for name in in_match("case |") if name in wanted], ["Direction", "LIMIT"])
        check("constants at an end of a range", "LIMIT" in in_match("case 0..| => {}"), True)
        check("constants of a numeric type in a pattern", {"MAX", "MIN"} <= set(in_match("case i32.|")), True)
        check("variants with fields", names("let s: Shape = .| { width: 1.0, height: 2.0 }"), ["Box", "Square"])
        check("captured variables", names("let f = [&|] () => pet.grow()"), ["fixed", "maybe", "pet"])
        check("fields without a value", names('_ = Pet { name: "a", | }'), ["age"])
        check("names in a comment", names("// pet.|"), [])
        check("names in a text", names('_ = "pet.|"'), [])
        check("names after a number", names("_ = 1.|"), [])
        check("annotations", "inline" in names("@|", True), True)
        check("names in a module", "Terminal" in names("terminal.|"), True)
        check("the parts of a library in C", [n for n in names("terminal.|") if n.startswith("cat_")], [])
        check("modules", [n for n in names("import |", True) if n in ("std", "math", "shapes")], ["math", "shapes", "std"])
        check("modules in a library", "terminal" in names("import std.|", True), True)
        check("names to import", names("import shapes.{|}", True), ["Shape", "area_of"])
        check("a member type", names("fn f<A: Add<i32, | = i32>>(a: A) { }", True), ["Result"])
        check("fields of bits", names("bits Flags: u8 {\n    |\n}", True), ["private"])
        check("the position of a field in bits", "FIRST" in names("let FIRST = 0\nbits Flags: u8 { a: bool at | }", True), True)
        check("members of bits", names("bits Flags: u8 { a: bool at 0 }\nfn f(flags: Flags) { flags.| }", True), ["a"])
        check("member types", names("import std.{Iterator}\nfn f<I: Iterator>(item: I.|) { }", True), ["Item", "Iter"])
        family = "interface Storage { type Of<T> }\nfn f<S: Storage>(item: S.|) { }"
        check("a member type with type parameters", names(family, True), ["Of"])
        make = "interface Make { type Out: Default }\nfn f<M: Make>() { "
        check("member types in an expression", "Out" in names(make + "let a = M.| }", True), True)
        check("the functions of a member type", names(make + "let a = M.Out.| }", True), ["default"])
        check("declarations", {"fn", "struct", "import"} <= set(names("|", True)), True)
        types = names("let a: |")
        check("types", ("Pet" in types, "i32" in types, "pet" in types, "pick" in types), (True, True, False, False))
        every = offers("|")
        check("names and keywords", {"pet", "fixed", "Pet", "pick", "List", "terminal", "panic", "let", "while"} <= set(every), True)
        inside = offers("let count = 3\n    let a: i32 = const |")
        check("names in a const expression", ("pick" in inside, "count" in inside), (True, False))
        check("hidden names", [name for name in every if name.startswith(("core_", "cat_"))], [])
        order = list(offers("let a: Direction = |"))
        check("no name twice", len(order), len(set(order)))
        order = list(offers("let n = 3\n    let a: i32 = |"))
        check("the order", [name for name in order if name in ("HashMap", "Pet", "pet", "n")], ["n", "pet", "Pet", "HashMap"])

        check("a method", inserted("pet.|", "grow"), "grow($0)")
        check("a method without parameters", inserted("pet.|", "next_age"), "next_age()")
        check("a method in front of a parenthesis", inserted("pet.|(2)", "grow"), "grow")
        check("the command for the hint", offers("pet.|")["grow"].get("command", {}).get("command"), "show.hint")
        check("a variant with a value", inserted("let s: Shape = .|", "Square"), "Square($0)")
        check("a variant with fields", inserted("let s: Shape = .|", "Box"), "Box { $0 }")
        check("overloaded functions", offers("pi|")["pick"].get("labelDetails"), {"detail": " +1"})
        check("a function as a value", inserted("let f: dyn const fn(i32) -> i32 = |", "pick"), "pick")
        check("a function as an argument", inserted("let l: List<i32> = List.init()\n    _ = l.iter().map(|)", "pick"), "pick")
        check("a call in a closure", inserted("let l: List<i32> = List.init()\n    _ = l.iter().map(x => |)", "pick"), "pick($0)")
        chosen = client.request("completionItem/resolve", offers("pet.|")["grow"])
        check("the details", (chosen["detail"], chosen["documentation"]["value"]), ("fn grow(self: *Self, years: i32 = 1)", "Makes it older."))

        check("another name of an import", imported("let a = Has|", "HashMap").splitlines()[0], "import std.{HashMap, List}")
        check("a name after the others", imported("ma|", "max").splitlines()[0], "import std.{List, max}")
        check("a name in the program", imported("are|", "area_of").splitlines()[2], "import shapes.{Shape, area_of}")
        check("a name in a module of a library", imported("let k: Key|", "KeyEvent").splitlines()[3], "import std.terminal.{KeyEvent}")
        check("the first import", imported("fn main() { Lis| }", "List", True), "import std.{List}")
        check("the first import below a comment", imported("// A.\n\nfn main() { Lis| }", "List", True), "// A.")

        check("a hint", hint("go(|)"), ("go(direction: Direction, steps: i32)", "direction: Direction", 1))
        check("the second parameter", hint("go(.North, |"), ("go(direction: Direction, steps: i32)", "steps: i32", 1))
        check("a hint for a method", hint("pet.grow(|)"), ("grow(years: i32 = 1)", "years: i32 = 1", 1))
        check("a hint for overloaded functions", hint("_ = pick(|)")[2], 2)
        many = "fn many<...Ts>(first: i32, values: ...Ts) { }\n    "
        for what, args in [("the first", "1, |"), ("the third", '1, "a", true, |')]:
            check(f"{what} argument of a value pack", hint(many + f"many({args})"),
                  ("many<...Ts>(first: i32, values: ...Ts)", "values: ...Ts", 1))
        check("members of an element of a pack",
              names("fn show<...Ts: Display>(values: ...Ts) { _ = (...values.|) }"), ["display", "to_string"])
        check("a type parameter that is a pack", "Ts" in names("fn show<...Ts>(values: (...|)) { }"), True)
        check("a hint in front of an argument", hint("go(|.North, 2)"), ("go(direction: Direction, steps: i32)", "direction: Direction", 1))
        check("no hint", hint("pet = |"), None)
        text, at = go("panic|(\"a\")")
        check("a function of the language", client.hover(main, at).startswith("```catlang\nfn panic("), True)

        # An editor asks again after every key, and cancels what it asked before.
        asked = []
        for _ in range(10):
            text, (line, character) = go("pet.|")
            asked.append(client.begin("textDocument/completion", {
                "textDocument": {"uri": main.as_uri()}, "position": {"line": line, "character": character}}))
        for number in asked[2:-1]:
            client.notify("$/cancelRequest", {"id": number})
        answers = {}
        while asked[-1] not in answers:
            message = client.read()
            if "id" in message:
                answers[message["id"]] = message.get("error", {}).get("message", "a list")
        check("cancelled requests", [answers[number] for number in asked[2:]], ["cancelled"] * 7 + ["a list"])

        client.change(main, PETS.replace("HERE", ""))
        check("the file itself is still the same", client.mistakes(main), [])
        check("the end", client.stop(), (0, ""))


def test_removed_names(paths, part, parts, limit):
    """Removes a name from a file, and checks that the list at this place contains it. Calls also need their signature.

    Several of these can run at the same time, and each one tries its part of the names.
    """
    client = Client(ROOT, compiler=CATC_WITH_PURR)
    places = []
    for path in paths:
        text = path.read_text(encoding="utf-8")
        client.open(path)
        starts = [0, *(m.end() for m in re.finditer("\n", text))]
        for (line, character), (length, kind) in client.tokens(path).items():
            first = starts[line] + character
            # The new name of a declaration can be anything, and the list leaves out the names of the compiler itself.
            if "declaration" not in kind and not text.startswith("core_", first):
                places.append((path, text, first, length, line, character, kind))
        client.close(path)
    total = len(places)
    random.Random(1).shuffle(places)
    places = places[part::parts][:limit]
    found = []
    for path, text, first, length, line, character, kind in places:
        name = text[first:first + length]
        where = f"{name} at {path.relative_to(ROOT).as_posix()}:{line + 1}:{character + 1} ({kind})"
        try:
            client.open(path, text[:first] + text[first + length:])
            offered = client.offers(path, (line, character))
            if name not in offered:
                found.append((where, f"{len(offered)} other names", "an offer"))
            if kind in ("function", "method") and text[first + length:first + length + 1] == "(":
                client.change(path, text[:first + length + 1] + text[first + length + 1:])
                hint = client.about("signatureHelp", path, (line, character + length + 1))
                label = hint["signatures"][hint["activeSignature"]]["label"] if hint else "no hint"
                if not re.match(rf"{name}\b", label):
                    found.append((f"the hint for {where}", label, "the parameters"))
            client.close(path)
        except (EOFError, RuntimeError, BrokenPipeError, OSError) as error:
            found.append((where, str(error)[-1500:], "an answer"))
            if client.process.poll() is not None:
                client = Client(ROOT, compiler=CATC_WITH_PURR)
    code, log = client.stop()
    found.append(("the end", (code, log[-1500:]), (0, "")))
    return found, len(places), total


def test_std():
    """The project's own libraries, and core.cat, have no mistakes."""
    client = Client(ROOT)
    files = [*sorted((ROOT / "std").glob("*.cat")), *sorted((ROOT / "math").glob("*.cat")), ROOT / "compiler/runtime/core.cat",
             CATC.parent / "std/list.cat", CATC.parent / "core/core.cat"]
    for path in files:
        client.open(path)
        check(f"mistakes in {path.name}", client.mistakes(path), [])
        client.close(path)
    check("the end", client.stop(), (0, ""))


def test_same_mistakes(programs):
    """The server reports what `catc check` reports for the programs in tests/, which are files or folders with a main.cat."""
    client = Client(ROOT)
    found = []
    for program in programs:
        path = program / "main.cat" if program.is_dir() else program
        done = subprocess.run([*command(), "check", str(program)], capture_output=True, timeout=60)
        lines = re.findall(r"^(.*?\.cat):(\d+):(\d+): (?:error|warning): (.*?)\r?$", done.stderr.decode("utf-8", "replace"), re.M)
        client.diagnostics.clear()
        client.open(path)
        client.mistakes(path)
        shown = [(uri.rsplit("/", 1)[1], str(d["range"]["start"]["line"] + 1), str(d["range"]["start"]["character"] + 1), d["message"])
                 for uri, all in client.diagnostics.items() for d in all]
        client.close(path)
        # Editors also show files without `main`.
        wanted = [(Path(line[0]).name, *line[1:]) for line in lines if line[3] != "the program has no function `main`"]
        found.append((f"the mistakes in {program.relative_to(ROOT).as_posix()}", sorted(shown), sorted(wanted)))
    found.append(("the end", client.stop(), (0, "")))
    return found


def test_typing(paths, seed):
    """Leaves out a part of each file, in several ways. The server must answer every time."""
    client = Client(ROOT, compiler=CATC_WITH_PURR)
    chance = random.Random(seed)
    found = []
    for path in paths:
        text = path.read_text(encoding="utf-8")
        client.open(path)
        words = [m.span() for m in re.finditer(r"\w+|[^\w\s]", text)]
        for _ in range(6):
            if not words:
                break
            first, last = chance.choice(words)
            way = chance.randrange(4)
            changed = [text[:first], text[:first] + text[last:], text[:first] + "x" + text[last:],
                       text[:last] + text[last:].split("\n", 1)[-1]][way]
            client.change(path, changed)
            try:
                client.mistakes(path)
                client.about("documentSymbol", path)
                line, start = changed.count("\n", 0, first), changed.rfind("\n", 0, first) + 1
                client.hover(path, (line, first - start))
                client.offers(path, (line, first - start))
            except (EOFError, RuntimeError, BrokenPipeError, OSError) as error:
                found.append((f"{path.relative_to(ROOT).as_posix()} changed in way {way} at {first}", str(error)[-1500:], "an answer"))
                if client.process.poll() is not None:
                    client = Client(ROOT, compiler=CATC_WITH_PURR)
                    client.open(path)
        client.close(path)
    code, log = client.stop()
    found.append(("the end", code, 0))
    return found, log


def main():
    test_answers()
    test_offers()
    test_std()

    if "--quick" not in sys.argv:
        tests = sorted((ROOT / "tests").rglob("*.cat"))
        folders = {p.parent for p in tests if p.name == "main.cat"}
        programs = [p for p in tests if not folders & set(p.parents)] + sorted(folders)
        # The server gets no options here.
        programs = [p for p in programs if "// options:" not in (p / "main.cat" if p in folders else p).read_text(encoding="utf-8")]
        others = [p for folder in ("examples", "std", "math") for p in sorted((ROOT / folder).rglob("*.cat"))]
        workers = max(2, min(8, (os.cpu_count() or 4) // 2))
        logs = []
        with ThreadPoolExecutor(workers) as pool:
            same = [pool.submit(test_same_mistakes, programs[i::workers]) for i in range(workers)]
            typing = [pool.submit(test_typing, (tests + others)[i::workers], i) for i in range(workers)]
            limit = 10**9 if "--all" in sys.argv else 50
            removed = [pool.submit(test_removed_names, others, i, workers, limit) for i in range(workers)]
            tried = 0
            for job in removed:
                results, number, total = job.result()
                tried += number
                for result in results:
                    check(*result)
            print(f"removed {tried} of {total} names, one by one")
            check("the number of removed names", tried, min(total, limit * workers))
            for job in same:
                for result in job.result():
                    check(*result)
            for job in typing:
                results, log = job.result()
                for result in results:
                    check(*result)
                logs.append(log)

        # The checker can miss something after a mistake, but it says so.
        stops = re.findall(r"the checker stopped after a mistake: (.*)", "".join(logs))
        print(f"the checker stopped early {len(stops)} times", *sorted(set(stops))[:5], sep="\n    ")

    print("\n".join(failures[:30]))
    print(f"{count} checks of the language server, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
