/// The platform that a build is for.
module CatLang.Purr.Targets

open System
open System.IO
open CatLang
open CatLang.Platforms
open CatLang.Purr.Toml
open CatLang.Purr.Manifest
open CatLang.Purr.Packages

type Target =
    { Platform: Platform
      /// It is missing for this computer, about which Clang knows everything.
      Description: PlatformDescription option }

let thisComputer = { Platform = Platforms.thisComputer; Description = None }

/// Stops if a package in a repository uses files outside of it.
let checkFiles (p: Package) (files: PathSetting list) =
    match p.Origin with
    | FromRepository _ ->
        let root = rootOf p.Origin p.Manifest.Folder

        for file in files do
            if not (isInside file.Path root) then fail file.Place "a package in a repository cannot use a folder outside of it"
    | LocalFolder -> ()

/// Finds the description of a platform. `place` is where a manifest names it, and is missing for the command line.
let private find (main: Package) (others: Package list) (name: string) (place: Place option) : Target =
    let described = [ for p in main :: others do for d in p.Manifest.Platforms -> p, d ]

    match described |> List.filter (fun (_, d) -> d.Platform.Name = name) with
    // The description of the package that is built applies, even if others have one too.
    | (p, d) :: rest when p.Id = main.Id || rest.IsEmpty ->
        checkFiles p d.Files
        { Platform = d.Platform; Description = Some d }
    | (first, _) :: (second, d) :: _ ->
        fail d.Place $"the packages {first.Id} and {second.Id} both describe the platform `{name}`. Describe it in the manifest of {main.Manifest.Name} to choose for all packages"
    | _ when name = thisPlatform -> thisComputer
    | _ ->
        let known = thisPlatform :: (described |> List.map (fun (_, d) -> d.Platform.Name)) |> List.distinct |> List.map (fun name -> $"`{name}`")
        let message = $"""no package describes the platform `{name}`. There is {String.concat ", " known}. In a manifest, a platform is described in [platforms.{name}]"""
        match place with Some place -> fail place message | None -> problem message

/// The platform for the program of a package: the one of the command line, or the one of the manifest, or this computer.
let forProgram (build: Build) (wanted: string option) =
    match wanted, build.Main.Manifest.Platform with
    | Some name, _ -> find build.Main build.Others name None
    | None, Some(name, place) -> find build.Main build.Others name (Some place)
    | None, None -> thisComputer

/// The platform for the tests of a package. Without a name, they run on this computer.
let forTests (build: Build) (wanted: string option) =
    match wanted with
    | Some name -> find build.Main (build.Others @ build.TestOthers) name None
    | None -> thisComputer

/// The options of `catc` for the platform, which every command needs.
let options (target: Target) : string list =
    match target.Description with
    | None -> []
    | Some _ ->
        let p = target.Platform

        [ yield! [ "--platform"; p.Name ]
          for name in Option.toList p.Base do yield! [ "--base-platform"; name ]
          for name in Option.toList p.Target do yield! [ "--target"; name ]
          if not p.HasSystem then "--no-system" ]

/// What Clang needs to know for the platform.
let tools (target: Target) : Tools =
    match target.Description with
    | None -> noTools
    | Some d -> { Cpu = d.Cpu; Sysroot = d.Sysroot |> Option.map _.Path; Script = d.Script |> Option.map _.Path }

/// Stops if a file or a folder is missing that Clang needs for the platform. Clang ignores a missing `sysroot`.
let checkTools (target: Target) =
    for d in Option.toList target.Description do
        for folder in Option.toList d.Sysroot do
            if not (Directory.Exists folder.Path) then fail folder.Place $"there is no folder {shownPath folder.Path}"

        for script in Option.toList d.Script do
            if not (File.Exists script.Path) then fail script.Place $"there is no file {shownPath script.Path}"

/// The options of `catc link` for making a program.
let linkOptions (target: Target) : string list =
    let tools = tools target

    [ yield! options target
      for name in Option.toList tools.Cpu do yield! [ "--cpu"; name ]
      for path in Option.toList tools.Sysroot do yield! [ "--sysroot"; path ]
      for path in Option.toList tools.Script do yield! [ "--script"; path ] ]

/// What the name of a program ends with.
let programSuffix (target: Target) =
    let p = target.Platform

    match target.Description with
    | Some { IsBinary = false; Extension = Some extension } -> extension
    | _ when not p.HasSystem -> ".elf"
    | _ -> if p.Is "windows" then ".exe" else ""

/// What the name of a compiled C library starts and ends with, so that the linker finds it.
let libraryName (target: Target) (name: string) =
    let isMicrosoft =
        match target.Platform.Target with
        | None -> OperatingSystem.IsWindows()
        | Some target -> isWindows target && not (isMinGW target)

    if isMicrosoft then $"{name}.lib" else $"lib{name}.a"
