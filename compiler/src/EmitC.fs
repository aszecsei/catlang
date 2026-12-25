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
    | _ -> failwith "this type needs a definition"

/// Whether values of the type exist when the program runs.
let private hasValue t =
    match t with
    | UnitType | NeverType | Const(UnitType | NeverType) -> false
    | _ -> true

/// The type without `const`, which makes no difference in C.
let rec private plain t =
    match t with
    | Const t -> plain t
    | PointerTo(t, _) -> PointerTo(plain t, false)
    | SliceOf(t, _) -> SliceOf(plain t, false)
    | ArrayOf(t, length) -> ArrayOf(plain t, length)
    | TupleOf types -> TupleOf(List.map plain types)
    | JoinOf types -> joinOf (List.map plain types)
    | NamedStruct id -> NamedStruct { id with Args = List.map plain id.Args }
    | NamedEnum id -> NamedEnum { id with Args = List.map plain id.Args }
    | _ -> t

/// Every pointer has an address, so 0 can stand for a missing one.
let private (|OptionalPointer|_|) t =
    match t with
    | Optional(PointerTo _ as pointer) -> Some pointer
    | _ -> None

/// The C name of the only value in a type of a join.
let private memberPath i = $".as.v{i}.f0"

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
let private functionName (f: TypedFunction) =
    // The copies of generic functions have negative ids.
    if f.Id < 0 then cName "g" -f.Id f.Name else cName "f" f.Id f.Name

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

type private Emitter(program: TypedProgram, globals: (Variable * Cell) list, lineOf: Pos -> int, isRelease: bool) =
    let out = StringBuilder()
    let mutable depth = 0
    let mutable temporaries = 0

    let functions = program.Functions |> List.map (fun f -> f.Id, f) |> Map.ofList

    /// The names of tuples, structs, enums, arrays, and slices. A pointer needs only the name of the type.
    let declarations = StringBuilder()
    /// Their definitions, in the order in which they need each other.
    let definitions = StringBuilder()
    let equalityFunctions = StringBuilder()
    let typeNames = Dictionary<Type, string>()
    let defined = HashSet<Type>()
    let undefined = Queue<Type>()
    let equalities = Dictionary<Type, string>()

    /// The types in each variant of an enum. A join has a variant for each of its types.
    let variantsOf t =
        match withoutConst t with
        | NamedEnum id -> program.Layouts.Enum id |> List.map (fun v -> v.Fields |> List.map _.Type)
        | JoinOf types -> types |> List.map List.singleton
        | _ -> failwith "this type has no variants"

    /// The name of a type, which might not be defined yet.
    let rec nameOf t =
        match plain t with
        | UnitType | NeverType -> "char"
        | PointerTo(t, _) -> $"{nameOf t} *"
        | OptionalPointer t -> nameOf t
        | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ as t ->
            match typeNames.TryGetValue t with
            | true, name -> name
            | _ ->
                let number = typeNames.Count + 1

                let name =
                    match t with
                    | NamedStruct id | NamedEnum id -> cName "s" number id.Name
                    | JoinOf _ -> $"join{number}"
                    | TupleOf _ -> $"tuple{number}"
                    | SliceOf _ -> $"slice{number}"
                    | _ -> $"array{number}"

                typeNames.Add(t, name)
                undefined.Enqueue t
                declarations.Append($"typedef struct {name} {name};\n") |> ignore
                name
        | t -> simpleType t

    /// The name of a type whose definition is needed.
    let rec cType t =
        match plain t with
        | UnitType | NeverType -> "void"
        | OptionalPointer t -> nameOf t
        | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ as t ->
            let name = nameOf t
            if defined.Add t then define t name
            name
        | t -> nameOf t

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
            | SliceOf(t, _) -> $"{nameOf t} *ptr; size_t len;"
            | ArrayOf(t, length) when hasValue t -> $"{cType t} e[{max length 1}];"
            | ArrayOf _ -> fields []
            | NamedStruct id -> fields ((program.Layouts.Struct id) |> List.map _.Type)
            | NamedEnum _ | JoinOf _ ->
                let variants = variantsOf t
                let tag = if variants.Length <= 256 then "uint8_t tag;" else "uint32_t tag;"

                let contents =
                    variants
                    |> List.indexed
                    |> List.filter (fun (_, types) -> List.exists hasValue types)
                    |> List.map (fun (i, types) -> $"struct {{ {fields types} }} v{i};")

                if contents.IsEmpty then tag
                else $"""{tag} union {{ {String.concat " " contents} }} as;"""
            | _ -> failwith "this type needs no definition"

        definitions.Append($"struct {name} {{ {body} }};\n") |> ignore

    /// A C expression for whether two values are equal.
    let rec equal t a b =
        match plain t with
        | UnitType | NeverType -> "true"
        | StringType -> $"cat_string_equal({a}, {b})"
        | OptionalPointer _ -> $"{a} == {b}"
        | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ as t ->
            let name =
                match equalities.TryGetValue t with
                | true, name -> name
                | _ ->
                    let name = $"equal_{cType t}"
                    equalities.Add(t, name)
                    let body = equalityBody t
                    equalityFunctions.Append($"static bool {name}({cType t} a, {cType t} b) {{ {body} }}\n") |> ignore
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

        let elements length t = $"for (size_t i = 0; i < {length}; i++) {t}"

        match t with
        | SliceOf(t, _) | ArrayOf(t, _) when not (hasValue t) ->
            (match t with SliceOf _ -> "return a.len == b.len;" | _ -> "return true;")
        | SliceOf(t, _) ->
            let test = equal t "a.ptr[i]" "b.ptr[i]"
            $"""if (a.len != b.len) return false; {elements "a.len" $"if (!({test})) return false;"} return true;"""
        | ArrayOf(t, length) ->
            let test = equal t "a.e[i]" "b.e[i]"
            $"""{elements (string length) $"if (!({test})) return false;"} return true;"""
        | TupleOf types -> $"""return {all "" types};"""
        | NamedStruct id -> $"""return {all "" ((program.Layouts.Struct id) |> List.map _.Type)};"""
        | NamedEnum _ | JoinOf _ ->
            let cases =
                variantsOf t
                |> List.indexed
                |> List.filter (fun (_, types) -> List.exists hasValue types)
                |> List.map (fun (i, types) -> $"""case {i}: return {all $".as.v{i}" types};""")
                |> String.concat " "

            $"if (a.tag != b.tag) return false; switch (a.tag) {{ {cases} default: return true; }}"
        | _ -> failwith "this type is compared directly"

    /// Memory that computed values refer to, and that belongs to no global variable.
    let constants = StringBuilder()
    let constantNames = Dictionary<Cell[], string>(HashIdentity.Reference)
    let singleNames = Dictionary<Cell, string>(HashIdentity.Reference)

    /// The C expression for a cell or for the elements of an array, if it is in a global variable.
    let findInGlobals (isWanted: Type -> Cell -> string -> string option) =
        let rec search t (cell: Cell) path =
            match isWanted t cell path with
            | Some found -> Some found
            | None ->
                let inside types (cells: Cell[]) path =
                    types |> List.indexed |> List.tryPick (fun (i, t) -> search t cells[i] $"{path}.f{i}")

                match cell.Value, withoutConst t with
                | Parts cells, ArrayOf(t, _) ->
                    cells |> Seq.indexed |> Seq.tryPick (fun (i, cell) -> search t cell $"{path}.e[{i}]")
                | Parts cells, TupleOf types -> inside types cells path
                | Parts cells, NamedStruct id -> inside ((program.Layouts.Struct id) |> List.map _.Type) cells path
                | VariantResult(0, cells), OptionalPointer t -> search t cells[0] path
                | VariantResult(_, _), OptionalPointer _ -> None
                | VariantResult(i, cells), (NamedEnum _ | JoinOf _ as t) ->
                    inside (List.item i (variantsOf t)) cells $"{path}.as.v{i}"
                | _ -> None

        globals |> List.tryPick (fun (v, cell) -> search v.Type cell (variableName v))

    /// A computed value, in the form that C accepts for the starting value of a global variable.
    let rec initializer t value =
        let parts types (cells: Cell[]) =
            types
            |> List.indexed
            |> List.filter (fun (_, t) -> hasValue t)
            |> List.map (fun (i, t) -> $".f{i} = {initializer t cells[i].Value}")
            |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

        let elements t (cells: Cell[]) =
            let isNotSet (cell: Cell) = (match cell.Value with NotSet -> true | _ -> false)

            if not (hasValue t) || Array.forall isNotSet cells then "0"
            else cells |> Array.map (fun c -> initializer t c.Value) |> String.concat ", "

        match value, withoutConst t with
        | IntegerResult n, IntegerType t -> integerConstant t n
        | FloatResult n, _ when System.Double.IsNaN n -> "NAN"
        | FloatResult n, _ when System.Double.IsInfinity n -> if n > 0.0 then "INFINITY" else "-INFINITY"
        | FloatResult n, FloatingType t -> floatConstant t (n.ToString("E16", CultureInfo.InvariantCulture))
        | BoolResult b, _ -> if b then "true" else "false"
        | CharResult c, _ -> string c
        | StringResult text, _ -> stringConstant text
        | Parts cells, ArrayOf(t, _) -> $"{{ {{ {elements t cells} }} }}"
        | Parts cells, TupleOf types -> $"{{ {parts types cells} }}"
        | Parts cells, NamedStruct id -> $"{{ {parts ((program.Layouts.Struct id) |> List.map _.Type) cells} }}"
        | VariantResult(i, cells), OptionalPointer t -> if i = 0 then initializer t cells[0].Value else "0"
        | VariantResult(i, cells), (NamedEnum _ | JoinOf _ as t) ->
            let types = List.item i (variantsOf t)
            let contents = if List.exists hasValue types then $", .as.v{i} = {{ {parts types cells} }}" else ""
            $"{{ .tag = {i}{contents} }}"
        | PointerResult cell, PointerTo(t, _) ->
            match findInGlobals (fun _ other path -> if obj.ReferenceEquals(other, cell) then Some path else None) with
            | Some path -> $"&{path}"
            | None ->
                match singleNames.TryGetValue cell with
                | true, name -> $"&{name}"
                | _ ->
                    let name = $"constant{constantNames.Count + singleNames.Count + 1}"
                    singleNames.Add(cell, name)
                    let content = if hasValue t then initializer t cell.Value else "0"
                    let c = if hasValue t then cType t else "char"
                    constants.Append($"static {c} {name} = {content};\n") |> ignore
                    $"&{name}"
        | SliceResult(cells, start, length), SliceOf(t, _) ->
            let isElements t (cell: Cell) path =
                match cell.Value, t with
                | Parts other, ArrayOf _ when obj.ReferenceEquals(other, cells) -> Some $"{path}.e"
                | _ -> None

            let elementsPath =
                if cells.Length = 0 || not (hasValue t) then "0"
                else
                    match findInGlobals isElements with
                    | Some path -> $"{path} + {start}"
                    | None ->
                        match constantNames.TryGetValue cells with
                        | true, name -> $"{name} + {start}"
                        | _ ->
                            let name = $"constant{constantNames.Count + singleNames.Count + 1}"
                            constantNames.Add(cells, name)
                            let content = elements t cells
                            constants.Append($"static {cType t} {name}[{cells.Length}] = {{ {content} }};\n") |> ignore
                            $"{name} + {start}"

            $"{{ {elementsPath}, {length} }}"
        | NotSet, OptionalPointer _ -> "0"
        | NotSet, (TupleOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ | ArrayOf _ | SliceOf _ | StringType) -> "{0}"
        | NotSet, _ -> "0"
        | _ -> failwith "the value does not have its type"

    /// The statements that wait for control to leave each enclosing sequence, from the innermost one outwards.
    let mutable waiting: (TypedStatement * DeferKind) list list = []
    /// The C labels of a loop, and how many sequences were open around it.
    let loops = Dictionary<LoopId, string * int>()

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
        | OptionalPointer _ -> "0"
        | StringType | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ -> $"(({cType t}){{0}})"
        | _ -> "0"

    /// Whether the C expression for a place gives the same value whenever it is used.
    let rec isStable (e: TypedExpr) =
        match e.Kind with
        | Read v -> not v.CanChange
        | Part(inner, _) | Contents(inner, _, _) | Constant inner -> isStable inner
        | _ -> false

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

    /// The C conditions for a number that has no value in another type.
    let misfits from target value =
        match from, target with
        | IntegerType from, IntegerType t ->
            [ if minValue from < minValue t then $"{value} < {integerConstant from (minValue t)}"
              if maxValue from > maxValue t then $"{value} > {integerConstant from (maxValue t)}" ]
        | FloatingType _, IntegerType t ->
            // Both limits are powers of two (or 0), so they are exact. The comparison is false for NaN.
            let low = float (minValue t)
            let high = float (maxValue t + 1I)

            let text limit =
                if limit = 0.0 then "0.0"
                else
                    let sign = if limit < 0.0 then "-" else ""
                    $"{sign}0x1p{int (System.Math.Log2(abs limit))}"

            [ $"!(trunc((double){value}) >= {text low} && trunc((double){value}) < {text high})" ]
        | _ -> []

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
        | FromJoin inner when (match e.Type with JoinOf _ -> true | _ -> false) -> this.ChangeJoin inner e.Type
        | Read _ | FromJoin _ | Constant _ | Part _ | Contents _ | Follow _ | Element _ | Temporary _ ->
            let place = this.Place e

            if not (hasValue e.Type) then ""
            elif isStable e then place
            else hold e.Type place
        | AddressOf place ->
            let address = this.Place place
            // A value of type () has no memory, but a pointer to it still needs an address.
            if hasValue place.Type then hold e.Type $"&{address}" else "((char *)&cat_nothing)"
        | Uninitialized when not (hasValue e.Type) -> ""
        | Uninitialized ->
            let name = newTemporary ()
            line $"{cType e.Type} {name};"
            // A recognizable pattern makes it easier to notice in a debugger.
            if not isRelease then line $"memset(&{name}, 0xAA, sizeof {name});"
            name
        | BuildArray values ->
            let elements = values |> List.map this.Expr

            match e.Type with
            | ArrayOf(t, length) when hasValue t && length > 0 ->
                let elements = String.concat ", " elements
                hold e.Type $"({cType e.Type}){{ {{ {elements} }} }}"
            | _ -> hold e.Type (zero e.Type)
        | TakeSlice(whole, start, stop, inclusive, isChecked) ->
            let first, length =
                match whole.Type with
                | SliceOf _ ->
                    let slice = this.Expr whole
                    $"{slice}.ptr", $"{slice}.len"
                | ArrayOf(t, length) ->
                    let place = this.Place whole
                    (if hasValue t then $"{place}.e" else "(char *)&cat_nothing"), $"((size_t){length})"
                | _ -> failwith "only an array or a slice has a part"

            let start = start |> Option.map this.Expr |> Option.defaultValue "((size_t)0)"
            let stop = stop |> Option.map this.Expr

            match stop with
            | Some stop when isChecked && inclusive ->
                line $"if ({stop} >= {length} || {start} > {stop} + 1) cat_fail_range({lineOf e.Pos}, {start}, {stop}, {length});"
            | Some stop when isChecked ->
                line $"if ({stop} > {length} || {start} > {stop}) cat_fail_range({lineOf e.Pos}, {start}, {stop}, {length});"
            | None when isChecked ->
                line $"if ({start} > {length}) cat_fail_range({lineOf e.Pos}, {start}, {length}, {length});"
            | _ -> ()

            let stop =
                match stop with
                | Some stop when inclusive -> $"{stop} + 1"
                | Some stop -> stop
                | None -> length

            let moved =
                match whole.Type with
                | SliceOf(t, _) | ArrayOf(t, _) when hasValue t -> $"{first} + {start}"
                | _ -> first

            hold e.Type $"({cType e.Type}){{ {moved}, {stop} - {start} }}"
        | Length slice -> $"{this.Expr slice}.len"
        | FirstElement slice -> $"{this.Expr slice}.ptr"
        | BytesOf text ->
            let text = this.Expr text
            hold e.Type $"({cType e.Type}){{ (uint8_t *){text}.ptr, {text}.len }}"
        | HoldsVariant(value, variant) ->
            match plain value.Type with
            | OptionalPointer _ -> hold BoolType $"""{this.Place value} {if variant = 0 then "!=" else "=="} 0"""
            | _ -> hold BoolType $"{this.Place value}.tag == {variant}"
        | HoldsType(value, t) ->
            let place = this.Place value

            match value.Type with
            | JoinOf types ->
                let wanted = membersOf t

                [ for i, t in List.indexed types do
                      if List.contains t wanted then $"{place}.tag == {i}" ]
                |> String.concat " || "
                |> hold BoolType
            | _ -> "true"
        | IntoJoin value -> this.ChangeJoin value e.Type
        | Build parts -> hold e.Type $"({cType e.Type}){{ {this.Parts parts} }}"
        | BuildVariant(variant, parts) when (match plain e.Type with OptionalPointer _ -> true | _ -> false) ->
            if variant = 0 then this.Expr(snd parts.Head) else $"(({cType e.Type})0)"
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
            | (IntegerType _ | FloatingType _ | CharType | BoolType | PointerTo _), _ -> hold BoolType $"{a} {operatorText op} {b}"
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
        | Fits(value, target) ->
            let v = this.Expr value

            match misfits value.Type target v with
            | [] -> "true"
            | conditions -> hold BoolType $"""!({String.concat " || " conditions})"""
        | CastAddress value ->
            let v = this.Expr value
            hold e.Type $"({cType e.Type})(uintptr_t){v}"
        | PointsTo(value, t) ->
            let v = hold (IntegerType USize) $"(size_t){this.Expr value}"
            let alignment = max 1L (snd (sizeAndAlignment program.Layouts t))
            hold BoolType $"{v} != 0 && {v} %% {alignment} == 0"
        | Offset(pointer, count) ->
            let p = this.Expr pointer
            let n = this.Expr count

            match pointer.Type with
            // A value of type () takes no memory, so all of them have the same address.
            | PointerTo(t, _) when not (hasValue t) -> p
            | _ -> hold e.Type $"{p} + (ptrdiff_t){n}"
        | SliceFrom(pointer, count) ->
            let p = this.Expr pointer
            let n = this.Expr count
            hold e.Type $"({cType e.Type}){{ {p}, {n} }}"
        | SizeOf t ->
            let size, _ = sizeAndAlignment program.Layouts t
            if hasValue t then line $"_Static_assert(sizeof({cType t}) == {size}, \"size\");"
            integerConstant USize (bigint size)
        | AlignmentOf t ->
            let alignment = max 1L (snd (sizeAndAlignment program.Layouts t))
            if hasValue t then line $"_Static_assert(_Alignof({cType t}) == {alignment}, \"alignment\");"
            integerConstant USize (bigint alignment)
        | Wrap value -> hold e.Type $"({cType e.Type}){this.Expr value}"
        | CheckedCast(value, isChecked) ->
            let v = this.Expr value
            if isChecked then
                for condition in misfits value.Type e.Type v do
                    failIf condition e.Pos $"the value does not fit in {typeName e.Type}"

            hold e.Type $"({cType e.Type}){v}"
        | CallFunction(id, _, args) ->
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

            this.Write value.Type v stream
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
            waiting <- [] :: waiting

            for statement in statements do
                match statement with
                | Deferred(statement, kind) -> waiting <- ((statement, kind) :: waiting.Head) :: waiting.Tail
                | _ -> this.Statement statement

            // The value is computed before the deferred statements run.
            let result = this.Expr value
            if e.Type <> NeverType then
                let isFailure = this.IsFailure value.Type result

                for statement, kind in waiting.Head do
                    match kind with
                    | Always -> this.RunOne statement None
                    | OnFailureOrValue when isFailure <> "" -> this.RunOne statement (Some isFailure)
                    | _ -> ()

            waiting <- waiting.Tail
            result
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
            let label = this.StartLoop id
            line "for (;;) {"

            nested (fun () ->
                line $"if (!{this.Expr condition}) break;"
                this.Expr body |> ignore
                line $"continue_{label}:;")

            line "}"
            line $"break_{label}:;"
            ""
        | RangeLoop(id, variable, start, stop, inclusive, body) ->
            let label = this.StartLoop id
            let c = cType variable.Type
            let counter = newTemporary ()
            line $"{c} {counter} = {this.Expr start};"
            let last = hold variable.Type (this.Expr stop)
            line $"""if ({counter} {if inclusive then "<=" else "<"} {last}) for (;;) {{"""

            nested (fun () ->
                line $"{c} {variableName variable} = {counter};"
                this.Expr body |> ignore
                line $"continue_{label}:;"

                // The last number of an inclusive range can be the largest of its type, so it is never passed.
                if inclusive then
                    line $"if ({counter} == {last}) break;"
                    line $"{counter}++;"
                else
                    line $"if (++{counter} == {last}) break;")

            line "}"
            line $"break_{label}:;"
            ""
        | ReturnValue value ->
            let v = this.Expr value
            this.RunDeferred(0, this.IsFailure value.Type v)
            line (if v = "" then "return;" else $"return {v};")
            ""
        | BreakLoop id ->
            let label, around = loops[id]
            this.RunDeferred(around, "")
            line $"goto break_{label};"
            ""
        | ContinueLoop id ->
            let label, around = loops[id]
            this.RunDeferred(around, "")
            line $"goto continue_{label};"
            ""

    member private _.Write t value stream =
        let kind =
            match t with
            | IntegerType t -> if isSigned t then "int" else "uint"
            | FloatingType F32 -> "f32"
            | FloatingType F64 -> "f64"
            | BoolType -> "bool"
            | CharType -> "char"
            | _ -> "string"

        line $"cat_write_{kind}({stream}, {value});"

    /// Gives a loop labels of its own. The code of a deferred statement can be written several times, and a C function
    /// cannot contain the same label twice.
    member private _.StartLoop id =
        let label = newTemporary ()
        loops[id] <- (label, waiting.Length)
        label

    /// The C condition for a returned value that is a failure, or "" if it never is one.
    member private _.IsFailure t value =
        match t with
        | Outcome _ -> $"{value}.tag == 1"
        | _ -> ""

    member private this.RunOne statement condition =
        line (match condition with Some c -> $"if ({c}) {{" | None -> "{")
        nested (fun () -> this.Statement statement)
        line "}"

    /// Writes the deferred statements of every open sequence except the outermost `remaining` ones. `isFailure` is the C
    /// condition for the ones that wait for a failure.
    member private this.RunDeferred(remaining: int, isFailure: string) =
        let before = waiting

        while waiting.Length > remaining do
            let statements = waiting.Head
            waiting <- waiting.Tail

            for statement, kind in statements do
                match kind with
                | Always -> this.RunOne statement None
                | _ when isFailure <> "" -> this.RunOne statement (Some isFailure)
                | _ -> ()

        waiting <- before

    /// Converts a value to a join, or a join to a type that it holds.
    member private this.ChangeJoin (value: TypedExpr) target =
        let v = this.Expr value

        match value.Type, target with
        | from, JoinOf types when from <> target ->
            let result = newTemporary ()
            line $"{cType target} {result};"

            let store t (v: string) =
                let i = types |> List.findIndex ((=) t)
                line $"{result}.tag = {i};"
                if hasValue t then line $"{result}{memberPath i} = {v};"

            match from with
            | JoinOf from ->
                line $"switch ({v}.tag) {{"

                for i, t in List.indexed from do
                    if List.contains t types then
                        line $"case {i}:"
                        nested (fun () ->
                            store t $"{v}{memberPath i}"
                            line "break;")

                line "}"
            | t -> store t v

            result
        | _ -> v

    /// Writes the statements that find a place, and gives the C expression for it, which can be assigned to.
    member private this.Place(e: TypedExpr) : string =
        match e.Kind with
        | Read v -> variableName v
        | Part(inner, i) -> $"{this.Place inner}.f{i}"
        | Contents(inner, variant, i) ->
            match plain inner.Type with
            | OptionalPointer _ -> this.Place inner
            | _ -> $"{this.Place inner}.as.v{variant}.f{i}"
        | FromJoin inner ->
            match inner.Type, e.Type with
            | JoinOf _, JoinOf _ -> this.Expr e
            | JoinOf types, t -> $"{this.Place inner}{memberPath (List.findIndex ((=) t) types)}"
            | _ -> this.Place inner
        | Follow pointer -> $"(*{this.Expr pointer})"
        | Element(whole, index, isChecked) ->
            let elements, length =
                match whole.Type with
                | SliceOf _ ->
                    let slice = this.Expr whole
                    $"{slice}.ptr", $"{slice}.len"
                | ArrayOf(_, length) -> $"{this.Place whole}.e", $"((size_t){length})"
                | _ -> failwith "only an array or a slice has elements"

            let index = this.Expr index
            if isChecked then line $"if ({index} >= {length}) cat_fail_index({lineOf e.Pos}, {index}, {length});"
            $"{elements}[{index}]"
        | Constant inner -> this.Place inner
        | Temporary value ->
            let v = this.Expr value
            // The storage must be a variable of its own, because the program can change it through a pointer.
            if hasValue value.Type then hold value.Type v else ""
        | _ -> this.Expr e

    member private this.Statement(statement: TypedStatement) =
        match statement with
        | Evaluate e -> this.Expr e |> ignore
        | Declare(v, start) ->
            let value = this.Expr start
            if hasValue v.Type then line $"{cType v.Type} {variableName v} = {value};"
        | Store(target, value) ->
            let place = this.Place target
            let value = this.Expr value
            if hasValue target.Type then line $"{place} = {value};"
        | Deferred _ -> failwith "the enclosing sequence writes deferred statements"

    /// The parts of a new value, computed in the order in which they are given.
    member private this.Parts(parts: (int * TypedExpr) list) : string =
        [ for i, part in parts do
              let value = this.Expr part
              if hasValue part.Type then $".f{i} = {value}" ]
        |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

    member this.Run() : string =
        for f in program.Functions do
            line $"{signature f};"

        for f in program.Functions do
            line ""
            line $"{signature f} {{"

            waiting <- []

            nested (fun () ->
                let value = this.Expr f.Body
                if value <> "" && hasValue f.Result then line $"return {value};")

            line "}"

        line ""
        line "int main(void) {"

        nested (fun () ->
            line "cat_start();"
            let main = functions[program.Main]

            match main.Result with
            | Outcome(_, error) ->
                line $"{cType main.Result} result = {functionName main}();"
                line "if (result.tag == 1) {"

                nested (fun () ->
                    this.Write error "result.as.v1.f0" "stderr"
                    line "fputc('\\n', stderr);"
                    line "return 1;")

                line "}"
            | _ -> line $"{functionName main}();"

            line "return 0;")

        line "}"

        let variables = globals |> List.filter (fun (v, _) -> hasValue v.Type)
        // The variables can refer to each other, so all of them are declared first.
        let announced = variables |> List.map (fun (v, _) -> $"static {cType v.Type} {variableName v};\n") |> String.concat ""

        let started =
            variables
            |> List.map (fun (v, cell) -> $"static {cType v.Type} {variableName v} = {initializer v.Type cell.Value};\n")
            |> String.concat ""

        while undefined.Count > 0 do
            cType (undefined.Dequeue()) |> ignore

        $"{declarations}{definitions}{equalityFunctions}{announced}{constants}{started}{out}"

/// `lineOf` gives the line of a position, for the messages of runtime checks.
let emit (fileName: string) (lineOf: Pos -> int) (runtime: string) (isRelease: bool) (program: TypedProgram) globals : string =
    let file = fileName.Replace("\\", "/").Replace("\"", "\\\"")
    $"#define CAT_FILE \"{file}\"\n{runtime}\n{Emitter(program, globals, lineOf, isRelease).Run()}"
