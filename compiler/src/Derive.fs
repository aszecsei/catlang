/// Writes the implementations that a program does not write itself: the automatic ones, and the ones of built-in types,
/// tuples, arrays, and joins.
///
/// They are made for actual types, so none of them is generic.
module CatLang.Derive

open CatLang.Syntax
open CatLang.Typed

/// What the bodies refer to.
type Core =
    { Layouts: Layouts
      /// The id of a function of a built-in interface, such as `Display.display`.
      Member: string -> string -> int
      /// The id of a function in `core.cat`.
      Helper: string -> int
      Substitute: Map<int, Type> -> Type -> Type
      Ordering: Type
      Writer: Type
      Hasher: Type
      /// The default values that are written for the fields of a struct or a variant.
      Defaults: TypeId -> int -> TypedExpr option list
      /// Whether a type implements `Free`.
      IsFreed: Type -> bool
      NewId: unit -> int }

let private usize = IntegerType USize
/// These expressions are not in the program, so their position is negative, like the ones in `core.cat`.
let private at kind t = typed kind t -1
let private unit = at UnitValue UnitType
let private pointerTo (place: TypedExpr) = at (AddressOf place) (PointerTo(place.Type, true))
let private follow (pointer: TypedExpr) =
    match pointer.Type with
    | PointerTo(t, _) -> at (Follow pointer) t
    | _ -> pointer

/// The address of a value, which gets temporary storage if it has none of its own, or if it is in a packed struct or a `bits` type.
let private addressOf core (e: TypedExpr) =
    pointerTo (if isPlace e && (withoutAddress core.Layouts e).IsNone then e else at (Temporary e) e.Type)

/// A value of a `bits` type as its integer.
let private integerOf core (e: TypedExpr) = core.Layouts.Bits e.Type |> Option.map (fun bits -> at (SameBits e) (IntegerType bits.Integer))

let private sequence statements value = at (Sequence(statements, value)) value.Type
let private choose condition a b = at (Choose(condition, a, b)) (if a.Type = NeverType then b.Type else a.Type)

type private Contents =
    /// The parts of a tuple or a struct, with the names of the fields of a struct.
    | OfParts of (string option * TypedExpr) list
    /// The variants of an enum or a join: the name, whether the fields have names, and the fields.
    | OfVariants of (string option * bool * (string * TypedExpr) list) list
    /// All elements, as a slice.
    | OfElements of TypedExpr
    | OfSimple

let private wholeSlice (array: TypedExpr) isConst =
    match array.Type with
    | ArrayOf(t, _) -> at (TakeSlice(array, None, None, false, false)) (SliceOf(withoutConst t, isConst))
    | _ -> failwith "this is not an array"

let private contents (core: Core) (place: TypedExpr) =
    let part i t = at (Part(place, i)) (withoutConst t)

    match place.Type with
    | UnitType | NeverType -> OfParts []
    | TupleOf types -> OfParts(types |> List.mapi (fun i t -> None, part i t))
    | NamedStruct id -> OfParts(core.Layouts.Struct id |> List.mapi (fun i f -> Some f.Name, part i f.Type))
    | NamedEnum id ->
        core.Layouts.Enum id
        |> List.mapi (fun v layout ->
            Some layout.Name, layout.HasNames, layout.Fields |> List.mapi (fun i f -> f.Name, at (Contents(place, v, i)) (withoutConst f.Type)))
        |> OfVariants
    | JoinOf types -> types |> List.mapi (fun v t -> None, false, [ "", at (Contents(place, v, 0)) t ]) |> OfVariants
    | ArrayOf _ -> OfElements(wholeSlice place true)
    | _ -> OfSimple

/// Does something with the contents of the variant that a value holds, or uses `otherwise` if it carries nothing.
let private byVariant (place: TypedExpr) variants make (otherwise: TypedExpr) =
    let arms =
        variants
        |> List.indexed
        |> List.choose (fun (i, fields: 'a list) ->
            if fields.IsEmpty then None
            else Some { Test = Some(at (HoldsVariant(place, i)) BoolType); Bindings = []; Apart = []; Guard = None; Body = make fields })

    if arms.IsEmpty then otherwise
    else at (Select(arms @ [ { Test = None; Bindings = []; Apart = []; Guard = None; Body = otherwise } ])) otherwise.Type

let private fieldsOf variants = variants |> List.map (fun (_, _, fields) -> List.map snd fields)

/// The number of the variant that a value holds, in the type that the enum declares for it.
let private variantNumber core (e: TypedExpr) =
    at (VariantNumber e) (IntegerType(core.Layouts.Numbers e.Type |> Option.map fst |> Option.defaultValue I32))

let private equal core (a: TypedExpr) (b: TypedExpr) =
    let both a b = at (ShortCircuit(true, a, b)) BoolType
    let same (a: TypedExpr, b: TypedExpr) = at (CallFunction(core.Member "Equal" "equal", [ a.Type ], [ addressOf core a; addressOf core b ])) BoolType
    let all pairs = if List.isEmpty pairs then at (BoolValue true) BoolType else pairs |> List.map same |> List.reduce both

    match integerOf core a, integerOf core b with
    | Some a, Some b -> at (Compare(Equal, a, b)) BoolType
    | _ ->

    match contents core a, contents core b with
    | OfParts a, OfParts b -> all (List.zip (List.map snd a) (List.map snd b))
    | OfElements a, OfElements b -> same (a, b)
    | OfVariants x, OfVariants y ->
        let number e = variantNumber core e
        let pairs = List.map2 List.zip (fieldsOf x) (fieldsOf y)
        both (at (Compare(Equal, number a, number b)) BoolType) (byVariant a pairs all (all []))
    | _ -> failwith "this type is compared directly"

let private compare core (a: TypedExpr) (b: TypedExpr) =
    let order i = at (BuildVariant(i, [])) core.Ordering
    let compare (a: TypedExpr, b: TypedExpr) = at (CallFunction(core.Member "Comparable" "compare", [ a.Type ], [ addressOf core a; addressOf core b ])) core.Ordering

    /// The first part that differs decides.
    let rec all pairs =
        match pairs with
        | [] -> order 1
        | [ pair ] -> compare pair
        | pair :: rest ->
            let v = { Id = core.NewId(); Name = "order"; Type = core.Ordering; CanChange = false; IsGlobal = false }
            let read = at (Read v) v.Type
            sequence [ Declare(v, compare pair) ] (choose (at (HoldsVariant(read, 1)) BoolType) (all rest) read)

    match a.Type, contents core a, contents core b with
    | FloatingType _, _, _ ->
        let wide e = if e.Type = FloatingType F64 then e else at (Convert e) (FloatingType F64)
        at (CallFunction(core.Helper "compare_floats", [], [ wide a; wide b ])) core.Ordering
    | StringType, _, _ -> at (CallFunction(core.Helper "compare_strings", [], [ a; b ])) core.Ordering
    | _, OfParts a, OfParts b -> all (List.zip (List.map snd a) (List.map snd b))
    | _, OfVariants x, OfVariants y ->
        let v = { Id = core.NewId(); Name = "order"; Type = core.Ordering; CanChange = false; IsGlobal = false }
        let read = at (Read v) v.Type
        let number e = variantNumber core e
        let pairs = List.map2 List.zip (fieldsOf x) (fieldsOf y)
        sequence
            [ Declare(v, compare (number a, number b)) ]
            (choose (at (HoldsVariant(read, 1)) BoolType) (byVariant a pairs all (order 1)) read)
    | _ ->
        let test op = at (Compare(op, a, b)) BoolType
        choose (test Less) (order 0) (choose (test Greater) (order 2) (order 1))

let private hash core (self: TypedExpr) (hasher: TypedExpr) =
    let place = follow self

    let hash (part: TypedExpr) =
        Evaluate(at (CallFunction(core.Member "Hash" "hash", [ part.Type ], [ addressOf core part; hasher ])) UnitType)

    let all parts = sequence (List.map hash parts) unit

    match integerOf core place with
    | Some number -> all [ number ]
    | None ->

    match contents core place with
    | OfParts parts -> all (List.map snd parts)
    | OfElements slice -> all [ slice ]
    | OfVariants variants ->
        sequence [ hash (variantNumber core place) ] (byVariant place (fieldsOf variants) all unit)
    | OfSimple ->
        match place.Type with
        | StringType -> at (CallFunction(core.Helper "hash_string", [], [ place; hasher ])) UnitType
        | t -> at (CallFunction(core.Helper "hash_bytes", [ t ], [ self; hasher ])) UnitType

let private display core (self: TypedExpr) (out: TypedExpr) =
    let place = follow self
    let write text = Evaluate(at (CallFunction(core.Member "Writer" "write", [ core.Writer ], [ out; at (StringValue text) StringType ])) UnitType)

    let display (part: TypedExpr) =
        Evaluate(at (CallFunction(core.Member "Display" "display", [ part.Type ], [ addressOf core part; out ])) UnitType)

    /// The parts with commas between them.
    let list first (parts: (string option * TypedExpr) list) last =
        [ for i, (name, part) in List.indexed parts do
              let name = name |> Option.map (fun name -> name + ": ") |> Option.defaultValue ""
              let before = (if i = 0 then first else ", ") + name
              if before <> "" then write before
              display part
          if parts.IsEmpty then write (first + last) elif last <> "" then write last ]

    let helper name args = at (CallFunction(core.Helper name, [], args @ [ out ])) UnitType

    match contents core place, place.Type with
    | OfParts parts, NamedStruct id when parts.IsEmpty -> sequence [ write (Modules.shortName id.Name + " {}") ] unit
    | OfParts parts, NamedStruct id when core.Layouts.IsBits id.Id ->
        let bits = (core.Layouts.Bits place.Type).Value
        let named = bits.Positions |> List.sumBy (fun (first, count) -> snd (numbersIn false count) <<< first)
        let unnamed = maxValue bits.Integer - named
        let u64 = IntegerType U64

        let rest =
            if unnamed.IsZero then []
            else
                let number = at (Convert (integerOf core place).Value) u64
                [ Evaluate(helper "display_unnamed" [ at (Arithmetic(BitAnd, number, at (IntValue unnamed) u64, Wraps, false)) u64 ]) ]

        sequence (list (Modules.shortName id.Name + " { ") parts "" @ rest @ [ write " }" ]) unit
    | OfParts parts, NamedStruct id -> sequence (list (Modules.shortName id.Name + " { ") parts " }") unit
    | OfParts parts, _ -> sequence (list "(" parts ")") unit
    | OfElements slice, _ -> sequence [ display slice ] unit
    | OfVariants variants, _ ->
        let arm (name, hasNames, fields: (string * TypedExpr) list) =
            let statements =
                match name with
                // A join shows the value that it holds.
                | None -> [ display (snd fields.Head) ]
                | Some name when fields.IsEmpty -> [ write name ]
                | Some name when hasNames -> list (name + " { ") (fields |> List.map (fun (n, e) -> Some n, e)) " }"
                | Some name -> list (name + "(") (fields |> List.map (fun (_, e) -> None, e)) ")"

            sequence statements unit

        let arms =
            variants
            |> List.mapi (fun i variant ->
                { Test = Some(at (HoldsVariant(place, i)) BoolType); Bindings = []; Apart = []; Guard = None; Body = arm variant })

        at (Select(arms @ [ { Test = None; Bindings = []; Apart = []; Guard = None; Body = unit } ])) UnitType
    | OfSimple, IntegerType t ->
        let wide = IntegerType(if isSigned t then I64 else U64)
        helper (if isSigned t then "display_signed" else "display_unsigned") [ at (Wrap place) wide ]
    | OfSimple, FloatingType F32 -> helper "display_f32" [ place ]
    | OfSimple, FloatingType F64 -> helper "display_f64" [ place ]
    | OfSimple, CharType -> helper "display_char" [ place ]
    | OfSimple, StringType -> at (CallFunction(core.Member "Writer" "write", [ core.Writer ], [ out; place ])) UnitType
    | OfSimple, BoolType -> choose place (sequence [ write "true" ] unit) (sequence [ write "false" ] unit)
    | OfSimple, t -> failwith $"{typeName t} has no text"

let private defaultOf core t =
    let value t = at (CallFunction(core.Member "Default" "default", [ t ], [])) t

    let fields id variant (layout: FieldLayout list) =
        List.zip layout (core.Defaults id variant)
        |> List.mapi (fun i (f, written) -> i, written |> Option.defaultWith (fun () -> value (withoutConst f.Type)))

    match t with
    | UnitType | NeverType -> { unit with Type = t }
    | IntegerType _ -> at (IntValue 0I) t
    | FloatingType _ -> at (FloatValue "0.0") t
    | BoolType -> at (BoolValue false) t
    | StringType -> at (StringValue "") t
    | TupleOf types -> at (Build(types |> List.mapi (fun i t -> i, value (withoutConst t)))) t
    | NamedStruct id when core.Layouts.IsBits id.Id -> at (Build []) t
    | NamedStruct id -> at (Build(fields id 0 (core.Layouts.Struct id))) t
    | NamedEnum id -> at (BuildVariant(0, fields id 0 (core.Layouts.Enum id).Head.Fields)) t
    | ArrayOf(element, length) ->
        let element = withoutConst element
        let variable name t = { Id = core.NewId(); Name = name; Type = t; CanChange = true; IsGlobal = false }
        let array = variable "array" t
        let index = variable "i" usize
        let number n = at (IntValue n) usize
        let place = at (Element(at (Read array) t, at (Read index) usize, false)) element
        let body = sequence [ Store(place, value element) ] unit
        let loop = at (RangeLoop(core.NewId(), index, number 0I, number (bigint length), false, body)) UnitType
        sequence [ Declare(array, at Uninitialized t); Evaluate loop ] (at (Read array) t)
    | _ -> failwith $"{typeName t} has no default value"

/// Frees the last part first, because it can refer to an earlier one. The parts that do not implement `Free` are ignored.
let private free core (place: TypedExpr) =
    let free (part: TypedExpr) = Evaluate(at (CallFunction(core.Member "Free" "free", [ part.Type ], [ part ])) UnitType)
    let freed parts = parts |> List.filter (fun (part: TypedExpr) -> core.IsFreed part.Type) |> List.rev
    let all parts = sequence (List.map free parts) unit

    match place.Type, contents core place with
    | ArrayOf(element, length), _ ->
        let index = { Id = core.NewId(); Name = "i"; Type = usize; CanChange = true; IsGlobal = false }
        let number (n: int) = at (IntValue(bigint n)) usize
        let last = at (Arithmetic(Sub, number (length - 1), at (Read index) usize, Wraps, false)) usize
        let body = sequence [ free (at (Element(place, last, false)) (withoutConst element)) ] unit
        at (RangeLoop(core.NewId(), index, number 0, number length, false, body)) UnitType
    | _, OfParts parts -> all (parts |> List.map snd |> freed)
    | _, OfVariants variants -> byVariant place (fieldsOf variants |> List.map freed) all unit
    | t, _ -> failwith $"{typeName t} has nothing to free"

/// The function of an interface for a type. `signature` is its declaration in the interface, whose first type parameter
/// stands for the type.
let write (core: Core) interfaceName (signature: TypedFunction) (typeArgs: Type list) : TypedFunction =
    let args = List.zip signature.TypeParameters typeArgs |> Map.ofList
    let parameters = signature.Parameters |> List.map (fun p -> { p with Id = core.NewId(); Type = core.Substitute args p.Type })
    let result = core.Substitute args signature.Result
    let values = parameters |> List.map (fun p -> at (Read p) p.Type)
    let t = typeArgs.Head

    /// The same function for another type.
    let call other self =
        at (CallFunction(signature.Id, other :: typeArgs.Tail, self :: values.Tail)) result

    let body =
        match interfaceName, t with
        | "Equal", _ -> equal core (follow values[0]) (follow values[1])
        | "Comparable", _ -> compare core (follow values[0]) (follow values[1])
        | "Hash", _ -> hash core values[0] values[1]
        | "Display", _ -> display core values[0] values[1]
        | "Default", _ -> defaultOf core t
        // A join passes the call on to the type that it holds, like for any other interface.
        | "Free", t when not t.IsJoinOf -> free core values[0]
        | _, ArrayOf _ ->
            let isConst = (match values[0].Type with PointerTo(_, isConst) -> isConst | _ -> true)
            let slice = wholeSlice (follow values[0]) isConst
            call slice.Type (at (AddressOf(at (Temporary slice) slice.Type)) (PointerTo(slice.Type, isConst)))
        | _, JoinOf types ->
            let self = values[0]
            let place = follow self

            let arm i t =
                let part = at (Contents(place, i, 0)) t
                let part = (match self.Type with PointerTo(_, isConst) -> at (AddressOf part) (PointerTo(t, isConst)) | _ -> part)
                { Test = (if i = types.Length - 1 then None else Some(at (HoldsVariant(place, i)) BoolType))
                  Bindings = []
                  Apart = []
                  Guard = None
                  Body = call t part }

            at (Select(List.mapi arm types)) result
        | _ -> failwith $"{interfaceName} has no implementation for {typeName t}"

    { signature with TypeParameters = []; Parameters = parameters; Result = result; Body = Some body }

/// An entry in the table of a `dyn` type. It takes the address of a value of the type `t` without its type.
let throughTable (core: Core) (signature: TypedFunction) (typeArgs: Type list) : TypedFunction =
    let args = List.zip signature.TypeParameters typeArgs |> Map.ofList
    let variable name t = { Id = core.NewId(); Name = name; Type = t; CanChange = false; IsGlobal = false }
    let result = core.Substitute args signature.Result
    let address = variable "self" (PointerTo(UnitType, true))
    let rest = signature.Parameters.Tail |> List.map (fun p -> variable p.Name (core.Substitute args p.Type))
    let read v = at (Read v) v.Type

    let self =
        match core.Substitute args signature.Parameters.Head.Type with
        | PointerTo _ as t -> at (CastAddress(read address)) t
        | t -> at (Follow(at (CastAddress(read address)) (PointerTo(t, true)))) t

    { signature with
        TypeParameters = []
        Parameters = address :: rest
        Result = result
        Body = Some(at (CallFunction(signature.Id, typeArgs, self :: List.map read rest)) result) }
