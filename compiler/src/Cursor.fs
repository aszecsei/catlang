/// Finds out where the cursor is in a text that somebody is still writing, for completion and for the hint about parameters.
module CatLang.Cursor

open System
open System.Collections
open Microsoft.FSharp.Reflection
open CatLang.Syntax
open CatLang.Symbols
open CatLang.Lexer

/// The tokens of a text. The ones inside a formatted literal are a part of it.
let tokensOf (src: string) = tokenize src (ResizeArray())

let isSymbol text (t: Token) = t.Kind = Symbol && t.Text = text
let endOf (t: Token) = t.Pos + t.Text.Length
let isNamePart c = Char.IsLetterOrDigit c || c = '_'

/// The start of the name that ends at an offset, which is the offset itself if there is none.
let startOfName (src: string) offset =
    let mutable i = offset
    while i > 0 && isNamePart src[i - 1] do i <- i - 1
    i

let endOfName (src: string) offset =
    let mutable i = offset
    while i < src.Length && isNamePart src[i] do i <- i + 1
    i

/// The tokens around an offset: the ones of the file, or of an expression in a formatted literal.
let rec private tokensAround offset (tokens: Token[]) : Token[] =
    tokens
    |> Array.tryPick (fun t ->
        match t.Kind with
        | FStringToken parts when t.Pos < offset && offset < endOf t ->
            parts
            |> List.tryPick (function
                | FHole(inner, _) when inner[0].Pos <= offset && offset <= inner[inner.Length - 1].Pos -> Some(tokensAround offset inner)
                | _ -> None)
        | _ -> None)
    |> Option.defaultValue tokens

/// Whether a part of the syntax tree contains the name at the cursor.
let rec private hasCursor (part: obj) =
    match part with
    | null -> false
    | :? string as text -> text = cursorName
    | :? IEnumerable as parts -> parts |> Seq.cast<obj> |> Seq.exists hasCursor
    | part ->
        let t = part.GetType()
        if FSharpType.IsUnion t then FSharpValue.GetUnionFields(part, t) |> snd |> Array.exists hasCursor
        elif FSharpType.IsRecord t then FSharpValue.GetRecordFields part |> Array.exists hasCursor
        elif FSharpType.IsTuple t then FSharpValue.GetTupleFields part |> Array.exists hasCursor
        else false

/// The brackets that are open at an offset, from the inside out, and whether something after it closes them.
let private openBrackets (tokens: Token[]) offset =
    let closing = function "(" -> ")" | "[" -> "]" | _ -> "}"

    let step stack (t: Token) =
        match t.Kind, t.Text, stack with
        | Symbol, ("(" | "[" | "{"), _ -> t.Text :: stack
        | Symbol, (")" | "]" | "}"), _ :: rest -> rest
        | _ -> stack

    let before = tokens |> Array.filter (fun t -> t.Pos < offset) |> Array.fold step []

    /// The closing brackets after the offset that belong to brackets before it.
    let after =
        let _, found =
            tokens
            |> Array.filter (fun t -> t.Pos >= offset)
            |> Array.fold
                (fun (depth, found) t ->
                    match t.Kind, t.Text with
                    | Symbol, ("(" | "[" | "{") -> depth + 1, found
                    | Symbol, (")" | "]" | "}") when depth > 0 -> depth - 1, found
                    | Symbol, (")" | "]" | "}") -> 0, t.Text :: found
                    | _ -> depth, found)
                (0, [])

        List.rev found

    let rec missing opened closed =
        match opened, closed with
        | bracket :: opened, close :: rest when closing bracket = close -> missing opened rest
        // The brace of a block or a declaration closes nothing else.
        | "{" :: _, _ | [], _ -> ""
        | bracket :: opened, closed -> closing bracket + missing opened closed

    before, missing before after

/// The text with a name at the cursor, and with what is missing around it. `None` in a comment or in the text of a string.
let withCursor (src: string) offset : string option =
    let first, last = startOfName src offset, endOfName src offset
    let before, after = src.Substring(0, first), src.Substring last
    let plain = before + cursorName + after
    let tokens = tokensAround (first + 1) (tokensOf plain)

    if not (tokens |> Array.exists (fun t -> t.Pos = first && t.Kind = NameToken && t.Text = cursorName)) then
        None
    else
        let _, closers = openBrackets tokens (first + cursorName.Length)
        let endOfLine = match after.IndexOf '\n' with -1 -> after.Length | i -> i

        let texts =
            seq {
                plain

                for after in [ after; after.Substring endOfLine ] do
                    for closers in List.distinct [ ""; closers ] do
                        for ending in [ ""; ", "; " {}"; " => {}"; " = uninit"; " { default => {} }"; " }"; " => {} }" ] do
                            before + cursorName + closers + ending + after
            }

        /// The number of mistakes, if the name is still in the syntax tree.
        let mistakes text =
            let items, mistakes = Parser.parseFile 0 text
            // Only the declaration around the cursor can contain it.
            let around = items |> List.filter (fun item -> item.Pos <= first) |> List.tryLast
            if around |> Option.exists hasCursor then Some mistakes.Length else None

        let mutable best = None

        for text in texts do
            if (match best with Some(0, _) -> false | _ -> true) then
                match mistakes text, best with
                | Some count, None -> best <- Some(count, text)
                | Some count, Some(least, _) when count < least -> best <- Some(count, text)
                | _ -> ()

        best |> Option.map snd |> Option.orElse (Some plain)

/// What surrounds the cursor where a declaration can start.
type Surroundings =
    | InFile
    | InImplementation
    | InInterface
    | InFields
    | InBits
    | InCode

/// The last token before an offset on the same line, and the declaration or the block around the offset.
let surroundings (src: string) offset =
    let first = startOfName src offset
    let tokens = tokensOf (src.Substring(0, first)) |> Array.filter (fun t -> t.Kind <> End)
    let opened = System.Collections.Generic.Stack<int>()

    tokens
    |> Array.iteri (fun i t ->
        if t.Kind = Symbol then
            match t.Text with
            | "(" | "[" | "{" -> opened.Push i
            | ")" | "]" | "}" when opened.Count > 0 -> opened.Pop() |> ignore
            | _ -> ())

    let around =
        if opened.Count = 0 then
            InFile
        else
            let start = opened.Peek()
            let isWord (t: Token) = t.Kind = Keyword && List.contains t.Text [ "implement"; "interface"; "struct"; "enum"; "module"; "fn"; "union"; "extern" ]
            let header = tokens[.. start - 1] |> Array.rev |> Array.takeWhile (fun t -> t.Kind <> NewLine && not (isSymbol "}" t) && not (isSymbol "{" t))

            /// `bits` is only a name, but two names follow each other nowhere else.
            let isBits = header |> Array.rev |> Array.pairwise |> Array.exists (fun (a, b) -> a.Kind = NameToken && a.Text = "bits" && b.Kind = NameToken)

            match header |> Array.rev |> Array.tryFind isWord |> Option.map _.Text with
            | _ when tokens[start].Text <> "{" -> InCode
            | None when isBits -> InBits
            | Some "module" -> InFile
            | Some "implement" -> InImplementation
            | Some "interface" -> InInterface
            | Some("struct" | "union") -> InFields
            | _ -> InCode

    let lineStart = if first = 0 then 0 else src.LastIndexOf('\n', first - 1) + 1
    let last = tokens |> Array.tryLast |> Option.filter (fun t -> t.Pos >= lineStart && t.Kind <> NewLine)
    last, around

/// A call that is being written.
type OpenCall =
    { /// Where the name of the function starts, and what is before a dot in front of it.
      Name: int
      Owner: int option
      /// The number of the argument at the cursor.
      Argument: int }

/// The innermost call whose arguments contain an offset.
let callAround (src: string) offset : OpenCall option =
    // The text of a string can be an argument as well, and it might have no end yet.
    let tokens = tokensAround offset (tokensOf src) |> Array.filter (fun t -> t.Pos < offset && t.Kind <> NewLine && t.Kind <> End)

    let isName i = i >= 0 && tokens[i].Kind = NameToken

    /// The name before the parenthesis `i`, which can have type arguments.
    let nameBefore i =
        if i > 0 && isSymbol ">" tokens[i - 1] then
            let rec back i depth =
                if i < 0 then -1
                elif isSymbol ">" tokens[i] then back (i - 1) (depth + 1)
                elif isSymbol "<" tokens[i] then (if depth = 1 then i - 1 else back (i - 1) (depth - 1))
                else back (i - 1) depth

            back (i - 1) 0
        else
            i - 1

    let rec find i commas =
        if i < 0 then
            None
        else
            match tokens[i].Kind, tokens[i].Text with
            | Symbol, (")" | "]" | "}") ->
                let rec skip i depth =
                    if i < 0 then -1
                    else
                        match tokens[i].Kind, tokens[i].Text with
                        | Symbol, (")" | "]" | "}") -> skip (i - 1) (depth + 1)
                        | Symbol, ("(" | "[" | "{") -> if depth = 1 then i - 1 else skip (i - 1) (depth - 1)
                        | _ -> skip (i - 1) depth

                find (skip i 0) commas
            | Symbol, "," -> find (i - 1) (commas + 1)
            | Symbol, "(" ->
                let name = nameBefore i
                let isDeclared = name > 0 && tokens[name - 1].Kind = Keyword && tokens[name - 1].Text = "fn"

                if isName name && not isDeclared then
                    let owner = if name > 1 && isSymbol "." tokens[name - 1] && isName (name - 2) then Some tokens[name - 2].Pos else None
                    Some { Name = tokens[name].Pos; Owner = owner; Argument = commas }
                else
                    // Parentheses around an expression are a part of the argument.
                    find (i - 1) 0
            // The cursor is in a list or a block that is a part of an argument, so the hint would only be in the way.
            | Symbol, "{" -> None
            | Symbol, "[" -> find (i - 1) 0
            | _ -> find (i - 1) commas

    find (tokens.Length - 1) 0

/// Where an import can be added, and the text to add there.
let importEdit (src: string) (path: string, name: string option) : (int * string) option =
    let items, _ = Parser.parseFile 0 src
    let written (path: Name list) = path |> List.map _.Text |> String.concat "."

    let imports =
        items
        |> List.choose (fun item ->
            match item.Declaration with
            | Import(path, names, isExported) -> Some(item, written path, names, isExported)
            | _ -> None)

    let endOfLine offset = match src.IndexOf('\n', (offset: int)) with -1 -> src.Length | i -> i

    let same =
        imports |> List.tryPick (fun (_, other, names, isExported) -> if other = path && not isExported then names else None)

    match same, name with
    | Some names, Some name when not names.IsEmpty ->
        // The names stay sorted, if they are.
        match names |> List.tryFind (fun other -> String.CompareOrdinal(other.Text, name) > 0) with
        | Some next -> Some(next.Pos, $"{name}, ")
        | None ->
            let last = List.last names
            Some(last.Pos + last.Text.Length, $", {name}")
    | _ ->
        let line = match name with Some name -> $"import {path}.{{{name}}}" | None -> $"import {path}"

        match List.tryLast imports with
        | Some(item, _, _, _) ->
            // The names of an import can be on several lines.
            let tokens = tokensOf src
            let rec stop i depth =
                match tokens[i] with
                | t when t.Kind = End || (depth = 0 && (t.Kind = NewLine || isSymbol ";" t)) -> t.Pos
                | t when isSymbol "{" t -> stop (i + 1) (depth + 1)
                | t when isSymbol "}" t -> stop (i + 1) (depth - 1)
                | _ -> stop (i + 1) depth

            let start = tokens |> Array.findIndex (fun t -> t.Pos >= item.Pos)
            Some(endOfLine (min src.Length (stop start 0)), $"\n{line}")
        | None ->
            // A comment about the whole file stays above.
            let rec comment offset =
                let stop = endOfLine offset
                let text = src.Substring(offset, stop - offset)
                if text.StartsWith "//" && not (text.StartsWith "///") && stop < src.Length then comment (stop + 1) else offset

            let after = comment 0
            if after > 0 && after < src.Length && src[after] = '\n' then Some(after + 1, $"{line}\n\n") else Some(0, $"{line}\n\n")
