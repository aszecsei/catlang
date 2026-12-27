/// Finds all packages that a build needs.
module CatLang.Purr.Packages

open System
open System.Collections.Generic
open System.IO
open CatLang.Purr.Toml
open CatLang.Purr.Manifest

type Package =
    { /// Its name for `catc`, which no other package of the build has.
      Id: string
      Manifest: Manifest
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

let private comparer: IEqualityComparer<string> =
    if OperatingSystem.IsLinux() then StringComparer.Ordinal else StringComparer.OrdinalIgnoreCase

let resolve (folder: string) : Build =
    let main = Manifest.read true folder
    /// The packages by their folders, in the order in which they were found.
    let packages = Dictionary<string, Package>(comparer)
    let order = ResizeArray<string>()
    let ids = HashSet<string>([ "std"; "math" ])

    let newId name =
        let names = Seq.append [ name ] (Seq.initInfinite (fun i -> $"{name}_{i + 2}"))
        names |> Seq.find ids.Add

    /// `path` contains the packages that lead to this one, from the inside out.
    let rec load (path: Manifest list) (manifest: Manifest) =
        let id = newId manifest.Name
        order.Add manifest.Folder
        let imports = manifest.Dependencies |> List.map (find (manifest :: path)) |> distinct [ manifest.Name, "the package itself" ]
        let package = { Id = id; Manifest = manifest; Imports = imports }
        packages.Add(manifest.Folder, package)
        package

    /// The name of a dependency in an `import`, its id, and its place.
    and find (path: Manifest list) (dependency: Dependency) =
        match dependency.Source with
        | Git -> fail dependency.Place "`purr` cannot download dependencies yet. Use `path` for a local folder"
        | Folder folder ->
            if not (Directory.Exists folder) then fail dependency.Place $"there is no folder {shownPath folder}"
            if not (File.Exists(Path.Combine(folder, fileName))) then
                fail dependency.Place $"the folder {shownPath folder} has no {fileName}. A package needs one, with at least a name"

            match path |> List.tryFindIndex (fun m -> comparer.Equals(m.Folder, folder)) with
            | Some i ->
                let circle = path |> List.truncate (i + 1) |> List.rev |> List.map _.Name
                let steps = circle @ [ circle.Head ] |> String.concat " -> "
                fail dependency.Place $"packages cannot depend on each other in a circle: {steps}"
            | None ->
                let package =
                    match packages.TryGetValue folder with
                    | true, found -> found
                    | _ -> load path (Manifest.read false folder)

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

    let package = load [] main
    let count = order.Count
    let names = package.Imports |> List.map (fun (name, _) -> name, "another dependency")
    let ofTests = main.TestDependencies |> List.map (find []) |> distinct ((main.Name, "the package itself") :: names)
    let others = order |> Seq.map (fun folder -> packages[folder]) |> Seq.toList

    { Main = package
      Others = others |> List.truncate count |> List.tail
      TestImports = (main.Name, package.Id) :: package.Imports @ ofTests
      TestOthers = others |> List.skip count }
