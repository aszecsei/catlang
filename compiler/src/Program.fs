/// The command line of the compiler.
module CatLang.Program

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.RegularExpressions
open CatLang.Syntax
open CatLang.Analysis

let private usage =
    """usage: catc <command> <file or folder> [options]
       catc --help | --version

A folder is a program of all the modules in it. A file is a program of that file and the modules that it imports.

commands:
  run      compile a program and run it. What follows `--` are arguments for the program
  build    compile a program
  check    report the mistakes in a program
  emit-c   print the C code that a program becomes. It begins with the libraries that it needs
  parse    check only the syntax of .cat files, and of the code blocks in .md files
  lsp      answer the questions of an editor through standard input and output (Language Server Protocol). It takes
           options, but no file

options:
  -o <file>          where `build` puts the program, or `emit-c` the C code
  --lib <name>=<folder>
                     provide a library
  -L <folder>        look for the C libraries of `@link` in a folder
  --platform <name>  the platform that `is_platform` compares with, for `check` and `emit-c` (default: this computer)
  --release          optimize the program, and leave out debug_assert
  --check-overflow   stop the program if an integer operation overflows
  --evaluation-steps <n>
                     how long the computation of a global variable can run (default 10000000)"""

/// The version with the start of the commit that the compiler was built from, if it was built in a Git repository.
let private version =
    let text = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion

    match text.IndexOf '+' with
    | -1 -> text
    | i -> $"{text.Substring(0, i)} ({text.Substring(i + 1, min 7 (text.Length - i - 1))})"

let private reportAs (kind: string) (files: Modules.SourceFile list) (diagnostics: Diagnostic list) =
    for d in diagnostics do
        if d.Pos < 0 then failwith $"mistake at {d.Pos} from the end of core.cat: {d.Message}"
        let file = fileOf files d.Pos
        let src, path = file.Text, file.Path
        let pos = min (d.Pos - file.Start) src.Length
        let start = if pos = 0 then 0 else src.LastIndexOf('\n', pos - 1) + 1
        let stop = match src.IndexOf('\n', pos) with -1 -> src.Length | i -> i
        let marker = String.map (fun c -> if c = '\t' then '\t' else ' ') (src.Substring(start, pos - start))
        eprintfn $"{path}:{lineOf src pos}:{pos - start + 1}: {kind}: {Modules.readable d.Message}"
        eprintfn $"    {src.Substring(start, stop - start)}"
        eprintfn $"    {marker}^"

let private report = reportAs "error"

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
                snd (Parser.parseFile 0 src)

        failures <- failures + diagnostics.Length
        report [ { Path = path; ShortPath = path; Text = src; Start = 0 } ] diagnostics

    if failures > 0 then 1 else 0

let private startProcess (file: string) (args: string list) =
    use p = Process.Start(ProcessStartInfo(file, args, UseShellExecute = false))
    p.WaitForExit()
    p.ExitCode

/// Runs a program whose messages are also needed here, and shows them. The result is its exit code and the messages.
let private startAndRead (file: string) (args: string list) =
    use p = Process.Start(ProcessStartInfo(file, args, UseShellExecute = false, RedirectStandardError = true))
    let messages = p.StandardError.ReadToEnd()
    p.WaitForExit()
    eprintf $"{messages}"
    p.ExitCode, messages

/// The libraries of `@link` that a linker did not find. Each linker says it in its own way, but always names the file or the
/// option, such as 'raylib.lib' or -lraylib.
let private missingLibraries (names: string list) (messages: string) =
    names |> List.distinct |> List.filter (fun name ->
        let name = Regex.Escape name
        // A function can have the same name as the library, so the name alone does not count.
        Regex.IsMatch(messages, $@"-l{name}(?![\w-])|\b{name}\.lib\b|library '{name}'"))

/// The name in `@link` that stands for system.c, which the standard library uses.
let private systemPart = "cat_system"

/// The libraries that the C code of a program needs. `names` are the ones of `@link`.
let private linkedLibraries platform (names: string list) =
    let usesSystem = List.contains systemPart names

    (names |> List.filter ((<>) systemPart))
    @ (match platform with
       // Windows keeps the functions that are inline in its headers, such as `printf`, in a library of their own.
       | "windows" -> "legacy_stdio_definitions" :: (if usesSystem then [ "synchronization"; "shell32" ] else [])
       | _ -> "m" :: (if usesSystem then [ "pthread" ] else []))

let private compileC (isRelease: bool) (names: string list) (folders: string list) (code: string) (output: string) =
    let source = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}.c")
    File.WriteAllText(source, code)

    try
        let clang = Environment.GetEnvironmentVariable "CATC_CLANG" |> Option.ofObj |> Option.defaultValue "clang"
        let libraries =
            (folders |> List.map (fun folder -> $"-L{folder}"))
            @ (linkedLibraries thisPlatform names |> List.map (function "pthread" -> "-pthread" | name -> $"-l{name}"))
        // -ffp-contract=off: a result must not depend on whether Clang joins two operations into one.
        let options = [ "-std=c17"; "-w"; "-ffp-contract=off"; "-fno-strict-aliasing"; (if isRelease then "-O2" else "-O0") ]

        try
            let code, messages = startAndRead clang (options @ [ source; "-o"; output ] @ libraries)

            if code <> 0 then
                for name in missingLibraries (names |> List.filter ((<>) systemPart)) messages do
                    eprintfn $"the program needs the C library `{name}`, which was not found. `-L` names the folder that contains it, as in `-L path/to/{name}/lib`"

            code
        with :? ComponentModel.Win32Exception ->
            eprintfn $"catc needs Clang to build a program, and could not start `{clang}`"
            1
    finally
        File.Delete source

let private compile command (arguments: string list) (path: string) (output: string option) platform libraries folders (options: Checker.Options) =
    let coreItems = coreItems platform

    match Modules.load coreItems platform path libraries readSource with
    | Error(files, diagnostics) ->
        report files diagnostics
        1
    | Ok loaded ->

    let files = loaded.Files

    let location (pos: Pos) =
        if pos < 0 then
            "NULL"
        else
            let file = fileOf files pos
            // The line of the program that called a library of the compiler is more helpful than a line inside it.
            if file.ShortPath.StartsWith "std/" || file.Path.StartsWith AppContext.BaseDirectory then "NULL" else
            let path = file.ShortPath.Replace("\\", "/").Replace("\"", "\\\"")
            $"\"{path}:{lineOf file.Text (pos - file.Start)}\""

    let warnings = ResizeArray<Diagnostic>()

    let result = check options warnings coreItems loaded

    reportAs "warning" files (warnings |> Seq.sortBy _.Pos |> Seq.toList)

    match result with
    | Error diagnostics ->
        report files diagnostics
        1
    | Ok(program, globals) ->
        let runtime =
            if List.contains systemPart program.Libraries then resource "runtime.c" + "\n" + resource "system.c"
            else resource "runtime.c"

        let code () = EmitC.emit location runtime options.IsRelease program globals
        let extension = if OperatingSystem.IsWindows() then ".exe" else ""

        match command with
        | "check" -> 0
        | "emit-c" ->
            let names = linkedLibraries platform program.Libraries |> String.concat ", "
            let code = $"/* Libraries to link: {names} */\n{code ()}"

            match output with
            | Some file -> File.WriteAllText(file, code)
            | None -> printf "%s" code

            0
        | "build" ->
            let output =
                output |> Option.defaultWith (fun () ->
                    // The full path has a name for `.` as well.
                    let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath path)
                    let name = if Directory.Exists full then Path.GetFileName full else Path.GetFileNameWithoutExtension full
                    (if name = "" then "program" else name) + extension)

            compileC options.IsRelease program.Libraries folders (code ()) output
        | _ ->
            let file = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}{extension}")

            try
                match compileC options.IsRelease program.Libraries folders (code ()) file with
                | 0 -> startProcess file arguments
                | failure -> failure
            finally
                File.Delete file

let private (|Number|_|) (text: string) =
    match Int64.TryParse text with
    | true, n when n > 0L -> Some n
    | _ -> None

let private (|PlatformName|_|) (text: string) = if Regex.IsMatch(text, "^[A-Za-z0-9_-]+$") then Some text else None

let private (|Library|_|) (text: string) =
    match text.IndexOf '=' with
    | i when i > 0 && i < text.Length - 1 -> Some(text.Substring(0, i), text.Substring(i + 1))
    | _ -> None

let private run (args: string[]) : int =
    let exists path = File.Exists path || Directory.Exists path
    let rec read files output platform libraries folders (options: Checker.Options) args =
        let next = read files output platform libraries folders
        match args with
        | [] -> Ok(List.rev files, output, platform, List.rev libraries, List.rev folders, options)
        | "-o" :: file :: rest -> read files (Some file) platform libraries folders options rest
        | "--lib" :: Library(name, folder) :: rest ->
            if not (Directory.Exists folder) then Error $"there is no folder {folder} for the library {name}"
            elif name = "std" || List.exists (fst >> (=) name) libraries then Error $"there are two libraries {name}"
            else read files output platform ((name, folder) :: libraries) folders options rest
        | "-L" :: folder :: rest -> read files output platform libraries (folder :: folders) options rest
        | "--platform" :: PlatformName name :: rest -> read files output name libraries folders options rest
        | "--platform" :: _ -> Error "--platform needs a name made of letters, digits, `_`, and `-`, as in --platform linux"
        | "--lib" :: _ -> Error "--lib needs a name and a folder, as in --lib physics=path/to/physics"
        | "--release" :: rest -> next { options with IsRelease = true } rest
        | "--check-overflow" :: rest -> next { options with CheckOverflow = true } rest
        | "--evaluation-steps" :: Number steps :: rest -> next { options with EvaluationSteps = steps } rest
        | option :: _ when option.StartsWith '-' -> Error $"unknown option {option}"
        | file :: rest -> read (file :: files) output platform libraries folders options rest

    let fail (message: string) =
        eprintfn $"{message}"
        1

    // What follows `--` is for the program.
    let args, programArgs =
        match Array.tryFindIndex ((=) "--") args with
        | Some i -> Array.truncate i args, List.ofArray args[i + 1 ..]
        | None -> args, []

    match List.ofArray args with
    | [ "--help" ] | [ "-h" ] ->
        printfn $"{usage}"
        0
    | [ "--version" ] ->
        printfn $"catc {version}"
        0
    | command :: rest ->
        match command, read [] None thisPlatform [] [] { CheckOverflow = false; IsRelease = false; EvaluationSteps = 10_000_000L } rest with
        | _, Error message -> fail message
        | _, Ok(files, _, _, _, _, _) when files |> List.exists (exists >> not) -> fail $"there is no file {files |> List.find (exists >> not)}"
        | "parse", Ok(files, _, _, _, _, _) when not files.IsEmpty && List.forall File.Exists files -> parseOnly files
        | ("run" | "build"), Ok(_, _, platform, _, _, _) when platform <> thisPlatform ->
            fail $"`{command}` makes a program for this computer, whose platform is `{thisPlatform}`. For `{platform}`, use `emit-c`, and the C compiler of that platform"
        | ("run" | "build" | "check" | "emit-c"), Ok([ file ], output, platform, libraries, folders, options) -> compile command programArgs file output platform libraries folders options
        | "lsp", Ok([], None, platform, libraries, _, options) -> Server.run options platform libraries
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
