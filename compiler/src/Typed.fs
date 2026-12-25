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
    | NamedStruct of TypeId
    | NamedEnum of TypeId
    | UnitType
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
    | NamedStruct id | NamedEnum id -> id.Name
    | StringType -> "string"
    | UnitType -> "()"
    | NeverType -> "Never"

type FieldLayout = { Name: string; Type: Type }

type VariantLayout =
    { Name: string
      Fields: FieldLayout list
      /// `Sword { sharpness: i32 }`, as opposed to `Bow(i32)`
      HasNames: bool }

/// What the declared types contain, by the id of the type.
type Layouts() =
    member val Structs = Dictionary<int, FieldLayout list>()
    member val Enums = Dictionary<int, VariantLayout list>()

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

/// The variable that a place such as `player.position.x` is a part of.
let rec rootOf (e: TypedExpr) =
    match e.Kind with
    | Read v -> Some v
    | Part(inner, _) | Contents(inner, _, _) -> rootOf inner
    | _ -> None
