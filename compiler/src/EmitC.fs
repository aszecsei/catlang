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
    | IntegerType ISize -> "ptrdiff_t"
    | IntegerType t -> $"""{if isSigned t then "int" else "uint"}{bits t}_t"""
    | FloatingType F32 -> "float"
    | FloatingType F64 -> "double"
    | BoolType -> "bool"
    | StringType -> "cat_string"
    | CharType -> "uint32_t"
    | UnitType | NeverType -> "void"
    | DynOf _ -> "cat_dyn"
    | _ -> failwith "this type needs a definition"

/// Whether values of the type exist when the program runs.
let private hasValue t =
    match t with
    | UnitType | NeverType | Const(UnitType | NeverType) -> false
    | _ -> true

/// A number that a shared function finds in its dictionary, because it depends on the type arguments.
type private Number =
    | SizeNumber of Type
    | AlignmentNumber of Type
    /// Where a part of a tuple, a struct, or a variant is.
    | OffsetNumber of Type * variant: int * index: int
    /// 1 for an option that is stored as an address, and otherwise 0.
    | AddressNumber of Type
    /// Where a join contains the value of one of its types, or `SIZE_MAX` if it does not contain it as it is.
    | MemberNumber of join: Type * Type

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
    | CFunction(parameters, result) -> CFunction(List.map plain parameters, plain result)
    // Every `dyn` value has the same form.
    | DynOf(bound, _) -> DynOf(bound, false)
    | _ -> t

/// Every pointer has an address, so 0 can stand for a missing one.
let private (|OptionalPointer|_|) t =
    match t with
    | Optional(PointerTo _ | CFunction _ as pointer) -> Some pointer
    | _ -> None

/// The C name of the only value in a type of a join.
let private memberPath i = $".as.v{i}.f0"

/// The unsigned type in which integer arithmetic is done, because a signed overflow is undefined in C.
let private wide t = if bits t = 64 then "uint64_t" else "uint32_t"

let private integerConstant t (value: bigint) =
    let number = if value < 0I then $"(-{-value - 1I}LL - 1)" else $"{value}ULL"
    $"(({simpleType (IntegerType t)}){number})"

let private floatConstant t (digits: string) =
    let value = System.Double.Parse(digits, CultureInfo.InvariantCulture)

    let text =
        match t with
        | _ when System.Double.IsInfinity value -> if value > 0.0 then "__builtin_huge_val()" else "-__builtin_huge_val()"
        | _ when System.Double.IsNaN value -> "__builtin_nan(\"\")"
        | F32 -> System.Single.Parse(digits, CultureInfo.InvariantCulture).ToString("E8", CultureInfo.InvariantCulture) + "f"
        | F64 -> System.Double.Parse(digits, CultureInfo.InvariantCulture).ToString("E16", CultureInfo.InvariantCulture)

    text

/// One unit of a C string literal.
let private stringLiteralUnit (b: byte) =
    let c = char b
    if b >= 32uy && b < 127uy && c <> '"' && c <> '\\' && c <> '?' then string c
    else "\\" + System.Convert.ToString(int b, 8).PadLeft(3, '0')

/// The contents of a C string literal.
let private stringLiteral (text: string) =
    Encoding.UTF8.GetBytes text |> Array.map stringLiteralUnit |> System.String.Concat

/// The text between the braces of a `cat_string`.
let private stringConstant (text: string) =
    $"{{(const uint8_t *)\"{stringLiteral text}\", {Encoding.UTF8.GetByteCount text}}}"

let private cString text = $"((uint8_t *)\"{(stringLiteral text)}\")"

/// C converts the text to UTF-16. It only accepts `\u` for characters from U+00A0 on, so the ones before are octal.
let private utf16String (text: string) =
    let escape (c: Rune) =
        if c.Value < 0xA0 then stringLiteralUnit (byte c.Value) else $"\\U{c.Value:X8}"

    let units = text.EnumerateRunes() |> Seq.map escape |> System.String.Concat
    $"((uint16_t *)u\"{units}\")"

let private cName prefix id (name: string) =
    let readable = name |> String.filter (fun c -> System.Char.IsAsciiLetterOrDigit c || c = '_')
    $"{prefix}{id}_{readable}"

let private variableName (v: Variable) = cName "v" v.Id v.Name
/// The C name of a parameter that the function copies to the variable with the usual name.
let private argumentName (v: Variable) = cName "a" v.Id v.Name

/// The size in bytes of the largest parameter that a function copies, which is that of a `Mat4f`. The copy of a larger array costs more
/// than reading one element of it.
let private largestCopy = 64L

let private functionName (f: TypedFunction) =
    if f.Body.IsNone && f.Linkage = OnlyHere then $"cat_{f.Name}"
    // The copies of generic functions have negative ids.
    elif f.Id < 0 then cName "g" -f.Id f.Name else cName "f" f.Id f.Name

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

/// The position of code that is not in any file. `Derive` gives it to the code that it writes.
let private noPosition = -1

/// What a debugger shows as the file of such code.
let private noFile = "<generated>"

/// Memory that a computed value refers to.
type private Target =
    | CellTarget of Type * Cell
    /// The elements of a slice, with their type.
    | ArrayTarget of Type * Cell[]

/// Memory of a computed value that needs a declaration of its own in C.
type private Constant = { Name: string; Target: Target }

type private Emitter(program: TypedProgram, globals: (Variable * Cell) list, locationOf: Pos -> string, lineOf: (Pos -> string * int) option, isRelease: bool, hasSystem: bool) =
    let out = StringBuilder()
    let mutable depth = 0
    let mutable temporaries = 0

    let functions = program.Functions |> List.map (fun f -> f.Id, f) |> Map.ofList

    /// The shared function that each copy uses.
    let sharedBy = dict [ for s in program.Shared do for copy in s.Copies -> copy.Copy, s.Definition ]
    /// The numbers that the shared function that is being written needs.
    let numbers = List<Number>()
    let numberPositions = Dictionary<Number, int>()
    /// The storage for its values of unknown size.
    let storage = List<string>()
    let mutable isShared = false

    let number n =
        match numberPositions.TryGetValue n with
        | true, i -> $"dictionary->numbers[{i}]"
        | _ ->
            numbers.Add n
            numberPositions.Add(n, numbers.Count - 1)
            $"dictionary->numbers[{numbers.Count - 1}]"

    /// Whether the size of a type depends on the type arguments of a shared function. The C expression for a value or a place of such a
    /// type is its address.
    let isUnknown t = hasUnknownLayout (plain t)

    /// The names of tuples, structs, enums, arrays, and slices. A pointer needs only the name of the type, until the program uses
    /// what is there.
    let declarations = StringBuilder()
    /// Their definitions, in the order in which they need each other.
    let definitions = StringBuilder()
    let prototypes = StringBuilder()
    let typeNames = Dictionary<Type, string>()
    let defined = HashSet<Type>()

    /// The types in each variant of an enum. A join has a variant for each of its types.
    let variantsOf t =
        match withoutConst t with
        | NamedEnum id -> program.Layouts.Enum id |> List.map (fun v -> v.Fields |> List.map _.Type)
        | JoinOf types -> types |> List.map List.singleton
        | _ -> failwith "this type has no variants"

    /// The type of the tag of an enum or a join in C.
    let tagType t =
        match program.Layouts.Numbers t with
        | Some(number, _) -> simpleType (IntegerType number)
        | None -> if (variantsOf t).Length <= 256 then "uint8_t" else "uint32_t"

    /// The tag of a variant, which is its number if the enum declares one.
    let tagOf t variant =
        match program.Layouts.Numbers t with
        | Some(number, values) -> integerConstant number (List.item variant values)
        | None -> string variant

    /// The name of a type, which might never be defined. A pointer in a struct can lead to a larger version of the struct, and so on
    /// without end, so only the types that the program needs get a definition.
    let rec nameOf t =
        match plain t with
        | UnitType | NeverType -> "char"
        | t when isUnknown t -> "char"
        | NamedStruct id as t when program.Layouts.IsBits id.Id -> simpleType (IntegerType (program.Layouts.Bits t).Value.Integer)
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
                declarations.Append($"typedef struct {name} {name};\n") |> ignore
                name
        | CFunction(parameters, result) as t ->
            match typeNames.TryGetValue t with
            | true, name -> name
            | _ ->
                let types = parameters |> List.map nameOf
                let types = if types.IsEmpty then "void" else String.concat ", " types
                let result = if hasValue result then nameOf result else "void"
                let name = $"function{typeNames.Count + 1}"
                typeNames.Add(t, name)
                declarations.Append($"typedef {result} (*{name})({types});\n") |> ignore
                name
        | t -> simpleType t

    /// The name of a type whose definition is needed.
    let rec cType t =
        match plain t with
        | UnitType | NeverType -> "void"
        | t when isUnknown t -> "char *"
        | OptionalPointer t -> nameOf t
        | NamedStruct id as t when program.Layouts.IsBits id.Id -> nameOf t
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
            | NamedStruct id when program.Layouts.Unions.Contains id.Id ->
                $"union {{ {fields ((program.Layouts.Struct id) |> List.map _.Type)} }};"
            | NamedStruct id -> fields ((program.Layouts.Struct id) |> List.map _.Type)
            | NamedEnum _ | JoinOf _ ->
                let variants = variantsOf t
                let tag = $"{tagType t} tag;"

                let contents =
                    variants
                    |> List.indexed
                    |> List.filter (fun (_, types) -> List.exists hasValue types)
                    |> List.map (fun (i, types) -> $"struct {{ {fields types} }} v{i};")

                if contents.IsEmpty then tag
                else $"""{tag} union {{ {String.concat " " contents} }} as;"""
            | _ -> failwith "this type needs no definition"

        let alignment =
            match t with
            | NamedStruct id when program.Layouts.Alignments.ContainsKey id.Id ->
                $" __attribute__((aligned({program.Layouts.Alignments[id.Id]})))"
            | _ -> ""

        let definition = $"struct {name} {{ {body} }}{alignment};\n"

        match t with
        | NamedStruct id when program.Layouts.Packs.ContainsKey id.Id ->
            definitions.Append($"#pragma pack(push, {program.Layouts.Packs[id.Id]})\n{definition}#pragma pack(pop)\n") |> ignore
        | _ -> definitions.Append definition |> ignore

    /// Defines the type of the values at an address, which C needs to access them, and to compute the address of another one.
    let needDefinition t = cType t |> ignore

    /// The values that are directly inside of a computed value, with their types and the C expressions for them. `place` is the
    /// one of the value itself. What has no memory in C is left out.
    let insideOf t (value: Value) (place: string) : (Type * Cell * string) seq =
        let fields types (cells: Cell[]) place =
            types |> Seq.indexed |> Seq.filter (snd >> hasValue) |> Seq.map (fun (i, t) -> t, cells[i], $"{place}.f{i}")

        match value, withoutConst t with
        | Parts cells, ArrayOf(t, _) when hasValue t -> cells |> Seq.indexed |> Seq.map (fun (i, cell) -> t, cell, $"{place}.e[{i}]")
        | Parts cells, TupleOf types -> fields types cells place
        | Parts cells, NamedStruct id -> fields (program.Layouts.Struct id |> List.map _.Type) cells place
        | VariantResult(0, cells), OptionalPointer t -> Seq.singleton (t, cells[0], place)
        | VariantResult(_, _), OptionalPointer _ -> Seq.empty
        | VariantResult(i, cells), (NamedEnum _ | JoinOf _ as t) -> fields (List.item i (variantsOf t)) cells $"{place}.as.v{i}"
        | _ -> Seq.empty

    /// Memory that computed values refer to, but that is not a part of a global variable or of other such memory.
    let constants = List<Constant>()
    /// The ones that the program can change, because a pointer without `const` leads there.
    let changing = HashSet<string>()
    /// The ones whose C code is written already, and the ones that a value before them refers to. C needs a declaration of
    /// these.
    let written = HashSet<string>()
    let early = HashSet<string>()

    /// Where C finds the memory that computed values refer to: the constant that contains it, if it is in one, and the
    /// expression for it. Several pointers can lead to the same memory, or to a part of what another one leads to. They must
    /// still do so in C, so all of this is decided before any value is written.
    let cellPlaces = Dictionary<Cell, string option * string>(HashIdentity.Reference)
    let arrayPlaces = Dictionary<Cell[], string option * string>(HashIdentity.Reference)

    do
        let targets = List<Target>()
        let cellTargets = HashSet<Cell>(HashIdentity.Reference)
        let arrayTargets = HashSet<Cell[]>(HashIdentity.Reference)

        // A chain of pointers can be long, so this does not call itself. The places do not matter yet.
        let waiting = Stack<Type * Cell>()
        let refersToMemory =
            valuesContain program.Layouts (function
                | PointerTo _ | SliceOf _ | DynOf _ -> Some true
                | NamedStruct id when program.Layouts.IsBits id.Id -> Some false
                | _ -> None)

        // Most of a program's data, such as a large array of numbers, leads nowhere.
        let follow t cell = if refersToMemory t then waiting.Push((t, cell))
        for v, cell in Seq.rev globals do follow v.Type cell

        let toCell t (cell: Cell) =
            if hasValue t && isNull cell.CText && isNull cell.Utf16Text && cellTargets.Add cell then
                targets.Add(CellTarget(t, cell))
                follow t cell

        while waiting.Count > 0 do
            let t, cell = waiting.Pop()

            match cell.Value, withoutConst t with
            | PointerResult cell, PointerTo(t, _) -> toCell t cell
            | DynResult(cell, table), _ -> toCell (fst program.Tables[table]) cell
            | SliceResult(cells, _, _), SliceOf(t, _) when cells.Length > 0 && hasValue t ->
                if arrayTargets.Add cells then
                    targets.Add(ArrayTarget(t, cells))
                    for cell in cells do follow t cell
            | value, t -> for t, cell, _ in insideOf t value "" do follow t cell

        /// Notes the place of everything inside of a value that a pointer or a slice leads to.
        let rec search found t (cell: Cell) place =
            if cellTargets.Contains cell then found (Choice1Of2 cell) place

            match cell.Value, withoutConst t with
            | Parts cells, ArrayOf(t, _) when hasValue t && arrayTargets.Contains cells -> found (Choice2Of2 cells) $"{place}.e"
            | _ -> ()

            for t, cell, place in insideOf t cell.Value place do search found t cell place

        let searchTarget found target name =
            match target with
            | CellTarget(t, cell) -> search found t cell name
            | ArrayTarget(t, cells) ->
                found (Choice2Of2 cells) name
                cells |> Array.iteri (fun i cell -> search found t cell $"{name}[{i}]")

        let note root target place =
            match target with
            | Choice1Of2 cell -> cellPlaces[cell] <- (root, place)
            | Choice2Of2 cells -> arrayPlaces[cells] <- (root, place)

        if targets.Count > 0 then
            for v, cell in globals do if hasValue v.Type then search (note None) v.Type cell (variableName v)

            // A target inside of another one is not a constant of its own.
            let insideOthers = HashSet<obj>(HashIdentity.Reference)

            let isPlaced target =
                match target with
                | CellTarget(_, cell) -> cellPlaces.ContainsKey cell
                | ArrayTarget(_, cells) -> arrayPlaces.ContainsKey cells

            let memoryOf target = (match target with CellTarget(_, cell) -> box cell | ArrayTarget(_, cells) -> box cells)
            let rest = targets |> Seq.filter (isPlaced >> not) |> Seq.toList

            for target in rest do
                let own = memoryOf target

                let found other _ =
                    let other = match other with Choice1Of2 cell -> box cell | Choice2Of2 cells -> box cells
                    if not (obj.ReferenceEquals(own, other)) then insideOthers.Add other |> ignore

                searchTarget found target ""

            for target in rest do
                if not (insideOthers.Contains(memoryOf target)) then
                    let name = $"constant{constants.Count + 1}"
                    constants.Add { Name = name; Target = target }
                    searchTarget (note (Some name)) target name

    /// A computed value, in the form that C accepts for the starting value of a global variable.
    let rec initializer t value =
        let parts types (cells: Cell[]) =
            types
            |> List.indexed
            |> List.filter (fun (_, t) -> hasValue t)
            |> List.map (fun (i, t) -> $".f{i} = {initializer t cells[i].Value}")
            |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

        let refer isConst (root: string option, place: string) =
            match root with
            | Some name ->
                if not isConst then changing.Add name |> ignore
                if not (written.Contains name) then early.Add name |> ignore
            | None -> ()

            place

        match value, withoutConst t with
        | IntegerResult n, IntegerType t -> integerConstant t n
        | IntegerResult n, (NamedStruct _ as t) -> integerConstant (program.Layouts.Bits t).Value.Integer n
        | FloatResult n, _ when System.Double.IsNaN n -> "__builtin_nan(\"\")"
        | FloatResult n, _ when System.Double.IsInfinity n -> if n > 0.0 then "__builtin_inff()" else "-__builtin_inff()"
        | FloatResult n, FloatingType t -> floatConstant t (n.ToString("E16", CultureInfo.InvariantCulture))
        | BoolResult b, _ -> if b then "true" else "false"
        | CharResult c, _ -> string c
        | StringResult text, _ -> stringConstant text
        | Parts cells, ArrayOf(t, _) -> $"{{ {{ {initializerOfElements t cells} }} }}"
        | Parts cells, TupleOf types -> $"{{ {parts types cells} }}"
        | Parts cells, NamedStruct id when program.Layouts.Unions.Contains id.Id ->
            // Only one field has a value.
            match List.zip (program.Layouts.Struct id) (List.ofArray cells) |> List.tryFindIndex (fun (_, c) -> not c.Value.IsNotSet) with
            | Some i -> $"{{ .f{i} = {initializer (List.item i (program.Layouts.Struct id)).Type cells[i].Value} }}"
            | None -> "{0}"
        | FunctionResult id, _ -> functionName functions[id]
        | Parts cells, NamedStruct id -> $"{{ {parts ((program.Layouts.Struct id) |> List.map _.Type) cells} }}"
        | VariantResult(i, cells), OptionalPointer t -> if i = 0 then initializer t cells[0].Value else "0"
        | VariantResult(i, cells), (NamedEnum _ | JoinOf _ as t) ->
            let types = List.item i (variantsOf t)
            let contents = if List.exists hasValue types then $", .as.v{i} = {{ {parts types cells} }}" else ""
            $"{{ .tag = {tagOf t i}{contents} }}"
        | PointerResult cell, _ when not (isNull cell.CText) -> cString cell.CText
        | PointerResult cell, _ when not (isNull cell.Utf16Text) -> utf16String cell.Utf16Text
        // Runtime code gives the same address to every value without memory.
        | PointerResult _, PointerTo(t, _) when not (hasValue t) -> "(char *)&cat_nothing"
        | PointerResult cell, PointerTo(_, isConst) -> $"&{refer isConst cellPlaces[cell]}"
        | SliceResult(cells, start, length), SliceOf(t, isConst) ->
            let elements = if cells.Length = 0 || not (hasValue t) then "0" else $"{refer isConst arrayPlaces[cells]} + {start}"
            $"{{ {elements}, {length} }}"
        | DynResult(cell, table), _ ->
            let content, _ = program.Tables[table]
            let isConst = match withoutConst t with DynOf(_, isConst) -> isConst | _ -> false
            $"{{ (char *){initializer (PointerTo(content, isConst)) (PointerResult cell)}, table{table} }}"
        | NotSet, OptionalPointer _ -> "0"
        | NotSet, (TupleOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ | ArrayOf _ | SliceOf _ | StringType | DynOf _) -> "{0}"
        | NotSet, _ -> "0"
        | _ -> failwith "the value does not have its type"

    and initializerOfElements t (cells: Cell[]) =
        let isNotSet (cell: Cell) = (match cell.Value with NotSet -> true | _ -> false)

        if not (hasValue t) || Array.forall isNotSet cells then "0"
        else cells |> Array.map (fun c -> initializer t c.Value) |> String.concat ", "

    /// The statements that wait for control to leave each enclosing sequence, from the innermost one outwards.
    let mutable waiting: (TypedStatement * DeferKind) list list = []
    /// The C labels of a loop, and how many sequences were open around it.
    let loops = Dictionary<LoopId, string * int>()

    let mutable lastLine = ""

    /// The position that the next line of C belongs to.
    let mutable current = noPosition
    /// The file and the line that Clang would give to the next line of C.
    let mutable expected = "", 0

    /// Runs `body`, whose C code belongs to a position.
    let at (pos: Pos) body =
        let before = current
        if pos <> noPosition then current <- pos
        let result = body ()
        current <- before
        result

    /// Tells Clang which line the next line of C belongs to, unless it knows that already.
    let writeDirective () =
        match lineOf with
        | None -> ()
        | Some lineOf ->
            let file, number =
                if current <> noPosition then lineOf current
                elif fst expected = noFile then expected
                else noFile, 1

            if fst expected <> file then out.Append($"#line {number} \"{stringLiteral file}\"\n") |> ignore
            elif snd expected <> number then out.Append($"#line {number}\n") |> ignore

            expected <- file, number + 1

    /// Without debug information, a debugger steps over a function that has no lines to show.
    let hidden = if lineOf.IsSome then "__attribute__((nodebug)) " else ""

    /// The functions that have an adapter.
    let adapters = HashSet<int>()

    let line (text: string) =
        lastLine <- text
        if text = "" then expected <- fst expected, snd expected + 1 else writeDirective ()
        out.Append(' ', depth * 4).Append(text).Append('\n') |> ignore

    let nested body =
        depth <- depth + 1
        body ()
        depth <- depth - 1

    let newTemporary () =
        temporaries <- temporaries + 1
        $"t{temporaries}"

    /// The address of new storage for a value of unknown size. A function has it from its start to its end, because C has no
    /// storage that belongs to a block and has a size that is computed.
    let newStorage t =
        let name = newTemporary ()
        let t = plain t
        storage.Add $"char *{name} = cat_storage({number (SizeNumber t)}, {number (AlignmentNumber t)});"
        name

    let copyValue t target (value: string) = line $"memcpy({target}, {value}, {number (SizeNumber(plain t))});"

    /// Stores a C expression in a variable, and gives the name of the variable.
    let hold t (value: string) =
        if isUnknown t then
            let name = newStorage t
            copyValue t name value
            name
        else
            let name = newTemporary ()
            line $"{cType t} {name} = {value};"
            name

    /// The C expression for the place at an address.
    let placeAt t address = if isUnknown t then address else $"(*({cType t} *)({address}))"

    /// Stores a value at an address.
    let storeAt t address value =
        if isUnknown t then copyValue t address value
        elif hasValue t then line $"{placeAt t address} = {value};"

    /// The address of a value, for a function that takes all its arguments in this way.
    let addressOf t (value: string) =
        if isUnknown t then value
        elif hasValue t then $"(char *)&{hold t value}"
        else "&cat_nothing"

    /// Storage for the result of such a function: its address, and the C expression for its value.
    let resultStorage t =
        if isUnknown t then
            let name = newStorage t
            name, name
        elif hasValue t then
            let name = newTemporary ()
            line $"{cType t} {name};"
            $"(char *)&{name}", name
        else
            "&cat_nothing", ""

    /// Calls the function in a slot of the dictionary.
    let callSlot slot (args: string list) result =
        let types = "const cat_dictionary *" :: List.replicate (args.Length + 1) "char *" |> String.concat ", "
        let args = $"dictionary->slots[{slot}].dictionary" :: result :: args |> String.concat ", "
        line $"((void (*)({types}))dictionary->slots[{slot}].code)({args});"

    /// The number of the variant that a value of unknown size holds.
    let unknownVariant t place =
        let t = plain t
        let tag = if (variantsOf t).Length <= 256 then $"*(uint8_t *)({place})" else $"*(uint32_t *)({place})"

        match t with
        // With a pointer as its type argument, the option is stored as an address.
        | Optional t when hasUnknownLayout t -> $"({number (AddressNumber(optionOf t))} ? *(char **)({place}) == 0 : {tag})"
        | _ -> tag

    let failIf condition pos message = line $"if ({condition}) cat_fail({locationOf pos}, \"{Modules.readable message}\");"

    /// Whether a function copies a parameter to a variable at its start. Many calling conventions pass a struct as the address of a
    /// copy, and Clang assumes that every write through a pointer can change it. It would read the address and the length of a slice
    /// again for each element, and could not vectorize a loop that writes to the slice.
    let isCopied (p: Variable) =
        match plain p.Type with
        | OptionalPointer _ -> false
        | NamedStruct id when program.Layouts.IsBits id.Id -> false
        | StringType | DynOf _ | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ ->
            fst (sizeAndAlignment program.Layouts p.Type) <= largestCopy
        | _ -> false

    /// The C name of a parameter in the signature of its function.
    let parameterName p = if isCopied p then argumentName p else variableName p

    let signature (f: TypedFunction) =
        let parameters =
            f.Parameters
            |> List.filter (fun p -> hasValue p.Type)
            |> List.map (fun p -> $"{cType p.Type} {parameterName p}")

        let parameters =
            match f.Linkage, parameters with
            | FromC(true, _), _ -> parameters @ [ "..." ]
            | _, [] -> [ "void" ]
            | _ -> parameters

        let isStatic = if f.Linkage = OnlyHere then "static " else ""
        $"""{isStatic}{cType f.Result} {functionName f}({String.concat ", " parameters})"""

    /// The declaration of a function. A C function gets a name of its own here, so that it cannot clash with one in the
    /// headers of the runtime.
    let prototype (f: TypedFunction) =
        let name = if f.Linkage = OnlyHere then "" else $" __asm__(CAT_SYMBOL(\"{Modules.shortName f.Name}\"))"

        let attribute =
            match f.IsInline with
            | Some true -> "__attribute__((always_inline)) "
            | Some false -> "__attribute__((noinline)) "
            // Clang would otherwise copy a small function to the place of the call.
            | None when f.Section.IsSome -> "__attribute__((noinline)) "
            | None -> ""

        let section = match f.Section with Some name -> $" __attribute__((section(\"{name}\")))" | None -> ""
        let hidden = if f.Pos = noPosition then hidden else ""
        $"{hidden}{attribute}{signature f}{name}{section};\n"

    let zero t =
        match t with
        | OptionalPointer _ -> "0"
        | StringType | TupleOf _ | SliceOf _ | ArrayOf _ | NamedStruct _ | NamedEnum _ | JoinOf _ | DynOf _ -> $"(({cType t}){{0}})"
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
        | CharType, IntegerType t -> [ if maxValue t < lastChar then $"{value} > {integerConstant U32 (maxValue t)}" ]
        | IntegerType from, CharType ->
            [ if minValue from < 0I then $"{value} < 0"
              if maxValue from >= firstSurrogate then
                  $"({value} >= {integerConstant from firstSurrogate} && {value} <= {integerConstant from lastSurrogate})"
              if maxValue from > lastChar then $"{value} > {integerConstant from lastChar}" ]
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
        | IntegerType from, NamedEnum _ ->
            let numbers = program.Layouts.Numbers target |> Option.map snd |> Option.defaultValue []

            /// The numbers without gaps between them, as their first and last one.
            let ranges =
                (List.sort numbers, [])
                ||> List.foldBack (fun n ranges ->
                    match ranges with
                    | (first, last) :: rest when first = n + 1I -> (n, last) :: rest
                    | _ -> (n, n) :: ranges)

            // A number that `from` cannot represent never occurs, and would change if C converted it.
            let tests =
                [ for first, last in ranges do
                      let first, last = max first (minValue from), min last (maxValue from)

                      if first = minValue from && last = maxValue from then "true"
                      elif first = last then $"{value} == {integerConstant from first}"
                      elif first < last then
                          $"({value} >= {integerConstant from first} && {value} <= {integerConstant from last})" ]

            if List.contains "true" tests then []
            elif tests.IsEmpty then [ "true" ]
            else [ $"""!({String.concat " || " tests})""" ]
        | _ -> []

    /// The C expression for a field of a `bits` type, from the one for the integer that contains it.
    let fromBits t integer first count whole =
        let low = $"(({simpleType (IntegerType integer)})({whole} >> {first}) & {integerConstant integer (snd (numbersIn false count))})"

        let number n =
            let c = simpleType (IntegerType n)
            // This copies the highest bit of the field to all bits before it.
            if isSigned n then $"(({c})((int64_t)((uint64_t){low} << {64 - count}) >> {64 - count}))" else $"(({c}){low})"

        match plain t, program.Layouts.Numbers t with
        | BoolType, _ -> $"({low} != 0)"
        | IntegerType n, _ -> number n
        | t, Some(n, _) -> $"(({cType t}){{ .tag = {number n} }})"
        | t, None -> $"(({cType t}){low})"

    /// A value at the place of a field in the integer. The bits that do not fit are dropped.
    let intoBits t integer first count (value: string) =
        let c = simpleType (IntegerType integer)
        let number = if (program.Layouts.Numbers t).IsSome then $"{value}.tag" else value
        $"({c})((({c}){number} & {integerConstant integer (snd (numbersIn false count))}) << {first})"

    /// Tells the runtime which line is running. Code of core.cat and of the standard library keeps the line of the program that called it.
    let mark (pos: Pos) =
        if not isRelease then
            let where = locationOf pos
            let text = $"cat_where = {where};"
            if where <> "NULL" && text <> lastLine then line text

    /// Without this, a function of the standard library that calls one of the program, such as `display`, would then stop with
    /// a line inside it.
    let keepLine (pos: Pos) = if not isRelease && locationOf pos <> "NULL" then line "CAT_KEEP_WHERE;"

    /// Writes the statements that compute an expression, and gives a C expression for its value. The C expression has no
    /// effects, and its value cannot change later.
    member private this.Expr(e: TypedExpr) : string = at e.Pos (fun () -> this.ExprHere e)

    member private this.ExprHere(e: TypedExpr) : string =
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
            if isUnknown place.Type then hold e.Type address
            elif hasValue place.Type then hold e.Type $"&{address}" else "((char *)&cat_nothing)"
        | Uninitialized when not (hasValue e.Type) -> ""
        | Uninitialized when isUnknown e.Type ->
            let name = newStorage e.Type
            if not isRelease then line $"memset({name}, 0xAA, {number (SizeNumber(plain e.Type))});"
            name
        | Uninitialized ->
            let name = newTemporary ()
            line $"{cType e.Type} {name};"
            // A recognizable pattern makes it easier to notice in a debugger.
            if not isRelease then line $"memset(&{name}, 0xAA, sizeof {name});"
            name
        | BuildArray values ->
            let elements = values |> List.map this.Expr

            match e.Type with
            | ArrayOf(t, _) when isUnknown t ->
                let name = newStorage e.Type
                for i, value in List.indexed elements do copyValue t $"{name} + {i} * {number (SizeNumber(plain t))}" value
                name
            | ArrayOf(t, length) when hasValue t && length > 0 ->
                let elements = String.concat ", " elements
                hold e.Type $"({cType e.Type}){{ {{ {elements} }} }}"
            | _ -> hold e.Type (zero e.Type)
        // An empty slice can outlive the block, so its address is not the one of a variable. It is aligned, and not 0.
        | TakeSlice({ Kind = Temporary { Kind = BuildArray []; Type = ArrayOf(t, _) } }, None, None, _, _) ->
            let address =
                if isUnknown t then $"(char *)(uintptr_t){number (AlignmentNumber(plain t))}"
                elif hasValue t then $"({cType t} *)(uintptr_t){max 1L (snd (sizeAndAlignment program.Layouts t))}"
                else "(char *)&cat_nothing"

            hold e.Type $"({cType e.Type}){{ {address}, 0 }}"
        | TakeSlice(whole, start, stop, inclusive, isChecked) ->
            let first, length =
                match whole.Type with
                | SliceOf _ ->
                    let slice = this.Expr whole
                    $"{slice}.ptr", $"{slice}.len"
                | ArrayOf(t, length) ->
                    let place = this.Place whole
                    (if isUnknown t then place elif hasValue t then $"{place}.e" else "(char *)&cat_nothing"), $"((size_t){length})"
                | _ -> failwith "only an array or a slice has a part"

            let start = start |> Option.map this.Expr |> Option.defaultValue "((size_t)0)"
            let stop = stop |> Option.map this.Expr

            match stop with
            | Some stop when isChecked && inclusive ->
                line $"if ({stop} >= {length} || {start} > {stop} + 1) cat_fail_range({locationOf e.Pos}, {start}, {stop}, {length});"
            | Some stop when isChecked ->
                line $"if ({stop} > {length} || {start} > {stop}) cat_fail_range({locationOf e.Pos}, {start}, {stop}, {length});"
            | None when isChecked ->
                line $"if ({start} > {length}) cat_fail_range({locationOf e.Pos}, {start}, {length}, {length});"
            | _ -> ()

            let stop =
                match stop with
                | Some stop when inclusive -> $"{stop} + 1"
                | Some stop -> stop
                | None -> length

            let moved =
                match whole.Type with
                | SliceOf(t, _) | ArrayOf(t, _) when isUnknown t -> $"{first} + {start} * {number (SizeNumber(plain t))}"
                | SliceOf(t, _) | ArrayOf(t, _) when hasValue t ->
                    needDefinition t
                    $"{first} + {start}"
                | _ -> first

            hold e.Type $"({cType e.Type}){{ {moved}, {stop} - {start} }}"
        | CStringValue text -> cString text
        | Utf16StringValue text -> utf16String text
        | FunctionPointer(id, _) -> $"(({cType e.Type}){functionName functions[id]})"
        | CallPointer(callee, args) ->
            let f = this.Expr callee
            let args = args |> List.map (fun arg -> cType arg.Type |> ignore; this.Expr arg) |> String.concat ", "
            let call = $"{f}({args})"
            mark e.Pos

            if hasValue e.Type then
                hold e.Type call
            else
                line $"{call};"
                ""
        | Length slice -> $"{this.Expr slice}.len"
        | FirstElement slice -> $"{this.Expr slice}.ptr"
        | BytesOf text ->
            let text = this.Expr text
            hold e.Type $"({cType e.Type}){{ (uint8_t *){text}.ptr, {text}.len }}"
        | HoldsVariant(value, variant) ->
            match plain value.Type with
            | t when isUnknown t -> hold BoolType $"{unknownVariant t (this.Place value)} == {variant}"
            | OptionalPointer _ -> hold BoolType $"""{this.Place value} {if variant = 0 then "!=" else "=="} 0"""
            | t -> hold BoolType $"{this.Place value}.tag == {tagOf t variant}"
        | VariantNumber value ->
            match plain value.Type with
            | t when isUnknown t -> hold e.Type (unknownVariant t (this.Place value))
            | OptionalPointer _ -> hold e.Type $"{this.Place value} == 0"
            | _ -> hold e.Type $"{this.Place value}.tag"
        | BuildDyn(pointer, table) -> hold e.Type $"(cat_dyn){{ (char *){this.Expr pointer}, table{table} }}"
        | HasTable(value, table) -> hold BoolType $"{this.Expr value}.table == table{table}"
        | FromDyn value -> hold e.Type $"({cType e.Type}){this.Expr value}.value"
        | CallTable(value, slot, args) ->
            let value = this.Expr value
            let args = args |> List.map (fun arg -> arg.Type, this.Expr arg) |> List.filter (fst >> hasValue)
            let types = "char *" :: (args |> List.map (fst >> cType)) |> String.concat ", "
            let values = $"{value}.value" :: List.map snd args |> String.concat ", "
            let call = $"(({cType e.Type} (*)({types})){value}.table[{slot}])({values})"
            mark e.Pos

            if hasValue e.Type then
                hold e.Type call
            else
                line $"{call};"
                ""
        | CallValue _ | IntoDyn _ | RefersTo _ | PackElement _ | Spread _ -> failwith "`Instances` replaces these"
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
        | CallSlot(slot, args) ->
            let args = args |> List.map (fun arg -> arg.Type, this.Expr arg) |> List.map (fun (t, value) -> addressOf t value)
            let address, result = resultStorage e.Type
            mark e.Pos
            callSlot slot args address
            result
        | FromJoinSlot _ ->
            let place = this.Place e
            if hasValue e.Type then hold e.Type place else ""
        | Build parts when (program.Layouts.Bits e.Type).IsSome ->
            let bits = (program.Layouts.Bits e.Type).Value

            let values =
                [ for i, part in parts do
                      let value = this.Expr part
                      let first, count = bits.Positions[i]
                      intoBits part.Type bits.Integer first count value ]

            if values.IsEmpty then integerConstant bits.Integer 0I
            else hold e.Type $"""({cType e.Type})({String.concat " | " values})"""
        | Build parts when isUnknown e.Type ->
            let name = newStorage e.Type
            this.StoreParts name e.Type 0 parts
            name
        | Build parts -> hold e.Type $"({cType e.Type}){{ {this.Parts parts} }}"
        | BuildVariant(variant, parts) when (match plain e.Type with OptionalPointer _ -> true | _ -> false) ->
            if variant = 0 then this.Expr(snd parts.Head) else $"(({cType e.Type})0)"
        | BuildVariant(variant, parts) when isUnknown e.Type ->
            let name = newStorage e.Type
            let t = plain e.Type
            let tag = $"""{if (variantsOf t).Length <= 256 then "*(uint8_t *)" else "*(uint32_t *)"}{name} = {variant};"""

            match t with
            | Optional inner when hasUnknownLayout inner ->
                let isAddress = number (AddressNumber t)
                line (if variant = 0 then $"if (!{isAddress}) {tag}" else $"if ({isAddress}) *(char **){name} = 0; else {tag}")
            | _ -> line tag

            this.StoreParts name t variant parts
            name
        | BuildVariant(variant, parts) ->
            let contents = this.Parts parts
            let contents = if contents = "0" then "" else $", .as.v{variant} = {{ {contents} }}"
            hold e.Type $"({cType e.Type}){{ .tag = {tagOf e.Type variant}{contents} }}"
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
            | FloatingType F32, Rem -> hold e.Type $"__builtin_fmodf({a}, {b})"
            | _, Rem -> hold e.Type $"__builtin_fmod({a}, {b})"
            | _ -> hold e.Type $"{a} {operatorText op} {b}"
        | Compare(op, left, right) ->
            let a = this.Expr left
            let b = this.Expr right

            match left.Type, op with
            | StringType, Equal -> hold BoolType $"cat_string_equal({a}, {b})"
            | StringType, _ -> hold BoolType $"!cat_string_equal({a}, {b})"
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
            if isUnknown e.Type then (if value.Type = NeverType then "((char *)&cat_nothing)" else v)
            elif value.Type = NeverType then (if hasValue e.Type then zero e.Type else "")
            else hold e.Type $"({cType e.Type}){v}"
        | Fits(value, target) ->
            let v = this.Expr value

            match misfits value.Type target v with
            | [] -> "true"
            | conditions -> hold BoolType $"""!({String.concat " || " conditions})"""
        | CastAddress value ->
            let v = this.Expr value

            match value.Type, e.Type with
            | PointerTo _, PointerTo _ -> hold e.Type $"({cType e.Type}){v}"
            | _ -> hold e.Type $"({cType e.Type})(uintptr_t){v}"
        | PointsTo(value, t) ->
            let v = hold (IntegerType USize) $"(size_t){this.Expr value}"

            let alignment =
                if isUnknown t then number (AlignmentNumber(plain t))
                else string (max 1L (snd (sizeAndAlignment program.Layouts t)))

            hold BoolType $"{v} != 0 && {v} %% {alignment} == 0"
        | Offset(pointer, count) ->
            let p = this.Expr pointer
            let n = this.Expr count

            match pointer.Type with
            | PointerTo(t, _) when isUnknown t -> hold e.Type $"{p} + (ptrdiff_t){n} * (ptrdiff_t){number (SizeNumber(plain t))}"
            // A value of type () takes no memory, so all of them have the same address.
            | PointerTo(t, _) when not (hasValue t) -> p
            | PointerTo(t, _) ->
                needDefinition t
                hold e.Type $"{p} + (ptrdiff_t){n}"
            | _ -> hold e.Type $"{p} + (ptrdiff_t){n}"
        | SliceFrom(pointer, count) ->
            let p = this.Expr pointer
            let n = this.Expr count
            hold e.Type $"({cType e.Type}){{ {p}, {n} }}"
        | SizeOf t when isUnknown t -> number (SizeNumber(plain t))
        | AlignmentOf t when isUnknown t -> number (AlignmentNumber(plain t))
        | SizeOf t ->
            let size, _ = sizeAndAlignment program.Layouts t
            if hasValue t then line $"_Static_assert(sizeof({cType t}) == {size}, \"size\");"
            integerConstant USize (bigint size)
        | AlignmentOf t ->
            let alignment = max 1L (snd (sizeAndAlignment program.Layouts t))
            if hasValue t then line $"_Static_assert(_Alignof({cType t}) == {alignment}, \"alignment\");"
            integerConstant USize (bigint alignment)
        | SameBits value -> this.Expr value
        | IntoField(value, id, i) ->
            let v = this.Expr value
            let bits = (program.Layouts.Bits(NamedStruct id)).Value
            let _, count = bits.Positions[i]
            let low, high = numbersInField program.Layouts e.Type count

            let from =
                match e.Type, program.Layouts.Bits e.Type with
                | IntegerType t, _ -> t
                | _, Some inner -> inner.Integer
                | _ -> failwith "any other type fits in its field"

            let conditions =
                [ if low > minValue from then $"{v} < {integerConstant from low}"
                  if high < maxValue from then $"{v} > {integerConstant from high}" ]

            if not conditions.IsEmpty then
                let count = if count = 1 then "bit" else $"{count} bits"
                failIf (String.concat " || " conditions) e.Pos $"the value does not fit in the {count} of `{(List.item i (program.Layouts.Struct id)).Name}`"

            v
        | Wrap value -> hold e.Type $"({cType e.Type}){this.Expr value}"
        | CheckedCast(value, isChecked) ->
            let v = this.Expr value
            if isChecked then
                for condition in misfits value.Type e.Type v do
                    failIf condition e.Pos $"the value does not fit in {typeName e.Type}"

            match e.Type with
            | NamedEnum _ -> hold e.Type $"({cType e.Type}){{ .tag = ({tagType e.Type}){v} }}"
            | _ -> hold e.Type $"({cType e.Type}){v}"
        | CallFunction(id, _, args) ->
            let values = args |> List.map (fun arg -> arg.Type, this.Expr arg)
            let values = values |> List.filter (fst >> hasValue) |> List.map snd |> String.concat ", "
            let call = $"{functionName functions[id]}({values})"
            mark e.Pos

            if hasValue e.Type then
                hold e.Type call
            else
                line $"{call};"
                ""
        | Panic message ->
            line $"cat_panic({locationOf e.Pos}, {this.Expr message});"
            ""
        | DisplayPanic call ->
            line $"cat_panic_where = {locationOf e.Pos};"
            this.Expr call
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
                    if result <> "" then at value.Pos (fun () -> line $"{result} = {v};"))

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

                        at arm.Body.Pos (fun () ->
                            if result <> "" then line $"{result} = {value};"
                            line $"goto matched_{id};")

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
            this.Return value.Type v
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

    /// Gives a loop labels of its own. The code of a deferred statement can be written several times, and a C function
    /// cannot contain the same label twice.
    member private _.StartLoop id =
        let label = newTemporary ()
        loops[id] <- (label, waiting.Length)
        label

    /// The C condition for a returned value that is a failure, or "" if it never is one.
    member private _.IsFailure t value =
        match t with
        | Outcome _ when isUnknown t -> $"{unknownVariant t value} == 1"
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
    member private this.Place(e: TypedExpr) : string = at e.Pos (fun () -> this.PlaceHere e)

    member private this.PlaceHere(e: TypedExpr) : string =
        match e.Kind with
        | Read v -> variableName v
        | Part({ Type = NamedStruct id }, _) when program.Layouts.IsBits id.Id ->
            let whole, integer, first, count = (bitsOf program.Layouts e).Value
            fromBits e.Type integer first count (this.Place whole)
        | Part(inner, i) when isUnknown inner.Type ->
            placeAt e.Type $"({this.Place inner} + {number (OffsetNumber(plain inner.Type, 0, i))})"
        | Contents(inner, variant, i) when isUnknown inner.Type ->
            placeAt e.Type $"({this.Place inner} + {number (OffsetNumber(plain inner.Type, variant, i))})"
        | FromJoinSlot(inner, slot) ->
            let join = this.Place inner
            let offset = number (MemberNumber(plain inner.Type, plain e.Type))
            let address = newTemporary ()
            line $"char *{address};"
            let other, _ = resultStorage e.Type
            line $"if ({offset} != SIZE_MAX) {address} = {join} + {offset};"
            line "else {"

            nested (fun () ->
                callSlot slot [ join ] other
                line $"{address} = {other};")

            line "}"
            placeAt e.Type address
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
        | Follow pointer ->
            let pointer = this.Expr pointer
            needDefinition e.Type
            mark e.Pos
            if isUnknown e.Type then pointer else $"(*{pointer})"
        | Element(whole, index, isChecked) ->
            let elements, length =
                match whole.Type with
                | SliceOf _ ->
                    let slice = this.Expr whole
                    $"{slice}.ptr", $"{slice}.len"
                | ArrayOf(t, length) when isUnknown t -> this.Place whole, $"((size_t){length})"
                | ArrayOf(_, length) -> $"{this.Place whole}.e", $"((size_t){length})"
                | _ -> failwith "only an array or a slice has elements"

            let index = this.Expr index
            if isChecked then line $"if ({index} >= {length}) cat_fail_index({locationOf e.Pos}, {index}, {length});"
            mark e.Pos
            if isUnknown e.Type then $"({elements} + {index} * {number (SizeNumber(plain e.Type))})"
            else
                needDefinition e.Type
                $"{elements}[{index}]"
        | Constant inner -> this.Place inner
        | Temporary value ->
            let v = this.Expr value
            // The storage must be a variable of its own, because the program can change it through a pointer.
            if hasValue value.Type then hold value.Type v else ""
        | _ -> this.Expr e

    member private this.Statement(statement: TypedStatement) =
        let pos = match statement with Evaluate e | Declare(_, e) | Store(e, _) -> e.Pos | Deferred _ -> noPosition
        at pos (fun () -> this.StatementHere statement)

    member private this.StatementHere(statement: TypedStatement) =
        match statement with
        | Evaluate e -> this.Expr e |> ignore
        | Declare(v, start) ->
            let value = this.Expr start
            if isUnknown v.Type then line $"char *{variableName v} = {hold v.Type value};"
            elif hasValue v.Type then line $"{cType v.Type} {variableName v} = {value};"
        | Store(target, value) when (bitsOf program.Layouts target).IsSome ->
            let whole, integer, first, count = (bitsOf program.Layouts target).Value
            let place = this.Place whole
            let value = this.Expr value
            let others = maxValue integer - (snd (numbersIn false count) <<< first)
            mark target.Pos
            line $"{place} = ({simpleType (IntegerType integer)})(({place} & {integerConstant integer others}) | {intoBits target.Type integer first count value});"
        | Store(target, value) ->
            let place = this.Place target
            let value = this.Expr value
            if hasValue target.Type then
                mark target.Pos
                if isUnknown target.Type then copyValue target.Type place value else line $"{place} = {value};"
        | Deferred _ -> failwith "the enclosing sequence writes deferred statements"

    /// The parts of a new value, computed in the order in which they are given.
    member private this.Parts(parts: (int * TypedExpr) list) : string =
        [ for i, part in parts do
              let value = this.Expr part
              if hasValue part.Type then $".f{i} = {value}" ]
        |> fun parts -> if parts.IsEmpty then "0" else String.concat ", " parts

    /// Stores the parts of a new value of unknown size.
    member private this.StoreParts name t variant (parts: (int * TypedExpr) list) =
        for i, part in parts do
            let value = this.Expr part
            if hasValue part.Type then storeAt part.Type $"({name} + {number (OffsetNumber(plain t, variant, i))})" value

    member private _.Return t (value: string) =
        if value = "" || not (hasValue t) then line "return;"
        elif isShared then
            storeAt t "result" value
            line "return;"
        else line $"return {value};"

    /// The one body of a shared function. It takes the addresses of its arguments, and of storage for its result.
    member private this.Shared(s: SharedFunction) =
        let f = s.Definition
        let name = cName "shared" f.Id f.Name
        let parameters = f.Parameters |> List.mapi (fun i _ -> $", char *a{i}") |> String.concat ""
        let signature = $"static void {name}(const cat_dictionary *dictionary, char *result{parameters})"
        prototypes.Append($"{signature};\n") |> ignore

        isShared <- true
        numbers.Clear()
        numberPositions.Clear()
        storage.Clear()
        waiting <- []
        current <- f.Pos

        line ""
        line $"{signature} {{"
        let start = out.Length
        // The storage is written here later, so nothing is known about the line after it.
        expected <- "", 0

        nested (fun () ->
            for i, p in List.indexed f.Parameters do
                if isUnknown p.Type then line $"char *{variableName p} = a{i};"
                elif hasValue p.Type then line $"""{cType p.Type} {variableName p} = {placeAt p.Type $"a{i}"};"""

            keepLine f.Pos
            let value = this.Expr f.Body.Value
            if value <> "" && hasValue f.Result then at f.Body.Value.Pos (fun () -> storeAt f.Result "result" value))

        at f.Body.Value.Pos (fun () -> line "}")

        let directive =
            match lineOf with
            | Some lineOf when f.Pos <> noPosition ->
                let file, number = lineOf f.Pos
                $"#line {number} \"{stringLiteral file}\"\n"
            | _ -> ""

        out.Insert(start, storage |> Seq.map (fun text -> $"{directive}    {text}\n") |> String.concat "") |> ignore
        lastLine <- ""
        isShared <- false

        for copy in s.Copies do
            let id = -copy.Copy

            let slots =
                copy.Slots
                |> List.map (fun slot ->
                    match sharedBy.TryGetValue slot with
                    | true, other -> $"""{{ (cat_function){cName "shared" other.Id other.Name}, &dictionary{-slot} }}"""
                    | _ -> $"{{ (cat_function){this.Adapter slot}, 0 }}")

            let table kind name (contents: string list) =
                if contents.IsEmpty then "0"
                else
                    let text = String.concat ", " contents
                    line $"static const {kind} {name}{id}[] = {{ {text} }};"
                    $"{name}{id}"

            let numbers = numbers |> Seq.map (this.NumberFor copy.Resolve) |> List.ofSeq |> table "size_t" "numbers"
            let slots = table "cat_slot" "slots" slots
            prototypes.Append($"static const cat_dictionary dictionary{id};\n") |> ignore
            line $"static const cat_dictionary dictionary{id} = {{ {numbers}, {slots} }};"

    /// A number of a dictionary for the actual types, as a C constant.
    member private _.NumberFor (resolve: Type -> Type) n =
        let resolve t = plain (resolve t)

        match n with
        | SizeNumber t -> (match resolve t with t when hasValue t -> $"sizeof({cType t})" | _ -> "0")
        | AlignmentNumber t -> (match resolve t with t when hasValue t -> $"_Alignof({cType t})" | _ -> "1")
        | AddressNumber t -> (match resolve t with OptionalPointer _ -> "1" | _ -> "0")
        | OffsetNumber(t, variant, i) ->
            let part t path types = if hasValue (List.item i types) then $"offsetof({cType t}, {path}f{i})" else "0"

            match resolve t with
            | OptionalPointer _ -> "0"
            | TupleOf types as t -> part t "" types
            | NamedStruct id as t -> part t "" ((program.Layouts.Struct id) |> List.map _.Type)
            | t -> part t $"as.v{variant}." (List.item variant (variantsOf t))
        | MemberNumber(join, t) ->
            match resolve join, resolve t with
            | JoinOf _, JoinOf _ -> "SIZE_MAX"
            | JoinOf types as join, t when hasValue t ->
                $"offsetof({cType join}, as.v{List.findIndex ((=) t) types}.f0)"
            | _ -> "0"

    /// A function that takes addresses, as the functions in slots do, and calls an ordinary function.
    member private _.Adapter id =
        let f = functions[id]
        // Every copy of a function of the runtime has the same C name, so this one contains the id.
        let name = $"""adapter{(if id < 0 then "g" else "f")}{abs id}"""

        if adapters.Add id then
            let parameters = f.Parameters |> List.mapi (fun i _ -> $", char *a{i}") |> String.concat ""

            let values =
                f.Parameters
                |> List.indexed
                |> List.filter (fun (_, p) -> hasValue p.Type)
                |> List.map (fun (i, p) -> placeAt p.Type $"a{i}")
                |> String.concat ", "

            let call = $"{functionName f}({values});"
            let call = if hasValue f.Result then $"""{placeAt f.Result "result"} = {call}""" else call
            let hidden = if f.Pos = noPosition then hidden else ""
            at f.Pos (fun () -> line $"{hidden}static void {name}(const cat_dictionary *dictionary, char *result{parameters}) {{ {call} }}")

        name

    /// The body of a function that only calls the shared one.
    member private _.CallShared(f: TypedFunction, definition: TypedFunction) =
        let result, value = resultStorage f.Result

        let values =
            f.Parameters
            |> List.map (fun p -> if hasValue p.Type then $", (char *)&{parameterName p}" else ", &cat_nothing")
            |> String.concat ""

        line $"""{cName "shared" definition.Id definition.Name}(&dictionary{-f.Id}, {result}{values});"""
        if value <> "" then line $"return {value};"

    /// Runs a test between the functions with `@setup` and `@teardown` that apply to it, and puts the exit code in `code`.
    member private this.Test (frames: TestFrame list) (test: TypedExpr) =
        /// Runs one of the functions. If it can fail, `failed` writes what happens then.
        let run (e: TypedExpr) failed =
            waiting <- []
            let result = this.Expr e

            if result <> "" then
                line $"if ({result} != 0) {{"

                nested (fun () ->
                    line "code = 1;"
                    failed ())

                line "}"

        match frames with
        | [] -> run test ignore
        | frame :: inner ->
            frame.Setup |> Option.iter (fun (name, e) ->
                run e (fun () -> line $"fputs(\"`{name}` failed, so the test did not run\\n\", stderr);"))

            line "if (code == 0) {"

            nested (fun () ->
                this.Test inner test
                frame.Teardown |> Option.iter (fun (name, e) -> run e (fun () -> line $"fputs(\"`{name}` failed\\n\", stderr);")))

            line "}"

    member this.Run() : string =
        for f in program.Functions do
            if f.Body.IsSome || f.Linkage <> OnlyHere then prototypes.Append(prototype f) |> ignore

        for number, (_, slots) in List.indexed program.Tables do
            let names = slots |> List.map (fun id -> $"(cat_function){functionName functions[id]}")
            let names = if names.IsEmpty then "0" else String.concat ", " names
            prototypes.Append($"static const cat_function table{number}[] = {{ {names} }};\n") |> ignore

        for f in program.Functions |> List.filter _.Body.IsSome do
            current <- f.Pos
            line ""
            line $"{signature f} {{"

            waiting <- []

            match sharedBy.TryGetValue f.Id with
            | true, definition ->
                nested (fun () -> this.CallShared(f, definition))
                line "}"
            | _ ->
                nested (fun () ->
                    for p in f.Parameters do
                        if isCopied p then line $"{cType p.Type} {variableName p} = {argumentName p};"

                    keepLine f.Pos
                    let value = this.Expr f.Body.Value
                    if value <> "" && hasValue f.Result then at f.Body.Value.Pos (fun () -> line $"return {value};"))

                // A function without a value returns here.
                at f.Body.Value.Pos (fun () -> line "}")

        for s in program.Shared do this.Shared s

        current <- noPosition
        line ""
        // The code that starts a computer without an operating system has no arguments to pass on.
        line (hidden + if hasSystem then "int main(int argument_count, char **arguments) {" else "int main(void) {")

        nested (fun () ->
            line (if hasSystem then "cat_start(argument_count, arguments);" else "cat_start(0, NULL);")

            match program.Tests with
            | None ->
                waiting <- []
                let result = this.Expr program.Main
                if not isRelease then line "cat_report_leaks();"
                line (if result = "" then "return 0;" else $"return {result};")
            | Some tests ->
                // The arguments of `main` are not UTF-8 on Windows.
                line "const char *wanted = (const char *)cat_sys_argument(1);"
                line "if (!wanted) {"
                nested (fun () ->
                    for { Name = name } in tests do line $"puts(\"{name}\");"
                    line "return 0;")
                line "}"

                for test in tests do
                    line $"if (strcmp(wanted, \"{test.Name}\") == 0) {{"

                    nested (fun () ->
                        line "int32_t code = 0;"
                        this.Test test.Frames test.Run
                        if not isRelease then line "if (cat_report_leaks() && code == 0) code = 1;"
                        line "return code;")

                    line "}"

                line "fprintf(stderr, \"there is no test %s\\n\", wanted);"
                line "return 1;")

        line "}"

        let variables = globals |> List.filter (fun (v, _) -> hasValue v.Type)
        // Small computers have little memory that can change, so a table does not take any of it.
        let sections = dict [ for g in program.Globals do for name in Option.toList g.Section -> g.Variable.Id, name ]
        // Something outside the program can need what is in a section, so it stays even if the program does not use it.
        let placeOf (v: Variable) =
            match sections.TryGetValue v.Id with
            | true, name -> $" __attribute__((used, section(\"{name}\")))"
            | _ -> ""

        // No other starting value can contain their address, so they do not have to be declared first.
        let threads = set [ for g in program.Globals do if g.IsThread then g.Variable.Id ]
        let isThread (v: Variable) = threads.Contains v.Id
        let start canChange t = if canChange then $"static {t}" else $"static {t} const"

        // The variables can refer to each other, so all of them are declared first.
        let announced =
            variables
            |> List.filter (fst >> isThread >> not)
            |> List.map (fun (v, _) -> $"{start v.CanChange (cType v.Type)} {variableName v}{placeOf v};\n")
            |> String.concat ""

        // The last ones are usually the ones that others refer to, so few of them need a declaration before.
        let constants =
            [ for c in Seq.rev constants do
                  let t, length, value =
                      match c.Target with
                      | CellTarget(t, cell) -> t, "", initializer t cell.Value
                      | ArrayTarget(t, cells) -> t, $"[{cells.Length}]", $"{{ {initializerOfElements t cells} }}"

                  written.Add c.Name |> ignore
                  c.Name, cType t, c.Name + length, value ]

        /// The variable of a thread. macOS gives it an address that is a multiple of 16, also if its type has a larger
        /// alignment. There, such a variable gets more memory than it needs, and takes the part with the right address.
        let threadVariable (v: Variable) value =
            let t, name = cType v.Type, variableName v
            let ordinary = $"static CAT_EACH_THREAD {t} {name} = {value};\n"
            let _, alignment = sizeAndAlignment program.Layouts v.Type

            if alignment <= 16L || not hasSystem then ordinary
            else
                "#ifdef __APPLE__\n"
                + $"static {t} const {name}_start = {value};\n"
                + $"static {t} *{name}_place(void) {{\n"
                + $"    static CAT_EACH_THREAD char memory[sizeof({t}) + {alignment - 1L}];\n"
                + "    static CAT_EACH_THREAD bool has_started;\n"
                + $"    {t} *place = ({t} *)(((uintptr_t)memory + {alignment - 1L}) / {alignment} * {alignment});\n"
                + $"    if (!has_started) {{ has_started = true; memcpy(place, &{name}_start, sizeof({t})); }}\n"
                + "    return place;\n"
                + "}\n"
                + $"#define {name} (*{name}_place())\n"
                + $"#else\n{ordinary}#endif\n"

        let started =
            variables
            |> List.map (fun (v, cell) ->
                let value = initializer v.Type cell.Value
                if isThread v then threadVariable v value
                else $"{start v.CanChange (cType v.Type)} {variableName v}{placeOf v} = {value};\n")
            |> String.concat ""

        let declared name t place = $"{start (changing.Contains name) t} {place}"

        let circles =
            constants
            |> List.filter (fun (name, _, _, _) -> early.Contains name)
            |> List.map (fun (name, t, place, _) -> $"{declared name t place};\n")
            |> String.concat ""

        let constants =
            constants |> List.map (fun (name, t, place, value) -> $"{declared name t place} = {value};\n") |> String.concat ""

        $"{declarations}{definitions}{prototypes}{announced}{circles}{constants}{started}{out}"

/// `locationOf` gives the file and the line of a position as a C expression, for the messages of runtime checks.
/// With `lineOf`, which gives the full path of the file and the line, the C code tells a debugger what it was made from.
let emit (locationOf: Pos -> string) (lineOf: (Pos -> string * int) option) (platform: Platforms.Platform) (runtime: string) (isRelease: bool) (program: TypedProgram) globals : string =
    let settings = (if isRelease then "" else "#define CAT_DEBUG 1\n") + (if platform.HasSystem then "" else "#define CAT_NO_SYSTEM 1\n")

    // The compiler used these sizes, also in values that it has computed.
    let sizes = Platforms.sizes()

    let check =
        "struct cat_wide { char c; uint64_t n; };\n"
        + $"_Static_assert(sizeof(void *) == {sizes.Address / 8} && sizeof(size_t) == {sizes.Address / 8} && sizeof(long) == {sizes.Long / 8}"
        + $" && offsetof(struct cat_wide, n) == {sizes.Wide / 8}, \"catc has other sizes for this platform\");\n"

    // A debugger steps over the functions of the runtime, whose C code is in no file that it could show.
    let runtime =
        if lineOf.IsNone then runtime
        else
            "#pragma clang attribute push(__attribute__((nodebug)), apply_to = hasType(functionType))\n"
            + $"{runtime}\n#pragma clang attribute pop"

    $"{settings}{runtime}\n{check}{Emitter(program, globals, locationOf, lineOf, isRelease, platform.HasSystem).Run()}"
