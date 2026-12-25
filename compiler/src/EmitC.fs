/// Writes a checked program as C, which Clang then compiles.
///
/// Every intermediate value gets a variable of its own. C does not define the order in which it evaluates operands and
/// arguments, and CatLang does: from left to right. Clang removes the extra variables again.
module CatLang.EmitC

open System.Globalization
open System.Text
open CatLang.Syntax
open CatLang.Typed

let private cType t =
    match t with
    | IntegerType USize -> "size_t"
    | IntegerType t -> $"""{if isSigned t then "int" else "uint"}{bits t}_t"""
    | FloatingType F32 -> "float"
    | FloatingType F64 -> "double"
    | BoolType -> "bool"
    | StringType -> "cat_string"
    | UnitType | NeverType -> "void"

/// Whether values of the type exist when the program runs.
let private hasValue t = t <> UnitType && t <> NeverType

/// The unsigned type in which integer arithmetic is done, because a signed overflow is undefined in C.
let private wide t = if bits t = 64 then "uint64_t" else "uint32_t"

let private integerConstant t (value: bigint) =
    let number = if value < 0I then $"(-{-value - 1I}LL - 1)" else $"{value}ULL"
    $"(({cType (IntegerType t)}){number})"

let private floatConstant t (digits: string) =
    let text =
        match t with
        | F32 -> System.Single.Parse(digits, CultureInfo.InvariantCulture).ToString("E8", CultureInfo.InvariantCulture) + "f"
        | F64 -> System.Double.Parse(digits, CultureInfo.InvariantCulture).ToString("E16", CultureInfo.InvariantCulture)

    text

let private stringConstant (text: string) =
    let bytes = Encoding.UTF8.GetBytes text

    let escape (b: byte) =
        let c = char b
        if b >= 32uy && b < 127uy && c <> '"' && c <> '\\' && c <> '?' then string c
        else "\\" + System.Convert.ToString(int b, 8).PadLeft(3, '0')

    let content = bytes |> Array.map escape |> System.String.Concat
    $"((cat_string){{(const uint8_t *)\"{content}\", {bytes.Length}}})"

let private cName prefix id (name: string) =
    let readable = name |> String.filter (fun c -> System.Char.IsAsciiLetterOrDigit c || c = '_')
    $"{prefix}{id}_{readable}"

let private variableName (v: Variable) = cName "v" v.Id v.Name
let private functionName (f: TypedFunction) = cName "f" f.Id f.Name

let private operatorText op =
    match op with
    | Add | WrapAdd -> "+"
    | Sub | WrapSub -> "-"
    | Mul | WrapMul -> "*"
    | Div -> "/"
    | Rem -> "%"
    | BitAnd -> "&"
    | BitOr -> "|"
    | BitXor -> "^"
    | ShiftLeft -> "<<"
    | ShiftRight -> ">>"
    | Equal -> "=="
    | NotEqual -> "!="
    | Less -> "<"
    | LessEqual -> "<="
    | Greater -> ">"
    | GreaterEqual -> ">="
    | And -> "&&"
    | Or -> "||"

type private Emitter(program: TypedProgram, lineOf: Pos -> int) =
    let out = StringBuilder()
    let mutable depth = 0
    let mutable temporaries = 0

    let functions = program.Functions |> List.map (fun f -> f.Id, f) |> Map.ofList

    let line (text: string) = out.Append(' ', depth * 4).Append(text).Append('\n') |> ignore

    let nested body =
        depth <- depth + 1
        body ()
        depth <- depth - 1

    let newTemporary () =
        temporaries <- temporaries + 1
        $"t{temporaries}"

    /// Stores a C expression in a variable, and gives the name of the variable.
    let hold t (value: string) =
        let name = newTemporary ()
        line $"{cType t} {name} = {value};"
        name

    let failIf condition pos message = line $"if ({condition}) cat_fail({lineOf pos}, \"{message}\");"

    let signature (f: TypedFunction) =
        let parameters =
            f.Parameters
            |> List.filter (fun p -> hasValue p.Type)
            |> List.map (fun p -> $"{cType p.Type} {variableName p}")

        let parameters = if parameters.IsEmpty then "void" else String.concat ", " parameters
        $"static {cType f.Result} {functionName f}({parameters})"

    let zero t = if t = StringType then "((cat_string){0})" else "0"

    let integerArithmetic pos op t a b overflow checkZero =
        let c = cType (IntegerType t)
        let wide = wide t
        let wrapped (a: string) op (b: string) = $"({c})(({wide}){a} {op} ({wide}){b})"

        match op, overflow with
        | (Add | Sub | Mul), Checked ->
            let result = newTemporary ()
            let builtin = match op with Add -> "add" | Sub -> "sub" | _ -> "mul"
            line $"{c} {result};"
            failIf $"__builtin_{builtin}_overflow({a}, {b}, &{result})" pos "integer overflow"
            result
        | (Div | Rem), _ ->
            if checkZero then failIf $"{b} == 0" pos "integer division by zero"
            let plain = $"({c})({a} {operatorText op} {b})"

            if isSigned t then
                // The smallest value divided by -1 does not fit, and is undefined in C.
                if overflow = Checked then
                    failIf $"{b} == -1 && {a} == {integerConstant t (minValue t)}" pos "integer overflow"

                hold (IntegerType t) $"""{b} == -1 ? {if op = Div then wrapped "0" "-" a else "0"} : {plain}"""
            else
                hold (IntegerType t) plain
        | _ -> hold (IntegerType t) (wrapped a (operatorText op) b)

    /// A shift by the number of bits in the type or more moves every bit out. It is undefined in C.
    let shift op t a b =
        let c = cType (IntegerType t)
        let isTooFar = $"(uint64_t){b} >= {bits t}"

        match op with
        | ShiftLeft -> hold (IntegerType t) $"{isTooFar} ? 0 : ({c})(({wide t}){a} << {b})"
        | _ when isSigned t -> hold (IntegerType t) $"({c})({a} >> ({isTooFar} ? {bits t - 1} : {b}))"
        | _ -> hold (IntegerType t) $"{isTooFar} ? 0 : ({c})({a} >> {b})"

    let checkFits pos from target value =
        let message = $"the value does not fit in {typeName target}"

        match from, target with
        | IntegerType from, IntegerType t ->
            if minValue from < minValue t then
                failIf $"{value} < {integerConstant from (minValue t)}" pos message

            if maxValue from > maxValue t then
                failIf $"{value} > {integerConstant from (maxValue t)}" pos message
        | FloatingType _, IntegerType t ->
            // Both limits are powers of two (or 0), so they are exact. The comparison is false for NaN.
            let low = float (minValue t)
            let high = float (maxValue t + 1I)

            let text limit =
                if limit = 0.0 then "0.0"
                else
                    let sign = if limit < 0.0 then "-" else ""
                    $"{sign}0x1p{int (System.Math.Log2(abs limit))}"

            failIf $"!(trunc((double){value}) >= {text low} && trunc((double){value}) < {text high})" pos message
        | _ -> ()

    /// Writes the statements that compute an expression, and gives a C expression for its value. The C expression has no
    /// effects, and its value cannot change later.
    member private this.Expr(e: TypedExpr) : string =
        match e.Kind with
        | IntValue value ->
            match e.Type with
            | IntegerType t -> integerConstant t value
            | _ -> failwith "an integer constant must have an integer type"
        | FloatValue digits ->
            match e.Type with
            | FloatingType t -> floatConstant t digits
            | _ -> failwith "a floating-point constant must have a floating-point type"
        | BoolValue value -> if value then "true" else "false"
        | StringValue text -> stringConstant text
        | UnitValue -> ""
        | Read v ->
            if not (hasValue v.Type) then ""
            elif v.CanChange then hold v.Type (variableName v)
            else variableName v
        | NegateValue(value, overflow) ->
            let v = this.Expr value

            match e.Type with
            | IntegerType t -> integerArithmetic e.Pos Sub t (integerConstant t 0I) v overflow false
            | _ -> hold e.Type $"-{v}"
        | NotValue value -> hold BoolType $"!{this.Expr value}"
        | BitNotValue value -> hold e.Type $"({cType e.Type})~{this.Expr value}"
        | Arithmetic(op, left, right, overflow, checkZero) ->
            let a = this.Expr left
            let b = this.Expr right

            match e.Type, op with
            | IntegerType t, (ShiftLeft | ShiftRight) -> shift op t a b
            | IntegerType t, _ -> integerArithmetic e.Pos op t a b overflow checkZero
            | FloatingType F32, Rem -> hold e.Type $"fmodf({a}, {b})"
            | _, Rem -> hold e.Type $"fmod({a}, {b})"
            | _ -> hold e.Type $"{a} {operatorText op} {b}"
        | Compare(op, left, right) ->
            let a = this.Expr left
            let b = this.Expr right

            match left.Type with
            | UnitType -> if op = Equal then "true" else "false"
            | StringType -> hold BoolType $"""{if op = Equal then "" else "!"}cat_string_equal({a}, {b})"""
            | _ -> hold BoolType $"{a} {operatorText op} {b}"
        | ShortCircuit(isAnd, left, right) ->
            let result = newTemporary ()
            line $"bool {result} = {this.Expr left};"
            line $"""if ({if isAnd then "" else "!"}{result}) {{"""
            nested (fun () -> line $"{result} = {this.Expr right};")
            line "}"
            result
        | Convert value ->
            let v = this.Expr value
            if value.Type = NeverType then (if hasValue e.Type then zero e.Type else "")
            else hold e.Type $"({cType e.Type}){v}"
        | Wrap value -> hold e.Type $"({cType e.Type}){this.Expr value}"
        | CheckedCast(value, isChecked) ->
            let v = this.Expr value
            if isChecked then checkFits e.Pos value.Type e.Type v
            hold e.Type $"({cType e.Type}){v}"
        | CallFunction(id, args) ->
            let values = args |> List.map (fun arg -> arg.Type, this.Expr arg)
            let values = values |> List.filter (fst >> hasValue) |> List.map snd |> String.concat ", "
            let call = $"{functionName functions[id]}({values})"

            if hasValue e.Type then
                hold e.Type call
            else
                line $"{call};"
                ""
        | Print(value, toError, endLine) ->
            let v = this.Expr value
            let stream = if toError then "stderr" else "stdout"

            let kind =
                match value.Type with
                | IntegerType t -> if isSigned t then "int" else "uint"
                | FloatingType F32 -> "f32"
                | FloatingType F64 -> "f64"
                | BoolType -> "bool"
                | _ -> "string"

            line $"cat_write_{kind}({stream}, {v});"
            if endLine then line $"fputc('\\n', {stream});"
            ""
        | Panic message ->
            line $"cat_panic({lineOf e.Pos}, {this.Expr message});"
            ""
        | Assert(condition, message) ->
            let holds = this.Expr condition
            let text = this.Expr message
            line $"if (!{holds}) cat_panic({lineOf e.Pos}, {text});"
            ""
        | Sequence(statements, value) ->
            for statement in statements do
                this.Statement statement

            this.Expr value
        | Choose(condition, first, second) ->
            let result = if hasValue e.Type then newTemporary () else ""
            let condition = this.Expr condition
            if result <> "" then line $"{cType e.Type} {result};"

            let branch (value: TypedExpr) =
                nested (fun () ->
                    let v = this.Expr value
                    if result <> "" then line $"{result} = {v};")

            line $"if ({condition}) {{"
            branch first

            if second.Kind <> UnitValue then
                line "} else {"
                branch second

            line "}"
            result
        | WhileLoop(id, condition, body) ->
            line "for (;;) {"

            nested (fun () ->
                line $"if (!{this.Expr condition}) break;"
                this.Expr body |> ignore
                line $"continue_{id}:;")

            line "}"
            line $"break_{id}:;"
            ""
        | RangeLoop(id, variable, start, stop, inclusive, body) ->
            let c = cType variable.Type
            let counter = newTemporary ()
            line $"{c} {counter} = {this.Expr start};"
            let last = hold variable.Type (this.Expr stop)
            line $"""if ({counter} {if inclusive then "<=" else "<"} {last}) for (;;) {{"""

            nested (fun () ->
                line $"{c} {variableName variable} = {counter};"
                this.Expr body |> ignore
                line $"continue_{id}:;"

                // The last number of an inclusive range can be the largest of its type, so it is never passed.
                if inclusive then
                    line $"if ({counter} == {last}) break;"
                    line $"{counter}++;"
                else
                    line $"if (++{counter} == {last}) break;")

            line "}"
            line $"break_{id}:;"
            ""
        | ReturnValue value ->
            let v = this.Expr value
            line (if v = "" then "return;" else $"return {v};")
            ""
        | BreakLoop id ->
            line $"goto break_{id};"
            ""
        | ContinueLoop id ->
            line $"goto continue_{id};"
            ""

    member private this.Statement(statement: TypedStatement) =
        match statement with
        | Evaluate e -> this.Expr e |> ignore
        | Declare(v, start) ->
            let value = this.Expr start
            if hasValue v.Type then line $"{cType v.Type} {variableName v} = {value};"
        | Store(v, value) ->
            let value = this.Expr value
            if hasValue v.Type then line $"{variableName v} = {value};"

    member this.Run() : string =
        for f in program.Functions do
            line $"{signature f};"

        for f in program.Functions do
            line ""
            line $"{signature f} {{"

            nested (fun () ->
                let value = this.Expr f.Body
                if value <> "" && hasValue f.Result then line $"return {value};")

            line "}"

        line ""
        line "int main(void) {"

        nested (fun () ->
            line "cat_start();"
            line $"{functionName functions[program.Main]}();"
            line "return 0;")

        line "}"
        out.ToString()

/// `lineOf` gives the line of a position, for the messages of runtime checks.
let emit (fileName: string) (lineOf: Pos -> int) (runtime: string) (program: TypedProgram) : string =
    let file = fileName.Replace("\\", "/").Replace("\"", "\\\"")
    $"#define CAT_FILE \"{file}\"\n{runtime}\n{Emitter(program, lineOf).Run()}"
