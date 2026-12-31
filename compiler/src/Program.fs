/// The command line of the compiler.
module CatLang.Program

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open CatLang.Platforms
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
  link     make a program from the C code of `emit-c`. Files after it are compiled parts to add
  parse    check only the syntax of .cat files, and of the code blocks in .md files
  lsp      answer the questions of an editor through standard input and output (Language Server Protocol). It takes
           options, but no file

options:
  -o <file>          where `build` puts the program, or `emit-c` the C code
  --lib <name>=<folder>
                     provide a library to the program and to all other libraries
  --libraries <file> provide all libraries, and say what each of them can import. compiler/README.md describes the file
  --tests            make a program of the functions with `@test`, without `main`. Its argument is the name of the test to run.
                     Without one, it lists them
  --tests-of <library>
                     the same, also with the tests of a library
  -L <folder>        look for the C libraries of `@link` in a folder
  --platform <name>  the platform that `is_platform` compares with (default: this computer)
  --base-platform <name>
                     another platform whose code is used too, unless there is code for this one
  --target <target>  what Clang calls the processor and the system of the platform, as in aarch64-linux-musl
  --cpu <name>       what Clang calls the exact processor
  --sysroot <folder> the headers and the libraries of the platform
  --script <file>    tells the linker where each part of the program belongs in memory
  --no-system        the platform has no operating system. compiler/README.md lists the C functions that it has to provide
  --no-console       make a program for Windows that opens no console window. `emit-c` does not need it, but `link` does
  -g                 tell debuggers and profilers which line of the program each instruction belongs to. `build` does this without
                     --release too. With `emit-c`, the C code contains the full paths of the files. `link` needs that code
  --release          optimize the program, and leave out debug_assert
  --check-overflow   stop the program if an integer operation overflows
  --evaluation-steps <n>
                     how long the computation of a global variable can run (default 10000000)
  --dump <what>      with `check`, also print what the compiler has found out. `names` is a line for each use of a name in the
                     program, with the declaration that it means. `all-names` has the ones in std and math too"""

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

/// The code blocks that do not name a language. The name of another one can be any text, such as `c++`.
let private codeBlocks (markdown: string) =
    Regex.Matches(markdown, @"(?ms)^```([^`\n]*)\n(.*?)^```")
    |> Seq.filter (fun m -> m.Groups[1].Value.Trim(' ', '\t') = "")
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

/// Prints what each name in a program means, so that another compiler can be compared with this one. The names that depend on a
/// type, such as the ones of fields and methods, are not in it.
let private dumpNames hasLibraries target libraries options platform =
    let found = analyze (Symbols.Recorder(true, false)) options platform target libraries readSource

    let place pos =
        let file = fileOf found.Files pos
        let offset = pos - file.Start
        let start = if offset = 0 then 0 else file.Text.LastIndexOf('\n', offset - 1) + 1
        file, $"{lineOf file.Text offset}:{offset - start + 1}"

    let out = Text.StringBuilder()

    for entry in found.Symbols |> Seq.sortBy _.Key do
        let pos, symbol = entry.Key, entry.Value

        if pos >= 0 && pos <> symbol.Pos then
            let file, at = place pos
            let name = Regex.Match(file.Text.Substring(pos - file.Start, min 200 (file.Text.Length - pos + file.Start)), @"^\w+").Value
            let known = found.Recorder.GlobalAt pos

            let isMember =
                match symbol.Kind with
                | _ when known.IsSome -> false
                | Symbols.FieldSymbol | Symbols.MethodSymbol | Symbols.VariantSymbol | Symbols.MemberTypeSymbol -> true
                | Symbols.ModuleSymbol -> false
                // `type int = i32` in std.c gives this symbol to the type `i32`.
                | Symbols.AliasSymbol -> true
                // This is a function such as `Duration.from_seconds`, but `..n` is a range.
                | _ -> Regex.IsMatch(file.Text.Substring(0, pos - file.Start), @"(?<!\.)\.$", RegexOptions.RightToLeft)

            let meaning =
                match known with
                | Some unique -> $"{Modules.moduleOf unique}.{Modules.shortName unique}"
                | None when symbol.Kind = Symbols.ModuleSymbol -> $"module {symbol.Type.Value}"
                | None when symbol.Pos < 0 -> $"core {symbol.Name}"
                | None -> snd (place symbol.Pos)

            if (hasLibraries || not (isBundled file)) && not isMember && Regex.IsMatch(name, @"^[^\d\W]") && name <> "self" then out.Append($"{file.ShortPath}:{at}: {name} = {meaning}\n") |> ignore

    use output = Console.OpenStandardOutput()
    output.Write(ReadOnlySpan(Text.Encoding.UTF8.GetBytes(out.ToString())))

let private startProcess (file: string) (args: string list) =
    use p = Process.Start(ProcessStartInfo(file, args, UseShellExecute = false))
    p.WaitForExit()
    p.ExitCode

/// Runs a program whose messages are also needed here, and shows them. The result is its exit code and the messages.
let private startAndRead (file: string) (args: string list) =
    use p = Process.Start(ProcessStartInfo(file, args, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true))
    // The linker of Visual Studio writes its mistakes to the standard output. Both are read at the same time, because the
    // program would wait if one of them was full.
    let output = p.StandardOutput.ReadToEndAsync()
    let errors = p.StandardError.ReadToEnd()
    p.WaitForExit()
    let messages = output.Result + errors
    eprintf $"{messages}"
    p.ExitCode, messages

/// The libraries of `@link` that a linker did not find. Each linker says it in its own way, but always names the file or the
/// option, such as 'raylib.lib' or -lraylib.
let private missingLibraries (names: string list) (messages: string) =
    names |> List.distinct |> List.filter (fun name ->
        let name = Regex.Escape name
        // A function can have the same name as the library, so the name alone does not count.
        Regex.IsMatch(messages, $@"-l{name}(?![\w-])|\b{name}\.lib\b|library '{name}'"))

/// The libraries that the C code of a program needs. `names` are the ones of `@link`.
let private linkedLibraries (platform: Platform) (names: string list) =
    let usesSystem = List.contains systemPart names

    [ yield! names |> List.filter ((<>) systemPart)
      if platform.HasSystem && platform.Is "windows" then
          // Windows keeps the functions that are inline in its headers, such as `printf`, in a library of their own.
          if not (platform.Target |> Option.exists isMinGW) then "legacy_stdio_definitions"
          if usesSystem then yield! [ "synchronization"; "shell32" ]
      elif platform.HasSystem then
          "m"
          if usesSystem then "pthread" ]

/// The first line of the C code, which names its libraries.
let private librariesLine names = $"""/* Libraries to link: {String.concat ", " names} */"""

/// The names in this line. The C code of a program begins with it.
let librariesOf (line: string) : string list =
    let m = Regex.Match(line, @"^/\* Libraries to link: (.*) \*/$")
    if m.Success then m.Groups[1].Value.Split(", ", StringSplitOptions.RemoveEmptyEntries) |> List.ofArray else []

/// How to make a program from its C code.
type private Linking =
    { Platform: Platform
      Tools: Tools
      IsRelease: bool
      /// Whether the program contains the lines of its code, for a debugger.
      HasLines: bool
      /// Whether Windows opens a console window for the program.
      HasConsole: bool
      /// Where to look for C libraries.
      Folders: string list
      /// Files that are compiled already.
      Parts: string list }

/// Compiles a file with C code. `names` are the ones of its first line.
let private linkC (linking: Linking) (names: string list) (source: string) (output: string) =
    let clang = Environment.GetEnvironmentVariable "CATC_CLANG" |> Option.ofObj |> Option.defaultValue "clang"
    let libraries =
        (linking.Folders |> List.map (fun folder -> $"-L{folder}"))
        @ (names |> List.map (function "pthread" -> "-pthread" | name -> $"-l{name}"))
    // -ffp-contract=off: a result must not depend on whether Clang joins two operations into one.
    let options = [ "-std=c17"; "-w"; "-ffp-contract=off"; "-fno-strict-aliasing"; (if linking.IsRelease then "-O2" else "-O0") ]
    let options = options @ compilerOptions linking.Platform linking.Tools @ linkerOptions linking.Platform linking.Tools
    let options = if linking.HasLines then options @ lineOptions linking.Platform else options
    let options = if linking.HasConsole then options else options @ noConsoleOptions linking.Platform

    try
        let code, messages = startAndRead clang (options @ source :: linking.Parts @ [ "-o"; output ] @ libraries)

        if code <> 0 then
            for name in missingLibraries names messages do
                eprintfn $"the program needs the C library `{name}`, which was not found. `-L` names the folder that contains it, as in `-L path/to/{name}/lib`"

        // Some versions of Clang end with the number of the linker's message.
        if code = 0 then 0 else 1
    with :? ComponentModel.Win32Exception ->
        eprintfn $"catc needs Clang to build a program, and could not start `{clang}`"
        1

let private compileC (linking: Linking) names (code: string) output =
    let source = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}.c")
    File.WriteAllText(source, code)

    try
        linkC linking (linkedLibraries linking.Platform names) source output
    finally
        File.Delete source

let private extension (platform: Platform) = if platform.HasSystem && platform.Is "windows" then ".exe" else ""

let private compile command (arguments: string list) (path: string) target (output: string option) (linking: Linking) libraries (options: Checker.Options) =
    let platform = linking.Platform
    choose platform
    let coreItems = coreItems options platform

    match Modules.load coreItems platform target libraries readSource with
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
            if isBundled file then "NULL" else
            let path = file.ShortPath.Replace("\\", "/").Replace("\"", "\\\"")
            $"\"{path}:{lineOf file.Text (pos - file.Start)}\""

    /// The full path of a file, and where each of its lines starts. The C code asks for the lines of almost all its positions.
    let lineStarts = Dictionary<Pos, string * int array>()
    let core = coreFile options platform

    let sourceLine (pos: Pos) =
        let file = if pos < 0 then core else fileOf files pos

        let path, starts =
            match lineStarts.TryGetValue file.Start with
            | true, known -> known
            | _ ->
                // Windows looks for a file with a short name, such as `ALEXAN~1`, whenever it makes the full path.
                let path = Path.GetFullPath file.Path
                let path = if OperatingSystem.IsWindows() then path.Replace('\\', '/') else path
                let known = path, [| 0; for i, c in Seq.indexed file.Text do if c = '\n' then i + 1 |]
                lineStarts.Add(file.Start, known)
                known

        let found = Array.BinarySearch(starts, pos - file.Start)
        path, (if found >= 0 then found + 1 else ~~~found)

    let warnings = ResizeArray<Diagnostic>()

    let result = check options platform warnings coreItems loaded

    reportAs "warning" files (warnings |> Seq.sortBy _.Pos |> Seq.toList)

    match result with
    | Error diagnostics ->
        report files diagnostics
        1
    // Their mistakes can be found without starting them.
    | Ok(program, _) when program.Tests.IsSome && not platform.HasSystem && command <> "check" ->
        eprintfn $"the platform `{platform.Name}` has no operating system, and tests need one to start"
        1
    | Ok(program, globals) ->
        // A program of tests reads the name of a test with a function of system.c.
        let program = if program.Tests.IsSome then { program with Libraries = List.distinct (systemPart :: program.Libraries) } else program

        let runtime =
            if List.contains systemPart program.Libraries then resource "runtime.c" + "\n" + resource "system.c"
            else resource "runtime.c"

        let code () = EmitC.emit location (if linking.HasLines then Some sourceLine else None) platform runtime options.IsRelease program globals
        match command with
        | "check" -> 0
        | "emit-c" ->
            let code = $"{librariesLine (linkedLibraries platform program.Libraries)}\n{code ()}"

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
                    (if name = "" then "program" else name) + extension platform)

            compileC linking program.Libraries (code ()) output
        | _ ->
            let file = Path.Combine(Path.GetTempPath(), $"catc-{Guid.NewGuid():N}{extension platform}")

            try
                match compileC linking program.Libraries (code ()) file with
                | 0 -> startProcess file arguments
                | failure -> failure
            finally
                File.Delete file

let private (|Number|_|) (text: string) =
    match Int64.TryParse text with
    | true, n when n > 0L -> Some n
    | _ -> None

let private (|PlatformName|_|) (text: string) = if Regex.IsMatch(text, "^[A-Za-z0-9_-]+$") then Some text else None

let private (|LibraryFolder|_|) (text: string) =
    match text.IndexOf '=' with
    | i when i > 0 && i < text.Length - 1 -> Some(text.Substring(0, i), text.Substring(i + 1))
    | _ -> None

/// Reads the file of `--libraries`, which says what each library can import. Folders are relative to the file.
let private readLibraries (path: string) : Result<Modules.Libraries, string> =
    try
        Packages.librariesFrom (Path.GetDirectoryName(Path.GetFullPath path)) (JsonNode.Parse(File.ReadAllText path))
        |> Result.mapError (fun mistake -> $"{path}: {mistake}")
    with
    | :? IOException | :? UnauthorizedAccessException as e -> Error e.Message
    | e when Packages.isWrongForm e -> Error $"{path} does not describe libraries in the way that compiler/README.md shows"

/// What the command line says after the command.
type private Arguments =
    { Files: string list
      Output: string option
      Platform: Platform
      Tools: Tools
      Libraries: Modules.Libraries
      /// Where to look for C libraries.
      Folders: string list
      HasConsole: bool
      HasLines: bool
      HasTests: bool
      /// The library whose tests run as well.
      TestedLibrary: string option
      Dump: string option
      Options: Checker.Options }

let rec private read (a: Arguments) (args: string list) : Result<Arguments, string> =
    let hasFile = a.Libraries.OfProgram.IsSome

    match args with
    | [] ->
        match a.TestedLibrary with
        | Some name when a.Libraries.All |> List.exists (fun l -> l.Name = name) |> not -> Error $"there is no library {name} for --tests-of"
        | _ -> Ok { a with Files = List.rev a.Files; Folders = List.rev a.Folders }
    | "-o" :: file :: rest -> read { a with Output = Some file } rest
    | ("--lib" | "--libraries") :: _ :: _ when hasFile -> Error "--libraries describes all libraries, so it cannot be used twice or with --lib"
    | "--lib" :: LibraryFolder(name, folder) :: rest ->
        if not (Directory.Exists folder) then Error $"there is no folder {folder} for the library {name}"
        elif name = "std" || a.Libraries.All |> List.exists (fun l -> l.Name = name) then Error $"there are two libraries {name}"
        else read { a with Libraries.All = a.Libraries.All @ [ { Name = name; Folder = folder; Imports = None; ShownFolder = None } ] } rest
    | "--lib" :: _ -> Error "--lib needs a name and a folder, as in --lib physics=path/to/physics"
    | "--libraries" :: file :: rest ->
        if not a.Libraries.All.IsEmpty then Error "--libraries describes all libraries, so it cannot be used twice or with --lib"
        else readLibraries file |> Result.bind (fun libraries -> read { a with Libraries = libraries } rest)
    | "-L" :: folder :: rest -> read { a with Folders = folder :: a.Folders } rest
    | "--platform" :: PlatformName name :: rest -> read { a with Platform = { a.Platform with Name = name } } rest
    | "--platform" :: _ -> Error "--platform needs a name made of letters, digits, `_`, and `-`, as in --platform linux"
    | "--base-platform" :: PlatformName name :: rest -> read { a with Platform = { a.Platform with Base = Some name } } rest
    | "--target" :: target :: rest when (sizesOf target).IsSome -> read { a with Platform = { a.Platform with Target = Some target } } rest
    | "--target" :: target :: _ -> Error $"the processor of the target `{target}` is not known"
    | "--cpu" :: name :: rest -> read { a with Tools = { a.Tools with Cpu = Some name } } rest
    | "--sysroot" :: folder :: rest -> read { a with Tools = { a.Tools with Sysroot = Some folder } } rest
    | "--script" :: file :: rest -> read { a with Tools = { a.Tools with Script = Some file } } rest
    | "--no-system" :: rest -> read { a with Platform = { a.Platform with HasSystem = false } } rest
    | "--no-console" :: rest -> read { a with HasConsole = false } rest
    | "-g" :: rest -> read { a with HasLines = true } rest
    | "--release" :: rest -> read { a with Options.IsRelease = true } rest
    | "--check-overflow" :: rest -> read { a with Options.CheckOverflow = true } rest
    | "--evaluation-steps" :: Number steps :: rest -> read { a with Options.EvaluationSteps = steps } rest
    | "--dump" :: ("names" | "all-names" as what) :: rest -> read { a with Dump = Some what } rest
    | "--dump" :: _ -> Error "--dump needs `names` or `all-names`"
    | "--tests" :: rest -> read { a with HasTests = true } rest
    | "--tests-of" :: library :: rest when not (library.StartsWith '-') -> read { a with HasTests = true; TestedLibrary = Some library } rest
    | option :: _ when option.StartsWith '-' -> Error $"unknown option {option}"
    | file :: rest -> read { a with Files = file :: a.Files } rest

let private linking (a: Arguments) parts =
    { Platform = a.Platform; Tools = a.Tools; IsRelease = a.Options.IsRelease; HasLines = a.HasLines; HasConsole = a.HasConsole; Folders = a.Folders; Parts = parts }

let private run (args: string[]) : int =
    let exists path = File.Exists path || Directory.Exists path

    let fail (message: string) =
        eprintfn $"{message}"
        1

    // What follows `--` is for the program.
    let args, programArgs =
        match Array.tryFindIndex ((=) "--") args with
        | Some i -> Array.truncate i args, List.ofArray args[i + 1 ..]
        | None -> args, []

    let start =
        { Files = []
          Output = None
          Platform = thisComputer
          Tools = noTools
          Libraries = { All = []; OfProgram = None; ShownFolder = None }
          Folders = []
          HasConsole = true
          HasLines = false
          HasTests = false
          TestedLibrary = None
          Dump = None
          Options = { CheckOverflow = false; IsRelease = false; EvaluationSteps = 10_000_000L } }

    match List.ofArray args with
    | [ "--help" ] | [ "-h" ] ->
        printfn $"{usage}"
        0
    | [ "--version" ] ->
        printfn $"catc {version}"
        0
    | command :: rest ->
        match read start rest with
        | Error message -> fail message
        | Ok a when a.Files |> List.exists (exists >> not) -> fail $"there is no file {a.Files |> List.find (exists >> not)}"
        | Ok a ->

        match command, a.Files with
        | "parse", files when not files.IsEmpty && List.forall File.Exists files -> parseOnly files
        | "run", _ when a.Platform <> thisComputer -> fail $"`run` starts a program on this computer, whose platform is `{thisPlatform}`"
        | "run", _ when a.HasLines -> fail "`run` deletes the program when it has ended, so it does not take `-g`. `build` makes a program for a debugger"
        | _ when a.Dump.IsSome && command <> "check" -> fail "`--dump` belongs to `check`"
        | "build", _ when a.Platform.Target.IsNone && a.Platform <> thisComputer ->
            fail $"`build` makes a program for this computer, whose platform is `{thisPlatform}`. For `{a.Platform.Name}`, it also needs `--target`. `emit-c` writes the C code for another compiler"
        | ("run" | "build" | "check" | "emit-c"), [ file ] ->
            let target = if a.HasTests then Modules.TestsAt(file, a.TestedLibrary) else Modules.ProgramAt file
            let a = if command = "build" && not a.Options.IsRelease then { a with HasLines = true } else a
            let code = compile command programArgs file target a.Output (linking a []) a.Libraries a.Options
            if code = 0 then a.Dump |> Option.iter (fun what -> dumpNames (what = "all-names") target a.Libraries a.Options a.Platform)
            code
        | "link", file :: parts when File.Exists file ->
            match Seq.tryHead (File.ReadLines file) with
            | Some line when line.StartsWith "/* Libraries to link: " ->
                let output = a.Output |> Option.defaultWith (fun () -> Path.GetFileNameWithoutExtension file + extension a.Platform)
                linkC (linking a parts) (librariesOf line) file output
            | _ -> fail $"{file} does not begin like the C code of `emit-c`"
        | "lsp", [] when a.Output.IsNone && not a.HasTests -> Server.run a.Options a.Platform a.Libraries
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
