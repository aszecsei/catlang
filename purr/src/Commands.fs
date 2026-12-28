/// The commands of `purr`. Each one gives an exit code.
module CatLang.Purr.Commands

open System
open System.Diagnostics
open System.IO
open System.Threading
open CatLang
open CatLang.Syntax
open CatLang.Purr.Toml
open CatLang.Purr.Manifest
open CatLang.Purr.Packages
open CatLang.Purr.Targets

let private load isLocked = resolve isLocked (findPackage (Directory.GetCurrentDirectory()))

/// Whether a file directly in the source folder declares `main`. A file with a mistake is read as far as possible.
let private isProgram (build: Build) (target: Target) =
    Directory.EnumerateFiles(build.Main.Manifest.Source, "*.cat")
    |> Seq.filter (fun path ->
        // A name such as `window.linux` is for one platform.
        match Path.GetExtension(Path.GetFileNameWithoutExtension path) with
        | "" -> true
        | platform -> target.Platform.Is(platform.Substring 1))
    |> Seq.exists (fun path ->
        fst (Parser.parseFile 0 (Analysis.readSource path))
        |> List.exists (fun item -> match item.Declaration with FunctionItem f -> f.Name.Text = "main" | _ -> false))

/// How to start a program: this computer runs its own programs, and `[run]` in the manifest says it for other platforms.
let private commandFor (build: Build) (target: Target) (path: string) (args: string list) =
    let name = target.Platform.Name

    match build.Main.Manifest.Run |> List.tryFind (fst >> (=) name) with
    | Some(_, Some command) ->
        let fill (text: string) = text.Replace("{program}", path)
        fill command.Program, List.map fill command.Arguments @ args
    | _ when target.Description.IsNone -> path, args
    | Some(_, None) ->
        problem $"built {shownPath path}, but `{name}` in the table [run] in {fileName} has no command for this computer, which would be `{Platforms.thisPlatform}`"
    | None ->
        let example = $"{name} = [\"emulator\", \"{{program}}\"]"
        problem $"built {shownPath path}, but this computer cannot start a program for `{name}` by itself. The table [run] in {fileName} names a program that can, as in {example}"

/// What to tell if the program of a command cannot start.
let private cannotStart (build: Build) (target: Target) (e: ComponentModel.Win32Exception) =
    match build.Main.Manifest.Run |> List.tryFind (fst >> (=) target.Platform.Name) with
    | Some(_, Some command) ->
        let advice =
            if Path.IsPathRooted command.Program then "There is no such program"
            else "It has to be installed, in a folder that the system searches for programs. The command can also contain its full path"

        fail command.Place $"could not start `{command.Program}`. {advice}"
    | _ -> problem $"could not start the program: {e.Message}"

let newPackage isLibrary (name: string) =
    nameProblem name |> Option.iter problem
    let folder = Path.Combine(Directory.GetCurrentDirectory(), name)
    if File.Exists folder || Directory.Exists folder then problem $"there is already a file or a folder {name}"
    Directory.CreateDirectory(Path.Combine(folder, "src")) |> ignore
    let write (path: string) (text: string) = File.WriteAllText(Path.Combine(folder, path), text)
    write ".gitignore" "build/\n"
    write fileName $"name = \"{name}\"\n"

    if isLibrary then
        write "src/index.cat" "fn double(n: i32) -> i32 { n * 2 }

module tests {
    import std.testing.{equal}

    @test
    fn doubles_a_number() { equal(double(21), 42) }
}
"
        printfn $"created the library {name}. `purr test` runs its test"
    else
        write "src/main.cat" $"import std.{{print}}

fn main() {{
    print(\"Hello from {name}\")
}}
"
        printfn $"created the program {name}. `purr run` starts it"

    0

let check (options: Compiler.Options) =
    let build = load options.IsLocked
    let target = forProgram build options.Platform
    if Compiler.check build target (forTests build options.Platform) (isProgram build target) then 0 else 1

let build (options: Compiler.Options) =
    let build = load options.IsLocked
    let target = forProgram build options.Platform

    if not (isProgram build target) then
        if Compiler.check build target (forTests build options.Platform) false then
            printfn $"checked {build.Main.Manifest.Name}, which is a library, so there is no program to build"
            0
        else 1
    else
        match Compiler.buildProgram build target options with
        | Some path ->
            printfn $"built {shownPath path}"
            0
        | None -> 1

let run (options: Compiler.Options) (args: string list) =
    let build = load options.IsLocked
    let target = forProgram build options.Platform

    if not (isProgram build target) then
        problem $"{build.Main.Manifest.Name} is a library, so there is nothing to run. A program has a function `main` in a file directly in `{shownPath build.Main.Manifest.Source}`"

    match Compiler.buildProgram build target options with
    | None -> 1
    | Some path ->
        let program, args = commandFor build target path args
        // Ctrl+C is for the program, which can still have something to do.
        Console.CancelKeyPress.Add(fun e -> e.Cancel <- true)
        use p =
            try Process.Start(ProcessStartInfo(program, args, WorkingDirectory = build.Main.Manifest.Folder, UseShellExecute = false))
            with :? ComponentModel.Win32Exception as e -> cannotStart build target e

        p.WaitForExit()
        p.ExitCode

let test (options: Compiler.Options) (jobs: int) (wanted: string option) =
    let build = load options.IsLocked
    let target = forTests build options.Platform

    match Compiler.buildTests build target options with
    | None -> 1
    | Some path ->

    let folder = build.Main.Manifest.Folder

    let start args =
        let program, args = commandFor build target path args
        try Processes.runAndRead program args folder
        with :? ComponentModel.Win32Exception as e -> cannotStart build target e

    let code, list, messages = start []
    if code <> 0 then problem $"the program with the tests could not list them, and ended with the exit code {code}:\n{(list + messages).TrimEnd()}"

    /// The tests in the source folder have the name of the package in front.
    let shown (test: string) =
        let own = build.Main.Id + "."
        if test.StartsWith own then test.Substring own.Length else $"tests.{test}"

    let all = list.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun test -> test, shown test)
    let chosen = match wanted with None -> all | Some part -> all |> Array.filter (fun (_, name) -> name.Contains part)

    match wanted with
    | Some part when chosen.Length = 0 -> problem $"no test has `{part}` in its name"
    | _ when chosen.Length = 0 ->
        printfn "there are no tests"
        0
    | _ ->

    use slots = new SemaphoreSlim(jobs)

    let running =
        chosen |> Array.map (fun (test, name) ->
            task {
                do! slots.WaitAsync()

                try
                    let! result = Tasks.Task.Run(fun () -> start [ test ])
                    return name, result
                finally
                    slots.Release() |> ignore
            })

    let mutable failed = 0

    // In the order of the list, so that the output of two runs can be compared.
    for job in running do
        let name, (code, output, messages) = job.GetAwaiter().GetResult()

        if code = 0 then
            printfn $"ok      {name}"
        else
            failed <- failed + 1
            printfn $"FAILED  {name}"
            let lines = (output + messages).TrimEnd().Split '\n'
            for line in lines do printfn $"""        {line.TrimEnd '\r'}"""
            // Windows and Linux have such codes for programs that crash.
            if code < 0 || code > 2 then printfn $"        it ended with the exit code {code}"

    let count n = if n = 1 then "1 test" else $"{n} tests"
    printfn ""
    if failed = 0 then printfn $"{count chosen.Length} passed" else printfn $"{failed} of {count chosen.Length} failed"
    if failed = 0 then 0 else 1

let update (name: string option) =
    if not (Packages.update (findPackage (Directory.GetCurrentDirectory())) name) then
        printfn "nothing to update"

    0

let tree isLocked =
    let build = load isLocked
    let packages = build.Main :: build.Others @ build.TestOthers |> List.map (fun p -> p.Id, p) |> dict
    let shown = Collections.Generic.HashSet<string>()

    let rec show depth (name: string, id: string) =
        let p = packages[id]
        let own = p.Manifest.Name
        let title = if name = own then own else $"{own} as {name}"

        let origin =
            match p.Origin with
            | LocalFolder -> Path.GetRelativePath(build.Main.Manifest.Folder, p.Manifest.Folder).Replace('\\', '/')
            | FromRepository(_, _, commit) -> Downloads.shortCommit commit

        let isNew = shown.Add id
        let note = if isNew || p.Imports.IsEmpty then "" else ", see above"
        let space = String.replicate depth "  "
        printfn $"{space}{title} ({origin}{note})"
        if isNew then List.iter (show (depth + 1)) p.Imports

    printfn $"{build.Main.Manifest.Name}"
    List.iter (show 1) build.Main.Imports
    let ofTests = build.TestImports |> List.skip (1 + build.Main.Imports.Length)

    if not ofTests.IsEmpty then
        printfn "only for tests"
        List.iter (show 1) ofTests

    0

let describe () =
    printfn $"{Compiler.describe (resolveOffline (findPackage (Directory.GetCurrentDirectory())))}"
    0
