/// Follows owned values through a function, and reports the ones that are used after they were moved, or lost.
///
/// It runs on the checked program, before `Instances`, so it sees a generic function only once.
///
/// A variable of the program is moved as a whole. The hidden variables that patterns, `?`, `!`, and `??` use are moved part
/// by part, so the pass also knows which parts of them are left.
module CatLang.Ownership

open System.Collections.Generic
open CatLang.Syntax
open CatLang.Typed

/// The way from a variable to a part of its value.
type private Step =
    | InField of int
    | InVariant of variant: int * index: int

/// What is left of the value of a variable.
type private Content =
    /// A mistake was reported, so nothing else is said about the variable.
    | Unknown
    | Known of KnownContent

and private KnownContent =
    { /// The parts that were moved. The empty path stands for the whole value.
      Moved: Set<Step list>
      /// The structs that a pattern took apart. Only their fields are left.
      Apart: Set<Step list>
      /// The variants that the parts certainly do not hold. Several tests can leave several cases.
      Cases: Map<Step list, Set<int>> list }

type private State = Map<int, Content>

/// Whether a value that leaves a function is a failure, which decides whether `errdefer` runs.
type private Outcome =
    | Success
    | Failure
    | Either

/// What a deferred statement does to the variables outside it.
type private Effect = { Uses: Set<int>; Moves: Set<int>; When: DeferKind }

type private Frame =
    { mutable Declared: (Variable * Pos) list
      /// The last one runs first.
      mutable Deferred: Effect list }

type private Loop =
    { Id: LoopId
      /// The number of frames around the loop, and of values that the expression around it holds.
      Depth: int
      Holding: int
      mutable Breaks: State list
      mutable Continues: State list }

/// What the pass needs from the checker.
type Program =
    { Layouts: Layouts
      Substitute: Map<int, Type> -> Type -> Type
      /// Whether the program does not name a variable itself.
      IsHidden: int -> bool
      PositionOf: int -> Pos option
      /// The structs that the pattern of a declaration takes apart, for the hidden variable with the whole value.
      TakenApart: int -> TypedExpr list
      IsInterfaceFunction: int -> bool
      /// Whether a type parameter of a function, by its place, is declared with `maybe_owned`.
      AcceptsOwned: int -> int -> bool
      NameOf: int -> string
      /// The functions that a `dyn` type calls, with their type arguments.
      TableFunctions: Type -> Bound -> (int * Type list) list
      /// The function that an interface provides, if the type does not have its own, with its type arguments.
      Provided: int -> Type list -> (Type list * TypedFunction) option
      /// The function of a closure.
      Closure: int -> TypedFunction option }

let rec private positionOf statement =
    match statement with
    | Declare(_, e) | Store(e, _) | Evaluate e -> e.Pos
    | Deferred(inner, _) -> positionOf inner

let private full = Known { Moved = Set.empty; Apart = Set.empty; Cases = [ Map.empty ] }
let private empty = Known { Moved = Set.singleton []; Apart = Set.empty; Cases = [ Map.empty ] }

/// `known` are the type arguments of a function that an interface provides. Only these can be owned.
type private Pass(program: Program, known: Map<int, Type>, report: Pos -> string -> unit, checkProvided: Pos -> int -> Type list -> unit) =
    let layouts = program.Layouts

    let rec isOwned t =
        match t with
        | Const t -> isOwned t
        | TupleOf types -> List.exists isOwned types
        | NamedStruct id -> layouts.Owned.Contains id.Id
        | NamedEnum id -> (id.Id = optionId || id.Id = resultId) && List.exists isOwned id.Args
        | ExpansionOf(t, _) -> isOwned t
        | Parameter(id, _) -> known.TryFind id |> Option.exists isOwned
        | _ -> false

    /// `None` if control cannot get here.
    let mutable state: State option = Some Map.empty
    let mutable frames: Frame list = []
    let mutable loops: Loop list = []
    /// The owned values that an unfinished expression holds.
    let holding = Stack<Type>()
    /// The variables that the current deferred statement uses.
    let mutable uses: Set<int> option = None
    let reported = HashSet<int>()
    /// The hidden pointers of patterns that both move a part and point to one, which is a mistake.
    let mixed = HashSet<int>()

    let rec isInMixed (e: TypedExpr) =
        match e.Kind with
        | Follow { Kind = Read pointer } -> mixed.Contains pointer.Id
        | Part(inner, _) | Contents(inner, _, _) | Constant inner -> isInMixed inner
        | _ -> false

    let fail pos message = if state.IsSome then report pos message
    let set id content = state <- state |> Option.map (Map.add id content)
    let find id = state |> Option.bind (Map.tryFind id)

    let nameOf (v: Variable) = if program.IsHidden v.Id then $"this value ({typeName v.Type})" else $"`{v.Name}`"

    /// The variable that a place belongs to, and the way to the place.
    let rootOf e =
        let rec find e path =
            match e.Kind with
            | Read v when not v.IsGlobal -> Some(v, path)
            | Part(inner, i) -> find inner (InField i :: path)
            | Contents(inner, variant, i) -> find inner (InVariant(variant, i) :: path)
            | Constant inner -> find inner path
            | _ -> None

        find e []

    /// The owned parts that are left in a variable.
    let remaining t content =
        let rec find t path (known: KnownContent) (cases: Map<Step list, Set<int>>) =
            if known.Moved.Contains path || not (isOwned t) then
                []
            else
                let parts step types = types |> List.indexed |> List.collect (fun (i, t) -> find t (path @ [ step i ]) known cases)

                match t with
                | Const t -> find t path known cases
                | TupleOf types -> parts InField types
                | NamedStruct id when known.Apart.Contains path -> layouts.Struct id |> List.map _.Type |> parts InField
                | NamedEnum id ->
                    let excluded = cases.TryFind path |> Option.defaultValue Set.empty

                    layouts.Enum id
                    |> List.indexed
                    |> List.filter (fun (variant, _) -> not (excluded.Contains variant))
                    |> List.collect (fun (variant, layout) ->
                        layout.Fields |> List.map _.Type |> parts (fun i -> InVariant(variant, i)))
                | t -> [ path, t ]

        match content with
        | Unknown -> []
        | Known known -> known.Cases |> List.collect (find t [] known) |> List.distinct |> List.sortBy fst

    let left t content = remaining t content |> List.tryHead |> Option.map snd

    /// Whether an expression has an owned type but surely holds no owned value, such as `.None`.
    let rec holdsNothing (e: TypedExpr) =
        match e.Kind with
        | BuildVariant(_, parts) | Build parts when not e.Type.IsNamedStruct ->
            parts |> List.forall (fun (_, part) -> not (isOwned part.Type) || holdsNothing part)
        | _ -> false

    /// What is known about the hidden variables after a test.
    let refine (test: TypedExpr) isTrue =
        let rec narrow id (test: TypedExpr) isTrue (cases: Map<Step list, Set<int>> list) =
            match test.Kind with
            | HoldsVariant(place, variant) ->
                match rootOf place, place.Type with
                | Some(v, path), NamedEnum t when v.Id = id ->
                    let all = Set.ofList [ 0 .. (layouts.Enum t).Length - 1 ]
                    let now = if isTrue then all.Remove variant else Set.singleton variant

                    cases
                    |> List.choose (fun excluded ->
                        let now = Set.union now (excluded.TryFind path |> Option.defaultValue Set.empty)
                        if now = all then None else Some(excluded.Add(path, now)))
                | _ -> cases
            | NotValue test -> narrow id test (not isTrue) cases
            | ShortCircuit(isAnd, a, b) when isAnd = isTrue -> cases |> narrow id a isTrue |> narrow id b isTrue
            | ShortCircuit(_, a, b) ->
                // Either the first operand decides, or the second one.
                narrow id a isTrue cases @ (cases |> narrow id a (not isTrue) |> narrow id b isTrue) |> List.distinct
            | _ -> cases

        state <-
            state
            |> Option.map (
                Map.map (fun id content ->
                    match content with
                    | Known known when program.IsHidden id ->
                        let cases = narrow id test isTrue known.Cases
                        Known { known with Cases = (if cases.Length > 64 then [ Map.empty ] else cases) }
                    | _ -> content)
            )

    /// The variables that are in scope, with their types.
    let variables () = [ for frame in frames do yield! frame.Declared ]

    /// The state after several paths meet.
    let join states (explain: Variable -> unit) =
        let types = variables () |> List.map (fun (v, _) -> v.Id, v) |> Map.ofList

        let both (a: State) (b: State) =
            a
            |> Map.filter (fun id _ -> b.ContainsKey id)
            |> Map.map (fun id content ->
                match content, b[id], types.TryFind id with
                | a, b, _ when a = b -> a
                | Unknown, _, _ | _, Unknown, _ | _, _, None -> Unknown
                | Known x, Known y, Some v ->
                    match remaining v.Type content, remaining v.Type b[id] with
                    | [], [] -> empty
                    | mine, others when mine = others -> content
                    | _ when x.Moved = y.Moved && x.Apart = y.Apart ->
                        Known { x with Cases = List.distinct (x.Cases @ y.Cases) }
                    | _ ->
                        explain v
                        Unknown)

        match List.choose id states with
        | [] -> state <- None
        | first :: rest ->
            // A mistake is reported only if the program can get here.
            state <- Some first
            state <- Some(List.fold both first rest)

    let joinPaths pos states =
        join states (fun v -> fail pos $"{nameOf v} is empty after one of the paths that meet here, but not after another. Move it on all of them, or on none")

    /// Uses a variable without moving its value.
    let useVariable (v: Variable) pos =
        uses <- uses |> Option.map (Set.add v.Id)

        match find v.Id with
        // A pattern looks at a value again after it has moved a part.
        | Some(Known known) when known.Moved.Contains [] && not (program.IsHidden v.Id) ->
            fail pos $"{nameOf v} is empty here, because its value was moved"
            set v.Id Unknown
        | _ -> ()

    let lose pos t =
        fail pos $"this would lose the value, but {typeName t} is owned. Move it to a function that ends it, such as `free` or `forget`"

    /// Runs the deferred statements of a frame, and checks that its variables are empty.
    let exitFrame (frame: Frame) outcome isEnd pos =
        for effect in frame.Deferred do
            if effect.When = Always || outcome = Failure then
                let word = if effect.When = Always then "defer" else "errdefer"

                for id in effect.Uses + effect.Moves do
                    match find id with
                    | Some(Known known) when known.Moved.Contains [] ->
                        let v = variables () |> List.map fst |> List.tryFind (fun v -> v.Id = id)
                        let name = v |> Option.map nameOf |> Option.defaultValue "a variable"

                        if outcome = Failure && effect.When <> Always then
                            fail pos $"the function can fail here, and the `errdefer` would then use {name}, which is empty already. End the block with the `errdefer` before its value is moved"
                        else
                            fail pos $"the `{word}` uses {name} when control leaves here, but it is empty already"

                        set id Unknown
                    | _ -> ()

                for id in effect.Moves do
                    if find id <> Some Unknown then set id empty

        for v, declared in frame.Declared do
            match find v.Id |> Option.bind (left v.Type) with
            | Some t when reported.Add v.Id ->
                if program.IsHidden v.Id then
                    lose declared t
                elif isEnd then
                    fail declared $"`{v.Name}` still holds its value at the end of its block, so the value would be lost. Move it, for example to `free`, or end it with `defer`"
                else
                    fail pos $"`{v.Name}` still holds its value when control leaves here, so the value would be lost. End it before, or with `defer` or `errdefer`"
            | _ -> ()

            state <- state |> Option.map (Map.remove v.Id)

    /// Leaves all frames up to a depth, and gives the states after that. The frames stay for the paths that do not leave.
    let leave depth held outcome pos =
        if state.IsSome then
            if holding.Count > held then
                fail pos $"leaving the expression here would lose a value ({typeName (holding.Peek())}) that it already holds. Store the value in a variable first"

            let start = state
            let leaving = List.take (frames.Length - depth) frames
            let hasFailures = leaving |> List.exists (fun f -> f.Deferred |> List.exists (fun d -> d.When <> Always))

            let results =
                [ for outcome in (match outcome with
                                  | Either when hasFailures -> [ Success; Failure ]
                                  | Either -> [ Success ]
                                  | outcome -> [ outcome ]) do
                      state <- start
                      for frame in leaving do exitFrame frame outcome false pos
                      state ]

            state <- None
            List.choose (fun s -> s) results
        else
            []

    let withFrame action =
        let frame = { Declared = []; Deferred = [] }
        frames <- frame :: frames
        let result = action frame
        frames <- frames.Tail
        result

    /// Refuses a type that cannot hold an owned value. The checker does this itself, except for `Self` in an interface.
    let refuseIn (e: TypedExpr) (parts: TypedExpr list) =
        if not (isOwned e.Type) then
            match parts |> List.tryFind (fun part -> isOwned part.Type) with
            | Some part -> fail part.Pos $"this needs a type that can be copied, but {typeName part.Type} is owned"
            | None -> ()

    member private _.Declare (frame: Frame) (v: Variable) pos content =
        if isOwned v.Type && state.IsSome then
            let pos = program.PositionOf v.Id |> Option.defaultValue pos
            frame.Declared <- (v, pos) :: frame.Declared
            set v.Id content

    member private this.TakeApart(places: TypedExpr list) =
        for place in places do
            match rootOf place with
            | Some(v, path) ->
                match find v.Id with
                | Some(Known known) -> set v.Id (Known { known with Apart = known.Apart.Add path })
                | _ -> ()
            | None -> ()

    /// Uses a place, or a value that has none, without moving it.
    member private this.Look(e: TypedExpr) : unit =
        match e.Kind with
        | Read v -> useVariable v e.Pos
        | Part(inner, _) | PackElement(inner, _) | Contents(inner, _, _) | Constant inner | FromJoin inner -> this.Look inner
        | Element(inner, index, _) ->
            this.Look inner
            this.Value index
        | Follow pointer -> this.Value pointer
        | Temporary value ->
            let isLost = isOwned value.Type && not (holdsNothing value)

            if isLost && isPlace value then
                this.Look value
                fail e.Pos $"this needs a copy of the value, but {typeName value.Type} is owned. Refer to a variable with `&`. In a comparison, store the other operand in a variable first"
            else
                this.Value value
                if isLost then
                    fail e.Pos $"nothing could end this value, because it has no variable, and {typeName value.Type} is owned. Store it in a variable first"
        | _ ->
            this.Value e
            if isOwned e.Type && not (holdsNothing e) then lose e.Pos e.Type

    /// Takes an owned value out of a place.
    member private this.Move(e: TypedExpr) =
        match rootOf e with
        | Some(v, path) when (find v.Id).IsSome || state.IsNone ->
            useVariable v e.Pos

            match find v.Id with
            | Some(Known known) ->
                let isReserved = uses.IsNone && frames |> List.exists (fun f -> f.Deferred |> List.exists (fun d -> d.When = Always && d.Moves.Contains v.Id))

                if isReserved then
                    fail e.Pos $"{nameOf v} cannot be moved, because a `defer` moves it when the block ends"
                    set v.Id Unknown
                elif path.IsEmpty then
                    set v.Id empty
                elif program.IsHidden v.Id then
                    // The value holds this variant, so it has no parts of the others.
                    let rec exclude e =
                        match e.Kind with
                        | Contents(inner, variant, _) ->
                            exclude inner
                            refine (typed (HoldsVariant(inner, variant)) BoolType e.Pos) true
                        | Part(inner, _) | Constant inner -> exclude inner
                        | _ -> ()

                    exclude e

                    match find v.Id with
                    | Some(Known known) -> set v.Id (Known { known with Moved = known.Moved.Add path })
                    | _ -> ()
                else
                    fail e.Pos $"this is a part of `{v.Name}`, and only a whole variable can be moved. {typeName e.Type} is owned, so it cannot be copied either"
            | _ -> ()
        | _ when isInMixed e -> ()
        | _ ->
            this.Look e
            fail e.Pos $"this would move the value out of its place, but only a local variable can be moved. {typeName e.Type} is owned, so it cannot be copied either"

    /// Values that belong to one expression. If a later one leaves the expression, the earlier ones have no owner.
    member private this.All(values: TypedExpr list) =
        let before = holding.Count

        for value in values do
            this.Value value
            if state.IsSome && isOwned value.Type && not (holdsNothing value) then holding.Push value.Type

        while holding.Count > before do holding.Pop() |> ignore

    /// `visit` follows the value of each branch, and ends the frame of an arm.
    member private this.Branches (e: TypedExpr) (visit: Frame option -> TypedExpr -> unit) =
        match e.Kind with
        | Choose(condition, a, b) ->
            this.Value condition
            let start = state
            refine condition true
            visit None a
            let afterFirst = state
            state <- start
            refine condition false
            visit None b
            joinPaths e.Pos [ afterFirst; state ]
        | Select arms ->
            /// The hidden variables that hold the value for the patterns, if they move it.
            let subjects =
                let rec roots e =
                    match e.Kind with
                    | HoldsVariant(place, _) -> roots place
                    | Compare(_, a, _) -> roots a
                    | ShortCircuit(_, a, b) -> roots a @ roots b
                    | Choose(_, a, b) -> roots a @ roots b
                    | _ -> rootOf e |> Option.map fst |> Option.toList

                arms
                |> List.collect (fun arm -> List.collect roots (Option.toList arm.Test @ List.map snd arm.Bindings @ arm.Apart))
                |> List.distinct
                |> List.filter (fun v -> program.IsHidden v.Id && (find v.Id).IsSome)

            let ends = ResizeArray<State option>()

            for arm in arms do
                if state.IsSome then
                    let pos = arm.Test |> Option.map _.Pos |> Option.defaultValue arm.Body.Pos
                    arm.Test |> Option.iter this.Value
                    let start = state
                    arm.Test |> Option.iter (fun test -> refine test true)

                    withFrame (fun frame ->
                        this.TakeApart arm.Apart

                        for v, value in arm.Bindings do
                            this.Value value
                            this.Declare frame v value.Pos full

                        for v in subjects do
                            match find v.Id |> Option.bind (left v.Type) with
                            | Some t ->
                                fail pos $"the value could hold {typeName t} here, which is owned, and this would lose it. Give it a name in the pattern, and move it"
                                set v.Id Unknown
                            | None -> ()

                        match arm.Guard with
                        | Some guard ->
                            let before = state
                            this.Value guard

                            if state.IsSome && state <> before then
                                fail guard.Pos "a guard cannot move a value, because another arm could still need it"
                                state <- before
                        | None -> ()

                        visit (Some frame) arm.Body)

                    ends.Add state
                    state <- start

                    match arm.Test, arm.Guard with
                    | None, None -> state <- None
                    | Some test, None -> refine test false
                    | _ -> ()

            joinPaths e.Pos (List.ofSeq ends)
        | _ -> failwith "this has no branches"

    member private this.Statement (frame: Frame) statement =
        match statement with
        | Declare(v, start) ->
            this.Value start
            this.Declare frame v start.Pos full
            this.TakeApart(program.TakenApart v.Id)
        | Store(target, value) when isOwned target.Type ->
            this.Value value

            match rootOf target with
            | Some(v, []) when (find v.Id).IsSome || state.IsNone ->
                match find v.Id |> Option.bind (left v.Type) with
                | Some _ -> fail target.Pos $"`{v.Name}` still holds a value, which this would lose. Move it first"
                | None -> ()

                if state.IsSome then set v.Id full
            | _ ->
                this.Look target
                fail target.Pos $"this would lose the value that is stored here, because {typeName target.Type} is owned"
        | Store(target, value) ->
            this.Value value
            this.Look target
        | Evaluate e ->
            this.Value e
            if isOwned e.Type && not (holdsNothing e) then lose e.Pos e.Type
        | Deferred(inner, kind) ->
            let before, outer = state, uses
            uses <- Some Set.empty
            withFrame (fun frame -> this.Statement frame inner)

            let isEmpty (state: State option) id =
                match state |> Option.bind (Map.tryFind id) with
                | Some(Known known) -> known.Moved.Contains []
                | _ -> false

            let used = uses.Value
            let moved = used |> Set.filter (fun id -> isEmpty state id && not (isEmpty before id))

            for KeyValue(id, _) in Option.defaultValue Map.empty before do
                if isEmpty before id && state.IsSome && not (isEmpty state id) && find id <> Some Unknown then
                    match variables () |> List.tryFind (fun (v, _) -> v.Id = id) with
                    | Some(v, _) -> fail (positionOf inner) $"a deferred statement cannot fill {nameOf v}, because nothing could end the new value"
                    | None -> ()

            state <- before
            uses <- outer
            frame.Deferred <- { Uses = used; Moves = moved; When = kind } :: frame.Deferred

    /// `subject` is a hidden variable that a `match` divides. A `match` that moves nothing only looks at the value.
    member private this.Statements (frame: Frame) statements (value: TypedExpr) =
        let rec movesPart (v: Variable) (e: TypedExpr) =
            match e.Kind with
            | Choose(_, a, b) -> movesPart v a || movesPart v b
            | _ -> isOwned e.Type && (match rootOf e with Some(root, _) -> root.Id = v.Id | None -> false)

        /// Whether a part comes from a value to which the hidden variable is a pointer.
        let rec isBehind (v: Variable) (e: TypedExpr) =
            match e.Kind with
            | Follow { Kind = Read pointer } -> pointer.Id = v.Id
            | Part(inner, _) | Contents(inner, _, _) | Constant inner -> isBehind v inner
            | Choose(_, a, b) -> isBehind v a || isBehind v b
            | _ -> false

        match statements, value.Kind with
        | [ Declare(v, { Kind = AddressOf place }) ], Select arms when program.IsHidden v.Id && isOwned place.Type ->
            this.Look place

            match arms |> List.collect _.Bindings |> List.tryFind (fun (_, part) -> isOwned part.Type && isBehind v part) with
            | Some(name, part) ->
                let pos = program.PositionOf name.Id |> Option.defaultValue part.Pos
                fail pos $"`{name.Name}` would move a part of the value, but another name has `&`, and would point to a value that was moved. Use `&` for all owned parts, or for none"
                mixed.Add v.Id |> ignore
                rootOf place |> Option.iter (fun (root, _) -> if (find root.Id).IsSome then set root.Id Unknown)
            | None -> ()
        | [ Declare(v, start) ], Select arms when
            program.IsHidden v.Id && isOwned v.Type && isPlace start
            && not (arms |> List.exists (fun arm -> arm.Bindings |> List.exists (snd >> movesPart v)))
            ->
            this.Look start
        | _ -> for statement in statements do this.Statement frame statement

    /// Follows the value of a function, and calls `finish` for each way in which it can end. That is where control leaves the
    /// function, so nothing is known after it.
    member private this.Ends (e: TypedExpr) (finish: Outcome -> Pos -> unit) : unit =
        /// Leaves the innermost frame first.
        let finishIn (frame: Frame) outcome pos =
            let start, inner = state, frames

            let outcomes =
                match outcome with
                | Either when frame.Deferred |> List.exists (fun d -> d.When <> Always) -> [ Success; Failure ]
                | _ -> [ outcome ]

            for outcome in outcomes do
                state <- start
                exitFrame frame outcome true pos
                frames <- inner.Tail
                finish outcome pos
                frames <- inner

            state <- None

        match e.Kind with
        | Sequence(statements, value) ->
            withFrame (fun frame ->
                this.Statements frame statements value
                this.Ends value (finishIn frame))
        | Choose _ | Select _ ->
            this.Branches e (fun frame branch ->
                match frame with
                | Some frame -> this.Ends branch (finishIn frame)
                | None -> this.Ends branch finish)
        | _ ->
            this.Value e

            if state.IsSome then
                match e.Kind, e.Type with
                | BuildVariant(0, _), _ -> finish Success e.Pos
                | BuildVariant _, Outcome _ -> finish Failure e.Pos
                | _, Outcome _ -> finish Either e.Pos
                | _ -> finish Success e.Pos

                state <- None

    /// Follows an expression whose value is used. An owned value moves out of its place.
    member private this.Value(e: TypedExpr) : unit =
        if state.IsSome then
            match e.Kind with
            | Read _ | Part _ | PackElement _ | Contents _ | Constant _ | Follow _ | Element _ | FromJoin _ | Temporary _ ->
                if isOwned e.Type && isPlace e then this.Move e else this.Look e
            | IntValue _ | FloatValue _ | BoolValue _ | StringValue _ | CharValue _ | CStringValue _ | Utf16StringValue _ | UnitValue
            | FunctionPointer _ | SizeOf _ | AlignmentOf _ -> ()
            | Spread(inner, _) ->
                // There can be any number of copies, also none, so this is like the body of a loop.
                let start = state
                this.Value inner

                join [ start; state ] (fun v ->
                    fail e.Pos $"the expansion moves {nameOf v}, which is from outside the expansion, so the next copy would find it empty")
            | Uninitialized -> if isOwned e.Type then fail e.Pos $"{typeName e.Type} is owned, so it cannot be `uninit`"
            | AddressOf place -> this.Look place
            | HoldsVariant(place, _) | VariantNumber place | HoldsType(place, _) -> this.Look place
            | Length inner | FirstElement inner | BytesOf inner | NegateValue(inner, _) | NotValue inner | BitNotValue inner
            | Convert inner | Fits(inner, _) | CastAddress inner | PointsTo(inner, _) | Wrap inner | CheckedCast(inner, _)
            | SameBits inner | IntoField(inner, _, _)
            | RefersTo(inner, _) | FromDyn inner | BuildDyn(inner, _) | HasTable(inner, _) | FromJoinSlot(inner, _) ->
                this.Value inner
            | IntoJoin inner ->
                this.Value inner
                refuseIn e [ inner ]
            | IntoDyn inner ->
                this.Value inner

                match inner.Type, e.Type with
                | PointerTo(t, _), DynOf(bound, _) when isOwned t ->
                    for id, typeArgs in program.TableFunctions (program.Substitute known t) bound do checkProvided e.Pos id typeArgs
                | _ -> ()
            | Arithmetic(_, a, b, _, _) | Compare(_, a, b) | Offset(a, b) | SliceFrom(a, b) -> this.All [ a; b ]
            | TakeSlice(whole, start, stop, _, _) ->
                this.Look whole
                this.All(Option.toList start @ Option.toList stop)
            | BuildArray values ->
                this.All values
                refuseIn e values
            | BuildVariant(_, parts) ->
                this.All(List.map snd parts)
                refuseIn e (List.map snd parts)
            | Build parts ->
                this.All(List.map snd parts)
                refuseIn e (List.map snd parts)

                match e.Type with
                // The function of a closure uses `Self` too.
                | NamedStruct id when not known.IsEmpty -> program.Closure id.Id |> Option.iter this.Inner
                | _ -> ()
            | CallFunction(id, typeArgs, args) ->
                this.All args

                match typeArgs with
                | first :: _ when program.IsInterfaceFunction id ->
                    if isOwned first then checkProvided e.Pos id typeArgs
                    this.RefuseOwned e.Pos id 1 typeArgs
                | _ -> this.RefuseOwned e.Pos id 0 typeArgs
            | CallValue(callee, args) | CallTable(callee, _, args) | CallPointer(callee, args) -> this.All(callee :: args)
            | CallSlot(_, args) -> this.All args
            | Panic inner | DisplayPanic inner -> this.Value inner
            | ShortCircuit(isAnd, a, b) ->
                this.Value a
                let start = state
                refine a isAnd
                this.Value b
                let after = state
                state <- start
                refine a (not isAnd)
                joinPaths e.Pos [ state; after ]
            | Sequence(statements, value) ->
                withFrame (fun frame ->
                    this.Statements frame statements value
                    this.Value value
                    exitFrame frame Success true value.Pos)
            | Choose _ | Select _ ->
                this.Branches e (fun frame branch ->
                    this.Value branch
                    frame |> Option.iter (fun frame -> exitFrame frame Success true branch.Pos))
            | WhileLoop(id, condition, body) ->
                let isEndless = (condition.Kind = BoolValue true)

                this.Loop e.Pos id (fun () ->
                    this.Value condition
                    let after = if isEndless then None else state
                    this.Value body
                    after)
            | RangeLoop(id, _, start, stop, _, body) ->
                this.All [ start; stop ]

                this.Loop e.Pos id (fun () ->
                    let after = state
                    this.Value body
                    after)
            | ReturnValue value -> this.Ends value (fun outcome _ -> leave 0 0 outcome e.Pos |> ignore)
            | BreakLoop id ->
                let loop = loops |> List.find (fun (l: Loop) -> l.Id = id)
                loop.Breaks <- leave loop.Depth loop.Holding Success e.Pos @ loop.Breaks
            | ContinueLoop id ->
                let loop = loops |> List.find (fun (l: Loop) -> l.Id = id)
                loop.Continues <- leave loop.Depth loop.Holding Success e.Pos @ loop.Continues

            // The code after an expansion can be reached, because the pack can be empty.
            if e.Type = NeverType && not e.Kind.IsSpread then state <- None

    member private _.RefuseOwned pos id start (typeArgs: Type list) =
        let ownedIn t = match t with PackOf types -> List.tryFind isOwned types | _ -> if isOwned t then Some t else None
        let checkedArgs = typeArgs |> List.indexed |> List.filter (fun (i, _) -> i >= start && not (program.AcceptsOwned id i))

        match checkedArgs |> List.tryPick (fun (_, t) -> ownedIn t) with
        | Some t -> fail pos $"`{program.NameOf id}` needs a type that can be copied, but {typeName t} is owned"
        | None -> ()

    /// `step` follows one step, and gives the state in which the loop ends without a `break`.
    member private this.Loop pos id step =
        let loop = { Id = id; Depth = frames.Length; Holding = holding.Count; Breaks = []; Continues = [] }
        let start = state
        loops <- loop :: loops
        let after = step ()
        loops <- loops.Tail
        let next = state :: List.map Some loop.Continues

        join (start :: next) (fun v ->
            fail pos $"the loop moves {nameOf v}, which is from outside the loop, so the next step would find it empty")

        // After a mistake, the variables that it is about are unknown.
        let unknown = state |> Option.map (Map.filter (fun _ content -> content = Unknown)) |> Option.defaultValue Map.empty
        let forget (state: State) = state |> Map.map (fun id content -> if unknown.ContainsKey id then Unknown else content)
        joinPaths pos (Option.map forget after :: List.map (forget >> Some) loop.Breaks)

    /// Follows the function of a closure, on its own.
    member private this.Inner(f: TypedFunction) =
        let outer = state, frames, loops, uses
        let held = holding.ToArray()
        holding.Clear()
        this.Function f
        for t in Array.rev held do holding.Push t
        let a, b, c, d = outer
        state <- a
        frames <- b
        loops <- c
        uses <- d

    member this.Function(f: TypedFunction) =
        state <- Some Map.empty
        frames <- []
        loops <- []
        uses <- None

        match f.Body with
        | Some body ->
            withFrame (fun frame ->
                for p in f.Parameters do this.Declare frame p f.Pos full
                this.Ends body (fun outcome pos -> exitFrame frame outcome true pos))
        | None -> ()

    member this.Global(g: TypedGlobal) =
        state <- Some Map.empty
        this.Value g.Start

/// Checks all functions and global variables of a program.
let check (program: Program) (functions: TypedFunction list) (globals: TypedGlobal list) (report: Pos -> string -> unit) =
    /// The first mistake in a function that an interface provides, for an owned type.
    let mistakes = Dictionary<int * Type list, string option>()

    let rec checkProvided report known pos id typeArgs =
        match program.Provided id (typeArgs |> List.map (program.Substitute known)) with
        | None -> ()
        | Some(typeArgs, f) ->
            let key = id, typeArgs

            if not (mistakes.ContainsKey key) then
                // It can call itself.
                mistakes[key] <- None

                // The functions with `maybe_owned` are part of the language, and take care of their values themselves.
                let known =
                    List.zip f.TypeParameters typeArgs
                    |> List.indexed
                    |> List.filter (fun (i, _) -> not (program.AcceptsOwned f.Id i))
                    |> List.map snd
                    |> Map.ofList

                let remember _ message = if mistakes[key].IsNone then mistakes[key] <- Some message
                Pass(program, known, remember, checkProvided remember known).Function f

            match mistakes[key] with
            | Some message ->
                let t = typeName typeArgs.Head
                report pos $"the interface provides `{program.NameOf id}` only for types that can be copied, but {t} is owned, so its implementation needs its own `{program.NameOf id}`. In the provided one, {message}"
            | None -> ()

    for f in functions do Pass(program, Map.empty, report, checkProvided report Map.empty).Function f
    for g in globals do Pass(program, Map.empty, report, checkProvided report Map.empty).Global g
