/// Calls `catc`.
module CatLang.Purr.Compiler

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open CatLang.Purr.Toml
open CatLang.Purr.Packages
open CatLang.Purr.Processes
open CatLang.Purr.Targets

let suffix = if OperatingSystem.IsWindows() then ".exe" else ""

/// How messages of a running program show the folder with the code of a package. They are part of the program, so they
/// don't contain the full path, and a downloaded package starts with its name.
let private shownFolder (build: Build) (p: Package) (folder: string) =
    let from (start: string) = Path.GetRelativePath(start, folder).Replace('\\', '/')
    let isFar = Path.IsPathRooted(from build.Main.Manifest.Folder) // on another drive

    match p.Origin, from p.Manifest.Folder with
    | LocalFolder, _ when not isFar -> match from build.Main.Manifest.Folder with "." -> "" | path -> path
    | _, "." -> p.Id
    | _, path -> $"{p.Id}/{path}"

/// What the code in `folder` and each package can import, in the form for `--libraries`.
let private describeLibraries build (folder: string) (imports: (string * string) list) (packages: Package list) =
    let names (list: (string * string) list) =
        let all = JsonObject()
        for name, id in list do all.Add(name, JsonValue.Create id)
        all

    let libraries = JsonObject()

    for p in packages do
        let library = JsonObject()
        library.Add("folder", JsonValue.Create p.Manifest.Source)
        library.Add("shown_folder", JsonValue.Create(shownFolder build p p.Manifest.Source))
        library.Add("imports", names p.Imports)
        libraries.Add(p.Id, library)

    let root = JsonObject()
    root.Add("program", names imports)
    root.Add("shown_folder", JsonValue.Create(shownFolder build build.Main folder))
    root.Add("libraries", libraries)
    root

let private writeLibraries (path: string) build folder imports packages =
    let root = describeLibraries build folder imports packages
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, root.ToJsonString(JsonSerializerOptions(WriteIndented = true)))

/// `purr` gives full paths to `catc`, and the user wants to read the ones from the current folder.
let private shorten (text: string) =
    let current = Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()) + string Path.DirectorySeparatorChar
    let text = Regex.Replace(text, "(?m)^" + Regex.Escape current, "")
    // The advice of `catc` is an option that `purr` does not have.
    Regex.Replace(text, "(the program needs the C library `(.+?)`, which was not found)\\. `-L`.*", "$1. No package describes where it is for this platform, or its folder does not contain it. In a manifest, it is described in [c.$2]")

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

type Options =
    { IsRelease: bool
      CheckOverflow: bool
      /// Whether the recorded versions cannot change.
      IsLocked: bool
      /// The platform to build for, instead of the one in the manifest.
      Platform: string option }

let private flags (options: Options) =
    [ if options.IsRelease then "--release"
      if options.CheckOverflow then "--check-overflow" ]

/// A debug build is for a debugger too, which needs the lines of the program in the C code and in the program.
let private lineFlags (options: Options) = if options.IsRelease then [] else [ "-g" ]

/// The folder for the results of a package. A platform that a package describes has a folder of its own.
let private buildFolder (build: Build) target =
    let folder = Path.Combine(build.Main.Manifest.Folder, "build")
    if target.Description.IsSome then Path.Combine(folder, target.Platform.Name) else folder

let private outputFolder build target options =
    let folder = Path.Combine(buildFolder build target, (if options.IsRelease then "release" else "debug"))
    Directory.CreateDirectory folder |> ignore
    folder

/// The arguments for the program of a package.
let private program (build: Build) target =
    let libraries = Path.Combine(buildFolder build target, "libraries.json")
    writeLibraries libraries build build.Main.Manifest.Source build.Main.Imports build.Others
    [ build.Main.Manifest.Source; "--libraries"; libraries ] @ Targets.options target

let private packagesForTests (build: Build) = build.Main :: build.Others @ build.TestOthers

/// Everything that an editor needs to know about a package, for `catc lsp`.
let describe (build: Build) =
    let manifest = build.Main.Manifest
    let root = JsonObject()
    root.Add("id", JsonValue.Create build.Main.Id)
    root.Add("source", JsonValue.Create manifest.Source)
    let tests = defaultArg manifest.Tests (Path.Combine(manifest.Folder, "tests"))
    root.Add("tests", JsonValue.Create tests)
    root.Add("forProgram", describeLibraries build manifest.Source build.Main.Imports build.Others)
    root.Add("forTests", describeLibraries build tests build.TestImports (packagesForTests build))
    let target = forProgram build None

    if target.Description.IsSome then
        let p = target.Platform
        let platform = JsonObject()
        platform.Add("name", JsonValue.Create p.Name)
        for name in Option.toList p.Base do platform.Add("base", JsonValue.Create name)
        for name in Option.toList p.Target do platform.Add("target", JsonValue.Create name)
        platform.Add("system", JsonValue.Create p.HasSystem)
        root.Add("platform", platform)

    // The answer depends on these. Downloads never change.
    let files = JsonArray()

    for p in packagesForTests build do
        if p.Origin = LocalFolder then files.Add(JsonValue.Create(Path.Combine(p.Manifest.Folder, Manifest.fileName)))

    root.Add("files", files)
    root.ToJsonString()

/// The arguments for the tests in a folder, and for those in the source folder of a package. For them, the package is a library.
let private testsIn (tests: string option) (build: Build) target =
    let libraries = Path.Combine(buildFolder build target, "test_libraries.json")

    let folder =
        tests |> Option.defaultWith (fun () ->
            let empty = Path.Combine(buildFolder build target, "no_tests")
            Directory.CreateDirectory empty |> ignore
            empty)

    writeLibraries libraries build folder build.TestImports (packagesForTests build)
    [ folder; "--tests-of"; build.Main.Id; "--libraries"; libraries ] @ Targets.options target

/// The arguments for all tests of a package.
let private tests (build: Build) target = testsIn build.Main.Manifest.Tests build target

/// Builds a program, and gives its path. `catc` first writes it in C, which says what C libraries it needs. This way, only
/// those have to be compiled.
let private buildAs (name: string) (build: Build) target options hasConsole args (others: Package list) =
    checkTools target
    let libraries = CLibraries.find target build.Main others
    let folder = outputFolder build target options
    let code, output = Path.Combine(folder, name + ".c"), Path.Combine(folder, name + programSuffix target)

    if not (catc [ "emit-c" :: args @ [ "-o"; code ] @ flags options @ lineFlags options ]) then None
    else
        let used = CatLang.Program.librariesOf (File.ReadLines code |> Seq.head)
        let folders = CLibraries.prepare target (buildFolder build target) folder libraries used
        let parts = CLibraries.platformCode target (buildFolder build target)

        let link =
            "link" :: code :: parts @ "-o" :: output :: (if options.IsRelease then [ "--release" ] else [])
            @ (if hasConsole then [] else [ "--no-console" ])
            @ lineFlags options
            @ linkOptions target
            @ (folders |> List.collect (fun folder -> [ "-L"; folder ]))

        if not (catc [ link ]) then None
        else
            match target.Description with
            | Some { IsBinary = true; Extension = extension } ->
                let binary = Path.Combine(folder, name + defaultArg extension ".bin")
                Binary.write output binary
                Some binary
            | _ -> Some output

/// Builds the program of a package.
let buildProgram (build: Build) target options =
    let hasConsole =
        match build.Main.Manifest.Console with
        | Manifest.AllBuilds -> true
        | Manifest.DebugBuilds -> not options.IsRelease
        | Manifest.NoBuilds -> false

    buildAs build.Main.Manifest.Name build target options hasConsole (program build target) build.Others

/// Builds the program that runs the tests of a package. It always has a console, because `purr` reads what it writes.
let buildTests (build: Build) target options =
    buildAs $"{build.Main.Manifest.Name}.tests" build target options true (tests build target) (build.Others @ build.TestOthers)

/// Checks a package for its platform, and its `tests` folder for the platform on which the tests run. If the package is a
/// program, its function `main` needs a check of its own.
/// The messages of the tests come first, because they also know the packages that only the tests can import.
let check (build: Build) (target: Target) (testTarget: Target) isProgram =
    catc [ if testTarget.Platform = target.Platform then
               "check" :: tests build target
           else
               if build.Main.Manifest.Tests.IsSome then "check" :: tests build testTarget
               "check" :: testsIn None build target
           if isProgram then "check" :: program build target ]
