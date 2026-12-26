/// Checks a program without building it, for the command line and for editors.
module CatLang.Analysis

open System
open System.Collections.Generic
open System.IO
open System.Reflection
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

/// The name of this computer's platform.
let thisPlatform =
    if OperatingSystem.IsWindows() then "windows"
    elif OperatingSystem.IsMacOS() then "macos"
    elif OperatingSystem.IsLinux() then "linux"
    else "unknown"

/// The text of core.cat for a platform. `is_platform` in std/platform.cat compares with the name.
let private coreText (platform: string) = resource "core.cat" + $"\nlet core_platform = \"{platform}\"\n"

let coreItems platform = Parser.parseCore (coreText platform)

/// Whether a text is the one of core.cat, which is not a program of its own.
let isCore (text: string) = text = resource "core.cat"

/// core.cat as a file with the positions that `Parser.parseCore` gives it. The build puts a copy next to the compiler.
let coreFile platform : Modules.SourceFile =
    let text = coreText platform
    { Path = Path.Combine(AppContext.BaseDirectory, "core", "core.cat"); ShortPath = "core.cat"; Text = text; Start = -(text.Length + 1) }

/// The file that contains a position. The start of the program stands for a mistake that has no place.
let fileOf (files: Modules.SourceFile list) pos = files |> List.findBack (fun f -> f.Start <= pos)

/// The line of the second position, for a message about something at the first one.
let describeLine files (about: Pos) (pos: Pos) =
    let file = fileOf files (max 0 pos)
    let line = lineOf file.Text (pos - file.Start)
    if file.Start = (fileOf files about).Start then $"line {line}" else $"{file.ShortPath}, line {line}"

/// Checks a program that was loaded without mistakes, and computes its global variables.
let check (options: Checker.Options) warnings coreItems (loaded: Modules.Program) =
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

        Evaluate.Evaluator(source, options.EvaluationSteps).Globals program.Globals describe
        |> Result.map (fun globals -> program, globals))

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
    let coreItems = coreItems platform
    let loaded, mistakes = Modules.loadAll symbols coreItems platform target libraries readFile
    let warnings = ResizeArray<Diagnostic>()

    let found =
        try
            match check options warnings coreItems loaded with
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
