/// Divides source text into tokens, as docs/grammar.md describes.
module CatLang.Lexer

open System
open System.Collections.Generic
open System.Text
open CatLang.Syntax

type TokenKind =
    | Symbol
    | Keyword
    | NameToken
    | IntToken of bigint
    | FloatToken
    | StringToken of string
    | CStringToken of string
    | Utf16StringToken of string
    | FStringToken of FPart list
    | CharToken of int
    /// The end of a line, if it ends a statement.
    | NewLine
    | End

and Token = { Kind: TokenKind; Text: string; Pos: Pos }

/// A hole holds the tokens of its expression, which the parser reads later.
and FPart =
    | FText of string
    | FHole of Token[] * format: string option

let private words (text: string) = HashSet(text.Split(' ', StringSplitOptions.RemoveEmptyEntries))

let private keywords =
    words
        "as break case const continue defer dyn else embed enum errdefer export extern false fn for global if implement \
         import in interface let match module owned params private return self Self struct true type unchecked uninit \
         union var via while"

let private assignSymbols = "= += -= *= /= %= &= |= ^= <<= +%= -%= *%="
let private binarySymbols = "+ - * / % & | ^ << == != < <= >= > && || ?? .. ..= +% -% *%"
let private otherSymbols = "... => -> ~ ! ? . , : ; @ ( ) [ ] { }"

let private symbols =
    words (String.Join(' ', assignSymbols, binarySymbols, otherSymbols))
    |> Seq.sortByDescending String.length
    |> Seq.toArray

let private cannotEnd =
    let set = words (String.Join(' ', assignSymbols, binarySymbols, "( [ { , . : ; => -> as as! @"))
    set.Remove ">" |> ignore
    set

/// The words and symbols that an operand can follow. `!` is not here, because it can also come after an operand.
let private beforeOperand =
    let set = words "> ~ if else match in return"
    set.UnionWith cannotEnd
    set

let private cannotBegin =
    let set = words (String.Join(' ', assignSymbols, binarySymbols, ". , : ) ] => -> ? as as! else via"))
    set.ExceptWith [ "+"; "-"; "*"; "&" ]
    set

let private isDigit c = c >= '0' && c <= '9'
let private isNameStart c = Char.IsLetter c || c = '_'
let private isNamePart c = Char.IsLetterOrDigit c || c = '_'

/// Reads tokens from `start`. Inside a formatted literal (`inHole`), reading stops at the `}` or `:` that ends the hole.
type private Reader(src: string, start: Pos, inHole: bool, errors: ResizeArray<Diagnostic>) =
    let tokens = ResizeArray<Token>()
    let brackets = Stack<string>()
    let mutable pos = start
    let mutable newLine = false
    let mutable finished = false

    let at offset = if pos + offset < src.Length then src[pos + offset] else '\000'
    let startsWith (text: string) = String.CompareOrdinal(src, pos, text, 0, text.Length) = 0
    let error at message = errors.Add { Pos = at; Message = message }
    /// The length of the character here. One that does not fit in 16 bits has two parts.
    let characterLength () = if Char.IsHighSurrogate(at 0) && Char.IsLowSurrogate(at 1) then 2 else 1

    let add kind (text: string) tokenPos =
        let last = if tokens.Count > 0 then Some tokens[tokens.Count - 1] else None

        let bracketIgnoresLines =
            if brackets.Count = 0 then inHole else brackets.Peek() = "(" || brackets.Peek() = "["

        // The text of a string literal must not be mistaken for a symbol.
        let isWord kind = (match kind with Symbol | Keyword -> true | _ -> false)

        match last with
        | Some last when
            newLine
            && not bracketIgnoresLines
            && not (isWord last.Kind && cannotEnd.Contains last.Text)
            && not (isWord kind && cannotBegin.Contains text)
            ->
            tokens.Add { Kind = NewLine; Text = "end of line"; Pos = last.Pos + last.Text.Length }
        | _ -> ()

        newLine <- false

        if kind = Symbol then
            match text with
            | "(" | "[" | "{" -> brackets.Push text
            | ")" | "]" | "}" when brackets.Count > 0 -> brackets.Pop() |> ignore
            | _ -> ()

        tokens.Add { Kind = kind; Text = text; Pos = tokenPos }

    /// Whether an operand can start here. Otherwise, a `"` in a hole ends the literal around it, whose `}` is missing.
    let expectsOperand () =
        let rec isAfter i =
            if i < 0 then
                true
            else
                match tokens[i].Kind with
                | Symbol when tokens[i].Text = "!" -> isAfter (i - 1)
                | Symbol | Keyword -> beforeOperand.Contains tokens[i].Text
                | _ -> false

        isAfter (tokens.Count - 1)

    let skipBlockComment () =
        let start = pos
        let mutable depth = 1
        pos <- pos + 2

        while depth > 0 && pos < src.Length do
            if startsWith "/*" then
                depth <- depth + 1
                pos <- pos + 2
            elif startsWith "*/" then
                depth <- depth - 1
                pos <- pos + 2
            else
                if src[pos] = '\n' then newLine <- true
                pos <- pos + 1

        if depth > 0 then error start "this comment does not end"

    /// Reads one character or escape sequence of a literal.
    let readCharacter () : int =
        if at 0 <> '\\' then
            if Char.IsHighSurrogate(at 0) && Char.IsLowSurrogate(at 1) then
                pos <- pos + 2
                Char.ConvertToUtf32(src[pos - 2], src[pos - 1])
            else
                pos <- pos + 1
                int src[pos - 1]
        else
            let start = pos
            let escape = at 1
            pos <- pos + 1
            pos <- min src.Length (pos + characterLength ())

            match escape with
            | 'n' -> int '\n'
            | 't' -> int '\t'
            | '"' | '\'' | '\\' -> int escape
            | 'u' when at 0 = '{' ->
                let close = src.IndexOf('}', pos)
                let digits = if close < 0 then "" else src.Substring(pos + 1, close - pos - 1)
                let ok, value = Int32.TryParse(digits, Globalization.NumberStyles.AllowHexSpecifier, null)

                if ok && value >= 0 && value <= 0x10FFFF && not (value >= 0xD800 && value <= 0xDFFF) then
                    pos <- close + 1
                    value
                else
                    error start "this is not a Unicode code point"
                    0
            | _ ->
                error start "unknown escape sequence"
                0

    let readString () =
        let start = pos
        let prefix = if at 0 = '"' then ' ' else at 0
        pos <- pos + (if prefix = ' ' then 1 else 2)
        let parts = ResizeArray<FPart>()
        let text = StringBuilder()
        let mutable go = true

        let flush () =
            if text.Length > 0 then
                parts.Add(FText(text.ToString()))
                text.Clear() |> ignore

        while go do
            if pos >= src.Length || src[pos] = '\n' then
                error start "this string does not end"
                go <- false
            elif src[pos] = '"' then
                pos <- pos + 1
                go <- false
            elif prefix = 'f' && (startsWith "{{" || startsWith "}}") then
                text.Append src[pos] |> ignore
                pos <- pos + 2
            elif prefix = 'f' && src[pos] = '}' then
                error pos "write }} for a brace in a formatted literal"
                pos <- pos + 1
            elif prefix = 'f' && src[pos] = '{' then
                flush ()
                let reader = Reader(src, pos + 1, true, errors)
                let hole: Token[] = reader.Run()
                pos <- reader.Pos

                let format =
                    if at 0 <> ':' then
                        None
                    else
                        let formatStart = pos + 1
                        while pos < src.Length && src[pos] <> '}' && src[pos] <> '"' && src[pos] <> '\n' do
                            pos <- pos + 1
                        Some(src.Substring(formatStart, pos - formatStart))

                if at 0 = '}' then pos <- pos + 1 else error pos "expected } in the formatted literal"
                parts.Add(FHole(hole, format))
            else
                text.Append(Char.ConvertFromUtf32(readCharacter ())) |> ignore

        let whole = src.Substring(start, pos - start)

        if prefix = 'f' then
            flush ()
            add (FStringToken(List.ofSeq parts)) whole start
        elif prefix = 'c' then
            add (CStringToken(text.ToString())) whole start
        elif prefix = 'w' then
            add (Utf16StringToken(text.ToString())) whole start
        else
            add (StringToken(text.ToString())) whole start

    let readChar () =
        let start = pos
        pos <- pos + 1
        let value = if pos >= src.Length || at 0 = '\'' || at 0 = '\n' then 0 else readCharacter ()

        if at 0 = '\'' && pos > start + 1 then
            pos <- pos + 1
        else
            error start "a character literal holds exactly one character"
            while pos < src.Length && src[pos] <> '\'' && src[pos] <> '\n' do
                pos <- pos + 1
            if at 0 = '\'' then pos <- pos + 1

        add (CharToken value) (src.Substring(start, pos - start)) start

    let readNumber () =
        let start = pos
        let afterDot = tokens.Count > 0 && tokens[tokens.Count - 1].Text = "."

        let digits isDigit =
            while pos < src.Length && (isDigit src[pos] || src[pos] = '_') do
                pos <- pos + 1

        let baseOf letter = at 0 = '0' && at 1 = letter && not afterDot

        let integer (radix: int) (text: string) =
            text.Replace("_", "")
            |> Seq.fold (fun total c -> total * bigint radix + bigint (Convert.ToInt32(string c, 16))) 0I

        let kind =
            if baseOf 'x' || baseOf 'b' then
                let radix, isValid = if at 1 = 'x' then 16, Char.IsAsciiHexDigit else 2, (fun c -> c = '0' || c = '1')
                pos <- pos + 2
                digits isValid
                if pos = start + 2 then error start "this number has no digits"
                IntToken(integer radix (src.Substring(start + 2, pos - start - 2)))
            else
                digits isDigit

                if not afterDot && at 0 = '.' && isDigit (at 1) then
                    pos <- pos + 1
                    digits isDigit

                    let signed = if at 1 = '+' || at 1 = '-' then 2 else 1
                    if (at 0 = 'e' || at 0 = 'E') && isDigit (at signed) then
                        pos <- pos + signed
                        digits isDigit

                    FloatToken
                else
                    IntToken(integer 10 (src.Substring(start, pos - start)))

        if isNamePart (at 0) then
            error pos "a number cannot be followed directly by a letter or a digit"
            while isNamePart (at 0) do
                pos <- pos + 1

        add kind (src.Substring(start, pos - start)) start

    let readWord () =
        let start = pos
        while pos < src.Length && isNamePart src[pos] do
            pos <- pos + 1
        if src.Substring(start, pos - start) = "as" && at 0 = '!' then pos <- pos + 1
        let text = src.Substring(start, pos - start)
        add (if text = "as!" || keywords.Contains text then Keyword else NameToken) text start

    member _.Pos = pos

    member _.Run() : Token[] =
        while not finished && pos < src.Length do
            let c = src[pos]

            if inHole && brackets.Count = 0 && (c = '}' || c = ':' || c = '"' && not (expectsOperand ())) then
                finished <- true
            elif Char.IsWhiteSpace c then
                if c = '\n' then newLine <- true
                pos <- pos + 1
            elif startsWith "//" then
                while pos < src.Length && src[pos] <> '\n' do
                    pos <- pos + 1
            elif startsWith "/*" then
                skipBlockComment ()
            elif c = '"' || ((c = 'c' || c = 'w' || c = 'f') && at 1 = '"') then
                readString ()
            elif c = '\'' then
                readChar ()
            elif isDigit c then
                readNumber ()
            elif isNameStart c then
                readWord ()
            else
                match symbols |> Array.tryFind startsWith with
                | Some symbol ->
                    let start = pos
                    pos <- pos + symbol.Length
                    add Symbol symbol start
                | None ->
                    let length = characterLength ()
                    error pos $"unexpected character '{src.Substring(pos, length)}'"
                    pos <- pos + length

        tokens.Add { Kind = End; Text = (if inHole then "end of the expression" else "end of file"); Pos = pos }
        tokens.ToArray()

let tokenize (src: string) (errors: ResizeArray<Diagnostic>) : Token[] = Reader(src, 0, false, errors).Run()
