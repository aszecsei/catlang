/// Makes the copies of generic functions that a program uses, one for each combination of type arguments.
///
/// The checker has checked the generic definition itself, so a copy only replaces the type parameters.
module CatLang.Instances

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed

/// Replaces every type in an expression, and the target of every call.
let rec private replace (t: Type -> Type) (call: int -> Type list -> int) (e: TypedExpr) : TypedExpr =
    let inside = replace t call
    let variable (v: Variable) = { v with Type = t v.Type }
    let parts (parts: (int * TypedExpr) list) = parts |> List.map (fun (i, e) -> i, inside e)

    let rec statement s =
        match s with
        | Declare(v, start) -> Declare(variable v, inside start)
        | Store(target, value) -> Store(inside target, inside value)
        | Evaluate e -> Evaluate(inside e)
        | Deferred(s, kind) -> Deferred(statement s, kind)

    let kind =
        match e.Kind with
        | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | UnitValue | Uninitialized
        | BreakLoop _ | ContinueLoop _ -> e.Kind
        | Read v -> Read(variable v)
        | Part(e, i) -> Part(inside e, i)
        | Contents(e, variant, i) -> Contents(inside e, variant, i)
        | HoldsVariant(e, variant) -> HoldsVariant(inside e, variant)
        | IntoJoin e -> IntoJoin(inside e)
        | HoldsType(e, target) -> HoldsType(inside e, t target)
        | FromJoin e -> FromJoin(inside e)
        | Follow e -> Follow(inside e)
        | Constant e -> Constant(inside e)
        | Element(e, index, isChecked) -> Element(inside e, inside index, isChecked)
        | AddressOf e -> AddressOf(inside e)
        | Temporary e -> Temporary(inside e)
        | TakeSlice(e, start, stop, inclusive, isChecked) ->
            TakeSlice(inside e, Option.map inside start, Option.map inside stop, inclusive, isChecked)
        | Length e -> Length(inside e)
        | FirstElement e -> FirstElement(inside e)
        | BytesOf e -> BytesOf(inside e)
        | BuildArray values -> BuildArray(List.map inside values)
        | Build values -> Build(parts values)
        | BuildVariant(variant, values) -> BuildVariant(variant, parts values)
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
        | Wrap e -> Wrap(inside e)
        | CheckedCast(e, isChecked) -> CheckedCast(inside e, isChecked)
        | CallFunction(id, typeArgs, args) -> CallFunction(call id (List.map t typeArgs), [], List.map inside args)
        | Print(e, toError, endLine) -> Print(inside e, toError, endLine)
        | Panic e -> Panic(inside e)
        | Assert(condition, message) -> Assert(inside condition, inside message)
        | Sequence(statements, value) -> Sequence(List.map statement statements, inside value)
        | Choose(condition, a, b) -> Choose(inside condition, inside a, inside b)
        | WhileLoop(id, condition, body) -> WhileLoop(id, inside condition, inside body)
        | RangeLoop(id, v, start, stop, inclusive, body) ->
            RangeLoop(id, variable v, inside start, inside stop, inclusive, inside body)
        | Select arms ->
            Select(
                arms
                |> List.map (fun arm ->
                    { Test = Option.map inside arm.Test
                      Bindings = arm.Bindings |> List.map (fun (v, e) -> variable v, inside e)
                      Guard = Option.map inside arm.Guard
                      Body = inside arm.Body })
            )
        | ReturnValue e -> ReturnValue(inside e)

    { e with Kind = kind; Type = t e.Type }

let rec private depthOf t =
    let deepest types = 1 + (types |> List.map depthOf |> List.fold max 0)

    match t with
    | TupleOf types | JoinOf types -> deepest types
    | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t -> 1 + depthOf t
    | NamedStruct id | NamedEnum id -> deepest id.Args
    | _ -> 0

/// `find` gives the checked definition of a function, or `None` if it has mistakes.
type Instances(find: int -> TypedFunction option) =
    let ids = Dictionary<int * Type list, int>()
    let origins = Dictionary<int, int * Type list>()
    let copies = Dictionary<int, TypedFunction option>()

    let idOf id typeArgs =
        match typeArgs with
        | [] -> id
        | _ ->
            match ids.TryGetValue((id, typeArgs)) with
            | true, copy -> copy
            | _ ->
                // The ids of the checker are positive.
                let copy = -1 - ids.Count
                ids.Add((id, typeArgs), copy)
                origins.Add(copy, (id, typeArgs))
                copy

    /// An expression whose calls refer to copies.
    member _.Expr(e: TypedExpr) = replace id idOf e

    member _.Function(id: int) : TypedFunction option =
        match copies.TryGetValue id with
        | true, copy -> copy
        | _ ->
            let original, typeArgs =
                match origins.TryGetValue id with
                | true, origin -> origin
                | _ -> id, []

            let copy =
                find original
                |> Option.map (fun f ->
                    let args = List.zip f.TypeParameters typeArgs |> Map.ofList

                    { f with
                        Id = id
                        TypeParameters = []
                        Parameters = f.Parameters |> List.map (fun p -> { p with Type = substitute args p.Type })
                        Result = substitute args f.Result
                        Body = replace (substitute args) idOf f.Body })

            copies[id] <- copy
            copy

    /// A program without generic functions. `functions` are the ids of the functions that have no type parameters.
    member this.Program(functions: int list, globals: TypedGlobal list, layouts, main) : Result<TypedProgram, Diagnostic> =
        let globals = globals |> List.map (fun g -> { g with Start = this.Expr g.Start })
        let result = ResizeArray<TypedFunction>()
        let mutable next = 0
        let mutable endless = None

        for id in functions do
            result.Add (this.Function id).Value

        // Making a copy can add others to `origins`, at the end.
        while next < ids.Count && endless.IsNone do
            let id = -1 - next
            let f = (this.Function id).Value
            result.Add f

            if snd origins[id] |> List.exists (fun t -> depthOf t > 64) then
                endless <- Some { Pos = f.Pos; Message = $"`{f.Name}` calls itself with ever larger type arguments, so it would need copies without end" }

            next <- next + 1

        match endless with
        | Some d -> Error d
        | None ->
            Ok
                { Functions = List.ofSeq result
                  Globals = globals
                  Layouts = layouts
                  Main = main }
