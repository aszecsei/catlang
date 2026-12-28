/// The C libraries that packages provide, and the C code of platforms: ready-made files, and C code to compile.
module CatLang.Purr.CLibraries

open System
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open CatLang
open CatLang.Purr.Toml
open CatLang.Purr.Manifest
open CatLang.Purr.Packages
open CatLang.Purr.Targets

/// The descriptions that a build uses, by the names in `@link`.
let find (target: Target) (main: Package) (others: Package list) : IDictionary<string, CLibrary> =
    let found = Dictionary<string, CLibrary * string>()

    for p in main :: others do
        for library in p.Manifest.CLibraries |> List.choose (cLibraryFor target.Platform.Names) do
            checkFiles p library.Files

            match found.TryGetValue library.Name with
            // The description of the package that is built applies everywhere.
            | true, (_, owner) when owner = main.Id -> ()
            | true, (_, owner) ->
                fail library.Place $"the packages {owner} and {p.Id} both describe the C library `{library.Name}`. Describe it in the manifest of {main.Manifest.Name} to choose for all packages"
            | _ -> found.Add(library.Name, (library, p.Id))

    dict [ for KeyValue(name, (library, _)) in found -> name, library ]

/// The files that a path stands for. Its last part can contain `*`.
let private filesOf (file: PathSetting) =
    let folder, name = Path.GetDirectoryName file.Path, Path.GetFileName file.Path

    let files =
        if not (Directory.Exists folder) then []
        elif name.Contains '*' then
            let pattern = Regex("^" + Regex.Escape(name).Replace(@"\*", ".*") + "$")
            Directory.GetFiles folder |> Array.filter (fun path -> pattern.IsMatch(Path.GetFileName path)) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList
        elif File.Exists file.Path then [ file.Path ]
        else []

    if files.IsEmpty then fail file.Place $"there is no file {shownPath file.Path}"
    files

let private clang = match Environment.GetEnvironmentVariable "CATC_CLANG" with null | "" -> "clang" | path -> path

let private runClang args =
    try
        Processes.runAndRead clang args (Directory.GetCurrentDirectory())
    with :? Win32Exception -> problem $"C code needs Clang, and `purr` could not start `{clang}`: https://llvm.org"

/// The program that joins compiled files to a library. Clang comes with one, but not on every system.
let private archiver =
    lazy
        (let _, output, _ = runClang [ "--print-prog-name=llvm-ar" ]
         let path = output.Trim()
         if Path.IsPathRooted path then path else "ar")

let private clangVersion = lazy (let _, output, _ = runClang [ "--version" ] in output)

let private hashOf (bytes: byte array) = Convert.ToHexStringLower(SHA256.HashData bytes)

/// The files that a compiled file depends on, from the text that Clang writes for `make`.
let private dependencies (text: string) =
    [ for m in Regex.Matches(text, @"(?:\\[ #]|\S)+") do
          if m.Value <> "\\" && m.Value <> "x:" then m.Value.Replace(@"\ ", " ").Replace(@"\#", "#").Replace("$$", "$") ]

/// Whether a file contains assembly code. As usual, `.S` uses the preprocessor of C and `.s` does not, because `#` can start
/// a comment there.
let private isAssembly (path: string) = (Path.GetExtension path).ToLowerInvariant() = ".s"
let private isPlainAssembly (path: string) = Path.GetExtension path = ".s"

/// The files that assembly code includes with commands of its own. Clang does not list them.
let private contained (folders: string list) (files: string list) =
    [ for file in files do
          if isAssembly file then
              for m in Regex.Matches(File.ReadAllText file, "\\.(?:incbin|include)\\s+\"([^\"]+)\"") do
                  yield! folders |> List.map (fun folder -> Path.GetFullPath(Path.Combine(folder, m.Groups[1].Value))) |> List.filter File.Exists |> List.truncate 1 ]

/// Compiles C and assembly code, as far as something has changed. The result is the compiled files, and whether one of them
/// is new. `what` is the name of the code for messages.
let private compile (target: Target) (folder: string) (what: string) (library: CLibrary) =
    Directory.CreateDirectory folder |> ignore
    let shared = match target.Description with Some d -> d.Code | None -> { library with Include = []; Defines = [] }
    // The code of the platform itself already has them.
    let shared = if obj.ReferenceEquals(shared, library) then { shared with Include = []; Defines = [] } else shared
    let including = library.Include @ shared.Include

    for i in including do
        if not (Directory.Exists i.Path) then fail i.Place $"there is no folder {shownPath i.Path}"

    let sources = library.Sources |> List.collect (fun s -> filesOf s |> List.map (fun path -> path, s.Place)) |> List.distinctBy fst

    for path, place in sources do
        if Path.GetExtension path <> ".c" && not (isAssembly path) then
            fail place $"{shownPath path} is not C code, which ends with .c, or assembly code, which ends with .s or .S. Other languages need ready-made files"

    let settings =
        [ "-c"; "-O2"; "-w"
          yield! Platforms.compilerOptions target.Platform (tools target)
          for name, value in shared.Defines @ library.Defines do $"-D{name}={value}"
          for i in including do $"-I{i.Path}" ]

    /// Everything that a result depends on, except for the files.
    let command = String.concat "\n" (clangVersion.Value :: settings)

    /// The state of the files that a result depends on.
    let stateOf (files: string list) =
        String.concat "\n" (command :: [ for file in files -> $"{file} {hashOf (File.ReadAllBytes file)}" ])

    let compileFile (source: string, _) =
        let name = $"{Path.GetFileNameWithoutExtension source}-{(hashOf (Encoding.UTF8.GetBytes source)).Substring(0, 8)}"
        let result, record = Path.Combine(folder, name + ".o"), Path.Combine(folder, name + ".txt")
        let list = Path.Combine(folder, name + ".d")
        let own = Path.GetDirectoryName source

        /// All files that the result depends on, if they exist.
        let files () =
            // Clang writes the list with the preprocessor, which does not see these.
            let files = if isPlainAssembly source then [ source ] else dependencies (File.ReadAllText list)
            if List.forall File.Exists files then Some(files @ contained (own :: (including |> List.map _.Path)) files) else None

        let isCurrent =
            File.Exists result && File.Exists record && (isPlainAssembly source || File.Exists list)
            && (match files () with Some files -> File.ReadAllText record = stateOf files | None -> false)

        if isCurrent then result, false, None
        else
            // Without it, the next build does not trust a result that is not complete.
            File.Delete record

            // Assembly code finds the files next to it.
            let language = if isAssembly source then [ $"-I{own}" ] else []

            match runClang (settings @ language @ [ source; "-o"; result; "-MMD"; "-MF"; list; "-MT"; "x" ]) with
            | 0, _, _ ->
                files () |> Option.iter (fun files -> File.WriteAllText(record, stateOf files))
                result, true, None
            | _, output, messages -> result, false, Some(output + messages)

    let compiled = Async.Parallel(sources |> List.map (fun source -> async { return compileFile source }), Environment.ProcessorCount) |> Async.RunSynchronously

    match compiled |> Array.tryPick (fun (_, _, problem) -> problem) with
    | Some messages -> problem $"could not compile {what}:\n{messages.TrimEnd()}"
    | None -> ()

    [ for result, _, _ in compiled -> result ], compiled |> Array.exists (fun (_, isNew, _) -> isNew)

/// Compiles the C code of a library, and gives the folder with the result.
let private compileLibrary (target: Target) (buildFolder: string) (library: CLibrary) =
    let folder = Path.Combine(buildFolder, "c", library.Name)
    let results, isNew = compile target folder $"the C library `{library.Name}`" library
    let output = Path.Combine(folder, libraryName target library.Name)
    let list = Path.Combine(folder, "library.txt")
    let contents = String.concat "\n" results

    if isNew || not (File.Exists output && File.Exists list && File.ReadAllText list = contents) then
        File.Delete list
        File.Delete output

        try
            match Processes.runAndRead archiver.Value ("rcs" :: output :: results) folder with
            | 0, _, _ -> File.WriteAllText(list, contents)
            | _, _, messages -> problem $"could not put the C library `{library.Name}` together:\n{messages.TrimEnd()}"
        with :? Win32Exception -> problem $"C code needs `llvm-ar`, which is a part of LLVM, or `ar`. Neither was found"

    folder

/// Compiles the code that every program for a platform contains, and gives the compiled files.
let platformCode (target: Target) (buildFolder: string) : string list =
    match target.Description with
    | None -> []
    | Some d -> fst (compile target (Path.Combine(buildFolder, "platform")) $"the code of the platform `{target.Platform.Name}`" d.Code)

/// Prepares the libraries that a program uses, and gives the folders for the linker. `output` is the folder of the program.
let prepare (target: Target) (buildFolder: string) (output: string) (libraries: IDictionary<string, CLibrary>) (used: string list) : string list =
    [ for name in used do
          match libraries.TryGetValue name with
          | false, _ -> ()
          | true, library ->
              match library.Folder with
              | Some folder ->
                  if not (Directory.Exists folder.Path) then fail folder.Place $"there is no folder {shownPath folder.Path}"
                  folder.Path
              | None -> compileLibrary target buildFolder library

              for path in List.collect filesOf library.Copy do
                  let target = Path.Combine(output, Path.GetFileName path)
                  // A program that is running can use the file, which cannot be replaced then.
                  if not (File.Exists target && File.ReadAllBytes(target).AsSpan().SequenceEqual(ReadOnlySpan(File.ReadAllBytes path))) then
                      File.Copy(path, target, true) ]
