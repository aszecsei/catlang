/// Runs parts of a checked program during compilation, to compute the starting values of global variables.
module CatLang.Evaluate

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed

type Value =
    | IntegerResult of bigint
    /// An f32 is stored as the f64 with the same value.
    | FloatResult of float
    | BoolResult of bool
    | CharResult of int
    | StringResult of string
    | UnitResult
    | Parts of Value list
    | VariantResult of int * Value list

/// Where control goes if it leaves an expression early.
type private Leaving =
    | Staying
    | ToEndOf of LoopId
    | ToNextOf of LoopId
    | ToCaller of Value

/// The position is the one of the operation that is not possible.
exception private Impossible of Pos * string

let private maxDepth = 5000

type private Evaluator(program: TypedProgram, maxSteps: int64) =
    let functions = program.Functions |> List.map (fun f -> f.Id, f) |> Map.ofList
    let globals = program.Globals |> List.map (fun g -> g.Variable.Id, g) |> Map.ofList
    let results = Dictionary<int, Value>()
    let inProgress = HashSet<int>()
    let mutable variables = Dictionary<int, Value>()
    let mutable leaving = Staying
    let mutable steps = 0L
    let mutable depth = 0

    let impossible pos message : 'a = raise (Impossible(pos, message))

    let wrap t (value: bigint) =
        let size = bigint.Pow(2I, bits t)
        let low = ((value % size) + size) % size
        if low > maxValue t then low - size else low

    let fit pos t overflow value =
        if overflow = Checked && (value < minValue t || value > maxValue t) then impossible pos "an integer overflows"
        wrap t value

    let round t (value: float) = if t = FloatingType F32 then float (float32 value) else value

    let integer pos op t (a: bigint) (b: bigint) overflow =
        match op with
        | Add | WrapAdd -> fit pos t overflow (a + b)
        | Sub | WrapSub -> fit pos t overflow (a - b)
        | Mul | WrapMul -> fit pos t overflow (a * b)
        | Div | Rem when b.IsZero -> impossible pos "it divides an integer by zero"
        | Div -> fit pos t overflow (a / b)
        | Rem -> a % b
        | BitAnd -> a &&& b
        | BitOr -> a ||| b
        | BitXor -> a ^^^ b
        | ShiftLeft -> if b < 0I || b >= bigint (bits t) then 0I else wrap t (a <<< int b)
        | ShiftRight -> if b < 0I || b >= bigint (bits t) then (if a.Sign < 0 then -1I else 0I) else a >>> int b
        | _ -> failwith "not an arithmetic operator"

    let compare op (order: int) =
        match op with
        | Equal -> order = 0
        | NotEqual -> order <> 0
        | Less -> order < 0
        | LessEqual -> order <= 0
        | Greater -> order > 0
        | _ -> order >= 0

    /// Equality of values follows the types: floating-point numbers inside a tuple compare as numbers do.
    let rec equal a b =
        match a, b with
        | FloatResult a, FloatResult b -> a = b
        | Parts a, Parts b -> List.forall2 equal a b
        | VariantResult(i, a), VariantResult(j, b) -> i = j && List.forall2 equal a b
        | _ -> a = b

    let inOrder count (parts: (int * Value) list) =
        let parts = Map.ofList parts
        List.init count (fun i -> parts[i])

    member private this.Then (e: TypedExpr) (next: Value -> Value) : Value =
        let value = this.Eval e
        if leaving = Staying then next value else UnitResult

    member private this.All (values: TypedExpr list) (next: Value list -> Value) : Value =
        let rec loop values results =
            match values with
            | [] -> next (List.rev results)
            | value :: rest -> this.Then value (fun result -> loop rest (result :: results))

        loop values []

    /// Runs the body of a loop once, and gives whether the loop goes on.
    member private this.Repeat id body =
        this.Eval body |> ignore

        match leaving with
        | Staying -> true
        | ToNextOf other when other = id ->
            leaving <- Staying
            true
        | ToEndOf other when other = id ->
            leaving <- Staying
            false
        | _ -> false

    member private this.Global pos (v: Variable) =
        if v.CanChange then impossible pos $"it uses `{v.Name}`, which can change while the program runs"

        match results.TryGetValue v.Id with
        | true, value -> value
        | _ -> this.Start globals[v.Id]

    member this.Start(g: TypedGlobal) : Value =
        if not (inProgress.Add g.Variable.Id) then
            impossible g.Start.Pos $"the starting value of `{g.Variable.Name}` depends on itself"

        let outer = variables
        variables <- Dictionary()
        let value = this.Eval g.Start
        variables <- outer
        results[g.Variable.Id] <- value
        inProgress.Remove g.Variable.Id |> ignore
        value

    member private this.Store (target: TypedExpr) (value: Value) =
        match target.Kind with
        | Read v when v.IsGlobal -> impossible target.Pos $"it changes `{v.Name}`, which is a global variable"
        | Read v -> variables[v.Id] <- value
        | Part(inner, index) ->
            match this.Eval inner with
            | Parts parts -> this.Store inner (Parts(List.updateAt index value parts))
            | _ -> failwith "only a tuple or a struct has parts"
        | _ -> failwith "this cannot be assigned to"

    member private this.Statement statement =
        match statement with
        | Evaluate e -> this.Eval e |> ignore
        | Declare(v, start) ->
            this.Then start (fun value ->
                variables[v.Id] <- value
                UnitResult)
            |> ignore
        | Store(target, value) ->
            this.Then value (fun value ->
                this.Store target value
                UnitResult)
            |> ignore

    member private this.Eval(e: TypedExpr) : Value =
        steps <- steps + 1L
        if steps > maxSteps then
            impossible e.Pos $"it takes more than {maxSteps} steps. The option --evaluation-steps raises the limit"

        match e.Kind with
        | IntValue value -> IntegerResult value
        | FloatValue digits ->
            let culture = System.Globalization.CultureInfo.InvariantCulture

            FloatResult(
                if e.Type = FloatingType F32 then float (System.Single.Parse(digits, culture))
                else System.Double.Parse(digits, culture)
            )
        | BoolValue value -> BoolResult value
        | StringValue text -> StringResult text
        | CharValue value -> CharResult value
        | UnitValue -> UnitResult
        | Read v -> if v.IsGlobal then this.Global e.Pos v else variables[v.Id]
        | Part(value, index) ->
            this.Then value (function
                | Parts parts -> parts[index]
                | _ -> failwith "only a tuple or a struct has parts")
        | Contents(value, _, index) ->
            this.Then value (function
                | VariantResult(_, parts) -> parts[index]
                | _ -> failwith "only an enum has variants")
        | HoldsVariant(value, variant) ->
            this.Then value (function
                | VariantResult(i, _) -> BoolResult((i = variant))
                | _ -> failwith "only an enum has variants")
        | Build parts ->
            this.All (List.map snd parts) (fun values -> Parts(inOrder parts.Length (List.zip (List.map fst parts) values)))
        | BuildVariant(variant, parts) ->
            this.All (List.map snd parts) (fun values ->
                VariantResult(variant, inOrder parts.Length (List.zip (List.map fst parts) values)))
        | NegateValue(value, overflow) ->
            this.Then value (function
                | IntegerResult n ->
                    match e.Type with
                    | IntegerType t -> IntegerResult(fit e.Pos t overflow -n)
                    | _ -> failwith "an integer must have an integer type"
                | FloatResult n -> FloatResult -n
                | _ -> failwith "only a number can be negated")
        | NotValue value ->
            this.Then value (function
                | BoolResult b -> BoolResult(not b)
                | _ -> failwith "`!` needs a bool")
        | BitNotValue value ->
            this.Then value (fun value ->
                match value, e.Type with
                | IntegerResult n, IntegerType t -> IntegerResult(wrap t (-n - 1I))
                | _ -> failwith "`~` needs an integer")
        | Arithmetic(op, left, right, overflow, _) ->
            this.Then left (fun a ->
                this.Then right (fun b ->
                    match a, b, e.Type with
                    | IntegerResult a, IntegerResult b, IntegerType t -> IntegerResult(integer e.Pos op t a b overflow)
                    | FloatResult a, FloatResult b, t ->
                        FloatResult(
                            round
                                t
                                (match op with
                                 | Add -> a + b
                                 | Sub -> a - b
                                 | Mul -> a * b
                                 | Div -> a / b
                                 | _ -> a % b)
                        )
                    | _ -> failwith "arithmetic needs two numbers of one type"))
        | Compare(op, left, right) ->
            this.Then left (fun a ->
                this.Then right (fun b ->
                    match a, b with
                    | IntegerResult a, IntegerResult b -> BoolResult(compare op (a.CompareTo b))
                    | CharResult a, CharResult b -> BoolResult(compare op (a.CompareTo b))
                    | FloatResult a, FloatResult b when System.Double.IsNaN a || System.Double.IsNaN b ->
                        BoolResult((op = NotEqual))
                    | FloatResult a, FloatResult b -> BoolResult(compare op (if a = b then 0 else a.CompareTo b))
                    | _ -> BoolResult(equal a b = (op = Equal))))
        | ShortCircuit(isAnd, left, right) ->
            this.Then left (fun a -> if a = BoolResult isAnd then this.Eval right else a)
        | Convert value ->
            this.Then value (fun value ->
                match value, e.Type with
                | IntegerResult n, FloatingType F32 -> FloatResult(float (float32 n))
                | IntegerResult n, FloatingType F64 -> FloatResult(float n)
                | FloatResult n, t -> FloatResult(round t n)
                | _ -> value)
        | Wrap value ->
            this.Then value (fun value ->
                match value, e.Type with
                | IntegerResult n, IntegerType t -> IntegerResult(wrap t n)
                | _ -> failwith "`wrap` needs an integer")
        | CheckedCast(value, _) ->
            let fits t n =
                if n < minValue t || n > maxValue t then impossible e.Pos $"a value does not fit in {intName t}"
                IntegerResult n

            this.Then value (fun value ->
                match value, e.Type with
                | IntegerResult n, IntegerType t -> fits t n
                | IntegerResult n, FloatingType F32 -> FloatResult(float (float32 n))
                | IntegerResult n, _ -> FloatResult(float n)
                | FloatResult n, IntegerType t ->
                    if not (System.Double.IsFinite n) then impossible e.Pos $"a value does not fit in {intName t}"
                    fits t (bigint (truncate n))
                | FloatResult n, t -> FloatResult(round t n)
                | _ -> failwith "a cast needs a number")
        | CallFunction(id, args) ->
            this.All args (fun values ->
                let f = functions[id]
                if depth >= maxDepth then impossible e.Pos $"`{f.Name}` calls itself too deeply"
                let outer = variables
                variables <- Dictionary()
                List.iter2 (fun (p: Variable) value -> variables[p.Id] <- value) f.Parameters values
                depth <- depth + 1
                let value = this.Eval f.Body
                depth <- depth - 1
                variables <- outer

                match leaving with
                | ToCaller value ->
                    leaving <- Staying
                    value
                | _ -> value)
        | Print _ -> impossible e.Pos "it prints"
        | Panic message ->
            this.Then message (function
                | StringResult text -> impossible e.Pos $"it stops with \"{text}\""
                | _ -> failwith "the message must be a string")
        | Assert(condition, message) ->
            this.Then condition (fun holds ->
                this.Then message (fun text ->
                    match holds, text with
                    | BoolResult false, StringResult text -> impossible e.Pos $"it stops with \"{text}\""
                    | _ -> UnitResult))
        | Sequence(statements, value) ->
            let rec loop statements =
                match statements with
                | [] -> this.Eval value
                | statement :: rest ->
                    this.Statement statement
                    if leaving = Staying then loop rest else UnitResult

            loop statements
        | Choose(condition, first, second) ->
            this.Then condition (fun holds -> this.Eval(if holds = BoolResult true then first else second))
        | Select arms ->
            let rec tryArms arms =
                match arms with
                | [] -> failwith "some arm must match"
                | arm :: rest ->
                    let test e = this.Then e id = BoolResult true

                    if not (arm.Test |> Option.forall test) then
                        tryArms rest
                    else
                        for v, value in arm.Bindings do
                            variables[v.Id] <- this.Eval value

                        let holds = arm.Guard |> Option.forall test
                        if leaving <> Staying then UnitResult
                        elif holds then this.Eval arm.Body
                        else tryArms rest

            tryArms arms
        | WhileLoop(id, condition, body) ->
            let mutable go = true

            while go do
                let holds = this.Eval condition
                go <- leaving = Staying && holds = BoolResult true && this.Repeat id body

            UnitResult
        | RangeLoop(id, variable, start, stop, inclusive, body) ->
            this.Then start (fun first ->
                this.Then stop (fun last ->
                    match first, last with
                    | IntegerResult first, IntegerResult last ->
                        let last = if inclusive then last else last - 1I
                        let mutable n = first
                        let mutable go = true

                        while go && n <= last do
                            variables[variable.Id] <- IntegerResult n
                            go <- this.Repeat id body
                            n <- n + 1I

                        UnitResult
                    | _ -> failwith "a range needs integers"))
        | ReturnValue value ->
            this.Then value (fun value ->
                leaving <- ToCaller value
                UnitResult)
        | BreakLoop id ->
            leaving <- ToEndOf id
            UnitResult
        | ContinueLoop id ->
            leaving <- ToNextOf id
            UnitResult

    member _.Reset() =
        steps <- 0L
        depth <- 0
        leaving <- Staying
        inProgress.Clear()

    member this.Run(lineOf: Pos -> int) : Result<(Variable * Value) list, Diagnostic list> =
        let errors = ResizeArray<Diagnostic>()

        let values =
            [ for g in program.Globals do
                  this.Reset()

                  try
                      match results.TryGetValue g.Variable.Id with
                      | true, value -> g.Variable, value
                      | _ -> g.Variable, this.Start g
                  with Impossible(pos, reason) ->
                      errors.Add
                          { Pos = g.Start.Pos
                            Message = $"this value cannot be computed during compilation: {reason} (line {lineOf pos})" } ]

        if errors.Count = 0 then Ok values else Error(List.ofSeq errors)

/// Computes the starting value of every global variable.
let globals (maxSteps: int64) lineOf (program: TypedProgram) = Evaluator(program, maxSteps).Run lineOf
