/// The file `catlang.toml` of a package.
module CatLang.Purr.Manifest

open System
open System.IO
open System.Text.RegularExpressions
open CatLang
open CatLang.Syntax
open CatLang.Purr.Toml
open CatLang.Purr.Downloads

let fileName = "catlang.toml"

type Source =
    /// The full path of a folder.
    | Folder of string
    /// `folder` is the one of the package in the repository, and is empty for its root.
    | Repository of address: string * folder: string * Version option

type Dependency =
    { Source: Source
      /// The folder to use instead of the repository, in the package that is built.
      Override: string option
      /// The name after `as`.
      Name: string option
      Place: Place }

/// A full path, and the place of its setting.
type PathSetting = { Path: string; Place: Place }

/// A C library, as this platform needs it. It has either `Folder` or `Sources`.
type CLibrary =
    { /// The name in `@link`.
      Name: string
      Place: Place
      /// Where the ready-made library is.
      Folder: PathSetting option
      /// The files to put next to the finished program.
      Copy: PathSetting list
      Sources: PathSetting list
      Include: PathSetting list
      Defines: (string * string) list }

    member l.Files = Option.toList l.Folder @ l.Copy @ l.Sources @ l.Include

type Manifest =
    { Name: string
      /// The folder that contains the manifest. This and the other paths are full paths.
      Folder: string
      Source: string
      /// It is missing if the package has no such folder.
      Tests: string option
      Dependencies: Dependency list
      TestDependencies: Dependency list
      CLibraries: CLibrary list }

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

    let version =
        versions |> List.tryHead |> Option.map (fun (kind, s) ->
            let name = text $"`{kind}`" s.Value

            match kind with
            | _ when name = "" -> fail s.Value.Place $"`{kind}` is empty"
            | "tag" -> Tag name
            | "branch" -> Branch name
            | _ ->
                let name = name.ToLowerInvariant()
                if not (isCommit name) then fail s.Value.Place "a commit has at least 4 characters, which are digits and the letters from a to f"
                Commit name)

    /// The folder in the repository, in only one form.
    let inner () =
        match find "folder" with
        | None -> ""
        | Some s ->
            let root = Path.GetFullPath(Path.Combine(folder, "repository"))
            let path = folderPath "`folder`" root s.Value
            if not (isInside path root) then fail s.Value.Place "`folder` must be a folder in the repository"
            match Path.GetRelativePath(root, path).Replace('\\', '/') with "." -> "" | path -> path

    let path = find "path" |> Option.map (fun s -> folderPath "`path`" folder s.Value)

    let source, override' =
        match find "git" with
        | Some s ->
            let address = text "`git`" s.Value

            if address.StartsWith '-' || address.StartsWith '.' || not (address.Contains ':' || address.StartsWith '/') then
                fail s.Value.Place "`git` is the whole address of a repository, as in https://example.com/ann/physics. `path` is for a local folder"

            // Only the package that is built can use a local folder instead of a repository.
            Repository(address, inner (), version), (if isMain then path else None)
        | None ->
            match path with
            | Some path -> Folder path, None
            | None -> fail value.Place "a dependency needs `git` or `path`"

    { Source = source; Override = override'; Name = name; Place = value.Place }

let private cSettings = [ "folder"; "copy"; "sources"; "include"; "defines" ]

/// Reads the description of a C library. It is missing if there is none for this platform.
let private cLibrary (folder: string) (name: string) (setting: Setting) : CLibrary option =
    if not (Regex.IsMatch(name, @"^\w[\w.+-]*$")) then fail setting.Name $"`{name}` cannot be the name of a C library"

    let read (settings: Entries) : CLibrary =
        let find name = match settings.TryGetValue name with | true, (s: Setting) -> Some s.Value | _ -> None
        let path what value = { Path = folderPath $"`{what}`" folder value; Place = value.Place }

        let paths what =
            match find what with
            | None -> []
            | Some { Kind = List all } -> all |> List.map (path what)
            | Some value -> fail value.Place $"`{what}` is a list, as in {what} = [\"c/a.txt\"]"

        { Name = name
          Place = setting.Name
          Folder = find "folder" |> Option.map (path "folder")
          Copy = paths "copy"
          Sources = paths "sources"
          Include = paths "include"
          Defines =
            match find "defines" with
            | None -> []
            | Some { Kind = Table all } ->
                [ for KeyValue(name, s) in all do
                      if not (Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) then fail s.Name $"`{name}` cannot be the name of a macro"
                      name, text "the value of a macro" s.Value ]
            | Some value -> fail value.Place "`defines` is written in braces, as in { MAX_SIZE = \"16\" }" }

    match setting.Value.Kind with
    | Table table ->
        /// The settings for each platform.
        let platforms =
            [ for KeyValue(name, s) in table do
                  if not (List.contains name cSettings) then
                      match s.Value.Kind with
                      | Table inner when Regex.IsMatch(name, "^[A-Za-z0-9_-]+$") ->
                          for KeyValue(other, s) in inner do
                              if not (List.contains other cSettings) then
                                  fail s.Name $"""a C library has no setting `{other}`. The settings are {cSettings |> List.map (sprintf "`%s`") |> String.concat ", "}"""
                          name, read inner
                      | _ -> fail s.Name $"""a C library has no setting `{name}`. The settings are {cSettings |> List.map (sprintf "`%s`") |> String.concat ", "}, and a table for each platform""" ]

        let general = read table
        let provides (l: CLibrary) = l.Folder.IsSome || not l.Sources.IsEmpty
        if not (List.exists provides (general :: List.map snd platforms)) then
            fail setting.Name $"the C library `{name}` needs `folder` for ready-made files, or `sources` for C code"

        let all = general :: (platforms |> List.filter (fun (name, _) -> name = Platforms.thisPlatform) |> List.map snd)

        let library =
            { general with
                Folder = all |> List.choose _.Folder |> List.tryLast
                Copy = List.collect _.Copy all
                Sources = List.collect _.Sources all
                Include = List.collect _.Include all
                Defines = List.collect _.Defines all }

        match library.Folder, library.Sources with
        | Some _, source :: _ -> fail source.Place $"the C library `{name}` has both `folder` and `sources`. It is either ready-made or C code"
        | _ -> if provides library then Some library else None
    | _ -> fail setting.Name $"the description of a C library is a table, as in [c.{name}]"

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

    let cLibraries =
        match find "c" with
        | None -> []
        | Some { Value = { Kind = Table all } } -> [ for KeyValue(name, s) in all do yield! Option.toList (cLibrary folder name s) ]
        | Some s -> fail s.Value.Place "`c` contains a table for each C library, as in [c.raylib]"

    { Name = name
      Folder = folder
      Source = source
      Tests = if hasTests then Some tests else None
      Dependencies = dependencies "dependencies"
      TestDependencies = dependencies "test_dependencies"
      CLibraries = cLibraries }

/// The folder of the package around a folder.
let rec findPackage (folder: string) =
    if File.Exists(Path.Combine(folder, fileName)) then folder
    else
        match Path.GetDirectoryName folder with
        | null -> problem $"there is no {fileName} in this folder or in one above it. `purr new my_game` creates a package"
        | above -> findPackage above
