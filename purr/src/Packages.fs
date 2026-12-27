/// Finds all packages that a build needs, and their versions.
module CatLang.Purr.Packages

open System
open System.Collections.Generic
open System.IO
open CatLang.Purr.Toml
open CatLang.Purr.Manifest
open CatLang.Purr.Downloads

/// A package in a repository, without its version. `Folder` is empty for the root of the repository.
type Key = { Address: string; Folder: string }

/// Where the files of a package come from.
type Origin =
    | LocalFolder
    /// `address` is the one that a manifest contains.
    | FromRepository of Key * address: string * commit: string

type Package =
    { /// Its name for `catc`, which no other package of the build has.
      Id: string
      Manifest: Manifest
      Origin: Origin
      /// The names that it can import, and the ids of the packages.
      Imports: (string * string) list }

type Build =
    { /// The package that is built.
      Main: Package
      /// The packages that it needs, directly or through others.
      Others: Package list
      /// What the tests can import, with the package itself, and the packages that only the tests need.
      TestImports: (string * string) list
      TestOthers: Package list }

/// A package asks for another one.
type Request = { By: string; IsMain: bool; Version: Version option; Place: Place }

/// What decided the version of a package.
type Choice = { Commit: string; Address: string; Requests: Request list }

/// Which versions `purr update` changes.
type Update =
    | Nothing
    | Everything
    | Only of Set<Key>

let private comparer: IEqualityComparer<string> =
    if OperatingSystem.IsLinux() then StringComparer.Ordinal else StringComparer.OrdinalIgnoreCase

/// Reads the manifest of a dependency.
let private readDependency (place: Place) origin (folder: string) =
    let what =
        match origin with
        | LocalFolder -> $"folder {shownPath folder}"
        | FromRepository({ Folder = "" }, address, commit) -> $"repository {address} at {shortCommit commit}"
        | FromRepository(key, address, commit) -> $"folder {key.Folder} in the repository {address} at {shortCommit commit}"

    if not (Directory.Exists folder) then fail place $"there is no {what}"
    if not (File.Exists(Path.Combine(folder, fileName))) then fail place $"the {what} has no {fileName}. A package needs one, with at least a name"
    Manifest.read false folder

let private plainPath (path: string) = if path = "." then "" else path.Replace('\\', '/')

/// The local folder of a dependency, or the package in a repository that it refers to, with its address and its version.
let private locate (overrides: Dictionary<Key, string>) (user: Origin) (root: string) (dependency: Dependency) =
    match dependency.Source, user with
    | Folder path, LocalFolder -> Choice1Of2 path
    // Another package in the same repository has the same version.
    | Folder path, FromRepository(key, address, commit) ->
        if not (isInside path root) then fail dependency.Place "a package in a repository cannot use a folder outside of it"
        Choice2Of2({ key with Folder = plainPath (Path.GetRelativePath(root, path)) }, address, Some(Commit commit))
    | Repository(address, folder, version), _ ->
        let key = { Address = normalAddress address; Folder = folder }

        match overrides.TryGetValue key with
        | true, path -> Choice1Of2 path
        | _ -> Choice2Of2(key, address, version)

/// The root of the repository that contains a package.
let rootOf origin (folder: string) =
    match origin with
    | FromRepository(_, address, commit) -> checkout address commit
    | LocalFolder -> folder

/// The folders that the package to build uses instead of repositories.
let private overridesOf (main: Manifest) =
    let overrides = Dictionary<Key, string>()

    for d in main.Dependencies @ main.TestDependencies do
        match d.Source, d.Override with
        | Repository(address, folder, _), Some path -> overrides[{ Address = normalAddress address; Folder = folder }] <- path
        | _ -> ()

    overrides

/// Chooses one version for each package. The dependencies of a package depend on its version, so this goes through all
/// packages again until nothing changes.
let private choose (main: Manifest) overrides (recorded: Lock.Entry list) (update: Update) isLocked : Dictionary<Key, Choice> =
    let old =
        [ for e in recorded do
              match e.Origin with
              | Lock.Recorded(address, folder, commit, versions) -> { Address = normalAddress address; Folder = folder }, (commit, versions)
              | Lock.Local _ -> () ]
        |> dict

    let known = Dictionary<Key * Version option, string>()

    let commitFor (key: Key) address (request: Request) =
        let isUpdating = match update with Nothing -> false | Everything -> true | Only keys -> keys.Contains key

        let find () =
            match request.Version, old.TryGetValue key with
            | Some(Commit id), _ when isFullCommit id -> id
            | None, (true, (commit, _)) when not isUpdating -> commit
            | Some version, (true, (commit, versions)) when not isUpdating && List.contains (Lock.written version) versions -> commit
            | version, _ ->
                if isLocked then
                    let what = version |> Option.map (fun v -> $" for {describe v}") |> Option.defaultValue ""
                    fail request.Place $"{Lock.fileName} has no commit{what}, and `--locked` does not allow to change it"

                match Downloads.find address version, version with
                | Some commit, _ -> commit
                | None, Some(Tag name) -> fail request.Place $"the repository has no tag `{name}`"
                | None, Some(Branch name) -> fail request.Place $"the repository has no branch `{name}`"
                | None, Some(Commit id) -> fail request.Place $"the repository has no commit `{id}`, or more than one that starts with it"
                | None, None -> fail request.Place "the repository has no default branch"

        match known.TryGetValue((key, request.Version)) with
        | true, commit -> commit
        | _ ->
            let commit = find ()
            known.Add((key, request.Version), commit)
            commit

    let chosen = Dictionary<Key, string>()
    let nameOf (key: Key) address = (Manifest.read false (Path.Combine(checkout address chosen[key], key.Folder))).Name

    let rec go rounds =
        let requests = Dictionary<Key, string * ResizeArray<Request>>()
        let order = ResizeArray<Key>()
        let visited = HashSet<string>(comparer)

        let rec visit (manifest: Manifest) origin isMain (dependencies: Dependency list) =
            let root = rootOf origin manifest.Folder

            for d in dependencies do
                let next origin folder =
                    if visited.Add(Path.GetFullPath folder) then
                        let found = readDependency d.Place origin folder
                        visit found origin false found.Dependencies

                match locate overrides origin root d with
                | Choice1Of2 folder -> next LocalFolder folder
                | Choice2Of2(key, address, version) ->
                    let request = { By = manifest.Name; IsMain = isMain; Version = version; Place = d.Place }

                    if not (requests.ContainsKey key) then
                        requests.Add(key, (address, ResizeArray()))
                        order.Add key

                    let address, all = requests[key]
                    all.Add request
                    if not (chosen.ContainsKey key) then chosen[key] <- commitFor key address request
                    next (FromRepository(key, address, chosen[key])) (Path.Combine(checkout address chosen[key], key.Folder))

        visited.Add main.Folder |> ignore
        visit main LocalFolder true (main.Dependencies @ main.TestDependencies)

        /// The requests that decide. The package that is built comes before all others.
        let deciding (all: ResizeArray<Request>) =
            let versioned = all |> Seq.filter _.Version.IsSome |> Seq.toList
            match versioned |> List.filter _.IsMain with
            | [] when versioned.IsEmpty -> Seq.toList all
            | [] -> versioned
            | ofMain -> ofMain

        let mutable isChanged = false
        let conflicts = ResizeArray<Key * string * (Request * string) list>()

        for key in order do
            let address, all = requests[key]
            let found = deciding all |> List.map (fun r -> r, commitFor key address r)

            match found |> List.distinctBy snd with
            | [ _, commit ] ->
                if chosen[key] <> commit then
                    chosen[key] <- commit
                    isChanged <- true
            | different -> conflicts.Add(key, address, different)

        if isChanged then
            if rounds > 100 then problem "the versions of the dependencies change each other in a circle. Give one of them a version in the manifest of this package"
            go (rounds + 1)
        elif conflicts.Count > 0 then
            let key, address, different = conflicts[0]
            let name = nameOf key address
            let versionOf (r: Request, commit) =
                match r.Version with
                | Some version -> describe version
                | None -> shortCommit commit

            match different with
            | (first, _) :: _ when first.IsMain ->
                let versions = different |> List.map versionOf |> String.concat " and "
                fail (fst (List.last different)).Place $"{main.Name} asks for different versions of {name}: {versions}"
            | _ ->
                let needs = different |> List.map (fun (r, commit) -> $"{r.By} needs {name} {versionOf (r, commit)}") |> String.concat ", and "

                let advice =
                    if (snd requests[key]) |> Seq.exists _.IsMain then $"give {name} a version in the manifest of {main.Name}, which chooses it for all packages"
                    else $"add {name} to the dependencies of {main.Name} to choose the version for all packages"

                problem $"{needs}\n{advice}"
        else
            let result = Dictionary<Key, Choice>()
            for key in order do
                let address, all = requests[key]
                result.Add(key, { Commit = chosen[key]; Address = address; Requests = deciding all })
            result

    go 0

/// Puts the packages together, after their versions are chosen.
let private assemble (main: Manifest) overrides (chosen: Dictionary<Key, Choice>) : Build =
    /// The packages by their folders, in the order in which they were found.
    let packages = Dictionary<string, Package>(comparer)
    let order = ResizeArray<string>()
    let ids = HashSet<string>([ "std"; "math" ])

    let newId name =
        let names = Seq.append [ name ] (Seq.initInfinite (fun i -> $"{name}_{i + 2}"))
        names |> Seq.find ids.Add

    /// `path` contains the packages that lead to this one, from the inside out.
    let rec load (path: Manifest list) origin (manifest: Manifest) =
        let id = newId manifest.Name
        order.Add manifest.Folder
        let imports = manifest.Dependencies |> List.map (find (manifest :: path) origin manifest) |> distinct [ manifest.Name, "the package itself" ]
        let package = { Id = id; Manifest = manifest; Origin = origin; Imports = imports }
        packages.Add(manifest.Folder, package)
        package

    /// The name of a dependency in an `import`, its id, and its place.
    and find (path: Manifest list) origin (user: Manifest) (dependency: Dependency) =
        let origin, folder =
            match locate overrides origin (rootOf origin user.Folder) dependency with
            | Choice1Of2 folder -> LocalFolder, folder
            | Choice2Of2(key, _, _) ->
                let c = chosen[key]
                FromRepository(key, c.Address, c.Commit), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(checkout c.Address c.Commit, key.Folder)))

        match path |> List.tryFindIndex (fun m -> comparer.Equals(m.Folder, folder)) with
        | Some i ->
            let circle = path |> List.truncate (i + 1) |> List.rev |> List.map _.Name
            let steps = circle @ [ circle.Head ] |> String.concat " -> "
            fail dependency.Place $"packages cannot depend on each other in a circle: {steps}"
        | None ->
            let package =
                match packages.TryGetValue folder with
                | true, found -> found
                | _ -> load path origin (readDependency dependency.Place origin folder)

            defaultArg dependency.Name package.Manifest.Name, package.Id, dependency.Place

    /// Two dependencies cannot have the same name. `taken` are names that something else has.
    and distinct (taken: (string * string) list) (found: (string * string * Place) list) =
        let names = Dictionary<string, string>()
        for name, what in taken do names[name] <- what

        [ for name, id, place in found do
              match names.TryGetValue name with
              | true, what -> fail place $"`{name}` is already the name of {what}. Choose another one, as in as = \"other_{name}\""
              | _ -> names.Add(name, "another dependency")
              name, id ]

    let package = load [] LocalFolder main
    let count = order.Count
    let names = package.Imports |> List.map (fun (name, _) -> name, "another dependency")
    let ofTests = main.TestDependencies |> List.map (find [] LocalFolder main) |> distinct ((main.Name, "the package itself") :: names)
    let others = order |> Seq.map (fun folder -> packages[folder]) |> Seq.toList

    { Main = package
      Others = others |> List.truncate count |> List.tail
      TestImports = (main.Name, package.Id) :: package.Imports @ ofTests
      TestOthers = others |> List.skip count }

/// What the file with the versions should contain.
let private entriesOf (build: Build) (chosen: Dictionary<Key, Choice>) : Lock.Entry list =
    let all = build.Main :: build.Others @ build.TestOthers

    let usersOf id =
        [ for p in all do
              let imports = if p.Id = build.Main.Id then List.tail build.TestImports else p.Imports
              if imports |> List.exists (fun (_, used) -> used = id) then p.Manifest.Name ]

    [ for p in List.tail all do
          let origin =
              match p.Origin with
              | LocalFolder -> Lock.Local(Path.GetRelativePath(build.Main.Manifest.Folder, p.Manifest.Folder).Replace('\\', '/'))
              | FromRepository(key, address, commit) ->
                  let versions = chosen[key].Requests |> List.choose _.Version |> List.map Lock.written |> List.distinct |> List.sort
                  Lock.Recorded(address, key.Folder, commit, versions)

          { Lock.Entry.Name = p.Manifest.Name; Lock.Entry.Origin = origin; Lock.Entry.UsedBy = usersOf p.Id |> List.distinct |> List.sort } ]
    |> List.sortBy (fun e -> e.Name, string e.Origin)

/// What changed since the versions were recorded, for the user.
let private changes (recorded: Lock.Entry list) (entries: Lock.Entry list) (chosen: Dictionary<Key, Choice>) =
    let repositories (all: Lock.Entry list) =
        [ for e in all do
              match e.Origin with
              | Lock.Recorded(address, folder, commit, versions) -> { Address = normalAddress address; Folder = folder }, (e.Name, commit, versions)
              | Lock.Local _ -> () ]

    let before, after = repositories recorded, repositories entries
    let old = dict before

    [ for key, (name, commit, versions) in after do
          let requests = chosen[key].Requests

          let version =
              match requests |> List.choose _.Version |> List.distinct with
              | [] -> "default branch"
              | all -> all |> List.map describe |> String.concat ", "

          let users = if requests |> List.exists _.IsMain then "" else ", for " + (requests |> List.map _.By |> List.distinct |> String.concat ", ")

          match old.TryGetValue key with
          | false, _ -> $"added {name} {shortCommit commit} ({version}{users})"
          | true, (_, earlier, earlierVersions) when earlier <> commit ->
              let hasMoved = requests |> List.exists (fun r -> match r.Version with Some(Tag _ as tag) -> List.contains (Lock.written tag) earlierVersions | _ -> false)
              let note = if hasMoved then ". Somebody moved this tag" else ""
              $"changed {name} {shortCommit earlier} -> {shortCommit commit} ({version}{users}){note}"
          | _ -> ()

      let still = after |> List.map fst |> set
      for key, (name, commit, _) in before do
          if not (still.Contains key) then $"removed {name} {shortCommit commit}" ]

let private resolveWith folder (update: Update) isLocked =
    let main = Manifest.read true folder
    let recorded = Lock.read folder
    let overrides = overridesOf main
    let chosen = choose main overrides recorded update isLocked
    let build = assemble main overrides chosen
    let entries = entriesOf build chosen
    let changed = changes recorded entries chosen

    if mayDownload && not (Lock.isCurrent folder entries) then
        if isLocked then
            let list = changed |> List.map (fun change -> "\n" + change) |> String.concat ""
            problem $"{Lock.fileName} does not match the manifests, and `--locked` does not allow to change it{list}"

        Lock.write folder entries

    if mayDownload then for change in changed do eprintfn $"{change}"
    build, not changed.IsEmpty

/// Finds the packages for the one in a folder. New ones are recorded, unless `isLocked`.
let resolve isLocked (folder: string) : Build = fst (resolveWith folder Nothing isLocked)

/// Finds the packages without downloading or recording anything.
let resolveOffline (folder: string) : Build =
    mayDownload <- false
    fst (resolveWith folder Nothing false)

/// Moves all dependencies to their newest commits, or only the ones with a name. The result is whether something changed.
let update (folder: string) (name: string option) : bool =
    match name with
    | None -> snd (resolveWith folder Everything false)
    | Some name ->
        let build, isChanged = resolveWith folder Nothing false
        let named = build.Others @ build.TestOthers |> List.filter (fun p -> p.Manifest.Name = name)
        if named.IsEmpty then problem $"no dependency has the name {name}. `purr tree` shows all of them"

        match named |> List.choose (fun p -> match p.Origin with FromRepository(key, _, _) -> Some key | LocalFolder -> None) with
        | [] -> problem $"{name} is a local folder, so it has no version to update"
        | keys -> snd (resolveWith folder (Only(set keys)) false) || isChanged
