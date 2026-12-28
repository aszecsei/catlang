/// Reads TOML into tables that know where each setting is, for messages.
module CatLang.Purr.Toml

open System
open System.Collections.Generic
open System.IO
open Tomlyn.Parsing
open Tomlyn.Syntax

/// A reason to stop that the user should read. The message is complete, with a place if it has one.
exception Problem of string

let problem message : 'a = raise (Problem message)

/// The path for a message: relative to the current folder, if the file is inside it.
let shownPath (path: string) =
    let relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), path)
    if relative.StartsWith ".." || Path.IsPathRooted relative then path else relative

type Place = { File: string; Text: string; Offset: int }

/// Stops with a message in the form that `catc` uses.
let fail (place: Place) (message: string) : 'a =
    let text = place.Text
    let offset = max 0 (min place.Offset text.Length)
    let start = if offset = 0 then 0 else text.LastIndexOf('\n', offset - 1) + 1
    let stop = match text.IndexOf('\n', offset) with -1 -> text.Length | i -> i
    let line = 1 + text.AsSpan(0, offset).Count '\n'
    let marker = String.map (fun c -> if c = '\t' then '\t' else ' ') (text.Substring(start, offset - start))
    problem $"{shownPath place.File}:{line}:{offset - start + 1}: error: {message}\n    {text.Substring(start, stop - start)}\n    {marker}^"

type Value = { Kind: ValueKind; Place: Place }

and ValueKind =
    | Text of string
    | List of Value list
    | Table of Entries
    | Bool of bool
    /// A number or a date. No setting uses them.
    | Other

and Entries = Dictionary<string, Setting>
and Setting = { Name: Place; Value: Value }

/// Reads a file. `\r\n` becomes `\n`, so that a place is the same on every platform.
let read (path: string) : Value =
    let text = File.ReadAllText(path).Replace("\r\n", "\n")
    let place (span: SourceSpan) = { File = path; Text = text; Offset = span.Start.Offset }
    let document = SyntaxParser.Parse(text, path)

    match document.Diagnostics |> Seq.tryFind (fun d -> d.Kind = DiagnosticMessageKind.Error) with
    | Some d -> fail (place d.Span) d.Message
    | None -> ()

    let parts (key: KeySyntax) =
        let part (key: BareKeyOrStringValueSyntax) =
            match key with
            | :? BareKeySyntax as key -> key.Key.Text, place key.Span
            | :? StringValueSyntax as key -> key.Value, place key.Span
            | _ -> fail (place key.Span) "this name of a setting is not possible"

        part key.Key :: [ for next in key.DotKeys -> part next.Key ]

    /// The tables that `[...]` wrote, which cannot be written again.
    let written = HashSet<Entries>(HashIdentity.Reference)

    /// The names of lists that `[[...]]` wrote, by the tables that contain them.
    let lists = HashSet<struct (Entries * string)>(HashIdentity.Structural)

    /// The table with a name in another one, which is new if it is not there yet.
    let inner (table: Entries) (name, at) =
        match table.TryGetValue name with
        | true, { Value = { Kind = Table found } } -> found
        // A name after `[[...]]` refers to its last table.
        | true, { Value = { Kind = List all } } when lists.Contains(struct (table, name)) ->
            (match (List.last all).Kind with Table last -> last | _ -> fail at $"`{name}` is already written")
        | true, _ -> fail at $"`{name}` is already written"
        | _ ->
            let made = Entries()
            table.Add(name, { Name = at; Value = { Kind = Table made; Place = at } })
            made

    let rec add (table: Entries) (entry: KeyValueSyntax) =
        let names = parts entry.Key
        let owner = List.truncate (names.Length - 1) names |> List.fold inner table
        let name, at = List.last names
        if not (owner.TryAdd(name, { Name = at; Value = value entry.Value })) then fail at $"`{name}` is already written"

    and value (v: ValueSyntax) : Value =
        let kind =
            match v with
            | :? StringValueSyntax as v -> Text v.Value
            | :? BooleanValueSyntax as v -> Bool v.Value
            | :? ArraySyntax as v -> List [ for item in v.Items -> value item.Value ]
            | :? InlineTableSyntax as v ->
                let table = Entries()
                for item in v.Items do add table item.KeyValue
                Table table
            | _ -> Other

        { Kind = kind; Place = place v.Span }

    let root = Entries()
    for entry in document.KeyValues do add root entry

    for section in document.Tables do
        let names = parts section.Name

        let table =
            match section with
            | :? TableArraySyntax ->
                let owner = List.truncate (names.Length - 1) names |> List.fold inner root
                let name, at = List.last names
                let table = Entries()

                let before =
                    match owner.TryGetValue name with
                    | true, { Value = { Kind = List all } } when lists.Contains(struct (owner, name)) -> all
                    | true, _ -> fail at $"`{name}` is already written"
                    | _ -> []

                lists.Add(struct (owner, name)) |> ignore
                owner[name] <- { Name = at; Value = { Kind = List(before @ [ { Kind = Table table; Place = at } ]); Place = at } }
                table
            | _ -> names |> List.fold inner root

        if not (written.Add table) then fail (snd (List.last names)) $"the table `{names |> List.map fst |> String.concat (string '.')}` is already written"
        for entry in section.Items do add table entry

    { Kind = Table root; Place = { File = path; Text = text; Offset = 0 } }
