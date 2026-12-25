/// Finds the type of everything, and reports programs that break a rule.
///
/// The parser accepts the whole language. This stage reports a feature that it does not support yet with `unsupported`.
module CatLang.Checker

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed

type Options = { CheckOverflow: bool; IsRelease: bool }

exception private Failed of Diagnostic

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
    match from, target with
    | _ when from = target -> true
    | NeverType, _ -> true
    | IntegerType a, IntegerType b -> integerFits a b
    | IntegerType a, FloatingType F32 -> a <> USize && bits a <= 16
    | IntegerType a, FloatingType F64 -> a <> USize && bits a <= 32
    | FloatingType F32, FloatingType F64 -> true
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

let private quantity count what = if count = 1 then $"1 {what}" else $"{count} {what}s"

// --- State ---

type private FunctionInfo =
    { Id: int
      Syntax: Function
      Parameters: (Name * Type) list
      /// Known from the start if it is written, and otherwise after the body has been checked.
      mutable Result: Type option
      mutable IsBeingInferred: bool
      /// Its mistakes have been reported already, while its return type was inferred.
      mutable HasMistakes: bool }

type private Loop = { Id: LoopId; Label: string option }

/// What the code around an expression means for it.
type private Scope =
    { Variables: Map<string, Variable>
      Loops: Loop list
      Unchecked: bool }

type private Checker(items: Item list, options: Options) =
    let errors = ResizeArray<Diagnostic>()
    let functions = Dictionary<string, FunctionInfo>()
    let imported = HashSet<string>()
    let mutable stdIsImported = false
    let mutable nextId = 0

    // The function whose body is being checked.
    let mutable expectedResult: Type option = None
    let returnTypes = ResizeArray<Type * Pos>()

    let newId () =
        nextId <- nextId + 1
        nextId

    let report (d: Diagnostic) = if not (errors.Contains d) then errors.Add d

    let typed kind t pos : TypedExpr = { Kind = kind; Type = t; Pos = pos }
    let unitAt pos = typed UnitValue UnitType pos

    let newVariable (name: Name) t canChange : Variable =
        { Id = newId (); Name = name.Text; Type = t; CanChange = canChange }

    let bind (scope: Scope) (v: Variable) =
        if v.Name = "_" then scope else { scope with Variables = scope.Variables.Add(v.Name, v) }

    let rec resolve (t: TypeExpr) : Type =
        match t.Kind with
        | PathType([ name ], []) ->
            match name.Text, numberType name.Text with
            | _, Some t -> t
            | "bool", _ -> BoolType
            | "string", _ -> StringType
            | "Never", _ -> NeverType
            | "char", _ -> unsupported t.Pos "`char`"
            | other, _ -> fail t.Pos $"there is no type `{other}`"
        | TupleType [] -> UnitType
        | TupleType _ -> unsupported t.Pos "tuples"
        | ConstType inner -> resolve inner
        | PointerType _ -> unsupported t.Pos "pointers"
        | DynType _ -> unsupported t.Pos "`dyn`"
        | OptionType _ -> unsupported t.Pos "options"
        | SliceType _ | ArrayType _ -> unsupported t.Pos "arrays and slices"
        | FunctionType _ -> unsupported t.Pos "function types"
        | JoinType _ -> unsupported t.Pos "type joins"
        | SelfType _ -> unsupported t.Pos "`Self`"
        | PathType _ -> unsupported t.Pos "this type"

    let convert (e: TypedExpr) target =
        if e.Type = target then
            e
        elif convertsTo e.Type target then
            typed (Convert e) target e.Pos
        else
            let hint =
                match e.Type, target with
                | (IntegerType _ | FloatingType _), FloatingType _ -> $". Write `{typeName target}(...)` to round it"
                | (IntegerType _ | FloatingType _), IntegerType _ -> $". Write `as! {typeName target}` if it always fits"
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

    let overflow (scope: Scope) op =
        match op with
        | WrapAdd | WrapSub | WrapMul -> Wraps
        | _ -> if options.CheckOverflow && not scope.Unchecked then Checked else Wraps

    let findLoop (scope: Scope) pos what (label: Name option) =
        match label, scope.Loops with
        | None, loop :: _ -> loop.Id
        | None, [] -> fail pos $"`{what}` is only allowed inside a loop"
        | Some label, loops ->
            match loops |> List.tryFind (fun l -> l.Label = Some label.Text) with
            | Some loop -> loop.Id
            | None -> fail label.Pos $"there is no enclosing loop with the label `{label.Text}`"

    // --- Expressions ---

    /// Checks an expression. `expected` is the type that the context asks for. It decides the type of a literal, but the
    /// result can still have another type.
    member private this.Infer (scope: Scope) (expected: Type option) (e: Expr) : TypedExpr =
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
        | Call(callee, args) -> this.Call scope e.Pos callee args
        | BlockValue block -> this.Block scope expected block
        | Unchecked block -> this.Block { scope with Unchecked = true } expected block
        | If(condition, body, otherwise) -> this.If scope expected e.Pos condition body otherwise
        | While(label, condition, body) ->
            let condition = this.Condition scope condition
            let loop = { Id = newId (); Label = label |> Option.map _.Text }
            let body = this.UnitBlock { scope with Loops = loop :: scope.Loops } body
            typed (WhileLoop(loop.Id, condition, body)) UnitType e.Pos
        | For(label, byRef, binding, sequence, body) -> this.For scope e.Pos label byRef binding sequence body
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
        | Char _ -> unsupported e.Pos "characters"
        | CString _ -> unsupported e.Pos "C strings"
        | FString _ -> unsupported e.Pos "formatted literals"
        | Uninit -> unsupported e.Pos "`uninit`"
        | SelfValue | SelfTypeValue -> unsupported e.Pos "methods"
        | Variant _ | Match _ -> unsupported e.Pos "enums and `match`"
        | Tuple _ | TupleAccess _ -> unsupported e.Pos "tuples"
        | Array _ | Index _ -> unsupported e.Pos "arrays and slices"
        | Range _ -> unsupported e.Pos "a range outside a `for` loop"
        | Fallback _ | Propagate _ | Force _ -> unsupported e.Pos "options and results"
        | Access({ Kind = Name owner }, name) when (numberType owner).IsSome ->
            unsupported name.Pos $"`{owner}.{name.Text}`"
        | Access _ | StructValue _ -> unsupported e.Pos "structs"
        | TypeArgs _ -> unsupported e.Pos "type arguments"
        | Closure _ -> unsupported e.Pos "closures"
        | Elided -> fail e.Pos "`...` is only allowed in documentation"

    /// Checks an expression that must have a type.
    member private this.Expect scope target e : TypedExpr = convert (this.Infer scope (Some target) e) target

    member private _.ReadName (scope: Scope) pos name =
        match scope.Variables.TryFind name with
        | Some v -> typed (Read v) v.Type pos
        | None when name = "_" -> fail pos "`_` is not a variable, so it cannot be read"
        | None when functions.ContainsKey name || imported.Contains name -> unsupported pos "functions as values"
        | None when (numberType name).IsSome -> fail pos $"`{name}` is a type, not a value"
        | None -> fail pos $"there is no variable `{name}`"

    member private this.Unary scope expected pos op operand =
        match op, operand.Kind with
        // The smallest value of a type is written as the negation of a number that does not fit.
        | Negate, Int value ->
            match expected with
            | Some target when isNumber target -> intLiteral pos -value target
            | _ -> intLiteral pos -value i32Type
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
            | (Deref | AddressOf), _ -> unsupported pos "pointers"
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
            | (IntegerType _ | FloatingType _), _
            | (BoolType | StringType | UnitType), (Equal | NotEqual) -> typed (Compare(op, left, right)) BoolType pos
            | NeverType, _ -> left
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
        let target = resolve target
        if not isChecked then unsupported pos "`as`, which gives an option"
        let value = this.Infer scope None value

        match value.Type, target with
        | (IntegerType _ | FloatingType _), (IntegerType _ | FloatingType _) ->
            typed (CheckedCast(value, not scope.Unchecked)) target pos
        | from, _ -> fail pos $"{typeName from} cannot be cast to {typeName target}"

    member private this.Condition scope condition =
        match condition with
        | Test e -> this.Expect scope BoolType e
        | LetTest(pattern, _) -> unsupported pattern.Pos "`if let` and `while let`"

    member private this.If scope expected pos condition body otherwise =
        let condition = this.Condition scope condition

        match otherwise with
        | None -> typed (Choose(condition, this.UnitBlock scope body, unitAt pos)) UnitType pos
        | Some otherwise ->
            let first = this.Block scope expected body
            let second = this.Infer scope expected otherwise

            let target =
                match expected with
                | Some t when convertsTo first.Type t && convertsTo second.Type t -> t
                | _ ->
                    match commonType first.Type second.Type with
                    | Some t -> t
                    | None ->
                        fail pos $"the branches of this `if` have different types: {typeName first.Type} and {typeName second.Type}"

            // If both branches leave, so does the whole expression.
            let target = if first.Type = NeverType && second.Type = NeverType then NeverType else target
            typed (Choose(condition, convert first target, convert second target)) target pos

    member private this.For scope pos label byRef binding sequence body =
        let start, stop, inclusive =
            match sequence.Kind with
            | Range(Some start, Some stop, inclusive) -> start, stop, inclusive
            | Range _ -> fail sequence.Pos "this range needs a start and an end"
            | _ -> unsupported sequence.Pos "a loop over anything except a range"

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

    // --- Calls ---

    member private this.Call scope pos callee args : TypedExpr =
        let one what =
            match args with
            | [ arg ] -> arg
            | _ -> fail pos $"`{what}` takes 1 argument, but this call has {args.Length}"

        match callee.Kind with
        | Name name when scope.Variables.ContainsKey name -> unsupported callee.Pos "calling a value"
        | Name name when functions.ContainsKey name -> this.CallDeclared scope pos functions[name] args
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
        | Name name when stdFunctions.Contains name -> fail callee.Pos $"`{name}` is not in scope. Add `import std.{{{name}}}`"
        | Name name -> fail callee.Pos $"there is no function `{name}`"
        | Access _ -> unsupported callee.Pos "methods"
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
            | _ -> typed (Print(value, (name = "print_error"), (name <> "print_part"))) UnitType pos
        | _ -> fail pos $"`{name}` takes 1 argument, but this call has {args.Length}"

    member private this.CallDeclared scope pos f args =
        let name = f.Syntax.Name.Text

        if args.Length <> f.Parameters.Length then
            fail pos $"""`{name}` takes {quantity f.Parameters.Length "argument"}, but this call has {args.Length}"""

        let args = List.map2 (fun (_, t) arg -> this.Expect scope t arg) f.Parameters args
        typed (CallFunction(f.Id, args)) (this.ResultOf pos f) pos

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
                    let v, start = this.Local scope isVar binding t start
                    result.Add(Declare(v, start))
                    scope <- bind scope v
                | Assign(target, op, value) -> result.Add(this.Assign scope target op value)
                | LocalFunction _ -> unsupported statement.Pos "functions inside functions"
                | Defer _ -> unsupported statement.Pos "`defer`"
            with Failed d ->
                report d

                // The rest of the block can still use the name, but nothing is known about it.
                match statement.Kind with
                | Local(_, NameBinding name, _, _) -> scope <- bind scope (newVariable name NeverType true)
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

    member private this.Local scope isVar binding t start =
        let name =
            match binding with
            | NameBinding name -> name
            | _ -> unsupported start.Pos "patterns in declarations"

        let start =
            match t with
            | Some t -> this.Expect scope (resolve t) start
            | None -> this.Infer scope None start

        newVariable name start.Type isVar, start

    member private this.Assign scope (target: Expr) op (value: Expr) =
        match target.Kind, op with
        | Name "_", None -> Evaluate(this.Infer scope None value)
        | Name name, _ when scope.Variables.ContainsKey name && scope.Variables[name].Type = NeverType ->
            Evaluate(this.Infer scope None value)
        | Name name, _ ->
            let variable =
                match scope.Variables.TryFind name with
                | Some v -> v
                | None -> fail target.Pos $"there is no variable `{name}`"

            if not variable.CanChange then
                fail target.Pos $"`{name}` is fixed. Declare it with `var` to change it"

            let value =
                match op with
                | None -> value
                | Some op -> { Kind = Binary(op, target, value); Pos = target.Pos }

            Store(variable, this.Expect scope variable.Type value)
        | (Access _ | TupleAccess _ | Index _ | Unary(Deref, _)), _ -> unsupported target.Pos "assignment to a part of a value"
        | _ -> fail target.Pos "this cannot be assigned to"

    // --- Functions ---

    member private this.CheckBody (f: FunctionInfo) (result: Type option) =
        let parameters = f.Parameters |> List.map (fun (name, t) -> newVariable name t false)
        let scope = List.fold bind { Variables = Map.empty; Loops = []; Unchecked = false } parameters

        // Another function can be inferred while the body of this one is being checked.
        let outerResult, outerReturns = expectedResult, returnTypes.ToArray()
        expectedResult <- result
        returnTypes.Clear()

        try
            let body = this.Block scope result f.Syntax.Body.Value
            parameters, body, returnTypes.ToArray()
        finally
            expectedResult <- outerResult
            returnTypes.Clear()
            returnTypes.AddRange outerReturns

    /// The return type of a function, which is inferred from its body if it is not written.
    member private this.ResultOf pos (f: FunctionInfo) : Type =
        match f.Result with
        | Some t -> t
        | None when f.IsBeingInferred ->
            fail pos $"the return type of `{f.Syntax.Name.Text}` depends on itself. Write it after the parameters, as in `-> i32`"
        | None ->
            f.IsBeingInferred <- true
            let errorsBefore = errors.Count

            let result =
                try
                    let _, body, returns = this.CheckBody f None

                    let common a (t, pos) =
                        match commonType a t with
                        | Some t -> t
                        | None -> fail pos $"`{f.Syntax.Name.Text}` returns {typeName t} here, but {typeName a} elsewhere"

                    Seq.fold common body.Type returns
                with Failed d ->
                    report d
                    NeverType

            // After a mistake in the body, the type is unknown. `Never` fits everywhere, so it causes no more errors.
            f.HasMistakes <- errors.Count > errorsBefore
            let result = if f.HasMistakes then NeverType else result
            f.Result <- Some result
            f.IsBeingInferred <- false
            result

    member private this.Function(f: FunctionInfo) : TypedFunction option =
        try
            let result = this.ResultOf f.Syntax.Name.Pos f

            if f.HasMistakes then
                None
            else
                let parameters, body, _ = this.CheckBody f (Some result)

                Some
                    { Id = f.Id
                      Name = f.Syntax.Name.Text
                      Parameters = parameters
                      Result = result
                      Body = convert body result }
        with Failed d ->
            report d
            None

    member private _.Declare(item: Item) =
        match item.Annotations with
        | a :: _ -> unsupported a.Name.Pos $"`@{a.Name.Text}`"
        | [] -> ()

        match item.Declaration with
        | FunctionItem f ->
            if functions.ContainsKey f.Name.Text then unsupported f.Name.Pos "two functions with the same name"
            if not f.TypeParams.IsEmpty then unsupported f.Name.Pos "generic functions"
            if f.Body.IsNone then fail f.Name.Pos $"`{f.Name.Text}` has no body"

            let parameters =
                f.Parameters
                |> List.map (function
                    | Parameter(name, false, t, None) -> name, resolve t
                    | Parameter(name, true, _, _) -> unsupported name.Pos "`params`"
                    | Parameter(name, _, _, Some _) -> unsupported name.Pos "default values of parameters"
                    | SelfParameter(name, _) -> fail name.Pos "`self` is only allowed inside an `implement` block"
                    | Ellipsis -> fail f.Name.Pos "`...` is only allowed in an `extern` block")

            for name, group in parameters |> List.map fst |> List.groupBy _.Text do
                if name <> "_" && group.Length > 1 then fail group[1].Pos $"there are two parameters `{name}`"

            functions.Add(
                f.Name.Text,
                { Id = newId ()
                  Syntax = f
                  Parameters = parameters
                  Result = f.Result |> Option.map resolve
                  IsBeingInferred = false
                  HasMistakes = false }
            )
        | Import([ { Text = "std" } ], None) -> stdIsImported <- true
        | Import([ { Text = "std" } ], Some names) ->
            for name in names do
                if stdFunctions.Contains name.Text then imported.Add name.Text |> ignore
                else unsupported name.Pos $"`std.{name.Text}`"
        | Import(path, _) -> unsupported path.Head.Pos "modules other than `std`"
        | Module _ -> unsupported item.Pos "nested modules"
        | Struct _ -> unsupported item.Pos "structs"
        | Enum _ -> unsupported item.Pos "enums"
        | TypeAlias _ -> unsupported item.Pos "type aliases"
        | Interface _ -> unsupported item.Pos "interfaces"
        | Implement _ -> unsupported item.Pos "`implement` blocks"
        | Extern _ | ExternUnion _ -> unsupported item.Pos "`extern`"
        | Global _ -> unsupported item.Pos "global variables"
        | ElidedItem -> fail item.Pos "`...` is only allowed in documentation"

    member this.Run() : Result<TypedProgram, Diagnostic list> =
        for item in items do
            try
                this.Declare item
            with Failed d ->
                report d

        // A missing declaration would cause errors wherever it is used.
        if errors.Count = 0 && not (functions.ContainsKey "main") then
            report { Pos = 0; Message = "the program has no function `main`" }

        let checkedFunctions =
            if errors.Count > 0 then [] else functions.Values |> Seq.toList |> List.choose this.Function

        match functions.TryGetValue "main" with
        | true, main when errors.Count = 0 ->
            if not main.Parameters.IsEmpty then
                report { Pos = main.Syntax.Name.Pos; Message = "`main` takes no parameters" }

            match main.Result with
            | Some(UnitType | NeverType) | None -> ()
            | Some t ->
                report { Pos = main.Syntax.Name.Pos; Message = $"`main` returns {typeName t}, but it must return nothing" }
        | _ -> ()

        if errors.Count > 0 then
            Error(errors |> Seq.sortBy _.Pos |> Seq.toList)
        else
            Ok { Functions = checkedFunctions; Main = functions["main"].Id }

let check (options: Options) (items: Item list) : Result<TypedProgram, Diagnostic list> = Checker(items, options).Run()
