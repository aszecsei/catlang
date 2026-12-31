/// Runs parts of a checked program during compilation, to compute the starting values of global variables and the lengths
/// of arrays.
module CatLang.Evaluate

open System.Collections.Generic
open System.Numerics
open CatLang.Syntax
open CatLang.Typed

/// A piece of memory. A pointer refers to a cell, and a value with parts has a cell for each of them.
[<AllowNullLiteral>]
type Cell(value: Value) =
    member val Value = value with get, set

    /// The name of the changing global variable that this memory belongs to, if any. Its address is known during
    /// compilation, but its contents are not.
    member val Owner: string = null with get, set

    /// The text of a C string, if this is its first byte. The other bytes have no cells.
    member val CText: string = null with get, set

    /// The same for a UTF-16 string.
    member val Utf16Text: string = null with get, set

and [<NoEquality; NoComparison>] Value =
    | IntegerResult of bigint
    /// An f32 is stored as the f64 with the same value.
    | FloatResult of float
    | BoolResult of bool
    | CharResult of int
    | StringResult of string
    | UnitResult
    /// A tuple, a struct, or an array.
    | Parts of Cell[]
    | VariantResult of int * Cell[]
    | PointerResult of Cell
    | SliceResult of Cell[] * start: int * length: int
    /// A `dyn` value: a pointer, and the number of the table of functions.
    | DynResult of Cell * table: int
    | FunctionResult of int
    /// Memory that is still `uninit`.
    | NotSet

/// Whether a number is the code point of a character. Surrogates are not characters.
let private isCharacter n = n >= 0I && n <= lastChar && not (n >= firstSurrogate && n <= lastSurrogate)

// --- Text of numbers ---
// These give the same text as the functions in runtime.c with the same names.

let private textInBase (n: bigint) (numberBase: int) =
    let digits = System.Text.StringBuilder()
    let mutable rest = abs n

    while rest > 0I || digits.Length = 0 do
        digits.Insert(0, "0123456789abcdef"[int (rest % bigint numberBase)]) |> ignore
        rest <- rest / bigint numberBase

    (if n < 0I then "-" else "") + digits.ToString()

/// Divides, and rounds to the nearest number. A number in the middle of two others becomes the even one.
let private divideRounded (a: bigint) (b: bigint) =
    let whole = a / b
    let twice = 2I * (a % b)
    if twice > b || (twice = b && not whole.IsEven) then whole + 1I else whole

let private special n =
    if System.Double.IsNaN n then Some "nan"
    elif System.Double.IsInfinity n then Some(if n < 0.0 then "-inf" else "inf")
    else None

/// The number is `fraction * 2^exponent`, without its sign. The last part is whether the next smaller number is only half as
/// far away as the next larger one.
let private partsOfFloat t (n: float) =
    let bits, fractionBits, exponentBits =
        match t with
        | F32 -> uint64 (System.BitConverter.SingleToUInt32Bits(float32 n)), 23, 8
        | F64 -> System.BitConverter.DoubleToUInt64Bits n, 52, 11

    let fraction = bits &&& ((1UL <<< fractionBits) - 1UL)
    let exponent = int (bits >>> fractionBits) &&& ((1 <<< exponentBits) - 1)
    let shift = fractionBits + (1 <<< (exponentBits - 1)) - 1

    if exponent = 0 then bigint fraction, 1 - shift, false
    else bigint (fraction ||| (1UL <<< fractionBits)), exponent - shift, fraction = 0UL && exponent > 1

/// The number with the fewest digits that identify it, such as -1.25 or 1.25e20.
let private textOfFloat t (n: float) =
    let fraction, power, isPower = partsOfFloat t n

    let digits, exponent =
        if fraction.IsZero then
            "0", 0
        else
            // All numbers here are multiples of 1 / divisor. What is between `low` and `high` is read as the same number.
            let scale = if power >= 2 then bigint.Pow(2I, power - 2) else 1I
            let divisor = if power >= 2 then 1I else bigint.Pow(2I, 2 - power)
            let exact = 4I * fraction * scale
            let low = (4I * fraction - (if isPower then 1I else 2I)) * scale
            let high = (4I * fraction + 2I) * scale

            /// 10^position, as a fraction.
            let unitAt position =
                if position >= 0 then bigint.Pow(10I, position) * divisor, 1I else divisor, bigint.Pow(10I, -position)

            let reaches position = (let above, below = unitAt position in exact * below >= above)
            let mutable top = int (floor (bigint.Log10 exact - bigint.Log10 divisor))
            while not (reaches top) do top <- top - 1
            while reaches (top + 1) do top <- top + 1

            let rec shortest count =
                let above, below = unitAt (top - count + 1)
                let nearest = divideRounded (exact * below) above
                let isAboveLow = nearest * above > low * below || (fraction.IsEven && nearest * above = low * below)
                // Below a power of two, the nearest number can be too far away while the next larger one is not.
                let rounded = if isAboveLow then nearest else nearest + 1I
                let n = rounded * above
                let isSame = n < high * below || (fraction.IsEven && n = high * below)
                if count = 17 || isSame then rounded.ToString(), count else shortest (count + 1)

            let digits, count = shortest 1
            // 9.9 can become 10.
            digits.TrimEnd '0', top + digits.Length - count

    let sign = if System.Double.IsNegative n then "-" else ""
    let orZero digits = if digits = "" then "0" else digits

    if exponent < -5 || exponent > 15 then $"{sign}{digits[0]}.{orZero digits[1..]}e{exponent}"
    elif exponent < 0 then sign + "0." + String.replicate (-exponent - 1) "0" + digits
    else
        let whole = digits.PadRight(exponent + 1, '0')
        $"{sign}{whole[..exponent]}.{orZero whole[exponent + 1 ..]}"

let private textWithDecimals (n: float) decimals =
    let fraction, power, _ = partsOfFloat F64 n
    let scaled = fraction * bigint.Pow(10I, decimals)
    let rounded = if power >= 0 then scaled * bigint.Pow(2I, power) else divideRounded scaled (bigint.Pow(2I, -power))
    let digits = rounded.ToString().PadLeft(decimals + 1, '0')
    let point = digits.Length - decimals
    (if System.Double.IsNegative n then "-" else "") + digits[.. point - 1] + (if decimals > 0 then "." + digits[point..] else "")

/// Whether a function that returns this value reports a failure.
let private isFailure t value =
    match t, value with
    | Outcome _, VariantResult(1, _) -> true
    | _ -> false

/// Where control goes if it leaves an expression early.
type private Leaving =
    | Staying
    | ToEndOf of LoopId
    | ToNextOf of LoopId
    | ToCaller of Value * isFailure: bool

/// The position is the one of the operation that is not possible. The reason is empty if the operation needs something
/// that has a mistake, which the checker has reported already.
exception private Impossible of Pos * string

let private maxDepth = 5000

/// Copies a value, so that a change to the original does not affect the copy.
let rec private copy value =
    let copyAll (cells: Cell[]) = cells |> Array.map (fun c -> Cell(copy c.Value))

    match value with
    | Parts cells -> Parts(copyAll cells)
    | VariantResult(i, cells) -> VariantResult(i, copyAll cells)
    | _ -> value

/// Changes the memory of a cell. Pointers to its parts stay valid.
let rec private assign (cell: Cell) value =
    match cell.Value, value with
    | Parts old, Parts changed when old.Length = changed.Length ->
        Array.iter2 (fun (a: Cell) (b: Cell) -> assign a b.Value) old changed
    | _ -> cell.Value <- value

let rec private setOwner name (cell: Cell) =
    cell.Owner <- name

    match cell.Value with
    | Parts cells | VariantResult(_, cells) -> Array.iter (setOwner name) cells
    | _ -> ()

let private isTrue value =
    match value with
    | BoolResult b -> b
    | _ -> failwith "a condition must be a bool"

/// What the evaluator needs to know about the program. A function or a global variable is missing if it has mistakes.
type Source =
    { Layouts: Layouts
      Function: int -> TypedFunction option
      Global: Variable -> TypedGlobal option
      /// The ids of the functions in a table.
      Table: int -> int list }

type Evaluator(source: Source, maxSteps: int64) =
    let results = Dictionary<int, Cell>()
    let inProgress = HashSet<int>()
    /// Whether a changing global variable is a `global thread var`, as far as somebody asked.
    let threadVariables = Dictionary<int, bool>()
    /// The global variables whose mistakes are reported already.
    let failed = HashSet<int>()
    let mutable variables = Dictionary<int, Cell>()
    let mutable leaving = Staying
    let mutable steps = 0L
    let mutable depth = 0
    /// The message that a program that stops is displaying, if any.
    let mutable message: System.Text.StringBuilder = null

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

    let equal a b =
        match a, b with
        | BoolResult a, BoolResult b -> a = b
        | StringResult a, StringResult b -> a = b
        | PointerResult a, PointerResult b -> obj.ReferenceEquals(a, b)
        | _ -> failwith "these values are not compared directly"

    let rec uninitialized t =
        let cells types = types |> List.map (fun t -> Cell(uninitialized t)) |> List.toArray |> Parts

        match t with
        | Const t -> uninitialized t
        | ArrayOf(t, length) -> Parts(Array.init length (fun _ -> Cell(uninitialized t)))
        | TupleOf types -> cells types
        | NamedStruct id when source.Layouts.IsBits id.Id -> NotSet
        | NamedStruct id -> cells (source.Layouts.Struct id |> List.map _.Type)
        | UnitType -> UnitResult
        | _ -> NotSet

    let cellsOf value =
        match value with
        | Parts cells -> cells
        | _ -> failwith "this value has no parts"

    let numberOf value =
        match value with
        | IntegerResult n -> n
        | _ -> failwith "this value is not an integer"

    /// The value of a field of a `bits` type, from the integer that contains it.
    let fromBits t first count (whole: bigint) =
        let all = bigint.Pow(2I, count)
        let low = (whole >>> first) &&& (all - 1I)
        let number = if low > snd (numbersInField source.Layouts t count) then low - all else low

        match withoutConst t, source.Layouts.Numbers t with
        | BoolType, _ -> BoolResult(not number.IsZero)
        | _, Some(_, numbers) -> VariantResult(List.findIndex ((=) number) numbers, [||])
        | _ -> IntegerResult number

    /// The integer after a field got a new value. The bits that do not fit are dropped.
    let intoBits t first count value (whole: bigint) =
        let number =
            match value, source.Layouts.Numbers t with
            | IntegerResult n, _ -> n
            | BoolResult b, _ -> if b then 1I else 0I
            | VariantResult(i, _), Some(_, numbers) -> numbers[i]
            | _ -> failwith "a field of a `bits` type holds a number"

        let mask = (bigint.Pow(2I, count) - 1I) <<< first
        (whole - (whole &&& mask)) ||| ((number <<< first) &&& mask)

    let inOrder (parts: (int * TypedExpr) list) (values: Value list) =
        let cells = Array.create<Cell> parts.Length null
        List.iter2 (fun (i, _) value -> cells[i] <- Cell value) parts values
        cells

    member private this.Then (e: TypedExpr) (next: Value -> Value) : Value =
        let value = this.Eval e
        if leaving.IsStaying then next value else UnitResult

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

    member private this.Global pos (v: Variable) : Cell =
        match results.TryGetValue v.Id with
        | true, value -> value
        | _ when failed.Contains v.Id -> impossible pos ""
        | _ ->
            match source.Global v with
            | Some g -> this.Start g
            | None -> impossible pos ""

    member this.Start(g: TypedGlobal) : Cell =
        match results.TryGetValue g.Variable.Id with
        | true, value -> value
        | _ ->
            // The checker needs the value of an unfinished variable to check the starting value itself.
            if g.IsUnfinished || not (inProgress.Add g.Variable.Id) then
                let what = if isConstExpression g.Variable then "it" else $"the starting value of `{g.Variable.Name}`"
                impossible g.Start.Pos $"{what} depends on itself"

            let outer = variables
            variables <- Dictionary()

            try
                let value = Cell(this.Eval g.Start)
                if g.Variable.CanChange then setOwner g.Variable.Name value
                results[g.Variable.Id] <- value
                value
            finally
                variables <- outer
                inProgress.Remove g.Variable.Id |> ignore

    /// The `global thread var` that a place is in, if any. What a pointer leads to is not a part of the variable that contains
    /// the pointer.
    member private this.ThreadVariable(place: TypedExpr) : Variable option =
        match place.Kind with
        | Read v when v.IsGlobal && v.CanChange ->
            // A loop can need the same address many times.
            if not (threadVariables.ContainsKey v.Id) then
                source.Global v |> Option.iter (fun g -> threadVariables[v.Id] <- g.IsThread)

            match threadVariables.TryGetValue v.Id with
            | true, true -> Some v
            | _ -> None
        | Part(inner, _) | Contents(inner, _, _) | Constant inner | FromJoin inner -> this.ThreadVariable inner
        | Element({ Type = SliceOf _ }, _, _) -> None
        | Element(whole, _, _) -> this.ThreadVariable whole
        | _ -> None

    /// Runs the indexes in a place that is in a `global thread var`, because control can leave there. The variable itself is
    /// not computed: its own starting value can contain the place.
    member private this.IndexesIn(place: TypedExpr) =
        match place.Kind with
        | Part(inner, _) | Contents(inner, _, _) | Constant inner | FromJoin inner -> this.IndexesIn inner
        | Element(whole, index, _) ->
            this.IndexesIn whole

            if leaving.IsStaying then
                match this.Eval index, withoutConst whole.Type with
                | IntegerResult index, ArrayOf(_, length) when leaving.IsStaying && index >= bigint length ->
                    impossible place.Pos $"index {index} is out of bounds for the length {length}"
                | _ -> ()
        | _ -> ()

    member private _.RefuseThreadAddress pos (v: Variable) : Value =
        if leaving.IsStaying then impossible pos $"each thread has its own `{v.Name}`, so its address is not known"
        UnitResult

    /// Finds the memory that a place names, to read or change it.
    member private this.Contents(e: TypedExpr) : Cell =
        let cell = this.Place e
        this.RequireKnown e.Pos cell
        cell

    /// Stops if the contents of memory can change while the program runs.
    member private _.RequireKnown pos (cell: Cell) =
        if leaving.IsStaying && not (isNull cell.Owner) then
            impossible pos $"it uses `{cell.Owner}`, which can change while the program runs"

    /// Finds the memory that a place names. The result means nothing if control left the expression.
    member private this.Place(e: TypedExpr) : Cell =
        let nowhere = Cell NotSet

        match e.Kind with
        | Read v when v.IsGlobal -> this.Global e.Pos v
        | Read v ->
            match variables.TryGetValue v.Id with
            | true, cell -> cell
            // Its declaration has a mistake.
            | _ when v.Type = NeverType -> impossible e.Pos ""
            | _ -> impossible e.Pos $"it uses the local variable `{v.Name}`"
        | Part({ Type = NamedStruct id }, _) when source.Layouts.Unions.Contains id.Id -> impossible e.Pos "it uses a field of an `extern union`"
        | Part({ Type = NamedStruct id }, _) when source.Layouts.IsBits id.Id ->
            let whole, _, first, count = (bitsOf source.Layouts e).Value
            let cell = this.Place whole

            match cell.Value with
            | IntegerResult n when leaving.IsStaying -> Cell(fromBits e.Type first count n, Owner = cell.Owner)
            | _ -> Cell(NotSet, Owner = cell.Owner)
        | Part(inner, index) ->
            let whole = this.Place inner
            if leaving.IsStaying then (cellsOf whole.Value)[index] else nowhere
        | Contents(inner, _, index) ->
            match (this.Place inner).Value with
            | VariantResult(_, cells) -> cells[index]
            | _ -> nowhere
        | Constant inner -> this.Place inner
        | Follow pointer ->
            match this.Eval pointer with
            | PointerResult cell -> cell
            | _ -> nowhere
        | Element(whole, index, _) ->
            let cells, start, length =
                match whole.Type with
                | SliceOf _ ->
                    match this.Eval whole with
                    | SliceResult(cells, start, length) -> cells, start, length
                    | _ -> [||], 0, 0
                | _ ->
                    let cell = this.Place whole
                    if not leaving.IsStaying then [||], 0, 0
                    else
                        let cells = cellsOf cell.Value
                        cells, 0, cells.Length

            if not leaving.IsStaying then nowhere
            else
                let index = this.Eval index

                if not leaving.IsStaying then nowhere
                else
                    let index = numberOf index
                    if index >= bigint length then
                        impossible e.Pos $"index {index} is out of bounds for the length {length}"
                    cells[start + int index]
        | FromJoin inner ->
            match inner.Type, e.Type with
            | JoinOf _, JoinOf _ -> Cell(this.Eval e)
            | JoinOf _, _ ->
                match (this.Place inner).Value with
                | VariantResult(_, cells) -> cells[0]
                | _ -> nowhere
            | _ -> this.Place inner
        // A value without a variable gets memory of its own.
        | Temporary value -> Cell(this.Eval value)
        | _ -> Cell(this.Eval e)

    member private this.Statement statement =
        match statement with
        | Evaluate e -> this.Eval e |> ignore
        | Declare(v, start) ->
            this.Then start (fun value ->
                variables[v.Id] <- Cell value
                UnitResult)
            |> ignore
        | Store(target, value) when (bitsOf source.Layouts target).IsSome ->
            let whole, _, first, count = (bitsOf source.Layouts target).Value
            let cell = this.Place whole

            if leaving.IsStaying then
                this.Then value (fun value ->
                    this.RequireKnown whole.Pos cell

                    match cell.Value with
                    | IntegerResult n -> cell.Value <- IntegerResult(intoBits target.Type first count value n)
                    | _ -> impossible target.Pos "it changes a part of memory that has no defined value"

                    UnitResult)
                |> ignore
        | Store(target, value) ->
            let cell = this.Place target

            if leaving.IsStaying then
                this.Then value (fun value ->
                    this.RequireKnown target.Pos cell
                    assign cell value
                    UnitResult)
                |> ignore
        | Deferred _ -> failwith "the enclosing sequence runs deferred statements"

    member private this.ReadPlace(e: TypedExpr) : Value =
        let cell = this.Contents e

        if not leaving.IsStaying then
            UnitResult
        else
            match cell.Value with
            | NotSet -> impossible e.Pos "it reads memory that has no defined value"
            | value -> copy value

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
        // The checker puts this in the place of code with a mistake, which it has reported.
        | UnitValue when e.Type = NeverType -> impossible e.Pos ""
        | UnitValue -> UnitResult
        | FromJoin _ when (match e.Type with JoinOf _ -> false | _ -> true) -> this.ReadPlace e
        | Read _ | Constant _ | Follow _ | Element _ | Temporary _ | Part _ | Contents _ ->
            this.ReadPlace e
        | AddressOf place ->
            match this.ThreadVariable place with
            | Some v ->
                this.IndexesIn place
                this.RefuseThreadAddress e.Pos v
            | None ->
                let cell = this.Place place
                if leaving.IsStaying then PointerResult cell else UnitResult
        | Uninitialized -> uninitialized e.Type
        | BuildArray values -> this.All values (fun values -> values |> List.map Cell |> List.toArray |> Parts)
        | TakeSlice(whole, start, stop, inclusive, _) ->
            let bound e next =
                match e with
                | Some e -> this.Then e (fun value -> next (Some(numberOf value)))
                | None -> next None

            let take (cells: Cell[], offset: int, length: int) =
                bound start (fun first ->
                    bound stop (fun last ->
                        let first = defaultArg first 0I
                        let last = match last with Some n -> (if inclusive then n + 1I else n) | None -> bigint length

                        if first > last || last > bigint length then
                            impossible e.Pos $"the range {first}..{last} is out of bounds for the length {length}"

                        SliceResult(cells, offset + int first, int (last - first))))

            match whole.Type with
            | SliceOf _ ->
                this.Then whole (function
                    | SliceResult(cells, start, length) -> take (cells, start, length)
                    | _ -> failwith "this is not a slice")
            | t ->
                match this.ThreadVariable whole, withoutConst t with
                | Some v, ArrayOf(_, length) ->
                    this.IndexesIn whole
                    if leaving.IsStaying then take ([||], 0, length) |> ignore
                    this.RefuseThreadAddress e.Pos v
                | _ ->
                    let cell = this.Place whole
                    if not leaving.IsStaying then UnitResult
                    else
                        let cells = cellsOf cell.Value
                        take (cells, 0, cells.Length)
        | Length slice ->
            this.Then slice (function
                | SliceResult(_, _, length) -> IntegerResult(bigint length)
                | _ -> failwith "this is not a slice")
        | FirstElement slice ->
            this.Then slice (function
                | SliceResult(cells, start, length) when length > 0 -> PointerResult cells[start]
                | _ -> impossible e.Pos "it takes the pointer of an empty slice")
        | BytesOf text ->
            this.Then text (function
                | StringResult text ->
                    let bytes = System.Text.Encoding.UTF8.GetBytes text |> Array.map (fun b -> Cell(IntegerResult(bigint (int b))))
                    SliceResult(bytes, 0, bytes.Length)
                | _ -> failwith "this is not a string")
        | HoldsVariant(value, variant) ->
            match (this.Contents value).Value with
            | VariantResult(i, _) -> BoolResult((i = variant))
            | NotSet when leaving.IsStaying -> impossible e.Pos "it reads memory that has no defined value"
            | _ -> UnitResult
        | VariantNumber value ->
            match (this.Contents value).Value with
            | VariantResult(i, _) ->
                match source.Layouts.Numbers value.Type with
                | Some(_, numbers) -> IntegerResult numbers[i]
                | None -> IntegerResult(bigint i)
            | NotSet when leaving.IsStaying -> impossible e.Pos "it reads memory that has no defined value"
            | _ -> UnitResult
        | BuildDyn(pointer, table) ->
            this.Then pointer (function
                | PointerResult cell -> DynResult(cell, table)
                | _ -> failwith "this is not a pointer")
        | HasTable(value, table) ->
            this.Then value (function
                | DynResult(_, other) -> BoolResult((other = table))
                | _ -> failwith "this is not a `dyn` value")
        | FromDyn value ->
            this.Then value (function
                | DynResult(cell, _) -> PointerResult cell
                | _ -> failwith "this is not a `dyn` value")
        | CallTable(value, slot, args) ->
            this.Then value (function
                | DynResult(cell, table) ->
                    this.All args (fun values -> this.Call e.Pos (List.item slot (source.Table table)) (PointerResult cell :: values))
                | _ -> failwith "this is not a `dyn` value")
        | CallValue _ | IntoDyn _ | RefersTo _ | PackElement _ | Spread _ -> failwith "`Instances` replaces these"
        | IntoJoin value | FromJoin value ->
            this.Then value (fun result ->
                match value.Type, result, e.Type with
                | _, _, JoinOf types ->
                    let held, cells =
                        match value.Type, result with
                        | JoinOf from, VariantResult(i, cells) -> from[i], cells
                        | t, _ -> t, [| Cell result |]

                    VariantResult(List.findIndex ((=) held) types, cells)
                | _ -> result)
        | HoldsType(value, t) ->
            match value.Type with
            | JoinOf types ->
                match (this.Contents value).Value with
                | VariantResult(i, _) -> BoolResult(List.contains types[i] (membersOf t))
                | NotSet when leaving.IsStaying -> impossible e.Pos "it reads memory that has no defined value"
                | _ -> UnitResult
            | _ -> this.Then value (fun _ -> BoolResult true)
        | Build parts when (match e.Type with NamedStruct id -> source.Layouts.Unions.Contains id.Id | _ -> false) ->
            let id = (match e.Type with NamedStruct id -> id | _ -> failwith "this is a struct")

            this.All (List.map snd parts) (fun values ->
                let cells = source.Layouts.Struct id |> List.map (fun _ -> Cell NotSet) |> List.toArray
                cells[fst parts.Head] <- Cell values.Head
                Parts cells)
        | Build parts when (source.Layouts.Bits e.Type).IsSome ->
            let positions = (source.Layouts.Bits e.Type).Value.Positions

            this.All (List.map snd parts) (fun values ->
                (0I, parts, values)
                |||> List.fold2 (fun whole (i, part) value ->
                    let first, count = positions[i]
                    intoBits part.Type first count value whole)
                |> IntegerResult)
        | CStringValue text ->
            let bytes = System.Text.Encoding.UTF8.GetBytes text
            PointerResult(Cell(IntegerResult(if bytes.Length = 0 then 0I else bigint (int bytes[0])), CText = text))
        | Utf16StringValue text ->
            PointerResult(Cell(IntegerResult(if text = "" then 0I else bigint (int text[0])), Utf16Text = text))
        | FunctionPointer(id, _) -> FunctionResult id
        | CallPointer _ -> impossible e.Pos "it calls a function through a C function pointer"
        | Build parts ->
            this.All (List.map snd parts) (fun values -> Parts(inOrder parts values))
        | BuildVariant(variant, parts) ->
            this.All (List.map snd parts) (fun values -> VariantResult(variant, inOrder parts values))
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
            this.Then left (fun a -> if isTrue a = isAnd then this.Eval right else a)
        | Convert value ->
            this.Then value (fun value ->
                match value, e.Type with
                | IntegerResult n, FloatingType F32 -> FloatResult(float (float32 n))
                | IntegerResult n, FloatingType F64 -> FloatResult(float n)
                | FloatResult n, t -> FloatResult(round t n)
                | CharResult c, IntegerType _ -> IntegerResult(bigint c)
                | IntegerResult n, CharType -> CharResult(int n)
                | _ -> value)
        | Fits(value, target) ->
            this.Then value (fun value ->
                match value, target with
                | IntegerResult n, IntegerType t -> BoolResult(n >= minValue t && n <= maxValue t)
                | IntegerResult n, CharType -> BoolResult(isCharacter n)
                | IntegerResult n, NamedEnum _ -> BoolResult(source.Layouts.Numbers target |> Option.exists (snd >> List.contains n))
                | CharResult c, IntegerType t -> BoolResult(bigint c <= maxValue t)
                | FloatResult n, IntegerType t ->
                    BoolResult(System.Double.IsFinite n && bigint (truncate n) >= minValue t && bigint (truncate n) <= maxValue t)
                | _ -> BoolResult true)
        // The compiler itself removes the type of a pointer, to call a function in a table.
        | CastAddress({ Type = PointerTo(UnitType, _) } as pointer) when not e.Type.IsCFunction -> this.Eval pointer
        | CastAddress _ | PointsTo _ | Offset _ | SliceFrom _ -> impossible e.Pos "it works with an address"
        | SizeOf t -> IntegerResult(bigint (fst (sizeAndAlignment source.Layouts t)))
        | AlignmentOf t -> IntegerResult(bigint (max 1L (snd (sizeAndAlignment source.Layouts t))))
        | SameBits value -> this.Eval value
        | IntoField(value, id, i) ->
            this.Then value (fun value ->
                let _, count = (source.Layouts.Bits(NamedStruct id)).Value.Positions[i]
                let low, high = numbersInField source.Layouts e.Type count
                let number = numberOf value

                if number < low || number > high then
                    impossible e.Pos $"a value does not fit in the bits of `{(List.item i (source.Layouts.Struct id)).Name}`"

                value)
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
                | CharResult c, IntegerType t -> fits t (bigint c)
                | IntegerResult n, CharType ->
                    if not (isCharacter n) then impossible e.Pos "a value is not a valid character"
                    CharResult(int n)
                | IntegerResult n, NamedEnum _ ->
                    match source.Layouts.Numbers e.Type |> Option.bind (snd >> List.tryFindIndex ((=) n)) with
                    | Some i -> VariantResult(i, [||])
                    | None -> impossible e.Pos $"{typeName e.Type} has no variant with this number"
                | IntegerResult n, FloatingType F32 -> FloatResult(float (float32 n))
                | IntegerResult n, _ -> FloatResult(float n)
                | FloatResult n, IntegerType t ->
                    if not (System.Double.IsFinite n) then impossible e.Pos $"a value does not fit in {intName t}"
                    fits t (bigint (truncate n))
                | FloatResult n, t -> FloatResult(round t n)
                | _ -> failwith "a cast needs a number")
        | CallSlot _ | FromJoinSlot _ -> failwith "only C code uses the shared functions"
        | CallFunction(id, _, args) ->
            this.All args (this.Call e.Pos id)
        | Panic message ->
            this.Then message (function
                | StringResult text -> impossible e.Pos $"it stops with \"{text}\""
                | _ -> failwith "the message must be a string")
        // A mistake in this message ends the evaluation too, so another message would not explain more.
        | DisplayPanic _ when not (isNull message) -> impossible e.Pos "it stops while it displays a message"
        | DisplayPanic call ->
            try
                try
                    this.Eval call |> ignore
                with Impossible(_, reason) when not (isNull message) && reason <> "" ->
                    impossible e.Pos $"it stops with a message that cannot be displayed during compilation, because {reason}"

                if isNull message then UnitResult else impossible e.Pos $"it stops with \"{message}\""
            finally
                message <- null
        | Sequence(statements, value) ->
            let deferred = Stack<TypedStatement * DeferKind>()

            let rec loop statements =
                match statements with
                | [] -> this.Eval value
                | Deferred(statement, kind) :: rest ->
                    deferred.Push((statement, kind))
                    loop rest
                | statement :: rest ->
                    this.Statement statement
                    if leaving.IsStaying then loop rest else UnitResult

            let result = loop statements

            // They run however control leaves, and do not change where it goes.
            let target = leaving
            leaving <- Staying

            for statement, kind in deferred do
                let runs =
                    match kind, target with
                    | Always, _ -> true
                    | _, ToCaller(_, isFailure) -> isFailure
                    | OnFailureOrValue, Staying -> isFailure e.Type result
                    | _ -> false

                if runs then this.Statement statement

            leaving <- target
            result
        | Choose(condition, first, second) ->
            this.Then condition (fun holds -> this.Eval(if isTrue holds then first else second))
        | Select arms ->
            let rec tryArms arms =
                match arms with
                | [] -> failwith "some arm must match"
                | arm :: rest ->
                    let test e = (match this.Eval e with BoolResult true -> true | _ -> false)

                    if not (arm.Test |> Option.forall test) then
                        tryArms rest
                    else
                        for v, value in arm.Bindings do
                            variables[v.Id] <- Cell(this.Eval value)

                        let holds = arm.Guard |> Option.forall test
                        if not leaving.IsStaying then UnitResult
                        elif holds then this.Eval arm.Body
                        else tryArms rest

            tryArms arms
        | WhileLoop(id, condition, body) ->
            let mutable go = true

            while go do
                let holds = this.Eval condition
                go <- leaving.IsStaying && isTrue holds && this.Repeat id body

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
                            variables[variable.Id] <- Cell(IntegerResult n)
                            go <- this.Repeat id body
                            n <- n + 1I

                        UnitResult
                    | _ -> failwith "a range needs integers"))
        | ReturnValue returned ->
            this.Then returned (fun value ->
                leaving <- ToCaller(value, isFailure returned.Type value)
                UnitResult)
        | BreakLoop id ->
            leaving <- ToEndOf id
            UnitResult
        | ContinueLoop id ->
            leaving <- ToNextOf id
            UnitResult

    member private this.Call pos id (values: Value list) : Value =
        let f =
            match source.Function id with
            | Some f -> f
            | None -> impossible pos ""

        match f.Body, f.Name, values with
        | Some _, ("std.output\u0001print" | "std.output\u0001print_part" | "std.output\u0001print_error"), _ -> impossible pos "it prints"
        | None, "core_char", [ IntegerResult code ] -> CharResult(int code)
        | None, "core_count_ones", [ IntegerResult bits ] -> IntegerResult(bigint (BitOperations.PopCount(uint64 bits)))
        | None, "core_leading_zeros", [ IntegerResult bits ] -> IntegerResult(bigint (BitOperations.LeadingZeroCount(uint64 bits)))
        | None, "core_trailing_zeros", [ IntegerResult bits ] -> IntegerResult(bigint (BitOperations.TrailingZeroCount(uint64 bits)))
        | None, "core_swap_bytes", [ IntegerResult bits ] ->
            IntegerResult(bigint (System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(uint64 bits)))
        | None, _, _ when f.Linkage <> OnlyHere -> impossible pos $"it calls the C function `{f.Name}`"
        | None, ("core_heap_alloc" | "core_heap_free" | "core_address"), _ -> impossible pos "it uses the heap"
        | None, name, _ when name.StartsWith "core_atomic" -> impossible pos "it uses an atomic operation"
        | None, name, _ when name.StartsWith "core_volatile" -> impossible pos "it uses the hardware"
        | None, ("core_text_signed" | "core_text_unsigned"), IntegerResult n :: IntegerResult numberBase :: _ ->
            StringResult(textInBase n (int numberBase))
        | None, "core_text_char", CharResult code :: _ -> StringResult(System.Char.ConvertFromUtf32 code)
        | None, ("core_text_f32" | "core_text_f64" | "core_text_decimals"), FloatResult n :: _ when (special n).IsSome ->
            StringResult (special n).Value
        | None, "core_text_f32", FloatResult n :: _ -> StringResult(textOfFloat F32 n)
        | None, "core_text_f64", FloatResult n :: _ -> StringResult(textOfFloat F64 n)
        | None, "core_text_decimals", FloatResult n :: IntegerResult decimals :: _ -> StringResult(textWithDecimals n (int decimals))
        | None, "core_begin_panic", _ ->
            message <- System.Text.StringBuilder()
            BoolResult true
        | None, "core_write", [ StringResult text; _ ] when not (isNull message) ->
            message.Append text |> ignore
            UnitResult
        // `DisplayPanic` reports the message.
        | None, "core_end_panic", _ -> UnitResult
        | None, "core_write", _ -> impossible pos "it prints"
        | None, _, _ -> impossible pos $"it calls `{f.Name}`"
        | Some body, _, _ ->
            if depth >= maxDepth then impossible pos $"`{f.Name}` calls itself too deeply"
            let outer = variables
            variables <- Dictionary()
            List.iter2 (fun (p: Variable) value -> variables[p.Id] <- Cell value) f.Parameters values
            depth <- depth + 1

            let value =
                try
                    this.Eval body
                with Impossible(inside, reason) when inside < 0 && pos >= 0 ->
                    // The program contains the call, but not the function, which is in `core.cat`.
                    impossible pos reason

            depth <- depth - 1
            variables <- outer

            match leaving with
            | ToCaller(value, _) ->
                leaving <- Staying
                value
            | _ -> value

    member private _.Reset() =
        steps <- 0L
        depth <- 0
        leaving <- Staying
        inProgress.Clear()

    /// Computes something, or gives the position and the reason why it is not possible.
    member private this.Try(compute: unit -> 'a) : Result<'a, Pos * string> =
        // A computation can start while another one is running, if that one needs the length of an array.
        let outer = variables, leaving, steps, depth

        try
            try
                Ok(compute ())
            with Impossible(pos, reason) ->
                Error(pos, reason)
        finally
            let v, l, s, d = outer
            variables <- v
            leaving <- l
            steps <- s
            depth <- d

    /// Computes the length of an array.
    member this.Number(e: TypedExpr) : Result<bigint, Pos * string> =
        this.Try(fun () ->
            variables <- Dictionary()
            leaving <- Staying
            numberOf (this.Eval e))

    /// Computes a value of any type.
    member this.Value(e: TypedExpr) : Result<Value, Pos * string> =
        this.Try(fun () ->
            variables <- Dictionary()
            leaving <- Staying
            this.Eval e)

    /// Computes a condition.
    member this.Condition(e: TypedExpr) : Result<bool, Pos * string> =
        this.Try(fun () ->
            variables <- Dictionary()
            leaving <- Staying
            isTrue (this.Eval e))

    /// Computes the starting value of every global variable. `mistakeIn` gives the reason why the threads cannot start with
    /// copies of a value, if there is one.
    member this.Globals (globals: TypedGlobal list) (mistakeIn: TypedGlobal -> Cell -> string option) (lineOf: Pos -> Pos -> string) : Result<(Variable * Cell) list, Diagnostic list> =
        let errors = ResizeArray<Diagnostic>()

        let values =
            [ for g in globals do
                  this.Reset()

                  match this.Try(fun () -> this.Start g) with
                  | Ok value -> g, value
                  | Error(_, "") -> failed.Add g.Variable.Id |> ignore
                  | Error(pos, reason) ->
                      failed.Add g.Variable.Id |> ignore

                      errors.Add
                          { Pos = g.Start.Pos
                            Message = $"this value cannot be computed during compilation: {reason} ({lineOf g.Start.Pos pos})" } ]

        // The computation of a variable can still change memory that an earlier value refers to.
        for g, value in values |> List.filter (fun (g, _) -> g.IsThread) do
            mistakeIn g value |> Option.iter (fun message -> errors.Add { Pos = g.Start.Pos; Message = message })

        if errors.Count = 0 then Ok(values |> List.map (fun (g, value) -> g.Variable, value)) else Error(errors |> Seq.sortBy _.Pos |> List.ofSeq)
