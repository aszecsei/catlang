/// Makes the copies of generic functions that a program uses, one for each combination of type arguments, and the tables
/// for its `dyn` values.
///
/// The checker has checked the generic definition itself, so a copy only replaces the type parameters, and finds the
/// implementations of the interface functions that it calls. They can depend on the actual types.
module CatLang.Instances

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed

/// What a call of a function means for the actual types.
type Meaning =
    /// A copy of the function itself.
    | Ordinary of TypedExpr list
    /// A call to another function.
    | Other of int * Type list * TypedExpr list
    /// Something that is not a call. It can contain calls that have no meaning yet.
    | Instead of TypedExpr
    /// A function that the compiler writes. It takes the same arguments.
    | Written of (unit -> TypedFunction)

/// What the checker knows about the program.
type Rules =
    { Substitute: Map<int, Type> -> Type -> Type
      /// The checked definition of a function, or `None` if it has mistakes.
      Find: int -> TypedFunction option
      Meaning: Pos -> int -> Type list -> TypedExpr list -> Meaning
      /// The types of the parameters of a function, and of its result, for its type arguments.
      Signature: int -> Type list -> Type list * Type
      Layouts: Layouts
      NewId: unit -> int
      /// What calling a value does, with the type of the result.
      CallValue: TypedExpr -> TypedExpr list -> Type -> TypedKind
      /// The functions in the table of a `dyn` type for a type of value.
      Table: Bound -> Type -> (unit -> TypedFunction) list
      /// The value of a condition that is made only of constants.
      Known: TypedExpr -> bool option
      /// Reports a type that has no size, because it contains itself.
      RequireEnd: Pos -> Type -> unit }

/// Whether two types that are the same in generic code are different in a copy. With `S: Loader<Settings = i32>`, generic code
/// uses `S.Settings` as an `i32`. If `S` is `Never`, the functions and the types that do not have this requirement still use
/// `Never.Settings`, which is `Never`.
let rec private isConflict a b =
    let any a b = List.length a = List.length b && List.exists2 isConflict a b

    match withoutConst a, withoutConst b with
    | a, b when a = b -> false
    | NeverType, _ | _, NeverType -> true
    | JoinOf a, JoinOf b -> set a <> set b
    | JoinOf _, _ | _, JoinOf _ -> true
    | (TupleOf a, TupleOf b) | (PackOf a, PackOf b) -> any a b
    | (PointerTo(a, _), PointerTo(b, _)) | (SliceOf(a, _), SliceOf(b, _)) | (ArrayOf(a, _), ArrayOf(b, _)) -> isConflict a b
    | (NamedStruct a, NamedStruct b) | (NamedEnum a, NamedEnum b) -> any a.Args b.Args
    | CFunction(a, r), CFunction(b, s) -> any (r :: a) (s :: b)
    | DynOf(a, _), DynOf(b, _) -> any (typesIn a) (typesIn b)
    | _ -> false

/// Evaluates something and then stops the program, where a value of the type `t` is expected.
let private stopAfter (e: TypedExpr) t =
    let message = typed (StringValue "this needs a value of the type `Never`, which has none") StringType e.Pos
    let stop = typed (Sequence([ Evaluate e ], typed (Panic message) NeverType e.Pos)) NeverType e.Pos
    if t = NeverType then stop else typed (Convert stop) t e.Pos

/// The fields of a struct, a tuple, or a variant.
let private fieldsOf (layouts: Layouts) t variant =
    match withoutConst t with
    | TupleOf types -> types
    | NamedStruct id -> layouts.Struct id |> List.map _.Type
    | NamedEnum id -> (layouts.Enum id |> List.item variant).Fields |> List.map _.Type
    | JoinOf types -> [ List.item variant types ]
    | _ -> []

/// Gives a value the type that is expected in a copy, if there is a conflict. A value that contains no value of the type
/// `Never`, such as `.None`, can have the other type too. Any other one stops the program. So does a pointer, because what
/// it points to cannot change its type.
let rec private fit (rules: Rules) (value: TypedExpr) target : TypedExpr =
    if not (isConflict value.Type target) then
        value
    elif value.Type = NeverType then
        typed (Convert value) target value.Pos
    else

    let make kind t = typed kind t value.Pos
    let v = { Id = rules.NewId(); Name = "value"; Type = withoutConst value.Type; CanChange = false; IsGlobal = false }
    let read = make (Read v) v.Type
    let using body = make (Sequence([ Declare(v, value) ], body)) target

    let parts variant part =
        List.zip (fieldsOf rules.Layouts v.Type variant) (fieldsOf rules.Layouts target variant)
        |> List.mapi (fun i (t, wanted) -> i, fit rules (make (part i) t) wanted)

    match v.Type, withoutConst target with
    | TupleOf _, TupleOf _ | NamedStruct _, NamedStruct _ -> using (make (Build(parts 0 (fun i -> Part(read, i)))) target)
    | NamedEnum id, NamedEnum _ ->
        let last = (rules.Layouts.Enum id).Length - 1

        let arm variant =
            { Test = if variant = last then None else Some(make (HoldsVariant(read, variant)) BoolType)
              Bindings = []
              Apart = []
              Guard = None
              Body = make (BuildVariant(variant, parts variant (fun i -> Contents(read, variant, i)))) target }

        using (make (Select(List.map arm [ 0..last ])) target)
    | SliceOf _, SliceOf(element, isConst) ->
        let usize = IntegerType USize
        let length = make (Length read) usize
        let first = make (FirstElement read) (match v.Type with SliceOf(t, isConst) -> PointerTo(t, isConst) | t -> t)
        let empty = make (SliceFrom(make (CastAddress first) (PointerTo(element, isConst)), length)) target
        using (make (Choose(make (Compare(Equal, length, make (IntValue 0I) usize)) BoolType, empty, stopAfter read target)) target)
    | JoinOf types, wanted ->
        let isWanted t = match wanted with JoinOf others -> List.contains t others | _ -> t = wanted

        let choose t rest =
            let found = make (FromJoin read) t
            let found = if t = wanted then found else make (IntoJoin found) target
            make (Choose(make (HoldsType(read, t)) BoolType, found, rest)) target

        using (List.foldBack choose (List.filter isWanted types) (stopAfter read target))
    | t, JoinOf others when List.contains t others -> make (IntoJoin value) target
    | _ -> stopAfter value target

/// Whether a place contains a part that `fit` has replaced, so that it is not a place any more.
let rec private isReplaced (e: TypedExpr) =
    match e.Kind with
    | Convert _ | Sequence _ | IntoJoin _ -> true
    | Element({ Type = SliceOf _ }, _, _) -> false
    | Part(inner, _) | PackElement(inner, _) | Contents(inner, _, _) | Constant inner | FromJoin inner | Element(inner, _, _) -> isReplaced inner
    | _ -> false

type private Replacer =
    { Type: Type -> Type
      /// The id of a copy with its arguments and the type of its result, or what replaces the call.
      Call: Pos -> int -> Type list -> TypedExpr list -> Choice<int * TypedExpr list * Type option, TypedExpr>
      Rules: Rules
      CallValue: TypedExpr -> TypedExpr list -> Type -> TypedKind
      Table: Pos -> Bound -> Type -> int
      Known: TypedExpr -> bool option
      /// How to replace the copies of an expansion, one for each element of the pack with this id.
      Elements: int -> Replacer list
      /// The number of the element, in one of these copies.
      Index: int
      /// The new ids of the variables and the loops that such a copy and the ones around it declare. The other copies have
      /// their own.
      NewIds: Dictionary<int, int> option
      /// What a shared function does instead of an operation that depends on its type arguments. Its operands are not
      /// replaced yet.
      Slot: TypedExpr -> TypedKind option }

/// Replaces every type in an expression, and the target of every call. Code that a known condition excludes is left out, so
/// the program does not need what it uses.
let rec private replace (r: Replacer) (e: TypedExpr) : TypedExpr =
    let only (part: TypedExpr) =
        let part = replace r part
        let t = r.Type e.Type
        if part.Type = t then part else { e with Kind = Sequence([], part); Type = t }

    match e.Kind with
    | Choose(condition, a, b) when (r.Known condition).IsSome -> only (if r.Known condition = Some true then a else b)
    | ShortCircuit(isAnd, a, b) when (r.Known a).IsSome -> only (if r.Known a = Some isAnd then b else a)
    | _ ->

    let e =
        match r.Slot e with
        | Some kind -> { e with Kind = kind }
        | None -> e

    let inside = replace r
    let t = r.Type
    let currentId id =
        match r.NewIds with
        | Some ids -> (match ids.TryGetValue id with | true, id -> id | _ -> id)
        | None -> id

    /// The id of something that this expression declares. What is declared comes before its uses.
    let declaredId id =
        match r.NewIds with
        | Some ids ->
            ids[id] <- r.Rules.NewId()
            ids[id]
        | None -> id

    let variable (v: Variable) = { v with Id = currentId v.Id; Type = t v.Type }
    let declared (v: Variable) = { v with Id = declaredId v.Id; Type = t v.Type }
    let fit = fit r.Rules

    /// Code in such a copy can also use what the code around it has declared, which can be a copy itself.
    let elements pack =
        r.Elements pack |> List.map (fun inner ->
            { inner with NewIds = Some(match r.NewIds with Some ids -> Dictionary ids | None -> Dictionary()) })

    let parts (parts: (int * TypedExpr) list) =
        parts
        |> List.collect (fun (i, e) ->
            match e.Kind with
            | Spread(repeated, pack) -> elements pack |> List.mapi (fun k r -> i + k, replace r repeated)
            | _ -> [ i, inside e ])

    /// Whether a tuple with an expansion has one element in this copy. The element is the whole value then.
    let isOneElement (whole: TypedExpr) =
        match withoutConst whole.Type with
        | TupleOf types ->
            match List.last types with
            | ExpansionOf(_, pack) -> types.Length - 1 + (r.Elements pack).Length = 1
            | _ -> false
        | _ -> false

    /// The parts of a new value, with the types that they have in the copy.
    let newParts variant values =
        let whole = t e.Type
        let hasPack = (match withoutConst e.Type with TupleOf types -> hasExpansion types | _ -> false)
        let values = parts values

        // One element of a pack is the whole value.
        if mentionsNever whole && not (hasPack && values.Length < 2) then
            let types = fieldsOf r.Rules.Layouts whole variant
            values |> List.map (fun (i, value) -> i, fit value (List.item i types))
        else
            values

    /// A part of a value, or a part of a part, with the type that it has in the copy.
    let rec raw (e: TypedExpr) : TypedExpr =
        let part whole variant index (make: TypedExpr -> TypedKind) =
            let whole = raw whole
            let own = if mentionsNever whole.Type then List.item index (fieldsOf r.Rules.Layouts whole.Type variant) else t e.Type
            typed (make whole) own e.Pos

        match e.Kind with
        | Part(whole, _) | PackElement(whole, _) when isOneElement whole -> { raw whole with Pos = e.Pos }
        | Part(whole, i) -> part whole 0 i (fun whole -> Part(whole, i))
        | PackElement(whole, before) -> part whole 0 (before + r.Index) (fun whole -> Part(whole, before + r.Index))
        | Contents(whole, variant, i) -> part whole variant i (fun whole -> Contents(whole, variant, i))
        | Constant whole -> let whole = raw whole in typed (Constant whole) whole.Type e.Pos
        | _ -> inside e

    /// A place for a pointer or a slice, which needs the exact type. A place with another type in the copy stops the program.
    let place (e: TypedExpr) =
        let found, wanted = raw e, t e.Type

        if isPlace e && (isReplaced found || isConflict found.Type wanted) then
            typed (Temporary(stopAfter (typed UnitValue UnitType e.Pos) wanted)) wanted e.Pos
        else
            inside e

    let store (target: TypedExpr) value =
        let found = raw target

        if isReplaced found then Evaluate(stopAfter (inside value) UnitType)
        elif found.Type = NeverType && t target.Type <> NeverType then Evaluate(fit (inside value) NeverType)
        elif isConflict found.Type (t target.Type) then Store(found, fit (inside value) found.Type)
        else Store(inside target, inside value)

    let rec statement s =
        match s with
        | Declare(v, start) ->
            let start = inside start
            Declare(declared v, start)
        | Store(target, value) -> store target value
        | Evaluate e -> Evaluate(inside e)
        | Deferred(s, kind) -> Deferred(statement s, kind)

    let kind =
        match e.Kind with
        | CStringValue _ | Utf16StringValue _ -> e.Kind
        | FunctionPointer(id, _) when id < 0 -> e.Kind
        | FunctionPointer(id, typeArgs) ->
            match r.Call e.Pos id (List.map t typeArgs) [] with
            | Choice1Of2(copy, _, _) ->
                let typeArgs = List.map t typeArgs

                if List.exists mentionsNever typeArgs && isConflict (CFunction(r.Rules.Signature id typeArgs)) (t e.Type) then
                    (stopAfter (typed UnitValue UnitType e.Pos) (t e.Type)).Kind
                else
                    FunctionPointer(copy, [])
            | Choice2Of2 _ -> failwith "a function of an interface has no address"
        | CallPointer(f, args) -> CallPointer(inside f, List.map inside args)
        | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | UnitValue | Uninitialized -> e.Kind
        | BreakLoop id -> BreakLoop(currentId id)
        | ContinueLoop id -> ContinueLoop(currentId id)
        | Read v -> Read(variable v)
        | Part _ | PackElement _ | Contents _ | Constant _ -> (fit (raw e) (t e.Type)).Kind
        | Spread _ -> failwith "an expansion is a part of a tuple"
        | HoldsVariant(e, variant) -> HoldsVariant(inside e, variant)
        | VariantNumber e -> VariantNumber(inside e)
        // A type argument can be `Never`, which is not part of any join.
        | IntoJoin e when t e.Type = NeverType -> Convert(inside e)
        | IntoJoin e -> IntoJoin(inside e)
        | HoldsType(value, target) when t target = NeverType ->
            Sequence([ Evaluate(inside value) ], typed (BoolValue false) BoolType e.Pos)
        | HoldsType(e, target) -> HoldsType(inside e, t target)
        | FromJoin _ when t e.Type = NeverType -> Uninitialized
        | FromJoin e -> FromJoin(inside e)
        | Follow e -> Follow(inside e)
        | Element(e, index, isChecked) -> Element(inside e, inside index, isChecked)
        | AddressOf e -> AddressOf(place e)
        | Temporary e -> Temporary(inside e)
        | TakeSlice(e, start, stop, inclusive, isChecked) ->
            TakeSlice(place e, Option.map inside start, Option.map inside stop, inclusive, isChecked)
        | Length e -> Length(inside e)
        | FirstElement e -> FirstElement(inside e)
        | BytesOf e -> BytesOf(inside e)
        | BuildArray values -> BuildArray(List.map inside values)
        | Build values when (match withoutConst e.Type with TupleOf types -> hasExpansion types | _ -> false) ->
            match newParts 0 values with
            | [] -> UnitValue
            | [ _, one ] -> one.Kind
            | parts -> Build parts
        | Build values -> Build(newParts 0 values)
        | BuildVariant(variant, values) -> BuildVariant(variant, newParts variant values)
        | NegateValue(e, overflow) -> NegateValue(inside e, overflow)
        | NotValue e -> NotValue(inside e)
        | BitNotValue e -> BitNotValue(inside e)
        | Arithmetic(op, a, b, overflow, checkZero) -> Arithmetic(op, inside a, inside b, overflow, checkZero)
        | Compare(op, a, b) -> Compare(op, inside a, inside b)
        | ShortCircuit(isAnd, a, b) -> ShortCircuit(isAnd, inside a, inside b)
        | Convert e -> Convert(inside e)
        | Fits(e, target) -> Fits(inside e, t target)
        | CastAddress e -> CastAddress(inside e)
        | PointsTo(e, target) -> PointsTo(inside e, t target)
        | Offset(p, n) -> Offset(inside p, inside n)
        | SliceFrom(p, count) -> SliceFrom(inside p, inside count)
        | SizeOf target -> SizeOf(t target)
        | AlignmentOf target -> AlignmentOf(t target)
        | SameBits e -> SameBits(inside e)
        | IntoField(e, id, i) -> IntoField(inside e, id, i)
        | Wrap e -> Wrap(inside e)
        | CheckedCast(e, isChecked) -> CheckedCast(inside e, isChecked)
        // It is a copy already.
        | CallFunction(id, _, args) when id < 0 -> CallFunction(id, [], List.map inside args)
        | CallFunction(id, typeArgs, args) ->
            match r.Call e.Pos id (List.map t typeArgs) (List.map inside args) with
            | Choice1Of2(id, args, Some result) -> (fit (typed (CallFunction(id, [], args)) result e.Pos) (t e.Type)).Kind
            | Choice1Of2(id, args, None) -> CallFunction(id, [], args)
            // The call only stops the program, so it fits the type that is expected here.
            | Choice2Of2 stop when stop.Type = NeverType && t e.Type <> NeverType -> Convert(inside stop)
            | Choice2Of2 e -> (inside e).Kind
        | CallValue(callee, args) -> (inside { e with Kind = r.CallValue (inside callee) (List.map inside args) (t e.Type) }).Kind
        | IntoDyn e' ->
            match t e.Type, inside e' with
            | DynOf(bound, _), ({ Type = PointerTo(target, _) } as pointer) -> BuildDyn(pointer, r.Table e.Pos bound target)
            | _ -> failwith "only a pointer becomes a `dyn` value"
        | RefersTo(e, target) ->
            match inside e with
            | { Type = DynOf(bound, _) } as value -> HasTable(value, r.Table e.Pos bound (t target))
            | _ -> failwith "only a `dyn` value has a table"
        | FromDyn e -> FromDyn(inside e)
        | BuildDyn(e, table) -> BuildDyn(inside e, table)
        | HasTable(e, table) -> HasTable(inside e, table)
        | CallTable(e, slot, args) -> CallTable(inside e, slot, List.map inside args)
        | CallSlot(slot, args) -> CallSlot(slot, List.map inside args)
        | FromJoinSlot(e, slot) -> FromJoinSlot(inside e, slot)
        | Panic e -> Panic(inside e)
        | DisplayPanic e -> DisplayPanic(inside e)
        | Sequence(statements, value) -> Sequence(List.map statement statements, inside value)
        | Choose(condition, a, b) -> Choose(inside condition, inside a, inside b)
        | WhileLoop(id, condition, body) ->
            let id = declaredId id
            WhileLoop(id, inside condition, inside body)
        | RangeLoop(id, v, start, stop, inclusive, body) ->
            let id, start, stop = declaredId id, inside start, inside stop
            RangeLoop(id, declared v, start, stop, inclusive, inside body)
        | Select arms ->
            Select(
                arms
                |> List.map (fun arm ->
                    let test = Option.map inside arm.Test
                    let bindings = arm.Bindings |> List.map (fun (v, e) -> (let e = inside e in declared v, e))
                    let guard = Option.map inside arm.Guard
                    { Test = test; Bindings = bindings; Apart = []; Guard = guard; Body = inside arm.Body })
            )
        | ReturnValue e -> ReturnValue(inside e)

    { e with Kind = kind; Type = t e.Type }

/// The operands of an operation that a shared function cannot do itself, because it depends on the type arguments, and the
/// same operation with other operands.
let private dependentOperation (e: TypedExpr) : (TypedExpr list * (TypedExpr list -> TypedKind)) option =
    let depends (operands: TypedExpr list) = dependsOnParameter e.Type || operands |> List.exists (fun o -> dependsOnParameter o.Type)
    let one operand make = Some([ operand ], fun (operands: TypedExpr list) -> make operands.Head)

    match e.Kind with
    | CallFunction(id, typeArgs, args) when id >= 0 && List.exists dependsOnParameter typeArgs ->
        Some(args, fun args -> CallFunction(id, typeArgs, args))
    | FunctionPointer(id, typeArgs) when id >= 0 && List.exists dependsOnParameter typeArgs -> Some([], fun _ -> e.Kind)
    | CallValue(callee, args) when depends (callee :: args) ->
        Some(callee :: args, fun operands -> CallValue(operands.Head, operands.Tail))
    | CallPointer(callee, args) when depends (callee :: args) ->
        Some(callee :: args, fun operands -> CallPointer(operands.Head, operands.Tail))
    | IntoDyn pointer when depends [ pointer ] -> one pointer IntoDyn
    | RefersTo(value, t) when dependsOnParameter t || depends [ value ] -> one value (fun value -> RefersTo(value, t))
    | IntoJoin value when depends [ value ] -> one value IntoJoin
    | HoldsType(value, t) when dependsOnParameter t || depends [ value ] -> one value (fun value -> HoldsType(value, t))
    | FromJoin value when depends [ value ] -> one value FromJoin
    | VariantNumber({ Type = (JoinOf _ | Const(JoinOf _)) } as value) when depends [ value ] -> one value VariantNumber
    | _ -> None

let rec private depthOf t =
    let deepest types = 1 + (types |> List.map depthOf |> List.fold max 0)

    match t with
    | TupleOf types | JoinOf types | PackOf types -> deepest types
    | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t | ExpansionOf(t, _) -> 1 + depthOf t
    | NamedStruct id | NamedEnum id -> deepest id.Args
    | CFunction(parameters, result) -> deepest (result :: parameters)
    | DynOf(bound, _) -> deepest (typesIn bound)
    | _ -> 0

/// The number of elements of the longest pack in some types.
let private longestPack types =
    let mutable longest = 0

    for t in types do
        t |> containsType (function
            | PackOf elements ->
                longest <- max longest elements.Length
                false
            | _ -> false)
        |> ignore

    longest

/// The first type in an expression that contains a type parameter or a member type of an unknown type, and its place.
let private unknownIn (e: TypedExpr) : (Type * Pos) option =
    let mutable found = None

    e |> visit (fun e ->
        if found.IsNone then
            found <- typesOf e |> List.tryFind dependsOnParameter |> Option.map (fun t -> t, e.Pos))

    found

/// The types in the signature of a function.
let private signatureOf (f: TypedFunction) = f.Result :: (f.Parameters |> List.map _.Type)

type Instances(rules: Rules) =
    /// The ids of copies, by the id of the original and its type arguments.
    let ids = Dictionary<int * Type list, int>()
    /// How to make each copy. The one with the id -1 is the first.
    let makers = ResizeArray<Type list * (unit -> TypedFunction option)>()
    let finished = Dictionary<int, TypedFunction option>()
    /// The functions that were only made to compute something during compilation. They can still contain code that a known
    /// condition excludes, if that condition was being computed at the time.
    let temporary = Dictionary<int, TypedFunction option>()
    /// Whether what is made now is a part of the program, and not only needed to compute something.
    let mutable isForProgram = false
    /// The original and the type arguments of each copy of a function of the program.
    let origins = Dictionary<int, int * Type list>()
    /// The shared functions, by the id of the original: the functions that fill their slots, which still have type
    /// parameters, and the copies.
    let shared = Dictionary<int, TypedFunction * ResizeArray<TypedFunction> * ResizeArray<SharedCopy>>()
    let tables = Dictionary<Bound * Type, int>()
    let tableContents = ResizeArray<Type * int list>()
    /// The functions that each function calls, by their ids.
    let calls = Dictionary<int, HashSet<int>>()
    /// The same with places, and with the functions in the tables that each function uses.
    let uses = HashSet<struct (int * Pos * int)>()
    let mutable caller = 0
    /// Where code without type parameters leads to each copy, which is the place of a mistake in its types.
    let places = Dictionary<int, Pos>()
    /// The function that first needed each copy.
    let parents = Dictionary<int, int>()
    /// The functions that the program needs, in the order in which they are found.
    let needed = ResizeArray<int>()
    let isNeeded = HashSet<int>()

    let need id =
        if isForProgram && isNeeded.Add id then needed.Add id
        id

    let placeOf pos =
        match places.TryGetValue caller with
        | true, place -> place
        | _ -> pos

    let add pos typeArgs make =
        // The ids of the checker are positive.
        makers.Add((typeArgs, make))
        places[-makers.Count] <- placeOf pos
        parents[-makers.Count] <- caller
        need -makers.Count

    /// The function with the types of a copy. `args` are the type arguments.
    let rec copy id args (f: TypedFunction) =
        { f with
            Id = id
            TypeParameters = []
            Parameters = f.Parameters |> List.map (fun p -> { p with Type = typeIn f.Pos args p.Type })
            Result = typeIn f.Pos args f.Result
            Body = f.Body |> Option.map (replace (replacer f.Pos args)) }

    /// A type of a copy. `pos` is only for a function that is not a copy.
    and typeIn pos args t =
        let t = rules.Substitute args t
        rules.RequireEnd (placeOf pos) t
        t

    and copyOf pos id typeArgs make =
        match ids.TryGetValue((id, typeArgs)) with
        | true, copy -> need copy
        | _ ->
            let number = add pos typeArgs make
            ids.Add((id, typeArgs), number)
            number

    and call pos id typeArgs args =
        let result = callOf pos id typeArgs args

        match result with
        | Choice1Of2(id, _, _) when isForProgram ->
            if not (calls.ContainsKey caller) then calls[caller] <- HashSet()
            calls[caller].Add id |> ignore
            uses.Add(struct (caller, pos, id)) |> ignore
        | _ -> ()

        result

    and callOf pos id typeArgs args =
        match rules.Meaning pos id typeArgs args with
        | Ordinary args when typeArgs.IsEmpty ->
            let args, result = fitted id typeArgs args
            Choice1Of2(need id, args, result)
        | Ordinary args ->
            let args, result = fitted id typeArgs args

            let make () =
                rules.Find id
                |> Option.map (fun f ->
                    let copy = copy 0 (List.zip f.TypeParameters typeArgs |> Map.ofList) f
                    // Types without a conflict are the same for all copies of a shared function, but this one can have others.
                    { copy with IsShared = f.IsShared && not (List.exists mentionsNever typeArgs) })

            let number = copyOf pos id typeArgs make
            origins[number] <- (id, typeArgs)
            Choice1Of2(number, args, result)
        | Other(id, typeArgs, args) -> call pos id typeArgs args
        | Instead e -> Choice2Of2 e
        | Written make -> Choice1Of2(copyOf pos id typeArgs (fun () -> Some(copy 0 Map.empty (make ()))), args, None)

    /// The arguments with the types of the parameters, and the type of the result if it can be another one than expected.
    and fitted id typeArgs (args: TypedExpr list) =
        if List.exists mentionsNever typeArgs || args |> List.exists (fun arg -> mentionsNever arg.Type) then
            let parameters, result = rules.Signature id typeArgs
            // A variadic function has more arguments than parameters.
            args |> List.mapi (fun i arg -> match List.tryItem i parameters with Some t -> fit rules arg t | None -> arg), Some result
        else
            args, None

    and table pos bound target =
        let number =
            match tables.TryGetValue((bound, target)) with
            | true, number -> number
            | _ ->
                let number = tables.Count
                tables.Add((bound, target), number)
                let slots = rules.Table bound target
                tableContents.Add((target, slots |> List.map (fun make -> add pos [ target ] (fun () -> Some(copy 0 Map.empty (make ()))))))
                number

        if isForProgram then
            for id in snd tableContents[number] do uses.Add(struct (caller, pos, need id)) |> ignore

        number

    and known condition =
        let outer = isForProgram
        isForProgram <- false

        try
            rules.Known condition
        finally
            isForProgram <- outer

    and replacer pos args =
        { Type = typeIn pos args
          Call = call
          Rules = rules
          CallValue = rules.CallValue
          Table = table
          Known = known
          Elements = fun pack -> elements pos args pack
          Index = 0
          NewIds = None
          Slot = fun _ -> None }

    and elements pos args pack =
        match Map.tryFind (wholePack pack) args with
        | Some(PackOf types) ->
            types |> List.mapi (fun i _ -> { replacer pos (argumentsAt i args) with Index = i })
        | _ -> failwith "a copy knows the elements of each pack"

    /// The one body of a shared function. What depends on the type arguments moves to functions of its own.
    let share (f: TypedFunction) =
        let slots = ResizeArray<TypedFunction>()
        /// Equal operations use the same slot.
        let numbers = Dictionary<TypedExpr, int>()

        let slotOf (e: TypedExpr) (operands: TypedExpr list) make =
            let parameters =
                operands
                |> List.mapi (fun i o -> { Id = i + 1; Name = "value"; Type = withoutConst o.Type; CanChange = false; IsGlobal = false })

            let body = typed (make (parameters |> List.map (fun p -> typed (Read p) p.Type -1))) e.Type -1

            match numbers.TryGetValue body with
            | true, number -> number
            | _ ->
                let number = slots.Count
                numbers.Add(body, number)

                slots.Add
                    { f with
                        Id = 0
                        Name = "slot"
                        Parameters = parameters
                        Result = e.Type
                        IsInline = None
                        IsShared = false
                        Body = Some body }

                number

        let slot (e: TypedExpr) =
            dependentOperation e
            |> Option.map (fun (operands, make) ->
                let number = slotOf e operands make

                match e.Kind with
                | FromJoin value -> FromJoinSlot(value, number)
                | _ -> CallSlot(number, operands))

        let body = f.Body |> Option.map (replace { replacer f.Pos Map.empty with Slot = slot })
        { f with Body = body }, slots, ResizeArray()

    /// Adds the copy with this id to the shared function that it belongs to.
    let addShared number =
        let id, typeArgs = origins[number]
        let outer = caller
        caller <- number

        if not (shared.ContainsKey id) then shared.Add(id, share (rules.Find id).Value)
        let definition, slots, copies = shared[id]
        let args = List.zip definition.TypeParameters typeArgs |> Map.ofList

        /// The function for a slot. If it only calls another one with the same arguments, that one can be in the slot.
        let fill (slot: TypedFunction) =
            let f = copy 0 args slot

            match f.Body.Value.Kind with
            | CallFunction(called, _, values) when (values |> List.map _.Kind) = (f.Parameters |> List.map Read) -> called
            | _ -> add slot.Pos typeArgs (fun () -> Some f)

        copies.Add
            { Copy = number
              Resolve = rules.Substitute args
              Slots = slots |> Seq.map fill |> List.ofSeq }

        caller <- outer

    /// An expression whose calls refer to copies.
    member _.Expr(e: TypedExpr) = replace (replacer e.Pos Map.empty) e

    member _.Table number = snd tableContents[number]

    member _.Function(id: int) : TypedFunction option =
        let made = if isForProgram then finished else temporary

        match made.TryGetValue id with
        | true, f -> f
        | _ ->
            let outer = caller
            caller <- id

            let f =
                try
                    if id < 0 then (snd makers[-1 - id]) () |> Option.map (fun f -> { f with Id = id })
                    else rules.Find id |> Option.map (copy id Map.empty)
                finally
                    caller <- outer

            made[id] <- f
            f

    /// A program without generic functions, which contains only the functions that it uses.
    /// C can call the functions `forC`, so the program needs them even if nothing else calls them.
    member this.Program(globals: TypedGlobal list, layouts, forC: int list, libraries: (int * string) list, avoidable, main, tests: TypedTest list option) : Result<TypedProgram, Diagnostic> =
        isForProgram <- true

        try
            this.Build(globals, layouts, forC, libraries, avoidable, main, tests)
        finally
            isForProgram <- false

    member private this.Build(globals: TypedGlobal list, layouts, forC, libraries, avoidable, main, tests) : Result<TypedProgram, Diagnostic> =
        let globals = globals |> List.map (fun g -> { g with Start = this.Expr g.Start })
        let main = this.Expr main
        let expr = Option.map (fun (name: string, e) -> name, this.Expr e)

        let tests =
            tests |> Option.map (List.map (fun test ->
                { test with
                    Frames = test.Frames |> List.map (fun frame -> { Setup = expr frame.Setup; Teardown = expr frame.Teardown })
                    Run = this.Expr test.Run }))

        for id in forC do need id |> ignore
        let result = ResizeArray<TypedFunction>()
        let mutable endless = None
        let waiting = Stack<int>()
        let mutable found = 0

        /// Adds the new functions in `needed`, so that the first one is the next.
        let wait () =
            for i in needed.Count - 1 .. -1 .. found do waiting.Push needed[i]
            found <- needed.Count

        /// Whether the longest pack of a function has grown 64 times on the way to a copy. Generic code cannot make a pack
        /// shorter, so this would not end. The types do not become deeper, so their depth does not show it. The longest pack
        /// does not have to grow with each call, because a function can have several packs that take turns.
        let hasGrowingPack id =
            let original id = (match origins.TryGetValue id with | true, (original, _) -> Some original | _ -> None)
            let lengthOf id = longestPack (fst makers[-1 - id])

            let rec grows count length from =
                count >= 64
                || (match parents.TryGetValue from with
                    | true, parent when parent < 0 && original parent = original id ->
                        let own = lengthOf parent
                        if own < length then grows (count + 1) own parent else grows count length parent
                    | true, parent -> grows count length parent
                    | _ -> false)

            (original id).IsSome && lengthOf id > 64 && grows 0 (lengthOf id) id

        /// The innermost function that calls itself on the way to a copy.
        let recursiveOn id =
            let rec path id =
                match parents.TryGetValue id with
                | true, parent -> id :: path parent
                | _ -> []

            let rec search originals =
                match originals with
                | [] -> None
                | first :: rest when List.contains first rest -> rules.Find first
                | _ :: rest -> search rest

            path id
            |> List.choose (fun id -> match origins.TryGetValue id with | true, (original, _) -> Some original | _ -> None)
            |> search

        wait ()

        // The functions that a function needs come before the others that wait. If each copy needs two larger ones, making
        // all copies of one size first would take forever before a type is too large.
        while waiting.Count > 0 && endless.IsNone do
            let id = waiting.Pop()
            let f = (this.Function id).Value
            result.Add f
            if f.IsShared then addShared id

            if id < 0 && fst makers[-1 - id] |> List.exists (fun t -> isHuge t || depthOf t > 64) || id < 0 && hasGrowingPack id then
                let name = (recursiveOn id |> Option.defaultValue f).Name
                endless <- Some { Pos = places[id]; Message = $"`{name}` calls itself with ever larger type arguments, so it would need copies without end" }

            wait ()

        /// Whether a function calls itself, even through others.
        let isRecursive id =
            let seen = HashSet<int>()

            let rec reaches from =
                match calls.TryGetValue from with
                | true, called -> called |> Seq.exists (fun next -> next = id || (seen.Add next && reaches next))
                | _ -> false

            reaches id

        if endless.IsNone then
            endless <-
                result
                |> Seq.tryFind (fun f -> f.IsInline = Some true && isRecursive f.Id)
                |> Option.map (fun f -> { Pos = f.Pos; Message = $"`{f.Name}` calls itself, so its calls cannot all be inlined" })

        match endless with
        | Some d -> Error d
        | None ->
            // A library is needed only if the program uses one of its functions. The order can matter to the linker.
            let libraryFunctions =
                [ for block, name in libraries do
                      for f in result do
                          match f.Linkage with
                          | FromC(_, other) when other = block -> name, f.Id
                          | _ -> () ]

            let program =
                { Functions = List.ofSeq result
                  Shared = [ for definition, _, copies in shared.Values -> { Definition = definition; Copies = List.ofSeq copies } ]
                  Globals = globals
                  Layouts = layouts
                  // The numbers stay the same, but the functions in a table that the program does not use are not a part of it.
                  Tables = [ for t, slots in tableContents -> t, (if List.forall isNeeded.Contains slots then slots else []) ]
                  Libraries = libraryFunctions |> List.map fst |> List.distinct
                  LibraryFunctions = libraryFunctions
                  Uses = [ for struct (user, pos, used) in uses -> user, pos, used ]
                  Avoidable = avoidable
                  Main = main
                  Tests = tests }

            match this.FindUnknown program with
            | Some mistake -> Error mistake
            | None -> Ok program

    /// Finds a type in the program that is not known, although `EmitC` needs it. The checker should have refused such a
    /// program, so this is a mistake in the compiler. Without this check, Clang would report it in the C code.
    member private _.FindUnknown(program: TypedProgram) : Diagnostic option =
        /// Places in core.cat are negative, and so is a missing one. The first one in the program itself is the most helpful.
        let mistake name places (t, pos) =
            { Pos = pos :: places |> List.tryFind (fun pos -> pos >= 0) |> Option.defaultValue 0
              Message = $"this is a mistake in the compiler: it does not know the type `{typeName t}` in {name}" }

        let inFunction (f: TypedFunction) =
            let typeArgs = if f.Id < 0 then fst makers[-1 - f.Id] else []
            let use' = match places.TryGetValue f.Id with | true, place -> [ place ] | _ -> []

            signatureOf f
            |> List.tryFind dependsOnParameter
            |> Option.map (fun t -> t, f.Pos)
            |> Option.orElseWith (fun () -> f.Body |> Option.bind unknownIn)
            |> Option.map (mistake $"`{memberName (f.Name, typeArgs)}`" (f.Pos :: use'))

        /// The one body of a shared function keeps its type parameters, but the numbers in the dictionary of each copy are
        /// the ones of actual types.
        let inShared (s: SharedFunction) =
            let types = HashSet<Type>(signatureOf s.Definition)
            s.Definition.Body |> Option.iter (visit (fun e -> types.UnionWith(typesOf e)))
            let types = types |> Seq.filter dependsOnParameter |> Seq.toList

            s.Copies |> List.tryPick (fun copy ->
                types
                |> List.map copy.Resolve
                |> List.tryFind dependsOnParameter
                |> Option.map (fun t ->
                    mistake $"`{memberName (s.Definition.Name, fst makers[-1 - copy.Copy])}`" [ places[copy.Copy] ] (t, s.Definition.Pos)))

        let inGlobal (g: TypedGlobal) =
            (if dependsOnParameter g.Variable.Type then Some(g.Variable.Type, g.Start.Pos) else unknownIn g.Start)
            |> Option.map (mistake $"the value of `{g.Variable.Name}`" [ g.Start.Pos ])

        let inStart (e: TypedExpr) = unknownIn e |> Option.map (mistake "the start of the program" [ e.Pos ])

        let inTest (test: TypedTest) =
            [ for frame in test.Frames do
                  for _, e in Option.toList frame.Setup @ Option.toList frame.Teardown do e
              test.Run ]
            |> List.tryPick inStart

        program.Functions
        |> List.tryPick inFunction
        |> Option.orElseWith (fun () -> program.Shared |> List.tryPick inShared)
        |> Option.orElseWith (fun () -> program.Globals |> List.tryPick inGlobal)
        |> Option.orElseWith (fun () -> inStart program.Main)
        |> Option.orElseWith (fun () -> program.Tests |> Option.bind (List.tryPick inTest))
