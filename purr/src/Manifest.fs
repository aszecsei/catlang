/// The file `catlang.toml` of a package.
module CatLang.Purr.Manifest

open System
open System.IO
open CatLang
open CatLang.Syntax
open CatLang.Purr.Toml

let fileName = "catlang.toml"

type Source =
    /// The full path of a folder.
    | Folder of string
    | Git

type Dependency =
    { Source: Source
      /// The name after `as`.
      Name: string option
      Place: Place }

type Manifest =
    { Name: string
      /// The folder that contains the manifest. This and the other paths are full paths.
      Folder: string
      Source: string
      /// It is missing if the package has no such folder.
      Tests: string option
      Dependencies: Dependency list
      TestDependencies: Dependency list }

/// Whether an `import` can contain a name.
let isName (name: string) =
    match Parser.parseFile 0 $"module {name} {{}}\n" with
    | [ { Declaration = Module(found, []) } ], [] -> found.Text = name
    | _ -> false

/// Why a package cannot have a name, or a dependency cannot.
let nameProblem (name: string) =
    if name = "std" then Some "`std` is the name of the standard library"
    elif not (isName name) then Some $"`{name}` cannot be used in an `import`. A name is made of letters, digits, and `_`, does not start with a digit, and is not a keyword"
    else None

/// Whether two paths are the same, or the first one is in the second one.
let isInside (path: string) (folder: string) =
    let relative = Path.GetRelativePath(folder, path)
    relative = "." || not (relative = ".." || relative.StartsWith(".." + string Path.DirectorySeparatorChar) || Path.IsPathRooted relative)

let private text (what: string) (value: Value) =
    match value.Kind with
    | Text text -> text
    | _ -> fail value.Place $"{what} must be a text in quotes"

/// Reads a path, which has the same form on every platform.
let private folderPath (what: string) (start: string) (value: Value) =
    let path = text what value
    if path.Contains '\\' then fail value.Place "write `/` instead of `\\`, so that the path works on every platform"
    if path = "" then fail value.Place $"{what} is empty. `.` is the folder of the manifest"
    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(start, path)))

/// The settings of a table, none of which can be unknown.
let private settings (what: string) (known: string list) (value: Value) =
    match value.Kind with
    | Table table ->
        for KeyValue(name, setting) in table do
            if not (List.contains name known) then
                let list = known |> List.map (fun name -> $"`{name}`") |> String.concat ", "
                fail setting.Name $"{what} has no setting `{name}`. The settings are {list}"

        fun name -> match table.TryGetValue name with | true, setting -> Some setting | _ -> None
    | _ -> fail value.Place $"{what} is written in braces, as in {{ path = \"../physics\" }}"

let private dependency (folder: string) isMain (value: Value) =
    let find = settings "a dependency" [ "git"; "tag"; "branch"; "commit"; "folder"; "path"; "as" ] value
    let versions = [ "tag"; "branch"; "commit" ] |> List.choose (fun name -> find name |> Option.map (fun s -> name, s))
    for name in [ "git"; "tag"; "branch"; "commit"; "folder" ] do find name |> Option.iter (fun s -> text $"`{name}`" s.Value |> ignore)

    match find "git", versions, find "folder" with
    | None, (name, s) :: _, _ -> fail s.Name $"`{name}` is a version in a repository, so it needs `git`"
    | None, _, Some s -> fail s.Name "`folder` is a folder in a repository, so it needs `git`. Write the whole path in `path`"
    | _, _ :: (_, second) :: _, _ -> fail second.Name "a dependency has at most one of `tag`, `branch`, and `commit`"
    | _ -> ()

    let name =
        find "as" |> Option.map (fun s ->
            let name = text "`as`" s.Value
            nameProblem name |> Option.iter (fail s.Value.Place)
            name)

    let source =
        match find "git", find "path" with
        // Only the package that is built can use a local folder instead of a repository.
        | Some _, Some _ when not isMain -> Git
        | _, Some path -> Folder(folderPath "`path`" folder path.Value)
        | Some _, None -> Git
        | None, None -> fail value.Place "a dependency needs `git` or `path`"

    { Source = source; Name = name; Place = value.Place }

/// The folders in a folder that contain a manifest, without the ones in them.
let rec private packagesIn (folder: string) : string seq =
    seq {
        for inner in Directory.EnumerateDirectories folder do
            if File.Exists(Path.Combine(inner, fileName)) then yield inner
            // `.git` and similar folders contain no code.
            elif not ((Path.GetFileName inner).StartsWith '.') then yield! packagesIn inner
    }

/// Reads the manifest in a folder. `isMain` is for the package that is built.
let read isMain (folder: string) : Manifest =
    let path = Path.Combine(folder, fileName)
    let content = Toml.read path
    let find = settings "a package" [ "name"; "source"; "tests"; "dependencies"; "test_dependencies"; "c" ] content

    let name =
        match find "name" with
        | None -> fail content.Place "the package needs a name, as in name = \"my_game\""
        | Some s ->
            let name = text "the name" s.Value
            nameProblem name |> Option.iter (fail s.Value.Place)
            name

    let shown (path: string) = Path.GetRelativePath(folder, path).Replace('\\', '/')

    /// A folder of the package, and the place of its setting.
    let ownFolder setting usual =
        match find setting with
        | None -> Path.Combine(folder, usual), None
        | Some s ->
            let path = folderPath $"`{setting}`" folder s.Value
            if not (isInside path folder) then fail s.Value.Place $"`{setting}` must be a folder in the package"
            if not (Directory.Exists path) then fail s.Value.Place $"there is no folder `{shown path}`"
            path, Some s.Value.Place

    let source, sourcePlace = ownFolder "source" "src"
    let tests, testsPlace = ownFolder "tests" "tests"
    let hasTests = Directory.Exists tests
    let first = content.Place

    if not (Directory.Exists source) then
        fail first $"the package has no folder `src`. If its code is somewhere else, name the folder, as in source = \".\""

    if hasTests && (isInside tests source || isInside source tests) then
        let place = testsPlace |> Option.orElse sourcePlace |> Option.defaultValue first
        fail place $"the folder with the code, `{shown source}`, and the one with the tests, `{shown tests}`, cannot contain each other"

    for owner, place in [ source, sourcePlace; (if hasTests then tests else source), testsPlace ] do
        match Seq.tryHead (packagesIn owner) with
        | Some other -> fail (defaultArg place first) $"the folder `{shown owner}` contains another package, `{shown other}`, which would become a part of this one"
        | None -> ()

    let dependencies setting =
        match find setting with
        | None -> []
        | Some { Value = { Kind = List all } } -> all |> List.map (dependency folder isMain)
        | Some s -> fail s.Value.Place $"`{setting}` is a list, as in {setting} = [{{ path = \"../physics\" }}]"

    match find "c" with
    | Some s -> fail s.Name "`purr` cannot provide C libraries yet"
    | None -> ()

    { Name = name
      Folder = folder
      Source = source
      Tests = if hasTests then Some tests else None
      Dependencies = dependencies "dependencies"
      TestDependencies = dependencies "test_dependencies" }

/// The folder of the package around a folder.
let rec findPackage (folder: string) =
    if File.Exists(Path.Combine(folder, fileName)) then folder
    else
        match Path.GetDirectoryName folder with
        | null -> problem $"there is no {fileName} in this folder or in one above it. `purr new my_game` creates a package"
        | above -> findPackage above
