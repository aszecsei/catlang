"""Write a CatLang program of any size, to measure how fast the compiler is with one.

The program resembles a compiler: trees, tables of names, texts that are read byte by byte, failures, generic types with many
type arguments, and calls through interfaces. It has many modules of 400 lines, and one of 2,000 lines. The same options always give
the same program, and it prints a number, so two compilers can be compared by what their programs print.

Usage: python tools/make_program.py folder [--lines 30000]
"""
import argparse
import random
from pathlib import Path

LINES = 400
LARGE = 2000

SHARED = '''//! What every part of the program uses.

import std.{HashMap, List}

enum Problem { Unexpected(u8), TooDeep(u32), Missing }

implement Display for Problem {
    fn display(self: *const Self, out: dyn Writer) {
        match *self {
            case .Unexpected(b) => f"unexpected byte {b}".display(out)
            case .TooDeep(depth) => f"deeper than {depth}".display(out)
            case .Missing => out.write("something is missing")
        }
    }
}

/// What the parts hand to each other.
interface Pass {
    fn name(self: *const Self) -> string
    fn apply(self: *Self, value: u64) -> u64
}

struct Stack<T> { private items: List<T>, private highest: usize }

implement<T> Stack<T> {
    fn init(a: dyn Allocator) -> Stack<T> { Stack { items: List<T>.init(a), highest: 0 } }
    fn push(self: *Self, value: T) {
        self.items.push(value)
        if self.items.len() > self.highest { self.highest = self.items.len() }
    }
    fn pop(self: *Self) -> ?T { self.items.pop() }
    fn highest(self: *const Self) -> usize { self.highest }
}
implement<T> Free for Stack<T> { fn free(self) { self.items.free() } }

fn fold<T, R, F: fn(R, T) -> R>(items: []const T, first: R, change: F) -> R {
    var result = first
    for item in items { result = change(result, item) }
    result
}

fn count<T, F: fn(T) -> bool>(items: []const T, is_wanted: F) -> usize {
    var result: usize = 0
    for item in items {
        if is_wanted(item) { result += 1 }
    }
    result
}

struct Environment {
    names: HashMap<string, u32>
    total: u64
    allocator: dyn Allocator
}

implement Environment {
    fn number_of(self: *Self, name: string) -> u32 { *self.names.get_or_add(name, self.names.len() as! u32) }
    fn add(self: *Self, value: u64) { self.total = (self.total ^ value) *% 0x100000001B3 }
}
'''

HEAD = '''//! Part {n} of a program that `tools/make_program.py` wrote.

import shared.{{Environment, Pass, Problem, Stack, count, fold}}
{imports}import std.{{HashMap, List}}

enum Node{n} {{ Number(u64), Name(string), Pair(u32, u32), Choice {{ condition: u32, yes: u32, no: u32 }}, Empty }}

struct Tree{n} {{
    nodes: List<Node{n}>
    names: HashMap<string, u32>
    depth: u32
}}

implement Tree{n} {{
    fn init(a: dyn Allocator) -> Tree{n} {{
        Tree{n} {{ nodes: List<Node{n}>.init(a), names: HashMap<string, u32>.init(a), depth: 0 }}
    }}
    fn add(self: *Self, node: Node{n}) -> u32 {{
        self.nodes.push(node)
        (self.nodes.len() - 1) as! u32
    }}
    fn value(self: *const Self, index: u32) -> u64 {{
        match self.nodes[index] {{
            case .Number(value) => value
            case .Name(name) => name.bytes().len()
            case .Pair(left, right) => self.value(left) *% {k1} +% self.value(right)
            case .Choice {{ condition, yes, no }} => if self.value(condition) & 1 == 0 {{ self.value(yes) }} else {{ self.value(no) }}
            case .Empty => {k2}
        }}
    }}
}}
implement Free for Tree{n} {{
    fn free(self) {{
        self.nodes.free()
        self.names.free()
    }}
}}

struct Pass{n} {{ factor: u64, calls: u32 }}
implement Pass for Pass{n} {{
    fn name(self: *const Self) -> string {{ "pass {n}" }}
    fn apply(self: *Self, value: u64) -> u64 {{
        self.calls += 1
        value *% self.factor +% self.calls
    }}
}}

fn mix_{n}(value: u64) -> u64 {{ (value ^ (value >> {shift})) *% {k3} }}
'''

# Each part has one of its own types, or one of another module. Together they use most of what programs use.
PARTS = ['''
fn read_{n}_{i}(text: string, tree: *Tree{n}) -> Result<u32, Problem> {{
    let bytes = text.bytes()
    var place: usize = 0
    var last = tree.add(.Empty)
    while place < bytes.len() {{
        let start = place
        match bytes[place] {{
            case 48..=57 => {{
                var value: u64 = 0
                while place < bytes.len() && bytes[place] >= 48 && bytes[place] <= 57 {{
                    value = value *% 10 +% (bytes[place] - 48)
                    place += 1
                }}
                let node = tree.add(.Number(value))
                last = tree.add(.Pair(last, node))
            }}
            case 97..=122 => {{
                while place < bytes.len() && bytes[place] >= 97 && bytes[place] <= 122 {{ place += 1 }}
                let node = tree.add(.Name(text))
                tree.names[text] = node
                last = tree.add(.Choice {{ condition: node, yes: last, no: node }})
            }}
            case 32 => {{ place += 1 }}
            default => return .Err(.Unexpected(bytes[start]))
        }}
        if tree.nodes.len() > {large} {{ return .Err(.TooDeep({large})) }}
    }}
    return .Ok(last)
}}
''', '''
fn measure_{n}_{i}(tree: *const Tree{n}, index: u32, depth: u32) -> Result<u64, Problem> {{
    if depth > {small} {{ return .Err(.TooDeep(depth)) }}
    let result: u64 = match tree.nodes[index] {{
        case .Number(value) => value % {k2}
        case .Name(_) => tree.names.len()
        case .Pair(left, right) => {{
            let first = measure_{n}_{i}(tree, left, depth + 1)?
            let second = measure_{n}_{i}(tree, right, depth + 1)?
            if first > second {{ first - second }} else {{ second - first +% {small} }}
        }}
        case .Choice {{ condition, yes, no }} => {{
            let test = measure_{n}_{i}(tree, condition, depth + 1)?
            measure_{n}_{i}(tree, if test % {small} < 3 {{ yes }} else {{ no }}, depth + 1)? +% test
        }}
        case .Empty => return .Err(.Missing)
    }}
    return .Ok(result)
}}
''', '''
struct Entry{n}x{i} {{ key: u32, weight: u64, is_open: bool }}

fn collect_{n}_{i}(env: *Environment, first: u64) -> u64 {{
    var stack = Stack<Entry{n}x{i}>.init(env.allocator)
    defer stack.free()
    var state = first
    for key in u32(0)..{small} {{
        state = {mix}(state +% key)
        stack.push(Entry{n}x{i} {{ key, weight: state >> {shift}, is_open: state & 3 != 0 }})
        if state % 5 == 0 {{ _ = stack.pop() }}
    }}
    var sum: u64 = stack.highest()
    while let entry = stack.pop() {{
        if !entry.is_open {{ continue }}
        sum = sum *% 31 +% entry.weight +% entry.key
    }}
    sum
}}
''', '''
fn group_{n}_{i}(env: *Environment, first: u64) -> u64 {{
    var groups = HashMap<u32, List<u64>>.init(env.allocator)
    defer {{
        for (_, group) in groups.entries() {{ group.free() }}
        groups.free()
    }}
    var state = first
    for i in 0..{small} {{
        state = {mix}(state +% {k2})
        let key = u32.wrap(state % 7)
        let group = groups.get_or_add(key, List<u64>.init(env.allocator))
        group.push(state >> 40)
    }}
    var sum: u64 = 0
    for key in u32(0)..7 {{
        if let group = groups.get_ref(key) {{
            sum = sum *% {k1} +% fold(group.items(), u64(key), (total, value) => total +% value)
            sum = sum +% count(group.items(), value => value & 1 == 0)
        }}
    }}
    sum
}}
''', '''
fn run_passes_{n}_{i}(env: *Environment, first: u64) -> u64 {{
    var own = Pass{n} {{ factor: {k3}, calls: {small} }}
    var other = {other_pass} {{ factor: {k1}, calls: 0 }}
    let passes: [2]dyn Pass = [&own, &other]
    var value = first
    for round in 0..{rounds} {{
        for pass in passes {{
            value = pass.apply(value)
            if value % {small} == 0 {{ value = value +% env.number_of(pass.name()) }}
        }}
    }}
    value +% own.calls +% other.calls
}}
''', '''
fn check_{n}_{i}(numbers: []const u64, limit: u64) -> ?(usize, u64) {{
    var best: ?(usize, u64) = .None
    for index in usize(0)..numbers.len() {{
        let value = numbers[index] % limit
        let is_better = match best {{
            case .Some((_, other)) => value > other
            case .None => value > {small}
        }}
        if is_better {{ best = (index, value) }}
    }}
    let (index, value) = best?
    if value == limit - 1 {{ return .None }}
    (index, value ^ {k2})
}}
''']
CALLS = [None, None, "env.add(collect_{n}_{i}(env, {k1}))", "env.add(group_{n}_{i}(env, {k2}))", "env.add(run_passes_{n}_{i}(env, {k3}))",
         "if let (index, value) = check_{n}_{i}([{k1}, {k2}, {k3}, env.total], {k1}) {{ env.add(value +% index) }}"]
READ = '''    match read_{n}_{i}("{text}", &tree) {{
        case .Ok(root) => {{
            env.add(tree.value(root))
            {measure}
        }}
        case .Err(problem) => env.add(problem.to_string(env.allocator).bytes().len())
    }}
'''


def module(n, size, chance):
    """A module that uses up to three of the modules before it."""
    used = sorted(chance.sample(range(n), min(n, 3)))
    imports = "".join(f"import part_{m}.{{Pass{m}, mix_{m}}}\n" for m in used)

    def values():
        return {"n": n, "k1": chance.randrange(1000, 60000), "k2": chance.randrange(1000, 60000),
                "k3": chance.randrange(1 << 40, 1 << 62) | 1, "shift": chance.randrange(20, 40), "small": chance.randrange(12, 60),
                "rounds": chance.randrange(2, 9), "large": chance.randrange(100, 900), "mix": f"mix_{chance.choice([*used, n])}",
                "other_pass": f"Pass{chance.choice([*used, n])}"}

    text = HEAD.format(imports=imports, **values())
    calls, i = [], 0
    # The function at the end has up to eight lines for each reader, and one line for most other parts.
    while text.count("\n") + sum(1 if isinstance(call, str) else 8 for call in calls) < size - 40:
        kind = i % len(PARTS)
        options = values() | {"i": i}
        text += PARTS[kind].format(**options)
        if kind == 0:
            words = " ".join(chance.choice([str(chance.randrange(100000)), "".join(chance.choices("abcdefg", k=5))]) for _ in range(6))
            options["text"] = words + chance.choice(["", "", " ?"])
        if kind == 1:
            # The call belongs to the reader before it.
            previous["measure"] = f"env.add(measure_{n}_{i}(&tree, root, 0) ?? 1)"
        if kind == 0:
            previous = options
            calls.append(options)
        elif CALLS[kind]:
            calls.append("    " + CALLS[kind].format(**options) + "\n")
        i += 1
    body = "".join(call if isinstance(call, str) else READ.format(**({"measure": "env.add(root)"} | call)) for call in calls)
    return text + f"\nfn run_{n}(env: *Environment) {{\n    var tree = Tree{n}.init(env.allocator)\n    defer tree.free()\n{body}}}\n"


def make(folder, lines):
    """Writes the program, and gives the number of its lines."""
    if folder.exists() and any(folder.iterdir()):
        # Another module in it would be a part of the program.
        raise SystemExit(f"the folder {folder} is not empty")
    chance = random.Random(1)
    folder.mkdir(parents=True, exist_ok=True)
    files = {"shared": SHARED}
    while (rest := lines - sum(text.count("\n") for text in files.values())) > 100:
        n = len(files) - 1
        files[f"part_{n}"] = module(n, min(rest, LARGE if n == 0 else LINES), chance)
    count = len(files) - 1
    files["main"] = (
        "import shared.{Environment}\n" + "".join(f"import part_{n}\n" for n in range(count))
        + "import std.{GrowingArena, HashMap, print}\n\nfn main() {\n    var arena = GrowingArena.init()\n    defer arena.free_all()\n"
        "    var env = Environment { names: HashMap<string, u32>.init(&arena), total: 1, allocator: &arena }\n"
        + "".join(f"    part_{n}.run_{n}(&env)\n" for n in range(count)) + "    print(env.total)\n}\n")
    for name, text in files.items():
        (folder / f"{name}.cat").write_text(text, encoding="utf-8", newline="\n")
    return sum(text.count("\n") for text in files.values())


def main():
    parser = argparse.ArgumentParser(description="Write a CatLang program of any size.")
    parser.add_argument("folder", type=Path)
    parser.add_argument("--lines", type=int, default=30000)
    args = parser.parse_args()
    print(f"{make(args.folder, args.lines)} lines in {args.folder}")


if __name__ == "__main__":
    main()
