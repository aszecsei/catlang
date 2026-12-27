/// Calls `catc`.
module CatLang.Purr.Compiler

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open CatLang.Purr.Toml
open CatLang.Purr.Packages

let suffix = if OperatingSystem.IsWindows() then ".exe" else ""

/// Writes the file for `--libraries`.
let private writeLibraries (path: string) (imports: (string * string) list) (packages: Package list) =
    let names (list: (string * string) list) =
        let all = JsonObject()
        for name, id in list do all.Add(name, JsonValue.Create id)
        all

    let libraries = JsonObject()

    for p in packages do
        let library = JsonObject()
        library.Add("folder", JsonValue.Create p.Manifest.Source)
        library.Add("imports", names p.Imports)
        libraries.Add(p.Id, library)

    let root = JsonObject()
    root.Add("program", names imports)
    root.Add("libraries", libraries)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, root.ToJsonString(JsonSerializerOptions(WriteIndented = true)))

/// Runs a program and gives its exit code, its output, and its messages. It gets no input.
let runAndRead (file: string) (args: string list) (folder: string) =
    let start =
        ProcessStartInfo(
            file, args, WorkingDirectory = folder, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = UTF8Encoding false,
            StandardErrorEncoding = UTF8Encoding false)

    use p = Process.Start start
    p.StandardInput.Close()
    // Both are read at the same time, because the program would wait if one of them was full.
    let messages = p.StandardError.ReadToEndAsync()
    let output = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, output, messages.Result

/// `purr` gives full paths to `catc`, and the user wants to read the ones from the current folder.
let private shorten (text: string) =
    let current = Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()) + string Path.DirectorySeparatorChar
    Regex.Replace(text, "(?m)^" + Regex.Escape current, "")

let private start = Regex(@"(?m)^(?=.+?:\d+:\d+: (?:error|warning): )")
let private place = Regex(@"^.+?:\d+:\d+: (?:error|warning): ")

/// Runs `catc` several times at once, and shows only one message for each place. The result is whether all of them succeeded.
let private catc (runs: string list list) =
    let compiler = Path.Combine(AppContext.BaseDirectory, "catc" + suffix)

    let results =
        runs
        |> List.map (fun args -> async { return runAndRead compiler args (Directory.GetCurrentDirectory()) })
        |> Async.Parallel
        |> Async.RunSynchronously

    let shown = HashSet<string>()

    for _, output, messages in results do
        for message in start.Split(output + messages) do
            let key = match place.Match message with found when found.Success -> found.Value | _ -> message
            if message <> "" && shown.Add key then eprintf $"{shorten message}"

    results |> Array.forall (fun (code, _, _) -> code = 0)

type Options = { IsRelease: bool; CheckOverflow: bool }

let private flags (options: Options) =
    [ if options.IsRelease then "--release"
      if options.CheckOverflow then "--check-overflow" ]

/// The folder for the results of a package.
let buildFolder (build: Build) = Path.Combine(build.Main.Manifest.Folder, "build")

let private outputFolder build options =
    let folder = Path.Combine(buildFolder build, (if options.IsRelease then "release" else "debug"))
    Directory.CreateDirectory folder |> ignore
    folder

/// The arguments for the program of a package.
let private program (build: Build) =
    let libraries = Path.Combine(buildFolder build, "libraries.json")
    writeLibraries libraries build.Main.Imports build.Others
    [ build.Main.Manifest.Source; "--libraries"; libraries ]

/// The arguments for the tests of a package. For them, the package is a library.
let private tests (build: Build) =
    let libraries = Path.Combine(buildFolder build, "test_libraries.json")
    writeLibraries libraries build.TestImports (build.Main :: build.Others @ build.TestOthers)

    let folder =
        build.Main.Manifest.Tests |> Option.defaultWith (fun () ->
            let empty = Path.Combine(buildFolder build, "no_tests")
            Directory.CreateDirectory empty |> ignore
            empty)

    [ folder; "--tests-of"; build.Main.Id; "--libraries"; libraries ]

/// Builds the program of a package, and gives its path.
let buildProgram (build: Build) options =
    let output = Path.Combine(outputFolder build options, build.Main.Manifest.Name + suffix)
    if catc [ "build" :: program build @ [ "-o"; output ] @ flags options ] then Some output else None

/// Builds the program that runs the tests of a package.
let buildTests (build: Build) options =
    let output = Path.Combine(outputFolder build options, $"{build.Main.Manifest.Name}.tests{suffix}")
    if catc [ "build" :: tests build @ [ "-o"; output ] @ flags options ] then Some output else None

/// Checks a package and its tests. If the package is a program, its function `main` needs a check of its own.
/// The messages of the tests come first, because they also know the packages that only the tests can import.
let check (build: Build) isProgram =
    catc [ "check" :: tests build
           if isProgram then "check" :: program build ]
