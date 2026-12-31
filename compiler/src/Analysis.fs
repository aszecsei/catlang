/// Checks a program without building it, for the command line and for editors.
module CatLang.Analysis

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open CatLang.Platforms
open CatLang.Syntax
open CatLang.Symbols

/// Source text with line ends as `\n`, so that positions are the same on every platform.
let normalized (text: string) = text.Replace("\r\n", "\n")

let readSource (path: string) = normalized (File.ReadAllText path)

let lineOf (src: string) (pos: Pos) = 1 + (src.AsSpan(0, max 0 (min pos src.Length)).Count '\n')

/// A file that is part of the compiler.
let resource (name: string) =
    use stream = Assembly.GetExecutingAssembly().GetManifestResourceStream name
    use reader = new StreamReader(stream)
    normalized (reader.ReadToEnd())

/// The text of core.cat for a platform and a kind of build. std/build.cat uses what this adds.
let private coreText (options: Checker.Options) (platform: Platform) =
    let isDebug = if options.IsRelease then "false" else "true"
    let base' = defaultArg platform.Base platform.Name
    resource "core.cat" + $"\nlet core_platform = \"{platform.Name}\"\nlet core_base_platform = \"{base'}\"\nlet core_is_debug = {isDebug}\n"

let coreItems options platform = Parser.parseCore (coreText options platform)

/// Whether a text is the one of core.cat, which is not a program of its own.
let isCore (text: string) = text = resource "core.cat"

/// core.cat as a file with the positions that `Parser.parseCore` gives it. The build puts a copy next to the compiler.
let coreFile options platform : Modules.SourceFile =
    let text = coreText options platform
    { Path = Path.Combine(AppContext.BaseDirectory, "core", "core.cat"); ShortPath = "core.cat"; Text = text; Start = -(text.Length + 1) }

/// The file that contains a position. The start of the program stands for a mistake that has no place.
let fileOf (files: Modules.SourceFile list) pos = files |> List.findBack (fun f -> f.Start <= pos)

/// The line of the second position, for a message about something at the first one.
let describeLine files (about: Pos) (pos: Pos) =
    let file = fileOf files (max 0 pos)
    let line = lineOf file.Text (pos - file.Start)
    if file.Start = (fileOf files about).Start then $"line {line}" else $"{file.ShortPath}, line {line}"

/// Whether a file belongs to a library of the compiler. What happens there is more helpful at the place that uses it.
let isBundled (file: Modules.SourceFile) = file.ShortPath.StartsWith "std/" || file.Path.StartsWith AppContext.BaseDirectory

/// The name in `@link` that stands for system.c, which the standard library uses.
let systemPart = "cat_system"

/// The condition of the `if` at an offset, with `const` before it.
let private withConst (text: string) (start: int) : string option =
    let parse text =
        match Parser.parseFile 0 $"let x = {text}" with
        | [ { Declaration = Global(_, _, _, value) } ], [] -> Some value.Kind
        | _ -> None

    let rest = text.Substring start
    let tokens = Lexer.tokenize rest (ResizeArray())

    if not (tokens[0].Kind = Lexer.Keyword && tokens[0].Text = "if") then None else

    // The condition ends at the first brace after a complete expression.
    tokens
    |> Seq.filter (fun t -> t.Kind = Lexer.Symbol && t.Text = "{")
    |> Seq.truncate 50
    |> Seq.map (fun brace -> rest.Substring(tokens[1].Pos, brace.Pos - tokens[1].Pos).Trim())
    |> Seq.tryFind (fun condition -> (parse condition).IsSome)
    // The message has only one line.
    |> Option.filter (fun condition -> not (condition.Contains '\n'))
    |> Option.map (fun condition ->
        match parse $"const {condition}" with
        | Some(Unary(Const, _)) -> $"const {condition}"
        | _ -> $"const ({condition})")

/// The places in a program that use functions of system.c, directly or through the libraries of the compiler, although the
/// platform has no operating system.
let private systemMistakes (platform: Platform) files (program: Typed.TypedProgram) : Diagnostic list =
    let functions = program.LibraryFunctions |> List.filter (fst >> (=) systemPart) |> List.map snd

    // What tests use is not a part of the program for the platform.
    if platform.HasSystem || program.Tests.IsSome || functions.IsEmpty then [] else

    // The places in core.cat are negative.
    let isOutside, isInside = program.Uses |> List.partition (fun (_, pos, _) -> pos >= 0 && not (isBundled (fileOf files pos)))
    let users = isInside |> List.groupBy (fun (_, _, used) -> used) |> dict
    let needSystem = HashSet<int>()

    let rec add id =
        if needSystem.Add id then
            match users.TryGetValue id with
            | true, found -> for user, _, _ in found do add user
            | _ -> ()

    List.iter add functions
    let names = program.Functions |> List.map (fun f -> f.Id, f.Name) |> dict

    isOutside
    |> List.filter (fun (_, _, used) -> needSystem.Contains used)
    |> List.map (fun (_, pos, used) -> pos, names[used])
    |> List.sort
    |> List.distinctBy fst
    |> List.map (fun (pos, name) ->
        let hint =
            program.Avoidable pos
            |> Option.bind (fun start ->
                let file = fileOf files start
                withConst file.Text (start - file.Start))
            |> Option.map (fun condition -> $". Write `if {condition}` to leave out this call")
            |> Option.defaultValue ""

        { Pos = pos; Message = $"`{name}` needs an operating system, and the platform `{platform.Name}` has none{hint}" })

/// Checks a program that was loaded without mistakes, and computes its global variables.
let check (options: Checker.Options) platform warnings coreItems (loaded: Modules.Program) =
    let describe = describeLine loaded.Files

    Checker.check options describe warnings coreItems loaded
    |> Result.bind (fun program ->
        let functions = program.Functions |> List.map (fun f -> f.Id, f) |> dict
        let tables = List.toArray program.Tables
        let global' (v: Typed.Variable) = program.Globals |> List.tryFind (fun g -> g.Variable.Id = v.Id)

        let source: Evaluate.Source =
            { Layouts = program.Layouts
              Function = fun id -> Some functions[id]
              Global = global'
              Table = fun number -> snd tables[number] }

        Evaluate.Evaluator(source, options.EvaluationSteps).Globals program.Globals (ThreadCopies.mistakeIn program) describe
        |> Result.bind (fun globals ->
            match systemMistakes platform loaded.Files program with
            | [] -> Ok(program, globals)
            | mistakes -> Error mistakes))

/// What an editor knows about a program.
type Analysis =
    { Files: Modules.SourceFile list
      Mistakes: Diagnostic list
      Warnings: Diagnostic list
      /// Every use and declaration of a name, by its position.
      Symbols: Dictionary<Pos, Symbol>
      Recorder: Recorder }

/// Finds the mistakes and the symbols of a program. A mistake that `Modules` finds, such as one in the syntax, leaves
/// something out of the program, so the ones that `Checker` then finds are only consequences.
let analyze (symbols: Recorder) (options: Checker.Options) platform target libraries readFile : Analysis =
    choose platform
    let coreItems = coreItems options platform
    let loaded, mistakes = Modules.loadAll symbols coreItems platform target libraries readFile
    let warnings = ResizeArray<Diagnostic>()

    let found =
        try
            match check options platform warnings coreItems loaded with
            | Error found -> found
            | Ok _ -> []
        with e when not mistakes.IsEmpty ->
            eprintfn $"the checker stopped after a mistake: {e.Message}"
            []

    { Files = loaded.Files
      Mistakes = if mistakes.IsEmpty then found else mistakes
      Warnings = if mistakes.IsEmpty then Seq.toList warnings else []
      Symbols = symbols.All()
      Recorder = symbols }
