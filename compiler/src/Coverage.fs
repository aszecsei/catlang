/// Decides whether the arms of a `match` cover every value, and whether each arm can be used.
///
/// This is the usual algorithm for pattern matching: it goes through the values one part at a time, and for each part tries
/// every way in which the value could have been built.
module CatLang.Coverage

open CatLang.Typed

/// One way to build a value.
type Constructor =
    /// The only way, as for a tuple or a struct.
    | Whole
    /// A variant of an enum, or a type of a join.
    | OfVariant of int
    | Truth of bool
    /// All integers or characters from the first to the last number.
    | Numbers of bigint * bigint
    /// One value of a type that has too many to list, such as a string.
    | Literal of string
    /// Every value that no pattern names.
    | Unnamed

/// What a pattern matches, without its names.
type Shape =
    | Anything
    | Built of Constructor * Shape list
    | OneOf of Shape list

/// The type of a part, and the smallest and the largest number in it, if its type can hold more.
type private PartType = Type * (bigint * bigint) option

let private partsOf (layouts: Layouts) t constructor : PartType list =
    let whole types : PartType list = types |> List.map (fun t -> t, None)

    match t, constructor with
    | TupleOf types, _ -> whole types
    | NamedStruct id, _ ->
        let types = layouts.Struct id |> List.map _.Type

        match layouts.Bits t with
        | Some bits -> List.map2 (fun t (_, count) -> t, Some(numbersInField layouts t count)) types bits.Positions
        | None -> whole types
    | NamedEnum id, OfVariant i -> (List.item i (layouts.Enum id)).Fields |> List.map _.Type |> whole
    | JoinOf types, OfVariant i -> whole [ types[i] ]
    | _ -> []

/// The constructors at the start of a pattern.
let rec private heads shape =
    match shape with
    | Anything -> []
    | Built(c, _) -> [ c ]
    | OneOf shapes -> List.collect heads shapes

/// Divides the values of a type into groups that the patterns cannot tell apart. With `countsNever`, `Never` has a value.
let private constructors (layouts: Layouts) countsNever (t, limits) (used: Constructor list) =
    let numbers low high =
        let starts =
            used
            |> List.collect (function
                | Numbers(a, b) -> [ a; b + 1I ]
                | _ -> [])
            |> List.filter (fun n -> n > low && n <= high)

        let starts = low :: starts |> List.distinct |> List.sort
        let ends = (List.tail starts |> List.map (fun n -> n - 1I)) @ [ high ]
        List.map2 (fun a b -> Numbers(a, b)) starts ends

    match t with
    | BoolType -> [ Truth true; Truth false ]
    | NamedEnum id -> (layouts.Enum id) |> List.mapi (fun i _ -> OfVariant i)
    | JoinOf types -> types |> List.mapi (fun i _ -> OfVariant i)
    | IntegerType t -> limits |> Option.defaultValue (minValue t, maxValue t) ||> numbers
    | CharType -> numbers 0I (bigint 0xD7FF) @ numbers (bigint 0xE000) (bigint 0x10FFFF)
    | StringType | FloatingType _ | PointerTo _ | SliceOf _ | ArrayOf _ | Parameter _ | MemberOf _ | DynOf _ | CFunction _ -> (used |> List.distinct) @ [ Unnamed ]
    | TupleOf _ | NamedStruct _ | UnitType -> [ Whole ]
    | NeverType -> if countsNever then (used |> List.distinct) @ [ Unnamed ] else []
    | Const _ -> failwith "`const` was removed before"
    | PackOf _ | ExpansionOf _ -> failwith "this is not the type of a value"

let private includes outer inner =
    match outer, inner with
    | Numbers(a, b), Numbers(c, d) -> a <= c && d <= b
    | _ -> outer = inner

/// The rows that still match if the first part is built with `c`, with the contents of that part in front.
let rec private specialize c count (row: Shape list) : Shape list list =
    match row with
    | Anything :: rest -> [ List.replicate count Anything @ rest ]
    | Built(other, parts) :: rest -> if includes other c then [ parts @ rest ] else []
    | OneOf shapes :: rest -> shapes |> List.collect (fun shape -> specialize c count (shape :: rest))
    | [] -> []

/// Finds values that `row` matches and that none of `rows` does.
let rec private findUncovered (layouts: Layouts) countsNever (types: PartType list) (rows: Shape list list) (row: Shape list) : Shape list option =
    let findUncovered = findUncovered layouts countsNever

    match types with
    | (Const t, limits) :: otherTypes -> findUncovered ((t, limits) :: otherTypes) rows row
    | [] -> if rows.IsEmpty then Some [] else None
    | (t, limits) :: otherTypes ->
        let used = row :: rows |> List.collect (List.head >> heads)
        let isRelevant = rows |> List.exists (fun r -> r.Head <> Anything) || row.Head <> Anything

        if not isRelevant then
            // No pattern looks at this part, so its value does not matter.
            if t = NeverType && not countsNever then None
            else findUncovered otherTypes (rows |> List.map List.tail) row.Tail |> Option.map (fun rest -> Anything :: rest)
        else
            constructors layouts countsNever (t, limits) used
            |> List.tryPick (fun c ->
                let parts = partsOf layouts t c
                let next = rows |> List.collect (specialize c parts.Length)

                specialize c parts.Length row
                |> List.tryPick (findUncovered (parts @ otherTypes) next)
                |> Option.map (fun found ->
                    let inside, rest = List.splitAt parts.Length found
                    (if c = Unnamed then Anything else Built(c, inside)) :: rest))

/// An example of a value that no pattern matches.
let uncovered layouts t (shapes: Shape list) : Shape option =
    findUncovered layouts false [ t, None ] (shapes |> List.map List.singleton) [ Anything ] |> Option.map List.head

/// Whether a pattern matches every value. A part of the type `Never` is no reason for that: in a program that is not finished,
/// `Never` often stands for a type that comes later.
let alwaysMatches layouts t shape =
    findUncovered layouts true [ t, None ] [ [ shape ] ] [ Anything ] |> Option.isNone

/// Whether a pattern matches some value that the earlier ones do not. Here too, `Never` counts as a type with values.
let isUseful layouts t (earlier: Shape list) shape =
    findUncovered layouts true [ t, None ] (earlier |> List.map List.singleton) [ shape ] |> Option.isSome

/// Writes an example as a pattern.
let rec describe (layouts: Layouts) t shape : string =
    let t = withoutConst t

    let number (n: bigint) =
        if t <> CharType then string n
        elif n >= 32I && n < 127I then $"'{char (int n)}'"
        else
            let digits = (int n).ToString "X"
            $"'\\u{{{digits}}}'"

    let positional types parts = List.map2 (describe layouts) types parts |> String.concat ", "

    let named (fields: FieldLayout list) parts =
        List.zip fields parts
        |> List.filter (fun (_, part) -> part <> Anything)
        |> List.map (fun (field: FieldLayout, part) -> $"{field.Name}: {describe layouts field.Type part}")
        |> String.concat ", "

    match shape, t with
    | Built(OfVariant i, parts), NamedEnum id ->
        let variant = List.item i (layouts.Enum id)

        if variant.Fields.IsEmpty then $".{variant.Name}"
        elif variant.HasNames then $".{variant.Name} {{ {named variant.Fields parts} }}"
        else $".{variant.Name}({positional (variant.Fields |> List.map _.Type) parts})"
    | Built(OfVariant i, [ Built(OfVariant _, _) as inner ]), JoinOf types -> describe layouts types[i] inner
    | Built(OfVariant i, _), JoinOf types -> $"_: {typeName types[i]}"
    | Built(Whole, parts), TupleOf types -> $"({positional types parts})"
    | Built(Whole, parts), NamedStruct id -> $"{id.Name} {{ {named (layouts.Struct id) parts} }}"
    | Built(Truth value, _), _ -> if value then "true" else "false"
    | Built(Numbers(a, b), _), _ -> if a = b then number a else $"{number a}..={number b}"
    | Built(Literal text, _), _ -> text
    | _ -> "_"
