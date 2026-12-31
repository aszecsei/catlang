/// Whether every thread can start with a copy of the same value, which the starting value of a `global thread var` must allow.
module CatLang.ThreadCopies

open System.Collections.Generic
open CatLang.Typed
open CatLang.Evaluate

/// How a program reaches a value from the variable, for a message.
type private Path =
    { Text: string
      /// Whether `.name` or `[0]` can follow the text without parentheses.
      IsClosed: bool
      /// The closures that captured the value.
      Around: string }

/// A longer way than this does not help anybody.
let private longest = 100

let private after (path: Path) suffix =
    if path.Text.EndsWith "..." then path
    elif path.Text.Length > longest then { path with Text = path.Text + "..."; IsClosed = true }
    else
        let text = if path.IsClosed then path.Text else $"({path.Text})"
        { path with Text = text + suffix; IsClosed = true }

/// `.` works through a pointer, so it needs no `*`.
let private field (path: Path) name =
    if path.Text.StartsWith '*' && not path.IsClosed then { path with Text = $"{path.Text.Substring 1}.{name}"; IsClosed = true }
    else after path $".{name}"

/// Says why the threads cannot start with copies of a value: it contains an owned value, or it refers to memory that they
/// would all change. Memory that belongs to a `global var` is meant to be shared.
let mistakeIn (program: TypedProgram) (g: TypedGlobal) (start: Cell) : string option =
    let layouts = program.Layouts

    let variants t =
        match t with
        | NamedEnum id -> layouts.Enum id |> List.map (fun v -> v.Name, v.Fields)
        | JoinOf types -> types |> List.map (fun t -> typeName t, [ ({ Name = "0"; Type = t }: FieldLayout) ])
        | _ -> []

    /// Whether a type fits the test, or one of the types that its values contain. This does not look behind pointers.
    let contains (test: Type -> bool option) =
        let known = Dictionary<Type, bool>()

        let rec search t =
            let t = withoutConst t

            match known.TryGetValue t with
            | true, result -> result
            | _ ->
                let result =
                    match test t, t with
                    | Some result, _ -> result
                    | None, ArrayOf(t, length) -> length > 0 && search t
                    | None, TupleOf types -> List.exists search types
                    | None, NamedStruct id -> layouts.Struct id |> List.exists (fun f -> search f.Type)
                    | None, _ -> variants t |> List.exists (snd >> List.exists (fun f -> search f.Type))

                known[t] <- result
                result

        search

    /// Whether there is something in the memory of a type that could change. An empty struct has nothing.
    let hasContents =
        contains (function
            | UnitType | NeverType -> Some false
            | ArrayOf _ | TupleOf _ -> None
            | NamedStruct id -> if layouts.IsBits id.Id then Some true else None
            | NamedEnum _ | JoinOf _ as t -> if (variants t).Length > 1 then Some true else None
            | _ -> Some true)

    /// Whether a value could be a mistake or lead to one. A large array of numbers does not have to be searched.
    let isInteresting =
        contains (function
            | PointerTo _ | SliceOf _ | DynOf _ -> Some true
            | NamedStruct id when layouts.Owned.Contains id.Id -> Some true
            | NamedStruct id when layouts.IsBits id.Id -> Some false
            | _ -> None)

    let isShared (cell: Cell) = isNull cell.Owner
    // The values that are still to be searched. The way to a value can be long, and even lead back to it.
    let waiting = Queue<Type * Cell * Path * bool>()
    let found = HashSet<Cell>(HashIdentity.Reference)
    let mutable result = None

    /// `isOwn` is false behind a pointer, because a pointer does not own anything.
    let search t cell path isOwn = if isInteresting t then waiting.Enqueue(t, cell, path, isOwn)

    /// Memory that no variable owns, which the value refers to.
    let follow t (cell: Cell) path = if isShared cell && found.Add cell then search t cell path false

    let sameMemory (path: Path) =
        let isLiteral =
            match g.Start.Kind with
            | TakeSlice({ Kind = BuildArray _ | Temporary { Kind = BuildArray _ } }, None, None, _, _) -> true
            | _ -> false

        match start.Value, withoutConst g.Variable.Type with
        | SliceResult(_, _, length), SliceOf(t, false) when isLiteral ->
            $"all threads would change the same array through `{path.Text}`. Write `{typeName (ArrayOf(t, length))}` to give each thread its own"
        | _ -> $"all threads would change the same memory through `{path.Text}`{path.Around}. Refer to a `global var` if this is intended"

    search g.Variable.Type start { Text = g.Variable.Name; IsClosed = true; Around = "" } true

    while result.IsNone && waiting.Count > 0 do
        let t, cell, path, isOwn = waiting.Dequeue()
        let t = withoutConst t

        match cell.Value, t with
        | Parts _, NamedStruct id when isOwn && layouts.Owned.Contains id.Id ->
            result <- Some $"every thread would own the same `{typeName t}`. Start without one, as with `?{typeName t} = .None`, and assign it later"
        | Parts cells, ArrayOf(t, _) -> cells |> Array.iteri (fun i cell -> search t cell (after path $"[{i}]") isOwn)
        | Parts cells, TupleOf types -> types |> List.iteri (fun i t -> search t cells[i] (field path (string i)) isOwn)
        | Parts cells, NamedStruct id ->
            layouts.Struct id
            |> List.iteri (fun i f ->
                let path =
                    if id.Name = closureName then { Text = f.Name; IsClosed = true; Around = $" in the closure `{path.Text}`{path.Around}" }
                    else field path f.Name

                search f.Type cells[i] path isOwn)
        | VariantResult(i, cells), (NamedEnum _ | JoinOf _) ->
            let name, fields = List.item i (variants t)

            fields
            |> List.iteri (fun i f ->
                let path =
                    match t with
                    | Optional _ -> after path "!"
                    | Outcome _ when name = "Ok" -> after path "!"
                    | JoinOf _ -> { path with Text = $"{path.Text} as {name}"; IsClosed = false }
                    | _ -> field path $"{name}.{f.Name}"

                search f.Type cells[i] path isOwn)
        | PointerResult cell, PointerTo(t, isConst) ->
            if not isConst && isShared cell && hasContents t then result <- Some(sameMemory path)
            elif path.Text.EndsWith "..." then follow t cell path
            else follow t cell { path with Text = $"*{path.Text}"; IsClosed = false }
        | SliceResult(cells, start, length), SliceOf(t, isConst) ->
            if not isConst && length > 0 && isShared cells[start] && hasContents t then result <- Some(sameMemory path)
            elif isInteresting t then
                for i in 0 .. length - 1 do follow t cells[start + i] (after path $"[{i}]")
        | DynResult(cell, table), DynOf(_, isConst) ->
            let content = fst program.Tables[table]
            if not isConst && isShared cell && hasContents content then result <- Some(sameMemory path)
            else follow content cell path
        // Numbers, text, functions, and what is still `uninit`.
        | _ -> ()

    result
