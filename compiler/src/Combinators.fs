/// Small parser combinators that work on tokens instead of characters.
///
/// A parser either succeeds and gives the index of the next token, or fails and consumes nothing. The context remembers
/// the furthest token that a parser stopped at, because that is almost always where the mistake is.
module CatLang.Combinators

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Lexer

type Furthest() =
    member val Index = 0 with get, set
    member val Expected = ResizeArray<string>()

type Context =
    { Tokens: Token[]
      /// In the head of an `if`, `match`, or loop, a `{` starts the block, and there are no closures.
      Head: bool
      /// Whether `...` stands for omitted code, as in the documentation.
      Elide: bool
      Furthest: Furthest
      Errors: ResizeArray<Diagnostic> }

[<Struct>]
type Reply<'a> =
    | Success of value: 'a * next: int
    | Failure

type Parser<'a> = Context -> int -> Reply<'a>

type ParserBuilder() =
    member _.Bind(parser: Parser<'a>, next: 'a -> Parser<'b>) : Parser<'b> =
        fun c p ->
            match parser c p with
            | Success(value, q) -> next value c q
            | Failure -> Failure

    member _.Return(value: 'a) : Parser<'a> = fun _ p -> Success(value, p)
    member _.ReturnFrom(parser: Parser<'a>) = parser

let parser = ParserBuilder()

/// Fails, and records what would have been accepted here.
let expected (what: string) : Parser<'a> =
    fun c p ->
        if p > c.Furthest.Index then
            c.Furthest.Index <- p
            c.Furthest.Expected.Clear()

        if p = c.Furthest.Index && not (c.Furthest.Expected.Contains what) then
            c.Furthest.Expected.Add what

        Failure

/// Gives the position of the next token, and consumes nothing.
let position: Parser<Pos> = fun c p -> Success(c.Tokens[p].Pos, p)

let token (what: string) (choose: Token -> 'a option) : Parser<'a> =
    fun c p ->
        match choose c.Tokens[p] with
        | Some value -> Success(value, p + 1)
        | None -> expected what c p

let private isText kind (text: string) (t: Token) = t.Kind = kind && t.Text = text

let symbol text : Parser<unit> = token text (fun t -> if isText Symbol text t then Some() else None)
let keyword text : Parser<unit> = token text (fun t -> if isText Keyword text t then Some() else None)

/// A name that has a meaning only in this place.
let word text : Parser<unit> = token text (fun t -> if isText NameToken text t then Some() else None)

/// Whether the token at `p` is this symbol, keyword, or name.
let isAt (c: Context) p (text: string) =
    p < c.Tokens.Length
    && c.Tokens[p].Text = text
    && (match c.Tokens[p].Kind with
        | Symbol | Keyword | NameToken -> true
        | _ -> false)

let map (f: 'a -> 'b) (p: Parser<'a>) : Parser<'b> =
    fun c i ->
        match p c i with
        | Success(value, next) -> Success(f value, next)
        | Failure -> Failure

/// Uses the first parser that succeeds.
let choice (options: Parser<'a> list) : Parser<'a> =
    fun c p ->
        let rec tryFrom options =
            match options with
            | [] -> Failure
            | option :: rest ->
                match option c p with
                | Success(value, next) -> Success(value, next)
                | Failure -> tryFrom rest

        tryFrom options

let optional (p: Parser<'a>) : Parser<'a option> =
    fun c i ->
        match p c i with
        | Success(value, next) -> Success(Some value, next)
        | Failure -> Success(None, i)

let isPresent (p: Parser<'a>) : Parser<bool> = optional p |> map Option.isSome

let many (p: Parser<'a>) : Parser<'a list> =
    fun c i ->
        let values = ResizeArray()

        let rec loop i =
            match p c i with
            | Success(value, next) when next > i ->
                values.Add value
                loop next
            | _ -> i

        let next = loop i
        Success(List.ofSeq values, next)

/// One or more items, with an optional separator after the last one.
let sepBy1 (separator: Parser<unit>) (item: Parser<'a>) : Parser<'a list> =
    parser {
        let! first = item

        let! rest =
            many (
                parser {
                    do! separator
                    return! item
                }
            )

        let! _ = optional separator
        return first :: rest
    }

let sepBy separator item : Parser<'a list> = sepBy1 separator item |> optional |> map (Option.defaultValue [])

let between (opening: string) (closing: string) (p: Parser<'a>) : Parser<'a> =
    parser {
        do! symbol opening
        let! value = p
        do! symbol closing
        return value
    }

/// Combines operands from left to right.
let leftAssociative (operator: Parser<'op>) (operand: Parser<'a>) (combine: 'op -> 'a -> 'a -> 'a) : Parser<'a> =
    fun c p ->
        let rec loop left p =
            match operator c p with
            | Failure -> Success(left, p)
            | Success(op, next) ->
                match operand c next with
                | Success(right, next) -> loop (combine op left right) next
                | Failure -> Failure

        match operand c p with
        | Success(first, next) -> loop first next
        | Failure -> Failure

let insideHead (p: Parser<'a>) : Parser<'a> = fun c i -> p { c with Head = true } i
let outsideHead (p: Parser<'a>) : Parser<'a> = fun c i -> p (if c.Head then { c with Head = false } else c) i

let private isSeparator (t: Token) = t.Kind = NewLine || isText Symbol ";" t

let reportFurthest (c: Context) =
    let found = c.Tokens[c.Furthest.Index]
    let options = c.Furthest.Expected |> Seq.distinct |> Seq.toList

    let wanted =
        match options with
        | [] -> ""
        | _ when options.Length > 4 -> ""
        | [ one ] -> $", expected {one}"
        | _ ->
            let start = System.String.Join(", ", List.take (options.Length - 1) options)
            $", expected {start} or {List.last options}"

    if c.Errors.TrueForAll(fun e -> e.Pos <> found.Pos) then
        c.Errors.Add { Pos = found.Pos; Message = $"unexpected {found.Text}{wanted}" }

/// Reads items separated by line ends or `;`, up to a closing `}` or the end of the file. After a mistake, it reports the
/// error and continues with the next item, so that one run can report several mistakes.
let items (item: Parser<'a>) : Parser<'a list> =
    fun c start ->
        let values = ResizeArray()
        let isEnd p = c.Tokens[p].Kind = End || isText Symbol "}" c.Tokens[p]

        let recover start =
            let rec skip p depth =
                let t = c.Tokens[p]

                if t.Kind = End then p
                elif depth = 0 && (isText Symbol "}" t || (isSeparator t && p >= c.Furthest.Index)) then p
                else
                    match t.Kind, t.Text with
                    | Symbol, ("{" | "(" | "[") -> skip (p + 1) (depth + 1)
                    | Symbol, ("}" | ")" | "]") -> skip (p + 1) (max 0 (depth - 1))
                    | _ -> skip (p + 1) depth

            reportFurthest c
            skip start 0

        let rec loop p =
            if isSeparator c.Tokens[p] then
                loop (p + 1)
            elif isEnd p then
                p
            else
                c.Furthest.Index <- p
                c.Furthest.Expected.Clear()

                match item c p with
                | Success(value, next) when isSeparator c.Tokens[next] || isEnd next ->
                    values.Add value
                    loop next
                | Success(_, next) ->
                    expected "end of line" c next |> ignore<Reply<unit>>
                    loop (recover p)
                | Failure -> loop (recover p)

        let next = loop start
        Success(List.ofSeq values, next)
