/// The checked program. Every type is known and every conversion is written out, so that code generation makes no decisions.
module CatLang.Typed

open System.Collections.Generic
open CatLang.Syntax

type IntType =
    | I8
    | I16
    | I32
    | I64
    | ISize
    | U8
    | U16
    | U32
    | U64
    | USize

type FloatType =
    | F32
    | F64

/// A declared struct or enum with its type arguments. Two types with the same name in different places have different ids.
type TypeId = { Id: int; Name: string; Args: Type list }

and Type =
    | IntegerType of IntType
    | FloatingType of FloatType
    | BoolType
    | CharType
    | StringType
    | TupleOf of Type list
    | PointerTo of Type * isConst: bool
    /// `[]T`, or `[]const T`
    | SliceOf of Type * isConst: bool
    | ArrayOf of Type * length: int
    | NamedStruct of TypeId
    | NamedEnum of TypeId
    | UnitType
    /// `A | B`, made by `joinOf`.
    | JoinOf of Type list
    /// A type parameter, in a generic definition. The program has none after `Instances` has copied the definition.
    | Parameter of int * name: string
    /// `T.Item` or `T.Of<i32>`, the type that `T` uses as a member type of an interface, while `T` is not known. If `T` is
    /// known, the member type has no end, and `Layouts.Endless` contains it.
    | MemberOf of Type * interfaceId: TypeId * name: string * args: Type list
    /// `dyn Widget`, or `dyn const Widget`
    | DynOf of Bound * isConst: bool
    /// `extern "C" fn(A, B) -> R`, the address of a function
    | CFunction of Type list * Type
    /// `const T`, for a part of a value that is fixed even if the value is not. An expression never has this type, because
    /// a copy can change again, and neither does the target of a `PointerTo` or a `SliceOf`, which have their own flag.
    | Const of Type
    /// The type of an expression that never finishes.
    | NeverType
    /// The type argument for a pack, which is a list of types. In the declaration of `...Ts`, the pack itself is
    /// `PackOf [ ExpansionOf(Ts, pack) ]`, where `Ts` is the type parameter that stands for one element.
    | PackOf of Type list
    /// `...T`, only at the end of a `TupleOf` or a `PackOf`. The number is the one of the pack that decides how many elements
    /// there are. Packs that always have the same number of elements share it, so equal types are equal values.
    | ExpansionOf of Type * pack: int

/// An interface with its type arguments, and the member types that are stated, as in `Iterator<Item = Enemy>`. Each one has
/// its name and its own type arguments, as in `Storage<Of<i32> = B>`.
and Bound = { Interface: TypeId; Members: ((string * Type list) * Type) list }

/// The id of a pack as a whole. The id of its type parameter stands for one element.
let wholePack id = System.Int32.MinValue + id

/// The pack that a declaration `...Ts` makes.
let packWith id name pack = PackOf [ ExpansionOf(Parameter(id, name), pack) ]

/// Whether the number of elements in a list of types is not known, because it ends with an expansion.
let hasExpansion types = (match List.tryLast types with Some(ExpansionOf _) -> true | _ -> false)

/// The type of a tuple whose elements can come from a pack. There is no tuple with one element.
let tupleOf types =
    match types with
    | [] -> UnitType
    | [ ExpansionOf _ ] -> TupleOf types
    | [ one ] -> one
    | _ -> TupleOf types

/// The type of an element of a list, which an expansion can repeat.
let elementOf t =
    match t with
    | ExpansionOf(t, _) -> t
    | _ -> t

/// The types that an interface with its type arguments and member types contains.
let typesIn (bound: Bound) = bound.Interface.Args @ (bound.Members |> List.collect (fun ((_, args), t) -> args @ [ t ]))

/// Whether a type or a type that it contains passes a test.
let rec containsType test t =
    let inside = List.exists (containsType test)

    test t
    || match t with
       | TupleOf types | JoinOf types | PackOf types -> inside types
       | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> containsType test t
       | NamedStruct id | NamedEnum id -> inside id.Args
       | MemberOf(t, id, _, args) -> containsType test t || inside id.Args || inside args
       | CFunction(parameters, result) -> inside parameters || containsType test result
       | DynOf(bound, _) -> inside (typesIn bound)
       | _ -> false

let intTypes =
    [ "i8", I8
      "i16", I16
      "i32", I32
      "i64", I64
      "isize", ISize
      "u8", U8
      "u16", U16
      "u32", U32
      "u64", U64
      "usize", USize ]

let intName t = intTypes |> List.find (fun (_, other) -> other = t) |> fst

let bits t =
    match t with
    | I8 | U8 -> 8
    | I16 | U16 -> 16
    | I32 | U32 -> 32
    | I64 | U64 -> 64
    | ISize | USize -> Platforms.sizes().Address

let isSigned t =
    match t with
    | I8 | I16 | I32 | I64 | ISize -> true
    | U8 | U16 | U32 | U64 | USize -> false

let minValue t = if isSigned t then -(bigint.Pow(2I, bits t - 1)) else 0I
let maxValue t = bigint.Pow(2I, (if isSigned t then bits t - 1 else bits t)) - 1I

/// The largest code point.
let lastChar = bigint 0x10FFFF

/// Unicode reserves these numbers, so they are not characters.
let firstSurrogate, lastSurrogate = bigint 0xD800, bigint 0xDFFF

/// `Option` and `Result` are ordinary enums that every program contains. Only the compiler gives them these ids.
let optionId = -1
let resultId = -2

let optionOf t = NamedEnum { Id = optionId; Name = "Option"; Args = [ t ] }
let resultOf t error = NamedEnum { Id = resultId; Name = "Result"; Args = [ t; error ] }

let (|Optional|_|) t =
    match t with
    | NamedEnum { Id = id; Args = [ t ] } when id = optionId -> Some t
    | _ -> None

let (|Outcome|_|) t =
    match t with
    | NamedEnum { Id = id; Args = [ t; error ] } when id = resultId -> Some(t, error)
    | _ -> None

/// `fn(A, B) -> R` is an interface with the type arguments `A`, `B`, and `R`.
let functionInterface = -3

let functionBound parameters result =
    { Interface = { Id = functionInterface; Name = "fn"; Args = parameters @ [ result ] }; Members = [] }

let (|FunctionBound|_|) (bound: Bound) =
    if bound.Interface.Id <> functionInterface then None
    else
        let count = bound.Interface.Args.Length - 1
        Some(List.take count bound.Interface.Args, List.item count bound.Interface.Args)

let rec typeName t =
    /// A join after a unary operator needs parentheses.
    let operand t =
        match t with
        | JoinOf _ -> $"({typeName t})"
        | _ -> typeName t

    match t with
    | IntegerType t -> intName t
    | FloatingType F32 -> "f32"
    | FloatingType F64 -> "f64"
    | BoolType -> "bool"
    | CharType -> "char"
    | TupleOf types ->
        let names = types |> List.map typeName |> String.concat ", "
        $"({names})"
    | PointerTo(t, isConst) -> (if isConst then "*const " else "*") + operand t
    | SliceOf(t, isConst) -> (if isConst then "[]const " else "[]") + operand t
    | ArrayOf(t, length) -> $"[{length}]{operand t}"
    | Optional t -> "?" + operand t
    | NamedStruct { Name = name; Args = [] } | NamedEnum { Name = name; Args = [] } -> name
    // The type of a closure or a function has no name that a program could write, only a description.
    | NamedStruct { Name = name } when name.Contains ' ' -> name
    | NamedStruct id | NamedEnum id ->
        let args = argumentNames id.Args |> String.concat ", "
        // The iterators of slices have no name in a program.
        let name = if id.Name.StartsWith "core_" then id.Name.Substring 5 else id.Name
        $"{name}<{args}>"
    | JoinOf types -> types |> List.map typeName |> String.concat " | "
    | Parameter(_, name) -> name
    | StringType -> "string"
    | UnitType -> "()"
    | PackOf types -> types |> List.map typeName |> String.concat ", "
    | ExpansionOf(t, _) -> "..." + typeName t
    | NeverType -> "Never"
    | Const t -> "const " + operand t
    | MemberOf(t, _, name, args) -> $"{typeName t}.{memberName (name, args)}"
    | CFunction(parameters, result) ->
        let parameters = parameters |> List.map typeName |> String.concat ", "
        let result = if result = UnitType then "" else $" -> {typeName result}"
        $"extern \"C\" fn({parameters}){result}"
    | DynOf(bound, isConst) -> (if isConst && bound.Interface.Id <> functionInterface then "dyn const " else "dyn ") + boundName bound

/// The names of type arguments. The types in a pack are written in the same list.
and argumentNames args =
    args |> List.collect (function PackOf types -> List.map typeName types | t -> [ typeName t ])

and private withArgs name args =
    if List.isEmpty args then name else $"""{name}<{String.concat ", " args}>"""

/// `Item`, or `Of<i32>`
and memberName (name, args) = withArgs name (List.map typeName args)

and boundName bound =
    match bound with
    | FunctionBound(parameters, result) ->
        let parameters = parameters |> List.map typeName |> String.concat ", "
        let result = if result = UnitType then "" else $" -> {typeName result}"
        $"fn({parameters}){result}"
    | _ ->
        List.map typeName bound.Interface.Args @ (bound.Members |> List.map (fun (m, t) -> $"{memberName m} = {typeName t}"))
        |> withArgs bound.Interface.Name

/// The type of a copy.
let withoutConst t =
    match t with
    | Const t -> t
    | _ -> t

/// A join does not depend on the order in which its types are written, and contains each of them once. A copy of a value
/// has no `const`, so the types in a join have none either.
let joinOf types =
    let types =
        types
        |> List.collect (function
            | JoinOf types -> types
            | t -> [ withoutConst t ])
        // It has no values, so it adds nothing.
        |> List.filter ((<>) NeverType)
        |> List.distinct
        |> List.sortBy (fun t -> typeName t, t)

    match types with
    | [] -> NeverType
    | [ t ] -> t
    | _ -> JoinOf types

/// The types that a value of a type can hold.
let membersOf t =
    match t with
    | JoinOf types -> types
    | _ -> [ t ]

/// Replaces type parameters. `memberType` finds a member type of a type that might have become known.
///
/// The id of a pack as a whole leads to its types, and an expansion is repeated for each of them. In each copy, the type
/// parameters of all packs stand for the types at the same position.
let rec substitute (memberType: Type -> TypeId -> string -> Type list -> Type) (args: Map<int, Type>) t =
    let inside = substitute memberType args

    if args.IsEmpty then
        t
    else
        match t with
        | Parameter(id, _) -> args.TryFind id |> Option.defaultValue t
        | TupleOf types when hasExpansion types -> tupleOf (substituteList memberType args types)
        | TupleOf types -> TupleOf(List.map inside types)
        | PackOf types -> PackOf(substituteList memberType args types)
        | PointerTo(t, isConst) -> PointerTo(inside t, isConst)
        | SliceOf(t, isConst) -> SliceOf(inside t, isConst)
        | ArrayOf(t, length) -> ArrayOf(inside t, length)
        | NamedStruct id -> NamedStruct { id with Args = List.map inside id.Args }
        | NamedEnum id -> NamedEnum { id with Args = List.map inside id.Args }
        | JoinOf types -> joinOf (List.map inside types)
        | CFunction(parameters, result) -> CFunction(List.map inside parameters, inside result)
        | Const t -> Const(inside t)
        | MemberOf(t, id, name, own) -> memberType (inside t) { id with Args = List.map inside id.Args } name (List.map inside own)
        | DynOf(bound, isConst) -> DynOf(substituteBound memberType args bound, isConst)
        | _ -> t

/// The same for a list of types that can end with an expansion.
and substituteList memberType args types =
    types
    |> List.collect (fun t ->
        match t with
        | ExpansionOf(repeated, pack) ->
            match args.TryFind(wholePack pack) with
            | Some(PackOf types) ->
                types
                |> List.mapi (fun i t ->
                    let copy = substitute memberType (argumentsAt i args) repeated
                    match t with ExpansionOf(_, pack) -> ExpansionOf(copy, pack) | _ -> copy)
            | _ -> [ ExpansionOf(substitute memberType args repeated, pack) ]
        | t -> [ substitute memberType args t ])

/// The meaning of type parameters in one copy of an expansion.
and argumentsAt i (args: Map<int, Type>) =
    args
    |> Map.fold (fun all id t ->
        match t with
        | PackOf types when id < 0 ->
            match List.tryItem i types with
            | Some t -> Map.add (id - System.Int32.MinValue) (elementOf t) all
            | None -> all
        | _ -> all) args

and substituteBound memberType args (bound: Bound) =
    { Interface = { bound.Interface with Args = bound.Interface.Args |> List.map (substitute memberType args) }
      Members =
        bound.Members
        |> List.map (fun ((name, own), t) -> (name, List.map (substitute memberType args) own), substitute memberType args t) }

type FieldLayout = { Name: string; Type: Type }

type VariantLayout =
    { Name: string
      Fields: FieldLayout list
      /// `Sword { sharpness: i32 }`, as opposed to `Bow(i32)`
      HasNames: bool }

/// What a `bits` type says about its integer: the lowest bit and the number of bits of each field.
type BitsLayout = { Integer: IntType; Positions: (int * int) list }

/// What the declared types contain. `load` is called with the id of a type that is not known yet, and `substitute`
/// replaces type parameters.
type Layouts(load: int -> unit, substitute: Map<int, Type> -> Type -> Type) =
    let structs = Dictionary<int, int list * FieldLayout list>()
    let enums = Dictionary<int, int list * VariantLayout list>()
    let numbers = Dictionary<int, IntType * bigint list>()
    /// The `bits` types, which are structs otherwise. The layout is missing until the fields are known.
    let bitsTypes = Dictionary<int, BitsLayout option>()
    let structCopies = Dictionary<TypeId, FieldLayout list>()
    let enumCopies = Dictionary<TypeId, VariantLayout list>()

    /// The contents of a type with its own type arguments.
    let find (table: Dictionary<int, int list * 'a>) (copies: Dictionary<TypeId, 'a>) replace (t: TypeId) =
        if not (table.ContainsKey t.Id) then load t.Id
        let parameters, contents = table[t.Id]

        if t.Args.IsEmpty then
            contents
        else
            match copies.TryGetValue t with
            | true, copy -> copy
            | _ ->
                let copy = replace (List.zip parameters t.Args |> Map.ofList) contents
                copies[t] <- copy
                copy

    let replaceFields args (fields: FieldLayout list) =
        fields |> List.map (fun f -> { f with Type = substitute args f.Type })

    let replaceVariants args (variants: VariantLayout list) =
        variants |> List.map (fun v -> { v with Fields = replaceFields args v.Fields })

    /// The types that are marked with `@align(n)`, and the ones that are declared with `extern union`.
    member val Alignments = Dictionary<int, int64>()
    member val Unions = HashSet<int>()
    /// The structs with `@layout(c, pack: n)`, with the largest alignment that a field has in them.
    member val Packs = Dictionary<int, int64>()
    /// The structs that are declared with `owned`.
    member val Owned = HashSet<int>()
    /// The types that `findEndless` has found to have an end.
    member val Finite = HashSet<TypeId>()
    /// The types for which `findEndlessBehind` has found nothing.
    member val Checked = HashSet<TypeId>()
    /// The member types whose meaning always leads to another member type.
    member val Endless = HashSet<Type>()
    member _.IsKnown id = structs.ContainsKey id || enums.ContainsKey id
    /// `parameters` are the ids of the type parameters.
    member _.SetStruct(id, parameters, fields) = structs[id] <- (parameters, fields)
    member _.SetEnum(id, parameters, variants) = enums[id] <- (parameters, variants)
    member _.Struct(t: TypeId) : FieldLayout list = find structs structCopies replaceFields t
    member _.Enum(t: TypeId) : VariantLayout list = find enums enumCopies replaceVariants t
    member _.SetNumbers(id, numberType: IntType, values: bigint list) = numbers[id] <- (numberType, values)

    /// The type of the numbers that an enum declares, and the number of each variant.
    member this.Numbers(t: Type) : (IntType * bigint list) option =
        match t with
        | Const t -> this.Numbers t
        | NamedEnum id ->
            // This finds the contents of the enum, if they are not known yet.
            this.Enum id |> ignore

            match numbers.TryGetValue id.Id with
            | true, found -> Some found
            | _ -> None
        | _ -> None

    member _.DeclareBits id = bitsTypes[id] <- None
    member _.SetBits(id, layout: BitsLayout) = bitsTypes[id] <- Some layout
    member _.IsBits id = bitsTypes.ContainsKey id

    /// The integer of a `bits` type and the positions of its fields.
    member this.Bits(t: Type) : BitsLayout option =
        match t with
        | Const t -> this.Bits t
        | NamedStruct id when bitsTypes.ContainsKey id.Id ->
            // This finds the fields, if they are not known yet.
            this.Struct id |> ignore
            bitsTypes[id.Id]
        | _ -> None

/// The smallest and the largest number in some bits.
let numbersIn isSigned count =
    if isSigned then -(bigint.Pow(2I, count - 1)), bigint.Pow(2I, count - 1) - 1I
    else 0I, bigint.Pow(2I, count) - 1I

/// The smallest and the largest number that a field of a `bits` type holds.
let numbersInField (layouts: Layouts) t count =
    match withoutConst t with
    | IntegerType t -> numbersIn (isSigned t) count
    | NamedEnum _ as t -> numbersIn (layouts.Numbers t |> Option.exists (fst >> isSigned)) count
    | _ -> numbersIn false count

/// The size and the alignment of a type. The generated C checks that Clang agrees.
let rec sizeAndAlignment (layouts: Layouts) t : int64 * int64 =
    let roundUp size alignment = (size + alignment - 1L) / alignment * alignment

    let togetherIn pack types =
        let size, alignment =
            types
            |> List.map (sizeAndAlignment layouts)
            |> List.filter (fun (_, alignment) -> alignment > 0L)
            |> List.map (fun (size, alignment) -> size, min alignment pack)
            |> List.fold (fun (size, most) (s, a) -> roundUp size a + s, max most a) (0L, 0L)

        // An empty struct contains one byte in C.
        if alignment = 0L then 1L, 1L else roundUp size alignment, alignment

    let together = togetherIn System.Int64.MaxValue

    let tagged (variants: Type list list) =
        let tag = if variants.Length <= 256 then 1L else 4L
        let hasContents types = types |> List.exists (fun t -> snd (sizeAndAlignment layouts t) > 0L)
        let contents = variants |> List.filter hasContents |> List.map together

        if contents.IsEmpty then
            tag, tag
        else
            let alignment = contents |> List.map snd |> List.max
            let size = roundUp (contents |> List.map fst |> List.max) alignment
            let whole = max tag alignment
            roundUp (roundUp tag alignment + size) whole, whole

    let address = int64 (Platforms.sizes().Address / 8)
    let wide = int64 (Platforms.sizes().Wide / 8)

    match t with
    | IntegerType(I64 | U64) | FloatingType F64 -> 8L, wide
    | IntegerType t -> int64 (bits t / 8), int64 (bits t / 8)
    | FloatingType F32 | CharType -> 4L, 4L
    | PointerTo _ | CFunction _ | Optional(PointerTo _ | CFunction _) -> address, address
    | BoolType -> 1L, 1L
    | StringType | SliceOf _ | DynOf _ -> 2L * address, address
    // A value of these types takes no memory.
    | UnitType | NeverType -> 0L, 0L
    | Const t -> sizeAndAlignment layouts t
    | TupleOf types -> together types
    | NamedStruct id when layouts.IsBits id.Id -> sizeAndAlignment layouts (IntegerType (layouts.Bits t).Value.Integer)
    | NamedStruct id ->
        let types = layouts.Struct id |> List.map _.Type

        let size, alignment =
            if layouts.Unions.Contains id.Id then
                let parts = types |> List.map (sizeAndAlignment layouts)
                let alignment = parts |> List.map snd |> List.max |> max 1L
                roundUp (parts |> List.map fst |> List.max) alignment, alignment
            else
                match layouts.Packs.TryGetValue id.Id with
                | true, pack -> togetherIn pack types
                | _ -> together types

        match layouts.Alignments.TryGetValue id.Id with
        | true, wanted when wanted > alignment -> roundUp size wanted, wanted
        | _ -> size, alignment
    | NamedEnum id ->
        match layouts.Numbers t with
        | Some(number, _) -> sizeAndAlignment layouts (IntegerType number)
        | None -> layouts.Enum id |> List.map (fun v -> v.Fields |> List.map _.Type) |> tagged
    | JoinOf types -> types |> List.map List.singleton |> tagged
    | ArrayOf(t, length) ->
        match sizeAndAlignment layouts t with
        | _, 0L -> 1L, 1L
        | size, alignment -> size * int64 (max length 1), alignment
    | Parameter _ | MemberOf _ | PackOf _ | ExpansionOf _ -> failwith "the size of a type parameter is not known"

/// The variants of an enum, or the types of a join, with the fields of each one.
let variantsOf (layouts: Layouts) t =
    match withoutConst t with
    | NamedEnum id -> layouts.Enum id |> List.map (fun v -> v.Name, v.Fields)
    | JoinOf types -> types |> List.map (fun t -> typeName t, [ ({ Name = "0"; Type = t }: FieldLayout) ])
    | _ -> []

/// Makes a function that finds out whether a type passes a test, or one of the types that its values contain. The test gives
/// `None` if the parts of the type decide. This does not look behind pointers.
let valuesContain (layouts: Layouts) (test: Type -> bool option) : Type -> bool =
    let known = Dictionary<Type, bool>()

    let rec search t =
        let t = withoutConst t

        match known.TryGetValue t with
        | true, result -> result
        | _ ->
            let result =
                match test t, t with
                | Some result, _ -> result
                | None, ArrayOf(t, length) -> length > 0 && search t
                | None, TupleOf types -> List.exists search types
                | None, NamedStruct id -> layouts.Struct id |> List.exists (fun f -> search f.Type)
                | None, _ -> variantsOf layouts t |> List.exists (snd >> List.exists (fun f -> search f.Type))

            known[t] <- result
            result

    search

/// Whether a type contains a type parameter.
let dependsOnParameter t = t |> containsType (function Parameter _ | MemberOf _ | ExpansionOf _ -> true | _ -> false)

let mentionsNever t = containsType ((=) NeverType) t

let mentionsMemberType t = t |> containsType _.IsMemberOf

/// The number of parts of a type. It stops at 10000, because a type can double with each step.
let countParts t =
    let rec count left t =
        if left <= 0 then 0
        else
            let all = List.fold count (left - 1)

            match t with
            | TupleOf types | JoinOf types | PackOf types -> all types
            | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> count (left - 1) t
            | NamedStruct id | NamedEnum id -> all id.Args
            | MemberOf(t, id, _, args) -> all (t :: id.Args @ args)
            | DynOf(bound, _) -> all (typesIn bound)
            | CFunction(parameters, result) -> all (result :: parameters)
            | _ -> left - 1

    10000 - count 10000 t

let isHuge t = countParts t = 10000

type Endless =
    | ContainsItself of Type
    | HasTooManyTypes
    /// The meaning of this member type always leads to another one.
    | HasNoMeaning of Type

/// Finds a member type without an end in a type, also behind a pointer. One that depends on a type parameter does not count,
/// because the type arguments can give it an end.
let findEndlessMember (layouts: Layouts) t : Type option =
    if layouts.Endless.Count = 0 then
        None
    else
        let mutable found = None

        t
        |> containsType (fun t ->
            if layouts.Endless.Contains t && not (containsType _.IsParameter t) then found <- Some t
            found.IsSome)
        |> ignore

        found

/// Finds a struct or an enum in a type that contains itself without a pointer, so that it has no size, or one with a member
/// type that has no end. With other type
/// arguments, it can do so without repeating a type, so there are limits.
/// `wanted` is the id of the only one to look for, whatever its type arguments are.
let findEndless (layouts: Layouts) (wanted: int option) t : Endless option =
    let finished = if wanted.IsNone then layouts.Finite else HashSet()
    let mutable visited = 0

    /// `path` has the types around this one with their numbers of parts. The innermost one comes first.
    let rec visit path t =
        match t with
        | TupleOf types | JoinOf types -> types |> List.tryPick (visit path)
        | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> visit path t
        | NamedStruct id | NamedEnum id when not (finished.Contains id) ->
            let parts = countParts t
            // A type such as `???i32` also contains other versions of `Option`, but they become smaller.
            let versions = path |> List.filter (fun (other: TypeId, _, otherParts) -> other.Id = id.Id && otherParts <= parts)
            let isRepeated = versions |> List.exists (fun (other, _, _) -> other = id)
            visited <- visited + 1

            if wanted = Some id.Id && not path.IsEmpty then Some(ContainsItself t)
            elif isRepeated || versions.Length >= 64 || parts = 10000 && not versions.IsEmpty then
                if wanted.IsSome then None
                else
                    let _, first, _ = List.last versions
                    Some(ContainsItself(if isRepeated then t else first))
            elif visited > 10000 then Some HasTooManyTypes
            else
                let contents =
                    match t with
                    | NamedStruct _ -> layouts.Struct id
                    | _ -> layouts.Enum id |> List.collect _.Fields

                let withoutMeaning (f: FieldLayout) =
                    if wanted.IsSome then None
                    else
                        findEndlessMember layouts f.Type
                        // The type of the field became too large, because each version leads to a larger one.
                        |> Option.map (fun t -> match List.tryLast versions with Some(_, first, _) -> ContainsItself first | None -> HasNoMeaning t)

                let found =
                    contents
                    |> List.tryPick withoutMeaning
                    |> Option.orElseWith (fun () -> contents |> List.tryPick (fun f -> visit ((id, t, parts) :: path) f.Type))

                if found.IsNone then finished.Add id |> ignore
                found
        | _ -> None

    visit [] t

/// Finds a member type without an end in everything that a type leads to, also behind pointers.
///
/// A struct can point to larger and larger versions of itself, so this stops after 8 of them. It does not look further then,
/// but a program that uses such a type names it, and the compiler checks it there.
let findEndlessBehind (layouts: Layouts) t : Type option =
    let visited = HashSet<TypeId>()
    let mutable isWhole = true

    let rec visit path t =
        match t with
        | TupleOf types | JoinOf types | PackOf types -> types |> List.tryPick (visit path)
        | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> visit path t
        | CFunction(parameters, result) -> result :: parameters |> List.tryPick (visit path)
        | DynOf(bound, _) -> typesIn bound |> List.tryPick (visit path)
        | NamedStruct id | NamedEnum id when not (layouts.Checked.Contains id || visited.Contains id) ->
            let parts = countParts t
            let versions = path |> List.filter (fun (other, otherParts) -> other = id.Id && otherParts <= parts)

            if versions.Length >= 8 || parts = 10000 || visited.Count >= 10000 then
                isWhole <- false
                None
            else
                visited.Add id |> ignore

                let contents =
                    match t with
                    | NamedStruct _ -> layouts.Struct id
                    | _ -> layouts.Enum id |> List.collect _.Fields

                let path = (id.Id, parts) :: path

                contents
                |> List.tryPick (fun f -> findEndlessMember layouts f.Type)
                |> Option.orElseWith (fun () -> id.Args @ List.map _.Type contents |> List.tryPick (visit path))
        | _ -> None

    let found = visit [] t

    if found.IsNone then
        if isWhole then layouts.Checked.UnionWith visited
        else match t with NamedStruct id | NamedEnum id -> layouts.Checked.Add id |> ignore | _ -> ()

    found

/// Whether the layout of a type can depend on a type parameter. The size of an address does not depend on what is there.
let rec hasUnknownLayout t =
    match t with
    | Const t -> hasUnknownLayout t
    | PointerTo _ | SliceOf _ | DynOf _ | CFunction _ | Optional(PointerTo _ | CFunction _) -> false
    | t -> dependsOnParameter t

type Variable =
    { Id: int
      Name: string
      Type: Type
      CanChange: bool
      IsGlobal: bool }

/// The name of the type of every closure, for messages.
let closureName = "a closure"

/// The name of the hidden global variable for a `const` expression. No variable of a program can have it.
let constExpression = "const"
let isConstExpression (v: Variable) = v.IsGlobal && v.Name = constExpression

type LoopId = int

/// How an integer operation treats a result that does not fit.
type Overflow =
    | Wraps
    | Checked

type TypedExpr = { Kind: TypedKind; Type: Type; Pos: Pos }

and TypedKind =
    | IntValue of bigint
    /// The digits as written, so that an f32 is rounded only once.
    | FloatValue of string
    | BoolValue of bool
    | StringValue of string
    | CharValue of int
    | UnitValue
    | Read of Variable
    /// An element of a tuple, or a field of a struct.
    | Part of TypedExpr * int
    /// In a copy of an expansion, the element of a pack that the copy is for. The pack is a tuple that ends with an expansion,
    /// after this number of other elements. `Instances` replaces it by a `Part`.
    | PackElement of TypedExpr * before: int
    /// `...x`, only as the last part of a `Build`. `Instances` replaces it by a copy for each element of the pack.
    | Spread of TypedExpr * pack: int
    /// A part of the contents of a variant. The value must hold that variant.
    | Contents of TypedExpr * variant: int * index: int
    | HoldsVariant of TypedExpr * int
    /// The number of the variant that an enum holds, or of the type that a join holds. If the enum declares numbers, it is
    /// the declared one.
    | VariantNumber of TypedExpr
    /// Converts a value to a join that includes its type, or all of its types.
    | IntoJoin of TypedExpr
    /// Whether a join holds one of the types of another type.
    | HoldsType of TypedExpr * Type
    /// The value in a join, which must hold the type of the expression.
    | FromJoin of TypedExpr
    /// `*p`
    | Follow of TypedExpr
    /// A place that is fixed because its own type is `const`.
    | Constant of TypedExpr
    /// An element of an array or a slice.
    | Element of TypedExpr * index: TypedExpr * isChecked: bool
    /// `&x`. The operand is a place.
    | AddressOf of TypedExpr
    /// Storage for a value that has no variable. It lasts until the enclosing block ends.
    | Temporary of TypedExpr
    /// A part of a slice, or of an array that is a place.
    | TakeSlice of TypedExpr * start: TypedExpr option * stop: TypedExpr option * inclusive: bool * isChecked: bool
    /// The length of a slice.
    | Length of TypedExpr
    /// The pointer to the first element of a slice.
    | FirstElement of TypedExpr
    /// The bytes of a string, as a slice.
    | BytesOf of TypedExpr
    /// `c"text"`, a pointer to the first byte of a text that ends with a zero byte.
    | CStringValue of string
    /// `w"text"`, a pointer to the first unit of a text in UTF-16 that ends with a zero.
    | Utf16StringValue of string
    /// The address of a function, for a C function pointer.
    | FunctionPointer of int * typeArgs: Type list
    /// A call of a C function pointer.
    | CallPointer of TypedExpr * TypedExpr list
    | Uninitialized
    | BuildArray of TypedExpr list
    /// A tuple or a struct. The parts are in the order in which they are evaluated.
    | Build of (int * TypedExpr) list
    | BuildVariant of int * (int * TypedExpr) list
    | NegateValue of TypedExpr * Overflow
    | NotValue of TypedExpr
    | BitNotValue of TypedExpr
    /// Both operands of an arithmetic operator have the type of the result. The right side of a shift can be any integer.
    | Arithmetic of BinaryOp * TypedExpr * TypedExpr * Overflow * checkZero: bool
    | Compare of BinaryOp * TypedExpr * TypedExpr
    /// `&&` and `||`
    | ShortCircuit of isAnd: bool * TypedExpr * TypedExpr
    /// A conversion that cannot fail. It can round a number to a floating-point type.
    | Convert of TypedExpr
    /// Whether a number has a value in another numeric type, or belongs to a variant of an enum with numbers.
    | Fits of TypedExpr * Type
    /// A cast of an address: from a pointer or a `usize`, to a pointer or a `usize`. Either pointer can be a C function pointer.
    | CastAddress of TypedExpr
    /// Whether an address is not 0 and is aligned for a value of the type.
    | PointsTo of TypedExpr * Type
    /// `p.offset(n)`
    | Offset of TypedExpr * TypedExpr
    /// `slice_from(p, count)`
    | SliceFrom of TypedExpr * TypedExpr
    | SizeOf of Type
    | AlignmentOf of Type
    /// Converts between a `bits` type and its integer, which have the same bits.
    | SameBits of TypedExpr
    /// A new value for a field of a `bits` type, by its number. It stops the program if the value does not fit in the bits.
    | IntoField of TypedExpr * TypeId * int
    /// `T.wrap(x)`
    | Wrap of TypedExpr
    /// `x as! T`, where `T` can also be an enum with numbers. It stops the program if the value does not fit, unless the code is unchecked.
    | CheckedCast of TypedExpr * isChecked: bool
    /// The function can belong to an interface. `Instances` then replaces the call by one of the implementation.
    | CallFunction of int * typeArgs: Type list * TypedExpr list
    /// Calls a closure, a function that is a value, or a `dyn fn(...)`.
    | CallValue of TypedExpr * TypedExpr list
    /// Converts a pointer to a `dyn` type.
    | IntoDyn of TypedExpr
    /// Whether a `dyn` value refers to a value of the type.
    | RefersTo of TypedExpr * Type
    /// The pointer in a `dyn` value, which must refer to a value of the right type.
    | FromDyn of TypedExpr
    /// `Instances` replaces `IntoDyn`, `RefersTo`, and the calls through a `dyn` value by these three, which use the
    /// number of a table of functions.
    | BuildDyn of TypedExpr * table: int
    | HasTable of TypedExpr * table: int
    | CallTable of TypedExpr * slot: int * TypedExpr list
    /// `Instances` uses these two in shared functions. The slot is the number of a function that depends on the type
    /// arguments.
    | CallSlot of slot: int * TypedExpr list
    /// `FromJoin`. The function in the slot does the same, for a type argument whose value the join does not contain as it is.
    | FromJoinSlot of TypedExpr * slot: int
    /// Stops the program with a `string`.
    | Panic of TypedExpr
    /// Stops the program with a message that is displayed only then. This is a call of `core_panic`.
    | DisplayPanic of TypedExpr
    | Sequence of TypedStatement list * TypedExpr
    | Choose of TypedExpr * TypedExpr * TypedExpr
    | WhileLoop of LoopId * TypedExpr * TypedExpr
    | RangeLoop of LoopId * Variable * start: TypedExpr * stop: TypedExpr * inclusive: bool * body: TypedExpr
    /// Runs the first arm that matches. Some arm always does.
    | Select of TypedArm list
    | ReturnValue of TypedExpr
    | BreakLoop of LoopId
    | ContinueLoop of LoopId

and TypedArm =
    { /// Whether the pattern matches. `None` if it always does.
      Test: TypedExpr option
      Bindings: (Variable * TypedExpr) list
      /// The owned structs that the pattern takes apart, for `Ownership`.
      Apart: TypedExpr list
      Guard: TypedExpr option
      Body: TypedExpr }

and TypedStatement =
    | Declare of Variable * TypedExpr
    /// The target is a variable, or a part of one.
    | Store of target: TypedExpr * value: TypedExpr
    | Evaluate of TypedExpr
    /// Runs when control leaves the enclosing sequence.
    | Deferred of TypedStatement * DeferKind

and DeferKind =
    | Always
    /// `errdefer`: only if the function returns a failure from inside the sequence.
    | OnFailure
    /// `errdefer` in a sequence whose value is the value of the function, so that the value can be the failure.
    | OnFailureOrValue

/// What a function has to do with C.
type Linkage =
    /// Only the program uses it.
    | OnlyHere
    /// It is declared in an `extern "C"` block, and C defines it.
    /// The block is the number of the `extern` block that declares the function.
    | FromC of isVariadic: bool * block: int
    /// It is declared with `extern "C"` and has a body, so C can call it.
    | ForC

type TypedFunction =
    { Id: int
      Name: string
      Pos: Pos
      /// The ids of its type parameters.
      TypeParameters: int list
      Parameters: Variable list
      Result: Type
      Linkage: Linkage
      /// `@inline` or `@noinline`
      IsInline: bool option
      /// `@shared`. It has type parameters then, or is a copy of a function that has.
      IsShared: bool
      /// The part of the program's file that `@section` puts it in.
      Section: string option
      /// `None` for a function that is written in C.
      Body: TypedExpr option }

type TypedGlobal =
    { Variable: Variable
      Start: TypedExpr
      /// Whether the checker is still looking at the starting value. `Start` is then not the real one.
      IsUnfinished: bool
      /// `global thread var`: every thread has its own copy.
      IsThread: bool
      /// The part of the program's file that `@section` puts it in.
      Section: string option }

/// The use of a shared function with particular type arguments.
type SharedCopy =
    { /// The id of the ordinary copy, which has the same signature.
      Copy: int
      /// Replaces the type parameters of the shared function.
      Resolve: Type -> Type
      /// The ids of the functions in the slots.
      Slots: int list }

/// A function that is compiled only once, for all its type arguments. Its types contain type parameters.
type SharedFunction = { Definition: TypedFunction; Copies: SharedCopy list }

/// The functions with `@setup` and `@teardown` of one module, with their names for messages. The value of each is the same as
/// the one of a test.
type TestFrame =
    { Setup: (string * TypedExpr) option
      Teardown: (string * TypedExpr) option }

type TypedTest =
    { Name: string
      /// The ones that apply to the test, from the outside in.
      Frames: TestFrame list
      /// Its value is the exit code, or `()`.
      Run: TypedExpr }

type TypedProgram =
    { Functions: TypedFunction list
      Shared: SharedFunction list
      Globals: TypedGlobal list
      Layouts: Layouts
      /// The tables of `dyn` values: the type of the value, and the ids of functions that take a pointer to it.
      Tables: (Type * int list) list
      /// The names in `@link` that the program needs.
      Libraries: string list
      /// The C functions that the program uses from each of these libraries, by their ids.
      LibraryFunctions: (string * int) list
      /// Every use of a function: the id of the function that contains it, its place, and the id of the used function. The
      /// first id is 0 outside of functions.
      Uses: (int * Pos * int) list
      /// Where the `if` around a place starts, if `const` before its condition would leave out the code at the place.
      Avoidable: Pos -> Pos option
      /// Runs the program. Its value is the exit code, or `()`.
      Main: TypedExpr
      /// The tests to run instead.
      Tests: TypedTest list option }

let typed kind t pos : TypedExpr = { Kind = kind; Type = t; Pos = pos }

/// The expressions that an expression is made of.
let private partsOf (e: TypedExpr) : TypedExpr list =
    let rec inStatement s =
        match s with
        | Declare(_, value) | Evaluate value -> [ value ]
        | Store(target, value) -> [ target; value ]
        | Deferred(s, _) -> inStatement s

    match e.Kind with
    | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | CStringValue _ | Utf16StringValue _ | UnitValue | Read _ | FunctionPointer _
    | Uninitialized | SizeOf _ | AlignmentOf _ | BreakLoop _ | ContinueLoop _ -> []
    | Part(e, _) | PackElement(e, _) | Spread(e, _) | Contents(e, _, _) | HoldsVariant(e, _) | VariantNumber e | IntoJoin e | HoldsType(e, _) | FromJoin e | Follow e
    | Constant e | AddressOf e | Temporary e | Length e | FirstElement e | BytesOf e | NegateValue(e, _) | NotValue e | BitNotValue e
    | Convert e | Fits(e, _) | CastAddress e | PointsTo(e, _) | SameBits e | IntoField(e, _, _) | Wrap e | CheckedCast(e, _)
    | IntoDyn e | RefersTo(e, _) | FromDyn e | BuildDyn(e, _) | HasTable(e, _) | FromJoinSlot(e, _) | Panic e | DisplayPanic e | ReturnValue e -> [ e ]
    | Element(a, b, _) | Arithmetic(_, a, b, _, _) | Compare(_, a, b) | ShortCircuit(_, a, b) | Offset(a, b) | SliceFrom(a, b)
    | WhileLoop(_, a, b) -> [ a; b ]
    | TakeSlice(whole, start, stop, _, _) -> whole :: Option.toList start @ Option.toList stop
    | BuildArray values | CallFunction(_, _, values) | CallSlot(_, values) -> values
    | Build parts | BuildVariant(_, parts) -> List.map snd parts
    | CallPointer(callee, args) | CallValue(callee, args) | CallTable(callee, _, args) -> callee :: args
    | Sequence(statements, value) -> List.collect inStatement statements @ [ value ]
    | Choose(condition, a, b) -> [ condition; a; b ]
    | RangeLoop(_, _, start, stop, _, body) -> [ start; stop; body ]
    | Select arms ->
        arms |> List.collect (fun arm -> Option.toList arm.Test @ List.map snd arm.Bindings @ Option.toList arm.Guard @ [ arm.Body ])

/// The types that an expression mentions, without the ones of the expressions that it is made of.
let typesOf (e: TypedExpr) : Type list =
    let rec inStatement s =
        match s with
        | Declare(v, _) -> [ v.Type ]
        | Store _ | Evaluate _ -> []
        | Deferred(s, _) -> inStatement s

    let inKind =
        match e.Kind with
        | Read v | RangeLoop(_, v, _, _, _, _) -> [ v.Type ]
        | HoldsType(_, t) | Fits(_, t) | PointsTo(_, t) | RefersTo(_, t) | SizeOf t | AlignmentOf t -> [ t ]
        | IntoField(_, id, _) -> id.Args
        | FunctionPointer(_, typeArgs) | CallFunction(_, typeArgs, _) -> typeArgs
        | Sequence(statements, _) -> List.collect inStatement statements
        | Select arms -> arms |> List.collect (fun arm -> arm.Bindings |> List.map (fun (v, _) -> v.Type))
        // Every kind is listed, so that a new one cannot be forgotten here.
        | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | CStringValue _ | Utf16StringValue _ | UnitValue
        | Uninitialized | Part _ | PackElement _ | Spread _ | Contents _ | HoldsVariant _ | VariantNumber _ | IntoJoin _ | FromJoin _ | Follow _ | Constant _
        | Element _ | AddressOf _ | Temporary _ | TakeSlice _ | Length _ | FirstElement _ | BytesOf _ | CallPointer _ | BuildArray _
        | Build _ | BuildVariant _ | NegateValue _ | NotValue _ | BitNotValue _ | Arithmetic _ | Compare _ | ShortCircuit _
        | Convert _ | CastAddress _ | Offset _ | SliceFrom _ | SameBits _ | Wrap _ | CheckedCast _ | CallValue _ | IntoDyn _
        | FromDyn _ | BuildDyn _ | HasTable _ | CallTable _ | CallSlot _ | FromJoinSlot _ | Panic _ | DisplayPanic _ | Choose _
        | WhileLoop _ | ReturnValue _ | BreakLoop _ | ContinueLoop _ -> []

    e.Type :: inKind

/// Does something for an expression and for everything inside it. The functions of closures are not a part of it.
let rec visit (action: TypedExpr -> unit) (e: TypedExpr) =
    action e
    for part in partsOf e do visit action part

/// Whether an expression names memory, so that it can have an address.
let rec isPlace (e: TypedExpr) =
    match e.Kind with
    | Read _ | Follow _ | Temporary _ -> true
    | Part(inner, _) | PackElement(inner, _) | Contents(inner, _, _) | Constant inner -> isPlace inner
    | FromJoin inner -> isPlace inner && (match e.Type with JoinOf _ -> false | _ -> true)
    | Element({ Type = SliceOf _ }, _, _) -> true
    | Element(inner, _, _) -> isPlace inner
    | _ -> false

/// The `bits` type that has a place as its field, and the number of the field.
let rec fieldOfBits (layouts: Layouts) (place: TypedExpr) : (TypedExpr * TypeId * int) option =
    match place.Kind with
    | Constant inner -> fieldOfBits layouts inner
    | Part({ Type = NamedStruct id } as whole, i) when layouts.IsBits id.Id -> Some(whole, id, i)
    | _ -> None

/// Where a field of a `bits` type is in memory: the outermost value that contains it, its integer, and the lowest bit and
/// the number of bits in this integer.
let rec bitsOf (layouts: Layouts) (place: TypedExpr) : (TypedExpr * IntType * int * int) option =
    fieldOfBits layouts place
    |> Option.map (fun (whole, _, i) ->
        let bits = (layouts.Bits whole.Type).Value
        let first, count = List.item i bits.Positions

        match bitsOf layouts whole with
        | Some(outer, integer, start, _) -> outer, integer, start + first, count
        | None -> whole, bits.Integer, first, count)

/// The packed struct or the `bits` type because of which no pointer can refer to a place. In a packed struct, the address
/// can be one that is not aligned for the type.
let withoutAddress (layouts: Layouts) (place: TypedExpr) : TypeId option =
    /// The smallest `pack` around the place, and its struct. A pointer or a variable always has an aligned address.
    let rec smallest (e: TypedExpr) =
        match e.Kind with
        | Part({ Type = NamedStruct id } as inner, _) when layouts.Packs.ContainsKey id.Id ->
            let pack = layouts.Packs[id.Id]

            match smallest inner with
            | Some(other, _) as found when other <= pack -> found
            | _ -> Some(pack, id)
        | Part(inner, _) | PackElement(inner, _) | Contents(inner, _, _) | Constant inner | FromJoin inner
        | Element({ Type = ArrayOf _ } as inner, _, _) -> smallest inner
        | _ -> None

    match fieldOfBits layouts place, smallest place with
    | Some(_, id, _), _ -> Some id
    | _, Some(pack, id) when snd (sizeAndAlignment layouts place.Type) > pack -> Some id
    | _ -> None

/// Whether a place can be changed, and otherwise what keeps it from being changed.
type Permission =
    | CanBeChanged
    | FixedVariable of Variable
    | BehindConst of Type
    | ConstantPart of Type

let rec permission (e: TypedExpr) =
    match e.Kind with
    | Read v when v.CanChange -> CanBeChanged
    | Read v -> FixedVariable v
    | Constant inner -> ConstantPart inner.Type
    | Part(inner, _) | PackElement(inner, _) | Contents(inner, _, _) | FromJoin inner -> permission inner
    | Follow pointer ->
        match pointer.Type with
        | PointerTo(_, true) -> BehindConst pointer.Type
        | _ -> CanBeChanged
    | Element({ Type = SliceOf(_, isConst) } as slice, _, _) -> if isConst then BehindConst slice.Type else CanBeChanged
    | Element(inner, _, _) -> permission inner
    | _ -> CanBeChanged
