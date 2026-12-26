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
open CatLang.Syntax
open CatLang.Symbols
open CatLang.Lexer
open CatLang.Analysis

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

let private isNamePart c = Char.IsLetterOrDigit c || c = '_'

let private endOfName (src: string) offset =
    let mutable i = offset
    while i < src.Length && isNamePart src[i] do i <- i + 1
    i

/// The tokens of a text. The ones inside a formatted literal are a part of it.
let private tokensOf (src: string) = tokenize src (ResizeArray())

let private isSymbol text (t: Token) = t.Kind = Symbol && t.Text = text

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

let private endOf (t: Token) = t.Pos + t.Text.Length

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

    if not canHaveOne then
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
        let word = match symbol.IsGlobal, symbol.CanChange with | true, true -> "global var" | _, true -> "var" | _ -> "let"
        withType $"{word} {symbol.Name}"
    | FieldSymbol -> withType symbol.Name
    | VariantSymbol -> $"""{typeText}.{written 0 (isSymbol ",")}"""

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
            | TypeMember(name, _, _) -> Some(part OutlineKind.Class name []))

    let rec entries (items: Item list) =
        items
        |> List.collect (fun item ->
            let anything _ = false
            let whole kind (name: Name) children = [ named kind name item.Pos (endFrom name.Pos anything) children ]

            match item.Declaration with
            | Import _ | ElidedItem -> []
            | Module(name, items) -> whole OutlineKind.Module name (entries items)
            | FunctionItem f -> [ functionEntry OutlineKind.Function f item.Pos ]
            | Struct(name, _, fields) | ExternUnion(name, fields) -> whole OutlineKind.Struct name (fieldEntries fields)
            | Enum(name, _, variants) ->
                whole OutlineKind.Enum name (variants |> List.map (fun v -> part OutlineKind.EnumMember v.Name []))
            | TypeAlias(name, _, _) -> whole OutlineKind.Class name []
            | Interface(name, _, _, members) -> whole OutlineKind.Interface name (memberEntries members)
            | Extern(_, members) -> memberEntries members
            | Global(isVar, binding, _, start) ->
                let last = endFrom start.Pos anything

                boundNames binding
                |> List.map (fun name -> named (if isVar then OutlineKind.Variable else OutlineKind.Constant) name item.Pos last [])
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

let private mainFunction = Regex(@"^[ \t]*fn\s+main\s*\(", RegexOptions.Multiline)

type private Server(options: Checker.Options, platform: string, libraries: (string * string) list, output: Stream) =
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

    let sources folder =
        if Directory.Exists folder then Directory.GetFiles(folder, "*.cat") |> Array.toList else []

    let hasMain path = mainFunction.IsMatch(readFile path)

    /// The folder above, and the ones above it, from the inside out.
    let rec above (folder: string) = seq { if not (String.IsNullOrEmpty folder) then yield folder; yield! above (Path.GetDirectoryName folder) }

    /// The program or the library that a file belongs to. A folder with one `main` is a program of all the modules in it, and
    /// each file in a folder with several is a program of its own.
    let targetOf (path: string) =
        let folder = Path.GetDirectoryName path

        // Every program contains it.
        if isCore (readFile path) then Modules.LibraryAt(Path.Combine(AppContext.BaseDirectory, "std")) else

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

    let analyze target =
        let analysis = analyze options platform target libraries readFile
        let core = coreFile platform
        let files = List.toArray (core :: analysis.Files)
        let firsts = files |> Array.map _.Start
        let names = Dictionary<string, SortedDictionary<int, Symbol>>(comparer)

        for entry in analysis.Symbols do
            let i = Array.BinarySearch(firsts, entry.Key)
            let file = files[if i >= 0 then i else max 0 (~~~i - 1)]
            let offset = entry.Key - file.Start

            if offset < file.Text.Length then
                // The position of `.Bow` is the one of the dot.
                let offset = if file.Text[offset] = '.' then offset + 1 else offset

                // The compiler also makes names of its own, which the text does not contain.
                if file.Text.Substring(offset, endOfName file.Text offset - offset) = entry.Value.Name then
                    let path = Path.GetFullPath file.Path

                    if not (names.ContainsKey path) then names[path] <- SortedDictionary()
                    names[path][offset] <- entry.Value

        { Analysis = analysis; Core = core; Names = names }

    let publish (path: string) (diagnostics: JsonNode seq) =
        let uri = match documents.TryGetValue path with | true, document -> document.Uri | _ -> uriOf path
        notify "textDocument/publishDiagnostics" (object [ "uri", json uri; "diagnostics", array diagnostics ])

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

            for target in documents.Keys |> Seq.map targetOf |> Seq.distinct |> Seq.toList do
                try
                    programs[target] <- analyze target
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

    // --- Requests ---

    let documentOf (parameters: JsonNode) =
        pathOf (text parameters["textDocument"].["uri"])
        |> Option.bind (fun path -> match documents.TryGetValue path with | true, document -> Some document | _ -> None)

    /// The symbol at the position of a request, with where its name starts, and the file and the offset of its declaration.
    let symbolAt (document: Document) (parameters: JsonNode) =
        let starts = lineStarts document.Text
        let line = parameters["position"].["line"].GetValue<int>()

        if line >= starts.Length then
            None
        else
            let mutable offset = min document.Text.Length (starts[line] + parameters["position"].["character"].GetValue<int>())
            while offset > 0 && isNamePart document.Text[offset - 1] do offset <- offset - 1

            namesIn document
            |> Option.bind (fun (known, _, names) ->
                match names.TryGetValue offset with
                | true, symbol ->
                    let file = if symbol.Pos < 0 then known.Core else fileOf known.Analysis.Files symbol.Pos
                    Some(symbol, offset, file, symbol.Pos - file.Start)
                | _ -> None)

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
            if not (File.Exists file.Path) then
                None
            else
                let path = Path.GetFullPath file.Path
                let uri = match documents.TryGetValue path with | true, open' -> open'.Uri | _ -> uriOf path
                let last = if symbol.Kind = ModuleSymbol then declared else endOfName file.Text declared
                Some(object [ "uri", json uri; "range", range (lineStarts file.Text) declared last ]))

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
                "hoverProvider", json true
                "definitionProvider", json true
                "documentSymbolProvider", json true
                "semanticTokensProvider",
                object [
                    "legend",
                    object [ "tokenTypes", array (tokenTypes |> Seq.map json); "tokenModifiers", array (tokenModifiers |> Seq.map json) ]
                    "full", json true
                ]
            ]
            "serverInfo", object [ "name", json "catc" ]
        ]

    let setFolders (parameters: JsonNode) =
        let ofUri (node: JsonNode) = if isNull node then None else pathOf (text node)

        folders <-
            (match parameters["workspaceFolders"] with
             | :? JsonArray as given -> given |> Seq.choose (fun f -> ofUri f["uri"]) |> Seq.toList
             | _ -> ofUri parameters["rootUri"] |> Option.toList)
            |> List.map Path.TrimEndingDirectorySeparator

    /// The answer to a request, or `None` for a method that the server does not have.
    let answer name (parameters: JsonNode) : JsonNode option =
        let about (find: Document -> JsonNode option) = documentOf parameters |> Option.bind find |> Option.toObj |> Some

        match name with
        | "initialize" ->
            setFolders parameters
            Some capabilities
        | "shutdown" -> Some null
        | "textDocument/hover" -> about (fun document -> hover document parameters)
        | "textDocument/definition" -> about (fun document -> definition document parameters)
        | "textDocument/documentSymbol" -> about (fun document -> Some(outline document.Text))
        | "textDocument/semanticTokens/full" -> about (fun document -> Some(semanticTokens document))
        | _ -> None

    let change uri (newText: string option) =
        match pathOf uri with
        | None -> ()
        | Some path ->
            match newText with
            | Some text -> documents[path] <- { Uri = uri; Path = path; Text = normalized text }
            | None -> documents.Remove path |> ignore

            isOutdated <- true

    let handleNotification name (parameters: JsonNode) =
        match name with
        | "textDocument/didOpen" ->
            let document = parameters["textDocument"]
            change (text document["uri"]) (Some(text document["text"]))
        | "textDocument/didChange" ->
            let changes = parameters["contentChanges"].AsArray()
            if changes.Count > 0 then change (text parameters["textDocument"].["uri"]) (Some(text changes[changes.Count - 1].["text"]))
        | "textDocument/didClose" -> change (text parameters["textDocument"].["uri"]) None
        | "workspace/didChangeWatchedFiles" -> isOutdated <- true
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

            try
                match answer name parameters with
                | Some result -> reply "result" result
                | None -> reply "error" (object [ "code", json -32601; "message", json $"catc has no method {name}" ])
            with e ->
                eprintfn $"{e}"
                reply "error" (object [ "code", json -32603; "message", json e.Message ])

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
    let server = Server(options, platform, libraries, output)
    use messages = new BlockingCollection<JsonNode option>()

    // Messages are read while a program is checked, so that the pause between them is the one of the user.
    let read () =
        try
            let mutable goOn = true

            while goOn do
                let message = readMessage input
                goOn <- message.IsSome
                messages.Add message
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
                with e ->
                    eprintfn $"{e}"

                loop isStopping
            | None -> 1

    loop false
