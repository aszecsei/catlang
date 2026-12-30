/// Finds the types that type parameters stand for. The checker says what must be true, and the solver works on these
/// conditions until nothing new follows, so the checker does not need to know in which order something can be found.
module CatLang.Solver

open System.Collections.Generic
open CatLang.Typed

/// Whether a type parameter can be found from a type, which is not the case if only a member type mentions it. A tuple does
/// not decide a pack.
let rec isVisible id t =
    let inside = List.exists (isVisible id)

    match t with
    | Parameter(other, _) -> other = id
    | TupleOf types -> types |> List.map elementOf |> inside
    | JoinOf types | PackOf types -> inside types
    | ExpansionOf(t, pack) -> wholePack pack = id || isVisible id t
    | PointerTo(t, _) | SliceOf(t, _) | ArrayOf(t, _) | Const t -> isVisible id t
    | NamedStruct id | NamedEnum id -> inside id.Args
    | DynOf(bound, _) -> inside (typesIn bound)
    | CFunction(parameters, result) -> inside parameters || isVisible id result
    | _ -> false

/// Whether a type contains one of these type parameters. A pack that is not known yet is one of them, with its id as a whole.
let mentions (ids: Set<int>) t =
    t |> containsType (function
        | Parameter(id, _) -> ids.Contains id
        | ExpansionOf(_, pack) -> ids.Contains(wholePack pack)
        | _ -> false)

/// The arguments of an interface that a type implements, and its member types.
type Implemented = { Args: Type list; Member: string -> Type list -> Type option }

/// What the solver needs to know about the program.
type Facts =
    { Substitute: Map<int, Type> -> Type -> Type
      SubstituteBound: Map<int, Type> -> Bound -> Bound
      /// What a type parameter requires, with everything that these interfaces require themselves.
      RequiredOf: Type -> Bound list
      /// The same without what the interfaces require.
      StatedFor: Type -> Bound list
      Meets: Bound -> Type -> bool
      /// The parameters and the result of a function or a closure.
      SignatureOf: Type -> (Type list * Type) option
      /// The one implementation of an interface with these arguments, if there is one.
      ImplementationOf: TypeId -> Type -> Implemented option
      /// The one implementation of an interface with any arguments, if there is one.
      OnlyImplementation: int -> Type -> Implemented option
      CommonType: Type -> Type -> Type option
      /// Gives these types to a pack and to all packs that belong together with it. Only the number of the types matters, and
      /// whether the last one is an expansion. The first argument says which packs are needed, by their ids. The results are the
      /// packs, and the new type parameters in them.
      Elements: (int -> bool) -> int -> Type list -> Map<int, Type> * int list }

/// Something that must be true. The first type is the pattern, which contains the type parameters to find. The type
/// parameters in the second one belong to the code that is checked.
type Condition =
    /// Both are the same type.
    | Same of pattern: Type * Type
    /// A value of the second type converts to the pattern. Several values for one type parameter decide their common type, and
    /// `Never` decides a type parameter only if nothing else does.
    | Converts of pattern: Type * Type
    /// The context has the second type where the pattern is needed. `Never` decides nothing.
    | Expected of pattern: Type * Type
    /// The pattern is a type parameter that stands for the type of this function, whatever was found for it before.
    | Chosen of pattern: Type * Type
    /// Nothing else follows for the type parameters that only a `Never` was given to, so they are `Never`.
    | NeverRemains

    member this.Types =
        match this with
        | Same(p, t) | Converts(p, t) | Expected(p, t) | Chosen(p, t) -> Some(p, t)
        | NeverRemains -> None

/// What a solver knew at some point.
type State = private { Wanted: Set<int>; Packs: Map<int, Type>; Found: (int * Type) list; Owners: Map<int, Type>; Groups: int; Families: int }

/// `wanted` are the type parameters to find, `outer` are others that the patterns or the requirements can contain, with their
/// meaning, and `stated` are the ones that the program writes itself.
///
/// The conditions come in groups. What an earlier group decides counts more than what a later one says, because the
/// arguments of a call come before its context, and literals come after that. In a group, the order does not matter.
///
/// Once the number of elements of a pack is known, the pack becomes a list of new type parameters, which are wanted too.
type Solver(facts: Facts, outer: Map<int, Type>, firstWanted: Set<int>, stated: (int * Type) list) =
    let mutable wanted = firstWanted
    /// The packs with a known number of elements, and the type parameters for these.
    let mutable packs = Map.empty<int, Type>
    let found = Dictionary<int, Type>()
    let groups = List<Condition list>()
    /// Type parameters for which a value has the type `Never`.
    let never = HashSet<int>()
    let state () =
        let types = found |> Seq.map (fun entry -> entry.Key, entry.Value) |> Map.ofSeq
        if packs.IsEmpty then types else types |> Map.map (fun _ t -> if t.IsPackOf then facts.Substitute types t else t)

    let restart () =
        found.Clear()
        for id, t in stated do found[id] <- t
        for KeyValue(id, t) in packs do found[id] <- t

    do restart ()

    /// The meaning of the type parameters with which member types were replaced.
    let mutable owners = state ()
    let missing () = wanted |> Set.filter (found.ContainsKey >> not)
    let isComplete () = wanted |> Set.forall found.ContainsKey

    let isUnknownPack pack = wanted.Contains(wholePack pack) && not (found.ContainsKey(wholePack pack))

    /// Writes the packs with a known number of elements as their elements.
    let openPacks t =
        if packs.IsEmpty || not (t |> containsType (function ExpansionOf(_, pack) -> packs.ContainsKey(wholePack pack) | _ -> false)) then t
        else facts.Substitute packs t

    /// Decides that a pack has as many elements as `types`.
    let decide pack types =
        if isUnknownPack pack then
            let all, ids = facts.Elements wanted.Contains pack types
            wanted <- Set.union wanted (set ids)

            for KeyValue(id, t) in all do
                packs <- packs.Add(id, t)
                found[id] <- t

    /// Replaces the member types in a type whose owner is among `types`. Their type arguments stay open, so that they can still
    /// be found.
    let rec expand (types: Map<int, Type>) t : Type =
        let t = openPacks t

        let decides id =
            t |> containsType (function MemberOf(owner, i, _, _) -> owner :: i.Args |> List.exists (isVisible id) | _ -> false)

        let owners, others = if mentionsMemberType t then types |> Map.partition (fun id _ -> decides id) else Map.empty, types
        // The meaning can contain member types of other owners.
        if owners.IsEmpty then t else expand others (facts.Substitute owners t)

    /// Compares a pattern with a type. `whenNever` gets the type parameters for which the type is `Never`.
    let rec learn whenNever pattern actual =
        let inside = learn whenNever

        match pattern, actual with
        | Parameter(id, _), _ when wanted.Contains id ->
            if actual = NeverType then whenNever id
            elif not (found.ContainsKey id) then found[id] <- withoutConst actual
        | Const p, a -> inside p (withoutConst a)
        | PointerTo(p, _), PointerTo(a, _)
        | SliceOf(p, _), SliceOf(a, _)
        // An array literal can become a slice.
        | SliceOf(p, _), ArrayOf(a, _)
        | ArrayOf(p, _), ArrayOf(a, _) -> inside p a
        // It could mean several elements, or one that is a tuple, so it never decides a pack.
        | TupleOf ps, _ when (match List.last ps with ExpansionOf(_, pack) -> isUnknownPack pack | _ -> false) -> ()
        | TupleOf ps, TupleOf types when ps.Length = types.Length -> List.iter2 inside ps types
        | ExpansionOf(p, _), ExpansionOf(t, _) -> inside p t
        | PackOf ps, PackOf types ->
            match List.tryLast ps with
            | Some(ExpansionOf(_, pack)) when types.Length >= ps.Length - 1 && not (hasExpansion (List.take (ps.Length - 1) types)) ->
                decide pack (List.skip (ps.Length - 1) types)
            | _ -> ()

            match openPacks pattern with
            | PackOf ps when ps.Length = types.Length -> List.iter2 inside ps types
            | _ -> ()
        | CFunction(ps, p), CFunction(types, t) when ps.Length = types.Length -> List.iter2 inside (p :: ps) (t :: types)
        // A function or a closure in a variable.
        | CFunction(ps, p), NamedStruct _ ->
            match facts.SignatureOf actual with
            | Some(types, t) when ps.Length = types.Length -> List.iter2 inside (p :: ps) (t :: types)
            | _ -> ()
        | NamedStruct p, NamedStruct a
        | NamedEnum p, NamedEnum a when p.Id = a.Id -> List.iter2 inside p.Args a.Args
        | DynOf(p, _), DynOf(a, _) when p.Interface.Id = a.Interface.Id ->
            List.iter2 inside p.Interface.Args a.Interface.Args
            learnMembers inside p (fun name own -> a.Members |> List.tryFind (fun (m, _) -> m = (name, own)) |> Option.map snd)
        // The type parameters that decide the first type are known, so only the arguments can be open.
        | MemberOf(p, id, name, ps), MemberOf(a, other, otherName, args)
            when p = a && id = other && name = otherName && not (mentions wanted p || List.exists (mentions wanted) id.Args) ->
            List.iter2 inside ps args
        // A pointer can become a `dyn` value, and so can another value if it is an argument.
        | DynOf(p, _), PointerTo(t, _)
        | DynOf(p, _), t -> learnFromImplementation p t
        | Optional p, a
        | Outcome(p, _), a -> inside p a
        | _ -> ()

    /// Learns from the member types that a requirement states. The type arguments of a member type have to be known first.
    and learnMembers inside (pattern: Bound) (memberOf: string -> Type list -> Type option) =
        for (name, own), p in pattern.Members do
            if not (own |> List.exists (mentions (missing ()))) then
                memberOf name (own |> List.map (facts.Substitute(state ()))) |> Option.iter (inside p)

    /// Learns from the arguments and the member types of an interface that a type implements.
    and learnFromImplementation (pattern: Bound) t =
        let missing = missing ()
        let isOpen types = types |> List.exists (mentions missing)

        if not missing.IsEmpty && t <> NeverType && isOpen (typesIn pattern) then
            let chosen =
                if isOpen pattern.Interface.Args then None
                else facts.ImplementationOf { pattern.Interface with Args = pattern.Interface.Args |> List.map (facts.Substitute(state ())) } t

            match chosen with
            | Some m -> learnMembers (learn ignore) pattern m.Member
            | None ->

            match facts.OnlyImplementation pattern.Interface.Id t with
            | Some m ->
                List.iter2 (learn ignore) pattern.Interface.Args m.Args
                learnMembers (learn ignore) pattern m.Member
            | None -> ()

    /// Learns from what the type parameters that are known require of the others, as in `<T, I: Iterator<Item = T>>`.
    let learnFromRequirements () =
        let missing = missing ()

        // A type that contains a type parameter to find says nothing about it yet.
        let known =
            [ for KeyValue(id, t) in outer do
                  if not (found.ContainsKey id || mentions missing t) then id, facts.Substitute (state ()) t ]

        let decided = [ for id in wanted do if found.ContainsKey id then id, found[id] ]

        for id, t in decided @ known do
            for bound in facts.RequiredOf(Parameter(id, "")) do
                // A member type decides nothing before the type that it belongs to is known.
                let known = if typesIn bound |> List.exists mentionsMemberType then Map.fold (fun all id t -> Map.add id t all) outer (state ()) else outer
                learnFromImplementation (facts.SubstituteBound known bound) t

    let whenNever condition : int -> unit =
        match condition with
        | Same _ -> fun id -> found.TryAdd(id, NeverType) |> ignore
        | Converts _ -> fun id -> never.Add id |> ignore
        | _ -> ignore

    let learnGroup (group: Condition list) =
        // What a member type means can be known already, but a type parameter can also appear next to it.
        for condition in group do
            match condition with
            | Same(p, t) | Converts(p, t) | Expected(p, t) when mentionsMemberType p -> learn (whenNever condition) p t
            | _ -> ()

        let whole = List<int * Type>()

        for condition in group do
            match condition with
            | Converts(p, t) ->
                match expand owners p with
                | Parameter(id, _) when wanted.Contains id -> whole.Add(id, t)
                | p -> learn (whenNever condition) p t
            | Same(p, t) | Expected(p, t) -> learn (whenNever condition) (expand owners p) t
            | Chosen(p, t) ->
                match expand owners p with
                | Parameter(id, _) when wanted.Contains id -> found[id] <- t
                | _ -> ()
            | NeverRemains -> for id in never do found.TryAdd(id, NeverType) |> ignore

        // If a parameter is only a type parameter, its argument can convert, so the type parameter becomes the common type of
        // all such arguments. Anything else that decides it does not leave this choice.
        let settled = Set.ofSeq found.Keys

        for id, t in whole do
            if not (settled.Contains id) then
                match found.TryGetValue id with
                | true, other -> found[id] <- facts.CommonType other t |> Option.defaultValue other
                | _ when t = NeverType -> never.Add id |> ignore
                | _ -> found[id] <- withoutConst t

    /// Repeats the first groups and the requirements until nothing new follows.
    let repeat count =
        let mutable before = -1

        while found.Count > before && not (isComplete ()) do
            before <- found.Count

            for i in 0 .. count - 1 do
                for condition in groups[i] do
                    match condition.Types with
                    | Some(p, t) ->
                        let p = expand (state ()) p
                        if not (isComplete ()) && mentions (missing ()) p then learn (whenNever condition) p t
                    | None -> ()

            learnFromRequirements ()

    /// The patterns with a member type.
    let families = List<Type>()

    /// Whether a member type has another meaning now, because its owner is known.
    let hasChanged () =
        families.Count > 0
        && (let types = state ()
            families |> Seq.exists (fun t -> expand types t <> expand owners t))

    let learnAll () =
        // Two type parameters could depend on each other so that this never ends.
        let mutable left = 10 + 2 * wanted.Count

        // An earlier condition can have decided something else than it does with this meaning, so all of them start again.
        while left > 0 && hasChanged () do
            left <- left - 1
            owners <- state ()
            restart ()

            for i in 0 .. groups.Count - 1 do
                learnGroup groups[i]
                repeat (i + 1)

    /// Adds a group of conditions, and finds what follows from them alone. `Solve` finds the rest.
    member _.Add(group: Condition list) =
        groups.Add group

        for condition in group do
            match condition.Types with
            | Some(p, _) when mentionsMemberType p -> families.Add p
            | _ -> ()

        learnGroup group

    /// Works on all conditions and requirements until nothing new follows.
    member _.Solve() =
        repeat groups.Count
        learnAll ()

    member this.Learn(group: Condition list) =
        this.Add group
        this.Solve()

    /// Says that a member type of this pattern matters, although no condition contains the pattern yet.
    member _.Watch pattern = if mentionsMemberType pattern then families.Add pattern

    /// Takes back which function a type parameter stands for, because the function is checked again.
    member _.Forget pattern =
        for i in 0 .. groups.Count - 1 do
            groups[i] <- groups[i] |> List.filter (function Chosen(p, _) -> p <> pattern | _ -> true)

        match expand owners pattern with
        | Parameter(id, _) when wanted.Contains id -> found.Remove id |> ignore
        | _ -> ()

    /// The types that were found so far.
    member _.Found = if packs.IsEmpty then state () else state () |> Map.filter (fun _ t -> not (t.IsPackOf && mentions (missing ()) t))
    member _.IsComplete = isComplete ()
    /// The type parameters that are not known yet.
    member _.Missing = missing ()
    /// Whether a type contains a type parameter that is not known yet.
    member _.IsOpen t = not (isComplete ()) && mentions (missing ()) t
    /// Whether a value for this type parameter was a `Never`, and nothing else has decided it yet.
    member _.IsNeverSoFar id = never.Contains id && not (found.ContainsKey id)
    /// A type with everything that is known now.
    member _.Now t = facts.Substitute (state ()) (openPacks t)
    /// The meanings of `outer` and of what was found.
    member _.All =
        let found = state ()
        Map.fold (fun all id t -> Map.add id t all) (outer |> Map.map (fun _ t -> facts.Substitute found t)) found

    /// The requirements that the types do not meet. One that contains a type parameter that is not known waits, so there
    /// is nothing to say about it. What an interface requires itself was checked where the type implements it.
    member _.Unmet : (int * Bound * Type) seq =
        let types = state ()
        let missing = missing ()

        seq {
            for id in wanted do
                match types.TryFind id with
                | None -> ()
                | Some t ->
                    for bound in facts.StatedFor(Parameter(id, "")) do
                        let bound = bound |> facts.SubstituteBound outer

                        if missing.IsEmpty || not (typesIn bound |> List.exists (mentions missing)) then
                            let bound = facts.SubstituteBound types bound
                            if not (facts.Meets bound t) then id, bound, t
        }

    member _.Save() : State = { Wanted = wanted; Packs = packs; Found = [ for entry in found -> entry.Key, entry.Value ]; Owners = owners; Groups = groups.Count; Families = families.Count }

    /// Goes back to an earlier state, to try something else.
    member _.Restore(state: State) =
        wanted <- state.Wanted
        packs <- state.Packs
        found.Clear()
        for id, t in state.Found do found[id] <- t
        owners <- state.Owners
        groups.RemoveRange(state.Groups, groups.Count - state.Groups)
        families.RemoveRange(state.Families, families.Count - state.Families)
