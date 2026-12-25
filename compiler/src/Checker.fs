/// Finds the type of everything, and reports programs that break a rule.
///
/// The parser accepts the whole language. This stage reports a feature that it does not support yet with `unsupported`.
module CatLang.Checker

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed
open CatLang.Evaluate
open CatLang.Instances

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
let private stdFunctions = set [ "print"; "print_part"; "print_error" ]

// --- Rules for types ---

/// Whether every value of an integer type is also a value of the other one. `usize` has at least 32 bits, and a program
/// must not depend on more.
let private integerFits from target =
    match from, target with
    | _ when from = target -> true
    | (U8 | U16 | U32), USize -> true
    | USize, U64 -> true
    | USize, _
    | _, USize -> false
    | _ -> minValue from >= minValue target && maxValue from <= maxValue target

/// Whether a value converts without being asked to, because nothing can be lost.
let rec private convertsTo from target =
    match from, withoutConst target with
    | from, target when from = target -> true
    | NeverType, _ -> true
    | IntegerType a, IntegerType b -> integerFits a b
    | IntegerType a, FloatingType F32 -> a <> USize && bits a <= 16
    | IntegerType a, FloatingType F64 -> a <> USize && bits a <= 32
    | FloatingType F32, FloatingType F64 -> true
    // Giving up the right to change something is always possible.
    | PointerTo(a, _), PointerTo(b, true) -> a = b
    | SliceOf(a, _), SliceOf(b, true) -> a = b
    | from, JoinOf types -> membersOf from |> List.forall (fun t -> List.contains t types)
    | Outcome(a, error), Outcome(b, (JoinOf _ as target)) when a = b && convertsTo error target -> true
    | Optional(PointerTo(a, _)), Optional(PointerTo(b, true))
    | Optional(SliceOf(a, _)), Optional(SliceOf(b, true)) when a = b -> true
    // A value becomes the contents of `.Some` or `.Ok`.
    | from, Optional t
    | from, Outcome(t, _) -> convertsTo from t
    | _ -> false

/// The type inside the options and results that a value can convert to. A literal takes this type.
let rec private innermost t =
    match t with
    | Const t | Optional t | Outcome(t, _) -> innermost t
    | _ -> t

/// Finds type parameters: `pattern` contains them, and `actual` is the type of a value that has to convert to it.
let rec private learn (wanted: Set<int>) (found: Dictionary<int, Type>) pattern actual =
    let learn = learn wanted found

    match pattern, actual with
    | Parameter(id, _), _ when wanted.Contains id ->
        if not (found.ContainsKey id) && actual <> NeverType then found[id] <- withoutConst actual
    | Const p, a -> learn p (withoutConst a)
    | PointerTo(p, _), PointerTo(a, _)
    | SliceOf(p, _), SliceOf(a, _)
    // An array literal can become a slice.
    | SliceOf(p, _), ArrayOf(a, _)
    | ArrayOf(p, _), ArrayOf(a, _) -> learn p a
    | TupleOf ps, TupleOf types when ps.Length = types.Length -> List.iter2 learn ps types
    | NamedStruct p, NamedStruct a
    | NamedEnum p, NamedEnum a when p.Id = a.Id -> List.iter2 learn p.Args a.Args
    | Optional p, a
    | Outcome(p, _), a -> learn p a
    | _ -> ()

let private commonType a b =
    if convertsTo a b then Some b
    elif convertsTo b a then Some a
    else None

let private isNumber t =
    match t with
    | IntegerType _ | FloatingType _ -> true
    | _ -> false

let private numberType name =
    match name, List.tryFind (fst >> (=) name) intTypes with
    | "f32", _ -> Some(FloatingType F32)
    | "f64", _ -> Some(FloatingType F64)
    | _, Some(_, t) -> Some(IntegerType t)
    | _ -> None

/// The type that a number takes if nothing else decides it, for an expression made only of literals.
let rec private literalType (e: Expr) : Type option =
    match e.Kind with
    | Int _ -> Some i32Type
    | Float _ -> Some f32Type
    | Unary((Negate | BitNot), inner) -> literalType inner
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
    | Call(inner, _) | StructValue(inner, _) -> isShortVariant inner
    | _ -> false

/// Whether the type of an expression can depend on its context.
let rec private isFlexible (e: Expr) =
    match e.Kind with
    | Tuple parts -> List.exists isFlexible parts
    | _ -> isShortVariant e || (literalType e).IsSome

let private quantity count what = if count = 1 then $"1 {what}" else $"{count} {what}s"

// --- State ---

type private FunctionBody =
    | Written of Block
    /// `fn f(x: i32, a: i32 = 10)` also declares `fn f(x: i32) { f(x, 10) }`.
    | FillsIn of FunctionInfo * defaultValue: Expr

and private FunctionInfo =
    { Id: int
      Name: Name
      /// The type of the `implement` block that the function is in.
      Owner: Type option
      IsMethod: bool
      /// The type parameters of the `implement` block and of the function.
      TypeParameters: Type list
      /// How many of them belong to the function itself. A call can state only those.
      OwnTypeParameters: int
      /// What the names of the type parameters mean in the body.
      TypeNames: Map<string, Type>
      Parameters: (Name * Type) list
      /// Whether the last parameter has `params`.
      IsVariadic: bool
      Body: FunctionBody
      /// Known from the start if it is written, and otherwise after the body has been checked.
      mutable Result: Type option
      mutable IsBeingInferred: bool
      /// Its mistakes have been reported already, while its return type was inferred.
      mutable HasMistakes: bool }

type private GlobalInfo =
    { Name: Name
      IsVar: bool
      Annotation: TypeExpr option
      Start: Expr
      /// Present once the starting value has been checked.
      mutable Result: TypedGlobal option
      mutable IsBeingInferred: bool }

type private DeclaredType =
    | StructDeclaration of TypeId * TypeParam list * Field list
    | EnumDeclaration of TypeId * TypeParam list * EnumVariant list

/// An `implement` block. Its target is found when it is first needed.
type private ImplementBlock =
    { TypeParams: TypeParam list
      Target: TypeExpr
      mutable Known: (Type * Type list * Map<string, Type>) option }

/// A way for control to leave a function with a value.
type private Returned =
    | Value of Type * Pos
    /// `x?`, where `x` is an option
    | Missing of Pos
    /// `x?`, where `x` is a result with this type of error
    | Failure of Type * Pos

/// A function that a call could mean.
type private Candidate =
    { Info: FunctionInfo
      /// The arguments that are known already, such as the value before the dot.
      Given: TypedExpr list
      /// Type parameters that are known already.
      Bound: (Type * Type) list }

/// A candidate for the arguments of one call.
type private Form =
    { Candidate: Candidate
      /// The types of the parameters that the written arguments belong to.
      Wanted: Type list
      /// How many arguments become the elements of the slice of a `params` parameter.
      Packed: int option }

type private Loop = { Id: LoopId; Label: string option }

/// What the code around an expression means for it.
type private Scope =
    { Variables: Map<string, Variable>
      Loops: Loop list
      Unchecked: bool
      /// A deferred statement cannot leave itself.
      IsDeferred: bool }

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

type private Checker(items: Item list, options: Options, lineOf: Pos -> int) as this =
    let errors = ResizeArray<Diagnostic>()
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
    let types = Dictionary<string, DeclaredType>()
    let aliases = Dictionary<string, TypeParam list * TypeExpr>()
    let unfinishedAliases = HashSet<string>()
    /// The type parameters that must implement `Equal`.
    let comparable = HashSet<int>()
    let typePositions = Dictionary<string, Pos>()
    let layouts = Layouts(fun id -> this.LoadLayout id)
    let unfinishedLayouts = HashSet<int>()
    /// The fields that are marked with `embed`, by the id of the struct.
    let embedded = Dictionary<int, int list>()
    /// The default values of fields, by the id of the struct, or of the enum and the number of the variant.
    let fieldDefaults = Dictionary<int * int, Expr option list>()
    /// The types that implement `Equal`, and which of their type arguments must implement it too.
    let withEquality = Dictionary<int, bool list>()
    let imported = HashSet<string>()
    let mutable stdIsImported = false
    let mutable nextId = 0

    // The function whose body is being checked.
    let mutable expectedResult: Type option = None
    let mutable selfType: Type option = None
    /// The local variables around a type. The length of an array cannot use them.
    let mutable surrounding: Map<string, Variable> = Map.empty
    /// The type parameters that are in scope.
    let mutable typeNames: Map<string, Type> = Map.empty
    let returnTypes = ResizeArray<Returned>()

    let newId () =
        nextId <- nextId + 1
        nextId

    let report mistake =
        match mistake with
        | Failed d when not (errors.Contains d) -> errors.Add d
        | _ -> ()

    /// Does something while other type parameters and another `Self` are in scope.
    let withTypeNames names self (action: unit -> 'a) : 'a =
        let outerNames, outerSelf = typeNames, selfType
        typeNames <- names
        selfType <- self

        try
            action ()
        finally
            typeNames <- outerNames
            selfType <- outerSelf

    let typed kind t pos : TypedExpr = { Kind = kind; Type = t; Pos = pos }
    let unitAt pos = typed UnitValue UnitType pos

    let newVariable (name: Name) t canChange : Variable =
        { Id = newId (); Name = name.Text; Type = t; CanChange = canChange; IsGlobal = false }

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
        elif convertsTo e.Type target then
            match e.Type, target with
            | NeverType, _ -> typed (Convert e) target e.Pos
            | _, JoinOf _ -> typed (IntoJoin e) target e.Pos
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

    let emptyScope = { Variables = Map.empty; Loops = []; Unchecked = false; IsDeferred = false }

    let rec hasEquality t =
        match t with
        | IntegerType _ | FloatingType _ | BoolType | CharType | StringType | UnitType | NeverType | PointerTo _ -> true
        | SliceOf(t, _) | ArrayOf(t, _) -> hasEquality t
        | TupleOf parts -> List.forall hasEquality parts
        | NamedStruct id | NamedEnum id ->
            match withEquality.TryGetValue id.Id with
            | true, needed -> List.forall2 (fun needed t -> not needed || hasEquality t) needed id.Args
            | _ -> false
        | JoinOf types -> List.forall hasEquality types
        | Parameter(id, _) -> comparable.Contains id
        | Const t -> hasEquality t

    /// The enum and its variant that `Direction.North` or `.North` names.
    let findVariant pos (id: TypeId) (name: Name) =
        let variants = layouts.Enum id

        match variants |> List.tryFindIndex (fun v -> v.Name = name.Text) with
        | Some i -> i, variants[i]
        | None -> fail pos $"`{id.Name}` has no variant `{name.Text}`"

    /// Whether an expression is written like something that can be assigned to.
    let looksLikePlace (e: Expr) =
        match e.Kind with
        | Name _ | SelfValue | Unary(Deref, _) | Index _ -> true
        | Access _ | TupleAccess _ -> true
        | _ -> false

    /// Whether finding a place twice could do something twice.
    let rec isSimplePlace (e: TypedExpr) =
        match e.Kind with
        | Read _ -> true
        | Part(inner, _) | Contents(inner, _, _) | Follow inner | Constant inner | FromJoin inner -> isSimplePlace inner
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
        | FixedVariable v when v.IsGlobal -> Some $"`{v.Name}` is fixed. Declare it with `global var` to change it"
        | FixedVariable v -> Some $"`{v.Name}` is fixed. Declare it with `var` to change it"
        | BehindConst t -> Some $"this is behind a {typeName t}, so it cannot be changed"
        | ConstantPart t -> Some $"this has the type const {typeName t}, so it cannot be changed"

    let addressOf (place: TypedExpr) =
        typed (AddressOf place) (PointerTo(place.Type, (obstacle place).IsSome)) place.Pos

    /// A place for a value, so that a pointer can refer to it.
    let asPlace (e: TypedExpr) = if isPlace e then e else typed (Temporary e) e.Type e.Pos

    let instances = Instances(fun id -> this.CheckedFunction id)

    let evaluator =
        lazy
            Evaluator(
                { Layouts = layouts
                  Function = instances.Function
                  Global = fun v -> this.TypedGlobalOf v |> Option.map (fun g -> { g with Start = instances.Expr g.Start }) },
                options.EvaluationSteps
            )

    let overflow (scope: Scope) op =
        match op with
        | WrapAdd | WrapSub | WrapMul -> Wraps
        | _ -> if options.CheckOverflow && not scope.Unchecked then Checked else Wraps

    let findLoop (scope: Scope) pos what (label: Name option) =
        match label, scope.Loops with
        | None, loop :: _ -> loop.Id
        | _, [] when scope.IsDeferred -> fail pos $"a deferred statement cannot leave itself with `{what}`"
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
        | PathType([ name ], args) ->
            let args =
                args
                |> List.map (fun arg ->
                    if arg.Member.IsSome then fail t.Pos "`Item = T` is only allowed in what a type parameter requires"

                    match this.Resolve arg.Type with
                    | Const _ -> fail arg.Type.Pos "a type argument cannot be `const`. Put `const` where the type is used, as in `[]const T`"
                    | t -> t)

            this.NamedType t.Pos name.Text args
        | TupleType [] -> UnitType
        | TupleType parts -> TupleOf(List.map this.Resolve parts)
        | PointerType inner -> PointerTo(target inner)
        | SliceType inner -> SliceOf(target inner)
        | ArrayType(length, element) -> ArrayOf(this.Resolve element, this.ArrayLength length)
        | SelfType [] ->
            match selfType with
            | Some t -> t
            | None -> fail t.Pos "`Self` is only allowed inside an `implement` block"
        | ConstType inner -> Const(withoutConst (this.Resolve inner))
        | DynType _ -> unsupported t.Pos "`dyn`"
        | OptionType inner ->
            match this.Resolve inner with
            | Const _ -> fail inner.Pos "a type argument cannot be `const`. A copy of the value can change anyway"
            | t -> optionOf t
        | FunctionType _ -> unsupported t.Pos "function types"
        | JoinType parts -> joinOf (List.map this.Resolve parts)
        | PathType _ | SelfType _ -> unsupported t.Pos "this type"

    member private this.NamedType pos name (args: Type list) =
        let declared, count =
            match typeNames.TryFind name, numberType name, name with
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
                | _, (true, (parameters, _)) -> None, parameters.Length
                | _ -> fail pos $"there is no type `{name}`"

        if args.Length <> count then
            if count = 0 then fail pos $"`{name}` has no type parameters"
            else fail pos $"""`{name}` needs {quantity count "type argument"}, but this has {args.Length}"""

        match declared with
        | Some t -> t
        | None ->
            let parameters, meaning = aliases[name]
            if not (unfinishedAliases.Add name) then fail pos $"the type `{name}` refers to itself"

            try
                withTypeNames (List.zip (parameters |> List.map (fun p -> p.Name.Text)) args |> Map.ofList) None (fun () ->
                    this.Resolve meaning)
            finally
                unfinishedAliases.Remove name |> ignore

    /// The type parameters of a declaration, and their names.
    member private _.DeclareTypeParams (outer: Map<string, Type>) (parameters: TypeParam list) =
        for name, group in parameters |> List.groupBy (fun p -> p.Name.Text) do
            if group.Length > 1 then fail group[1].Name.Pos $"there are two type parameters `{name}`"

        let declared =
            parameters
            |> List.map (fun p ->
                if outer.ContainsKey p.Name.Text then fail p.Name.Pos $"there are two type parameters `{p.Name.Text}`"
                let id = newId ()

                for required in p.Requires do
                    match required.Kind with
                    | PathType([ { Text = "Equal" } ], []) -> comparable.Add id |> ignore
                    | _ -> unsupported required.Pos "this requirement"

                Parameter(id, p.Name.Text))

        declared, List.fold2 (fun names (p: TypeParam) t -> Map.add p.Name.Text t names) outer parameters declared

    /// The type parameters of a type whose arguments are not written, as in `Pair { first: 1, second: 2 }`.
    member private _.OpenParameters t =
        match t with
        | NamedStruct id | NamedEnum id when not id.Args.IsEmpty ->
            match types[id.Name] with
            | StructDeclaration(declared, _, _) | EnumDeclaration(declared, _, _) when declared.Args = id.Args -> id.Args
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
        surrounding <- scope.Variables

        try
            this.Resolve t
        finally
            surrounding <- outer

    member private this.ArrayLength(e: Expr) : int =
        let length = this.Outside(fun () -> withTypeNames Map.empty None (fun () -> this.Expect emptyScope (IntegerType USize) e))

        match evaluator.Value.Number(instances.Expr length) with
        | Ok n when n <= 2147483647I -> int n
        | Ok n -> fail e.Pos $"an array of {n} elements is too large"
        | Error(pos, reason) ->
            if reason = "" then raise AlreadyReported
            fail e.Pos $"this length cannot be computed during compilation: {reason} (line {lineOf pos})"

    /// The type that an expression names, unless a variable hides it.
    member private this.TypeNamed (scope: Scope) (e: Expr) : Type option =
        match e.Kind with
        | Name name when not (scope.Variables.ContainsKey name) ->
            match types.TryGetValue name with
            | _ when typeNames.ContainsKey name -> Some typeNames[name]
            // The type arguments are found from the context.
            | true, StructDeclaration(id, _, _) -> Some(NamedStruct id)
            | true, EnumDeclaration(id, _, _) -> Some(NamedEnum id)
            | _ when aliases.ContainsKey name || (numberType name).IsSome || List.contains name [ "bool"; "char"; "string" ] ->
                Some(this.NamedType e.Pos name [])
            | _ -> None
        | TypeArgs({ Kind = Name name }, args) when types.ContainsKey name || aliases.ContainsKey name ->
            Some(this.Resolve { Kind = PathType([ { Text = name; Pos = e.Pos } ], args); Pos = e.Pos })
        | SelfTypeValue -> selfType
        | _ -> None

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

    /// `value.name`, where the value can be a pointer, and the field can come from an embedded struct.
    member private this.Field (value: TypedExpr) (name: Name) pos =
        let value = throughPointer value

        match value.Type with
        | NeverType -> value
        | NamedStruct id ->
            match this.FindField id name.Text with
            | Some path -> path |> List.fold (fun value (i, t) -> placeOf (Part(value, i)) t pos) value
            | None when this.HasMethod value.Type name.Text -> unsupported name.Pos "methods as values"
            | None -> fail name.Pos $"`{id.Name}` has no field `{name.Text}`"
        | t -> fail name.Pos $"{typeName t} has no field `{name.Text}`"

    // --- Expressions ---

    /// Checks an expression. `expected` is the type that the context asks for. It decides the type of a literal, but the
    /// result can still have another type.
    member private this.Infer (scope: Scope) (expected: Type option) (e: Expr) : TypedExpr =
        let expected = Option.map withoutConst expected

        // These cannot be an option or a result themselves, only the value in it.
        let expected =
            match e.Kind with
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
        | Name name -> this.ReadName scope e.Pos name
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
        | Return _ when scope.IsDeferred -> fail e.Pos "a deferred statement cannot leave itself with `return`"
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
        | CString _ -> unsupported e.Pos "C strings"
        | FString _ -> unsupported e.Pos "formatted literals"
        | Uninit ->
            match expected with
            | Some t -> typed Uninitialized t e.Pos
            | None -> fail e.Pos "`uninit` needs a type, as in `var x: i32 = uninit`"
        | SelfValue ->
            match scope.Variables.TryFind "self" with
            | Some v -> placeOf (Read v) v.Type e.Pos
            | None -> fail e.Pos "`self` is only allowed in a function that has it as a parameter"
        | SelfTypeValue -> fail e.Pos "`Self` is a type, not a value"
        | Variant name -> this.ShortVariant scope expected e.Pos name None
        | Match(value, arms) -> this.Match scope expected e.Pos value arms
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
            | TupleOf parts when index < parts.Length -> placeOf (Part(value, index)) parts[index] e.Pos
            | NeverType -> value
            | t -> fail e.Pos $"{typeName t} has no element {index}"
        | Array values -> this.ArrayValue scope expected e.Pos values false
        | Index(value, { Kind = Range(start, stop, inclusive) }) -> this.Slice scope e.Pos value start stop inclusive
        | Index(value, index) ->
            let value = this.Infer scope None value
            let index = this.Expect scope (IntegerType USize) index

            match value.Type with
            | SliceOf(t, _) | ArrayOf(t, _) -> placeOf (Element(value, index, not scope.Unchecked)) t e.Pos
            | NeverType -> value
            | PointerTo((ArrayOf _ | SliceOf _), _) -> fail e.Pos "`[]` does not work through a pointer. Write `(*p)[i]`"
            | StringType -> fail e.Pos "a string has no `[]`. Use `bytes()`"
            | t -> fail e.Pos $"{typeName t} has no elements"
        | Range _ -> unsupported e.Pos "a range outside a `for` loop"
        | Fallback(value, otherwise) ->
            this.WithValue scope value "??" (fun _ _ has contents ->
                let first, second = contents, this.Infer scope (Some(defaultArg expected contents.Type)) otherwise

                match this.Join "value" expected e.Pos [ first; second ] with
                | [ first; second ], t -> typed (Choose(has, first, second)) t e.Pos
                | _ -> failwith "two values stay two values")
        | Force value ->
            this.WithValue scope value "!" (fun whole _ has contents ->
                let message = (match whole.Type with Optional _ -> "the value is missing" | _ -> "the result is a failure")
                this.Check scope e.Pos has message contents)
        | Propagate value ->
            if scope.IsDeferred then fail e.Pos "a deferred statement cannot leave itself with `?`"

            this.WithValue scope value "?" (fun whole error has contents ->
                let leave = this.Leave e.Pos whole error
                typed (Choose(has, contents, convert leave contents.Type)) contents.Type e.Pos)
        | Access({ Kind = Name owner }, name) when (numberType owner).IsSome ->
            unsupported name.Pos $"`{owner}.{name.Text}`"
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope e.Pos (this.VariantOwner scope owner name).Value expected name None
        | Access(value, name) -> this.Field (this.Infer scope None value) name e.Pos
        | StructValue(owner, fields) -> this.StructValue scope false expected e.Pos owner fields
        | TypeArgs _ -> unsupported e.Pos "a type or a generic function as a value"
        | Closure _ -> unsupported e.Pos "closures"
        | Elided -> fail e.Pos "`...` is only allowed in documentation"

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
            let check = typed (Assert(condition, typed (StringValue message) StringType pos)) UnitType pos
            typed (Sequence([ Evaluate check ], value)) value.Type pos

    /// Returns `.None` or the error of a value to the caller, for `?`.
    member private this.Leave pos (value: TypedExpr) (error: TypedExpr option) =
        let returned =
            match expectedResult, error with
            | None, None ->
                returnTypes.Add(Missing pos)
                unitAt pos
            | None, Some error ->
                returnTypes.Add(Failure(error.Type, pos))
                unitAt pos
            | Some result, None ->
                returnTypes.Add(Missing pos)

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
    member private this.Expect scope target e : TypedExpr = convert (this.Infer scope (Some target) e) target

    /// Checks an argument, or the starting value of a variable. Only there does an array literal become a slice.
    member private this.ExpectStart scope target (e: Expr) : TypedExpr =
        match e.Kind, innermost target with
        | Array values, SliceOf(t, _) ->
            let array = this.ArrayValue scope (Some(ArrayOf(t, values.Length))) e.Pos values true
            let place = typed (Temporary array) array.Type e.Pos
            convert (typed (TakeSlice(place, None, None, false, false)) (SliceOf(t, false)) e.Pos) target
        | _ -> convert (this.InferStart scope (Some target) e) target

    member private this.InferStart scope expected (e: Expr) : TypedExpr =
        match e.Kind with
        | StructValue(owner, fields) -> this.StructValue scope true expected e.Pos owner fields
        | _ -> this.Infer scope expected e

    member private this.ArrayValue scope expected pos (values: Expr list) becomesSlice =
        let check = if becomesSlice then this.ExpectStart else this.Expect

        match expected with
        | Some(ArrayOf(t, length)) ->
            if values.Length <> length then
                fail pos $"""expected {quantity length "element"}, but this array has {values.Length}"""

            typed (BuildArray(values |> List.map (check scope t))) (ArrayOf(t, length)) pos
        | Some(SliceOf _) -> fail pos "an array literal becomes a slice only as an argument or as the starting value of a variable"
        | _ when values.IsEmpty -> fail pos "the type of an empty array is not known here"
        | _ ->
            let values, t = values |> List.map (this.Infer scope None) |> this.Join "element" None pos
            typed (BuildArray values) (ArrayOf(t, values.Length)) pos

    member private this.Slice scope pos value start stop inclusive =
        let value = this.Infer scope None value
        let bound = Option.map (this.Expect scope (IntegerType USize))
        let start, stop = bound start, bound stop
        let take t = typed (TakeSlice(value, start, stop, inclusive, not scope.Unchecked)) t pos

        match value.Type with
        | SliceOf _ -> take value.Type
        | ArrayOf(t, _) when isPlace value -> 
            match t with
            | Const t -> take (SliceOf(t, true))
            | _ -> take (SliceOf(t, (obstacle value).IsSome))
        | ArrayOf _ -> fail pos "this array has no variable, so a slice of it would dangle. Store the array first"
        | NeverType -> value
        | StringType -> fail pos "a string has no `[]`. Use `bytes()`"
        | t -> fail pos $"{typeName t} has no elements"

    member private this.ReadName (scope: Scope) pos name =
        match scope.Variables.TryFind name with
        | Some v -> placeOf (Read v) v.Type pos
        | None when name = "_" -> fail pos "`_` is not a variable, so it cannot be read"
        | None when globals.ContainsKey name ->
            let g = this.Global pos globals[name]
            placeOf (Read g.Variable) g.Variable.Type pos
        | None when functions.ContainsKey name || imported.Contains name -> unsupported pos "functions as values"
        | None when (numberType name).IsSome -> fail pos $"`{name}` is a type, not a value"
        | None when surrounding.ContainsKey name ->
            fail pos $"`{name}` is a local variable, so it cannot be used to compute something during compilation"
        | None -> fail pos $"there is no variable `{name}`"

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
            let place = this.Infer scope None operand

            if place.Type = NeverType then place
            elif isPlace place then { addressOf place with Pos = pos }
            else fail pos "this value has no address. Store it in a variable first"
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
            | (Deref | UnaryOp.AddressOf), _ -> failwith "handled above"
            | Not, _ -> fail pos $"`!` needs a bool, but this is {typeName value.Type}"
            | BitNot, _ -> fail pos $"`~` needs an integer, but this is {typeName value.Type}"
            | Negate, _ -> fail pos $"`-` needs a number, but this is {typeName value.Type}"

    /// Checks two operands and converts them to one type. A literal takes the type of the other operand.
    member private this.Operands scope expected pos op (left: Expr) (right: Expr) =
        let left, right =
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

        match commonType left.Type right.Type with
        | Some t -> convert left t, convert right t
        | None ->
            fail pos $"`{operatorText op}` cannot combine {typeName left.Type} and {typeName right.Type}"

    member private this.Binary scope expected pos op left right =
        match op with
        | And | Or ->
            let left = this.Expect scope BoolType left
            let right = this.Expect scope BoolType right
            typed (ShortCircuit((op = And), left, right)) BoolType pos
        | Equal | NotEqual | Less | LessEqual | Greater | GreaterEqual ->
            let left, right = this.Operands scope None pos op left right

            match left.Type, op with
            | NeverType, _ -> left
            | (IntegerType _ | FloatingType _ | CharType), _ -> typed (Compare(op, left, right)) BoolType pos
            | t, (Equal | NotEqual) when hasEquality t -> typed (Compare(op, left, right)) BoolType pos
            | t, (Equal | NotEqual) ->
                fail pos $"values of type {typeName t} cannot be compared, because it does not implement `Equal`"
            | t, _ -> fail pos $"values of type {typeName t} have no order, so `{operatorText op}` does not apply to them"
        | ShiftLeft | ShiftRight ->
            let left = this.Infer scope expected left
            let right = this.Infer scope None right

            match left.Type, right.Type with
            | IntegerType _, IntegerType _ -> typed (Arithmetic(op, left, right, Wraps, false)) left.Type pos
            | _ -> fail pos $"`{operatorText op}` needs integers, but these are {typeName left.Type} and {typeName right.Type}"
        | _ ->
            let left, right = this.Operands scope expected pos op left right

            match op, left.Type with
            | _, NeverType -> left
            | _, IntegerType _
            | (Add | Sub | Mul | Div | Rem), FloatingType _ ->
                typed (Arithmetic(op, left, right, overflow scope op, not scope.Unchecked)) left.Type pos
            | _, t -> fail pos $"`{operatorText op}` does not apply to {typeName t}"

    member private this.Cast scope pos value target isChecked =
        let target = withoutConst (this.ResolveIn scope target)
        let value = this.Infer scope None value
        let v = newVariable { Text = "value"; Pos = value.Pos } value.Type false
        let read = typed (Read v) v.Type value.Pos

        /// Whether the cast is possible, if that has to be checked, and the value after it.
        let condition, result, message =
            match value.Type, target with
            | NeverType, _ -> None, convert value target, ""
            | (IntegerType _ | FloatingType _), (IntegerType _ | FloatingType _) ->
                Some(Fits(read, target)), typed (CheckedCast(read, false)) target pos, $"the value does not fit in {typeName target}"
            | JoinOf types, _ when membersOf target |> List.forall (fun t -> List.contains t types) ->
                Some(HoldsType(read, target)), typed (FromJoin read) target pos, $"the value does not hold a {typeName target}"
            | PointerTo(a, true), PointerTo(b, false) when a = b -> None, typed (CastAddress read) target pos, ""
            | PointerTo(_, true), PointerTo(b, false) ->
                fail pos $"this cast would also remove `const`. Cast to *const {typeName b} first"
            | (PointerTo _ | IntegerType USize), PointerTo(t, _) ->
                let what = if value.Type = IntegerType USize then "address is 0 or" else "address"
                Some(PointsTo(read, t)), typed (CastAddress read) target pos, $"the {what} is not aligned for a {typeName t}"
            | from, _ when convertsTo from target -> None, convert read target, ""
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

    member private this.If scope expected pos condition body otherwise =
        let body scope =
            match otherwise with
            | None -> this.UnitBlock scope body
            | Some _ -> this.Block scope expected body

        let otherwise () =
            match otherwise with
            | None -> unitAt pos
            | Some otherwise -> this.Infer scope expected otherwise

        match condition with
        | Test condition ->
            let condition = this.Expect scope BoolType condition

            match this.Join "branch" expected pos [ body scope; otherwise () ] with
            | [ first; second ], t -> typed (Choose(condition, first, second)) t pos
            | _ -> failwith "two branches stay two branches"
        | LetTest(pattern, value) ->
            this.Matching scope value [ pattern ] (fun subject ->
                let pattern = this.ValuePattern subject.Type pattern
                let arm, inner, shape = this.Arm scope subject pattern
                this.RequireFailing pattern subject.Type shape "if"

                match this.Join "branch" expected pos [ body inner; otherwise () ] with
                | [ first; second ], t ->
                    let last = { Test = None; Bindings = []; Guard = None; Body = second }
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
                    let last = { Test = None; Bindings = []; Guard = None; Body = leave }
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
            | LiteralPattern _ | RangePattern _ -> false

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
        if t <> NeverType && (Coverage.uncovered layouts t [ shape ]).IsNone then
            fail pattern.Pos $"this pattern always matches. Use `let` instead of `{word} let`"

    /// The arm of a pattern, without its body, and the scope for the body.
    member private this.Arm scope (subject: TypedExpr) (pattern: Pattern) =
        let test, bindings, shape = this.Pattern subject pattern

        for name, group in bindings |> List.groupBy (fun (v: Variable, _) -> v.Name) do
            if group.Length > 1 then fail pattern.Pos $"this pattern declares `{name}` more than once"

        let scope = bindings |> List.fold (fun scope (v, _) -> bind scope v) scope
        { Test = test; Bindings = bindings; Guard = None; Body = unitAt pattern.Pos }, scope, shape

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
        let fieldPatterns owner (layout: FieldLayout list) makePart (fields: (Name * Pattern option) list) =
            for name, group in fields |> List.groupBy (fun (name, _) -> name.Text) do
                if group.Length > 1 then fail (fst group[1]).Pos $"the field `{name}` is listed twice"

            fields
            |> List.map (fun (name, inner) ->
                match layout |> List.tryFindIndex (fun f -> f.Name = name.Text) with
                | None -> fail name.Pos $"`{owner}` has no field `{name.Text}`"
                | Some i ->
                    let short: Pattern = { Kind = NamePattern(false, name, None); Pos = name.Pos }
                    i, makePart i layout[i].Type, inner |> Option.defaultValue short)

        let variant (id: TypeId) (name: Name) payload =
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
                    fieldPatterns name.Text layout.Fields part fields |> parts count (Coverage.OfVariant i)

            both holds test, bindings, shape

        let literal (e: Expr) =
            let value = this.Expect emptyScope subject.Type e

            match value.Kind with
            | BoolValue b -> value, Coverage.Built(Coverage.Truth b, [])
            | IntValue n -> value, Coverage.Built(Coverage.Numbers(n, n), [])
            | CharValue c -> value, Coverage.Built(Coverage.Numbers(bigint c, bigint c), [])
            | StringValue text -> value, Coverage.Built(Coverage.Literal $"\"{text}\"", [])
            | FloatValue digits -> value, Coverage.Built(Coverage.Literal(string (System.Double.Parse digits)), [])
            | NegateValue({ Kind = FloatValue digits }, _) ->
                value, Coverage.Built(Coverage.Literal(string -(System.Double.Parse digits)), [])
            | _ -> fail e.Pos "this pattern needs a literal"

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
            nothing
        else
            match pattern.Kind, subject.Type with
            | NamePattern(true, _, None), _ when not (isPlace subject) ->
                fail pos "this value is a copy, so `&` in the pattern has nothing to point to"
            | NamePattern(true, name, None), _ ->
                let pointer = addressOf subject
                None, [ newVariable name pointer.Type false, pointer ], Coverage.Anything
            | NamePattern(byRef, name, Some written), JoinOf types ->
                let t = this.ResolveVariable written
                let wanted = membersOf t

                match wanted |> List.tryFind (fun t -> not (List.contains t types)) with
                | Some missing -> fail written.Pos $"{typeName subject.Type} does not include {typeName missing}"
                | None -> ()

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
                let v = newVariable name subject.Type false
                None, (if name.Text = "_" then [] else [ v, subject ]), Coverage.Anything
            | LiteralPattern e, _ ->
                let value, shape = literal e
                Some(compare Equal value), [], shape
            | RangePattern(first, last, inclusive), _ ->
                let low, lowShape = literal first
                let high, highShape = literal last

                match lowShape, highShape with
                | Coverage.Built(Coverage.Numbers(a, _), _), Coverage.Built(Coverage.Numbers(b, _), _) ->
                    let b = if inclusive then b else b - 1I
                    if b < a then fail pos "this range is empty, so it never matches"
                    let isBelow = compare (if inclusive then LessEqual else Less) high
                    let test = typed (ShortCircuit(true, compare GreaterEqual low, isBelow)) BoolType pos
                    Some test, [], Coverage.Built(Coverage.Numbers(a, b), [])
                | _ -> fail pos $"a range pattern needs integers or characters, but this is {typeName subject.Type}"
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
                    | NamedEnum id -> layouts.Enum id |> List.exists (fun v -> v.Name = name.Text)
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
            | PathPattern([ owner; name ], payload), NamedEnum id when owner.Text = id.Name -> variant id name payload
            | PathPattern([ owner ], Some(Fields fields)), NamedStruct id when owner.Text = id.Name ->
                let layout = (layouts.Struct id)

                fields
                |> fieldPatterns id.Name layout (fun i t -> placeOf (Part(subject, i)) t pos)
                |> parts layout.Length Coverage.Whole
            | PathPattern(path, _), t ->
                let path = path |> List.map _.Text |> String.concat "."
                fail pos $"`{path}` cannot match {typeName t}"
            | EitherPattern patterns, _ ->
                let results = patterns |> List.map (this.Pattern subject)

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
            let mutable earlier = []

            let arms =
                [ for arm in arms do
                      let everything: Pattern = { Kind = NamePattern(false, { Text = "_"; Pos = arm.Pos }, None); Pos = arm.Pos }
                      let typedArm, inner, shape = this.Arm scope subject (defaultArg arm.Pattern everything)

                      if subject.Type <> NeverType && not (Coverage.isUseful layouts subject.Type (List.rev earlier) shape) then
                          fail arm.Pos "this arm can never be used, because the arms above it match everything that it matches"

                      let guard = arm.Guard |> Option.map (this.Expect inner BoolType)
                      if guard.IsNone then earlier <- shape :: earlier
                      { typedArm with Guard = guard; Body = this.Infer inner expected arm.Body } ]

            if subject.Type <> NeverType then
                match Coverage.uncovered layouts subject.Type (List.rev earlier) with
                | Some example ->
                    fail pos $"this `match` does not handle every value, for example `{Coverage.describe layouts subject.Type example}`"
                | None -> ()

            let bodies, t = this.Join "branch" expected pos (arms |> List.map _.Body)
            typed (Select(List.map2 (fun arm body -> { arm with Body = body }) arms bodies)) t pos)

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
                let pairs =
                    match contents with
                    | Some(Choice1Of2 values) when values.Length = layout.Fields.Length ->
                        List.map2 (fun (f: FieldLayout) value -> f.Type, value) layout.Fields values
                    | Some(Choice2Of2 fields) -> this.FieldPairs layout.Fields fields
                    | _ -> []

                let args = this.Solve scope pos parameters [] pairs (Some(NamedEnum id)) expected $"{id.Name}.{name.Text}"
                let id = { id with Args = id.Args |> List.map (substitute args) }
                id, List.item i (layouts.Enum id)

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
            | Some(Choice2Of2 fields) -> this.FieldValues scope false pos full layout.Fields fieldDefaults[id.Id, i] (this.TypeNamesOf id) fields

        typed (BuildVariant(i, parts)) (NamedEnum id) pos

    /// The values of all fields: first the ones that are written, and then the default values of the others.
    /// `isStart` tells whether the struct value is an argument or a starting value, so that its fields can use temporary
    /// storage as well.
    member private this.FieldValues scope isStart pos owner (layout: FieldLayout list) (defaults: Expr option list) typeNames fields =
        let written =
            fields
            |> List.map (fun (name: Name, value) ->
                match layout |> List.tryFindIndex (fun f -> f.Name = name.Text) with
                | None -> fail name.Pos $"`{owner}` has no field `{name.Text}`"
                | Some i -> i, name, defaultArg value { Kind = Name name.Text; Pos = name.Pos })

        for _, group in written |> List.groupBy (fun (i, _, _) -> i) do
            if group.Length > 1 then
                let _, name, _ = group[1]
                fail name.Pos $"the field `{name.Text}` has two values"

        let values = written |> List.map (fun (i, _, value) -> i, (if isStart then this.ExpectStart else this.Expect) scope layout[i].Type value)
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
            i, withTypeNames typeNames None (fun () -> this.Expect emptyScope f.Type value.Value)))

    /// The types of the fields that a struct value writes, with their values.
    member private _.FieldPairs (layout: FieldLayout list) fields =
        fields
        |> List.choose (fun (name: Name, value) ->
            layout
            |> List.tryFind (fun f -> f.Name = name.Text)
            |> Option.map (fun f -> f.Type, defaultArg value { Kind = Name name.Text; Pos = name.Pos }))

    member private this.StructValue scope isStart expected pos owner fields =
        match owner.Kind with
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice2Of2 fields))
        | Access(inner, name) when (this.VariantOwner scope inner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope inner name).Value expected name (Some(Choice2Of2 fields))
        | Name _ | SelfTypeValue | TypeArgs _ ->
            match this.TypeNamed scope owner, owner.Kind with
            | Some(NamedStruct id), _ ->
                let id =
                    match this.OpenParameters(NamedStruct id) with
                    | [] -> id
                    | parameters ->
                        let pairs = this.FieldPairs (layouts.Struct id) fields
                        let args = this.Solve scope pos parameters [] pairs (Some(NamedStruct id)) expected id.Name
                        { id with Args = id.Args |> List.map (substitute args) }

                let layout = layouts.Struct id
                let values = this.FieldValues scope isStart pos id.Name layout fieldDefaults[id.Id, 0] (this.TypeNamesOf id) fields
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

        let start, stop = this.Operands scope None sequence.Pos Less start stop

        match start.Type with
        | IntegerType _ -> ()
        | t -> fail sequence.Pos $"a range needs integers, but these are {typeName t}"

        let variable = newVariable name start.Type false
        let loop = { Id = newId (); Label = label |> Option.map _.Text }
        let body = this.UnitBlock (bind { scope with Loops = loop :: scope.Loops } variable) body
        typed (RangeLoop(loop.Id, variable, start, stop, inclusive, body)) UnitType pos

    /// A loop over the elements of an array or a slice. It becomes a loop over their indexes.
    member private this.ForEach scope pos label byRef binding sequence body =
        let sequence = this.Infer scope None sequence

        let element, isConst, whole =
            match sequence.Type with
            | SliceOf(t, isConst) -> t, isConst, sequence
            | ArrayOf(t, _) ->
                let place = asPlace sequence
                let isConst = (obstacle place).IsSome || t <> withoutConst t
                let t = withoutConst t
                t, isConst, typed (TakeSlice(place, None, None, false, false)) (SliceOf(t, isConst)) sequence.Pos
            | NeverType -> NeverType, false, sequence
            | PointerTo((ArrayOf _ | SliceOf _), _) ->
                fail sequence.Pos "a loop does not work through a pointer. Add `*` before it"
            | t -> unsupported sequence.Pos $"a loop over {typeName t}"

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

    // --- Calls ---

    member private this.Call scope expected pos callee args : TypedExpr =
        let one what =
            match args with
            | [ arg ] -> arg
            | _ -> fail pos $"`{what}` takes 1 argument, but this call has {args.Length}"

        let callee, typeArgs =
            match callee.Kind with
            // `List<i32>.new()` has its type arguments before the dot, and `list.map<f32>(...)` after the name.
            | TypeArgs(inner, args) -> inner, args |> List.map (fun arg -> this.TypeArgument scope arg)
            | _ -> callee, []

        let candidate info = { Info = info; Given = []; Bound = [] }

        if not typeArgs.IsEmpty then
            match callee.Kind with
            | Name name when functions.ContainsKey name || List.contains name [ "size_of"; "align_of" ] -> ()
            | Access _ -> ()
            | _ -> fail callee.Pos "only a generic function or type takes type arguments"

        match callee.Kind with
        | Name name when scope.Variables.ContainsKey name -> unsupported callee.Pos "calling a value"
        | Name name when functions.ContainsKey name -> 
            this.CallOverloaded scope expected pos name (this.FunctionsNamed name |> List.map candidate) typeArgs args
        | Name("size_of" | "align_of" as name) ->
            match typeArgs, args with
            | [ t ], [] -> typed (if name = "size_of" then SizeOf t else AlignmentOf t) (IntegerType USize) pos
            | _ -> fail pos $"`{name}` takes one type argument and no other arguments, as in `{name}<i32>()`"
        | Name "slice_from" ->
            match args with
            | [ pointer; count ] ->
                let pointer = this.Infer scope None pointer
                let count = this.Expect scope (IntegerType USize) count

                match pointer.Type with
                | PointerTo(t, isConst) -> typed (SliceFrom(pointer, count)) (SliceOf(t, isConst)) pos
                | t -> fail pointer.Pos $"`slice_from` needs a pointer, but this is {typeName t}"
            | _ -> fail pos $"`slice_from` takes 2 arguments, but this call has {args.Length}"
        | Name name when globals.ContainsKey name -> unsupported callee.Pos "calling a value"
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice1Of2 args))
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope owner name).Value expected name (Some(Choice1Of2 args))
        | Name name when imported.Contains name -> this.CallStd scope pos name args
        | Access({ Kind = Name "std" }, name) when stdIsImported ->
            if not (stdFunctions.Contains name.Text) then unsupported name.Pos $"`std.{name.Text}`"
            this.CallStd scope pos name.Text args
        | Name "panic" -> typed (Panic(this.Expect scope StringType (one "panic"))) NeverType pos
        | Name("assert" | "debug_assert" as name) ->
            match args with
            | [ condition; message ] ->
                let condition = this.Expect scope BoolType condition
                let message = this.Expect scope StringType message

                // It is still checked for mistakes in a release build.
                if name = "debug_assert" && options.IsRelease then unitAt pos
                else typed (Assert(condition, message)) UnitType pos
            | _ -> fail pos $"`{name}` takes 2 arguments, but this call has {args.Length}"
        | Name name when (numberType name).IsSome -> this.ConvertNumber scope pos name (one name)
        | Access({ Kind = Name owner }, { Text = "wrap" }) when (numberType owner).IsSome ->
            let value = this.Infer scope None (one $"{owner}.wrap")

            match value.Type, (numberType owner).Value with
            | IntegerType _, (IntegerType _ as target) -> typed (Wrap value) target pos
            | from, target -> fail pos $"`wrap` converts between integers, but this is {typeName from} to {typeName target}"
        | Access(owner, name) when (this.TypeNamed scope owner).IsSome ->
            let t = (this.TypeNamed scope owner).Value

            match this.MethodsOf t name.Text with
            | [] -> fail name.Pos $"{typeName t} has no function `{name.Text}`"
            | candidates -> this.CallOverloaded scope expected pos name.Text candidates typeArgs args
        | Access(value, name) -> this.CallMethod scope expected pos (this.Infer scope None value) name typeArgs args
        | Name name when stdFunctions.Contains name -> fail callee.Pos $"`{name}` is not in scope. Add `import std.{{{name}}}`"
        | Name name -> fail callee.Pos $"there is no function `{name}`"
        | _ -> unsupported callee.Pos "calling a value"

    /// `T(x)`, which is allowed only if it works for every value of the type of `x`.
    member private this.ConvertNumber scope pos name arg =
        let target = (numberType name).Value

        let expected =
            match literalType arg, target with
            | Some(IntegerType _), _
            | Some _, FloatingType _ -> Some target
            | _ -> None

        let value = this.Infer scope expected arg

        match value.Type, target with
        | t, _ when t = target -> value
        | (IntegerType _ | FloatingType _), FloatingType _ -> typed (Convert value) target pos
        | IntegerType from, IntegerType t when integerFits from t -> typed (Convert value) target pos
        | (IntegerType _ | FloatingType _), _ ->
            let wrap = if isNumber value.Type && value.Type <> f32Type && value.Type <> FloatingType F64 then $", or `{name}.wrap(x)` to keep the low bits" else ""
            fail pos $"{typeName value.Type} might not fit in {name}. Write `x as! {name}` to stop the program if it does not{wrap}"
        | from, _ -> fail pos $"{typeName from} cannot be converted to {name}"

    member private this.CallStd scope pos name args =
        match args with
        | [ arg ] ->
            let value = this.Infer scope None arg

            match value.Type with
            | UnitType -> fail arg.Pos "() cannot be printed"
            | NeverType -> value
            | TupleOf _ | NamedStruct _ | NamedEnum _ | PointerTo _ | SliceOf _ | ArrayOf _ | JoinOf _ | Parameter _ ->
                unsupported arg.Pos $"printing a value of type {typeName value.Type}"
            | Const _ -> failwith "an expression has no `const` type"
            | IntegerType _ | FloatingType _ | BoolType | CharType | StringType -> typed (Print(value, (name = "print_error"), (name <> "print_part"))) UnitType pos
        | _ -> fail pos $"`{name}` takes 1 argument, but this call has {args.Length}"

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
            /// The functions of a type and of the structs that it embeds, with the value that each one is called on.
            let rec find (receiver: TypedExpr) =
                let inherited =
                    match receiver.Type with
                    | NamedStruct id ->
                        let fields = layouts.Struct id
                        embedded[id.Id] |> List.collect (fun i -> find (placeOf (Part(receiver, i)) fields[i].Type pos))
                    | _ -> []

                (this.MethodsOf receiver.Type name.Text |> List.map (fun f -> f, receiver)) @ inherited

            let found = find receiver

            if found.IsEmpty then
                match t with
                | NamedStruct id when (this.FindField id name.Text).IsSome -> unsupported pos "calling a value"
                | _ -> fail name.Pos $"{typeName t} has no method `{name.Text}`"

            match found |> List.filter (fun (f, _) -> f.Info.IsMethod) with
            | [] -> fail name.Pos $"`{name.Text}` has no parameter `self`. Call it as `{typeName t}.{name.Text}(...)`"
            | methods ->
                let adapted =
                    methods
                    |> List.choose (fun (f, receiver) ->
                        match snd f.Info.Parameters.Head with
                        | PointerTo(target, isConst) when Some target = f.Info.Owner ->
                            let target = receiver.Type
                            if isConst then Some { f with Given = [ convert (addressOf (asPlace receiver)) (PointerTo(target, true)) ] }
                            elif isPlace receiver && (obstacle receiver).IsNone then Some { f with Given = [ addressOf receiver ] }
                            else None
                        | _ -> Some { f with Given = [ receiver ] })

                if adapted.IsEmpty then
                    if not (isPlace receiver) then
                        fail pos $"`{name.Text}` can change its value, but this one has no variable. Store it with `var` first"
                    else
                        fail pos $"`{name.Text}` can change its value, but {(obstacle receiver).Value}"

                this.CallOverloaded scope expected pos name.Text adapted typeArgs args

    member private this.TypeArgument scope (arg: TypeArg) =
        match this.ResolveIn scope arg.Type with
        | Const _ -> fail arg.Type.Pos "a type argument cannot be `const`. Put `const` where the type is used, as in `[]const T`"
        | t -> t

    /// Finds type parameters that are not written. First come the ones that are known, then the arguments with a type of
    /// their own, then the type that the context expects, and last the arguments that could have several types.
    member private this.Solve scope pos (wanted: Type list) (known: (Type * Type) list) (pairs: (Type * Expr) list) result expected what =
        let idOf p = (match p with Parameter(id, _) -> id | _ -> failwith "this is not a type parameter")
        let ids = wanted |> List.map idOf |> Set.ofList
        let found = Dictionary<int, Type>()

        for p, t in known do
            found[idOf p] <- t

        /// Learns from arguments with a known type. If a parameter is only a type parameter, its argument can convert, so
        /// the type parameter becomes the common type of all such arguments.
        let learnFrom (pairs: (Type * TypedExpr) list) =
            let isWhole pattern = (match pattern with Parameter(id, _) -> ids.Contains id | _ -> false)
            let whole, parts = pairs |> List.partition (fst >> isWhole)

            for pattern, value in parts do
                learn ids found pattern value.Type

            let settled = Set.ofSeq found.Keys

            for pattern, value in whole do
                let id = idOf pattern

                if not (settled.Contains id) then
                    match found.TryGetValue id with
                    | true, t -> found[id] <- commonType t value.Type |> Option.defaultValue t
                    | _ -> learn ids found pattern value.Type

        let infer pairs = pairs |> List.map (fun (pattern, arg) -> pattern, this.InferStart scope None arg)

        let needsContext (arg: Expr) =
            match arg.Kind with
            | Uninit | Array [] -> true
            | _ -> isShortVariant arg

        let flexible, fixedTypes = pairs |> List.filter (snd >> needsContext >> not) |> List.partition (snd >> isFlexible)
        if not wanted.IsEmpty then learnFrom (infer fixedTypes)

        match result, expected with
        | Some pattern, Some expected -> learn ids found pattern expected
        | _ -> ()

        if found.Count < ids.Count then
            // An integer literal can stand for a floating-point number, but not the reverse.
            let decimals, others = flexible |> List.partition (fun (_, arg) -> literalType arg = Some f32Type)
            learnFrom (infer decimals)
            learnFrom (infer others)

        let example = wanted |> List.map (fun p -> if found.ContainsKey(idOf p) then typeName found[idOf p] else "i32") |> String.concat ", "

        for p in wanted do
            match found.TryGetValue(idOf p) with
            | true, t ->
                if comparable.Contains(idOf p) && not (hasEquality t) then
                    fail pos $"`{what}` needs a type that implements `Equal`, but {typeName t} does not"
            | _ -> fail pos $"the type `{typeName p}` of `{what}` is not known here. Write the type arguments, as in `{what}<{example}>`"

        found |> Seq.map (fun entry -> entry.Key, entry.Value) |> Map.ofSeq

    /// Selects one of several functions with the same name.
    member private this.CallOverloaded scope expected pos name (candidates: Candidate list) (typeArgs: Type list) (args: Expr list) =
        /// The parameters that the written arguments belong to.
        let rest (c: Candidate) = c.Info.Parameters |> List.skip c.Given.Length |> List.map snd

        /// The ways to give the arguments to a function: as they are, or with the last ones as the elements of a slice.
        let forms (c: Candidate) =
            let parameters = rest c

            [ if parameters.Length = args.Length then
                  { Candidate = c; Wanted = parameters; Packed = None }
              if c.Info.IsVariadic && args.Length >= parameters.Length - 1 then
                  let count = args.Length - parameters.Length + 1

                  match List.last parameters with
                  | SliceOf(t, _) ->
                      let wanted = List.take (parameters.Length - 1) parameters @ List.replicate count t
                      { Candidate = c; Wanted = wanted; Packed = Some count }
                  | _ -> () ]

        /// The type arguments of a call.
        let solve (form: Form) =
            let c = form.Candidate
            let info = c.Info

            if info.TypeParameters.IsEmpty then
                if not typeArgs.IsEmpty then fail pos $"`{name}` has no type parameters"
                Map.empty
            else
                let own = info.TypeParameters |> List.skip (info.TypeParameters.Length - info.OwnTypeParameters)

                if not typeArgs.IsEmpty && typeArgs.Length <> own.Length then
                    fail pos $"""`{name}` needs {quantity own.Length "type argument"}, but this call has {typeArgs.Length}"""

                let stated = if typeArgs.IsEmpty then [] else List.zip own typeArgs
                // The return type can depend on the body, which is checked only if it helps.
                let result = if expected.IsSome then info.Result else None
                this.Solve scope pos info.TypeParameters (c.Bound @ stated) (List.zip form.Wanted args) result expected name

        let call (form: Form) (typeArgs: Map<int, Type>) (values: TypedExpr list) =
            let info = form.Candidate.Info

            let values =
                match form.Packed with
                | None -> values
                | Some count ->
                    let first, last = List.splitAt (values.Length - count) values

                    match List.last info.Parameters |> snd |> substitute typeArgs with
                    | SliceOf(t, _) as slice ->
                        let array = typed (BuildArray last) (ArrayOf(t, count)) pos
                        let place = typed (Temporary array) array.Type pos
                        first @ [ typed (TakeSlice(place, None, None, false, false)) slice pos ]
                    | _ -> failwith "`params` needs a slice"

            let given = form.Candidate.Given
            let result = this.ResultOf pos info |> substitute typeArgs
            let types = info.TypeParameters |> List.map (substitute typeArgs)
            typed (CallFunction(info.Id, types, given @ values)) result pos

        let finish form =
            let typeArgs = solve form
            List.map2 (fun t arg -> this.ExpectStart scope (substitute typeArgs t) arg) form.Wanted args |> call form typeArgs

        match candidates |> List.map forms |> List.filter (fun forms -> not forms.IsEmpty) with
        | [] ->
            let counts = candidates |> List.map (fun c -> (rest c).Length) |> List.distinct |> List.sort

            let takes =
                match counts with
                | _ when candidates |> List.exists _.Info.IsVariadic -> $"""at least {quantity (List.min counts - 1) "argument"}"""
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
                    | Array _ | Uninit -> None
                    | _ when isShortVariant arg -> None
                    | _ -> Some(this.InferStart scope None arg))

            /// Tries something that can fail, without reporting why.
            let succeeds attempt =
                let count = errors.Count

                try
                    try
                        attempt () && errors.Count = count
                    with Failed _ | AlreadyReported ->
                        false
                finally
                    errors.RemoveRange(count, errors.Count - count)

            /// Whether an argument that depends on its context can have this type.
            let adapts t arg = succeeds (fun () -> convertsTo (this.ExpectStart scope t arg).Type t)

            /// The parameters of a form that accepts the arguments.
            let accept canAdapt (form: Form) =
                let mutable typeArgs = Map.empty

                let accepts () =
                    typeArgs <- solve form

                    List.zip3 form.Wanted args known
                    |> List.forall (fun (t, arg, known) ->
                        let t = substitute typeArgs t

                        match known with
                        | Some value when convertsTo value.Type t -> true
                        | Some _ -> canAdapt && isFlexible arg && adapts t arg
                        | None -> adapts t arg)

                if succeeds accepts then Some(form, typeArgs) else None

            /// A function is used with its elements in a slice only if it does not accept the arguments as they are.
            let acceptAny canAdapt = possible |> List.choose (List.tryPick (accept canAdapt))

            // A literal has its usual type if some function accepts that.
            let applicable =
                match acceptAny false with
                | [] -> acceptAny true
                | some -> some

            // A fixed number of parameters is more specific than any number.
            let applicable =
                match applicable |> List.filter (fun (form, _) -> not form.Candidate.Info.IsVariadic) with
                | [] -> applicable
                | some -> some

            let isMoreSpecific (a: Form, _) (b: Form, _) =
                let types (form: Form) =
                    (form.Candidate.Info.Parameters |> List.take form.Candidate.Given.Length |> List.map snd) @ form.Wanted

                let ids = b.Candidate.Info.TypeParameters |> List.choose (function Parameter(id, _) -> Some id | _ -> None)
                let found = Dictionary()
                List.iter2 (learn (set ids) found) (types b) (types a)
                let args = found |> Seq.map (fun entry -> entry.Key, entry.Value) |> Map.ofSeq

                let fits t u =
                    match t, substitute args u with
                    // Only a literal is accepted by both, and the array accepts only the ones with its own length.
                    | ArrayOf(a, _), SliceOf(b, _) -> a = b
                    | t, u -> convertsTo t u

                List.forall2 fits (types a) (types b)

            match applicable, applicable |> List.filter (fun f -> applicable |> List.forall (isMoreSpecific f)) with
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

    /// Checks the statements of a block, and gives its last expression separately if it has one.
    member private this.Statements (scope: Scope) (statements: Statement list) (checkLast: Scope -> Expr -> TypedExpr) endPos =
        let result = ResizeArray<TypedStatement>()
        let mutable scope = scope
        let mutable value = None
        let last = statements.Length - 1

        statements
        |> List.iteri (fun i statement ->
            try
                match statement.Kind with
                | ExprStatement e when i = last -> value <- Some(checkLast scope e)
                | ExprStatement e -> result.Add(Evaluate(this.Unused scope e))
                | Local(isVar, binding, t, start) ->
                    let t = t |> Option.map (this.ResolveIn scope)

                    let start =
                        match t with
                        | Some t -> this.ExpectStart scope t start
                        | None -> this.InferStart scope None start

                    for v, value in this.Local isVar binding start do
                        let v =
                            match t, binding with
                            | Some(Const _ as t), NameBinding _ -> { v with Type = t }
                            | _ -> v

                        result.Add(Declare(v, value))
                        scope <- bind scope v
                | Assign(target, op, value) -> result.Add(this.Assign scope target op value)
                | LocalFunction _ -> unsupported statement.Pos "functions inside functions"
                | Defer(onlyOnError, inner) ->
                    let scope = { scope with Loops = []; IsDeferred = true }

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
                        | NameBinding name -> [ name ]
                        | TupleBinding parts -> List.collect names parts
                        | StructBinding(_, fields) ->
                            fields |> List.collect (fun (name, inner) -> inner |> Option.map names |> Option.defaultValue [ name ])

                    for name in names binding do
                        scope <- bind scope (newVariable name NeverType true)
                | ExprStatement _ when i = last -> value <- Some(typed UnitValue NeverType statement.Pos)
                | _ -> ())

        let value = value |> Option.defaultWith (fun () -> unitAt endPos)
        typed (Sequence(List.ofSeq result, value)) value.Type value.Pos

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
    member private this.Local isVar binding (start: TypedExpr) =
        let rec toPattern binding : Pattern =
            let kind =
                match binding with
                | NameBinding name -> NamePattern(false, name, None)
                | TupleBinding parts -> TuplePattern(List.map toPattern parts)
                | StructBinding(path, fields) ->
                    PathPattern(path, Some(Fields(fields |> List.map (fun (name, inner) -> name, Option.map toPattern inner))))

            let pos =
                match binding with
                | NameBinding name -> name.Pos
                | StructBinding(path, _) -> path.Head.Pos
                | TupleBinding _ -> start.Pos

            { Kind = kind; Pos = pos }

        match binding with
        | NameBinding name -> [ newVariable name start.Type isVar, start ]
        | _ ->
            let whole = newVariable { Text = "_"; Pos = start.Pos } start.Type false
            let pattern = toPattern binding
            let arm, _, shape = this.Arm emptyScope (typed (Read whole) whole.Type start.Pos) pattern

            if start.Type <> NeverType && (Coverage.uncovered layouts start.Type [ shape ]).IsSome then
                fail pattern.Pos "this pattern does not match every value. Use `if let` or `match`"

            (whole, start) :: (arm.Bindings |> List.map (fun (v, value) -> { v with CanChange = isVar }, value))

    member private this.Assign scope (target: Expr) op (value: Expr) =
        match target.Kind, op with
        | Name "_", None -> Evaluate(this.Infer scope None value)
        | _ when looksLikePlace target ->
            let place = this.Infer scope None target

            if place.Type = NeverType then
                // Something is wrong with the declaration, which has been reported.
                Evaluate(this.Infer scope None value)
            elif not (isPlace place) then
                fail target.Pos "this value has no variable, so changing it would have no effect"
            else

            match obstacle place, op with
            | Some reason, _ -> fail target.Pos reason
            | None, None -> Store(place, this.Expect scope place.Type value)
            | None, Some op when isSimplePlace place ->
                Store(place, this.Expect scope place.Type { Kind = Binary(op, target, value); Pos = target.Pos })
            | None, Some op ->
                // The place is found once, although it is both read and changed. The name of the pointer contains spaces, so
                // it cannot hide a variable of the program.
                let address = newVariable { Text = "target of the assignment"; Pos = target.Pos } (PointerTo(place.Type, false)) false
                let inner = bind scope address
                let target: Expr = { target with Kind = Unary(Deref, { target with Kind = Name address.Name }) }
                let store = this.Assign inner target (Some op) value
                let declare = Declare(address, addressOf place)
                Evaluate(typed (Sequence([ declare; store ], unitAt target.Pos)) UnitType target.Pos)
        | _ -> fail target.Pos "this cannot be assigned to"

    // --- Global variables ---

    member private this.Global pos (g: GlobalInfo) : TypedGlobal =
        match g.Result with
        | Some result -> result
        | None when g.IsBeingInferred ->
            fail pos $"the type of `{g.Name.Text}` depends on itself. Write it after the name, as in `{g.Name.Text}: i32`"
        | None ->
            g.IsBeingInferred <- true

            let make t start =
                { Variable =
                    { Id = newId ()
                      Name = g.Name.Text
                      Type = t
                      CanChange = g.IsVar
                      IsGlobal = true }
                  Start = start }

            let result =
                try
                    // With a written type, the starting value is checked after the other code can use the variable.
                    match g.Annotation with
                    | Some t ->
                        let t = this.Resolve t
                        let unfinished = make t (unitAt g.Start.Pos)
                        g.Result <- Some unfinished
                        { unfinished with Start = this.Outside(fun () -> this.ExpectStart emptyScope t g.Start) }
                    | None ->
                        let start = this.Outside(fun () -> this.InferStart emptyScope None g.Start)
                        make start.Type start
                with Failed _ | AlreadyReported as mistake ->
                    report mistake
                    make NeverType (typed UnitValue NeverType g.Start.Pos)

            g.Result <- Some result
            g.IsBeingInferred <- false
            result

    member private this.TypedGlobalOf(v: Variable) : TypedGlobal option =
        let g = this.Global 0 globals[v.Name]
        if g.Start.Type = NeverType then None else Some g

    /// Checks something that is not part of the current function, so `return` in it does not belong to the function.
    member private _.Outside(check: unit -> TypedExpr) : TypedExpr =
        let outerResult, outerSelf, outerReturns = expectedResult, selfType, returnTypes.ToArray()
        let outerNames = typeNames
        expectedResult <- None
        selfType <- None
        typeNames <- Map.empty
        returnTypes.Clear()

        try
            let result = check ()
            if returnTypes.Count > 0 then
                match returnTypes[0] with
                | Value(_, pos) -> fail pos "`return` is only allowed inside a function"
                | Missing pos | Failure(_, pos) -> fail pos "`?` is only allowed inside a function"

            result
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
            typeNames <- outerNames
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    // --- Functions ---

    member private this.CheckBody (f: FunctionInfo) (result: Type option) =
        let parameters = f.Parameters |> List.map (fun (name, t) -> newVariable name t false)
        let scope = List.fold bind emptyScope parameters

        // Another function can be inferred while the body of this one is being checked.
        let outerResult, outerSelf, outerReturns = expectedResult, selfType, returnTypes.ToArray()
        let outerNames = typeNames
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

            parameters, body, returnTypes.ToArray()
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
            typeNames <- outerNames
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    /// The return type of a function, which is inferred from its body if it is not written.
    member private this.ResultOf pos (f: FunctionInfo) : Type =
        match f.Result with
        | Some t -> t
        | None when f.IsBeingInferred ->
            fail pos $"the return type of `{f.Name.Text}` depends on itself. Write it after the parameters, as in `-> i32`"
        | None ->
            f.IsBeingInferred <- true
            let errorsBefore = errors.Count

            let result =
                try
                    let _, body, returns = this.CheckBody f None

                    let common a (t, pos) =
                        match commonType a t with
                        | Some t -> t
                        | None -> fail pos $"`{f.Name.Text}` returns {typeName t} here, but {typeName a} elsewhere"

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
                        | _ when returns |> Array.exists _.IsMissing -> optionOf success
                        | _ -> success

                    if failures.IsEmpty then success else resultOf success (joinOf failures)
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

            if f.HasMistakes then
                None
            else
                let parameters, body, _ = this.CheckBody f (Some result)

                Some
                    { Id = f.Id
                      Name = f.Name.Text
                      Pos = f.Name.Pos
                      TypeParameters = f.TypeParameters |> List.choose (function Parameter(id, _) -> Some id | _ -> None)
                      Parameters = parameters
                      Result = result
                      Body = markFunctionValue (convert body result) }
        with Failed _ | AlreadyReported as mistake ->
            report mistake
            None

    // --- Declarations ---

    /// The functions that a declaration stands for: itself, and one more for each default value.
    member private this.Signatures (block: ImplementBlock option) (f: Function) : FunctionInfo list =
        match signatures.TryGetValue f with
        | true, infos -> infos
        | _ ->
            if not (unfinishedSignatures.Add f) then
                fail f.Name.Pos $"the parameters of `{f.Name.Text}` depend on the function itself"

            try
                let owner, outerParameters, outerNames =
                    match block with
                    | None -> None, [], Map.empty
                    | Some block ->
                        let target, parameters, names = this.Target block
                        Some target, parameters, names

                let parameters, names = this.DeclareTypeParams outerNames f.TypeParams

                let found =
                    withTypeNames names owner (fun () -> this.MakeSignatures owner (outerParameters @ parameters) names f)

                signatures[f] <- found
                found
            finally
                unfinishedSignatures.Remove f |> ignore

    /// The type that an `implement` block belongs to, and the type parameters of the block.
    member private this.Target(block: ImplementBlock) =
        match block.Known with
        | Some known -> known
        | None ->
            let parameters, names = this.DeclareTypeParams Map.empty block.TypeParams
            let target = withTypeNames names None (fun () -> this.ResolveVariable block.Target)
            let found = Dictionary()
            let ids = parameters |> List.choose (function Parameter(id, _) -> Some id | _ -> None)
            learn (set ids) found target target

            for p, id in List.zip block.TypeParams ids do
                if not (found.ContainsKey id) then
                    fail p.Name.Pos $"`{p.Name.Text}` does not appear in {typeName target}, so a call could not tell what it is"

            block.Known <- Some(target, parameters, names)
            block.Known.Value

    member private this.MakeSignatures owner typeParameters names (f: Function) =
        let parameters =
            f.Parameters
            |> List.mapi (fun i parameter ->
                match parameter, owner with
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
                | Ellipsis, _ -> fail f.Name.Pos "`...` is only allowed in an `extern` block")

        for name, group in parameters |> List.map (fun (name, _, _) -> name) |> List.groupBy _.Text do
            if name <> "_" && group.Length > 1 then fail group[1].Pos $"there are two parameters `{name}`"

        for (_, _, value), (next, _, nextValue) in List.pairwise parameters do
            let isVariadic = (match List.last f.Parameters with Syntax.Parameter(name, true, _, _) -> name = next | _ -> false)

            if value.IsSome && isVariadic then
                fail next.Pos "`params` cannot follow a parameter with a default value, because a call could mean either one"

            if value.IsSome && nextValue.IsNone then
                fail next.Pos $"`{next.Text}` needs a default value, because the parameter before it has one"

        let result = f.Result |> Option.map this.ResolveVariable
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
                  IsVariadic = (match List.tryLast f.Parameters with Some(Syntax.Parameter(_, true, _, _)) -> true | _ -> false)
                  Parameters = parameters |> List.map (fun (name, t, _) -> name, t)
                  Body = body
                  Result = result
                  IsBeingInferred = false
                  HasMistakes = false }

            infos.Add(info.Id, info)

            match List.tryLast parameters with
            | Some(_, _, Some value) -> info :: make (List.take (parameters.Length - 1) parameters) (FillsIn(info, value))
            | _ -> [ info ]

        match f.Body with
        | Some block -> make parameters (Written block)
        | None -> fail f.Name.Pos $"`{f.Name.Text}` has no body"

    member private this.FunctionsNamed name : FunctionInfo list =
        functions[name] |> Seq.toList |> List.collect (this.Signatures None)

    /// Whether some `implement` block for a type declares a name. This does not need the parameters.
    member private this.HasMethod t name =
        match methods.TryGetValue name with
        | true, list -> list |> Seq.exists (fun (block, _) -> (this.Applies block t).IsSome)
        | _ -> false

    /// The type arguments for which an `implement` block belongs to a type, or `None` if there are none.
    member private this.Applies (block: ImplementBlock) t : (Type * Type) list option =
        let target, parameters, _ = this.Target block
        let ids = parameters |> List.choose (function Parameter(id, _) -> Some id | _ -> None)
        let found = Dictionary()
        learn (set ids) found target t
        let args = found |> Seq.map (fun entry -> entry.Key, entry.Value) |> Map.ofSeq
        let meetsRequirement id = not (comparable.Contains id) || (args.ContainsKey id && hasEquality args[id])

        // The arguments of `List.new()` are still open. The block must leave them open too.
        let openParameters = this.OpenParameters t

        if substitute args target <> t then None
        elif not openParameters.IsEmpty && args |> Map.exists (fun id t -> not (List.contains t openParameters)) then None
        elif openParameters.IsEmpty && not (List.forall meetsRequirement ids) then None
        else
            parameters
            |> List.choose (function
                | Parameter(id, _) as p when not (List.contains args[id] openParameters) -> Some(p, args[id])
                | _ -> None)
            |> Some

    member private this.MethodsOf t name : Candidate list =
        match methods.TryGetValue name with
        | true, list ->
            [ for block, f in list do
                  match this.Applies block t with
                  | Some bound ->
                      for info in this.Signatures (Some block) f do
                          { Info = info; Given = []; Bound = bound }
                  | None -> () ]
        | _ -> []

    member private _.RequireDistinct(infos: FunctionInfo list) =
        for i, info in List.indexed infos do
            /// The names of type parameters make no difference.
            let types (f: FunctionInfo) =
                let args =
                    f.TypeParameters
                    |> List.mapi (fun i p ->
                        match p with
                        | Parameter(id, _) -> id, Parameter(-1 - i, "")
                        | _ -> failwith "this is not a type parameter")
                    |> Map.ofList

                f.Owner |> Option.map (substitute args), f.Parameters |> List.map (snd >> substitute args)

            if infos |> List.take i |> List.exists (fun other -> types other = types info) then
                let types = info.Parameters |> List.map (snd >> typeName) |> String.concat ", "
                fail info.Name.Pos $"there are two functions `{info.Name.Text}({types})`"

    member private this.DeclareName(item: Item) =
        match item.Annotations with
        | a :: _ -> unsupported a.Name.Pos $"`@{a.Name.Text}`"
        | [] -> ()

        let checkTypeName (name: Name) =
            if (numberType name.Text).IsSome || List.contains name.Text [ "bool"; "char"; "string"; "Never" ] then
                fail name.Pos $"`{name.Text}` is a built-in type"

            if types.ContainsKey name.Text || aliases.ContainsKey name.Text then
                fail name.Pos $"`{name.Text}` is already declared"

        let declareType (name: Name) (typeParams: TypeParam list) make =
            checkTypeName name
            let parameters, _ = this.DeclareTypeParams Map.empty typeParams
            types.Add(name.Text, make { Id = newId (); Name = name.Text; Args = parameters })
            typePositions.Add(name.Text, name.Pos)

        match item.Declaration with
        | Struct(name, typeParams, fields) -> declareType name typeParams (fun id -> StructDeclaration(id, typeParams, fields))
        | Enum(name, typeParams, variants) -> declareType name typeParams (fun id -> EnumDeclaration(id, typeParams, variants))
        | Global(isVar, NameBinding name, t, start) ->
            if globals.ContainsKey name.Text then fail name.Pos $"`{name.Text}` is already declared"

            globals.Add(
                name.Text,
                { Name = name
                  IsVar = isVar
                  Annotation = t
                  Start = start
                  Result = None
                  IsBeingInferred = false }
            )
        | Global _ -> unsupported item.Pos "patterns in global variables"
        | Import([ { Text = "std" } ], None) -> stdIsImported <- true
        | Import([ { Text = "std" } ], Some names) ->
            for name in names do
                if stdFunctions.Contains name.Text then imported.Add name.Text |> ignore
                else unsupported name.Pos $"`std.{name.Text}`"
        | Import(path, _) -> unsupported path.Head.Pos "modules other than `std`"
        | FunctionItem f ->
            if not (functions.ContainsKey f.Name.Text) then functions[f.Name.Text] <- ResizeArray()
            functions[f.Name.Text].Add f
        | Implement(typeParams, None, target, Members members) ->
            let block = { TypeParams = typeParams; Target = target; Known = None }

            for m in members do
                match m with
                | FunctionMember([], _, f) ->
                    if not (methods.ContainsKey f.Name.Text) then methods[f.Name.Text] <- ResizeArray()
                    methods[f.Name.Text].Add((block, f))
                | FunctionMember(a :: _, _, _) -> unsupported a.Name.Pos $"`@{a.Name.Text}`"
                | TypeMember(name, _, _) -> fail name.Pos "a member type is only allowed in the implementation of an interface"
        | Implement(_, Some { Kind = PathType([ { Text = "Equal" } ], []) }, _, Automatic) -> ()
        | Module _ -> unsupported item.Pos "nested modules"
        | TypeAlias(name, typeParams, t) ->
            checkTypeName name

            for p in typeParams do
                if not p.Requires.IsEmpty then unsupported p.Name.Pos "requirements in a type alias"

            aliases.Add(name.Text, (typeParams, t))
        | Interface _ -> unsupported item.Pos "interfaces"
        | Implement _ -> unsupported item.Pos "this `implement` block"
        | Extern _ | ExternUnion _ -> unsupported item.Pos "`extern`"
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
        let parameters (id: TypeId) = id.Args |> List.choose (function Parameter(id, _) -> Some id | _ -> None)

        let fields owner index (fields: Field list) =
            for name, group in fields |> List.map _.Name |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"there are two fields `{name}`"

            fieldDefaults[(owner, index)] <- fields |> List.map _.Default
            fields |> List.map (fun f -> { Name = f.Name.Text; Type = this.Resolve f.Type }: FieldLayout)

        match declared with
        | StructDeclaration(id, _, list) ->
            let layout = fields id.Id 0 list
            embedded[id.Id] <- list |> List.indexed |> List.filter (fun (_, f) -> f.IsEmbedded) |> List.map fst

            for i in embedded[id.Id] do
                match withoutConst layout[i].Type with
                | NamedStruct _ -> ()
                | t -> fail list[i].Name.Pos $"only a struct can be embedded, but this is {typeName t}"

            layouts.SetStruct(id.Id, parameters id, layout)
        | EnumDeclaration(id, _, variants) ->
            for name, group in variants |> List.map _.Name |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"there are two variants `{name}`"

            for v in variants do
                match v.Payload with
                | StructPayload list ->
                    match list |> List.tryFind _.IsEmbedded with
                    | Some f -> fail f.Name.Pos "`embed` is only allowed in a struct"
                    | None -> ()
                | _ -> ()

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

                    { Name = v.Name.Text; Fields = contents; HasNames = hasNames })
            )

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
        let rec contains (target: TypeId) seen t =
            match t with
            | TupleOf parts -> parts |> List.exists (contains target seen)
            | ArrayOf(t, _) | Const t -> contains target seen t
            // With other type arguments, a type can contain itself endlessly without repeating a type.
            | NamedStruct id | NamedEnum id when id.Id <> target.Id && List.contains id seen -> false
            | JoinOf types -> types |> List.exists (contains target seen)
            | NamedStruct id -> id.Id = target.Id || anyContains target (id :: seen) (layouts.Struct id)
            | NamedEnum id ->
                id.Id = target.Id || (layouts.Enum id) |> List.exists (fun v -> anyContains target (id :: seen) v.Fields)
            | _ -> false

        and anyContains target seen (fields: FieldLayout list) = fields |> List.exists (fun f -> contains target seen f.Type)

        let containsItself =
            match types[name] with
            | StructDeclaration(id, _, _) -> anyContains id [] (layouts.Struct id)
            | EnumDeclaration(id, _, _) -> (layouts.Enum id) |> List.exists (fun v -> anyContains id [] v.Fields)

        if containsItself then
            fail pos $"`{name}` contains itself, so it would have no fixed size. Store a pointer to it instead"

    /// Default values are checked even if nothing uses them.
    member private this.CheckDefaults declared =
        let check names owner index (layout: FieldLayout list) =
            for f, value in List.zip layout fieldDefaults[(owner, index)] do
                match value with
                | Some value -> withTypeNames names None (fun () -> this.Expect emptyScope f.Type value |> ignore)
                | None -> ()

        match declared with
        | StructDeclaration(id, _, _) -> check (this.TypeNamesOf id) id.Id 0 (layouts.Struct id)
        | EnumDeclaration(id, _, _) ->
            (layouts.Enum id) |> List.iteri (fun i v -> if v.HasNames then check (this.TypeNamesOf id) id.Id i v.Fields)

    member private this.CheckEquality(block: ImplementBlock) =
        let target = block.Target
        let resolved, _, _ = this.Target block

        let fields =
            match resolved with
            | NamedStruct id -> (layouts.Struct id)
            | NamedEnum id -> (layouts.Enum id) |> List.collect _.Fields
            | t -> fail target.Pos $"{typeName t} already implements `Equal`"

        match fields |> List.tryFind (fun f -> not (hasEquality f.Type)) with
        | Some f -> fail target.Pos $"`Equal` cannot be automatic here, because the type of `{f.Name}` ({typeName f.Type}) does not implement it"
        | None -> ()

    member this.Run() : Result<TypedProgram, Diagnostic list> =
        /// Reports the mistakes of each item, and goes on with the next one.
        let forEach (items: 'a seq) action =
            for item in items do
                try
                    action item
                with Failed _ | AlreadyReported as mistake ->
                    report mistake

        let isClean () = errors.Count = 0
        let failed () = Error(errors |> Seq.sortBy _.Pos |> Seq.toList)

        // Every program contains these two enums.
        let name text : Name = { Text = text; Pos = 0 }
        let typeParam text : TypeParam = { Name = name text; Requires = [] }
        let variant text payload : EnumVariant = { Name = name text; Payload = payload }
        let contents text = TuplePayload [ { Kind = PathType([ name text ], []); Pos = 0 } ]

        let declareEnum (id: int) text parameters variants =
            let parameters = List.map typeParam parameters
            let args, _ = this.DeclareTypeParams Map.empty parameters
            types.Add(text, EnumDeclaration({ Id = id; Name = text; Args = args }, parameters, variants))
            withEquality.Add(id, args |> List.map (fun _ -> true))

        declareEnum optionId "Option" [ "T" ] [ variant "Some" (contents "T"); variant "None" NoPayload ]
        declareEnum resultId "Result" [ "T"; "E" ] [ variant "Ok" (contents "T"); variant "Err" (contents "E") ]

        // Each step needs the results of the ones before it, for every declaration of the file.
        forEach items this.DeclareName
        if isClean () then forEach types.Values this.Layout

        if isClean () then
            let named =
                items
                |> List.choose (fun item ->
                    match item.Declaration with
                    | Struct(name, _, _) | Enum(name, _, _) -> Some(name.Text, name.Pos)
                    | _ -> None)

            forEach named this.CheckSize

            if isClean () then
                forEach types.Values (function
                    | StructDeclaration(id, _, _) -> this.CheckEmbedding id
                    | EnumDeclaration _ -> ())

        if isClean () then
            let equalities =
                items
                |> List.choose (fun item ->
                    match item.Declaration with
                    | Implement(typeParams, Some _, target, _) -> Some { TypeParams = typeParams; Target = target; Known = None }
                    | _ -> None)

            forEach equalities (fun block ->
                match this.Target block with
                | (NamedStruct id | NamedEnum id), parameters, _ ->
                    if id.Args <> parameters then
                        unsupported block.Target.Pos "an implementation of `Equal` for only some type arguments"

                    let needed = parameters |> List.map (function Parameter(id, _) -> comparable.Contains id | _ -> false)

                    if not (withEquality.TryAdd(id.Id, needed)) then
                        fail block.Target.Pos $"`{id.Name}` implements `Equal` twice"
                | _ -> ())

            forEach equalities this.CheckEquality

            forEach items (fun item ->
                match item.Declaration with
                | FunctionItem f ->
                    if types.ContainsKey f.Name.Text || aliases.ContainsKey f.Name.Text || globals.ContainsKey f.Name.Text then
                        fail f.Name.Pos $"`{f.Name.Text}` is already declared"

                | Global(_, NameBinding name, _, _) when types.ContainsKey name.Text ->
                    fail name.Pos $"`{name.Text}` is already declared"
                | _ -> ())

            forEach functions.Keys (fun name -> this.FunctionsNamed name |> this.RequireDistinct)

            forEach methods (fun entry ->
                for block, _ in entry.Value do
                    let t, _, _ = this.Target block

                    match t with
                    | NamedEnum id when (layouts.Enum id) |> List.exists (fun v -> v.Name = entry.Key) ->
                        fail (snd entry.Value[0]).Name.Pos $"`{id.Name}` already has a variant `{entry.Key}`"
                    | _ -> ()

                entry.Value |> Seq.toList |> List.collect (fun (block, f) -> this.Signatures (Some block) f) |> this.RequireDistinct)

            forEach aliases (fun entry ->
                let parameters, _ = entry.Value

                if parameters.IsEmpty then
                    let pos = (snd entry.Value).Pos
                    this.NamedType pos entry.Key [] |> ignore)

        if isClean () then
            match functions.TryGetValue "main" with
            | true, mains when mains.Count = 1 && mains[0].Parameters.IsEmpty && mains[0].TypeParams.IsEmpty -> ()
            | true, mains -> report (Failed { Pos = mains[0].Name.Pos; Message = "a program has one `main`, which takes no parameters" })
            | _ -> report (Failed { Pos = 0; Message = "the program has no function `main`" })

        if not (isClean ()) then
            failed ()
        else
            forEach types.Values this.CheckDefaults
            let globals = globals.Values |> Seq.toList |> List.map (fun g -> this.Global g.Name.Pos g)
            for id in Seq.toList infos.Keys do
                this.CheckedFunction id |> ignore

            let main = (this.FunctionsNamed "main").Head

            match main.Result with
            | Some(UnitType | NeverType) | None -> ()
            | Some(Outcome((UnitType | NeverType), (IntegerType _ | FloatingType _ | BoolType | CharType | StringType))) -> ()
            | Some(Outcome((UnitType | NeverType), error)) ->
                forEach [ main ] (fun main -> unsupported main.Name.Pos $"a `main` that can fail with {typeName error}")
            | Some t ->
                report (Failed { Pos = main.Name.Pos; Message = $"`main` returns {typeName t}, but it must return nothing or a Result<(), E>" })

            if isClean () then
                let whole = [ for entry in infos do if entry.Value.TypeParameters.IsEmpty then entry.Key ]
                instances.Program(whole, globals, layouts, main.Id) |> Result.mapError List.singleton
            else
                failed ()

/// `lineOf` gives the line of a position.
let check (options: Options) lineOf (items: Item list) : Result<TypedProgram, Diagnostic list> =
    Checker(items, options, lineOf).Run()
