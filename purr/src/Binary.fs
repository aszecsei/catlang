/// Writes only the bytes of a program that belong in memory, as `objcopy -O binary` does.
module CatLang.Purr.Binary

open System
open System.Buffers.Binary
open System.IO
open CatLang.Purr.Toml

/// A part of a program: where it is loaded, and where its bytes are in the file.
type private Part = { Address: uint64; Offset: int; Size: int }

/// The parts of a program in the ELF format that have bytes. Every platform here has the lowest byte of a number first.
let private partsOf (path: string) (file: byte array) : Part list =
    let isElf = file.Length >= 52 && ReadOnlySpan(file, 0, 4).SequenceEqual(ReadOnlySpan "\127ELF"B) && file[5] = 1uy
    if not isElf then problem $"{shownPath path} is not a program in the ELF format, so it cannot become a binary"

    let short offset = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan(file, offset, 2)))
    let word offset = uint64 (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(file, offset, 4)))
    let long offset = BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(file, offset, 8))
    let isWide = file[4] = 2uy

    let first, size, count =
        if isWide then int (long 32), short 54, short 56 else int (word 28), short 42, short 44

    [ for i in 0 .. count - 1 do
          let at = first + i * size

          let part =
              if isWide then { Address = long (at + 24); Offset = int (long (at + 8)); Size = int (long (at + 32)) }
              else { Address = word (at + 12); Offset = int (word (at + 4)); Size = int (word (at + 16)) }

          // 1 is a part that is loaded. Memory that starts as zeros has no bytes in the file.
          if word at = 1UL && part.Size > 0 then part ]
    |> List.sortBy _.Address

/// More bytes than this between two parts are a mistake.
let private largestGap = 16UL * 1024UL * 1024UL

/// Writes the binary of a program to a file. The space between two parts is filled with zeros.
let write (program: string) (output: string) =
    let file = File.ReadAllBytes program

    match partsOf program file with
    | [] -> problem $"{shownPath program} contains nothing to load, so it cannot become a binary"
    | parts ->
        for a, b in List.pairwise parts do
            let stop = a.Address + uint64 a.Size
            if b.Address > stop && b.Address - stop > largestGap then
                problem $"the binary would contain {(b.Address - stop) / 1048576UL} MB of nothing between 0x{stop:x} and 0x{b.Address:x}. The linker script says with `AT>` that variables are stored next to the code"

        let start = parts.Head.Address
        let size = parts |> List.map (fun p -> p.Address - start + uint64 p.Size) |> List.max
        let bytes = Array.zeroCreate<byte> (int size)
        for p in parts do Array.blit file p.Offset bytes (int (p.Address - start)) p.Size
        File.WriteAllBytes(output, bytes)
