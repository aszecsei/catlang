/// What `purr` knows about the package that contains a file. `purr` is next to the compiler, and is not a part of it.
module CatLang.Packages

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

/// Reads what each library can import, as compiler/README.md describes it. Folders are relative to `folder`.
let librariesFrom (folder: string) (node: JsonNode) : Result<Modules.Libraries, string> =
    let names (node: JsonNode) =
        if isNull node then Map.empty else node.AsObject() |> Seq.map (fun entry -> entry.Key, entry.Value.GetValue<string>()) |> Map.ofSeq

    let shownFolder (node: JsonNode) = match node["shown_folder"] with null -> None | shown -> Some(shown.GetValue<string>())

    let all: Modules.Library list =
        [ for entry in node["libraries"].AsObject() do
              { Modules.Library.Name = entry.Key
                Modules.Library.Folder = Path.GetFullPath(Path.Combine(folder, entry.Value["folder"].GetValue<string>()))
                Modules.Library.Imports = Some(names entry.Value["imports"])
                Modules.Library.ShownFolder = shownFolder entry.Value } ]

    let ofProgram = names node["program"]
    let known = all |> List.map _.Name |> set
    let used = ofProgram :: (all |> List.map (fun l -> defaultArg l.Imports Map.empty))

    let mistake =
        [ for l in all do
              if l.Name = "std" || l.Name = "math" then $"`{l.Name}` is the name of a library of the compiler"
              if not (Directory.Exists l.Folder) then $"there is no folder {l.Folder} for the library {l.Name}"
          for imports in used do
              for KeyValue(name, library) in imports do
                  if name = "std" then "`std` cannot be another library"
                  if not (known.Contains library) then $"there is no library {library}" ]
        |> List.tryHead

    match mistake with
    | Some mistake -> Error mistake
    | None -> Ok { All = all; OfProgram = Some ofProgram; ShownFolder = shownFolder node }

/// Whether an exception means that JSON has another form than expected.
let isWrongForm (e: exn) =
    match e with
    | :? JsonException | :? InvalidOperationException | :? NullReferenceException | :? FormatException -> true
    | _ -> false

type Package =
    { Folder: string
      /// Its name as a library of its tests.
      Id: string
      Source: string
      /// The folder does not have to exist.
      Tests: string
      ForProgram: Modules.Libraries
      ForTests: Modules.Libraries
      /// The platform that its manifest names. It is missing for this computer.
      Platform: Platforms.Platform option }

type Found =
    | NoPackage
    | Package of Package
    /// The folder of a package that `purr` cannot use, and its message.
    | Problem of folder: string * message: string

let private manifest = "catlang.toml"

/// Remembers the answers of `purr`, until a file changes that they depend on.
type Finder() =
    let purr =
        [ "purr.exe"; "purr" ] |> List.map (fun name -> Path.Combine(AppContext.BaseDirectory, name)) |> List.tryFind File.Exists

    /// The last answer for the folder of a package, its time, and the state of the files.
    let answers = Dictionary<string, Found * DateTime * (string * DateTime) list>()

    let stateOf (files: string list) = files |> List.map (fun path -> path, File.GetLastWriteTimeUtc path)

    let ask (program: string) (folder: string) : Found * string list =
        let own = [ manifest; "catlang.lock" ] |> List.map (fun name -> Path.Combine(folder, name))

        let start =
            ProcessStartInfo(
                program, [ "describe" ], WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = UTF8Encoding false,
                StandardErrorEncoding = UTF8Encoding false)

        try
            use p = Process.Start start
            p.StandardInput.Close()
            let output, messages = p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync()

            if not (p.WaitForExit 20000) then
                p.Kill true
                Problem(folder, "`purr` did not answer"), own
            else
                p.WaitForExit()

                if p.ExitCode <> 0 then Problem(folder, messages.Result.Trim()), own
                else
                    let root = JsonNode.Parse output.Result
                    let text (name: string) = root[name].GetValue<string>()

                    let platform =
                        match root["platform"] with
                        | null -> None
                        | p ->
                            let optional (name: string) = match p[name] with null -> None | value -> Some(value.GetValue<string>())
                            Some { Platforms.Platform.Name = p["name"].GetValue<string>(); Platforms.Platform.Base = optional "base"
                                   Platforms.Platform.Target = optional "target"; Platforms.Platform.HasSystem = p["system"].GetValue<bool>() }

                    match librariesFrom folder root["forProgram"], librariesFrom folder root["forTests"] with
                    | Ok forProgram, Ok forTests ->
                        let package =
                            { Folder = folder; Id = text "id"; Source = text "source"; Tests = text "tests"; ForProgram = forProgram; ForTests = forTests
                              Platform = platform }

                        Package package, own @ [ for file in root["files"].AsArray() -> file.GetValue<string>() ]
                    | Error message, _ | _, Error message -> Problem(folder, message), own
        with e when isWrongForm e || (e :? ComponentModel.Win32Exception) ->
            Problem(folder, $"`purr` cannot be asked about this package: {e.Message}"), own

    let rec packageAround (folder: string) =
        if String.IsNullOrEmpty folder then None
        elif File.Exists(Path.Combine(folder, manifest)) then Some folder
        else packageAround (Path.GetDirectoryName folder)

    /// The package around a file.
    member _.Find(path: string) : Found =
        match purr, packageAround (Path.GetDirectoryName path) with
        | Some program, Some folder ->
            let isCurrent, last =
                match answers.TryGetValue folder with
                | true, (answer, time, state) ->
                    // What was wrong can be in another file, such as the manifest of a dependency.
                    let isOld = match answer with Problem _ -> DateTime.UtcNow - time > TimeSpan.FromSeconds 5.0 | _ -> false
                    not isOld && stateOf (List.map fst state) = state, answer
                | _ -> false, NoPackage

            if isCurrent then last
            else
                let answer, files = ask program folder
                answers[folder] <- (answer, DateTime.UtcNow, stateOf files)
                answer
        | _ -> NoPackage
