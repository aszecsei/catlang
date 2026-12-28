/// Finds every use of a name in several programs, and changes it.
module CatLang.References

open System
open System.Collections.Generic
open System.IO
open CatLang.Syntax
open CatLang.Symbols
open CatLang.Lexer
open CatLang.Analysis
open CatLang.Cursor

/// The same for each way to write the path of a file. Windows does not distinguish small and capital letters.
let keyOf (path: string) =
    let path = Path.GetFullPath path
    if OperatingSystem.IsWindows() then path.ToLowerInvariant() else path

/// A place in a file, by the key of its path. Something of the language itself has its name instead of a file.
[<Struct>]
type Spot = { File: string; Offset: int }

/// What a name refers to at a place.
type Use =
    { Symbol: Symbol
      Declared: Spot
      /// What a call of a function of an interface can run. `None` if it is not known, or not such a call.
      Reach: Spot list option }

type Source = { Path: string; Text: string }

/// An imported name. It can mean several functions.
type ImportedName =
    { Meanings: Spot list
      IsExported: bool }

/// What several programs contain. The same program can be there for several platforms.
type World(options: Checker.Options) =
    let uses = Dictionary<Spot, ResizeArray<int * Use>>()
    let mutable programs = 0

    member val Files = Dictionary<string, Source>()
    member val Imports = Dictionary<Spot, ImportedName>()
    /// The uses without a name, with whether they belong to what is written before the place.
    member val Hidden = HashSet<struct (Spot * bool * Spot * Spot list option)>()
    /// A function or a member type of an implementation, and the one of the interface.
    member val Families = HashSet<struct (Spot * Spot)>()
    /// Declarations that replace each other, because the same name refers to them in different programs.
    member val Twins = HashSet<struct (Spot * Spot)>()
    member val Mistakes = Dictionary<Spot, string>()

    member _.UsesAt spot : Use list =
        match uses.TryGetValue spot with
        | true, found -> found |> Seq.map snd |> Seq.toList
        | _ -> []

    member _.Spots = uses.Keys |> Seq.toList

    member this.Add(analysis: Analysis, platform) =
        let number = programs
        programs <- programs + 1
        let files = List.toArray (coreFile options platform :: analysis.Files)
        let firsts = files |> Array.map _.Start
        let keys = files |> Array.map (fun file -> keyOf file.Path)
        for key, file in Array.zip keys files do this.Files.TryAdd(key, { Path = file.Path; Text = file.Text }) |> ignore

        let find pos =
            let i = Array.BinarySearch(firsts, pos)
            let i = if i >= 0 then i else max 0 (~~~i - 1)
            let text = files[i].Text
            let offset = min (pos - files[i].Start) text.Length
            // The position of `.Bow` is the one of the dot.
            let offset = if offset < text.Length && text[offset] = '.' then offset + 1 else offset
            text, { File = keys[i]; Offset = offset }

        let spotOf pos = snd (find pos)

        let declared (symbol: Symbol) =
            if symbol.Pos = nowhere then { File = symbol.Name; Offset = -1 } else spotOf symbol.Pos

        let add pos (symbol: Symbol) reach =
            let text, spot = find pos

            // The compiler also makes names of its own, which the text does not contain.
            if spot.Offset < text.Length && text.Substring(spot.Offset, endOfName text spot.Offset - spot.Offset) = symbol.Name then
                let found = { Symbol = symbol; Declared = declared symbol; Reach = reach }

                match uses.TryGetValue spot with
                // Most programs contain the same files of `std`, with the same meanings.
                | true, all when all |> Seq.exists (fun (_, use') -> use'.Declared = found.Declared) -> ()
                | true, all ->
                    for other, use' in all do
                        // One name with two meanings in one program is a short form, and not a replacement.
                        if other <> number && use'.Declared <> found.Declared && (use'.Symbol.Kind = FieldSymbol) = (symbol.Kind = FieldSymbol) then
                            this.Twins.Add(struct (use'.Declared, found.Declared)) |> ignore

                    all.Add((number, found))
                | _ -> uses[spot] <- ResizeArray [ number, found ]

        let recorder = analysis.Recorder
        let reachOf (reach: Reach) = reach |> Option.map (List.map spotOf)

        for entry in recorder.Imports do
            let unique, isExported = entry.Value

            let meanings =
                match recorder.Overloads.TryGetValue unique, recorder.Global unique with
                | (true, found), _ -> found |> List.map spotOf
                | _, Some symbol -> [ declared symbol ]
                | _ -> []

            let spot = spotOf entry.Key

            this.Imports[spot] <-
                match this.Imports.TryGetValue spot with
                | true, other -> { other with Meanings = List.distinct (other.Meanings @ meanings) }
                | _ -> { Meanings = meanings; IsExported = isExported }

        for entry in analysis.Symbols do
            if not (recorder.Imports.ContainsKey entry.Key) then
                let reach = match recorder.Reaches.TryGetValue entry.Key with | true, reach -> reachOf reach | _ -> None
                add entry.Key entry.Value reach

        for pos, symbol in recorder.ShortForms do add pos symbol None

        for hidden in recorder.HiddenUses do
            this.Hidden.Add(struct (spotOf hidden.Pos, hidden.IsBefore, declared hidden.Symbol, reachOf hidden.Reach)) |> ignore

        for a, b in recorder.Families do this.Families.Add(struct (spotOf a, spotOf b)) |> ignore

        for mistake in analysis.Mistakes do
            this.Mistakes.TryAdd(spotOf (max 0 mistake.Pos), mistake.Message) |> ignore

    /// Everything that is connected to some places by pairs.
    member private _.Closure (pairs: struct (Spot * Spot) seq) (start: Spot list) : HashSet<Spot> =
        let found = HashSet<Spot>(start)
        let pairs = Seq.toArray pairs
        let mutable count = 0

        while found.Count > count do
            count <- found.Count
            for struct (a, b) in pairs do
                if found.Contains a then found.Add b |> ignore
                if found.Contains b then found.Add a |> ignore

        found

    /// The declarations that must have the same name.
    member this.Family spots = this.Closure (Seq.append this.Families this.Twins) spots
    member this.WithTwins spots = this.Closure this.Twins spots

/// The tokens of a text in their order, with the ones inside formatted literals.
let allTokens (text: string) : Token[] =
    let rec inside (tokens: Token[]) =
        tokens
        |> Array.collect (fun t ->
            match t.Kind with
            | FStringToken parts -> parts |> List.toArray |> Array.collect (function FHole(inner, _) -> inside inner | _ -> [||])
            | End | NewLine -> [||]
            | _ -> [| t |])

    inside (tokensOf text)

/// The places where a name is written. The names of annotations and of loops, and the last arm of a `match`, are not names of
/// declarations.
let writtenNames (text: string) name : int list =
    let tokens = allTokens text
    let isAt i kind (texts: string list) = i >= 0 && i < tokens.Length && tokens[i].Kind = kind && List.contains tokens[i].Text texts

    /// Whether a token is an argument of an annotation other than `@only(if: condition)`.
    let isArgument i =
        isAt (i - 1) Symbol [ "(" ] && isAt (i - 3) Symbol [ "@" ] && not (isAt (i + 1) Symbol [ ":" ])

    let isLoop i =
        isAt (i - 1) Keyword [ "break"; "continue" ] || (isAt (i + 1) Symbol [ ":" ] && isAt (i + 2) Keyword [ "for"; "while" ])

    let isArm i = isAt i NameToken [ "default" ] && isAt (i + 1) Symbol [ "=>" ]

    [ for i, t in Array.indexed tokens do
          if t.Kind = NameToken && t.Text = name && not (isAt (i - 1) Symbol [ "@" ] || isArgument i || isLoop i || isArm i) then t.Pos ]

/// Whether a text contains a word. This is much faster than reading the tokens.
let containsWord (text: string) (word: string) =
    let rec from (start: int) =
        match text.IndexOf(word, start, StringComparison.Ordinal) with
        | -1 -> false
        | i ->
            (i = 0 || not (isNamePart text[i - 1])) && (i + word.Length = text.Length || not (isNamePart text[i + word.Length]))
            || from (i + 1)

    from 0

/// Whether a function is one that operators, loops, or other parts of the language call without its name.
let isCalledByLanguage name =
    List.contains name
        [ "equal"; "compare"; "add"; "sub"; "mul"; "div"; "rem"; "neg"; "display"; "default"; "hash"
          "index"; "index_const"; "lookup"; "set"; "iter"; "iter_ref"; "iter_const_ref"; "next" ]

// --- References ---

/// The declarations whose uses to find, and what narrows them down.
type Wanted =
    { Declared: HashSet<Spot>
      /// For the functions of one implementation: the functions of the interface, whose calls count if they can run them.
      Interface: HashSet<Spot> }

/// What the name at a place means for a search. Several functions are only possible in an import.
let wantedAt (world: World) (spot: Spot) : Wanted option =
    let forDeclared (declared: Spot list) =
        let own = world.WithTwins declared
        let families = Seq.toList world.Families
        let interfaces = families |> List.choose (fun struct (a, b) -> if own.Contains a then Some b else None)
        let implementations = families |> List.choose (fun struct (a, b) -> if own.Contains b then Some a else None)
        let isType = world.UsesAt spot |> List.exists (fun u -> u.Symbol.Kind = MemberTypeSymbol)

        if isType then { Declared = world.Family declared; Interface = HashSet() }
        else { Declared = world.WithTwins(declared @ implementations); Interface = world.WithTwins interfaces }

    match world.Imports.TryGetValue spot, world.UsesAt spot with
    | (true, import), _ when not import.Meanings.IsEmpty -> Some(forDeclared import.Meanings)
    | _, [] -> None
    | _, uses ->
        // In a short form, the variable is what an editor shows as well.
        let use' = uses |> List.tryFind (fun u -> u.Symbol.Kind <> FieldSymbol) |> Option.defaultValue uses.Head

        match use'.Reach with
        | Some [ only ] when only <> use'.Declared -> Some(forDeclared [ only ])
        | _ -> Some(forDeclared [ use'.Declared ])

/// Every use, with whether it is what is written before the place.
let usesOf (world: World) (wanted: Wanted) : (Spot * bool) list =
    let counts declared (reach: Spot list option) =
        wanted.Declared.Contains declared
        || wanted.Interface.Contains declared
           && (match reach with
               | Some found -> found |> List.exists wanted.Declared.Contains
               | None -> true)

    let written =
        world.Spots
        |> List.filter (fun spot -> world.UsesAt spot |> List.exists (fun u -> counts u.Declared u.Reach))

    let imported =
        [ for entry in world.Imports do
              if entry.Value.Meanings |> List.exists wanted.Declared.Contains then entry.Key ]

    let hidden =
        [ for struct (spot, isBefore, declared, reach) in world.Hidden do
              if counts declared reach then spot, isBefore ]

    List.map (fun spot -> spot, false) (written @ imported) @ hidden |> List.distinct

/// The first and the last offset of a use in its file.
let rangeOf (tokens: Token[]) (offset, isBefore) =
    let i = Array.BinarySearch(tokens |> Array.map _.Pos, offset)
    let i = if i >= 0 then i else max 0 (~~~i - 1)

    let i =
        if isBefore then
            // Parentheses around the operand are not a part of it.
            let mutable i = i - 1
            while i > 0 && isSymbol "(" tokens[i] do i <- i - 1
            // The word before the sequence of a loop is `in`, but `for` is what runs the functions.
            if i > 0 && tokens[i].Kind = Keyword && tokens[i].Text = "in" then
                while i > 0 && not (tokens[i].Kind = Keyword && tokens[i].Text = "for") do i <- i - 1
            max 0 i
        else i

    if tokens.Length = 0 then offset, offset else tokens[i].Pos, endOf tokens[i]

// --- Rename ---

/// A change of a text. If nothing is replaced, the new text belongs to a short form such as `Cat { name }`.
type Edit = { Offset: int; Length: int; Text: string }

let apply (text: string) (edits: Edit seq) =
    let edits = edits |> Seq.sortByDescending _.Offset
    (text, edits) ||> Seq.fold (fun text edit -> text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text))

/// The changes for a new name, by file.
let editsFor (world: World) (renamed: HashSet<Spot>) (oldName: string) (newName: string) : Dictionary<string, ResizeArray<Edit>> =
    let all = Dictionary<string, ResizeArray<Edit>>()

    let edit (spot: Spot) offset length text =
        if not (all.ContainsKey spot.File) then all[spot.File] <- ResizeArray()
        all[spot.File].Add { Offset = offset; Length = length; Text = text }

    let replace (spot: Spot) = edit spot spot.Offset oldName.Length newName

    for spot in world.Spots do
        let uses = world.UsesAt spot
        let isChanged = uses |> List.exists (fun u -> renamed.Contains u.Declared)

        if isChanged then
            let field, others = uses |> List.partition (fun u -> u.Symbol.Kind = FieldSymbol)

            if field.IsEmpty || others.IsEmpty then replace spot
            elif field |> List.exists (fun u -> renamed.Contains u.Declared) then edit spot spot.Offset 0 $"{newName}: "
            else edit spot (spot.Offset + oldName.Length) 0 $": {newName}"

    let tokens = Dictionary<string, Token[]>()

    let tokensIn file =
        if not (tokens.ContainsKey file) then tokens[file] <- allTokens world.Files[file].Text
        tokens[file]

    /// Whether a file uses one of some declarations without a path before the name.
    let isUsed file isWanted =
        let tokens = tokensIn file

        world.Spots
        |> List.exists (fun spot ->
            spot.File = file
            && world.UsesAt spot |> List.exists (fun u -> isWanted u.Declared)
            && (let i = tokens |> Array.findIndex (fun t -> endOf t > spot.Offset)
                i = 0 || not (isSymbol "." tokens[i - 1])))

    for entry in world.Imports do
        let spot = entry.Key
        let changed, others = entry.Value.Meanings |> List.partition renamed.Contains

        if not changed.IsEmpty then
            let tokens = tokensIn spot.File
            let i = tokens |> Array.findIndex (fun t -> t.Pos = spot.Offset)
            let isSeparator (t: Token) = isSymbol "{" t || isSymbol "}" t

            /// The other names between the same braces.
            let beside =
                Array.append (tokens[.. i - 1] |> Array.rev |> Array.takeWhile (isSeparator >> not)) (tokens[i + 1 ..] |> Array.takeWhile (isSeparator >> not))

            let hasNew = beside |> Array.exists (fun t -> t.Text = newName)

            let remove () =
                if isSymbol "," tokens[i + 1] then edit spot spot.Offset (tokens[i + 2].Pos - spot.Offset) ""
                else edit spot tokens[i - 1].Pos (endOf tokens[i] - tokens[i - 1].Pos) ""

            let needsNew = entry.Value.IsExported || isUsed spot.File renamed.Contains
            let needsOld = entry.Value.IsExported || isUsed spot.File (fun declared -> List.contains declared others)

            match others with
            | [] when hasNew -> remove ()
            | [] -> replace spot
            | _ when not needsNew -> ()
            | _ when needsOld -> if not hasNew then edit spot (endOf tokens[i]) 0 $", {newName}"
            | _ when hasNew -> remove ()
            | _ -> replace spot

    all

/// Where a place is after the changes. A short form becomes two names: the one of the field, and the other one.
let private moved (edits: Dictionary<string, ResizeArray<Edit>>) isField (spot: Spot) : Spot =
    match edits.TryGetValue spot.File with
    | true, edits ->
        let offset =
            (spot.Offset, edits)
            ||> Seq.fold (fun offset edit ->
                if edit.Offset < spot.Offset then offset + edit.Text.Length - edit.Length
                elif edit.Offset = spot.Offset && edit.Length = 0 && not isField then offset + edit.Text.Length
                else offset)

        { spot with Offset = offset }
    | _ -> spot

/// The first name that means something else after the changes, or the first new mistake: where it was, and what is wrong.
let firstDifference (before: World) (after: World) (edits: Dictionary<string, ResizeArray<Edit>>) : (Spot * string) option =
    /// The short forms that got the long form for a new name of their variable.
    let longForms =
        set
            [ for entry in edits do
                  for edit in entry.Value do
                      if edit.Length = 0 && edit.Text.StartsWith ": " then struct (entry.Key, edit.Offset) ]

    let place isField (spot: Spot) (name: string) =
        let found = moved edits isField spot

        if not isField && longForms.Contains(struct (spot.File, spot.Offset + name.Length)) then
            { found with Offset = found.Offset + name.Length + 2 }
        else
            found

    let lineOf (world: World) (spot: Spot) =
        match world.Files.TryGetValue spot.File with
        | true, file -> $"{Path.GetFileName file.Path}, line {lineOf file.Text spot.Offset}"
        | _ -> "the language itself"

    let changedMeaning =
        before.Spots
        |> Seq.collect (fun spot -> before.UsesAt spot |> Seq.map (fun u -> spot, u))
        |> Seq.tryPick (fun (spot, u) ->
            let isField = (u.Symbol.Kind = FieldSymbol)
            let now = after.UsesAt(place isField spot u.Symbol.Name)
            let wanted = place isField u.Declared u.Symbol.Name

            if now |> List.exists (fun n -> n.Declared = wanted) then None
            else
                match now with
                | other :: _ -> Some(spot, $"`{other.Symbol.Name}` in {lineOf before spot} would then mean the one in {lineOf after other.Declared}")
                | [] -> None)

    let knownMistakes = before.Mistakes.Keys |> Seq.collect (fun spot -> [ moved edits true spot; moved edits false spot ]) |> HashSet

    let newMistake =
        after.Mistakes
        |> Seq.tryFind (fun entry -> not (knownMistakes.Contains entry.Key))
        |> Option.map (fun entry -> entry.Key, $"there would be a mistake in {lineOf after entry.Key}: {Modules.readable entry.Value}")

    let lost () =
        before.Spots
        |> Seq.collect (fun spot -> before.UsesAt spot |> Seq.map (fun u -> spot, u))
        |> Seq.tryPick (fun (spot, u) ->
            if (after.UsesAt(place (u.Symbol.Kind = FieldSymbol) spot u.Symbol.Name)).IsEmpty then
                Some(spot, $"it would be unknown what `{u.Symbol.Name}` in {lineOf before spot} means")
            else None)

    changedMeaning |> Option.orElse newMistake |> Option.orElseWith lost
