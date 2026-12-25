/// Finds the type of everything, and reports programs that break a rule.
///
/// The parser accepts the whole language. This stage reports a feature that it does not support yet with `unsupported`.
module CatLang.Checker

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed
open CatLang.Evaluate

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
let private convertsTo from target =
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
    | _ -> false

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
      Parameters: (Name * Type) list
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
    | StructDeclaration of TypeId * Field list
    | EnumDeclaration of TypeId * EnumVariant list

type private Loop = { Id: LoopId; Label: string option }

/// What the code around an expression means for it.
type private Scope =
    { Variables: Map<string, Variable>
      Loops: Loop list
      Unchecked: bool
      /// A deferred statement cannot leave itself.
      IsDeferred: bool }

type private Checker(items: Item list, options: Options, lineOf: Pos -> int) as this =
    let errors = ResizeArray<Diagnostic>()
    let functions = Dictionary<string, ResizeArray<Function>>()
    /// Every function of an `implement` block, by its name.
    let methods = Dictionary<string, ResizeArray<TypeExpr * Function>>()
    /// The parameters of a function are resolved when it is first needed: they can contain an array, whose length can
    /// need other functions. A function with default values has several entries.
    let signatures = Dictionary<Function, FunctionInfo list>(HashIdentity.Reference)
    let unfinishedSignatures = HashSet<Function>(HashIdentity.Reference)
    let infos = Dictionary<int, FunctionInfo>()
    let checkedFunctions = Dictionary<int, TypedFunction option>()
    let globals = Dictionary<string, GlobalInfo>()
    let types = Dictionary<string, DeclaredType>()
    let typePositions = Dictionary<string, Pos>()
    let layouts = Layouts(fun id -> this.LoadLayout id)
    let unfinishedLayouts = HashSet<int>()
    /// The fields that are marked with `embed`, by the id of the struct.
    let embedded = Dictionary<int, int list>()
    /// The default values of fields, by the id of the struct, or of the enum and the number of the variant.
    let fieldDefaults = Dictionary<int * int, Expr option list>()
    let withEquality = HashSet<int>()
    let imported = HashSet<string>()
    let mutable stdIsImported = false
    let mutable nextId = 0

    // The function whose body is being checked.
    let mutable expectedResult: Type option = None
    let mutable selfType: Type option = None
    /// The local variables around a type. The length of an array cannot use them.
    let mutable surrounding: Map<string, Variable> = Map.empty
    let returnTypes = ResizeArray<Type * Pos>()

    let newId () =
        nextId <- nextId + 1
        nextId

    let report mistake =
        match mistake with
        | Failed d when not (errors.Contains d) -> errors.Add d
        | _ -> ()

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

    let convert (e: TypedExpr) target =
        let target = withoutConst target

        if e.Type = target then
            e
        elif convertsTo e.Type target then
            typed (Convert e) target e.Pos
        else
            let hint =
                match e.Type, target with
                | (IntegerType _ | FloatingType _), FloatingType _ -> $". Write `{typeName target}(...)` to round it"
                | (IntegerType _ | FloatingType _), IntegerType _ -> $". Write `as! {typeName target}` if it always fits"
                | ArrayOf(a, _), SliceOf(b, _) when a = b -> ". Add `[..]` to take a slice of the array"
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
        | NamedStruct id | NamedEnum id -> withEquality.Contains id.Id
        | Const t -> hasEquality t

    /// The enum and its variant that `Direction.North` or `.North` names.
    let findVariant pos (id: TypeId) (name: Name) =
        let variants = (layouts.Enum id.Id)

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
        | Part(inner, _) | Contents(inner, _, _) | Follow inner | Constant inner -> isSimplePlace inner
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

    let evaluator =
        lazy
            Evaluator(
                { Layouts = layouts
                  Function = fun id -> this.CheckedFunction id
                  Global = fun v -> this.TypedGlobalOf v },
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
        | PathType([ name ], []) ->
            match name.Text, numberType name.Text with
            | _, Some t -> t
            | "bool", _ -> BoolType
            | "string", _ -> StringType
            | "Never", _ -> NeverType
            | "char", _ -> CharType
            | other, _ ->
                match types.TryGetValue other with
                | true, StructDeclaration(id, _) -> NamedStruct id
                | true, EnumDeclaration(id, _) -> NamedEnum id
                | _ -> fail t.Pos $"there is no type `{other}`"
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
        | OptionType _ -> unsupported t.Pos "options"
        | FunctionType _ -> unsupported t.Pos "function types"
        | JoinType _ -> unsupported t.Pos "type joins"
        | PathType _ | SelfType _ -> unsupported t.Pos "this type"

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
        let length = this.Outside(fun () -> this.Expect emptyScope (IntegerType USize) e)

        match evaluator.Value.Number length with
        | Ok n when n <= 2147483647I -> int n
        | Ok n -> fail e.Pos $"an array of {n} elements is too large"
        | Error(pos, reason) ->
            if reason = "" then raise AlreadyReported
            fail e.Pos $"this length cannot be computed during compilation: {reason} (line {lineOf pos})"

    /// The type that an expression names, unless a variable hides it.
    member private _.TypeNamed (scope: Scope) (e: Expr) : Type option =
        match e.Kind with
        | Name name when not (scope.Variables.ContainsKey name) ->
            match name, types.TryGetValue name with
            | _, (true, StructDeclaration(id, _)) -> Some(NamedStruct id)
            | _, (true, EnumDeclaration(id, _)) -> Some(NamedEnum id)
            | "bool", _ -> Some BoolType
            | "char", _ -> Some CharType
            | "string", _ -> Some StringType
            | _ -> numberType name
        | SelfTypeValue -> selfType
        | _ -> None

    /// The enum whose variant `owner.name` names.
    member private this.VariantOwner scope owner (name: Name) =
        match this.TypeNamed scope owner with
        | Some(NamedEnum id) when (layouts.Enum id.Id) |> List.exists (fun v -> v.Name = name.Text) -> Some id
        | Some(NamedEnum id) when not (this.HasMethod (NamedEnum id) name.Text) -> Some id
        | _ -> None

    /// The way to a field: one step if it belongs to the struct, and more if it comes from an embedded struct.
    member private this.FindField (id: TypeId) name : (int * Type) list option =
        let fields = layouts.Struct id.Id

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

            returnTypes.Add(value.Type, value.Pos)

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
        | Fallback _ | Propagate _ | Force _ -> unsupported e.Pos "options and results"
        | Access({ Kind = Name owner }, name) when (numberType owner).IsSome ->
            unsupported name.Pos $"`{owner}.{name.Text}`"
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope e.Pos (this.VariantOwner scope owner name).Value name None
        | Access(value, name) -> this.Field (this.Infer scope None value) name e.Pos
        | StructValue(owner, fields) -> this.StructValue scope false expected e.Pos owner fields
        | TypeArgs _ -> unsupported e.Pos "type arguments"
        | Closure _ -> unsupported e.Pos "closures"
        | Elided -> fail e.Pos "`...` is only allowed in documentation"

    /// Checks an expression that must have a type.
    member private this.Expect scope target e : TypedExpr = convert (this.Infer scope (Some target) e) target

    /// Checks an argument, or the starting value of a variable. Only there does an array literal become a slice.
    member private this.ExpectStart scope target (e: Expr) : TypedExpr =
        match e.Kind, withoutConst target with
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
        if not isChecked then unsupported pos "`as`, which gives an option"
        let value = this.Infer scope None value

        match value.Type, target with
        | (IntegerType _ | FloatingType _), (IntegerType _ | FloatingType _) ->
            typed (CheckedCast(value, not scope.Unchecked)) target pos
        | (PointerTo _ | SliceOf _), _
        | _, (PointerTo _ | SliceOf _) -> unsupported pos "casts of pointers"
        | from, _ -> fail pos $"{typeName from} cannot be cast to {typeName target}"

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

        if subject.Type = NeverType then
            nothing
        else
            match pattern.Kind, subject.Type with
            | NamePattern(true, name, None), _ ->
                let pointer = addressOf subject
                None, [ newVariable name pointer.Type false, pointer ], Coverage.Anything
            | NamePattern(_, _, Some _), _ -> unsupported pos "type joins"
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
            | ShortVariantPattern _, PointerTo _ -> fail pos "this is a pointer. Add `*` before the value to look behind it"
            | ShortVariantPattern(name, _), t -> fail pos $"{typeName t} has no variant `{name.Text}`"
            | PathPattern(_, _), PointerTo _ -> fail pos "this is a pointer. Add `*` before the value to look behind it"
            | PathPattern([ owner; name ], payload), NamedEnum id when owner.Text = id.Name -> variant id name payload
            | PathPattern([ owner ], Some(Fields fields)), NamedStruct id when owner.Text = id.Name ->
                let layout = (layouts.Struct id.Id)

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
        match expected with
        | Some(NamedEnum id) -> this.BuildVariant scope pos id { Text = name; Pos = pos } contents
        | Some NeverType -> typed UnitValue NeverType pos
        | Some t -> fail pos $"expected {typeName t}, so `.{name}` cannot be a variant here"
        | None -> fail pos $"the type of `.{name}` is not known here. Write the name of the enum before it"

    /// Builds a variant. `contents` is missing for `Direction.North`.
    member private this.BuildVariant scope pos (id: TypeId) name (contents: Choice<Expr list, (Name * Expr option) list> option) =
        let i, layout = findVariant name.Pos id name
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
            | Some(Choice2Of2 fields) -> this.FieldValues scope false pos full layout.Fields fieldDefaults[id.Id, i] fields

        typed (BuildVariant(i, parts)) (NamedEnum id) pos

    /// The values of all fields: first the ones that are written, and then the default values of the others.
    /// `isStart` tells whether the struct value is an argument or a starting value, so that its fields can use temporary
    /// storage as well.
    member private this.FieldValues scope isStart pos owner (layout: FieldLayout list) (defaults: Expr option list) fields =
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

        values @ (rest |> List.map (fun (i, (f, value)) -> i, this.Expect emptyScope f.Type value.Value))

    member private this.StructValue scope isStart expected pos owner fields =
        match owner.Kind with
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice2Of2 fields))
        | Access(inner, name) when (this.VariantOwner scope inner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope inner name).Value name (Some(Choice2Of2 fields))
        | Name _ | SelfTypeValue ->
            match this.TypeNamed scope owner, owner.Kind with
            | Some(NamedStruct id), _ ->
                let layout = layouts.Struct id.Id
                let values = this.FieldValues scope isStart pos id.Name layout fieldDefaults[id.Id, 0] fields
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

        match callee.Kind with
        | Name name when scope.Variables.ContainsKey name -> unsupported callee.Pos "calling a value"
        | Name name when functions.ContainsKey name -> 
            this.CallOverloaded scope pos name (this.FunctionsNamed name |> List.map (fun f -> f, [])) args
        | Name name when globals.ContainsKey name -> unsupported callee.Pos "calling a value"
        | Variant name -> this.ShortVariant scope expected pos name (Some(Choice1Of2 args))
        | Access(owner, name) when (this.VariantOwner scope owner name).IsSome ->
            this.BuildVariant scope pos (this.VariantOwner scope owner name).Value name (Some(Choice1Of2 args))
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
            | candidates -> this.CallOverloaded scope pos name.Text (candidates |> List.map (fun f -> f, [])) args
        | Access(value, name) -> this.CallMethod scope pos (this.Infer scope None value) name args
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
            | TupleOf _ | NamedStruct _ | NamedEnum _ | PointerTo _ | SliceOf _ | ArrayOf _ ->
                unsupported arg.Pos $"printing a value of type {typeName value.Type}"
            | Const _ -> failwith "an expression has no `const` type"
            | IntegerType _ | FloatingType _ | BoolType | CharType | StringType -> typed (Print(value, (name = "print_error"), (name <> "print_part"))) UnitType pos
        | _ -> fail pos $"`{name}` takes 1 argument, but this call has {args.Length}"

    /// Calls a method on a value, or on what a pointer refers to.
    member private this.CallMethod scope pos (value: TypedExpr) (name: Name) args =
        let receiver = throughPointer value

        let noArguments make =
            if List.isEmpty args then make ()
            else fail pos $"`{name.Text}` takes no arguments, but this call has {args.Length}"

        match receiver.Type, name.Text with
        | NeverType, _ -> receiver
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
                        let fields = layouts.Struct id.Id
                        embedded[id.Id] |> List.collect (fun i -> find (placeOf (Part(receiver, i)) fields[i].Type pos))
                    | _ -> []

                (this.MethodsOf receiver.Type name.Text |> List.map (fun f -> f, receiver)) @ inherited

            let found = find receiver

            if found.IsEmpty then
                match t with
                | NamedStruct id when (this.FindField id name.Text).IsSome -> unsupported pos "calling a value"
                | _ -> fail name.Pos $"{typeName t} has no method `{name.Text}`"

            match found |> List.filter (fun (f, _) -> f.IsMethod) with
            | [] -> fail name.Pos $"`{name.Text}` has no parameter `self`. Call it as `{typeName t}.{name.Text}(...)`"
            | methods ->
                let adapted =
                    methods
                    |> List.choose (fun (f, receiver) ->
                        match snd f.Parameters.Head with
                        | PointerTo(target, isConst) when target = receiver.Type ->
                            if isConst then Some(f, [ convert (addressOf (asPlace receiver)) (PointerTo(target, true)) ])
                            elif isPlace receiver && (obstacle receiver).IsNone then Some(f, [ addressOf receiver ])
                            else None
                        | _ -> Some(f, [ receiver ]))

                if adapted.IsEmpty then
                    if not (isPlace receiver) then
                        fail pos $"`{name.Text}` can change its value, but this one has no variable. Store it with `var` first"
                    else
                        fail pos $"`{name.Text}` can change its value, but {(obstacle receiver).Value}"

                this.CallOverloaded scope pos name.Text adapted args

    /// Selects one of several functions with the same name. Each candidate comes with the arguments that are known already.
    member private this.CallOverloaded scope pos name (candidates: (FunctionInfo * TypedExpr list) list) args =
        let call (f: FunctionInfo, given) args = typed (CallFunction(f.Id, given @ args)) (this.ResultOf pos f) pos
        /// The parameters that the written arguments belong to.
        let rest (f: FunctionInfo, given: TypedExpr list) = List.skip given.Length f.Parameters

        match candidates |> List.filter (fun f -> (rest f).Length = args.Length) with
        | [] ->
            let counts = candidates |> List.map (fun f -> (rest f).Length) |> List.distinct |> List.sort

            let takes =
                match counts with
                | [ one ] -> quantity one "argument"
                | _ -> $"""{counts |> List.map string |> String.concat " or "} arguments"""

            fail pos $"`{name}` takes {takes}, but this call has {args.Length}"
        | [ f ] -> call f (List.map2 (fun (_, t) arg -> this.ExpectStart scope t arg) (rest f) args)
        | candidates ->
            // Literals and short variants depend on the parameter. Everything else has one type for all candidates.
            let known =
                args
                |> List.map (fun arg ->
                    match arg.Kind with
                    | Array _ | Uninit -> None
                    | _ when isShortVariant arg -> None
                    | _ -> Some(this.InferStart scope None arg))

            /// Whether an argument that depends on its context can have this type.
            let adapts t arg =
                let count = errors.Count

                try
                    let ok = convertsTo (this.ExpectStart scope t arg).Type t && errors.Count = count
                    errors.RemoveRange(count, errors.Count - count)
                    ok
                with Failed _ | AlreadyReported ->
                    errors.RemoveRange(count, errors.Count - count)
                    false

            let accepts canAdapt f =
                List.zip3 (rest f) args known
                |> List.forall (fun ((_, t), arg, known) ->
                    match known with
                    | Some value when convertsTo value.Type t -> true
                    | Some _ -> canAdapt && isFlexible arg && adapts t arg
                    | None -> adapts t arg)

            // A literal has its usual type if some function accepts that.
            let applicable =
                match candidates |> List.filter (accepts false) with
                | [] -> candidates |> List.filter (accepts true)
                | some -> some

            let isMoreSpecific (a: FunctionInfo, _) (b: FunctionInfo, _) =
                let fits (_, t) (_, u) =
                    match t, u with
                    // Only a literal is accepted by both, and the array accepts only the ones with its own length.
                    | ArrayOf(a, _), SliceOf(b, _) -> a = b
                    | _ -> convertsTo t u

                List.forall2 fits a.Parameters b.Parameters

            match applicable |> List.filter (fun f -> applicable |> List.forall (isMoreSpecific f)) with
            | [ f ] ->
                List.zip3 (rest f) args known
                |> List.map (fun ((_, t), arg, known) ->
                    match known with
                    | Some value when convertsTo value.Type t -> convert value t
                    | _ -> this.ExpectStart scope t arg)
                |> call f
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
                | Defer(true, _) -> unsupported statement.Pos "`errdefer`"
                | Defer(false, inner) ->
                    let scope = { scope with Loops = []; IsDeferred = true }

                    let inner =
                        match inner.Kind with
                        | Assign(target, op, value) -> this.Assign scope target op value
                        | ExprStatement e -> Evaluate(this.Unused scope e)
                        | _ -> failwith "the parser allows only these after `defer`"

                    result.Add(Deferred inner)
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
        this.Statements scope block.Statements (fun scope e -> this.Infer scope expected e) block.End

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
        expectedResult <- None
        selfType <- None
        returnTypes.Clear()

        try
            let result = check ()
            if returnTypes.Count > 0 then fail (snd returnTypes[0]) "`return` is only allowed inside a function"
            result
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    // --- Functions ---

    member private this.CheckBody (f: FunctionInfo) (result: Type option) =
        let parameters = f.Parameters |> List.map (fun (name, t) -> newVariable name t false)
        let scope = List.fold bind emptyScope parameters

        // Another function can be inferred while the body of this one is being checked.
        let outerResult, outerSelf, outerReturns = expectedResult, selfType, returnTypes.ToArray()
        expectedResult <- result
        selfType <- f.Owner
        returnTypes.Clear()

        try
            let body =
                match f.Body with
                | Written block -> this.Block scope result block
                | FillsIn(target, value) ->
                    let given = parameters |> List.map (fun p -> typed (Read p) p.Type value.Pos)
                    let last = this.ExpectStart scope (snd (List.last target.Parameters)) value
                    typed (CallFunction(target.Id, given @ [ last ])) (this.ResultOf value.Pos target) value.Pos

            parameters, body, returnTypes.ToArray()
        finally
            expectedResult <- outerResult
            selfType <- outerSelf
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

                    Seq.fold common body.Type returns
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
                      Parameters = parameters
                      Result = result
                      Body = convert body result }
        with Failed _ | AlreadyReported as mistake ->
            report mistake
            None

    // --- Declarations ---

    /// The functions that a declaration stands for: itself, and one more for each default value.
    member private this.Signatures (owner: Type option) (f: Function) : FunctionInfo list =
        match signatures.TryGetValue f with
        | true, infos -> infos
        | _ ->
            if not (unfinishedSignatures.Add f) then
                fail f.Name.Pos $"the parameters of `{f.Name.Text}` depend on the function itself"

            let outerSelf = selfType
            selfType <- owner

            try
                let found = this.MakeSignatures owner f
                signatures[f] <- found
                found
            finally
                selfType <- outerSelf
                unfinishedSignatures.Remove f |> ignore

    member private this.MakeSignatures owner (f: Function) =
        if not f.TypeParams.IsEmpty then unsupported f.Name.Pos "generic functions"

        let parameters =
            f.Parameters
            |> List.mapi (fun i parameter ->
                match parameter, owner with
                | Parameter(name, false, t, value), _ -> name, this.ResolveVariable t, value
                | Parameter(name, true, _, _), _ -> unsupported name.Pos "`params`"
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
        | true, list -> list |> Seq.exists (fun (target, _) -> this.Resolve target = t)
        | _ -> false

    member private this.MethodsOf t name : FunctionInfo list =
        match methods.TryGetValue name with
        | true, list ->
            list
            |> Seq.toList
            |> List.filter (fun (target, _) -> this.Resolve target = t)
            |> List.collect (fun (_, f) -> this.Signatures (Some t) f)
        | _ -> []

    member private _.RequireDistinct(infos: FunctionInfo list) =
        for i, info in List.indexed infos do
            let types (f: FunctionInfo) = f.Parameters |> List.map snd

            if infos |> List.take i |> List.exists (fun other -> types other = types info) then
                let types = types info |> List.map typeName |> String.concat ", "
                fail info.Name.Pos $"there are two functions `{info.Name.Text}({types})`"

    member private _.DeclareName(item: Item) =
        match item.Annotations with
        | a :: _ -> unsupported a.Name.Pos $"`@{a.Name.Text}`"
        | [] -> ()

        let declareType (name: Name) (typeParams: TypeParam list) make =
            if not typeParams.IsEmpty then unsupported name.Pos "generic types"

            if (numberType name.Text).IsSome || List.contains name.Text [ "bool"; "char"; "string"; "Never" ] then
                fail name.Pos $"`{name.Text}` is a built-in type"

            if types.ContainsKey name.Text then fail name.Pos $"`{name.Text}` is already declared"
            types.Add(name.Text, make { Id = newId (); Name = name.Text })
            typePositions.Add(name.Text, name.Pos)

        match item.Declaration with
        | Struct(name, typeParams, fields) -> declareType name typeParams (fun id -> StructDeclaration(id, fields))
        | Enum(name, typeParams, variants) -> declareType name typeParams (fun id -> EnumDeclaration(id, variants))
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
        | Implement([], None, target, Members members) ->
            for m in members do
                match m with
                | FunctionMember([], _, f) ->
                    if not (methods.ContainsKey f.Name.Text) then methods[f.Name.Text] <- ResizeArray()
                    methods[f.Name.Text].Add((target, f))
                | FunctionMember(a :: _, _, _) -> unsupported a.Name.Pos $"`@{a.Name.Text}`"
                | TypeMember(name, _, _) -> fail name.Pos "a member type is only allowed in the implementation of an interface"
        | Implement(_, Some { Kind = PathType([ { Text = "Equal" } ], []) }, _, Automatic) -> ()
        | Module _ -> unsupported item.Pos "nested modules"
        | TypeAlias _ -> unsupported item.Pos "type aliases"
        | Interface _ -> unsupported item.Pos "interfaces"
        | Implement _ -> unsupported item.Pos "this `implement` block"
        | Extern _ | ExternUnion _ -> unsupported item.Pos "`extern`"
        | ElidedItem -> fail item.Pos "`...` is only allowed in documentation"

    /// Finds the contents of a type that is needed before its turn.
    member private this.LoadLayout id =
        types.Values
        |> Seq.find (function
            | StructDeclaration(t, _) | EnumDeclaration(t, _) -> t.Id = id)
        |> this.Layout

    /// Finds the types of the fields of a declared type.
    member private this.Layout declared =
        let id, pos =
            match declared with
            | StructDeclaration(id, _) | EnumDeclaration(id, _) -> id, typePositions[id.Name]

        if not (layouts.IsKnown id.Id) then
            if not (unfinishedLayouts.Add id.Id) then fail pos $"the contents of `{id.Name}` depend on themselves"

            try
                this.MakeLayout declared
            finally
                unfinishedLayouts.Remove id.Id |> ignore

    member private this.MakeLayout declared =
        let fields owner index (fields: Field list) =
            for name, group in fields |> List.map _.Name |> List.groupBy _.Text do
                if group.Length > 1 then fail group[1].Pos $"there are two fields `{name}`"

            fieldDefaults[(owner, index)] <- fields |> List.map _.Default
            fields |> List.map (fun f -> { Name = f.Name.Text; Type = this.Resolve f.Type }: FieldLayout)

        match declared with
        | StructDeclaration(id, list) ->
            let layout = fields id.Id 0 list
            embedded[id.Id] <- list |> List.indexed |> List.filter (fun (_, f) -> f.IsEmbedded) |> List.map fst

            for i in embedded[id.Id] do
                match withoutConst layout[i].Type with
                | NamedStruct _ -> ()
                | t -> fail list[i].Name.Pos $"only a struct can be embedded, but this is {typeName t}"

            layouts.SetStruct(id.Id, layout)
        | EnumDeclaration(id, variants) ->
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
            layouts.Struct id.Id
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
            | NamedStruct id | NamedEnum id when List.contains id seen -> false
            | NamedStruct id -> id = target || anyContains target (id :: seen) (layouts.Struct id.Id)
            | NamedEnum id ->
                id = target || (layouts.Enum id.Id) |> List.exists (fun v -> anyContains target (id :: seen) v.Fields)
            | _ -> false

        and anyContains target seen (fields: FieldLayout list) = fields |> List.exists (fun f -> contains target seen f.Type)

        let containsItself =
            match types[name] with
            | StructDeclaration(id, _) -> anyContains id [] (layouts.Struct id.Id)
            | EnumDeclaration(id, _) -> (layouts.Enum id.Id) |> List.exists (fun v -> anyContains id [] v.Fields)

        if containsItself then
            fail pos $"`{name}` contains itself, so it would have no fixed size. Store a pointer to it instead"

    /// Default values are checked even if nothing uses them.
    member private this.CheckDefaults declared =
        let check owner index (layout: FieldLayout list) =
            for f, value in List.zip layout fieldDefaults[(owner, index)] do
                match value with
                | Some value -> this.Expect emptyScope f.Type value |> ignore
                | None -> ()

        match declared with
        | StructDeclaration(id, _) -> check id.Id 0 (layouts.Struct id.Id)
        | EnumDeclaration(id, _) ->
            (layouts.Enum id.Id) |> List.iteri (fun i v -> if v.HasNames then check id.Id i v.Fields)

    member private this.CheckEquality(target: TypeExpr) =
        let fields =
            match this.Resolve target with
            | NamedStruct id -> (layouts.Struct id.Id)
            | NamedEnum id -> (layouts.Enum id.Id) |> List.collect _.Fields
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
                    | StructDeclaration(id, _) -> this.CheckEmbedding id
                    | EnumDeclaration _ -> ())

        if isClean () then
            let equalities =
                items
                |> List.choose (fun item ->
                    match item.Declaration with
                    | Implement(_, Some _, target, _) -> Some target
                    | _ -> None)

            forEach equalities (fun target ->
                match this.Resolve target with
                | NamedStruct id | NamedEnum id when not (withEquality.Add id.Id) ->
                    fail target.Pos $"`{id.Name}` implements `Equal` twice"
                | _ -> ())

            forEach equalities this.CheckEquality

            forEach items (fun item ->
                match item.Declaration with
                | FunctionItem f ->
                    if types.ContainsKey f.Name.Text || globals.ContainsKey f.Name.Text then
                        fail f.Name.Pos $"`{f.Name.Text}` is already declared"

                | Global(_, NameBinding name, _, _) when types.ContainsKey name.Text ->
                    fail name.Pos $"`{name.Text}` is already declared"
                | _ -> ())

            forEach functions.Keys (fun name -> this.FunctionsNamed name |> this.RequireDistinct)

            forEach methods (fun entry ->
                let targets = entry.Value |> Seq.map (fun (target, _) -> this.Resolve target) |> Seq.distinct |> Seq.toList

                for t in targets do
                    match t with
                    | NamedEnum id when (layouts.Enum id.Id) |> List.exists (fun v -> v.Name = entry.Key) ->
                        fail (snd entry.Value[0]).Name.Pos $"`{id.Name}` already has a variant `{entry.Key}`"
                    | _ -> ()

                    this.MethodsOf t entry.Key |> this.RequireDistinct)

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
            let checkedFunctions = infos.Keys |> Seq.toList |> List.choose this.CheckedFunction
            let main = (this.FunctionsNamed "main").Head

            match main.Result with
            | Some(UnitType | NeverType) | None -> ()
            | Some t -> report (Failed { Pos = main.Name.Pos; Message = $"`main` returns {typeName t}, but it must return nothing" })

            if isClean () then
                Ok
                    { Functions = checkedFunctions
                      Globals = globals
                      Layouts = layouts
                      Main = main.Id }
            else
                failed ()

/// `lineOf` gives the line of a position.
let check (options: Options) lineOf (items: Item list) : Result<TypedProgram, Diagnostic list> =
    Checker(items, options, lineOf).Run()
