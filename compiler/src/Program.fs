/// The command line of the compiler.
module CatLang.Program

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.RegularExpressions
open CatLang.Syntax

let private usage =
    """usage: catc <command> <file> [options]

commands:
  run      compile a program and run it
  build    compile a program
  check    report the mistakes in a program
  emit-c   print the C code that a program becomes
  parse    check only the syntax of .cat files, and of the code blocks in .md files

options:
  -o <file>          where `build` puts the program
  --release          optimize the program, and leave out debug_assert
  --check-overflow   stop the program if an integer operation overflows
  --evaluation-steps <n>
                     how long the computation of a global variable can run (default 10000000)"""

/// Source text with line ends as `\n`, so that positions are the same on every platform.
let private readSource (path: string) = File.ReadAllText(path).Replace("\r\n", "\n")

let private lineOf (src: string) (pos: Pos) = 1 + (src.AsSpan(0, max 0 (min pos src.Length)).Count '\n')

let private report (path: string) (src: string) (diagnostics: Diagnostic list) =
    for d in diagnostics do
        if d.Pos < 0 then failwith $"mistake at {d.Pos} from the end of core.cat: {d.Message}"
        let pos = min d.Pos src.Length
        let start = if pos = 0 then 0 else src.LastIndexOf('\n', pos - 1) + 1
        let stop = match src.IndexOf('\n', pos) with -1 -> src.Length | i -> i
        let marker = String.map (fun c -> if c = '\t' then '\t' else ' ') (src.Substring(start, pos - start))
        eprintfn $"{path}:{lineOf src pos}:{pos - start + 1}: error: {d.Message}"
        eprintfn $"    {src.Substring(start, stop - start)}"
        eprintfn $"    {marker}^"

let private codeBlocks (markdown: string) =
    Regex.Matches(markdown, @"(?ms)^```(\w*)\n(.*?)^```")
    |> Seq.filter (fun m -> m.Groups[1].Value = "")
    |> Seq.map (fun m -> m.Groups[2].Index, m.Groups[2].Value)

let private parseOnly (paths: string list) =
    let mutable failures = 0

    for path in paths do
        let src = readSource path

        let diagnostics =
            if path.EndsWith ".md" then
                [ for start, code in codeBlocks src do
                      for d in Parser.checkSnippet code |> List.truncate 1 do
                          { d with Pos = d.Pos + start } ]
            else
                snd (Parser.parseFile src)

        failures <- failures + diagnostics.Length
        report path src diagnostics

    if failures > 0 then 1 else 0

/// A file that is part of the compiler.
let private resource (name: string) =
    use stream = Assembly.GetExecutingAssembly().GetManifestResourceStream name
    use reader = new StreamReader(stream)
    reader.ReadToEnd().Replace("\r\n", "\n")

let private startProcess (file: string) (args: string list) =
    use p = Process.Start(ProcessStartInfo(file, args, UseShellExecute = false))
    p.WaitForExit()
    p.ExitCode

let private compileC (isRelease: bool) (code: string) (output: string) =
    let source = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}.c")
    File.WriteAllText(source, code)

    try
        let clang = Environment.GetEnvironmentVariable "CATC_CLANG" |> Option.ofObj |> Option.defaultValue "clang"
        let libraries = if OperatingSystem.IsWindows() then [] else [ "-lm" ]
        // -ffp-contract=off: a result must not depend on whether Clang joins two operations into one.
        let options = [ "-std=c17"; "-w"; "-ffp-contract=off"; "-fno-strict-aliasing"; (if isRelease then "-O2" else "-O0") ]

        try
            startProcess clang (options @ [ source; "-o"; output ] @ libraries)
        with :? ComponentModel.Win32Exception ->
            eprintfn $"catc needs Clang to build a program, and could not start `{clang}`"
            1
    finally
        File.Delete source

let private compile command (path: string) (output: string option) (options: Checker.Options) =
    let src = readSource path
    let items, syntaxErrors = Parser.parseFile src

    let result =
        if not syntaxErrors.IsEmpty then
            Error syntaxErrors
        else
            Checker.check options (lineOf src) (Parser.parseCore (resource "core.cat")) items
            |> Result.bind (fun program ->
                let functions = program.Functions |> List.map (fun f -> f.Id, f) |> dict
                let tables = List.toArray program.Tables
                let global' (v: Typed.Variable) = program.Globals |> List.tryFind (fun g -> g.Variable.Id = v.Id)

                let source: Evaluate.Source =
                    { Layouts = program.Layouts
                      Function = fun id -> Some functions[id]
                      Global = global'
                      Table = fun number -> snd tables[number] }

                Evaluate.Evaluator(source, options.EvaluationSteps).Globals program.Globals (lineOf src)
                |> Result.map (fun globals -> program, globals))

    match result with
    | Error diagnostics ->
        report path src diagnostics
        1
    | Ok(program, globals) ->
        let code () = EmitC.emit (Path.GetFileName path) (lineOf src) (resource "runtime.c") options.IsRelease program globals
        let extension = if OperatingSystem.IsWindows() then ".exe" else ""

        match command with
        | "check" -> 0
        | "emit-c" ->
            printf "%s" (code ())
            0
        | "build" ->
            let output = output |> Option.defaultValue (Path.GetFileNameWithoutExtension path + extension)
            compileC options.IsRelease (code ()) output
        | _ ->
            let program = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}{extension}")

            try
                match compileC options.IsRelease (code ()) program with
                | 0 -> startProcess program []
                | failure -> failure
            finally
                File.Delete program

let private (|Number|_|) (text: string) =
    match Int64.TryParse text with
    | true, n when n > 0L -> Some n
    | _ -> None

let private run (args: string[]) : int =
    let rec read files output (options: Checker.Options) args =
        match args with
        | [] -> Ok(List.rev files, output, options)
        | "-o" :: file :: rest -> read files (Some file) options rest
        | "--release" :: rest -> read files output { options with IsRelease = true } rest
        | "--check-overflow" :: rest -> read files output { options with CheckOverflow = true } rest
        | "--evaluation-steps" :: Number steps :: rest -> read files output { options with EvaluationSteps = steps } rest
        | option :: _ when option.StartsWith '-' -> Error $"unknown option {option}"
        | file :: rest -> read (file :: files) output options rest

    let fail (message: string) =
        eprintfn $"{message}"
        1

    match List.ofArray args with
    | command :: rest ->
        match command, read [] None { CheckOverflow = false; IsRelease = false; EvaluationSteps = 10_000_000L } rest with
        | _, Error message -> fail message
        | _, Ok(files, _, _) when files |> List.exists (File.Exists >> not) ->
            fail $"there is no file {files |> List.find (File.Exists >> not)}"
        | "parse", Ok(files, _, _) when not files.IsEmpty -> parseOnly files
        | ("run" | "build" | "check" | "emit-c"), Ok([ file ], output, options) -> compile command file output options
        | _ -> fail usage
    | [] -> fail usage

[<EntryPoint>]
let main args =
    // Deeply nested programs need deep recursion, so the compiler runs with a larger stack than usual.
    let result = ref 0
    let thread = Threading.Thread((fun () -> result.Value <- run args), 512 * 1024 * 1024)
    thread.Start()
    thread.Join()
    result.Value
