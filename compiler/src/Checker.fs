/// Finds the type of everything, and reports programs that break a rule.
///
/// The parser accepts the whole language. This stage reports a feature that it does not support yet with `unsupported`.
module CatLang.Checker

open System.Collections.Generic
open System.Text.RegularExpressions
open CatLang.Syntax
open CatLang.Symbols
open CatLang.Typed
open CatLang.Solver
open CatLang.Evaluate
open CatLang.Instances

type private Item = Syntax.Item

type Options =
    { CheckOverflow: bool
      IsRelease: bool
      /// How long the computation of one global variable can run.
      EvaluationSteps: int64 }

exception private Failed of Diagnostic
/// Something cannot be checked because of a mistake somewhere else.
exception private AlreadyReported

let private fail (pos: Pos) message : 'a = raise (Failed { Pos = pos; Message = message })
let private unsupported pos what : 'a = fail pos $"the compiler does not support {what} yet"

let private i32Type = IntegerType I32
let private f32Type = FloatingType F32

/// The names of `std` that the compiler provides itself for now.

// --- Rules for types ---

/// Whether the number of bits depends on the platform.
let private hasAddressSize t = (t = ISize || t = USize)

/// Whether every value of an integer type is also a value of the other one. `isize` and `usize` have at least 32 bits, and
/// a program must not depend on more.
let private integerFits from target =
    match from, target with
    | _ when from = target -> true
    | (U8 | U16 | U32), USize -> true
    | (I8 | I16 | I32 | U8 | U16), ISize -> true
    | USize, U64
    | ISize, I64 -> true
    | (ISize | USize), _
    | _, (ISize | USize) -> false
    | _ -> minValue from >= minValue target && maxValue from <= maxValue target

/// Whether every character is a value of an integer type.
let private holdsEveryChar t = maxValue t >= lastChar

/// Makes one requirement of several that name the same interface with the same type arguments.
let private joinBounds (bounds: Bound list) : Bound list =
    match bounds with
    | [] | [ _ ] -> bounds
    | _ ->
        bounds
        |> List.groupBy _.Interface
        |> List.map (fun (id, group) -> { Interface = id; Members = group |> List.collect _.Members |> List.distinct |> List.sortBy fst })

/// The meaning of a member type that a requirement states.
let private memberIn (bound: Bound) name (own: Type list) : Type option =
    bound.Members |> List.tryFind (fst >> (=) (name, own)) |> Option.map snd

/// The type inside the options and results that a value can convert to. A literal takes this type.
let rec private innermost t =
    match t with
    | Const t | Optional t | Outcome(t, _) -> innermost t
    | _ -> t

/// A type that a function or a closure converts to.
let private (|FunctionTarget|_|) t =
    match innermost t with
    | DynOf(FunctionBound(types, result), _)
    | CFunction(types, result) -> Some(types, result)
    | _ -> None

let private isNumber t =
    match t with
    | IntegerType _ | FloatingType _ -> true
    | _ -> false

let private numberConstants =
    dict
        [ "PI", "3.14159265358979323846"
          "TAU", "6.28318530717958647693"
          "INFINITY", "Infinity" ]

let private numberType name =
    match name, List.tryFind (fst >> (=) name) intTypes with
    | "f32", _ -> Some(FloatingType F32)
    | "f64", _ -> Some(FloatingType F64)
    | _, Some(_, t) -> Some(IntegerType t)
    | _ -> None

/// A constant that belongs to a type of number, such as `i32.MAX` or `f32.PI`.
let private numberConstant owner name =
    match numberType owner, name with
    | Some(IntegerType t), "MAX" -> Some(IntValue(maxValue t))
    | Some(IntegerType t), "MIN" -> Some(IntValue(minValue t))
    | Some(FloatingType t), ("MAX" | "MIN") ->
        let largest = if t = F32 then "3.40282346638528859812e38" else "1.79769313486231570815e308"
        Some(FloatValue(if name = "MAX" then largest else "-" + largest))
    | Some(FloatingType _), _ when numberConstants.ContainsKey name -> Some(FloatValue numberConstants[name])
    | _ -> None

/// Whether a type is a `dyn const`, or an option or a result with one.
let private isFixedDynamic t =
    match innermost t with
    | DynOf(_, true) -> true
    | _ -> false

/// Whether the value of an expression is the value of one of its parts, or the last value of a block.
let private hasBranches (e: Expr) =
    match e.Kind with
    | If(_, _, Some _) | Match _ | BlockValue _ | Unchecked _ | Fallback _ -> true
    | _ -> false

/// The type that a number takes if nothing else decides it, for an expression made only of literals.
let rec private literalType (e: Expr) : Type option =
    match e.Kind with
    | Int _ -> Some i32Type
    | Float _ -> Some f32Type
    | Unary((Negate | BitNot | UnaryOp.Const), inner) -> literalType inner
    | Binary((ShiftLeft | ShiftRight), a, _) -> literalType a
    | Binary((Add | Sub | Mul | Div | Rem | WrapAdd | WrapSub | WrapMul | BitAnd | BitOr | BitXor), a, b) ->
        match literalType a, literalType b with
        | Some a, Some b -> Some(if a = f32Type || b = f32Type then f32Type else i32Type)
        | _ -> None
    | _ -> None

let private operatorText op =
    match op with
    | Add -> "+"
    | Sub -> "-"
    | Mul -> "*"
    | Div -> "/"
    | Rem -> "%"
    | WrapAdd -> "+%"
    | WrapSub -> "-%"
    | WrapMul -> "*%"
    | ShiftLeft -> "<<"
    | ShiftRight -> ">>"
    | BitAnd -> "&"
    | BitXor -> "^"
    | BitOr -> "|"
    | Equal -> "=="
    | NotEqual -> "!="
    | Less -> "<"
    | LessEqual -> "<="
    | Greater -> ">"
    | GreaterEqual -> ">="
    | And -> "&&"
    | Or -> "||"

/// Whether an expression needs its context to have a type. It is `true` for the short form of a variant.
let rec private isShortVariant (e: Expr) =
    match e.Kind with
    | Variant _ -> true
    | Call(inner, _) | StructValue(inner, _) | Unary(UnaryOp.Const, inner) -> isShortVariant inner
    | _ -> false

/// The pattern in other forms, each with `_` in the place of one constant that is written without a `.`. The text is the
/// alternative with the constant, if this alternative matches only one value.
let rec private withoutOneConstant (p: Pattern) : (Name * string option * Pattern) list =
    let inOne wrap make inner = withoutOneConstant inner |> List.map (fun (name, text, inner) -> name, Option.bind wrap text, make inner)

    let inList (parts: Pattern list) make =
        parts |> List.mapi (fun i part -> inOne (fun _ -> None) (fun part -> make (List.updateAt i part parts)) part) |> List.concat

    let inPayload start payload make =
        match payload with
        | Some(Positional [ inner ]) ->
            let wrap text = match inner.Kind with EitherPattern _ -> None | _ -> Some $"{start}({text})"
            inOne wrap (fun inner -> make (Some(Positional [ inner ]))) inner
        | Some(Positional parts) -> inList parts (Positional >> Some >> make)
        | Some(Fields fields) ->
            fields
            |> List.mapi (fun i (name, inner) ->
                match inner with
                | Some inner -> inOne (fun _ -> None) (fun inner -> make (Some(Fields(List.updateAt i (name, Some inner) fields)))) inner
                | None -> [])
            |> List.concat
        | None -> []

    match p.Kind with
    | ConstantPattern name -> [ name, Some name.Text, { p with Kind = NamePattern(false, { Text = "_"; Pos = p.Pos }, None) } ]
    | TuplePattern parts -> inList parts (fun parts -> { p with Kind = TuplePattern parts })
    | EitherPattern parts ->
        parts
        |> List.mapi (fun i part -> inOne Some (fun part -> { p with Kind = EitherPattern(List.updateAt i part parts) }) part)
        |> List.concat
    | ShortVariantPattern(name, payload) ->
        inPayload $".{name.Text}" payload (fun payload -> { p with Kind = ShortVariantPattern(name, payload) })
    | PathPattern(path, payload) ->
        let start = path |> List.map _.Text |> String.concat "."
        inPayload start payload (fun payload -> { p with Kind = PathPattern(path, payload) })
    | LiteralPattern _ | RangePattern _ | NamePattern _ -> []

/// The constants in a pattern that are written without a `.`.
let rec private bareConstants (p: Pattern) : Name list =
    match p.Kind with
    | ConstantPattern name -> [ name ]
    | TuplePattern parts | EitherPattern parts -> List.collect bareConstants parts
    | ShortVariantPattern(_, payload) | PathPattern(_, payload) ->
        match payload with
        | Some(Positional parts) -> List.collect bareConstants parts
        | Some(Fields fields) -> fields |> List.choose snd |> List.collect bareConstants
        | None -> []
    | LiteralPattern _ | RangePattern _ | NamePattern _ -> []

/// The pattern with `_` in the place of some of its `bareConstants`.
let rec private withoutConstants (chosen: Set<Pos>) (p: Pattern) : Pattern =
    let inside = withoutConstants chosen

    let inPayload payload =
        match payload with
        | Positional parts -> Positional(List.map inside parts)
        | Fields fields -> Fields(fields |> List.map (fun (name, inner) -> name, Option.map inside inner))

    let kind =
        match p.Kind with
        | ConstantPattern name when chosen.Contains name.Pos -> NamePattern(false, { Text = "_"; Pos = p.Pos }, None)
        | TuplePattern parts -> TuplePattern(List.map inside parts)
        | EitherPattern parts -> EitherPattern(List.map inside parts)
        | ShortVariantPattern(name, payload) -> ShortVariantPattern(name, Option.map inPayload payload)
        | PathPattern(path, payload) -> PathPattern(path, Option.map inPayload payload)
        | ConstantPattern _ | LiteralPattern _ | RangePattern _ | NamePattern _ -> p.Kind

    { p with Kind = kind }

/// The names in an expression that can refer to a pack around it, in order, and whether each one is written as a type. In an
/// expression, a type parameter can also stand where a value can, as in `T.default()`. A name that the expression declares
/// itself is left out where it hides the one from outside.
let private outerNames (e: Expr) : (string * bool) list =
    let bind hidden (names: Name list) = names |> List.fold (fun all name -> Set.add name.Text all) hidden
    let bindPattern hidden p = Modules.namesIn p |> List.fold (fun all name -> Set.add name all) hidden

    // The types and the constants in here cannot depend on a variable, so they need no `hidden`.
    let rec inType (t: TypeExpr) =
        match t.Kind with
        | PathType parts ->
            [ for i, part in List.indexed parts do
                  if i = 0 then part.Part.Text, true
                  yield! List.collect inTypeArg part.Args ]
        | SelfType parts -> parts |> List.collect (fun part -> List.collect inTypeArg part.Args)
        | PointerType t | ConstType t | DynType t | OptionType t | SliceType t | ArrayType(_, t) | ExpansionType t -> inType t
        | TupleType types | JoinType types -> List.collect inType types
        | FunctionType(_, parameters, result) -> List.collect inType (parameters @ Option.toList result)

    and inTypeArg (arg: TypeArg) =
        (match arg.Member with Some part -> List.collect inTypeArg part.Args | None -> []) @ inType arg.Type

    let inTypes types = types |> Option.toList |> List.collect inType

    let rec inPattern (p: Pattern) =
        let inPayload payload =
            match payload with
            | None -> []
            | Some(Positional parts) -> List.collect inPattern parts
            | Some(Fields fields) -> fields |> List.choose snd |> List.collect inPattern

        match p.Kind with
        | NamePattern(_, _, t) -> inTypes t
        | TuplePattern parts | EitherPattern parts -> List.collect inPattern parts
        | ShortVariantPattern(_, payload) | PathPattern(_, payload) -> inPayload payload
        | LiteralPattern _ | RangePattern _ | ConstantPattern _ -> []

    let rec inExpr (hidden: Set<string>) (e: Expr) : (string * bool) list =
        let inside = inExpr hidden
        let maybe e = e |> Option.toList |> List.collect inside
        let value name = if hidden.Contains name then [] else [ name, false ]

        match e.Kind with
        // What `const` computes cannot depend on a pack.
        | Int _ | Float _ | String _ | CString _ | Utf16String _ | Char _ | Bool _ | Uninit | SelfValue | SelfTypeValue | Variant _
        | Break _ | Continue _ | Elided | Unary(UnaryOp.Const, _) -> []
        | Name name -> value name
        | FString parts -> parts |> List.collect (function Hole(e, _) -> inside e | Text _ -> [])
        | Tuple parts | Array parts -> List.collect inside parts
        | Unary(_, e) | Expansion e | Access(e, _) | TupleAccess(e, _) | Propagate e | Force e -> inside e
        | Cast(e, t, _) -> inside e @ inType t
        | TypeArgs(e, args) -> inside e @ List.collect inTypeArg args
        | Binary(_, a, b) | Fallback(a, b) | Index(a, b) -> inside a @ inside b
        | Range(start, stop, _) -> maybe start @ maybe stop
        | StructValue(owner, fields) ->
            inside owner @ (fields |> List.collect (fun (name, e) -> match e with Some e -> inside e | None -> value name.Text))
        | Call(f, args) -> List.collect inside (f :: args)
        | If(condition, block, otherwise) ->
            let names, hidden = inCondition hidden condition
            names @ inBlock hidden block @ maybe otherwise
        | While(_, condition, block) ->
            let names, hidden = inCondition hidden condition
            names @ inBlock hidden block
        | For(_, _, binding, sequence, block) -> inside sequence @ inBlock (bind hidden (boundNames binding)) block
        | Match(e, arms) ->
            inside e
            @ (arms |> List.collect (fun arm ->
                let hidden = arm.Pattern |> Option.fold bindPattern hidden
                (arm.Pattern |> Option.toList |> List.collect inPattern)
                @ (Option.toList arm.Guard @ [ arm.Body ] |> List.collect (inExpr hidden))))
        | BlockValue block | Unchecked block -> inBlock hidden block
        | Return e -> maybe e
        | Closure(_, parameters, body) ->
            (parameters |> List.collect (snd >> inTypes))
            @ inExpr (bind hidden (parameters |> List.collect (fst >> boundNames))) body

    and inCondition hidden condition =
        match condition with
        | Test e -> inExpr hidden e, hidden
        | LetTest(pattern, e) -> inPattern pattern @ inExpr hidden e, bindPattern hidden pattern

    and inBlock hidden (block: Block) =
        let rec inStatement hidden (statement: Statement) =
            match statement.Kind with
            // The starting value can still use another variable with the same name.
            | Local(_, binding, t, e) -> inTypes t @ inExpr hidden e, bind hidden (boundNames binding)
            | Assign(target, _, e) -> inExpr hidden target @ inExpr hidden e, hidden
            | ExprStatement e -> inExpr hidden e, hidden
            | Defer(_, inner) -> fst (inStatement hidden inner), hidden
            // It cannot use the variables around it, or an element of a pack.
            | LocalFunction _ -> [], hidden

        List.mapFold inStatement hidden block.Statements |> fst |> List.concat

    inExpr Set.empty e

/// The pack that an expansion in a list of types repeats.
let private packIn t = (match t with ExpansionOf(_, pack) -> Some pack | _ -> None)

let private hasExpansionInside t = t |> containsType _.IsExpansionOf

let private quantity count what = if count = 1 then $"1 {what}" else $"{count} {what}s"

/// Explains a mistake that is easy to make: a block that ends with a variant on a line of its own.
let private variantHint (name: Name) =
    if System.Char.IsUpper name.Text[0] then
        $". A line that starts with `.` continues the line before it. To end a block with a variant, write `return .{name.Text}`"
    else
        ""

// --- State ---

type private FunctionBody =
    | Written of Block
    /// `fn f(x: i32, a: i32 = 10)` also declares `fn f(x: i32) { f(x, 10) }`.
    | FillsIn of FunctionInfo * defaultValue: Expr
    /// A function of an interface that every implementation must declare.
    | Missing
    /// A function of `core.cat` that is written in C.
    | InRuntime
    /// A function in an `extern "C"` block.
    | InC

and private FunctionInfo =
    { Id: int
      Name: Name
      /// The type of the `implement` block that the function is in. In an interface, it is the type parameter `Self`.
      Owner: Type option
      IsMethod: bool
      /// The type parameters of the `implement` block and of the function.
      TypeParameters: Type list
      /// How many of them belong to the function itself. A call can state only those.
      OwnTypeParameters: int
      /// What the names of the type parameters mean in the body.
      TypeNames: Map<string, Type>
      Parameters: (Name * Type) list
      /// The functions of enclosing blocks.
      Locals: Map<string, LocalFunctions>
      /// Whether the last parameter has `params`.
      IsVariadic: bool
      /// Whether the last parameter is a value pack. Its type is a tuple that ends with an expansion.
      TakesPack: bool
      Body: FunctionBody
      /// Known from the start if it is written, and otherwise after the body has been checked.
      mutable Result: Type option
      mutable IsBeingInferred: bool
      /// The first call that was checked as if the function returned nothing, while its return type was inferred.
      mutable AssumedAt: Pos option
      /// Its mistakes have been reported already, while its return type was inferred.
      mutable HasMistakes: bool }

/// The functions with one name in a block.
and [<ReferenceEquality>] private LocalFunctions =
    { Declarations: Function list
      TypeParameters: Type list
      TypeNames: Map<string, Type>
      Self: Type option
      /// They can call each other, so this includes the functions themselves.
      mutable Visible: Map<string, LocalFunctions> }

/// The types of parameters as text. The type of a value pack is written without parentheses, unlike the one of a tuple.
let private parameterNames takesPack (types: Type list) =
    types
    |> List.mapi (fun i t ->
        match t with
        | TupleOf [ ExpansionOf _ as repeated ] when takesPack && i = types.Length - 1 -> typeName repeated
        | _ -> typeName t)
    |> String.concat ", "

/// The types of the arguments that belong to the value pack of a function.
let private packOf (info: FunctionInfo) =
    match List.tryLast info.Parameters with
    | Some(_, TupleOf types) when info.TakesPack -> PackOf types
    | _ -> failwith "this function has no value pack"

type private GlobalInfo =
    { Name: Name
      /// The hidden variable that holds the whole value, if this one is declared by a pattern.
      Whole: GlobalInfo option
      /// The pattern that divides the value, if this is a hidden variable.
      Binding: Binding option
      /// The starting values of the variables that the pattern declares, once its type is known.
      mutable Parts: Map<string, TypedExpr>
      Kind: GlobalKind
      Annotation: TypeExpr option
      Start: Expr
      /// Present once the starting value has been checked.
      mutable Result: TypedGlobal option
      mutable IsBeingInferred: bool }

/// A place that gives type arguments to a type or an alias, which can have requirements for them.
type private TypeUse =
    { Pos: Pos
      Name: string
      Declared: Type list
      Args: Type list
      /// For a member type, what `Self` and the type parameters of its interface mean.
      Owner: Map<int, Type> option
      /// The type parameters among them whose meaning is not known here.
      Unknown: Set<int>
      /// Whether the arguments meet the requirements in any case.
      IsGuaranteed: bool
      /// The alias that the program wrote here, if its meaning contains this use.
      Alias: string option }

type private DeclaredType =
    | StructDeclaration of TypeId * TypeParam list * Field list
    | EnumDeclaration of TypeId * TypeParam list * EnumVariant list

/// An `implement` block. Its target is found when it is first needed.
[<ReferenceEquality>]
type private ImplementBlock =
    { TypeParams: TypeParam list
      Target: TypeExpr
      mutable Known: (Type * Type list * Map<string, Type>) option
      mutable Declared: (Type list * Map<string, Type>) option }

/// A member type in the declaration of an interface.
type private MemberDeclaration =
    { Name: Name
      TypeParameters: Type list
      /// What the names of all type parameters mean here.
      TypeNames: Map<string, Type>
      /// What the member type must implement.
      Requires: TypeExpr list }

/// A member type as an implementation states it.
type private MemberStatement = { Name: Name; TypeParams: TypeParam list; Meaning: TypeExpr }

[<ReferenceEquality>]
type private InterfaceInfo =
    { /// Its arguments are the type parameters.
      Id: TypeId
      Name: Name
      /// The type parameter that stands for the type that implements the interface.
      Self: Type
      TypeNames: Map<string, Type>
      /// The interfaces that a type must implement as well.
      Requires: TypeExpr list
      Members: MemberDeclaration list
      Functions: Function list }

/// Whether an interface has a member type with this name.
let private declares (name: Name) (i: InterfaceInfo) = i.Members |> List.exists (fun m -> m.Name.Text = name.Text)

/// `implement Interface for T`
[<ReferenceEquality>]
type private Implementation =
    { Block: ImplementBlock
      Interface: TypeExpr
      Body: ImplementBody
      mutable Bound: Bound option
      /// Its functions, by the id of the function of the interface.
      mutable Functions: Map<int, FunctionInfo> option }

/// Why a type implements an interface.
type private Reason =
    /// The map gives the type arguments of the `implement` block.
    | Declared of Implementation * Map<int, Type>
    /// A type parameter requires it.
    | IsRequired
    /// The compiler writes the implementation.
    | IsBuiltIn
    /// The type is a formatted literal, which this function writes.
    | IsFormatted of int
    /// It is a function type, and the type is the one of a function.
    | IsCallable
    /// The type is a `dyn` of the interface itself.
    | IsDynamic

/// What an automatic implementation of `Free` does with a field.
type private Freeing =
    /// Its type implements `Free`.
    | IsFreed
    /// It may contain something that has to be freed, but its type does not implement `Free`.
    | MayNeedFree
    | IsIgnored

/// An interface that a type implements.
type private Match =
    { /// The type arguments of the interface.
      Args: Type list
      /// Stand-ins for the type parameters of the `implement` block that the type does not decide. `Args` contains them.
      Open: Type list
      /// A member type by its name, for its own type arguments.
      Member: string -> Type list -> Type option
      Reason: Reason }

/// The type of a closure, or of a function that is used as a value.
type private Callable =
    { Function: int
      /// The type parameters that the types below can contain.
      TypeParameters: int list
      Parameters: Type list
      Result: Type
      /// The type arguments of the function.
      TypeArgs: Type list
      /// Whether the function gets the value itself, which holds the captures of a closure.
      TakesSelf: bool }

/// Where a function is declared.
type private Place =
    | TopLevel
    | InBlock of ImplementBlock
    | InImplementation of Implementation
    | InInterface of InterfaceInfo
    | InFunction of LocalFunctions

/// A way for control to leave a function with a value.
type private Returned =
    | Value of Type * Pos
    /// `x?`, where `x` is an option
    | NoValue of Pos
    /// `x?`, where `x` is a result with this type of error
    | Failure of Type * Pos

/// A function that a call could mean.
type private Candidate =
    { Info: FunctionInfo
      /// The arguments that are known already, such as the value before the dot.
      Given: TypedExpr list
      /// Type parameters that are known already.
      Bound: Map<int, Type>
      /// Type parameters of an `implement` block that `Bound` contains, and that the arguments decide.
      Open: Type list
      /// The packs that have no elements in this call.
      Empty: Type list }

/// A candidate for the arguments of one call.
type private Form =
    { Candidate: Candidate
      /// The types of the parameters that the written arguments belong to.
      Wanted: Type list
      /// How many arguments become the elements of the slice of a `params` parameter.
      Packed: int option
      /// How many arguments belong to a value pack.
      InPack: int option }

type private Loop = { Id: LoopId; Label: string option }

/// What the code around an expression means for it.
type private Scope =
    { Variables: Map<string, Variable>
      /// The closure that the code is in.
      Closure: Captures option
      Functions: Map<string, LocalFunctions>
      Loops: Loop list
      Unchecked: bool
      /// What the code is in, if `return`, `break`, `continue`, and `?` cannot leave it.
      Closed: string option }

/// The variables that a closure captures, which are found while its body is checked.
and private Captures =
    { Outside: Scope
      ByReference: string list
      /// The name, the variable inside the closure, and its starting value outside.
      Captured: ResizeArray<string * Variable * TypedExpr> }

/// An expansion that is being checked. In it, the name of a pack stands for one element.
type private Expanding =
    { /// Which element, if the elements are known. In a definition, the first one stands for all of them.
      Index: int
      /// The closure that contains the whole expansion.
      Within: Captures option
      /// The packs that it mentions so far, with their names: which pack decides the number of elements, and the elements.
      Mentioned: ResizeArray<string * int option * Type list>
      /// Whether this is the requirement of a pack instead, which can contain expansions.
      IsRequirement: bool }

/// The expansion mentions a pack without elements.
exception private NoElements

/// A branch of an expression, or an element of an array.
type private Part =
    | Settled of TypedExpr
    /// The expression depends on the types of the other parts. The function finishes the part with a check of the expression.
    | Waiting of Scope * Expr * ((unit -> TypedExpr) -> TypedExpr)

/// The value of some sequences is also the value of the function. Their `errdefer` statements depend on that value.
let rec private markFunctionValue (e: TypedExpr) : TypedExpr =
    match e.Kind with
    | Sequence(statements, value) ->
        let statements =
            statements
            |> List.map (function
                | Deferred(s, OnFailure) -> Deferred(s, OnFailureOrValue)
                | s -> s)

        { e with Kind = Sequence(statements, markFunctionValue value) }
    | Choose(condition, a, b) -> { e with Kind = Choose(condition, markFunctionValue a, markFunctionValue b) }
    | Select arms -> { e with Kind = Select(arms |> List.map (fun arm -> { arm with Body = markFunctionValue arm.Body })) }
    | _ -> e

type private Checker(coreItems: Item list, program: Modules.Program, options: Options, lineOf: Pos -> Pos -> string, warnings: ResizeArray<Diagnostic>) as this =
    let errors = ResizeArray<Diagnostic>()
    let symbols = program.Symbols
    /// The symbols of local variables and of type parameters, by their ids.
    let localSymbols = Dictionary<int, Symbol>()
    /// The member types that implementations state, each with the start of its `implement` block.
    let statedMembers = ResizeArray<Pos * Name>()
    let functions = Dictionary<string, ResizeArray<Function>>()
    /// Every function of an `implement` block, by its name.
    let methods = Dictionary<string, ResizeArray<ImplementBlock * Function>>()
    /// The parameters of a function are resolved when it is first needed: they can contain an array, whose length can
    /// need other functions. A function with default values has several entries.
    let signatures = Dictionary<Function, FunctionInfo list>(HashIdentity.Reference)
    let unfinishedSignatures = HashSet<Function>(HashIdentity.Reference)
    let infos = Dictionary<int, FunctionInfo>()
    let checkedFunctions = Dictionary<int, TypedFunction option>()
    let globals = Dictionary<string, GlobalInfo>()
    /// The hidden global variables for a `const` expression, by its operand. The code around it can be checked several times,
    /// and can expect different types.
    let constants = Dictionary<Expr, ResizeArray<(Type option * bool) * TypedGlobal>>(HashIdentity.Reference)
    /// The same variables by their ids, with the operands.
    let constantsById = Dictionary<int, Expr * TypedGlobal>()
    /// The variables for the `const` expressions in default values of fields. A default value is checked again for each type that
    /// uses it, but these stay the same for all type arguments.
    let constantsInDefaults = Dictionary<Expr, TypedGlobal>(HashIdentity.Reference)
    /// The default values of fields.
    let checkedDefaults = ResizeArray<TypedExpr>()
    let types = Dictionary<string, DeclaredType>()
    /// The type parameters of an alias, and its meaning.
    let aliases = Dictionary<string, TypeParam list * Type list * TypeExpr>()
    let unfinishedAliases = HashSet<string>()
    let interfaces = Dictionary<string, InterfaceInfo>()
    let interfacesById = Dictionary<int, InterfaceInfo>()
    /// The interfaces that declare a function or a member type, by its name.
    let interfacesWith = Dictionary<string, ResizeArray<InterfaceInfo>>()
    /// The interface that a function belongs to, by the id of the function.
    let interfaceOf = Dictionary<int, InterfaceInfo>()
    /// By the id of the interface.
    let implementations = Dictionary<int, ResizeArray<Implementation>>()
    /// The member types that implementations state, with their type parameters and their meanings. Each one is resolved when it
    /// is first needed, because it can mention others of the same implementation.
    let memberTypes = Dictionary<TypeExpr, Type list * Type>(HashIdentity.Reference)
    /// The type parameters of these member types, and the names that their meanings can use.
    let memberParameters = Dictionary<TypeExpr, Type list * Map<string, Type>>(HashIdentity.Reference)
    /// What interfaces require of their member types, by the id of the interface and the name.
    let memberRequirements = Dictionary<struct (int * string), Bound list>()
    let unfinishedMemberRequirements = HashSet<struct (int * string)>()
    /// What `AnyArguments` made.
    let anyArguments = Dictionary<struct (Type * TypeId * string), Type list>()
    /// How many member types are being replaced, because each one leads to the next, and how many there were since the first.
    let mutable replacing = 0
    let mutable replaced = 0
    /// Whether the first one has reached a limit.
    let mutable hasNoEnd = false
    let unfinishedMemberTypes = HashSet<TypeExpr>(HashIdentity.Reference)
    /// The searches for an implementation that are going on: the block, the interface with its arguments if they decide
    /// something, and the type or the type arguments of the block. One of them can depend on itself.
    let searches = HashSet<ImplementBlock * TypeId option * Type list>()
    /// Whether the searches that are going on have reached a limit. All of them fail then.
    let mutable isEndless = false
    /// What each type parameter must implement.
    let requirements = Dictionary<int, Lazy<Bound list>>()
    let unfinishedRequirements = HashSet<int>()
    /// The type joins and interfaces whose member types are being checked.
    let unfinishedJoins = HashSet<struct (Type * TypeId)>()
    /// What each interface requires, by its id.
    let requiredInterfaces = Dictionary<int, Bound list>()
    let unfinishedInterfaces = HashSet<int>()
    /// The finished results of `RequiredOf`.
    let requiredOf = Dictionary<Type, Bound list>()
    /// The types with type arguments that are written before all declarations are known.
    let uses = ResizeArray<TypeUse>()
    /// The types that are written while their contents can still depend on an unfinished declaration.
    let unmeasured = Queue<Pos * Type>()
    /// The place that uses an alias whose meaning is being resolved, and the name of the alias.
    let mutable usedAlias: (Pos * string) option = None
    /// The type parameters of the alias whose declaration is being checked. They can still stand for any type.
    let mutable aliasParameters: Set<int> = Set.empty
    let mutable knowsImplementations = false
    let callables = Dictionary<int, Callable>()
    /// The types of closures, functions, and formatted literals, by what they are made from.
    let madeTypes = Dictionary<obj * Type list * string list, int>()
    /// The functions that write formatted literals, by the id of the type.
    let formatted = Dictionary<int, int>()
    /// The variables that hold a pointer to a variable outside the closure.
    let references = HashSet<int>()
    /// The variables that are copies inside a closure.
    let captures = HashSet<int>()
    /// Arguments that were checked to find type arguments, so that they are not checked again.
    let known = Dictionary<Expr, Scope * TypedExpr>(HashIdentity.Reference)
    /// The functions of `core.cat`, which do not need a body.
    let coreFunctions = HashSet<Function>(HashIdentity.Reference)
    let typePositions = Dictionary<string, Pos>()
    let layouts = Layouts((fun id -> this.LoadLayout id), (fun args t -> this.Substitute args t))
    /// What enums declare as the type of their numbers, by the id of the enum.
    let numberTypes = Dictionary<int, TypeExpr>()
    /// What `bits` types declare as their integer and as the positions of their fields, by the id of the type.
    let bitsDeclarations = Dictionary<int, TypeExpr * Expr list>()
    let unfinishedLayouts = HashSet<int>()
    /// The owned structs that the pattern being checked takes apart.
    let apart = ResizeArray<TypedExpr>()
    /// The same for a declaration, by the id of the hidden variable with the whole value.
    let takenApart = Dictionary<int, TypedExpr list>()

    /// The type parameters that accept owned types.
    let maybeOwned = HashSet<int>()
    /// What `StandIn` made, by the type parameter.
    let standIns = Dictionary<int, Type>()

    /// Whether values of a type are owned, so that they are moved and never copied.
    let rec isOwned t =
        match t with
        | Const t -> isOwned t
        | TupleOf types -> List.exists isOwned types
        | NamedStruct id -> layouts.Owned.Contains id.Id
        | NamedEnum id -> (id.Id = optionId || id.Id = resultId) && List.exists isOwned id.Args
        | ExpansionOf(t, _) -> isOwned t
        | _ -> false

    /// The fields that are marked with `embed`, by the id of the struct.
    let embedded = Dictionary<int, int list>()
    /// The default values of fields, by the id of the struct, or of the enum and the number of the variant.
    let fieldDefaults = Dictionary<int * int, Expr option list>()
    /// The private fields, by the id of the struct and the number of the field.
    let privateFields = HashSet<int * int>()
    /// The names of private functions, with their positions.
    let hiddenFunctions = HashSet<Name>()
    /// The functions that are declared with `extern "C"`.
    let cFunctions = HashSet<Function>(HashIdentity.Reference)
    /// The names of C functions that take any number of arguments.
    let variadicFunctions = HashSet<Name>()
    /// The number of the `extern` block of a C function.
    let blockOf = Dictionary<Name, int>()
    /// The structs with `@layout(c)`, and unions.
    let cStructs = HashSet<int>()
    /// Every `@link`, with the number of its `extern` block.
    let links = ResizeArray<int * Annotation>()
    /// The names of the functions with `@test`, `@setup`, and `@teardown`, with the annotation.
    let tested = ResizeArray<string * Name>()
    /// The functions with `@inline` or `@noinline`.
    let mutable annotatedInline = Map.empty<Name, bool>
    /// The functions with `@shared`, and the ones inside them.
    let mutable annotatedShared = Set.empty<Name>
    /// The names in `@section`.
    let mutable annotatedSections = Map.empty<Name, string>
    /// Whether the body that is being checked belongs to one of them.
    let mutable isSharedBody = false
    let moduleAt = program.Scopes.ModuleAt
    let mutable nextId = 0

    // The function whose body is being checked.
    let mutable expectedResult: Type option = None
    let mutable selfType: Type option = None
    /// The local variables around a type or a `const` expression. The length of an array cannot use them.
    let mutable surrounding: Map<string, Variable> = Map.empty
    /// The names around a `const` expression that depend on a type parameter, so that it cannot use them.
    let mutable dependent: Set<string> = Set.empty
    /// The type parameters that are in scope.
    let mutable typeNames: Map<string, Type> = Map.empty
    /// The type parameters of the function whose body is being checked.
    let mutable enclosing: Type list = []
    /// The expansion that is being checked.
    let mutable expansion: Expanding option = None
    /// The type parameters of packs, by the id of the pack that decides the number of elements. All packs of one entry always
    /// have the same number of elements.
    let packs = Dictionary<int, ResizeArray<Type>>()
    /// The type parameters that stand for single elements of a pack in a call.
    let packElements = HashSet<int>()
    /// The variables that are value packs.
    let valuePacks = HashSet<int>()
    /// The expansions that a call passes to a value pack.
    let packArguments = HashSet<Expr>(HashIdentity.Reference)
    /// The arguments that stand for one element of an expansion, with its number and the pack that repeats it further, if any.
    let elementArguments = Dictionary<Expr, int * int option>(HashIdentity.Reference)
    let returnTypes = ResizeArray<Returned>()
    /// The functions whose return types are being inferred. The last one comes first.
    let inferring = Stack<FunctionInfo>()

    /// Replaces type parameters. A member type of a type that becomes known is replaced as well.
    let substitute args t = substitute (fun t id name own -> this.MemberType t id name own) args t
    let substituteBound args bound = substituteBound (fun t id name own -> this.MemberType t id name own) args bound

    /// Whether a value converts without being asked to, because nothing can be lost.
    let rec convertsTo from target =
        match from, withoutConst target with
        | from, target when from = target -> true
        | NeverType, _ -> true
        | IntegerType a, IntegerType b -> integerFits a b
        | IntegerType a, FloatingType F32 -> not (hasAddressSize a) && bits a <= 16
        | IntegerType a, FloatingType F64 -> not (hasAddressSize a) && bits a <= 32
        | FloatingType F32, FloatingType F64 -> true
        // Giving up the right to change something is always possible.
        | PointerTo(a, _), PointerTo(b, true) -> a = b
        | SliceOf(a, _), SliceOf(b, true) -> a = b
        | PointerTo(t, isFixed), DynOf(bound, isConst) ->
            (isConst || not isFixed) && this.Meets bound t && not (isOwned t && this.TakesValue t bound)
        | DynOf(a, _), DynOf(b, true) -> a = b
        // A C function pointer is only an address, so there is no place for captures.
        | NamedStruct id, CFunction(parameters, result) when callables.ContainsKey id.Id ->
            (layouts.Struct id).IsEmpty && this.SignatureOf from = Some(parameters, result)
        | from, JoinOf types -> membersOf from |> List.forall (fun t -> List.contains t types)
        | Outcome(a, error), Outcome(b, (JoinOf _ as target)) when a = b && convertsTo error target -> true
        | Optional(PointerTo(a, _)), Optional(PointerTo(b, true))
        | Optional(SliceOf(a, _)), Optional(SliceOf(b, true)) when a = b -> true
        // A value becomes the contents of `.Some` or `.Ok`.
        | from, Optional t
        | from, Outcome(t, _) -> convertsTo from t
        | _ -> false

    /// Whether an argument or a starting value of a type converts. Only there does a value become a `dyn const`, which
    /// refers to a copy of it.
    let startsAs from target =
        convertsTo from target
        || (match innermost target with
            | DynOf(bound, true) -> this.Meets bound from
            | _ -> false)

    let commonType a b =
        if convertsTo a b then Some b
        elif convertsTo b a then Some a
        else None

    /// The type that all of these convert to, if it is one of them.
    let commonOf types =
        (Some NeverType, types) ||> List.fold (fun common t -> common |> Option.bind (fun common -> commonType common t))

    /// What the solver needs to know about the program.
    let facts: Facts =
        { Substitute = substitute
          SubstituteBound = substituteBound
          RequiredOf = fun t -> this.RequiredOf t
          StatedFor = fun t -> this.StatedFor t
          Meets = fun bound t -> this.Meets bound t
          SignatureOf = fun t -> this.SignatureOf t
          ImplementationOf =
            fun wanted t ->
                match this.Find wanted t |> this.MostSpecific with
                | [ m ] -> Some { Args = m.Args; Member = m.Member }
                | _ -> None
          OnlyImplementation =
            fun id t ->
                match this.Matches id t |> this.MostSpecific with
                | [ m ] when m.Open.IsEmpty -> Some { Args = m.Args; Member = m.Member }
                | _ -> None
          CommonType = commonType
          Elements =
            fun isNeeded pack like ->
                let members = packs[pack] |> Seq.filter (fun p -> match p with Parameter(id, _) -> isNeeded (wholePack id) | _ -> false)
                let all = ref Map.empty
                let elements = this.NewElements all (List.ofSeq members) like
                all.Value, elements |> List.map (function Parameter(id, _) -> id | _ -> failwith "this is not a type parameter") }

    let newId () =
        nextId <- nextId + 1
        nextId

    let report mistake =
        match mistake with
        | Failed d when not (errors.Contains d) -> errors.Add d
        | _ -> ()

    let warn pos message =
        let warning = { Pos = pos; Message = message }
        if pos >= 0 && not (warnings.Contains warning) then warnings.Add warning

    /// Whether an expression is the cursor, or a member at the cursor.
    let isCursor (e: Expr) =
        match e.Kind with
        | Name name -> symbols.IsCursor name
        | Access(_, name) -> symbols.IsCursor name.Text
        | _ -> false

    /// Tries something that can fail, without reporting why.
    let succeeds attempt =
        let count = errors.Count
        let warningCount = warnings.Count

        try
            try
                attempt () && errors.Count = count
            with Failed _ | AlreadyReported ->
                false
        finally
            errors.RemoveRange(count, errors.Count - count)
            warnings.RemoveRange(warningCount, warnings.Count - warningCount)

    /// The checked expression, or nothing if it has a mistake, which is not reported.
    let withoutMistakes (check: unit -> TypedExpr) =
        let count = errors.Count
        let warningCount = warnings.Count
        let value = try Some(check ()) with Failed _ | AlreadyReported -> None

        if value.IsSome && errors.Count = count then
            value
        else
            errors.RemoveRange(count, errors.Count - count)
            warnings.RemoveRange(warningCount, warnings.Count - warningCount)
            None

    /// Does something while other type parameters and another `Self` are in scope.
    let withTypeNames names self (action: unit -> 'a) : 'a =
        let outerNames, outerSelf, outerExpansion = typeNames, selfType, expansion
        typeNames <- names
        selfType <- self
        expansion <- None

        try
            action ()
        finally
            typeNames <- outerNames
            selfType <- outerSelf
            expansion <- outerExpansion

    let unitAt pos = typed UnitValue UnitType pos

    let newVariable (name: Name) t canChange : Variable =
        { Id = newId (); Name = name.Text; Type = t; CanChange = canChange; IsGlobal = false }

    let describe t = lazy (if t = NeverType then "" else typeName t)

    /// A variable that the program declares, and not the compiler.
    let declareVariable kind (name: Name) t canChange : Variable =
        let v = newVariable name t canChange
        let symbol = { symbol kind name with Type = describe t; CanChange = canChange }
        localSymbols[v.Id] <- symbol
        if name.Text <> "_" then symbols.Use name.Pos symbol
        v

    /// Makes a value pack of a variable, whose type is a tuple that ends with an expansion.
    let declareValuePack (name: Name) (v: Variable) =
        valuePacks.Add v.Id |> ignore

        match v.Type with
        | TupleOf [ ExpansionOf _ as repeated ] ->
            localSymbols[v.Id] <- { localSymbols[v.Id] with Type = lazy (typeName repeated) }
            if name.Text <> "_" then symbols.Use name.Pos localSymbols[v.Id]
        | _ -> ()

    let useLocal pos id =
        match localSymbols.TryGetValue id with
        | true, symbol -> symbols.Use pos symbol
        | _ -> ()

    let functionSymbol (info: FunctionInfo) =
        let result = lazy (match info.Result with Some t -> (describe t).Value | None -> "")
        let kind = if info.IsMethod then MethodSymbol else FunctionSymbol
        let name = { info.Name with Text = Modules.shortName info.Name.Text }
        { symbol kind name with Type = result; IsGlobal = true }

    let useFunction pos info = symbols.Use pos (functionSymbol info)

    /// The called functions of interfaces, with their type arguments. The first one is the type that implements the interface.
    let interfaceCalls = Dictionary<Pos, int * Type list>()

    let useInterface pos id typeArgs =
        if symbols.FindsUses then
            if interfaceOf.ContainsKey id then interfaceCalls[symbols.Moved pos] <- (id, typeArgs)
            else interfaceCalls.Remove(symbols.Moved pos) |> ignore

    /// The functions that something calls without their names, by its place and its kind. An expression can be checked several
    /// times, and the last time counts.
    let hiddenCalls = Dictionary<Pos * string, bool * (int * Type list) list>()

    /// Remembers the functions that something calls without their names. `isBefore` is for what is written before the position,
    /// such as an operator before its right operand.
    let useHidden pos kind isBefore (calls: TypedExpr list) =
        if symbols.FindsUses && pos >= 0 then
            let called = calls |> List.choose (fun call -> match call.Kind with CallFunction(id, typeArgs, _) -> Some(id, typeArgs) | _ -> None)
            hiddenCalls[(pos, kind)] <- (isBefore, called)

    /// Remembers which function the name at a position means, if the expression calls one.
    let useCalled pos (e: TypedExpr) =
        match e.Kind with
        | CallFunction(id, typeArgs, _) ->
            useFunction pos infos[id]
            useInterface pos id typeArgs
        | _ -> ()

        e

    /// The functions that a name could mean. The call decides, but if it has a mistake, one of them is better than nothing.
    let useCandidates pos (candidates: Candidate list) =
        candidates |> List.tryHead |> Option.iter (fun c -> useFunction pos c.Info)
        symbols.UseCandidates pos (candidates |> List.map (fun c -> functionSymbol c.Info))
        candidates

    /// `variant` is the number of the variant that the field belongs to, if it is not one of a struct.
    let fieldSymbol (id: TypeId) (variant: int option) index t =
        let fields =
            match types.TryGetValue id.Name, variant with
            | (true, StructDeclaration(_, _, fields)), None -> fields
            | (true, EnumDeclaration(_, _, variants)), Some i ->
                match variants[i].Payload with
                | StructPayload fields -> fields
                | _ -> []
            | _ -> []

        fields |> List.tryItem index |> Option.map (fun f -> { symbol FieldSymbol f.Name with Type = describe t })

    let useField pos id variant index t = fieldSymbol id variant index t |> Option.iter (symbols.Use pos)

    let bind (scope: Scope) (v: Variable) =
        if v.Name = "_" then scope else { scope with Variables = scope.Variables.Add(v.Name, v) }

    /// An expression that names memory of a type.
    let placeOf kind t pos =
        match t with
        | Const t -> typed (Constant(typed kind t pos)) t pos
        | _ -> typed kind t pos

    let rec convert (e: TypedExpr) target =
        let target = withoutConst target

        if e.Type = target then
            e
        elif e.Kind.IsSpread then
            match e.Kind with
            | Spread(repeated, pack) -> typed (Spread(convert repeated target, pack)) target e.Pos
            | _ -> e
        elif convertsTo e.Type target then
            match e.Type, target with
            | NeverType, _ -> typed (Convert e) target e.Pos
            | _, JoinOf _ -> typed (IntoJoin e) target e.Pos
            | PointerTo _, DynOf _ -> typed (IntoDyn e) target e.Pos
            | NamedStruct id, CFunction _ ->
                let c = callables[id.Id]
                let args = List.zip c.TypeParameters id.Args |> Map.ofList
                typed (FunctionPointer(c.Function, c.TypeArgs |> List.map (substitute args))) target e.Pos
            | Outcome(t, error), Outcome(_, newError) when target = resultOf t newError ->
                let v = newVariable { Text = "result"; Pos = e.Pos } e.Type false
                let read = typed (Read v) v.Type e.Pos
                let failed = typed (HoldsVariant(read, 1)) BoolType e.Pos
                let part variant t = typed (Contents(read, variant, 0)) t e.Pos
                let failure = typed (BuildVariant(1, [ 0, convert (part 1 error) newError ])) target e.Pos
                let success = typed (BuildVariant(0, [ 0, part 0 t ])) target e.Pos
                typed (Sequence([ Declare(v, e) ], typed (Choose(failed, failure, success)) target e.Pos)) target e.Pos
            | Optional(PointerTo _ | SliceOf _ as a), Optional b when a <> b && convertsTo a b && not (convertsTo e.Type b) ->
                typed (Convert e) target e.Pos
            | _, Optional t
            | _, Outcome(t, _) -> typed (BuildVariant(0, [ 0, convert e t ])) target e.Pos
            | _ -> typed (Convert e) target e.Pos
        else
            let hint =
                match e.Type, target with
                | (IntegerType _ | FloatingType _), FloatingType _ -> $". Write `{typeName target}(...)` to round it"
                | (IntegerType _ | FloatingType _), IntegerType _ -> $". Write `as! {typeName target}` if it always fits"
                | ArrayOf(a, _), SliceOf(b, _) when a = b -> ". Add `[..]` to take a slice of the array"
                | Optional a, _ when convertsTo a target -> ". Handle the missing value with `if let`, `??`, `!`, or `?`"
                | Outcome(a, _), _ when convertsTo a target -> ". Handle the failure with `match`, `if let`, `??`, `!`, or `?`"
                | JoinOf types, _ when List.contains target types -> $". Write `as! {typeName target}` if it always holds one"
                | PointerTo(a, _), _ when a = target -> ". Add `*` before it to read the value"
                | _, PointerTo(b, _) when b = e.Type -> ". Add `&` before it to take its address"
                | DynOf _, DynOf _ -> ""
                | NamedStruct id, CFunction _ when callables.ContainsKey id.Id && not (layouts.Struct id).IsEmpty ->
                    ". It captures variables, and a C function pointer has no place for them"
                | PointerTo(t, _), DynOf(bound, _) when not (this.Meets bound t) -> $", which does not implement `{boundName bound}`"
                | PointerTo(t, _), DynOf(bound, _) when isOwned t && this.TakesValue t bound ->
                    $". {typeName t} is owned, and a function of `{boundName bound}` takes `self`, which would move the value from behind the pointer"
                | PointerTo _, DynOf _ -> ". The pointer cannot change the value, so this needs a `dyn const`"
                | t, DynOf(bound, _) when this.Meets bound t -> ". Store the value in a variable, and add `&` before the name"
                | t, DynOf(bound, _) -> $", which does not implement `{boundName bound}`"
                // They repeat the same type, but for different packs.
                | t, _ when typeName t = typeName target && hasExpansionInside t -> ". Their packs can have different numbers of elements"
                | _ -> ""

            fail e.Pos $"expected {typeName target}, but this is {typeName e.Type}{hint}"

    let intLiteral pos (value: bigint) target =
        match target with
        | IntegerType t when value >= minValue t && value <= maxValue t -> typed (IntValue value) target pos
        | FloatingType t ->
            // The literal must have an exact value in the type.
            let exact =
                match t with
                | F32 -> abs value < bigint System.Single.MaxValue && bigint (float32 value) = value
                | F64 -> abs value < bigint System.Double.MaxValue && bigint (float value) = value

            if exact then typed (FloatValue $"{value}.0") target pos
            else fail pos $"{value} cannot be represented exactly as {typeName target}"
        | _ -> fail pos $"{value} does not fit in {typeName target}"

    let floatLiteral pos (text: string) target =
        let digits = text.Replace("_", "")

        let isFinite =
            match target with
            | FloatingType F32 -> System.Single.IsFinite(System.Single.Parse digits)
            | _ -> System.Double.IsFinite(System.Double.Parse digits)

        if isFinite then typed (FloatValue digits) target pos else fail pos $"{text} does not fit in {typeName target}"

    /// Every use makes a new object, which `known` depends on.
    let emptyScope () =
        { Variables = Map.empty
          Closure = None
          Functions = Map.empty
          Loops = []
          Unchecked = false
          Closed = None }

    let idOf t =
        match t with
        | Parameter(id, _) -> id
        | PackOf [ ExpansionOf(Parameter(id, _), _) ] -> wholePack id
        | _ -> failwith "this is not a type parameter"

    /// The type parameter that stands for one element, if this one is a pack.
    let oneOf p =
        match p with
        | PackOf [ ExpansionOf(p, _) ] -> p
        | _ -> p

    /// The packs among type parameters.
    let packsIn (parameters: Type list) = parameters |> List.filter _.IsPackOf

    /// Finds type parameters. `outer` gives the meaning of others.
    let solverFor (outer: Map<int, Type>) (wanted: Type list) = Solver(facts, outer, wanted |> List.map idOf |> set, [])

    let isBuiltIn name (t: Type) = this.Meets { Interface = interfaces[name].Id; Members = [] } t
    let hasEquality t = isBuiltIn "Equal" t

    let rec hasVariable (scope: Scope) name =
        scope.Variables.ContainsKey name
        || (match scope.Closure with
            | Some closure -> hasVariable closure.Outside name
            | None -> false)

    /// The variable that a name means, without capturing it.
    let rec findLocal (scope: Scope) name =
        match scope.Variables.TryFind name, scope.Closure with
        | Some v, _ -> Some v
        | None, Some closure -> findLocal closure.Outside name
        | None, None -> None

    /// Explains why a `const` expression cannot use a type or a function of the code around it.
    let refuseDependent pos name =
        if dependent.Contains name then
            fail pos $"a `const` expression cannot use `{name}`, because it depends on a type parameter of the code around it"

    /// Explains why something that is computed during compilation cannot use a name of the code around it.
    let refuseOuter pos name =
        match surrounding.TryFind name with
        | Some v ->
            let isParameter = (match localSymbols.TryGetValue v.Id with | true, symbol -> symbol.Kind = ParameterSymbol | _ -> false)
            let what = if isParameter then "parameter" else "local variable"
            fail pos $"`{name}` is a {what}, so it cannot be used to compute something during compilation"
        | None -> refuseDependent pos name

    /// The enum and its variant that `Direction.North` or `.North` names.
    let findVariant pos (id: TypeId) (name: Name) =
        let variants = layouts.Enum id

        match variants |> List.tryFindIndex (fun v -> v.Name = name.Text) with
        | Some i ->
            match types.TryGetValue id.Name with
            | true, EnumDeclaration(_, _, declared) ->
                symbols.Use pos { symbol VariantSymbol declared[i].Name with Type = describe (NamedEnum id) }
            | _ -> ()

            i, variants[i]
        | None -> fail pos $"`{id.Name}` has no variant `{name.Text}`"

    /// Whether an expression is written like something that can be assigned to.
    let looksLikePlace (e: Expr) =
        match e.Kind with
        | Name _ | SelfValue | Unary(Deref, _) | Index _ -> true
        | Access _ | TupleAccess _ -> true
        | _ -> false

    /// `x` in an argument `&x` that needs temporary storage, or in `const x`. Its type can depend on the context like that of
    /// `x` alone.
    let valueBehindAddress (e: Expr) =
        match e.Kind with
        | Unary(UnaryOp.Const, operand) -> Some operand
        | Unary(UnaryOp.AddressOf, operand) when not (looksLikePlace operand) -> Some operand
        | _ -> None

    /// Whether finding a place twice could do something twice.
    let rec isSimplePlace (e: TypedExpr) =
        match e.Kind with
        | Read _ -> true
        | Part(inner, _) | Contents(inner, _, _) | Follow inner | Constant inner | FromJoin inner -> isSimplePlace inner
        | _ -> false

    /// Whether two parts of the same value are the same part.
    let rec isSamePlace (a: TypedExpr) (b: TypedExpr) =
        match a.Kind, b.Kind with
        | Read v, Read w -> v.Id = w.Id
        | Part(a, i), Part(b, j) -> i = j && isSamePlace a b
        | Contents(a, variant, i), Contents(b, other, j) -> variant = other && i = j && isSamePlace a b
        | Constant a, Constant b | Follow a, Follow b -> isSamePlace a b
        | _ -> false

    /// Whether evaluating an expression certainly changes no variable. Calls and blocks could.
    let rec changesNothing (e: TypedExpr) =
        match e.Kind with
        | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | UnitValue | Read _ -> true
        | Part(inner, _) | Contents(inner, _, _) | Follow inner | Constant inner | FromJoin inner | IntoJoin inner
        | AddressOf inner | Convert inner | SameBits inner | Temporary inner -> changesNothing inner
        | Element(inner, index, _) -> changesNothing inner && changesNothing index
        | Build parts | BuildVariant(_, parts) -> parts |> List.forall (snd >> changesNothing)
        | BuildArray parts -> List.forall changesNothing parts
        | _ -> false

    /// The value behind a pointer, because a `.` works through one.
    let throughPointer (e: TypedExpr) =
        match e.Type with
        | PointerTo(t, _) -> typed (Follow e) t e.Pos
        | _ -> e

    /// Why a place cannot be changed, or `None` if it can.
    let obstacle (place: TypedExpr) =
        match permission place with
        | CanBeChanged -> None
        | FixedVariable v when captures.Contains v.Id ->
            Some $"`{v.Name}` is a copy inside the closure. Write `[&{v.Name}]` before the parameters to use the original"
        | FixedVariable v when isConstExpression v -> Some "this is the value of a `const` expression, so it cannot be changed"
        | FixedVariable v when v.IsGlobal -> Some $"`{v.Name}` is fixed. Declare it with `global var` to change it"
        | FixedVariable v -> Some $"`{v.Name}` is fixed. Declare it with `var` to change it"
        | BehindConst t -> Some $"this is behind a {typeName t}, so it cannot be changed"
        | ConstantPart t -> Some $"this has the type const {typeName t}, so it cannot be changed"

    /// Why no pointer can refer to a place, or `None` if one can.
    let noAddress (place: TypedExpr) =
        withoutAddress layouts place
        |> Option.map (fun id ->
            if layouts.IsBits id.Id then
                $"it is in the bits of `{id.Name}`, and an address refers to a whole byte. Copy it to a variable first"
            else
                $"its address may not be aligned for {typeName place.Type}, because `{id.Name}` is packed. Copy it to a variable first")

    let addressOf (place: TypedExpr) =
        noAddress place |> Option.iter (fun reason -> fail place.Pos $"no pointer can refer to this field: {reason}")
        typed (AddressOf place) (PointerTo(place.Type, (obstacle place).IsSome)) place.Pos

    /// A place for a value, so that a pointer can refer to it. This is a copy if the value has no address, or not one for a pointer.
    let asPlace (e: TypedExpr) = if isPlace e && (noAddress e).IsNone then e else typed (Temporary e) e.Type e.Pos

    let core =
        lazy
            (let helper name = (this.FunctionsNamed $"core_{name}").Head.Id

             let declared name =
                 match types[name] with
                 | EnumDeclaration(id, _, _) -> NamedEnum id
                 | StructDeclaration(id, _, _) -> NamedStruct id

             let dynamic name = DynOf({ Interface = interfaces[name].Id; Members = [] }, false)

             { Derive.Layouts = layouts
               Derive.Member = fun interfaceName name -> (this.InterfaceFunctions interfaces[interfaceName] name).Head.Id
               Derive.Helper = helper
               Derive.Substitute = substitute
               Derive.Ordering = declared "Ordering"
               Derive.Writer = dynamic "Writer"
               Derive.Hasher = dynamic "Hasher"
               Derive.Defaults = fun id variant -> this.DefaultValues id variant
               Derive.IsFreed = fun t -> this.FreeingOf t = IsFreed
               Derive.NewId = newId })

    let instances =
        Instances
            { Substitute = substitute
              Find = fun id -> this.CheckedFunction id
              Meaning = fun pos id typeArgs args -> this.Meaning pos id typeArgs args
              Signature =
                fun id typeArgs ->
                    let typeParameters, parameters, result =
                        match checkedFunctions.TryGetValue id with
                        // This includes closures, which have no declaration.
                        | true, Some f -> f.TypeParameters, f.Parameters |> List.map _.Type, f.Result
                        | _ ->
                            let info = infos[id]
                            List.map idOf info.TypeParameters, List.map snd info.Parameters, this.ResultOf info.Name.Pos info

                    let inCopy = substitute (List.zip typeParameters typeArgs |> Map.ofList)
                    List.map inCopy parameters, inCopy result
              Layouts = layouts
              NewId = newId
              CallValue = fun callee args result -> this.MeaningOfValue callee args result
              Table = fun bound t -> this.TableFor bound t
              Known = fun condition -> this.ConditionValue condition
              RequireEnd = fun pos t -> this.RequireEnd pos t }

    let evaluator =
        lazy
            Evaluator(
                { Layouts = layouts
                  Function = instances.Function
                  Global = fun v -> this.TypedGlobalOf v |> Option.map (fun g -> { g with Start = instances.Expr g.Start })
                  Table = instances.Table },
                options.EvaluationSteps
            )

    let overflow (scope: Scope) op =
        match op with
        | WrapAdd | WrapSub | WrapMul -> Wraps
        | _ -> if options.CheckOverflow && not scope.Unchecked then Checked else Wraps

    let findLoop (scope: Scope) pos what (label: Name option) =
        match label, scope.Loops with
        | None, loop :: _ -> loop.Id
        | _, [] when scope.Closed.IsSome -> fail pos $"{scope.Closed.Value} cannot leave itself with `{what}`"
        | None, [] -> fail pos $"`{what}` is only allowed inside a loop"
        | Some label, loops ->
            match loops |> List.tryFind (fun l -> l.Label = Some label.Text) with
            | Some loop -> loop.Id
            | None -> fail label.Pos $"there is no enclosing loop with the label `{label.Text}`"

    // --- Types ---

    member private this.Resolve(t: TypeExpr) : Type =
        /// The type behind a pointer or in a slice, and whether it is constant.
        let target (t: TypeExpr) =
            match t.Kind with
            | ConstType inner -> withoutConst (this.Resolve inner), true
            | _ ->
                match this.Resolve t with
                | Const t -> t, true
                | t -> t, false

        match t.Kind with
        | PathType(first :: members) ->
            let args = this.PathArguments first |> this.GroupArguments t.Pos first.Part.Text first.HasArgs
            let owner = this.NamedType t.Pos first.Part.Text args
            members |> List.fold this.MemberNamed owner
        | TupleType [] -> UnitType
        | TupleType parts when parts |> List.exists _.Kind.IsExpansionType -> tupleOf (this.ResolveList parts)
        | TupleType parts -> TupleOf(List.map this.Resolve parts)
        | ExpansionType _ ->
            fail t.Pos "an expansion is only allowed as the last element of a tuple type, or of the type arguments of a type with a pack"
        | PointerType inner -> PointerTo(target inner)
        | SliceType inner -> SliceOf(target inner)
        | ArrayType(length, element) ->
            let inner = this.Resolve element
            this.RefuseOwned element.Pos "an array" inner
            ArrayOf(inner, this.ArrayLength length)
        | SelfType members ->
            match selfType, members with
            | None, _ ->
                refuseDependent t.Pos "Self"
                fail t.Pos "`Self` is only allowed inside an `implement` block or an interface"
            | Some t, first :: rest -> rest |> List.fold this.MemberNamed (this.MemberOfSelf t first)
            | Some t, [] -> t
        | ConstType inner -> Const(withoutConst (this.Resolve inner))
        | DynType inner ->
            let written, isConst =
                match inner.Kind with
                | ConstType inner -> inner, true
                | _ -> inner, false

            let bound = this.ResolveBound written

            if bound.Interface.Id <> functionInterface then
                for m in interfacesById[bound.Interface.Id].Members do
                    if not m.TypeParameters.IsEmpty then
                        fail t.Pos $"`{bound.Interface.Name}` cannot be used with `dyn`, because its member type `{m.Name.Text}` has type parameters"

                    if (memberIn bound m.Name.Text []).IsNone then
                        fail t.Pos $"a `dyn` type must state every member type, as in `dyn {bound.Interface.Name}<{m.Name.Text} = i32>`"

            // A call never changes the function that it calls, so every `dyn fn` is `const`.
            let result = DynOf(bound, isConst || bound.Interface.Id = functionInterface)

            for required in this.WithRequired result bound |> List.tail do
                let i = interfacesById[required.Interface.Id]

                // A function that takes another `Self` is not in the table, so its types do not matter.
                if this.IsWholeDynamic i false then
                    for m in i.Members do
                        if not m.TypeParameters.IsEmpty then
                            fail t.Pos $"`{bound.Interface.Name}` requires `{i.Name.Text}`, whose member type `{m.Name.Text}` has type parameters, so it cannot be used with `dyn`"

                        if (memberIn required m.Name.Text []).IsNone then
                            fail t.Pos $"`{bound.Interface.Name}` requires `{i.Name.Text}`, but does not state its member type `{m.Name.Text}`, so it cannot be used with `dyn`"

            result
        | OptionType inner ->
            match this.Resolve inner with
            | Const _ -> fail inner.Pos "a type argument cannot be `const`. A copy of the value can change anyway"
            | t -> optionOf t
        | FunctionType(Some "C", parameters, result) ->
            this.RefuseExpansions parameters

            let pointer =
                CFunction(
                    List.map this.ResolveVariable parameters,
                    result |> Option.map this.ResolveVariable |> Option.defaultValue UnitType
                )

            this.CheckForC t.Pos pointer
            pointer
        | FunctionType(Some abi, _, _) -> fail t.Pos $"the only language after `extern` is \"C\", but this is \"{abi}\""
        | FunctionType(None, parameters, _) ->
            this.RefuseExpansions parameters
            fail t.Pos "a function type is an interface, not the type of a value. Write `dyn fn(...)`, or use a type parameter that requires it"
        | JoinType parts ->
            let types = List.map this.Resolve parts
            List.iter2 (fun (part: TypeExpr) t -> this.RefuseOwned part.Pos "a type join" t) parts types
            joinOf types
        | PathType [] -> failwith "a path has a name"

    member private _.RefuseExpansions(parameters: TypeExpr list) =
        for t in parameters do
            if t.Kind.IsExpansionType then fail t.Pos "an expansion cannot be the parameters of a function type"

    /// The type arguments after a name.
    member private this.PathArguments(part: PathPart) : Type list =
        for arg in part.Args do
            if arg.Member.IsSome then fail part.Part.Pos "`Item = T` is only allowed in what a type parameter requires"

        part.Args
        |> List.map _.Type
        |> this.ResolveList
        |> List.map (fun t ->
            match elementOf t with
            | Const _ -> fail part.Args.Head.Type.Pos "a type argument cannot be `const`. Put `const` where the type is used, as in `[]const T`"
            | _ -> t)

    /// Types that can end with an expansion.
    member private this.ResolveList(parts: TypeExpr list) : Type list =
        parts
        |> List.mapi (fun i t ->
            match t.Kind with
            | ExpansionType _ when i <> parts.Length - 1 -> fail t.Pos "an expansion must be the last element of its list"
            | ExpansionType repeated -> this.RepeatType t.Pos repeated
            | _ -> [ this.Resolve t ])
        |> List.concat

    /// `...T`: one type for each element that is known here, and an `ExpansionOf` for the others.
    member private this.RepeatType pos (repeated: TypeExpr) : Type list =
        this.Repeat pos None (fun _ -> []) (fun () -> this.Resolve repeated)
        |> List.map (fun (t, pack) ->
            // Generic code could neither move the elements one by one nor end them.
            this.RefuseOwned pos "an expansion" t
            match pack with Some pack -> ExpansionOf(t, pack) | None -> t)

    /// The packs that an expression names, in order. Each one is given by its elements.
    member private _.PacksNamed (scope: Scope) (e: Expr) : Type list list =
        outerNames e
        |> List.choose (fun (name, isType) ->
            // A type can have the name of a variable.
            match (if isType then None else findLocal scope name), typeNames.TryFind name with
            | Some v, _ when valuePacks.Contains v.Id -> (match v.Type with TupleOf types -> Some types | _ -> None)
            | None, Some(PackOf types) -> Some types
            | _ -> None)

    /// The packs that decide how often an element of an expansion is repeated. The elements before the last one can be known.
    member private this.DecidingPacks scope e index : int list =
        this.PacksNamed scope e
        |> List.choose (fun types -> List.tryItem (min index (types.Length - 1)) types |> Option.bind packIn)
        |> List.distinct

    /// Checks something with one element of each pack that it names. `deciding` are the packs that decide the number of elements.
    member private _.WithElement<'a> (index: int) (within: Captures option) (deciding: int list) (check: unit -> 'a) : 'a * Expanding =
        let outerExpansion, outerEnclosing = expansion, enclosing
        let current = { Index = index; Within = within; Mentioned = ResizeArray(); IsRequirement = false }
        expansion <- Some current

        // What is copied for each element, such as a closure, depends on the types of the element. Another pack can have fewer
        // elements, so it may not have one for this copy.
        let elements =
            enclosing
            |> List.choose (fun p ->
                match p with
                | PackOf [ ExpansionOf(p, pack) ] when List.contains pack deciding && not (List.contains p enclosing) -> Some p
                | _ -> None)

        enclosing <- enclosing @ elements

        try
            check (), current
        finally
            expansion <- outerExpansion
            enclosing <- outerEnclosing

    /// Checks what an expansion repeats, once for each element of its packs. In a definition, one check stands for all of the
    /// elements, and the result has the pack that decides their number.
    member private this.Repeat<'a> (pos: Pos) (within: Captures option) (deciding: int -> int list) (check: unit -> 'a) : ('a * int option) list =
        match expansion with
        | Some outer when not outer.IsRequirement -> fail pos "an expansion cannot contain another expansion"
        | _ -> ()

        let rec from index =
            match (try Some(this.WithElement index within (deciding index) check) with NoElements -> None) with
            | None -> []
            | Some(value, found) ->
                match found.Mentioned |> Seq.distinctBy (fun (_, pack, _) -> pack) |> Seq.toList with
                | [] -> fail pos "this expansion mentions no pack"
                | [ _, _, types ] ->
                    let pack = (match types[index] with ExpansionOf(_, pack) -> Some pack | _ -> None)
                    (value, pack) :: (if index + 1 < types.Length then from (index + 1) else [])
                | (first, _, _) :: (second, _, _) :: _ -> fail pos $"`{first}` and `{second}` can have different numbers of elements"

        from 0

    /// The meaning of the name of a pack, which is one element in an expansion.
    member private _.ElementNamed pos name (types: Type list) : Type =
        let pack = (match List.tryLast types with Some(ExpansionOf(_, pack)) -> Some pack | _ -> None)

        match expansion with
        | None ->
            fail pos $"`{name}` is a pack, so it is not a type. Use it in an expansion, such as `(...{name})`"
        | Some { IsRequirement = true } -> elementOf types.Head
        | Some current ->
            current.Mentioned.Add((name, pack, types))
            if types.IsEmpty then raise NoElements
            // Packs with different numbers of elements are reported afterwards.
            types[min current.Index (types.Length - 1)] |> elementOf

    /// Puts the type arguments for a pack together. `hasArgs` tells whether the program writes `<...>`.
    member private _.GroupArguments pos name hasArgs (args: Type list) : Type list =
        let parameters =
            match typeNames.ContainsKey name, types.TryGetValue name, aliases.TryGetValue name with
            | false, (true, (StructDeclaration(id, _, _) | EnumDeclaration(id, _, _))), _ -> id.Args
            | false, _, (true, (_, declared, _)) -> declared
            | _ -> []

        match List.tryLast parameters with
        | Some(PackOf _) ->
            let count = parameters.Length - 1

            if not hasArgs then
                let example = List.replicate count "i32" |> String.concat ", "
                fail pos $"`{name}` needs type arguments. With an empty pack, it is `{name}<{example}>`"

            if args.Length < count || hasExpansion (List.truncate count args) then
                if hasExpansion args then fail pos $"an expansion can only be in the place of the pack of `{name}`"
                fail pos ($"`{name}` needs at least " + quantity count "type argument" + $", but this has {args.Length}")

            List.take count args @ [ PackOf(List.skip count args) ]
        | _ ->
            if hasExpansion args then fail pos $"`{name}` has no pack, so an expansion cannot give its type arguments"
            args

    member private this.NamedType pos name (args: Type list) =
        this.UseType pos name

        let declared, count =
            match typeNames.TryFind name, numberType name, name with
            | Some(PackOf types), _, _ -> Some(this.ElementNamed pos name types), 0
            | Some t, _, _ -> Some t, 0
            | _, Some t, _ -> Some t, 0
            | _, _, "bool" -> Some BoolType, 0
            | _, _, "string" -> Some StringType, 0
            | _, _, "Never" -> Some NeverType, 0
            | _, _, "char" -> Some CharType, 0
            | _ ->
                match types.TryGetValue name, aliases.TryGetValue name with
                | (true, StructDeclaration(id, _, _)), _ -> Some(NamedStruct { id with Args = args }), id.Args.Length
                | (true, EnumDeclaration(id, _, _)), _ -> Some(NamedEnum { id with Args = args }), id.Args.Length
                | _, (true, (parameters, _, _)) -> None, parameters.Length
                | _ when interfaces.ContainsKey name ->
                    fail pos $"`{name}` is an interface, not the type of a value. Write `dyn {name}`, or use a type parameter that requires it"
                | _ ->
                    refuseDependent pos name
                    fail pos $"there is no type `{name}`"

        if args.Length <> count then
            if count = 0 then fail pos $"`{name}` has no type parameters"
            else fail pos $"""`{name}` needs {quantity count "type argument"}, but this has {args.Length}"""

        match declared with
        | Some(NamedStruct id | NamedEnum id as t) when not id.Args.IsEmpty ->
            match types[id.Name] with
            | StructDeclaration(declared, _, _) | EnumDeclaration(declared, _, _) -> this.Use pos id.Name declared.Args id.Args

            this.RequireEndOfWritten pos t
            t
        | Some t -> t
        | None ->
            let parameters, declared, meaning = aliases[name]

            this.Use pos name declared args
            if not (unfinishedAliases.Add name) then fail pos $"the type `{name}` refers to itself"

            let outer = usedAlias
            if outer.IsNone && args <> declared then usedAlias <- Some(pos, name)

            try
                withTypeNames (List.zip (parameters |> List.map (fun p -> p.Name.Text)) args |> Map.ofList) None (fun () ->
                    this.Resolve meaning)
            finally
                usedAlias <- outer
                unfinishedAliases.Remove name |> ignore

    /// Only owned structs, `Option`, `Result`, and tuples can hold an owned value.
    member private _.RefuseOwned pos holder t =
        // The mistake is where the program uses an alias, and not in its meaning.
        let pos = match usedAlias with Some(pos, _) -> pos | None -> pos
        if isOwned t then fail pos $"{holder} cannot hold an owned value, but {typeName t} is owned"

    /// Generic code can copy its values.
    member private this.RefuseOwnedArgument pos what t =
        (match t with PackOf types -> List.iter (this.RefuseOwnedArgument pos what) types | _ -> ())
        if isOwned t then fail pos $"`{what}` needs a type that can be copied, but {typeName t} is owned"

    /// Whether an interface has a function that takes `self`, and not a pointer to it.
    member private this.TakesValue t (bound: Bound) =
        this.TableFunctions t bound
        |> List.exists (fun (_, info) -> match snd info.Parameters.Head with PointerTo _ -> false | _ -> true)

    /// The same for the functions that `via` passes on, which are also the ones that cannot be called through a `dyn` value.
    member private this.PassesValue(i: InterfaceInfo) =
        i.Functions
        |> List.collect (this.Signatures(InInterface i))
        |> List.exists (fun info -> info.IsMethod && (match snd info.Parameters.Head with PointerTo _ -> false | _ -> true))

    member private _.UseType pos name =
        match typeNames.TryFind name with
        // While the meaning of an alias is resolved, its type parameters stand for those of the code that uses it.
        | Some _ when usedAlias.IsSome -> ()
        | Some(Parameter(id, _) | PackOf [ ExpansionOf(Parameter(id, _), _) ]) -> useLocal pos id
        | Some _ -> ()
        | None -> symbols.Global name |> Option.iter (symbols.Use pos)

    /// Checks type arguments, or remembers them until the implementations are known.
    member private this.Use pos name declared args =
        if args <> declared then
            let pos, alias = match usedAlias with Some(pos, alias) -> pos, Some alias | None -> pos, None
            this.CheckOrRemember { Pos = pos; Name = name; Declared = declared; Args = args; Owner = None; Unknown = Set.empty; IsGuaranteed = false; Alias = alias }

    member private this.CheckOrRemember(typeUse: TypeUse) =
        if knowsImplementations then this.CheckUse typeUse else uses.Add typeUse

    /// Checks the type arguments of a member type. `owner` says what `Self` and the type parameters of the interface mean. In a
    /// requirement, `Self` is missing, because the type is not known there. `Meets` checks what mentions it.
    member private this.UseMember (name: Name) (interfaceId: TypeId) (owner: Map<int, Type>) (args: Type list) isGuaranteed =
        let declared = this.DeclarationOf interfaceId name.Text
        let count = declared.TypeParameters.Length

        if args.Length <> count then
            if count = 0 then fail name.Pos $"`{name.Text}` has no type parameters"
            else fail name.Pos $"""`{name.Text}` needs {quantity count "type argument"}, but this has {args.Length}"""

        if count > 0 then
            let pos, alias = match usedAlias with Some(pos, alias) -> pos, Some alias | None -> name.Pos, None
            let self = idOf interfacesById[interfaceId.Id].Self
            let unknown = if owner.ContainsKey self then Set.empty else set [ self ]
            this.CheckOrRemember { Pos = pos; Name = name.Text; Declared = declared.TypeParameters; Args = args; Owner = Some owner; Unknown = unknown; IsGuaranteed = isGuaranteed; Alias = alias }

    /// Reports a type that has no size, because its type arguments make it contain itself, or that has a member type without
    /// an end.
    member private _.RequireEnd pos t =
        let failFor t =
            fail pos $"the member type `{typeName t}` has no end, because its meaning always leads to another member type"

        findEndlessMember layouts t |> Option.iter failFor

        // Whether this happens in generic code can depend on the type arguments.
        if not (dependsOnParameter t) then
            match findEndless layouts None t with
            | Some(ContainsItself endless) ->
                fail pos $"`{typeName endless}` contains itself, so it would have no fixed size. Store a pointer to it instead"
            | Some(HasNoMeaning endless) -> failFor endless
            | Some HasTooManyTypes -> fail pos $"{typeName t} contains more than 10000 other types, so the compiler does not compute its size"
            | None -> findEndlessBehind layouts t |> Option.iter failFor

    /// The same for a type that the program writes. It waits until the member types are known that the type can need.
    member private this.RequireEndOfWritten pos t =
        let pos = match usedAlias with Some(pos, _) -> pos | None -> pos
        if knowsImplementations && unfinishedMemberTypes.Count = 0 then this.RequireEnd pos t else unmeasured.Enqueue((pos, t))

    /// The type parameters of a declaration, and their names.
    member private this.DeclareTypeParams (outer: Map<string, Type>) (parameters: TypeParam list) =
        for name, group in parameters |> List.groupBy (fun p -> p.Name.Text) do
            if group.Length > 1 then fail group[1].Name.Pos $"there are two type parameters `{name}`"

        let declared =
            parameters
            |> List.map (fun p ->
                if outer.ContainsKey p.Name.Text then fail p.Name.Pos $"there are two type parameters `{p.Name.Text}`"
                Parameter(newId (), p.Name.Text))
            |> this.LinkPacks outer parameters

        for p, t in List.zip parameters declared do
            let symbol = symbol TypeParameterSymbol p.Name
            localSymbols[idOf (oneOf t)] <- symbol
            symbols.Use p.Name.Pos symbol

        let names = List.fold2 (fun names (p: TypeParam) t -> Map.add p.Name.Text t names) outer parameters declared
        let self = selfType

        // They can name each other, and interfaces that are not declared yet.
        for p, t in List.zip parameters declared do
            let isMark (required: TypeExpr) = (match required.Kind with PathType [ { Part = { Text = "maybe_owned" }; Args = [] } ] -> true | _ -> false)

            let requires =
                match List.partition isMark p.Requires with
                | [], requires -> requires
                | mark :: _, _ when p.Name.Pos >= 0 -> fail mark.Pos "only the functions of the language can use `maybe_owned` for now"
                | _, requires ->
                    maybeOwned.Add(idOf t) |> ignore
                    requires

            let isPack = t.IsPackOf
            let t = oneOf t

            let resolve () =
                unfinishedRequirements.Add(idOf t) |> ignore

                try
                    withTypeNames names self (fun () ->
                        // The name of another pack stands for the element at the same position.
                        if isPack then expansion <- Some { Index = 0; Within = None; Mentioned = ResizeArray(); IsRequirement = true }
                        List.map this.ResolveBound requires)
                finally
                    unfinishedRequirements.Remove(idOf t) |> ignore

            requirements.Add(idOf t, lazy (resolve ()))

        declared, names

    /// Makes packs of the type parameters that are declared with `...`. Packs belong together if the requirement of one mentions
    /// the other.
    member private _.LinkPacks (outer: Map<string, Type>) (parameters: TypeParam list) (declared: Type list) : Type list =
        if parameters |> List.forall (fun p -> not p.IsPack) then
            declared
        else

        /// The names in a type, except for the ones in an expansion, which stand for whole packs.
        let rec namesIn (t: TypeExpr) =
            let inPart (part: PathPart) = part.Args |> List.collect inArgument

            match t.Kind with
            | PathType(first :: rest) -> first.Part :: List.collect inPart (first :: rest)
            | SelfType parts -> List.collect inPart parts
            | PointerType t | ConstType t | DynType t | OptionType t | SliceType t | ArrayType(_, t) -> namesIn t
            | TupleType types | JoinType types -> List.collect namesIn types
            | FunctionType(_, parameters, result) -> List.collect namesIn (parameters @ Option.toList result)
            | PathType [] | ExpansionType _ -> []

        and inArgument (arg: TypeArg) = (match arg.Member with Some part -> List.collect inArgument part.Args | None -> []) @ namesIn arg.Type

        /// The pack that decides the number of elements, by the name of each pack.
        let mutable deciding =
            [ for KeyValue(name, t) in outer do
                  match t with
                  | PackOf [ ExpansionOf(_, pack) ] -> name, pack
                  | _ -> ()
              for p, t in List.zip parameters declared do
                  if p.IsPack then p.Name.Text, idOf t ]
            |> Map.ofList

        for p in parameters do
            if p.IsPack then
                for name in List.collect namesIn p.Requires do
                    match deciding[p.Name.Text], deciding.TryFind name.Text with
                    | a, Some b when a <> b ->
                        match packs.ContainsKey a, packs.ContainsKey b with
                        | true, true ->
                            let first = deciding |> Map.findKey (fun other pack -> pack = a && outer.ContainsKey other)
                            fail name.Pos $"`{first}` and `{name.Text}` can have different numbers of elements"
                        | isOuter, isOtherOuter ->
                            let kept, replaced = if isOuter || not isOtherOuter && a < b then a, b else b, a
                            deciding <- deciding |> Map.map (fun _ pack -> if pack = replaced then kept else pack)
                    | _ -> ()

        List.zip parameters declared
        |> List.map (fun (p, t) ->
            if p.IsPack then
                let pack = deciding[p.Name.Text]
                if not (packs.ContainsKey pack) then packs.Add(pack, ResizeArray())
                packs[pack].Add t
                packWith (idOf t) p.Name.Text pack
            else
                t)

    /// Only functions and `implement` blocks can have any packs.
    member private _.CheckPacks isType what (parameters: TypeParam list) =
        for i, p in List.indexed parameters do
            if p.IsPack && not isType then fail p.Name.Pos $"{what} cannot have a pack"
            if p.IsPack && i <> parameters.Length - 1 then
                fail p.Name.Pos $"{what} can have only one pack, as its last type parameter, because its type arguments are written in a single list"

    /// New type parameters for the elements of packs that belong together. There are as many as in `like`, which can end with
    /// an expansion. `all` is the meaning of the others that their requirements mention. This adds the new ones to it. The
    /// caller can add more until something needs the requirements.
    member private this.NewElements (all: Map<int, Type> ref) (members: Type list) (like: Type list) : Type list =
        let copies =
            members |> List.map (fun p ->
                match p with
                | Parameter(id, name) -> p, id, like |> List.map (fun t -> Parameter(newId (), name), t)
                | _ -> failwith "this is not a type parameter")

        for _, id, elements in copies do
            let types = elements |> List.map (fun (p, t) -> match t with ExpansionOf(_, pack) -> ExpansionOf(p, pack) | _ -> p)
            all.Value <- all.Value.Add(wholePack id, PackOf types)

        for p, _, elements in copies do
            elements |> List.iteri (fun i (copy, _) ->
                packElements.Add(idOf copy) |> ignore
                requirements.Add(idOf copy, lazy (this.StatedFor p |> List.map (substituteBound (argumentsAt i all.Value)))))

        copies |> List.collect (fun (_, _, elements) -> List.map fst elements)

    /// The elements of a pack that belongs together with this one, if they are known.
    member private _.LinkedElements (known: Map<int, Type>) pack : Type list option =
        packs[pack] |> Seq.tryPick (fun p -> match known.TryFind(wholePack (idOf p)) with Some(PackOf types) -> Some types | _ -> None)

    /// New type parameters with the same requirements. `known` is the meaning of others, and the result includes it.
    member private this.CopiesOf (parameters: Type list) (known: Map<int, Type>) : Map<int, Type> * Type list =
        let all = ref known
        let made = ResizeArray<Type>()
        let newPacks = Dictionary<int, int>()

        for p in parameters do
            match p with
            | PackOf [ ExpansionOf(own, pack) ] ->
                match this.LinkedElements known pack with
                | Some like -> made.AddRange(this.NewElements all [ own ] like)
                | None ->
                    let copy = this.CopyOf own (fun () -> argumentsAt 0 all.Value)

                    if not (newPacks.ContainsKey pack) then
                        newPacks.Add(pack, idOf copy)
                        packs.Add(idOf copy, ResizeArray())

                    packs[newPacks[pack]].Add copy
                    let whole = packWith (idOf copy) (typeName own) newPacks[pack]
                    all.Value <- all.Value.Add(idOf p, whole)
                    made.Add whole
            | _ ->
                let copy = this.CopyOf p (fun () -> all.Value)
                all.Value <- all.Value.Add(idOf p, copy)
                made.Add copy

        all.Value, List.ofSeq made

    /// The type parameters of a type whose arguments are not written, as in `Pair { first: 1, second: 2 }`.
    member private _.OpenParameters t =
        match t with
        | NamedStruct id | NamedEnum id when not id.Args.IsEmpty ->
            match types.TryGetValue id.Name with
            | true, (StructDeclaration(declared, _, _) | EnumDeclaration(declared, _, _)) when declared = id -> id.Args
            | _ -> []
        | _ -> []

    /// What the type parameters of a declared type mean for a value of the type.
    member private _.TypeNamesOf(id: TypeId) =
        match types[id.Name] with
        | StructDeclaration(_, parameters, _) | EnumDeclaration(_, parameters, _) ->
            List.zip (parameters |> List.map (fun p -> p.Name.Text)) id.Args |> Map.ofList

    /// The type of a parameter, a result, or something else that is only copied, so that an outer `const` adds nothing.
    member private this.ResolveVariable(t: TypeExpr) = withoutConst (this.Resolve t)

    /// The type that is written in a function.
    member private this.ResolveIn (scope: Scope) t =
        let outer = surrounding
        surrounding <- Map.fold (fun all name v -> Map.add name v all) outer scope.Variables

        try
            this.Resolve t
        finally
            surrounding <- outer

    /// An integer that the compiler needs, such as a length. `what` names it.
    member private this.KnownNumber what t (e: Expr) : bigint =
        this.Outside(fun () -> withTypeNames Map.empty None (fun () -> this.Expect (emptyScope ()) (IntegerType t) e))
        |> this.NumberIn what e

    /// Computes an integer that is a part of the expression `e`, or all of it.
    member private _.NumberIn what (e: Expr) (value: TypedExpr) : bigint =
        match evaluator.Value.Number(instances.Expr value) with
        | Ok n -> n
        | Error(pos, reason) ->
            if reason = "" then raise AlreadyReported
            fail e.Pos $"this {what} cannot be computed during compilation: {reason} ({lineOf e.Pos pos})"

    member private this.ArrayLength(e: Expr) : int =
        let n = this.KnownNumber "length" USize e
        if n <= 2147483647I then int n else fail e.Pos $"an array of {n} elements is too large"

    /// Whether an annotation has an effect on this platform.
    member private this.IsActive(a: Annotation) =
        match a.Conditions with
        | [] -> true
        | e :: _ ->
            let condition = this.Outside(fun () -> withTypeNames Map.empty None (fun () -> this.Expect (emptyScope ()) BoolType e))

            match evaluator.Value.Condition(instances.Expr condition) with
            | Ok isTrue -> isTrue
            | Error(_, "") -> raise AlreadyReported
            | Error(pos, reason) -> fail e.Pos $"this condition cannot be computed during compilation: {reason} ({lineOf e.Pos pos})"

    /// The value of a condition that consists of literals, fixed global variables, and operators.
    member private _.ConditionValue(condition: TypedExpr) : bool option =
        let rec isConstant (e: TypedExpr) =
            match e.Kind with
            | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ -> true
            | Read v -> v.IsGlobal && not v.CanChange
            | NotValue e | NegateValue(e, _) | BitNotValue e | Convert e | SameBits e -> isConstant e
            | Arithmetic(_, a, b, _, _) | Compare(_, a, b) | ShortCircuit(_, a, b) -> isConstant a && isConstant b
            | _ -> false

        if not (isConstant condition) then
            None
        else
            // A mistake in a global variable is reported there.
            match evaluator.Value.Condition(instances.Expr condition) with
            | Ok isTrue -> Some isTrue
            | Error _ -> None

    /// Checks an argument of an atomic operation, if it is an order.
    member private this.CheckMemoryOrder operation (value: TypedExpr) =
        match value.Type with
        | NamedEnum { Name = "MemoryOrder" } ->
            let number =
                match value.Kind with
                | BuildVariant(i, _) -> i
                | _ ->
                    match evaluator.Value.Number(instances.Expr(typed (VariantNumber value) (IntegerType USize) value.Pos)) with
                    | Ok n -> int n
                    | Error(_, "") -> raise AlreadyReported
                    | Error _ -> fail value.Pos "the order of an atomic operation must be known during compilation"

            let name = List.item number [ "Relaxed"; "Acquire"; "Release"; "AcquireRelease"; "Sequential" ]

            match operation, name with
            | "load", ("Release" | "AcquireRelease") ->
                fail value.Pos $"`load` writes nothing, so the order cannot be `.{name}`. Use `.Acquire`, `.Relaxed`, or `.Sequential`"
            | "store", ("Acquire" | "AcquireRelease") ->
                fail value.Pos $"`store` reads nothing, so the order cannot be `.{name}`. Use `.Release`, `.Relaxed`, or `.Sequential`"
            | _ -> ()
        | _ -> ()

    /// Reports a type that has no equivalent in C.
    member private this.CheckForC pos t =
        let rec check t =
            match t with
            | IntegerType _ | FloatingType _ | BoolType | PointerTo _ | Parameter _ | NeverType -> ()
            | Optional(PointerTo _) -> ()
            | Optional(CFunction _ as t) | Const t -> check t
            | CFunction(parameters, result) ->
                List.iter check parameters
                if result <> UnitType then check result
            | NamedStruct id when cStructs.Contains id.Id -> ()
            | t ->
                let hint =
                    match t with
                    | NamedStruct id when not (id.Name.Contains ' ') -> ". Mark the struct with `@layout(c)`"
                    | StringType -> ". A C string is a `*const u8`, and `c\"...\"` makes one"
                    | SliceOf _ | ArrayOf _ -> ". Use a pointer to the first element"
                    | CharType -> ". Use `u32`, or `c.char` for a byte"
                    | Optional _ -> ". Only a pointer can be missing"
                    | NamedEnum _ ->
                        match layouts.Numbers t with
                        | Some(number, _) -> $". Use {intName number}, because C could give a number without a variant, and cast it"
                        | None -> ""
                    | _ -> ""

                fail pos $"{typeName t} has no equivalent in C{hint}"

        check t

    /// Reports a field that cannot be in a packed struct.
    member private _.CheckPacked (id: TypeId) (field: Field) t =
        // C compilers disagree about whether `pack` moves such a field.
        let rec withAlign t =
            match withoutConst t with
            | ArrayOf(t, _) -> withAlign t
            | NamedStruct id when layouts.Alignments.ContainsKey id.Id -> Some id
            | NamedStruct id -> layouts.Struct id |> List.tryPick (fun f -> withAlign f.Type)
            | _ -> None

        match layouts.Packs.TryGetValue id.Id with
        | true, pack ->
            match withAlign t with
            | Some other -> fail field.Name.Pos $"a packed struct cannot contain `{other.Name}`, which has `@align`"
            | None -> ()

            // The methods of the embedded struct need a pointer to it.
            if field.IsEmbedded && snd (sizeAndAlignment layouts t) > pack then
                fail field.Name.Pos $"{typeName (withoutConst t)} cannot be embedded here, because its address may not be aligned in a packed struct"
        | _ -> ()

    /// The type that an expression names, unless a variable hides it.
    member private this.TypeNamed (scope: Scope) (e: Expr) : Type option =
        match e.Kind with
        | Name name when not (hasVariable scope name) ->
            if typeNames.ContainsKey name || types.ContainsKey name || aliases.ContainsKey name then this.UseType e.Pos name

            match types.TryGetValue name with
            | _ when typeNames.ContainsKey name ->
                match typeNames[name] with
                | PackOf types -> Some(this.ElementNamed e.Pos name types)
                | t -> Some t
            // The type arguments are found from the context.
            | true, StructDeclaration(id, _, _) -> Some(NamedStruct id)
            | true, EnumDeclaration(id, _, _) -> Some(NamedEnum id)
            | _ when aliases.ContainsKey name || (numberType name).IsSome || List.contains name [ "bool"; "char"; "string" ] ->
                Some(this.NamedType e.Pos name (this.GroupArguments e.Pos name false []))
            | _ -> None
        | TypeArgs({ Kind = Name name }, args) when types.ContainsKey name || aliases.ContainsKey name ->
            Some(this.Resolve { Kind = PathType [ { Part = { Text = name; Pos = e.Pos }; Args = args; HasArgs = true } ]; Pos = e.Pos })
        | SelfTypeValue -> selfType
        | Access(owner, name) -> this.MemberTypeNamed scope owner { Part = name; Args = []; HasArgs = false }
        | TypeArgs({ Kind = Access(owner, name) }, args) -> this.MemberTypeNamed scope owner { Part = name; Args = args; HasArgs = true }
        | _ -> None

    /// `T.Item` or `T.Of<i32>` in an expression, if `T` is a type and has this member type.
    member private this.MemberTypeNamed scope (owner: Expr) (part: PathPart) : Type option =
        match this.TypeNamed scope owner with
        | Some(NamedEnum id) when layouts.Enum id |> List.exists (fun v -> v.Name = part.Part.Text) -> None
        | Some t when owner.Kind.IsSelfTypeValue && Option.isSome (this.StatedForSelf part.Part.Text) -> Some(this.MemberOfSelf t part)
        // Its type arguments are not written, so they are not known here.
        | Some t when not (this.OpenParameters t).IsEmpty -> None
        | Some t when this.HasMemberType t part.Part -> Some(this.MemberNamed t part)
        | _ -> None

    /// The declaration of a member type.
    member private _.DeclarationOf (interfaceId: TypeId) name : MemberDeclaration =
        interfacesById[interfaceId.Id].Members |> List.find (fun m -> m.Name.Text = name)

    member private this.HasMemberType t (name: Name) =
        match interfacesWith.TryGetValue name.Text with
        | true, list ->
            list |> Seq.exists (fun i ->
                declares name i && not (this.Matches i.Id.Id t).IsEmpty)
        | _ -> false

    /// The enum whose variant `owner.name` names.
    member private this.VariantOwner scope owner (name: Name) =
        match this.TypeNamed scope owner with
        | Some(NamedEnum id) when (layouts.Enum id) |> List.exists (fun v -> v.Name = name.Text) -> Some id
        | Some(NamedEnum id) when not (this.HasMethod (NamedEnum id) name.Text) -> Some id
        | _ -> None

    /// The way to a field: one step if it belongs to the struct, and more if it comes from an embedded struct.
    member private this.FindField (id: TypeId) name : (int * Type) list option =
        let fields = layouts.Struct id

        match fields |> List.tryFindIndex (fun f -> f.Name = name) with
        | Some i -> Some [ i, fields[i].Type ]
        | None ->
            embedded[id.Id]
            |> List.tryPick (fun i ->
                match withoutConst fields[i].Type with
                | NamedStruct inner -> this.FindField inner name |> Option.map (fun path -> (i, fields[i].Type) :: path)
                | _ -> None)

    /// Whether code at a position can use what is private in a module.
    member private _.CanUse pos owner = program.Scopes.CanUsePrivate (moduleAt pos) owner

    /// Whether code at a position can use a field.
    member private this.CanUseField (id: TypeId) i pos =
        not (privateFields.Contains((id.Id, i))) || this.CanUse pos (Modules.moduleOf id.Name)

    /// `name` is where the program names the field.
    member private this.CheckField (id: TypeId) i (name: Name) =
        let owner = Modules.moduleOf id.Name

        if not (this.CanUseField id i name.Pos) then
            let place = if owner = "" then "the language, so use the functions of the type" else $"the module `{owner}`"
            fail name.Pos $"`{List.item i (layouts.Struct id) |> _.Name}` is private to {place}"

    /// `value.name`, where the value can be a pointer, and the field can come from an embedded struct.
    member private this.Field (value: TypedExpr) (name: Name) pos =
        let value = throughPointer value

        match value.Type with
        | NeverType -> value
        | NamedStruct id ->
            match this.FindField id name.Text with
            | Some path ->
                let step (value: TypedExpr) (i, t) =
                    match value.Type with
                    | NamedStruct id ->
                        useField name.Pos id None i t
                        this.CheckField id i name
                    | _ -> ()

                    placeOf (Part(value, i)) t pos

                List.fold step value path
            | None when this.HasMethod value.Type name.Text ->
                fail name.Pos $"`{name.Text}` is a method. Call it, or write `{typeName value.Type}.{name.Text}` to use it as a value"
            | None -> fail name.Pos $"`{id.Name}` has no field `{name.Text}`{variantHint name}"
        | t -> fail name.Pos $"{typeName t} has no field `{name.Text}`{variantHint name}"

    // --- Interfaces ---

    member private _.Substitute args t = substitute args t

    /// The offers for the member types of an interface.
    member private _.OffersOf(i: InterfaceInfo) = i.Members |> List.map (fun m -> offer (symbol MemberTypeSymbol m.Name) Plain)

    /// An interface as it is written in a requirement, or after `dyn`.
    member private this.ResolveBound(t: TypeExpr) : Bound =
        match t.Kind with
        | PathType [ { Part = name; Args = args } ] when interfaces.ContainsKey name.Text ->
            let i = interfaces[name.Text]
            symbols.Global name.Text |> Option.iter (symbols.Use name.Pos)

            let resolve (t: TypeExpr) =
                match this.Resolve t with
                | Const _ -> fail t.Pos "a type argument cannot be `const`. Put `const` where the type is used, as in `[]const T`"
                | resolved ->
                    this.RefuseOwnedArgument t.Pos i.Name.Text resolved
                    resolved

            for arg in args do
                match arg.Member, arg.Type.Kind with
                | Some part, _ when symbols.IsCursor part.Part.Text ->
                    symbols.Place <- MemberName
                    symbols.Offer(fun () -> this.OffersOf i)
                | None, PathType [ { Part = name } ] when symbols.IsCursor name.Text -> symbols.Offer(fun () -> this.OffersOf i)
                | _ -> ()

            let positional, members = args |> List.partition _.Member.IsNone

            if positional.Length <> i.Id.Args.Length then
                fail t.Pos $"""`{name.Text}` needs {quantity i.Id.Args.Length "type argument"}, but this has {positional.Length}"""

            let id = { i.Id with Args = positional |> List.map (fun arg -> resolve arg.Type) }
            let owner = List.zip i.Id.Args id.Args |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList

            let stated =
                members
                |> List.map (fun arg ->
                    let part = arg.Member.Value
                    let name = part.Part

                    match i.Members |> List.tryFind (fun m -> m.Name.Text = name.Text) with
                    | Some declared -> symbols.Use name.Pos (symbol MemberTypeSymbol declared.Name)
                    | None -> fail name.Pos $"`{i.Name.Text}` has no member type `{name.Text}`"

                    let args = this.PathArguments part
                    this.UseMember name i.Id owner args false
                    name.Pos, ((name.Text, args), resolve arg.Type))

            for m, group in stated |> List.groupBy (snd >> fst) do
                if group.Length > 1 then fail (fst group[1]) $"the member type `{memberName m}` is stated twice"

            { Interface = id; Members = stated |> List.map snd |> List.sortBy fst }
        | FunctionType(None, parameters, result) ->
            this.RefuseExpansions parameters
            let result = result |> Option.map this.ResolveVariable |> Option.defaultValue UnitType
            functionBound (List.map this.ResolveVariable parameters) result
        | PathType [ { Part = name } ] when types.ContainsKey name.Text || aliases.ContainsKey name.Text || (numberType name.Text).IsSome ->
            fail t.Pos $"`{name.Text}` is a type, not an interface"
        | PathType [ { Part = name } ] -> fail t.Pos $"there is no interface `{name.Text}`"
        | _ -> fail t.Pos "this is not an interface"

    /// The interfaces that an interface names in its declaration, for its own `Self` and type parameters.
    member private this.NamedByInterface(i: InterfaceInfo) : Bound list =
        match requiredInterfaces.TryGetValue i.Id.Id with
        | true, bounds -> bounds
        // The names in a requirement cannot depend on what the interface requires.
        | _ when not (unfinishedInterfaces.Add i.Id.Id) -> []
        | _ ->
            try
                let bounds = withTypeNames i.TypeNames (Some i.Self) (fun () -> i.Requires |> List.map this.ResolveBound)
                requiredInterfaces[i.Id.Id] <- bounds
                bounds
            finally
                unfinishedInterfaces.Remove i.Id.Id |> ignore

    /// An interface with every interface that it requires, directly or through others, for a type `t` that implements it.
    member private this.WithRequired t (bound: Bound) : Bound list =
        let rec all path (bound: Bound) =
            match interfacesById.TryGetValue bound.Interface.Id with
            | true, i when not i.Requires.IsEmpty && not (List.contains i.Id.Id path) ->
                let args = List.zip (i.Self :: i.Id.Args) (t :: bound.Interface.Args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
                bound :: (this.NamedByInterface i |> List.collect (substituteBound args >> all (i.Id.Id :: path)))
            | _ -> [ bound ]

        match all [] bound with
        | [ _ ] as one -> one
        | several -> joinBounds several

    /// What a type is known to implement because a declaration requires it.
    member private this.RequiredOf t : Bound list =
        match requiredOf.TryGetValue t with
        | true, bounds -> bounds
        | _ ->
            let bounds = this.StatedFor t |> List.collect (this.WithRequired t) |> joinBounds
            // Before that, a requirement can still be incomplete, because another one is being resolved.
            if knowsImplementations then requiredOf[t] <- bounds
            bounds

    /// The requirements as they are written.
    member private this.StatedFor t : Bound list =
        match t with
        | Parameter(id, name) ->
            match requirements.TryGetValue id with
            | true, _ when unfinishedRequirements.Contains id -> fail localSymbols[id].Pos $"what `{name}` requires depends on itself"
            | true, bounds -> bounds.Value
            | _ -> []
        | MemberOf(t, id, name, own) ->
            let i = interfacesById[id.Id]
            let declared = this.DeclarationOf id name
            let args = List.zip (i.Self :: i.Id.Args @ declared.TypeParameters) (t :: id.Args @ own) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
            this.RequiredOfMember i declared |> List.map (substituteBound args)
        | _ -> []

    /// What an interface requires of a member type, for its own `Self` and type parameters.
    member private this.RequiredOfMember (i: InterfaceInfo) (declared: MemberDeclaration) : Bound list =
        let key = struct (i.Id.Id, declared.Name.Text)

        match memberRequirements.TryGetValue key with
        | true, bounds -> bounds
        | _ ->
            if not (unfinishedMemberRequirements.Add key) then
                fail declared.Name.Pos $"what `{declared.Name.Text}` requires depends on itself"

            try
                let bounds = withTypeNames declared.TypeNames (Some i.Self) (fun () -> declared.Requires |> List.map this.ResolveBound)
                memberRequirements[key] <- bounds
                bounds
            finally
                unfinishedMemberRequirements.Remove key |> ignore

    member private _.Mentions (ids: Set<int>) t = mentions ids t

    /// The member type that hides a type parameter, if the parameter appears nowhere else in these types. A type such as
    /// i32 can be `M.Out` for many `M`, so it does not tell what `M` is.
    member private this.HiddenIn (types: Type list) id : Type option =
        let ids = set [ id ]

        let rec find t =
            match t with
            | MemberOf _ when this.Mentions ids t -> Some t
            | TupleOf types | JoinOf types | PackOf types -> List.tryPick find types
            | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> find t
            | NamedStruct id | NamedEnum id -> List.tryPick find id.Args
            | DynOf(bound, _) -> List.tryPick find (typesIn bound)
            | CFunction(parameters, result) -> List.tryPick find (parameters @ [ result ])
            | _ -> None

        if List.exists (isVisible id) types then None else List.tryPick find types

    /// The interface with its arguments that an implementation is for.
    member private this.BoundOf(implementation: Implementation) =
        match implementation.Bound with
        | Some bound -> bound
        | None ->
            let target, _, names = this.Target implementation.Block
            let bound = withTypeNames names (Some target) (fun () -> this.ResolveBound implementation.Interface)

            if not bound.Members.IsEmpty then
                fail implementation.Interface.Pos "the member types belong in the block, as in `type Item = i32`"

            implementation.Bound <- Some bound
            bound

    /// The member types that a written implementation states, as they are written.
    member private _.StatedMemberTypes(implementation: Implementation) : MemberStatement list =
        match implementation.Body with
        | Members members ->
            members |> List.choose (function TypeMember(name, typeParams, _, Some t) -> Some { Name = name; TypeParams = typeParams; Meaning = t } | _ -> None)
        | _ -> []

    /// The type parameters and the meaning of a member type that a written implementation states.
    member private this.StatedMemberType (implementation: Implementation) (stated: MemberStatement) : Type list * Type =
        let t = stated.Meaning

        match memberTypes.TryGetValue t with
        | true, known -> known
        | _ ->
            let target, _, names = this.Target implementation.Block
            if not (unfinishedMemberTypes.Add t) then fail implementation.Block.Target.Pos "a member type depends on itself"

            try
                // This happens only once, even if the type has a mistake.
                if not (memberParameters.ContainsKey t) then
                    this.CheckPacks false "a member type" stated.TypeParams
                    memberParameters[t] <- withTypeNames names (Some target) (fun () -> this.DeclareTypeParams names stated.TypeParams)

                let parameters, names = memberParameters[t]
                let meaning = withTypeNames names (Some target) (fun () -> this.ResolveVariable t)
                this.RefuseOwnedArgument t.Pos stated.Name.Text meaning
                memberTypes[t] <- (parameters, meaning)
                parameters, meaning
            finally
                unfinishedMemberTypes.Remove t |> ignore

    /// New type parameters that stand for any type arguments of a member type of `t`, with what the interface requires of them.
    /// They are always the same for one type, so that the meanings in several implementations can be compared.
    member private this.AnyArguments t (id: TypeId) (declared: MemberDeclaration) : Type list =
        let key = struct (t, id, declared.Name.Text)

        match anyArguments.TryGetValue key with
        | true, args -> args
        | _ ->
            let i = interfacesById[id.Id]
            let known = ref (List.zip (i.Self :: i.Id.Args) (t :: id.Args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList)
            for p in declared.TypeParameters do
                known.Value <- known.Value.Add(idOf p, this.CopyOf p (fun () -> known.Value))

            let args = declared.TypeParameters |> List.map (fun p -> known.Value[idOf p])
            anyArguments[key] <- args
            args

    /// The member types that a match for `source` gives an interface, for all their type arguments. These are the ones for `t`,
    /// so that several matches can be compared. One that is not known stays a member type of `source`.
    member private this.AllMembers t (id: TypeId) source (m: Match) : Type list =
        interfacesById[id.Id].Members
        |> List.map (fun declared ->
            let name, any = declared.Name.Text, this.AnyArguments t id declared
            m.Member name any |> Option.defaultValue (MemberOf(source, id, name, any)))

    /// The embedded field that an implementation with `via` uses: its number and its type.
    member private this.FieldOf (implementation: Implementation) (field: Name) =
        match this.Target implementation.Block with
        | NamedStruct id, _, _ ->
            let layout = layouts.Struct id

            match layout |> List.tryFindIndex (fun f -> f.Name = field.Text) with
            | Some i when List.contains i embedded[id.Id] ->
                useField field.Pos id None i layout[i].Type
                i, withoutConst layout[i].Type
            | Some _ -> fail field.Pos $"`{field.Text}` is not marked with `embed`"
            | None -> fail field.Pos $"`{id.Name}` has no field `{field.Text}`"
        | t, _, _ -> fail field.Pos $"{typeName t} has no fields"

    /// Another type parameter with the same requirements, in which `replaced` gives the meaning of type parameters.
    member private this.CopyOf p (replaced: unit -> Map<int, Type>) : Type =
        let id, name = newId (), (match p with Parameter(_, name) -> name | _ -> "")
        if maybeOwned.Contains(idOf p) then maybeOwned.Add id |> ignore
        requirements.Add(id, lazy (this.StatedFor p |> List.map (substituteBound (replaced ()))))
        Parameter(id, name)

    /// Another type parameter with the same requirements, for a parameter of an `implement` block that is not decided yet.
    /// Code inside of the block can use the block for a type that contains the parameter itself, which means something else.
    member private this.StandIn (block: ImplementBlock) p : Type =
        match standIns.TryGetValue(idOf p) with
        | true, standIn -> standIn
        | _ ->
            let all () =
                let _, parameters, _ = this.Target block
                parameters |> List.map (fun p -> idOf p, this.StandIn block p) |> Map.ofList |> argumentsAt 0

            match p with
            | PackOf [ ExpansionOf(_, pack) ] ->
                // All packs that belong together need their stand-ins at once.
                let copies = packs[pack] |> Seq.map (fun own -> own, this.CopyOf own all) |> Seq.toList
                let newPack = idOf (snd copies.Head)
                packs.Add(newPack, ResizeArray(List.map snd copies))
                for own, copy in copies do standIns[wholePack (idOf own)] <- packWith (idOf copy) (typeName own) newPack
                standIns[idOf p]
            | _ ->
                let standIn = this.CopyOf p all
                standIns[idOf p] <- standIn
                standIn

    /// Stand-ins for the type parameters of a block that are not decided yet. A pack has as many elements as the known packs that
    /// belong together with it. The first result gives the meaning of all type parameters.
    member private this.StandInsFor (block: ImplementBlock) (args: Map<int, Type>) (missing: Type list) : Map<int, Type> * Type list =
        let linked, others =
            missing |> List.partition (fun p -> match p with PackOf [ ExpansionOf(_, pack) ] -> (this.LinkedElements args pack).IsSome | _ -> false)

        let standIns = others |> List.map (this.StandIn block)
        let all = ref (List.fold2 (fun all p t -> Map.add (idOf p) t all) args others standIns)

        let elements =
            linked |> List.collect (fun p ->
                match p with
                | PackOf [ ExpansionOf(own, pack) ] -> this.NewElements all [ own ] (this.LinkedElements args pack).Value
                | _ -> [])

        all.Value, standIns @ elements

    /// Every way in which a type implements an interface, with any type arguments of the interface.
    member private this.Matches (interfaceId: int) (t: Type) : Match list =
        let nothing (_: string) (_: Type list) : Type option = None
        let builtIn = { Args = []; Open = []; Member = nothing; Reason = IsBuiltIn }
        let isNamed name = interfaceId <> functionInterface && interfaces[name].Id.Id = interfaceId
        let isAny names = List.exists isNamed names
        let implementsIt t = not (this.Matches interfaceId t).IsEmpty
        let is condition = if condition then [ builtIn ] else []
        let forParts = [ "Equal"; "Comparable"; "Hash"; "Display"; "Default" ]

        let known =
            match t with
            | TupleOf types when isNamed "Free" -> is (this.FreeingOfParts types = IsFreed)
            | ArrayOf(element, _) when isNamed "Free" -> is (implementsIt (withoutConst element))
            | Parameter _ | MemberOf _ ->
                this.RequiredOf t
                |> List.filter (fun bound -> bound.Interface.Id = interfaceId)
                |> List.map (fun bound ->
                    { Args = bound.Interface.Args
                      Open = []
                      // One that is not stated is known only as `T.Item`.
                      Member = fun name own -> memberIn bound name own |> Option.orElse (Some(MemberOf(t, bound.Interface, name, own)))
                      Reason = IsRequired })
            | IntegerType _ -> is (isAny forParts)
            | FloatingType _ -> is (isAny [ "Equal"; "Comparable"; "Display"; "Default" ])
            | BoolType -> is (isAny [ "Equal"; "Hash"; "Display"; "Default" ])
            | CharType -> is (isAny [ "Equal"; "Comparable"; "Hash"; "Display" ])
            | StringType -> is (isAny forParts)
            | PointerTo _ | CFunction _ -> is (isAny [ "Equal"; "Hash" ])
            | UnitType -> is (isAny forParts)
            | TupleOf types -> is (isAny forParts && List.forall (elementOf >> withoutConst >> implementsIt) types)
            | ArrayOf(element, _) when isAny [ "Iterable"; "IterableRef"; "IterableConstRef" ] ->
                match element with
                | Const _ when isNamed "IterableRef" -> []
                | _ ->
                    this.Matches interfaceId (SliceOf(withoutConst element, not (isNamed "IterableRef")))
                    |> List.map (fun m -> { m with Reason = IsBuiltIn })
            | ArrayOf(element, _) -> is (isAny [ "Equal"; "Hash"; "Display"; "Default" ] && implementsIt (withoutConst element))
            | JoinOf types when interfaceId <> functionInterface ->
                let i = interfacesById[interfaceId]

                if isAny [ "Equal"; "Free" ] then
                    is (List.forall implementsIt types)
                elif not (this.IsWholeDynamic i false) then
                    []
                else
                    let others = types.Tail |> List.map (fun other -> other, this.Matches interfaceId other)
                    let members source (m: Match) = this.AllMembers t { i.Id with Args = m.Args } source m

                    this.Matches interfaceId types.Head
                    |> List.filter (fun m ->
                        others
                        |> List.forall (fun (source, matches) ->
                            matches |> List.exists (fun other -> other.Args = m.Args && members source other = members types.Head m)))
                    |> List.filter (fun m ->
                        let bound = { Interface = { i.Id with Args = m.Args }; Members = [] }
                        this.WithRequired t bound |> List.tail |> List.forall (fun required -> this.Meets required t))
                    |> List.filter (fun m ->
                        // What a member type requires can lead back here.
                        let search = struct (t, { i.Id with Args = m.Args })

                        not (unfinishedJoins.Add search)
                        || (try
                                types |> List.forall (fun part -> (this.MisfitOf t part { i.Id with Args = m.Args }).IsNone)
                            finally
                                unfinishedJoins.Remove search |> ignore))
                    |> List.map (fun m -> { m with Reason = IsBuiltIn })
            | DynOf(bound, _) when interfaceId = functionInterface && bound.Interface.Id = interfaceId ->
                [ { builtIn with Args = bound.Interface.Args; Reason = IsDynamic } ]
            | DynOf(bound, isConst) when bound.Interface.Id <> functionInterface ->
                /// Whether every function of an interface and of what it requires can be called through the value.
                let isWhole (bound: Bound) =
                    this.WithRequired t bound |> List.forall (fun b -> this.IsWholeDynamic interfacesById[b.Interface.Id] isConst)

                [ for b in this.WithRequired t bound do
                      if b.Interface.Id = interfaceId && isWhole b then
                          { Args = b.Interface.Args
                            Open = []
                            Member = memberIn b
                            Reason = IsDynamic } ]
            | NamedStruct id when interfaceId = functionInterface && callables.ContainsKey id.Id ->
                let c = callables[id.Id]
                let args = List.zip c.TypeParameters id.Args |> Map.ofList
                [ { builtIn with Args = c.Parameters @ [ c.Result ] |> List.map (substitute args); Reason = IsCallable } ]
            | NamedStruct id when layouts.IsBits id.Id && isNamed "core_AtomicValue" -> [ builtIn ]
            | NamedStruct id when isNamed "Display" && formatted.ContainsKey id.Id -> [ { builtIn with Reason = IsFormatted id.Id } ]
            | _ -> []

        let written =
            match implementations.TryGetValue interfaceId with
            | true, list when known.IsEmpty || (match t with Parameter _ | MemberOf _ -> true | _ -> false) ->
                [ for implementation in list do
                      match this.Applies implementation.Block t with
                      | Some args ->
                          let _, parameters, _ = this.Target implementation.Block
                          let isOpen p = not (args.ContainsKey(idOf p))
                          let all, standIns = this.StandInsFor implementation.Block args (List.filter isOpen parameters)

                          { Args = (this.BoundOf implementation).Interface.Args |> List.map (substitute all)
                            Open = standIns
                            Member = this.DeclaredMember implementation all
                            Reason = Declared(implementation, args) }
                      | None -> () ]
            | _ -> []

        // A type parameter stands for some type, so a requirement says more than a block for many types. The block still
        // counts for other type arguments of the interface, as in `T * Vec2<T>` if `T` requires only `T * T`.
        known @ (written |> List.filter (fun w -> known |> List.forall (fun k -> w.Open.IsEmpty && w.Args <> k.Args)))

    /// A member type of an implementation, with the given arguments for the type parameters of its block, and with its own ones.
    member private this.DeclaredMember (implementation: Implementation) (args: Map<int, Type>) name (own: Type list) =
        match implementation.Body with
        | Via field ->
            let _, inner = this.FieldOf implementation field
            Some(this.MemberType (substitute args inner) (substituteBound args (this.BoundOf implementation)).Interface name own)
        | _ ->
            this.StatedMemberTypes implementation
            |> List.tryFindBack (fun stated -> stated.Name.Text = name)
            |> Option.bind (fun stated ->
                let parameters, meaning = this.StatedMemberType implementation stated

                // A different number is reported at the implementation.
                if parameters.Length <> own.Length then None
                else
                    // Both kinds of type parameters are replaced in one step, because the arguments can contain the ones of the block.
                    let all = List.fold2 (fun all p t -> Map.add (idOf p) t all) args parameters own
                    Some(substitute all meaning))

    /// All type arguments of a block, if `wanted` is what it implements. `args` are the ones that the type decides.
    member private this.ArgumentsFor (implementation: Implementation) (args: Map<int, Type>) (wanted: TypeId) : Map<int, Type> option =
        let _, parameters, _ = this.Target implementation.Block
        let known, missing = parameters |> List.partition (fun p -> args.ContainsKey(idOf p))
        // The types in `args` and `wanted` can contain the type parameters of the block themselves.
        let inUse, unknown = this.StandInsFor implementation.Block args missing
        // What the stand-ins require mentions the other stand-ins.
        let outer = known |> List.map (fun p -> idOf (this.StandIn implementation.Block p), args[idOf p]) |> Map.ofList
        let solver = solverFor outer unknown
        let pattern = (this.BoundOf implementation).Interface.Args |> List.map (substitute inUse)
        // The requirements can decide what neither the type nor the interface mentions.
        solver.Learn(List.map2 (fun p t -> Same(p, t)) pattern wanted.Args)

        if pattern |> List.map solver.Now <> wanted.Args then None
        else
            let all =
                missing
                |> List.fold (fun all p ->
                    let t = solver.Now inUse[idOf p]
                    if solver.IsOpen t then all else Map.add (idOf p) t all) args

            this.Search (implementation.Block, Some wanted, List.ofSeq all.Values) (fun () ->
                if this.MeetsRequirements solver then Some all else None)

    /// Searches for an implementation. There is none if the search depends on itself, or if it leads to others without end.
    member private _.Search search (find: unit -> Map<int, Type> option) =
        let _, interfaceId, types = search
        let args = match interfaceId with Some id -> id.Args | None -> []

        // The first search has no limit, because the program itself has written its types.
        if searches.Count >= 256 || searches.Count > 0 && List.exists isHuge (args @ types) then isEndless <- true

        if isEndless || not (searches.Add search) then
            None
        else

        try
            let result = find ()
            if isEndless then None else result
        finally
            searches.Remove search |> ignore
            if searches.Count = 0 then isEndless <- false

    /// The implementations of an interface with the given arguments that a type has.
    member private this.Find (wanted: TypeId) t : Match list =
        this.Matches wanted.Id t
        |> List.choose (fun m ->
            if m.Open.IsEmpty then
                if m.Args = wanted.Args then Some m else None
            else
                match m.Reason with
                | Declared(implementation, args) ->
                    this.ArgumentsFor implementation args wanted
                    |> Option.map (fun all ->
                        { Args = wanted.Args; Open = []; Member = this.DeclaredMember implementation all; Reason = Declared(implementation, all) })
                | _ -> None)

    /// The most specific ones. There are several if none of them is more specific than the others.
    member private this.MostSpecific(matches: Match list) =
        let isMoreSpecific a b =
            match a.Reason, b.Reason with
            | Declared(a, _), Declared(b, _) when a = b -> true
            | Declared(a, _), Declared(b, _) -> this.Covers b a
            | _ -> true

        match matches with
        | [] | [ _ ] -> matches
        | _ ->
            match matches |> List.filter (fun m -> matches |> List.forall (isMoreSpecific m)) with
            | [] -> matches
            | best -> best

    /// Whether an implementation applies to every type that another one applies to.
    member private this.Covers (general: Implementation) (special: Implementation) =
        let target, _, _ = this.Target special.Block
        let wanted = (this.BoundOf special).Interface

        match this.Applies general.Block target with
        | None -> false
        | Some args -> (this.ArgumentsFor general args wanted).IsSome

    /// Whether a function with the types `own` can be used where the types `wanted` are needed. The last type is the result.
    /// They are the same, except where a parameter needs a `Never`, which converts to every type, and where the function only
    /// reads through a pointer or a slice that could also change something.
    member private _.CanStandFor (wanted: Type list) (own: Type list) =
        let rec hasNoValue t =
            match withoutConst t with
            | NeverType -> true
            | TupleOf types -> List.exists hasNoValue types
            | PointerTo(t, _) -> hasNoValue t
            | _ -> false

        let rec accepts wanted own =
            match withoutConst wanted, withoutConst own with
            | wanted, own when wanted = own -> true
            | NeverType, _ -> true
            | TupleOf a, TupleOf b -> a.Length = b.Length && List.forall2 accepts a b
            | NamedEnum a, NamedEnum b when a.Id = b.Id && (a.Id = optionId || a.Id = resultId) -> List.forall2 accepts a.Args b.Args
            // An address stays the same, so what it refers to cannot convert.
            | PointerTo(a, isConst), PointerTo(b, other) -> isConst = other && hasNoValue a && accepts a b
            | _ -> false

        let acceptsParameter wanted own =
            match withoutConst wanted, withoutConst own with
            | PointerTo(a, false), PointerTo(b, true) -> accepts (PointerTo(a, true)) (PointerTo(b, true))
            | SliceOf(a, false), SliceOf(b, true) -> a = b
            | wanted, own -> accepts wanted own

        if wanted.Length <> own.Length then
            false
        else
            let parameters, result = List.splitAt (wanted.Length - 1) wanted
            let ownParameters, ownResult = List.splitAt (own.Length - 1) own

            List.forall2 acceptsParameter parameters ownParameters
            // Nothing can call a function if a parameter has no values, so its result does not matter.
            && (result = ownResult || List.exists hasNoValue parameters && List.forall2 accepts result ownResult)

    member private this.Meets (bound: Bound) t =
        let t = withoutConst t

        t = NeverType
        || bound.Interface.Id = functionInterface
           && this.Matches functionInterface t |> List.exists (fun m -> this.CanStandFor bound.Interface.Args m.Args)
        || (this.Find bound.Interface t
            |> this.MostSpecific
            |> List.exists (fun m ->
                bound.Members
                |> List.forall (fun ((name, own), wanted) ->
                    m.Member name own = Some wanted
                    && (this.States t bound.Interface name own || (this.UnmetArgument t bound.Interface name own).IsNone))))

    /// Whether a type parameter has a requirement that states this member type. The type that it stands for is checked, so the
    /// arguments of the member type fit.
    member private this.States t (id: TypeId) name (own: Type list) =
        this.RequiredOf t |> List.exists (fun bound -> bound.Interface = id && (memberIn bound name own).IsSome)

    /// Finds a type argument of a member type of `t` that does not implement what the interface requires, and this requirement.
    member private this.UnmetArgument t (id: TypeId) name (own: Type list) : (Type * Bound) option =
        if own.IsEmpty then
            None
        else
            let i = interfacesById[id.Id]
            let declared = this.DeclarationOf id name
            let args = List.zip (i.Self :: i.Id.Args @ declared.TypeParameters) (t :: id.Args @ own) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList

            List.zip declared.TypeParameters own
            |> List.tryPick (fun (p, arg) ->
                this.StatedFor p
                |> List.map (substituteBound args)
                |> List.tryFind (fun required -> not (this.Meets required arg))
                |> Option.map (fun required -> arg, required))

    /// Explains why a type does not meet a requirement that states a member type, if an argument of the member type is the reason.
    member private this.UnmetReason (bound: Bound) t =
        if bound.Interface.Id = functionInterface || (this.Find bound.Interface t).IsEmpty then
            ""
        else
            bound.Members
            |> List.tryPick (fun ((name, own), _) -> this.UnmetArgument t bound.Interface name own |> Option.map (fun found -> (name, own), found))
            |> Option.map (fun (m, (arg, required)) ->
                $", because `{memberName m}` needs a type that implements `{boundName required}`, but {typeName arg} does not")
            |> Option.defaultValue ""

    /// The same for what the implementation requires. It can require less than the interface.
    member private this.UnmetByImplementation t (id: TypeId) name (own: Type list) : (Type * Bound) option =
        match this.Find id t |> this.MostSpecific, t with
        | { Reason = Declared(implementation, decided) } :: _, _ ->
            let args = this.ArgumentsFor implementation decided id |> Option.defaultValue decided

            match implementation.Body with
            | Via field ->
                let _, inner = this.FieldOf implementation field
                this.UnmetByImplementation (substitute args inner) id name own
            | _ ->
                this.StatedMemberTypes implementation
                |> List.tryFindBack (fun stated -> stated.Name.Text = name)
                |> Option.bind (fun stated ->
                    let parameters, _ = this.StatedMemberType implementation stated

                    // A different number is reported at the implementation.
                    if parameters.Length <> own.Length then None
                    else
                        let all = List.fold2 (fun all p t -> Map.add (idOf p) t all) args parameters own

                        List.zip parameters own
                        |> List.tryPick (fun (p, arg) ->
                            this.StatedFor p
                            |> List.map (substituteBound all)
                            |> List.tryFind (fun required -> not (this.Meets required arg))
                            |> Option.map (fun required -> arg, required)))
        | _, JoinOf types -> types |> List.tryPick (fun part -> this.UnmetByImplementation part id name own)
        | _ -> this.UnmetArgument t id name own

    /// Explains why `t` cannot have the member types of another type, which implements the interface. `Self` is `t` instead of
    /// that type, so what the interface requires with `Self` can be wrong for it.
    member private this.MisfitOf t source (id: TypeId) : string option =
        let i = interfacesById[id.Id]
        let self = set [ idOf i.Self ]

        i.Members
        |> List.tryPick (fun declared ->
            let name = declared.Name.Text
            let any = this.AnyArguments t id declared

            match this.UnmetByImplementation source id name any with
            | Some(arg, required) ->
                Some $"`{typeName arg}` of `{name}` must implement `{boundName required}` for {typeName source}, but not for {typeName t}"
            | None ->
                let args = List.zip (i.Self :: i.Id.Args @ declared.TypeParameters) (t :: id.Args @ any) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
                let meaning = this.MemberType source id name any

                this.RequiredOfMember i declared
                // The other requirements are true for the same type, unless they depend on what the type parameters require.
                |> List.filter (fun required -> not any.IsEmpty || typesIn required |> List.exists (this.Mentions self))
                |> List.map (substituteBound args)
                |> List.tryFind (fun required -> not (this.Meets required meaning))
                |> Option.map (fun required -> $"`{name}` must implement `{boundName required}`, but {typeName meaning} does not"))

    /// What an automatic implementation of `Free` does with a field of a type.
    member private this.FreeingOf t : Freeing =
        match withoutConst t with
        | NeverType -> IsIgnored
        | t when isBuiltIn "Free" t -> IsFreed
        | Parameter _ | MemberOf _ -> MayNeedFree
        | ArrayOf(element, _) -> this.FreeingOfContents [ element ]
        | TupleOf types | JoinOf types -> this.FreeingOfContents types
        // The number of elements is not known, and one element would be freed itself, and not as a part of a tuple.
        | ExpansionOf(t, _) -> if this.FreeingOf t = IsIgnored then IsIgnored else MayNeedFree
        | NamedEnum id when id.Id = optionId || id.Id = resultId -> this.FreeingOfContents id.Args
        | t when isOwned t || this.IsFreedForOthers t -> MayNeedFree
        | _ -> IsIgnored

    /// The same for a type that does not implement `Free` itself, but contains others.
    member private this.FreeingOfContents types =
        if types |> List.forall (fun t -> this.FreeingOf t = IsIgnored) then IsIgnored else MayNeedFree

    /// What an automatic implementation does for all of its fields together.
    member private this.FreeingOfParts types =
        let all = types |> List.map this.FreeingOf
        if List.contains MayNeedFree all then MayNeedFree
        elif List.contains IsFreed all then IsFreed
        else IsIgnored

    /// Whether a struct or an enum implements `Free` for some other type arguments.
    member private this.IsFreedForOthers t =
        match t with
        | NamedStruct id | NamedEnum id when not id.Args.IsEmpty ->
            implementations[interfaces["Free"].Id.Id]
            |> Seq.exists (fun implementation ->
                match this.Target implementation.Block with
                | (NamedStruct other | NamedEnum other), _, _ -> other.Id = id.Id
                | _ -> false)
        | _ -> false

    /// Whether the types that a solver found so far are what the type parameters require.
    member private _.MeetsRequirements(solver: Solver) =
        solver.Found |> Map.forall (fun id t -> not (isOwned t) || maybeOwned.Contains id) && Seq.isEmpty solver.Unmet

    /// The member type of a type, which stays a `MemberOf` if the type is a type parameter. For `Never`, it is `Never`, unless
    /// a block for every type says something else.
    ///
    /// The meaning can contain other member types, which this replaces as well. If they never end, it stops at a limit, and the
    /// type stays a `MemberOf`. `RequireEnd` reports it.
    member private this.MemberType t (id: TypeId) name (own: Type list) : Type =
        let unknown = MemberOf(t, id, name, own)

        if layouts.Endless.Count > 0 && layouts.Endless.Contains unknown then
            hasNoEnd <- replacing > 0
            unknown
        else

        let matches =
            // The search has limits of its own, and the member types that it needs do not lead to this one.
            let outer = struct (replacing, replaced, hasNoEnd)
            replacing <- 0

            try
                this.Find id t |> this.MostSpecific
            finally
                let struct (depth, total, isEndless) = outer
                replacing <- depth
                replaced <- total
                hasNoEnd <- isEndless

        let isFirst = (replacing = 0)

        if isFirst then
            replaced <- 0
            hasNoEnd <- false

        replaced <- replaced + 1
        // The program itself has written the first one.
        if not isFirst && (replacing >= 64 || replaced > 10000 || List.exists isHuge (t :: own)) then hasNoEnd <- true

        if hasNoEnd then
            unknown
        else

        replacing <- replacing + 1

        let meaning =
            try
                matches
                |> List.tryPick (fun m -> m.Member name own)
                |> Option.defaultWith (fun () -> if t = NeverType then NeverType else unknown)
            finally
                replacing <- replacing - 1

        if hasNoEnd || isHuge meaning then
            if isFirst then layouts.Endless.Add unknown |> ignore
            hasNoEnd <- not isFirst
            unknown
        else
            meaning

    /// What an implementation around the code states for `Self.Item`. For a member type with type parameters, this is a
    /// `MemberOf`, whose meaning depends on the arguments.
    member private _.StatedForSelf(name: string) : (Type * bool) option =
        match typeNames.TryFind $"Self.{name}", typeNames.TryFind $"Self.{name}<>" with
        | Some t, _ -> Some(t, false)
        | _, Some t -> Some(t, true)
        | _ -> None

    /// `Self.Item`, where `Self` is `t`
    member private this.MemberOfSelf t (part: PathPart) : Type =
        let name = part.Part

        match this.StatedForSelf name.Text with
        | None -> this.MemberNamed t part
        | Some(stated, isFamily) ->
            // The block around this has such a member, so it is the last one with it that starts before.
            statedMembers
            |> Seq.filter (fun (start, other) -> other.Text = name.Text && start <= name.Pos)
            |> Seq.sortBy fst
            |> Seq.tryLast
            |> Option.iter (fun (_, other) -> symbols.Use name.Pos (symbol MemberTypeSymbol other))

            match stated with
            | MemberOf(owner, id, _, _) when isFamily -> this.MemberWith name owner id (this.PathArguments part)
            | _ when not part.Args.IsEmpty -> fail name.Pos $"`{name.Text}` has no type parameters"
            | _ -> stated

    /// A member type of an interface that `t` implements, with its type arguments as they are written.
    member private this.MemberWith (name: Name) t (id: TypeId) (args: Type list) : Type =
        let i = interfacesById[id.Id]
        let owner = List.zip (i.Self :: i.Id.Args) (t :: id.Args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
        this.UseMember name id owner args (this.States t id name.Text args)
        let t = this.MemberType t id name.Text args
        this.RequireEndOfWritten name.Pos t
        t

    member private this.OfferMemberTypes t : Offer list =
        [ for i in interfaces.Values do
              if not i.Members.IsEmpty && not (this.Matches i.Id.Id t).IsEmpty then yield! this.OffersOf i ]

    /// `T.Item`, or `T.Of<i32>`
    member private this.MemberNamed t (part: PathPart) : Type =
        let name = part.Part

        if symbols.IsCursor name.Text then
            symbols.Place <- MemberName

            symbols.Offer(fun () -> this.OfferMemberTypes t)

        let candidates =
            [ if interfacesWith.ContainsKey name.Text then
                  for i in interfacesWith[name.Text] do
                      if declares name i then
                          for m in this.Matches i.Id.Id t |> List.distinctBy _.Args do
                              { i.Id with Args = m.Args }, m.Open ]

        match candidates with
        | [ id, _ :: _ ] ->
            fail name.Pos $"{typeName t} implements `{boundName { Interface = id; Members = [] }}` for more than one type, so it is not known here which `{name.Text}` this is"
        | [ id, [] ] ->
            symbols.Use name.Pos (symbol MemberTypeSymbol (this.DeclarationOf id name.Text).Name)
            this.MemberWith name t id (this.PathArguments part)
        | [] when t = NeverType && interfacesWith.ContainsKey name.Text && interfacesWith[name.Text] |> Seq.exists (declares name) ->
            // It implements every interface, and all of its member types are `Never`.
            let args = this.PathArguments part
            let fits (i: InterfaceInfo) = (this.DeclarationOf i.Id name.Text).TypeParameters.Length = args.Length
            let all = interfacesWith[name.Text] |> Seq.filter (declares name) |> Seq.toList
            let i = all |> List.tryFind fits |> Option.defaultValue all.Head
            symbols.Use name.Pos (symbol MemberTypeSymbol (this.DeclarationOf i.Id name.Text).Name)
            // What this interface requires does not matter, because another one can have the same member type.
            this.UseMember name i.Id Map.empty args true
            NeverType
        | [] -> fail name.Pos $"{typeName t} has no member type `{name.Text}`"
        | _ -> fail name.Pos $"{typeName t} has several member types `{name.Text}`, because it implements several interfaces with one"

    /// The functions of an interface with a name. One with default values stands for several.
    member private this.InterfaceFunctions (i: InterfaceInfo) name : FunctionInfo list =
        i.Functions |> List.filter (fun f -> f.Name.Text = name) |> List.collect (this.Signatures(InInterface i))

    member private _.IsFree(info: FunctionInfo) = info.Owner = Some interfaces["Free"].Self

    /// Whether a function of an interface takes or returns another `Self`, or its type parameters require something of `Self`,
    /// as in `F: fn(Self)`. A member type of `Self` does not count.
    member private this.HasOtherSelf(info: FunctionInfo) =
        let self = idOf info.Owner.Value

        let rec mentionsSelf t =
            match t with
            | MemberOf(Parameter(id, _), interfaceId, _, args) when id = self -> List.exists mentionsSelf (interfaceId.Args @ args)
            | Parameter(id, _) -> id = self
            | TupleOf types | JoinOf types | PackOf types -> List.exists mentionsSelf types
            | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> mentionsSelf t
            | MemberOf(t, interfaceId, _, args) -> mentionsSelf t || List.exists mentionsSelf (interfaceId.Args @ args)
            | NamedStruct id | NamedEnum id -> List.exists mentionsSelf id.Args
            | DynOf(bound, _) -> boundMentionsSelf bound
            | CFunction(parameters, result) -> List.exists mentionsSelf (result :: parameters)
            | _ -> false

        and boundMentionsSelf bound = List.exists mentionsSelf (typesIn bound)

        let own = info.TypeParameters |> List.skip (info.TypeParameters.Length - info.OwnTypeParameters)
        let others = if info.IsMethod then info.Parameters.Tail else info.Parameters

        List.exists (snd >> mentionsSelf) others
        || mentionsSelf (this.ResultOf info.Name.Pos info)
        || own |> List.exists (this.StatedFor >> List.exists boundMentionsSelf)

    /// Whether a function of an interface can be called through a `dyn` value, or a `dyn const` value. `free` cannot, because
    /// such a value refers to something that something else owns. Another `Self` would have an unknown type.
    member private this.IsDynamic (info: FunctionInfo) isConst =
        info.IsMethod
        && not (this.IsFree info)
        && info.OwnTypeParameters = 0
        && not (this.HasOtherSelf info)
        && (not isConst || (match snd info.Parameters.Head with PointerTo(_, false) -> false | _ -> true))

    /// Whether every function can be called through a `dyn` value. One with a body and type parameters is an ordinary
    /// function for it.
    member private this.IsWholeDynamic (i: InterfaceInfo) isConst =
        i.Functions
        |> List.collect (this.Signatures(InInterface i))
        |> List.forall (fun info ->
            this.IsDynamic info isConst
            || (info.OwnTypeParameters > 0 && info.IsMethod && not info.Body.IsMissing))

    /// The functions in the tables of a `dyn` type, each with its interface.
    member private this.TableFunctions t (bound: Bound) : (TypeId * FunctionInfo) list =
        [ for b in this.WithRequired t bound do
              let i = interfacesById[b.Interface.Id]

              for info in i.Functions |> List.collect (this.Signatures(InInterface i)) do
                  if this.IsDynamic info false then b.Interface, info ]

    /// The functions of an interface that a type implements, as candidates for a call.
    member private this.CandidatesOf (i: InterfaceInfo) t name : Candidate list =
        let bind args = List.zip (i.Self :: i.Id.Args) (t :: args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList

        let throughDyn =
            match t with
            | DynOf(bound, _) when bound.Interface.Id <> functionInterface ->
                [ for b in this.WithRequired t bound do
                      if b.Interface.Id = i.Id.Id then
                          for info in this.InterfaceFunctions i name do
                              if this.IsDynamic info false then
                                  { Info = info; Given = []; Bound = bind b.Interface.Args; Open = []; Empty = [] } ]
            | _ -> []

        let found =
            [ for m in this.Matches i.Id.Id t |> List.distinctBy (fun m -> m.Args, m.Open) do
                  /// What the requirements of the open type parameters can mention.
                  let known =
                      match m.Reason with
                      | Declared(implementation, args) when not m.Open.IsEmpty ->
                          let _, parameters, _ = this.Target implementation.Block
                          [ for p in parameters do
                                match args.TryFind(idOf p) with
                                | Some t -> idOf (this.StandIn implementation.Block p), t
                                | None -> () ]
                      | _ -> []

                  for info in this.InterfaceFunctions i name do
                      if not (throughDyn |> List.exists (fun c -> c.Info.Id = info.Id)) then
                          { Info = info; Given = []; Bound = known |> List.fold (fun all (id, t) -> Map.add id t all) (bind m.Args); Open = m.Open; Empty = [] } ]

        throughDyn @ found

    member private this.InterfaceCandidates t (name: Name) : Candidate list =
        match interfacesWith.TryGetValue name.Text with
        | true, list ->
            [ for i in list do
                  // What a type parameter requires, or what a `dyn` type names, can always be called.
                  let isKnown = (match t with Parameter _ | MemberOf _ | DynOf _ -> true | _ -> false)
                  if isKnown || this.IsInScope name.Pos (Modules.moduleOf i.Name.Text) then yield! this.CandidatesOf i t name.Text ]
        | _ -> []

    /// Whether the methods that a module adds to types can be called at a position. The program must import the module.
    member private _.IsInScope pos owner = owner = "" || pos < 0 || (program.Scopes.Visible(moduleAt pos)).Contains owner

    /// Explains that a method exists, but in a module that is not imported.
    member private this.ImportHint t (name: Name) =
        let fromBlocks =
            match methods.TryGetValue name.Text with
            | true, list -> [ for block, _ in list do if (this.Applies block t).IsSome then moduleAt block.Target.Pos ]
            | _ -> []

        let fromInterfaces =
            match interfacesWith.TryGetValue name.Text with
            | true, list ->
                [ for i in list do
                      if i.Functions |> List.exists (fun f -> f.Name.Text = name.Text) && not (this.Matches i.Id.Id t).IsEmpty then
                          Modules.moduleOf i.Name.Text ]
            | _ -> []

        match fromBlocks @ fromInterfaces |> List.filter (fun m -> not (this.IsInScope name.Pos m)) with
        | m :: _ -> $". The module `{m}` adds one, so import it"
        | [] -> ""

    /// Whether a `dyn` type is for an interface, or for one that requires it.
    member private this.IsNamedBy (bound: Bound) (i: InterfaceInfo) =
        bound.Interface.Id <> functionInterface
        && this.WithRequired (DynOf(bound, false)) bound |> List.exists (fun b -> b.Interface.Id = i.Id.Id)

    /// The declaration of a function of an interface, for the functions that the compiler writes.
    member private this.Declaration(info: FunctionInfo) : TypedFunction =
        { Id = info.Id
          Name = info.Name.Text
          Pos = info.Name.Pos
          TypeParameters = info.TypeParameters |> List.map idOf
          Parameters = info.Parameters |> List.map (fun (name, t) -> newVariable name t false)
          Result = this.ResultOf info.Name.Pos info
          Linkage = OnlyHere
          Section = None
          IsInline = None
          IsShared = false
          Body = None }

    /// What a call of a function means for the actual types.
    member private this.Meaning pos id (typeArgs: Type list) (args: TypedExpr list) : Meaning =
        match interfaceOf.TryGetValue id with
        | false, _ -> Ordinary args
        | true, i ->
            let info = infos[id]
            let self = typeArgs.Head
            let own = typeArgs |> List.skip (1 + i.Id.Args.Length)
            let result = this.ResultOf pos info |> substitute (List.zip (List.map idOf info.TypeParameters) typeArgs |> Map.ofList)

            /// The arguments for a function that expects a pointer to the `dyn` value.
            let withPointer () =
                match args.Head.Type, snd info.Parameters.Head with
                | DynOf _, PointerTo(_, isConst) ->
                    typed (AddressOf(typed (Temporary args.Head) self pos)) (PointerTo(self, isConst)) pos :: args.Tail
                | _ -> args

            /// The function of the implementation that the type uses.
            let implemented (args: TypedExpr list) =
                match this.Find { i.Id with Args = typeArgs.Tail |> List.take i.Id.Args.Length } self |> this.MostSpecific with
                // `Never` has no values, so only a function without a receiver could run.
                | [] when self = NeverType ->
                    let message = typed (StringValue $"`Never` has no function `{info.Name.Text}`") StringType pos
                    Instead(typed (Sequence(List.map Evaluate args, typed (Panic message) NeverType pos)) NeverType pos)
                | [] -> fail pos $"{typeName self} does not implement `{i.Name.Text}`"
                | [ { Reason = Declared(implementation, blockArgs) } ] ->
                    match implementation.Body with
                    | Members _ ->
                        match (this.FunctionsOf implementation).TryFind id with
                        | Some f ->
                            let _, parameters, _ = this.Target implementation.Block
                            Other(f.Id, (parameters |> List.map (fun p -> blockArgs[idOf p])) @ own, args)
                        | None -> Ordinary args
                    | Automatic -> Meaning.Written(fun () -> Derive.write core.Value i.Name.Text (this.Declaration info) typeArgs)
                    | Via field ->
                        let index, inner = this.FieldOf implementation field
                        let inner = substitute blockArgs inner
                        let part = typed (Part(throughPointer args.Head, index)) inner pos

                        let receiver =
                            match args.Head.Type with
                            | PointerTo(_, isConst) -> typed (AddressOf part) (PointerTo(inner, isConst)) pos
                            | _ -> part

                        Other(id, inner :: typeArgs.Tail, receiver :: args.Tail)
                | [ { Reason = IsBuiltIn } ] ->
                    match self with
                    | IntegerType _ | FloatingType _ | BoolType | CharType | StringType | PointerTo _ | CFunction _ when i.Name.Text = "Equal" ->
                        Instead(typed (Compare(Equal, throughPointer args[0], throughPointer args[1])) BoolType pos)
                    | _ when not own.IsEmpty -> Ordinary args
                    | _ -> Meaning.Written(fun () -> Derive.write core.Value i.Name.Text (this.Declaration info) typeArgs)
                | [ { Reason = IsFormatted typeId } ] ->
                    match self with
                    | NamedStruct type' -> Other(formatted[typeId], type'.Args, args)
                    | _ -> failwith "a formatted literal is a struct"
                | [ _ ] -> failwith "the types of a copy are known"
                | _ ->
                    fail pos $"several implementations of `{i.Name.Text}` apply to {typeName self}, and none is more specific than the others"

            match self with
            | DynOf(bound, _) when this.IsNamedBy bound i ->
                if this.IsDynamic info false then
                    let value = throughPointer args.Head
                    let wanted = typeArgs.Tail |> List.take i.Id.Args.Length
                    let slot = this.TableFunctions self bound |> List.findIndex (fun (owner, other) -> other.Id = id && owner.Args = wanted)
                    Instead(typed (CallTable(value, slot, args.Tail)) result pos)
                elif info.Body.IsMissing then
                    // A block for many types can implement it for the `dyn` type.
                    implemented (withPointer ())
                else
                    Ordinary(withPointer ())
            | _ -> implemented args

    member private _.MeaningOfValue (callee: TypedExpr) (args: TypedExpr list) result : TypedKind =
        match callee.Type with
        | NamedStruct id ->
            let c = callables[id.Id]
            let inCopy = substitute (List.zip c.TypeParameters id.Args |> Map.ofList)
            let typeArgs = c.TypeArgs |> List.map inCopy

            let args =
                List.zip args c.Parameters
                |> List.map (fun (arg, own) ->
                    match arg.Type, inCopy own with
                    // The function only reads through it.
                    | (PointerTo(_, false) | SliceOf(_, false)), (PointerTo(_, true) | SliceOf(_, true) as own) when convertsTo arg.Type own -> convert arg own
                    | _ -> arg)

            if c.TakesSelf then
                CallFunction(c.Function, typeArgs, callee :: args)
            else
                let call = CallFunction(c.Function, typeArgs, args)
                if isPlace callee || callee.Kind.IsBuild then call
                else Sequence([ Evaluate callee ], typed call result callee.Pos)
        | DynOf _ -> CallTable(callee, 0, args)
        | t -> failwith $"{typeName t} cannot be called"

    member private this.TableFor (bound: Bound) t : (unit -> TypedFunction) list =
        match bound with
        | FunctionBound(parameters, result) ->
            let variable name t : Variable = { Id = newId (); Name = name; Type = t; CanChange = false; IsGlobal = false }

            [ fun () ->
                  let self = variable "self" (PointerTo(UnitType, true))
                  let rest = parameters |> List.map (variable "value")
                  let read (v: Variable) = typed (Read v) v.Type -1
                  let value = typed (Follow(typed (CastAddress(read self)) (PointerTo(t, true)) -1)) t -1

                  { Id = 0
                    Name = "call"
                    Pos = -1
                    TypeParameters = []
                    Parameters = self :: rest
                    Result = result
                    Linkage = OnlyHere
                    Section = None
                    IsInline = None
                    IsShared = false
                    Body = Some(typed (CallValue(value, List.map read rest)) result -1) } ]
        | _ ->
            this.TableFunctions t bound
            |> List.map (fun (owner, info) () -> Derive.throughTable core.Value (this.Declaration info) (t :: owner.Args))

    /// The default values of the fields of an actual type.
    member private this.DefaultValues (id: TypeId) variant : TypedExpr option list =
        let layout = if (match types.TryGetValue id.Name with | true, StructDeclaration _ -> true | _ -> false) then layouts.Struct id else (layouts.Enum id |> List.item variant).Fields

        match fieldDefaults.TryGetValue((id.Id, variant)) with
        | true, defaults ->
            let outer = enclosing
            enclosing <- []

            try
                List.zip layout defaults
                |> List.map (fun (f, value) ->
                    value
                    |> Option.map (fun value -> withTypeNames (this.TypeNamesOf id) None (fun () -> this.Expect (emptyScope ()) f.Type value)))
            finally
                enclosing <- outer
        | _ -> layout |> List.map (fun _ -> None)

    /// The functions of a written implementation, by the id of the function of the interface. This checks that they match.
    member private this.FunctionsOf(implementation: Implementation) : Map<int, FunctionInfo> =
        match implementation.Functions, implementation.Body with
        | Some functions, _ -> functions
        | None, Members members ->
            let bound = this.BoundOf implementation
            let i = interfacesById[bound.Interface.Id]
            let target, _, _ = this.Target implementation.Block
            let args = List.zip (i.Self :: i.Id.Args) (target :: bound.Interface.Args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList

            let functions =
                [ for m in members do
                      match m with
                      | FunctionMember(_, _, f) ->
                          let info =
                              match this.Signatures (InImplementation implementation) f with
                              | [ info ] -> info
                              | _ -> fail f.Name.Pos "a default value belongs in the interface, not in the implementation"

                          let declared = this.InterfaceFunctions i f.Name.Text
                          let ownOf (info: FunctionInfo) = info.TypeParameters |> List.skip (info.TypeParameters.Length - info.OwnTypeParameters)

                          /// The types of the declaration in the interface, for this implementation.
                          let expected (d: FunctionInfo) =
                              let own = List.zip (ownOf d) (ownOf info) |> List.map (fun (p, t) -> idOf p, t)
                              let args = own |> List.fold (fun args (id, t) -> Map.add id t args) args
                              args, d.Parameters |> List.map (snd >> substitute args)

                          let matching =
                              declared
                              |> List.filter (fun d ->
                                  d.OwnTypeParameters = info.OwnTypeParameters
                                  && d.IsMethod = info.IsMethod
                                  && d.TakesPack = info.TakesPack
                                  && List.forall2 (fun (a: Type) (b: Type) -> a.IsPackOf = b.IsPackOf) (ownOf d) (ownOf info)
                                  && snd (expected d) = List.map snd info.Parameters)

                          match matching, declared with
                          | d :: _, _ ->
                              if not d.Body.IsMissing && d.OwnTypeParameters > 0 then
                                  fail f.Name.Pos $"`{f.Name.Text}` has type parameters and a body in `{i.Name.Text}`, so it cannot be replaced"

                              let args, _ = expected d
                              let result = this.ResultOf f.Name.Pos d |> substitute args

                              match f.Result, info.Result with
                              | Some written, Some t when t <> result ->
                                  fail written.Pos $"`{f.Name.Text}` returns {typeName result} in `{i.Name.Text}`, but {typeName t} here"
                              | _ -> info.Result <- Some result

                              // The implementation cannot require more than the interface says.
                              // The copies require what the interface says, for the type arguments of this implementation.
                              let known, _ = this.CopiesOf (ownOf d) args
                              let copies = List.zip (ownOf info) (ownOf d) |> List.map (fun (own, p) -> idOf own, known[idOf p]) |> Map.ofList |> argumentsAt 0

                              for own in ownOf info |> List.map oneOf do
                                  for bound in this.RequiredOf own do
                                      if not (this.Meets (substituteBound copies bound) copies[idOf own]) then
                                          fail f.Name.Pos $"`{typeName own}` requires `{boundName bound}` here, but not in `{i.Name.Text}`"

                              d.Id, info
                          | [], [] -> fail f.Name.Pos $"`{i.Name.Text}` has no function `{f.Name.Text}`"
                          | [], d :: _ ->
                              if d.OwnTypeParameters <> info.OwnTypeParameters then
                                  fail f.Name.Pos $"""`{f.Name.Text}` has {quantity d.OwnTypeParameters "type parameter"} in `{i.Name.Text}`"""

                              let types = parameterNames d.TakesPack (snd (expected d))
                              let self = if d.IsMethod then ", and the first one is `self`" else ""
                              fail f.Name.Pos $"the parameters of `{f.Name.Text}` must have the types ({types}), as in `{i.Name.Text}`{self}"
                      | _ -> () ]

            for (id, _), rest in List.zip functions (functions |> List.mapi (fun n _ -> List.skip (n + 1) functions)) do
                match rest |> List.tryFind (fst >> (=) id) with
                | Some(_, info) -> fail info.Name.Pos $"there are two functions `{info.Name.Text}` with these parameters"
                | None -> ()

            implementation.Functions <- Some(Map.ofList functions)
            implementation.Functions.Value
        | None, _ -> Map.empty

    member private _.CheckRequired(required: TypeExpr) =
        match required.Kind with
        | FunctionType _ -> fail required.Pos "an interface cannot require a function type, because only functions and closures implement one"
        | _ -> ()

    /// An interface that requires itself could never be implemented first.
    member private this.CheckCircle(i: InterfaceInfo) =
        let seen = HashSet<int>()

        let rec reaches (other: InterfaceInfo) =
            this.NamedByInterface other
            |> List.exists (fun b ->
                b.Interface.Id = i.Id.Id
                || (interfacesById.ContainsKey b.Interface.Id && seen.Add b.Interface.Id && reaches interfacesById[b.Interface.Id]))

        if reaches i then fail i.Name.Pos $"`{i.Name.Text}` requires itself"

    /// `fields` are all fields of the type, or of all of its variants.
    member private this.CheckAutomaticFree target (fields: FieldLayout list) pos =
        match target with
        | NamedStruct id ->
            // Otherwise, another module could end a value in a way that its own module does not intend.
            for n, f in List.indexed fields do
                if not (this.CanUseField id n pos) then
                    fail pos $"`Free` cannot be automatic here, because `{f.Name}` is private to the module `{Modules.moduleOf id.Name}`"
        | _ -> ()

        for f in fields do
            if this.FreeingOf f.Type = MayNeedFree then
                match withoutConst f.Type with
                | NamedStruct id | NamedEnum id as t when id.Id <> optionId && id.Id <> resultId && this.IsFreedForOthers t ->
                    let declared =
                        match types[id.Name] with
                        | StructDeclaration(declared, _, _) -> NamedStruct declared
                        | EnumDeclaration(declared, _, _) -> NamedEnum declared

                    fail pos $"`{f.Name}` ({typeName t}) may have to be freed. `Free` is implemented for some types `{typeName declared}`, but not for this one"
                | t -> fail pos $"`{f.Name}` ({typeName t}) may have to be freed, but does not implement `Free`"

        if fields |> List.forall (fun f -> this.FreeingOf f.Type <> IsFreed) then
            fail pos $"{typeName target} has no field that implements `Free`. Write the body of `free`"

    /// Checks the declaration of an implementation.
    member private this.CheckImplementation(implementation: Implementation) =
        let bound = this.BoundOf implementation
        let pos = implementation.Block.Target.Pos
        if bound.Interface.Id = functionInterface then fail implementation.Interface.Pos "only functions and closures implement a function type"
        let i = interfacesById[bound.Interface.Id]
        let target, parameters, _ = this.Target implementation.Block

        match implementation.Body with
        | Via field when isOwned target && (i.Name.Text = "Free" || this.PassesValue i) ->
            fail field.Pos $"a function of `{i.Name.Text}` takes `self`, and `via` would pass only a part of the value. {typeName target} is owned, so the rest would be lost"
        | _ -> ()

        match target with
        | DynOf _ when i.Name.Text = "Free" -> fail pos $"{typeName target} cannot implement `Free`, because it refers to a value that belongs to something else"
        | _ -> ()

        for p in parameters do
            let hidden = this.HiddenIn (target :: bound.Interface.Args) (idOf p)

            // A block is found by its type first, so the arguments of the interface cannot help with the type.
            match this.HiddenIn [ target ] (idOf p) with
            | Some inner ->
                let place = if hidden.IsNone then $"in {typeName target}, " else ""
                fail pos $"{place}`{typeName p}` appears only in the member type `{typeName inner}`, so a use could not tell what it is"
            | None -> ()

            let isGiven =
                // A tuple does not decide a pack.
                if p.IsPackOf then target :: bound.Interface.Args |> List.exists (isVisible (idOf p))
                else target :: bound.Interface.Args |> List.exists (this.Mentions(set [ idOf p ]))

            if hidden.IsSome || not isGiven then
                let solver = solverFor Map.empty parameters
                solver.Learn [ for t in target :: bound.Interface.Args -> Expected(t, t) ]

                if not (solver.Found.ContainsKey(idOf p)) then
                    if p.IsPackOf then
                        fail pos $"nothing decides the pack `{typeName (oneOf p)}` in {typeName target}. A tuple does not, because its one element could be a tuple as well. Use a struct with the pack"

                    match hidden with
                    | Some inner -> fail pos $"`{typeName p}` appears only in the member type `{typeName inner}`, so a use could not tell what it is"
                    | None -> ()

                    fail pos $"`{typeName p}` does not appear in {typeName target} or `{boundName bound}`, so a use could not tell what it is"

        let isGiven =
            match target with
            | Parameter _ -> false
            | _ -> this.Matches i.Id.Id target |> List.exists (fun m -> match m.Reason with Declared _ -> false | _ -> m.Args = bound.Interface.Args)

        if isGiven then fail pos $"{typeName target} already implements `{boundName bound}`"

        for required in this.WithRequired target bound |> List.tail do
            if not (this.Meets required target) then
                fail pos $"`{i.Name.Text}` requires `{boundName required}`, but {typeName target} does not implement it{this.UnmetReason required target}"

        /// The implementations that come before this one, so that every pair is looked at once.
        for other in implementations[i.Id.Id] |> Seq.takeWhile (fun other -> other <> implementation) do
            match this.Covers other implementation, this.Covers implementation other with
            | true, true -> fail pos $"{typeName target} implements `{boundName bound}` twice"
            | false, false -> ()
            | isSpecial, _ when not i.Members.IsEmpty ->
                let special, general = if isSpecial then implementation, other else other, implementation
                let t, _, _ = this.Target special.Block
                let id = (this.BoundOf special).Interface
                let matches = this.Find id t

                let membersFrom source =
                    matches
                    |> List.tryFind (fun m -> match m.Reason with Declared(d, _) -> d = source | _ -> false)
                    |> Option.map (this.AllMembers t id t)

                if membersFrom special <> membersFrom general then
                    fail pos $"a more specific implementation of `{i.Name.Text}` must have the same member types as the general one"
            | _ -> ()

        /// Every field of the type, with the default value of the ones that have one.
        let fields () =
            match target with
            | NamedStruct id -> List.zip (layouts.Struct id) fieldDefaults[id.Id, 0]
            | NamedEnum id ->
                layouts.Enum id
                |> List.mapi (fun n v ->
                    let defaults = match fieldDefaults.TryGetValue((id.Id, n)) with | true, d -> d | _ -> v.Fields |> List.map (fun _ -> None)
                    List.zip v.Fields defaults)
                |> (if i.Name.Text = "Default" then List.truncate 1 else (fun all -> all))
                |> List.concat
            | t -> fail pos $"an implementation without a body is for a struct or an enum, but this is {typeName t}"

        match implementation.Body with
        | Automatic when not (List.contains i.Name.Text [ "Equal"; "Comparable"; "Hash"; "Display"; "Default"; "Free" ]) ->
            fail pos $"the compiler cannot write an implementation of `{i.Name.Text}`. Add a block with its functions"
        | Automatic when (match target with NamedStruct id -> layouts.Unions.Contains id.Id | _ -> false) ->
            fail pos $"`{i.Name.Text}` cannot be automatic here, because nothing records which field of a union has a value"
        | Automatic when (match target with NamedStruct id -> layouts.IsBits id.Id && i.Name.Text <> "Display" | _ -> false) ->
            if i.Name.Text = "Free" then
                fail pos "`Free` cannot be automatic for a `bits` type, because its fields are only parts of an integer. Add a block with its function"

            // The others use the integer, so the fields do not matter.
            if i.Name.Text = "Comparable" then
                fail pos "`Comparable` cannot be automatic for a `bits` type, because the order of its bits rarely means anything. Add a block with its functions"
        | Automatic when i.Name.Text = "Free" -> this.CheckAutomaticFree target (fields () |> List.map fst) pos
        | Automatic ->
            let isMissing (f: FieldLayout, value: Expr option) =
                not (i.Name.Text = "Default" && value.IsSome) && not (this.Meets bound (withoutConst f.Type))

            match fields () |> List.tryFind isMissing with
            | Some(f, _) ->
                fail pos $"`{i.Name.Text}` cannot be automatic here, because the type of `{f.Name}` ({typeName f.Type}) does not implement it"
            | None -> ()
        | Via field ->
            let number, inner = this.FieldOf implementation field

            if not (this.Meets bound inner) then
                fail field.Pos $"the type of `{field.Text}` ({typeName inner}) does not implement `{boundName bound}`"

            this.MisfitOf target inner bound.Interface
            |> Option.iter (fun reason -> fail field.Pos $"the member types of `{field.Text}` do not fit here, because {reason}")

            let isConst =
                match target with
                | NamedStruct id -> (match (List.item number (layouts.Struct id)).Type with Const _ -> true | _ -> false)
                | _ -> false

            for info in i.Functions |> List.collect (this.Signatures(InInterface i)) do
                let refuse why = fail field.Pos $"`{info.Name.Text}` cannot be passed on to `{field.Text}`, because {why}"
                if not info.IsMethod || this.HasOtherSelf info then refuse "it has another `Self` or no `self`"

                match snd info.Parameters.Head with
                | PointerTo(_, false) when isConst -> refuse "it takes a `*Self`, and the field is `const`"
                | _ -> ()
        | Members members ->
            let written = this.StatedMemberTypes implementation
            for stated in written do this.StatedMemberType implementation stated |> ignore

            for m in members do
                match m with
                | TypeMember(name, typeParams, required, t) ->
                    if not (declares name i) then
                        fail name.Pos $"`{i.Name.Text}` has no member type `{name.Text}`"

                    if t.IsNone || not required.IsEmpty then
                        let shown = memberName (name.Text, typeParams |> List.map (fun p -> Parameter(0, p.Name.Text)))
                        fail name.Pos $"an implementation states the type, as in `type {shown} = i32`"
                | _ -> ()

            for declared in i.Members do
                match written |> List.tryFind (fun stated -> stated.Name.Text = declared.Name.Text) with
                | None -> fail pos $"this implementation of `{i.Name.Text}` does not state the type `{declared.Name.Text}`"
                | Some stated -> this.CheckMemberType implementation declared stated

            this.CheckOverloads implementation
            let functions = this.FunctionsOf implementation

            for f in i.Functions do
                for info in this.Signatures (InInterface i) f do
                    if info.Body.IsMissing && not (functions.ContainsKey info.Id) then
                        fail pos $"this implementation of `{i.Name.Text}` has no function `{f.Name.Text}`"

    /// Checks that a member type of an implementation fits the interface, for every type argument that a use could have.
    member private this.CheckMemberType (implementation: Implementation) (declared: MemberDeclaration) (stated: MemberStatement) =
        let id = (this.BoundOf implementation).Interface
        let target, _, _ = this.Target implementation.Block
        let parameters, meaning = this.StatedMemberType implementation stated
        let any = this.AnyArguments target id declared
        let args = List.zip (List.map idOf parameters) any |> Map.ofList

        for own, p in List.zip parameters any do
            for required in this.RequiredOf own do
                if not (this.Meets (substituteBound args required) p) then
                    fail stated.Name.Pos $"`{typeName own}` requires `{boundName required}` here, but not in `{id.Name}`"

        for required in this.RequiredOf(MemberOf(target, id, declared.Name.Text, any)) do
            let t = substitute args meaning

            if not (this.Meets required t) then
                fail implementation.Block.Target.Pos $"`{declared.Name.Text}` must implement `{boundName required}`, but {typeName t} does not"

    /// Two functions of an interface can differ only in member types. An implementation can make these the same, and then
    /// nothing could tell which of the two functions it declares.
    member private this.CheckOverloads(implementation: Implementation) =
        let bound = this.BoundOf implementation
        let i = interfacesById[bound.Interface.Id]
        let target, _, _ = this.Target implementation.Block
        let args = List.zip (i.Self :: i.Id.Args) (target :: bound.Interface.Args) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
        let ownOf (f: FunctionInfo) = f.TypeParameters |> List.skip (f.TypeParameters.Length - f.OwnTypeParameters)

        /// The first parts of two types that are written in different ways, if one of them is a member type.
        let rec difference a b =
            let inside a b = if List.length a = List.length b then List.tryPick id (List.map2 difference a b) else None

            match a, b with
            | a, b when a = b -> None
            | (PointerTo(a, _), PointerTo(b, _)) | (SliceOf(a, _), SliceOf(b, _)) | (ArrayOf(a, _), ArrayOf(b, _)) | (Const a, Const b) -> difference a b
            | (TupleOf a, TupleOf b) | (PackOf a, PackOf b) -> inside a b
            | (ExpansionOf(a, _), ExpansionOf(b, _)) -> difference a b
            | (NamedStruct a, NamedStruct b) | (NamedEnum a, NamedEnum b) when a.Id = b.Id -> inside a.Args b.Args
            | (MemberOf _, _) | (_, MemberOf _) -> Some(a, b)
            | _ -> None

        for name, group in i.Functions |> List.groupBy _.Name.Text do
            if group.Length > 1 then
                let all = this.InterfaceFunctions i name

                for f, g in List.allPairs all all do
                    if f.Id < g.Id && f.OwnTypeParameters = g.OwnTypeParameters && f.IsMethod = g.IsMethod && f.TakesPack = g.TakesPack && f.Parameters.Length = g.Parameters.Length then
                        let names = List.zip (ownOf g) (ownOf f) |> List.map (fun (p, t) -> idOf p, t) |> Map.ofList
                        let first, second = List.map snd f.Parameters, g.Parameters |> List.map (snd >> substitute names)

                        if List.map (substitute args) first = List.map (substitute args) second then
                            let reason =
                                match List.map2 difference first second |> List.tryPick id with
                                | Some(a, b) -> $", because `{typeName a}` and `{typeName b}` are both {typeName (substitute args a)}"
                                | None -> ""

                            fail implementation.Block.Target.Pos $"two functions `{name}` of `{i.Name.Text}` have the same parameters here{reason}"

    /// Checks that the type arguments of a type implement what its declaration requires.
    member private this.CheckUse(typeUse: TypeUse) =
        let owner = defaultArg typeUse.Owner Map.empty
        let meaning = List.fold2 (fun all p t -> Map.add (idOf p) t all) owner typeUse.Declared typeUse.Args

        let unknown = Set.union typeUse.Unknown aliasParameters

        for p, t in List.zip typeUse.Declared typeUse.Args do
            // Whether an alias accepts a type is known only where the program uses the alias.
            if typeUse.Owner.IsSome || typeUse.Name <> "Option" && typeUse.Name <> "Result" && types.ContainsKey typeUse.Name then
                this.RefuseOwnedArgument typeUse.Pos typeUse.Name t

            /// What the type parameter means, or each element if it is a pack.
            let uses =
                match p, t with
                | PackOf [ ExpansionOf(p, _) ], PackOf types -> types |> List.mapi (fun i t -> p, elementOf t, argumentsAt i meaning)
                | _ -> [ p, t, meaning ]

            for p, t, meaning in uses do
              if not typeUse.IsGuaranteed && (unknown.IsEmpty || not (this.Mentions unknown t)) then
                for bound in this.StatedFor p do
                    let bound = substituteBound meaning bound
                    let isKnown = unknown.IsEmpty || not (typesIn bound |> List.exists (this.Mentions unknown))

                    if isKnown && not (this.Meets bound t) then
                        if boundName bound = "core_AtomicValue" then
                            fail typeUse.Pos $"an `Atomic` can hold an integer, a bool, a `bits` type, or a pointer, but not {typeName t}"

                        let owner, reason =
                            match typeUse.Alias with
                            | Some alias when alias <> typeUse.Name -> alias, $" (because of `{typeUse.Name}`)"
                            | _ -> typeUse.Name, ""

                        fail typeUse.Pos $"`{owner}` needs a type that implements `{boundName bound}`{reason}, but {typeName t} does not{this.UnmetReason bound t}"

    // --- Expressions ---

    /// Checks an expression. `expected` is the type that the context asks for. It decides the type of a literal, but the
    /// result can still have another type.
    // --- What fits at the cursor of an editor ---

    /// Whether a value of a type can be used where another one is expected.
    member private _.Fits (expected: Type option) t =
        match expected with
        | Some target -> t <> NeverType && target <> NeverType && not (dependsOnParameter t) && convertsTo t target
        | None -> false

    /// Whether a function returns what is expected, or is the function that is expected.
    member private this.FunctionFits (expected: Type option) (info: FunctionInfo) bound =
        match expected, info.Result with
        | Some(FunctionTarget(types, result)), Some found when symbols.TakesFunction ->
            this.CanStandFor (List.map withoutConst types @ [ withoutConst result ]) ((info.Parameters |> List.map (snd >> substitute bound >> withoutConst)) @ [ withoutConst (substitute bound found) ])
        | _, found -> found |> Option.exists (substitute bound >> this.Fits expected)

    /// The functions with one name, as one offer.
    member private this.OfferFunctions (expected: Type option) (candidates: Candidate list) : Offer list =
        match candidates with
        | [] -> []
        | first :: _ ->
            let hasArguments = candidates |> List.exists (fun c -> c.Info.Parameters.Length > c.Given.Length)

            [ { offer (functionSymbol first.Info) (if symbols.TakesFunction then Plain else Parentheses hasArguments) with
                  Others = (candidates |> List.distinctBy _.Info.Name.Pos).Length - 1
                  Fits = candidates |> List.exists (fun c -> this.FunctionFits expected c.Info c.Bound) } ]

    member private this.OfferVariants(id: TypeId) : Offer list =
        match types.TryGetValue id.Name with
        | true, EnumDeclaration(_, _, variants) ->
            [ for v in variants do
                  let shape = match v.Payload with NoPayload -> Plain | TuplePayload _ -> Parentheses true | StructPayload _ -> Braces
                  { offer { symbol VariantSymbol v.Name with Type = describe (NamedEnum id) } shape with Fits = true } ]
        | _ -> []

    /// The names of everything that could be a method, except for the ones that only the compiler uses.
    member private _.MethodNames =
        Seq.append methods.Keys interfacesWith.Keys |> Seq.distinct |> Seq.filter (fun name -> not (name.StartsWith "core_")) |> Seq.toList

    /// The fields and the methods after the dot of a value.
    member private this.OfferMembers expected (value: TypedExpr) (pos: Pos) : Offer list =
        let receiver = throughPointer value
        let attempt find = (try find () with Failed _ | AlreadyReported -> [])

        let rec fields t =
            match withoutConst t with
            | NamedStruct id when types.ContainsKey id.Name ->
                let layout = layouts.Struct id

                [ for i, f in List.indexed layout do
                      if not (privateFields.Contains((id.Id, i))) || this.CanUse pos (Modules.moduleOf id.Name) then
                          match fieldSymbol id None i f.Type with
                          | Some symbol -> { offer symbol Plain with Fits = this.Fits expected (withoutConst f.Type) }
                          | None -> () ]
                @ (embedded[id.Id] |> List.collect (fun i -> fields layout[i].Type))
            | _ -> []

        let builtInNames =
            (match value.Type with PointerTo _ -> [ "offset"; "address" ] | _ -> [])
            @ (match receiver.Type with
               | SliceOf _ -> [ "len"; "ptr" ]
               | ArrayOf _ -> [ "len" ]
               | StringType -> [ "bytes" ]
               | _ -> [])

        let methodsNamed name =
            this.MethodsOn receiver { Text = name; Pos = pos }
            |> List.filter (fun (f, _) -> f.Info.IsMethod)
            |> List.collect (fun (f, receiver) -> this.TryAdapt receiver f)
            |> this.OfferFunctions expected

        if receiver.Type = NeverType then
            []
        else
            attempt (fun () -> fields receiver.Type)
            @ (builtInNames |> List.map (fun name -> offer (builtIn name) (Parentheses((name = "offset")))))
            @ (this.MethodNames |> List.collect (fun name -> attempt (fun () -> methodsNamed name)))

    /// What follows the dot after a type or an interface.
    member private this.OfferQualified scope expected (owner: Expr) pos : Offer list =
        let named name = { Text = name; Pos = pos }
        let attempt find = (try find () with Failed _ | AlreadyReported -> [])
        let functions t = this.MethodNames |> List.collect (fun name ->
            attempt (fun () -> this.MethodsOf t (named name) |> List.filter (fun c -> not c.Info.IsMethod || symbols.TakesFunction) |> this.OfferFunctions expected))

        let numbers =
            match owner.Kind with
            | Name name when (numberType name).IsSome ->
                [ for constant in [ "MAX"; "MIN"; "PI"; "TAU"; "INFINITY" ] do
                      if (numberConstant name constant).IsSome then offer (builtIn constant) Plain
                  if (match numberType name with Some(IntegerType _) -> true | _ -> false) then offer (builtIn "wrap") (Parentheses true) ]
            | _ -> []

        let memberTypes t = if (this.OpenParameters t).IsEmpty then attempt (fun () -> this.OfferMemberTypes t) else []

        match this.TypeNamed scope owner, owner.Kind with
        | Some(NamedEnum id as t), _ -> this.OfferVariants id @ memberTypes t @ functions t
        | Some t, _ -> numbers @ memberTypes t @ functions t
        | None, Name name when interfaces.ContainsKey name ->
            interfaces[name].Functions
            |> List.map _.Name.Text
            |> List.distinct
            |> List.collect (fun f ->
                this.InterfaceFunctions interfaces[name] f
                |> List.map (fun info -> { Info = info; Given = []; Bound = Map.empty; Open = []; Empty = [] })
                |> this.OfferFunctions expected)
        | _ -> []

    /// Variables, and the functions of blocks.
    member private this.OfferLocals (scope: Scope) expected : Offer list =
        let rec variables (scope: Scope) =
            [ for v in scope.Variables.Values do
                  match localSymbols.TryGetValue v.Id with
                  | true, symbol -> { offer symbol Plain with Fits = this.Fits expected (withoutConst v.Type) }
                  | _ -> ()
              match scope.Closure with
              | Some closure -> yield! variables closure.Outside
              | None -> () ]

        let functions =
            scope.Functions.Keys
            |> Seq.toList
            |> List.collect (fun name ->
                (this.FunctionsIn scope name).Value
                |> List.map (fun info -> { Info = info; Given = []; Bound = Map.empty; Open = []; Empty = [] })
                |> this.OfferFunctions expected)

        variables scope @ functions

    /// Whether a global variable or a function has the expected type, as far as that is known already.
    member private this.GlobalFits expected unique =
        match globals.TryGetValue unique, functions.ContainsKey unique with
        | (true, { Result = Some result }), _ -> this.Fits expected (withoutConst result.Variable.Type)
        | _, true -> this.FunctionsNamed unique |> List.exists (fun info -> this.FunctionFits expected info Map.empty)
        | _ -> false

    /// The fields that a value of a struct or a variant does not have yet.
    member private _.OfferFields id variant (layout: FieldLayout list) (fields: (Name * 'a) list) =
        if fields |> List.exists (fun (name, _) -> symbols.IsCursor name.Text) then
            symbols.Place <- MemberName
            let written = fields |> List.map (fun (name, _) -> name.Text) |> set

            symbols.Offer(fun () ->
                layout
                |> List.indexed
                |> List.choose (fun (i, f) -> if written.Contains f.Name then None else fieldSymbol id variant i f.Type)
                |> List.map (fun symbol -> offer symbol Plain))

    /// Offers what fits if the name of an expression is the cursor. That name means nothing, so the check ends here.
    member private this.AtCursor (scope: Scope) expected (e: Expr) =
        let place place (find: unit -> Offer list) : unit =
            symbols.Place <- place
            // The names in scope and the types of variables are the ones of this moment.
            let found = find ()
            symbols.Offer(fun () -> found)
            fail e.Pos "this is the cursor"

        if (match expected with Some(FunctionTarget _) -> isCursor e | _ -> false) then symbols.TakesFunction <- true

        match e.Kind with
        | TypeArgs(inner, _) -> this.AtCursor scope expected inner
        | Name name when symbols.IsCursor name ->
            symbols.Fits <- this.GlobalFits expected
            place Expression (fun () -> this.OfferLocals scope expected)
        | Variant name when symbols.IsCursor name ->
            let rec enums t =
                match t with
                | NamedEnum id when id.Id <> optionId && id.Id <> resultId -> [ id ]
                | Optional inner | Outcome(inner, _) ->
                    (match t with NamedEnum id -> [ id ] | _ -> []) @ enums inner
                | Const t -> enums t
                | JoinOf types -> List.collect enums types
                | _ -> []

            place MemberName (fun () -> expected |> Option.map enums |> Option.defaultValue [] |> List.collect this.OfferVariants)
        | Access(owner, name) when symbols.IsCursor name.Text ->
            if (this.TypeNamed scope owner).IsSome || this.IsInterface scope owner then
                place MemberName (fun () -> this.OfferQualified scope expected owner name.Pos)
            else
                let value = this.Infer scope None owner
                place MemberName (fun () -> this.OfferMembers expected value name.Pos)
        | _ -> ()

    /// Checks the argument with the cursor for each function that a call could mean, even if other arguments are missing.
    member private this.CursorArgument scope (candidates: Candidate list) (args: Expr list) =
        let lineStart, cursor = symbols.CursorLine

        match args |> List.indexed |> List.tryFindBack (fun (_, arg) -> arg.Pos <= cursor) with
        | Some(i, arg) when arg.Pos >= lineStart ->
            for c in candidates do
                let parameters = c.Info.Parameters |> List.skip c.Given.Length |> List.map (snd >> substitute c.Bound)

                let t =
                    match List.tryItem i parameters, List.tryLast parameters with
                    | _ when c.Info.TakesPack && i >= parameters.Length - 1 ->
                        let elements = this.ElementsIn c (packOf c.Info)
                        let own = i - (parameters.Length - 1)
                        List.tryItem own elements |> Option.orElse (List.tryLast elements |> Option.filter _.IsExpansionOf) |> Option.map elementOf
                    | Some(SliceOf(t, _)), _ when c.Info.IsVariadic && i = parameters.Length - 1 -> Some t
                    | None, Some(SliceOf(t, _)) when c.Info.IsVariadic -> Some t
                    | t, _ -> t

                match t with
                // Such as `F: fn(T) -> bool`.
                | Some(Parameter _ as t) when isCursor arg ->
                    if this.StatedFor t |> List.exists (fun bound -> (match bound with FunctionBound _ -> true | _ -> false)) then
                        symbols.TakesFunction <- true
                | _ -> ()

                succeeds (fun () ->
                    match t with
                    | Some t when not (dependsOnParameter t) -> this.ExpectStart scope t arg |> ignore
                    | _ -> this.InferStart scope None arg |> ignore

                    true)
                |> ignore
        | _ -> ()

    member private this.Infer (scope: Scope) (expected: Type option) (e: Expr) : TypedExpr =
        let value = this.InferKind scope expected e
        // The arguments of a generic function can decide a type that the program does not write.
        if knowsImplementations then this.RequireEnd e.Pos value.Type
        value

    member private this.InferKind (scope: Scope) (expected: Type option) (e: Expr) : TypedExpr =
        if symbols.HasCursor then this.AtCursor scope expected e

        let expected = Option.map withoutConst expected

        // These cannot be an option or a result themselves, only the value in it.
        let expected =
            match e.Kind with
            | Unary(UnaryOp.Const, _) -> expected
            | Int _ | Float _ | Unary _ | Binary _ | Tuple _ | Array _ | StructValue({ Kind = Name _ }, _) -> Option.map innermost expected
            | _ -> expected

        match e.Kind with
        | Int value ->
            match expected with
            | Some target when isNumber target -> intLiteral e.Pos value target
            | _ -> intLiteral e.Pos value i32Type
        | Float text ->
            match expected with
            | Some(FloatingType _ as target) -> floatLiteral e.Pos text target
            | _ -> floatLiteral e.Pos text f32Type
        | String text -> typed (StringValue text) StringType e.Pos
        | Bool value -> typed (BoolValue value) BoolType e.Pos
        | Tuple [] -> unitAt e.Pos
        | Name name ->
            match this.Variable scope e.Pos name with
            | Some value -> value
            | None when this.IsFunctionValue scope e ->
                match expected with
                | Some(FunctionTarget(types, _)) -> this.FunctionValue scope e (Some(List.map Some types))
                | _ -> this.FunctionValue scope e None
            | None -> this.ReadName e.Pos name
        | Unary(op, operand) -> this.Unary scope expected e.Pos op operand
        | Binary(op, left, right) -> this.Binary scope expected e.Pos op left right
        | Cast(value, t, isChecked) -> this.Cast scope e.Pos value t isChecked
        | Call(callee, args) -> this.Call scope expected e.Pos callee args
        | BlockValue block -> this.Block scope expected block
        | Unchecked block -> this.Block { scope with Unchecked = true } expected block
        | If(condition, body, otherwise) -> this.If scope expected e.Pos condition body otherwise
        | While(label, condition, body) -> this.While scope e.Pos label condition body
        | For(label, byRef, binding, ({ Kind = Range _ } as sequence), body) -> this.For scope e.Pos label byRef binding sequence body
        | For(label, byRef, binding, sequence, body) -> this.ForEach scope e.Pos label byRef binding sequence body
        | Return _ when scope.Closed.IsSome -> fail e.Pos $"{scope.Closed.Value} cannot leave itself with `return`"
        | Return value ->
            let value =
                match value with
                | None -> unitAt e.Pos
                | Some value -> this.Infer scope expectedResult value

            returnTypes.Add(Value(value.Type, value.Pos))

            let value =
                match expectedResult with
                | Some t -> convert value t
                | None -> value

            typed (ReturnValue value) NeverType e.Pos
        | Break label -> typed (BreakLoop(findLoop scope e.Pos "break" label)) NeverType e.Pos
        | Continue label -> typed (ContinueLoop(findLoop scope e.Pos "continue" label)) NeverType e.Pos
        | Char value -> typed (CharValue value) CharType e.Pos
        | CString text when text.Contains '\000' -> fail e.Pos "a C string ends at the first zero byte, so it cannot contain one"
        | CString text -> typed (CStringValue text) (PointerTo(IntegerType U8, true)) e.Pos
        | Utf16String text when text.Contains '\000' -> fail e.Pos "a UTF-16 string ends at the first zero, so it cannot contain one"
        | Utf16String text -> typed (Utf16StringValue text) (PointerTo(IntegerType U16, true)) e.Pos
        | FString parts -> this.Formatted scope e parts
        | Uninit ->
            match expected with
            | Some t when isOwned t -> fail e.Pos $"{typeName t} is owned, so it cannot be `uninit`"
            | Some t -> typed Uninitialized t e.Pos
            | None -> fail e.Pos "`uninit` needs a type, as in `var x: i32 = uninit`"
        | SelfValue ->
            match this.Variable scope e.Pos "self" with
            | Some value -> value
            | None ->
                refuseOuter e.Pos "self"
                fail e.Pos "`self` is only allowed in a function that has it as a parameter"
        | SelfTypeValue ->
            refuseDependent e.Pos "Self"
            fail e.Pos "`Self` is a type, not a value"
        | Variant name -> this.ShortVariant scope expected e.Pos name None
        | Match(value, arms) -> this.Match scope expected e.Pos value arms
        | Tuple parts when parts |> List.exists _.Kind.IsExpansion -> this.TupleWithExpansion scope expected e.Pos parts
        | Expansion _ when packArguments.Contains e -> this.Spread scope e (fun scope repeated -> this.Infer scope expected repeated)
        | Expansion _ ->
            fail e.Pos "an expansion is only allowed as the last element of a tuple, or as the last argument of a call in the place of a value pack"
        | Tuple parts ->
            let parts =
                match expected with
                | Some(TupleOf types) when types.Length = parts.Length ->
                    List.map2 (fun t part -> this.Expect scope t part) types parts
                | _ -> parts |> List.map (this.Infer scope None)

            let types =
                match expected with
                | Some(TupleOf types) when types.Length = parts.Length && List.forall2 (fun t (part: TypedExpr) -> withoutConst t = part.Type) types parts -> types
                | _ -> parts |> List.map _.Type

            typed (Build(List.indexed parts)) (TupleOf types) e.Pos
        | TupleAccess(value, index) ->
            let value = this.Infer scope None value |> throughPointer

            match value.Type with
            | TupleOf parts when hasExpansion parts && index >= parts.Length - 1 ->
                fail e.Pos $"only the elements before the expansion have a position in {typeName value.Type}. Take it apart with a declaration, as in `let (...values) = row`"
            | TupleOf parts when index < parts.Length -> placeOf (Part(value, index)) parts[index] e.Pos
            | NeverType -> value
            | t -> fail e.Pos $"{typeName t} has no element {index}"
        | Array values -> this.ArrayValue scope expected e.Pos values false
        | Index(value, { Kind = Range(start, stop, inclusive) }) -> this.Slice scope e.Pos value start stop inclusive
        | Index(value, index) ->
            let value = this.Infer scope None value

            match value.Type with
            | SliceOf _ | ArrayOf _ when this.IsRange scope index -> this.SliceByValue scope e.Pos value index
            | SliceOf(t, _) | ArrayOf(t, _) ->
                let index = this.Expect scope (IntegerType USize) index
                placeOf (Element(value, index, not scope.Unchecked)) t e.Pos
            | NeverType -> value
            | PointerTo(t, _) when this.HasElements t -> fail e.Pos "`[]` does not work through a pointer. Write `(*p)[i]`"
            | StringType -> fail e.Pos "a string has no `[]`. Use `bytes()`"
            | _ -> this.Indexed scope expected e.Pos value index
        | Range(Some start, Some stop, inclusive) -> this.RangeValue scope expected e.Pos start stop inclusive
        | Range _ -> fail e.Pos "a range without a start or an end can only take a part of an array or a slice"
        | Fallback(value, otherwise) ->
            this.WithValue scope value "??" (fun _ _ has contents ->
                let values =
                    match expected with
                    | Some t when isFixedDynamic t -> this.Combined "value" expected e.Pos [ Settled contents; this.Part scope expected otherwise ]
                    | _ -> this.Join "value" expected e.Pos [ contents; this.Infer scope (Some(defaultArg expected contents.Type)) otherwise ]

                match values with
                | [ first; second ], t -> typed (Choose(has, first, second)) t e.Pos
                | _ -> failwith "two values stay two values")
        | Force value ->
            this.WithValue scope value "!" (fun whole _ has contents ->
                let message = (match whole.Type with Optional _ -> "the value is missing" | _ -> "the result is a failure")
                this.Check scope e.Pos has message contents)
        | Propagate value ->
            if scope.Closed.IsSome then fail e.Pos $"{scope.Closed.Value} cannot leave itself with `?`"

            this.WithValue scope value "?" (fun whole error has contents ->
                let leave = this.Leave e.Pos whole error
                typed (Choose(has, contents, convert leave contents.Type)) contents.Type e.Pos)
        | Access({ Kind = Name owner }, name) when (numberConstant owner name.Text).IsSome ->
            symbols.Use name.Pos (builtIn name.Text)
            typed (numberConstant owner name.Text).Value (numberType owner).Value e.Pos
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope e.Pos (this.VariantOwner scope owner name).Value expected name None
        | Access _ when (this.TypeNamed scope e).IsSome -> fail e.Pos "this is a type, not a value"
        | Access(owner, _) when (this.TypeNamed scope owner).IsSome || this.IsInterface scope owner ->
            match expected with
            | Some(FunctionTarget(types, _)) -> this.FunctionValue scope e (Some(List.map Some types))
            | _ -> this.FunctionValue scope e None
        | Access(value, name) -> this.Field (this.Infer scope None value) name e.Pos
        | StructValue(owner, fields) -> this.StructValue scope false expected e.Pos owner fields
        | TypeArgs _ when this.IsFunctionValue scope e -> this.FunctionValue scope e None
        | TypeArgs _ -> fail e.Pos "this is a type, not a value"
        | Closure(captures, parameters, body) ->
            if captures |> List.exists (fun name -> symbols.IsCursor name.Text) then
                symbols.Place <- MemberName
                let found = this.OfferLocals scope None |> List.filter (fun o -> o.Symbol.Kind <> FunctionSymbol)
                symbols.Offer(fun () -> found)

            let types, result =
                match expected with
                | Some(FunctionTarget(types, result)) -> List.map Some types, Some result
                | Some(NamedStruct id) when callables.ContainsKey id.Id ->
                    let c = callables[id.Id]
                    let args = List.zip c.TypeParameters id.Args |> Map.ofList
                    c.Parameters |> List.map (substitute args >> Some), Some(substitute args c.Result)
                | _ -> parameters |> List.map (fun _ -> None), None

            this.Closure scope types result id e captures parameters body
        | Elided -> fail e.Pos "`...` is only allowed in documentation"

    /// An expression that an expansion repeats, for each element that is known here, and a `Spread` for the others.
    member private this.RepeatValue (scope: Scope) pos (repeated: Expr) (check: Scope -> TypedExpr) : TypedExpr list =
        let isFirst = ref true

        let values =
            try
                this.Repeat pos scope.Closure (this.DecidingPacks scope repeated) (fun () ->
                    // What was found for another element is not true for this one.
                    let inside = if isFirst.Value then scope else { scope with Loops = scope.Loops }
                    isFirst.Value <- false
                    let value = check inside

                    match value.Type, expansion with
                    | TupleOf types, Some current when current.Mentioned.Count = 0 && hasExpansion types ->
                        match this.PathOf repeated with
                        | Some path ->
                            let name = path.Substring(path.LastIndexOf '.' + 1)
                            let name = if System.Char.IsDigit name[0] then "values" else name
                            fail pos $"this expansion mentions no pack. `{path}` is a tuple, so write `let (...{name}) = {path}` first"
                        | None -> fail pos "this expansion mentions no pack. This is a tuple, so declare a pack with `let (...values) = ...` first"
                    | _ -> value)
            with NoElements -> []

        values |> List.map (this.RepeatedValue pos)

    /// The value of one copy in an expansion. `pack` decides how often it is repeated, if that is not known here.
    member private _.RepeatedValue pos (value: TypedExpr, pack: int option) : TypedExpr =
        if isOwned value.Type then
            fail pos $"a copy in an expansion cannot give an owned value, but {typeName value.Type} is owned. The values before it would be lost if a later copy fails"

        match pack with
        | Some pack -> typed (Spread(value, pack)) value.Type pos
        | None -> value

    /// The text of an expression that is made only of names.
    member private _.PathOf(e: Expr) : string option =
        let rec path (e: Expr) =
            match e.Kind with
            | Name name -> Some name
            | SelfValue -> Some "self"
            | Access(owner, name) -> path owner |> Option.map (fun owner -> $"{owner}.{name.Text}")
            | TupleAccess(owner, i) -> path owner |> Option.map (fun owner -> $"{owner}.{i}")
            | _ -> None

        path e

    /// `...x` as an argument for a value pack.
    member private this.Spread scope (e: Expr) (check: Scope -> Expr -> TypedExpr) : TypedExpr =
        match e.Kind, elementArguments.TryGetValue e with
        | Expansion repeated, (true, (index, pack)) ->
            // What was found for another element is not true for this one.
            let inside = { scope with Loops = scope.Loops }
            let value, _ = this.WithElement index scope.Closure (this.DecidingPacks scope repeated index) (fun () -> check inside repeated)
            this.RepeatedValue e.Pos (value, pack)
        | Expansion repeated, _ ->
            match this.RepeatValue scope e.Pos repeated (fun scope -> check scope repeated) with
            | [ value ] when value.Kind.IsSpread -> value
            | _ -> failwith "the elements of this expansion are arguments of their own"
        | _ -> failwith "this is not an expansion"

    /// The arguments of a call. The default value of a field is checked again for the actual types, so an expansion can have
    /// known elements there. Then each of them is an argument of its own. The number tells how many come from an expansion.
    member private this.ElementsAsArguments scope (args: Expr list) : Expr list * int =
        match List.tryLast args with
        | Some({ Kind = Expansion repeated } as last) ->
            match this.PacksNamed scope repeated |> List.tryHead with
            | None | Some [ ExpansionOf _ ] -> args, 1
            | Some types ->
                let elements =
                    types |> List.mapi (fun i t ->
                        let element = { last with Kind = Expansion repeated }
                        packArguments.Add element |> ignore
                        elementArguments[element] <- (i, packIn t)
                        element)

                List.take (args.Length - 1) args @ elements, elements.Length
        | _ -> args, 0

    /// Asks something about an argument, where the name of a pack stands for one element.
    member private this.AboutArgument scope (e: Expr) (ask: Expr -> bool) : bool =
        match e.Kind with
        | Expansion repeated ->
            let index = (match elementArguments.TryGetValue e with | true, (index, _) -> index | _ -> 0)
            (try this.WithElement index scope.Closure (this.DecidingPacks scope repeated index) (fun () -> ask repeated) |> fst with NoElements -> false)
        | _ -> ask e

    /// A tuple whose last element is an expansion.
    member private this.TupleWithExpansion scope expected pos (parts: Expr list) : TypedExpr =
        for part in List.take (parts.Length - 1) parts do
            if part.Kind.IsExpansion then fail part.Pos "an expansion must be the last element of its list"

        let last = List.last parts

        let types =
            match expected with
            | Some(TupleOf types) when hasExpansion types && types.Length = parts.Length -> types |> List.map (elementOf >> Some)
            | _ -> parts |> List.map (fun _ -> None)

        let check scope t part =
            match t with
            | Some t -> this.Expect scope t part
            | None -> this.Infer scope None part

        let values =
            List.map2 (fun t (part: Expr) ->
                match part.Kind with
                | Expansion repeated -> this.RepeatValue scope part.Pos repeated (fun scope -> check scope t repeated)
                | _ -> [ check scope t part ]) types parts
            |> List.concat

        let elements = values |> List.map (fun value -> match value.Kind with Spread(_, pack) -> ExpansionOf(value.Type, pack) | _ -> value.Type)

        let elements =
            match expected with
            | Some(TupleOf types) when types.Length = elements.Length
                                       && List.forall2 (fun t own -> withoutConst (elementOf t) = elementOf own && packIn t = packIn own) types elements -> types
            | _ -> elements

        this.TupleValue pos elements values

    /// The tuple with these elements, which can also be `()` or a single value.
    member private _.TupleValue pos (types: Type list) (values: TypedExpr list) : TypedExpr =
        for t, value in Seq.zip types values do
            match t, value.Kind with
            | ExpansionOf(_, expected), Spread(_, pack) when expected <> pack -> failwith "an expansion repeats another pack than its type"
            | _ -> ()

        match tupleOf types, values with
        | _, [] -> unitAt pos
        | t, [ value ] when not value.Kind.IsSpread -> { value with Type = t }
        | t, _ -> typed (Build(List.indexed values)) t pos

    /// Looks at an option or a result: the value itself, its error if it is a result, whether it has a value, and that value.
    member private this.WithValue scope value operator make =
        let value = this.Infer scope None value
        let v = newVariable { Text = "value"; Pos = value.Pos } value.Type false
        let read = typed (Read v) v.Type value.Pos
        let has = typed (HoldsVariant(read, 0)) BoolType value.Pos
        let part variant t = typed (Contents(read, variant, 0)) t value.Pos

        let result: TypedExpr =
            match value.Type with
            | Optional t -> make read None has (part 0 t)
            | Outcome(t, error) -> make read (Some(part 1 error)) has (part 0 t)
            | NeverType -> value
            | t -> fail value.Pos $"`{operator}` needs an option or a result, but this is {typeName t}"

        if value.Type = NeverType then value
        else typed (Sequence([ Declare(v, value) ], result)) result.Type result.Pos

    /// A value that needs a runtime check, which `unchecked` leaves out.
    member private _.Check (scope: Scope) pos condition message (value: TypedExpr) =
        if scope.Unchecked then
            value
        else
            let stop = typed (Panic(typed (StringValue(Modules.readable message)) StringType pos)) NeverType pos
            typed (Sequence([ Evaluate(this.StopUnless pos condition stop) ], value)) value.Type pos

    /// `if !condition { stop }`
    member private _.StopUnless pos condition (stop: TypedExpr) =
        typed (Choose(typed (NotValue condition) BoolType pos, convert stop UnitType, unitAt pos)) UnitType pos

    /// `panic(message)`, where the message is any value that `print` takes.
    member private this.Panic scope pos (message: Expr) =
        let display = (this.FunctionsNamed "core_panic").Head
        let message = this.ExpectStart scope (snd display.Parameters.Head) message

        let kind =
            match message.Kind with
            // A `string` needs no `dyn` value, and an error during compilation can show it.
            | IntoDyn { Kind = AddressOf { Kind = Temporary({ Type = StringType } as text) } } -> Panic text
            | _ -> DisplayPanic(typed (CallFunction(display.Id, [], [ message ])) NeverType pos)

        typed kind NeverType pos

    /// Returns `.None` or the error of a value to the caller, for `?`.
    member private this.Leave pos (value: TypedExpr) (error: TypedExpr option) =
        let returned =
            match expectedResult, error with
            | None, None ->
                returnTypes.Add(NoValue pos)
                unitAt pos
            | None, Some error ->
                returnTypes.Add(Failure(error.Type, pos))
                unitAt pos
            | Some result, None ->
                returnTypes.Add(NoValue pos)

                let rec missing t =
                    match t with
                    | Optional _ -> typed (BuildVariant(1, [])) t pos
                    | Outcome(t, _) -> missing t
                    | _ ->
                        fail pos $"`?` returns `.None` if the value is missing, but this function returns {typeName result}"

                convert (missing result) result
            | Some(Outcome(_, target) as result), Some error ->
                returnTypes.Add(Failure(error.Type, pos))

                if not (convertsTo error.Type target) then
                    fail pos $"`?` can return the error {typeName error.Type}, but this function returns {typeName result}"

                typed (BuildVariant(1, [ 0, convert error target ])) result pos
            | Some result, Some error ->
                fail pos $"`?` can return the error {typeName error.Type}, but this function returns {typeName result}"

        typed (ReturnValue returned) NeverType pos

    /// Checks an expression that must have a type.
    member private this.Expect scope target e : TypedExpr =
        match this.Known scope e with
        | Some value when value.Type = withoutConst target -> value
        | _ -> convert (this.Infer scope (Some target) e) target

    /// An argument that was checked already.
    member private _.Known (scope: Scope) e : TypedExpr option =
        match known.TryGetValue e with
        | true, (other, value) when obj.ReferenceEquals(other, scope) -> Some value
        | _ -> None

    member private _.Remember scope e value = known[e] <- (scope, value)

    /// Checks an argument without knowing its parameter.
    member private this.InferArgument scope (e: Expr) : TypedExpr =
        match this.Known scope e with
        | Some value -> value
        | None ->
            let value = this.InferStart scope None e
            known[e] <- (scope, value)
            value

    /// Checks an argument, or the starting value of a variable. Only there does an array literal with elements become a slice.
    member private this.ExpectStart scope target (e: Expr) : TypedExpr =
        match e.Kind, innermost target with
        | Expansion _, _ when packArguments.Contains e && (this.Known scope e).IsNone ->
            this.Spread scope e (fun scope repeated -> this.ExpectStart scope target repeated)
        | _ when (match this.Known scope e with Some value -> value.Type = withoutConst target | None -> false) ->
            (this.Known scope e).Value
        | Unary(UnaryOp.Const, operand), _ -> convert (this.Constant scope (Some target) true e.Pos operand) target
        | _, (DynOf(bound, true) as inner) when not (isShortVariant e) ->
            // Only a closure or a function gets its type from a `dyn` type.
            let isFunction = this.IsFunctionValue scope e || isCursor e && (match bound with FunctionBound _ -> true | _ -> false)

            let value =
                // Each branch converts separately.
                if hasBranches e then this.Combined "branch" (Some target) e.Pos [ this.Part scope (Some target) e ] |> fst |> List.head
                else this.InferStart scope (if isFunction then Some target else None) e

            if not (convertsTo value.Type target) && this.Meets bound value.Type then
                let pointer = typed (AddressOf(typed (Temporary value) value.Type e.Pos)) (PointerTo(value.Type, true)) e.Pos
                convert (convert pointer inner) target
            else
                convert value target
        | Array(_ :: _ as values), SliceOf(t, _) ->
            let array = this.ArrayValue scope (Some(ArrayOf(t, values.Length))) e.Pos values true
            let place = typed (Temporary array) array.Type e.Pos
            convert (typed (TakeSlice(place, None, None, false, false)) (SliceOf(t, false)) e.Pos) target
        | _ -> convert (this.InferStart scope (Some target) e) target

    member private this.InferStart scope expected (e: Expr) : TypedExpr =
        match e.Kind with
        | StructValue(owner, fields) -> this.StructValue scope true expected e.Pos owner fields
        | Unary(UnaryOp.AddressOf, operand) -> this.Address scope true expected e.Pos operand
        | Expansion _ when packArguments.Contains e -> this.Spread scope e (fun scope repeated -> this.InferStart scope expected repeated)
        | _ -> this.Infer scope expected e

    /// `&operand`. An argument and a starting value can use temporary storage, if the operand has no address of its own.
    member private this.Address scope isStart expected pos (operand: Expr) =
        let wanted = expected |> Option.map innermost

        let target =
            match wanted with
            | Some(PointerTo(t, _)) when not (looksLikePlace operand) -> Some t
            | _ -> None

        let value = this.Infer scope target operand

        /// Whether the operand is an element that `lookup` gives, or a part of one.
        let rec isLookedUp (e: Expr) =
            match e.Kind with
            | Index(whole, _) -> not (this.CandidatesOf interfaces["Lookup"] (this.Infer scope None whole).Type "lookup").IsEmpty
            | Access(inner, _) | TupleAccess(inner, _) | Force inner | Propagate inner | Tuple [ inner ] -> isLookedUp inner
            | _ -> false

        if value.Type = NeverType then value
        elif isPlace value then { addressOf value with Pos = pos }
        elif not isStart then fail pos "this value has no address. Store it in a variable first"
        elif isLookedUp operand then
            fail pos "`[]` gives a copy of this element, so `&` cannot point to the element itself. Use a method such as `get_ref`, or store the copy in a variable first"
        else
            match wanted with
            | Some(PointerTo(_, false)) ->
                fail pos "a change through this pointer would be lost, because the value has no variable. Store it with `var` first"
            | _ -> typed (AddressOf(typed (Temporary value) value.Type pos)) (PointerTo(value.Type, true)) pos

    member private this.ArrayValue scope expected pos (values: Expr list) becomesSlice =
        let check = if becomesSlice then this.ExpectStart else this.Expect

        match values |> List.tryFind _.Kind.IsExpansion with
        | Some e -> fail e.Pos "an expansion cannot be in an array, because its elements can have different types. Make a tuple, as in `(...values)`"
        | None -> ()

        match expected with
        | Some(ArrayOf(t, length)) ->
            if values.Length <> length then
                fail pos $"""expected {quantity length "element"}, but this array has {values.Length}"""

            this.RefuseOwned pos "an array" t
            typed (BuildArray(values |> List.map (check scope t))) (ArrayOf(t, length)) pos
        | Some(SliceOf(t, _) as slice) when values.IsEmpty ->
            // Nothing refers to the array, because it has no elements. So the slice can outlive the block.
            this.RefuseOwned pos "an array" t
            let array = typed (BuildArray []) (ArrayOf(t, 0)) pos
            typed (TakeSlice(typed (Temporary array) array.Type pos, None, None, false, false)) slice pos
        | Some(SliceOf _) -> fail pos "an array literal becomes a slice only as an argument or as the starting value of a variable. Write `const` before it to keep the array until the program ends"
        | _ when values.IsEmpty -> fail pos "the type of an empty array is not known here"
        | _ ->
            let values, t = values |> List.map (this.Part scope None) |> this.Combined "element" None pos
            this.RefuseOwned pos "an array" t
            typed (BuildArray values) (ArrayOf(t, values.Length)) pos

    member private this.Slice scope pos value start stop inclusive =
        let value = this.Infer scope None value

        match value.Type, start, stop with
        | (NamedStruct _ | NamedEnum _ | Parameter _), Some start, Some stop when this.HasElements value.Type ->
            this.Indexed scope None pos value { Kind = Range(Some start, Some stop, inclusive); Pos = start.Pos }
        | _ ->
            let bound = Option.map (this.Expect scope (IntegerType USize))
            this.TakePart pos value (bound start) (bound stop) inclusive (not scope.Unchecked)

    member private _.TakePart pos (value: TypedExpr) start stop inclusive isChecked =
        let take t = typed (TakeSlice(value, start, stop, inclusive, isChecked)) t pos

        match value.Type with
        | SliceOf _ -> take value.Type
        | ArrayOf _ when (noAddress value).IsSome ->
            fail pos $"no slice can refer to this field: {(noAddress value).Value}"
        | ArrayOf(t, _) when isPlace value -> 
            match t with
            | Const t -> take (SliceOf(t, true))
            | _ -> take (SliceOf(t, (obstacle value).IsSome))
        | ArrayOf _ -> fail pos "this array has no variable, so a slice of it would dangle. Store the array first"
        | NeverType -> value
        | StringType -> fail pos "a string has no `[]`. Use `bytes()`"
        | t -> fail pos $"{typeName t} has no elements"

    /// Whether an index is the value of a range, such as a variable that holds one.
    member private this.IsRange scope (index: Expr) =
        match index.Kind with
        | Name _ | Access _ | Call _ | Unary(UnaryOp.Const, _) ->
            succeeds (fun () ->
                match (this.Infer scope None index).Type with
                | NamedStruct { Name = "Range" } -> true
                | _ -> false)
        | _ -> false

    /// `items[range]`, where the range is not written there.
    member private this.SliceByValue scope pos value index =
        let whole = this.TakePart pos value None None false false
        let items = newVariable { Text = "items"; Pos = pos } whole.Type false
        let range = this.Infer scope None index
        let r = newVariable { Text = "range"; Pos = pos } range.Type false
        let number = match range.Type with NamedStruct { Args = [ t ] } -> t | _ -> failwith "checked by IsRange"
        let field i t = typed (Part(typed (Read r) r.Type index.Pos, i)) t index.Pos
        let bound i = Some(convert (field i number) (IntegerType USize))
        let part inclusive = this.TakePart pos (typed (Read items) items.Type pos) (bound 0) (bound 1) inclusive (not scope.Unchecked)
        let chosen = typed (Choose(field 2 BoolType, part true, part false)) whole.Type pos
        typed (Sequence([ Declare(items, whole); Declare(r, range) ], chosen)) whole.Type pos

    /// The two ends of a range, with one type.
    member private this.RangeEnds scope pos expected start stop =
        let start, stop = this.OperandValues scope expected start stop |> this.Combine pos Less

        match start.Type with
        | IntegerType _ | NeverType -> start, stop
        | t -> fail pos $"a range needs integers, but these are {typeName t}"

    member private this.RangeValue scope expected pos start stop inclusive =
        let expected =
            match expected |> Option.map innermost with
            | Some(NamedStruct { Name = "Range"; Args = [ IntegerType _ as t ] }) -> Some t
            | _ -> None

        let start, stop =
            match expected with
            | Some t -> this.Expect scope t start, this.Expect scope t stop
            | None -> this.RangeEnds scope pos None start stop

        let t =
            match types["Range"] with
            // The program does not write this name, so no symbol belongs to it.
            | StructDeclaration(id, _, _) -> NamedStruct { id with Args = [ start.Type ] }
            | _ -> failwith "`Range` is a struct"

        typed (Build(List.indexed [ start; stop; typed (BoolValue inclusive) BoolType pos ])) t pos

    /// The value of a local variable. A closure that uses a variable from outside gets a copy of it, or a pointer to it.
    member private this.Variable (scope: Scope) pos name : TypedExpr option =
        let read (v: Variable) =
            match v.Type with
            | PointerTo(t, _) when references.Contains v.Id -> placeOf (Follow(typed (Read v) v.Type pos)) t pos
            | t -> placeOf (Read v) t pos

        match scope.Variables.TryFind name, scope.Closure with
        | Some v, _ when valuePacks.Contains v.Id ->
            useLocal pos v.Id
            Some(this.ElementOfPack scope pos name v)
        // The declaration has a mistake, so nothing is known about the pack that it could be.
        | Some v, _ when v.Type = NeverType && expansion.IsSome && errors.Count > 0 -> raise AlreadyReported
        | Some v, _ ->
            useLocal pos v.Id
            Some(read v)
        | None, None -> None
        | None, Some closure ->
            match closure.Captured |> Seq.tryFind (fun (other, _, _) -> other = name) with
            | Some(_, v, _) ->
                useLocal pos v.Id
                Some(read v)
            | None ->
                this.Variable closure.Outside pos name
                |> Option.map (fun value ->
                    let isReference = List.contains name closure.ByReference

                    if isOwned value.Type && not isReference then
                        fail pos $"the closure would copy `{name}`, but {typeName value.Type} is owned. Write `[&{name}]` before the parameters to refer to it"

                    let value = if isReference && value.Type <> NeverType then addressOf value else value
                    let v = newVariable { Text = name; Pos = pos } value.Type false
                    (if isReference then references else captures).Add v.Id |> ignore
                    symbols.TryFind pos |> Option.iter (fun symbol -> localSymbols[v.Id] <- symbol)
                    closure.Captured.Add((name, v, value))
                    read v)

    /// The element of a value pack in an expansion.
    member private _.ElementOfPack (scope: Scope) pos name (v: Variable) : TypedExpr =
        match v.Type, expansion with
        | TupleOf [ ExpansionOf(t, pack) ], Some({ IsRequirement = false } as current) ->
            let isWithin =
                match scope.Closure, current.Within with
                | Some a, Some b -> obj.ReferenceEquals(a, b)
                | None, None -> true
                | _ -> false

            if not isWithin then
                fail pos $"a closure cannot capture the pack `{name}`. Make a tuple of it before, as in `let all = (...{name})`, and take that apart inside"

            current.Mentioned.Add((name, Some pack, [ ExpansionOf(t, pack) ]))
            placeOf (PackElement(typed (Read v) v.Type pos, 0)) t pos
        | _ -> fail pos $"`{name}` is a pack, so it is not a value. Use it in an expansion, such as `(...{name})`"

    member private this.ReadName pos name =
        if name = "_" then
            fail pos "`_` is not a variable, so it cannot be read"
        elif globals.ContainsKey name then
            let g = this.Global pos globals[name]
            symbols.Global name |> Option.iter (symbols.Use pos)
            placeOf (Read g.Variable) g.Variable.Type pos
        elif (numberType name).IsSome || types.ContainsKey name then
            fail pos $"`{name}` is a type, not a value"
        else
            refuseOuter pos name
            fail pos $"there is no variable `{name}`"

    member private this.Unary scope expected pos op operand =
        match op, operand.Kind with
        // The smallest value of a type is written as the negation of a number that does not fit.
        | Negate, Int value ->
            match expected with
            | Some target when isNumber target -> intLiteral pos -value target
            | _ -> intLiteral pos -value i32Type
        | Deref, _ ->
            let pointer = this.Infer scope None operand

            match pointer.Type with
            | PointerTo(t, _) -> typed (Follow pointer) t pos
            | NeverType -> pointer
            | t -> fail pos $"`*` needs a pointer, but this is {typeName t}"
        | UnaryOp.AddressOf, _ ->
            this.Address scope false expected pos operand
        | UnaryOp.Const, _ ->
            // A type parameter in the error of a result says nothing about the value.
            let rec independent t =
                match t with
                | Optional inner | Outcome(inner, _) when dependsOnParameter t -> independent inner
                | t -> t

            let expected = Option.map independent expected

            // The value is kept until the program ends, so a slice or a `dyn const` can refer to it everywhere.
            let isStart =
                match operand.Kind, Option.map innermost expected with
                | Array _, Some(SliceOf _) | _, Some(DynOf(_, true)) -> true
                | _ -> false

            this.Constant scope expected isStart pos operand
        | _ ->
            let operandType = if op = Not then Some BoolType else expected
            let value = this.Infer scope operandType operand

            match op, value.Type with
            | _, NeverType -> value
            | Negate, IntegerType t when isSigned t -> typed (NegateValue(value, overflow scope Sub)) value.Type pos
            | Negate, FloatingType _ -> typed (NegateValue(value, Wraps)) value.Type pos
            | Negate, IntegerType _ -> fail pos $"{typeName value.Type} has no negative values, so `-` does not apply to it"
            | Not, BoolType -> typed (NotValue value) BoolType pos
            | BitNot, IntegerType _ -> typed (BitNotValue value) value.Type pos
            | BitNot, NamedStruct id when layouts.IsBits id.Id ->
                let number = this.FlagsOf pos "~" value
                typed (SameBits(typed (BitNotValue number) number.Type pos)) value.Type pos
            | (Deref | UnaryOp.AddressOf | UnaryOp.Const), _ -> failwith "handled above"
            | Not, _ -> fail pos $"`!` needs a bool, but this is {typeName value.Type}"
            | BitNot, _ -> fail pos $"`~` needs an integer, but this is {typeName value.Type}"
            | Negate, t ->
                match this.CandidatesOf interfaces["Neg"] t "neg" with
                | [] -> fail pos $"`-` does not apply to {typeName t}, because it does not implement `Neg`"
                | candidates ->
                    let call = this.CallOverloaded scope expected pos "-" (candidates |> List.map (fun c -> { c with Given = [ value ] })) [] []
                    useHidden pos "-" false [ call ]
                    call

    /// Checks two operands. A literal takes the type of the other one.
    member private this.OperandValues scope expected (left: Expr) (right: Expr) : TypedExpr * TypedExpr =
            match literalType left, literalType right with
            | Some a, Some b ->
                let own = if a = f32Type || b = f32Type then f32Type else i32Type

                let target =
                    match expected with
                    | Some(FloatingType _ as t) -> t
                    | Some(IntegerType _ as t) when own = i32Type -> t
                    | _ -> own

                this.Infer scope (Some target) left, this.Infer scope (Some target) right
            | Some _, None ->
                let right = this.Infer scope None right
                this.Infer scope (Some right.Type) left, right
            | _ when isShortVariant left && not (isShortVariant right) ->
                let right = this.Infer scope None right
                this.Infer scope (Some right.Type) left, right
            | _ ->
                let left = this.Infer scope None left
                left, this.Infer scope (Some left.Type) right

    /// Converts two operands to one type.
    member private _.Combine pos op (left: TypedExpr, right: TypedExpr) =
        match commonType left.Type right.Type with
        | Some t -> convert left t, convert right t
        | None ->
            fail pos $"`{operatorText op}` cannot combine {typeName left.Type} and {typeName right.Type}"

    member private this.Binary scope expected pos op left right =
        useHidden right.Pos "operator" true []

        match op with
        | And | Or ->
            let left = this.Expect scope BoolType left
            let right = this.Expect scope BoolType right
            typed (ShortCircuit((op = And), left, right)) BoolType pos
        | Equal | NotEqual | Less | LessEqual | Greater | GreaterEqual ->
            let rightPos = right.Pos
            let left, right = this.OperandValues scope None left right |> this.Combine pos op

            let call name (function': string) result =
                let id = (this.InterfaceFunctions interfaces[name] function').Head.Id
                let address e = typed (AddressOf e) (PointerTo(e.Type, true)) e.Pos
                // The right side must not change the left one after its address was taken.
                let left = if changesNothing right then asPlace left else typed (Temporary left) left.Type left.Pos
                let call = typed (CallFunction(id, [ left.Type ], [ address left; address (asPlace right) ])) result pos
                useHidden rightPos "operator" true [ call ]
                call

            /// `.None`, which is equal only to itself.
            let isNone (e: TypedExpr) = (match e.Type, e.Kind with Optional _, BuildVariant(1, _) -> true | _ -> false)

            match left.Type, op with
            | NeverType, _ -> left
            | _, (Equal | NotEqual) when isNone left || isNone right ->
                let value = if isNone right then left else right
                let test = typed (HoldsVariant(asPlace value, 1)) BoolType pos
                if op = Equal then test else typed (NotValue test) BoolType pos
            | (IntegerType _ | FloatingType _ | CharType), _
            | (BoolType | StringType | PointerTo _ | CFunction _), (Equal | NotEqual) -> typed (Compare(op, left, right)) BoolType pos
            | t, Equal when hasEquality t -> call "Equal" "equal" BoolType
            | t, NotEqual when hasEquality t -> typed (NotValue(call "Equal" "equal" BoolType)) BoolType pos
            | t, (Equal | NotEqual) ->
                fail pos $"values of type {typeName t} cannot be compared, because it does not implement `Equal`"
            | t, _ when isBuiltIn "Comparable" t ->
                let order = call "Comparable" "compare" core.Value.Ordering
                let isOrder i = typed (HoldsVariant(order, i)) BoolType pos

                match op with
                | Less -> isOrder 0
                | Greater -> isOrder 2
                | LessEqual -> typed (NotValue(isOrder 2)) BoolType pos
                | _ -> typed (NotValue(isOrder 0)) BoolType pos
            | t, _ ->
                fail pos $"values of type {typeName t} have no order, because it does not implement `Comparable`"
        | ShiftLeft | ShiftRight ->
            let left = this.Infer scope expected left
            let right = this.Infer scope None right

            match left.Type, right.Type with
            | IntegerType _, IntegerType _ -> typed (Arithmetic(op, left, right, Wraps, false)) left.Type pos
            | _ -> fail pos $"`{operatorText op}` needs integers, but these are {typeName left.Type} and {typeName right.Type}"
        | _ ->
            let interfaceName =
                match op with
                | Add -> Some("Add", "add")
                | Sub -> Some("Sub", "sub")
                | Mul -> Some("Mul", "mul")
                | Div -> Some("Div", "div")
                | Rem -> Some("Rem", "rem")
                | _ -> None

            let isBuiltIn t = isNumber t || t = NeverType

            /// The implementations of the operator for the left operand.
            let implementations name function' (first: TypedExpr) =
                let operator = interfaces[name]

                /// Two numbers never need the implementation in core.cat, which would only make the message less clear.
                let isForNumbers (c: Candidate) = isBuiltIn first.Type && c.Bound[idOf operator.Id.Args.Head] = first.Type

                this.CandidatesOf operator first.Type function' |> List.filter (isForNumbers >> not)

            let call first candidates =
                let candidates = candidates |> List.map (fun c -> { c with Given = [ first ] })
                let call = this.CallOverloaded scope expected pos (operatorText op) candidates [] [ right ]
                useHidden right.Pos "operator" true [ call ]
                call

            /// The left operand and its implementations, if only they can decide the type of the right one, as in
            /// `rotation * Vec3.up()`.
            let deciding =
                match interfaceName with
                | Some(name, function') when this.IsOpenCall scope right && not (this.IsOpenCall scope left) ->
                    let first = this.Infer scope None left

                    if first.Type = NeverType || succeeds (fun () -> this.Infer scope (Some first.Type) right |> ignore; true) then None
                    else
                        match implementations name function' first with
                        | [] -> None
                        | candidates -> Some(first, candidates)
                | _ -> None

            match deciding with
            | Some(first, candidates) -> call first candidates
            | None ->

            let first, second = this.OperandValues scope expected left right

            /// A literal on the left takes its usual type if that implements the operator, and otherwise the only type that does.
            let first =
                match literalType left, interfaceName with
                | Some usual, Some(name, _) when not (isNumber second.Type || second.Type = NeverType) ->
                    let bound = { Interface = { interfaces[name].Id with Args = [ second.Type ] }; Members = [] }
                    let others = if usual = f32Type then [ FloatingType F64 ] else [ f32Type; FloatingType F64 ] @ List.map (snd >> IntegerType) intTypes

                    if this.Meets bound usual then first
                    else
                        match others |> List.filter (fun t -> t <> usual && this.Meets bound t) with
                        | [ t ] -> this.Infer scope (Some t) left
                        | _ -> first
                | _ -> first

            match interfaceName with
            | Some(name, function') when not (isBuiltIn first.Type && isBuiltIn second.Type) ->
                if first.Type = NeverType then first
                elif second.Type = NeverType then second
                else

                match implementations name function' first with
                | [] when isBuiltIn first.Type ->
                    fail pos $"`{operatorText op}` cannot combine {typeName first.Type} and {typeName second.Type}"
                | [] ->
                    fail pos $"`{operatorText op}` does not apply to {typeName first.Type}, because it does not implement `{name}`"
                | candidates ->
                    if not (this.IsFlexible scope right || this.NeedsContext scope right) then known[right] <- (scope, second)
                    call first candidates
            | _ ->

            let left, right = this.Combine pos op (first, second)

            match op, left.Type with
            | _, NeverType -> left
            | _, IntegerType _
            | (Add | Sub | Mul | Div | Rem), FloatingType _ ->
                typed (Arithmetic(op, left, right, overflow scope op, not scope.Unchecked)) left.Type pos
            | (BitAnd | BitOr | BitXor), NamedStruct id when layouts.IsBits id.Id ->
                let a, b = this.FlagsOf pos (operatorText op) left, this.FlagsOf pos (operatorText op) right
                typed (SameBits(typed (Arithmetic(op, a, b, Wraps, false)) a.Type pos)) left.Type pos
            | _, t -> fail pos $"`{operatorText op}` does not apply to {typeName t}"

    /// The number of a variant, if the enum declares numbers, or the integer of a `bits` type. Any other value stays as it is.
    member private _.NumberOf(value: TypedExpr) =
        match layouts.Numbers value.Type, layouts.Bits value.Type with
        | Some(t, _), _ -> typed (VariantNumber(asPlace value)) (IntegerType t) value.Pos
        | _, Some bits -> typed (SameBits value) (IntegerType bits.Integer) value.Pos
        | _ -> value

    /// The integer of a `bits` type, for an operator that needs a type with only flags.
    member private this.FlagsOf pos operator (value: TypedExpr) =
        let number = this.NumberOf value

        match value.Type with
        | NamedStruct id ->
            match layouts.Struct id |> List.tryFind (fun f -> withoutConst f.Type <> BoolType) with
            | Some f ->
                fail pos $"`{operator}` does not apply to `{id.Name}`, because `{f.Name}` is {typeName f.Type} and not a bool. Use the integer, as in `{typeName number.Type}(x)`"
            | None -> number
        | _ -> number

    /// `T(x)` for a `bits` type, where `x` must fit in the integer for every value of its type.
    member private this.ConvertToBits scope pos target arg =
        let integer = IntegerType (layouts.Bits target).Value.Integer
        let value = this.Infer scope (literalType arg |> Option.filter ((=) i32Type) |> Option.map (fun _ -> integer)) arg

        match value.Type, (this.NumberOf value).Type with
        | NeverType, _ -> convert value target
        | IntegerType _ as from, _ when convertsTo from integer -> typed (SameBits(convert value integer)) target pos
        | IntegerType _ as from, _ ->
            fail pos $"{typeName from} might not fit in {typeName integer}. Write `x as! {typeName target}` to stop the program if it does not"
        | from, (IntegerType _ as number) -> fail pos $"{typeName from} cannot be converted to {typeName target}. Convert its integer, as in `{typeName target}({typeName number}(x))`"
        | from, _ -> fail pos $"{typeName from} cannot be converted to {typeName target}"

    /// Checks a new value for a field of a `bits` type. The bits that do not fit in unchecked code are dropped later.
    member private this.IntoField (scope: Scope) (id: TypeId) i (e: Expr) (value: TypedExpr) =
        let t = withoutConst (List.item i (layouts.Struct id)).Type
        let _, count = List.item i (layouts.Bits(NamedStruct id)).Value.Positions
        let low, high = numbersInField layouts t count

        let rec isLiteral (e: Expr) =
            match e.Kind with
            | Int _ | Unary(Negate, { Kind = Int _ }) -> true
            | Tuple [ inner ] -> isLiteral inner
            | _ -> false

        let needsCheck =
            match t, layouts.Bits t with
            | IntegerType t, _ -> minValue t < low || maxValue t > high
            | _, Some inner -> maxValue inner.Integer > high
            | _ -> false

        match value.Kind with
        | IntValue n when isLiteral e ->
            if n < low || n > high then fail value.Pos $"""{n} does not fit in {quantity count "bit"}"""
            value
        | _ when needsCheck && not scope.Unchecked -> typed (IntoField(value, id, i)) value.Type value.Pos
        | _ -> value

    member private this.Cast scope pos value target isChecked =
        let target = withoutConst (this.ResolveIn scope target)
        let value = this.Infer scope None value
        let value = (match target with IntegerType _ -> this.NumberOf value | _ -> value)
        let v = newVariable { Text = "value"; Pos = value.Pos } value.Type false
        let read = typed (Read v) v.Type value.Pos

        /// Whether the cast is possible, if that has to be checked, and the value after it.
        let condition, result, message =
            match value.Type, target with
            | NeverType, _ -> None, convert value target, ""
            | (IntegerType _ | FloatingType _), (IntegerType _ | FloatingType _) ->
                Some(Fits(read, target)), typed (CheckedCast(read, false)) target pos, $"the value does not fit in {typeName target}"
            | CharType, IntegerType _ ->
                Some(Fits(read, target)), typed (CheckedCast(read, false)) target pos, $"the character does not fit in {typeName target}"
            | IntegerType _, CharType ->
                Some(Fits(read, target)), typed (CheckedCast(read, false)) target pos, "the value is not a valid character"
            | IntegerType _, NamedEnum _ when (layouts.Numbers target).IsSome ->
                Some(Fits(read, target)), typed (CheckedCast(read, false)) target pos, $"{typeName target} has no variant with this number"
            | IntegerType _, NamedStruct id when layouts.IsBits id.Id ->
                let integer = IntegerType (layouts.Bits target).Value.Integer
                let number = typed (CheckedCast(read, false)) integer pos
                Some(Fits(read, integer)), typed (SameBits number) target pos, $"the value does not fit in {typeName integer}"
            | NamedStruct a, NamedStruct b when layouts.IsBits a.Id && layouts.IsBits b.Id && a <> b ->
                fail pos $"{typeName value.Type} cannot be cast to {typeName target}. Cast its integer, as in `{typeName (this.NumberOf value).Type}(x) as {typeName target}`"
            | JoinOf types, _ when membersOf target |> List.forall (fun t -> List.contains t types) ->
                Some(HoldsType(read, target)), typed (FromJoin read) target pos, $"the value does not hold a {typeName target}"
            | DynOf(bound, isFixed), PointerTo(t, isConst) ->
                if isFixed && not isConst then
                    fail pos $"a dyn const value cannot be changed, so it can be cast only to *const {typeName t}"

                if not (this.Meets bound t) then
                    fail pos $"{typeName value.Type} never refers to a {typeName t}, which does not implement `{boundName bound}`"

                Some(RefersTo(read, t)), typed (FromDyn read) target pos, $"the value is not a {typeName t}"
            | PointerTo(a, true), PointerTo(b, false) when a = b -> None, typed (CastAddress read) target pos, ""
            | PointerTo(_, true), PointerTo(b, false) ->
                fail pos $"this cast would also remove `const`. Cast to *const {typeName b} first"
            | (PointerTo _ | IntegerType USize), PointerTo(t, _) ->
                let what = if value.Type = IntegerType USize then "address is 0 or" else "address"
                Some(PointsTo(read, t)), typed (CastAddress read) target pos, $"the {what} is not aligned for a {typeName t}"
            | from, _ when convertsTo from target -> None, convert read target, ""
            // A program cannot write through a function pointer, so `const` makes no difference.
            | PointerTo(UnitType, _), CFunction _
            | CFunction _, PointerTo(UnitType, _) -> None, typed (CastAddress read) target pos, ""
            | from, _ -> fail pos $"{typeName from} cannot be cast to {typeName target}"

        let result =
            match condition with
            | None when isChecked -> result
            | None -> convert result (optionOf target)
            | Some condition ->
                let condition = typed condition BoolType pos

                if isChecked then
                    this.Check scope pos condition message result
                else
                    let some = typed (BuildVariant(0, [ 0, result ])) (optionOf target) pos
                    let none = typed (BuildVariant(1, [])) (optionOf target) pos
                    typed (Choose(condition, some, none)) (optionOf target) pos

        if value.Type = NeverType then result
        else typed (Sequence([ Declare(v, value) ], result)) result.Type pos

    /// Converts the branches of an expression, or the elements of an array, to one type. `what` names one of them.
    member private _.Join what expected pos (branches: TypedExpr list) : TypedExpr list * Type =
        let common a (b: TypedExpr) =
            match commonType a b.Type with
            | Some t -> t
            | None -> fail b.Pos $"this {what} is {typeName b.Type}, but another one is {typeName a}"

        let target =
            match expected with
            // If every branch leaves, so does the whole expression.
            | _ when branches |> List.forall (fun b -> b.Type = NeverType) -> NeverType
            | Some t when branches |> List.forall (fun b -> convertsTo b.Type t) -> t
            | _ -> List.fold common NeverType branches

        branches |> List.map (fun b -> convert b target), target

    /// Whether an expression leaves its type to the context, at least in a part of a tuple. An expression with several
    /// values does so if none of them has a type of its own.
    member private this.IsOpen scope (e: Expr) : bool =
        let rec leaves (e: Expr) =
            match e.Kind with
            | Return _ | Break _ | Continue _ -> true
            | Call({ Kind = Name "panic" }, _) -> not (hasVariable scope "panic")
            | BlockValue block | Unchecked block -> last block |> Option.exists leaves
            | _ -> false

        and last (block: Block) =
            match List.tryLast block.Statements with
            | Some { Kind = ExprStatement e } -> Some e
            | _ -> None

        let areOpen branches =
            match branches |> List.filter (Option.exists leaves >> not) with
            | [] -> false
            | rest -> rest |> List.forall (Option.exists (this.IsOpen scope))

        match e.Kind with
        | Tuple parts -> List.exists (this.IsOpen scope) parts
        | Array values -> List.forall (this.IsOpen scope) values
        | BlockValue block | Unchecked block -> areOpen [ last block ]
        | If(_, body, Some otherwise) -> areOpen [ last body; Some otherwise ]
        | Match(_, arms) -> arms |> List.map (fun arm -> Some arm.Body) |> areOpen
        | _ -> this.IsFlexible scope e || this.NeedsContext scope e && not (this.IsFunctionValue scope e)

    /// Checks a branch or an element, unless the others can still decide its type. They can also do so if a `dyn const` is
    /// expected, because that does not decide the type of the value that it refers to.
    member private this.Part scope expected (e: Expr) : Part =
        match expected, e.Kind with
        | Some t, _ when not (isFixedDynamic t) -> Settled(this.Infer scope expected e)
        | _, BlockValue block -> this.BlockPart scope expected block
        | _, Unchecked block -> this.BlockPart { scope with Unchecked = true } expected block
        // A mistake that this finds is reported when the expression is checked.
        | _ when succeeds (fun () -> this.IsOpen scope e) -> Waiting(scope, e, (fun check -> check ()))
        | _ -> Settled(this.InferPart scope expected e)

    member private this.BlockPart scope expected (block: Block) : Part =
        match expected with
        | Some t when not (isFixedDynamic t) -> Settled(this.Block scope expected block)
        | _ ->
            let scope, last, finish = this.StatementsBefore scope block.Statements block.End

            let finish check =
                finish (fun () ->
                    let value: TypedExpr = check ()

                    match value.Type, expected with
                    // A result is converted here, so that `errdefer` can see whether it is a failure.
                    | Outcome _, Some t when convertsTo value.Type t -> convert value t
                    | _ -> value)

            match last with
            | Some e when succeeds (fun () -> this.IsOpen scope e) -> Waiting(scope, e, finish)
            | Some e -> Settled(finish (fun () -> this.InferPart scope expected e))
            | None -> Settled(finish (fun () -> unitAt block.End))

    /// Checks a branch or an element that has a type of its own. A `dyn const` decides a type argument of a call only if
    /// nothing else does. Otherwise the call could return a reference to one of its arguments, which the branch does not keep.
    member private this.InferPart scope expected (e: Expr) : TypedExpr =
        match expected, e.Kind with
        | Some t, Call _ when isFixedDynamic t ->
            withoutMistakes (fun () -> this.Infer scope None e) |> Option.defaultWith (fun () -> this.Infer scope expected e)
        | _ -> this.Infer scope expected e

    /// The type that tuples decide together, each position by itself.
    member private this.TypeOfTuples pos (values: (Scope * Expr) list) : Type option =
        let tuples = values |> List.choose (fun (scope, e) -> match e.Kind with Tuple parts -> Some(parts |> List.map (fun part -> scope, part)) | _ -> None)

        match tuples with
        | first :: _ :: _ when tuples |> List.forall (fun parts -> parts.Length = first.Length) ->
            Some(TupleOf(tuples |> List.transpose |> List.map (this.TypeOfColumn pos)))
        | _ -> None

    /// The type of the parts at one position of several tuples.
    member private this.TypeOfColumn pos (parts: (Scope * Expr) list) : Type =
        let infer (scope, e) =
            let count = errors.Count
            let value = this.Infer scope None e
            // A mistake must be reported again if this attempt is given up.
            if errors.Count = count then this.Remember scope e value
            value

        let waiting, own = parts |> List.partition (fun (scope, e) -> this.IsOpen scope e)
        let own = own |> List.map infer

        if own |> List.exists (fun value -> value.Type <> NeverType) then
            this.Join "part" None pos own |> snd
        else
            match this.TypeOfTuples pos waiting with
            | Some t -> t
            | None -> own @ List.map infer waiting |> this.Join "part" None pos |> snd

    /// Checks the branches or elements that waited, and converts all of them to one type. The ones with a type of their own
    /// decide what the others are checked against.
    member private this.Combined what expected pos (parts: Part list) : TypedExpr list * Type =
        let own = parts |> List.choose (function Settled value -> Some value | Waiting _ -> None)
        let waiting = parts |> List.choose (function Waiting(scope, e, _) -> Some(scope, e) | Settled _ -> None)

        let decided = own |> List.exists (fun value -> value.Type <> NeverType)

        let target =
            if waiting.IsEmpty then None
            elif decided then
                // The others can have different types if each of them converts to the expected one.
                match this.Join what expected pos own |> snd with
                | t when Some t = expected -> own |> List.map _.Type |> commonOf |> Option.orElse expected
                | t -> Some t
            else this.TypeOfTuples pos waiting |> Option.orElse expected

        /// The short form of a variant means one of the expected type, such as `.None`, if the others convert to that.
        let targetOf e =
            match expected with
            | Some t when decided && isShortVariant e && own |> List.forall (fun value -> convertsTo value.Type t) -> expected
            | _ -> target

        parts
        |> List.map (function
            | Settled value -> value
            | Waiting(scope, e, finish) -> finish (fun () -> this.Infer scope (targetOf e) e))
        |> this.Join what expected pos

    member private this.If scope expected pos condition body otherwise =
        let body scope =
            match otherwise with
            | None -> Settled(this.UnitBlock scope body)
            | Some _ -> this.BlockPart scope expected body

        let otherwise () =
            match otherwise with
            | None -> Settled(unitAt pos)
            | Some otherwise -> this.Part scope expected otherwise

        match condition with
        | Test condition ->
            let condition = this.Expect scope BoolType condition

            match this.Combined "branch" expected pos [ body scope; otherwise () ] with
            | [ first; second ], t -> typed (Choose(condition, first, second)) t pos
            | _ -> failwith "two branches stay two branches"
        | LetTest(pattern, value) ->
            this.Matching scope value [ pattern ] (fun subject ->
                let pattern = this.ValuePattern subject.Type pattern
                let arm, inner, shape = this.Arm scope subject pattern
                this.RequireFailing pattern subject.Type shape "if"

                match this.Combined "branch" expected pos [ body inner; otherwise () ] with
                | [ first; second ], t ->
                    let last = { Test = None; Bindings = []; Apart = []; Guard = None; Body = second }
                    typed (Select [ { arm with Body = first }; last ]) t pos
                | _ -> failwith "two branches stay two branches")

    member private this.While scope pos (label: Name option) condition body =
        let loop = { Id = newId (); Label = label |> Option.map _.Text }
        let inner = { scope with Loops = loop :: scope.Loops }

        match condition with
        | Test condition ->
            let condition = this.Expect scope BoolType condition
            typed (WhileLoop(loop.Id, condition, this.UnitBlock inner body)) UnitType pos
        | LetTest(pattern, value) ->
            // while let p = x { ... }  is  while true { if let p = x { ... } else { break } }
            let step =
                this.Matching inner value [ pattern ] (fun subject ->
                    let pattern = this.ValuePattern subject.Type pattern
                    let arm, inner, shape = this.Arm inner subject pattern
                    this.RequireFailing pattern subject.Type shape "while"
                    let body = this.UnitBlock inner body
                    let leave = convert (typed (BreakLoop loop.Id) NeverType pos) UnitType
                    let last = { Test = None; Bindings = []; Apart = []; Guard = None; Body = leave }
                    typed (Select [ { arm with Body = body }; last ]) UnitType pos)

            typed (WhileLoop(loop.Id, typed (BoolValue true) BoolType pos, step)) UnitType pos

    // --- Patterns ---

    /// Stores a value in a variable, so that the tests of a pattern can look at it several times. If a pattern takes a
    /// pointer with `&`, the variable holds a pointer to the original value instead.
    member private this.Matching scope (value: Expr) (patterns: Pattern list) (makeBody: TypedExpr -> TypedExpr) =
        let rec takesPointer (p: Pattern) =
            match p.Kind with
            | NamePattern(byRef, _, _) -> byRef
            | TuplePattern parts | EitherPattern parts -> List.exists takesPointer parts
            | ShortVariantPattern(_, payload) | PathPattern(_, payload) ->
                match payload with
                | Some(Positional parts) -> List.exists takesPointer parts
                | Some(Fields fields) -> fields |> List.exists (fun (_, p) -> Option.exists takesPointer p)
                | None -> false
            | LiteralPattern _ | RangePattern _ | ConstantPattern _ -> false

        let value = this.Infer scope None value
        let byPointer = List.exists takesPointer patterns && value.Type <> NeverType

        if byPointer && not (isPlace value) then
            fail value.Pos "this value has no address, so `&` in a pattern has nothing to point to. Store it in a variable first"

        let stored = if byPointer then addressOf value else value
        let v = newVariable { Text = "subject"; Pos = value.Pos } stored.Type false
        let read = typed (Read v) v.Type value.Pos
        let body = makeBody (if byPointer then typed (Follow read) value.Type value.Pos else read)
        typed (Sequence([ Declare(v, stored) ], body)) body.Type body.Pos

    /// In `if let x = value`, the pattern `x` stands for the value in an option or a result.
    member private _.ValuePattern t (pattern: Pattern) =
        let name =
            match t with
            | Optional _ -> Some "Some"
            | Outcome _ -> Some "Ok"
            | _ -> None

        match name, pattern.Kind with
        | Some name, (NamePattern _ | TuplePattern _) ->
            { pattern with Kind = ShortVariantPattern({ Text = name; Pos = pattern.Pos }, Some(Positional [ pattern ])) }
        | _ -> pattern

    /// `if let` and `while let` are for patterns that can fail.
    member private _.RequireFailing (pattern: Pattern) t shape word =
        if t <> NeverType && Coverage.alwaysMatches layouts t shape then
            fail pattern.Pos $"this pattern always matches. Use `let` instead of `{word} let`"

    /// The arm of a pattern, without its body, and the scope for the body.
    member private this.Arm scope (subject: TypedExpr) (pattern: Pattern) =
        let outer = apart.ToArray()
        apart.Clear()
        let test, bindings, shape = this.Pattern subject pattern
        let places = List.ofSeq apart
        apart.Clear()
        apart.AddRange outer

        for name, group in bindings |> List.groupBy (fun (v: Variable, _) -> v.Name) do
            if group.Length > 1 then fail pattern.Pos $"this pattern declares `{name}` more than once"

        let scope = bindings |> List.fold (fun scope (v, _) -> bind scope v) scope
        { Test = test; Bindings = bindings; Apart = places; Guard = None; Body = unitAt pattern.Pos }, scope, shape

    /// Reports a number in a pattern that the field of a `bits` type never holds.
    member private _.CheckHolds (subject: TypedExpr) pos (n: bigint) =
        match bitsOf layouts subject with
        | Some(_, _, _, count) ->
            let low, high = numbersInField layouts subject.Type count
            if n < low || n > high then fail pos $"""{n} does not fit in {quantity count "bit"}, so this never matches"""
        | None -> ()

    /// The value of a constant in a pattern, with the type of the matched value. The constant is a global variable, or belongs
    /// to a type of number. `hint` says what to do if the name should be a variable.
    member private this.PatternConstant t (constant: Expr) hint : TypedExpr =
        let isSimple t =
            match t with
            | IntegerType _ | FloatingType _ | StringType | CharType | BoolType -> true
            | _ -> false

        let text =
            match constant.Kind with
            | Access({ Kind = Name owner }, name) -> $"{owner}.{name.Text}"
            | Name name ->
                if globals[name].Kind <> Fixed then
                    fail constant.Pos $"`{name}` is a global variable that can change, so it cannot be a pattern{hint}"

                name
            | _ -> failwith "a constant has a name"

        let value = this.Infer (emptyScope ()) None constant

        if value.Type = NeverType then
            // The mistake is in the starting value.
            raise AlreadyReported
        elif not (isSimple value.Type) then
            fail constant.Pos $"`{text}` is a constant of the type {typeName value.Type}, and only a number, a string, a character, or a bool can be a pattern{hint}"
        elif not (isSimple t && convertsTo value.Type t) then
            let hint = match t with PointerTo _ when hint = "" -> ". Add `*` before the value to look behind it" | _ -> hint
            fail constant.Pos $"`{text}` is a constant of the type {typeName value.Type}, so it cannot be a pattern for {typeName t}{hint}"
        else
            convert value t

    /// What a literal or a constant in a pattern matches.
    member private _.PatternValue(value: TypedExpr) : Coverage.Constructor =
        match evaluator.Value.Value(instances.Expr value) with
        | Ok(BoolResult b) -> Coverage.Truth b
        | Ok(IntegerResult n) -> Coverage.Numbers(n, n)
        | Ok(CharResult c) -> Coverage.Numbers(bigint c, bigint c)
        | Ok(StringResult text) -> Coverage.Literal $"\"{text}\""
        | Ok(FloatResult n) when System.Double.IsNaN n ->
            fail value.Pos "this constant is not a number (NaN), which is not equal to any value, so this never matches"
        // `0.0` and `-0.0` are equal.
        | Ok(FloatResult n) when n = 0.0 -> Coverage.Literal "0"
        | Ok(FloatResult n) -> Coverage.Literal(if value.Type = FloatingType F32 then string (float32 n) else string n)
        | Error(_, "") -> raise AlreadyReported
        | Error(pos, reason) -> fail value.Pos $"this constant cannot be computed during compilation: {reason} ({lineOf value.Pos pos})"
        | Ok _ -> failwith "a pattern compares only simple values"

    /// Checks a pattern against a value. Gives the test for whether it matches, the variables that it declares, and its shape.
    member private this.Pattern (subject: TypedExpr) (pattern: Pattern) =
        let pos = pattern.Pos
        let nothing = None, [], Coverage.Anything

        let both a b =
            match a, b with
            | None, t | t, None -> t
            | Some a, Some b -> Some(typed (ShortCircuit(true, a, b)) BoolType pos)

        /// Checks the patterns of several parts. Parts without a pattern match anything.
        let parts count constructor (patterns: (int * TypedExpr * Pattern) list) =
            let results = patterns |> List.map (fun (i, part, pattern) -> i, this.Pattern part pattern)
            let test = results |> List.fold (fun test (_, (t, _, _)) -> both test t) None
            let bindings = results |> List.collect (fun (_, (_, bindings, _)) -> bindings)
            let shapes = results |> List.map (fun (i, (_, _, shape)) -> i, shape) |> Map.ofList
            let shape i = shapes.TryFind i |> Option.defaultValue Coverage.Anything
            test, bindings, Coverage.Built(constructor, List.init count shape)

        /// The pattern of each named field. `{ health }` is short for `{ health: health }`.
        let fieldPatterns owner id variantIndex (layout: FieldLayout list) makePart (fields: (Name * Pattern option) list) =
            for name, group in fields |> List.groupBy (fun (name, _) -> name.Text) do
                if group.Length > 1 then fail (fst group[1]).Pos $"the field `{name}` is listed twice"

            this.OfferFields id variantIndex layout fields

            fields
            |> List.map (fun (name, inner) ->
                match layout |> List.tryFindIndex (fun f -> f.Name = name.Text) with
                | None -> fail name.Pos $"`{owner}` has no field `{name.Text}`"
                | Some i ->
                    useField name.Pos id variantIndex i layout[i].Type
                    let short: Pattern = { Kind = NamePattern(false, name, None); Pos = name.Pos }
                    i, makePart i layout[i].Type, inner |> Option.defaultValue short)

        let variant (id: TypeId) (name: Name) payload =
            if symbols.IsCursor name.Text then
                symbols.Place <- MemberName
                symbols.Offer(fun () -> this.OfferVariants id)

            let i, layout = findVariant name.Pos id name
            let holds = Some(typed (HoldsVariant(subject, i)) BoolType pos)
            let part index t = placeOf (Contents(subject, i, index)) t pos
            let count = layout.Fields.Length

            let test, bindings, shape =
                match payload with
                | None when count = 0 -> parts 0 (Coverage.OfVariant i) []
                | None ->
                    let example = if layout.HasNames then " { ... }" else "(_)"
                    fail pos $"`.{name.Text}` carries data. Match it as `.{name.Text}{example}`"
                | Some(Positional _) when layout.HasNames || count = 0 ->
                    fail pos $"`.{name.Text}` has no unnamed values"
                | Some(Positional patterns) when patterns.Length <> count ->
                    fail pos $"""`.{name.Text}` carries {quantity count "value"}, but this pattern has {patterns.Length}"""
                | Some(Positional patterns) ->
                    patterns
                    |> List.mapi (fun index pattern -> index, part index layout.Fields[index].Type, pattern)
                    |> parts count (Coverage.OfVariant i)
                | Some(Fields _) when not layout.HasNames -> fail pos $"`.{name.Text}` has no named fields"
                | Some(Fields fields) ->
                    fieldPatterns name.Text id (Some i) layout.Fields part fields |> parts count (Coverage.OfVariant i)

            both holds test, bindings, shape

        let literal (e: Expr) =
            let value = this.Expect (emptyScope ()) subject.Type e

            match value.Kind with
            | BoolValue _ | IntValue _ | CharValue _ | StringValue _ | FloatValue _ | NegateValue({ Kind = FloatValue _ }, _) -> value
            | _ -> fail e.Pos "this pattern needs a literal"

        /// The value of a pattern that is a literal or a constant, or of an end of a range.
        let single (p: Pattern) =
            let constant kind pos hint = Some(this.PatternConstant subject.Type { Kind = kind; Pos = pos } hint)

            match p.Kind with
            | LiteralPattern e -> Some(literal e)
            | ConstantPattern name -> constant (Name name.Text) name.Pos ". Use another name to declare a variable"
            // `raylib.KEY_UP`
            | PathPattern([ name ], None) when globals.ContainsKey name.Text -> constant (Name name.Text) name.Pos ""
            // `u8.MAX`
            | PathPattern([ owner; name ], None) when (numberConstant owner.Text name.Text).IsSome || (symbols.IsCursor name.Text && (numberType owner.Text).IsSome) ->
                constant (Access({ Kind = Name owner.Text; Pos = owner.Pos }, name)) owner.Pos ""
            | _ -> None

        let compare op value = typed (Compare(op, subject, value)) BoolType pos

        /// Checks the pattern against the one type of a join that it can match.
        let inJoin types (candidates: Type list) what =
            match candidates with
            | [ t ] ->
                let i = List.findIndex ((=) t) types
                let holds = Some(typed (HoldsType(subject, t)) BoolType pos)
                let test, bindings, shape = this.Pattern (typed (FromJoin subject) t pos) pattern
                both holds test, bindings, Coverage.Built(Coverage.OfVariant i, [ shape ])
            | [] -> fail pos $"no type in {typeName subject.Type} has {what}"
            | _ -> fail pos $"several types in {typeName subject.Type} have {what}. Write the name of the enum before it"

        if subject.Type = NeverType then
            // The pattern can be for any type, so its names are `Never` too, and only a name surely matches everything.
            let rec shapeOf (pattern: Pattern) =
                match pattern.Kind with
                | NamePattern(_, _, None) -> Coverage.Anything
                | TuplePattern parts when parts |> List.forall (fun part -> shapeOf part = Coverage.Anything) -> Coverage.Anything
                | _ -> Coverage.Built(Coverage.Literal $"pattern {pattern.Pos}", [])

            let bindings =
                [ for name in Modules.namesIn pattern |> List.distinct do
                      if name <> "_" then newVariable { Text = name; Pos = pos } NeverType false, subject ]

            None, bindings, shapeOf pattern
        else
            match single pattern with
            | Some value ->
                let constructor = this.PatternValue value
                (match constructor with Coverage.Numbers(n, _) when value.Type <> CharType -> this.CheckHolds subject value.Pos n | _ -> ())
                Some(compare Equal value), [], Coverage.Built(constructor, [])
            | None ->

            match pattern.Kind, subject.Type with
            | NamePattern(true, _, None), _ when not (isPlace subject) ->
                fail pos "this value is a copy, so `&` in the pattern has nothing to point to"
            | NamePattern(true, name, None), _ ->
                let pointer = addressOf subject
                None, [ declareVariable VariableSymbol name pointer.Type false, pointer ], Coverage.Anything
            | NamePattern(byRef, name, Some written), JoinOf types ->
                let t = this.ResolveVariable written
                let wanted = membersOf t

                match wanted |> List.tryFind (fun t -> not (List.contains t types)) with
                | Some missing -> fail written.Pos $"{typeName subject.Type} does not include {typeName missing}"
                | None -> ()

                match t with
                // A smaller join has a layout of its own, so a pointer to it would point to a copy.
                | Parameter _ | MemberOf _ when byRef && isPlace subject ->
                    fail pos $"{typeName t} can be a join, and the value is then a copy, so `&` in the pattern has nothing to point to"
                | _ -> ()

                let holds = typed (HoldsType(subject, t)) BoolType pos
                let _, bindings, _ = this.Pattern (typed (FromJoin subject) t pos) { pattern with Kind = NamePattern(byRef, name, None) }

                let shapes =
                    wanted
                    |> List.map (fun t ->
                        Coverage.Built(Coverage.OfVariant(List.findIndex ((=) t) types), [ Coverage.Anything ]))

                Some holds, bindings, (match shapes with [ shape ] -> shape | _ -> Coverage.OneOf shapes)
            | NamePattern(_, _, Some written), t ->
                fail written.Pos $"a pattern with a type is for a join of types, but this is {typeName t}"
            | NamePattern(false, name, None), _ ->
                let v = declareVariable VariableSymbol name subject.Type false
                None, (if name.Text = "_" then [] else [ v, subject ]), Coverage.Anything
            | RangePattern(first, last, inclusive), _ ->
                let rangeEnd p =
                    match single p, p.Kind with
                    | Some value, _ -> value
                    | None, PathPattern(path, _) ->
                        let path = path |> List.map _.Text |> String.concat "."
                        fail p.Pos $"an end of a range must be a literal or a constant, and `{path}` is not a constant"
                    | None, _ -> fail p.Pos "an end of a range must be a literal or a constant"

                let low, high = rangeEnd first, rangeEnd last

                match this.PatternValue low, this.PatternValue high with
                | Coverage.Numbers(a, _), Coverage.Numbers(b, _) ->
                    let b = if inclusive then b else b - 1I
                    if b < a then fail pos "this range is empty, so it never matches"
                    this.CheckHolds subject first.Pos a
                    this.CheckHolds subject last.Pos b
                    let isBelow = compare (if inclusive then LessEqual else Less) high
                    let test = typed (ShortCircuit(true, compare GreaterEqual low, isBelow)) BoolType pos
                    Some test, [], Coverage.Built(Coverage.Numbers(a, b), [])
                | _ -> fail pos $"a range pattern needs integers or characters, but this is {typeName subject.Type}"
            | TuplePattern _, TupleOf types when hasExpansion types ->
                fail pos $"a pattern cannot match {typeName subject.Type}, because its number of elements is not known here. Take it apart with a declaration, as in `let (...values) = row`"
            | TuplePattern patterns, TupleOf types when patterns.Length = types.Length ->
                List.zip types patterns
                |> List.mapi (fun i (t, pattern) -> i, placeOf (Part(subject, i)) t pattern.Pos, pattern)
                |> parts types.Length Coverage.Whole
            | TuplePattern patterns, t ->
                fail pos $"a pattern for a tuple of {patterns.Length} elements cannot match {typeName t}"
            | ShortVariantPattern(name, payload), NamedEnum id -> variant id name payload
            | ShortVariantPattern(name, _), JoinOf types ->
                let hasVariant t =
                    match t with
                    | NamedEnum id ->
                        if symbols.IsCursor name.Text then
                            symbols.Place <- MemberName
                            symbols.Offer(fun () -> this.OfferVariants id)

                        layouts.Enum id |> List.exists (fun v -> v.Name = name.Text)
                    | _ -> false

                inJoin types (List.filter hasVariant types) $"a variant `{name.Text}`"
            | PathPattern(path, _), JoinOf types ->
                let isNamed t =
                    match t with
                    | NamedEnum id | NamedStruct id -> id.Name = path.Head.Text
                    | _ -> false

                inJoin types (List.filter isNamed types) $"the name `{path.Head.Text}`"
            | ShortVariantPattern _, PointerTo _ -> fail pos "this is a pointer. Add `*` before the value to look behind it"
            | ShortVariantPattern(name, _), t -> fail pos $"{typeName t} has no variant `{name.Text}`"
            | PathPattern(_, _), PointerTo _ -> fail pos "this is a pointer. Add `*` before the value to look behind it"
            | PathPattern([ owner; name ], payload), NamedEnum id when owner.Text = id.Name ->
                this.UseType owner.Pos owner.Text
                variant id name payload
            | PathPattern([ owner ], Some(Fields fields)), NamedStruct id when owner.Text = id.Name ->
                let layout = (layouts.Struct id)
                this.UseType owner.Pos owner.Text
                if isOwned subject.Type then apart.Add subject

                for name, _ in fields do
                    layout |> List.tryFindIndex (fun f -> f.Name = name.Text) |> Option.iter (fun i -> this.CheckField id i name)

                fields
                |> fieldPatterns id.Name id None layout (fun i t -> placeOf (Part(subject, i)) t pos)
                |> parts layout.Length Coverage.Whole
            | PathPattern(path, _), t ->
                let path = path |> List.map _.Text |> String.concat "."
                fail pos $"`{path}` cannot match {typeName t}"
            | (LiteralPattern _ | ConstantPattern _), _ -> failwith "`single` handles these patterns"
            | EitherPattern patterns, _ ->
                let before = apart.Count

                let results, places =
                    patterns
                    |> List.map (fun pattern ->
                        let result = this.Pattern subject pattern
                        let places = apart.GetRange(before, apart.Count - before) |> List.ofSeq
                        apart.RemoveRange(before, apart.Count - before)
                        result, places)
                    |> List.unzip

                // Another alternative could match the same struct as a whole.
                places.Head
                |> List.filter (fun place -> places.Tail |> List.forall (List.exists (isSamePlace place)))
                |> apart.AddRange

                let names (_, bindings, _) = bindings |> List.map (fun (v: Variable, _) -> v.Name) |> List.sort
                let first = List.head results

                for alternative, result in List.zip patterns results do
                    if names result <> names first then
                        fail alternative.Pos "every alternative must declare the same names"

                /// The value of a variable comes from the first alternative that matches.
                let binding (v: Variable, _) =
                    let candidates =
                        List.zip patterns results
                        |> List.map (fun (alternative, (test, bindings, _)) ->
                            let other, value = bindings |> List.find (fun (other: Variable, _) -> other.Name = v.Name)

                            if other.Type <> v.Type then
                                fail alternative.Pos $"`{v.Name}` is {typeName other.Type} here, but {typeName v.Type} in another alternative"

                            test, value)

                    let choose (test, value) rest =
                        match test with
                        | Some test -> typed (Choose(test, value, rest)) v.Type pos
                        | None -> value

                    v, List.foldBack choose (List.take (candidates.Length - 1) candidates) (snd (List.last candidates))

                let bindings = first |> (fun (_, bindings, _) -> List.map binding bindings)

                let test =
                    if results |> List.exists (fun (test, _, _) -> test.IsNone) then
                        None
                    else
                        results
                        |> List.choose (fun (test, _, _) -> test)
                        |> List.reduce (fun a b -> typed (ShortCircuit(false, a, b)) BoolType pos)
                        |> Some

                test, bindings, Coverage.OneOf(results |> List.map (fun (_, _, shape) -> shape))

    member private this.Match scope expected pos value (arms: Arm list) =
        this.Matching scope value (arms |> List.choose _.Pattern) (fun subject ->
            let patterns = arms |> List.filter _.Guard.IsNone |> List.choose _.Pattern
            let mutable earlier = []

            let arms =
                [ for arm in arms do
                      let everything: Pattern = { Kind = NamePattern(false, { Text = "_"; Pos = arm.Pos }, None); Pos = arm.Pos }
                      let typedArm, inner, shape = this.Arm scope subject (defaultArg arm.Pattern everything)

                      if subject.Type <> NeverType && not (Coverage.isUseful layouts subject.Type (List.rev earlier) shape) then
                          fail arm.Pos "this arm can never be used, because the arms above it match everything that it matches"

                      let guard = arm.Guard |> Option.map (this.Expect inner BoolType)
                      if guard.IsNone then earlier <- shape :: earlier
                      { typedArm with Guard = guard }, this.Part inner expected arm.Body ]

            if subject.Type <> NeverType then
                match Coverage.uncovered layouts subject.Type (List.rev earlier) with
                | Some example ->
                    /// Whether the pattern would match the example with a variable in the place of a constant.
                    let wouldMatch pattern =
                        let _, _, shape = this.Arm scope subject pattern
                        not (Coverage.isUseful layouts subject.Type [ shape ] example)

                    /// Constants of one pattern that only together keep it from matching the example.
                    let severalConstants pattern =
                        let matchesWithout (names: Name list) = wouldMatch (withoutConstants (names |> List.map _.Pos |> set) pattern)
                        let all = bareConstants pattern

                        if all.Length > 1 && matchesWithout all then
                            // A constant that can stay does not explain the example.
                            let needed =
                                (all, all)
                                ||> List.fold (fun needed name ->
                                    let others = needed |> List.filter (fun other -> other.Pos <> name.Pos)
                                    if matchesWithout others then others else needed)

                            Some(needed |> List.map _.Text |> List.distinct)
                        else
                            None

                    let hint =
                        match patterns |> List.collect withoutOneConstant |> List.tryFind (fun (_, _, pattern) -> wouldMatch pattern) with
                        | Some(name, text, _) ->
                            let matching = match text with Some text when text <> name.Text -> $"`{text}`" | _ -> "it"
                            $". `{name.Text}` is a constant, so {matching} matches only one value"
                        | None ->
                            match List.tryPick severalConstants patterns with
                            | Some [ name ] -> $". `{name}` is a constant, so it matches only one value"
                            | Some names ->
                                let quoted = names |> List.map (fun name -> $"`{name}`")
                                let start = List.take (quoted.Length - 1) quoted |> String.concat ", "
                                let comma = if quoted.Length > 2 then "," else ""
                                $". {start}{comma} and {List.last quoted} are constants, so they match only one value each"
                            | None -> ""

                    fail pos $"this `match` does not handle every value, for example `{Coverage.describe layouts subject.Type example}`{hint}"
                | None -> ()

            let bodies, t = this.Combined "branch" expected pos (List.map snd arms)
            typed (Select(List.map2 (fun (arm, _) body -> { arm with Body = body }) arms bodies)) t pos)

    // --- Structs and enums ---

    member private this.ShortVariant scope expected pos name contents =
        /// The enum that has the variant. It can be the value in an option or a result, or a type of a join.
        let rec find t =
            match t with
            | NamedEnum id when layouts.Enum id |> List.exists (fun v -> v.Name = name) -> [ t ]
            | Optional t | Outcome(t, _) | Const t -> find t
            | JoinOf types -> List.collect find types
            | _ -> []

        match expected with
        | Some NeverType -> typed UnitValue NeverType pos
        | Some t ->
            match find t, innermost t with
            | [ NamedEnum id ], _
            // This reports that the variant does not exist.
            | [], NamedEnum id -> this.BuildVariant scope pos id None { Text = name; Pos = pos } contents
            | [], _ -> fail pos $"expected {typeName t}, so `.{name}` cannot be a variant here"
            | _ -> fail pos $"several types in {typeName t} have a variant `{name}`. Write the name of the enum before it"
        | None -> fail pos $"the type of `.{name}` is not known here. Write the name of the enum before it"

    /// Builds a variant. `contents` is missing for `Direction.North`.
    member private this.BuildVariant scope pos (id: TypeId) expected name (contents: Choice<Expr list, (Name * Expr option) list> option) =
        let i, layout = findVariant name.Pos id name

        // The type arguments that are not written follow from the contents or from the context.
        let id, layout =
            match this.OpenParameters(NamedEnum id) with
            | [] -> id, layout
            | parameters ->
                let pairs = this.VariantPairs layout contents
                let args = this.Solve scope pos Map.empty parameters [] pairs (Some(NamedEnum id)) expected $"{id.Name}.{name.Text}"
                let id = { id with Args = id.Args |> List.map (substitute args) }
                if id.Id <> optionId && id.Id <> resultId then List.iter (this.RefuseOwnedArgument pos id.Name) id.Args
                id, List.item i (layouts.Enum id)

        (match contents with Some(Choice2Of2 fields) -> this.OfferFields id (Some i) layout.Fields fields | _ -> ())
        let count = layout.Fields.Length
        let full = $"{id.Name}.{name.Text}"

        let parts =
            match contents with
            | None when count = 0 -> []
            | None when layout.HasNames -> fail pos $"`{full}` needs its fields, as in `{full} {{ ... }}`"
            | None -> fail pos $"""`{full}` needs {quantity count "value"}, as in `{full}(...)`"""
            | Some(Choice1Of2 _) when layout.HasNames || count = 0 -> fail pos $"`{full}` has no unnamed values"
            | Some(Choice1Of2 values) when values.Length <> count ->
                fail pos $"""`{full}` needs {quantity count "value"}, but this has {values.Length}"""
            | Some(Choice1Of2 values) ->
                List.map2 (fun (f: FieldLayout) value -> this.Expect scope f.Type value) layout.Fields values |> List.indexed
            | Some(Choice2Of2 _) when not layout.HasNames -> fail pos $"`{full}` has no named fields"
            | Some(Choice2Of2 fields) -> this.FieldValues scope false pos (fun index (field: Name) -> useField field.Pos id (Some i) index layout.Fields[index].Type) full layout.Fields fieldDefaults[id.Id, i] (this.TypeNamesOf id) fields

        typed (BuildVariant(i, parts)) (NamedEnum id) pos

    /// The values of all fields: first the ones that are written, and then the default values of the others.
    /// `isStart` tells whether the struct value is an argument or a starting value, so that its fields can use temporary
    /// storage as well.
    member private this.FieldValues scope isStart pos checkField owner (layout: FieldLayout list) (defaults: Expr option list) typeNames fields =
        let values =
            this.WrittenValues checkField owner layout fields (fun i value ->
                (if isStart then this.ExpectStart else this.Expect) scope layout[i].Type value)

        let isWritten i = values |> List.exists (fun (j, _) -> i = j)

        let rest =
            List.zip layout defaults
            |> List.indexed
            |> List.filter (fun (i, _) -> not (isWritten i))

        match rest |> List.filter (fun (_, (_, value)) -> value.IsNone) with
        | [] -> ()
        | missing ->
            let names = missing |> List.map (fun (_, (f, _)) -> $"`{f.Name}`") |> String.concat ", "
            fail pos $"this `{owner}` has no value for {names}"

        values @ (rest |> List.map (fun (i, (f, value)) -> 
            i, withTypeNames typeNames None (fun () -> this.Expect (emptyScope ()) f.Type value.Value)))

    /// The values of the fields that are written, in this order. `check` gets the number of the field.
    member private _.WrittenValues checkField owner (layout: FieldLayout list) (fields: (Name * Expr option) list) check : (int * TypedExpr) list =
        let written =
            fields
            |> List.map (fun (name: Name, value) ->
                match layout |> List.tryFindIndex (fun f -> f.Name = name.Text) with
                | None -> fail name.Pos $"`{owner}` has no field `{name.Text}`"
                | Some i ->
                    checkField i name
                    i, name, defaultArg value { Kind = Name name.Text; Pos = name.Pos })

        for _, group in written |> List.groupBy (fun (i, _, _) -> i) do
            if group.Length > 1 then
                let _, name, _ = group[1]
                fail name.Pos $"the field `{name.Text}` has two values"

        written |> List.map (fun (i, _, value) -> i, check i value)

    /// The types of the fields that a struct value writes, with their values.
    member private _.FieldPairs (layout: FieldLayout list) (fields: (Name * Expr option) list) : (Type * Expr) list =
        fields
        |> List.choose (fun (name: Name, value) ->
            layout
            |> List.tryFind (fun f -> f.Name = name.Text)
            |> Option.map (fun f -> f.Type, defaultArg value { Kind = Name name.Text; Pos = name.Pos }))

    member private this.VariantPairs (layout: VariantLayout) (contents: Choice<Expr list, (Name * Expr option) list> option) : (Type * Expr) list =
        match contents with
        | Some(Choice1Of2 values) when values.Length = layout.Fields.Length ->
            List.map2 (fun (f: FieldLayout) value -> f.Type, value) layout.Fields values
        | Some(Choice2Of2 fields) -> this.FieldPairs layout.Fields fields
        | _ -> []

    member private this.StructValue scope isStart expected pos owner fields =
        (match owner.Kind with
         | Variant _ | Access _ when symbols.HasCursor -> this.AtCursor scope expected owner
         | _ -> ())

        match owner.Kind with
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice2Of2 fields))
        | Access(inner, name) when (this.VariantOwner scope inner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope inner name).Value expected name (Some(Choice2Of2 fields))
        | Name _ | SelfTypeValue | TypeArgs _ ->
            match this.TypeNamed scope owner, owner.Kind with
            | Some(NamedStruct id), _ ->
                if types.ContainsKey id.Name then this.OfferFields id None (layouts.Struct id) fields

                let id =
                    match this.OpenParameters(NamedStruct id) with
                    | [] -> id
                    | parameters ->
                        let pairs = this.FieldPairs (layouts.Struct id) fields
                        let args = this.Solve scope pos Map.empty parameters [] pairs (Some(NamedStruct id)) expected id.Name
                        let id = { id with Args = id.Args |> List.map (substitute args) }
                        List.iter (this.RefuseOwnedArgument pos id.Name) id.Args
                        id

                let layout = layouts.Struct id

                if layouts.Unions.Contains id.Id then
                    match fields with
                    | [ name, value ] ->
                        match layout |> List.tryFindIndex (fun f -> f.Name = name.Text) with
                        | None -> fail name.Pos $"`{id.Name}` has no field `{name.Text}`"
                        | Some i ->
                            useField name.Pos id None i layout[i].Type
                            let value = defaultArg value { Kind = Name name.Text; Pos = name.Pos }
                            typed (Build [ i, this.Expect scope layout[i].Type value ]) (NamedStruct id) pos
                    | _ -> fail pos "a value of a union has exactly one field"
                else

                let checkField i (name: Name) =
                    useField name.Pos id None i layout[i].Type
                    this.CheckField id i name

                if layouts.IsBits id.Id then
                    // A field that is left out has only bits that are 0.
                    let check i value = this.Expect scope layout[i].Type value |> this.IntoField scope id i value
                    typed (Build(this.WrittenValues checkField id.Name layout fields check)) (NamedStruct id) pos
                else

                let values = this.FieldValues scope isStart pos checkField id.Name layout fieldDefaults[id.Id, 0] (this.TypeNamesOf id) fields
                typed (Build values) (NamedStruct id) pos
            | Some(NamedEnum id), _ -> fail pos $"`{id.Name}` is an enum, so a value needs the name of a variant"
            | _, Name name -> fail pos $"there is no struct `{name}`"
            | _ -> fail pos "this is not a struct"
        | _ -> unsupported pos "this kind of struct value"

    member private this.For scope pos label byRef binding sequence body =
        let start, stop, inclusive =
            match sequence.Kind with
            | Range(Some start, Some stop, inclusive) -> start, stop, inclusive
            | Range _ -> fail sequence.Pos "this range needs a start and an end"
            | _ -> failwith "handled by ForEach"

        if byRef then
            fail pos "a range computes its numbers, so there is nothing for `&` to point to"

        let name =
            match binding with
            | NameBinding name -> name
            | _ -> fail pos "the elements of a range are numbers, so the loop needs one name"

        let start, stop = this.RangeEnds scope sequence.Pos None start stop

        let variable = declareVariable VariableSymbol name start.Type false
        let loop = { Id = newId (); Label = label |> Option.map _.Text }
        let body = this.UnitBlock (bind { scope with Loops = loop :: scope.Loops } variable) body
        typed (RangeLoop(loop.Id, variable, start, stop, inclusive, body)) UnitType pos

    /// A loop over the elements of an array or a slice. It becomes a loop over their indexes.
    member private this.ForEach scope pos label byRef binding sequence body =
        let sequence = this.Infer scope None sequence
        // Without `&`, the loop can use a copy.
        if byRef then noAddress sequence |> Option.iter (fun reason -> fail sequence.Pos $"no pointer can refer to an element of this field: {reason}")

        let element, isConst, whole =
            match sequence.Type with
            | SliceOf(t, isConst) -> t, isConst, sequence
            | ArrayOf(t, _) ->
                let place = asPlace sequence
                let isConst = (obstacle place).IsSome || t <> withoutConst t
                let t = withoutConst t
                t, isConst, typed (TakeSlice(place, None, None, false, false)) (SliceOf(t, isConst)) sequence.Pos
            | NeverType -> NeverType, false, sequence
            | PointerTo(t, _) when this.CanLoop t ->
                fail sequence.Pos "a loop does not work through a pointer. Add `*` before it"
            | t -> t, false, sequence

        match sequence.Type with
        | SliceOf _ | ArrayOf _ | NeverType -> this.ForElements scope pos label byRef binding sequence element isConst whole body
        | _ -> this.ForIterator scope pos label byRef binding sequence body

    /// Whether `for` works with a type.
    member private _.CanLoop t =
        not (this.Matches interfaces["Iterable"].Id.Id t).IsEmpty

    /// A loop over the elements that an iterator gives.
    member private this.ForIterator scope pos label byRef binding (sequence: TypedExpr) body =
        let place = asPlace sequence
        let canChange = isPlace sequence && (obstacle sequence).IsNone
        let has name = not (this.Matches interfaces[name].Id.Id sequence.Type).IsEmpty

        let interfaceName, function', isConst =
            match byRef with
            | false when has "Iterable" -> "Iterable", "iter", true
            | false when sequence.Type = StringType ->
                fail sequence.Pos "a loop over a string needs `.chars()` for its characters, or `.bytes()` for its bytes"
            | false -> fail sequence.Pos $"a loop needs an array, a slice, or a type that implements `Iterable`, but this is {typeName sequence.Type}"
            | true when canChange && has "IterableRef" -> "IterableRef", "iter_ref", false
            | true when has "IterableConstRef" -> "IterableConstRef", "iter_const_ref", true
            | true when has "IterableRef" ->
                let reason = if isPlace sequence then (obstacle sequence).Value else "this value has no variable"
                fail sequence.Pos $"{typeName sequence.Type} gives pointers only if it can be changed, but {reason}"
            | true ->
                fail sequence.Pos $"{typeName sequence.Type} computes its elements, or does not implement `IterableRef`, so there is nothing for `&` to point to"

        let call name (function': string) self args =
            let info = (this.InterfaceFunctions interfaces[name] function').Head
            let result = this.ResultOf pos info |> substitute (Map.ofList [ idOf info.TypeParameters.Head, self ])
            typed (CallFunction(info.Id, [ self ], args)) result pos

        let start = call interfaceName function' sequence.Type [ typed (AddressOf place) (PointerTo(sequence.Type, isConst)) sequence.Pos ]
        let iterator = newVariable { Text = "iterator"; Pos = pos } start.Type true
        let address = typed (AddressOf(typed (Read iterator) iterator.Type pos)) (PointerTo(iterator.Type, false)) pos
        let next = call "Iterator" "next" iterator.Type [ address ]

        useHidden sequence.Pos "for" true [ start; next ]

        let element =
            match next.Type with
            | Optional t -> t
            | _ -> failwith "`next` returns an option"

        let step = newVariable { Text = "next"; Pos = pos } next.Type false
        let readStep = typed (Read step) step.Type pos
        let declared = this.Local false binding (typed (Contents(readStep, 0, 0)) element pos)
        let loop = { Id = newId (); Label = label |> Option.map (fun (label: Name) -> label.Text) }
        let inner = declared |> List.fold (fun scope (v, _) -> bind scope v) { scope with Loops = loop :: scope.Loops }
        let body = typed (Sequence(List.map Declare declared, this.UnitBlock inner body)) UnitType pos
        let leave = convert (typed (BreakLoop loop.Id) NeverType pos) UnitType
        let has = typed (HoldsVariant(readStep, 0)) BoolType pos
        let body = typed (Sequence([ Declare(step, next) ], typed (Choose(has, body, leave)) UnitType pos)) UnitType pos
        let loop = typed (WhileLoop(loop.Id, typed (BoolValue true) BoolType pos, body)) UnitType pos
        typed (Sequence([ Declare(iterator, start) ], loop)) UnitType pos

    member private this.ForElements scope pos label byRef binding (sequence: TypedExpr) element isConst whole body =
        let slice = newVariable { Text = "elements"; Pos = pos } whole.Type false
        let index = newVariable { Text = "i"; Pos = pos } (IntegerType USize) false
        let readSlice = typed (Read slice) slice.Type sequence.Pos
        let place = typed (Element(readSlice, typed (Read index) index.Type pos, false)) element pos

        let value =
            if byRef then typed (AddressOf place) (PointerTo(element, isConst)) pos
            else place

        if sequence.Type = NeverType then
            sequence
        else
            let declared = this.Local false binding value
            let loop = { Id = newId (); Label = label |> Option.map _.Text }
            let inner = declared |> List.fold (fun scope (v, _) -> bind scope v) { scope with Loops = loop :: scope.Loops }
            let body = this.UnitBlock inner body
            let body = typed (Sequence(List.map Declare declared, body)) UnitType pos
            let number n = typed (IntValue n) (IntegerType USize) pos
            let length = typed (Length readSlice) (IntegerType USize) pos
            let loop = typed (RangeLoop(loop.Id, index, number 0I, length, false, body)) UnitType pos
            typed (Sequence([ Declare(slice, whole) ], loop)) UnitType pos

    // --- Functions as values ---

    /// Whether an expression names a function without calling it, or is a closure.
    member private this.IsFunctionValue scope (e: Expr) =
        match e.Kind with
        | Expansion _ -> this.AboutArgument scope e (this.IsFunctionValue scope)
        | Closure _ -> true
        | TypeArgs(inner, _) -> (this.TypeNamed scope e).IsNone && this.IsFunctionValue scope inner
        | Name name -> not (hasVariable scope name) && not (globals.ContainsKey name) && (this.FunctionsIn scope name).IsSome
        | Access({ Kind = Name owner }, _) when (numberType owner).IsSome -> false
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome -> false
        | Access(owner, _) ->
            (this.TypeNamed scope e).IsNone && ((this.TypeNamed scope owner).IsSome || this.IsInterface scope owner)
        | _ -> false

    /// Whether the type of an argument can only be found with the help of its parameter.
    member private this.NeedsContext scope (arg: Expr) =
        match arg.Kind with
        | Expansion _ -> this.AboutArgument scope arg (this.NeedsContext scope)
        | Uninit | Array [] -> true
        | Call({ Kind = Name "default" }, []) -> true
        | _ ->
            match valueBehindAddress arg with
            | Some value -> this.NeedsContext scope value && not (this.IsFunctionValue scope value)
            | None -> isShortVariant arg || this.IsFunctionValue scope arg || this.IsOpenCall scope arg

    /// Whether the type of an expression can depend on its context. A range, an array, or a value of a generic type gets its
    /// type from its parts, so it depends on the context only if none of them has a type of its own.
    member private this.IsFlexible scope (e: Expr) =
        let isOpen (e: Expr) = this.IsFlexible scope e || this.NeedsContext scope e && not (this.IsFunctionValue scope e)

        /// Whether nothing in these fields decides the type arguments of a value of the type.
        let leavesOpen t (pairs: (Type * Expr) list) =
            match this.OpenParameters t with
            | [] -> false
            | parameters ->
                let ids = parameters |> List.map idOf |> Set.ofList
                pairs |> List.forall (fun (pattern, value) -> not (this.Mentions ids pattern) || isOpen value)

        let variantLeavesOpen owner (name: Name) contents =
            match this.VariantOwner scope owner name with
            | Some id -> leavesOpen (NamedEnum id) (this.VariantPairs (snd (findVariant name.Pos id name)) contents)
            | None -> false

        match e.Kind with
        | Expansion _ -> this.AboutArgument scope e (this.IsFlexible scope)
        | Tuple parts -> List.exists (this.IsFlexible scope) parts
        | Range(Some start, Some stop, _) -> isOpen start && isOpen stop
        | Array values -> List.forall isOpen values
        | _ when isShortVariant e || (literalType e).IsSome -> true
        | _ when (valueBehindAddress e).IsSome -> this.IsFlexible scope (valueBehindAddress e).Value
        | Call({ Kind = Access(owner, name) }, values) -> variantLeavesOpen owner name (Some(Choice1Of2 values))
        | StructValue({ Kind = Access(owner, name) }, fields) when (this.VariantOwner scope owner name).IsSome ->
            variantLeavesOpen owner name (Some(Choice2Of2 fields))
        | StructValue(owner, fields) ->
            match this.TypeNamed scope owner with
            | Some(NamedStruct id as t) -> leavesOpen t (this.FieldPairs (layouts.Struct id) fields)
            | _ -> false
        | _ -> false

    /// Whether this is a call without arguments whose type arguments only the context can decide, such as `Vec3.up()`.
    member private this.IsOpenCall scope (e: Expr) =
        match e.Kind with
        | Call(callee, []) ->
            let functions =
                match callee.Kind with
                | Name name when not (hasVariable scope name) -> this.FunctionsIn scope name |> Option.defaultValue []
                | Access(owner, name) ->
                    match this.TypeNamed scope owner with
                    | Some t -> this.MethodsOf t name |> List.map _.Info
                    | None -> []
                | _ -> []

            functions |> List.exists (fun f -> not f.TypeParameters.IsEmpty)
            && not (succeeds (fun () -> this.InferArgument scope e |> ignore; true))
        | _ -> false

    /// The name of an interface, as in `Damageable.damage(&player, 5)`.
    member private this.IsInterface scope (e: Expr) =
        match e.Kind with
        | Name name when interfaces.ContainsKey name && not (hasVariable scope name) ->
            this.UseType e.Pos name
            true
        | _ -> false

    /// The functions that a name can mean. The ones of a block hide the ones outside it.
    member private this.FunctionsIn (scope: Scope) name : FunctionInfo list option =
        match scope.Functions.TryFind name with
        | Some local -> Some(local.Declarations |> List.collect (this.Signatures(InFunction local)))
        | None when functions.ContainsKey name -> Some(this.FunctionsNamed name)
        | None -> None

    member private this.NamedCandidates (scope: Scope) pos name : Candidate list =
        // A function in a block belongs to the same copy of the enclosing function as its caller.
        let outer =
            match scope.Functions.TryFind name with
            | Some local -> local.TypeParameters |> List.map (fun p -> idOf p, p) |> Map.ofList
            | None -> Map.empty

        (this.FunctionsIn scope name).Value
        |> List.map (fun info -> { Info = info; Given = []; Bound = outer; Open = []; Empty = [] })
        |> this.OnlyVisible pos (Modules.moduleOf name) name

    /// Leaves out the functions that are private to another module, unless there is nothing else to report.
    member private this.OnlyVisible pos owner name (candidates: Candidate list) =
        let isVisible (c: Candidate) = not (hiddenFunctions.Contains c.Info.Name) || this.CanUse pos owner

        match candidates |> List.filter isVisible with
        | [] when not candidates.IsEmpty -> fail pos $"`{name}` is private to the module `{owner}`"
        | visible -> visible

    /// Makes a struct type for a closure or something like it. The same parts always give the same type, because an
    /// expression can be checked several times.
    member private _.MadeType (source: obj) (types: Type list) (names: string list) description (fields: (string * Type) list) : TypeId * bool =
        let key = source, types @ enclosing, names

        let id, isNew =
            match madeTypes.TryGetValue key with
            | true, id -> id, false
            | _ ->
                let id = newId ()
                madeTypes.Add(key, id)
                id, true

        if isNew then
            layouts.SetStruct(id, enclosing |> List.map idOf, fields |> List.map (fun (name, t) -> { Name = name; Type = t }: FieldLayout))
            embedded.Add(id, [])

        { Id = id; Name = description; Args = enclosing }, isNew

    /// Selects between functions that fit equally well. The one of the module that contains the call wins, or of the
    /// nearest module around it.
    member private _.Nearest pos name (tied: 'a list) (infoOf: 'a -> FunctionInfo) : 'a option =
        let owner item = moduleAt (infoOf item).Name.Pos

        program.Scopes.Around(moduleAt pos)
        |> List.tryPick (fun path ->
            match tied |> List.filter (fun item -> owner item = path) with
            | [] -> None
            | own -> Some(path, own))
        |> function
            | Some(path, [ own ]) ->
                let place path = if path = "" then "the language" else $"the module `{path}`"

                let others =
                    tied |> List.map owner |> List.filter ((<>) path) |> List.distinct |> List.map place |> String.concat " and "

                warn pos $"`{name}` could also be the one from {others}. This uses the one from {place path}, which is nearer"
                Some own
            | _ -> None

    /// A function as a value. `expected` are the types of the parameters that the context needs, as far as they are known.
    member private this.FunctionValue scope (e: Expr) (expected: Type option list option) : TypedExpr =
        let callee, isStated, stated =
            match e.Kind with
            | TypeArgs(inner, args) -> inner, true, args |> List.map (this.TypeArgument scope)
            | _ -> e, false, []

        let name, namePos, candidates =
            match callee.Kind with
            | Name name -> name, e.Pos, this.NamedCandidates scope e.Pos name
            | Access(owner, name) -> name.Text, name.Pos, this.QualifiedCandidates scope owner name
            | _ -> failwith "this is not a function"

        let candidates =
            match candidates |> List.filter (fun (c: Candidate) -> not c.Info.TakesPack) with
            | [] when not candidates.IsEmpty ->
                fail e.Pos $"`{name}` takes any number of arguments, so it is not a value. Write a closure that calls it, as in `x => {name}(x)`"
            | others -> others

        /// The type arguments with which a function has the expected parameters.
        let fit (c: Candidate) =
            let c = this.Opened c
            let c = if isStated then this.WithStated c stated else c
            let info = c.Info
            let parameters = info.Parameters |> List.map (snd >> substitute c.Bound)
            let own: Type list = this.OwnOf info
            let hasPack = own |> List.exists _.IsPackOf

            let given =
                if not isStated || not hasPack && stated.Length <> own.Length then []
                else this.StatedPairs e.Pos name c stated |> List.map (fun (p, t) -> idOf p, t)

            let solver = Solver(facts, c.Bound, c.Open |> List.map idOf |> set, given)

            let isPossible =
                (not isStated || hasPack || stated.Length = own.Length)
                && (match expected with
                    | Some types when types.Length <> parameters.Length -> false
                    | Some types ->
                        solver.Learn(List.zip parameters types |> List.choose (fun (p, t) -> t |> Option.map (fun t -> Expected(p, t))))
                        true
                    | None ->
                        solver.Solve()
                        true)

            let all = solver.All

            let own = info.Parameters |> List.map (snd >> substitute all)

            /// Whether the function has exactly the expected parameters. It can also only read what they could change.
            let isExact = isPossible && expected |> Option.forall (List.forall2 (fun p t -> t = None || t = Some p) own)

            let matches =
                isExact
                || isPossible && List.forall2 (fun p t ->
                    match p, t with
                    | (PointerTo(_, true) | SliceOf(_, true)), Some(PointerTo(_, false) | SliceOf(_, false) as t) -> convertsTo t p
                    | _ -> t = None || t = Some p) own (Option.defaultValue [] expected)

            if solver.IsComplete && matches && this.MeetsRequirements solver then Some((info, all), isExact) else None

        let types () =
            match expected with
            | Some types when List.forall Option.isSome types ->
                let types = types |> List.map (Option.get >> typeName) |> String.concat ", "
                $" with the parameters ({types})"
            | _ -> ""

        let fitting =
            let fitting = candidates |> List.choose fit

            // A function with exactly these parameters comes before one that only reads.
            let best =
                match fitting |> List.filter snd with
                | [] -> List.map fst fitting
                | exact -> List.map fst exact

            match best with
            | (info, args) :: others as all when not others.IsEmpty ->
                let types (info: FunctionInfo, args) = info.Parameters |> List.map (snd >> substitute args)

                if others |> List.forall (fun other -> types other = types (info, args)) then
                    this.Nearest e.Pos name all fst |> Option.map List.singleton |> Option.defaultValue all
                else all
            | all -> all

        match fitting with
        | [ info, args ] ->
            useFunction namePos info
            useInterface namePos info.Id (info.TypeParameters |> List.map (substitute args))
            let id, isNew = this.MadeType info.Id (info.TypeParameters |> List.map (substitute args)) [] $"the function `{name}`" []

            if isNew then
                callables.Add(
                    id.Id,
                    { Function = info.Id
                      TypeParameters = List.map idOf enclosing
                      Parameters = info.Parameters |> List.map (snd >> substitute args)
                      Result = this.ResultOf e.Pos info |> substitute args
                      TypeArgs = info.TypeParameters |> List.map (substitute args)
                      TakesSelf = false }
                )

            typed (Build []) (NamedStruct id) e.Pos
        | [] when expected.IsNone && not candidates.IsEmpty ->
            fail e.Pos $"the type arguments of `{name}` are not known here. Write them, as in `{name}<i32>`"
        | [] -> fail e.Pos $"there is no function `{name}`{types ()}"
        | _ -> fail e.Pos $"several functions `{name}` could be meant here, and the context does not select one"

    /// A closure. The types of its parameters and of its result are the ones that the context needs, as far as they are known.
    /// `complete` changes the result that the body gives to the one that the closure has, if the context knows only a part.
    member private this.Closure scope (expected: Type option list) (result: Type option) complete (e: Expr) (byReference: Name list) parameters body : TypedExpr =
        if expected.Length <> parameters.Length then
            fail e.Pos $"""this closure has {quantity parameters.Length "parameter"}, but the function that it is used for has {expected.Length}"""

        let types =
            List.zip parameters expected
            |> List.map (fun ((binding, written), expected) ->
                match written, expected with
                | Some t, _ -> this.ResolveIn scope t |> withoutConst
                | None, Some t -> t
                | None, None ->
                    match binding with
                    | NameBinding name -> fail name.Pos $"the type of `{name.Text}` is not known here. Write it, as in `({name.Text}: i32) => ...`"
                    | _ -> fail e.Pos "the type of a parameter is not known here. Write it after the pattern")

        for name in byReference do
            findLocal scope name.Text |> Option.iter (fun v -> useLocal name.Pos v.Id)

            if not (hasVariable scope name.Text) then
                // `Modules` gives only the name of a `global thread var`, and leaves the others as they are.
                if globals.ContainsKey name.Text then
                    fail name.Pos $"a closure does not capture `{name.Text}`, but uses the copy of the thread that runs it. To pass on this copy, store it in a local variable first"

                fail name.Pos $"there is no local variable `{name.Text}`"

        /// Checks the body, which happens twice if the type of the result is not known.
        let check (result: Type option) =
            let closure = { Outside = scope; ByReference = byReference |> List.map _.Text; Captured = ResizeArray() }
            let inside = { emptyScope () with Closure = Some closure; Functions = scope.Functions; Unchecked = scope.Unchecked }

            let variables, declared =
                List.zip parameters types
                |> List.map (fun ((binding, _), t) ->
                    match binding with
                    | NameBinding name ->
                        let v = declareVariable ParameterSymbol name t false
                        v, [ v, None ]
                    | _ ->
                        let v = newVariable { Text = "_"; Pos = e.Pos } t false
                        v, this.Local false binding (typed (Read v) t e.Pos) |> List.map (fun (v, value) -> v, Some value))
                |> List.unzip

            let declared = List.concat declared

            for name, group in declared |> List.map (fun (v, _) -> v.Name) |> List.groupBy string do
                if name <> "_" && group.Length > 1 then fail e.Pos $"there are two parameters `{name}`"

            let inside = declared |> List.fold (fun scope (v, _) -> bind scope v) inside
            let outerResult, outerReturns = expectedResult, returnTypes.ToArray()
            expectedResult <- result
            returnTypes.Clear()

            try
                let value =
                    match result with
                    | Some t -> this.Expect inside t body
                    | None -> this.Infer inside None body

                closure, variables, (declared |> List.choose (fun (v, value) -> value |> Option.map (fun value -> Declare(v, value)))), value, returnTypes.ToArray()
            finally
                expectedResult <- outerResult
                returnTypes.Clear()
                returnTypes.AddRange outerReturns

        let result, (closure, variables, declared, value, _) =
            match result with
            | Some t -> t, check result
            | None ->
                let _, _, _, value, returns as found = check None
                let t = this.InferredResult "this closure" value returns |> complete
                t, (if returns.Length = 0 && value.Type = t then found else check (Some t))

        let captured = List.ofSeq closure.Captured
        let fields = captured |> List.map (fun (name, v, _) -> name, v.Type)
        let names = List.map fst fields @ closure.ByReference
        let id, _ = this.MadeType e (types @ [ result ] @ List.map snd fields) names closureName fields
        let self = newVariable { Text = "self"; Pos = e.Pos } (NamedStruct id) false

        let copies =
            captured
            |> List.mapi (fun i (_, v, _) -> Declare(v, typed (Part(typed (Read self) self.Type e.Pos, i)) v.Type e.Pos))

        let function' =
            match callables.TryGetValue id.Id with
            | true, c -> c.Function
            | _ ->
                let number = newId ()

                callables.Add(
                    id.Id,
                    { Function = number
                      TypeParameters = List.map idOf enclosing
                      Parameters = types
                      Result = result
                      TypeArgs = enclosing
                      // Without captures, C can call the function too.
                      TakesSelf = not captured.IsEmpty }
                )

                number

        checkedFunctions[function'] <-
            Some
                { Id = function'
                  Name = "closure"
                  Pos = e.Pos
                  TypeParameters = List.map idOf enclosing
                  Parameters = (if captured.IsEmpty then variables else self :: variables)
                  Result = result
                  Linkage = OnlyHere
                  Section = None
                  IsInline = None
                  IsShared = isSharedBody && not enclosing.IsEmpty
                  Body = Some(typed (Sequence(copies @ declared, markFunctionValue (convert value result))) result e.Pos) }

        typed (Build(captured |> List.mapi (fun i (_, _, value) -> i, value))) (NamedStruct id) e.Pos

    /// `f"..."`: a struct with a copy of each value, and a function that writes them.
    member private this.Formatted scope (e: Expr) parts : TypedExpr =
        let holes =
            parts
            |> List.choose (function
                | Hole(value, format) -> Some(this.Infer scope None value, format)
                | Text _ -> None)

        for value, _ in holes do
            if isOwned value.Type then fail value.Pos $"a formatted literal copies its values, but {typeName value.Type} is owned. Write `&` before it to show it without a copy"

        let types = holes |> List.map (fun (value, _) -> value.Type)
        let fields = types |> List.mapi (fun i t -> string i, t)
        let id, _ = this.MadeType e types [] "a formatted literal" fields

        // An earlier attempt can have found a mistake.
        if not (formatted.ContainsKey id.Id) then
            let display = (this.InterfaceFunctions interfaces["Display"] "display").Head
            let self = newVariable { Text = "self"; Pos = e.Pos } (PointerTo(NamedStruct id, true)) false
            let out = newVariable { Text = "out"; Pos = e.Pos } core.Value.Writer false
            let readOut = typed (Read out) out.Type e.Pos
            let mutable next = 0

            let statements =
                [ for part in parts do
                      match part with
                      | Text text ->
                          let args = [ readOut; typed (StringValue text) StringType e.Pos ]
                          Evaluate(typed (CallFunction(core.Value.Member "Writer" "write", [ out.Type ], args)) UnitType e.Pos)
                      | Hole(written, format) ->
                          let part = typed (Part(typed (Follow(typed (Read self) self.Type e.Pos)) (NamedStruct id) e.Pos, next)) types[next] written.Pos
                          // `{&x}` shows `x`, and copies only the pointer.
                          let place = (match written.Kind with Unary(UnaryOp.AddressOf, _) -> throughPointer part | _ -> part)
                          let t = place.Type
                          next <- next + 1

                          match format with
                          | _ when t = NeverType -> ()
                          | None when isBuiltIn "Display" t ->
                              let address = typed (AddressOf place) (PointerTo(t, true)) written.Pos
                              let call = typed (CallFunction(display.Id, [ t ], [ address; readOut ])) UnitType written.Pos
                              useHidden written.Pos "hole" false [ call ]
                              Evaluate call
                          | None -> fail written.Pos $"{typeName t} does not implement `Display`, so it cannot be converted to text"
                          | Some format ->
                              if isBuiltIn "Display" t then
                                  useHidden written.Pos "hole" false [ typed (CallFunction(display.Id, [ t ], [])) UnitType written.Pos ]

                              Evaluate(this.FormattedValue place format readOut) ]

            let number = newId ()
            formatted.Add(id.Id, number)

            checkedFunctions[number] <-
                Some
                    { Id = number
                      Name = "display"
                      Pos = e.Pos
                      TypeParameters = List.map idOf enclosing
                      Parameters = [ self; out ]
                      Result = UnitType
                      Linkage = OnlyHere
                      Section = None
                      IsInline = None
                      IsShared = isSharedBody && not enclosing.IsEmpty
                      Body = Some(typed (Sequence(statements, unitAt e.Pos)) UnitType e.Pos) }

        typed (Build(holes |> List.mapi (fun i (value, _) -> i, value))) (NamedStruct id) e.Pos

    /// `{value:format}`
    member private this.FormattedValue (value: TypedExpr) (text: string) out =
        let pos = value.Pos
        let m = System.Text.RegularExpressions.Regex.Match(text, @"^([<>^])?(0)?([1-9][0-9]*)?(?:\.([0-9]+))?([xb])?$")
        let has (i: int) = m.Success && m.Groups[i].Success
        let number i = if has i then (if m.Groups[i].Length > 6 then 1_000_000 else int m.Groups[i].Value) else 0

        if not m.Success || text = "" || (has 2 && not (has 3)) || (has 1 && not (has 3)) || (has 1 && has 2) then
            fail pos $"there is no format `{text}`. A format is an alignment (`<`, `>`, or `^`) or a `0`, a width, a number of decimal places such as `.2`, and `x` or `b`"

        if number 3 > 10000 then fail pos "the largest width in a format is 10000"
        if number 4 > 100 then fail pos "the largest number of decimal places in a format is 100"

        let isFloat = (match value.Type with FloatingType _ -> true | _ -> false)
        let isInteger = (match value.Type with IntegerType _ -> true | _ -> false)
        if has 4 && not isFloat then fail pos $"a number of decimal places is for floating-point numbers, but this is {typeName value.Type}"
        if has 5 && not isInteger then fail pos $"`{m.Groups[5].Value}` is for integers, but this is {typeName value.Type}"
        if has 2 && not (isFloat || isInteger) then fail pos $"a width filled with zeros is for numbers, but this is {typeName value.Type}"

        let target =
            match value.Type with
            | IntegerType t -> IntegerType(if isSigned t then I64 else U64)
            | t -> t

        let align =
            match (if has 1 then m.Groups[1].Value else "") with
            | "<" -> 0
            | "^" -> 1
            | ">" -> 2
            | _ -> if isFloat || isInteger then 2 else 0

        let struct' name = (match types[name] with StructDeclaration(id, _, _) -> NamedStruct id | EnumDeclaration(id, _, _) -> NamedEnum id)
        let i32 (n: int) = typed (IntValue(bigint n)) i32Type pos

        let format =
            [ typed (IntValue(bigint (number 3))) (IntegerType USize) pos
              typed (BuildVariant(align, [])) (struct' "core_Align") pos
              typed (BoolValue(has 2)) BoolType pos
              i32 (if not (has 5) then 10 elif m.Groups[5].Value = "x" then 16 else 2)
              i32 (if has 4 then number 4 else -1) ]

        let format = typed (Build(List.indexed format)) (struct' "core_Format") pos

        match target with
        | IntegerType _ | FloatingType _ | StringType | CharType ->
            let helper = this.FunctionsNamed "core_format" |> List.find (fun info -> snd info.Parameters.Head = target)
            let value = if value.Type = target then value else typed (Wrap value) target pos
            typed (CallFunction(helper.Id, [], [ value; format; out ])) UnitType pos
        | t when isBuiltIn "Display" t ->
            // In generic code, the type can still turn out to be a number, which is aligned right.
            let helper = (this.FunctionsNamed(if has 1 then "core_format_any" else "core_format_default")).Head
            let address = typed (AddressOf value) (PointerTo(t, true)) pos
            typed (CallFunction(helper.Id, [ t ], [ address; format; out ])) UnitType pos
        | t -> fail pos $"{typeName t} does not implement `Display`"

    /// Calls a closure, or another value that implements a function type.
    member private this.CallValue scope pos (callee: TypedExpr) (args: Expr list) =
        match callee.Type, this.SignatureOf callee.Type with
        | NeverType, _ -> callee
        | PointerTo(t, _), None when (this.SignatureOf t).IsSome -> fail callee.Pos "a call does not work through a pointer. Write `(*f)(...)`"
        | t, None -> fail callee.Pos $"{typeName t} cannot be called"
        | _, Some(parameters, result) ->
            if parameters.Length <> args.Length then
                fail pos $"""this function takes {quantity parameters.Length "argument"}, but this call has {args.Length}"""

            let args = List.map2 (this.ExpectStart scope) parameters args

            match callee.Type with
            | CFunction _ -> typed (CallPointer(callee, args)) result pos
            | _ -> typed (CallValue(callee, args)) result pos

    /// The types of the parameters and of the result, if a value of the type can be called.
    member private this.SignatureOf t : (Type list * Type) option =
        match t with
        | CFunction(parameters, result) -> Some(parameters, result)
        | _ ->

        match this.Matches functionInterface t with
        | [ m ] -> Some(List.take (m.Args.Length - 1) m.Args, List.last m.Args)
        | _ -> None

    // --- Indexes ---

    /// Whether `[]` works with a type.
    member private _.HasElements t =
        match t with
        | ArrayOf _ | SliceOf _ -> true
        | _ -> [ "Index"; "IndexConst"; "Lookup" ] |> List.exists (fun name -> not (this.Matches interfaces[name].Id.Id t).IsEmpty)

    /// `value[index]` for a type that implements one of the interfaces for it.
    member private this.Indexed scope expected pos (value: TypedExpr) (index: Expr) =
        noAddress value |> Option.iter (fun reason -> fail pos $"`[]` needs a pointer to this field: {reason}")
        let canChange = isPlace value && (obstacle value).IsNone
        let candidates name function' = this.CandidatesOf interfaces[name] value.Type function'

        let elements =
            match candidates "Index" "index" with
            | [] -> candidates "IndexConst" "index_const"
            | list when canChange -> list
            | _ ->
                match candidates "IndexConst" "index_const" with
                | [] when (candidates "Lookup" "lookup").IsEmpty ->
                    let reason = if isPlace value then (obstacle value).Value else "this value has no variable"
                    fail pos $"{typeName value.Type} does not implement `IndexConst`, so `[]` can change it, but {reason}"
                | list -> list

        match elements @ candidates "Lookup" "lookup" with
        | [] -> fail pos $"{typeName value.Type} has no elements"
        | found ->
            let call = this.CallOverloaded scope expected pos "[]" (this.Adapt value found) [] [ index ]
            useHidden index.Pos "[]" true [ call ]

            match call.Type with
            | PointerTo(t, _) -> placeOf (Follow call) t pos
            | _ -> call

    /// `target[index] = value` for a type that implements `Store`, or `None` if it means a place.
    member private this.StoreAt scope pos (target: TypedExpr) (index: Expr) (value: Expr) =
        let candidates name function' = this.CandidatesOf interfaces[name] target.Type function' |> this.Adapt target

        let set args =
            let call = this.CallOverloaded scope None pos "[]" (candidates "Store" "set") [] args
            useHidden index.Pos "[]" true [ call ]
            call

        match this.CandidatesOf interfaces["Store"] target.Type "set" with
        | [] -> None
        | _ when not (isPlace target) -> fail pos "this value has no variable, so changing it would have no effect"
        | _ when (obstacle target).IsSome -> fail pos (obstacle target).Value
        | _ when (noAddress target).IsSome -> fail pos $"`[]` needs a pointer to this field: {(noAddress target).Value}"
        | _ when (this.CandidatesOf interfaces["Index"] target.Type "index").IsEmpty -> Some(set [ index; value ])
        | _ ->
            let isStored = succeeds (fun () -> set [ index; value ] |> ignore; true)
            let isPlace = succeeds (fun () -> this.CallOverloaded scope None pos "[]" (candidates "Index" "index") [] [ index ] |> ignore; true)

            match isStored, isPlace with
            | true, true -> fail pos $"this could mean `set` or `index` of {typeName target.Type}. Call one of them by its name"
            | false, true -> None
            | _ -> Some(set [ index; value ])

    // --- Calls ---

    member private this.Call scope expected pos callee args : TypedExpr =
        try
            this.CallOf scope expected pos callee args
        with Failed _ | AlreadyReported when symbols.HasCursor && symbols.Place = NoName ->
            // The cursor can be in an argument, even if the function is unknown.
            for arg in args do succeeds (fun () -> this.InferStart scope None arg |> ignore; true) |> ignore
            reraise ()

    member private this.CallOf scope expected pos callee args : TypedExpr =
        let one what =
            match args with
            | [ arg ] -> arg
            | _ -> fail pos $"`{what}` takes 1 argument, but this call has {args.Length}"

        let written = callee

        let callee, typeArgs =
            match callee.Kind with
            // `List<i32>.new()` has its type arguments before the dot, and `list.map<f32>(...)` after the name.
            | TypeArgs(inner, []) -> inner, [ PackOf [] ]
            | TypeArgs(inner, args) -> inner, args |> List.map (fun arg -> this.TypeArgument scope arg)
            | _ -> callee, []

        let candidate info = { Info = info; Given = []; Bound = Map.empty; Open = []; Empty = [] }
        if symbols.HasCursor then this.AtCursor scope expected callee

        match callee.Kind with
        | Name name when builtIns.ContainsKey name && not (hasVariable scope name) && (this.FunctionsIn scope name).IsNone ->
            symbols.Use callee.Pos (builtIn name)
            symbols.UseCandidates callee.Pos [ builtIn name ]
        | _ -> ()

        if not typeArgs.IsEmpty then
            match callee.Kind with
            | Name name when (this.FunctionsIn scope name).IsSome || List.contains name [ "size_of"; "align_of"; "replace"; "forget" ] -> ()
            | Access _ -> ()
            | _ -> fail callee.Pos "only a generic function or type takes type arguments"

        match callee.Kind with
        | Name name when hasVariable scope name -> this.CallValue scope pos (this.Infer scope None callee) args
        | Name name when (this.FunctionsIn scope name).IsSome ->
            let candidates = this.NamedCandidates scope callee.Pos name |> useCandidates callee.Pos
            this.CallOverloaded scope expected pos name candidates typeArgs args |> useCalled callee.Pos
        | Name _ | SelfTypeValue | Access _ when (this.TypeNamed scope written |> Option.bind layouts.Bits).IsSome ->
            let target = (this.TypeNamed scope written).Value
            this.ConvertToBits scope pos target (one (typeName target))
        | Name "default" ->
            if not args.IsEmpty then fail pos $"`default` takes no arguments, but this call has {args.Length}"

            match expected with
            | None -> fail pos "the type of this default value is not known here. Write the name of the type, as in `i32.default()`"
            | Some NeverType -> typed UnitValue NeverType pos
            | Some t when isBuiltIn "Default" t ->
                let call = typed (CallFunction(core.Value.Member "Default" "default", [ t ], [])) t pos
                useHidden callee.Pos "default" false [ call ]
                call
            | Some t ->
                // The value can also be the contents of an option or a result.
                let inner = innermost t

                if inner <> t && isBuiltIn "Default" inner then
                    let call = typed (CallFunction(core.Value.Member "Default" "default", [ inner ], [])) inner pos
                    useHidden callee.Pos "default" false [ call ]
                    call
                else
                    fail pos $"{typeName t} does not implement `Default`"
        // The parser marks parentheses around the callee.
        | Tuple [ value ] -> this.CallValue scope pos (this.Infer scope None value) args
        | Name("size_of" | "align_of" as name) ->
            match typeArgs, args with
            | [ t ], [] when not t.IsPackOf -> typed (if name = "size_of" then SizeOf t else AlignmentOf t) (IntegerType USize) pos
            | _ -> fail pos $"`{name}` takes one type argument and no other arguments, as in `{name}<i32>()`"
        | Name("replace" | "forget" as name) ->
            let candidates = this.FunctionsNamed $"core_{name}" |> List.map candidate
            this.CallOverloaded scope expected pos name candidates typeArgs args
        | Name "slice_from" ->
            match args with
            | [ pointer; count ] ->
                let pointer = this.Infer scope None pointer
                let count = this.Expect scope (IntegerType USize) count

                match pointer.Type with
                | PointerTo(t, isConst) -> typed (SliceFrom(pointer, count)) (SliceOf(t, isConst)) pos
                | t -> fail pointer.Pos $"`slice_from` needs a pointer, but this is {typeName t}"
            | _ -> fail pos $"`slice_from` takes 2 arguments, but this call has {args.Length}"
        | Name name when globals.ContainsKey name -> this.CallValue scope pos (this.ReadName callee.Pos name) args
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice1Of2 args))
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope owner name).Value expected name (Some(Choice1Of2 args))
        | Name "panic" -> this.Panic scope pos (one "panic")
        | Name("assert" | "debug_assert" as name) ->
            match args with
            | [ condition; message ] ->
                let condition = this.Expect scope BoolType condition
                // It is evaluated only if the condition is false.
                let stop = this.Panic scope pos message

                // It is still checked for mistakes in a release build.
                if name = "debug_assert" && options.IsRelease then unitAt pos
                else this.StopUnless pos condition stop
            | _ -> fail pos $"`{name}` takes 2 arguments, but this call has {args.Length}"
        | Name name when (numberType name).IsSome -> this.ConvertNumber scope pos name (one name)
        | Name "char" ->
            let value = this.Infer scope None (one "char")

            match value.Type with
            | CharType -> value
            | IntegerType U8 -> typed (Convert value) CharType pos
            | IntegerType _ ->
                fail pos $"{typeName value.Type} might not be a valid character. Write `x as! char` to stop the program if it is not"
            | from -> fail pos $"{typeName from} cannot be converted to char"
        | Access({ Kind = Name owner }, ({ Text = "wrap" } as name)) when (numberType owner).IsSome ->
            symbols.Use name.Pos (builtIn "wrap")
            let value = this.Infer scope None (one $"{owner}.wrap")

            match value.Type, (numberType owner).Value with
            | IntegerType _, (IntegerType _ as target) -> typed (Wrap value) target pos
            | from, target -> fail pos $"`wrap` converts between integers, but this is {typeName from} to {typeName target}"
        | Access(owner, name) when (this.TypeNamed scope owner).IsSome || this.IsInterface scope owner ->
            let candidates = this.QualifiedCandidates scope owner name |> useCandidates name.Pos
            this.CallOverloaded scope expected pos name.Text candidates typeArgs args |> useCalled name.Pos
        | Access(value, name) -> this.CallMethod scope expected pos (this.Infer scope None value) name typeArgs args
        | Name name ->
            refuseOuter callee.Pos name
            fail callee.Pos $"there is no function `{name}`"
        | _ -> this.CallValue scope pos (this.Infer scope None callee) args

    /// The functions that `owner.name` can mean, where the owner is a type or an interface.
    member private this.QualifiedCandidates scope owner (name: Name) : Candidate list =
        match this.TypeNamed scope owner, owner.Kind with
        | Some t, _ ->
            match this.MethodsOf t name with
            | [] -> fail name.Pos $"{typeName t} has no function `{name.Text}`{this.ImportHint t name}"
            | candidates -> candidates
        | None, Name i ->
            match this.InterfaceFunctions interfaces[i] name.Text with
            | [] -> fail name.Pos $"`{i}` has no function `{name.Text}`"
            | infos -> infos |> List.map (fun info -> { Info = info; Given = []; Bound = Map.empty; Open = []; Empty = [] })
        | _ -> failwith "this is neither a type nor an interface"

    /// `T(x)`, which is allowed only if it works for every value of the type of `x`.
    member private this.ConvertNumber scope pos name arg =
        let target = (numberType name).Value

        let expected =
            match literalType arg, target with
            | Some(IntegerType _), _
            | Some _, FloatingType _ -> Some target
            | _ -> None

        let value = this.Infer scope expected arg
        let value = (match target with IntegerType _ -> this.NumberOf value | _ -> value)

        match value.Type, target with
        | t, _ when t = target -> value
        | (IntegerType _ | FloatingType _), FloatingType _ -> typed (Convert value) target pos
        | IntegerType from, IntegerType t when integerFits from t -> typed (Convert value) target pos
        | CharType, IntegerType t when holdsEveryChar t -> typed (Convert value) target pos
        | CharType, IntegerType _ ->
            fail pos $"char might not fit in {name}. Write `x as! {name}` to stop the program if it does not"
        | (IntegerType _ | FloatingType _), _ ->
            let wrap = if isNumber value.Type && value.Type <> f32Type && value.Type <> FloatingType F64 then $", or `{name}.wrap(x)` to keep the low bits" else ""
            fail pos $"{typeName value.Type} might not fit in {name}. Write `x as! {name}` to stop the program if it does not{wrap}"
        | NamedEnum { Id = id }, IntegerType _ when id <> optionId && id <> resultId ->
            fail pos $"{typeName value.Type} has no numbers. Declare them with a type, as in `enum {typeName value.Type}: u8`"
        | from, _ -> fail pos $"{typeName from} cannot be converted to {name}"

    /// Calls a method on a value, or on what a pointer refers to.
    member private this.CallMethod scope expected pos (value: TypedExpr) (name: Name) typeArgs args =
        let receiver = throughPointer value

        let noArguments make =
            if List.isEmpty args then make ()
            else fail pos $"`{name.Text}` takes no arguments, but this call has {args.Length}"

        let isAddressFunction =
            match value.Type, name.Text with
            | PointerTo _, ("offset" | "address") -> true
            | _ -> false

        if isAddressFunction && this.HasMethod receiver.Type name.Text then
            fail name.Pos $"`{name.Text}` could mean the function of the pointer or the one of {typeName receiver.Type}. Write `(*p).{name.Text}(...)` for the second"

        match receiver.Type, name.Text with
        | _ when isAddressFunction -> symbols.Use name.Pos (builtIn name.Text)
        | (SliceOf _, ("len" | "ptr")) | (ArrayOf _, "len") | (StringType, "bytes") -> symbols.Use name.Pos (builtIn name.Text)
        | _ -> ()

        match receiver.Type, name.Text with
        | NeverType, _ -> receiver
        | _, "address" when isAddressFunction -> noArguments (fun () -> typed (CastAddress value) (IntegerType USize) pos)
        | _, "offset" when isAddressFunction ->
            match args |> List.map (this.Infer scope None) with
            | [ { Type = IntegerType _ } as count ] -> typed (Offset(value, count)) value.Type pos
            | [ count ] -> fail count.Pos $"`offset` needs an integer, but this is {typeName count.Type}"
            | _ -> fail pos $"`offset` takes 1 argument, but this call has {args.Length}"
        | SliceOf _, "len" -> noArguments (fun () -> typed (Length receiver) (IntegerType USize) pos)
        | SliceOf(t, isConst), "ptr" -> noArguments (fun () -> typed (FirstElement receiver) (PointerTo(t, isConst)) pos)
        | ArrayOf(_, length), "len" ->
            noArguments (fun () ->
                let length = typed (IntValue(bigint length)) (IntegerType USize) pos
                // The value can come from a call, which must still happen.
                if isPlace receiver then length else typed (Sequence([ Evaluate receiver ], length)) length.Type pos)
        | StringType, "bytes" ->
            noArguments (fun () -> typed (BytesOf receiver) (SliceOf(IntegerType U8, true)) pos)
        | t, _ ->
            let found = this.MethodsOn receiver name

            let path =
                match t with
                | NamedStruct id -> this.FindField id name.Text |> Option.map (fun path -> id, path)
                | _ -> None

            /// Whether the call could also mean the field, if there is a method.
            let rec canCall (id: TypeId) path =
                match path with
                | [] -> false
                | (i, _) :: _ when not (this.CanUseField id i name.Pos) -> false
                | [ _, t ] -> (this.SignatureOf (withoutConst t)).IsSome
                | (_, t) :: rest -> (match withoutConst t with NamedStruct inner -> canCall inner rest | _ -> false)

            match path with
            | Some _ when found.IsEmpty -> this.CallValue scope pos (this.Field receiver name pos) args
            | Some(id, path) when canCall id path ->
                fail pos $"`{name.Text}` could mean the method or the value in the field. Write `(x.{name.Text})(...)` to call the value, or `{typeName (snd found.Head).Type}.{name.Text}(...)` to call the method"
            | _ ->

            if found.IsEmpty then
                match t with
                | DynOf(bound, _) when name.Text = "free" && this.IsNamedBy bound interfaces["Free"] ->
                    fail name.Pos "`free` cannot be called through a `dyn` value, because the value belongs to something else"
                | DynOf(bound, _) when interfacesById.ContainsKey bound.Interface.Id
                                       && not (this.InterfaceFunctions interfacesById[bound.Interface.Id] name.Text).IsEmpty ->
                    fail name.Pos $"`{name.Text}` cannot be called through a `dyn` value, because it has another `Self`, no `self`, or type parameters"
                | NamedEnum _ when isOwned t ->
                    fail name.Pos $"{typeName t} has no method `{name.Text}`, because it is owned. The methods of `Option` and `Result` need a value that can be copied"
                | _ -> fail name.Pos $"{typeName t} has no method `{name.Text}`{variantHint name}{this.ImportHint t name}"

            match found |> List.filter (fun (f, _) -> f.Info.IsMethod) with
            | [] -> fail name.Pos $"`{name.Text}` has no parameter `self`. Call it as `{typeName t}.{name.Text}(...)`"
            | methods ->
                match methods |> List.collect (fun (f, receiver) -> this.TryAdapt receiver f) with
                | [] when (match receiver.Type with DynOf(_, true) -> true | _ -> false) ->
                    fail pos $"`{name.Text}` can change its value, but this is behind a {typeName receiver.Type}"
                | [] when methods |> List.exists (fun (_, receiver) -> (noAddress receiver).IsSome) ->
                    let reason = methods |> List.pick (fun (_, receiver) -> noAddress receiver)
                    fail pos $"`{name.Text}` needs a pointer to this field: {reason}"
                | [] when not (isPlace receiver) ->
                    fail pos $"`{name.Text}` can change its value, but this one has no variable. Store it with `var` first"
                | [] -> fail pos $"`{name.Text}` can change its value, but {(obstacle receiver).Value}"
                | adapted ->
                    this.CallOverloaded scope expected pos name.Text (useCandidates name.Pos adapted) typeArgs args |> useCalled name.Pos

    /// The functions of a value and of the structs that it embeds, with the value that each one is called on.
    member private this.MethodsOn (receiver: TypedExpr) (name: Name) : (Candidate * TypedExpr) list =
        let rec find (receiver: TypedExpr) =
            let inherited =
                match receiver.Type with
                | NamedStruct id ->
                    let fields = layouts.Struct id
                    embedded[id.Id] |> List.collect (fun i -> find (placeOf (Part(receiver, i)) fields[i].Type receiver.Pos))
                | _ -> []

            (this.BlockMethodsOf receiver.Type name |> List.map (fun f -> f, receiver)) @ inherited

        // A struct shares the methods of the structs that it embeds, but not the interfaces that they implement.
        find receiver @ (this.InterfaceCandidates receiver.Type name |> List.map (fun f -> f, receiver))

    /// Gives a method the value before the dot, or the address of it.
    member private this.TryAdapt (receiver: TypedExpr) (f: Candidate) =
        match receiver.Type, snd f.Info.Parameters.Head with
        // The function finds the value through the `dyn` value, which does not have to be changed itself.
        | DynOf(bound, isFixed), parameter when
            (match interfaceOf.TryGetValue f.Info.Id with
             | true, i -> this.IsNamedBy bound i
             | _ -> false)
            ->
            match parameter with
            | PointerTo(_, false) when isFixed -> []
            | _ -> [ { f with Given = [ receiver ] } ]
        | target, PointerTo(self, isConst) when Some self = f.Info.Owner ->
            if (noAddress receiver).IsSome then []
            elif isConst then [ { f with Given = [ convert (addressOf (asPlace receiver)) (PointerTo(target, true)) ] } ]
            elif isPlace receiver && (obstacle receiver).IsNone then [ { f with Given = [ addressOf receiver ] } ]
            else []
        | _ -> [ { f with Given = [ receiver ] } ]

    member private this.Adapt receiver candidates = candidates |> List.collect (this.TryAdapt receiver)

    member private this.TypeArgument scope (arg: TypeArg) =
        match this.ResolveIn scope arg.Type with
        | Const _ -> fail arg.Type.Pos "a type argument cannot be `const`. Put `const` where the type is used, as in `[]const T`"
        | t -> t

    /// Finds type parameters that are not written. First come the ones that are known, then the arguments with a type of
    /// their own, then the type that the context expects, and last the arguments that could have several types.
    member private this.Solve scope pos (outer: Map<int, Type>) (wanted: Type list) (known: (Type * Type) list) (pairs: (Type * Expr) list) result expected what =
        this.SolveCall scope pos outer wanted known pairs result expected what (fun _ mistake example ->
            fail pos $"{mistake}. Write the type arguments, as in `{what}<{example}>`")

    /// The same for the call of a function. `reportUnknown` gets the message about a type parameter that nothing decides, and
    /// the type arguments that the program could write.
    member private this.SolveCall scope pos (outer: Map<int, Type>) (wanted: Type list) (known: (Type * Type) list) (pairs: (Type * Expr) list) result expected what
                                  (reportUnknown: Type -> string -> string -> unit) =
        let ids = wanted |> List.map idOf |> Set.ofList
        let solver = Solver(facts, outer, ids, known |> List.map (fun (p, t) -> idOf p, t))

        /// Replaces the member types in a type whose owner is known by now.
        let now pattern = if mentionsMemberType pattern then solver.Now pattern else pattern

        /// The arguments that were checked and whose parameters have a member type.
        let arguments = List<Type * TypedExpr>()

        let learnFrom (pairs: (Type * TypedExpr) list) =
            arguments.AddRange(pairs |> List.filter (fst >> mentionsMemberType))
            solver.Learn(pairs |> List.map (fun (pattern, value) -> Converts(pattern, value.Type)))

        /// Checks the arguments that can still decide a type parameter. The others wait, because they can depend on the type
        /// of their parameter.
        let infer pairs =
            pairs
            |> List.filter (fst >> now >> solver.IsOpen)
            |> List.map (fun (pattern, arg) -> pattern, this.InferArgument scope arg)

        /// The function type that a parameter needs.
        let functionTypeOf pattern =
            match pattern with
            | Parameter(id, _) when solver.Missing.Contains id ->
                this.RequiredOf pattern
                |> List.map (substituteBound outer)
                |> List.tryPick (function FunctionBound(parameters, result) -> Some(parameters, result) | _ -> None)
            | FunctionTarget(parameters, result) -> Some(parameters, result)
            | _ -> None

        /// Functions whose result leaves a type open because it is `Never`. Another function can still decide the type.
        let waiting = List<Type * Expr>()

        /// Checks a closure, or selects a function, when the other arguments have decided what its parameters are.
        let learnFromFunction (pattern, arg: Expr) =
            solver.Watch pattern

            match functionTypeOf (now pattern) with
            | None -> ()
            | Some(parameters, result) ->
                let ifKnown t =
                    let t = solver.Now t
                    if solver.IsOpen t then None else Some t

                let types = parameters |> List.map ifKnown

                /// A closure for a function type that gives a `Result` or an option can give just the value. If nothing
                /// decides the type of the error, there is none.
                let rec complete pattern t =
                    match pattern, t with
                    | Outcome(value, _), Outcome(t, error) -> resultOf (complete value t) error
                    | Outcome(value, error), t ->
                        match ifKnown error, error with
                        | Some error, _ -> resultOf (complete value t) error
                        | None, Parameter _ -> resultOf (complete value t) NeverType
                        | _ -> t
                    | Optional value, Optional t -> optionOf (complete value t)
                    | Optional value, t -> optionOf (complete value t)
                    | _ -> t

                let check scope (arg: Expr) : TypedExpr =
                    match arg.Kind with
                    | Closure(captures, own, body) -> this.Closure scope types (ifKnown result) (complete result) arg captures own body
                    | _ -> this.FunctionValue scope arg (Some types)

                let value = if arg.Kind.IsExpansion then this.Spread scope arg check else check scope arg

                this.Remember scope arg value
                this.SignatureOf value.Type
                |> Option.iter (fun (actual, actualResult) ->
                    let own = if actual.Length = parameters.Length then List.map2 (fun p t -> Expected(p, t)) parameters actual else []
                    solver.Add(own @ [ Converts(result, actualResult) ])
                    if this.Mentions (Set.filter solver.IsNeverSoFar ids) result then waiting.Add(pattern, arg))

                solver.Learn [ Chosen(pattern, value.Type) ]

        let functions, values = pairs |> List.partition (fun (_, arg) -> this.IsFunctionValue scope arg)
        let fixedTypes, flexible = values |> List.filter (snd >> this.NeedsContext scope >> not) |> List.partition (snd >> this.IsFlexible scope >> not)
        if not wanted.IsEmpty then learnFrom (infer fixedTypes)

        /// Whether the type parameters that are known so far meet their requirements, and accept the arguments that depend on
        /// their context.
        let isPossible () =
            let accepts (pattern, arg) =
                let t = solver.Now pattern
                solver.IsOpen t || succeeds (fun () -> this.ExpectStart scope t arg |> ignore; true)

            Seq.isEmpty solver.Unmet && List.forall accepts flexible

        /// The types whose values convert to this one because it can carry them, after the type itself.
        let rec carried t =
            match t with
            | Optional value | Outcome(value, _) -> t :: carried value
            | _ -> [ t ]

        match result, expected with
        | Some pattern, Some expected when
            (match now pattern with Parameter(id, _) -> solver.Missing.Contains id | _ -> false) && not flexible.IsEmpty
            ->
            // The result can convert to the expected type, so the type parameter does not have to be that type.
            let before = solver.Save()

            let fits t =
                solver.Learn [ Expected(pattern, t) ]
                isPossible () || (solver.Restore before; false)

            carried (withoutConst expected) |> List.exists fits |> ignore
        | Some pattern, Some expected -> solver.Learn [ Expected(pattern, expected) ]
        | _ -> ()

        if not solver.IsComplete then
            // An integer literal can stand for a floating-point number, but not the reverse.
            let decimals, others = flexible |> List.partition (fun (_, arg) -> literalType (valueBehindAddress arg |> Option.defaultValue arg) = Some f32Type)
            learnFrom (infer decimals)
            learnFrom (infer others)

        /// What no other function has decided is `Never`. Now that everything is known, the functions get their final types.
        let settle () =
            let all = waiting.ToArray()
            waiting.Clear()

            solver.Learn [ NeverRemains ]

            for func in all do
                solver.Forget(fst func)
                learnFromFunction func

        if not solver.IsComplete then
            let rec learnFromFunctions functions =
                let later = List<Type * Expr>()

                for func in functions do
                    match functionTypeOf (now (fst func)) with
                    // Another function can decide the owner of the member type.
                    | None when mentionsMemberType (fst func) -> later.Add func
                    | target ->
                        // The parameters of a closure have to be known before it is checked.
                        let needed = match target with Some(parameters, _) -> parameters | None -> []
                        if needed |> List.exists (this.Mentions(Set.filter solver.IsNeverSoFar ids)) then settle ()
                        learnFromFunction func

                if later.Count < List.length functions then learnFromFunctions (List.ofSeq later)

            learnFromFunctions functions
            settle ()

        let args = solver.Found

        /// The type arguments that the program could write, if `p` is the given type.
        let example p t =
            wanted
            |> List.collect (fun other ->
                match args.TryFind(idOf other) with
                | Some(PackOf types) -> types
                | Some t -> [ t ]
                | None -> [ (if other = p then t else i32Type) ])
            |> List.map typeName
            |> String.concat ", "

        /// Where a mistake with a type parameter is. An element of a pack belongs to one argument.
        let placeOf p =
            if not (packElements.Contains(idOf p)) then
                pos
            else
                let isMentioned = containsType ((=) p)

                pairs
                |> List.tryFind (fun (pattern, _) -> isMentioned pattern)
                |> Option.orElse (pairs |> List.tryFind (fun (pattern, _) ->
                    match pattern with
                    | Parameter(id, _) when packElements.Contains id -> this.StatedFor pattern |> List.collect typesIn |> List.exists isMentioned
                    | _ -> false))
                |> Option.map (fun (_, arg) -> arg.Pos)
                |> Option.defaultValue pos

        for p in wanted do
            if not (args.ContainsKey(idOf p)) then
                let pos = placeOf p
                let mistake = $"the type `{typeName (oneOf p)}` of `{what}` is not known here"
                let patterns = Option.toList result @ List.map fst pairs
                let types = [ for pattern, value in arguments -> pattern, value.Type ]

                match (if p.IsPackOf then None else this.HintForOwner pos p args patterns types) with
                | Some(inner, owner) ->
                    let isOnly = wanted |> List.forall (fun other -> other = p || args.ContainsKey(idOf other))

                    let example =
                        match owner with
                        | Some t when isOnly -> $", as in `{what}<{example p t}>`"
                        | _ -> ""

                    fail pos $"{mistake}, because `{typeName inner}` does not decide it. Write the type arguments{example}"
                | None when packElements.Contains(idOf p) -> fail pos mistake
                | None -> reportUnknown p mistake (example p i32Type)

        match Seq.tryHead solver.Unmet with
        | Some(id, bound, t) ->
            let pos = placeOf (Parameter(id, wanted |> List.tryFind (fun p -> idOf p = id) |> Option.map typeName |> Option.defaultValue ""))

            let reason =
                match t with
                | DynOf(own, _) when own.Interface.Id = bound.Interface.Id ->
                    ", because not every function of the interface can be called through a `dyn` value"
                | _ -> this.UnmetReason bound t

            fail pos $"`{what}` needs a type that implements `{boundName bound}`, but {typeName t} does not{reason}"
        | None -> ()

        args

    /// Gives a function new type parameters, which stand for the types to find. The code that uses it can have the same type
    /// parameters, because it calls itself, and they mean something else there.
    member private this.Opened(c: Candidate) : Candidate =
        match c.Info.TypeParameters |> List.filter (fun p -> not (c.Bound.ContainsKey(idOf p))) with
        | [] -> c
        | own ->
            let all, opened = this.CopiesOf own c.Bound
            { c with Bound = all; Open = opened @ c.Open }

    /// The elements that a candidate has for a pack, as far as they are known. `t` is the pack of the function.
    member private _.ElementsIn (c: Candidate) (t: Type) : Type list =
        match substitute c.Bound t with
        | PackOf types -> types
        | _ -> failwith "this is not a pack"

    /// Gives a pack of a candidate as many elements as there are in `like`, if their number is not known yet.
    member private this.WithElements (c: Candidate) (t: Type) (like: Type list) : Candidate =
        let isOpen pack = c.Open |> List.exists (fun p -> match p with PackOf [ ExpansionOf(_, own) ] -> own = pack | _ -> false)

        match this.ElementsIn c t with
        | [ ExpansionOf(_, pack) ] when isOpen pack ->
            let members = c.Open |> List.filter (fun p -> match p with PackOf [ ExpansionOf(_, own) ] -> own = pack | _ -> false)
            let made = ref Map.empty
            this.NewElements made (List.map oneOf members) like |> ignore
            let all = made.Value

            let opened =
                c.Open
                |> List.collect (fun p ->
                    match p with
                    | PackOf _ when List.contains p members -> (match all[idOf p] with PackOf types -> List.map elementOf types | _ -> [])
                    | _ -> [ p ])

            { c with
                Bound = c.Bound |> Map.map (fun _ t -> substitute all t)
                Open = opened
                Empty = if like.IsEmpty then List.map oneOf members @ c.Empty else c.Empty }
        | _ -> c

    /// The type parameters that the program can state in a call of a function.
    member private _.OwnOf(info: FunctionInfo) : Type list = info.TypeParameters |> List.skip (info.TypeParameters.Length - info.OwnTypeParameters)

    /// Why a call cannot state the type arguments of a function, or an empty text.
    member private this.WhyNotStated(info: FunctionInfo) : string =
        let own = this.OwnOf info

        match own |> List.filter _.IsPackOf with
        | [] -> ""
        | [ pack ] when List.last own = pack -> ""
        | [ pack ] -> $"because its pack `{typeName (oneOf pack)}` is not the last type parameter"
        | _ -> "because it has several packs"

    /// The type parameters of a candidate with the type arguments that a call states.
    member private this.StatedPairs (pos: Pos) (name: string) (c: Candidate) (typeArgs: Type list) : (Type * Type) list =
        let own = this.OwnOf c.Info

        match this.WhyNotStated c.Info with
        | "" -> ()
        | reason -> fail pos $"the type arguments of `{name}` cannot be written, {reason}. They follow from the arguments"

        match List.tryLast own with
        | Some(PackOf _ as pack) ->
            let count = own.Length - 1

            if typeArgs.Length < count then
                fail pos ($"`{name}` needs at least " + quantity count "type argument" + $", but this call has {typeArgs.Length}")

            let elements = this.ElementsIn c pack

            if hasExpansion elements then
                fail pos $"this call states the types for the pack `{typeName (oneOf pack)}`, but the number of elements in its expansion is not known"

            let others, stated = List.splitAt count typeArgs

            if elements.Length <> stated.Length then
                let types, arguments = quantity stated.Length "type", quantity elements.Length "argument"
                fail pos $"this call states {types} for the pack `{typeName (oneOf pack)}`, but it has {arguments} for it"

            List.zip (List.take count own |> List.map (substitute c.Bound)) others @ List.zip elements stated
        | _ ->
            if typeArgs.Length <> own.Length then
                fail pos $"""`{name}` needs {quantity own.Length "type argument"}, but this call has {typeArgs.Length}"""

            List.zip (own |> List.map (substitute c.Bound)) typeArgs

    /// The candidate with as many elements in its own pack as the program states types for it.
    member private this.WithStated (c: Candidate) (typeArgs: Type list) : Candidate =
        match List.tryLast (this.OwnOf c.Info) with
        | Some(PackOf _ as pack) when this.WhyNotStated c.Info = "" && typeArgs.Length >= c.Info.OwnTypeParameters - 1 ->
            this.WithElements c pack (List.skip (c.Info.OwnTypeParameters - 1) typeArgs |> List.map (fun _ -> UnitType))
        | _ -> c

    /// One type for each argument that belongs to a value pack. Only their number has a meaning.
    member private this.LikeArguments (scope: Scope) (args: Expr list) : Type list =
        args
        |> List.collect (fun arg ->
            match arg.Kind with
            | Expansion _ when elementArguments.ContainsKey arg ->
                [ (match snd elementArguments[arg] with Some pack -> ExpansionOf(UnitType, pack) | None -> UnitType) ]
            | Expansion repeated ->
                match this.PacksNamed scope repeated |> List.tryHead with
                | Some types -> types |> List.map (fun t -> match t with ExpansionOf(_, pack) -> ExpansionOf(UnitType, pack) | _ -> UnitType)
                | None ->
                    // The check says what is wrong.
                    this.InferStart scope None arg |> ignore
                    fail arg.Pos "this expansion mentions no pack"
            | _ -> [ UnitType ])

    /// Explains why nothing decides a type parameter that appears only in a member type, as in `S.Of<i32>`. The example is the
    /// only type that the code could write for it.
    member private this.HintForOwner pos p (found: Map<int, Type>) (patterns: Type list) (arguments: (Type * Type) list) : (Type * Type option) option =
        /// The type that an argument has in the place of the member type.
        let actual inner =
            let place = Parameter(newId (), "")

            /// Puts the place where the member type was.
            let marked pattern =
                Typed.substitute (fun t id name own -> (let t = MemberOf(t, id, name, own) in if t = inner then place else t)) (Map.ofList [ idOf p, p ]) pattern

            arguments
            |> List.tryPick (fun (pattern, actual) ->
                let solver = solverFor Map.empty [ place ]
                solver.Add [ Expected(marked pattern, actual) ]
                solver.Found.TryFind(idOf place))

        let example inner =
            match inner, actual inner with
            | MemberOf(owner, id, name, own), Some wanted when owner = p ->
                let known = found
                let id = { id with Args = List.map (substitute known) id.Args }
                let own = own |> List.map (substitute known)

                let declared =
                    [ for t in types.Values do
                          match t with
                          | StructDeclaration(id, _, _) when id.Args.IsEmpty -> id.Name, NamedStruct id
                          | EnumDeclaration(id, _, _) when id.Args.IsEmpty -> id.Name, NamedEnum id
                          | _ -> () ]
                    |> List.filter (fun (name, t) -> program.Scopes.Knows (moduleAt pos) name && not (isOwned t))
                    |> List.map snd

                let builtIn = BoolType :: CharType :: StringType :: FloatingType F32 :: FloatingType F64 :: List.map (snd >> IntegerType) intTypes

                match declared @ builtIn |> List.filter (fun t -> not (this.Find id t).IsEmpty && this.MemberType t id name own = wanted) with
                | [ one ] -> Some one
                | _ -> None
            | _ -> None

        this.HiddenIn patterns (idOf p) |> Option.map (fun inner -> inner, example inner)

    /// Selects one of several functions with the same name.
    member private this.CallOverloaded scope expected pos name (candidates: Candidate list) (typeArgs: Type list) (args: Expr list) =
        // `f<>()` states an empty pack.
        let isStated = not typeArgs.IsEmpty
        let typeArgs = if typeArgs = [ PackOf [] ] then [] else typeArgs

        let candidates =
            candidates
            |> List.map (fun c ->
                let c = this.Opened c
                if isStated && not c.Info.TakesPack then this.WithStated c typeArgs else c)

        for i, arg in List.indexed args do
            if arg.Kind.IsExpansion then
                if i <> args.Length - 1 then fail arg.Pos "an expansion must be the last argument"
                packArguments.Add arg |> ignore

        if symbols.HasCursor then this.CursorArgument scope candidates args
        let expanded = args |> List.tryFind _.Kind.IsExpansion
        let hasExpansion = expanded.IsSome
        let args, repeatedCount = this.ElementsAsArguments scope args

        /// The parameters that the written arguments belong to.
        let rest (c: Candidate) =
            c.Info.Parameters |> List.skip c.Given.Length |> List.map (snd >> substitute c.Bound)

        /// The ways to give the arguments to a function: as they are, or with the last ones as the elements of a slice.
        let forms (c: Candidate) =
            let parameters = rest c

            [ if c.Info.TakesPack then
                  let count = args.Length - (parameters.Length - 1)

                  // All of an expansion belongs to the value pack.
                  if count >= repeatedCount then
                      let pack = packOf c.Info
                      let like = this.LikeArguments scope (List.skip (parameters.Length - 1) args)
                      let c = this.WithElements c pack like
                      let elements = this.ElementsIn c pack

                      // The packs of a type have their elements already.
                      if List.map packIn elements = List.map packIn like then
                          let c = if isStated then this.WithStated c typeArgs else c
                          let wanted = List.take (parameters.Length - 1) (rest c) @ List.map elementOf elements
                          { Candidate = c; Wanted = wanted; Packed = None; InPack = Some count }
              elif hasExpansion then
                  ()
              elif parameters.Length = args.Length then
                  { Candidate = c; Wanted = parameters; Packed = None; InPack = None }
              elif args.Length > parameters.Length && variadicFunctions.Contains c.Info.Name then
                  let others = args |> List.skip parameters.Length |> List.map (fun arg -> this.InferArgument scope arg)
                  for arg in others do this.CheckForC arg.Pos arg.Type
                  { Candidate = c; Wanted = parameters @ List.map _.Type others; Packed = None; InPack = None }
              if c.Info.IsVariadic && not hasExpansion && args.Length >= parameters.Length - 1 then
                  let count = args.Length - parameters.Length + 1

                  match List.last parameters with
                  | SliceOf(t, _) ->
                      let wanted = List.take (parameters.Length - 1) parameters @ List.replicate count t
                      { Candidate = c; Wanted = wanted; Packed = Some count; InPack = None }
                  | _ -> () ]

        /// The type arguments of a call.
        let solve (form: Form) =
            let c = form.Candidate
            let info = c.Info

            let wanted = c.Open

            if wanted.IsEmpty then
                if isStated && (this.OwnOf info).IsEmpty then fail pos $"`{name}` has no type parameters"
                if isStated then this.StatedPairs pos name c typeArgs |> ignore
                c.Bound
            else
                let stated = if isStated then this.StatedPairs pos name c typeArgs else []
                // The return type can depend on the body, which is checked only if it helps.
                let result = if expected.IsSome then info.Result |> Option.map (substitute c.Bound) else None

                let reportUnknown p mistake example =
                    let canState = this.WhyNotStated info = ""
                    let deciding = c.Empty |> List.tryFind (fun pack -> this.StatedFor pack |> List.collect typesIn |> List.exists (containsType ((=) p)))

                    match deciding with
                    | Some pack ->
                        let isInResult = info.Result |> Option.exists (substitute c.Bound >> containsType ((=) p))

                        let ways =
                            [ if canState then $"the type arguments, as in `{name}<{example}>`"
                              if isInResult then "the type of the result" ]

                        let help = if ways.IsEmpty then $". So `{name}` needs an argument for `{typeName pack}`" else ". Write " + String.concat ", or " ways
                        fail pos $"{mistake}, because the pack `{typeName pack}` is empty, and only its elements would decide `{typeName p}`{help}"
                    | None when canState -> fail pos $"{mistake}. Write the type arguments, as in `{name}<{example}>`"
                    | None -> fail pos $"{mistake}, and it cannot be written, {this.WhyNotStated info}"

                let found = this.SolveCall scope pos c.Bound wanted stated (List.zip form.Wanted args) result expected name reportUnknown
                for p in wanted do
                    let t = found[idOf p]

                    if not (maybeOwned.Contains(idOf p)) then
                        if name = "free" && info.Name.Pos < 0 && isOwned t then
                            fail pos $"`free` would free the memory and lose the value, but {typeName t} is owned. `take` moves the value out, and frees the memory too"

                        // An element of a pack belongs to one argument.
                        let pos =
                            List.zip form.Wanted args
                            |> List.tryPick (fun (pattern, arg) -> if pattern = p && packElements.Contains(idOf p) then Some arg.Pos else None)
                            |> Option.defaultValue pos

                        this.RefuseOwnedArgument pos name t

                Map.fold (fun all id t -> Map.add id t all) (c.Bound |> Map.map (fun _ t -> substitute found t)) found

        /// The function of a form, before the arguments decided how many elements its pack has.
        let unshaped (form: Form) = candidates |> List.find (fun c -> c.Info.Id = form.Candidate.Info.Id)

        let call (form: Form) (typeArgs: Map<int, Type>) (values: TypedExpr list) =
            let info = form.Candidate.Info

            let values =
                match form.Packed, form.InPack with
                | None, None -> values
                | None, Some count ->
                    let first, last = List.splitAt (values.Length - count) values

                    match substitute typeArgs (packOf info) with
                    | PackOf types -> first @ [ this.TupleValue pos types last ]
                    | _ -> failwith "this is not a pack"
                | Some count, _ ->
                    let first, last = List.splitAt (values.Length - count) values

                    match List.last info.Parameters |> snd |> substitute typeArgs with
                    | SliceOf(t, _) as slice ->
                        this.RefuseOwned pos "a slice of arguments" t
                        let array = typed (BuildArray last) (ArrayOf(t, count)) pos
                        let place = typed (Temporary array) array.Type pos
                        first @ [ typed (TakeSlice(place, None, None, false, false)) slice pos ]
                    | _ -> failwith "`params` needs a slice"

            if pos >= 0 && info.Name.Pos < 0 then List.iter (this.CheckMemoryOrder info.Name.Text) values
            let given = form.Candidate.Given
            let result = this.ResultOf pos info |> substitute typeArgs
            let types = info.TypeParameters |> List.map (substitute typeArgs)
            typed (CallFunction(info.Id, types, given @ values)) result pos

        let finish form =
            let typeArgs = solve form
            List.map2 (fun t arg -> this.ExpectStart scope (substitute typeArgs t) arg) form.Wanted args |> call form typeArgs

        match candidates |> List.map forms |> List.filter (fun forms -> not forms.IsEmpty) with
        | [] when hasExpansion ->
            let arg = expanded.Value
            let least = candidates |> List.map (fun c -> (rest c).Length) |> List.min

            if candidates |> List.exists _.Info.IsVariadic then
                fail arg.Pos "an expansion cannot be passed to a `params` parameter, because its elements can have different types"
            else
                match candidates |> List.tryPick (fun c -> if c.Info.TakesPack then Some(this.ElementsIn c (packOf c.Info)) else None) with
                | Some elements when args.Length >= least ->
                    let types = elements |> List.map typeName |> String.concat ", "
                    fail arg.Pos $"`{name}` takes ({types}) in the place of its value pack, and this expansion can have another number of elements"
                | _ -> fail arg.Pos $"`{name}` has no value pack for this expansion"
        | [] ->
            let counts = candidates |> List.map (fun c -> (rest c).Length) |> List.distinct |> List.sort
            let least = candidates |> List.map (fun c -> (rest c).Length - (if c.Info.IsVariadic || c.Info.TakesPack then 1 else 0)) |> List.min
            let packTypes = candidates |> List.filter _.Info.TakesPack |> List.map (fun c -> this.ElementsIn c (packOf c.Info))

            match packTypes with
            | [ types ] when candidates.Length = 1 && args.Length >= least && Typed.hasExpansion types ->
                let repeated = typeName (List.last types)
                fail pos $"`{name}` takes the elements of `{repeated}` here, whose number is not known, so its last argument must be an expansion"
            | _ -> ()

            let takes =
                match counts with
                | [ _ ] when candidates.Length = 1 && packTypes.Length = 1 && not (Typed.hasExpansion packTypes.Head) ->
                    quantity (least + packTypes.Head.Length) "argument"
                | _ when not packTypes.IsEmpty -> "at least " + quantity least "argument"
                | _ when candidates |> List.exists (fun c -> variadicFunctions.Contains c.Info.Name) -> $"""at least {quantity (List.min counts) "argument"}"""
                | _ when candidates |> List.exists _.Info.IsVariadic -> "at least " + quantity least "argument"
                | [ one ] -> quantity one "argument"
                | _ -> $"""{counts |> List.map string |> String.concat " or "} arguments"""

            fail pos $"`{name}` takes {takes}, but this call has {args.Length}"
        | [ [ form ] ] -> finish form
        | possible ->
            // Literals and short variants depend on the parameter. Everything else has one type for all candidates.
            let known =
                args
                |> List.map (fun arg ->
                    match arg.Kind with
                    | Array _ -> None
                    | _ when this.NeedsContext scope arg -> None
                    // Branches can have different types if each of them converts to the type of the parameter.
                    | _ when hasBranches arg && candidates.Length = 1 -> withoutMistakes (fun () -> this.InferArgument scope arg)
                    | _ -> Some(this.InferArgument scope arg))

            /// Whether an argument that depends on its context can have this type.
            let adapts t arg = succeeds (fun () -> startsAs (this.ExpectStart scope t arg).Type t)

            /// The parameters of a form that accepts the arguments.
            let accept canAdapt (form: Form) =
                let mutable typeArgs = Map.empty

                let accepts () =
                    typeArgs <- solve form

                    List.zip3 form.Wanted args known
                    |> List.forall (fun (t, arg, known) ->
                        let t = substitute typeArgs t

                        match known with
                        | Some value when startsAs value.Type t -> true
                        | Some _ -> canAdapt && this.IsFlexible scope arg && adapts t arg
                        | None -> adapts t arg)

                if succeeds accepts then Some(form, typeArgs) else None

            /// A function is used with its elements in a slice only if it does not accept the arguments as they are.
            let acceptAny canAdapt = possible |> List.choose (List.tryPick (accept canAdapt))

            // A literal has its usual type if some function accepts that.
            let applicable =
                match acceptAny false with
                | [] -> acceptAny true
                | some -> some

            /// Whether the function has a value pack that is not known before the arguments are. The packs of a type are known.
            let takesAnyNumber (form: Form) =
                form.InPack.IsSome && not (unshaped form).Open.IsEmpty
                && (match this.ElementsIn (unshaped form) (packOf form.Candidate.Info) with
                    | [ ExpansionOf(_, pack) ] ->
                        (unshaped form).Open |> List.exists (fun p -> match p with PackOf [ ExpansionOf(_, own) ] -> own = pack | _ -> false)
                    | _ -> false)

            // A fixed number of parameters is more specific than any number. A pack can also accept less than the others.
            let applicable =
                if applicable |> List.exists (fun (form: Form, _) -> not form.Candidate.Info.IsVariadic && not (takesAnyNumber form)) then
                    applicable |> List.filter (fun (form: Form, _) -> not form.Candidate.Info.IsVariadic)
                else
                    applicable

            let isMoreSpecific (a: Form, _) (b: Form, _) =
                let givenIn (c: Candidate) =
                    let given = c.Info.Parameters |> List.take c.Given.Length |> List.map (snd >> substitute c.Bound)

                    match name, given with
                    // Only the key selects between `lookup` and `index`, not whether the function can change the value.
                    | "[]", PointerTo(t, _) :: rest -> PointerTo(t, true) :: rest
                    | _ -> given

                let types (form: Form) = form.Candidate, givenIn form.Candidate @ form.Wanted

                /// The parameters of a function that takes any number of arguments, with this many for its last parameter.
                let repeated count (form: Form) =
                    let c = unshaped form

                    if c.Info.TakesPack then
                        let c = this.WithElements c (packOf c.Info) (List.replicate count UnitType)
                        c, givenIn c @ List.take (List.length (rest c) - 1) (rest c) @ List.map elementOf (this.ElementsIn c (packOf c.Info))
                    else
                        let parameters = rest c
                        let element = (match List.last parameters with SliceOf(t, _) -> t | t -> t)
                        c, givenIn c @ List.take (parameters.Length - 1) parameters @ List.replicate count element

                let fits (solver: Solver) t u =
                    match t, solver.Now u with
                    // Only a literal is accepted by both, and the array accepts only the ones with its own length.
                    | ArrayOf(a, _), SliceOf(b, _) -> a = b
                    | t, u -> startsAs t u

                /// Whether the second parameters accept everything that the first ones do.
                let accepts (_, first) (c: Candidate, second) =
                    let solver = solverFor c.Bound c.Open
                    solver.Learn(List.map2 (fun p t -> Expected(p, t)) second first)
                    List.forall2 (fits solver) first second && (not c.Info.TakesPack || Seq.isEmpty solver.Unmet)

                let takesMany (form: Form) = form.Candidate.Info.IsVariadic || takesAnyNumber form
                let fixedIn (form: Form) = form.Candidate.Info.Parameters.Length - 1

                if not (takesAnyNumber a || takesAnyNumber b) || not (takesMany a) then
                    not (takesAnyNumber a) && accepts (types a) (types b)
                else
                    // Both take any number of arguments, so the ones of this call do not show everything that they accept: it can
                    // have none for the last parameter. One more argument than the fixed ones stands for all the others.
                    let more = fixedIn a - fixedIn b
                    takesMany b && not (takesAnyNumber a && not (takesAnyNumber b)) && more >= 0
                    && accepts (repeated 1 a) (repeated (1 + more) b)
                    && accepts (types a) (types b)

            let best =
                match applicable |> List.filter (fun f -> applicable |> List.forall (isMoreSpecific f)) with
                | [ one ] -> [ one ]
                | _ ->
                    // A function does not take part in a tie if another one is more specific.
                    let isBeaten f = applicable |> List.exists (fun g -> isMoreSpecific g f && not (isMoreSpecific f g))

                    /// Whether the block of one method is for fewer types than the block of another one that is otherwise equal.
                    let hasNarrowerBlock (a: Form, _) (b: Form, _) =
                        let covers (wide: FunctionInfo) (narrow: FunctionInfo) =
                            match wide.Owner, narrow.Owner with
                            | Some pattern, Some t ->
                                let solver = solverFor Map.empty wide.TypeParameters
                                solver.Add [ Expected(pattern, t) ]
                                solver.Now pattern = t
                            | _ -> false

                        let a, b = a.Candidate.Info, b.Candidate.Info
                        covers b a && not (covers a b)

                    let isBeaten f = isBeaten f || applicable |> List.exists (fun g -> isMoreSpecific g f && hasNarrowerBlock g f)

                    match applicable |> List.filter (isBeaten >> not) with
                    | [ one ] when applicable |> List.forall (isMoreSpecific one) -> [ one ]
                    | _ :: _ :: _ as tied -> this.Nearest pos name tied (fun (form, _) -> form.Candidate.Info) |> Option.toList
                    | _ -> []

            match applicable, best with
            | _, [ form, typeArgs ] ->
                List.zip3 form.Wanted args known
                |> List.map (fun (t, arg, known) ->
                    let t = substitute typeArgs t

                    match known with
                    | Some value when convertsTo value.Type t -> convert value t
                    | _ -> this.ExpectStart scope t arg)
                |> call form typeArgs
            | [], _ when candidates.Length = 1 ->
                // The two ways to call one `params` function. The second one gives the better message.
                finish (List.last possible.Head)
            | _ ->
                let types =
                    known |> List.map (function Some value -> typeName value.Type | None -> "a value that depends on the parameter") |> String.concat ", "

                if applicable.IsEmpty then fail pos $"no function `{name}` accepts ({types})"
                else fail pos $"several functions `{name}` accept ({types}), and none is more specific than the others"

    // --- Blocks ---

    /// Checks the statements of a block, with its last expression if it has one.
    member private this.Statements (scope: Scope) (statements: Statement list) (checkLast: Scope -> Expr -> TypedExpr) endPos =
        let scope, last, finish = this.StatementsBefore scope statements endPos
        finish (fun () -> match last with Some e -> checkLast scope e | None -> unitAt endPos)

    /// Checks the statements of a block, except for its last expression. Gives this expression with its scope, and a function
    /// that makes the block when the expression can be checked.
    member private this.StatementsBefore (scope: Scope) (statements: Statement list) endPos : Scope * Expr option * ((unit -> TypedExpr) -> TypedExpr) =
        let result = ResizeArray<TypedStatement>()
        let mutable scope = scope

        let before, last =
            match List.tryLast statements with
            | Some { Kind = ExprStatement e } -> List.take (statements.Length - 1) statements, Some e
            | _ -> statements, None

        // The functions of a block are visible in all of it.
        let local =
            statements
            |> List.choose (fun statement ->
                match statement.Kind with
                | LocalFunction(_, f) -> Some f
                | _ -> None)
            |> List.groupBy _.Name.Text
            |> List.map (fun (name, list) -> name, this.LocalFunctions list)

        if not local.IsEmpty then
            let visible = local |> List.fold (fun all (name, f) -> Map.add name f all) scope.Functions
            for _, f in local do f.Visible <- visible

            if isSharedBody then
                for _, list in local do
                    for f in list.Declarations do annotatedShared <- annotatedShared.Add f.Name

            scope <- { scope with Functions = visible }

            for _, f in local do
                try
                    f.Declarations |> List.collect (this.Signatures(InFunction f)) |> this.RequireDistinct
                with Failed _ | AlreadyReported as mistake ->
                    report mistake

        for statement in before do
            try
                match statement.Kind with
                | ExprStatement e -> result.Add(Evaluate(this.Unused scope e))
                | Local(isVar, binding, t, start) ->
                    let t = t |> Option.map (this.ResolveIn scope)

                    let start =
                        match t with
                        | Some t -> this.ExpectStart scope t start
                        | None -> this.InferStart scope None start

                    for v, value in this.LocalWithPack isVar binding start do
                        let v =
                            match t, binding with
                            | Some(Const _ as t), NameBinding _ -> { v with Type = t }
                            | _ -> v

                        result.Add(Declare(v, value))
                        scope <- bind scope v
                | Assign(target, op, value) -> result.Add(this.Assign scope target op value)
                | LocalFunction(annotations, f) -> this.FunctionAnnotations f annotations
                | Defer(onlyOnError, inner) ->
                    let scope = { scope with Loops = []; Closed = Some "a deferred statement" }

                    let inner =
                        match inner.Kind with
                        | Assign(target, op, value) -> this.Assign scope target op value
                        | ExprStatement e -> Evaluate(this.Unused scope e)
                        | _ -> failwith "the parser allows only these after `defer`"

                    result.Add(Deferred(inner, (if onlyOnError then OnFailure else Always)))
            with Failed _ | AlreadyReported as mistake ->
                report mistake

                // The rest of the block can still use the name, but nothing is known about it.
                match statement.Kind with
                | Local(_, binding, _, _) ->
                    let rec names binding =
                        match binding with
                        | NameBinding name | PackBinding name -> [ name ]
                        | TupleBinding parts -> List.collect names parts
                        | StructBinding(_, fields) ->
                            fields |> List.collect (fun (name, inner) -> inner |> Option.map names |> Option.defaultValue [ name ])

                    for name in names binding do
                        scope <- bind scope (declareVariable VariableSymbol name NeverType true)
                | _ -> ()

        let finish check =
            let value: TypedExpr =
                try
                    check ()
                with Failed _ | AlreadyReported as mistake ->
                    report mistake
                    typed UnitValue NeverType (match last with Some e -> e.Pos | None -> endPos)

            typed (Sequence(List.ofSeq result, value)) value.Type value.Pos

        scope, last, finish

    member private this.Block scope expected (block: Block) =
        let last scope e =
            let value = this.Infer scope expected e

            match expected with
            // The value of the function is converted here, so that `errdefer` can see whether it is a failure.
            | Some t when value.Type <> NeverType && convertsTo value.Type t -> convert value t
            | _ -> value

        this.Statements scope block.Statements last block.End

    /// The body of a loop, or of an `if` without an `else`, ends with an implicit `()`.
    member private this.UnitBlock scope (block: Block) =
        let body = this.Statements scope block.Statements this.Unused block.End
        convert body UnitType

    /// Checks an expression whose value is not used, which is a mistake if it has one.
    member private this.Unused scope e =
        let value = this.Infer scope None e

        match value.Type with
        | UnitType | NeverType -> value
        | t -> fail e.Pos $"the value of this statement ({typeName t}) is not used. Write `_ = ...` to discard it"

    /// The variables that a declaration creates, in order, with their starting values.
    /// The variables that a pattern declares, with their values. `whole` holds the value that it divides.
    member private this.Divide isVar binding (whole: Variable) pos =
        let rec toPattern binding : Pattern =
            let kind =
                match binding with
                | NameBinding name -> NamePattern(false, name, None)
                | PackBinding name ->
                    fail name.Pos "`...` is only allowed in a `let` or `var` declaration, as the last part of its outermost tuple"
                | TupleBinding parts -> TuplePattern(List.map toPattern parts)
                | StructBinding(path, fields) ->
                    PathPattern(path, Some(Fields(fields |> List.map (fun (name, inner) -> name, Option.map toPattern inner))))

            let pos =
                match binding with
                | NameBinding name | PackBinding name -> name.Pos
                | StructBinding(path, _) -> path.Head.Pos
                | TupleBinding _ -> pos

            { Kind = kind; Pos = pos }

        let pattern = toPattern binding
        let arm, _, shape = this.Arm (emptyScope ()) (typed (Read whole) whole.Type pos) pattern

        if whole.Type <> NeverType && (Coverage.uncovered layouts whole.Type [ shape ]).IsSome then
            fail pattern.Pos "this pattern does not match every value. Use `if let` or `match`"

        takenApart[whole.Id] <- arm.Apart

        arm.Bindings
        |> List.map (fun (v, value) ->
            match localSymbols.TryGetValue v.Id with
            | true, symbol when isVar ->
                localSymbols[v.Id] <- { symbol with CanChange = true }
                symbols.Use symbol.Pos localSymbols[v.Id]
            | _ -> ()

            { v with CanChange = isVar }, value)

    member private this.Local isVar binding (start: TypedExpr) =
        match binding with
        | NameBinding name -> [ declareVariable VariableSymbol name start.Type isVar, start ]
        | _ ->
            let whole = newVariable { Text = "_"; Pos = start.Pos } start.Type false
            (whole, start) :: this.Divide isVar binding whole start.Pos

    /// `let (id, ...values) = row`, which makes a value pack from the end of a tuple.
    member private this.LocalWithPack isVar binding (start: TypedExpr) : (Variable * TypedExpr) list =
        match binding with
        | TupleBinding parts when (List.last parts).IsPackBinding ->
            // The parts are declared one at a time.
            for _, group in boundNames binding |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"this pattern declares `{group[1].Text}` more than once"
        | _ -> ()

        match binding, start.Type with
        | TupleBinding parts, NeverType when (List.last parts).IsPackBinding ->
            let whole = newVariable { Text = "_"; Pos = start.Pos } NeverType false
            (whole, start) :: [ for name in boundNames binding -> declareVariable VariableSymbol name NeverType isVar, typed (Read whole) NeverType start.Pos ]
        | TupleBinding parts, t when (List.last parts).IsPackBinding ->
            let name = (match List.last parts with PackBinding name -> name | _ -> failwith "this is not a pack")
            let count = parts.Length - 1

            match t with
            | TupleOf types when hasExpansion types && types.Length = parts.Length ->
                let whole = newVariable { Text = "_"; Pos = start.Pos } t false
                let read pos = typed (Read whole) t pos

                let before =
                    List.zip (List.take count parts) (List.take count types)
                    |> List.mapi (fun i (part, t) -> this.Local isVar part (placeOf (Part(read start.Pos, i)) t start.Pos))
                    |> List.concat

                let last = List.last types
                let element = elementOf last
                let pack = (match last with ExpansionOf(_, pack) -> pack | _ -> failwith "this is an expansion")
                let copy = typed (Spread(placeOf (PackElement(read name.Pos, count)) element name.Pos, pack)) (withoutConst element) name.Pos
                let values = typed (Build [ 0, copy ]) (TupleOf [ ExpansionOf(withoutConst element, pack) ]) name.Pos
                let v = declareVariable VariableSymbol name values.Type isVar
                declareValuePack name v
                (whole, start) :: before @ [ v, values ]
            | TupleOf types when hasExpansion types ->
                let elements, names = quantity (types.Length - 1) "element", quantity count "name"
                fail name.Pos $"{typeName t} has {elements} before its expansion, but this has {names} before `...{name.Text}`"
            | TupleOf _ ->
                fail name.Pos $"{typeName t} has a known number of elements, which have positions already. `...{name.Text}` needs a tuple type that ends with an expansion"
            | _ -> fail name.Pos $"`...{name.Text}` needs a tuple type that ends with an expansion, but this is {typeName t}"
        | _ -> this.Local isVar binding start

    member private this.Assign scope (target: Expr) op (value: Expr) =
        match target.Kind, op with
        | Name "_", None -> Evaluate(this.Infer scope None value)
        | Index(whole, index), _ when (match index.Kind with Range _ -> false | _ -> true) && this.HasStore scope whole ->
            let whole = this.Infer scope None whole

            match op with
            | None ->
                match this.StoreAt scope target.Pos whole index value with
                | Some call -> Evaluate call
                | None -> this.AssignPlace scope target op value
            | Some op' when (this.CandidatesOf interfaces["Index"] whole.Type "index").IsEmpty ->
                // `a[k] += v` means `a[k] = a[k] + v`, and `a[k]` is usually an option.
                this.Infer scope None { target with Kind = Binary(op', target, value) } |> ignore
                fail target.Pos "a compound assignment needs a place, but this type stores its elements with `set`"
            | _ -> this.AssignPlace scope target op value
        | _ -> this.AssignPlace scope target op value

    /// Whether an assignment to an element can be a call of `Store.set`.
    member private this.HasStore scope (whole: Expr) =
        match (this.Infer scope None whole).Type with
        | ArrayOf _ | SliceOf _ | NeverType -> false
        | t -> not (this.CandidatesOf interfaces["Store"] t "set").IsEmpty

    member private this.AssignPlace scope (target: Expr) op (value: Expr) =
        match target.Kind, op with
        | _ when looksLikePlace target ->
            let place = this.Infer scope None target

            if place.Type = NeverType then
                // Something is wrong with the declaration, which has been reported.
                Evaluate(this.Infer scope None value)
            elif not (isPlace place) then
                match target.Kind with
                | Index(whole, _) when not (this.CandidatesOf interfaces["Lookup"] (this.Infer scope None whole).Type "lookup").IsEmpty ->
                    // `a[k] += v` means `a[k] = a[k] + v`, and `a[k]` is an option.
                    op |> Option.iter (fun op -> this.Infer scope None { target with Kind = Binary(op, target, value) } |> ignore)
                    let t = typeName (this.Infer scope None whole).Type
                    fail target.Pos $"{t} does not implement `Store`, so its elements can only be read"
                | _ -> fail target.Pos "this value has no variable, so changing it would have no effect"
            else

            match obstacle place, op with
            | Some reason, _ -> fail target.Pos reason
            | None, None -> this.StoreIn scope place value
            | None, Some op when isSimplePlace place ->
                this.StoreIn scope place { Kind = Binary(op, target, value); Pos = target.Pos }
            | None, Some op ->
                let declared, inner, target = this.FindOnce scope target
                let store = this.StoreIn inner (this.Infer inner None target) { Kind = Binary(op, target, value); Pos = target.Pos }
                Evaluate(typed (Sequence(declared @ [ store ], unitAt target.Pos)) UnitType target.Pos)
        | Unary(UnaryOp.Const, { Kind = Name name }), None ->
            fail target.Pos $"`const` before an expression computes its value during compilation, and declares nothing. Write `let {Modules.shortName name} = ...`"
        | _ -> fail target.Pos "this cannot be assigned to"

    /// The assignment of a value to a place, which can be a field of a `bits` type.
    member private this.StoreIn scope (place: TypedExpr) (value: Expr) =
        let changed = this.Expect scope place.Type value

        match fieldOfBits layouts place with
        | Some(_, id, i) -> Store(place, this.IntoField scope id i value changed)
        | None -> Store(place, changed)

    /// Computes what a place depends on, for an assignment that both reads and changes it. The result is the same place,
    /// written with the variables that hold this.
    member private this.FindOnce scope (target: Expr) : TypedStatement list * Scope * Expr =
        /// The name contains spaces, so it cannot hide a variable of the program.
        let keep scope (e: Expr) (value: TypedExpr) =
            let v = newVariable { Text = $"part {newId ()} of the target"; Pos = e.Pos } value.Type false
            Declare(v, value), bind scope v, { e with Kind = Name v.Name }

        let place = this.Infer scope None target

        if not (isPlace place) then
            let declare, inner, name = keep scope target place
            [ declare ], inner, name
        elif (noAddress place).IsNone then
            let declare, inner, name = keep scope target (addressOf place)
            [ declare ], inner, { target with Kind = Unary(Deref, name) }
        else
            // No pointer can refer to a field of a packed struct or a `bits` type, but one can refer to the whole value.
            match target.Kind with
            | Access(whole, field) ->
                let declared, inner, whole = this.FindOnce scope whole
                declared, inner, { target with Kind = Access(whole, field) }
            | Index(whole, index) ->
                let declared, inner, whole = this.FindOnce scope whole
                let declare, inner, name = keep inner index (this.Expect scope (IntegerType USize) index)
                declared @ [ declare ], inner, { target with Kind = Index(whole, name) }
            | Tuple [ whole ] -> this.FindOnce scope whole
            | _ -> fail target.Pos "this cannot be assigned to"

    // --- Global variables ---

    member private this.Global pos (g: GlobalInfo) : TypedGlobal =
        match g.Result with
        | Some result -> result
        | None when g.IsBeingInferred ->
            if g.Whole.IsSome || g.Binding.IsSome then
                fail pos $"the type of `{g.Name.Text}` depends on itself. Write the type of the whole value after the pattern"

            fail pos $"the type of `{g.Name.Text}` depends on itself. Write it after the name, as in `{g.Name.Text}: i32`"
        | None ->
            g.IsBeingInferred <- true
            let outer = surrounding, dependent
            surrounding <- Map.empty
            dependent <- Set.empty

            let make t start =
                { Variable =
                    { Id = newId ()
                      Name = g.Name.Text
                      Type = t
                      CanChange = (g.Kind <> Fixed)
                      IsGlobal = true }
                  Start = start
                  IsUnfinished = false
                  IsThread = (g.Kind = EachThread)
                  Section = annotatedSections.TryFind g.Name }

            let divide (whole: TypedGlobal) =
                match g.Binding with
                | Some binding ->
                    g.Parts <- this.Divide false binding whole.Variable g.Start.Pos |> List.map (fun (v, value) -> v.Name, value) |> Map.ofList
                | None -> ()

                whole

            let result =
                try
                    // With a written type, the starting value is checked after the other code can use the variable.
                    match g.Whole, g.Annotation with
                    | Some whole, _ ->
                        this.Global pos whole |> ignore

                        match whole.Parts.TryFind g.Name.Text with
                        | Some start -> make start.Type start
                        | None -> raise AlreadyReported
                    | None, Some t ->
                        let t = this.Resolve t
                        let unfinished = divide { make t (unitAt g.Start.Pos) with IsUnfinished = true }
                        g.Result <- Some unfinished
                        let start = this.Outside(fun () -> this.ExpectStart (emptyScope ()) t g.Start)
                        { unfinished with Start = start; IsUnfinished = false }
                    | None, None ->
                        let start = this.Outside(fun () -> this.InferStart (emptyScope ()) None g.Start)
                        divide (make start.Type start)
                with Failed _ | AlreadyReported as mistake ->
                    report mistake
                    make NeverType (typed UnitValue NeverType g.Start.Pos)

            g.Result <- Some result
            g.IsBeingInferred <- false
            surrounding <- fst outer
            dependent <- snd outer

            symbols.Global g.Name.Text
            |> Option.iter (fun symbol -> symbols.Declare g.Name.Text { symbol with Type = describe result.Variable.Type })
            result

    member private this.TypedGlobalOf(v: Variable) : TypedGlobal option =
        if isConstExpression v then
            Some(snd constantsById[v.Id])
        else
            let g = this.Global 0 globals[v.Name]
            if g.Start.Type = NeverType then None else Some g

    /// `const operand`: a hidden global variable with the operand as its starting value. `isStart` tells whether the context
    /// needs exactly the expected type, as for the starting value of a variable.
    member private this.Constant (scope: Scope) expected isStart pos (operand: Expr) : TypedExpr =
        // A type that depends on a type parameter is not the one of a global variable.
        let expected = expected |> Option.filter (dependsOnParameter >> not)
        let key = expected, isStart

        if not (constants.ContainsKey operand) then constants.Add(operand, ResizeArray())

        let g =
            match constantsInDefaults.TryGetValue operand, constants[operand] |> Seq.tryFind (fst >> (=) key) with
            | (true, g), _
            | _, Some(_, g) -> g
            | _ ->
                let rec around (scope: Scope) =
                    let outside = scope.Closure |> Option.map (fun c -> around c.Outside) |> Option.defaultValue Map.empty
                    Map.fold (fun all name v -> Map.add name v all) outside scope.Variables

                let outerSurrounding, outerDependent, outerShared = surrounding, dependent, isSharedBody
                let hidden, names = typeNames |> Map.partition (fun _ t -> dependsOnParameter t)
                let self = selfType |> Option.filter (dependsOnParameter >> not)
                let functions, generic = scope.Functions |> Map.partition (fun _ f -> f.TypeParameters.IsEmpty)
                surrounding <- Map.fold (fun all name v -> Map.add name v all) surrounding (around scope)

                dependent <-
                    dependent
                    + Set.ofSeq hidden.Keys
                    + Set.ofSeq generic.Keys
                    + (if self.IsNone && selfType.IsSome then Set.singleton "Self" else Set.empty)

                isSharedBody <- false

                try
                    let inside = { emptyScope () with Functions = functions; Closed = Some "a `const` expression" }

                    let start =
                        this.Outside(fun () ->
                            withTypeNames names self (fun () ->
                                match expected with
                                | Some t when isStart -> this.ExpectStart inside t operand
                                | _ -> this.InferStart inside expected operand))

                    let v = { Id = newId (); Name = constExpression; Type = start.Type; CanChange = false; IsGlobal = true }
                    // A mistake in the value is reported at the `const`.
                    let g = { Variable = v; Start = { start with Pos = pos }; IsUnfinished = false; IsThread = false; Section = None }
                    constants[operand].Add((key, g))
                    constantsById.Add(v.Id, (operand, g))
                    g
                finally
                    surrounding <- outerSurrounding
                    dependent <- outerDependent
                    isSharedBody <- outerShared

        typed (Read g.Variable) g.Variable.Type pos

    /// Remembers the hidden global variables in the default value of a field, also the ones in its closures.
    member private _.KeepConstants(value: TypedExpr) =
        let rec keep e =
            e |> visit (fun e ->
                match e.Kind, e.Type with
                | Read v, _ when isConstExpression v ->
                    let operand, g = constantsById[v.Id]
                    constantsInDefaults.TryAdd(operand, g) |> ignore
                | Build _, NamedStruct id when callables.ContainsKey id.Id && not (infos.ContainsKey callables[id.Id].Function) ->
                    checkedFunctions[callables[id.Id].Function] |> Option.bind _.Body |> Option.iter keep
                | _ -> ())

        keep value

    /// The hidden global variables that the program contains, each one after the ones that it needs. Others were only made
    /// while the checker tried something.
    member private _.UsedConstants(globals: TypedGlobal list) : TypedGlobal list =
        let found = HashSet<int>()
        let result = ResizeArray<TypedGlobal>()

        let rec search e =
            e |> visit (fun e ->
                match e.Kind with
                | Read v when isConstExpression v && found.Add v.Id ->
                    let _, g = constantsById[v.Id]
                    search g.Start
                    result.Add g
                | _ -> ())

        for g in globals do search g.Start
        Seq.iter search checkedDefaults
        for f in checkedFunctions.Values do f |> Option.bind _.Body |> Option.iter search
        List.ofSeq result

    /// Finds an `if` around a place whose condition `const` could compute, so that the code at the place would be left out.
    member private _.Avoidable(place: Pos) : Pos option =
        /// Whether `const` accepts a condition.
        let isIndependent condition =
            let declared = HashSet<int>()
            let loops = HashSet<LoopId>()
            let mutable result = true

            condition |> visit (fun e ->
                match e.Kind with
                | Sequence(statements, _) -> for s in statements do (match s with Declare(v, _) -> declared.Add v.Id |> ignore | _ -> ())
                | RangeLoop(id, v, _, _, _, _) ->
                    declared.Add v.Id |> ignore
                    loops.Add id |> ignore
                | WhileLoop(id, _, _) -> loops.Add id |> ignore
                | Select arms -> for arm in arms do for v, _ in arm.Bindings do declared.Add v.Id |> ignore
                | _ -> ()

                match e.Kind with
                | Read v when (if v.IsGlobal then v.CanChange else not (declared.Contains v.Id)) -> result <- false
                | ReturnValue _ -> result <- false
                | BreakLoop id | ContinueLoop id when not (loops.Contains id) -> result <- false
                | SizeOf t | AlignmentOf t when dependsOnParameter t -> result <- false
                | CallFunction(_, typeArgs, _) | FunctionPointer(_, typeArgs) when List.exists dependsOnParameter typeArgs -> result <- false
                | _ when dependsOnParameter e.Type -> result <- false
                | _ -> ())

            result

        let contains e =
            let mutable found = false
            e |> visit (fun e -> if e.Pos = place then found <- true)
            found

        let mutable result = None

        let search body =
            body |> visit (fun e ->
                match e.Kind with
                | Choose(condition, a, b) when result.IsNone && e.Pos >= 0 && (contains a || contains b) && isIndependent condition ->
                    match evaluator.Value.Condition(instances.Expr condition) with
                    | Ok isTrue when not (contains (if isTrue then a else b)) -> result <- Some e.Pos
                    | _ -> ()
                | _ -> ())

        for f in Seq.toList checkedFunctions.Values do f |> Option.bind _.Body |> Option.iter search
        result

    /// Checks something that is not part of the current function, so `return` in it does not belong to the function.
    member private _.Outside(check: unit -> TypedExpr) : TypedExpr =
        let outerResult, outerSelf, outerReturns = expectedResult, selfType, returnTypes.ToArray()
        let outerNames, outerEnclosing, outerExpansion = typeNames, enclosing, expansion
        enclosing <- []
        expansion <- None
        expectedResult <- None
        selfType <- None
        typeNames <- Map.empty
        returnTypes.Clear()

        try
            let result = check ()
            if returnTypes.Count > 0 then
                match returnTypes[0] with
                | Value(_, pos) -> fail pos "`return` is only allowed inside a function"
                | NoValue pos | Failure(_, pos) -> fail pos "`?` is only allowed inside a function"

            result
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
            typeNames <- outerNames
            enclosing <- outerEnclosing
            expansion <- outerExpansion
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    // --- Functions ---

    member private _.DeclareParameters(f: FunctionInfo) : Variable list =
        f.Parameters
        |> List.mapi (fun i (name, t) ->
            let v = declareVariable ParameterSymbol name t false
            if f.TakesPack && i = f.Parameters.Length - 1 then declareValuePack name v
            v)

    member private this.CheckBody (f: FunctionInfo) (result: Type option) =
        let parameters = this.DeclareParameters f
        let scope = List.fold bind { emptyScope () with Functions = f.Locals } parameters

        // Another function can be inferred while the body of this one is being checked.
        let outerResult, outerSelf, outerReturns = expectedResult, selfType, returnTypes.ToArray()
        let outerNames, outerEnclosing, outerShared = typeNames, enclosing, isSharedBody
        let outerSurrounding, outerDependent, outerExpansion = surrounding, dependent, expansion
        surrounding <- Map.empty
        expansion <- None
        dependent <- Set.empty
        isSharedBody <- annotatedShared.Contains f.Name
        enclosing <- f.TypeParameters
        expectedResult <- result
        selfType <- f.Owner
        typeNames <- f.TypeNames
        returnTypes.Clear()

        try
            let body =
                match f.Body with
                | Written block -> this.Block scope result block
                | FillsIn(target, value) ->
                    let given = parameters |> List.map (fun p -> typed (Read p) p.Type value.Pos)
                    let last = this.ExpectStart scope (snd (List.last target.Parameters)) value
                    typed (CallFunction(target.Id, target.TypeParameters, given @ [ last ])) (this.ResultOf value.Pos target) value.Pos
                | Missing | InRuntime | InC -> failwith "this function has no body"

            parameters, body, returnTypes.ToArray()
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
            typeNames <- outerNames
            enclosing <- outerEnclosing
            isSharedBody <- outerShared
            surrounding <- outerSurrounding
            dependent <- outerDependent
            expansion <- outerExpansion
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    /// The type that a body gives, from its value and from the places where it returns.
    member private this.InferredResult name (body: TypedExpr) (returns: Returned[]) : Type =
        let common a (t, pos) =
            match commonType a t with
            | Some t -> t
            | None -> fail pos $"{name} returns {typeName t} here, but {typeName a} elsewhere"

        let values =
            (body.Type, body.Pos)
            :: [ for r in returns do
                     match r with
                     | Value(t, pos) -> t, pos
                     | _ -> () ]

        let failures =
            [ for r in returns do
                  match r with
                  | Failure(t, _) -> t
                  | _ -> ()
              for t, _ in values do
                  match t with
                  | Outcome(_, error) -> error
                  | _ -> () ]

        let successes =
            values
            |> List.map (fun (t, pos) ->
                match t with
                | Outcome(t, _) -> t, pos
                | _ -> t, pos)

        let success = List.fold common NeverType successes

        let success =
            match success with
            | Optional _ -> success
            | _ when returns |> Array.exists _.IsNoValue -> optionOf success
            | _ -> success

        if failures.Length > 1 then List.iter (this.RefuseOwned body.Pos "a type join") failures
        if failures.IsEmpty then success else resultOf success (joinOf failures)

    member private this.InferResult(f: FunctionInfo) : Type =
        inferring.Push f

        try
            let _, body, returns = this.CheckBody f None
            this.InferredResult $"`{f.Name.Text}`" body returns
        finally
            inferring.Pop() |> ignore

    /// The return type of a function, which is inferred from its body if it is not written.
    member private this.ResultOf pos (f: FunctionInfo) : Type =
        let rec seemsToReturnNothing (f: FunctionInfo) =
            match f.Body with
            | Written block -> returnsNothing block
            | FillsIn(target, _) -> target.Result = Some UnitType || target.Result.IsNone && seemsToReturnNothing target
            | Missing | InRuntime | InC -> false

        let failEndless pos =
            fail pos $"the return type of `{f.Name.Text}` depends on itself. Write it after the parameters, as in `-> i32`, or `-> ()` if it returns nothing"

        match f.Result with
        | Some t -> t
        | None when f.IsBeingInferred && seemsToReturnNothing f ->
            if f.AssumedAt.IsNone then f.AssumedAt <- Some pos
            UnitType
        // Another function in the circle can decide the type. Checking this one again uses that, so the result does not
        // depend on which of them is checked first.
        | None when f.IsBeingInferred && inferring |> Seq.takeWhile (fun g -> g.Id <> f.Id) |> Seq.exists seemsToReturnNothing ->
            this.InferResult f
        | None when f.IsBeingInferred -> failEndless pos
        | None ->
            f.IsBeingInferred <- true
            let errorsBefore = errors.Count

            let result =
                try
                    match this.InferResult f, f.AssumedAt with
                    | (UnitType | NeverType), Some _ -> UnitType
                    | _, Some pos -> failEndless pos
                    | t, None -> t
                with Failed _ | AlreadyReported as mistake ->
                    report mistake
                    NeverType

            // After a mistake in the body, the type is unknown. `Never` fits everywhere, so it causes no more errors.
            f.HasMistakes <- errors.Count > errorsBefore
            let result = if f.HasMistakes then NeverType else result
            f.Result <- Some result
            f.IsBeingInferred <- false
            result

    member private this.CheckedFunction id : TypedFunction option =
        match checkedFunctions.TryGetValue id with
        | true, f -> f
        | _ ->
            let f = this.Function infos[id]
            checkedFunctions[id] <- f
            f

    member private this.Function(f: FunctionInfo) : TypedFunction option =
        try
            let result = this.ResultOf f.Name.Pos f

            let linkage =
                match f.Body with
                | InC -> FromC(variadicFunctions.Contains f.Name, blockOf[f.Name])
                | Written _ when functions.ContainsKey f.Name.Text && functions[f.Name.Text] |> Seq.exists (fun g -> g.Name = f.Name && cFunctions.Contains g) -> ForC
                | _ -> OnlyHere

            if annotatedShared.Contains f.Name && f.TypeParameters.IsEmpty && f.Body.IsWritten then
                fail f.Name.Pos $"`@shared` is for generic functions, and `{f.Name.Text}` has no type parameters"

            if annotatedShared.Contains f.Name && f.TypeParameters |> List.exists _.IsPackOf then
                fail f.Name.Pos $"`{f.Name.Text}` has a pack, so it cannot be `@shared`. The number of its parameters differs between its copies"

            if f.HasMistakes then
                None
            else
                // A requirement can have a mistake even if nothing depends on it.
                for p in f.TypeParameters do this.RequiredOf(oneOf p) |> ignore

                let parameters, body =
                    match f.Body with
                    | Missing | InRuntime | InC -> this.DeclareParameters f, None
                    | _ ->
                        let parameters, body, _ = this.CheckBody f (Some result)
                        parameters, Some(markFunctionValue (convert body result))

                Some
                    { Id = f.Id
                      Name = f.Name.Text
                      Pos = f.Name.Pos
                      TypeParameters = List.map idOf f.TypeParameters
                      Parameters = parameters
                      Result = result
                      Linkage = linkage
                      IsInline = annotatedInline.TryFind f.Name
                      Section = annotatedSections.TryFind f.Name
                      IsShared =
                        annotatedShared.Contains f.Name && body.IsSome && not (annotatedInline.ContainsKey f.Name) && not f.TypeParameters.IsEmpty
                      Body = body }
        with Failed _ | AlreadyReported as mistake ->
            report mistake
            None

    // --- Declarations ---

    member private _.LocalFunctions declarations : LocalFunctions =
        { Declarations = declarations
          TypeParameters = enclosing
          TypeNames = typeNames
          Self = selfType
          Visible = Map.empty }

    /// The functions that a declaration stands for: itself, and one more for each default value.
    member private this.Signatures (place: Place) (f: Function) : FunctionInfo list =
        match signatures.TryGetValue f with
        | true, infos -> infos
        | _ ->
            if not (unfinishedSignatures.Add f) then
                fail f.Name.Pos $"the parameters of `{f.Name.Text}` depend on the function itself"

            try
                let owner, outerParameters, outerNames, locals =
                    match place with
                    | TopLevel -> None, [], Map.empty, Map.empty
                    | InBlock block ->
                        let target, parameters, names = this.Target block
                        Some target, parameters, names, Map.empty
                    | InImplementation implementation ->
                        let target, parameters, names = this.Target implementation.Block
                        let id = (this.BoundOf implementation).Interface

                        /// How `StatedForSelf` finds a member type.
                        let add names (stated: MemberStatement) =
                            let name = stated.Name.Text

                            match this.StatedMemberType implementation stated with
                            | [], t -> Map.add $"Self.{name}" t names
                            | own, _ -> Map.add $"Self.{name}<>" (MemberOf(target, id, name, own)) names

                        Some target, parameters, this.StatedMemberTypes implementation |> List.fold add names, Map.empty
                    | InInterface i -> Some i.Self, i.Self :: i.Id.Args, i.TypeNames, Map.empty
                    | InFunction local -> local.Self, local.TypeParameters, local.TypeNames, local.Visible

                let parameters, names = withTypeNames outerNames owner (fun () -> this.DeclareTypeParams outerNames f.TypeParams)

                let found: FunctionInfo list =
                    withTypeNames names owner (fun () -> this.MakeSignatures place owner (outerParameters @ parameters) names locals f)

                match place with
                | InInterface i -> for info in found do interfaceOf.Add(info.Id, i)
                | _ -> ()

                signatures[f] <- found
                found
            finally
                unfinishedSignatures.Remove f |> ignore

    /// The type that an `implement` block belongs to, and the type parameters of the block.
    member private this.Target(block: ImplementBlock) =
        match block.Known with
        | Some known -> known
        | None ->
            // This happens only once, even if the type has a mistake. Otherwise each try would add requirements to check.
            if block.Declared.IsNone then block.Declared <- Some(this.DeclareTypeParams Map.empty block.TypeParams)
            let parameters, names = block.Declared.Value
            let target = withTypeNames names None (fun () -> this.ResolveVariable block.Target)
            block.Known <- Some(target, parameters, names)
            block.Known.Value

    /// Every type parameter of an anonymous block must follow from the type.
    member private this.CheckBlock(block: ImplementBlock) =
        let target, parameters, _ = this.Target block
        let solver = solverFor Map.empty parameters
        solver.Learn [ Expected(target, target) ]

        for p, id in List.zip block.TypeParams (List.map idOf parameters) do
            match this.HiddenIn [ target ] id with
            | Some inner -> fail p.Name.Pos $"`{p.Name.Text}` appears only in the member type `{typeName inner}`, so a call could not tell what it is"
            | None -> ()

            if not (solver.Found.ContainsKey id) then
                if p.IsPack then
                    fail p.Name.Pos $"nothing in {typeName target} decides the pack `{p.Name.Text}`. A tuple does not, because its one element could be a tuple as well"

                fail p.Name.Pos $"`{p.Name.Text}` does not appear in {typeName target}, so a call could not tell what it is"

    member private this.MakeSignatures place owner typeParameters names locals (f: Function) =
        let parameters =
            (if variadicFunctions.Contains f.Name then List.take (f.Parameters.Length - 1) f.Parameters else f.Parameters)
            |> List.mapi (fun i parameter ->
                match parameter, owner with
                | Syntax.Parameter(name, isVariadic, { Kind = ExpansionType repeated; Pos = pos }, value), _ ->
                    if isVariadic then fail name.Pos "a value pack takes any number of arguments already, so it cannot have `params`"
                    if i <> f.Parameters.Length - 1 then fail name.Pos "a value pack must be the last parameter"
                    if value.IsSome then fail name.Pos "a value pack cannot have a default value"
                    name, tupleOf (this.RepeatType pos repeated), None
                | Syntax.Parameter(name, isVariadic, t, value), _ ->
                    let t = this.ResolveVariable t

                    if isVariadic then
                        if i <> f.Parameters.Length - 1 then fail name.Pos "only the last parameter can have `params`"
                        if value.IsSome then fail name.Pos "a parameter with `params` cannot have a default value"

                        match t with
                        | SliceOf _ -> ()
                        | _ -> fail name.Pos $"`params` needs a slice type, but this is {typeName t}"

                    name, t, value
                | SelfParameter(name, None), Some owner when i = 0 -> name, owner, None
                | SelfParameter(name, Some t), Some owner when i = 0 ->
                    match this.ResolveVariable t with
                    | t when t = owner -> name, t, None
                    | PointerTo(target, _) as t when target = owner -> name, t, None
                    | _ -> fail t.Pos "`self` must be a `Self`, a `*Self`, or a `*const Self`"
                | SelfParameter(name, _), Some _ -> fail name.Pos "`self` must be the first parameter"
                | SelfParameter(name, _), None -> fail name.Pos "`self` is only allowed inside an `implement` block"
                | Ellipsis, _ -> fail f.Name.Pos "`...` is only allowed at the end of the parameters in an `extern` block")

        let isForC = cFunctions.Contains f

        if isForC then
            if not f.TypeParams.IsEmpty then fail f.TypeParams.Head.Name.Pos "a C function has no type parameters"

            for _, t, _ in parameters do
                this.CheckForC f.Name.Pos t

        for name, group in parameters |> List.map (fun (name, _, _) -> name) |> List.groupBy _.Text do
            if name <> "_" && group.Length > 1 then fail group[1].Pos $"there are two parameters `{name}`"

        let takesPack = (match List.tryLast f.Parameters with Some(Syntax.Parameter(_, _, { Kind = ExpansionType _ }, _)) -> true | _ -> false)

        for (_, _, value), (next, _, nextValue) in List.pairwise parameters do
            if value.IsSome && takesPack && nextValue.IsNone then
                fail next.Pos "a value pack cannot follow a parameter with a default value, because a call could mean either one"

            let isVariadic = (match List.last f.Parameters with Syntax.Parameter(name, true, _, _) -> name = next | _ -> false)

            if value.IsSome && isVariadic then
                fail next.Pos "`params` cannot follow a parameter with a default value, because a call could mean either one"

            if value.IsSome && nextValue.IsNone then
                fail next.Pos $"`{next.Text}` needs a default value, because the parameter before it has one"

        let result =
            match f.Result, f.Body with
            | None, None -> Some UnitType
            | written, _ -> written |> Option.map this.ResolveVariable

        if isForC then
            match result with
            | None -> fail f.Name.Pos $"`{f.Name.Text}` can be called from C, so it needs a written return type"
            | Some UnitType | Some NeverType -> ()
            | Some t -> this.CheckForC f.Name.Pos t

        let isMethod = (match f.Parameters with SelfParameter _ :: _ -> true | _ -> false)

        let rec make parameters body =
            let info =
                { Id = newId ()
                  Name = f.Name
                  Owner = owner
                  IsMethod = isMethod
                  TypeParameters = typeParameters
                  OwnTypeParameters = f.TypeParams.Length
                  TypeNames = names
                  Locals = locals
                  IsVariadic = (match List.tryLast f.Parameters with Some(Syntax.Parameter(_, true, _, _)) -> true | _ -> false)
                  TakesPack = takesPack
                  Parameters = parameters |> List.map (fun (name, t, _) -> name, t)
                  Body = body
                  Result = result
                  IsBeingInferred = false
                  AssumedAt = None
                  HasMistakes = false }

            infos.Add(info.Id, info)
            useFunction info.Name.Pos info

            match List.tryLast parameters with
            | Some(_, _, Some value) -> info :: make (List.take (parameters.Length - 1) parameters) (FillsIn(info, value))
            | _ -> [ info ]

        match f.Body with
        | Some block -> make parameters (Written block)
        | None when (match place with InInterface _ -> true | _ -> false) -> make parameters Missing
        | None when coreFunctions.Contains f -> make parameters InRuntime
        | None when isForC -> make parameters InC
        | None -> fail f.Name.Pos $"`{f.Name.Text}` has no body"

    member private this.FunctionsNamed name : FunctionInfo list =
        functions[name] |> Seq.toList |> List.collect (this.Signatures TopLevel)

    /// Whether some `implement` block or interface gives a type a function with this name.
    member private this.HasMethod t name =
        (match methods.TryGetValue name with
         | true, list -> list |> Seq.exists (fun (block, _) -> (this.Applies block t).IsSome)
         | _ -> false)
        || (match interfacesWith.TryGetValue name with
            | true, list ->
                list
                |> Seq.exists (fun i ->
                    i.Functions |> List.exists (fun f -> f.Name.Text = name) && not (this.Matches i.Id.Id t).IsEmpty)
            | _ -> false)

    /// The type arguments for which an `implement` block belongs to a type, or `None` if there are none. Some can be
    /// missing if they do not follow from the type.
    member private this.Applies (block: ImplementBlock) t : Map<int, Type> option =
        let target, parameters, _ = this.Target block

        /// Most blocks are for another type, which is visible without a search.
        let isOther =
            match target, t with
            | NamedStruct a, NamedStruct b | NamedEnum a, NamedEnum b -> a.Id <> b.Id
            | (NamedStruct _ | NamedEnum _), _ -> true
            | _ -> parameters.IsEmpty && target <> t

        if isOther then None
        else

        this.Search (block, None, [ t ]) (fun () ->
            // Inside of the block, `t` can contain its type parameters, which mean something else there.
            let unknown =
                if this.Mentions (parameters |> List.map idOf |> set) t then parameters |> List.map (this.StandIn block) else parameters

            let target = substitute (List.zip (List.map idOf parameters) unknown |> Map.ofList) target
            let solver = solverFor Map.empty unknown
            solver.Add [ Same(target, t) ]

            /// What was found, for the type parameters of the block itself.
            let solved () =
                let found = solver.Found
                List.zip parameters unknown |> List.choose (fun (p, t) -> found.TryFind(idOf t) |> Option.map (fun t -> idOf p, t)) |> Map.ofList

            // The arguments of `List.new()` are still open. The block must leave them open too.
            let openParameters = this.OpenParameters t
            let openParameters = openParameters @ (packsIn openParameters |> List.map oneOf)

            if solver.Now target <> t then
                None
            elif not openParameters.IsEmpty then
                if solver.Found.Values |> Seq.exists (fun t -> not (List.contains t openParameters)) then None
                else solved () |> Map.filter (fun _ t -> not (List.contains t openParameters)) |> Some
            else
                solver.Solve()
                if this.MeetsRequirements solver then Some(solved ()) else None)

    /// The functions with a name that a type gets from blocks without an interface.
    member private this.BlockMethodsOf t (name: Name) : Candidate list =
        /// The methods in the same module as the type are always in scope.
        let home =
            match t with
            | NamedStruct id | NamedEnum id -> Modules.moduleOf id.Name
            | _ -> ""

        match methods.TryGetValue name.Text with
        | true, list ->
            let found =
                [ for block, f in list do
                      let owner = moduleAt block.Target.Pos

                      if owner = home || this.IsInScope name.Pos owner then
                          match this.Applies block t with
                          | Some bound ->
                              for info in this.Signatures (InBlock block) f do
                                  owner, { Info = info; Given = []; Bound = bound; Open = []; Empty = [] }
                          | None -> () ]

            let isVisible (owner, c: Candidate) = not (hiddenFunctions.Contains c.Info.Name) || this.CanUse name.Pos owner

            match List.filter isVisible found, found with
            | [], (owner, _) :: _ -> fail name.Pos $"`{name.Text}` is private to the module `{owner}`"
            | visible, _ -> List.map snd visible
        | _ -> []

    member private this.MethodsOf t (name: Name) : Candidate list = this.BlockMethodsOf t name @ this.InterfaceCandidates t name

    member private _.RequireDistinct(infos: FunctionInfo list) =
        for i, info in List.indexed infos do
            /// The names of type parameters make no difference.
            let types (f: FunctionInfo) =
                let args =
                    f.TypeParameters
                    |> List.mapi (fun i p ->
                        match p with
                        // The first pack stands for all that belong together with it.
                        | PackOf [ ExpansionOf(_, pack) ] ->
                            let first = f.TypeParameters |> List.findIndex (fun p -> match p with PackOf [ ExpansionOf(_, other) ] -> other = pack | _ -> false)
                            idOf p, packWith (-1 - i) "" (-1 - first)
                        | _ -> idOf p, Parameter(-1 - i, ""))
                    |> Map.ofList

                f.Owner |> Option.map (substitute args), f.Parameters |> List.map (snd >> substitute args)

            /// Methods that different modules add are not duplicates. If both are in scope, a call is ambiguous.
            let isElsewhere (other: FunctionInfo) =
                info.Owner.IsSome && moduleAt other.Name.Pos <> moduleAt info.Name.Pos

            if infos
               |> List.take i
               |> List.exists (fun other -> other.Name.Text = info.Name.Text && other.TakesPack = info.TakesPack && types other = types info && not (isElsewhere other)) then
                let types = parameterNames info.TakesPack (List.map snd info.Parameters)
                fail info.Name.Pos $"there are two functions `{info.Name.Text}({types})`"

    /// Checks the annotations of a declaration. `allowed` are the ones that make sense there.
    member private _.Annotations what (allowed: string list) (annotations: Annotation list) =
        for i, a in List.indexed annotations do
            let name = a.Name.Text

            if not (List.contains name [ "inline"; "noinline"; "shared"; "layout"; "align"; "link"; "only"; "test"; "setup"; "teardown"; "section" ]) then
                fail a.Name.Pos $"there is no annotation `@{name}`"

            if not (List.contains name allowed) then
                let place =
                    match name with
                    | "layout" | "align" -> "a struct"
                    | "link" -> "an `extern` block"
                    | "section" -> "a function or a global variable"
                    // `Modules` handles the ones on declarations.
                    | "only" -> "a declaration of a module"
                    | "test" | "setup" | "teardown" -> "a function of a module"
                    | _ -> "a function"

                fail a.Name.Pos $"`@{name}` is for {place}, not for {what}"

            if name <> "link" && annotations |> List.take i |> List.exists (fun other -> other.Name.Text = name) then
                fail a.Name.Pos $"`@{name}` is written twice"

            match a.Conditions with
            | e :: _ when name <> "link" -> fail e.Pos $"only `@link` can have a condition, not `@{name}`"
            | _ :: second :: _ -> fail second.Pos "an annotation has only one `if:`. Join the conditions with `&&` or `||`"
            | _ -> ()

            match a.Options with
            | (option, _) :: _ when name <> "layout" || option.Text <> "pack" ->
                fail option.Pos $"`@{name}` has no option `{option.Text}`"
            | _ :: (second, _) :: _ -> fail second.Pos "`pack` is written twice"
            | [ option, n ] when not (List.contains n [ "1"; "2"; "4"; "8"; "16" ]) ->
                fail option.Pos "`pack` must be 1, 2, 4, 8, or 16"
            | _ -> ()

            match name, a.Args with
            | ("inline" | "noinline" | "shared" | "test" | "setup" | "teardown"), [] -> ()
            | ("inline" | "noinline" | "shared" | "test" | "setup" | "teardown"), _ -> fail a.Name.Pos $"`@{name}` has no arguments"
            | "layout", [ "c" ] -> ()
            | "layout", _ -> fail a.Name.Pos "the only layout is `@layout(c)`"
            | "align", [ n ] when (match System.Int64.TryParse n with | true, n -> n > 0L && n <= 65536L && System.Int64.IsPow2 n | _ -> false) -> ()
            | "align", _ -> fail a.Name.Pos "`@align(n)` needs a power of two that is at most 65536"
            | "link", [ name ] when name <> "" -> ()
            | "link", _ -> fail a.Name.Pos "`@link(\"name\")` needs the name of a library"
            | "section", [ name ] when Regex.IsMatch(name, "^[A-Za-z0-9_.$,-]+$") -> ()
            | "section", _ -> fail a.Name.Pos "`@section(\".name\")` needs the name of a section, made of letters, digits, `_`, `-`, `.`, `$`, and `,`"
            | _ -> ()

    /// `@inline`, `@noinline`, `@shared`, and `@section`
    member private this.FunctionAnnotations (f: Function) annotations =
        this.Annotations "this declaration" [ "inline"; "noinline"; "shared"; "section" ] annotations
        let sections, annotations = annotations |> List.partition (fun a -> a.Name.Text = "section")

        for a in sections do
            if f.Body.IsNone then fail a.Name.Pos "`@section` needs a function with a body"

            for other in annotations do
                if other.Name.Text <> "noinline" then
                    fail other.Name.Pos $"a function with `@section` cannot have `@{other.Name.Text}`, because its code is in one place"

            annotatedSections <- annotatedSections.Add(f.Name, a.Args.Head)

        match annotations |> List.map _.Name.Text with
        | [] -> ()
        | [ name ] when f.Body.IsNone -> fail annotations.Head.Name.Pos $"`@{name}` needs a function with a body"
        | [ "shared" ] -> annotatedShared <- annotatedShared.Add f.Name
        | [ name ] -> annotatedInline <- annotatedInline.Add(f.Name, (name = "inline"))
        | _ -> fail annotations[1].Name.Pos "a function has only one of `@inline`, `@noinline`, and `@shared`"

    member private this.DeclareCFunction (f: Function) =
        match List.tryLast f.Parameters with
        | Some Ellipsis when f.Body.IsNone -> variadicFunctions.Add f.Name |> ignore
        | _ -> ()

        if functions.ContainsKey f.Name.Text then
            fail f.Name.Pos $"`{f.Name.Text}` is already declared, and C functions cannot be overloaded"

        functions[f.Name.Text] <- ResizeArray [ f ]
        cFunctions.Add f |> ignore

    member private _.RequireDistinctMemberTypes(names: Name list) =
        for name, group in names |> List.groupBy _.Text do
            if group.Length > 1 then fail group[1].Pos $"there are two member types `{name}`"

    member private this.DeclareName isCore (item: Item) =
        match item.Declaration with
        | FunctionItem f ->
            let tests, others = item.Annotations |> List.partition (fun a -> List.contains a.Name.Text [ "test"; "setup"; "teardown" ])
            this.Annotations "this declaration" [ "test"; "setup"; "teardown" ] tests
            this.FunctionAnnotations f others

            match tests with
            | [] -> ()
            | _ :: second :: _ -> fail second.Name.Pos "a function has only one of `@test`, `@setup`, and `@teardown`"
            | [ { Name = { Text = kind } as annotation } ] ->
                let what = if kind = "test" then "a test" else $"a function with `@{kind}`"
                if not f.TypeParams.IsEmpty then fail f.Name.Pos $"{what} has no type parameters"
                if not f.Parameters.IsEmpty then fail f.Name.Pos $"{what} has no parameters"

                if kind <> "test" && tested |> Seq.exists (fun (other, name) -> other = kind && moduleAt name.Pos = moduleAt f.Name.Pos) then
                    fail annotation.Pos $"this module already has a function with `@{kind}`"

                tested.Add(kind, f.Name)
        | Struct _ -> this.Annotations "this declaration" [ "layout"; "align" ] item.Annotations
        // `extern "C" fn f() { ... }`
        | Extern(_, [ FunctionMember([], false, ({ Body = Some _ } as f)) ]) -> this.FunctionAnnotations f item.Annotations
        | Extern _ -> this.Annotations "this declaration" [ "link" ] item.Annotations
        | Global(kind, binding, _, _) ->
            this.Annotations "this declaration" [ "section" ] item.Annotations

            match item.Annotations, binding with
            | [ a ], _ when kind = EachThread ->
                fail a.Name.Pos "a `global thread var` cannot have `@section`, because each thread has its own copy, and the system decides where it is"
            | [ a ], NameBinding name -> annotatedSections <- annotatedSections.Add(name, a.Args.Head)
            | [ a ], _ -> fail a.Name.Pos "`@section` needs a single variable, not a pattern"
            | _ -> ()
        | _ -> this.Annotations "this declaration" [] item.Annotations

        let checkTypeName (name: Name) =
            if types.ContainsKey name.Text || aliases.ContainsKey name.Text || interfaces.ContainsKey name.Text then
                fail name.Pos $"`{name.Text}` is already declared"

        let declareType (name: Name) (typeParams: TypeParam list) make =
            checkTypeName name
            this.CheckPacks true "a type" typeParams
            let parameters, _ = this.DeclareTypeParams Map.empty typeParams

            let id =
                match name.Text with
                | "Option" when isCore -> optionId
                | "Result" when isCore -> resultId
                | _ -> newId ()

            types.Add(name.Text, make { Id = id; Name = name.Text; Args = parameters })
            typePositions.Add(name.Text, name.Pos)

            for a in item.Annotations do
                match a.Name.Text, a.Args with
                | "layout", _ ->
                    cStructs.Add id |> ignore

                    for option, n in a.Options do
                        if not typeParams.IsEmpty then fail option.Pos "a packed struct has no type parameters"
                        layouts.Packs[id] <- int64 n
                | "align", [ n ] -> layouts.Alignments[id] <- int64 n
                | _ -> ()

            id

        match item.Declaration with
        | Struct(name, typeParams, fields, isOwned) ->
            let id = declareType name typeParams (fun id -> StructDeclaration(id, typeParams, fields))
            if isOwned then layouts.Owned.Add id |> ignore
        | Enum(name, typeParams, numbers, variants) ->
            let id = declareType name typeParams (fun id -> EnumDeclaration(id, typeParams, variants))
            numbers |> Option.iter (fun t -> numberTypes[id] <- t)
        | Bits(name, integer, fields) ->
            if fields.IsEmpty then fail name.Pos "a `bits` type needs at least one field"
            let list, positions = List.unzip fields
            let id = declareType name [] (fun id -> StructDeclaration(id, [], list))
            layouts.DeclareBits id
            bitsDeclarations[id] <- (integer, positions)
            // C sees the integer.
            cStructs.Add id |> ignore
        | Global(kind, binding, t, start) ->
            let declare (name: Name) kind whole binding =
                if globals.ContainsKey name.Text then fail name.Pos $"`{name.Text}` is already declared"

                let info =
                    { Name = name
                      Whole = whole
                      Binding = binding
                      Parts = Map.empty
                      Kind = kind
                      Annotation = t
                      Start = start
                      Result = None
                      IsBeingInferred = false }

                globals.Add(name.Text, info)
                info

            match binding with
            | NameBinding name -> declare name kind None None |> ignore
            | _ ->
                let names = boundNames binding
                // A program cannot use this name. The spaces make it different from the names of similar patterns.
                let shown = names |> List.map (fun n -> Modules.shortName n.Text) |> String.concat ", "
                let mutable text = $"({shown})"
                while globals.ContainsKey text do text <- text + " "
                let whole = declare { Text = text; Pos = start.Pos } Fixed None (Some binding)
                for name in names do declare name kind (Some whole) None |> ignore
        | FunctionItem f ->
            if not (functions.ContainsKey f.Name.Text) then functions[f.Name.Text] <- ResizeArray()
            functions[f.Name.Text].Add f
            if item.IsPrivate then hiddenFunctions.Add f.Name |> ignore
            if isCore then coreFunctions.Add f |> ignore
        | Implement(typeParams, None, target, Members members) ->
            let block = { TypeParams = typeParams; Target = target; Known = None; Declared = None }

            for m in members do
                match m with
                | FunctionMember(annotations, isPrivate, f) ->
                    this.FunctionAnnotations f annotations
                    if isPrivate then hiddenFunctions.Add f.Name |> ignore
                    if not (methods.ContainsKey f.Name.Text) then methods[f.Name.Text] <- ResizeArray()
                    methods[f.Name.Text].Add((block, f))
                | TypeMember(name, _, _, _) -> fail name.Pos "a member type is only allowed in the implementation of an interface"
        // These are declared after every name is known.
        | Implement(_, Some _, _, body) ->
            match body with
            | Members members ->
                for m in members do
                    match m with
                    | FunctionMember(_, true, f) -> fail f.Name.Pos "a function of an interface cannot be `private`, because the interface declares who can call it"
                    | FunctionMember(annotations, _, f) -> this.FunctionAnnotations f annotations
                    | TypeMember(name, _, _, _) ->
                        statedMembers.Add((item.Pos, name))
                        symbols.Use name.Pos (symbol MemberTypeSymbol name)

                members |> List.choose (function TypeMember(name, _, _, _) -> Some name | _ -> None) |> this.RequireDistinctMemberTypes
            | _ -> ()
        | Import _ | Module _ -> failwith "`Modules` replaces these"
        | TypeAlias(name, typeParams, t) ->
            checkTypeName name
            this.CheckPacks true "a type" typeParams
            let parameters, _ = this.DeclareTypeParams Map.empty typeParams
            aliases.Add(name.Text, (typeParams, parameters, t))
        | Interface(name, typeParams, requires, members) ->
            checkTypeName name
            this.CheckPacks false "an interface" typeParams
            let self = Parameter(newId (), "Self")
            let parameters, names = withTypeNames Map.empty (Some self) (fun () -> this.DeclareTypeParams Map.empty typeParams)
            let id = { Id = newId (); Name = name.Text; Args = parameters }
            requirements.Add(idOf self, lazy [ { Interface = id; Members = [] } ])

            let i =
                { Id = id
                  Name = name
                  Self = self
                  TypeNames = names
                  Requires = requires
                  Members =
                    members
                    |> List.choose (function
                        | TypeMember(name, typeParams, required, t) ->
                            if t.IsSome then fail name.Pos "an interface only names a member type. Each implementation states which type it is"
                            symbols.Use name.Pos (symbol MemberTypeSymbol name)
                            this.CheckPacks false "a member type" typeParams
                            let own, names = withTypeNames names (Some self) (fun () -> this.DeclareTypeParams names typeParams)
                            Some({ Name = name; TypeParameters = own; TypeNames = names; Requires = required }: MemberDeclaration)
                        | _ -> None)
                  Functions = members |> List.choose (function FunctionMember(_, _, f) -> Some f | _ -> None) }

            for m in members do
                match m with
                | FunctionMember(_, true, f) -> fail f.Name.Pos "a function of an interface cannot be `private`"
                | FunctionMember(annotations, _, f) -> this.FunctionAnnotations f annotations
                | _ -> ()

            this.RequireDistinctMemberTypes (i.Members |> List.map _.Name)

            interfaces.Add(name.Text, i)
            interfacesById.Add(id.Id, i)
            implementations.Add(id.Id, ResizeArray())

            for name in (i.Members |> List.map _.Name.Text) @ (i.Functions |> List.map _.Name.Text) |> List.distinct do
                if not (interfacesWith.ContainsKey name) then interfacesWith[name] <- ResizeArray()
                interfacesWith[name].Add i
        | Implement(_, None, _, _) -> unsupported item.Pos "this `implement` block"
        | ExternUnion(name, fields) ->
            if fields.IsEmpty then fail name.Pos "a union needs at least one field"

            for f in fields do
                if f.Default.IsSome then fail f.Name.Pos "a field of a union has no default value, because only one field has a value"
                if f.IsEmbedded then fail f.Name.Pos "`embed` is only allowed in a struct"

            let id = declareType name [] (fun id -> StructDeclaration(id, [], fields))
            cStructs.Add id |> ignore
            layouts.Unions.Add id |> ignore
        | Extern(abi, _) when abi <> "C" -> fail item.Pos $"the only language after `extern` is \"C\", but this is \"{abi}\""
        | Extern(_, members) ->
            let block = newId ()
            for a in item.Annotations do
                if a.Name.Text = "link" then links.Add(block, a)

            for m in members do
                match m with
                | FunctionMember(annotations, isPrivate, f) ->
                    if not (List.isEmpty annotations) then fail annotations.Head.Name.Pos "a function in an `extern` block has no annotations"
                    if isPrivate || item.IsPrivate then hiddenFunctions.Add f.Name |> ignore
                    if f.Body.IsSome && members.Length > 1 then
                        fail f.Name.Pos "a function in an `extern` block has no body. Write `extern \"C\" fn` before a function that C can call"
                    this.DeclareCFunction f
                    blockOf[f.Name] <- block
                | TypeMember(name, _, _, _) -> fail name.Pos "an `extern` block contains only functions"
        | ElidedItem -> fail item.Pos "`...` is only allowed in documentation"

    /// Finds the contents of a type that is needed before its turn.
    member private this.LoadLayout id =
        types.Values
        |> Seq.find (function
            | StructDeclaration(t, _, _) | EnumDeclaration(t, _, _) -> t.Id = id)
        |> this.Layout

    /// Finds the types of the fields of a declared type.
    member private this.Layout declared =
        let id, pos =
            match declared with
            | StructDeclaration(id, _, _) | EnumDeclaration(id, _, _) -> id, typePositions.GetValueOrDefault id.Name

        if not (layouts.IsKnown id.Id) then
            if not (unfinishedLayouts.Add id.Id) then fail pos $"the contents of `{id.Name}` depend on themselves"

            try
                withTypeNames (this.TypeNamesOf id) None (fun () -> this.MakeLayout declared)
            finally
                unfinishedLayouts.Remove id.Id |> ignore

    member private this.MakeLayout declared =
        let parameters (id: TypeId) = id.Args |> List.map idOf

        let fields owner index (fields: Field list) =
            for name, group in fields |> List.map _.Name |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"there are two fields `{name}`"

            fieldDefaults[(owner, index)] <- fields |> List.map _.Default
            fields |> List.iteri (fun i f -> if f.IsPrivate then privateFields.Add((owner, i)) |> ignore)
            fields
            |> List.map (fun f ->
                let t = this.Resolve f.Type
                symbols.Use f.Name.Pos { symbol FieldSymbol f.Name with Type = describe t }
                { Name = f.Name.Text; Type = t }: FieldLayout)

        match declared with
        | StructDeclaration(id, _, list) ->
            let layout = fields id.Id 0 list

            for f, field in List.zip list layout do
                if layouts.Unions.Contains id.Id then
                    this.RefuseOwned f.Type.Pos "a union" field.Type
                elif isOwned field.Type && not (layouts.Owned.Contains id.Id) then
                    fail f.Type.Pos $"{typeName (withoutConst field.Type)} is owned, so `{id.Name}` must be declared with `owned struct` to hold it"

            embedded[id.Id] <- list |> List.indexed |> List.filter (fun (_, f) -> f.IsEmbedded) |> List.map fst

            for i in embedded[id.Id] do
                match withoutConst layout[i].Type with
                | NamedStruct inner when not (layouts.IsBits inner.Id) -> ()
                | t -> fail list[i].Name.Pos $"only a struct can be embedded, but this is {typeName t}"

            if layouts.IsBits id.Id then this.MakeBits id list layout
            layouts.SetStruct(id.Id, parameters id, layout)
        | EnumDeclaration(id, _, variants) ->
            for name, group in variants |> List.map _.Name |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"there are two variants `{name}`"

            for v in variants do
                symbols.Use v.Name.Pos { symbol VariantSymbol v.Name with Type = describe (NamedEnum id) }

                match v.Payload with
                | StructPayload list ->
                    for f in list do
                        if f.IsEmbedded then fail f.Name.Pos "`embed` is only allowed in a struct"
                        if f.IsPrivate then fail f.Name.Pos "the contents of a variant cannot be `private`"
                | _ -> ()

            this.MakeNumbers id variants

            layouts.SetEnum(
                id.Id,
                parameters id,
                variants
                |> List.mapi (fun i v ->
                    let contents, hasNames =
                        match v.Payload with
                        | NoPayload -> [], false
                        | StructPayload list -> fields id.Id i list, true
                        | TuplePayload types ->
                            types |> List.mapi (fun i t -> { Name = string i; Type = this.Resolve t }: FieldLayout), false

                    for f in contents do this.RefuseOwned v.Name.Pos "a variant" f.Type
                    { Name = v.Name.Text; Fields = contents; HasNames = hasNames })
            )

    /// Finds the numbers of the variants of an enum, if it declares them.
    member private this.MakeNumbers (id: TypeId) (variants: EnumVariant list) =
        match numberTypes.TryGetValue id.Id with
        | true, written ->
            let t =
                match this.Resolve written with
                | IntegerType t -> t
                | t -> fail written.Pos $"the numbers of an enum need an integer type, but this is {typeName t}"

            if not id.Args.IsEmpty then fail written.Pos "an enum with numbers has no type parameters"
            let values = Dictionary<bigint, string>()

            let next (before: bigint) (v: EnumVariant) =
                if v.Payload <> NoPayload then
                    fail v.Name.Pos $"`{v.Name.Text}` cannot carry a value, because the variants of `{id.Name}` are numbers"

                let pos, n =
                    match v.Number with
                    | Some e -> e.Pos, this.KnownNumber "number" t e
                    | None -> v.Name.Pos, before + 1I

                if n > maxValue t then fail pos $"the number of `{v.Name.Text}` would be {n}, which does not fit in {intName t}"

                match values.TryGetValue n with
                | true, other -> fail pos $"`{other}` already has the number {n}"
                | _ -> values[n] <- v.Name.Text

                n

            layouts.SetNumbers(id.Id, t, variants |> List.scan next -1I |> List.tail)
        | _ ->
            match variants |> List.tryPick _.Number with
            | Some e -> fail e.Pos $"the numbers of variants need a type, as in `enum {id.Name}: u8`"
            | None -> ()

    /// Finds the integer of a `bits` type and the positions of its fields.
    member private this.MakeBits (id: TypeId) (list: Field list) (layout: FieldLayout list) =
        let written, positions = bitsDeclarations[id.Id]

        let integer =
            match this.Resolve written with
            | IntegerType(U8 | U16 | U32 | U64 as t) -> t
            | t -> fail written.Pos $"a `bits` type needs u8, u16, u32, or u64, but this is {typeName t}"

        /// The first and the last bit of a position.
        let ends (e: Expr) =
            let value = this.Outside(fun () -> withTypeNames Map.empty None (fun () -> this.Infer (emptyScope ()) None e))

            match value.Type with
            | IntegerType _ ->
                let n = this.NumberIn "position" e value
                n, n
            | NamedStruct { Name = "Range"; Args = [ t ] } ->
                let part i = typed (Part(value, i)) t e.Pos
                let first, last = this.NumberIn "position" e (part 0), this.NumberIn "position" e (part 1)
                let isInclusive = typed (Part(value, 2)) BoolType e.Pos

                match evaluator.Value.Condition(instances.Expr isInclusive) with
                | Ok true -> first, last
                | _ -> first, last - 1I
            | NeverType -> raise AlreadyReported
            | t -> fail e.Pos $"a position is an integer or a range of integers, but this is {typeName t}"

        let taken = Dictionary<bigint, string>()

        let position (f: Field) (field: FieldLayout) (e: Expr) =
            let first, last = ends e
            if last < first then fail e.Pos "this range contains no bits"

            match [ first; last ] |> List.tryFind (fun bit -> bit < 0I || bit >= bigint (bits integer)) with
            | Some bit -> fail e.Pos $"{intName integer} has the bits 0 to {bits integer - 1}, but not {bit}"
            | None -> ()

            for bit in first..last do
                match taken.TryGetValue bit with
                | true, other -> fail e.Pos $"bit {bit} already belongs to `{other}`"
                | _ -> taken[bit] <- f.Name.Text

            let count = int (last - first) + 1
            this.CheckBitsField f (withoutConst field.Type) count
            int first, count

        layouts.SetBits(id.Id, { Integer = integer; Positions = List.map3 position list layout positions })

    /// Reports a field of a `bits` type whose type does not fit its number of bits.
    member private _.CheckBitsField (f: Field) t count =
        let have = quantity count "bit"
        let name = $"`{f.Name.Text}`"

        let checkInteger t =
            if count > bits t then fail f.Type.Pos $"{intName t} has only {bits t} bits, but {name} has {count}"
            if isSigned t && count < 2 then fail f.Type.Pos $"a signed field needs at least 2 bits, but {name} has 1"

        match t, layouts.Numbers t, layouts.Bits t with
        | BoolType, _, _ -> if count <> 1 then fail f.Type.Pos $"a bool has exactly 1 bit, but {name} has {count}"
        | IntegerType t, _, _ -> checkInteger t
        | NamedEnum id, Some(number, values), _ ->
            checkInteger number
            let low, high = numbersIn (isSigned number) count
            let advice = $"Use {intName number} for the field, and cast it to {typeName t}"

            match List.zip (layouts.Enum id) values |> List.tryFind (fun (_, n) -> n < low || n > high) with
            | Some(v, n) -> fail f.Type.Pos $"{name} has {have}, which cannot hold the number {n} of `{id.Name}.{v.Name}`. {advice}"
            | None -> ()

            if bigint values.Length <> high - low + 1I then
                let known = HashSet values
                let missing = Seq.initInfinite (fun i -> low + bigint i) |> Seq.find (known.Contains >> not)
                fail f.Type.Pos $"{name} can hold the number {missing}, but {typeName t} has no variant with this number. {advice}"
        | NamedEnum _, None, _ when (match t with Optional _ | Outcome _ -> false | _ -> true) ->
            fail f.Type.Pos $"{typeName t} has no numbers. Declare them with a type, as in `enum {typeName t}: u8`"
        | _, _, Some inner ->
            let needed = inner.Positions |> List.map (fun (first, count) -> first + count) |> List.max

            if count > bits inner.Integer then
                fail f.Type.Pos $"{typeName t} has only {bits inner.Integer} bits, but {name} has {count}"

            if count < needed then
                fail f.Type.Pos $"""{typeName t} needs {quantity needed "bit"}, but {name} has {count}"""
        | _ ->
            fail f.Type.Pos $"a field of a `bits` type is a bool, an integer, an enum with numbers, or another `bits` type, but this is {typeName t}"

    /// The fields of embedded structs must not have the same name as another field.
    member private _.CheckEmbedding(id: TypeId) =
        let rec names (id: TypeId) : string list =
            layouts.Struct id
            |> List.indexed
            |> List.collect (fun (i, f) ->
                match withoutConst f.Type with
                | NamedStruct inner when List.contains i embedded[id.Id] -> f.Name :: names inner
                | _ -> [ f.Name ])

        for name, group in names id |> List.countBy (fun name -> name) do
            if group > 1 then
                fail typePositions[id.Name] $"`{id.Name}` has two fields `{name}`, because an embedded struct has one too"

    /// A type that contains itself would have no end.
    member private _.CheckSize(name: string, pos) =
        let id, t =
            match types[name] with
            | StructDeclaration(id, _, _) -> id, NamedStruct id
            | EnumDeclaration(id, _, _) -> id, NamedEnum id

        match findEndless layouts (Some id.Id) t with
        | Some(ContainsItself _) -> fail pos $"`{name}` contains itself, so it would have no fixed size. Store a pointer to it instead"
        // The place that uses the types reports this.
        | Some(HasTooManyTypes | HasNoMeaning _) | None -> ()

    /// Default values are checked even if nothing uses them.
    member private this.CheckDefaults declared =
        let check names owner index (layout: FieldLayout list) =
            for f, value in List.zip layout fieldDefaults[(owner, index)] do
                match value with
                | Some value ->
                    let value = withTypeNames names None (fun () -> this.Expect (emptyScope ()) f.Type value)
                    this.KeepConstants value
                    checkedDefaults.Add value
                | None -> ()

        match declared with
        | StructDeclaration(id, _, _) -> check (this.TypeNamesOf id) id.Id 0 (layouts.Struct id)
        | EnumDeclaration(id, _, _) ->
            (layouts.Enum id) |> List.iteri (fun i v -> if v.HasNames then check (this.TypeNamesOf id) id.Id i v.Fields)

    // --- References ---

    /// Where the functions are declared that a call of a function of an interface can run.
    member private this.ReachOf (id: int) (typeArgs: Type list) : Reach =
        let info = infos[id]

        match interfaceOf.TryGetValue id, info.Body with
        // The function without the last arguments calls the whole one.
        | _, FillsIn(whole, _) -> this.ReachOf whole.Id typeArgs
        | (false, _), _ -> Some [ info.Name.Pos ]
        | (true, i), _ ->
            let self = withoutConst typeArgs.Head

            match self with
            | Parameter _ | MemberOf _ | DynOf _ -> None
            | _ ->
                match this.Find { i.Id with Args = typeArgs.Tail |> List.take i.Id.Args.Length } self |> this.MostSpecific with
                | [ { Reason = Declared(implementation, blockArgs) } ] ->
                    match implementation.Body with
                    | Automatic -> Some []
                    | Via field ->
                        let _, inner = this.FieldOf implementation field
                        this.ReachOf id (substitute blockArgs inner :: typeArgs.Tail)
                    | Members _ ->
                        match (this.FunctionsOf implementation).TryFind id with
                        | Some f -> Some [ f.Name.Pos ]
                        | None -> Some [ info.Name.Pos ]
                | [ { Reason = IsBuiltIn } ] ->
                    // The implementation for `?T` or `[3]T` uses the one of `T`.
                    let parts =
                        match self with
                        | TupleOf types | JoinOf types -> types
                        | ArrayOf(t, _) | SliceOf(t, _) -> [ t ]
                        | NamedStruct id | NamedEnum id -> id.Args
                        | _ -> []
                        |> List.filter (fun t -> i.Name.Text <> "Free" || this.FreeingOf t = IsFreed)

                    (Some [], parts)
                    ||> List.fold (fun found t ->
                        match found, (try this.ReachOf id (t :: typeArgs.Tail) with Failed _ | AlreadyReported -> Some []) with
                        | Some a, Some b -> Some(a @ b)
                        | _ -> None)
                | [ { Reason = IsFormatted _ } ] -> Some []
                | _ -> None

    /// Tells the recorder what only the search for references needs, after the program was checked.
    member this.RecordUses() =
        let attempt action =
            try action ()
            // After a mistake, something that this needs can be missing.
            with _ -> ()

        let reach id typeArgs = (try this.ReachOf id typeArgs with _ -> None)

        for entry in functions do
            symbols.Overloads[entry.Key] <- [ for f in entry.Value do f.Name.Pos ]

        for entry in interfaceCalls do
            let id, typeArgs = entry.Value
            symbols.Reaches[entry.Key] <- reach id typeArgs

        let hidden pos isBefore (id, typeArgs) =
            symbols.HiddenUses.Add { Pos = pos; IsBefore = isBefore; Symbol = functionSymbol infos[id]; Reach = reach id typeArgs }

        for entry in hiddenCalls do
            let isBefore, called = entry.Value
            called |> List.iter (hidden (fst entry.Key) isBefore)

        for implementation in Seq.toList (Seq.collect id implementations.Values) do
            attempt (fun () ->
                let bound = this.BoundOf implementation
                let i = interfacesById[bound.Interface.Id]

                match implementation.Body with
                | Members members ->
                    for m in members do
                        match m with
                        | TypeMember(name, _, _, _) ->
                            i.Members
                            |> List.tryFind (fun m -> m.Name.Text = name.Text)
                            |> Option.iter (fun m -> symbols.Families.Add((name.Pos, m.Name.Pos)))
                        | _ -> ()

                    for entry in this.FunctionsOf implementation do
                        symbols.Families.Add((entry.Value.Name.Pos, infos[entry.Key].Name.Pos))
                | Automatic ->
                    // The compiler writes functions that use the ones of the fields.
                    let types =
                        match this.Target implementation.Block with
                        // Only `Display` uses the fields of a `bits` type.
                        | NamedStruct id, _, _ when layouts.IsBits id.Id && i.Name.Text <> "Display" -> []
                        | NamedStruct id, _, _ -> layouts.Struct id |> List.map _.Type
                        | NamedEnum id, _, _ -> layouts.Enum id |> List.collect (fun v -> v.Fields |> List.map _.Type)
                        | _ -> []
                        |> List.filter (fun t -> i.Name.Text <> "Free" || this.FreeingOf t = IsFreed)

                    for f in i.Functions |> List.filter _.Body.IsNone do
                        for info in this.InterfaceFunctions i f.Name.Text |> List.truncate 1 do
                            for t in types |> List.map withoutConst |> List.distinct do
                                hidden implementation.Interface.Pos false (info.Id, [ t ])
                | Via _ -> ())

    /// The function that an interface provides, if the type uses it, with the type arguments that it gets.
    member private this.Provided id (typeArgs: Type list) : (Type list * TypedFunction) option =
        let info, i = infos[id], interfaceOf[id]
        let provided () = if info.Body.IsMissing then None else this.CheckedFunction id |> Option.map (fun f -> typeArgs, f)

        match this.Find { i.Id with Args = typeArgs.Tail |> List.take i.Id.Args.Length } typeArgs.Head |> this.MostSpecific with
        | [ { Reason = Declared(implementation, blockArgs) } ] ->
            match implementation.Body with
            | Members _ when (this.FunctionsOf implementation).ContainsKey id -> None
            | Members _ -> provided ()
            | Automatic -> None
            | Via field -> this.Provided id (substitute blockArgs (snd (this.FieldOf implementation field)) :: typeArgs.Tail)
        | [ { Reason = IsBuiltIn } ] when info.OwnTypeParameters > 0 -> provided ()
        | _ -> None

    /// Checks that every owned value ends exactly once.
    member private this.CheckOwnership globals =
        let rules: Ownership.Program =
            { Layouts = layouts
              Substitute = substitute
              IsHidden = fun id -> not (localSymbols.ContainsKey id)
              PositionOf = fun id -> match localSymbols.TryGetValue id with | true, symbol -> Some symbol.Pos | _ -> None
              TakenApart = fun id -> match takenApart.TryGetValue id with | true, places -> places | _ -> []
              IsInterfaceFunction = interfaceOf.ContainsKey
              AcceptsOwned = fun id i -> maybeOwned.Contains(idOf infos[id].TypeParameters[i])
              NameOf = fun id -> Modules.shortName infos[id].Name.Text
              TableFunctions = fun t bound -> this.TableFunctions t bound |> List.map (fun (owner, info) -> info.Id, t :: owner.Args)
              Provided = this.Provided
              Closure =
                fun id ->
                    match callables.TryGetValue id with
                    | true, c when not (infos.ContainsKey c.Function) -> checkedFunctions[c.Function]
                    | _ -> None }

        let functions = checkedFunctions.Values |> Seq.choose (fun f -> f) |> Seq.toList
        Ownership.check rules functions globals (fun pos message -> report (Failed { Pos = pos; Message = message }))

    member this.Run() : Result<TypedProgram, Diagnostic list> =
        /// Reports the mistakes of each item, and goes on with the next one.
        let forEach (items: 'a seq) action =
            for item in items do
                try
                    action item
                with
                | Failed _ | AlreadyReported as mistake -> report mistake
                // After a mistake, something that this needs can be missing.
                | _ when symbols.GoesOn && errors.Count > 0 -> ()

        /// The mistakes to report, if the checker goes on after them.
        let mutable reported: (Diagnostic list * Diagnostic list) option = None
        /// Whether something contains itself, so that the checker could go on forever.
        let mutable hasCircle = false

        /// Whether the next step can start.
        let isClean () =
            if errors.Count > 0 && reported.IsNone then reported <- Some(Seq.toList errors, Seq.toList warnings)
            errors.Count = 0 || symbols.GoesOn && not hasCircle

        let forEachWithoutCircle items action =
            let before = errors.Count
            forEach items action
            hasCircle <- hasCircle || errors.Count > before

        /// Checks the types that are waiting. Checking one can add others.
        let measure () =
            while unmeasured.Count > 0 do
                forEachWithoutCircle [ unmeasured.Dequeue() ] (fun (pos, t) -> this.RequireEnd pos t)

        /// These are reported together with the ones in signatures, so that they do not hide them.
        let aliasMistakes = ResizeArray<exn>()
        let mainName = defaultArg program.Main ""
        let failed () =
            match reported with
            | Some(mistakes, earlierWarnings) when symbols.GoesOn ->
                warnings.Clear()
                warnings.AddRange earlierWarnings
                Error(mistakes |> List.sortBy _.Pos)
            | _ -> Error(errors |> Seq.sortBy _.Pos |> Seq.toList)

        // Each step needs the results of the ones before it, for every declaration of the file.
        forEach coreItems (this.DeclareName true)
        forEach program.Items (this.DeclareName false)
        let items = coreItems @ program.Items

        forEach items (fun item ->
            match item.Declaration with
            | Implement(typeParams, Some written, target, body) ->
                let implementation =
                    { Block = { TypeParams = typeParams; Target = target; Known = None; Declared = None }
                      Interface = written
                      Body = body
                      Bound = None
                      Functions = None }

                match written.Kind with
                | PathType [ { Part = name } ] when interfaces.ContainsKey name.Text ->
                    let i = interfaces[name.Text]
                    implementations[i.Id.Id].Add implementation

                    for stated in this.StatedMemberTypes implementation do
                        match i.Members |> List.tryFind (fun m -> m.Name.Text = stated.Name.Text) with
                        | Some declared when declared.TypeParameters.Length <> stated.TypeParams.Length ->
                            let count = quantity declared.TypeParameters.Length "type parameter"
                            fail stated.Name.Pos $"`{stated.Name.Text}` has {count} in `{i.Name.Text}`, but {stated.TypeParams.Length} here"
                        | _ -> ()
                // This reports what is wrong.
                | FunctionType _ -> fail written.Pos "only functions and closures implement a function type"
                | _ -> this.ResolveBound written |> ignore
            | _ -> ())

        if isClean () then forEach types.Values this.Layout

        if isClean () then
            let named =
                items
                |> List.choose (fun item ->
                    match item.Declaration with
                    | Struct(name, _, _, _) | Enum(name, _, _, _) -> Some(name.Text, name.Pos)
                    | _ -> None)

            forEachWithoutCircle named this.CheckSize
            if isClean () then measure ()

            if isClean () then
                forEach types.Values (function
                    | StructDeclaration(id, _, _) -> this.CheckEmbedding id
                    | EnumDeclaration _ -> ())

        if isClean () then
            forEach items (fun item ->
                let check name (fields: Field list) =
                    match types.TryGetValue name with
                    | true, StructDeclaration(id, _, _) when cStructs.Contains id.Id ->
                        for f, layout in List.zip fields (layouts.Struct id) do
                            let rec element t = (match withoutConst t with ArrayOf(t, _) -> element t | t -> t)
                            this.CheckForC f.Name.Pos (element layout.Type)
                            this.CheckPacked id f layout.Type
                    | _ -> ()

                match item.Declaration with
                | Struct(name, _, fields, _) | ExternUnion(name, fields) -> check name.Text fields
                | _ -> ())

        if isClean () then
            let all = [ for list in implementations.Values do yield! list ]

            // Looking for an implementation can declare the type parameters of others.
            let mutable checkedCount = 0

            while checkedCount < requirements.Count do
                let next = requirements.Values |> Seq.skip checkedCount |> Seq.toList
                checkedCount <- requirements.Count
                forEach next (fun bounds -> bounds.Value |> ignore)


            for i in interfaces.Values do
                forEach i.Requires this.CheckRequired
                forEachWithoutCircle [ i ] this.CheckCircle

            for i in interfaces.Values do
                forEach i.Members (fun m ->
                    this.RequiredOf(MemberOf(i.Self, i.Id, m.Name.Text, m.TypeParameters)) |> ignore

                    let isItself t = (match t with MemberOf(t, id, name, _) -> t = i.Self && id.Id = i.Id.Id && name = m.Name.Text | _ -> false)

                    for p in m.TypeParameters do
                        if this.StatedFor p |> List.collect typesIn |> List.exists (containsType isItself) then
                            fail m.Name.Pos $"what `{typeName p}` requires cannot mention `{m.Name.Text}`, because `{typeName p}` belongs to it")

                forEach [ i ] (fun i -> i.Functions |> List.collect (this.Signatures(InInterface i)) |> this.RequireDistinct)

            forEach all (fun implementation -> this.BoundOf implementation |> ignore)
            knowsImplementations <- true
            if isClean () then
                forEach aliases (fun entry ->
                    let _, parameters, meaning = entry.Value
                    aliasParameters <- parameters |> List.collect (fun p -> [ idOf p; idOf (oneOf p) ]) |> set

                    try
                        try
                            this.NamedType meaning.Pos entry.Key parameters |> ignore
                        with Failed _ | AlreadyReported as mistake ->
                            aliasMistakes.Add mistake
                    finally
                        aliasParameters <- Set.empty)

            if isClean () && aliasMistakes.Count = 0 then forEach uses this.CheckUse
            if isClean () then forEach all this.CheckImplementation
            if isClean () then measure ()

        if isClean () then
            forEach items (fun item ->
                match item.Declaration with
                | FunctionItem f ->
                    if types.ContainsKey f.Name.Text || aliases.ContainsKey f.Name.Text || globals.ContainsKey f.Name.Text || interfaces.ContainsKey f.Name.Text then
                        fail f.Name.Pos $"`{f.Name.Text}` is already declared"

                | Global(_, binding, _, _) ->
                    for name in boundNames binding do
                        if types.ContainsKey name.Text || interfaces.ContainsKey name.Text then
                            fail name.Pos $"`{name.Text}` is already declared"
                | _ -> ())

            forEach functions.Keys (fun name -> this.FunctionsNamed name |> this.RequireDistinct)

            forEach methods (fun entry ->
                for block, _ in entry.Value do
                    this.CheckBlock block
                    let t, _, _ = this.Target block

                    match t with
                    | NamedEnum id when (layouts.Enum id) |> List.exists (fun v -> v.Name = entry.Key) ->
                        fail (snd entry.Value[0]).Name.Pos $"`{id.Name}` already has a variant `{entry.Key}`"
                    | _ -> ()

                entry.Value |> Seq.toList |> List.collect (fun (block, f) -> this.Signatures (InBlock block) f) |> this.RequireDistinct)

        forEach aliasMistakes raise

        if isClean () then
            match functions.TryGetValue mainName with
            | false, _ when program.IsLibrary -> ()
            | true, mains when mains.Count = 1 && mains[0].Parameters.IsEmpty && mains[0].TypeParams.IsEmpty -> ()
            | true, mains -> report (Failed { Pos = mains[0].Name.Pos; Message = "a program has one `main`, which takes no parameters" })
            | _ -> report (Failed { Pos = 0; Message = "the program has no function `main`" })

        if not (isClean ()) then
            failed ()
        else
            forEach types.Values this.CheckDefaults
            let globals = globals.Values |> Seq.toList |> List.map (fun g -> this.Global g.Name.Pos g)
            let libraries = ResizeArray<int * string>()
            forEach links (fun (block, a) -> if this.IsActive a then libraries.Add(block, a.Args.Head))
            let mutable unchecked = Seq.toList infos.Keys

            // A body can contain functions of its own.
            while not unchecked.IsEmpty do
                let count = infos.Count
                forEach unchecked (this.CheckedFunction >> ignore)
                unchecked <- infos.Keys |> Seq.skip count |> Seq.toList

            let forC () =
                [ for f in cFunctions do
                      if f.Body.IsSome then (this.FunctionsNamed f.Name.Text |> List.find (fun info -> info.Body.IsWritten)).Id ]

            /// A call of `main` or of a test, whose value is the exit code or `()`.
            let startOf (f: FunctionInfo) what =
                let pos = f.Name.Pos
                let run = typed (CallFunction(f.Id, [], [])) (defaultArg f.Result NeverType) pos

                match f.Result with
                | Some(Outcome((UnitType | NeverType) as t, error)) ->
                    if not (isBuiltIn "Display" error) then
                        report (Failed { Pos = pos; Message = $"{what} can fail with {typeName error}, which does not implement `Display`" })

                    let finish = (this.FunctionsNamed "core_finish").Head
                    typed (CallFunction(finish.Id, [ t; error ], [ run ])) i32Type pos
                | Some(UnitType | NeverType) | None -> run
                | Some t ->
                    report (Failed { Pos = pos; Message = $"{what} returns {typeName t}, but it must return nothing or a Result<(), E>" })
                    run

            // Every program checks its tests, also if it does not run them.
            let tests =
                [ if reported.IsNone then
                      for kind, name in tested do
                          match this.FunctionsNamed name.Text |> List.tryFind (fun f -> f.Name.Pos = name.Pos) with
                          | Some f -> kind, name, startOf f (if kind = "test" then $"the test `{f.Name.Text}`" else $"`{f.Name.Text}`")
                          | None -> () ]

            let framesOf (test: Name) =
                [ for path in List.rev (program.Scopes.Around(moduleAt test.Pos)) do
                      let find wanted =
                          tests |> List.tryPick (fun (kind, name, run) ->
                              if kind = wanted && moduleAt name.Pos = path then Some(Modules.testName name.Text, run) else None)

                      match find "setup", find "teardown" with
                      | None, None -> ()
                      | setup, teardown -> { Setup = setup; Teardown = teardown } ]

            let testsToRun =
                program.Tests |> Option.map (fun wanted ->
                    [ for kind, name, run in tests do
                          if kind = "test" && List.contains name wanted then
                              { Name = Modules.testName name.Text; Frames = framesOf name; Run = run } ])

            // The others can need them, so their mistakes are found first.
            let globals = this.UsedConstants globals @ globals
            if errors.Count = 0 && layouts.Owned.Count > 0 then this.CheckOwnership globals

            let finish start =
                if errors.Count > 0 then
                    failed ()
                else
                    try
                        instances.Program(globals, layouts, forC (), List.ofSeq libraries, this.Avoidable, start, testsToRun) |> Result.mapError List.singleton
                    with Failed d ->
                        Error [ d ]

            match functions.TryGetValue mainName with
            // The declarations have mistakes, and only the symbols were still missing.
            | _ when reported.IsSome -> failed ()
            | _ when program.Tests.IsSome -> finish (unitAt 0)
            | false, _ when program.IsLibrary -> finish (unitAt 0)
            | false, _ -> failed ()
            | _ ->

            finish (startOf (this.FunctionsNamed mainName).Head "`main`")

/// `coreItems` are the declarations of `core.cat`. `lineOf` describes the line of the second position, for a message about the
/// first one. `warnings` receives what is not a mistake, but might not be what the programmer means.
let check (options: Options) lineOf warnings (coreItems: Item list) (program: Modules.Program) : Result<TypedProgram, Diagnostic list> =
    let checker = Checker(coreItems, program, options, lineOf, warnings)

    try
        checker.Run()
    finally
        if program.Symbols.FindsUses then checker.RecordUses()
