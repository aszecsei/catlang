"""Test how `catc lsp` finds and renames the uses of a name.

The first part has small programs for each rule. The second part gives declarations of `examples`, `std`, and `math` a new
name in a copy of these folders. There must be no mistake afterwards, and every use must still mean the same declaration.

Usage: python tools/test_references.py [--quick | --all]
    --quick leaves out the second part
    --all renames every declaration, instead of some of them
"""
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compilers import CATC, CATC_WITH_PURR, ROOT, command
from lsp_client import Client

failures, count = [], 0


def check(what, found, wanted):
    global count
    count += 1
    if found != wanted:
        failures.append(f"{what}\n    found:  {found}\n    wanted: {wanted}")


# --- Notation ---
#
# `¦` is the cursor. For references, `«name»` is a wanted place. For a new name, `«old→new»` is a wanted change.

MARK = re.compile("«([^»→]*)(?:→([^»]*))?»")


def position(text, offset):
    return text.count("\n", 0, offset), offset - text.rfind("\n", 0, offset) - 1


def offset_of(text, at):
    lines = text.split("\n")
    return sum(len(line) + 1 for line in lines[:at["line"]]) + at["character"]


def before(marked):
    return MARK.sub(lambda m: m[1], marked).replace("¦", "")


def after(marked):
    return MARK.sub(lambda m: m[1] if m[2] is None else m[2], marked).replace("¦", "")


def marks(marked):
    """The places of the marks in the text without them."""
    text, found = "", []
    marked = marked.replace("¦", "")
    last = 0
    for m in MARK.finditer(marked):
        text += marked[last:m.start()]
        found.append((*position(text, len(text)), m[1]))
        text += m[1]
        last = m.end()
    return sorted(found)


def apply(text, edits):
    for edit in sorted(edits, key=lambda e: offset_of(text, e["range"]["start"]), reverse=True):
        first, last = (offset_of(text, edit["range"][end]) for end in ("start", "end"))
        text = text[:first] + edit["newText"] + text[last:]
    return text


def remove_protected(_, path, error):
    """Windows does not remove the files of Git, which cannot be changed, without this."""
    os.chmod(path, 0o700)
    os.unlink(path)


class Project:
    """Small programs in a folder of their own, in a server that several of them use one after the other."""

    def __init__(self, client, files, on_disk=None):
        self.client = client
        self.folder = Path(tempfile.mkdtemp(prefix="catlang-references-")).resolve()
        self.files = files if isinstance(files, dict) else {"main.cat": files}
        for name, marked in self.files.items():
            path = self.folder / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(before(marked), encoding="utf-8", newline="")

    def __enter__(self):
        self.client.messages.clear()
        self.folders([self.folder], [])
        name, marked = next((name, marked) for name, marked in self.files.items() if "¦" in marked)
        self.path = self.folder / name
        text = marked.split("¦")[0]
        text = before(text + "»" if text.count("«") > text.count("»") else text)
        self.at = position(text, len(text))
        self.client.open(self.path)
        mistakes = [m["message"] for m in self.client.mistakes(self.path)]
        if not any("missing()" in marked for marked in self.files.values()):
            check(f"no mistakes in {before(marked)}", mistakes, [])
        return self

    def __exit__(self, *_):
        self.client.close(self.path)
        self.folders([], [self.folder])
        shutil.rmtree(self.folder, onexc=remove_protected)

    def folders(self, added, removed):
        def entries(folders):
            return [{"uri": folder.as_uri(), "name": folder.name} for folder in folders]
        self.client.notify("workspace/didChangeWorkspaceFolders", {"event": {"added": entries(added), "removed": entries(removed)}})

    def params(self, **more):
        return {"textDocument": {"uri": self.path.as_uri()}, "position": {"line": self.at[0], "character": self.at[1]}, **more}

    def name_of(self, uri):
        for name in self.files:
            if (self.folder / name).as_uri().lower() == uri.lower().replace("%3a", ":"):
                return name
        return uri.rsplit("/", 1)[-1]


def references(client, what, files, message=None, declaration=True):
    """The marked places must be the whole list, except for files of the language."""
    with Project(client, files) as project:
        found = client.request("textDocument/references", project.params(context={"includeDeclaration": declaration})) or []
        places = {name: [] for name in project.files}
        for entry in found:
            name = project.name_of(entry["uri"])
            if name in places:
                start, end = entry["range"]["start"], entry["range"]["end"]
                text = before(project.files[name])
                places[name].append((start["line"], start["character"], text[offset_of(text, start):offset_of(text, end)]))
        check(f"references: {what}", {name: sorted(all) for name, all in places.items()},
              {name: marks(marked) for name, marked in project.files.items()})
        check(f"references: {what}: the message", client.messages, [message] if message else [])
        return found


def rename(client, what, new, files, refusal=None):
    with Project(client, files) as project:
        texts = {name: before(marked) for name, marked in project.files.items()}
        try:
            changes = client.request("textDocument/rename", project.params(newName=new))["changes"]
        except RuntimeError as error:
            check(f"rename: {what}", str(error), refusal)
            return
        for uri, edits in changes.items():
            name = project.name_of(uri)
            texts[name] = apply(texts.get(name, ""), edits)
        check(f"rename: {what}", texts, "refused: " + refusal if refusal else {name: after(marked) for name, marked in project.files.items()})


# --- Find references ---

PETS = '''import std.{print}

interface Noisy {
    fn noise(self: *const Self) -> string
}
struct Cat { name: string }
struct Dog { age: i32 }
'''


def test_references(client):
    def find(what, files, *arguments, **options):
        return references(client, what, files, *arguments, **options)

    find("a variable", '''fn main() {
    let «¦size» = 1
    let other = «size» + 1
    { let size = other; _ = size }
    _ = «size»
}
''')
    find("a variable for each thread", '''global thread var «¦count» = 0
fn next() -> i32 { «count» += 1; «count» }
fn main() { let count = next() }
''')
    find("without the declaration", '''fn main() {
    let ¦size = 1
    _ = «size»
}
''', declaration=False)
    find("functions in several files", {
        "main.cat": '''import shapes
import shapes.{«area», side}
fn main() { _ = «area»(side()) + shapes.«area»(2) + tool() }
fn tool() -> i32 { let area = 1; area }
''',
        "shapes.cat": '''fn «¦area»(side: i32) -> i32 { side * side }
fn side() -> i32 { «area»(1) }
''',
        "other/main.cat": '''fn area() -> i32 { 1 }
fn main() { _ = area() }
''',
        "tools/first.cat": '''fn main() { }
'''})

    # What can reach one implementation.
    family = PETS + '''implement Noisy for Cat { fn %snoise%s(self: *const Self) -> string { "meow" } }
implement Noisy for Dog { fn %snoise%s(self: *const Self) -> string { "woof" } }
fn any<T: Noisy>(x: *const T) -> string { x.%snoise%s() }
fn main() {
    let cat = Cat { name: "Tom" }
    let dog = Dog { age: 2 }
    print(cat.%snoise%s())
    print(dog.%snoise%s())
    print(any(&cat))
    let some: dyn const Noisy = &dog
    print(some.%snoise%s())
}
'''

    def pets(*marks, interface=("«", "»")):
        text = family % tuple(part for mark in marks for part in mark)
        return text.replace("fn noise(self: *const Self) -> string\n", f"fn {interface[0]}noise{interface[1]}(self: *const Self) -> string\n", 1)
    yes, no, cursor = ("«", "»"), ("", ""), ("«¦", "»")
    find("one implementation", pets(cursor, no, yes, yes, no, yes))
    find("a call of one implementation", pets(no, yes, yes, no, cursor, yes))
    find("a generic call", pets(yes, yes, cursor, yes, yes, yes))
    find("a call by `dyn`", pets(yes, yes, yes, yes, yes, cursor))
    find("a function of an interface", pets(yes, yes, yes, yes, yes, yes, interface=cursor))

    find("the function of the interface as the default", '''interface Named {
    fn «¦title»(self: *const Self) -> i32 { 1 }
}
struct A { x: i32 }
struct B { x: i32 }
implement Named for A { }
implement Named for B { fn «title»(self: *const Self) -> i32 { 2 } }
fn main() {
    let a = A { x: 1 }
    let b = B { x: 1 }
    _ = a.«title»() + b.«title»()
}
''')
    find("one that replaces the default", '''interface Named {
    fn «title»(self: *const Self) -> i32 { 1 }
}
struct A { x: i32 }
struct B { x: i32 }
implement Named for A { }
implement Named for B { fn «¦title»(self: *const Self) -> i32 { 2 } }
fn main() {
    let a = A { x: 1 }
    let b = B { x: 1 }
    _ = a.title() + b.«title»()
}
''')

    # Uses without the name.
    find("operators", '''struct Money { cents: i32 }
implement Add<Money> for Money { type Result = Money
    fn «¦add»(self, other: Money) -> Money { Money { cents: self.cents + other.cents } } }
fn main() {
    let a = Money { cents: 1 }
    let b = a «+» a
    _ = (1 + 2) * 3
    _ = (a «+» b).«add»(a)
}
''')
    find("comparisons", '''struct Money { cents: i32 }
implement Comparable for Money { fn «¦compare»(self: *const Self, other: *const Money) -> Ordering { self.cents.compare(&other.cents) } }
fn main() {
    let a = Money { cents: 1 }
    _ = a «<» a
    _ = a «>=» a
    _ = 1 < 2
}
''')
    find("loops", '''struct Count { left: i32 }
implement Iterator for Count {
    type Item = i32
    fn «¦next»(self: *Self) -> ?i32 { if self.left == 0 { .None } else { self.left -= 1; self.left } }
}
fn main() {
    «for» x in (Count { left: 3 }) { _ = x }
    for x in 0..3 { _ = x }
}
''')
    find("an automatic implementation of `Free`", '''struct Sound { id: i32 }
implement Free for Sound { fn «¦free»(self) {} }
struct Other { id: i32 }
implement Free for Other { fn free(self) {} }
struct Level { name: string, sound: ?Sound, pair: (i32, Sound) }
implement «Free» for Level
struct Menu { name: string, other: Other }
implement Free for Menu
fn main() {
    Level { name: "one", sound: .None, pair: (1, Sound { id: 1 }) }.free()
    Menu { name: "two", other: Other { id: 1 } }.free()
}
''')
    find("the hole of a formatted literal", '''import std.{print}
struct Cat { name: string }
implement Display for Cat { fn «¦display»(self: *const Self, writer: dyn Writer) { writer.write(self.name) } }
fn main() {
    let cat = Cat { name: "Tom" }
    print(f"a {«cat»} and {1}")
    print(cat)
}
''')

    find("an index", '''struct Row { cells: [2]i32 }
implement IndexConst<usize> for Row { type Element = i32
    fn «¦index_const»(self: *const Self, key: usize) -> *const i32 { &self.cells[key] } }
fn main() {
    let row = Row { cells: [1, 2] }
    _ = row«[»1]
}
''')
    find("a sign", '''struct Way { x: i32 }
implement Neg for Way { type Result = Way
    fn «¦neg»(self) -> Way { Way { x: -self.x } } }
fn main() {
    let way = Way { x: 1 }
    _ = «-»way
    _ = -(2)
}
''')
    find("a default value", '''struct Way { x: i32 }
implement Default for Way { fn «¦default»() -> Way { Way { x: 1 } } }
fn make<T: Default>() -> T { T.«default»() }
fn main() {
    let way: Way = Way.«default»()
    let other: Way = make()
    let third: Way = «default»()
    match third.x { case 1 => { }; default => { } }
    _ = way
    _ = other
}
''')
    find("an implementation by a field", PETS.replace("noise", "«noise»") + '''implement Noisy for Cat { fn «¦noise»(self: *const Self) -> string { "meow" } }
struct House { cat: Cat }
implement Noisy for House via cat
fn main() {
    let house = House { cat: Cat { name: "Tom" } }
    print(house.«noise»())
}
'''.replace("struct House { cat", "struct House { embed cat"))

    # Fields.
    find("a field and its short form", '''struct Cat { «¦name»: string }
fn main() {
    let name = "Tom"
    let cat = Cat { «name» }
    let Cat { «name»: other } = cat
    _ = cat.«name»
    _ = other
}
''')
    find("a variable in a short form", '''struct Cat { name: string }
fn main() {
    let «name» = "Tom"
    let cat = Cat { «¦name» }
    _ = cat.name
}
''')

    # Overloads.
    find("one of several functions", {
        "main.cat": '''import tools.{«pick»}
fn main() { _ = «pick»(1); _ = pick("a") }
''',
        "tools.cat": '''fn «¦pick»(x: i32) -> i32 { x }
fn pick(x: string) -> string { x }
'''})
    find("an import of several functions", {
        "main.cat": '''import tools.{«¦pick»}
fn main() { _ = «pick»(1); _ = «pick»("a") }
''',
        "tools.cat": '''fn «pick»(x: i32) -> i32 { x }
fn «pick»(x: string) -> string { x }
'''})

    # Types.
    find("a member type", '''interface Box { type «Item»
    fn get(self: *const Self) -> Self.«Item» }
struct One { x: i32 }
implement Box for One { type «¦Item» = i32
    fn get(self: *const Self) -> i32 { self.x } }
fn open<B: Box>(b: *const B) -> B.«Item» { b.get() }
fn main() { let one = One { x: 1 }; _ = open(&one) }
''')
    find("a member type with type parameters", '''import std.{List}
interface Storage { type «Of»<T> }
struct Lists {}
implement Storage for Lists { type «Of»<A> = List<A> }
struct World<S: Storage> { names: S.«¦Of»<string>, ages: S.«Of»<i32> }
fn open<H, S: Storage<«Of»<i32> = H>>(world: World<S>) -> H { world.ages }
fn main() { let ages: Lists.«Of»<i32> = Lists.«Of»<i32>.init(); _ = open(World<Lists> { names: List.init(), ages }) }
''')
    find("a type parameter of a member type", '''interface Pairs { type Of<T> }
struct One<T> { x: T }
implement<T> Pairs for One<T> { type Of<«¦A»> = (T, «A», ?«A») }
fn main() { let x: One<i32>.Of<bool> = (1, true, .None); _ = x }
''')
    find("a pack", '''struct Group<...As> { values: (...As) }
fn keep<...«¦Ts», ...Fs: fn(«Ts») -> i32>(group: Group<...«Ts»>, makers: (...Fs), values: ...*const «Ts») -> (...?«Ts») { (...Option.Some(*values)) }
fn main() { }
''')
    find("a value pack", '''fn keep<...Ts>(«¦values»: ...Ts) -> (...Ts) { (...«values») }
fn main() { _ = keep(1, "a") }
''')
    find("a value pack from a tuple", '''fn keep<...Ts>(row: (i32, ...Ts)) -> (...Ts) {
    let (_, ...«¦values») = row
    (...«values»)
}
fn main() { }
''')
    find("a type parameter", '''fn first<«¦T»>(a: «T», b: «T») -> «T» { _ = b; a }
fn other<T>(a: T) -> T { a }
fn main() { _ = other(first(1, 2)) }
''')

    find("a module", {
        "game/main.cat": '''import «¦shapes»
import «shapes».{area}
fn main() { _ = «shapes».area() + area() }
''',
        "game/shapes.cat": "fn area() -> i32 { 1 }\n",
        "other/main.cat": "import shapes\nfn main() { shapes.draw() }\n",
        "other/shapes.cat": "fn draw() { }\n"})

    # Platforms.
    find("declarations that replace each other", {
        "main.cat": '''import std.build
@only(if: build.WINDOWS)
fn «¦folder»() -> i32 { «start»() }
@only(if: !build.WINDOWS)
fn «folder»() -> i32 { 2 }
fn main() { _ = «folder»() }
'''.replace("«start»", "start") + '''@only(if: build.WINDOWS)
fn start() -> i32 { 1 }
'''})
    find("uses for another platform", '''import std.build
fn «¦value»() -> i32 { 1 }
@only(if: build.LINUX)
fn folder() -> i32 { «value»() }
@only(if: !build.LINUX)
fn folder() -> i32 { 2 }
fn main() { _ = folder() }
''')
    find("the cursor in code for another platform", '''import std.build
fn «value»() -> i32 { 1 }
@only(if: build.LINUX)
fn folder() -> i32 { «¦value»() }
@only(if: !build.LINUX)
fn folder() -> i32 { 2 }
fn main() { _ = folder() }
''')

    # What is unknown.
    find("a call after a mistake", '''struct Car { speed: i32 }
fn main() {
    let car = Car { «¦speed»: 1 }
    let other = missing()
    _ = other.speed
    _ = car.«speed»
}
'''.replace("Car { speed: i32", "Car { «speed»: i32"),
         "It is unknown what `speed` means in main.cat, line 5. The list does not contain this.")
    find("comments and strings", '''/// The size.
fn «¦size»() -> string { "size" } // size
fn main() { _ = «size»() }
''')
    found = find("a function of `std`", '''import std.{List}
fn main() {
    var list: List<i32> = List.init()
    defer list.free()
    list.«¦push»(1)
}
''')
    check("references: the declaration in `std`", any(entry["uri"].endswith("/std/list.cat") for entry in found), True)


def test_search(client):
    """Which files a search reads, and how it tells about itself."""
    shapes = {"main.cat": "import shapes.{«area»}\nfn main() { _ = «area»() }\n", "shapes.cat": "fn «¦area»() -> i32 { 1 }\n"}

    def lines(project, **more):
        found = client.request("textDocument/references", project.params(context={"includeDeclaration": True}, **more))
        return sorted((project.name_of(entry["uri"]), entry["range"]["start"]["line"]) for entry in found)

    with Project(client, shapes) as project:
        main = project.folder / "main.cat"
        client.open(main, "import shapes.{area}\n\n\nfn main() { _ = area() }\n")
        check("a text that is not stored", lines(project), [("main.cat", 0), ("main.cat", 3), ("shapes.cat", 0)])
        client.close(main)
        check("the stored text", lines(project), [("main.cat", 0), ("main.cat", 1), ("shapes.cat", 0)])

        project.folders([], [project.folder])
        check("without an open folder", lines(project), [("main.cat", 0), ("main.cat", 1), ("shapes.cat", 0)])
        project.folders([project.folder], [])

        found = client.request("textDocument/prepareRename", project.params())
        check("the name to change", found, {"range": {"start": {"line": 0, "character": 3}, "end": {"line": 0, "character": 7}}, "placeholder": "area"})
        project.at = (0, 1)
        check("no name to change", client.request("textDocument/prepareRename", project.params()), None)
        check("references of a word that is no name", client.request("textDocument/references", project.params()), None)

    programs = {f"{name}.cat": "import shapes\nfn main() { shapes.area() }\n" for name in ("first", "second", "third")}
    with Project(client, {**programs, "shapes.cat": "fn ¦area() { }\n"}) as project:
        subprocess.run(["git", "init", "-q", str(project.folder)], check=True)
        check("files that Git does not know", lines(project), [("first.cat", 1), ("second.cat", 1), ("shapes.cat", 0), ("third.cat", 1)])
        (project.folder / ".gitignore").write_text("second.cat\n")
        check("a file that Git ignores", lines(project), [("first.cat", 1), ("shapes.cat", 0), ("third.cat", 1)])

    # A folder with the name `std` is not the one that programs use.
    with Project(client, {"std/index.cat": "fn ¦area() -> i32 { 1 }\n"}) as project:
        check("a source of `std`", lines(project), [("std/index.cat", 0)])
        check("the message about it", client.messages,
              ["Programs use the copy of `std` next to the compiler, so their uses are not in this list."])
    rename(client, "a source of `std`", "size", {"std/index.cat": "fn ¦area() -> i32 { 1 }\n"},
           "programs use the copy of `std` next to the compiler, so their uses of `area` would stay as they are")

    # A search that takes a moment.
    many = {f"programs/p{i}.cat": "import std\nimport std.{List}\nfn main() { var a: List<i32> = List.init(); a.free() }\n" for i in range(60)}
    many["programs/p0.cat"] = many["programs/p0.cat"].replace("a: List", "a: ¦List")
    with Project(client, many) as project:
        client.progress.clear()
        check("a long search", len({name for name, _ in lines(project)} & set(many)), 60)
        kinds = [entry["value"]["kind"] for entry in client.progress]
        check("its progress", (kinds[0], kinds[-1], set(kinds[1:-1])), ("begin", "end", {"report"}))
        check("its title", client.progress[0]["value"]["title"], "Finding references")

        def cancelled(cancel):
            client.progress.clear()
            number = client.begin("textDocument/references", project.params(context={"includeDeclaration": True}))
            started = time.monotonic()
            while (message := client.read()).get("id") != number:
                if message.get("method") == "$/progress" and message["params"]["value"]["kind"] == "begin":
                    cancel(number, message["params"]["token"])
            check("a cancelled search", (message.get("error", {}).get("code"), client.progress[-1]["value"]["kind"]), (-32800, "end"))
            check("the time until it ends", time.monotonic() - started < 10, True)
        cancelled(lambda number, _: client.notify("$/cancelRequest", {"id": number}))
        cancelled(lambda _, token: client.notify("window/workDoneProgress/cancel", {"token": token}))
        check("a search after that", len({name for name, _ in lines(project)} & set(many)), 60)


# --- Rename ---

def test_core(client):
    """The part of the language that is written in CatLang, from its source in the repository."""
    path = ROOT / "compiler/runtime/core.cat"
    text = path.read_text(encoding="utf-8")
    client.open(path)
    start = text.index("interface Default") + len("interface ")
    line, character = position(text, start)
    params = {"textDocument": {"uri": path.as_uri()}, "position": {"line": line, "character": character}}
    with Project(client, "implement ¦Default for A { fn default() -> A { A { } } }\nstruct A { }\nfn main() { }\n") as project:
        found = client.request("textDocument/references", {**params, "context": {"includeDeclaration": True}})
        check("references in the core", {entry["uri"].rsplit("/", 1)[-1] for entry in found} >= {"core.cat", "main.cat"}, True)
        check("the file of the core", path.as_uri() in {entry["uri"] for entry in found}, True)
        check("the messages about the core", client.messages, [])
        try:
            check("a new name in the core", client.request("textDocument/rename", {**params, "newName": "Usual"}), "an error")
        except RuntimeError as error:
            check("a new name in the core", str(error), "`Default` is declared in the language itself")
    client.close(path)


def test_rename(client):
    def change(what, new, files, *arguments):
        rename(client, what, new, files, *arguments)

    change("a variable", "width", '''fn main() {
    let «¦size→width» = 1
    _ = «size→width»
}
''')
    change("the same name", "size", '''fn main() {
    let ¦size = 1
    _ = size
}
''')
    change("a field", "title", '''struct Cat { «¦name→title»: string, age: i32 }
fn main() {
    let name = "Tom"
    let cat = Cat { «→title: »name, age: 1 }
    let Cat { «→title: »name, .. } = cat
    _ = name
    match cat { case Cat { «→title: »name, age: 1 } => { _ = name }; default => {} }
    _ = Cat { «name→title»: "a", age: 1 }
    _ = cat.«name→title»
}
'''.replace("    let Cat { «→title: »name, .. } = cat\n    _ = name\n", "    { let Cat { «→title: »name, age: _ } = cat; _ = name }\n"))
    change("a variable in a short form", "label", '''struct Cat { name: string }
fn main() {
    let «name→label» = "Tom"
    let cat = Cat { ¦name«→: label» }
    _ = cat.name
}
''')
    change("a constant in patterns", "TOP", '''let «¦LIMIT→TOP» = 5
struct Cat { age: i32 }
fn main() {
    match 3 { case «LIMIT→TOP» => {}; case 0..«LIMIT→TOP» => {}; default => {} }
    if let .Some((«LIMIT→TOP») | 7) = maybe() { }
    if let LIMIT = maybe() { _ = LIMIT }
    match (Cat { age: 1 }) { case Cat { age: «LIMIT→TOP» } => {}; default => {} }
}
fn maybe() -> ?i32 { 3 }
''')
    change("a long form stays", "title", '''struct Cat { «¦name→title»: string }
fn main() {
    let title = "Tom"
    _ = Cat { «name→title»: title }
}
''')
    change("an interface with its implementations", "sound", PETS.replace("fn noise", "fn «noise→sound»") + '''implement Noisy for Cat { fn «¦noise→sound»(self: *const Self) -> string { "noise" } }
implement Noisy for Dog { fn «noise→sound»(self: *const Self) -> string { "woof" } }
fn any<T: Noisy>(x: *const T) -> string { x.«noise→sound»() }
fn main() {
    let cat = Cat { name: "Tom" }
    print(cat.«noise→sound»())
    let dog = Dog { age: 1 }
    print(any(&dog))
}
''')
    change("a member type", "Part", '''interface Box { type «Item→Part»
    fn get(self: *const Self) -> Self.«Item→Part» }
struct One { x: i32 }
implement Box for One { type «Item→Part» = i32
    fn get(self: *const Self) -> i32 { self.x } }
fn open<B: Box>(b: *const B) -> B.«¦Item→Part» { b.get() }
fn main() { let one = One { x: 1 }; _ = open(&one) }
''')
    twins = {
        "main.cat": '''import folders.{«save→keep»}
import std.build
@only(if: build.LINUX)
fn extra() { «save→keep»() }
fn main() { «save→keep»() }
''',
        "folders.windows.cat": '''fn «¦save→keep»() { }
''',
        "folders.linux.cat": '''fn «save→keep»() { }
''',
        "folders.macos.cat": '''fn «save→keep»() { }
'''}
    change("files for platforms", "keep", twins)

    tools = '''fn «¦pick→take»(x: i32) -> i32 { x }
fn pick(x: string) -> string { x }
fn other() { }
'''
    change("one of several functions", "take", {
        "main.cat": '''import tools.{pick«→, take»}
fn main() { _ = «pick→take»(1); _ = pick("a") }
''', "tools.cat": tools})
    change("the old import is not needed", "take", {
        "main.cat": '''import tools.{other, «pick→take»}
fn main() { _ = «pick→take»(1); other() }
''', "tools.cat": tools})
    change("the new import is not needed", "take", {
        "main.cat": '''import tools.{pick}
fn main() { _ = pick("a") }
''', "tools.cat": tools})
    change("a function joins others", "take", {
        "main.cat": '''import tools.{«pick, →»take}
fn main() { _ = «pick→take»(1); _ = take("a") }
''',
        "tools.cat": '''fn «¦pick→take»(x: i32) -> i32 { x }
fn take(x: string) -> string { x }
'''})
    change("several programs", "count", {
        "tools/a.cat": '''fn main() { }
''',
        "game/main.cat": '''import shapes.{«¦area→count»}
fn main() { _ = «area→count»() }
''',
        "game/shapes.cat": '''fn «area→count»() -> i32 { 1 }
'''})

    # Reasons to refuse.
    change("a variable that would become a constant", "LIMIT", '''let LIMIT = 5
fn main() {
    match 3 { case ¦n => { _ = n } }
}
''', "`LIMIT` in main.cat, line 3 would then mean the one in main.cat, line 1")
    change("another variable", "other", '''fn main() {
    let ¦size = 1
    let other = 2
    _ = size + other
}
''', "`other` in main.cat, line 4 would then mean the one in main.cat, line 3")
    change("a name that hides another", "limit", '''let limit = 3
fn main() {
    let ¦size = 1
    _ = size + limit
}
''', "`limit` in main.cat, line 4 would then mean the one in main.cat, line 3")
    change("a second declaration", "side", '''fn ¦area() -> i32 { 1 }
fn side() -> i32 { 1 }
fn main() { _ = area() + side() }
''', "`side` in main.cat, line 3 would then mean the one in main.cat, line 1")
    change("an unclear place", "pace", '''struct Car { ¦speed: i32 }
fn main() {
    let other = missing()
    _ = other.speed
    _ = Car { speed: 1 }
}
''', "it is unknown what `speed` means in main.cat, line 4")
    change("a mistake that has nothing to do with it", "pace", '''struct Car { «¦speed→pace»: i32 }
fn main() {
    _ = missing()
    _ = Car { «speed→pace»: 1 }
}
''')
    change("a mistake on another platform", "side", '''import std.build
fn ¦area() -> i32 { 1 }
@only(if: build.LINUX)
fn side() -> i32 { area() }
fn main() { _ = area() }
''', "there would be a mistake in main.cat, line 4: there are two functions `side()`")
    for name in ("if", "a b", "", "1a", "_", "a.b", "core_x"):
        change(f"the name `{name}`", name, "fn ¦area() -> i32 { 1 }\nfn main() { _ = area() }\n",
               "names that start with `core_` belong to the language" if name == "core_x" else f"`{name}` cannot be a name")
    change("something from `std`", "add_one", '''import std.{List}
fn main() {
    var list: List<i32> = List.init()
    defer list.free()
    list.¦push(1)
}
''', f"`push` is declared in `{CATC.parent / 'std' / 'list.cat'}`, which is not in the open folder")
    change("something from the language", "same", '''struct Cat { age: i32 }
implement Equal for Cat { fn ¦equal(self: *const Self, other: *const Self) -> bool { self.age == other.age } }
fn main() { _ = Cat { age: 1 } == Cat { age: 1 } }
''', "`equal` is declared in the language itself")
    change("a type of the language", "int", "fn main() { let x: ¦i32 = 1; _ = x }\n",
           "this has no name that can change, or its meaning is unknown")
    change("a module", "forms", {"main.cat": "import ¦shapes\nfn main() { shapes.draw() }\n", "shapes.cat": "fn draw() { }\n"},
           "`shapes` is a module, whose name is the one of a file or a folder")
    change("`main`", "start", "fn ¦main() { }\n", "a program starts with the function `main`")
    change("a function for C", "root", '''extern "C" { fn sqrtf(x: f32) -> f32 }
fn main() { _ = ¦sqrtf(4.0) }
''', "`sqrtf` is a function for C, which knows it by this name")
    change("several functions of an import", "take", {
        "main.cat": '''import tools.{¦pick}
fn main() { _ = pick(1); _ = pick("a") }
''', "tools.cat": before(tools).replace("¦", "")},
           "this imports 2 functions `pick`. Rename one of them at its declaration or at a call")


# --- The project's own files ---

FOLDERS = ("examples", "std", "math")
# The server does not know the meaning of a constant at the start of a range in a call, as in `rng.range(TOP..END)`, which
# this example contains.
PACKAGES = ("gba",)

# Why some names of these folders cannot change.
REASONS = re.compile(r"is declared in the language itself$|^a program starts with the function `main`$|^`\w+` is a function for C,")


def left_out(folder, names):
    """The results of builds, the packages without a test, and the C code of raylib, which is a large repository of its own."""
    return {"build", *PACKAGES, *(["raylib"] if Path(folder) == ROOT / "examples/raylib" else [])} & set(names)


class Copy:
    """A copy of the folders with a server. The compiler is in it as well, so programs use the copied libraries, and `purr`,
    which knows the packages of the examples."""

    def __init__(self):
        self.folder = Path(tempfile.mkdtemp(prefix="catlang-references-")).resolve()
        shutil.copytree(CATC_WITH_PURR.parent, self.folder, dirs_exist_ok=True, ignore=shutil.ignore_patterns(*FOLDERS))
        for name in FOLDERS:
            shutil.copytree(ROOT / name, self.folder / name, ignore=left_out)
        self.compiler = self.folder / CATC_WITH_PURR.name
        self.client = Client(self.folder / FOLDERS[0], compiler=self.compiler)
        self.client.SECONDS = 120
        self.client.notify("workspace/didChangeWorkspaceFolders", {"event": {"removed": [], "added": [
            {"uri": (self.folder / name).as_uri(), "name": name} for name in FOLDERS[1:]]}})

    def name_of(self, uri):
        return re.sub(".*/catlang-references-[^/]*/", "", uri)

    def end(self):
        code, log = self.client.stop()
        shutil.rmtree(self.folder)
        return [] if (code, log) == (0, "") else [("the end", (code, log[-3000:]), (0, ""))]


def rename_declarations(files, seconds):
    """Gives each declaration of some files a new name, one after the other. The last one comes first."""
    copy, found, refused, number, missed = Copy(), [], {}, 0, 0
    client, end = copy.client, time.monotonic() + seconds
    chance = random.Random(1)

    def declarations(path):
        return sorted(at for at, (_, kind) in client.tokens(path).items() if "declaration" in kind and "namespace" not in kind)

    work = []
    for name in files:
        client.open(copy.folder / name)
        work.append([name, len(declarations(copy.folder / name))])
        client.close(copy.folder / name)
    steps = [(name, i) for name, length in work for i in reversed(range(length))]
    # Without the time for everything, the choice must not depend on the speed of the computer more than necessary.
    if seconds < 10**6:
        chance.shuffle(steps)
    for name, i in steps:
        if time.monotonic() > end:
            missed += 1
            continue
        path = copy.folder / name
        text = path.read_bytes().decode("utf-8")
        client.open(path, text)
        at = declarations(path)[i]
        start = offset_of(text, {"line": at[0], "character": at[1]})
        old = re.match(r"\w+", text[start:])[0]
        if not old.endswith("_new"):
            number += 1
            try:
                position = {"line": at[0], "character": at[1]}
                changes = client.request("textDocument/rename", {
                    "textDocument": {"uri": path.as_uri()}, "position": position, "newName": f"{old}_{number}_new"})["changes"]
                for uri, edits in changes.items():
                    other = copy.folder / copy.name_of(uri)
                    other.write_bytes(apply(other.read_bytes().decode("utf-8"), edits).encode("utf-8"))
                client.notify("workspace/didChangeWatchedFiles", {"changes": []})
            except RuntimeError as error:
                if REASONS.search(str(error)):
                    refused[old] = str(error)
                else:
                    found.append((f"rename {old} in {name}, line {at[0] + 1}", str(error), "changes"))
        client.close(path)

    # `catc check` is a judge that knows nothing about names that changed.
    raylib = f"raylib={copy.folder / 'examples/raylib/src'}"
    for target in sorted(main.parent for main in (copy.folder / "examples").glob("*/src/main.cat")):
        for platform in ("windows", "linux", "macos"):
            result = subprocess.run([*command(copy.compiler), "check", str(target), "--lib", raylib, "--platform", platform],
                                    capture_output=True, text=True, encoding="utf-8")
            found.append((f"{target.parent.name} for {platform} after new names", (result.returncode, result.stderr[-2000:]), (0, "")))
    return found + copy.end(), number, len(refused), missed


def known_uses(files):
    """The places of the names in some files, by the place of the declaration that an editor would go to."""
    copy, uses = Copy(), {}
    client = copy.client
    for name in files:
        path = copy.folder / name
        client.open(path)
        for at, (_, kind) in client.tokens(path).items():
            # The declaration of a module is a whole file.
            declared = "namespace" not in kind and client.about("definition", path, at)
            if declared:
                first = declared["range"]["start"]
                uses.setdefault((copy.name_of(declared["uri"]), first["line"], first["character"]), set()).add((name, *at))
        client.close(path)
    return uses, copy.end()


def test_uses(uses, wanted, seconds):
    """Each known use of a declaration must be in the list of its references."""
    copy, found, number = Copy(), [], 0
    client, end = copy.client, time.monotonic() + seconds
    for name, line, character in wanted:
        if time.monotonic() > end:
            break
        path = copy.folder / name
        client.open(path)
        client.messages.clear()
        listed = client.request("textDocument/references", {
            "textDocument": {"uri": path.as_uri()}, "position": {"line": line, "character": character},
            "context": {"includeDeclaration": True}}) or []
        listed = {(copy.name_of(e["uri"]), e["range"]["start"]["line"], e["range"]["start"]["character"]) for e in listed}
        client.close(path)
        what = f"references of line {line + 1}, character {character + 1} in {name}"
        found.append((what, sorted(uses[name, line, character] - listed), []))
        found.append((f"{what}: the messages", client.messages[:], []))
        number += 1
    return found + copy.end(), number, len(wanted)


def test_own_files():
    files = [p.relative_to(ROOT).as_posix() for folder in FOLDERS for p in sorted((ROOT / folder).rglob("*.cat"))
             if not set(PACKAGES) & set(p.parts)]
    files.sort(key=lambda name: (ROOT / name).stat().st_size)
    workers = max(2, min(6, (os.cpu_count() or 4) // 2))
    seconds = 10**9 if "--all" in sys.argv else 20
    with ThreadPoolExecutor(workers) as pool:
        renamed = [pool.submit(rename_declarations, files[i::workers], seconds) for i in range(workers)]
        if "--all" in sys.argv:
            renamed = [job for job in renamed if job.result()]
        uses = {}
        for some, results in pool.map(known_uses, [files[i::workers] for i in range(workers)]):
            for declared, places in some.items():
                uses.setdefault(declared, set()).update(places)
            for result in results:
                check(*result)
        # The declaration of something in the language is in another folder.
        wanted = sorted(declared for declared in uses if declared[0] in files)
        random.Random(1).shuffle(wanted)
        used = [pool.submit(test_uses, uses, wanted[i::workers], seconds) for i in range(workers)]
        for job in renamed + used:
            for result in job.result()[0]:
                check(*result)
        numbers = [job.result()[1:] for job in renamed]
        print("gave {} declarations a new name, {} of them were refused with a reason, {} were not tried".format(*map(sum, zip(*numbers))))
        print("compared the uses of {} of {} declarations".format(*map(sum, zip(*(job.result()[1:] for job in used)))))


def main():
    def with_client(test):
        folder = Path(tempfile.mkdtemp(prefix="catlang-references-")).resolve()
        client = Client(folder)
        test(client)
        check("the end", client.stop(), (0, ""))
        folder.rmdir()

    with ThreadPoolExecutor() as pool:
        for _ in pool.map(with_client, [test_references, test_search, test_core, test_rename]):
            pass
    if "--quick" not in sys.argv:
        test_own_files()
    print("\n".join(failures))
    print(f"{count} checks of references and new names, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
