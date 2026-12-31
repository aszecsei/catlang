/// Loads the files of a program, and finds out which declaration each name refers to.
///
/// Afterwards, a declaration has a name that no other module uses, and every path to it, such as `raylib.KEY_UP`, is
/// replaced by that name. The checker therefore needs no modules, except to find out what is private and which methods are
/// in scope. Both depend only on positions: every file has its own range of them.
module CatLang.Modules

open System
open System.Collections.Generic
open System.IO
open System.Text.RegularExpressions
open CatLang.Platforms
open CatLang.Syntax
open CatLang.Symbols

/// Stands between the path of a module and a name in it. No source text contains it.
let private separator = '\u0001'

/// The name without its module.
let shortName (name: string) = name.Substring(name.LastIndexOf separator + 1)

/// The path of the module that a unique name belongs to. It is empty for the names of core.cat.
let moduleOf (name: string) = name.Substring(0, max 0 (name.LastIndexOf separator))

/// The name of a test for a user, such as `waves.tests.later_waves_are_larger`.
let testName (name: string) = name.Replace(separator, '.').TrimStart '.'

let private uniqueName = Regex(@$"([\w.]*){separator}(\w+)")

/// Writes the names in a message as a program does. Only names that would look the same get the path of their module.
let readable (message: string) =
    let names = uniqueName.Matches message |> Seq.map (fun m -> m.Groups[1].Value, m.Groups[2].Value) |> Seq.distinct |> Seq.toList
    let isAmbiguous name = (names |> List.filter (fun (_, other) -> other = name)).Length > 1

    let text =
        uniqueName.Replace(message, fun m ->
            let path, name = m.Groups[1].Value, m.Groups[2].Value
            if isAmbiguous name then $"{path}.{name}" else name)

    Regex.Replace(text, @"\bcore_(\w+)", "$1")

type SourceFile =
    { /// The path for messages.
      Path: string
      /// The path for the messages of a running program. It starts at the root folder, or at the folder of the package.
      ShortPath: string
      Text: string
      /// The position of its first character.
      Start: Pos }

/// What the checker needs to know about modules.
type Scopes =
    { /// The path of the module that contains a position. It is empty for core.cat.
      ModuleAt: Pos -> string
      /// The modules whose methods and interfaces can be used in a module: itself, the ones around it, and the ones that
      /// they import.
      Visible: string -> Set<string>
      /// A module and the ones around it in the same file, from the inside out.
      Around: string -> string list
      /// Whether code in the first module can use what is private in the second one.
      CanUsePrivate: string -> string -> bool
      /// Whether a module can use a declaration by its name alone.
      Knows: string -> string -> bool }

type Program =
    { Items: Item list
      Files: SourceFile list
      Scopes: Scopes
      /// The unique name of the function `main` that starts the program.
      Main: string option
      /// Whether it can have no function `main`.
      IsLibrary: bool
      /// The tests to run instead of `main`: the unique names of functions, with the positions of the names.
      Tests: Name list option
      Symbols: Recorder }

/// A library that is given to the compiler.
type Library =
    { /// No other library has this name. It is the start of the paths of its modules.
      Name: string
      Folder: string
      /// The libraries that it can import: their names in an `import`, and their own names. Without it, it can import all of
      /// them. The libraries next to the compiler do not have to be listed.
      Imports: Map<string, string> option
      /// How messages of a running program show the folder. Without it, they use the name.
      ShownFolder: string option }

type Libraries =
    { All: Library list
      /// The same as `Imports`, for the program.
      OfProgram: Map<string, string> option
      /// The same as the one of a library, for the folder of the program. Without it, paths start in this folder.
      ShownFolder: string option }

/// Where the modules of a program or of a library are.
type private Root = { Folder: string; Library: string option }

[<ReferenceEquality>]
type private Module =
    { Path: string
      Root: Root
      Parent: Module option
      /// Declarations and nested modules.
      Names: Dictionary<string, Entry>
      Imports: Dictionary<string, Found>
      Uses: HashSet<string>
      /// The paths of the modules that it exports something from.
      Exports: HashSet<string>
      /// Without nested modules, and without the declarations that `@only` leaves out.
      mutable Items: Item list
      /// The ones among them without `@only`, which are all that a condition can use.
      mutable Unconditional: Item list }

and private Found =
    | InModule of Module
    | Declared of string

and private Entry = { Found: Found; IsPrivate: bool }

/// The value of a constant in the condition of `@only`.
type private Constant =
    | Truth of bool
    | Text of string

exception private Failed of Diagnostic

let private fail pos message : 'a = raise (Failed { Pos = pos; Message = message })

/// The names around a piece of code that hide the ones of the module.
type private Env =
    { Module: Module
      TypeParams: Set<string>
      Locals: Set<string>
      /// The local variables around a `const` expression, which cannot use them. They still hide other names.
      Unusable: Set<string> }

let private isOnly (a: Annotation) = a.Name.Text = "only"
let private isTest (a: Annotation) = a.Name.Text = "test"

/// The name of a module, from the name of its file without `.cat`, or of its folder. It is missing if the file is for another
/// platform, as in `window.linux`.
let private moduleName (platform: Platform) (name: string) =
    match name.LastIndexOf '.' with
    | -1 -> Some name
    | i when i > 0 && platform.Is(name.Substring(i + 1)) -> Some(name.Substring(0, i))
    | _ -> None

let private builtInTypes =
    set [ "i8"; "i16"; "i32"; "i64"; "isize"; "u8"; "u16"; "u32"; "u64"; "usize"; "f32"; "f64"; "bool"; "char"; "string"; "Never" ]

let private builtInFunctions = set [ "size_of"; "align_of"; "slice_from"; "panic"; "assert"; "debug_assert"; "replace"; "forget" ]

/// Names of the standard library, for a hint if the program uses one without an import.
let private stdNames =
    [ "print"; "print_part"; "print_error"; "stdout"; "stderr"; "args"; "read_line"; "read_char"; "read_input"; "read_file"; "write_file"; "sleep"
      "min"; "max"; "clamp"; "lerp"; "List"; "HashMap"; "HashSet"; "Arena"; "Pool"; "Handle"; "Owned"; "StringBuilder"
      "Random"; "OrderedFloat"; "Instant"; "Duration"; "Mutex"; "Thread"; "Condition"; "IoError" ]

/// The module `std.c`. The sizes of some C types depend on the platform.
let private cTypes () =
    let long = string (Platforms.sizes().Long)
    // `char` is signed on some platforms and unsigned on others. C strings in CatLang always contain u8.
    [ "char", "u8"; "schar", "i8"; "uchar", "u8"; "short", "i16"; "ushort", "u16"; "int", "i32"; "uint", "u32"
      "long", $"i{long}"; "ulong", $"u{long}"; "longlong", "i64"; "ulonglong", "u64"; "size_t", "usize"
      "ptrdiff_t", "isize"; "ssize_t", "isize"; "intptr_t", "isize"; "uintptr_t", "usize"; "float", "f32"; "double", "f64" ]
    |> List.map (fun (name, t) -> $"type {name} = {t}\n")
    |> String.concat ""

let private declaredNames (item: Item) =
    match item.Declaration with
    | FunctionItem f -> [ f.Name ]
    | Struct(name, _, _, _) | Enum(name, _, _, _) | TypeAlias(name, _, _) | Interface(name, _, _, _) | ExternUnion(name, _) | Bits(name, _, _) -> [ name ]
    | Extern(_, members) -> members |> List.choose (function FunctionMember(_, _, f) -> Some f.Name | _ -> None)
    | Global(_, NameBinding name, _, _) -> [ name ]
    | Global(_, binding, _, _) -> boundNames binding
    | _ -> []

/// Whether one of these names has a `private` of its own, which only a function in an `extern` block can have.
let private isPrivateIn (item: Item) (name: Name) =
    match item.Declaration with
    | Extern(_, members) -> members |> List.exists (function FunctionMember(_, isPrivate, f) -> isPrivate && f.Name = name | _ -> false)
    | _ -> false

/// The symbol of one of these names.
let private declaredSymbol (item: Item) (name: Name) : Symbol option =
    let make kind = Some { symbol kind name with IsGlobal = true }

    match item.Declaration with
    | FunctionItem _ | Extern _ -> make FunctionSymbol
    | Struct _ | ExternUnion _ | Bits _ -> make StructSymbol
    | Enum _ -> make EnumSymbol
    | TypeAlias _ -> make AliasSymbol
    | Interface _ -> make InterfaceSymbol
    | Global(kind, _, _, _) -> make VariableSymbol |> Option.map (fun s -> { s with CanChange = (kind <> Fixed); IsThread = (kind = EachThread) })
    | _ -> None

let rec private namesOf binding =
    match binding with
    | NameBinding name | PackBinding name -> [ name.Text ]
    | TupleBinding parts -> List.collect namesOf parts
    | StructBinding(_, fields) ->
        fields |> List.collect (fun (name, inner) -> match inner with Some b -> namesOf b | None -> [ name.Text ])

/// The names that a pattern declares, once `Loader` has found out which ones are constants.
let rec namesIn (p: Pattern) =
    let payload p =
        match p with
        | None -> []
        | Some(Positional parts) -> List.collect namesIn parts
        | Some(Fields fields) ->
            fields |> List.collect (fun (name, inner) -> match inner with Some p -> namesIn p | None -> [ name.Text ])

    match p.Kind with
    | LiteralPattern _ | RangePattern _ | ConstantPattern _ -> []
    | TuplePattern parts | EitherPattern parts -> List.collect namesIn parts
    | ShortVariantPattern(_, p) | PathPattern(_, p) -> payload p
    | NamePattern(_, name, _) -> [ name.Text ]

/// Why the system does not let the compiler read a file or a folder, in the words of `std.IoError`.
let private (|Unreadable|_|) (problem: exn) =
    match problem with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> Some "the file does not exist"
    | :? UnauthorizedAccessException -> Some "access to the file was denied"
    // Windows has its own errors for a file that another program has opened or locked.
    | :? IOException when OperatingSystem.IsWindows() && List.contains (problem.HResult &&& 0xFFFF) [ 32; 33 ] -> Some "access to the file was denied"
    | :? IOException -> Some $"the system reported error {problem.HResult &&& 0xFFFF}"
    | _ -> None

let private isModule (item: Item) = (match item.Declaration with Module _ -> true | _ -> false)

type private Loader(coreNames: Set<string>, coreConstants: Map<string, Constant>, platform: Platform, program: Root, libraries: Map<string, Root>, importable: Root -> Map<string, Root>, shownFolder: Root -> string, isBundled: Root -> bool, readFile: string -> string, symbols: Recorder) =
    let errors = ResizeArray<Diagnostic>()
    let files = ResizeArray<SourceFile>()
    let modules = Dictionary<string, Module option>()
    /// In the order in which they were loaded.
    let loaded = ResizeArray<Module>()
    /// The positions of each module. A nested module comes after the one around it.
    let spans = ResizeArray<Pos * Pos * string>()
    /// The names whose exports are being followed, to notice a circle.
    let exporting = HashSet<string * string>()
    /// The modules in the root folder of the program itself, one of which has the function `main`.
    let top = HashSet<Module>()
    /// The declarations that `@only` leaves out, by their module and name.
    let leftOut = HashSet<string * string>()
    /// The names among them that a pattern could compare with: global variables, and imported names, which can be anything.
    let leftOutValues = HashSet<string * string>()
    /// The constants whose values are being computed, to notice a circle.
    let computing = HashSet<string * string>()
    /// The nested modules that `Prepare` has made, by the positions of their names.
    let prepared = Dictionary<Pos, Module>()
    /// The modules that have an `@only`, whose condition is true.
    let conditional = HashSet<string>()
    /// The folders that nobody can read.
    let unreadable = HashSet<string>()
    let mutable nextStart = 0

    let attempt action =
        try
            action ()
        with Failed d ->
            errors.Add d

    /// Runs `body` while the exports of a name are being followed. `last` is the end of the path of the import that has it.
    let following (m: Module) (name: string) (last: Name) body =
        if not (exporting.Add(m.Path, name)) then
            fail last.Pos $"`{name}` is only exported in a circle, and no module declares it"

        try
            body ()
        finally
            exporting.Remove(m.Path, name) |> ignore

    // --- Files ---

    /// What `read` finds in a folder. A folder that nobody can read is a mistake, because something in it could be missing.
    let inFolder (folder: string) (read: string -> string array) =
        try
            read folder
        with Unreadable problem ->
            let shown = Path.GetFullPath(folder).Replace(Path.DirectorySeparatorChar, '/')
            if unreadable.Add shown then errors.Add { Pos = 0; Message = $"the folder `{shown}` cannot be read: {problem}" }
            [||]

    /// The names in a folder, exactly as they are written there. Some file systems ignore upper and lower case.
    let entries (folder: string) =
        if Directory.Exists folder then
            inFolder folder Directory.GetFileSystemEntries |> Array.map (fun path -> Path.GetFileName path) |> set
        else
            Set.empty

    let hasFile (folder: string) name = (entries folder).Contains name && File.Exists(Path.Combine(folder, name))
    let hasFolder (folder: string) name = (entries folder).Contains name && Directory.Exists(Path.Combine(folder, name))

    /// The folder for a module path. One for this platform replaces the general one.
    let folderOf (root: Root) names =
        names
        |> List.fold
            (fun folder name ->
                let special = platform.Names |> List.map (fun p -> $"{name}.{p}") |> List.tryFind (hasFolder folder)
                Path.Combine(folder, defaultArg special name))
            root.Folder

    /// The names of the files in a folder that contain a module.
    let filesOf folder name =
        let index inner =
            if hasFolder folder inner then
                [ for p in platform.Names do $"index.{p}.cat"
                  "index.cat" ]
                |> List.filter (hasFile (Path.Combine(folder, inner)))
                |> List.truncate 1
                |> List.map (fun file -> $"{inner}/{file}")
            else
                []

        let files name = List.filter (hasFile folder) [ $"{name}.cat" ] @ index name

        // What is written for this platform replaces the general files.
        platform.Names
        |> List.map (fun p -> files $"{name}.{p}")
        |> List.tryFind (List.isEmpty >> not)
        |> Option.defaultWith (fun () -> files name)

    /// Whether a folder has a module with this name. A library can be in a folder of a program, but it is not a part of it.
    let hasModule (root: Root) name =
        let isLibrary = libraries.Values |> Seq.exists (fun l -> Path.GetFullPath l.Folder = Path.GetFullPath(Path.Combine(root.Folder, name)))

        let rec hasModules folder =
            not (Array.isEmpty (inFolder folder (fun folder -> Directory.GetFiles(folder, "*.cat"))))
            || inFolder folder Directory.GetDirectories |> Array.exists hasModules

        if isLibrary then File.Exists(Path.Combine(root.Folder, $"{name}.cat"))
        else not (filesOf root.Folder name).IsEmpty || (hasFolder root.Folder name && hasModules (Path.Combine(root.Folder, name)))

    let pathOf (root: Root) names = Option.toList root.Library @ names |> String.concat "."

    member private _.New(path, root, parent) =
        let m =
            { Path = path
              Root = root
              Parent = parent
              Names = Dictionary()
              Imports = Dictionary()
              Uses = HashSet()
              Exports = HashSet()
              Items = []
              Unconditional = [] }

        modules[path] <- Some m
        loaded.Add m
        m

    /// Finds what the conditions can use: everything in a module, and in the modules inside it, that has no condition itself. A condition
    /// can lead here before the other ones of the module are known.
    member private this.Prepare (m: Module) (items: Item list) =
        let unconditional = items |> List.filter (fun item -> not (List.exists isOnly item.Annotations))
        m.Unconditional <- unconditional |> List.filter (isModule >> not)
        m.Items <- m.Unconditional

        for item in unconditional do
            match item.Declaration with
            | Module(name, contents) ->
                let path = $"{m.Path}.{name.Text}"

                match modules.TryGetValue path with
                // `Declare` reports these.
                | true, Some _ -> ()
                | _ when this.HasFile m name -> ()
                | _ ->
                    let inner = this.New(path, m.Root, Some m)
                    prepared[name.Pos] <- inner
                    this.Prepare inner contents
            | _ -> ()

    /// Adds the declarations of a module, and of the modules inside it, after `Prepare`.
    member private this.Declare (m: Module) (items: Item list) stop =
        let ends = (items |> List.map _.Pos |> List.skip (min 1 items.Length)) @ [ stop ]

        let items, ends =
            List.zip items (List.truncate items.Length ends)
            |> List.filter (fun (item, _) ->
                let isKept = this.IsKept m item

                if not isKept then
                    let names = match item.Declaration with Module(name, _) -> [ name ] | _ -> declaredNames item
                    for name in names do leftOut.Add((m.Path, name.Text)) |> ignore

                    let values =
                        match item.Declaration with
                        | Global _ -> names
                        | Import(_, Some imported, _) -> imported
                        | _ -> []

                    for name in values do leftOutValues.Add((m.Path, name.Text)) |> ignore

                isKept)
            |> List.map (fun (item, stop) -> { item with Annotations = List.filter (isOnly >> not) item.Annotations }, stop)
            |> List.unzip

        m.Items <- items |> List.filter (isModule >> not)

        let add (name: Name) entry =
            match m.Names.TryGetValue name.Text, entry.Found with
            // Functions can have the same name, and the checker finds the other clashes.
            | (true, ({ Found = Declared _ } as old)), Declared _ ->
                m.Names[name.Text] <- { old with IsPrivate = old.IsPrivate && entry.IsPrivate }
            | (true, _), _ -> errors.Add { Pos = name.Pos; Message = $"`{name.Text}` is already declared" }
            | _ -> m.Names.Add(name.Text, entry)

        for item, stop in List.zip items ends do
            match item.Declaration with
            | Module(name, contents) ->
                attempt (fun () ->
                    let path = $"{m.Path}.{name.Text}"
                    this.CheckNested m name

                    let inner =
                        match prepared.TryGetValue name.Pos, modules.TryGetValue path with
                        | (true, inner), _ -> inner
                        | _, (true, Some _) -> fail name.Pos $"there are two modules `{path}`"
                        // A condition can have looked for the module before it was there.
                        | _ ->
                            let inner = this.New(path, m.Root, Some m)
                            // `Prepare` has made all the others.
                            conditional.Add path |> ignore
                            this.Prepare inner contents
                            inner

                    symbols.DeclareModule path (symbol ModuleSymbol name)
                    add name { Found = InModule inner; IsPrivate = item.IsPrivate }
                    spans.Add((item.Pos, stop, path))
                    this.Declare inner contents stop)
            | _ ->
                for name in declaredNames item do
                    if builtInTypes.Contains name.Text then
                        errors.Add { Pos = name.Pos; Message = $"`{name.Text}` is a built-in type" }
                    elif coreNames.Contains name.Text || builtInFunctions.Contains name.Text then
                        errors.Add
                            { Pos = name.Pos
                              Message = $"`{name.Text}` is part of the language and always in scope, so it cannot be declared again" }
                    else
                        let unique = $"{m.Path}{separator}{name.Text}"
                        // Functions can have the same name. The checker finds out which one a call means.
                        if (symbols.Global unique).IsNone then declaredSymbol item name |> Option.iter (symbols.Declare unique)
                        this.AddShape unique item name
                        add name { Found = Declared unique; IsPrivate = item.IsPrivate || isPrivateIn item name }

    member private _.AddShape unique (item: Item) (name: Name) =
        let hasArguments (f: Function) = not f.Parameters.IsEmpty

        match item.Declaration with
        | FunctionItem f -> symbols.AddShape unique (Parentheses(hasArguments f))
        | Extern(_, members) ->
            for m in members do
                match m with
                | FunctionMember(_, _, f) when f.Name = name -> symbols.AddShape unique (Parentheses(hasArguments f))
                | _ -> ()
        | _ -> ()

    /// Whether the conditions of a declaration are true.
    member private this.IsKept (m: Module) (item: Item) =
        match List.filter isOnly item.Annotations with
        | [] -> true
        | only :: others ->
            let mutable isKept = false

            attempt (fun () ->
                if not others.IsEmpty then fail others.Head.Name.Pos "`@only` is written twice. Join the conditions with `&&` or `||`"

                match only.Args, only.Conditions with
                | [], [ condition ] ->
                    match this.Compute m condition with
                    | Truth t -> isKept <- t
                    | Text _ -> fail condition.Pos "the condition of `@only` must be a bool"
                | _ -> fail only.Name.Pos "`@only` needs one condition, as in `@only(if: build.WINDOWS)`")

            isKept

    /// Computes a condition of `@only`. This happens before the names of the program are known, so only a few things are
    /// possible.
    member private this.Compute (m: Module) (e: Expr) : Constant =
        let truth (e: Expr) =
            match this.Compute m e with
            | Truth t -> t
            | Text _ -> fail e.Pos "this must be a bool"

        match e.Kind with
        | Bool b -> Truth b
        | String s -> Text s
        | Tuple [ e ] -> this.Compute m e
        | Unary(Not, e) -> Truth(not (truth e))
        | Binary(And, a, b) ->
            let a, b = truth a, truth b
            Truth(a && b)
        | Binary(Or, a, b) ->
            let a, b = truth a, truth b
            Truth(a || b)
        | Binary((Equal | NotEqual) as op, a, b) ->
            match this.Compute m a, this.Compute m b with
            | Truth a, Truth b -> Truth((a = b) = (op = Equal))
            | Text a, Text b -> Truth((a = b) = (op = Equal))
            | _ -> fail e.Pos "these values have different types"
        // The standard library gives other names to what the compiler knows about the build.
        | Name name when m.Root.Library = Some "std" && coreConstants.ContainsKey name -> coreConstants[name]
        | Name _ | Access _ ->
            match this.Constant m e with
            | owner, { Declaration = Global(Fixed, NameBinding name, _, start) } ->
                if not (computing.Add((owner.Path, name.Text))) then fail e.Pos $"the value of `{name.Text}` depends on itself"

                try
                    this.Compute owner start
                finally
                    computing.Remove((owner.Path, name.Text)) |> ignore
            | _ -> fail e.Pos "the condition of `@only` can use only constants, and this is not one"
        | Call(f, [ argument ]) when
            (match f.Kind with
             | Name _ | Access _ ->
                match this.Constant m f with
                | { Path = "std.build" }, { Declaration = FunctionItem f } -> f.Name.Text = "is_platform"
                | _ -> false
             | _ -> false)
            ->
            match this.Compute m argument with
            | Text name -> Truth(platform.Is name)
            | Truth _ -> fail argument.Pos "the name of a platform is a string"
        | _ -> fail e.Pos "the condition of `@only` can use only constants, `is_platform`, and the operators `!`, `&&`, `||`, `==`, and `!=`"

    /// The declaration that a name in a condition refers to, and its module.
    member private this.Constant (m: Module) (e: Expr) : Module * Item =
        let declares (name: string) (item: Item) = declaredNames item |> List.exists (fun n -> n.Text = name)

        /// A module with a condition is not there for other conditions, even if it is known already.
        let target (owner: Module) path names =
            let found = this.Target owner path names
            let rec isConditional (m: Module) = conditional.Contains m.Path || Option.exists isConditional m.Parent

            if isConditional found then
                let name = path |> List.map _.Text |> String.concat "."
                fail (List.last path).Pos $"there is no module `{name}`"

            found

        /// `isOwn` is for the module of the condition and the ones around it, whose ordinary imports count too.
        let rec inModule (owner: Module) isOwn (name: Name) =
            match owner.Unconditional |> List.tryFind (declares name.Text) with
            | Some item when item.IsPrivate && not (this.CanUsePrivate m.Path owner.Path) ->
                fail name.Pos $"`{name.Text}` is private to the module `{owner.Path}`"
            | Some item -> Some(owner, item)
            | None ->
                owner.Unconditional
                |> List.tryPick (fun item ->
                    match item.Declaration with
                    | Import(path, Some names, isExported) when (isExported || isOwn) && List.exists (fun (n: Name) -> n.Text = name.Text) names ->
                        let target = target owner path (Some [ name ])
                        following owner name.Text (List.last path) (fun () -> inModule target false name)
                    | _ -> None)

        let rec around (owner: Module) name =
            match inModule owner true name with
            | None -> owner.Parent |> Option.bind (fun parent -> around parent name)
            | found -> found

        let rec moduleIn (owner: Module) isOwn (name: Name) : Module option =
            owner.Unconditional
            |> List.tryPick (fun item ->
                match item.Declaration with
                | Import(path, None, isExported) when (isExported || isOwn) && (List.last path).Text = name.Text -> Some(target owner path None)
                | Import(path, Some names, isExported) when (isExported || isOwn) && List.exists (fun (n: Name) -> n.Text = name.Text) names ->
                    let target = target owner path (Some [ name ])
                    following owner name.Text (List.last path) (fun () -> moduleIn target false name)
                | _ -> None)

        let used pos (found: Module option) =
            found |> Option.iter (fun found -> symbols.UseModule pos found.Path)
            found

        let rec moduleOf (e: Expr) =
            match e.Kind with
            | Name name ->
                let rec find (owner: Module) =
                    match moduleIn owner true { Text = name; Pos = e.Pos } with
                    | None -> owner.Parent |> Option.bind find
                    | found -> found

                find m |> used e.Pos
            | Access(inner, name) -> moduleOf inner |> Option.bind (fun owner -> moduleIn owner false name) |> used name.Pos
            | _ -> None

        let found =
            match e.Kind with
            | Name name -> around m { Text = name; Pos = e.Pos }
            | Access(owner, name) -> moduleOf owner |> Option.bind (fun owner -> inModule owner false name)
            | _ -> None

        match found with
        | Some((owner, _) as found) ->
            (match e.Kind with
             | Name name -> symbols.UseGlobal e.Pos $"{owner.Path}{separator}{name}"
             | Access(_, name) -> symbols.UseGlobal name.Pos $"{owner.Path}{separator}{name.Text}"
             | _ -> ())

            found
        | None ->
            fail e.Pos "there is no such constant. The condition of `@only` can use only names whose own declarations and imports have no `@only`"

    /// Whether a file has the path of a nested module.
    member private _.HasFile (m: Module) (name: Name) =
        let isLibrary = (m.Root.Library |> Option.toList) @ [ "" ] |> List.contains m.Path
        let names = m.Path.Split '.' |> Array.toList
        let names = if m.Root.Library.IsSome then names.Tail else names

        not (filesOf (folderOf m.Root (if isLibrary then [] else names)) name.Text).IsEmpty

    member private this.CheckNested (m: Module) (name: Name) =
        if this.HasFile m name then
            fail name.Pos $"there are two modules `{m.Path}.{name.Text}`: this one and a file"

    member _.AddFile(path: string, shortPath: string, text: string) =
        let file = { Path = path; ShortPath = shortPath; Text = text; Start = nextStart }
        files.Add file

        if symbols.HasCursor then
            match text.IndexOf cursorName with
            | -1 -> ()
            | i -> symbols.CursorLine <- (file.Start + (if i = 0 then 0 else text.LastIndexOf('\n', i - 1) + 1), file.Start + i)

        nextStart <- nextStart + text.Length + 1
        let items, mistakes = Parser.parseFile file.Start text
        errors.AddRange mistakes
        file, items

    member this.LoadFile (root: Root) (names: string list) (path: string) : Module =
        let innerPath = Path.GetRelativePath(root.Folder, path).Replace('\\', '/')
        let shortPath = match shownFolder root with "" -> innerPath | folder -> $"{folder}/{innerPath}"
        let modulePath = pathOf root names

        let m = this.New(modulePath, root, None)
        let text, problem =
            try
                readFile path, None
            with Unreadable problem ->
                "", Some problem

        let file, items = this.AddFile(path, shortPath, text)
        problem |> Option.iter (fun problem -> errors.Add { Pos = file.Start; Message = $"this file cannot be read: {problem}" })
        symbols.DeclareModule modulePath (symbol ModuleSymbol { Text = modulePath.Substring(modulePath.LastIndexOf '.' + 1); Pos = file.Start })
        if root = program && not (innerPath.Contains '/') then top.Add m |> ignore
        let stop = file.Start + file.Text.Length + 1
        spans.Add((file.Start, stop, modulePath))
        this.Prepare m items
        this.Declare m items stop
        m

    /// Finds a module by its path from the root folder, and loads its file if that has not happened yet.
    member this.Find (root: Root) (names: string list) : Module option =
        let path = pathOf root names

        match modules.TryGetValue path with
        | true, found -> found
        | _ ->
            // The module can be nested in the one before it.
            if names.Length > 1 then this.Find root (List.take (names.Length - 1) names) |> ignore

            match modules.TryGetValue path with
            | true, found -> found
            | _ ->
                let folder = folderOf root (List.truncate (names.Length - 1) names)

                let files =
                    match names with
                    | [] -> filesOf folder "index"
                    | _ -> filesOf folder (List.last names)

                // It can also be nested in the `index.cat` of its library, which is not needed for a module with a file of its own.
                if files.IsEmpty && names.Length = 1 && root.Library.IsSome then this.Find root [] |> ignore

                match files with
                | [] ->
                    match modules.TryGetValue path with
                    | true, found -> found
                    | _ ->
                        modules[path] <- None
                        None
                | file :: others ->
                    let start = nextStart
                    let m = this.LoadFile root names (Path.Combine(folder, file))

                    for other in others do
                        errors.Add { Pos = start; Message = $"there are two modules `{path}`: this one and the file `{other}`" }

                    Some m

    /// The module `std.c`, which the compiler writes because it depends on the platform.
    member this.LoadCTypes() =
        let c = this.New("std.c", libraries["std"], None)
        let file, items = this.AddFile("std/c.cat", "std/c.cat", cTypes ())
        symbols.DeclareModule "std.c" (symbol ModuleSymbol { Text = "c"; Pos = file.Start })
        spans.Add((file.Start, file.Start + file.Text.Length + 1, "std.c"))
        // `char` is a built-in type, but `c.char` cannot be mistaken for it.
        c.Items <- items

        for item in items do
            for name in declaredNames item do
                declaredSymbol item name |> Option.iter (symbols.Declare $"std.c{separator}{name.Text}")
                c.Names.Add(name.Text, { Found = Declared $"std.c{separator}{name.Text}"; IsPrivate = false })

    // --- Names ---

    member private _.CanUsePrivate (user: string) (owner: string) = user = owner || user.StartsWith(owner + ".")

    member private _.LeftOut =
        let build = if coreConstants["core_is_debug"] = Truth true then "debug" else "release"
        $". `@only` leaves it out in a {build} build for the platform `{platform.Name}`"

    /// Reports a name that is missing because of `@only`.
    member private this.CheckLeftOut (m: Module) (name: string) pos =
        if leftOut.Contains((m.Path, name)) then fail pos $"there is no `{name}` here{this.LeftOut}"
        m.Parent |> Option.iter (fun parent -> this.CheckLeftOut parent name pos)

    member private _.Record pos (found: Found) =
        match found with
        | Declared unique -> symbols.UseGlobal pos unique
        | InModule m -> symbols.UseModule pos m.Path

    /// A name in a module, from another module.
    member private this.Member (user: Module) (m: Module) (name: Name) : Found =
        let found = this.FindMember user m name
        this.Record name.Pos found
        found

    member private this.FindMember (user: Module) (m: Module) (name: Name) : Found =
        if symbols.IsCursor name.Text then
            if symbols.Place <> ImportedName then symbols.Place <- MemberName
            symbols.Offer(fun () -> this.ExportsOf user m |> List.choose (fun (name, found) -> this.OfferFound name found None))

        match m.Names.TryGetValue name.Text with
        | true, entry when entry.IsPrivate && not (this.CanUsePrivate user.Path m.Path) ->
            fail name.Pos $"`{name.Text}` is private to the module `{m.Path}`"
        | true, entry -> entry.Found
        | _ ->

        match this.Exported m name.Text with
        | Some found -> found
        | None ->
            let isImported =
                m.Items
                |> List.exists (fun item ->
                    match item.Declaration with
                    | Import(_, Some names, _) -> names |> List.exists (fun n -> n.Text = name.Text)
                    | Import(path, None, _) -> (List.last path).Text = name.Text
                    | _ -> false)

            let hint =
                if isImported then ". It only imports it, so import it from the module that declares it, or write `export import` there" else ""

            let hint = if leftOut.Contains((m.Path, name.Text)) then this.LeftOut else hint
            fail name.Pos $"the module `{m.Path}` has no `{name.Text}`{hint}"

    member private this.Lookup (m: Module) name : Found option =
        match m.Names.TryGetValue name, m.Imports.TryGetValue name with
        | (true, entry), _ -> Some entry.Found
        | _, (true, found) -> Some found
        | _ -> m.Parent |> Option.bind (fun parent -> this.Lookup parent name)

    /// Finds a module by its path, or by the name under which another module exports it.
    member private this.Resolve (user: Module) (root: Root) (names: string list) : Module option =
        match this.Find root names with
        | None when names.Length > 1 || (names.Length = 1 && root.Library.IsSome) ->
            let last = names.Length - 1

            match this.Resolve user root (List.truncate last names) with
            | Some parent when not (parent.Names.ContainsKey names[last]) ->
                match this.Exported parent names[last] with
                | Some(InModule found) -> Some found
                | _ -> None
            | _ -> None
        | found -> found

    /// What a module exports under a name that it does not declare itself.
    member private this.Exported (m: Module) (name: string) : Found option =
        m.Items
        |> List.tryPick (fun item ->
            match item.Declaration with
            | Import(path, None, true) when (List.last path).Text = name -> Some(path, None)
            | Import(path, Some names, true) ->
                names |> List.tryFind (fun n -> n.Text = name) |> Option.map (fun n -> path, Some n)
            | _ -> None)
        |> Option.map (fun (path, wanted) ->
            following m name (List.last path) (fun () ->
                match wanted with
                | None -> InModule(this.Target m path None)
                | Some wanted -> this.Member m (this.Target m path (Some [ wanted ])) wanted))

    member private this.Target (m: Module) (path: Name list) (names: Name list option) : Module =
        let first = path.Head
        let last = List.last path

        let root, rest =
            match (importable m.Root).TryFind first.Text with
            // Inside a library, paths start at its own folder. Only a program cannot have a module with the name of a library.
            | Some library when not ((m.Root.Library.IsSome || isBundled library) && hasModule m.Root first.Text) ->
                library, path.Tail
            | _ -> m.Root, path

        let all = rest |> List.map _.Text
        let name = path |> List.map _.Text |> String.concat "."

        match this.Resolve m root all with
        | Some found ->
            // `std` and `std.terminal` in the path `std.terminal` are modules as well.
            for i in 1 .. path.Length - 1 do
                symbols.UseModule path[i - 1].Pos (pathOf root (List.truncate (i - path.Length + rest.Length) all))

            symbols.UseModule last.Pos found.Path
            found
        | None ->
            let folder = folderOf root (List.truncate (all.Length - 1) all)
            let isFolder = Directory.Exists(folderOf root all)

            /// A file or a folder that contains the module on another platform.
            let other =
                if all.IsEmpty then None
                else entries folder |> Seq.tryFind (fun file -> file.StartsWith(List.last all + ".") && file <> List.last all + ".cat")

            let hint =
                match List.rev path with
                | _ when other.IsSome && not isFolder -> $" for the platform `{platform.Name}`, only `{other.Value}`"
                | _ when isFolder -> $". The folder `{name}` has no file `index.cat`, so only the modules in it can be imported"
                | item :: (_ :: _ as before) when names.IsNone ->
                    let before = List.rev before

                    match this.Find root (before |> List.map _.Text |> List.skip (path.Length - rest.Length)) with
                    | Some parent when parent.Names.ContainsKey item.Text ->
                        let written = before |> List.map _.Text |> String.concat "."
                        $". Write `import {written}.{{{item.Text}}}` to import a name from a module"
                    | _ -> ""
                | _ when root = m.Root && libraries.ContainsKey first.Text ->
                    let user = match m.Root.Library with Some library -> $"the library `{library}`" | None -> "the program"
                    $". There is a library `{first.Text}`, but {user} does not list it"
                | _ -> ""

            fail last.Pos $"there is no module `{name}`{hint}"

    // --- What fits at the cursor ---

    member private _.OfferFound name (found: Found) import : Offer option =
        match found with
        | Declared unique -> symbols.OfferOf(unique, import)
        | InModule m -> symbols.Module m.Path |> Option.map (fun s -> { offer { s with Name = name } Plain with Import = import })

    /// The names in a module that another one can import.
    member private this.ExportsOf (user: Module) (m: Module) : (string * Found) list =
        let own =
            [ for entry in m.Names do
                  if not entry.Value.IsPrivate || this.CanUsePrivate user.Path m.Path then entry.Key, entry.Value.Found ]

        let others =
            m.Items
            |> List.collect (fun item ->
                match item.Declaration with
                | Import(path, None, true) -> [ (List.last path).Text ]
                | Import(_, Some names, true) -> names |> List.map _.Text
                | _ -> [])
            |> List.choose (fun name ->
                try
                    this.Exported m name |> Option.map (fun found -> name, found)
                with Failed _ ->
                    None)

        // The functions in C that a library is made of are only declared for itself.
        own @ others |> List.distinctBy fst |> List.filter (fun (name, _) -> m = user || not (name.StartsWith "cat_"))

    /// The names that a module can use as they are.
    member private this.VisibleNames(m: Module) : (string * Found) list =
        let own = [ for entry in m.Names do entry.Key, entry.Value.Found
                    for entry in m.Imports do entry.Key, entry.Value ]

        own @ (m.Parent |> Option.map this.VisibleNames |> Option.defaultValue []) |> List.distinctBy fst

    /// The names that a module could import, with their import. Each one comes from the shortest path to it.
    member private this.ImportableNames(user: Module) =
        let found = ResizeArray<string * Found * (string * string option)>()
        let seen = HashSet<string * string>()

        let rec addModule path (m: Module) =
            if m <> user && seen.Add(path, m.Path) then
                for name, exported in this.ExportsOf user m do
                    match exported with
                    | Declared _ -> found.Add(name, exported, (path, Some name))
                    | InModule inner ->
                        found.Add(name, exported, ($"{path}.{name}", None))
                        addModule $"{path}.{name}" inner

        /// `name` is the one of a library in an import. Inside a library, paths start at its own folder.
        let addAll (root: Root) (name: string option) =
            for m in loaded.ToArray() do
                if m.Root = root && m.Parent.IsNone && m <> user then
                    let rest = match root.Library with Some own -> m.Path.Substring(min m.Path.Length (own.Length + 1)) | None -> m.Path
                    let path = match name with Some name when rest = "" -> name | Some name -> $"{name}.{rest}" | None -> rest

                    if path <> "" then
                        found.Add(path.Substring(path.LastIndexOf '.' + 1), InModule m, (path, None))
                        addModule path m

        for KeyValue(name, root) in importable user.Root do
            if root <> user.Root then
                match modules.TryGetValue root.Library.Value with
                // The other modules of a library with an index are its own business.
                | true, Some index -> addModule name index
                | _ -> addAll root (Some name)

        addAll user.Root None
        let target found = match found with Declared unique -> unique | InModule m -> m.Path

        Seq.toList found
        |> List.groupBy (fun (name, found, _) -> name, target found)
        |> List.map (fun (_, same) -> same |> List.minBy (fun (_, _, (path, _)) -> (path.Split '.').Length, path))

    /// Loads everything that could be imported.
    member this.LoadImportable() =
        for root in libraries.Values do
            attempt (fun () -> if (this.Find root []).IsNone then this.LoadFolder root [])

    member private this.OfferNames (env: Env) place isValueWanted =
        symbols.Place <- place

        symbols.Offer(fun () ->
            let isWanted (o: Offer) =
                match o.Symbol.Kind with
                | StructSymbol | EnumSymbol | InterfaceSymbol | AliasSymbol | ModuleSymbol -> true
                | _ -> isValueWanted o.Symbol

            let visible = this.VisibleNames env.Module
            let names = visible |> List.map fst |> set
            let isNew (name: string) = not (names.Contains name || coreNames.Contains name || builtInTypes.Contains name || builtInFunctions.Contains name)
            let typeParam name = offer (symbol TypeParameterSymbol { Text = name; Pos = nowhere }) Plain

            [ yield! env.TypeParams |> Seq.map typeParam
              yield! visible |> List.choose (fun (name, found) -> this.OfferFound name found None)
              yield! coreNames |> Seq.filter (fun name -> not (name.StartsWith "core_")) |> Seq.choose (fun name -> symbols.OfferOf(name, None))
              yield! this.ImportableNames env.Module
                     |> List.filter (fun (name, _, _) -> isNew name)
                     |> List.choose (fun (name, found, import) -> this.OfferFound name found (Some import)) ]
            |> List.filter (fun o -> o.Symbol.Kind = TypeParameterSymbol || isWanted o))

    /// The modules after `import`, or after the start of a path.
    member private this.OfferModules (m: Module) (before: Name list) =
        symbols.Place <- ImportedName

        symbols.Offer(fun () ->
            let written = before |> List.map (fun name -> name.Text + ".") |> String.concat ""

            this.ImportableNames m
            |> List.choose (fun (_, found, (path, name)) ->
                if name.IsNone && path.StartsWith written && path.Length > written.Length then
                    let rest = path.Substring written.Length
                    // A folder does not have to be a module itself.
                    if rest.Contains '.' then
                        Some(offer { symbol ModuleSymbol { Text = rest.Substring(0, rest.IndexOf '.'); Pos = nowhere } with Type = lazy (written + rest.Substring(0, rest.IndexOf '.')) } Plain)
                    else this.OfferFound rest found None
                else None)
            |> List.append (
                if before.IsEmpty then
                    [ for KeyValue(name, root) in importable m.Root do
                          if m.Root <> root then
                              offer { symbol ModuleSymbol { Text = name; Pos = nowhere } with Type = lazy name } Plain ]
                else [])
            // The offers of a module itself come before the ones of its folder.
            |> List.sortBy (fun o -> o.Symbol.Pos = nowhere))

    member private this.Import (m: Module) (path: Name list) (names: Name list option) isExported =
        let last = List.last path

        path
        |> List.tryFindIndex (fun name -> symbols.IsCursor name.Text)
        |> Option.iter (fun i -> this.OfferModules m (List.truncate i path))

        if names |> Option.exists (List.exists (fun name -> symbols.IsCursor name.Text)) then symbols.Place <- ImportedName
        let target = this.Target m path names

        // A private module cannot be imported from outside.
        let rec checkPrivate (inner: Module) =
            match inner.Parent with
            | Some parent ->
                // There is no entry if another declaration has the same name, which is a mistake of its own.
                parent.Names
                |> Seq.tryFind (fun e -> match e.Value.Found with InModule other -> other = inner | _ -> false)
                |> Option.iter (fun entry ->
                    if entry.Value.IsPrivate && not (this.CanUsePrivate m.Path parent.Path) then
                        fail last.Pos $"`{entry.Key}` is private to the module `{parent.Path}`")

                checkPrivate parent
            | None -> ()

        checkPrivate target
        m.Uses.Add target.Path |> ignore

        if isExported then
            m.Exports.Add target.Path |> ignore

            // Otherwise the same path would mean two modules.
            if names.IsNone && m.Parent.IsNone then
                let own = if m.Root.Library.IsSome then List.tail (List.ofArray (m.Path.Split '.')) else List.ofArray (m.Path.Split '.')

                match this.Find m.Root (own @ [ last.Text ]) with
                | Some other when other <> target ->
                    fail last.Pos $"there are two modules `{m.Path}.{last.Text}`: this one and a file"
                | _ -> ()

        let add (name: Name) found =
            if m.Names.ContainsKey name.Text then
                fail name.Pos $"`{name.Text}` is already declared in this module"

            let isSame (other: Found) =
                match other, found with
                | Declared a, Declared b -> a = b
                | InModule a, InModule b -> a.Path = b.Path
                | _ -> false

            // Two paths can lead to the same declaration, because modules can export it.
            if not (m.Imports.TryAdd(name.Text, found)) && not (isSame m.Imports[name.Text]) then
                fail name.Pos $"`{name.Text}` is already imported"

        match names with
        | None -> add last (InModule target)
        | Some names ->
            for name in names do
                attempt (fun () ->
                    let found = this.Member m target name

                    match target.Names.TryGetValue name.Text with
                    | true, entry when isExported && entry.IsPrivate -> fail name.Pos $"`{name.Text}` is private, so it cannot be exported"
                    | _ ->
                        (match found with Declared unique -> symbols.Import name.Pos unique isExported | InModule _ -> ())
                        add name found)

    /// Imports can load more modules, so this also goes through the ones that it adds.
    member this.ImportAll() =
        let mutable next = 0

        while next < loaded.Count do
            let m = loaded[next]

            for item in m.Items do
                match item.Declaration with
                | Import(path, _, true) when item.IsPrivate -> errors.Add { Pos = item.Pos; Message = "an import cannot be both private and exported" }
                | Import(path, names, isExported) -> attempt (fun () -> this.Import m path names isExported)
                | _ -> ()

            next <- next + 1

    // --- Replacing names ---

    /// The start of a path that leads to a declaration, and the names after it.
    member private this.Path (env: Env) isHidden (names: Name list) : Name list =
        let rec follow (found: Found) (at: Name) rest =
            match found, rest with
            | Declared unique, _ ->
                symbols.Move names.Head.Pos at.Pos
                { at with Text = unique } :: rest
            | InModule m, next :: rest -> follow (this.Member env.Module m next) next rest
            | InModule m, [] -> fail at.Pos $"`{m.Path}` is a module"

        match names with
        | first :: _ when symbols.IsCursor first.Text ->
            this.OfferNames env TypeName (fun _ -> false)
            names
        | first :: rest when not (isHidden first.Text) ->
            match this.Lookup env.Module first.Text with
            | Some found ->
                this.Record first.Pos found
                follow found first rest
            | None ->
                this.CheckLeftOut env.Module first.Text first.Pos

                if List.contains first.Text stdNames then
                    fail first.Pos $"`{first.Text}` is not in scope. Add `import std.{{{first.Text}}}`"

                names
        | _ -> names

    member private this.PathPart env (part: PathPart) = { part with Args = List.map (this.TypeArg env) part.Args }

    member private this.TypeArg env (arg: TypeArg) : TypeArg =
        { Member = Option.map (this.PathPart env) arg.Member; Type = this.Type env arg.Type }

    member private this.Type (env: Env) (t: TypeExpr) : TypeExpr =
        let inside = this.Type env

        let kind =
            match t.Kind with
            | PathType parts ->
                let names = parts |> List.map _.Part |> this.Path env env.TypeParams.Contains
                let modules, rest = parts |> List.splitAt (parts.Length - names.Length)

                match modules |> List.tryFind (fun part -> part.HasArgs) with
                | Some part -> fail part.Part.Pos $"`{part.Part.Text}` is a module, so it has no type arguments"
                | None -> PathType(List.map2 (fun name part -> this.PathPart env { part with Part = name }) names rest)
            | SelfType parts -> SelfType(List.map (this.PathPart env) parts)
            | PointerType t -> PointerType(inside t)
            | ConstType t -> ConstType(inside t)
            | DynType t -> DynType(inside t)
            | OptionType t -> OptionType(inside t)
            | SliceType t -> SliceType(inside t)
            | ArrayType(length, t) -> ArrayType(this.Expr env length, inside t)
            | TupleType parts -> TupleType(List.map inside parts)
            | FunctionType(abi, parameters, result) -> FunctionType(abi, List.map inside parameters, Option.map inside result)
            | JoinType types -> JoinType(List.map inside types)
            | ExpansionType t -> ExpansionType(inside t)

        { t with Kind = kind }

    /// An expression that can be the path of a module.
    member private this.ModuleOrExpr (env: Env) (e: Expr) : Choice<Module, Expr> =
        let expr found (e: Expr) =
            match found with
            | InModule m -> Choice1Of2 m
            | Declared unique -> Choice2Of2 { e with Kind = Name unique }

        match e.Kind with
        | Name name when symbols.IsCursor name ->
            this.OfferNames env Expression (fun _ -> true)
            // The checker knows their types, unless it does not get here.
            symbols.Offer(fun () ->
                [ for name in env.Locals - env.Unusable do offer (symbol VariableSymbol { Text = name; Pos = nowhere }) Plain ])

            Choice2Of2 e
        | Name name when not (env.Locals.Contains name || env.TypeParams.Contains name) ->
            match this.Lookup env.Module name with
            | Some found ->
                this.Record e.Pos found
                expr found e
            | None ->
                this.CheckLeftOut env.Module name e.Pos

                if List.contains name stdNames then
                    let mistake = $"`{name}` is not in scope. Add `import std.{{{name}}}`"
                    // The cursor can still be in an argument.
                    if symbols.HasCursor then errors.Add { Pos = e.Pos; Message = mistake } else fail e.Pos mistake

                Choice2Of2 e
        | Access(inner, name) ->
            match this.ModuleOrExpr env inner with
            | Choice1Of2 m ->
                let found = this.Member env.Module m name
                (match found with Declared _ -> symbols.Move e.Pos name.Pos | InModule _ -> ())
                expr found e
            | Choice2Of2 inner -> Choice2Of2 { e with Kind = Access(inner, name) }
        | Name _ -> Choice2Of2 e
        | _ -> Choice2Of2(this.Expr env e)

    member private this.Fields env (fields: (Name * Expr option) list) =
        fields
        |> List.map (fun (name, value) ->
            match value with
            | Some value -> name, Some(this.Expr env value)
            // `Bag { items }` can also use a global variable.
            | None when env.Locals.Contains name.Text || symbols.IsCursor name.Text -> name, None
            | None -> name, Some(this.Expr env { Kind = Name name.Text; Pos = name.Pos }))

    member private this.Expr (env: Env) (e: Expr) : Expr =
        let inside = this.Expr env
        let bind names = { env with Locals = Set.union env.Locals (set names); Unusable = env.Unusable - set names }

        let kind =
            match e.Kind with
            | Int _ | Float _ | String _ | CString _ | Utf16String _ | Char _ | Bool _ | Uninit | SelfValue | SelfTypeValue | Variant _
            | Break _ | Continue _ | Elided -> e.Kind
            | Name _ | Access _ ->
                match this.ModuleOrExpr env e with
                | Choice1Of2 m -> fail e.Pos $"`{m.Path}` is a module, not a value"
                | Choice2Of2 e -> e.Kind
            | FString parts ->
                parts
                |> List.map (function
                    | Hole(e, format) -> Hole(inside e, format)
                    | text -> text)
                |> FString
            | Tuple parts -> Tuple(List.map inside parts)
            | Array values -> Array(List.map inside values)
            | Expansion e -> Expansion(inside e)
            | Unary(Const, e) -> Unary(Const, this.Expr { env with Unusable = env.Locals } e)
            | Unary(op, e) -> Unary(op, inside e)
            | Binary(op, a, b) -> Binary(op, inside a, inside b)
            | Range(start, stop, inclusive) -> Range(Option.map inside start, Option.map inside stop, inclusive)
            | Fallback(a, b) -> Fallback(inside a, inside b)
            | Cast(e, t, isChecked) -> Cast(inside e, this.Type env t, isChecked)
            | TupleAccess(e, i) -> TupleAccess(inside e, i)
            | TypeArgs(e, args) -> TypeArgs(inside e, List.map (this.TypeArg env) args)
            | StructValue(owner, fields) -> StructValue(inside owner, this.Fields env fields)
            | Call(f, args) -> Call(inside f, List.map inside args)
            | Index(e, index) -> Index(inside e, inside index)
            | Propagate e -> Propagate(inside e)
            | Force e -> Force(inside e)
            | If(condition, block, otherwise) ->
                let condition, names = this.Condition env condition
                If(condition, this.Block (bind names) block, Option.map inside otherwise)
            | Match(e, arms) ->
                let arms =
                    arms
                    |> List.map (fun arm ->
                        // The names of a pattern do not hide a constant in the pattern itself.
                        let pattern = Option.map (this.Pattern env) arm.Pattern
                        let env = bind (pattern |> Option.map namesIn |> Option.defaultValue [])

                        { arm with
                            Pattern = pattern
                            Guard = Option.map (this.Expr env) arm.Guard
                            Body = this.Expr env arm.Body })

                Match(inside e, arms)
            | While(label, condition, block) ->
                let condition, names = this.Condition env condition
                While(label, condition, this.Block (bind names) block)
            | For(label, byRef, binding, sequence, block) ->
                For(label, byRef, this.Binding env binding, inside sequence, this.Block (bind (namesOf binding)) block)
            | BlockValue block -> BlockValue(this.Block env block)
            | Unchecked block -> Unchecked(this.Block env block)
            | Return e -> Return(Option.map inside e)
            | Closure(captures, parameters, body) ->
                let names = parameters |> List.collect (fst >> namesOf)
                let parameters = parameters |> List.map (fun (b, t) -> this.Binding env b, Option.map (this.Type env) t)
                Closure(List.map (this.Capture env) captures, parameters, this.Expr (bind names) body)

        { e with Kind = kind }

    /// A closure can only list local variables, but the checker has more to say about a `global thread var`.
    member private this.Capture (env: Env) (name: Name) : Name =
        if env.Locals.Contains name.Text then name
        else
            match this.Lookup env.Module name.Text with
            | Some(Declared unique as found) when (match symbols.Global unique with Some s -> s.IsThread | None -> false) ->
                this.Record name.Pos found
                { name with Text = unique }
            | _ -> name

    member private this.Condition env condition =
        match condition with
        | Test e -> Test(this.Expr env e), []
        | LetTest(pattern, e) ->
            let pattern =
                match pattern.Kind with
                // `if let target = target` unwraps an option, even if there is a global variable `target`.
                | NamePattern(byRef, name, t) -> { pattern with Kind = this.NewName env byRef name t }
                | _ -> this.Pattern env pattern

            LetTest(pattern, this.Expr env e), namesIn pattern

    /// A name in a pattern that is a new variable.
    member private this.NewName env byRef name t =
        this.OfferInPattern env name
        NamePattern(byRef, name, Option.map (this.Type env) t)

    /// A name at the cursor can become the one of a type or of a constant.
    member private this.OfferInPattern env (name: Name) =
        if symbols.IsCursor name.Text then
            this.OfferNames env TypeName (fun s -> s.Kind = VariableSymbol && not s.CanChange && not (env.Locals.Contains s.Name))

    /// The global variable that a name without a `.` in a pattern refers to. Other declarations do not count.
    member private this.GlobalInPattern (env: Env) (name: Name) hint : Name option =
        /// Whether the name would refer to something that `@only` leaves out.
        let rec isLeftOut (m: Module) =
            leftOutValues.Contains((m.Path, name.Text))
            || not (m.Names.ContainsKey name.Text || m.Imports.ContainsKey name.Text) && Option.exists isLeftOut m.Parent

        if name.Text = "_" || env.Locals.Contains name.Text || env.TypeParams.Contains name.Text then
            None
        else
            match this.Lookup env.Module name.Text with
            | Some(Declared unique as found) when (match symbols.Global unique with Some s -> s.Kind = VariableSymbol | None -> false) ->
                this.Record name.Pos found
                Some { name with Text = unique }
            | _ when isLeftOut env.Module ->
                fail name.Pos $"there is no `{name.Text}` here{this.LeftOut}{hint}"
            | _ -> None

    member private this.Pattern env (p: Pattern) : Pattern =
        let inside = this.Pattern env

        let payload =
            Option.map (function
                | Positional parts -> Positional(List.map inside parts)
                | Fields fields -> Fields(fields |> List.map (fun (name, p) -> name, Option.map inside p)))

        let kind =
            match p.Kind with
            | LiteralPattern e -> LiteralPattern(this.Expr env e)
            | RangePattern(first, last, inclusive) ->
                let rangeEnd (p: Pattern) =
                    match p.Kind with
                    | NamePattern(_, name, _) when not (symbols.IsCursor name.Text) ->
                        match this.GlobalInPattern env name "" with
                        | Some name -> { p with Kind = ConstantPattern name }
                        | None -> fail name.Pos $"an end of a range must be a literal or a constant, and `{name.Text}` is not a constant"
                    | _ -> inside p

                RangePattern(rangeEnd first, rangeEnd last, inclusive)
            | TuplePattern parts -> TuplePattern(List.map inside parts)
            | ShortVariantPattern(name, p) -> ShortVariantPattern(name, payload p)
            | PathPattern(names, p) -> PathPattern(this.Path env env.TypeParams.Contains names, payload p)
            | NamePattern(false, name, None) ->
                match this.GlobalInPattern env name ". Use another name to declare a variable" with
                | Some name -> ConstantPattern name
                | None -> this.NewName env false name None
            | NamePattern(byRef, name, t) -> this.NewName env byRef name t
            | ConstantPattern _ -> p.Kind
            | EitherPattern parts -> EitherPattern(List.map inside parts)

        { p with Kind = kind }

    member private this.Binding env binding =
        match binding with
        | NameBinding _ | PackBinding _ -> binding
        | TupleBinding parts -> TupleBinding(List.map (this.Binding env) parts)
        | StructBinding(path, fields) ->
            let fields = fields |> List.map (fun (name, inner) -> name, Option.map (this.Binding env) inner)
            StructBinding(this.Path env env.TypeParams.Contains path, fields)

    member private this.Block (env: Env) (block: Block) : Block =
        let functions =
            block.Statements |> List.choose (fun s -> match s.Kind with LocalFunction(_, f) -> Some f.Name.Text | _ -> None)

        let mutable env = { env with Locals = Set.union env.Locals (set functions); Unusable = env.Unusable - set functions }

        let statements =
            [ for s in block.Statements do
                  // A mistake in one statement does not hide the ones in the others.
                  let mutable result = s
                  attempt (fun () -> result <- this.Statement env s)

                  match s.Kind with
                  | Local(_, binding, _, _) -> env <- { env with Locals = Set.union env.Locals (set (namesOf binding)); Unusable = env.Unusable - set (namesOf binding) }
                  | _ -> ()

                  result ]

        { block with Statements = statements }

    member private this.Statement env (s: Statement) : Statement =
        let kind =
            match s.Kind with
            | Local(isVar, binding, t, e) ->
                Local(isVar, this.Binding env binding, Option.map (this.Type env) t, this.Expr env e)
            | LocalFunction(annotations, f) -> LocalFunction(annotations, this.Function env f)
            | Defer(onlyOnError, s) -> Defer(onlyOnError, this.Statement env s)
            | Assign(target, op, e) -> Assign(this.Expr env target, op, this.Expr env e)
            | ExprStatement e -> ExprStatement(this.Expr env e)

        { s with Kind = kind }

    member private _.Inside (env: Env) (typeParams: TypeParam list) =
        { env with TypeParams = Set.union env.TypeParams (typeParams |> List.map _.Name.Text |> set) }

    member private this.TypeParams (env: Env) (typeParams: TypeParam list) =
        let env = this.Inside env typeParams
        env, typeParams |> List.map (fun p -> ({ p with Requires = List.map (this.Type env) p.Requires }: TypeParam))

    member private this.Function (outer: Env) (f: Function) : Function =
        let env, typeParams = this.TypeParams outer f.TypeParams

        let names =
            f.Parameters
            |> List.choose (function
                | Parameter(name, _, _, _) | SelfParameter(name, _) -> Some name.Text
                | Ellipsis -> None)

        // A default value can use the parameters before it. Like the body, it cannot use the variables around a local function.
        let parameter (locals: Set<string>) p =
            match p with
            | Ellipsis -> Ellipsis, locals
            | SelfParameter(name, t) -> SelfParameter(name, Option.map (this.Type env) t), locals.Add name.Text
            | Parameter(name, isParams, t, value) ->
                Parameter(name, isParams, this.Type env t, Option.map (this.Expr { env with Locals = locals }) value), locals.Add name.Text

        let parameters = f.Parameters |> List.mapFold parameter env.Locals |> fst

        { f with
            TypeParams = typeParams
            Parameters = parameters
            Result = Option.map (this.Type env) f.Result
            // A local function cannot use the variables around it, and the checker explains that.
            Body = f.Body |> Option.map (this.Block { env with Locals = Set.union env.Locals (set names) }) }

    member private this.Members env members =
        members
        |> List.map (fun m ->
            // A mistake in one member does not hide the ones in the others.
            let mutable result = m

            attempt (fun () ->
                result <-
                    match m with
                    | FunctionMember(annotations, isPrivate, f) -> FunctionMember(annotations, isPrivate, this.Function env f)
                    | TypeMember(name, typeParams, required, t) ->
                        let env, typeParams = this.TypeParams env typeParams
                        TypeMember(name, typeParams, List.map (this.Type env) required, Option.map (this.Type env) t))

            result)

    member private this.FieldList env (fields: Field list) =
        fields
        |> List.map (fun f -> { f with Type = this.Type env f.Type; Default = Option.map (this.Expr env) f.Default }: Field)

    member private this.Item (m: Module) (item: Item) : Item =
        let env = { Module = m; TypeParams = Set.empty; Locals = Set.empty; Unusable = Set.empty }
        let unique (name: Name) = { name with Text = $"{m.Path}{separator}{name.Text}" }

        let declaration =
            match item.Declaration with
            | FunctionItem f -> FunctionItem { this.Function env f with Name = unique f.Name }
            | Struct(name, typeParams, fields, isOwned) ->
                let env, typeParams = this.TypeParams env typeParams
                Struct(unique name, typeParams, this.FieldList env fields, isOwned)
            | Enum(name, typeParams, numbers, variants) ->
                let env, typeParams = this.TypeParams env typeParams

                let variants =
                    variants
                    |> List.map (fun v ->
                        let payload =
                            match v.Payload with
                            | NoPayload -> NoPayload
                            | TuplePayload types -> TuplePayload(List.map (this.Type env) types)
                            | StructPayload fields -> StructPayload(this.FieldList env fields)

                        { v with Payload = payload; Number = Option.map (this.Expr env) v.Number })

                Enum(unique name, typeParams, Option.map (this.Type env) numbers, variants)
            | Bits(name, integer, fields) ->
                let list, positions = List.unzip fields
                Bits(unique name, this.Type env integer, List.zip (this.FieldList env list) (List.map (this.Expr env) positions))
            | TypeAlias(name, typeParams, t) ->
                let env, typeParams = this.TypeParams env typeParams
                TypeAlias(unique name, typeParams, this.Type env t)
            // The members come first, so that a mistake before the braces does not hide the ones inside.
            | Interface(name, typeParams, requires, members) ->
                let members = this.Members (this.Inside env typeParams) members
                let env, typeParams = this.TypeParams env typeParams
                Interface(unique name, typeParams, List.map (this.Type env) requires, members)
            | Implement(typeParams, name, target, body) ->
                let body =
                    match body with
                    | Members members -> Members(this.Members (this.Inside env typeParams) members)
                    | _ -> body

                let env, typeParams = this.TypeParams env typeParams
                Implement(typeParams, Option.map (this.Type env) name, this.Type env target, body)
            | ExternUnion(name, fields) -> ExternUnion(unique name, this.FieldList env fields)
            | Extern(abi, members) ->
                let members =
                    this.Members env members
                    |> List.map (function
                        | FunctionMember(annotations, isPrivate, f) ->
                            FunctionMember(annotations, isPrivate, { f with Name = unique f.Name })
                        | other -> other)

                Extern(abi, members)
            | Global(kind, binding, t, e) ->
                let rec rename binding =
                    match binding with
                    | NameBinding { Text = "_" } -> binding
                    | NameBinding name -> NameBinding(unique name)
                    | PackBinding name -> PackBinding(unique name)
                    | TupleBinding parts -> TupleBinding(List.map rename parts)
                    | StructBinding(path, fields) ->
                        let field (name, inner) = name, Some(rename (Option.defaultValue (NameBinding name) inner))
                        StructBinding(path, List.map field fields)

                let binding = match binding with NameBinding name -> NameBinding(unique name) | _ -> rename (this.Binding env binding)
                Global(kind, binding, Option.map (this.Type env) t, this.Expr env e)
            | Import _ | Module _ | ElidedItem -> item.Declaration

        let annotations =
            item.Annotations |> List.map (fun a -> { a with Conditions = List.map (this.Expr env) a.Conditions })

        { item with Annotations = annotations; Declaration = declaration }

    member this.Items() =
        [ for m in loaded do
              for item in m.Items do
                  match item.Declaration with
                  | Import _ -> ()
                  | _ ->
                      let mutable result = None
                      attempt (fun () -> result <- Some(this.Item m item))
                      yield! Option.toList result ]

    // --- The whole program ---

    /// Loads every module in a folder.
    member this.LoadFolder (root: Root) (names: string list) =
        let folder = folderOf root names
        let modulesOf (paths: string seq) = paths |> Seq.choose (moduleName platform) |> Seq.distinct |> Seq.sort

        for name in inFolder folder (fun folder -> Directory.GetFiles(folder, "*.cat")) |> Seq.map Path.GetFileNameWithoutExtension |> modulesOf do
            attempt (fun () -> this.Find root (if name = "index" then names else names @ [ name ]) |> ignore)

        /// A library can be in a folder of the program, but it is not a part of it.
        let isLibrary path = libraries.Values |> Seq.exists (fun l -> Path.GetFullPath l.Folder = Path.GetFullPath path)

        for name in inFolder folder Directory.GetDirectories |> Seq.filter (isLibrary >> not) |> Seq.map Path.GetFileName |> modulesOf do
            this.LoadFolder root (names @ [ name ])

    member _.CheckLibraries() =
        for KeyValue(name, root) in importable program do
            if not (isBundled root) && not (filesOf program.Folder name).IsEmpty then
                errors.Add { Pos = 0; Message = $"there are two modules `{name}`: a library and a file of the program" }

    member _.Main() =
        let mains =
            [ for m in loaded do
                  if top.Contains m then
                      for item in m.Items do
                          match item.Declaration with
                          | FunctionItem f when f.Name.Text = "main" -> m.Path, f.Name.Pos
                          | _ -> () ]

        match List.distinctBy fst mains with
        | (_, _) :: (_, pos) :: _ ->
            errors.Add { Pos = pos; Message = "a program has one `main`, but another module has one too" }
            None
        | [ path, _ ] -> Some $"{path}{separator}main"
        | [] -> None

    /// The tests of the program, and of one of the libraries.
    member _.Tests(library: string option) =
        [ for m in loaded do
              if m.Root = program || (library.IsSome && m.Root.Library = library) then
                  for item in m.Items do
                      match item.Declaration with
                      | FunctionItem f when List.exists isTest item.Annotations -> { f.Name with Text = $"{m.Path}{separator}{f.Name.Text}" }
                      | _ -> () ]

    member _.Errors = errors
    member _.Files = List.ofSeq files

    member this.Scopes : Scopes =
        let spans = spans.ToArray()
        let visible = Dictionary<string, Set<string>>()

        let rec find path =
            match visible.TryGetValue path with
            | true, found -> found
            | _ ->
                let found =
                    match modules.TryGetValue path with
                    | true, Some m ->
                        let around = match m.Parent with Some parent -> find parent.Path | None -> Set.empty
                        let seen = HashSet<string>()

                        // An export also passes on the methods of the module that it names.
                        let rec add path =
                            if seen.Add path then
                                match modules.TryGetValue path with
                                | true, Some used -> Seq.iter add used.Exports
                                | _ -> ()

                        Seq.iter add m.Uses
                        Set.union around (set seen) |> Set.add path
                    | _ -> Set.empty

                visible[path] <- found
                found

        { ModuleAt =
            fun pos ->
                match spans |> Array.tryFindBack (fun (start, stop, _) -> start <= pos && pos < stop) with
                | Some(_, _, path) -> path
                | None -> ""
          Visible = find
          Around =
            fun path ->
                match modules.TryGetValue path with
                | true, Some m -> List.unfold (Option.map (fun (m: Module) -> m.Path, m.Parent)) (Some m)
                | _ -> []
          CanUsePrivate = this.CanUsePrivate
          Knows =
            fun path unique ->
                match modules.TryGetValue path with
                | true, Some m -> this.VisibleNames m |> List.exists (fun (_, found) -> match found with Declared other -> other = unique | InModule _ -> false)
                | _ -> false }

/// What `loadAll` loads. A program that starts with a file consists of that file and of the modules that it imports.
type Target =
    | ProgramAt of path: string
    /// All the modules of the library in a folder, which has the name of the folder.
    | LibraryAt of folder: string
    /// A program of the tests in a file or a folder, and of the ones in all modules of a library.
    | TestsAt of path: string * library: string option

/// Gives a library another name if the program has a module with this name, and imports the library under another one or not
/// at all. Otherwise their modules would have the same paths. If the program imports both under one name, that is a mistake,
/// which `CheckLibraries` finds.
let private separate (folder: string) (given: Libraries) : Libraries =
    match given.OfProgram with
    | None -> given
    | Some ofProgram ->
        let modules =
            if Directory.Exists folder then
                try
                    Directory.GetFileSystemEntries folder |> Seq.map (fun path -> (Path.GetFileName path).Split('.')[0]) |> set
                with Unreadable _ ->
                    // The loader reports it.
                    Set.empty
            else
                Set.empty

        let names = given.All |> List.map _.Name |> set

        let renamed =
            names
            |> Set.filter (fun name -> modules.Contains name && ofProgram.TryFind name <> Some name)
            |> Seq.map (fun name ->
                name, Seq.initInfinite (fun i -> $"{name}_{i + 2}") |> Seq.find (fun other -> not (names.Contains other || modules.Contains other)))
            |> Map.ofSeq

        let rename name = renamed.TryFind name |> Option.defaultValue name

        { given with
            All = given.All |> List.map (fun l -> { l with Name = rename l.Name; Imports = l.Imports |> Option.map (Map.map (fun _ -> rename)) })
            OfProgram = Some(ofProgram |> Map.map (fun _ -> rename)) }

/// Loads a program or a library, as far as that is possible, and gives its mistakes.
let loadAll (symbols: Recorder) (coreItems: Item list) (platform: Platform) (target: Target) (given: Libraries) (readFile: string -> string) =
    let path = match target with ProgramAt path | LibraryAt path | TestsAt(path, _) -> path
    let isFolder = Directory.Exists path
    // A package without tests of its own does not have the folder for them.
    let isMissing = match target with TestsAt _ -> not isFolder && not (File.Exists path) | _ -> false
    let folder = if isFolder || isMissing then path else Path.GetDirectoryName(Path.GetFullPath path)
    let own = match target with ProgramAt _ | TestsAt _ -> None | LibraryAt _ -> Some(Path.GetFileName(Path.TrimEndingDirectorySeparator folder))
    let program = { Folder = folder; Library = own }
    let given = if own.IsNone then separate folder given else given
    let libraries = (own |> Option.map (fun name -> name, folder) |> Option.toList) @ (given.All |> List.map (fun l -> l.Name, l.Folder))

    for item in coreItems do
        for name in declaredNames item do
            declaredSymbol item name |> Option.iter (symbols.Declare name.Text)

    let coreNames = coreItems |> List.collect declaredNames |> List.map _.Text |> set

    let coreConstants =
        coreItems
        |> List.choose (fun item ->
            match item.Declaration with
            | Global(Fixed, NameBinding name, _, { Kind = Bool b }) -> Some(name.Text, Truth b)
            | Global(Fixed, NameBinding name, _, { Kind = String s }) -> Some(name.Text, Text s)
            | _ -> None)
        |> Map.ofList

    let libraries = libraries |> List.map (fun (name, folder) -> name, { Folder = folder; Library = Some name }) |> Map.ofList
    // These libraries are next to the compiler. A program can replace `math`, but not `std`.
    let provided name = { Folder = Path.Combine(AppContext.BaseDirectory, name); Library = Some name }
    let missing = [ "std"; "math" ] |> List.filter (libraries.ContainsKey >> not)
    let libraries = missing |> List.fold (fun all name -> Map.add name (provided name) all) libraries
    let isBundled root = List.contains "math" missing && root = libraries["math"]

    let importable =
        let find (listed: Map<string, string> option) =
            match listed with
            | None -> libraries
            | Some listed ->
                let start = [ "std"; "math" ] |> List.map (fun name -> name, libraries[name]) |> Map.ofList
                listed |> Map.fold (fun all name own -> Map.add name libraries[own] all) start

        let ofProgram = find given.OfProgram
        let ofLibraries = given.All |> List.map (fun l -> l.Name, find l.Imports) |> Map.ofList

        fun (root: Root) ->
            match root.Library with
            | None -> ofProgram
            | Some name -> ofLibraries.TryFind name |> Option.defaultValue libraries

    let shownFolder =
        let ofLibraries = given.All |> List.choose (fun l -> l.ShownFolder |> Option.map (fun shown -> l.Name, shown)) |> Map.ofList

        fun (root: Root) ->
            match root.Library with
            | None -> given.ShownFolder |> Option.defaultValue ""
            | Some name -> ofLibraries.TryFind name |> Option.defaultValue name

    let loader = Loader(coreNames, coreConstants, platform, program, libraries, importable, shownFolder, isBundled, readFile, symbols)

    if isFolder then
        loader.LoadFolder program []
    elif not isMissing then
        let name = Path.GetFileNameWithoutExtension path
        loader.LoadFile program [ moduleName platform name |> Option.defaultValue name ] path |> ignore

    match target with
    // Its tests can be in modules that nothing imports.
    | TestsAt(_, Some library) -> loader.LoadFolder libraries[library] []
    | _ -> ()

    if symbols.HasCursor then loader.LoadImportable()
    loader.LoadCTypes()
    if own.IsNone then loader.CheckLibraries()
    loader.ImportAll()

    let items = loader.Items()
    let main = loader.Main()
    let tests = match target with TestsAt(_, library) -> Some(loader.Tests library) | _ -> None

    let program: Program =
        { Items = items; Files = loader.Files; Scopes = loader.Scopes; Main = main; IsLibrary = own.IsSome || tests.IsSome || symbols.GoesOn; Tests = tests; Symbols = symbols }

    program, loader.Errors |> Seq.distinct |> Seq.sortBy _.Pos |> Seq.toList

/// Loads a program. The path of the target is a file, or a folder that contains the whole program.
let load coreItems platform target libraries readFile =
    match loadAll (Recorder(false, false)) coreItems platform target libraries readFile with
    | program, [] -> Ok program
    | program, mistakes -> Error(program.Files, mistakes)
