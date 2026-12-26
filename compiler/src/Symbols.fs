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
      /// The type of a variable, a parameter, or a field, and the result of a function. For a variant it is the enum, and
      /// for a module its path. It is empty if it is not known. The names in it can contain their modules.
      Type: Lazy<string> }

let symbol kind (name: Name) : Symbol =
    { Kind = kind; Name = name.Text; Pos = name.Pos; CanChange = false; IsGlobal = false; Type = lazy "" }

/// `goesOn` tells whether the checker looks at the rest of a program after a mistake in its declarations, so that an editor
/// still knows its symbols. The mistakes that it reports stay the same.
type Recorder(goesOn: bool) =
    let uses = Dictionary<Pos, Symbol>()
    /// Uses of names that a module declares, by their unique names.
    let globalUses = Dictionary<Pos, string>()
    let globals = Dictionary<string, Symbol>()
    let modules = Dictionary<string, Symbol>()
    /// An expression such as `terminal.clear` starts at the module, and becomes the name of the function.
    let moved = Dictionary<Pos, Pos>()

    member _.GoesOn = goesOn

    /// The name at a position refers to a symbol. What is found later replaces what was found before.
    member _.Use pos (symbol: Symbol) =
        let pos = match moved.TryGetValue pos with | true, other -> other | _ -> pos
        uses[pos] <- symbol

    member _.TryFind pos = match uses.TryGetValue pos with | true, symbol -> Some symbol | _ -> None

    /// Declares a name of a module, or completes what is known about it.
    member _.Declare unique (symbol: Symbol) = globals[unique] <- symbol
    member _.Global unique = match globals.TryGetValue unique with | true, symbol -> Some symbol | _ -> None
    member _.UseGlobal pos unique = globalUses[pos] <- unique

    member _.DeclareModule path (symbol: Symbol) = modules[path] <- { symbol with Type = lazy path }

    member _.UseModule pos path =
        match modules.TryGetValue path with
        | true, symbol -> uses[pos] <- symbol
        | _ -> ()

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
