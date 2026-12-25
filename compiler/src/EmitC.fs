/// Writes a checked program as C, which Clang then compiles.
///
/// Every intermediate value gets a variable of its own. C does not define the order in which it evaluates operands and
/// arguments, and CatLang does: from left to right. Clang removes the extra variables again.
module CatLang.EmitC

open System.Collections.Generic
open System.Globalization
open System.Text
open CatLang.Syntax
open CatLang.Typed
open CatLang.Evaluate

let private simpleType t =
    match t with
    | IntegerType USize -> "size_t"
    | IntegerType t -> $"""{if isSigned t then "int" else "uint"}{bits t}_t"""
    | FloatingType F32 -> "float"
    | FloatingType F64 -> "double"
    | BoolType -> "bool"
    | StringType -> "cat_string"
    | CharType -> "uint32_t"
    | UnitType | NeverType -> "void"
    | TupleOf _ | NamedStruct _ | NamedEnum _ -> failwith "this type needs a definition"

/// Whether values of the type exist when the program runs.
let private hasValue t = t <> UnitType && t <> NeverType

/// The unsigned type in which integer arithmetic is done, because a signed overflow is undefined in C.
let private wide t = if bits t = 64 then "uint64_t" else "uint32_t"

let private integerConstant t (value: bigint) =
    let number = if value < 0I then $"(-{-value - 1I}LL - 1)" else $"{value}ULL"
    $"(({simpleType (IntegerType t)}){number})"

let private floatConstant t (digits: string) =
    let text =
        match t with
        | F32 -> System.Single.Parse(digits, CultureInfo.InvariantCulture).ToString("E8", CultureInfo.InvariantCulture) + "f"
        | F64 -> System.Double.Parse(digits, CultureInfo.InvariantCulture).ToString("E16", CultureInfo.InvariantCulture)

    text

/// The text between the braces of a `cat_string`.
let private stringConstant (text: string) =
    let bytes = Encoding.UTF8.GetBytes text

    let escape (b: byte) =
        let c = char b
        if b >= 32uy && b < 127uy && c <> '"' && c <> '\\' && c <> '?' then string c
        else "\\" + System.Convert.ToString(int b, 8).PadLeft(3, '0')

    let content = bytes |> Array.map escape |> System.String.Concat
    $"{{(const uint8_t *)\"{content}\", {bytes.Length}}}"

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

type private Emitter(program: TypedProgram, globals: (Variable * Value) list, lineOf: Pos -> int) =
    let out = StringBuilder()
    let mutable depth = 0
    let mutable temporaries = 0

    let functions = program.Functions |> List.map (fun f -> f.Id, f) |> Map.ofList

    /// The C definitions of tuples, structs, and enums, in the order in which they need each other.
    let definitions = StringBuilder()
    let typeNames = Dictionary<Type, string>()
    let equalities = Dictionary<Type, string>()

    let rec cType t =
        match t with
        | TupleOf _ | NamedStruct _ | NamedEnum _ ->
            match typeNames.TryGetValue t with
            | true, name -> name
            | _ ->
                let name =
                    match t with
                    | NamedStruct id | NamedEnum id -> cName "s" id.Id id.Name
                    | _ -> $"tuple{typeNames.Count + 1}"

                typeNames.Add(t, name)
                define t name
                name
        | _ -> simpleType t

    and fields (types: Type list) =
        let list =
            types
            |> List.indexed
            |> List.filter (fun (_, t) -> hasValue t)
            |> List.map (fun (i, t) -> $"{cType t} f{i};")

        // An empty struct is not allowed in C.
        if list.IsEmpty then "char empty;" else String.concat " " list

    and define t name =
        let body =
            match t with
            | TupleOf types -> fields types
            | NamedStruct id -> fields (program.Layouts.Structs[id.Id] |> List.map _.Type)
            | NamedEnum id ->
                let variants = program.Layouts.Enums[id.Id]
                let tag = if variants.Length <= 256 then "uint8_t tag;" else "uint32_t tag;"

                let contents =
                    variants
                    |> List.indexed
                    |> List.filter (fun (_, v) -> v.Fields |> List.exists (fun f -> hasValue f.Type))
                    |> List.map (fun (i, v) -> $"struct {{ {fields (v.Fields |> List.map _.Type)} }} v{i};")

                if contents.IsEmpty then tag
                else $"""{tag} union {{ {String.concat " " contents} }} as;"""
            | _ -> failwith "this type needs no definition"

        definitions.Append($"typedef struct {{ {body} }} {name};\n") |> ignore

    /// A C expression for whether two values are equal.
    let rec equal t a b =
        match t with
        | UnitType | NeverType -> "true"
        | StringType -> $"cat_string_equal({a}, {b})"
        | TupleOf _ | NamedStruct _ | NamedEnum _ ->
            let name =
                match equalities.TryGetValue t with
                | true, name -> name
                | _ ->
                    let name = $"equal_{cType t}"
                    equalities.Add(t, name)
                    let body = equalityBody t
                    definitions.Append($"static bool {name}({cType t} a, {cType t} b) {{ {body} }}\n") |> ignore
                    name

            $"{name}({a}, {b})"
        | _ -> $"{a} == {b}"

    and equalityBody t =
        let all path (types: Type list) =
            types
            |> List.indexed
            |> List.filter (fun (_, t) -> hasValue t)
            |> List.map (fun (i, t) -> $"""({equal t $"a{path}.f{i}" $"b{path}.f{i}"})""")
            |> fun parts -> if parts.IsEmpty then "true" else String.concat " && " parts

        match t with
        | TupleOf types -> $"""return {all "" types};"""
        | NamedStruct id -> $"""return {all "" (program.Layouts.Structs[id.Id] |> List.map _.Type)};"""
        | NamedEnum id ->
            let cases =
                program.Layouts.Enums[id.Id]
                |> List.indexed
                |> List.filter (fun (_, v) -> v.Fields |> List.exists (fun f -> hasValue f.Type))
                |> List.map (fun (i, v) -> $"""case {i}: return {all $".as.v{i}" (v.Fields |> List.map _.Type)};""")
                |> String.concat " "

            $"if (a.tag != b.tag) return false; switch (a.tag) {{ {cases} default: return true; }}"
        | _ -> failwith "this type is compared directly"

    /// A computed value, in the form that C accepts for the starting value of a global variable.
    let rec initializer t value =
        let parts types values =
            List.zip types values
            |> List.indexed
            |> List.filter (fun (_, (t, _)) -> hasValue t)
            |> List.map (fun (i, (t, value)) -> $".f{i} = {initializer t value}")
            |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

        match value, t with
        | IntegerResult n, IntegerType t -> integerConstant t n
        | FloatResult n, _ when System.Double.IsNaN n -> "NAN"
        | FloatResult n, _ when System.Double.IsInfinity n -> if n > 0.0 then "INFINITY" else "-INFINITY"
        | FloatResult n, FloatingType t -> floatConstant t (n.ToString("E16", CultureInfo.InvariantCulture))
        | BoolResult b, _ -> if b then "true" else "false"
        | CharResult c, _ -> string c
        | StringResult text, _ -> stringConstant text
        | Parts values, TupleOf types -> $"{{ {parts types values} }}"
        | Parts values, NamedStruct id -> $"{{ {parts (program.Layouts.Structs[id.Id] |> List.map _.Type) values} }}"
        | VariantResult(i, values), NamedEnum id ->
            let types = (List.item i program.Layouts.Enums[id.Id]).Fields |> List.map _.Type
            let contents = if List.exists hasValue types then $", .as.v{i} = {{ {parts types values} }}" else ""
            $"{{ .tag = {i}{contents} }}"
        | _ -> failwith "the value does not have its type"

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

    let zero t =
        match t with
        | StringType | TupleOf _ | NamedStruct _ | NamedEnum _ -> $"(({cType t}){{0}})"
        | _ -> "0"

    /// The C expression for a variable or a part of one, which can also be assigned to.
    let rec place (e: TypedExpr) =
        match e.Kind with
        | Read v -> variableName v
        | Part(inner, i) -> $"{place inner}.f{i}"
        | Contents(inner, variant, i) -> $"{place inner}.as.v{variant}.f{i}"
        | _ -> failwith "this is not a place"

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
        | StringValue text -> $"((cat_string){stringConstant text})"
        | CharValue value -> $"((uint32_t){value})"
        | UnitValue -> ""
        | Read _ | Part _ | Contents _ ->
            match rootOf e with
            | Some _ when not (hasValue e.Type) -> ""
            | Some v when v.CanChange -> hold e.Type (place e)
            | Some _ -> place e
            | None ->
                match e.Kind with
                | Part(value, i) ->
                    let value = this.Expr value
                    if hasValue e.Type then $"{value}.f{i}" else ""
                | _ -> failwith "the contents of a variant are only read from a variable"
        | HoldsVariant(value, variant) -> hold BoolType $"{this.Expr value}.tag == {variant}"
        | Build parts -> hold e.Type $"({cType e.Type}){{ {this.Parts parts} }}"
        | BuildVariant(variant, parts) ->
            let contents = this.Parts parts
            let contents = if contents = "0" then "" else $", .as.v{variant} = {{ {contents} }}"
            hold e.Type $"({cType e.Type}){{ .tag = {variant}{contents} }}"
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

            match left.Type, op with
            | (IntegerType _ | FloatingType _ | CharType | BoolType), _ -> hold BoolType $"{a} {operatorText op} {b}"
            | t, Equal -> hold BoolType (equal t a b)
            | t, _ -> hold BoolType $"!({equal t a b})"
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
                | CharType -> "char"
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
        | Select arms ->
            let result = if hasValue e.Type then newTemporary () else ""
            let id = temporaries <- temporaries + 1; temporaries
            if result <> "" then line $"{cType e.Type} {result};"

            for arm in arms do
                match arm.Test with
                | Some test -> line $"if ({this.Expr test}) {{"
                | None -> line "{"

                nested (fun () ->
                    for v, value in arm.Bindings do
                        this.Statement(Declare(v, value))

                    let body () =
                        let value = this.Expr arm.Body
                        if result <> "" then line $"{result} = {value};"
                        line $"goto matched_{id};"

                    match arm.Guard with
                    | Some guard ->
                        line $"if ({this.Expr guard}) {{"
                        nested body
                        line "}"
                    | None -> body ())

                line "}"

            line "__builtin_unreachable();"
            line $"matched_{id}:;"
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
        | Store(target, value) ->
            let value = this.Expr value
            if hasValue target.Type then line $"{place target} = {value};"

    /// The parts of a new value, computed in the order in which they are given.
    member private this.Parts(parts: (int * TypedExpr) list) : string =
        [ for i, part in parts do
              let value = this.Expr part
              if hasValue part.Type then $".f{i} = {value}" ]
        |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

    member this.Run() : string =
        for v, value in globals do
            if hasValue v.Type then line $"static {cType v.Type} {variableName v} = {initializer v.Type value};"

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
        $"{definitions}{out}"

/// `lineOf` gives the line of a position, for the messages of runtime checks.
let emit (fileName: string) (lineOf: Pos -> int) (runtime: string) (program: TypedProgram) globals : string =
    let file = fileName.Replace("\\", "/").Replace("\"", "\\\"")
    $"#define CAT_FILE \"{file}\"\n{runtime}\n{Emitter(program, globals, lineOf).Run()}"
