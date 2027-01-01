/// What the names in a program refer to, for editors. `Modules` and `Checker` fill it in while they look names up.
module CatLang.Symbols

open System
open System.Collections.Generic
open CatLang.Syntax

type SymbolKind =
    | ModuleSymbol
    | StructSymbol
    | EnumSymbol
    | InterfaceSymbol
    | AliasSymbol
    | TypeParameterSymbol
    | MemberTypeSymbol
    | FunctionSymbol
    | MethodSymbol
    | ParameterSymbol
    | VariableSymbol
    | FieldSymbol
    | VariantSymbol

type Symbol =
    { Kind: SymbolKind
      /// As the program writes it, without its module.
      Name: string
      /// Where it is declared.
      Pos: Pos
      CanChange: bool
      IsGlobal: bool
      /// `global thread var`
      IsThread: bool
      /// The type of a variable, a parameter, or a field, and the result of a function. For a variant it is the enum, and
      /// for a module its path. It is empty if it is not known. The names in it can contain their modules.
      Type: Lazy<string> }

let symbol kind (name: Name) : Symbol =
    { Kind = kind; Name = name.Text; Pos = name.Pos; CanChange = false; IsGlobal = false; IsThread = false; Type = lazy "" }

/// The position of something that no source text declares.
let nowhere: Pos = Int32.MinValue

/// What the compiler itself provides, with its signature and a description.
let builtIns =
    dict
        [ "panic", (FunctionSymbol, "fn panic(message: dyn const Display) -> Never", "Stops the program with a message.")
          "assert", (FunctionSymbol, "fn assert(condition: bool, message: dyn const Display)", "Stops the program if the condition is false.")
          "debug_assert", (FunctionSymbol, "fn debug_assert(condition: bool, message: dyn const Display)", "Stops the program if the condition is false, but only in a debug build.")
          "size_of", (FunctionSymbol, "fn size_of<T>() -> usize", "The size of a `T` in bytes.")
          "align_of", (FunctionSymbol, "fn align_of<T>() -> usize", "The alignment of a `T` in bytes.")
          "slice_from", (FunctionSymbol, "fn slice_from(p: *T, count: usize) -> []T", "A slice of `count` elements that starts at `p`. This is not checked.")
          "replace", (FunctionSymbol, "fn replace<T>(place: *T, value: T) -> T", "Stores a value behind a pointer, and gives the old one.")
          "forget", (FunctionSymbol, "fn forget<T>(value: T)", "Ends an owned value without running any code.")
          "len", (MethodSymbol, "fn len(self) -> usize", "The number of elements.")
          "ptr", (MethodSymbol, "fn ptr(self) -> *T", "A pointer to the first element.")
          "bytes", (MethodSymbol, "fn bytes(self) -> []const u8", "The bytes of the string in UTF-8.")
          "offset", (MethodSymbol, "fn offset(self, count) -> *T", "The address `count` elements further, for any integer. This is not checked.")
          "address", (MethodSymbol, "fn address(self) -> usize", "The address as a number.")
          "wrap", (FunctionSymbol, "fn wrap(x) -> Self", "Converts any integer, and keeps only the low bits.")
          "MAX", (VariableSymbol, "MAX", "The largest finite value.")
          "MIN", (VariableSymbol, "MIN", "The smallest finite value.")
          "PI", (VariableSymbol, "PI", "Half a turn in radians.")
          "TAU", (VariableSymbol, "TAU", "A whole turn in radians.")
          "INFINITY", (VariableSymbol, "INFINITY", "Larger than every other value.") ]

let builtIn name : Symbol =
    let kind, _, _ = builtIns[name]
    { symbol kind { Text = name; Pos = nowhere } with IsGlobal = true }

// --- Completion ---

/// To find out what fits at the cursor, the language server puts this name there. Only then does a program contain it.
let cursorName = "cat_cursor"

/// What follows a name when it is used.
type Shape =
    | Plain
    | Parentheses of hasArguments: bool
    | Braces

/// A name that fits at the cursor.
type Offer =
    { Symbol: Symbol
      Shape: Shape
      /// How many other functions have the same name.
      Others: int
      /// Whether it has the type that the code around the cursor needs.
      Fits: bool
      /// The module to import, and the name in it unless it is the module itself.
      Import: (string * string option) option }

let offer symbol shape : Offer = { Symbol = symbol; Shape = shape; Others = 0; Fits = false; Import = None }

/// What a name at the cursor stands for.
type Place =
    /// Something that the program declares, or a mistake.
    | NoName
    | TypeName
    | Expression
    /// Only the offers, as after a dot.
    | MemberName
    /// The same in an import, where no name is used yet.
    | ImportedName

/// What an implementation of an interface adds to a use of one of its functions: where the functions are declared that can run
/// there. It is `None` if the type is only known when the program runs, or if it is a type parameter.
type Reach = Pos list option

/// A use of a function whose name is not written there, such as the one of `a == b`.
type HiddenUse =
    { /// Where an expression starts.
      Pos: Pos
      /// The use belongs to what is written before the expression, such as an operator.
      IsBefore: bool
      Symbol: Symbol
      Reach: Reach }

/// `goesOn` tells whether the checker looks at the rest of a program after a mistake in its declarations, so that an editor
/// still knows its symbols. The mistakes that it reports stay the same.
type Recorder(goesOn: bool, hasCursor: bool) =
    let uses = Dictionary<Pos, Symbol>()
    /// Uses of names that a module declares, by their unique names.
    let globalUses = Dictionary<Pos, string>()
    let globals = Dictionary<string, Symbol>()
    let modules = Dictionary<string, Symbol>()
    /// An expression such as `terminal.clear` starts at the module, and becomes the name of the function.
    let moved = Dictionary<Pos, Pos>()
    /// What follows the name of a declaration, and how many functions share it.
    let shapes = Dictionary<string, Shape * int>()
    let candidates = Dictionary<Pos, Symbol list>()
    let offers = ResizeArray<unit -> Offer list>()
    /// The fields in short forms such as `Cat { name }`, where the name is also the one of a variable.
    let fields = Dictionary<Pos, Symbol>()
    let imports = Dictionary<Pos, string * bool>()
    let move pos = match moved.TryGetValue pos with | true, other -> other | _ -> pos

    member _.GoesOn = goesOn

    /// The name at a position refers to a symbol. What is found later replaces what was found before.
    member _.Use pos (symbol: Symbol) =
        let pos = move pos
        if symbol.Kind = FieldSymbol then fields[pos] <- symbol
        uses[pos] <- symbol

    /// Where the name of an expression is that starts at a position.
    member _.Moved pos = move pos

    member _.TryFind pos = match uses.TryGetValue pos with | true, symbol -> Some symbol | _ -> None

    /// Declares a name of a module, or completes what is known about it.
    member _.Declare unique (symbol: Symbol) = globals[unique] <- symbol
    member _.Global unique = match globals.TryGetValue unique with | true, symbol -> Some symbol | _ -> None
    member _.UseGlobal pos unique = globalUses[pos] <- unique
    /// The unique name that a name at a position stands for, if a module declares it.
    member _.GlobalAt pos = match globalUses.TryGetValue pos with | true, unique -> Some unique | _ -> None

    member _.DeclareModule path (symbol: Symbol) = modules[path] <- { symbol with Type = lazy path }

    member _.UseModule pos path =
        match modules.TryGetValue path with
        | true, symbol -> uses[pos] <- symbol
        | _ -> ()

    member _.Module path = match modules.TryGetValue path with | true, symbol -> Some symbol | _ -> None

    /// Another function with the same name can have parameters as well.
    member _.AddShape unique shape =
        shapes[unique] <-
            match shapes.TryGetValue unique, shape with
            | (true, (Parentheses a, count)), Parentheses b -> Parentheses(a || b), count + 1
            | _ -> shape, 1

    /// The functions that the name of a call can mean.
    member _.Candidates pos = match candidates.TryGetValue pos with | true, found -> found | _ -> []
    member _.UseCandidates pos (found: Symbol list) = candidates[move pos] <- List.distinctBy _.Pos found

    // --- References ---

    /// Whether to find everything below as well, which only the search for references needs.
    member val FindsUses = false with get, set

    /// An import of a name means every function with this name.
    member _.Import pos unique isExported = imports[pos] <- (unique, isExported)
    /// The unique name of each imported name, and whether the import is exported again.
    member _.Imports = imports
    /// The declarations of the functions with a unique name.
    member val Overloads = Dictionary<string, Pos list>()
    /// A function or a member type of an implementation, and the one of the interface.
    member val Families = ResizeArray<Pos * Pos>()
    /// What the calls of functions of interfaces can run.
    member val Reaches = Dictionary<Pos, Reach>()
    member val HiddenUses = ResizeArray<HiddenUse>()

    /// The fields at the places where the name also means a variable.
    member _.ShortForms = [ for entry in fields do if uses[entry.Key].Kind <> FieldSymbol then entry.Key, entry.Value ]

    // --- The cursor ---

    member _.HasCursor = hasCursor
    member _.IsCursor(name: string) = hasCursor && name = cursorName
    /// The start of the line with the cursor, and the cursor.
    member val CursorLine: Pos * Pos = (0, -1) with get, set
    member val Place = NoName with get, set
    /// Whether a declaration, by its unique name, has the type that the cursor needs.
    member val Fits: string -> bool = (fun _ -> false) with get, set

    /// Whether the cursor needs a function itself, instead of a call of one.
    member val TakesFunction = false with get, set

    /// Offers names, once the whole program is known.
    member _.Offer(find: unit -> Offer list) = offers.Add find

    member this.OfferOf(unique, import) : Offer option =
        this.Global unique
        |> Option.map (fun symbol ->
            let shape, count = match shapes.TryGetValue unique with | true, found -> found | _ -> Plain, 1
            let shape = match shape with Parentheses _ when this.TakesFunction -> Plain | shape -> shape
            { offer symbol shape with Others = count - 1; Fits = this.Fits unique; Import = import })

    member _.Offers() : Offer list =
        let all =
            // The checker comes last and knows most, and what is local hides what is not.
            [ for find in Seq.rev offers do
                  // After a mistake, something that this needs can be missing.
                  yield! (try find () with _ -> []) ]
            |> List.distinctBy (fun o -> o.Symbol.Name, o.Import)

        let usable = all |> List.filter _.Import.IsNone |> List.map _.Symbol.Name |> set
        all |> List.filter (fun o -> o.Import.IsNone || not (usable.Contains o.Symbol.Name))

    /// The name of the expression that starts at `start` is at `pos`.
    member _.Move start pos = if start <> pos then moved[start] <- pos

    /// Every use and declaration, by its position.
    member _.All() : Dictionary<Pos, Symbol> =
        let all = Dictionary<Pos, Symbol>()

        for symbol in globals.Values do all[symbol.Pos] <- symbol

        for entry in globalUses do
            match globals.TryGetValue entry.Value with
            | true, symbol -> all[entry.Key] <- symbol
            | _ -> ()

        for entry in uses do all[entry.Key] <- entry.Value
        all
