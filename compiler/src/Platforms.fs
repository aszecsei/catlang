/// The platforms that a program can be compiled for, and what the compiler has to know about them.
module CatLang.Platforms

open System

type Platform =
    { /// The name that `is_platform` and the names of files refer to.
      Name: string
      /// Another platform whose code this one uses too, unless there is code for this one.
      Base: string option
      /// What Clang calls the processor and the system, as in `thumbv4t-none-eabi`. Without it, it is this computer.
      Target: string option
      /// Whether there is an operating system, with a standard library of C.
      HasSystem: bool }

    /// The names that the platform goes by. The one that comes first is preferred.
    member p.Names = p.Name :: Option.toList p.Base
    member p.Is name = List.contains name p.Names

/// The name of this computer's platform.
let thisPlatform =
    if OperatingSystem.IsWindows() then "windows"
    elif OperatingSystem.IsMacOS() then "macos"
    elif OperatingSystem.IsLinux() then "linux"
    else "unknown"

/// A platform about which only the name is known.
let named name = { Name = name; Base = None; Target = None; HasSystem = true }

let thisComputer = named thisPlatform

/// The sizes that depend on the platform, in bits.
type Sizes =
    { Address: int
      /// `long` in C
      Long: int
      /// The alignment of a number with 64 bits.
      Wide: int }

let private architectureOf (target: string) = target.Split('-')[0]

/// Whether a target of Clang uses the libraries of MinGW, and not the ones of Microsoft.
let isMinGW (target: string) = target.Contains "mingw" || (target.Contains "windows" && target.Contains "gnu")

/// Whether a target of Clang is Windows, which has several names.
let isWindows (target: string) = target.Contains "windows" || target.Contains "win32" || isMinGW target

/// The sizes for a target of Clang, or nothing if its processor is not known here.
let sizesOf (target: string) : Sizes option =
    let isWindows = isWindows target
    let small = Some { Address = 32; Long = 32; Wide = 64 }

    match architectureOf target with
    // These have the bytes of a number in the other order, which nobody has tried.
    | name when (name.StartsWith "arm" || name.StartsWith "thumb") && (name.EndsWith "eb" || name.Contains "ebv") -> None
    | "x86_64" | "amd64" | "aarch64" | "arm64" | "riscv64" -> Some { Address = 64; Long = (if isWindows then 32 else 64); Wide = 64 }
    | "i386" | "i486" | "i586" | "i686" -> Some { Address = 32; Long = 32; Wide = (if isWindows then 64 else 32) }
    | "riscv32" | "wasm32" | "mipsel" | "arm" | "thumb" -> small
    | name when name.StartsWith "armv" || name.StartsWith "thumbv" -> small
    | _ -> None

let private sizesFor (platform: Platform) =
    match platform.Target |> Option.bind sizesOf with
    | Some sizes -> sizes
    | None -> { Address = 64; Long = (if platform.Is "windows" then 32 else 64); Wide = 64 }

let mutable private current = sizesFor thisComputer

/// The sizes of the platform that is being compiled for. Almost every part of the compiler asks for the size of a `usize`,
/// and only one program is compiled at a time.
let sizes () = current

/// Makes a platform the one that is being compiled for.
let choose platform = current <- sizesFor platform

/// How Clang turns C into a program for a platform. A package describes this, and `purr` passes it on.
type Tools =
    { /// The processor, as Clang calls it.
      Cpu: string option
      /// The folder with the headers and the libraries of the system.
      Sysroot: string option
      /// Tells the linker where each part of the program belongs in memory.
      Script: string option }

let noTools = { Cpu = None; Sysroot = None; Script = None }

/// The options of Clang that every C file of a program needs.
let compilerOptions (platform: Platform) (tools: Tools) : string list =
    let architecture = platform.Target |> Option.map architectureOf |> Option.defaultValue ""
    let isX86 = List.contains architecture [ "x86_64"; "amd64"; "i386"; "i486"; "i586"; "i686" ]

    [ for target in Option.toList platform.Target do $"--target={target}"
      // Clang ignores `thumb` in the target of some processors, and would use the longer instructions.
      if architecture.StartsWith "thumb" then "-mthumb"
      for cpu in Option.toList tools.Cpu do (if isX86 then $"-march={cpu}" else $"-mcpu={cpu}")
      for folder in Option.toList tools.Sysroot do $"--sysroot={folder}"
      // The linker can then leave out each function that nothing uses.
      if not platform.HasSystem then yield! [ "-ffreestanding"; "-ffunction-sections"; "-fdata-sections" ] ]

/// The options of Clang for joining the parts of a program.
let linkerOptions (platform: Platform) (tools: Tools) : string list =
    [ // The linker of this computer often knows only programs for this computer.
      if platform.Target.IsSome then "-fuse-ld=lld"
      // A program can find shared libraries in its own folder. Windows does that by itself.
      if platform.HasSystem && platform.Is "linux" then "-Wl,-rpath,$ORIGIN"
      if platform.HasSystem && platform.Is "macos" then "-Wl,-rpath,@executable_path"
      if not platform.HasSystem then yield! [ "-nostdlib"; "-static"; "-Wl,--gc-sections" ]
      for path in Option.toList tools.Script do yield! [ "-T"; path ] ]

/// The options of Clang for a program that a debugger can show the lines of.
let lineOptions (platform: Platform) : string list =
    [ "-g"
      // The linker of Visual Studio would otherwise keep all functions that nothing uses.
      if platform.HasSystem && platform.Is "windows" && not (platform.Target |> Option.exists isMinGW) then "-Wl,/OPT:REF" ]

/// The options of Clang for a program that opens no console window. Only Windows opens one, so other platforms need none.
let noConsoleOptions (platform: Platform) : string list =
    if not (platform.HasSystem && platform.Is "windows") then []
    else
        [ // The runtime then writes to the debugger, and shows the last message of the program in a window.
          "-DCAT_NO_CONSOLE"
          if platform.Target |> Option.exists isMinGW then "-mwindows"
          // Without the entry point, the linker would look for `WinMain`.
          else yield! [ "-Wl,/SUBSYSTEM:WINDOWS,/ENTRY:mainCRTStartup"; "-luser32" ] ]
