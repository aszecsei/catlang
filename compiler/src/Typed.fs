/// The checked program. Every type is known and every conversion is written out, so that code generation makes no decisions.
module CatLang.Typed

open System.Collections.Generic
open CatLang.Syntax

type IntType =
    | I8
    | I16
    | I32
    | I64
    | U8
    | U16
    | U32
    | U64
    | USize

type FloatType =
    | F32
    | F64

/// Identifies a declared struct or enum. Two types with the same name in different places are different types.
type TypeId = { Id: int; Name: string }

type Type =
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
    /// `const T`, for a part of a value that is fixed even if the value is not. An expression never has this type, because
    /// a copy can change again, and neither does the target of a `PointerTo` or a `SliceOf`, which have their own flag.
    | Const of Type
    /// The type of an expression that never finishes.
    | NeverType

let intTypes =
    [ "i8", I8
      "i16", I16
      "i32", I32
      "i64", I64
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
    | I64 | U64 | USize -> 64

let isSigned t =
    match t with
    | I8 | I16 | I32 | I64 -> true
    | U8 | U16 | U32 | U64 | USize -> false

let minValue t = if isSigned t then -(bigint.Pow(2I, bits t - 1)) else 0I
let maxValue t = bigint.Pow(2I, (if isSigned t then bits t - 1 else bits t)) - 1I

let rec typeName t =
    match t with
    | IntegerType t -> intName t
    | FloatingType F32 -> "f32"
    | FloatingType F64 -> "f64"
    | BoolType -> "bool"
    | CharType -> "char"
    | TupleOf types ->
        let names = types |> List.map typeName |> String.concat ", "
        $"({names})"
    | PointerTo(t, isConst) -> (if isConst then "*const " else "*") + typeName t
    | SliceOf(t, isConst) -> (if isConst then "[]const " else "[]") + typeName t
    | ArrayOf(t, length) -> $"[{length}]{typeName t}"
    | NamedStruct id | NamedEnum id -> id.Name
    | StringType -> "string"
    | UnitType -> "()"
    | NeverType -> "Never"
    | Const t -> "const " + typeName t

/// The type of a copy.
let withoutConst t =
    match t with
    | Const t -> t
    | _ -> t

type FieldLayout = { Name: string; Type: Type }

type VariantLayout =
    { Name: string
      Fields: FieldLayout list
      /// `Sword { sharpness: i32 }`, as opposed to `Bow(i32)`
      HasNames: bool }

/// What the declared types contain, by the id of the type. `load` is called for a type that is not known yet.
type Layouts(load: int -> unit) =
    let structs = Dictionary<int, FieldLayout list>()
    let enums = Dictionary<int, VariantLayout list>()

    let find (table: Dictionary<int, 'a>) id =
        if not (table.ContainsKey id) then load id
        table[id]

    member _.IsKnown id = structs.ContainsKey id || enums.ContainsKey id
    member _.SetStruct(id, fields) = structs[id] <- fields
    member _.SetEnum(id, variants) = enums[id] <- variants
    member _.Struct id : FieldLayout list = find structs id
    member _.Enum id : VariantLayout list = find enums id

type Variable =
    { Id: int
      Name: string
      Type: Type
      CanChange: bool
      IsGlobal: bool }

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
    /// A part of the contents of a variant. The value must hold that variant.
    | Contents of TypedExpr * variant: int * index: int
    | HoldsVariant of TypedExpr * int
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
    /// `T.wrap(x)`
    | Wrap of TypedExpr
    /// `x as! T`. It stops the program if the value does not fit, unless the code is unchecked.
    | CheckedCast of TypedExpr * isChecked: bool
    | CallFunction of int * TypedExpr list
    | Print of TypedExpr * toError: bool * endLine: bool
    | Panic of TypedExpr
    | Assert of condition: TypedExpr * message: TypedExpr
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
      Guard: TypedExpr option
      Body: TypedExpr }

and TypedStatement =
    | Declare of Variable * TypedExpr
    /// The target is a variable, or a part of one.
    | Store of target: TypedExpr * value: TypedExpr
    | Evaluate of TypedExpr
    /// Runs when control leaves the enclosing sequence.
    | Deferred of TypedStatement

type TypedFunction =
    { Id: int
      Name: string
      Parameters: Variable list
      Result: Type
      Body: TypedExpr }

type TypedGlobal = { Variable: Variable; Start: TypedExpr }

type TypedProgram =
    { Functions: TypedFunction list
      Globals: TypedGlobal list
      Layouts: Layouts
      Main: int }

/// Whether an expression names memory, so that it can have an address.
let rec isPlace (e: TypedExpr) =
    match e.Kind with
    | Read _ | Follow _ | Temporary _ -> true
    | Part(inner, _) | Contents(inner, _, _) | Constant inner -> isPlace inner
    | Element({ Type = SliceOf _ }, _, _) -> true
    | Element(inner, _, _) -> isPlace inner
    | _ -> false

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
    | Part(inner, _) | Contents(inner, _, _) -> permission inner
    | Follow pointer ->
        match pointer.Type with
        | PointerTo(_, true) -> BehindConst pointer.Type
        | _ -> CanBeChanged
    | Element({ Type = SliceOf(_, isConst) } as slice, _, _) -> if isConst then BehindConst slice.Type else CanBeChanged
    | Element(inner, _, _) -> permission inner
    | _ -> CanBeChanged
