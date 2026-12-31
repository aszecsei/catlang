/// A language server: it tells an editor the mistakes in a program, and what the names in it mean.
///
/// It follows the Language Server Protocol, which sends JSON messages through standard input and output.
module CatLang.Server

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open CatLang.Platforms
open CatLang.Syntax
open CatLang.Symbols
open CatLang.Lexer
open CatLang.Analysis
open CatLang.Cursor
open CatLang.References

/// How long nobody must type before the server looks for mistakes, in milliseconds.
let private pause = 200

// --- JSON ---

let private json (value: 'a) : JsonNode = JsonValue.Create value

let private object (members: (string * JsonNode) list) : JsonNode =
    let result = JsonObject()
    for name, value in members do result.Add(name, value)
    result

let private array (values: JsonNode seq) : JsonNode = JsonArray(Seq.toArray values)

let private text (node: JsonNode) = node.GetValue<string>()

// --- Source text ---

/// The start of each line.
let private lineStarts (src: string) = [| 0; for i in 0 .. src.Length - 1 do if src[i] = '\n' then i + 1 |]

/// Lines and characters start at 0. The protocol counts characters as .NET does.
let private lineAndCharacter (starts: int[]) (offset: int) =
    let i = Array.BinarySearch(starts, offset)
    let line = if i >= 0 then i else ~~~i - 1
    line, offset - starts[line]

let private position starts offset =
    let line, character = lineAndCharacter starts offset
    object [ "line", json line; "character", json character ]

let private range starts first last = object [ "start", position starts first; "end", position starts last ]

/// The number of the last token of a declaration or a part of one. It starts with the token `first`, and ends before a token
/// outside of any brackets that `stops` accepts, or where the brackets around it end.
let private lastToken (tokens: Token[]) first stops =
    let rec go i depth =
        let t = tokens[i]

        if t.Kind = End then i - 1
        elif depth = 0 && i > first && (stops t || t.Kind = NewLine || isSymbol ";" t) then i - 1
        elif t.Kind <> Symbol then go (i + 1) depth
        else
            match t.Text with
            | "(" | "[" | "{" -> go (i + 1) (depth + 1)
            | ")" | "]" | "}" when depth = 0 -> i - 1
            | ")" | "]" | "}" -> go (i + 1) (depth - 1)
            | _ -> go (i + 1) depth

    max first (go first 0)

let private tokenAt (tokens: Token[]) offset =
    let i = Array.BinarySearch(tokens |> Array.map _.Pos, offset)
    if i >= 0 then Some i else None

/// A part of a text, without the indentation of its first line.
let private dedented (src: string) first last =
    let start = if first = 0 then 0 else src.LastIndexOf('\n', first - 1) + 1
    let indentation = src.Substring(start, first - start) |> Seq.takeWhile Char.IsWhiteSpace |> Seq.length

    src.Substring(first, last - first).Split '\n'
    |> Array.mapi (fun i line ->
        if i = 0 then line
        else
            let blank = line |> Seq.takeWhile Char.IsWhiteSpace |> Seq.length
            line.Substring(min blank indentation))
    |> String.concat "\n"

// --- Hover ---

/// The `///` comment above the declaration of a symbol.
let private documentation (src: string) (symbol: Symbol) offset =
    let offset = max 0 offset
    let lines = src.Split '\n'
    let line, character = lineAndCharacter (lineStarts src) offset
    let isFirst = lines[line].Substring(0, character).Trim() |> fun before -> before = "" || before = "private" || before = "embed"

    let canHaveOne =
        match symbol.Kind with
        | ParameterSymbol | TypeParameterSymbol | ModuleSymbol -> false
        | VariableSymbol -> symbol.IsGlobal
        // Several of them can share a line, even the one of the whole type.
        | FieldSymbol | VariantSymbol -> isFirst
        | _ -> true

    if symbol.Pos = nowhere then
        match builtIns.TryGetValue symbol.Name with
        | true, (_, _, description) -> description
        | _ -> ""
    elif not canHaveOne then
        ""
    else
        let rec collect i found =
            let line = if i < 0 then "" else lines[i].Trim()

            if line.StartsWith "///" then collect (i - 1) (line.Substring(3).Trim() :: found)
            elif line.StartsWith '@' && found.IsEmpty then collect (i - 1) found
            else found

        collect (line - 1) [] |> String.concat "\n"

/// What a declaration looks like, for a symbol that is declared at an offset.
let private signature (src: string) (symbol: Symbol) offset =
    let tokens = tokensOf src
    let typeText = Modules.readable symbol.Type.Value
    let withType start = if typeText = "" then start else $"{start}: {typeText}"

    /// The text from the token before the name, such as `fn`, to the last token that belongs to it.
    let written back stops =
        match tokenAt tokens offset with
        | Some i when i >= back ->
            let last = lastToken tokens i stops
            dedented src tokens[i - back].Pos (endOf tokens[last])
        | _ -> symbol.Name

    match symbol.Kind with
    | _ when symbol.Pos = nowhere && builtIns.ContainsKey symbol.Name -> (let _, text, _ = builtIns[symbol.Name] in text)
    | ModuleSymbol -> $"module {typeText}"
    | FunctionSymbol | MethodSymbol ->
        let header = written 1 (isSymbol "{")
        let mutable hasResult = false

        // The parameters are inside parentheses, so an arrow outside of them is the one of the result.
        written 1 (fun t ->
            if isSymbol "->" t then hasResult <- true
            isSymbol "{" t)
        |> ignore

        if hasResult || typeText = "" || typeText = "()" then header else $"{header} -> {typeText}"
    | StructSymbol | EnumSymbol | InterfaceSymbol ->
        let whole = written 1 (fun _ -> false)
        if whole.Split('\n').Length <= 20 then whole else written 1 (isSymbol "{") + " { ... }"
    | AliasSymbol | MemberTypeSymbol -> written 1 (fun _ -> false)
    | TypeParameterSymbol ->
        let mutable depth = 0

        written 0 (fun t ->
            if isSymbol "<" t then depth <- depth + 1
            elif isSymbol ">" t then depth <- depth - 1

            depth < 0 || (depth = 0 && isSymbol "," t))
    | ParameterSymbol -> withType symbol.Name
    | VariableSymbol ->
        let word =
            match symbol.IsGlobal, symbol.CanChange with
            | true, true -> if symbol.IsThread then "global thread var" else "global var"
            | _, true -> "var"
            | _ -> "let"

        withType $"{word} {symbol.Name}"
    | FieldSymbol -> withType symbol.Name
    | VariantSymbol -> $"""{typeText}.{written 0 (isSymbol ",")}"""

/// The signature of a function or a variant without `fn`, and where each parameter is in it. `self` is left out if the value
/// is before the dot.
let private callSignature (signature: string) isMethod : string * (int * int) list =
    let text = Regex.Replace(signature, @"\s+", " ").Replace("( ", "(").Replace(" )", ")").Replace(",)", ")")
    let text = if text.StartsWith "fn " then text.Substring 3 else text
    let tokens = tokensOf text

    /// The parenthesis of the parameters. The type parameters before it can contain others.
    let rec opening i depth =
        if tokens[i].Kind = End then None
        elif depth = 0 && isSymbol "(" tokens[i] then Some i
        elif isSymbol "<" tokens[i] then opening (i + 1) (depth + 1)
        elif isSymbol ">" tokens[i] then opening (i + 1) (depth - 1)
        else opening (i + 1) depth

    match opening 0 0 with
    | None -> text, []
    | Some start ->
        /// The parts between commas, and the parenthesis at the end.
        let rec parts i first depth angles found =
            let t = tokens[i]
            let add () = if t.Pos > first then text.Substring(first, t.Pos - first).Trim() :: found else found

            if t.Kind = End then List.rev found, text.Length
            elif t.Kind <> Symbol then parts (i + 1) first depth angles found
            else
                match t.Text with
                | ")" when depth = 0 -> List.rev (add ()), t.Pos
                | "," when depth = 0 && angles = 0 -> parts (i + 1) (endOf t) depth angles (add ())
                | "(" | "[" | "{" -> parts (i + 1) first (depth + 1) angles found
                | ")" | "]" | "}" -> parts (i + 1) first (depth - 1) angles found
                | "<" -> parts (i + 1) first depth (angles + 1) found
                | ">" -> parts (i + 1) first depth (max 0 (angles - 1)) found
                | _ -> parts (i + 1) first depth angles found

        let all, stop = parts (start + 1) (endOf tokens[start]) 0 0 []
        let shown = if isMethod then all |> List.filter (fun p -> not (Regex.IsMatch(p, @"^self\b"))) else all
        let head = text.Substring(0, endOf tokens[start])

        let places, _ =
            shown |> List.mapFold (fun (at: int) part -> (at, at + part.Length), at + part.Length + 2) head.Length

        head + String.concat ", " shown + text.Substring stop, places

// --- Outline ---

/// The numbers that the protocol gives to kinds of symbols.
module private OutlineKind =
    [<Literal>]
    let Module = 2
    [<Literal>]
    let Class = 5
    [<Literal>]
    let Method = 6
    [<Literal>]
    let Field = 8
    [<Literal>]
    let Enum = 10
    [<Literal>]
    let Interface = 11
    [<Literal>]
    let Function = 12
    [<Literal>]
    let Variable = 13
    [<Literal>]
    let Constant = 14
    [<Literal>]
    let EnumMember = 22
    [<Literal>]
    let Struct = 23

let private outline (src: string) =
    let items, _ = Parser.parseFile 0 src
    let tokens = tokensOf src
    let starts = lineStarts src

    let entry kind (name: string) detail first (namePos, nameEnd) last children =
        // An editor rejects the whole answer if the name is outside of the declaration.
        let first, last = min first namePos, max last nameEnd

        object [
            "name", json (if name = "" then "?" else name)
            "detail", json detail
            "kind", json kind
            "range", range starts first last
            "selectionRange", range starts namePos nameEnd
            "children", array children
        ]

    let named kind (name: Name) first last children = entry kind name.Text "" first (name.Pos, name.Pos + name.Text.Length) last children

    /// The end of the declaration that starts at an offset.
    let endFrom offset stops =
        match tokenAt tokens offset with
        | Some i -> endOf tokens[lastToken tokens i stops]
        | None -> endOfName src offset

    let isComma = isSymbol ","
    let part kind (name: Name) = named kind name name.Pos (endFrom name.Pos isComma)

    let functionEntry kind (f: Function) first =
        let last = match f.Body with Some body -> body.End + 1 | None -> endFrom f.Name.Pos (fun _ -> false)
        named kind f.Name first (min src.Length last) []

    let fieldEntries (fields: Field list) = fields |> List.map (fun f -> part OutlineKind.Field f.Name [])

    let memberEntries members =
        members
        |> List.choose (function
            | FunctionMember(_, _, f) -> Some(functionEntry OutlineKind.Method f f.Name.Pos)
            | TypeMember(name, _, _, _) -> Some(part OutlineKind.Class name []))

    let rec entries (items: Item list) =
        items
        |> List.collect (fun item ->
            let anything _ = false
            let whole kind (name: Name) children = [ named kind name item.Pos (endFrom name.Pos anything) children ]

            match item.Declaration with
            | Import _ | ElidedItem -> []
            | Module(name, items) -> whole OutlineKind.Module name (entries items)
            | FunctionItem f -> [ functionEntry OutlineKind.Function f item.Pos ]
            | Struct(name, _, fields, _) | ExternUnion(name, fields) -> whole OutlineKind.Struct name (fieldEntries fields)
            | Bits(name, _, fields) -> whole OutlineKind.Struct name (fieldEntries (List.map fst fields))
            | Enum(name, _, _, variants) ->
                whole OutlineKind.Enum name (variants |> List.map (fun v -> part OutlineKind.EnumMember v.Name []))
            | TypeAlias(name, _, _) -> whole OutlineKind.Class name []
            | Interface(name, _, _, members) -> whole OutlineKind.Interface name (memberEntries members)
            | Extern(_, members) -> memberEntries members
            | Global(kind, binding, _, start) ->
                let last = endFrom start.Pos anything

                boundNames binding
                |> List.map (fun name -> named (if kind = Fixed then OutlineKind.Constant else OutlineKind.Variable) name item.Pos last [])
            | Implement(_, written, target, body) ->
                let first = (defaultArg written target).Pos
                let stops t = isSymbol "{" t || (t.Kind = Keyword && t.Text = "via")
                let headerEnd = endFrom first stops
                let last = endFrom target.Pos anything
                let members = match body with Members members -> memberEntries members | _ -> []
                [ entry OutlineKind.Class (Regex.Replace(src.Substring(first, headerEnd - first), @"\s+", " ")) "implement" item.Pos (first, headerEnd) last members ])

    array (entries items)

// --- Colors ---

let private tokenTypes =
    [ "namespace"; "struct"; "enum"; "interface"; "type"; "typeParameter"; "function"; "method"; "parameter"; "variable"; "property"; "enumMember" ]

let private tokenType kind =
    let name =
        match kind with
        | ModuleSymbol -> "namespace"
        | StructSymbol -> "struct"
        | EnumSymbol -> "enum"
        | InterfaceSymbol -> "interface"
        | AliasSymbol -> "type"
        | TypeParameterSymbol | MemberTypeSymbol -> "typeParameter"
        | FunctionSymbol -> "function"
        | MethodSymbol -> "method"
        | ParameterSymbol -> "parameter"
        | VariableSymbol -> "variable"
        | FieldSymbol -> "property"
        | VariantSymbol -> "enumMember"

    List.findIndex ((=) name) tokenTypes

/// Each one is a bit.
let private tokenModifiers = [ "declaration"; "readonly" ]

// --- Programs ---

let private comparer = if OperatingSystem.IsWindows() then StringComparer.OrdinalIgnoreCase else StringComparer.Ordinal

let private uriOf (path: string) = Uri(path).AbsoluteUri

/// The path of a file, or `None` for a text that is not in a file.
let private pathOf (uri: string) =
    if uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase) then
        // An editor can write the colon of `C:` as `%3A`, which .NET does not see as a part of a drive.
        let uri = Regex.Replace(uri, "^file:///([A-Za-z])%3A", "file:///$1:", RegexOptions.IgnoreCase)
        Some(Path.GetFullPath(Uri(uri).LocalPath))
    else
        None

type private Document = { Uri: string; Path: string; Text: string }

/// A program with its names by file and offset.
type private Known =
    { Analysis: Analysis
      Core: Modules.SourceFile
      /// The names in a file, by the path of the file.
      Names: Dictionary<string, SortedDictionary<int, Symbol>> }

/// A request that has no answer, with the reason for the user.
exception private Refused of string

/// The editor no longer needs the answer.
exception private Cancelled

let private mainFunction = Regex(@"^[ \t]*fn\s+main\s*\(", RegexOptions.Multiline)

/// The platforms that a search checks if code for them is left out on this one.
let private platforms = [ "windows"; "linux"; "macos" ] |> List.map named

/// `isCancelled` tells whether the editor cancelled something, by the number of a request or the name of a progress.
type private Server(options: Checker.Options, platform: Platform, libraries: Modules.Libraries, output: Stream, isCancelled: string -> bool) =
    let documents = Dictionary<string, Document>(comparer)
    let programs = Dictionary<Modules.Target, Known>()
    /// The files for which the editor shows mistakes.
    let shown = HashSet<string>(comparer)
    let mutable folders: string list = []
    let mutable isOutdated = false

    // --- Messages ---

    let send (message: JsonNode) =
        let body = Encoding.UTF8.GetBytes(message.ToJsonString())
        output.Write(Encoding.ASCII.GetBytes $"Content-Length: {body.Length}\r\n\r\n")
        output.Write body
        output.Flush()

    let notify name parameters = send (object [ "jsonrpc", json "2.0"; "method", json name; "params", parameters ])

    // --- Finding programs ---

    let readFile (path: string) =
        match documents.TryGetValue(Path.GetFullPath path) with
        | true, document -> document.Text
        | _ -> readSource path

    /// What a search found out about the files, which do not change until it ends.
    let mutable remembered: (Dictionary<string, string list> * Dictionary<string, bool>) option = None

    let sources folder =
        let find () = if Directory.Exists folder then Directory.GetFiles(folder, "*.cat") |> Array.toList else []

        match remembered with
        | Some(found, _) ->
            if not (found.ContainsKey folder) then found[folder] <- find ()
            found[folder]
        | None -> find ()

    let hasMain path =
        let find () = mainFunction.IsMatch(readFile path)

        match remembered with
        | Some(_, found) ->
            if not (found.ContainsKey path) then found[path] <- find ()
            found[path]
        | None -> find ()

    /// The folder above, and the ones above it, from the inside out.
    let rec above (folder: string) = seq { if not (String.IsNullOrEmpty folder) then yield folder; yield! above (Path.GetDirectoryName folder) }

    // --- Packages ---

    let packages = Packages.Finder()
    /// What a program of a package can import, its platform, and the package.
    let ofPackages = Dictionary<Modules.Target, Modules.Libraries * Platform * Packages.Package>()
    /// The programs of the files that a package uses from other places, such as downloads.
    let users = Dictionary<string, Modules.Target>(comparer)

    let librariesOf target = match ofPackages.TryGetValue target with | true, (found, _, _) -> found | _ -> libraries

    /// The platform of a program, which the manifest of its package can choose.
    let platformOf target = match ofPackages.TryGetValue target with | true, (_, found, _) -> found | _ -> platform

    /// Whether a file is in a folder or in one below it.
    let isInside (folder: string) (path: string) = (keyOf path).StartsWith(keyOf folder + string Path.DirectorySeparatorChar)

    /// The program for a file of a package. For its tests, the package is a library, and a library is checked together with
    /// them. The tests do not run on the platform that the manifest names, so a library with one also needs a check without
    /// the `tests` folder.
    let targetInPackage (path: string) =
        match users.TryGetValue path with
        | true, target when not (folders |> List.exists (fun folder -> isInside folder path)) -> Some target
        | _ ->

        match packages.Find path with
        | Packages.Package p ->
            let choose target found platform =
                ofPackages[target] <- (found, platform, p)
                Some target

            let isSource = isInside p.Source path

            match p.Platform with
            | own when isSource && sources p.Source |> List.exists hasMain ->
                choose (Modules.ProgramAt p.Source) p.ForProgram (defaultArg own platform)
            | Some own when isSource ->
                // `purr` uses this folder too. It is empty, or does not exist.
                choose (Modules.TestsAt(Path.Combine(p.Folder, "build", "no_tests"), Some p.Id)) p.ForTests own
            | _ when isSource || isInside p.Tests path -> choose (Modules.TestsAt(p.Tests, Some p.Id)) p.ForTests platform
            | _ -> None
        | _ -> None

    /// The program or the library that a file belongs to. A folder with one `main` is a program of all the modules in it, and
    /// each file in a folder with several is a program of its own.
    let targetOf (path: string) =
        let folder = Path.GetDirectoryName path

        // Every program contains it.
        if isCore (readFile path) then Modules.LibraryAt(Path.Combine(AppContext.BaseDirectory, "std")) else

        match targetInPackage path with
        | Some target -> target
        | None ->

        match sources folder |> List.filter hasMain with
        | _ :: _ :: _ -> Modules.ProgramAt path
        | [ _ ] -> Modules.ProgramAt folder
        | [] ->
            let isOpen folder = folders |> List.exists (fun root -> comparer.Equals(root, folder))
            let isInside = above folder |> Seq.exists isOpen

            /// The folders that can be the one of the program: up to the folder that is open in the editor, or as long as
            /// there are modules.
            let candidates =
                if isInside then
                    let inner = above folder |> Seq.takeWhile (isOpen >> not) |> Seq.toList
                    inner @ [ above folder |> Seq.find isOpen ]
                else
                    above folder |> Seq.takeWhile (sources >> List.isEmpty >> not) |> Seq.toList

            match candidates |> List.tryFind (fun folder -> (sources folder |> List.filter hasMain).Length = 1) with
            | Some folder -> Modules.ProgramAt folder
            | None ->
                let isTop folder = isNull (Path.GetDirectoryName(folder: string))
                let library = candidates |> List.takeWhile (fun folder -> not (sources folder).IsEmpty && not (isTop folder)) |> List.tryLast
                library |> Option.map Modules.LibraryAt |> Option.defaultValue (Modules.ProgramAt path)

    // --- Analysis ---

    let analyzeWith recorder target =
        let platform = platformOf target
        let analysis = analyze recorder options platform target (librariesOf target) readFile
        let core = coreFile options platform
        let files = List.toArray (core :: analysis.Files)
        let firsts = files |> Array.map _.Start
        // Only once for each file, because Windows looks up a short name such as `PROGRA~1` on the disk.
        let paths = files |> Array.map (fun file -> Path.GetFullPath file.Path)
        let names = Dictionary<string, SortedDictionary<int, Symbol>>(comparer)

        for entry in analysis.Symbols do
            let i = Array.BinarySearch(firsts, entry.Key)
            let i = if i >= 0 then i else max 0 (~~~i - 1)
            let file = files[i]
            let offset = entry.Key - file.Start

            if offset < file.Text.Length then
                // The position of `.Bow` is the one of the dot.
                let offset = if file.Text[offset] = '.' then offset + 1 else offset

                // The compiler also makes names of its own, which the text does not contain.
                if file.Text.Substring(offset, endOfName file.Text offset - offset) = entry.Value.Name then
                    let path = paths[i]

                    if not (names.ContainsKey path) then names[path] <- SortedDictionary()
                    names[path][offset] <- entry.Value

        { Analysis = analysis; Core = core; Names = names }

    let publish (path: string) (diagnostics: JsonNode seq) =
        let uri = match documents.TryGetValue path with | true, document -> document.Uri | _ -> uriOf path
        notify "textDocument/publishDiagnostics" (object [ "uri", json uri; "diagnostics", array diagnostics ])

    /// The mistakes in the packages of the open files, with the files that contain them.
    let packageMistakes () : (string * JsonNode) list =
        [ for path in documents.Keys do match packages.Find path with Packages.Problem(folder, message) -> folder, message | _ -> () ]
        |> List.distinct
        |> List.map (fun (folder, message) ->
            let m = Regex.Match(message, @"(?m)^(.+?):(\d+):(\d+): error: (.*)$")

            let file, line, character, text =
                if m.Success then m.Groups[1].Value, int m.Groups[2].Value - 1, int m.Groups[3].Value - 1, m.Groups[4].Value
                else "catlang.toml", 0, 0, message

            let position character = object [ "line", json line; "character", json (character: int) ]

            Path.GetFullPath(Path.Combine(folder, file)),
            object [
                "range", object [ "start", position character; "end", position (character + 1) ]
                "severity", json 1
                "source", json "purr"
                "message", json text
            ])

    let publishAll () =
        let found = Dictionary<string, Dictionary<string, JsonNode>>(comparer)

        for known in programs.Values do
            let add severity (d: Diagnostic) =
                let file = fileOf known.Analysis.Files (max 0 d.Pos)
                let offset = min (d.Pos - file.Start |> max 0) file.Text.Length
                let starts = lineStarts file.Text

                let tokens = tokensOf file.Text
                let last = match tokenAt tokens offset with Some i -> endOf tokens[i] | None -> offset + 1

                let line, _ = lineAndCharacter starts offset
                let endOfLine = if line + 1 < starts.Length then starts[line + 1] - 1 else file.Text.Length

                let diagnostic =
                    object [
                        "range", range starts offset (max offset (min last endOfLine))
                        "severity", json (severity: int)
                        "source", json "catc"
                        "message", json (Modules.readable d.Message)
                    ]

                let path = Path.GetFullPath file.Path
                if not (found.ContainsKey path) then found[path] <- Dictionary()
                // Two programs can contain the same file.
                found[path][diagnostic.ToJsonString()] <- diagnostic

            known.Analysis.Mistakes |> List.iter (add 1)
            known.Analysis.Warnings |> List.iter (add 2)

        for path, diagnostic in packageMistakes () do
            if not (found.ContainsKey path) then found[path] <- Dictionary()
            found[path][diagnostic.ToJsonString()] <- diagnostic

        for path in Seq.toList shown do
            if not (found.ContainsKey path) then
                publish path []
                shown.Remove path |> ignore

        for entry in found do
            publish entry.Key entry.Value.Values
            shown.Add entry.Key |> ignore

    /// Checks the programs of the open files again, if something has changed.
    let update () =
        if isOutdated then
            isOutdated <- false
            programs.Clear()
            ofPackages.Clear()

            for target in documents.Keys |> Seq.map targetOf |> Seq.distinct |> Seq.toList do
                try
                    let known = analyzeWith (Recorder(true, false)) target
                    programs[target] <- known

                    match ofPackages.TryGetValue target with
                    | true, (_, _, package) ->
                        for file in known.Analysis.Files do
                            let path = Path.GetFullPath file.Path
                            if not (isInside package.Folder path || isInside AppContext.BaseDirectory path) then users[path] <- target
                    | _ -> ()
                with e ->
                    eprintfn $"{e}"

            publishAll ()

    /// The program of a document, the document as a file of the program, and the names in it.
    let namesIn (document: Document) =
        update ()

        match programs.TryGetValue(targetOf document.Path) with
        | true, known ->
            let file =
                if isCore document.Text then Some known.Core
                else known.Analysis.Files |> List.tryFind (fun f -> comparer.Equals(Path.GetFullPath f.Path, document.Path))

            file
            |> Option.bind (fun file ->
                match known.Names.TryGetValue(Path.GetFullPath file.Path) with
                | true, names -> Some(known, file, names)
                | _ -> None)
        | _ -> None

    /// The file that declares a symbol, and the offset in it.
    let declaration (known: Known) (symbol: Symbol) =
        let file = if symbol.Pos < 0 then known.Core else fileOf known.Analysis.Files symbol.Pos
        file, symbol.Pos - file.Start

    // --- The cursor ---

    let mutable canInsertSnippets = false
    let mutable canShowProgress = false
    /// A command of the editor that opens the hint about parameters.
    let mutable hintCommand: string option = None
    /// The offers of the last list, whose details the editor asks for one by one.
    let mutable offered: (int * Known * Offer[]) option = None
    let mutable lists = 0
    /// The last text with a cursor. The list and the hint often need the same one.
    let mutable lastCursor: (Document * int * Known) option = None

    /// The program with a name at the cursor.
    let knownAt (document: Document) offset : Known option =
        match lastCursor with
        | Some(other, otherOffset, known) when obj.ReferenceEquals(other, document) && otherOffset = startOfName document.Text offset -> Some known
        | _ ->
            withCursor document.Text offset
            |> Option.map (fun text ->
                let changed = { document with Text = text }
                let target = targetOf document.Path
                documents[document.Path] <- changed

                try
                    let known = analyzeWith (Recorder(true, true)) target
                    lastCursor <- Some(document, startOfName document.Text offset, known)
                    known
                finally
                    documents[document.Path] <- document)

    /// The offset of a request in a document.
    let offsetOf (document: Document) (parameters: JsonNode) =
        let starts = lineStarts document.Text
        let line = min (starts.Length - 1) (parameters["position"].["line"].GetValue<int>())
        min document.Text.Length (starts[line] + parameters["position"].["character"].GetValue<int>())

    let completionKind (symbol: Symbol) =
        match symbol.Kind with
        | ModuleSymbol -> 9
        | StructSymbol -> 22
        | EnumSymbol -> 13
        | InterfaceSymbol -> 8
        | AliasSymbol | TypeParameterSymbol | MemberTypeSymbol -> 25
        | FunctionSymbol -> 3
        | MethodSymbol -> 2
        | ParameterSymbol -> 6
        | VariableSymbol -> if symbol.IsGlobal && not symbol.CanChange then 21 else 6
        | FieldSymbol -> 5
        | VariantSymbol -> 20

    let completion (document: Document) (parameters: JsonNode) =
        let src = document.Text
        let offset = offsetOf document parameters
        let first = startOfName src offset
        let starts = lineStarts src
        let characterBefore i = if first >= i then src[first - i] else ' '
        let next = let i = endOfName src offset in if i < src.Length then src[i] else ' '

        let wasTyped =
            match parameters["context"] with
            | null -> false
            | context when isNull context["triggerCharacter"] -> false
            | context -> text context["triggerCharacter"] = "."

        /// `1.` can become a number, and nobody asks for names after the dots of a range.
        let isNumber =
            characterBefore 1 = '.'
            && (let start = startOfName src (first - 1)
                start < first - 1 && Char.IsDigit src[start] && not (start > 0 && src[start - 1] = '.'))

        let item (label: string) kind order (inserted: string) isSnippet (extra: (string * JsonNode) list) =
            object (
                [ "label", json label
                  "kind", json (kind: int)
                  "sortText", json $"{order}{label}"
                  "textEdit", object [ "range", range starts first offset; "newText", json inserted ]
                  "insertTextFormat", json (if isSnippet then 2 else 1) ]
                @ extra)

        let keyword word = item word 14 3 word false []

        if characterBefore 1 = '@' then
            array [ for name in [ "align"; "inline"; "layout"; "link"; "noinline"; "only"; "section"; "setup"; "shared"; "teardown"; "test" ] do item name 14 0 name false [] ]
        elif isNumber || (wasTyped && characterBefore 2 = '.') || (first < offset && Char.IsDigit src[first]) then
            array []
        else

        match knownAt document offset with
        | None -> array []
        | Some known ->
            let recorder = known.Analysis.Recorder
            let place = recorder.Place
            let last, around = surroundings src offset
            let isStart = last.IsNone || (match last with Some t -> List.contains t.Text [ "{"; ";"; "private"; "export"; "}"; "=>" ] | None -> false)

            let words =
                match place, around with
                | (MemberName | ImportedName), _ -> []
                | TypeName, _ ->
                    [ "i8"; "i16"; "i32"; "i64"; "isize"; "u8"; "u16"; "u32"; "u64"; "usize"; "f32"; "f64"; "bool"; "char"; "string"; "Never"; "Self"; "const"; "dyn"; "fn" ]
                | Expression, _ ->
                    [ "if"; "match"; "true"; "false"; "self"; "Self"; "uninit"; "unchecked"; "const"
                      "i8"; "i16"; "i32"; "i64"; "isize"; "u8"; "u16"; "u32"; "u64"; "usize"; "f32"; "f64"; "bool"; "char"; "string" ]
                    @ (if isStart then [ "let"; "var"; "for"; "while"; "return"; "break"; "continue"; "defer"; "errdefer"; "fn" ] else [])
                | NoName, _ when not isStart -> []
                | NoName, InFile ->
                    [ "fn"; "struct"; "enum"; "interface"; "implement"; "import"; "export"; "let"; "global"; "type"; "module"; "private"; "extern"; "owned"; "bits" ]
                | NoName, InImplementation -> [ "fn"; "private"; "type" ]
                | NoName, InInterface -> [ "fn"; "type" ]
                | NoName, InFields -> [ "private"; "embed" ]
                | NoName, InBits -> [ "private" ]
                | NoName, InCode -> []

            let isLocal (o: Offer) = not o.Symbol.IsGlobal && (match o.Symbol.Kind with VariableSymbol | ParameterSymbol -> true | _ -> false)

            let offers =
                [| if place <> NoName then
                       yield! recorder.Offers() |> List.filter (fun o -> o.Symbol.Name <> cursorName && o.Symbol.Name <> "_")
                   if place = Expression then
                       for name in [ "panic"; "assert"; "debug_assert"; "size_of"; "align_of"; "slice_from"; "replace"; "forget" ] do
                           offer (builtIn name) (Parentheses(name <> "size_of" && name <> "align_of")) |]

            lists <- lists + 1
            offered <- Some(lists, known, offers)

            array [
                for i, o in Array.indexed offers do
                    let name = o.Symbol.Name
                    let order = if o.Import.IsSome then 4 elif o.Fits then 0 elif isLocal o then 1 else 2

                    let inserted, isSnippet =
                        match o.Shape with
                        | _ when place = ImportedName -> name, false
                        // The type arguments come first, and nothing tells what they are.
                        | Parentheses false when name = "size_of" || name = "align_of" -> $"{name}<$0>()", true
                        | Parentheses _ when next = '(' || next = '<' -> name, false
                        | Parentheses true -> $"{name}($0)", true
                        | Parentheses false -> $"{name}()", false
                        | Braces when next <> '{' -> $"{name} {{ $0 }}", true
                        | _ -> name, false

                    let inserted, isSnippet =
                        if canInsertSnippets || not isSnippet then inserted, isSnippet else name, false

                    let detail =
                        [ if o.Others > 0 then "detail", json $" +{o.Others}"
                          match o.Import with
                          | Some(path, _) -> "description", json path
                          | None -> () ]

                    item name (completionKind o.Symbol) order inserted isSnippet [
                        if not detail.IsEmpty then "labelDetails", object detail
                        "data", array [ json lists; json i ]
                        match o.Import with
                        | Some import ->
                            match importEdit src import with
                            | Some(at, line) ->
                                "additionalTextEdits", array [ object [ "range", range starts at at; "newText", json line ] ]
                            | None -> ()
                        | None -> ()
                        match hintCommand with
                        | Some command when isSnippet && o.Shape = Parentheses true ->
                            "command", object [ "title", json "Show the parameters"; "command", json command ]
                        | _ -> ()
                    ]

                yield! words |> List.map keyword
            ]

    /// Adds the signature and the comment to an entry of the last list.
    let resolve (item: JsonNode) =
        match item["data"], offered with
        | (:? JsonArray as data), Some(list, known, offers) when data[0].GetValue<int>() = list ->
            let symbol = offers[data[1].GetValue<int>()].Symbol
            let file, offset = declaration known symbol
            let item = item.DeepClone()

            // A name without a declaration has nothing more to show.
            if symbol.Pos <> nowhere || builtIns.ContainsKey symbol.Name then
                item["detail"] <- json (signature file.Text symbol offset)
                let comment = documentation file.Text symbol offset
                if comment <> "" then item["documentation"] <- object [ "kind", json "markdown"; "value", json comment ]

            item
        | _ -> item.DeepClone()

    /// The symbol at the position of a request, with where its name starts, and the file and the offset of its declaration.
    let symbolAt (document: Document) (parameters: JsonNode) =
        let starts = lineStarts document.Text

        if parameters["position"].["line"].GetValue<int>() >= starts.Length then
            None
        else
            let offset = startOfName document.Text (offsetOf document parameters)

            namesIn document
            |> Option.bind (fun (known, _, names) ->
                match names.TryGetValue offset with
                | true, symbol ->
                    let file, declared = declaration known symbol
                    Some(symbol, offset, file, declared)
                | _ -> None)

    // --- References ---

    let showMessage (message: string) = notify "window/showMessage" (object [ "type", json 3; "message", json message ])

    /// The name of a file for the editor. It has its own way to write the names of the files that it opened.
    let uriFor path = match documents.TryGetValue path with | true, document -> document.Uri | _ -> uriOf path

    /// The files in a folder that belong to its user. What Git ignores is a product, such as the copy of `std` next to the
    /// compiler.
    let filesIn (folder: string) : string list =
        let fromGit () =
            let start = Diagnostics.ProcessStartInfo("git", RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false)
            for argument in [ "-C"; folder; "ls-files"; "-z"; "-co"; "--exclude-standard"; "--"; "*.cat" ] do start.ArgumentList.Add argument
            start.StandardOutputEncoding <- UTF8Encoding false
            use git = Diagnostics.Process.Start start
            git.StandardInput.Close()
            git.ErrorDataReceived.Add ignore
            git.BeginErrorReadLine()
            let names = git.StandardOutput.ReadToEnd()
            git.WaitForExit()
            if git.ExitCode <> 0 then None
            else Some [ for name in names.Split('\000', StringSplitOptions.RemoveEmptyEntries) do Path.GetFullPath(Path.Combine(folder, name)) ]

        let rec walk (folder: string) : string list =
            [ yield! Directory.GetFiles(folder, "*.cat")
              for inner in Directory.GetDirectories folder do
                  let name = Path.GetFileName inner
                  let isLink = File.GetAttributes(inner).HasFlag FileAttributes.ReparsePoint
                  if not (name.StartsWith '.' || name = "node_modules" || isLink) then yield! walk inner ]

        (try fromGit () with _ -> None)
        |> Option.defaultWith (fun () -> walk folder)
        |> List.filter File.Exists

    /// Shows how far a search is, if it takes longer than a moment.
    let withProgress title (action: (int -> int -> unit) -> 'a) : 'a =
        let watch = Diagnostics.Stopwatch.StartNew()
        let token = $"catc {Guid.NewGuid()}"
        let mutable isShown = false
        let progress value = notify "$/progress" (object [ "token", json token; "value", object value ])

        let step finished all =
            if isCancelled token then raise Cancelled

            if canShowProgress && all > 0 && (isShown || watch.ElapsedMilliseconds > 700L) then
                if not isShown then
                    isShown <- true
                    send (object [ "jsonrpc", json "2.0"; "id", json token; "method", json "window/workDoneProgress/create"; "params", object [ "token", json token ] ])
                    progress [ "kind", json "begin"; "title", json title; "cancellable", json true ]

                progress [ "kind", json "report"; "message", json $"{finished} of {all} programs"; "percentage", json (100 * finished / all) ]

        try action step
        finally if isShown then progress [ "kind", json "end" ]

    let analyzeFor platform target =
        let recorder = Recorder(true, false)
        recorder.FindsUses <- true
        analyze recorder options platform target (librariesOf target) readFile

    let folderOf target =
        match ofPackages.TryGetValue target with
        | true, (_, _, package) -> package.Folder
        | _ ->

        match target with
        | Modules.LibraryAt folder -> folder
        | Modules.ProgramAt path | Modules.TestsAt(path, _) -> if Directory.Exists path then path else Path.GetDirectoryName path

    /// Finds a name in every program where it can occur. The result is what the programs contain, the place of the name, the
    /// programs with their platforms, the files that belong to the user, and the places where the meaning is unknown.
    let search (document: Document) offset requestId title =
        let name = document.Text.Substring(offset, endOfName document.Text offset - offset)
        let own = targetOf document.Path
        let platform = platformOf own
        let world = World(options)
        let programs = ResizeArray<Modules.Target * Platform>()
        let isCoreText = isCore document.Text
        let spot = { File = keyOf (if isCoreText then (coreFile options platform).Path else document.Path); Offset = offset }

        let add target platform =
            world.Add(analyzeFor platform target, platform)
            programs.Add((target, platform))

        let known () = world.Imports.ContainsKey spot || not (world.UsesAt spot).IsEmpty
        let othersOf target = platforms |> List.filter (fun other -> not ((platformOf target).Is other.Name))
        add own platform

        // The name can be in code for another platform.
        for other in othersOf own do
            if not (known ()) && writtenNames document.Text name |> List.contains offset then add own other

        match wantedAt world spot with
        | None -> None
        | Some _ ->
            let roots = if folders.IsEmpty then [ folderOf own ] else folders
            let files = roots |> List.collect filesIn |> List.append (documents.Keys |> Seq.filter (fun path -> roots |> List.exists (fun root -> isInside root path)) |> Seq.toList)
            // Programs contain the core that is next to the compiler, and a source text of it is the same.
            let files = files |> List.distinctBy keyOf |> List.filter (fun path -> not (isCore (readFile path)))
            let mine = files |> List.map keyOf |> HashSet

            let meaning = world.UsesAt spot |> List.tryFind (fun u -> u.Symbol.Kind <> FieldSymbol) |> Option.orElse (List.tryHead (world.UsesAt spot))

            /// Only the program itself can use a name that belongs to a function.
            let isLocal =
                match meaning with
                | Some { Symbol = { Kind = VariableSymbol | ParameterSymbol | TypeParameterSymbol; IsGlobal = false } } -> true
                | _ -> false

            let isHidden = isCalledByLanguage name && not isLocal

            let withName =
                if isLocal then [] else files |> List.filter (fun path -> isHidden || containsWord (readFile path) name)

            let targets =
                withName
                |> List.map (fun path -> try Some(targetOf path) with _ -> None)
                |> List.choose id
                |> List.distinct
                |> List.filter ((<>) own)

            withProgress title (fun step ->
                targets
                |> List.iteri (fun i target ->
                    if isCancelled requestId then raise Cancelled
                    step i targets.Length
                    add target (platformOf target))

                /// The places in a file where the name has no known meaning.
                let unclearIn path =
                    let file = keyOf path

                    [ for offset in writtenNames (readFile path) name do
                          let spot = { File = file; Offset = offset }

                          if (world.UsesAt spot).IsEmpty && not (world.Imports.ContainsKey spot)
                             && not (world.Hidden |> Seq.exists (fun struct (other, isBefore, _, _) -> other = spot && not isBefore)) then
                              path, offset ]

                /// The declaration at the top of a file around an offset.
                let around (text: string) offset =
                    let starts = Parser.parseFile 0 text |> fst |> List.map _.Pos
                    let first = starts |> List.filter (fun start -> start <= offset) |> List.fold max 0
                    let last = starts |> List.filter (fun start -> start > offset) |> List.fold min text.Length
                    first, last

                let unclear () =
                    if isLocal then
                        let first, last = around document.Text offset
                        unclearIn document.Path |> List.filter (fun (_, offset) -> offset >= first && offset < last)
                    else files |> List.filter (fun path -> containsWord (readFile path) name) |> List.collect unclearIn

                /// Whether a program can use the function on another platform without its name.
                let hasPlatformCode target =
                    isHidden && files |> List.exists (fun path ->
                        isInside (folderOf target) path && (containsWord (readFile path) "only" || (Path.GetFileNameWithoutExtension path).Contains '.'))

                // Code for other platforms is only worth a check where the name is unclear.
                let missing = unclear () |> List.map fst |> List.distinct

                let again =
                    own :: targets
                    |> List.distinct
                    |> List.filter (fun target ->
                        hasPlatformCode target
                        || missing |> List.exists (fun path ->
                            match target with
                            | Modules.ProgramAt file when File.Exists file -> keyOf file = keyOf path || isInside (folderOf target) path
                            | _ -> isInside (folderOf target) path))
                    |> List.collect (fun target -> [ for other in othersOf target do if not (programs.Contains((target, other))) then target, other ])

                again
                |> List.iteri (fun i (target, other) ->
                    if isCancelled requestId then raise Cancelled
                    step i again.Length
                    add target other)

                Some(world, spot, name, Seq.toList programs, mine, isLocal, unclear ()))

    /// Runs a search, during which files are read only once to find the programs.
    let searching (action: unit -> 'a) : 'a =
        remembered <- Some(Dictionary(), Dictionary())
        try action ()
        finally remembered <- None

    /// Where a name has no known meaning, for a message.
    let describePlaces (places: (string * int) list) =
        let path, offset = places.Head
        let others = if places.Length = 1 then "" elif places.Length = 2 then ", and in one more place" else $", and in {places.Length - 1} more places"
        $"{Path.GetFileName path}, line {lineOf (readFile path) offset}{others}"

    /// The library that programs use instead of the one that contains a file, if the file is in the source text of `std` or
    /// `math`. Programs use the copies next to the compiler.
    let replacedLibrary (path: string) =
        match targetOf path with
        | Modules.LibraryAt folder ->
            let name = Path.GetFileName folder
            let given = libraries.All |> List.tryFind (fun l -> l.Name = name) |> Option.map _.Folder
            let used = given |> Option.defaultValue (Path.Combine(AppContext.BaseDirectory, name))
            if (name = "std" || name = "math") && keyOf used <> keyOf folder then Some name else None
        | _ -> None

    let references (document: Document) (parameters: JsonNode) requestId : JsonNode option =
        let offset = startOfName document.Text (offsetOf document parameters)
        let isCoreText = isCore document.Text

        searching (fun () ->
            search document offset requestId "Finding references"
            |> Option.map (fun (world, spot, name, _, mine, isLocal, unclear) ->
                let wanted = (wantedAt world spot).Value

                let isWithDeclaration =
                    match parameters["context"] with
                    | null -> true
                    | context when isNull context["includeDeclaration"] -> true
                    | context -> context["includeDeclaration"].GetValue<bool>()

                match unclear with
                | [] ->
                    if not isLocal then
                        replacedLibrary document.Path
                        |> Option.iter (fun library -> showMessage $"Programs use the copy of `{library}` next to the compiler, so their uses are not in this list.")
                | places -> showMessage $"It is unknown what `{name}` means in {describePlaces places}. The list does not contain this."

                let found = usesOf world wanted |> List.filter (fun (spot, _) -> isWithDeclaration || not (wanted.Declared.Contains spot))

                array [
                    // The files of the user come first.
                    for file, uses in found |> List.groupBy (fun (spot, _) -> spot.File) |> List.sortBy (fun (file, _) -> not (mine.Contains file), file) do
                        let source = world.Files[file]

                        if File.Exists source.Path then
                            let path = Path.GetFullPath source.Path
                            let uri = if isCoreText && source.Path = (coreFile options platform).Path then document.Uri else uriFor path
                            let starts, tokens = lineStarts source.Text, allTokens source.Text

                            for first, last in uses |> List.map (fun (spot, isBefore) -> rangeOf tokens (spot.Offset, isBefore)) |> List.distinct |> List.sort do
                                object [ "uri", json uri; "range", range starts first last ]
                ]))

    // --- Rename ---

    /// Why the thing at a place cannot have another name, whatever the name is.
    let refusal (world: World) (spot: Spot) name (mine: HashSet<string>) isLocal =
        let uses = world.UsesAt spot

        match uses |> List.tryFind (fun u -> u.Symbol.Kind <> FieldSymbol) |> Option.orElse (List.tryHead uses) with
        | Some { Symbol = { Kind = ModuleSymbol } } -> Some $"`{name}` is a module, whose name is the one of a file or a folder"
        | _ ->
            let wanted = (wantedAt world spot).Value
            let family = world.Family(Seq.toList wanted.Declared)

            let isForC (declared: Spot) =
                match world.Files.TryGetValue declared.File with
                | true, file ->
                    Parser.parseFile 0 file.Text
                    |> fst
                    |> List.exists (fun item ->
                        match item.Declaration with
                        | Extern(_, members) -> members |> List.exists (function FunctionMember(_, _, f) -> f.Name.Pos = declared.Offset | _ -> false)
                        | _ -> false)
                | _ -> false

            match world.Imports.TryGetValue spot with
            | true, import when import.Meanings.Length > 1 ->
                Some $"this imports {import.Meanings.Length} functions `{name}`. Rename one of them at its declaration or at a call"
            | _ ->

            match family |> Seq.tryFind (fun declared -> declared.Offset < 0 || not (mine.Contains declared.File)) with
            | Some declared when declared.Offset < 0 -> Some $"`{name}` is a part of the language"
            | Some declared ->
                let path = world.Files[declared.File].Path
                let what = if (Path.GetFileName path) = "core.cat" then "the language itself" else $"`{path}`, which is not in the open folder"
                Some $"`{name}` is declared in {what}"
            | None when name = "main" && uses |> List.exists (fun u -> u.Symbol.Kind = FunctionSymbol) -> Some "a program starts with the function `main`"
            | None when not isLocal && (replacedLibrary world.Files[spot.File].Path).IsSome ->
                let library = (replacedLibrary world.Files[spot.File].Path).Value
                Some $"programs use the copy of `{library}` next to the compiler, so their uses of `{name}` would stay as they are"
            | None when family |> Seq.exists isForC -> Some $"`{name}` is a function for C, which knows it by this name"
            | None -> None

    let prepareRename (document: Document) parameters : JsonNode option =
        symbolAt document parameters
        |> Option.map (fun (symbol, offset, _, _) ->
            if symbol.Kind = ModuleSymbol then raise (Refused $"`{symbol.Name}` is a module, whose name is the one of a file or a folder")
            if symbol.Pos = nowhere || symbol.Pos < 0 && not (isCore document.Text) then raise (Refused $"`{symbol.Name}` is a part of the language")
            object [ "range", range (lineStarts document.Text) offset (endOfName document.Text offset); "placeholder", json symbol.Name ])

    let rename (document: Document) (parameters: JsonNode) requestId : JsonNode option =
        let offset = startOfName document.Text (offsetOf document parameters)
        let newName = text parameters["newName"]

        match tokensOf newName with
        | [| { Kind = NameToken; Text = found }; { Kind = End } |] when found = newName && newName <> "_" && newName <> cursorName -> ()
        | _ -> raise (Refused $"`{newName}` cannot be a name")

        if newName.StartsWith "core_" then raise (Refused "names that start with `core_` belong to the language")

        searching (fun () ->
            match search document offset requestId $"Renaming to `{newName}`" with
            | None -> raise (Refused "this has no name that can change, or its meaning is unknown")
            | Some(_, _, name, _, _, _, _) when name = newName -> Some(object [ "changes", object [] ])
            | Some(world, spot, name, programs, mine, isLocal, unclear) ->
                refusal world spot name mine isLocal |> Option.iter (fun reason -> raise (Refused reason))

                match unclear with
                | [] -> ()
                | places -> raise (Refused $"it is unknown what `{name}` means in {describePlaces places}")

                let family = world.Family(Seq.toList (wantedAt world spot).Value.Declared)
                let edits = editsFor world family name newName

                for file in edits.Keys do
                    if not (mine.Contains file) then raise (Refused $"`{world.Files[file].Path}` uses `{name}`, but is not in the open folder")

                // The change happens in a copy first, where every name must keep its meaning.
                let before = Dictionary documents

                let after =
                    try
                        for entry in edits do
                            let source = world.Files[entry.Key]
                            let path = Path.GetFullPath source.Path
                            documents[path] <- { Uri = uriFor path; Path = path; Text = apply source.Text entry.Value }

                        let after = World(options)

                        withProgress $"Checking `{newName}`" (fun step ->
                            programs
                            |> List.iteri (fun i (target, platform) ->
                                if isCancelled requestId then raise Cancelled
                                step i programs.Length
                                after.Add(analyzeFor platform target, platform)))

                        after
                    finally
                        documents.Clear()
                        for entry in before do documents[entry.Key] <- entry.Value

                match firstDifference world after edits with
                | Some(_, reason) -> raise (Refused reason)
                | None -> ()

                Some(object [
                    "changes",
                    object [
                        for entry in edits do
                            let source = world.Files[entry.Key]
                            let path = Path.GetFullPath source.Path
                            let starts = lineStarts source.Text

                            uriFor path,
                            array [
                                for edit in entry.Value |> Seq.sortBy _.Offset do
                                    object [ "range", range starts edit.Offset (edit.Offset + edit.Length); "newText", json edit.Text ]
                            ]
                    ]
                ]))

    // --- Requests ---

    let documentOf (parameters: JsonNode) =
        pathOf (text parameters["textDocument"].["uri"])
        |> Option.bind (fun path -> match documents.TryGetValue path with | true, document -> Some document | _ -> None)

    let hover document parameters =
        symbolAt document parameters
        |> Option.map (fun (symbol, offset, file, declared) ->
            let comment = documentation file.Text symbol declared
            let code = $"```catlang\n{signature file.Text symbol declared}\n```"

            object [
                "contents", object [ "kind", json "markdown"; "value", json (if comment = "" then code else $"{code}\n\n{comment}") ]
                "range", range (lineStarts document.Text) offset (endOfName document.Text offset)
            ])

    let definition document parameters =
        symbolAt document parameters
        |> Option.bind (fun (symbol, _, file, declared) ->
            // The compiler writes `std.c` itself.
            if symbol.Pos = nowhere || not (File.Exists file.Path) then
                None
            else
                let path = Path.GetFullPath file.Path
                let uri = match documents.TryGetValue path with | true, open' -> open'.Uri | _ -> uriOf path
                let last = if symbol.Kind = ModuleSymbol then declared else endOfName file.Text declared
                Some(object [ "uri", json uri; "range", range (lineStarts file.Text) declared last ]))

    /// The parameters of the call around the cursor.
    let signatureHelp (document: Document) parameters =
        let offset = offsetOf document parameters

        callAround document.Text offset
        |> Option.bind (fun call ->
            let asItIs () = namesIn document |> Option.map (fun (known, _, _) -> known)

            // Nothing is missing at the cursor in the text of a string, or in front of an argument.
            let isBefore =
                match document.Text.IndexOfAny([| '\n'; ')'; ','; ']'; '}' |], offset) with
                | -1 -> false
                | stop -> document.Text.Substring(offset, stop - offset).Trim() <> ""

            let known = if isBefore then asItIs () else knownAt document offset |> Option.orElseWith asItIs

            known |> Option.map (fun known -> call, known))
        |> Option.bind (fun (call, known) ->
            let names = match known.Names.TryGetValue document.Path with | true, names -> names | _ -> SortedDictionary()
            let find offset = match names.TryGetValue offset with | true, symbol -> Some symbol | _ -> None

            let candidates =
                known.Analysis.Files
                |> List.tryFind (fun f -> comparer.Equals(Path.GetFullPath f.Path, document.Path))
                |> Option.map (fun file -> known.Analysis.Recorder.Candidates(file.Start + call.Name))
                |> Option.defaultValue []

            let chosen = find call.Name

            let candidates =
                match candidates, chosen with
                | [], Some({ Kind = FunctionSymbol | MethodSymbol | VariantSymbol } as symbol) -> [ symbol ]
                | _ -> candidates

            // `Pet.grow(pet, 2)` writes the value before the dot of `pet.grow(2)` as an argument.
            let isQualified =
                match call.Owner |> Option.bind find with
                | Some { Kind = StructSymbol | EnumSymbol | InterfaceSymbol | AliasSymbol | TypeParameterSymbol } -> true
                | _ -> false

            let signatures =
                candidates
                |> List.map (fun symbol ->
                    let file, declared = declaration known symbol
                    let label, places = callSignature (signature file.Text symbol declared) (symbol.Kind = MethodSymbol && not isQualified)
                    label, places, documentation file.Text symbol declared)

            if signatures.IsEmpty then
                None
            else
                /// Whether the last parameter takes any number of arguments, as `params` or as a value pack.
                let takesMore (label: string) (first, last) =
                    let parameter = label.Substring(first, last - first)
                    parameter.Contains "params " || parameter.Contains ": ..."

                let accepts (label: string, places: (int * int) list, _) =
                    places.Length > call.Argument || (match List.tryLast places with Some place -> takesMore label place | None -> call.Argument = 0)

                let isChosen (symbol: Symbol) = (match chosen with Some other -> other.Pos = symbol.Pos | None -> false)
                let fitting = List.zip candidates signatures |> List.indexed |> List.filter (fun (_, (_, s)) -> accepts s)

                let active =
                    match fitting |> List.tryFind (fun (_, (symbol, _)) -> isChosen symbol), fitting with
                    | Some(i, _), _ | None, (i, _) :: _ -> i
                    | _ -> 0

                /// Every further argument belongs to the last parameter if it takes any number of them.
                let argument (label: string, places: (int * int) list, _) =
                    match List.tryLast places with
                    | Some place when takesMore label place -> min call.Argument (places.Length - 1)
                    | _ -> call.Argument

                Some(object [
                    "signatures",
                    array [
                        for label, places, comment in signatures do
                            object [
                                "label", json label
                                if comment <> "" then "documentation", object [ "kind", json "markdown"; "value", json comment ]
                                "parameters", array [ for first, last in places do object [ "label", array [ json first; json last ] ] ]
                            ]
                    ]
                    "activeSignature", json active
                    "activeParameter", json (argument signatures[active])
                ]))

    let semanticTokens (document: Document) =
        let starts = lineStarts document.Text
        let data = ResizeArray<int>()
        let mutable lastLine, lastCharacter = 0, 0

        match namesIn document with
        | None -> ()
        | Some(_, file, names) ->
            for entry in names do
                let symbol = entry.Value

                // The patterns of the editor already color `self`.
                if symbol.Name <> "self" then
                    let line, character = lineAndCharacter starts entry.Key
                    let isDeclaration = symbol.Kind <> ModuleSymbol && symbol.Pos = file.Start + entry.Key
                    let isFixed = symbol.Kind = VariableSymbol && not symbol.CanChange

                    data.AddRange
                        [ line - lastLine
                          (if line = lastLine then character - lastCharacter else character)
                          symbol.Name.Length
                          tokenType symbol.Kind
                          (if isDeclaration then 1 else 0) + (if isFixed then 2 else 0) ]

                    lastLine <- line
                    lastCharacter <- character

        object [ "data", array (data |> Seq.map json) ]

    let capabilities =
        object [
            "capabilities",
            object [
                // The editor sends the whole text after a change.
                "textDocumentSync", object [ "openClose", json true; "change", json 1 ]
                "workspace", object [ "workspaceFolders", object [ "supported", json true; "changeNotifications", json true ] ]
                "hoverProvider", json true
                "definitionProvider", json true
                "referencesProvider", json true
                "renameProvider", object [ "prepareProvider", json true ]
                "documentSymbolProvider", json true
                "completionProvider", object [ "triggerCharacters", array [ json "."; json "@" ]; "resolveProvider", json true ]
                "signatureHelpProvider", object [ "triggerCharacters", array [ json "("; json "," ] ]
                "semanticTokensProvider",
                object [
                    "legend",
                    object [ "tokenTypes", array (tokenTypes |> Seq.map json); "tokenModifiers", array (tokenModifiers |> Seq.map json) ]
                    "full", json true
                ]
            ]
            "serverInfo", object [ "name", json "catc" ]
        ]

    let foldersIn (given: JsonNode) =
        given.AsArray() |> Seq.choose (fun folder -> pathOf (text folder["uri"])) |> Seq.map Path.TrimEndingDirectorySeparator |> Seq.toList

    let setFolders (parameters: JsonNode) =
        folders <-
            match parameters["workspaceFolders"], parameters["rootUri"] with
            | (:? JsonArray as given), _ -> foldersIn given
            | _, null -> []
            | _, root -> pathOf (text root) |> Option.map Path.TrimEndingDirectorySeparator |> Option.toList

    /// The answer to a request, or `None` for a method that the server does not have.
    let answer name (parameters: JsonNode) requestId : JsonNode option =
        let about (find: Document -> JsonNode option) = documentOf parameters |> Option.bind find |> Option.toObj |> Some

        match name with
        | "initialize" ->
            setFolders parameters

            let find (names: string list) = names |> List.fold (fun (node: JsonNode) name -> if isNull node then null else node[name]) parameters
            let snippets = find [ "capabilities"; "textDocument"; "completion"; "completionItem"; "snippetSupport" ]
            canInsertSnippets <- not (isNull snippets) && snippets.GetValue<bool>()
            let progress = find [ "capabilities"; "window"; "workDoneProgress" ]
            canShowProgress <- not (isNull progress) && progress.GetValue<bool>()
            hintCommand <- find [ "initializationOptions"; "hintCommand" ] |> Option.ofObj |> Option.map text
            Some capabilities
        | "shutdown" -> Some null
        | "textDocument/hover" -> about (fun document -> hover document parameters)
        | "textDocument/definition" -> about (fun document -> definition document parameters)
        | "textDocument/references" -> about (fun document -> references document parameters requestId)
        | "textDocument/prepareRename" -> about (fun document -> prepareRename document parameters)
        | "textDocument/rename" -> about (fun document -> rename document parameters requestId)
        | "textDocument/completion" -> about (fun document -> Some(completion document parameters))
        | "completionItem/resolve" -> Some(resolve parameters)
        | "textDocument/signatureHelp" -> about (fun document -> signatureHelp document parameters)
        | "textDocument/documentSymbol" -> about (fun document -> Some(outline document.Text))
        | "textDocument/semanticTokens/full" -> about (fun document -> Some(semanticTokens document))
        | _ -> None

    /// What the server knows can be wrong now.
    let expire () =
        isOutdated <- true
        lastCursor <- None

    let change uri (newText: string option) =
        match pathOf uri with
        | None -> ()
        | Some path ->
            match newText with
            | Some text -> documents[path] <- { Uri = uri; Path = path; Text = normalized text }
            | None -> documents.Remove path |> ignore

            expire ()

    let handleNotification name (parameters: JsonNode) =
        match name with
        | "textDocument/didOpen" ->
            let document = parameters["textDocument"]
            change (text document["uri"]) (Some(text document["text"]))
        | "textDocument/didChange" ->
            let changes = parameters["contentChanges"].AsArray()
            if changes.Count > 0 then change (text parameters["textDocument"].["uri"]) (Some(text changes[changes.Count - 1].["text"]))
        | "textDocument/didClose" -> change (text parameters["textDocument"].["uri"]) None
        | "workspace/didChangeWatchedFiles" -> expire ()
        | "workspace/didChangeWorkspaceFolders" ->
            let event = parameters["event"]
            let removed = foldersIn event["removed"] |> List.map keyOf
            folders <- (folders |> List.filter (fun folder -> not (List.contains (keyOf folder) removed))) @ foldersIn event["added"]
        | _ -> ()

    member _.IsOutdated = isOutdated
    member _.Update() = update ()

    member _.Handle(message: JsonNode) =
        let name = text message["method"]
        let parameters = message["params"]

        match message["id"] with
        | null -> handleNotification name parameters
        | id ->
            let reply (name: string) (value: JsonNode) =
                send (object [ "jsonrpc", json "2.0"; "id", id.DeepClone(); name, value ])

            let requestId = id.ToJsonString()
            let fail (code: int) (message: string) = reply "error" (object [ "code", json code; "message", json message ])

            try
                if isCancelled requestId then raise Cancelled

                match answer name parameters requestId with
                | Some result -> reply "result" result
                | None -> fail -32601 $"catc has no method {name}"
            with
            | Cancelled -> fail -32800 "cancelled"
            | Refused reason -> fail -32803 reason
            | e ->
                eprintfn $"{e}"
                fail -32603 e.Message

/// Reads the next message, or gives `None` at the end of the input.
let private readMessage (input: Stream) : JsonNode option =
    let readLine () =
        let line = StringBuilder()
        let mutable c = input.ReadByte()

        while c >= 0 && c <> int '\n' do
            if c <> int '\r' then line.Append(char c) |> ignore
            c <- input.ReadByte()

        if c < 0 then None else Some(line.ToString())

    let rec readLength length =
        match readLine () with
        | None -> None
        | Some "" -> length
        | Some line when line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) -> readLength (Some(int (line.Substring 15)))
        | Some _ -> readLength length

    readLength None
    |> Option.map (fun length ->
        let body = Array.zeroCreate<byte> length
        input.ReadExactly body
        JsonNode.Parse(ReadOnlySpan body))

/// Answers an editor until it says that the server should stop. The result is the exit code.
let run options platform libraries =
    use input = Console.OpenStandardInput()
    use output = Console.OpenStandardOutput()
    use messages = new BlockingCollection<JsonNode option>()

    /// The requests whose answers the editor no longer needs. It cancels most of them while somebody types. A user can also
    /// cancel a search by its progress.
    let cancelled = ConcurrentDictionary<string, bool>()
    let server = Server(options, platform, libraries, output, cancelled.ContainsKey)

    // Messages are read while a program is checked, so that the pause between them is the one of the user.
    let read () =
        try
            let mutable goOn = true

            while goOn do
                let message = readMessage input
                goOn <- message.IsSome

                match message with
                | Some message when not (isNull message["method"]) && text message["method"] = "$/cancelRequest" ->
                    cancelled[message["params"].["id"].ToJsonString()] <- true
                | Some message when not (isNull message["method"]) && text message["method"] = "window/workDoneProgress/cancel" ->
                    cancelled[text message["params"].["token"]] <- true
                | _ -> messages.Add message
        with e ->
            eprintfn $"{e.Message}"
            messages.Add None

    Thread(read, IsBackground = true).Start()

    let rec loop isStopping =
        let mutable next = None

        if not (messages.TryTake(&next, (if server.IsOutdated then pause else Timeout.Infinite))) then
            server.Update()
            loop isStopping
        else
            match next with
            // What does not have a method is an answer, and the server asks for nothing.
            | Some message when isNull message["method"] -> loop isStopping
            | Some message when text message["method"] = "exit" -> if isStopping then 0 else 1
            | Some message ->
                let isStopping = isStopping || text message["method"] = "shutdown"

                try
                    server.Handle message
                    // The rest are cancelled requests that already had their answer.
                    if messages.Count = 0 then cancelled.Clear()
                with e ->
                    eprintfn $"{e}"

                loop isStopping
            | None -> 1

    loop false
