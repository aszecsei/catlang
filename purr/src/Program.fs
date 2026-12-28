/// The command line of `purr`.
module CatLang.Purr.Program

open System
open System.Text
open CatLang.Purr.Toml

let private usage =
    """usage: purr <command> [options]
       purr --help | --version

commands:
  new <name>        create a package with a program, in a folder with this name. `--library` creates a library instead
  run               build the program of the package and run it. What follows `--` are arguments for the program
  build             build the program, in build/debug or build/release. A library is only checked. For another platform, these
                    are folders in build/<platform>
  check             report the mistakes in the code and in the tests
  test [part]       run the tests, or only the ones with this text in their name
  update [package]  move all dependencies from Git to their newest commits, or only one of them
  tree              show all dependencies, and which package needs them
  describe          print what an editor needs to know about the package. It downloads and changes nothing

options for run, build, and test:
  --release         optimize the program, and leave out the checks of debug builds
  --check-overflow  stop the program if an integer operation overflows
  --jobs <n>        how many tests run at the same time (only for test)

options for run, build, check, and test:
  --platform <name> the platform to build for, which a package describes. Without it, it is the one that `platform` in the
                    manifest names, or this computer. Without it, tests always run on this computer, and
                    `check` checks the folder with the tests for it

option for run, build, check, test, and tree:
  --locked          stop if catlang.lock would have to change

The commands work in every folder inside a package. A package is a folder with a file catlang.toml."""

/// The version with the start of the commit that `purr` was built from, in the same form as the one of `catc`.
let private version =
    let assembly = Reflection.Assembly.GetExecutingAssembly()
    let text = Reflection.CustomAttributeExtensions.GetCustomAttribute<Reflection.AssemblyInformationalVersionAttribute>(assembly).InformationalVersion

    match text.IndexOf '+' with
    | -1 -> text
    | i -> $"{text.Substring(0, i)} ({text.Substring(i + 1, min 7 (text.Length - i - 1))})"

type private Arguments = { Words: string list; IsLibrary: bool; Options: Compiler.Options; Jobs: int option }

/// Reads the arguments of a command that has only the options in `allowed`.
let private read command (allowed: string list) args =
    let rec go (a: Arguments) args =
        match args with
        | [] -> { a with Words = List.rev a.Words }
        | (option: string) :: _ when option.StartsWith '-' && not (List.contains option allowed) -> problem $"`purr {command}` has no option {option}"
        | "--library" :: rest -> go { a with IsLibrary = true } rest
        | "--release" :: rest -> go { a with Options.IsRelease = true } rest
        | "--locked" :: rest -> go { a with Options.IsLocked = true } rest
        | "--check-overflow" :: rest -> go { a with Options.CheckOverflow = true } rest
        | "--platform" :: rest ->
            match rest with
            | name :: rest when not (name.StartsWith '-') -> go { a with Options.Platform = Some name } rest
            | _ -> problem "--platform needs the name of a platform, as in --platform gba"
        | "--jobs" :: rest ->
            match rest with
            | n :: rest when fst (Int32.TryParse n) && int n > 0 -> go { a with Jobs = Some(int n) } rest
            | _ -> problem "--jobs needs a number, as in --jobs 4"
        | word :: rest -> go { a with Words = word :: a.Words } rest

    go { Words = []; IsLibrary = false; Options = { IsRelease = false; CheckOverflow = false; IsLocked = false; Platform = None }; Jobs = None } args

let private run (args: string list) =
    let args, programArgs =
        match List.tryFindIndex ((=) "--") args with
        | Some i -> List.truncate i args, Some(List.skip (i + 1) args)
        | None -> args, None

    let checking = [ "--platform"; "--locked" ]
    let building = "--release" :: "--check-overflow" :: checking

    match args with
    | [ "--help" ] | [ "-h" ] ->
        printfn $"{usage}"
        0
    | [ "--version" ] ->
        printfn $"purr {version}"
        0
    | command :: _ when programArgs.IsSome && command <> "run" -> problem "only `purr run` passes arguments after `--` to a program"
    | "new" :: rest ->
        match read "new" [ "--library" ] rest with
        | { Words = [ name ] } as a -> Commands.newPackage a.IsLibrary name
        | _ -> problem "`purr new` needs one name, as in purr new my_game"
    | "test" :: rest ->
        match read "test" ("--jobs" :: building) rest with
        | { Words = [] | [ _ ] } as a -> Commands.test a.Options (defaultArg a.Jobs Environment.ProcessorCount) (List.tryHead a.Words)
        | _ -> problem "`purr test` takes one part of a name"
    | "update" :: rest ->
        match read "update" [] rest with
        | { Words = [] | [ _ ] } as a -> Commands.update (List.tryHead a.Words)
        | _ -> problem "`purr update` takes the name of one package"
    | "tree" :: rest when (read "tree" [ "--locked" ] rest).Words.IsEmpty -> Commands.tree (read "tree" [ "--locked" ] rest).Options.IsLocked
    | "check" :: rest when (read "check" checking rest).Words.IsEmpty -> Commands.check (read "check" checking rest).Options
    | "build" :: rest when (read "build" building rest).Words.IsEmpty -> Commands.build (read "build" building rest).Options
    | "run" :: rest ->
        match read "run" building rest with
        | { Words = [] } as a -> Commands.run a.Options (defaultArg programArgs [])
        | a -> problem $"`purr run` runs the program of the package. Arguments for the program come after `--`, as in purr run -- {a.Words.Head}"
    | "describe" :: rest when (read "describe" [] rest).Words.IsEmpty -> Commands.describe ()
    | (("check" | "build" | "tree" | "describe") as command) :: _ -> problem $"`purr {command}` takes no names. It is for the package around the current folder"
    | _ -> problem usage

[<EntryPoint>]
let main args =
    Console.OutputEncoding <- UTF8Encoding false

    try
        run (List.ofArray args)
    with
    | Problem message ->
        eprintfn $"{message}"
        1
    | :? IO.IOException | :? UnauthorizedAccessException as e ->
        eprintfn $"{e.Message}"
        1
