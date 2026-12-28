/// The syntax tree, which follows docs/grammar.md.
module CatLang.Syntax

/// An offset into the source text.
type Pos = int

type Diagnostic = { Pos: Pos; Message: string }

type Name = { Text: string; Pos: Pos }

type UnaryOp =
    | Negate
    | Not
    | BitNot
    | Deref
    | AddressOf
    /// `const x`, whose value is computed during compilation.
    | Const

type BinaryOp =
    | Add
    | Sub
    | Mul
    | Div
    | Rem
    | WrapAdd
    | WrapSub
    | WrapMul
    | ShiftLeft
    | ShiftRight
    | BitAnd
    | BitXor
    | BitOr
    | Equal
    | NotEqual
    | Less
    | LessEqual
    | Greater
    | GreaterEqual
    | And
    | Or

type TypeExpr = { Kind: TypeKind; Pos: Pos }

and TypeKind =
    | PathType of Name list * TypeArg list
    | SelfType of Name list
    | PointerType of TypeExpr
    | ConstType of TypeExpr
    | DynType of TypeExpr
    | OptionType of TypeExpr
    | SliceType of TypeExpr
    | ArrayType of length: Expr * element: TypeExpr
    | TupleType of TypeExpr list
    | FunctionType of abi: string option * parameters: TypeExpr list * result: TypeExpr option
    | JoinType of TypeExpr list

/// `T`, or `Item = T` as a requirement on a member type.
and TypeArg = { Member: Name option; Type: TypeExpr }

and Expr = { Kind: ExprKind; Pos: Pos }

and ExprKind =
    | Int of bigint
    | Float of string
    | String of string
    | CString of string
    | Utf16String of string
    | FString of FStringPart list
    | Char of int
    | Bool of bool
    | Uninit
    | SelfValue
    | SelfTypeValue
    | Name of string
    /// `.North`
    | Variant of string
    /// `(x.f)(y)` has a tuple of one around `x.f`, so that it differs from `x.f(y)`.
    | Tuple of Expr list
    | Array of Expr list
    | Unary of UnaryOp * Expr
    | Binary of BinaryOp * Expr * Expr
    | Range of start: Expr option * stop: Expr option * inclusive: bool
    /// `x ?? y`
    | Fallback of Expr * Expr
    /// `x as T`, or `x as! T` if checked
    | Cast of Expr * TypeExpr * isChecked: bool
    | Access of Expr * Name
    | TupleAccess of Expr * int
    | TypeArgs of Expr * TypeArg list
    | StructValue of Expr * (Name * Expr option) list
    | Call of Expr * Expr list
    | Index of Expr * Expr
    /// `x?`
    | Propagate of Expr
    /// `x!`
    | Force of Expr
    | If of Condition * Block * Expr option
    | Match of Expr * Arm list
    | While of label: Name option * Condition * Block
    | For of label: Name option * byRef: bool * Binding * sequence: Expr * Block
    | BlockValue of Block
    | Unchecked of Block
    | Return of Expr option
    | Break of Name option
    | Continue of Name option
    | Closure of captures: Name list * parameters: (Binding * TypeExpr option) list * body: Expr
    /// `...` in a documentation sample
    | Elided

and FStringPart =
    | Text of string
    | Hole of Expr * format: string option

and Condition =
    | Test of Expr
    | LetTest of Pattern * Expr

/// A `match` arm. The pattern of `default` is `None`.
and Arm = { Pattern: Pattern option; Guard: Expr option; Body: Expr; Pos: Pos }

and Pattern = { Kind: PatternKind; Pos: Pos }

and PatternKind =
    | LiteralPattern of Expr
    /// Each end is a literal, or a name or a path that means a constant.
    | RangePattern of Pattern * Pattern * inclusive: bool
    | TuplePattern of Pattern list
    /// `.Bow(b)`
    | ShortVariantPattern of Name * Payload option
    /// `Weapon.Bow(b)` or `Enemy { health }`
    | PathPattern of Name list * Payload option
    | NamePattern of byRef: bool * Name * TypeExpr option
    /// A name without a `.` that refers to a global variable. The parser gives a `NamePattern`, and `Modules` replaces it.
    | ConstantPattern of Name
    | EitherPattern of Pattern list

and Payload =
    | Positional of Pattern list
    | Fields of (Name * Pattern option) list

and Binding =
    | NameBinding of Name
    | TupleBinding of Binding list
    | StructBinding of Name list * (Name * Binding option) list

and Block = { Statements: Statement list; Pos: Pos; End: Pos }

and Statement = { Kind: StatementKind; Pos: Pos }

and StatementKind =
    | Local of isVar: bool * Binding * TypeExpr option * Expr
    | LocalFunction of Annotation list * Function
    | Defer of onlyOnError: bool * Statement
    /// The operator is present for `a += b`.
    | Assign of Expr * BinaryOp option * Expr
    | ExprStatement of Expr

/// The conditions are the ones after `if:`. The checker allows only one.
/// `Options` are the arguments with a name, as in `pack: 1`.
and Annotation = { Name: Name; Args: string list; Options: (Name * string) list; Conditions: Expr list }

and TypeParam = { Name: Name; Requires: TypeExpr list }

and Parameter =
    | Ellipsis
    | SelfParameter of Name * TypeExpr option
    | Parameter of Name * isParams: bool * TypeExpr * defaultValue: Expr option

and Function =
    { Name: Name
      TypeParams: TypeParam list
      Parameters: Parameter list
      Result: TypeExpr option
      Body: Block option }

type Field =
    { Name: Name
      IsPrivate: bool
      IsEmbedded: bool
      Type: TypeExpr
      Default: Expr option }

/// `Number` is the expression after `=`.
type EnumVariant = { Name: Name; Payload: VariantPayload; Number: Expr option }

and VariantPayload =
    | NoPayload
    | TuplePayload of TypeExpr list
    | StructPayload of Field list

type Member =
    | FunctionMember of Annotation list * isPrivate: bool * Function
    | TypeMember of Name * requires: TypeExpr list * TypeExpr option

type Item =
    { Annotations: Annotation list
      IsPrivate: bool
      Declaration: Declaration
      Pos: Pos }

and Declaration =
    | Import of path: Name list * names: Name list option * isExported: bool
    | Module of Name * Item list
    | FunctionItem of Function
    | Struct of Name * TypeParam list * Field list * isOwned: bool
    /// `numbers` is the type after `:`.
    | Enum of Name * TypeParam list * numbers: TypeExpr option * EnumVariant list
    /// The expression of a field is its position after `at`.
    | Bits of Name * integer: TypeExpr * (Field * Expr) list
    | TypeAlias of Name * TypeParam list * TypeExpr
    | Interface of Name * TypeParam list * requires: TypeExpr list * Member list
    | Implement of TypeParam list * interfaceName: TypeExpr option * target: TypeExpr * ImplementBody
    | ExternUnion of Name * Field list
    | Extern of abi: string * Member list
    | Global of isVar: bool * Binding * TypeExpr option * Expr
    | ElidedItem

and ImplementBody =
    | Members of Member list
    | Automatic
    | Via of Name

/// The names that a binding declares. `_` is not one.
let rec boundNames binding : Name list =
    match binding with
    | NameBinding { Text = "_" } -> []
    | NameBinding name -> [ name ]
    | TupleBinding parts -> List.collect boundNames parts
    | StructBinding(_, fields) ->
        fields |> List.collect (fun (name, inner) -> inner |> Option.defaultValue (NameBinding name) |> boundNames)
