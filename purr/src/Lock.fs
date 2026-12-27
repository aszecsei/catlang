/// The file `catlang.lock`, which records the versions of the dependencies.
module CatLang.Purr.Lock

open System.IO
open System.Text
open CatLang.Purr.Toml
open CatLang.Purr.Downloads

let fileName = "catlang.lock"

type Origin =
    /// The path from the package that is built.
    | Local of path: string
    /// `folder` is empty for the root of the repository. `versions` are the ones that the packages asked for. All of them led
    /// to this commit.
    | Recorded of address: string * folder: string * commit: string * versions: string list

type Entry = { Name: string; Origin: Origin; UsedBy: string list }

/// A version as the file writes it.
let written version =
    match version with
    | Tag name -> $"tag {name}"
    | Branch name -> $"branch {name}"
    | Commit id -> $"commit {id}"

let private path (folder: string) = Path.Combine(folder, fileName)

let read (folder: string) : Entry list =
    if not (File.Exists(path folder)) then [] else

    let wrong place = fail place $"this is not what `purr` writes. Get an older {fileName} from Git, or delete the file to record the versions again"

    let text value = match value.Kind with Text text -> text | _ -> wrong value.Place
    let texts value = match value.Kind with List all -> List.map text all | _ -> wrong value.Place

    match (Toml.read (path folder)).Kind with
    | Table root ->
        for KeyValue(name, setting) in root do
            if name <> "package" then wrong setting.Name

        match root.TryGetValue "package" with
        | false, _ -> []
        | true, { Value = { Kind = List all } } ->
            [ for entry in all do
                  match entry.Kind with
                  | Table table ->
                      let find name = match table.TryGetValue name with | true, s -> Some s.Value | _ -> None
                      let needed name = find name |> Option.defaultWith (fun () -> wrong entry.Place)

                      let origin =
                          match find "path" with
                          | Some path -> Local(text path)
                          | None ->
                              let commit = needed "commit"
                              if not (isFullCommit (text commit)) then wrong commit.Place
                              let folder = find "folder" |> Option.map text |> Option.defaultValue ""
                              Recorded(text (needed "git"), folder, text commit, texts (needed "versions"))

                      { Name = text (needed "name"); Origin = origin; UsedBy = texts (needed "used_by") }
                  | _ -> wrong entry.Place ]
        | true, setting -> wrong setting.Name
    | _ -> []

let private quoted (text: string) =
    let result = StringBuilder "\""

    for c in text do
        match c with
        | '"' | '\\' -> result.Append('\\').Append c |> ignore
        | c when c < ' ' || c = '\127' -> result.Append($"\\u{int c:X4}") |> ignore
        | c -> result.Append c |> ignore

    result.Append('"').ToString()

let private textOf (entries: Entry list) =
    let list (all: string list) = all |> List.map quoted |> String.concat ", " |> sprintf "[%s]"

    [ "# Generated from catlang.toml. Commit this file, but don't edit it."

      for e in entries do
          ""
          "[[package]]"
          $"name = {quoted e.Name}"

          match e.Origin with
          | Local path -> $"path = {quoted path}"
          | Recorded(address, folder, commit, versions) ->
              $"git = {quoted address}"
              if folder <> "" then $"folder = {quoted folder}"
              $"commit = {quoted commit}"
              $"versions = {list versions}"

          $"used_by = {list e.UsedBy}"
      "" ]
    |> String.concat "\n"

/// Whether the file already contains these entries. Without dependencies, it does not have to exist.
let isCurrent folder entries =
    if File.Exists(path folder) then File.ReadAllText(path folder).Replace("\r\n", "\n") = textOf entries
    else List.isEmpty entries

let write folder entries = File.WriteAllText(path folder, textOf entries)
