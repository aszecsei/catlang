/// Builds the syntax tree. The rules have the names and the order of docs/grammar.md.
module CatLang.Parser

open CatLang.Syntax
open CatLang.Lexer
open CatLang.Combinators

// --- Tokens ---

let private name: Parser<Name> =
    token "a name" (fun t -> if t.Kind = NameToken then Some { Text = t.Text; Pos = t.Pos } else None)

let private stringLiteral = token "a string" (fun t -> match t.Kind with StringToken s -> Some s | _ -> None)
let private newLine: Parser<unit> = token "end of line" (fun t -> if t.Kind = NewLine then Some() else None)
let private newLines = many newLine |> map ignore
let private comma = symbol ","

let private commaOrNewLine: Parser<unit> =
    choice
        [ parser {
              do! comma
              return! newLines
          }
          parser {
              do! newLine
              return! newLines
          } ]

/// `{ a, b }`, where a line end can stand for a comma.
let private braced (item: Parser<'a>) : Parser<'a list> =
    parser {
        do! symbol "{"
        do! newLines
        let! values = sepBy commaOrNewLine item
        do! symbol "}"
        return values
    }

let private bracedItems (item: Parser<'a>) : Parser<'a list> = between "{" "}" (items item)

/// `...` in a documentation sample.
let private elided: Parser<unit> = fun c p -> if c.Elide then symbol "..." c p else Failure

/// Runs a parser if a condition on the next tokens holds.
let private onlyIf (condition: Context -> int -> bool) (p: Parser<'a>) : Parser<'a> =
    fun c i -> if condition c i then p c i else Failure

/// Accepts what a parser reads, but reports it. Another attempt to read the same tokens reports nothing.
let private refused message (p: Parser<'a>) : Parser<'a> =
    fun c i ->
        let pos = c.Tokens[i].Pos
        let reply = p c i

        match reply with
        | Success _ when c.Errors.TrueForAll(fun e -> e.Pos <> pos) -> c.Errors.Add { Pos = pos; Message = message }
        | _ -> ()

        reply

let private path: Parser<Name list> =
    fun c p ->
        match name c p with
        | Failure -> Failure
        | Success(first, next) ->
            let rec loop names p =
                if isAt c p "." && c.Tokens[p + 1].Kind = NameToken then
                    match name c (p + 1) with
                    | Success(part, next) -> loop (part :: names) next
                    | Failure -> Success(List.rev names, p)
                else
                    Success(List.rev names, p)

            loop [ first ] next

let private shiftRight: Parser<unit> =
    fun c p ->
        if isAt c p ">" && isAt c (p + 1) ">" && c.Tokens[p + 1].Pos = c.Tokens[p].Pos + 1 then
            Success((), p + 2)
        else
            Failure

let private shiftRightAssign: Parser<unit> =
    fun c p ->
        if isAt c p ">" && isAt c (p + 1) ">=" && c.Tokens[p + 1].Pos = c.Tokens[p].Pos + 1 then
            Success((), p + 2)
        else
            Failure

// --- Types ---

let rec private typeExpr c p : Reply<TypeExpr> =
    (parser {
        let! pos = position
        let! first = typeUnary

        let! rest =
            many (
                parser {
                    do! symbol "|"
                    return! typeUnary
                }
            )

        return if rest.IsEmpty then first else { Kind = JoinType(first :: rest); Pos = pos }
    })
        c
        p

and private typeUnary c p : Reply<TypeExpr> =
    let prefix (start: Parser<unit>) make =
        parser {
            let! pos = position
            do! start
            let! inner = typeUnary
            return ({ Kind = make inner; Pos = pos }: TypeExpr)
        }

    choice
        [ prefix (symbol "*") PointerType
          prefix (keyword "const") ConstType
          prefix (keyword "dyn") DynType
          prefix (symbol "?") OptionType
          prefix (symbol "??") (fun t -> OptionType { t with Kind = OptionType t })
          parser {
              let! pos = position
              do! symbol "["
              let! length = optional (outsideHead expr)
              do! symbol "]"
              let! element = typeUnary

              return
                  { Kind = (match length with Some n -> ArrayType(n, element) | None -> SliceType element)
                    Pos = pos }
          }
          typePrimary ]
        c
        p

/// The parameters of a function type. An expansion is a mistake here, which the checker reports.
and private typeList c p : Reply<TypeExpr list> = between "(" ")" (sepBy comma elementType) c p

/// A type, or `...T`. In a documentation sample, `...` can also stand for omitted types.
and private elementType c p : Reply<TypeExpr> =
    choice
        [ parser {
              let! pos = position
              do! symbol "..."
              let! inner = typeExpr
              return ({ Kind = ExpansionType inner; Pos = pos }: TypeExpr)
          }
          typeExpr ]
        c
        p

and private typePrimary c p : Reply<TypeExpr> =
    let kind =
        choice
            [ parser {
                  let! abi =
                      optional (
                          parser {
                              do! keyword "extern"
                              return! stringLiteral
                          }
                      )

                  do! keyword "fn"
                  let! parameters = typeList
                  let! result = resultType
                  return FunctionType(abi, parameters, result)
              }
              between "(" ")" (sepBy comma elementType)
              |> map (function
                  | [ { Kind = ExpansionType _ } ] as types -> TupleType types
                  | [ one ] -> one.Kind
                  | types -> TupleType types)
              parser {
                  do! keyword "Self"

                  let! members = memberNames
                  return SelfType members
              }
              parser {
                  let! first = pathPart
                  let! rest = memberNames
                  return PathType(first :: rest)
              } ]

    (parser {
        let! pos = position
        let! kind = kind
        return ({ Kind = kind; Pos = pos }: TypeExpr)
    })
        c
        p

/// A name with its type arguments, as in `Of<i32>`.
and private pathPart c p : Reply<PathPart> =
    (parser {
        let! name = name
        let! args = optional typeArgs
        return { Part = name; Args = defaultArg args []; HasArgs = args.IsSome }
    })
        c
        p

and private memberNames c p : Reply<PathPart list> =
    many
        (parser {
            do! symbol "."
            return! pathPart
        })
        c
        p

and private resultType c p : Reply<TypeExpr option> =
    optional
        (parser {
            do! symbol "->"
            return! typeExpr
        })
        c
        p

and private typeArgs c p : Reply<TypeArg list> =
    // `Of<i32> = T` starts like a type. Reading the start only once matters, because each level of nested type arguments would
    // otherwise double the work.
    let arg: Parser<TypeArg> =
        fun c p ->
            match elementType c p with
            | Success({ Kind = PathType [ part ] }, next) when isAt c next "=" && not (isAt c p "(") ->
                parser {
                    do! symbol "="
                    let! t = typeExpr
                    return { Member = Some part; Type = t }
                }
                <|| (c, next)
            | Success(t, next) -> Success({ Member = None; Type = t }, next)
            | Failure -> Failure

    between "<" ">" (sepBy comma arg) c p

and private requirements c p : Reply<TypeExpr list> =
    optional
        (parser {
            do! symbol ":"
            let! first = typeUnary

            let! rest =
                many (
                    parser {
                        do! symbol "+"
                        return! typeUnary
                    }
                )

            return first :: rest
        })
        c
        p
    |> function
        | Success(value, next) -> Success(defaultArg value [], next)
        | Failure -> Failure

// --- Patterns ---

and private literal c p : Reply<Expr> =
    let plain =
        token "a literal" (fun t ->
            match t.Kind, t.Text with
            | IntToken n, _ -> Some(Int n)
            | FloatToken, text -> Some(Float text)
            | StringToken s, _ -> Some(String s)
            | CharToken value, _ -> Some(Char value)
            | Keyword, "true" -> Some(Bool true)
            | Keyword, "false" -> Some(Bool false)
            | _ -> None)

    (parser {
        let! pos = position
        let! negative = isPresent (symbol "-")
        let! value = plain
        let inner: Expr = { Kind = value; Pos = pos }
        return if negative then { inner with Kind = Unary(Negate, inner) } else inner
    })
        c
        p

and private pattern c p : Reply<Pattern> =
    (parser {
        let! pos = position
        let! first = singlePattern

        let! rest =
            many (
                parser {
                    do! symbol "|"
                    return! singlePattern
                }
            )

        return if rest.IsEmpty then first else { Kind = EitherPattern(first :: rest); Pos = pos }
    })
        c
        p

and private payload c p : Reply<Payload> =
    let field =
        parser {
            let! name = name

            let! inner =
                optional (
                    parser {
                        do! symbol ":"
                        return! pattern
                    }
                )

            return name, inner
        }

    choice
        [ between "(" ")" (sepBy1 comma pattern) |> map Positional
          braced field |> map Fields ]
        c
        p

and private singlePattern c p : Reply<Pattern> =
    let rangeEnd =
        parser {
            let! pos = position

            let! kind =
                choice
                    [ literal |> map LiteralPattern
                      path |> map (function [ name ] -> NamePattern(false, name, None) | names -> PathPattern(names, None)) ]

            return ({ Kind = kind; Pos = pos }: Pattern)
        }

    let range =
        parser {
            let! first = rangeEnd
            let! inclusive = choice [ symbol "..=" |> map (fun () -> true); symbol ".." |> map (fun () -> false) ]
            let! last = rangeEnd
            return RangePattern(first, last, inclusive)
        }

    let bound =
        parser {
            let! byRef = isPresent (symbol "&")
            let! name = name

            let! t =
                optional (
                    parser {
                        do! symbol ":"
                        return! typeUnary
                    }
                )

            return NamePattern(byRef, name, t)
        }
        |> onlyIf (fun c p -> isAt c p "&" || not (isAt c (p + 1) "."))

    let kind =
        choice
            [ range
              literal |> map LiteralPattern
              between "(" ")" (sepBy1 comma pattern) |> map (function [ one ] -> one.Kind | parts -> TuplePattern parts)
              parser {
                  do! symbol "."
                  let! name = name
                  let! payload = optional payload
                  return ShortVariantPattern(name, payload)
              }
              parser {
                  let! names = path
                  let! payload = payload
                  return PathPattern(names, Some payload)
              }
              bound
              path |> map (fun names -> PathPattern(names, None)) ]

    (parser {
        let! pos = position
        let! kind = kind
        return ({ Kind = kind; Pos = pos }: Pattern)
    })
        c
        p

and private binding c p : Reply<Binding> =
    let field =
        parser {
            let! name = name

            let! inner =
                optional (
                    parser {
                        do! symbol ":"
                        return! binding
                    }
                )

            return name, inner
        }

    choice
        [ between "(" ")" (sepBy1 comma bindingPart)
          |> map (function
              | [ PackBinding _ ] as parts -> TupleBinding parts
              | [ one ] -> one
              | parts -> TupleBinding parts)
          parser {
              let! names = path
              let! fields = braced field
              return StructBinding(names, fields)
          }
          name |> map NameBinding ]
        c
        p

/// A part of a tuple in a declaration. The checker says where `...xs` is possible.
and private bindingPart c p : Reply<Binding> =
    choice
        [ parser {
              do! symbol "..."
              let! name = name
              return PackBinding name
          }
          binding ]
        c
        p

// --- Expressions ---

/// The index after the bracket that closes the one at `p`.
and private afterClosing (c: Context) p =
    let rec loop p depth =
        match c.Tokens[p].Kind, c.Tokens[p].Text with
        | End, _ -> p
        | Symbol, ("(" | "[" | "{") -> loop (p + 1) (depth + 1)
        | Symbol, (")" | "]" | "}") -> if depth = 1 then p + 1 else loop (p + 1) (depth - 1)
        | _ -> loop (p + 1) depth

    loop p 0

/// Looks ahead for the `=>` of a closure, so that a parenthesis is read only once.
and private startsClosure c p =
    let startsParameters p =
        if isAt c p "(" then isAt c (afterClosing c p) "=>"
        else c.Tokens[p].Kind = NameToken && isAt c (p + 1) "=>"

    not c.Head
    && (startsParameters p || (isAt c p "[" && isAt c (p + 1) "&" && startsParameters (afterClosing c p)))

and private expr c p : Reply<Expr> = if startsClosure c p then closure c p else fallback c p

and private closure c p : Reply<Expr> =
    let capture =
        parser {
            do! symbol "&"
            return! name
        }

    let parameter =
        parser {
            let! binding = binding
            let! t = typeAnnotation
            return binding, t
        }

    let parameters =
        choice
            [ name |> map (fun n -> [ NameBinding n, None ])
              between "(" ")" (sepBy comma parameter) ]

    (parser {
        let! pos = position
        let! captures = optional (between "[" "]" (sepBy1 comma capture))
        let! parameters = parameters
        do! symbol "=>"
        let! body = expr
        return ({ Kind = Closure(defaultArg captures [], parameters, body); Pos = pos }: Expr)
    })
        c
        p

and private typeAnnotation c p : Reply<TypeExpr option> =
    optional
        (parser {
            do! symbol ":"
            return! typeExpr
        })
        c
        p

and private fallback c p : Reply<Expr> =
    (parser {
        let! left = range

        let! right =
            optional (
                parser {
                    do! symbol "??"
                    return! fallback
                }
            )

        return
            match right with
            | Some right -> { left with Kind = Fallback(left, right) }
            | None -> left
    })
        c
        p

and private rangeOperator: Parser<bool> =
    choice [ symbol "..=" |> map (fun () -> true); symbol ".." |> map (fun () -> false) ]

and private range c p : Reply<Expr> =
    choice
        [ parser {
              let! pos = position
              let! inclusive = rangeOperator
              // `..` alone is the whole sequence. `..=` needs an end that it can include.
              let! stop = if inclusive then binaryLevel 0 |> map Some else optional (binaryLevel 0)
              return ({ Kind = Range(None, stop, inclusive); Pos = pos }: Expr)
          }
          parser {
              let! start = binaryLevel 0

              let! rest =
                  optional (
                      parser {
                          let! inclusive = rangeOperator
                          let! stop = optional (binaryLevel 0)
                          return inclusive, stop
                      }
                  )

              return
                  match rest with
                  | Some(inclusive, stop) -> { start with Kind = Range(Some start, stop, inclusive) }
                  | None -> start
          } ]
        c
        p

/// The binary operators, from the ones that apply last to the ones that apply first.
and private binaryOperators: Parser<BinaryOp>[] =
    let operators list =
        choice [ for text, op in list -> symbol text |> map (fun () -> op) ]

    [| operators [ "||", Or ]
       operators [ "&&", And ]
       operators
           [ "==", Equal
             "!=", NotEqual
             "<=", LessEqual
             ">=", GreaterEqual
             "<", Less
             ">", Greater ]
       operators [ "|", BitOr ]
       operators [ "^", BitXor ]
       operators [ "&", BitAnd ]
       choice [ symbol "<<" |> map (fun () -> ShiftLeft); shiftRight |> map (fun () -> ShiftRight) ]
       operators [ "+%", WrapAdd; "-%", WrapSub; "+", Add; "-", Sub ]
       operators [ "*%", WrapMul; "*", Mul; "/", Div; "%", Rem ] |]

and private comparisonLevel = 2

and private binaryLevel level c p : Reply<Expr> =
    let binaryOperators: Parser<BinaryOp>[] = binaryOperators
    let combine op (left: Expr) right : Expr = { left with Kind = Binary(op, left, right) }

    if level = binaryOperators.Length then
        cast c p
    elif level = comparisonLevel then
        // Comparisons cannot be chained.
        (parser {
            let! left = binaryLevel (level + 1)

            let! rest =
                optional (
                    parser {
                        let! op = binaryOperators[level]
                        let! right = binaryLevel (level + 1)
                        return op, right
                    }
                )

            return
                match rest with
                | Some(op, right) -> combine op left right
                | None -> left
        })
            c
            p
    else
        leftAssociative binaryOperators[level] (binaryLevel (level + 1)) combine c p

and private cast c p : Reply<Expr> =
    let castTo =
        parser {
            let! isChecked = choice [ keyword "as!" |> map (fun () -> true); keyword "as" |> map (fun () -> false) ]
            let! t = typeUnary
            return isChecked, t
        }

    (parser {
        let! value = unary
        let! casts = many castTo

        return
            casts
            |> List.fold (fun (value: Expr) (isChecked, t) -> { value with Kind = Cast(value, t, isChecked) }) value
    })
        c
        p

and private unary c p : Reply<Expr> =
    let prefix start op =
        parser {
            let! pos = position
            do! start
            let! operand = unary
            return ({ Kind = Unary(op, operand); Pos = pos }: Expr)
        }

    choice
        [ prefix (symbol "-") Negate
          prefix (symbol "!") Not
          prefix (symbol "~") BitNot
          prefix (symbol "*") Deref
          prefix (symbol "&") AddressOf
          prefix (keyword "const") Const
          postfix ]
        c
        p

and private canFollowTypeArgs (t: Token) =
    match t.Kind, t.Text with
    | (NewLine | End), _ -> true
    | Symbol, ("(" | ")" | "[" | "]" | "{" | "}" | "." | "," | ";" | ":" | "?") -> true
    | Symbol, ("==" | "!=" | "|" | "^" | "&&" | "||" | "&") -> true
    | _ -> false

and private argumentList c p : Reply<Expr list> =
    // In a documentation sample, `...` without an expression after it is omitted code.
    let expansion =
        parser {
            let! pos = position
            do! symbol "..."
            let! inner = expr
            return ({ Kind = Expansion inner; Pos = pos }: Expr)
        }

    outsideHead (sepBy comma (choice [ expansion; expr ])) c p

and private structFields c p : Reply<(Name * Expr option) list> =
    let field =
        parser {
            let! name = name

            let! value =
                optional (
                    parser {
                        do! symbol ":"
                        return! expr
                    }
                )

            return name, value
        }

    let omitted = elided |> map (fun () -> { Text = "..."; Pos = 0 }, None)
    outsideHead (braced (choice [ field; omitted ])) c p

and private postfix c p : Reply<Expr> =
    let suffix (value: Expr) : Parser<Expr> =
        let make kind : Expr = { value with Kind = kind }

        let namesType =
            match value.Kind with
            | Name _ | Access _ | TypeArgs _ | SelfTypeValue | Variant _ -> true
            | _ -> false

        choice
            [ parser {
                  do! symbol "."

                  return!
                      choice
                          [ name |> map (fun n -> make (Access(value, n)))
                            token "a number" (fun t ->
                                match t.Kind with
                                | IntToken n when n < 1000I -> Some(make (TupleAccess(value, int n)))
                                | _ -> None) ]
              }
              (fun c p ->
                  match typeArgs c p with
                  | Success(args, next) when canFollowTypeArgs c.Tokens[next] -> Success(make (TypeArgs(value, args)), next)
                  | _ -> Failure)
              |> onlyIf (fun _ _ -> namesType)
              structFields
              |> map (fun fields -> make (StructValue(value, fields)))
              |> onlyIf (fun c _ -> namesType && not c.Head)
              between "(" ")" argumentList |> map (fun args -> make (Call(value, args)))
              between "[" "]" (outsideHead expr) |> map (fun index -> make (Index(value, index)))
              symbol "?" |> map (fun () -> make (Propagate value))
              symbol "!" |> map (fun () -> make (Force value)) ]

    let rec loop value p =
        match suffix value c p with
        | Success(value, next) -> loop value next
        | Failure -> Success(value, p)

    match primary c p with
    // `(x.f)(y)` calls the value in a field, and `x.f(y)` a method. The parentheses stay in the tree as a tuple of one.
    | Success(({ Kind = Access _ } as first), next) when isAt c p "(" && isAt c next "(" ->
        loop { first with Kind = Tuple [ first ] } next
    | Success(first, next) -> loop first next
    | Failure -> Failure

and private formattedLiteral (c: Context) (parts: FPart list) : ExprKind =
    let hole (tokens: Token[]) =
        let inner = { c with Tokens = tokens; Head = false; Furthest = Furthest() }

        match expr inner 0 with
        | Success(value, next) when tokens[next].Kind = End -> value
        | reply ->
            (match reply with
             | Success(_, next) -> expected "}" inner next |> ignore<Reply<unit>>
             | Failure -> ())

            reportFurthest inner
            { Kind = Elided; Pos = tokens[0].Pos }

    parts
    |> List.map (function
        | FText text -> Text text
        | FHole(tokens, format) -> Hole(hole tokens, format))
    |> FString

and private primary c p : Reply<Expr> =
    let simple =
        token "an expression" (fun t ->
            match t.Kind, t.Text with
            | IntToken n, _ -> Some(Int n)
            | FloatToken, text -> Some(Float text)
            | StringToken s, _ -> Some(String s)
            | CStringToken s, _ -> Some(CString s)
            | Utf16StringToken s, _ -> Some(Utf16String s)
            | FStringToken parts, _ -> Some(formattedLiteral c parts)
            | CharToken value, _ -> Some(Char value)
            | Keyword, "true" -> Some(Bool true)
            | Keyword, "false" -> Some(Bool false)
            | Keyword, "uninit" -> Some Uninit
            | Keyword, "self" -> Some SelfValue
            | Keyword, "Self" -> Some SelfTypeValue
            | NameToken, text -> Some(Name text)
            | _ -> None)

    let kind =
        match c.Tokens[p].Kind, c.Tokens[p].Text with
        | Keyword, "if" -> ifExpr
        | Keyword, "match" -> matchExpr
        | Keyword, ("while" | "for") -> loop
        | NameToken, _ when isAt c (p + 1) ":" && (isAt c (p + 2) "while" || isAt c (p + 2) "for") -> loop
        | Keyword, ("return" | "break" | "continue") -> jump
        | Keyword, "unchecked" ->
            parser {
                do! keyword "unchecked"
                let! block = block
                return Unchecked block
            }
        | Symbol, "{" -> block |> map BlockValue
        | Symbol, "(" ->
            // `(a)` is `a`, and `(a,)` is not a tuple either.
            between "(" ")" argumentList
            |> map (function
                | [ { Kind = Expansion _ } ] as parts -> Tuple parts
                | [ one ] -> one.Kind
                | parts -> Tuple parts)
        | Symbol, "[" -> between "[" "]" argumentList |> map Array
        | Symbol, "." ->
            parser {
                do! symbol "."
                let! name = name
                return Variant name.Text
            }
        | Symbol, "..." when c.Elide -> elided |> map (fun () -> Elided)
        | _ -> simple

    (parser {
        let! pos = position
        let! kind = kind
        return ({ Kind = kind; Pos = pos }: Expr)
    })
        c
        p

and private condition c p : Reply<Condition> =
    insideHead
        (choice
            [ parser {
                  do! keyword "let"
                  let! pattern = pattern
                  do! symbol "="
                  let! value = expr
                  return LetTest(pattern, value)
              }
              expr |> map Test ])
        c
        p

and private ifExpr c p : Reply<ExprKind> =
    let elseBranch =
        parser {
            do! keyword "else"
            let! pos = position
            let! kind = choice [ onlyIf (fun c p -> isAt c p "if") ifExpr; block |> map BlockValue ]
            return ({ Kind = kind; Pos = pos }: Expr)
        }

    (parser {
        do! keyword "if"
        let! condition = condition
        let! body = block
        let! otherwise = optional elseBranch |> onlyIf (fun _ _ -> true)
        return If(condition, body, otherwise)
    })
        c
        p

and private arm c p : Reply<Arm> =
    let guard =
        parser {
            do! keyword "if"
            return! insideHead expr
        }

    let caseArm =
        parser {
            let! pos = position
            do! keyword "case"
            let! pattern = pattern
            let! guard = optional guard
            do! symbol "=>"
            let! body = outsideHead expr
            return ({ Pattern = Some pattern; Guard = guard; Body = body; Pos = pos }: Arm)
        }

    let defaultArm =
        parser {
            let! pos = position
            do! token "default" (fun t -> if t.Kind = NameToken && t.Text = "default" then Some() else None)
            do! symbol "=>"
            let! body = outsideHead expr
            return ({ Pattern = None; Guard = None; Body = body; Pos = pos }: Arm)
        }

    let omitted =
        elided |> map (fun () -> { Pattern = None; Guard = None; Body = { Kind = Elided; Pos = 0 }; Pos = 0 }: Arm)

    choice [ caseArm; defaultArm; omitted ] c p

and private matchExpr c p : Reply<ExprKind> =
    (parser {
        do! keyword "match"
        let! value = insideHead expr
        let! arms = bracedItems arm
        return Match(value, arms)
    })
        c
        p

and private loop c p : Reply<ExprKind> =
    let label =
        parser {
            let! name = name
            do! symbol ":"
            return name
        }

    (parser {
        let! label = optional label |> onlyIf (fun _ _ -> true)

        return!
            choice
                [ parser {
                      do! keyword "while"
                      let! condition = condition
                      let! body = block
                      return While(label, condition, body)
                  }
                  parser {
                      do! keyword "for"
                      let! byRef = isPresent (symbol "&")
                      let! binding = binding
                      do! keyword "in"
                      let! sequence = insideHead expr
                      let! body = block
                      return For(label, byRef, binding, sequence, body)
                  } ]
    })
        c
        p

and private jump c p : Reply<ExprKind> =
    let startsValue c p =
        match c.Tokens[p].Kind, c.Tokens[p].Text with
        | (NewLine | End), _ -> false
        | Symbol, (";" | "}" | ")" | "]" | ",") -> false
        | _ -> true

    choice
        [ parser {
              do! keyword "return"
              let! value = fun c p -> if startsValue c p then map Some expr c p else Success(None, p)
              return Return value
          }
          parser {
              do! keyword "break"
              let! label = optional name
              return Break label
          }
          parser {
              do! keyword "continue"
              let! label = optional name
              return Continue label
          } ]
        c
        p

// --- Statements ---

and private block c p : Reply<Block> =
    (parser {
        let! pos = position
        do! symbol "{"
        let! statements = outsideHead (items statement)
        let! stop = position
        do! symbol "}"
        return { Statements = statements; Pos = pos; End = stop }
    })
        c
        p

and private assignOperator: Parser<BinaryOp option> =
    choice
        [ symbol "=" |> map (fun () -> None)
          for text, op in
              [ "+=", Add
                "-=", Sub
                "*=", Mul
                "/=", Div
                "%=", Rem
                "&=", BitAnd
                "|=", BitOr
                "^=", BitXor
                "<<=", ShiftLeft
                "+%=", WrapAdd
                "-%=", WrapSub
                "*%=", WrapMul ] do
              symbol text |> map (fun () -> Some op)
          shiftRightAssign |> map (fun () -> Some ShiftRight) ]

/// Reads an expression once, and then decides whether it is the target of an assignment.
and private assignmentOrExpr c p : Reply<StatementKind> =
    let isTarget (e: Expr) =
        match e.Kind with
        | Binary _ | Range _ | Fallback _ | Cast _ | Closure _ -> false
        | _ -> true

    (parser {
        let! left = expr

        let! rest =
            optional (
                parser {
                    let! op = assignOperator
                    let! right = expr
                    return op, right
                }
            )
            |> onlyIf (fun _ _ -> true)
            |> fun p -> if isTarget left then p else (fun _ i -> Success(None, i))

        return
            match rest with
            | Some(op, right) -> Assign(left, op, right)
            | None -> ExprStatement left
    })
        c
        p

/// `global thread let`, which does not exist.
and private fixedThreadVariable c p : Reply<unit> =
    parser {
        do! keyword "global"
        do! word "thread"
        do! keyword "let"
    }
    |> onlyIf (fun c p -> isAt c p "global" && isAt c (p + 1) "thread" && isAt c (p + 2) "let")
    |> refused "`global thread let` is not possible. A fixed variable never changes, so all threads can share it. Write `let`"
    |> fun parser -> parser c p

/// A `global thread var` in a function, where a program could expect that it is possible, as `static` is in C.
and private localThreadVariable c p : Reply<unit> =
    parser {
        do! keyword "global"
        do! word "thread"
        do! keyword "var"
    }
    |> refused "a `global thread var` must be outside of functions. Move it to the module, with `private` if only this file needs it"
    |> fun parser -> parser c p

and private statement c p : Reply<Statement> =
    let kind =
        match c.Tokens[p].Kind, c.Tokens[p].Text with
        | Keyword, ("let" | "var") -> local
        | Keyword, "global" when isAt c (p + 1) "thread" -> local
        | Keyword, ("defer" | "errdefer") ->
            parser {
                let! onlyOnError =
                    choice
                        [ keyword "defer" |> map (fun () -> false)
                          keyword "errdefer" |> map (fun () -> true) ]

                let! pos = position
                let! kind = assignmentOrExpr
                return Defer(onlyOnError, { Kind = kind; Pos = pos })
            }
        | Keyword, "fn"
        | Symbol, "@" ->
            parser {
                let! annotations = many annotation
                let! f = functionDeclaration
                return LocalFunction(annotations, f)
            }
        | _ -> assignmentOrExpr

    (parser {
        let! pos = position
        let! kind = kind
        return ({ Kind = kind; Pos = pos }: Statement)
    })
        c
        p

and private local c p : Reply<StatementKind> =
    (parser {
        let! isVar =
            choice
                [ keyword "let" |> map (fun () -> false)
                  keyword "var" |> map (fun () -> true)
                  fixedThreadVariable |> map (fun () -> false)
                  localThreadVariable |> map (fun () -> true) ]

        let! binding = binding
        let! t = typeAnnotation
        do! symbol "="
        let! value = expr
        return Local(isVar, binding, t, value)
    })
        c
        p

// --- Declarations ---

and private annotation c p : Reply<Annotation> =
    let argument =
        token "a name, a number, or a string" (fun t ->
            match t.Kind with
            | NameToken | IntToken _ -> Some t.Text
            | StringToken s -> Some s
            | _ -> None)

    let condition =
        parser {
            do! keyword "if"
            do! symbol ":"
            return! expr
        }

    let option =
        parser {
            let! name = name
            do! symbol ":"
            let! value = token "a number" (fun t -> match t.Kind with IntToken _ -> Some t.Text | _ -> None)
            return name, value
        }

    (parser {
        do! symbol "@"
        let! name = name
        let! args = optional (between "(" ")" (sepBy1 comma (choice [ condition |> map Choice3Of3; option |> map Choice2Of3; argument |> map Choice1Of3 ])))
        let! _ = optional newLine
        let args = defaultArg args []
        return
            { Name = name
              Args = args |> List.choose (function Choice1Of3 text -> Some text | _ -> None)
              Options = args |> List.choose (function Choice2Of3 option -> Some option | _ -> None)
              Conditions = args |> List.choose (function Choice3Of3 e -> Some e | _ -> None) }
    })
        c
        p

and private typeParams c p : Reply<TypeParam list> =
    let typeParam =
        parser {
            let! isPack = isPresent (symbol "...")
            let! name = name
            let! requires = requirements
            return ({ Name = name; Requires = requires; IsPack = isPack }: TypeParam)
        }

    optional (between "<" ">" (sepBy1 comma typeParam)) c p
    |> function
        | Success(value, next) -> Success(defaultArg value [], next)
        | Failure -> Failure

and private parameter c p : Reply<Parameter> =
    let defaultValue =
        optional (
            parser {
                do! symbol "="
                return! expr
            }
        )

    choice
        [ symbol "..." |> map (fun () -> Ellipsis)
          parser {
              let! pos = position
              do! keyword "self"
              let! t = typeAnnotation
              return SelfParameter({ Text = "self"; Pos = pos }, t)
          }
          parser {
              let! name = name
              do! symbol ":"
              let! isParams = isPresent (keyword "params")
              let! t = elementType
              let! value = defaultValue
              return Parameter(name, isParams, t, value)
          } ]
        c
        p

and private functionDeclaration c p : Reply<Function> =
    (parser {
        do! keyword "fn"
        let! name = name
        let! typeParams = typeParams
        let! parameters = between "(" ")" (sepBy comma parameter)
        let! result = resultType
        let! body = optional block |> onlyIf (fun _ _ -> true)

        return
            { Name = name
              TypeParams = typeParams
              Parameters = parameters
              Result = result
              Body = body }
    })
        c
        p

let private field: Parser<Field> =
    let omitted: Parser<Field> =
        elided
        |> map (fun () ->
            { Name = { Text = "..."; Pos = 0 }
              IsPrivate = false
              IsEmbedded = false
              Type = { Kind = TupleType []; Pos = 0 }
              Default = None })

    let real =
        parser {
            let! isPrivate = isPresent (keyword "private")
            let! isEmbedded = isPresent (keyword "embed")
            let! name = name
            do! symbol ":"
            let! t = typeExpr

            let! value =
                optional (
                    parser {
                        do! symbol "="
                        return! expr
                    }
                )

            return
                { Name = name
                  IsPrivate = isPrivate
                  IsEmbedded = isEmbedded
                  Type = t
                  Default = value }
        }

    choice [ omitted; real ]

let private variant: Parser<EnumVariant> =
    parser {
        let! name = name

        let! payload =
            optional (
                choice
                    [ braced field |> map StructPayload
                      between "(" ")" (sepBy1 comma typeExpr) |> map TuplePayload ]
            )

        let! number =
            optional (
                parser {
                    do! symbol "="
                    return! expr
                }
            )

        return { Name = name; Payload = defaultArg payload NoPayload; Number = number }
    }

let private bitsField: Parser<Field * Expr> =
    parser {
        let! isPrivate = isPresent (keyword "private")
        let! name = name
        do! symbol ":"
        let! t = typeExpr
        do! word "at"
        let! position = expr
        return { Name = name; IsPrivate = isPrivate; IsEmbedded = false; Type = t; Default = None }, position
    }

let private memberDeclaration: Parser<Member> =
    let typeMember =
        parser {
            do! keyword "type"
            let! name = name
            let! typeParams = typeParams
            let! requires = requirements

            let! t =
                optional (
                    parser {
                        do! symbol "="
                        return! typeExpr
                    }
                )

            return TypeMember(name, typeParams, requires, t)
        }

    let functionMember =
        parser {
            let! annotations = many annotation
            let! isPrivate = isPresent (keyword "private")
            let! f = functionDeclaration
            return FunctionMember(annotations, isPrivate, f)
        }

    let omitted = elided |> map (fun () -> TypeMember({ Text = "..."; Pos = 0 }, [], [], None))
    choice [ typeMember; functionMember; omitted ]

let private implementDeclaration: Parser<Declaration> =
    let withInterface typeParams =
        parser {
            let! interfaceName = typeUnary
            do! keyword "for"
            let! target = typeUnary

            let! body =
                optional (
                    choice
                        [ bracedItems memberDeclaration |> map Members
                          parser {
                              do! keyword "via"
                              let! field = name
                              return Via field
                          } ]
                )

            return Implement(typeParams, Some interfaceName, target, defaultArg body Automatic)
        }

    let anonymous typeParams =
        parser {
            let! target = typeUnary
            let! members = bracedItems memberDeclaration
            return Implement(typeParams, None, target, Members members)
        }

    parser {
        do! keyword "implement"
        let! typeParams = typeParams
        return! choice [ withInterface typeParams; anonymous typeParams ]
    }

let private externDeclaration: Parser<Declaration> =
    parser {
        do! keyword "extern"

        return!
            choice
                [ parser {
                      do! keyword "union"
                      let! name = name
                      let! fields = braced field
                      return ExternUnion(name, fields)
                  }
                  parser {
                      let! abi = stringLiteral

                      let! members =
                          choice
                              [ bracedItems memberDeclaration
                                functionDeclaration |> map (fun f -> [ FunctionMember([], false, f) ]) ]

                      return Extern(abi, members)
                  } ]
    }

let private globalDeclaration: Parser<Declaration> =
    let changing =
        parser {
            do! keyword "global"
            let! isThread = isPresent (word "thread")
            do! keyword "var"
            return if isThread then EachThread else Changing
        }

    parser {
        let! kind = choice [ fixedThreadVariable |> map (fun () -> Fixed); changing; keyword "let" |> map (fun () -> Fixed) ]
        let! binding = binding
        let! t = typeAnnotation
        do! symbol "="
        let! value = expr
        return Global(kind, binding, t, value)
    }

let private importDeclaration: Parser<Declaration> =
    let names =
        parser {
            do! symbol "."
            return! braced name
        }

    parser {
        let! isExported = isPresent (keyword "export")
        do! keyword "import"
        let! path = path
        let! names = optional names
        return Import(path, names, isExported)
    }

let rec private item c p : Reply<Item> =
    let named word (rest: Name -> TypeParam list -> Parser<Declaration>) =
        parser {
            do! keyword word
            let! name = name
            let! typeParams = typeParams
            return! rest name typeParams
        }

    let moduleDeclaration =
        parser {
            do! keyword "module"
            let! name = name
            let! contents = bracedItems item
            return Module(name, contents)
        }

    let declaration =
        choice
            [ importDeclaration
              moduleDeclaration
              functionDeclaration |> map FunctionItem
              named "struct" (fun name typeParams -> braced field |> map (fun fields -> Struct(name, typeParams, fields, false)))
              parser {
                  do! keyword "owned"
                  return! named "struct" (fun name typeParams -> braced field |> map (fun fields -> Struct(name, typeParams, fields, true)))
              }
              named "enum" (fun name typeParams ->
                  parser {
                      let! numbers =
                          optional (
                              parser {
                                  do! symbol ":"
                                  return! typeExpr
                              }
                          )

                      let! variants = braced variant
                      return Enum(name, typeParams, numbers, variants)
                  })
              parser {
                  do! word "bits"
                  let! name = name
                  do! symbol ":"
                  let! integer = typeExpr
                  let! fields = braced bitsField
                  return Bits(name, integer, fields)
              }
              named "type" (fun name typeParams ->
                  parser {
                      do! symbol "="
                      let! t = typeExpr
                      return TypeAlias(name, typeParams, t)
                  })
              named "interface" (fun name typeParams ->
                  parser {
                      let! requires = requirements
                      let! members = bracedItems memberDeclaration
                      return Interface(name, typeParams, requires, members)
                  })
              implementDeclaration
              externDeclaration
              globalDeclaration
              elided |> map (fun () -> ElidedItem) ]

    (parser {
        let! pos = position
        let! annotations = many annotation
        let! isPrivate = isPresent (keyword "private")
        let! declaration = declaration

        return
            { Annotations = annotations
              IsPrivate = isPrivate
              Declaration = declaration
              Pos = pos }
    })
        c
        p

// --- Entry points ---

/// Runs a parser over the whole source text. `first` is the position of its start.
let private runFrom (first: Pos) (elide: bool) (p: Parser<'a list>) (src: string) : 'a list * Diagnostic list =
    let mistakes = ResizeArray<Diagnostic>()

    let rec move (t: Token) =
        let kind =
            match t.Kind with
            | FStringToken parts ->
                parts
                |> List.map (function
                    | FHole(tokens, format) -> FHole(Array.map move tokens, format)
                    | text -> text)
                |> FStringToken
            | kind -> kind

        { t with Kind = kind; Pos = t.Pos + first }

    let tokens = tokenize src mistakes |> Array.map move
    let errors = mistakes |> Seq.map (fun d -> { d with Pos = d.Pos + first }) |> ResizeArray

    let context =
        { Tokens = tokens
          Head = false
          Elide = elide
          Furthest = Furthest()
          Errors = errors }

    let rec read earlier start =
        match p context start with
        | Success(values, next) when context.Tokens[next].Kind = End -> List.concat (List.rev (values :: earlier))
        | Success(values, next) ->
            // This is a `}` without a `{`. What follows it can still be read.
            expected "end of file" context next |> ignore<Reply<unit>>
            context.Furthest.Index <- next
            reportFurthest context
            read (values :: earlier) (next + 1)
        | Failure ->
            reportFurthest context
            List.concat (List.rev earlier)

    let values = read [] 0

    values, errors |> Seq.sortBy _.Pos |> Seq.toList

let private run elide p src = runFrom 0 elide p src

/// The declarations of `core.cat`. Their positions are negative, so that they cannot be mistaken for ones of the program.
let parseCore (src: string) : Item list =
    match runFrom -(src.Length + 1) false (items item) src with
    | items, [] -> items
    | _, mistake :: _ -> failwith $"core.cat has a mistake at {mistake.Pos + src.Length + 1}: {mistake.Message}"

/// `first` is the position of the start of the file.
let parseFile (first: Pos) (src: string) : Item list * Diagnostic list = runFrom first false (items item) src

/// Checks a code block of the documentation: a mix of declarations and statements, or the arms of a `match`.
let checkSnippet (src: string) : Diagnostic list =
    // Both have the same length, so that positions stay correct.
    let src = src.Replace("<unnamed>", "Unnamed  ")
    let part: Parser<unit> = choice [ item |> map ignore; statement |> map ignore ]
    let errors = run true (items part) src |> snd
    if errors.IsEmpty || (run true (items arm) src |> snd).IsEmpty then [] else errors
